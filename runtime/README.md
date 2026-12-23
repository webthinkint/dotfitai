# dotFIT assistant runtime

.NET 10. `DotFit.Assistant` is the library (the loop, the tools, the prompt
assembly, the turn log); `DotFit.Assistant.Cli` is `dotfit`; and
`DotFit.Assistant.Service` is `dotfit-service`, the SSE endpoint the website
calls. How it works is in `docs/architecture.md`; the caller contract is
`docs/website-integration.md`.

## Build and test

```bash
cd runtime
dotnet build && dotnet test
```

Tests are hermetic: a scripted chat client, fake search, synthetic fixtures, no
Azure. A few read committed repo files (the prompt folder, the source registry,
the alias table, the smoke set) to check their structure.

## Configuration

Everything comes from the gitignored root `.env` (template: `.env.example`),
found by walking up from the working directory. Beside it the runtime reads
`pipeline-output/aliases/alias_table.json`, `assistant/prompt/` and
`assistant/sources.yaml`. The whole configuration is validated at startup,
including the prompt variant and the registry: if it starts, it is configured.

## The CLI

```bash
dotnet run --project src/DotFit.Assistant.Cli -- config          # resolved config, keys masked, prompt version
dotnet run --project src/DotFit.Assistant.Cli -- prompt          # the assembled system prompt
dotnet run --project src/DotFit.Assistant.Cli -- search "…"      # the search tool alone, no model
dotnet run --project src/DotFit.Assistant.Cli -- ask "…" --trace --log
dotnet run --project src/DotFit.Assistant.Cli -- chat            # keeps history; `reset`, `exit`
dotnet run --project src/DotFit.Assistant.Cli -- smoke --tier support
```

`config`, `prompt` and `search` make no chat calls. `ask`, `chat` and `smoke`
cost Azure calls; `smoke` without `--tier` runs every item. `--variant <name>`
runs any of them on another prompt variant. `--trace` shows each tool call, its
arguments and what it returned; `--log` prints the turn-log line.

## The service

`POST /ask` streams one turn as Server-Sent Events; `GET /healthz` reports the
configuration. Auth is a shared secret (`DOTFIT_SERVICE_API_KEY`) and the
service refuses to start without one unless `DOTFIT_SERVICE_AUTH=none` says so
explicitly. Every request writes one `dotfit.turn` JSON line to stdout: what the
model did, never what it or the customer said. `DOTFIT_ASSISTANT_DEBUG_TRANSCRIPT=1`
adds a `dotfit.transcript` line with the words, for debugging on dev only.

## Deploying

One VM runs two copies, on one search index:

| | Dev | Live |
|---|---|---|
| Called by | devtest.dotfit.com | www.dotfit.com |
| Unit, port | `dotfit-service` (user unit), 5299 | `dotfit-live` (system unit), 5300 |
| Account | the developer's | `dotfit-live`: no login, no sudo |
| Runs | this checkout | a release built from a git tag, in `/opt/dotfit` |
| Configuration | the root `.env` | `/etc/dotfit/live.env`, with its own shared secret |
| Debug transcript | on | forced off |
| Log | the user journal | its own journal, kept 30 days |

Nothing on `master` reaches customers until it is tagged and released, with one
exception: the index. The weekly Q&A publish changes what both copies find.

### Dev

`runtime/deploy/install-user-service.sh` installs `dotfit-service` as a systemd
*user* unit on port 5299: it publishes to `~/.local/share/dotfit/service`,
generates the shared secret into `.env` if absent, installs the unit, enables
linger and waits for `/healthz`. Re-running it is the redeploy. The unit's
working directory is the repo checkout, so a prompt or reference edit takes
effect after `git pull` and a restart; a code change needs the script.

The script also installs `dotfit-turn-log`, the traffic view of the journal:

```bash
dotfit-turn-log -n 20                # one line per request
dotfit-turn-log -f                   # follow live
dotfit-turn-log --queries -n 20      # search queries unclipped
dotfit-turn-log --transcripts -n 5   # the debug transcript blocks
dotfit-turn-log --raw -n 1           # the JSON line, untouched
```

Anything unrecognized passes to journalctl (`--since "1 hour ago"`, `-b`).
`--transcripts` output holds the words themselves: treat it like customer data.

To try an index change, build it under another name (`pipeline/README.md`) and point
dev at it with `systemctl --user edit dotfit-service`:

```ini
[Service]
Environment=DotFit__Index=kb-test
```

### Live

Set up once, from the repo root:

```bash
sudo useradd --system --user-group --no-create-home --home-dir /opt/dotfit \
    --shell /usr/sbin/nologin dotfit-live
sudo install -d -m 755 /opt/dotfit /opt/dotfit/releases
sudo install -d -m 750 -g dotfit-live /etc/dotfit
sudo install -m 640 -g dotfit-live /dev/null /etc/dotfit/live.env
{ grep -E '^(AZURE_SEARCH_(ENDPOINT|QUERY_KEY)|AZURE_OPENAI_(ENDPOINT|API_KEY|CHAT|EMBEDDING)|DOTFIT_(SERVICE_(MAX|TIMEOUT)|SUPPORT|ASSISTANT|PRICE))' .env
  echo "DOTFIT_SERVICE_API_KEY=$(openssl rand -hex 24)"
} | sudo tee /etc/dotfit/live.env > /dev/null
sudoedit /etc/dotfit/live.env
```

That copies what the runtime needs from dev and generates a new shared secret. In the
editor, set `AZURE_OPENAI_CHAT_DEPLOYMENT` to live's own model deployment, so a smoke
run on dev cannot use up its quota. A Claude deployment's name must start with
`claude`. The release script refuses a `live.env` with the search admin key or with
`DOTFIT_SERVICE_AUTH`.

To release, tag a commit and run the script as yourself. It asks for sudo:

```bash
git tag -a live-2027-01-05 -m "What changed" && git push origin live-2027-01-05
runtime/deploy/release-live.sh live-2027-01-05
```

It tests and builds what the tag holds, installs it under `/opt/dotfit/releases`,
switches to it, and goes back to the previous release if the new one does not answer.
To roll back later, release the earlier tag: it is still installed, so this only
switches. Never move a tag. Each run also refreshes your `dotfit-turn-log` from this
checkout. A release restarts the service: answers in progress get up
to 30 seconds to finish and new questions fail until it is back, so pick a quiet time.

```bash
readlink /opt/dotfit/current         # what is live
dotfit-turn-log --live -n 20         # its traffic; every other option works too
sudo journalctl --namespace=dotfit-live -u dotfit-live -n 50
sudoedit /etc/dotfit/live.env && sudo systemctl restart dotfit-live
```
