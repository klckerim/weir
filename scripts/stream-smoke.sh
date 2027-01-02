#!/usr/bin/env bash
# Manual smoke test of the providers' streaming (ROADMAP A2.0, ADR-0007). Talks to Groq and Gemini directly, not
# through Weir, and is never run from tests or CI.
#
#   scripts/stream-smoke.sh                # both providers, 4 requests each
#   scripts/stream-smoke.sh gemini         # one provider
#   scripts/stream-smoke.sh groq 3         # one case of one provider
#
# Every case is one request, without retries. Keys are typed at a hidden prompt (empty = skip the provider) and go to
# Python through a pipe: never an argument, an environment variable or a file. The output holds field names, token
# counts and times only. Not printed: generated text, response headers other than those named below, and the text of
# provider errors, which can name the operator's organization.
set +x
set -euo pipefail

usage() { echo "usage: scripts/stream-smoke.sh [groq|gemini] [case 1-4 ...]" >&2; exit 2; }

providers="groq gemini"
if [ $# -gt 0 ]; then
  case "$1" in groq | gemini) providers="$1" ;; *) usage ;; esac
  shift
fi
for c in "$@"; do case "$c" in [1-4]) ;; *) usage ;; esac; done

IFS= read -r -d '' program <<'PY' || true
import http.client, json, re, ssl, sys, time

PROVIDERS = {
    "groq": ("api.groq.com", "/openai/v1/chat/completions", "openai/gpt-oss-20b", "openai/gpt-oss-120b"),
    "gemini": ("generativelanguage.googleapis.com", "/v1beta/openai/chat/completions",
               "gemini-3.5-flash-lite", "gemini-3.5-flash-lite"),
}
CAP = 4096          # what Weir sends when the client has no limit (ADR-0008)
SMALL_CAP = 60
READ_TIMEOUT = 120  # longer than any timeout planned for Weir, so that a long wait is measured and not cut
PUZZLE = ("A bat and a ball cost $1.10 together. The bat costs $1.00 more than the ball. How much is the ball? "
          "Explain in three sentences.")
LONG = ("Compare PostgreSQL, SQLite and Redis as the store for a rate limiter: consistency, latency, failure modes "
        "and operations. Use one section per store and end with a recommendation.")
USAGE = {"stream_options": {"include_usage": True}}
CASES = {
    1: ("include_usage, thinking", "small", PUZZLE, {**USAGE, "reasoning_effort": "high", "max_completion_tokens": CAP}),
    2: ("same request without stream_options", "small", PUZZLE, {"reasoning_effort": "high", "max_completion_tokens": CAP}),
    3: (f"include_usage, max_completion_tokens {SMALL_CAP}", "small", LONG,
        {**USAGE, "reasoning_effort": "low", "max_completion_tokens": SMALL_CAP}),
    4: ("include_usage, long answer, high effort", "large", LONG,
        {**USAGE, "reasoning_effort": "high", "max_completion_tokens": CAP}),
}

key = sys.stdin.read().strip()
sys.excepthook = lambda kind, value, trace: print(f"  stopped: {kind.__name__}", file=sys.stderr)


def emit(label, text):
    # Nothing printed should hold either of these; this is the second line of defence.
    line = re.sub(r"org[_-][A-Za-z0-9]{6,}", "[organization]", f"  {label:<14}{text}".replace(key, "[key]"))
    print(line, flush=True)


def ms(seconds):
    return "-" if seconds is None else f"{seconds * 1000:,.0f} ms"


def walk(node, path=""):
    """Every (path, value) below node; list indexes are collapsed to []."""
    if isinstance(node, dict):
        for name, value in node.items():
            child = f"{path}.{name}" if path else name
            yield child, value
            yield from walk(value, child)
    elif isinstance(node, list):
        for value in node:
            yield from walk(value, path + "[]")


