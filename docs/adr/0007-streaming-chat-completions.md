# ADR-0007: Streaming chat completions (SSE) without giving up the budget guarantees

Status: Accepted (2027-01-02) · Date: 2026-12-26

## Context

- Weir is a product used by real clients (SPEC §0). Chat UIs (Open WebUI), editors and most SDK examples send `stream: true`. Today that is `400 stream_not_supported` (SPEC §5.1), so they can't use Weir without changing their settings.
- Everything in the attempt loop assumes a buffered response: status and body are read under the attempt timeout (`Timeouts.AttemptSeconds`, 30 s) and the overall deadline (`OverallSeconds`, 60 s), the body is capped at `MaxResponseBodyBytes` (4 MiB), and `usage` is read from the complete body before settling (SPEC §5.1, §5.4, §5.5).
- With streaming, bytes reach the client before the provider has finished, and before anybody knows what the answer costs.
- ADR-0002: reserve once, settle or release on the reservation's own day, one log row per request. ADR-0003: never under-count a call the provider may have billed. ADR-0008: every request goes upstream with a completion limit, and the reservation covers prompt + limit × `n`.

## Measurements (2027-01-02)

`scripts/stream-smoke.sh`, eight direct requests. Full table: `docs/pricing-sources.md`.

| | Groq (`gpt-oss-20b`, `gpt-oss-120b`) | Gemini (`gemini-3.5-flash-lite`) |
|---|---|---|
| Usage with `include_usage` | The same numbers three times in two chunks: `usage` and `x_groq.usage` on the chunk with `finish_reason`, then `usage` on a chunk with empty `choices` | `usage` on **every** chunk, growing, together with content; never a chunk with empty `choices` |
| Usage without `include_usage` | Still there, on the chunk with `finish_reason` | **None at all** |
| Thinking in usage | Inside `completion_tokens` | Only in `total_tokens`, and already in the first chunk |
| Thinking in the stream | As text, in `delta.reasoning` | Not visible |
| `max_completion_tokens` | Holds (60 of 60, 4,096 of 4,096), `finish_reason: length` | Holds (56 of 60, all of it thinking, empty answer), `finish_reason: length` |
| First event after sending | 106 to 276 ms | 402 to 3,946 ms; it waits for the thinking to end, and the headers wait with it |
| Longest wait between events | 307 ms | 252 ms |
| Bytes per output token | 257 to 290 (about one event per token) | 6 to 17 |
| Largest event | 775 bytes | 8,795 bytes (the thought signature) |
| Speed, whole request | 648 to 948 tokens/s on answers over 1,000 tokens | 317 to 483 tokens/s |

Not measured: an error inside a stream, what a provider bills for a cancelled stream, and a compressed stream (the script asked for none).

## Decision

### Request

1. **`stream: true` is accepted.** The request is validated, estimated, capped and reserved exactly as without streaming. Every refusal before the response starts is an ordinary JSON error with its own status.
2. **Weir always sends `stream_options.include_usage: true` upstream**, whatever the client sent. Gemini reports no usage without it. The client's other `stream_options` stay as they are. `stream_options` that isn't an object, or an `include_usage` that isn't a boolean, is a 400.
3. **Streaming calls send `Accept: text/event-stream` and don't ask for compression.** A compressing provider or proxy can hold events back, and compressed streams weren't measured.

### What the client receives

4. **Chunks go to the client unchanged and in order, as they arrive**, with one exception: if the client didn't ask for usage, **a chunk that has an empty `choices` list and a `usage` object is dropped**. Nothing else is dropped or edited.
   - On Gemini usage sits on the same chunks as the content, so those chunks are forwarded with it. A client that didn't ask for usage may therefore see some. Groq's chunk with `finish_reason` does the same.
   - A chunk with empty `choices` but no usage is forwarded.
5. **Headers.** `x-weir-provider`, `x-weir-model`, `x-weir-attempts` and `x-weir-request-id` as today. `x-weir-budget-remaining` is **not** sent on streams: it is only known after settlement, and clients don't reliably support HTTP trailers.
6. **Weir settles before it writes `[DONE]`.** When the client sees the end, the unused part of its reservation is free again and the log row exists.

### Usage and settlement

7. **Usage is cumulative: the last valid `usage` counts, and values are never added up.** Adding would charge Groq's answers twice and Gemini's many times over. The amount follows SPEC §5.4's rule, unchanged: max(`total_tokens`, `prompt_tokens` + `completion_tokens`). `usage: null` or a malformed `usage` doesn't replace an earlier valid one. Only the top-level `usage` is read: both providers fill it, so `x_groq.usage` isn't needed.
8. **The answer is complete** when `[DONE]` arrives, or when both of these hold (owner, 2027-01-02):
   - **every** choice has its `finish_reason`: all `n` the request asked for, so a choice that never appeared counts as unfinished;
   - a valid `usage` came with the last `finish_reason` or after it.

   **Usage alone is never enough**: Gemini sends it on every chunk, so an early one says nothing about the end. A complete answer with usage is settled at that usage, even if the connection ends before `[DONE]`: some clients hang up at `finish_reason`, and the final number is already known then.
