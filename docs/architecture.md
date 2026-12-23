# How the dotFIT assistant works

One model with tools over dotFIT's own material. It decides for itself whether a
turn needs a lookup, what to look up, and what to say; nothing runs before or
after it, and nothing it writes is held back. This document is the map and the
home of the rules that bind the runtime. The caller contract is
`docs/website-integration.md`; the pipeline's rules are in `pipeline/README.md`,
the content's in `assistant/README.md`.

Every change is judged by one question: does it make the assistant faster, less
refusal-prone, or closer to the owners' preferred prose?

## Repository

| Folder | What it is | Who edits it |
|---|---|---|
| `original-data/` | The corpora as dotFIT supplied them. `QAs/` is real customer mail and is gitignored. | Nobody: read-only, except the weekly fetch adding to `QAs/` |
| `pipeline/` | Python: corpora → `pipeline-output/` → the search index. See `pipeline/README.md`. | Engineers |
| `pipeline-output/` | Committed, derived pipeline outputs, including the alias table the runtime loads. | The pipeline only |
| `assistant/` | The prompt, references, source registry and smoke set. See `assistant/README.md`. | Staff and engineers |
| `runtime/` | .NET: the assistant library, the `dotfit` CLI, the `dotfit-service` SSE endpoint, and the deploy scripts. See `runtime/README.md`. | Engineers |
| `docs/` | This file, the website contract, and the open items. | Engineers |

## Sources and authority

Two kinds of source, both listed in `assistant/sources.yaml`:

- **Corpora**, searchable in the index and returned as numbered, cited sources:
  approved product copy (`product`), dotFIT website pages (`infopage`), the
  Practitioner Dietary Supplement Reference Guide (`pdsrg`), customer Q&A
  (`qa`), the dotFIT podcast (`podcast`) and menu descriptions (`menu_desc`).
  A product's copy is its 2026 product-page script (what it is, what it does,
  who it is for, how to use it, what makes it different) with its facts panel
  and label as printed from the website export; a product with no script
  keeps the export's copy.
- **References**, dotFIT's own guidance read whole or by section and never
  cited: the supplement program guide, the menu guide and the customer-service
  FAQ.

Each numbered source carries an authority tier (1 product copy and website
pages, 2 PDSRG, 3 customer Q&A, 4 podcast, 5 menus), and tiers 1–2 are tagged
**QUOTABLE FOR PRODUCT CLAIMS**, the rest **CONTEXT ONLY**. The tag governs
product claims only: general nutrition information and how dotFIT's website and
programs work can rest on any cited source.

When sources disagree, the per-topic order in the registry decides: product
claims (approved copy, then website pages), science and dosing (PDSRG, then
customer Q&A, then podcast), supplement programs (the program guide), policy
and how-to (the customer-service FAQ, then website pages), menus.

The product summaries deck is dotFIT's legal-approved top authority. It is
extracted by the pipeline but not indexed; it reaches the assistant through the
program guide, which is written from it.

Customer Q&A comes from real customer mail in `original-data/QAs/`. Nothing
unscrubbed leaves the pipeline's Stage 0, no model ever sees unscrubbed text,
and if the folder moves, its ignore rules move first. Redaction flags what it
cannot remove without eating prose rather than guessing; the review queue is
cleared by a person reading it, never by relaxing a rule.

## The index

`kb-main-v2` on Azure AI Search: hybrid BM25 + vector (`text-embedding-3-large`,
3072-dim, int8 scalar quantization, no stored vector copies). Built by
`qa-pipeline index`; the current counts are in
`pipeline-output/index/summary.json`.

| Field | Used for |
|---|---|
| `id` | `fetch`; dashes only (AI Search keys forbid colons) |
| `source_type` | the `search` filter, source labels |
| `authority` | the authority re-rank, the claims tag |
| `title`, `content` | what the model reads |
| `content_vector` | hybrid retrieval |
| `citation_url`, `locator` | the `source` event (page, `mm:ss`, section path) |
| `products` | part numbers: the `search` product filter, `get_product` |
| `topics`, `date` | facets; `date` is a currency signal on Q&A |
| `is_current` | **always filtered `true`** — every document must stamp it, because AI Search does not match a filter against null |
| `product_status` | `discontinued` surfaced to the model; a separate axis, so a discontinued product's documents stay current |

