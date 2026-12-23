using DotFit.Assistant.Cost;

namespace DotFit.Assistant.Turn;

/// <summary>
/// Stage names the caller may key on. Deliberately a short closed
/// list: the SSE contract says event names and stage names are the contract and
/// the prose is not, so a new stage is a documented change, not a string
/// someone typed at a call site.
/// </summary>
public static class Stages
{
    /// <summary>The model is composing — emitted once, when the first text arrives.</summary>
    public const string Answer = "answer";

    /// <summary>A <c>search</c> tool call. <c>detail</c> is the query the model chose.</summary>
    public const string Search = "search";

    /// <summary>A <c>fetch</c> tool call. <c>detail</c> is the document id.</summary>
    public const string Fetch = "fetch";

    /// <summary>A <c>get_product</c> tool call. <c>detail</c> is what was asked for.</summary>
    public const string Product = "product";

    /// <summary>A <c>read_reference</c> call: the assistant is reading dotFIT's own guidance. <c>detail</c> is the reference's title.</summary>
    public const string Guide = "guide";

    /// <summary>The turn started; nothing has been decided yet.</summary>
    public const string Thinking = "thinking";
}

/// <summary>
/// One source as the caller sees it, identified by the number the model cites.
///
/// The number is turn-scoped and assigned when the tool result is built, not
/// when the answer is assembled. That is the whole reason
/// <c>[n]</c> survives live streaming: by the time a delta containing "[3]"
/// reaches the client, source 3 has already been sent to it.
/// </summary>
public sealed record SourceRef
{
    public required int N { get; init; }
    public required string Id { get; init; }
    public required string SourceType { get; init; }
    public required int Authority { get; init; }
    public required string Title { get; init; }
    public string? CitationUrl { get; init; }
    public string? Locator { get; init; }
    /// <summary>authority 1–2 may supply product-claim wording; 3–5 is context.</summary>
    public required bool Quotable { get; init; }

    /// <summary>
    /// The dotFIT part numbers (SKUs) the index tags this document with — the alias table's
    /// <c>products</c> field, copied onto the source at numbering time. That is
    /// deterministic catalog metadata, never model output, which is the point
    /// of carrying SKUs here rather than in the answer text: a part number on
    /// the wire is one the corpus attests. It is an over-approximation of
    /// "products the answer mentioned" — a cited document may carry tags the
    /// answer never discussed, and untagged documents (some infopage, menu)
    /// carry none. The products the answer recommends are
    /// <see cref="TurnResult.Products"/>, read off its product links.
    /// </summary>
    public IReadOnlyList<string> PartNos { get; init; } = [];
}

/// <summary>One tool call, as recorded for the turn log and the CLI trace.</summary>
public sealed record ToolCallRecord
{
    public required string Tool { get; init; }
    /// <summary>The query / id / product name the model passed. Model text, not customer text.</summary>
    public required string Argument { get; init; }
    /// <summary>Sources the call returned, new and repeat together.</summary>
    public required int ResultCount { get; init; }
    /// <summary>Sources the call returned that the turn had not already seen.</summary>
    public required int NewSourceCount { get; init; }
    public required long ElapsedMs { get; init; }
    /// <summary>Set when the call was refused — the budget was spent, or the tool failed.</summary>
    public string? Refusal { get; init; }

    /// <summary>For a <c>read_reference</c> call: the version of the reference it read.</summary>
    public string? Version { get; init; }
}

/// <summary>The assembled turn. What the CLI prints, the service returns, and the log reads.</summary>
public sealed record TurnResult
{
    public required string AnswerText { get; init; }
    public required IReadOnlyList<SourceRef> Sources { get; init; }
    public required IReadOnlyList<ToolCallRecord> ToolCalls { get; init; }
    /// <summary>Milliseconds to the first answer delta: the latency the customer feels.</summary>
    public required long FirstDeltaMs { get; init; }
    public required long TotalMs { get; init; }
    /// <summary>True when the tool-call or wall-clock budget ended the turn.</summary>
    public required bool BudgetExhausted { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    /// <summary>Source numbers the answer text actually cites, ascending.</summary>
    public required IReadOnlyList<int> CitedSources { get; init; }

    /// <summary>
    /// Product families the alias table resolved this turn. Our vocabulary,
    /// not the customer's, which is what makes it safe to log.
    /// </summary>
    public required IReadOnlyList<string> Families { get; init; }

    /// <summary>
    /// The products the answer links (<see cref="ProductLinks"/>), in order.
    /// Empty when it links none, and on the service's own-timeout handoff.
    /// </summary>
    public IReadOnlyList<ProductRef> Products { get; init; } = [];

    /// <summary>Product links with no card: a part number that is no current product, or a malformed target.</summary>
    public int UnresolvedProductLinks { get; init; }

    /// <summary>
    /// What the turn cost, counts and money together, priced against the
    /// assistant's sheet. Absent only on synthetic results built outside the
    /// loop — the service's own-timeout handoff, where usage was lost with the
    /// cancelled turn and a guess would be worse than a gap.
    /// </summary>
    public TurnCost? Cost { get; init; }
}

/// <summary>
/// What a turn emits, in order. The stream is the primary shape — the CLI
/// renders it, the SSE service maps it one-for-one onto wire events, and the
/// tests assert on it.
///
/// Ordering is a contract, not an accident: every <see cref="TurnSourceEvent"/> for
/// a source precedes any <see cref="TurnDeltaEvent"/> that could cite it, and
/// <see cref="TurnResultEvent"/> is always last — including after an
/// <see cref="TurnErrorEvent"/>, so a caller has exactly one place to read what the
/// customer ended up seeing.
/// </summary>
public abstract record TurnEvent;

public sealed record TurnStageEvent(string Stage, string? Detail = null) : TurnEvent;

public sealed record TurnSourceEvent(SourceRef Source) : TurnEvent;

public sealed record TurnDeltaEvent(string Text) : TurnEvent;

public sealed record TurnResultEvent(TurnResult Result) : TurnEvent;

/// <summary>
/// The turn threw, or its answer was declined or cut short. <see cref="HandoffText"/> is what the customer gets, and the
/// loop emits it as a delta immediately after — there is no second model call
/// to fall back on, and a failure that answers with silence is worse than one
/// that answers with a phone number. A <see cref="TurnResultEvent"/> still follows,
/// carrying the handoff as the answer.
/// </summary>
public sealed record TurnErrorEvent(string Kind, string Message, string HandoffText) : TurnEvent
{
    /// <summary>
    /// <see cref="Kind"/> when the model declined the request. The caller keys on
    /// it: a declined exchange left in the history can get later turns declined.
    /// </summary>
    public const string Refusal = "refusal";

    /// <summary><see cref="Kind"/> when the answer reached the output limit.</summary>
    public const string Truncated = "truncated";
}