9. **Complete, but without any usage:** settled like a broken stream (point 10). Counted per provider in a new metric, `weir.usage.missing`.
10. **A broken stream is settled, never released** (ADR-0003), at

    **max(reservation, last usage seen, prompt estimate + output counted so far)**, with `usage_estimated = true`.

    - It covers an upstream reset, an idle or maximum timeout, a client disconnect, shutdown, an exceeded size limit, an error event and a bug in Weir.
    - The reservation is normally the largest of the three. The other two matter when a prompt costs more than its margin, or when a provider ignores the limit.
    - *Counted* is the text in `delta.content`, `delta.reasoning` / `reasoning_content`, `delta.refusal` and tool-call names and arguments. Each piece is counted on its own with the local tokenizer and then forgotten: nothing is collected, nothing is logged. Hidden thinking can't be counted; Gemini's is in the last usage seen.
11. **When the client disconnects, the upstream call is cancelled at once.**

### Fallback

12. **The response is committed at the first usable event, not at the provider's 200.** Usable means: a `data` line with a JSON object that isn't an error. Only then does Weir send its status and headers. Until then the client has received nothing, so a failure can still fall back or become an ordinary JSON error. **After that there is no fallback.**

| Before the first usable event | Next | Reservation | Breaker failure |
|---|---|---|---|
| No status, or a non-2xx status | SPEC §5.5's table, unchanged | unchanged | unchanged |
| **200, then the first event is an error** | **Fallback**; after the last target `502 upstream_unavailable` | **Settled** in full; the next target needs a new reservation | yes |
| 200, then a reset, the attempt timeout, the end of the stream or `[DONE]` | the same | the same | yes |
| 200, but not an event stream, or the first `data` isn't a JSON object or is larger than `MaxStreamEventBytes` | `502 upstream_invalid_response`, no fallback (as today) | Settled in full | no |

   - **Why fall back:** the provider says itself that there will be no answer, and the client has seen nothing. It is the same situation as a timeout before the status, which falls back today.
   - **Why settle:** a 200 means the provider accepted the request and may have processed the prompt. ADR-0003 releases only when billing is impossible. A 5xx status is released because it says the work wasn't done; a 200 followed by an error doesn't say that.
   - **The price:** the tenant pays the whole reservation for a failed attempt, and a fallback needs a second one. If that doesn't fit, the request ends with `429 budget_exceeded` (ADR-0003).
   - The error's `code` isn't interpreted: no such event has been measured. If real ones turn out to be plain rate limits, releasing those can be reconsidered.
   - This differs from a broken 2xx body without streaming (no fallback). There the provider has probably produced the whole answer; here not one token has arrived.

13. **An error after the commit.** The status can't change any more. Weir writes one last event in the OpenAI error shape (`data: {"error": {…}}`, code `stream_interrupted`, new) and closes without `[DONE]`. **The provider's own error event is never forwarded**: its text can name the operator's organization (ROADMAP B0). The log row keeps status 200 with `error_code = stream_interrupted`, or is 499 / `client_disconnected` when the client left.
14. **Circuit breaker.** An attempt is judged at the first usable event, so that a half-open circuit doesn't wait for a whole stream. A later break caused by the provider is reported as an additional failure. A client that leaves, a size limit and shutdown don't count. Neither does a break after Weir has waited for the client for more than `StreamIdleSeconds` in all, nor one that comes while the circuit isn't closed (added with A2b, 2027-01-02).

### Limits

| Setting | Draft | Now | Why |
|---|---|---|---|
| `Timeouts.AttemptSeconds` (existing, 30) | to the first event | unchanged | The slowest first event took 3.9 s, for about 1,250 thinking tokens. At the slowest speed measured so far (200 tokens/s, ADR-0008) the default cap of 4,096 takes 20 s |
| `Timeouts.OverallSeconds` (existing, 60) | to the first event | unchanged | Covers all attempts until the commit, then stops counting |
| `Timeouts.StreamIdleSeconds` (new) | 30 | **30** | Time between two `data` events. About 100 times the longest wait measured |
| `Timeouts.StreamMaxSeconds` (new) | 300 | **600** | From the commit to the end. 65,536 tokens take 70 to 100 s on Groq and 207 s on Gemini at today's speeds, but **328 s at 200 tokens/s**: 300 would cut exactly the answer that `MaxStreamBytes` is raised for |
| `MaxStreamEventBytes` (new) | 1 MiB | **1 MiB** | The only part of a stream held in memory. The largest event, a thought signature, grows with the thinking: at the highest ratio measured (10.6 characters per token), 65,536 thinking tokens make about 680 KiB |
| `MaxStreamBytes` (new) | 16 MiB | **64 MiB** | See below |

