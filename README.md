<p align="center">
  <img src="docs/brand/app-icon-source.png" alt="ChatBranch: a tree whose leaves are chat bubbles" width="160">
</p>

<h1 align="center">ChatBranch</h1>

<p align="center">
  <b>Every customer conversation in one inbox, with an AI that answers for you.</b><br>
  WhatsApp, email, Messenger, Instagram, Telegram, LINE, Viber, SMS, WeChat, Zalo and website chat, in one place.
</p>

<p align="center">
  🌐 <a href="https://phytolink-venture.com/chatbranch"><b>Website</b></a> ·
  🚀 <a href="https://chatbranch.phytolink-venture.com"><b>Live app</b></a> ·
  📖 <a href="https://chatbranch.phytolink-venture.com/help/manual">User manual</a> ·
  🎬 <a href="https://phytolink-venture.com/chatbranch#see-it-in-action">Watch the 45-second tour</a> ·
  🆕 <a href="https://phytolink-venture.com/chatbranch/updates">What's new</a>
</p>

---

## What it is

ChatBranch is a shared inbox for a business's customer chats. Messages from every
channel land in one list, one record per customer, so your team stops jumping
between apps. An AI agent answers customers day and night in your own tone, from
your own price lists and FAQs, and hands the chat to a person when it should.

