# Roadmap — Weir as a product

Direction (owner, 2027-01-02): Weir is a small, self-hosted LLM gateway that accounts for what every request costs (SPEC §0). No deploy for now; the goal is a gateway real clients use locally. This file holds the design of every planned step. SPEC.md stays the source of truth for what is built: a step updates SPEC (and writes its ADR) when it starts, not before.

**Status of every step below: planned, not started** (unless its own line says otherwise).

## Order

A1 + A3 → C1 → A2 → **cleanup + B0** → then C2, B, D, E; the owner picks the next one

**Now: cleanup + B0 (owner, 2027-01-02),** built, waiting for the owner's trial and approval. A1, A3, C1 and A2 are done. Afterwards the owner picks the next step, so the order after it is not fixed.

- A1 + A3 come first so the current gateway can be tried with a real client (Open WebUI, streaming off) before anything new is built.
- **Everything after C1 may be reordered by what real use shows.**
- C1 (completion cap) comes before streaming (A2) because it closes the budget overrun seen in the trial, which the spending limit depends on; streaming then builds on a budget that holds.

## How a step ends (CLAUDE.md)

A step is done only when `scripts/verify.sh full` is green **and** the owner has tried it in a real client or the UI **and** approved it. No next step without that approval.

| Step | Work | Size | Risk | ADR |
|---|---|---|---|---|
| A1 | `/v1/models` compatibility | S | low | — |
| A3 | Open WebUI sample (streaming off) | S | low | — |
| C1 | Completion cap, token budget | M | medium | ADR-0008 |
| A2 | Streaming (SSE) | L | **high** | ADR-0007 |
| C2 | Budget in micro-USD, day or month | L | **high** | new ADR |
| Cleanup | Console without Playground and Chaos | S | low | ADR-0006 update |
| B0 | Weir's own message for provider errors | S | low | — |
| B | Key management: admin write API, Keys screen, 1:N keys | L | medium | new ADR |
| D | Console restructure | L | low–medium | ADR-0006 update |
| E | One-command install with docker compose | M | medium | ADR-0006 update |

---

## A1 — `/v1/models` compatibility

Status: **done** on `feat/open-webui-trial`; tried in Open WebUI and approved by the owner on 2026-12-26.

- Today: `GET /v1/models` returns the tenant's allowed aliases that exist in configuration, `{"object":"list","data":[{"id","object":"model","owned_by":"weir"}]}`. It counts against the tenant's RPM and writes no log row (SPEC §5.1).
- Gap: OpenAI's Model object also has `created` (Unix seconds). Strict clients and SDK types expect it.
- Change: add `created` to every entry. Weir has no creation date for an alias, so the value is a fixed `0` ("unknown"), stable across restarts (a start-time value would make the same alias look new after every restart).
- Test: the models test asserts `created` is an integer on every entry.

## A3 — Open WebUI sample

Status: **done** on `feat/open-webui-trial` (`samples/open-webui/`); tried and approved by the owner on 2026-12-26. What the trial showed is in PROGRESS.md.

- `samples/open-webui/docker-compose.yml` + `samples/open-webui/README.md`.
- **A sample compose file, not an AppHost resource.** Open WebUI is a client, not part of the product; its image is large and would start on every development run on an 18 GB machine; and a separate compose file shows exactly how a real team connects a client (base URL + key), which is what the product needs to prove. It also keeps Open WebUI's own state (users, chats) out of the AppHost's lifecycle.
- Pinned image version (no `:main`), `OPENAI_API_BASE_URL=http://host.docker.internal:5080/v1`, Ollama off, `extra_hosts: host.docker.internal:host-gateway` for Linux.
- **The tenant key is entered by hand** in Open WebUI's admin connection settings and never appears in a file of this repository. Open WebUI stores it, and the chats, in its own volume: that is the client's data, outside Weir's privacy promise (Weir itself still stores no content). The README says so.
- Streaming must be turned off in Open WebUI until A2 (`stream: true` → `400 stream_not_supported`).
- Known effect to watch: Open WebUI's background tasks (title, tags, follow-up suggestions) send extra chat completions with the same key and model, so they spend the tenant's budget too.

## C1 — Completion cap (token budget)