def counts(node):
    """The integers of a usage object, as they are nested. Strings and times are left out."""
    kept = {}
    for name, value in node.items():
        if isinstance(value, dict):
            if inner := counts(value):
                kept[name] = inner
        elif isinstance(value, int) and not isinstance(value, bool):
            kept[name] = value
    return kept


def error_codes(body):
    """Only code-like values of an error; its message stays out."""
    if isinstance(body, list) and body:
        body = body[0]
    error = body.get("error") if isinstance(body, dict) else None
    if not isinstance(error, dict):
        return "no error object"
    safe = {name: str(error[name]) for name in ("code", "type", "status", "param")
            if re.fullmatch(r"[A-Za-z0-9_.]{1,60}", str(error.get(name) or ""))}
    return json.dumps(safe) + " (message withheld)"


def ranges(numbers):
    """[1, 2, 3, 7] -> "1-3, 7"."""
    parts = []
    for number in numbers:
        if parts and number == parts[-1][1] + 1:
            parts[-1][1] = number
        else:
            parts.append([number, number])
    return ", ".join(str(a) if a == b else f"{a}-{b}" for a, b in parts)


def run(provider, number):
    host, path, small, large = PROVIDERS[provider]
    title, size, prompt, options = CASES[number]
    model = small if size == "small" else large
    body = json.dumps({"model": model, "messages": [{"role": "user", "content": prompt}], "stream": True, **options})
    print(f"\n[{provider} {number}] {model}: {title}", flush=True)

    connection = http.client.HTTPSConnection(host, timeout=READ_TIMEOUT, context=ssl.create_default_context())
    try:
        began = time.perf_counter()
        connection.connect()
        connected = time.perf_counter() - began
        sent = time.perf_counter()
        connection.request("POST", path, body, {
            "Authorization": f"Bearer {key}", "Content-Type": "application/json",
            "Accept": "text/event-stream", "User-Agent": "stream-smoke/1"})
        response = connection.getresponse()
        headers_at = time.perf_counter() - sent
        emit("status", f"{response.status}, {response.getheader('content-type')}, "
                       f"remaining tokens/min {response.getheader('x-ratelimit-remaining-tokens', '-')}")
        if response.status != 200:
            try:
                emit("error", error_codes(json.loads(response.read())))
            except ValueError:
                emit("error", "body isn't JSON (withheld)")
            return
        read_stream(response, sent, connected, headers_at, options["max_completion_tokens"])
    except (OSError, http.client.HTTPException) as error:
        emit("failed", type(error).__name__)
    finally:
        connection.close()


