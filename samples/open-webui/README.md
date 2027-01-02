# Open WebUI on Weir

[Open WebUI](https://github.com/open-webui/open-webui) as a real chat client of a locally running Weir. Every message goes through Weir: it is authenticated by a tenant key, rate-limited, metered against the tenant's budget and shows up as a row in the Weir Console.

Streaming works: answers appear word by word, which is Open WebUI's default.

## Start

1. Start Weir (gateway on `http://localhost:5080`):

   ```sh
   dotnet run --project src/Weir.AppHost
   ```

2. Start Open WebUI:

   ```sh
   docker compose -f samples/open-webui/docker-compose.yml up -d
   ```

   **The first start is slow.** Besides pulling the image (several GB), Open WebUI downloads an embedding model from Hugging Face (`sentence-transformers/all-MiniLM-L6-v2`, used for document search) and doesn't open its port until that is done: about 13 minutes on 2026-12-26, depending on Hugging Face. Follow it with `docker compose -f samples/open-webui/docker-compose.yml logs -f`. Later starts reuse the volume and take seconds; `down -v` deletes the model too.

3. Open `http://localhost:3000` and create the first account. It becomes Open WebUI's admin. The account lives only in Open WebUI's volume on this machine.

## Connect a Weir key

Create a tenant first (see CLAUDE.md, "Create a tenant"; the key is printed once). Then, in Open WebUI:

1. Avatar → **Settings** → **Connections** (admin section).
2. The connection `http://host.docker.internal:5080/v1` is already there (from the compose file). Open its settings, paste the tenant key into **API Key**, **Verify Connection**, **Save**.
3. The models list shows the tenant's aliases (`GET /v1/models`): only the aliases the tenant may use.

The key is typed into Open WebUI by hand and is never written to a file of this repository. Open WebUI stores it, and the chats, in its own volume (`open-webui-data`). That is the client's data: Weir itself still stores no prompt or completion content.

## Streaming

Open WebUI streams unless it was told not to. Nothing to do on a fresh setup. If you turned it off for an earlier version of Weir, set **Stream Chat Response** back to **Default** or **On** in the place where you changed it:

- **Per model:** Avatar → **Settings** → **Models** (admin section) → the model → **Advanced Params** → **Save**.
- **Just for you:** Avatar → **Settings** → **Profile** → **Advanced** → **Advanced Parameters**.
- **Just this chat:** the chat's **Controls** → **Advanced Params**.

Order of precedence: the model's value wins over the chat's, and the chat's over your own settings.

- The `mock` alias (local runs only) streams a fixed text word by word, for about six seconds, and costs nothing. To see what a broken answer looks like, switch `mock` to `stream_break` or `stream_silence` (`docs/CONSOLE.md`, "See a fallback or an error on Requests").
- **Pressing Stop costs the whole reservation**, about 4,200 tokens for a short chat, however little of the answer was there (docs/adr/0007). Weir can't know what the provider bills for a cancelled answer. A smaller **max_tokens** (below) makes it cheaper.
- While a model thinks, nothing may appear for a few seconds. Groq's models send their thinking as text, which Open WebUI can show in a block of its own; Gemini's stays silent until the answer starts.

## Turn Builtin Tools off on a small provider plan

Open WebUI adds its own tool definitions to every chat sent from its UI. With them, one short message was about 8,500 tokens for Groq, over the 8,000 tokens per minute of its free plan, so Groq refused it with `413 Request too large` (seen on 2026-12-26 with `fast` and `writer`). Weir then asks the alias's next provider, so every message would cost an extra attempt and never use Groq. They also fill the budget: Weir counts tool definitions by their size in bytes, so it reserved about 41,900 tokens for that message, and a tenant with a smaller daily limit gets `400` for every message.

Avatar → **Settings** → **Models** (admin section) → the model → **Capabilities** → **Builtin Tools**: off → **Save**. Do it for each alias you use. The same messages then reserve about 4,300 to 4,900 tokens, most of it for the answer (next section).

A long chat can reach the same limit without tools: chats with about 6,700 tokens of history were refused twice and accepted once. How Groq sizes a request isn't settled (docs/pricing-sources.md). When it refuses, the alias's next provider answers, Gemini for `fast` and `writer`. A new chat goes back to Groq; a smaller **max_tokens** (next section) may too.

## How large a budget it needs

Open WebUI sends no limit for the length of an answer, so Weir sends one: 4,096 tokens by default (`Weir:CompletionCaps`). It reserves that amount, plus the prompt, while the request runs, and gives back what wasn't used as soon as the answer is there. A short chat message still costs only a few hundred tokens.

- A key with a daily limit below about 4,300 tokens is refused every time (`400`).
- Background requests (below) run next to your message and reserve the same amount each. **About 15,000 tokens a day is a practical minimum.**
- To reserve less, set **max_tokens** in the model's **Advanced Params**. Weir passes it on and reserves exactly that. Thinking counts against it, so a very small value can give an empty answer.

Images, audio and files are refused (`400`): Weir can't tell what they cost before sending them.

## What to expect

- Each reply is one row in the Weir Console (`http://localhost:5070`, Requests), with tokens, cost and the trace.
- Open WebUI also sends **background requests** with the same key and model: chat titles, tags, follow-up suggestions. They spend the tenant's budget too, and show up as their own rows. Admins can switch them off in **Settings** → **System Model** (admin section). They reserve budget while they run, so on a very small budget a background request can get your own message refused with `429`; sending it again works if budget is left.
- A tenant over its budget gets `429 budget_exceeded`; Open WebUI shows the error text from Weir.

## Stop and clean up

```sh
docker compose -f samples/open-webui/docker-compose.yml down       # keeps the volume (account, key, chats)
docker compose -f samples/open-webui/docker-compose.yml down -v    # also deletes the volume
```

Deactivate a tenant you no longer need: `tenants deactivate --name <name>` (CLAUDE.md).
