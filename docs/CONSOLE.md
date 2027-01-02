# Weir Console

The operator console (SPEC §14): React + Vite under the AppHost on `http://localhost:5070`, with two screens, Requests
and Tenants. It only reads, from the gateway's `/admin/*` with the admin key. It sends no chat requests and switches
nothing.

## Open it

```sh
dotnet run --project src/Weir.AppHost
dotnet dnx --yes aspire.cli@17.0.2 -- secret get Parameters:admin-api-key \
  --environment Production --apphost src/Weir.AppHost/Weir.AppHost.csproj 2>/dev/null | tr -d '\n' | pbcopy
```

`aspire secret get` writes the value to both stdout and stderr, so `2>/dev/null` keeps it off the screen; the key goes
to the clipboard. Rotate it with `aspire secret delete Parameters:admin-api-key` (same options) and an AppHost restart.

Paste the key on `http://localhost:5070`. It stays in the tab's `sessionStorage` and is gone when the tab closes.

## Seed realistic data (`scripts/seed-console.sh`)

A fresh database shows empty bars. The seed script creates tenants whose budgets cover every state of the Tenants
screen, for a look around or for screenshots:

| Tenant | Daily limit | Filled to | Bar |
|---|---|---|---|
| `support-bot` | 3,000 | ~30 % | green |
| `docs-search` | 2,000 | ~85 % | amber (≥ 80 %) |
| `nightly-batch` | 900 | 100 %, 0 left | red |
| `eval-runner` (only with `--inflight`) | 4,000 | ~15 % + requests in flight | green, with a hatched reserved segment |

```sh
# AppHost running in another terminal
scripts/seed-console.sh                  # the three budget states
scripts/seed-console.sh --inflight       # + reserved tokens, held for 40 s
scripts/seed-console.sh --inflight --hold 90
```

How it works:

- **Real traffic, nothing faked.** The budgets fill through `POST /v1/chat/completions` to the `mock` alias
  (MockProvider), so every token is reserved, settled and logged like any request: the Requests screen shows the same
  rows, each with its trace. No real provider is called.
- **Small limits.** MockProvider bills a fixed 30 tokens per request, so a few thousand tokens take a few dozen requests
  (about 110 in all, under the gateway's 300 per minute per IP). The script stops on `x-weir-budget-remaining`, so the
  percentages land exactly.
- **`nightly-batch` down to 0.** A request reserves about 110 tokens for its prompt (SPEC §5.4) and MockProvider bills
  30, so ordinary requests are refused before the budget is empty. The rest goes to two requests whose client leaves
  while MockProvider is `slow`: they are settled at their estimate and show up as `499 client_disconnected`.
- **`--inflight`.** Switches MockProvider (`mock`, target a) to `slow` (5 s per request) and runs 3 workers on
  `eval-runner` that send the next request as soon as one returns, with `max_tokens` 400, so about 1,600 tokens stay
  reserved for the whole hold. Open the Tenants tab when the script says so. Each completed slow request bills 30
  tokens, so `eval-runner`'s used share creeps up during the hold (from 15 % to about 30 % in 40 s).
- **MockProvider goes back to `ok`** at the end, on an error and on Ctrl+C. Ctrl+C during the hold stops the workers;
  their open requests are client disconnects after the body went upstream, so the gateway settles each at its
  estimate (SPEC §5.4, AC 15b): about 1,600 tokens move from reserved to used on `eval-runner`, and the Requests
  screen shows three `499 client_disconnected` rows with estimated usage. Letting the hold run out avoids that.
- **Reruns.** Tenant names stay taken after deactivation, so a rerun first deactivates the active tenants of earlier
  runs (exact names `support-bot`, `support-bot-2`, …) and creates the next free names (`support-bot-2`, …). Tenants
  of your own, or left by `scripts/demo.sh`, are not touched: deactivate them with `tenants deactivate --name <name>`
  for a clean screenshot. Inactive tenants are hidden on the Tenants screen until you click "Show inactive (N)".
- **No secret is printed.** It reads the database password and the MockProvider control token from the AppHost's
  secrets; tenant keys stay in shell variables and reach curl through stdin.

Budgets reset at UTC midnight; run the script again on another day.

## See a fallback or an error on Requests

Requests come from a client (Open WebUI, curl), and MockProvider's modes are switched with the admin key through
`/admin/chaos/mode`. That endpoint exists under the AppHost; in production it answers 404 (SPEC §14.4). No real
provider is called below.

Create a tenant with both local aliases. Names stay taken after deactivation, so this one carries the time:

```sh
TENANT="try-$(date +%s)"
PGPW="$(dotnet dnx --yes aspire.cli@17.0.2 -- secret get Parameters:postgres-password \
  --environment Production --apphost src/Weir.AppHost/Weir.AppHost.csproj 2>/dev/null)"
KEY="$(ConnectionStrings__weir="Host=localhost;Port=55432;Database=weir;Username=postgres;Password=$PGPW" \
  dotnet run -v q --project src/Weir.Gateway -- tenants create --name "$TENANT" --daily-limit 200000 --rpm 60 \
  --aliases mock,local-fallback)"
```

Two helpers:

- `mode <mode> [a|b]` switches a MockProvider: `a` (default) is `mock`, `b` is `mock-b`. Modes: `ok`, `rate_limited`,
  `server_error`, `slow`, `hang`, `stream_break`, `stream_silence`.
- `ask <alias> [true]` sends a request to `mock` or `local-fallback`; `true` asks for a stream.

```sh
ADMIN_KEY="$(dotnet dnx --yes aspire.cli@17.0.2 -- secret get Parameters:admin-api-key \
  --environment Production --apphost src/Weir.AppHost/Weir.AppHost.csproj 2>/dev/null)"

mode() {
  printf 'Authorization: Bearer %s\n' "$ADMIN_KEY" | curl -sS -H @- -o /dev/null -w '%{http_code}\n' \
    http://localhost:5080/admin/chaos/mode -d "{\"mode\":\"$1\",\"target\":\"${2:-a}\"}"
}
ask() {
  printf 'Authorization: Bearer %s\n' "$KEY" | curl -sSi -H @- -H 'Content-Type: application/json' \
    http://localhost:5080/v1/chat/completions \
    -d "{\"model\":\"$1\",\"stream\":${2:-false},\"max_tokens\":50,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}"
}
```

- **Served:** `ask mock`.
- **Fallback:** `mode server_error`, then `ask local-fallback`: `mock-b` answers after 2 attempts, and the row says
  `fallback`.
- **502:** in the same mode, `ask mock` (no second target).
- **A broken stream:** `mode stream_break`, then `ask mock true`. Its row is a 200 with `stream_interrupted`.
- **A 503 `upstream_circuit_open` instead:** several failures within 30 s opened `mock`'s circuit (right after an e2e run,
  for example). Wait 30 s and try again.
