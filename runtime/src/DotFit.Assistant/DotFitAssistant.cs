using DotFit.Assistant.Cost;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using DotFit.Assistant.Config;
using DotFit.Assistant.Prompting;
using DotFit.Assistant.Retrieval;
using DotFit.Assistant.Tools;
using DotFit.Assistant.Turn;
using DotFit.Assistant;
using DotFit.Assistant.Aliases;
using DotFit.Assistant.Sources;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace DotFit.Assistant;

/// <summary>One question, with whatever of the conversation the caller chose to send.</summary>
public sealed record AskRequest
{
    public required string Question { get; init; }

    /// <summary>
    /// Earlier turns, oldest first, excluding <see cref="Question"/>. The
    /// runtime holds no state between requests, so this is the
    /// only conversation the model gets — and it is user/assistant text only.
    /// Tool calls and their results are *not* replayed: the model
    /// re-retrieves if it needs the material again, which is what keeps an
    /// earlier turn's citation numbers from meaning anything in this one.
    /// </summary>
    public IReadOnlyList<ConversationTurn> History { get; init; } = ConversationHistory.Empty;

    /// <summary>Caller's override for the search tool's default <c>top</c>. Clamped.</summary>
    public int? Top { get; init; }
}

public interface IDotFitAssistant
{
    IAsyncEnumerable<TurnEvent> AskAsync(AskRequest request, CancellationToken ct = default);
}

/// <summary>
/// The loop: one model, one conversation, its tools, and nothing before or
/// after it.
///
/// There is no guardrail call, no query rewrite and no post-check. The model
/// decides whether a turn needs retrieval at all, which is why small talk needs
/// no special case here: a greeting is simply a turn on which no tool is
/// called, and it comes back in about a second.
///
/// What this class owns is the event ordering the SSE contract depends on.
/// Two rules:
///
/// - **Sources are published before the text that cites them.** Tools number
///   sources and queue their events as they run; the loop drains that queue
///   before yielding any delta. A client streaming live therefore always holds
///   source 3 by the time "[3]" arrives. The drain races the model's next
///   update rather than following it, so a tool's stage line reaches the caller
///   while the tool is still running and not once it has returned.
/// - **A result always ends the turn**, including after a failure. An error is
///   followed by the templated handoff and then the result carrying it, so a
///   caller has exactly one place to look for what the customer saw. On a
///   failure mid-answer the result carries the partial text *and* the handoff,
///   in that order: the deltas already sent are part of what was seen.
///
/// Nothing here inspects the answer. Deltas are forwarded as they arrive and
/// the text is never held back.
/// </summary>
public sealed class DotFitAssistant : IDotFitAssistant
{
    private readonly AIAgent _agent;
    private readonly IKnowledgeSearch _search;
    private readonly IDocumentStore _store;
    private readonly AliasTable _aliases;
    private readonly AssistantOptions _options;
    private readonly SearchSettings _settings;
    private readonly PriceSheet _prices;
    private readonly SourceRegistry? _registry;
    private readonly string? _supportContact;

    public DotFitAssistant(
        AIAgent agent,
        IKnowledgeSearch search,
        IDocumentStore store,
        AliasTable aliases,
        AssistantOptions? options = null,
        string? supportContact = SystemPrompt.DefaultSupportContact,
        SearchSettings? settings = null,
        PriceSheet? prices = null,
        SourceRegistry? registry = null)
    {
        _agent = agent;
        _search = search;
        _store = store;
        _aliases = aliases;
        _options = options ?? new AssistantOptions();
        // Passed on to the tools so the query knobs — ranker, candidate pool —
        // are read where the query is built, not only where the client was.
        _settings = settings ?? new SearchSettings();
        // What the turn's usage is priced against (`cost` block). The
        // default is the built-in placeholder sheet; the service and the CLI
        // load theirs from the same .env everything else reads.
        _prices = prices ?? new PriceSheet();
        _registry = registry;
        _supportContact = supportContact;
    }

    /// <summary>
    /// What the model says when a turn produced no text at all — it called
    /// tools and then stopped, or the deployment returned an empty completion.
    /// Templated for the same reason the handoff is: the answer to a model that
    /// produced nothing must not be another model call that can produce nothing.
    /// This is not a content judgement; nothing is being withheld.
    /// </summary>
    internal string EmptyAnswerMessage =>
        _supportContact is null
            ? "I couldn't put an answer together for that one. Try asking it a different way, or reach out to " +
              "the dotFIT support team."
            : $"I couldn't put an answer together for that one. Try asking it a different way, or reach the " +
              $"dotFIT support team at {_supportContact}.";