def read_stream(response, sent, connected, headers_at, cap):
    times, sizes, paths, texts, first_text = [], [], {}, {}, {}
    usages, nulls, finishes, errors = {}, {}, [], []
    done = broken = None
    other_lines = bad_json = 0
    think_tags = False
    empty_choices = []

    while True:
        try:
            line = response.readline()
        except (OSError, http.client.HTTPException) as error:
            broken = type(error).__name__
            break
        if not line:
            break
        now = time.perf_counter() - sent
        if not line.startswith(b"data:"):
            other_lines += bool(line.strip())
            continue
        times.append(now)
        sizes.append(len(line))
        index = len(times)
        payload = line[5:].strip()
        if payload == b"[DONE]":
            done = index
            continue
        try:
            event = json.loads(payload)
        except ValueError:
            bad_json += 1
            continue
        if not isinstance(event, dict):
            bad_json += 1
            continue
        if "error" in event:
            errors.append(error_codes(event))
        if event.get("choices") == []:
            empty_choices.append(index)
        for where, value in walk(event):
            paths[where] = paths.get(where, 0) + 1
            name = where.rsplit(".", 1)[-1]
            if name.lower().startswith("usage"):
                if isinstance(value, dict):
                    usages.setdefault(where, []).append((index, counts(value)))
                elif value is None:
                    nulls[where] = nulls.get(where, 0) + 1
            if name == "finish_reason" and value:
                finishes.append(f"{value} (event {index})")
            if where.startswith("choices[].delta.") and isinstance(value, str) and value and name != "role":
                seen, chars = texts.get(where, (0, 0))
                texts[where] = (seen + 1, chars + len(value))
                first_text.setdefault(where, now)
                think_tags |= "<think" in value or "<thought" in value
    ended = time.perf_counter() - sent

    if not times:
        emit("events", f"none; stream ended after {ms(ended)}{', ' + broken if broken else ''}")
        return
    gaps = sorted(((b - a, i + 2) for i, (a, b) in enumerate(zip(times, times[1:]))), reverse=True)[:3]
    emit("times", f"connect {ms(connected)}; after sending: headers {ms(headers_at)}, first event {ms(times[0])}, "
                  f"end {ms(ended)}")
    for where, at in first_text.items():
        emit("first text", f"{where} {ms(at)}")
    emit("longest waits", "; ".join(f"{ms(gap)} before event {i}" for gap, i in gaps) or "-")
    emit("events", f"{len(times)} data lines, largest {max(sizes):,} bytes, {sum(sizes):,} bytes in all, "
                   f"[DONE] {'event ' + str(done) if done else 'MISSING'}, other lines {other_lines}, not JSON {bad_json}")
    if broken:
        emit("broken off", broken)
    for error in errors:
        emit("error event", error)

    if not usages:
        emit("usage", "NONE in any event")
    for where, found in usages.items():
        emit("usage in", f"{where}: {len(found)} of {len(times)} data lines (events {ranges([i for i, _ in found])})")
        if len(found) > 1:
            emit("  first", json.dumps(found[0][1]))
            emit("  middle", json.dumps(found[len(found) // 2][1]))
        emit("  last", json.dumps(found[-1][1]))
        last = found[-1][1]
        if all(isinstance(last.get(name), int) for name in ("prompt_tokens", "completion_tokens", "total_tokens")):
            outside = last["total_tokens"] - last["prompt_tokens"] - last["completion_tokens"]
            inside = last.get("completion_tokens_details", {}).get("reasoning_tokens", "not reported")
            emit("  thinking", f"reasoning_tokens {inside}; total - (prompt + completion) = {outside}")
            emit("  output", f"{last['completion_tokens'] + outside} tokens billed as output, cap {cap}")
    for where, number in nulls.items():
        emit("usage null", f"{where}: {number} events")
    emit("no choices", f"events {ranges(empty_choices)}" if empty_choices else "never an empty choices list")
    emit("finish_reason", ", ".join(finishes) or "NONE")
    for where, (seen, chars) in texts.items():
        emit("text in", f"{where}: {chars:,} characters in {seen} events")
    emit("think tags", "in the text" if think_tags else "none in the text")
    emit("fields", ", ".join(f"{where} x{seen}" for where, seen in paths.items()))


provider = sys.argv[1]
if not re.fullmatch(r"[\x21-\x7e]+", key):
    sys.exit("  the key holds a space or an unprintable character: paste it again")
chosen = {int(argument) for argument in sys.argv[2:]} or set(CASES)
for number in sorted(chosen):
    run(provider, number)
PY

# All keys first, so that the requests then run without waiting for anybody. `read -s` alone hides only what is typed
# while it runs: a key pasted a moment earlier, or between the two prompts, would be echoed. So echo is off throughout.
terminal="$(stty -g </dev/tty)"
trap 'stty "$terminal" </dev/tty' EXIT
stty -echo </dev/tty
for provider in $providers; do
  printf '%s API key (hidden, empty = skip): ' "$provider" >/dev/tty
  IFS= read -rs "${provider}_key" </dev/tty
  echo >/dev/tty
done
stty "$terminal" </dev/tty

for provider in $providers; do
  name="${provider}_key"
  if [ -z "${!name}" ]; then echo "$provider: skipped"; continue; fi
  printf '%s' "${!name}" | python3 -I -c "$program" "$provider" "$@" || echo "$provider: stopped early"
done