- **Afterwards:** `mode ok`, and `tenants deactivate --name "$TENANT"` (same connection string as above).

## End-to-end smoke test (`scripts/verify.sh e2e`)

One Playwright test (Chromium, headless) walks C12 through the real Console (SPEC §14.9): admin key → a `mock` request →
its row on Requests → `mock` to `server_error` → a `local-fallback` request → its row: `fallback`, 2 attempts, `mock-b`
→ `mock` back to `ok`. The test sends the requests itself, with the tenant key, and switches the mode through
`/admin/chaos/mode`; the page stays on Requests, so the rows arrive by polling. Local only, not in CI.

```sh
# AppHost running in another terminal
scripts/verify.sh e2e
```

- **What the script does.** Checks that the gateway (`/health/ready`) and the Console answer, installs Playwright's
  headless Chromium once per Playwright version (`~/Library/Caches/ms-playwright`), reads the admin key and the database
  password from the AppHost's secrets, creates a tenant `e2e-<UTC timestamp>` with the aliases `mock` and
  `local-fallback` only (no real provider is reachable) and deactivates it on exit. The keys reach the test as
  `WEIR_E2E_*` environment variables; nothing is printed.
- **MockProviders.** Before and after the test (also when it fails) both are set to `ok` through `/admin/chaos/mode`.
- **Circuit breaker.** Each run leaves one failure on `mock`. Before the test, a probe sends one `mock` request: if
  `mock`'s breaker is open (left by a chaos session or a script), the gateway answers 503 `upstream_circuit_open` and the
  test waits `Retry-After` (30 s) once before probing again. The probe also keeps the run's failure share on `mock` at
  one in three, under the breaker's 0.5, so back-to-back runs don't open it.
  - **This depends on the breaker settings** (`Weir:CircuitBreaker` in the gateway's `appsettings.json`: `FailureRatio`
    0.5, `MinimumThroughput` 5, `SamplingSeconds` 30, `BreakSeconds` 30) and on the test's 60 s timeout, hooks
    included. A run makes three `mock` calls (probe, the served `mock` request, the failing first attempt of `local-fallback`);
    only the last fails, so the breaker can open only at the end of a run.
  - `FailureRatio` at or below 1/3 (or `MinimumThroughput` at or below 3 with it): back-to-back runs open the breaker
    again. Still green, but each next run waits `BreakSeconds` in the probe; add a served `mock` call to the test.
  - `BreakSeconds` above ~55 s: the wait no longer fits the timeout and the run fails. Raise `timeout` in
    `playwright.config.ts` with it.
  - Adding or removing a `mock` call in the test changes the one-in-three share: recount it.
- **Failures.** Screenshot and `error-context.md` land in `src/Weir.Console/test-results/` (gitignored). A failed
  `expect()` makes Playwright write an accessibility snapshot of the page, which includes the value of password fields
  (the admin key), and no option turns it off. The script therefore replaces both keys with `[REDACTED]` in every
  artifact on every exit (Ctrl+C included) and deletes the folder if a key is still found or the search fails. The
  test's console output goes through the same filter (a failed request or `fill()` can print its arguments). No trace,
  video or HTML report is written: they record the keys. `CONSOLE_URL` / `GATEWAY_URL` must be localhost.
- **Running it by hand** (`npm run test:e2e` in `src/Weir.Console`) needs the same `WEIR_E2E_ADMIN_KEY`,
  `WEIR_E2E_TENANT_KEY` and `WEIR_E2E_TENANT_NAME`; without the script nothing redacts the artifacts.

## Colors

Request outcome badges and budget bars use different rules (SPEC §14.7). A budget bar is a fill gauge: green below
80 %, amber from 80 %, red once nothing is left. A `429 budget_exceeded` badge on the Requests screen stays amber: an
expected refusal, not a failure. The amber bar fill is `--color-warning-fill` (brighter than the amber text color,
3.4:1 on the bar's track); text stays in `--color-warning-fg`, which passes WCAG AA.