    /// <summary>
    /// The next update as a <see cref="Task"/> so it can be raced against the
    /// ledger without being awaited twice — a <c>ValueTask</c> is single-await
    /// and <c>WhenAny</c> would consume it. A synchronous throw is folded into
    /// the task so there is one place that handles a failed update, not two.
    /// </summary>
    private static Task<bool> Start(IAsyncEnumerator<AgentResponseUpdate> updates)
    {
        try
        {
            return updates.MoveNextAsync().AsTask();
        }
        catch (Exception e)
        {
            return Task.FromException<bool>(e);
        }
    }

    public async IAsyncEnumerable<TurnEvent> AskAsync(
        AskRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var totalClock = Stopwatch.StartNew();
        AssistantOptions turnOptions = request.Top is int top
            ? _options with { DefaultTop = Math.Clamp(top, 1, _options.MaxTop) }
            : _options;

        var ledger = new SourceLedger(turnOptions.MaxSourceChars);
        var budget = new ToolBudget(turnOptions.MaxToolCalls, turnOptions.TurnTimeout);
        // One meter per turn, shared by the loop and the tools, so the result's
        // `cost` block is one account of the turn — chat usage recorded as the
        // model reports it, embedding and index queries as the tools incur
        // them. Deterministic counting; the money is derived once, at result
        // time, against the sheet.
        var meter = new TurnMeter();
        var tools = new KnowledgeTools(
            _search, _store, _aliases, turnOptions, ledger, budget, _settings, meter, _registry);

        yield return new TurnStageEvent(Stages.Thinking);

        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        turnCts.CancelAfter(turnOptions.HardTimeout);

        var runOptions = new ChatClientAgentRunOptions(new ChatOptions { Tools = tools.AsTools() });
        var answer = new StringBuilder();
        long firstDeltaMs = -1;
        bool answerStageSent = false;
        TurnErrorEvent? failure = null;
        ChatFinishReason? finish = null;

        IAsyncEnumerator<AgentResponseUpdate> updates = _agent
            .RunStreamingAsync(BuildMessages(request), null, runOptions, turnCts.Token)
            .GetAsyncEnumerator(turnCts.Token);

        try
        {
            while (true)
            {
                // Started once and then raced, because the queue fills while
                // this is outstanding. A tool queues its stage line *before* it
                // runs, and the update that completes this await is that same
                // tool's result — so draining only on an update renders
                // "looking up creatine dosing" once the lookup has finished.
                // Waking on either lets the detail arrive during the wait,
                // which is what the stage detail is for.
                Task<bool> next = Start(updates);
                while (!next.IsCompleted)
                {
                    // Never throws, whichever task wins: a faulted or cancelled
                    // `next` simply completes the race and is re-thrown by the
                    // `await next` below, where the handling for it lives.
                    await Task.WhenAny(next, ledger.Queued).ConfigureAwait(false);
                    foreach (TurnEvent queued in ledger.Drain())
                        yield return queued;
                }

                bool moved;
                try
                {
                    moved = await next.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // The caller went away. Not our failure and not the
                    // customer's problem — nothing further is emitted.
                    throw;
                }
                catch (OperationCanceledException)
                {
                    failure = Failure("timeout",
                        $"the turn passed its {turnOptions.HardTimeout.TotalSeconds:0}-second ceiling");
                    break;
                }
                catch (Exception e)
                {
                    failure = Failure(e.GetType().Name, e.Message);
                    break;
                }

                if (!moved)
                    break;

                AgentResponseUpdate update = updates.Current;
                // Every round trip reports one; the last is the turn's.
                finish = update.FinishReason ?? finish;

                // Anything queued while this update was being produced — which
                // on a synchronously-completed update the race above never got
                // to see. Drained *before* the delta either way, which is the
                // whole ordering contract.
                foreach (TurnEvent queued in ledger.Drain())
                    yield return queued;

                foreach (AIContent content in update.Contents)
                {
                    if (content is UsageContent usage)
                    {
                        // Summed, not overwritten: every round trip in a turn
                        // reports its own usage, so a tool-calling turn's real
                        // spend is the total. Taking the last one would drop
                        // the output tokens of every round trip but the final
                        // one and report the last call's context as the input —
                        // understating exactly the expensive turns the log
                        // exists to price. The cached-input
                        // breakdown is kept beside the totals because it is
                        // billed at a different rate, and a multi-round-trip
                        // turn re-sends its context every time.
                        meter.Chat(
                            usage.Details.InputTokenCount,
                            usage.Details.CachedInputTokenCount,
                            usage.Details.OutputTokenCount);
                    }
                }

                // Tool-result updates carry no assistant text; guarding on the
                // role keeps a future content type from leaking into the answer.
                if (update.Role == ChatRole.Tool || update.Text is not { Length: > 0 } delta)
                    continue;

                if (!answerStageSent)
                {
                    answerStageSent = true;
                    firstDeltaMs = totalClock.ElapsedMilliseconds;
                    yield return new TurnStageEvent(Stages.Answer);
                }

                answer.Append(delta);
                yield return new TurnDeltaEvent(delta);
            }
        }
        finally
        {
            await updates.DisposeAsync().ConfigureAwait(false);
        }

        foreach (TurnEvent queued in ledger.Drain())
            yield return queued;

        string answerText = answer.ToString().Trim();

        failure ??= Unfinished(finish);

        if (failure is not null)
        {
            yield return failure;
            // Appended, never substituted. Text already streamed is text the
            // customer read — the likely trigger here is the hard ceiling
            // firing mid-composition — and a result that replaced it would
            // store an answer nobody saw while the one they did see went
            // nowhere. The paragraph break keeps the handoff from running on
            // from a half-finished sentence.
            string handoff = answerText.Length > 0
                ? "\n\n" + failure.HandoffText
                : failure.HandoffText;
            yield return new TurnDeltaEvent(handoff);
            answerText += handoff;
        }
        else if (answerText.Length == 0)
        {
            answerText = EmptyAnswerMessage;
            yield return new TurnDeltaEvent(answerText);
        }

        if (firstDeltaMs < 0)
            firstDeltaMs = totalClock.ElapsedMilliseconds;

        // Priced once, here: every count the meter holds is final by now — the
        // last tool call finished before the model's closing text, and the
        // closing text is what ends this loop.
        TurnCost cost = meter.Cost(_prices);
        bool chatReported = meter.ChatReported;
        (IReadOnlyList<ProductRef> products, int unresolvedLinks) = ProductLinks.In(answerText, _aliases);

        yield return new TurnResultEvent(new TurnResult
        {
            AnswerText = answerText,
            Sources = ledger.Sources,
            ToolCalls = tools.Calls,
            FirstDeltaMs = firstDeltaMs,
            TotalMs = totalClock.ElapsedMilliseconds,
            BudgetExhausted = budget.Exhausted,
            InputTokens = chatReported ? cost.ChatInputTokens : null,
            OutputTokens = chatReported ? cost.ChatOutputTokens : null,
            CitedSources = ledger.CitedIn(answerText),
            Families = tools.Families,
            Products = products,
            UnresolvedProductLinks = unresolvedLinks,
            Cost = cost,
        });
    }