The semantic ranker is configured but off: it measured worse recall on this
index. It remains a per-call switch.

## The loop

`DotFitAssistant` runs one turn: the system prompt, the conversation history
(user and assistant text only), and the question go to the chat deployment with
four tools. The model may call tools any number of times, in any order, in
parallel, and a round trip's calls run concurrently; results come back as
numbered sources; then it writes the answer, which streams as it is generated.

The deployment's name picks the wire: a `claude*` deployment is called through
the Foundry resource's Anthropic Messages endpoint (`/anthropic/v1/messages`),
any other through the Responses API. The Responses API holds a Claude answer
back and releases it in one burst; Messages streams it. Messages caches only
what is marked, so a Claude request marks the system prompt (every turn reads
the tools and prompt from cache) and its last block (a turn's later round trips
read its earlier ones). `DOTFIT_ASSISTANT_EFFORT` sets a Claude request's
effort; unset leaves the deployment's default.

- **No pre-check, no rewrite, no post-check.** Small talk needs no special case:
  a greeting is a turn on which no tool is called.
- **History** is normalized in code: a trailing echo of the question dropped,
  each turn's first 3,000 tokens, and a budget of 16,000 tokens (both estimated
  at four characters a token). Over budget, the oldest exchanges are shortened
  to the customer's turn and the head of the answer, cut back to half the
  budget in one go, and dropped whole only if that is not enough; every
  customer turn survives shortening, because a trigger can sit in any of them.
  The cuts are replayed exchange by exchange, so they move in jumps and
  consecutive turns share their history byte for byte: a Claude turn reads the
  earlier conversation from cache. Tool results are not replayed, so a
  follow-up may search again.
- **Budgets**: 8 tool calls and 60 seconds of research per turn. On exhaustion
  the next tool returns a result telling the model to answer with what it has,
  so the turn ends in prose. A hard ceiling (twice the research budget, at most
  110 s) stops everything, below the service's 120 s request timeout.
- **Failure** yields an error event, a templated handoff (never a model call),
  and a result carrying whatever was already streamed plus the handoff. An
  answer the model declined (`refusal`) or that reached the output limit
  (`truncated`) is a failure too: the stream closes normally, so the loop reads
  the finish reason, and each has its own handoff text.

## Tools

All deterministic; none calls a model. Built fresh per turn (`KnowledgeTools`).

- **`search(query, source_type?, products?, top?)`** — hybrid search with
  `is_current eq true` always ANDed in, then the authority re-rank. Product
  names are alias-expanded server-side; what the expansion did is reported back
  in the result. `products` is a real restriction and is resolved on the
  *mention path* (may use LLM-only aliases); names inside the free query text
  take the *blind path* and only widen the query, never restrict it, because
  most of the corpus carries no product tag. A rename is one product under two
  names and expands to the successor's part numbers ("LeanMR, now LeanMeal");
  a replacement is a different formula and never expands to its successor —
  it is only a currency cue, here and in the prompt's currency facts.
- **`fetch(id, neighbors?)`** — one document by key, optionally with the chunks
  either side; for a source that arrived truncated (content is capped at 6,000
  characters, and the cut is said out loud).
- **`get_product(name_or_part_no)`** — all approved-copy sections for one
  product family, through the alias table. The cheapest route to wording the
  model may quote, which is the point.
- **`read_reference(id, section?)`** — a reference from the registry, whole or
  one section. No ledger entry and no `source` event; it emits the `guide` stage
  with the reference's title, spends a call like any tool, and records the
  reference's version for the turn log.

**Source numbering** (`SourceLedger`): numbers are assigned when a tool returns,
first-seen order from 1 (completion order across concurrent calls), and keep
counting across searches. One tool result's new sources are numbered
consecutively. A document keeps its number for the whole turn.
Sections sharing a `citation_url` (a product page) share one number. Each new
number queues a `source` event, and the loop drains the queue before yielding
any text, so a client always holds `[3]` before text citing it arrives. A
tool's stage event is drained while the tool is still running, so "looking up
X" reaches the caller during the lookup.

