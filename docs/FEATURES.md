# ChatBranch features in detail

The full list, for people who want the specifics. The short version is in the
[README](../README.md#what-it-does).

- **Unified inbox** (`/chats`) — every channel in one server-filtered list with
  a filter pop-up, per-user saved views, labels, teams, assignment, private
  notes, AI summaries and a live SSE stream (no polling), an emoji picker in the
  composer, location / contact-card bubbles and — on WhatsApp and Telegram —
  quoted replies and emoji reactions both ways. Customers' photos, voice notes,
  videos (incl. video notes) and documents open right in the bubble: an audio
  player with seek and speed, an inline video player, file cards with size and
  Download — streamed through short-lived signed links.
- **One AI brain for every channel** — skills (prompt instructions, sandboxed
  JavaScript **tools** the model calls, **reply checks** that vet every draft,
  and **connected apps**), a self-expiring knowledge base with document upload
  and retrieval (keyword search out of the box, semantic search once an
  embeddings key is set), per-contact memory, built-in date/time tools. Describe
  a skill in plain words and the wizard drafts and tests the code.
- **Calendar booking** — a connected-app skill lets the AI offer free times,
  book, cancel and reschedule on Google Calendar (the assigned agent's own, an
  outlet's or the organization's) or in ChatBranch itself with zero
  credentials; a slot is held while the reply is reviewed and only booked when
  it is sent. Every booking is on `/bookings`.
- **Documents** — the AI (or a teammate, from the chat's info panel) makes PDF
  invoices, quotations, receipts and letters with server-computed totals and
  running numbers, sent as a file after the reply. Lay them out with the
  designer, or match any existing document exactly with a **custom layout**: an
  HTML template (start from "Malaysian classic", or upload your own invoice and
  the AI rebuilds it), custom fields the AI asks for, the amount in words, all
  printed by headless Chromium with JavaScript and the network off.
- **AI monitor** (`/ai-monitor`) — every AI message is recorded; choose auto,
  review risky replies, review everything, or shadow mode. Human-like delivery:
  waits for the customer to finish, skips "ok/thanks", types, splits long
  replies, and follows up when a conversation goes quiet. With an ElevenLabs key
  it can answer with voice notes (WhatsApp, Telegram, Messenger, Instagram), and
  customers' voice notes are transcribed so the AI reads the words. An AI master switch
  with a weekly schedule, per-contact "never/always" and never-AI tags; every
  hand-over to a person is tracked ("Needs human").
- **AI playground** (`/ai-playground`) — chat with the AI as a customer would (a
  made-up customer, a real contact or a copy of a real conversation) and see why
  it answered: knowledge and lessons with scores, tools, checks, tokens and cost,
  and what production would do (send, hold, hand over, block, AI off). Admins
  try another model, an unsaved persona or parts switched off and compare two
  set-ups side by side. Nothing is sent, stored or booked.
- **The AI learns from your team** — 👍/👎 on any AI reply, and every approve /
  edit / reject in the monitor, becomes a suggested lesson (an example, a
  correction or a rule) that a manager approves.
- **Contact books & identities** — import CSV / Excel / phone vCards or your
  Google Contacts with column mapping and duplicate handling; each contact's
  reachable channels are registered (WhatsApp numbers verified through a QR
  number); invite links bind a customer's chat on another app to their record;
  unknown customers can be asked who they are.
- **Journeys** (`/journeys`, formerly the flow builder) — a step list for most
  people, a canvas for power users, starter templates, a real execution engine
  (triggers, waits, "follow up if no reply", hand-over, AI messages, calls, app
  actions) and a Runs panel showing how many people reached each step. Decisions
  check **conditions** (custom fields, tags, the contact, the conversation, the
  reply, bookings — all / any of them) or **let the AI decide** from the
  conversation history: a yes/no question, or one of 2–6 paths, with a
  confidence threshold and a "when unsure" choice — every verdict and its
  reason is on the run.
- **Outbound pacing queue** — jittered per-account gaps, daily caps, quiet hours,
  atomic claims; calls are queued too.
- **AI voice calls** over SIP or WhatsApp (LiveKit), with a live transcript and
  guide / take-over / escalate / end. **(Commercial module — see
  [Editions](../README.md#editions).)**
- **Tags** with attributes and exclusive groups for contacts, entities and
  conversations; **custom fields**; both usable as template variables.
- **Automations**, bulk **bindings**, API keys, an **MCP server** (`/mcp`, every
  dashboard feature as a tool — [docs/mcp.md](mcp.md)) for AI apps, and an
  in-app assistant ("Ask ChatBranch") that acts as you.
- **Entities** (a branch/outlet tree), teams with round-robin assignment and
  role-based access with a capability matrix. **(Commercial module — see
  [Editions](../README.md#editions).)** The free edition runs as one business.
- **Integrations** — Google Calendar / Drive / Gmail / Sheets (OAuth, per user or
  shared), Shopify and Stripe (HMAC-verified webhooks).
- **Dashboard** home page, reports with CSV export, and an activity log of who
  did what from where (dashboard, API, MCP, assistant, flow).
- **LLM usage, credits & billing** — per-company AI bill with month-locked
  terms, monthly AI quotas that pause the AI at the cap, credit balances and
  Stripe top-ups. **(Commercial module — see [Editions](../README.md#editions).)**
- **Paper & Ink** design system — three themes × light/dark, per-user accent,
  text size and corners; installable PWA with a phone tab bar.
- **Connect an AI app by signing in** — paste your `/api/mcp` URL into Claude (or
  any MCP client) and press Allow. OAuth 2.1 with PKCE and dynamic client
  registration, so there is no key to copy; the connection acts as you, can be
  made read-only, and is revoked from Settings → My connections.
- **Media library** (`/media`) — drop an invoice, photo or scan in once and send it
  afterwards by its id, from the dashboard, the phone app or the AI. Kept 30 days.
- **Send a file by link** (`POST /api/messaging/send-file`) — `media_url` works on
  every channel now (the server downloads it, Google Drive links included), a file
  ChatBranch already stores can be resent to another channel by message id, and one
  call can deliver to up to 20 conversations. No more spelling a photo out in
  base64.
- **Send a sticker** (`POST /api/messaging/send-sticker`) — any picture, GIF or
  short clip becomes a real WhatsApp sticker: the server crops it onto a
  transparent 512×512 canvas, compresses it to fit WhatsApp's limit and stamps
  the pack name, then sends it as a sticker (no bubble, no caption). Receiving
  stickers always worked; sending them is new. QR-paired numbers only — an
  official number is refused with the reason. The composer has a sticker button;
  pictures can come straight from the media library.
- **Transactional send** (`POST /api/messaging/notify`) — one call for a message
  another app originated (a login code, an order update): it finds or opens the
  conversation, picks the number, falls back to a template when WhatsApp's
  24-hour window is shut, and is idempotent on your own key. Opt-out always
  wins; `purpose: "otp"` skips the cold-text guard.
- **Notifications on a device, with ChatBranch closed** — Web Push for browsers
  and the installed PWA (no account anywhere: the server makes its own VAPID
  key pair), Firebase for the phone app. Settings → My notifications.
- **A phone app for the App Store and Google Play** (`mobile/`) — a Capacitor
  shell around the dashboard with real push, native navigation and splash; a
  dashboard deploy updates every phone with no store release.

Every channel has a live transport, tested against fakes of the providers'
documented APIs but not yet against the live services — read
[Honest limitations](../README.md#honest-limitations) before you plan a launch.