    private TurnErrorEvent Failure(string kind, string message) =>
        new(kind, message, SystemPrompt.HandoffMessage(_supportContact));

    /// <summary>
    /// A stream that closed normally without finishing its answer. The model's
    /// safety classifiers and the output cap both end one with no exception,
    /// sometimes after text has streamed, so the finish reason is the only sign.
    /// Read, not judged: what was streamed stays, as after any other failure.
    /// </summary>
    private TurnErrorEvent? Unfinished(ChatFinishReason? finish)
    {
        if (finish == ChatFinishReason.ContentFilter)
            return new(TurnErrorEvent.Refusal, "the model declined the request",
                SystemPrompt.RefusalMessage(_supportContact));
        if (finish == ChatFinishReason.Length)
            return new(TurnErrorEvent.Truncated, "the answer reached the output limit",
                SystemPrompt.TruncatedMessage(_supportContact));
        return null;
    }

    /// <summary>
    /// History as plain turns, then the question. The bounds are ours, not the
    /// caller's (<see cref="ConversationHistory.Normalize"/>): a relay that
    /// sends a whole transcript must not turn one question into a prompt that
    /// costs more than the answer.
    /// </summary>
    private static List<ChatMessage> BuildMessages(AskRequest request)
    {
        var messages = new List<ChatMessage>();
        foreach (ConversationTurn turn in ConversationHistory.Normalize(request.History, request.Question))
        {
            messages.Add(new ChatMessage(
                turn.Role == ConversationRole.Assistant ? ChatRole.Assistant : ChatRole.User,
                turn.Text));
        }
        // Trimmed as history trims it, so next turn's history repeats this
        // message byte for byte and reads it from the prompt cache.
        messages.Add(new ChatMessage(ChatRole.User, request.Question.Trim()));
        return messages;
    }
}