Status: **done**; tried in Open WebUI with a real provider and approved by the owner on 2027-01-01, merged into `main` on 2027-01-02 (PR #11). Design: [ADR-0008](adr/0008-completion-cap.md) (Accepted 2026-12-26). Where it differs from the points below, the ADR wins.

Why: a spending limit is only worth something if a request can't cost more than it reserved. Before C1 a request without `max_completion_tokens` / `max_tokens` reserved 512 tokens but could produce up to the model's maximum output, so `used_tokens` could pass `daily_token_limit` (SPEC §12 "Budget overrun is possible", §13).

1. **First a red test** that shows today's overrun: a tenant with a budget that fits one request at the estimate, a request without a completion limit, a fake provider that (like a real one) produces more completion tokens than the reservation → today `used_tokens` > `daily_token_limit`. The test asserts `used_tokens` ≤ the limit and fails before the fix.
2. **Fixed cap per alias, with a default that doesn't cut normal answers:** 4,096 (owner, 2026-12-26). It never shrinks to fit the remaining budget.
3. **The cap goes upstream only when the client sends no limit.** A limit the client sends is never changed, even above the cap, and the reservation follows it (owner, 2026-12-26). Without one, the reservation's completion part = cap × `n`. Measured 2026-12-26: Groq and Gemini both honour `max_completion_tokens`, and thinking counts against it.
4. **`finish_reason = length` is logged**: the request was cut by the cap (or the client's own limit). New `request_log` column `finish_reason` and the metric `weir.finish_reasons`, so an operator sees whether a cap is too small. The Console doesn't show the column yet: its field list is fixed (SPEC §14.4), so that belongs to a Console step (the same goes for A2c's `streamed`).
5. **The prompt estimate gets a margin.** The trial's overruns came from both parts: every prompt was 71 tokens short, and two of the six went over because of that alone (ADR-0008).
6. **Errors with numbers:** a refused reservation says how many tokens are needed and how many are left; `tenants create` warns when the daily limit is below the cap (owner, 2026-12-26).
7. **General rule: Weir forwards nothing whose token cost it can't estimate** (owner, 2026-12-26). Images, audio, files, tools the provider runs itself, `extra_body` and every unknown field → 400. An allow-list; what passed before and what it cost is listed in ADR-0008.
8. **The claim is honest everywhere** (owner, 2026-12-26): reserved before sending, the answer bounded by the limit sent to the provider, the prompt a measured margin and not a proof, deviations visible in `weir.budget.overruns`. SPEC §0 and §12 say what a deviation can cost at worst.
9. What stays: the reserve / settle / release statements and the token budget.
- Trade-off: a larger cap reserves more per request, so a tenant near its limit is refused earlier; settlement gives the unused part back.
- Touches: `CompletionLimits`, the handler (body rewrite), `GatewayOptions` + validator, the response reader (`finish_reason`), `request_log` + migration, SPEC §5.1, §5.4, §12, §13.

## A2 — Streaming (SSE)

Status: **done**; approved by the owner and merged into `main` on 2027-01-02 (PR #12 and #13). Design: [ADR-0007](adr/0007-streaming-chat-completions.md) (Accepted 2027-01-02). The ADR holds every rule; this section the order and the tests.

| Sub-step | Work | Ends with |
|---|---|---|
| A2.0 | Smoke test against Groq and Gemini: `scripts/stream-smoke.sh` | **Done** (2027-01-02); results in `docs/pricing-sources.md` |
| A2a | Normal streams: SSE parser with `MaxStreamEventBytes`, forwarding, usage, settlement at the end | **Done** (2027-01-02), approved by the owner |
| A2a.1 | Fallback on a provider's 413, streaming or not (found in the A2a trial; not about streaming, but it blocks daily use on Groq's free plan) | **Done** (2027-01-02), approved by the owner |
| A2b | Breaks, timeouts and billing rules; MockProvider streams, for trying them | **Done** (2027-01-02), approved by the owner |
| A2c | `MaxStreamBytes`, `weir.usage.missing`, `streamed` column | **Done** (2027-01-02), approved by the owner |

- **No PR into `main` before A2b is approved** (owner, 2027-01-02): streaming with incomplete billing isn't merged. Met on 2027-01-02.
- A2a also updates the sample README (streaming no longer has to be off in Open WebUI) and SPEC.

**A2a tests** (approved by the owner, 2027-01-02). Written first, all red: today every one of them gets `400 stream_not_supported`. That alone proves little, so the ones marked **M** are also checked by mutation.

Request
1. `Stream_request_asks_the_provider_for_usage_and_keeps_other_stream_options`: `stream_options` absent, `{}`, `include_usage` false and true.
2. `Stream_options_of_the_wrong_type_are_rejected`: not an object, or `include_usage` not a boolean → 400 `invalid_request`, no upstream call.
3. `Stream_call_accepts_an_event_stream_and_asks_for_no_compression`
4. `Stream_without_a_limit_sends_and_reserves_the_alias_cap`

Forwarding

5. `Stream_events_reach_the_client_unchanged_and_in_order`: unknown fields and `delta.reasoning` included, `text/event-stream`, `[DONE]` last.
6. `Stream_events_arrive_before_the_provider_has_finished`
7. `Stream_has_the_weir_headers_but_no_remaining_budget`
8. `Usage_only_chunk_is_dropped_when_the_client_did_not_ask` **M**
9. `Usage_only_chunk_is_forwarded_when_the_client_asked`
10. `Chunk_with_content_and_usage_is_always_forwarded`
11. `Chunk_with_empty_choices_and_no_usage_is_forwarded`

Settlement and log

12. `Repeated_usage_is_settled_once`: Groq's shape, 1,819 and not 3,638. **M**
13. `Growing_usage_settles_the_last_value`: Gemini's shape, 1,153. **M**
14. `Stream_that_only_thinks_settles_total_tokens`: one event, no text, 91.
15. `Stream_without_usage_settles_the_reservation`
16. `Stream_is_settled_and_logged_before_done_is_sent`: one row, with tokens, cost and `finish_reason`. **M**
17. `Stream_across_midnight_settles_on_the_reservation_day`
18. `Stream_content_is_never_logged`

Before the stream starts, and time

19. `Stream_falls_back_on_primary_429`
20. `Stream_rejected_by_the_provider_returns_a_json_error`
21. `Stream_over_budget_returns_json_429_without_an_upstream_call`
22. `Stream_longer_than_the_attempt_and_overall_timeouts_is_not_cut`
23. `Stream_holds_its_concurrency_slot_until_it_ends`

Safety net until A2b

24. `Broken_stream_settles_the_reservation_and_leaves_nothing_reserved`: upstream reset and client disconnect. **M**
25. `Event_over_the_size_limit_ends_the_stream_and_settles_the_reservation`: `MaxStreamEventBytes`, after the first event; as the first event → `502 upstream_invalid_response`, no fallback.

SSE parser (unit)

26. LF and CRLF; an event split across reads, also inside a UTF-8 character; several events in one read; `data:` without a space; comment lines; a last event without a blank line after it; an event over the limit is refused without buffering more than the limit.

Two existing tests expect `stream_not_supported` and change: `Streaming_request_returns_400_stream_not_supported` and a case in `BudgetEnforcementTests`.

Added while building: a malformed usage doesn't replace an earlier one; `finish_reason` over several choices; a 2xx without a usable first event → 502; no first event within the attempt timeout; `Content_in_a_broken_chunk_header_is_never_logged` (.NET quotes the broken line in its exception, also without streaming).

**How A2a handled what A2b has changed since:** a 2xx that failed before its first event was a `502 upstream_invalid_response` without fallback, as without streaming. A break after the first event ended the stream without `[DONE]`, settled the reservation and was logged with status 200 and `upstream_unavailable` or `upstream_invalid_response`; a client that left got 499 / `client_disconnected`.

**A2b tests** (2027-01-02, written before the code). "Today" is the state before A2b: all red then unless marked. **M** = also checked by mutation (17 mutations, all caught in the end).

Before the first event: fallback (ADR-0007, point 12)

1. `First_event_error_settles_the_first_reservation_and_falls_back_with_a_new_one` (owner): both amounts are in `used_tokens`, `attempts` is 2, one log row. **M**
2. `First_event_error_returns_429_when_the_second_reservation_does_not_fit` (owner): `budget_exceeded`, the secondary isn't called, the first reservation stays settled, nothing stays reserved.
3. `First_event_error_on_the_last_target_returns_502_upstream_unavailable`: the provider's text isn't in it.
4. `Stream_that_ends_or_breaks_before_its_first_event_falls_back`: end of the stream, `[DONE]`, reset; `Stream_that_sends_no_first_event_falls_back_after_the_attempt_timeout`.
5. `Failure_before_the_first_event_counts_as_a_breaker_failure`; not an event stream, no JSON or too large stays `502 upstream_invalid_response` without fallback and doesn't count (green today).
6. Unit: the decision table, `weir.fallback.reason` and `error.type` for these failures.

A finished answer (point 8)

7. `Finished_answer_is_settled_at_its_usage_when_the_connection_ends_before_done`: end, reset, error event, silence. The client gets `[DONE]`, the row is a normal 200. **M**
8. `Finished_answer_is_settled_at_its_usage_when_the_client_leaves_before_done`
9. `Usage_without_finish_reason_does_not_finish_the_answer`: Gemini's shape, cut in the middle → at least the reservation. **M**
10. `Usage_before_the_last_finish_reason_does_not_finish_the_answer`: the number came too early → at least the reservation.
11. `Answer_with_several_choices_is_finished_only_when_all_have_a_finish_reason`: `n` = 2, one finished → at least the reservation; both → the usage. **M**

A broken answer (points 9, 10 and 13)

12. `Broken_stream_settles_the_largest_of_reservation_last_usage_and_counted_output`: each of the three once the largest. **M**
13. `Stream_without_usage_settles_the_larger_of_reservation_and_counted_output`: with `[DONE]`.
14. Unit: what is counted (`content`, `reasoning` / `reasoning_content`, `refusal`, tool-call names and arguments, all choices), and text that isn't valid UTF-16.
15. `Bill_of_a_broken_stream_above_its_reservation_is_an_overrun`: `weir.budget.overruns`.
16. `Break_after_the_first_event_ends_with_stream_interrupted_and_without_done`: reset, end, no JSON, an error event, an event over the limit. No fallback; the row keeps 200 with `stream_interrupted`; settled and logged before the client sees the event (`Broken_stream_is_settled_and_logged_before_the_last_event_is_sent`, added after a mutation of the order survived). **M**
17. `Provider_error_event_is_never_forwarded`: an organization id in its text doesn't reach the client; also as `event: error` without a top-level `error`. **M**

Time (limits table)

18. `Silent_stream_is_cut_after_the_idle_timeout`. Comments don't count as an event.
19. `Stream_with_regular_events_is_not_cut_by_the_idle_timeout` (green today). **M**: a timer that isn't reset turns it red.
20. `Endless_stream_is_cut_after_the_maximum_time`
21. `Client_that_stops_reading_is_cut_after_the_maximum_time`: its slot is free again, the breaker doesn't count it.
22. Unit: both settings must be positive, and the maximum larger than the idle time; shipped values 30 and 600.

Client and breaker (points 11 and 14)

23. `Client_disconnect_cancels_the_upstream_stream`: real handler; log row 499 / `client_disconnected`, the reservation settled. Once while Weir waits for the provider, once while it waits for the client.
24. `Break_after_the_first_event_counts_as_a_breaker_failure`; `Client_disconnect_and_an_event_over_the_limit_do_not_count_as_breaker_failures` (green today). **M**

MockProvider (a development tool, for trying A2b by hand)

25. `Mock_streams_the_answer_word_by_word_with_usage_when_asked`, `Mock_stream_break_mode_drops_the_connection_in_the_middle`, `Mock_stream_silence_mode_stops_in_the_middle_and_keeps_the_connection`. The two modes answer a request without `stream` like `ok`.
26. The gateway's `/admin/chaos/mode` knows the two modes; the Console's Chaos tab showed them as two more buttons until it was removed (2027-01-02).

A2a tests that change because their interim behaviour ends: the breaks in `StreamSettlementTests` (last event, error code), the two first-event cases that now fall back, and `Stream_that_sends_no_first_event_is_cut_by_the_attempt_timeout`.

Decided while writing the list, within ADR-0007:
- **A finished answer that loses its connection is a success.** The client gets `[DONE]` from Weir, the log row has no error, the breaker counts nothing. If the client left first, the row is still a 200: the whole answer was produced and its price is known.
- **`.NET` may read on for up to 2 s or 1 MiB after a half-read response is disposed** (from the A2a reviews). The streaming client's handler gets small limits instead (1 KiB, 250 ms), enough to reuse the connection after a normal end.
- **`event: error` marks an error event, whatever its data looks like.** A chunk without `choices` stays part of the answer: neither provider sends one, and ending a paid answer over an unknown extra event would cost more than it protects.
- **The maximum time counts as the provider's failure only while Weir waits for the provider,** not while it waits for a client that reads slowly. Otherwise a client could open the breaker for everyone.

Added after the code and security reviews (2027-01-02):
- `Break_of_a_stream_whose_client_was_slow_does_not_count_as_a_breaker_failure`: once Weir has waited for the client for more than `StreamIdleSeconds` in all, a break proves nothing against the provider. **M**
- `Break_that_comes_after_the_circuit_opened_does_not_keep_it_open`: a break is reported only while the circuit is closed. **M**
- `Text_that_is_not_valid_utf8_is_counted_by_its_length`: reading such a string throws in .NET.
- Accepted: three broken streams on an otherwise quiet provider open its circuit for everyone, like three timeouts would (SPEC §12).

**A2c tests** (2027-01-02, written before the code). All red before the code unless marked. **M** = also checked by mutation.

Total size (`MaxStreamBytes`, ADR-0007 limits table, points 8, 10, 13 and 14)

1. Unit, `SseReader`: a stream exactly as large as the limit ends normally; one byte more is refused, after every event that fits was handed out; comments count; never more than one byte beyond the limit is read.
2. `Stream_over_the_total_size_limit_is_cut_and_settled`: the events that fit reach the client, then `stream_interrupted`; no fallback; the row keeps 200. **M**
3. `Finished_answer_over_the_total_size_limit_is_settled_at_its_usage`: the limit is reached between the last usage and `[DONE]` → a normal end.
4. `Stream_over_the_total_size_limit_does_not_count_as_a_breaker_failure`. **M**
5. `Stream_over_the_total_size_limit_before_its_first_event_returns_502_without_fallback`: only comments; `upstream_invalid_response`, the reservation settled, like a first event that is too large.
6. Unit: the setting must be positive and not below `MaxStreamEventBytes`; shipped value 64 MiB.

Missing usage (point 9)

7. `Whole_stream_without_usage_is_counted_by_provider`: `weir.usage.missing`, also when the usage is malformed. **M**
8. `Stream_with_usage_or_a_broken_one_is_not_counted_as_missing_usage` (green before the code). **M**

Log (point 15)

9. `Log_row_says_whether_the_request_asked_for_a_stream`: on all three ways a row is written (settle, release, plain insert), for a broken stream and for a client that left. **M**
10. The schema test knows the column.

Decided while building, within ADR-0007:
- **`MaxStreamBytes` counts what the provider sends,** comments and framing included, also before the first event. Events alone would leave a provider that only sends comments uncounted.
- **`streamed` is what the request asked for** (approved by the owner, 2027-01-02), not whether a stream began: a Stop before the first event costs the full reservation too, and the status already tells how far a request got.
- **`streamed` is null in older rows,** like `finish_reason` and `trace_id`: streams were logged without it since A2a, and `false` would be wrong for them.

Ideas that came up, not built:
- **Missing usage without streaming isn't counted.** Such an answer is settled at the estimate (`usage_estimated`), but `weir.usage.missing` is defined for streams only (ADR-0007, point 9).
- **A provider's name in an alias may differ in case from its name under `Providers`.** Everything accepts that except `ProviderCircuits`, which then always sees a closed circuit, so a late break is reported although the circuit is open (point 14). Found by reading, not tested.

Found while building and fixed in a commit of its own (owner, 2027-01-02): the first calls to a provider that arrived together could end as a 500, because its circuit was built twice (since A2b). `First_calls_to_a_provider_that_arrive_together_share_one_circuit`.

## C2 — Budget in micro-USD, per day or month

Status: planned, not started. New ADR at the start of the step.

- **Unit: integer micro-USD** (`bigint`, 1 USD = 1,000,000). No floats anywhere in budget arithmetic.
- **Prices** as integer micro-USD per 1M tokens (`$0.17 / 1M` = 170,000). Cost = ceil(tokens × price / 1,000,000), computed without overflow (numeric / `Int128`), saturating. Rounding up errs toward over-counting by at most 1 µUSD per attempt, and is deterministic so tests can compute exact fits.
- **Reserve** = estimated prompt tokens × the highest input price among the alias's targets + completion budget (C1's cap × `n`) × the highest output price among them. The maximum, because a released reservation is handed on to the next target (ADR-0003), so it must cover whichever target serves. Re-reservation after a billed attempt uses the same rule.
- **`service_tier` changes the price per token, not the tokens** (OpenAI, Groq). It is allowed today because the budget counts tokens; with a money budget it has to be refused, fixed or priced.
- **Settle** = actual tokens × the serving target's price; an attempt billed at the estimate costs estimate × that target's price.
- **Every alias target must have a price** (startup validation); `0` is allowed (MockProvider). Without a price a money limit can't be enforced.
- **Price snapshot in `request_log`**: `cost_micros` (the charge, all attempts) + the final target's input and output price at request time. Prices still come from configuration and change with a restart.
- **One period per tenant: `day` or `month`** (UTC). `tenants.budget_limit_micros` + `budget_period`; `daily_usage` becomes a usage row per `(tenant_id, period_start)` with `used_micros` / `reserved_micros`. The reservation remembers its `period_start`, exactly as it remembers its day today (SPEC §5.4). `Retry-After` on `budget_exceeded` points to the next period start. Day and month limits together are out of scope for now.
- **The budget header carries its unit in its name** (e.g. `x-weir-budget-remaining-usd`; the exact name and format are fixed in the ADR). `x-weir-budget-remaining` (tokens) goes away: a public API change, written in SPEC §5.1.
- Mechanism unchanged: one-statement conditional upsert, settle / release + log row in one statement, no cancellation once sent, `numeric` comparison (ADR-0002).
- Existing local tenants: migration gives them a default limit (e.g. $1 per day); there is no production data.
- Impact: `BudgetStore` (all three statements), `PriceList`, `GatewayOptionsValidator`, the handler, the 400 pre-check (estimate over the limit), CLI arguments, `/admin/tenants`, Console (Tenants, budget bars), `scripts/seed-console.sh`, `scripts/demo.sh`.
- Test risk: ~8 .NET test files + `Infrastructure/BudgetGateway`, 6 Console files, 3 scripts. Criteria 7, 8, 9 and 12b change unit. Criterion 8 (concurrency) must compute the exact fit with the app's own cost function.

## Cleanup — Console without Playground and Chaos

Status: **built** on `chore/console-cleanup-provider-errors` (2027-01-02), waiting for the owner's trial.

- Both screens are gone with their menu entries, components and tests, and so is `chaosEnabled` in `/admin/info`, which only they used.
- MockProvider and its modes stay for development, scripts and the smoke test. `/admin/chaos/mode` stays too, but answers 404 in the `Production` environment even when targets are configured.
- The Playwright smoke test sends its requests itself and switches `mock` through `/admin/chaos/mode`; what it checks on Requests is the same as before (SPEC C12).

## B0 — Provider error messages don't reach the client as they are

Status: **built** on `chore/console-cleanup-provider-errors` (2027-01-02), waiting for the owner's trial. Added 2026-12-26 after the Open WebUI trial.

- Before: a provider 4xx that means "the request itself is invalid" was passed through with the provider's body unchanged. In the trial Groq's `413 Request too large` reached the chat window with **the operator's Groq organization id and a billing link** in its message. A key holder should learn neither: they get a key and a base URL, not a view of the operator's provider account (SPEC §0).
- Now: the provider's status code and `Retry-After`, with `upstream_client_error` and a fixed message, one for 413 and one for every other 4xx (SPEC §5.1).
- **Nothing of the provider's error is kept,** its `code` and `param` neither (owner: a fixed message and code). An allow-list of known codes, such as `context_length_exceeded`, is the option if a real client needs one.
- **Nothing of it is logged either.** The log has the provider and the status, as before. The price: nobody sees why a provider refused a request (SPEC §12).
- **Found on the way:** a 200 whose body is an error was passed on as an answer, text included. It is a `502 upstream_invalid_response` now, settled at the estimate as before, like a 2xx that isn't JSON.
- Separate from the Kestrel `BadHttpRequestException` mapping in E: that one is about requests Weir can't read.

## B — Key management

Status: planned, not started. New ADR at the start of the step.

- **1:N keys per tenant.** New table `api_keys(id, tenant_id, key_hash, key_prefix, label, created_at, revoked_at)`; `tenants.key_hash` / `key_prefix` move there in a migration that keeps existing keys working. `request_log.api_key_id` records which key was used. Budget, RPM and aliases stay on the tenant.
- **In the UI only a Rotate flow**, no free-form key list: "Rotate" creates a new key (shown once), the old one keeps working until the operator revokes it. Two valid keys at once is what makes rotation without downtime possible. Automatic rotation is out of scope (SPEC §0).
- **Admin write API** (admin key only, bearer header, so no CSRF surface): `POST /admin/tenants` (name, limit, RPM, aliases → returns the key once), `PATCH /admin/tenants/{id}` (limit, RPM, aliases), activate / deactivate, `POST /admin/tenants/{id}/keys` (rotate), `DELETE /admin/tenants/{id}/keys/{keyId}` (revoke). A response that carries a key has `Cache-Control: no-store`; the key is never logged. Aliases validated against configuration, limits positive, names unique.
- **Console Keys screen**: create (key shown once, copy button, kept only in React state), edit limit / RPM / aliases, deactivate, rotate.
- **Changes take effect at once**: deactivate / revoke evicts the tenant cache entry in the same process (single replica) instead of waiting up to 60 s; the RPM limiter partition is keyed by (tenant, rpm), so a changed limit applies without a restart.
- The CLI stays (bootstrap, scripts) and uses the same code.
- Risk: the authentication path and the key migration. security-reviewer before commit.

## D — Console restructure

Status: planned, not started.

- **Overview**: today's and this month's spend, the keys (tenants) that spend most, error rate (5xx and upstream errors over all requests). One aggregate admin endpoint; a global time-range query needs an index on `request_log(created_at)` (today only `(tenant_id, created_at)`).
- **Keys** (from B), **Requests** (as today).
- **Providers**: the real circuit-breaker state per provider (Polly's breaker state provider on each pipeline — the API is checked in the docs at implementation time) and which provider took the traffic over the last N minutes (from `request_log`).
- Chaos and Playground are not part of it any more: both screens were removed on 2027-01-02. **Open:** the plan had the Playground come back as "Test this key" in the key detail; the owner decides when D starts.

## E — One-command install with docker compose

Status: planned, not started.

- `docker compose up` starts gateway + PostgreSQL + Console.
- Gateway: multi-stage Dockerfile, non-root. **The Console is built statically and served by the gateway** (one origin, no proxy, no CORS); that needs a Content-Security-Policy and an ADR-0006 update (it assumed a Vite dev server).
- PostgreSQL with a named volume; migrations at startup (single replica).
- Secrets: `scripts/install.sh` writes a `.env` with a random database password and admin key (`chmod 600`); the operator adds provider keys there. The repository never contains it.
- Published on `127.0.0.1` by default; exposing it on a network is the operator's explicit choice, documented with its consequences.
- Also in this step (open questions in PROGRESS.md): a Kestrel `BadHttpRequestException` other than 408 → 400 `invalid_request` instead of 500; likewise raw invalid UTF-8 in the body (e.g. byte `0xFF` in `model` or in a property name), which is a 500 `internal_error` today: `Utf8JsonReader` only notices it when the string is read, with an `InvalidOperationException` (no budget effect, it fails before the reservation); a partial index for `/admin/requests?outcome=<code>` (`(id) WHERE error_code IS NOT NULL`); `HostOptions.ShutdownTimeout` ≥ 65 s; readiness that tolerates a slow database.

## Known and accepted for now

- **The prompt formula is frozen** (owner, 2027-01-01). No new kinds of text are measured. It is looked at again when `weir.budget.overruns` shows something in real traffic (ADR-0008).
- **`$ref` in schemas is refused** (owner, 2027-01-01). Nested Pydantic models produce `$ref`, so a client that sends their schemas as they are gets a 400 that says why and what to do. Option when a real client gets stuck on it: resolve the references and count what they expand to (ADR-0008).
- **Tool definitions are over-reserved about 5 times** (Open WebUI trial, 2026-12-26). `tools` count by their UTF-8 bytes (SPEC §5.4), so a chat with Open WebUI's built-in tools reserved ~41,900 tokens where Groq counted 8,504. Owner's decision (2026-12-26): it stays, because it errs in the safe direction: the limit holds, and settlement gives the difference back. The price is that a tenant with a small daily limit gets 400 for every chat with tools. Option when it hurts: count the JSON with the tokenizer, like text.

## Before keys go to people the operator doesn't trust

- **Count with Gemini's tokenizer too** (owner, 2027-01-01): take the larger of Weir's count and Gemma's. It closes the known gaps of the prompt margin on Gemini: rare languages, long mixed punctuation, and text crafted against the margin (up to 6.7 times its share). Needs a vocabulary file of about 5 MB with a licence of its own, and a check that `Microsoft.ML.Tokenizers` reads it (ADR-0008).

## Cancelled (2026-12-26)

- Public chaos demo page and the MockProvider hardening it needed (SPEC §4).
- Infrastructure as code (Bicep) and the hosted deploy (ADR-0005, deferred).