**`MaxStreamBytes` = 64 MiB.** Groq wraps every token in about 290 bytes of JSON, so its longest answer (65,536 tokens) is **18.1 MiB**; 16 MiB would cut it at about 57,900 tokens. 64 MiB is 3.5 times that answer, or about 231,000 tokens.
- The limit doesn't protect memory: a stream isn't buffered, and `MaxStreamEventBytes` does that. It only stops a provider that never ends, next to `StreamMaxSeconds`. So a generous value costs nothing, while a tight one cuts a paid answer and settles it at the full reservation.
- 32 MiB would do for one plain answer (1.8 times), but not for `n: 2` at full length (36 MiB), and `logprobs` make every event larger.

### Log and metrics

15. One log row per request, written when the stream ends. New column `streamed`. `latency_ms` is the whole stream. The concurrency slot (SPEC §5.3) is held until the end.

## Options considered

### A. Buffer the upstream stream, then answer as without streaming
- \+ No change to settlement, fallback or limits.
- − The client waits for the whole answer, and one that asked for SSE gets JSON. Rejected.

### B. Fall back even after the first event (restart the answer with another provider)
- \+ More answers survive a failure in the middle.
- − Bills twice, and the client may already show half of the first answer. Rejected.

### C. Commit at the first usable event (chosen)
- \+ One rule on each side of the commit. Waiting for the first event costs nothing: it arrived with the headers, or a few milliseconds later, in every measurement.
- − A provider that fails later costs the client a broken answer and the tenant a full reservation.

### D. Commit at the provider's 200 (the draft)
- − A provider that answers 200 and then an error would give the client a broken stream although a healthy target is configured. Rejected.

### E. After a client disconnect, read the upstream to the end to learn the real usage
- \+ The exact number instead of the reservation. Somebody who presses Stop after 100 tokens would pay for the whole answer, usually less than the 4,096 of the cap.
- − **It makes the provider produce, and bill, an answer nobody reads.** The operator pays real money, up to the full limit, to get a more precise number. Cancelling at least gives the provider the chance to stop.
- − **A client could occupy the gateway without being connected.** Each abandoned stream keeps its concurrency slot and its upstream connection, for up to `StreamMaxSeconds`. Sending and hanging up in a loop would fill all 32 slots.
- − **It doesn't replace the rule in point 10.** After an upstream reset, a timeout or a shutdown there is nothing left to read, so both mechanisms would be needed.
- Rejected. The price is in the consequences.

### F. Release, or settle only what was counted, when the client caused the break
- − A client can hang up on purpose after reading what it needs, and Gemini's thinking never shows in the text. That is the hole ADR-0003 closed. Rejected.

## Consequences

- **Pressing Stop in a chat costs the full reservation**: about 4,200 tokens for a request without a limit of its own, even after one sentence. An operator can lower the alias's cap, a client can send a smaller `max_completion_tokens`. The log shows how often it happens (499, `streamed`).
- A stream holds its slot for as long as it runs: `ConcurrencyLimit.MaxRequests` (32) becomes the number of simultaneous answers.
- A client that reads slowly slows down the upstream read. `StreamIdleSeconds` measures only the wait for the provider; `StreamMaxSeconds` ends the rest.
- With thinking hidden on Groq (`include_reasoning: false`), the silence between the first event and the text may last as long as the thinking. 30 s is enough for about 20,000 tokens at Groq's measured speed; it wasn't tested.
- Before the first event, a Gemini request that thinks for more than about 6,000 to 9,500 tokens can exceed `AttemptSeconds` and is then billed in full. That is no worse than today, where the whole answer has to fit.
- A stream that is cut by a shutdown is settled as broken. The shutdown grace (≥ 65 s, SPEC §9) is shorter than a long stream.
- The attempt loop splits into "until the commit" (shared with non-streaming) and "after the commit" (read, forward, count, enforce limits).
- `stream_not_supported` disappears from the API. SPEC §4, §5.1, §5.3 to §5.7, §7 and §12 change with the steps below.
- A new provider needs `scripts/stream-smoke.sh`'s checks before it goes behind an alias: where usage arrives, and whether the limit holds.

## Rollout

- **A2a — normal streams:** points 1 to 7 and 15 without the new column, the commit at the first event, and `MaxStreamEventBytes` (owner, 2027-01-02: the PR opens after A2b, and a parser that buffers an event of any size must not reach `main`). Until A2b, every break is settled at the reservation and the stream simply ends, so no reservation is left behind.
- **A2b — breaks, timeouts and billing:** points 8 to 14, `StreamIdleSeconds`, `StreamMaxSeconds`.
- **A2c — limits, metrics, log:** `MaxStreamBytes`, `weir.usage.missing`, the `streamed` column.
- The tests of each step are listed in `docs/ROADMAP.md`.
- The owner tries A2a and A2b in Open WebUI, each before the next one starts. **No PR into `main` before A2b is approved**: streaming with incomplete billing isn't merged.
- Tests use a scripted streaming `FakeProvider` and `FakeTimeProvider`; never a real provider.