It is built in Malaysia by [Phyto Link Venture](https://phytolink-venture.com) and
speaks English, Bahasa Melayu and Chinese. It is also a **template**: the business
rules live in settings (AI skills, a knowledge base, journeys, tags, custom
fields), not in the code, so a clinic, a shop or a logistics company configures
it rather than forking it ([docs/vertical-guide.md](docs/vertical-guide.md)).

> **It runs with zero API keys.** Every channel and integration has a sandbox
> mode: messages are stored locally, inbound traffic can be simulated from the
> dashboard, and integrations report a clean "skipped, not connected". Clone it,
> run it, and click through the whole product before signing up for anything.

<table>
  <tr>
    <td><img src="docs/screenshots/inbox.jpg" alt="The shared inbox: chats from every channel in one list"></td>
    <td><img src="docs/screenshots/ai-playground.jpg" alt="The AI playground: chat with the AI as a customer would"></td>
    <td><img src="docs/screenshots/persona-rules.jpg" alt="Persona and house rules for the AI"></td>
  </tr>
  <tr>
    <td align="center">One inbox for the whole team</td>
    <td align="center">Try the AI before customers do</td>
    <td align="center">You set the AI's tone and rules</td>
  </tr>
</table>

## What it does

- **One shared inbox.** Every channel in one list. Assign chats, add labels and
  private notes, save your own views. Photos, voice notes, videos and documents
  open right in the chat.
- **An AI that answers customers.** It replies in your tone, from your knowledge
  base and house rules, books appointments, makes invoices and quotations, and
  hands over to a person when it should. You choose: send automatically, review
  risky replies, review everything, or watch it in shadow mode.
- **It learns from your team.** A 👍 or 👎 on any AI reply, and every edit a
  teammate makes, becomes a lesson a manager approves.
- **Bookings.** The AI offers free times and books, moves or cancels them on
  Google Calendar or ChatBranch's own calendar, with a Zoom or Google Meet link
  if you like.
- **Journeys and automations.** Follow-ups, reminders and hand-overs as simple
  step lists, with a "let the AI decide" step when a rule isn't enough.
- **Contacts.** One record per customer across every channel. Import from CSV,
  Excel, a phone's contacts or Google Contacts.
- **Open to your other tools.** A REST API with keys, an MCP server so AI apps
  like Claude can use every dashboard feature, and Google, Shopify and Stripe
  integrations.
- **On your phone.** An installable web app and a phone app for the App Store
  and Google Play, with push notifications.

Every feature, in detail: **[docs/FEATURES.md](docs/FEATURES.md)**.

---

## Editions

ChatBranch is **open core**. This repository is the free edition, licensed under
the **[GNU AGPL-3.0](LICENSE)**: self-host it, modify it and run it for your own
business at no cost. If you modify it and offer it to others over a network, the
AGPL requires you to publish your changes (section 13).

Four areas are **commercial-only** and are not part of this repository:

| Commercial module | What it covers |
|---|---|
| **AI voice calls & voice cloning** | Outbound/inbound calls over SIP or WhatsApp (LiveKit), the live transcript with guide / take-over / escalate, cloned voices and AI voice-note replies. |
| **Token credits & billing** | Credit balances, Stripe top-ups, superadmin grants, promotional offers, AI quotas and the per-company AI bill. |
| **Multi-outlet, teams & roles** | The entity (branch/outlet) tree, team round-robin assignment, and role-based access with the capability matrix. The free edition runs as a single business. |
| **Marketplace buyer chat** | Shopee, Lazada and TikTok Shop buyer conversations, orders and product sync. |

Everything else — the unified inbox, the AI brain with skills and knowledge,
journeys, bookings, documents, contacts, tags, custom fields, automations,
integrations, the MCP server, the media library, notifications and the phone app
— is in here and stays free.

Need a commercial licence, the modules above, or hosting?
See **[COMMERCIAL-LICENSE.md](COMMERCIAL-LICENSE.md)**.

---

## Run it on your computer

You need the **.NET 8 SDK** and **Node 20+**. Nothing else, not even an API key.

```bash
git clone https://github.com/Phyto-Link-Venture/chatbranch.git
cd chatbranch
npm install                   # root dev tooling
npm run setup                 # dashboard, WhatsApp gateway and voice agent packages
SEED_DEMO=1 npm run dev:all   # starts everything (PowerShell: $env:SEED_DEMO=1; npm run dev:all)
```

Open **http://localhost:3000** and sign in as `admin` / `admin123` (or `superadmin` /
`super123`, `agent` / `agent123`). These demo logins are for trying it out only:
see [Quick start](#quick-start) below before you put it on a server.

To get real AI replies, sign in as `superadmin`, open **Settings → AI keys & models**
and paste an OpenRouter, OpenAI, Anthropic, Gemini or other supported key.

## Tech stack

| Part | Built with |
|---|---|
| API and everything server-side | C# / ASP.NET Core 8, EF Core, SQLite (default) or PostgreSQL |
| Dashboard | Next.js (App Router), React, TypeScript, Tailwind CSS |
| Phone app | Capacitor, wrapping the dashboard, with Firebase push |
| AI | Any OpenAI-compatible provider: OpenRouter, OpenAI, Anthropic, Gemini, Qwen, DeepSeek, Mistral, Groq, xAI and more, or a local model |
| AI phone calls (commercial module) | LiveKit Agents (Node/TypeScript) |
| QR-linked WhatsApp numbers | Baileys (Node), optional and for development only |
| Tests | xUnit (1,100+ API tests on SQLite and PostgreSQL), plus self-tests for the Node services |
| Shipping | Docker Compose, GitHub Actions, signed images on GHCR |

---

## The four processes

| # | Process | Path | Port | What it does |
|---|---|---|---|---|
| 1 | **C# API** | `backend-csharp/` | 8090 | ASP.NET Core 8 + EF Core over SQLite or PostgreSQL. The whole REST surface, the database, the channel transports, the AI, the flow engine, the outbound queue, the LiveKit control plane for calls, the MCP server. |
| 2 | **Voice agent worker** | `backend/voice_agent/` | — | A long-lived [LiveKit Agents](https://docs.livekit.io/agents/) process (Node/TypeScript). Runs every AI call the API dispatches — SIP or WhatsApp — with a realtime speech model or an STT→LLM→TTS cascade. Shares state with the API through files, not the database. |
| 3 | **Next.js dashboard** | `frontend/` | 3000 | The operator UI. |
| 4 | **Baileys gateway** | `backend/baileys_service/` | 3020 | Node sidecar for QR-paired personal WhatsApp numbers (text + calls). Optional; the C# API is its only client. |

```
                    ┌──────────────── Next.js dashboard :3000
                    │                        │ HTTP + SSE
                    ▼                        ▼
   providers ──▶  C# API :8090  ──▶ SQLite or PostgreSQL
   (Meta, Telegram,  │   ▲   └──▶ LiveKit (dispatch + SIP)
    Shopify, Stripe…)│   │
                     │   │  files in CHATBRANCH_DATA_DIR (live transcripts,
                     ▼   │  operator inbox, calls.json — deliberate IPC)
              Voice agent worker ──SIP──▶ phone network
                     ▲
                     │ LiveKit room (audio)
              Baileys gateway :3020 ──▶ WhatsApp Web
```

The voice agent shares state with the API through **JSON files under
`CHATBRANCH_DATA_DIR`** (default `backend/data`), not the database — the agent
stays free of the API so it can be deployed, restarted and scaled on its own. If
you move to multi-host, that file layer is the seam to replace.

---

# For developers

## Prerequisites

- **.NET 8 SDK** (the API) and **Node 20+** (dashboard, gateway, voice agent).
- **Only for real AI replies:** an OpenRouter, OpenAI, Anthropic, Google Gemini, Qwen, DeepSeek, Mistral, Groq, xAI, Kimi, Zhipu GLM or ILMU key
  (or a local OpenAI-compatible model).
- **Only for real phone calls:** a [LiveKit](https://cloud.livekit.io) project
  with SIP, an OpenAI key with Realtime API access (`gpt-realtime`) or an
  ElevenLabs/ILMU cascade, and a SIP trunk (e.g. Twilio Elastic SIP Trunking) —
  see [backend/voice_agent/README.md](backend/voice_agent/README.md).
- **Optional: local Whisper** for customers' voice notes, so the audio never leaves your
  server and no OpenAI key is needed: `COMPOSE_PROFILES=stt` starts the internal-only
  `whisper` service (no published port; the API reaches `http://whisper:8000/v1`), then pick
  **Local Whisper** under Settings → AI keys & models → Advanced → Voice-note transcription
  (or set `STT_PROVIDER=local`; `STT_BASE_URL` / `STT_MODEL` point elsewhere).
- **Optional: `ffmpeg`** on the API's PATH (or `MEDIA_FFMPEG=/path/to/ffmpeg`)
  so Ogg/Opus and AMR voice notes play on Safari / iPhone (served as M4A on
  request). The API's Docker image installs it; without it those voice notes
  offer a download instead.

Nothing above is required to explore the product.

---

## Quick start

```bash
git clone <your-fork-url> chatbranch
cd chatbranch
npm install         # root dev tooling (concurrently)
npm run setup       # npm install for the frontend, the Baileys gateway and the
                    # voice agent (the API seeds itself on first boot)
SEED_DEMO=1 npm run dev:all   # all four processes with prefixed logs
                              # (PowerShell: $env:SEED_DEMO=1; npm run dev:all)
```

Then open **http://localhost:3000** and sign in.

A clean boot seeds only one login, `superadmin` (password from
`SUPERADMIN_PASSWORD`, else `super123`). **`SEED_DEMO=1`** also creates:

| Username | Password | Role |
|---|---|---|
| `superadmin` | `super123` | everything, every tenant, global keys and the permission matrix |
| `admin` | `admin123` | their tenant: channels, users, flows, settings except keys |
| `agent` | `agent123` | the inbox, contacts, analytics, AI monitor — scoped to assigned entities |

plus one sample contact. **These are POC credentials in a public template.
Rotate them before any deployment.** On a real install (no `SEED_DEMO`), signing
in with one of them only opens a "choose your own password" screen, and new
passwords must be ≥ 8 characters and not a common one — see
[docs/security.md](docs/security.md) for sign-in lockouts, two-step sign-in,
rate limits, trusted proxies and the rest.

**Turn on real AI replies:** sign in as superadmin → **Settings → AI keys &
models** and paste an OpenRouter (or OpenAI) key; pick the model there. Or
export `OPENROUTER_API_KEY` / `OPENAI_API_KEY` in the API's environment before
`npm run dev:api` (the API reads its process environment and the dashboard's
Setting rows — it does not read `backend/.env` for these).

Individual processes: `npm run dev:api`, `npm run dev:agent`, `npm run dev:web`,
`npm run dev:baileys` (`npm run dev` = `dev:all`). Ports 8090, 3000 and 3020 must
be free. Running the API by hand:

```bash
dotnet run --project backend-csharp/src/ChatBranch.Api --urls http://0.0.0.0:8090
```

`--urls` beats the launch profile; an `ASPNETCORE_URLS` env var does NOT (the
`http` profile in `launchSettings.json` overrides it) — use
`dotnet run --no-launch-profile` if you configure the URL through the
environment. The dev database is `backend-csharp/src/ChatBranch.Api/chatbranch.sqlite3`;
`DATABASE_PROVIDER=postgres` + `DATABASE_URL=postgres://…` runs it on PostgreSQL
instead (`docs/postgres.md`).

### Docker

`docker compose up` builds the API and the dashboard in sandbox mode. Add
`--profile whatsapp` for the Baileys gateway and `--profile voice` for the voice
agent (LiveKit keys in `backend/.env`; export `LIVEKIT_*` /
`SIP_OUTBOUND_TRUNK_ID` or put them in the repo-root `.env` so the API can dial).
SQLite and the shared data dir live in the `chatbranch-data` volume — don't drop
it. `--profile postgres` with `DATABASE_PROVIDER=postgres` and a `POSTGRES_PASSWORD`
runs the database on PostgreSQL 16 instead (its own `postgres-data` volume, a daily
`pg_dump` into the data volume, and `DB_IMPORT_SQLITE` to copy an existing SQLite
database in on the first boot — the switch-over is in `docs/postgres.md`). The API reaches the gateway at `BAILEYS_URL` (default
`http://baileys:3020`) with the same `BAILEYS_SECRET` the gateway gets; the
gateway mounts `chatbranch-data` at `/srv/data` (its call recordings land where
the API streams them) and keeps the paired WhatsApp sessions in the
`baileys-auth` volume mounted over `/srv/data/whatsapp/baileys`.
`docker-compose.override.yml` + `deploy/nginx-chatbranch.conf` show one
single-origin production setup.

### Deploy to another server

To install ChatBranch on someone else's server **without the source code**, use
the prebuilt images and the install kit in **[`deploy/customer/`](deploy/customer/README.md)**:
a `docker-compose.yml` that pulls `ghcr.io/phyto-link-venture/chatbranch-{api,web,baileys,agent}`
(`CHATBRANCH_VERSION`, default `latest`), PostgreSQL with daily dumps, Caddy with
automatic HTTPS for `DOMAIN` (`/api/*` → the API, the rest → the dashboard),
hardened containers and internal-only networks, plus `.env.example` and a README
covering install, first sign-in, upgrades, backup / restore and registry access.
The images come from the **Release** workflow (`.github/workflows/release.yml`):
push a tag `v1.4.0` (or run it by hand with a version) on a commit whose CI is
green, and it builds the four images, pushes them to GHCR as `:<version>` and
`:latest` with an SBOM and provenance attestation, and signs them with cosign
(keyless). The dashboard image is built with `NEXT_PUBLIC_API_URL=/api`, so one
image serves any domain behind a single-origin proxy. The own servers keep
building from source (`docker compose build`, the deploy workflow) unchanged.

---

## What works with zero API keys

- The whole dashboard: inbox, contacts, journeys, AI monitor, analytics,
  tags, settings, RBAC, the assistant (in a deterministic fallback mode).
- **Chats.** Sends on any channel are stored as real messages with
  `status="sandbox"`. Fake an inbound message with **Simulate**
  (`POST /api/whatsapp/simulate`) — it runs the same inbound path as a webhook:
  contact linking, flows, team routing, automations, notifications, and (with
  `?ai=1`) the AI reply.
- **WhatsApp templates.** Three demo templates plus your own are rendered
  locally (a Cloud number with a WABA id uses Meta's registry and sends real
  template messages).
- **Flows** execute for real against your contacts; sends land in the outbound
  queue and are stored as sandbox messages.
- **AI skills** — the describe-a-skill wizard uses a built-in template library
  and code skills run in the sandbox; replies come from a sandbox echo until a
  key is set. A calendar skill on the "ChatBranch bookings" source needs no
  Google account (its availability preview works without any key; the AI needs
  a model key to book); knowledge retrieval is keyword search until an
  embeddings provider is configured.
- **Integrations** report `sandbox: true`; every action returns
  `{ok: false, skipped: true, detail: …}` and the flow run continues.

---

## Connecting real channels

All accounts are added from **Channels** (`/channels`) in the dashboard — pick a
channel, follow the setup drawer (connect → who answers it → test). Nothing
requires a restart.

| Channel | What you need | Status in the C# API |
|---|---|---|
| **WhatsApp (Cloud API)** | A Meta app, phone number ID, access token, app secret, WABA id, and a public webhook (`/api/whatsapp/webhook`) | live: inbound (incl. media), delivery statuses, text, real template messages, media send, the WABA's template registry, quoted replies and emoji reactions both ways |
| **WhatsApp (YCloud)** | A YCloud API key, the business number (+ WABA id for templates); then create a webhook endpoint in YCloud with the URL the inbox shows and paste its signing secret back | live, untested against YCloud: signed inbound (incl. media), delivery statuses, text, templates + the WABA's template registry, media send, quoted replies + reactions both ways, typing indicator |
| **WhatsApp (Twilio)** | Account SID, Auth Token, the WhatsApp sender (or a Messaging Service SID); point the sender's incoming-message webhook at the URL the inbox shows | live, untested against Twilio: signed inbound (incl. media), delivery statuses, text, Content templates (by ContentSid; authored in Twilio), media by a signed public link (needs a public https base URL) |
| **WhatsApp (Baileys)** | A spare phone. Add a "QR" WhatsApp inbox and scan. ⚠ Read the ToS warning below | inbound text + media (photos, videos + video notes, voice notes, documents, stickers), text + media send, quoted replies + emoji reactions both ways, calls + recordings live; "Keep phone notifications" keeps the phone ringing (ChatBranch is online only while it sends); replies you type on the phone show up in the chat as your reply (the AI won't answer that message again); a message either of you edits on the channel is re-worded here too, with the old wording kept in the activity log — and if the customer re-words a question the AI had already drafted an answer to, that draft is dropped rather than answering what they no longer asked; a message the customer deletes for everyone is erased here too — or kept, marked "Deleted by the customer", with the inbox's "Keep messages the customer deletes" (LINE, Messenger and Instagram unsends too); **you can also do what the phone app does**: record a voice note in the browser, delete one of your own messages for everyone (about two days), edit one (about 15 minutes), send a location, a contact card or a poll, and forward a message into another chat on the same channel — all QR-only, because Meta's official API has no delete, no edit and no poll. A poll's answers stay on WhatsApp: the votes come back encrypted in a way a gateway restart cannot undo, so the chat shows the poll you sent and not its results |
| **WhatsApp (WAHA)** | A spare phone **and your own WAHA server** (`docker run -p 3000:3000 -e WAHA_API_KEY=… devlikeapro/waha`). Add a "WhatsApp via WAHA" inbox with that base URL, its API key and a session name, then press Pair. ⚠ Read the ToS warning below | live, untested against a real WAHA: ChatBranch creates/starts the session, shows the QR or an 8-character pairing code, polls the session status into account health, receives signed inbound text + media (`X-Webhook-Hmac`, hex HMAC-SHA512 of the body) and sends text, quoted replies, reactions and files (inline base64 — WAHA has no upload step). A paired, working session is never rewritten (WAHA's session update restarts it), and media links on WAHA's own default `localhost` address are rebased onto the base URL you gave — set `WAHA_BASE_URL` on the WAHA side and it is right to begin with. **No templates and no 24-hour window** (it is not a Meta business number), no voice calls, no typing indicator, no delete / edit / poll / forward, no history import, and group chats are read and dropped. WAHA is the operator's server, not a container in this repo |
| **Website widget** | Nothing — paste the snippet the inbox gives you | live |
| **Marketplace buyer chat** (Shopee · Lazada · TikTok Shop · Shopify) | Run the `e-comerce-seller-mcp` service, sign in there and approve access for each shop; then point ChatBranch at it with `commerce_url` + `commerce_secret` (Settings, or `COMMERCE_URL` / `COMMERCE_SECRET`) | live, untested against the marketplaces: each shop becomes an inbox by itself, buyer chats arrive as ordinary conversations the AI answers, replies go out through the service. Shopify has no public buyer-chat API and says so. Products, stock, orders and sales are that service's own API and MCP server |
| **Telegram** | A BotFather token, then "Register webhook" in the inbox (needs a public https URL — `PUBLIC_BASE_URL` or the one you type) | live: inbound text + media, replies and attachments via the Bot API, quoted replies + emoji reactions both ways, typing indicator |
| **Email** | Per-mailbox SMTP credentials (+ an IMAP host, per mailbox or the default under Channels → Advanced) | live: SMTP send (text + escaped HTML alternative, threaded replies, mailboxes routed and failed over like WhatsApp numbers), two-way IMAP sync that runs on the server every minute and never marks mail read (a UID cursor per folder, so mail already read in Outlook still arrives): the Inbox from every sender (a non-contact lands as an unlinked chat; HTML-only mail flattened to text), the Sent folder as outbound messages (what someone sent from Outlook shows in the chat; ChatBranch's own replies are recognised by Message-ID), and a copy of each ChatBranch reply filed in the mailbox's Sent folder |
| **Messenger / Instagram** | A page token, the page / IG account id, the Meta app secret, and a public webhook (`/api/messaging/webhook`) | live: signed inbound (incl. attachments), Send API text + files (URL or upload) inside Meta's 24h / 7-day human-agent window, typing indicator, receipts |
| **LINE · Viber · Zalo OA** | LINE: channel access token + channel secret · Viber: the bot's auth token · Zalo: app id, OA secret key, OA access token (+ refresh token and app secret to renew it); then the webhook URL the inbox shows (LINE and Viber register it in one click) | live, untested against the providers: signed inbound (incl. media), text replies (Zalo also images; Zalo has a 7-day reply window), follow/unfollow → opt-in/out, Viber delivery ticks |
| **SMS (Twilio)** | Account SID, auth token, a from number or Messaging Service SID; point the number's incoming-message webhook at the URL the inbox shows | live, untested against Twilio: signed inbound (incl. MMS), text replies, Twilio STOP/START mirrored; flow SMS steps send through it |
| **WeChat Official Account** | AppID, AppSecret, Token (+ EncodingAESKey for safe mode); the server URL the inbox shows | live, untested against WeChat: signed inbound (plaintext or AES), text + image replies inside WeChat's 48h window |
| **TikTok · Douyin** | ⚠ partner / approval-gated platform apps. TikTok: business id, business access token, app secret · Douyin: client key + secret, the enterprise account's open_id and access token | built to the documented shapes, **unverified against the live APIs**: signed inbound, text replies inside a 48h window |
| **Voice (SIP)** | LiveKit + a SIP trunk: `npm --prefix backend/voice_agent run setup-trunk`, then Channels → Voice | live |

Inbound webhooks need a public HTTPS URL; for local development tunnel port 8090
(`ngrok http 8090` or `cloudflared tunnel --url http://localhost:8090`).

## Connecting integrations

**Integrations** (`/integrations`):

- **Google** (Calendar, Drive, Gmail, Sheets) — OAuth2 with PKCE. Register one
  Google Cloud OAuth client, enter its id/secret in **Settings → App & provider
  keys** (or `GOOGLE_CLIENT_ID` / `GOOGLE_CLIENT_SECRET`), set
  `GOOGLE_REDIRECT_URI` + `FRONTEND_URL` in production, then **Connect** per
  product. A connection can be yours, an entity's, or organization-wide. Anyone
  connects their own Google Calendar and Contacts at **Settings → My
  connections** — a booking skill set to "the assigned agent's calendar" books
  into it, and Contacts → Import reads your address book (read-only).
- **Shopify / Stripe** — API-key providers with a **webhook signing secret**.
  Both webhooks are HMAC-verified; a bad signature is rejected with 401 and a
  webhook whose secret was never configured answers **503** — never "accept
  unsigned". Shopify `orders/*` and Stripe `payment_intent.succeeded` become
  `Record` + `RecordEvent` rows.

Flow "App action" steps: `Create calendar event` · `Find free slot` ·
`Upload file to Drive` · `Append row to Sheet` · `Send via Gmail` ·
`Update order status` · `Create Stripe payment link`.

---

## Repo layout

```
ChatBranch/
├── backend-csharp/              THE BACKEND (ASP.NET Core 8, EF Core + SQLite / PostgreSQL)
│   ├── src/ChatBranch.Api/      Program, endpoints (one file per area), auth +
│   │                            API keys, request audit, MCP tools, the operator
│   │                            assistant, background workers
│   ├── src/ChatBranch.Data/     AppDbContext + Seed, scoping, stores, AI (gate,
│   │                            composer, skills sandbox, learning + retrieval),
│   │                            bookings, contacts (identities, invites, import),
│   │                            flows + queue, channels (+ Channels/More),
│   │                            integrations, notifications, tags, sidecar clients
│   ├── src/ChatBranch.Domain/   entities
│   └── tests/ChatBranch.Tests/  1,100+ xUnit tests (API-level + unit)
├── backend/
│   ├── baileys_service/         Node gateway for QR-paired WhatsApp numbers (:3020)
│   ├── voice_agent/             LiveKit worker (Node/TypeScript) — its own process
│   ├── .env.example             sidecar + LiveKit config (copy to backend/.env)
│   └── data/                    LIVE state: WhatsApp session, media, call files
│                                (gitignored — never delete)
├── frontend/                    Next.js dashboard (App Router, :3000)
├── mobile/                      the phone app: a Capacitor shell for the App
│                                Store + Google Play (android/, ios/ are
│                                generated — see mobile/README.md)
├── deploy/                      example nginx config; customer/ = the install kit
│                                for other servers (prebuilt images, no source)
└── docs/                        domain model, schema, API, RBAC, channels, guide
```

---

## Verify a change

```bash
cd backend-csharp && dotnet build src/ChatBranch.Api -c Release
cd backend-csharp && dotnet test tests/ChatBranch.Tests    # 1,100+ tests
cd frontend && npx tsc --noEmit && npx eslint src && npx next build
cd backend/voice_agent && npx tsc --noEmit && npm run selftest
node backend/baileys_service/calls.js --selftest
npm run test:scenarios     # the Test lab's use cases against a running API — docs/testing.md
```

The test host disables the background workers and the human-like AI defaults
itself (`QUEUE_WORKER=0`, `FLOWS_WORKER=0`, `AI_FOLLOWUP_WORKER=0`,
`HEALTH_WORKER=0`, `EMBEDDING_WORKER=0`, `IDENTITY_CHECK_WORKER=0`,
`AI_TASK_WORKER=0`, `EMAIL_SYNC_WORKER=0`, `AI_HUMANIZE=0`) and seeds the demo logins (`SEED_DEMO=1`). CI
(`.github/workflows/ci.yml`) runs all of the above on every push to master and
every pull request — only for the parts a push changed, with the API suite split
into 3 parallel shards on SQLite and 3 on PostgreSQL (`TEST_SHARD=i/n`). Before a
push, `npm run test:api:changed` runs just the test classes your change touches.

---

## Honest limitations

- **Every channel transport is wired, with a few edges left.**
  Baileys and WAHA numbers send templates as rendered text; WhatsApp Cloud, YCloud and
  Twilio numbers have no voice calls (Meta's calling API is a gated beta);
  Twilio's WhatsApp API has no reactions, quoted replies or typing indicator, and
  its templates are created in Twilio's console; email is composed as plain text (an escaped HTML alternative
  is rendered from it); LINE, Viber and SMS send text only (they take media by
  public URL, which ChatBranch's files are not); TikTok and Douyin are text-only;
  the opt-out flag lives on the conversation, not the
  contact. Nothing has been exercised against the live providers from this
  repo's CI — expect field debugging on a first real account. The full table is
  in [CLAUDE.md](CLAUDE.md#port-status--what-is-real-what-is-sandbox).
- **WhatsApp via Baileys violates WhatsApp's Terms of Service.** It speaks the
  unofficial WhatsApp Web protocol; automated messaging — and *especially*
  automated calling — gets numbers banned. It is here for development and demos.
  Use a dedicated spare number, keep volumes low, don't ship it to production.
  Research and ban statistics:
  [`backend/baileys_service/RESEARCH.md`](backend/baileys_service/RESEARCH.md).
- **WhatsApp via WAHA is the same category of risk.** WAHA
  ([`github.com/devlikeapro/waha`](https://github.com/devlikeapro/waha)) is a
  self-hosted HTTP API over the same unofficial WhatsApp Web protocol — a
  different implementation, not a different permission. Using it may breach
  WhatsApp's Terms of Service and the number can be banned; it is dev/demo only,
  on a spare number. Nothing about hosting it yourself makes it sanctioned, and
  ChatBranch's side has only ever run against a fake of WAHA's documented API —
  treat a first real server as the integration test. WAHA Plus was merged into
  WAHA Core in 2026.6, so on that image or newer nothing ChatBranch uses is
  behind a paywall; on an older image, media messages and more than one session
  need the paid build.
- **WhatsApp Cloud voice calling is not available** — the old WebRTC bridge
  went with the Django backend; WhatsApp calls run over Baileys only.
- **Integrations are fixture-tested, never provider-tested.** Treat your first
  real Shopify/Stripe/Google connection as an integration test.
- **SQLite by default, PostgreSQL for production.** SQLite is fine for development
  and a single-host pilot; use PostgreSQL (`docs/postgres.md`) for concurrent
  writes. There are no EF migrations — SQLite upgrades are additive statements in
  `Seed.UpgradeSchema`; Postgres is brought up to the model by `PostgresSchema.Sync`.
- **Tenant isolation is application-layer only.** No row-level security; a
  missing filter is a data leak.
- **Demo credentials ship in the repo.** Before any deployment: set
  `SUPERADMIN_PASSWORD`, don't set `SEED_DEMO`, set the CORS origins
  (`backend-csharp/src/ChatBranch.Api/appsettings.json` or `Cors__Origins__0`),
  and change `BAILEYS_SECRET`.
- **The newer channels are untested live.** LINE, Viber, SMS (Twilio), WeChat
  and Zalo are built to the providers' documented APIs and tested against
  fakes; TikTok Business Messaging and Douyin enterprise DMs need the platform's
  approval before they work at all and were built to documented shapes no one
  here could verify.

---

## Where to go next

| You want to… | Read |
|---|---|
| Configure this for your industry | **[docs/vertical-guide.md](docs/vertical-guide.md)** |
| Understand the data model | [docs/DOMAIN_MODEL.md](docs/DOMAIN_MODEL.md) · [docs/DATABASE_SCHEMA.md](docs/DATABASE_SCHEMA.md) |
| Call the API | [docs/API_CONVENTIONS.md](docs/API_CONVENTIONS.md) |
| Connect an AI app (Claude, Cursor…) over MCP — every dashboard feature as a tool | **[docs/mcp.md](docs/mcp.md)** |
| Feed records from your own system | [docs/record-sync.md](docs/record-sync.md) |
| Understand roles, capabilities and entities | [docs/RBAC_AND_BRANDS.md](docs/RBAC_AND_BRANDS.md) |
| Harden a deployment (lockouts, two-step sign-in, rate limits, proxies, headers, AI abuse, the incident checklist) | **[docs/security.md](docs/security.md)** |
| Add or debug a channel | [docs/channel-adapter.md](docs/channel-adapter.md) |
| Test it end to end (Test lab, per-role checklist, real channels) | [docs/testing.md](docs/testing.md) |
| Run real calls | [backend/voice_agent/README.md](backend/voice_agent/README.md) |
| Understand the Baileys transport and its risk | [backend/baileys_service/README.md](backend/baileys_service/README.md) · [RESEARCH.md](backend/baileys_service/RESEARCH.md) |
| Change the code (or point a coding agent at it) | [CLAUDE.md](CLAUDE.md) · [AGENTS.md](AGENTS.md) |

## Notes

- **Dev slowness is Next.js**, not your machine: each route compiles on first
  visit. Use `next dev --turbo` or a production build for a faster loop.
- The dashboard's API base is `NEXT_PUBLIC_API_URL` (default
  `http://localhost:8090/api`), baked in at build time and read in ONE place,
  `frontend/src/lib/apiBase.ts`. A relative `/api` works too (the release
  image): the browser then calls the API on the dashboard's own origin, and URLs
  shown or handed out (MCP endpoint, widget snippet, webhook URLs) are made
  absolute from the page's origin.
- `NEXT_PUBLIC_MAX_CONCURRENT` (default `3`) caps simultaneous live calls —
  match it to your SIP trunk's concurrent-channel limit.

## Licence

**GNU AGPL-3.0** — see [LICENSE](LICENSE). Free to self-host, modify and use
commercially; if you modify ChatBranch and offer it to others over a network,
AGPL section 13 requires you to publish your modified source.

A **commercial licence** lifts the copyleft obligation, and is also how you get
the commercial-only modules listed under [Editions](#editions) — see
**[COMMERCIAL-LICENSE.md](COMMERCIAL-LICENSE.md)**.

Copyright © 2026 Phyto Link Venture (SSM 202503038465 / TR0316513-W), Malaysia.

ChatBranch bundles an optional **Baileys** WhatsApp transport for development
and demos. Baileys is an unofficial, reverse-engineered WhatsApp Web client and
using it against WhatsApp may breach WhatsApp's Terms of Service — it is off by
default and is not intended for production. For production WhatsApp use the
official Cloud API or a BSP. See [Honest limitations](#honest-limitations).