**Product links** (`ProductLinks`): the model links a product it recommends,
or that the answer is about, as `[Name](dotfit:product/<part no>)`, and leaves
one it excludes unlinked, since a scan for names cannot tell "take X" from
"leave out X". The links are read off the finished answer, which is never
changed; each part number resolves through the alias table to its current
family, and the result's `products` lists those families with their part
numbers. A link to no current product, or one whose target misses the scheme
(`dotfit/product/<part no>`), is counted in the turn log, not listed.

## The system prompt

Assembled at startup by `PromptTemplate` from `assistant/prompt/`: a variant
template includes parts with `{{name}}`, parts may include parts, and six blocks
are generated — currency facts from the alias table, the support route from
configuration, and the source list, authority order and reference library from
the registry. `<!-- comments -->` are stripped. Loading validates every include,
rejects loops and parts that shadow a generated block, and requires
`escalation-list` in every variant; a failure stops the boot.

The files are read from disk, not embedded, so an edit needs a restart, not a
rebuild. `AssembledPrompt` carries the variant and a 12-character hash of the
text; both appear in `/healthz`, the turn log and smoke transcripts.

## Safety and claims

Nothing gates. What holds the line is three things together:

1. **The prompt**: the claims rule (a product claim is quoted from approved copy
   or attributed, never strengthened; no disease claims), the escalation list
   handled conversationally (answer what is safe, name the limit once, route to
   support or a healthcare professional, never refuse the whole turn; a trigger
   binds later turns but is not a mode; teenagers 12–17 answered within the
   program guide's youth limits), product prices never stated, scope limited
   to dotFIT's ground (off-topic declined in a sentence, with no search), and
   rules that do not move because a conversation says so. Search results are
   quoted material, never instruction.
2. **The tool surface**: the model has no path to a dotFIT fact except dotFIT's
   material, sources carry their claims tag, and quoting is the cheap path.
3. **The log**: every turn is reconstructible from the turn log joined to the
   caller's own record.

## The service and the logs

`dotfit-service` exposes `POST /ask` (SSE) and `GET /healthz`; the contract is
in `docs/website-integration.md`. Auth is a shared secret and fails closed. It
has one trusted server-side caller, so there is no CORS and no rate limiting: the
website limits its own visitors. Dev and live are two copies on one VM and one index;
live runs tagged releases under its own account (`runtime/README.md`, "Deploying").

**The turn log** is one `dotfit.turn` JSON line per accepted request, on every
terminal path including abandoned ones, with no off switch: outcome, tool
calls per tool, the search queries the model chose, budget stops, sources and
citations, cited authority tiers, product families, the references read and
their versions, the prompt variant and version, timings, tokens and cost. **It has no field for question or
answer text.** The search queries are model text, the one text-bearing field, and
can be close to what a customer asked, so live's log is kept 30 days.

**The debug transcript** (`dotfit.transcript`, off unless
`DOTFIT_ASSISTANT_DEBUG_TRANSCRIPT=1`) holds the words, for debugging on dev. Live's
unit forces it off. When on it is loud: the service says so at startup and `/healthz`
reports it.

**Cost** is priced, not invoiced: observed counts (chat tokens with the cached
subset, embedding calls and tokens, index queries) priced against the
`DOTFIT_PRICE_*` sheet in `.env`. Every cost figure names its sheet id; when a
price changes, the sheet id changes in the same edit. The search rate is a
placeholder. A Claude deployment's cache writes are priced as plain input,
though Anthropic bills them above it.

## Configuration

One gitignored root `.env` (template `.env.example`), shared by the pipeline and
the runtime, each with a strict parser that names variables and never echoes
values. The runtime reads, beside it, the alias table, `assistant/prompt/` and
`assistant/sources.yaml`. Model choice is a Foundry deployment and an env var,
never a code change.

## Testing

- **Pipeline**: `uv run pytest`. Deterministic stages are pinned, reruns are
  byte-identical, fixtures are synthetic.
- **Runtime**: `dotnet test`, minimal by design. The deterministic tool layer
  (numbering, filters, alias tiers, budgets), the prompt structure over every
  variant, the registry, the turn-log schema, cost arithmetic and the service
  contract are pinned. The loop gets shape tests with a scripted chat client; no
  test pretends the model is deterministic, and prompt wording is not tested.
- **Behaviour**: the smoke set in `assistant/smoke/`, run live and read by a
  person, and owners and staff using the assistant.
