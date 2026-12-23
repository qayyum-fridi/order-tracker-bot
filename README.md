# order-tracker-bot

A WhatsApp order-tracking assistant for small non-technical sellers, built as a .NET 8
Web API. The **merchant** (never the end buyer) chats with the bot on WhatsApp to log
orders, track status, manage a product catalog, run discounts/loyalty, and get daily
sales summaries — in mixed Roman Urdu / Urdu script / English.

This implements the flows from the WhatsApp UX mockup (`docs/` if attached separately):
onboarding, order capture with AI extraction + confirmation, status queries and updates,
catalog management, manual payment methods, discounts, loyalty, tracking numbers, COD
reconciliation, and the various edge-case/clarification flows (ambiguous grouping,
unknown product, duplicate order, mid-flow interruption, Urdu script input).

## Architecture

```
src/
  OrderTrackerBot.Domain          entities + enums, no dependencies
  OrderTrackerBot.Application     ConversationEngine (message router / state machine),
                                   deterministic CommandParser, AI abstractions
  OrderTrackerBot.Infrastructure  EF Core (SQL Server/Sqlite), WhatsApp Cloud API client,
                                   OpenAI client, DI wiring
  OrderTrackerBot.Api             ASP.NET Core webhook controller, Program.cs
tests/
  OrderTrackerBot.Tests           xUnit + Moq, EF Core Sqlite in-memory
```

**Message routing** (`ConversationEngine`): every inbound WhatsApp message is handled in
one of three ways, matching the "typing dots = AI, no dots = instant" distinction from the
UX spec:

1. **Mid-flow state** (onboarding, awaiting a confirmation, awaiting a missing field, ...)
   — the seller's `ConversationSession.State` takes priority over everything else.
2. **Deterministic command** (`CommandParser`) — fixed/near-fixed syntax like
   `"orders today"`, `"mark 3 shipped"`, `"[name] ka order"`, `"create discount: ..."`.
   Answered directly from the database. No LLM call.
3. **AI order extraction** (`IAiOrderAssistant`) — only reached when nothing above
   matches. One OpenAI call does intent classification + order-field extraction +
   confidence-based clarification together (keeps latency and cost down — this is the
   only per-message AI call on the happy path). A second, best-effort AI call adds a
   one-line insight to trending/slow-mover reports; it fails silently if OpenAI is
   unavailable.

This mirrors the "Where AI Actually Lives" table in the spec: AI is used for order-text
parsing, intent classification, clarification, catalog fuzzy-matching, and report
insight lines — nothing else. Status tracking, loyalty math, discount math, undo, and all
report SQL are plain deterministic code.

## Requirements

- .NET 8 SDK
- SQL Server (production) — Sqlite is used automatically in `Development` for a
  zero-install local loop (see `appsettings.Development.json`)
- A Meta WhatsApp Business/Cloud API app (phone number, access token, app secret)
- An OpenAI API key

## Local development

```bash
dotnet restore
dotnet build
dotnet test

cd src/OrderTrackerBot.Api
dotnet run   # ASPNETCORE_ENVIRONMENT defaults to Development -> Sqlite, no setup needed
```

The dev DB (`ordertrackerbot.dev.db`) is created automatically via `EnsureCreated()` on
startup — no migrations needed for Sqlite. Swagger UI is available at `/swagger`, and a
plain health check at `/health`; `/health/ready` answers 503 while `OpenAi:ApiKey` is missing, a placeholder, or refused by OpenAI (401; asked at most once in 10 minutes).

Without `OpenAi:ApiKey` and `WhatsApp:AccessToken` configured, the bot still runs: it logs
outbound messages instead of sending them, and free-form (non-deterministic-command)
messages fall back to a clarification prompt instead of calling OpenAI. This is enough to
exercise onboarding, catalog, status queries/updates, discounts, loyalty, tracking, etc.
end-to-end without any external credentials.

### Simulating a WhatsApp message locally

```bash
curl -X POST http://localhost:5299/webhook/whatsapp \
  -H "Content-Type: application/json" \
  -d '{"entry":[{"changes":[{"value":{"messages":[
        {"from":"923001234567","type":"text","text":{"body":"start"}}
      ]}}]}]}'
```

## Configuration

All config lives under `appsettings.json` / environment variables (see
`docker-compose.yml` and `.env.example` for the production shape):

| Key | Purpose |
|---|---|
| `ConnectionStrings:Default` | SQL Server (or Sqlite) connection string |
| `Database:Provider` | `SqlServer` (prod) or `Sqlite` (dev) |
| `WhatsApp:PhoneNumberId` / `AccessToken` | Meta Graph API send credentials |
| `WhatsApp:VerifyToken` | matches the value you enter in Meta's webhook setup |
| `WhatsApp:AppSecret` | verifies `X-Hub-Signature-256` on inbound webhooks |
| `OpenAi:ApiKey` / `Model` | order extraction + insight generation |
| `FounderAlerts:WebhookUrl` | optional n8n/webhook target for merchant `feedback:` messages |
| `Instagram:LoginMode` | `facebook` (Facebook Login, `instagram_manage_comments`) or `instagram` (Instagram Login, `instagram_business_manage_comments`) |
| `Instagram:AppId` / `AppSecret` | the Meta app used for IG comment leads; the secret also verifies IG webhooks |
| `Instagram:PublicBaseUrl` | public https URL of this API (connect link + OAuth redirect `<url>/instagram/callback`) |
| `Instagram:VerifyToken` | IG webhook verify token (empty = reuse `WhatsApp:VerifyToken`) |
| `Admin:ApiKey` | key for the admin panel API under `/api/admin` (header `X-Admin-Api-Key`); empty = API refuses every call |

## Admin API (for the admin panel)

Read and manage sellers and orders from the separate admin panel (`order-tracker-admin-panel`). Every call needs
`X-Admin-Api-Key: <Admin:ApiKey>`. Without a configured key the API answers 503, and a wrong key answers 401.

| Method and path | What it does |
|---|---|
| `GET /api/admin/stats` | counters: sellers, orders, pending, last 24 hours, revenue (excludes cancelled/returned), sellers by plan |
| `GET /api/admin/sellers?search=&page=&pageSize=` | paged seller list, newest first |
| `GET /api/admin/sellers/{id}` | one seller with counts and 10 most recent orders |
| `PUT /api/admin/sellers/{id}/subscription` | body `{"plan":"Trial\|Basic\|Pro","subscriptionActiveUntil":"2027-01-31"}`; Basic/Pro need the date, Trial clears it |
| `GET /api/admin/orders?sellerId=&status=&page=&pageSize=` | paged order list, newest first |

## Instagram comment leads setup (optional)

Without these settings, "connect instagram" just tells the seller it isn't active yet; everything else works.

1. Use the Meta app that has the approved comment permission. Set `Instagram:LoginMode` to match what was
   approved: `facebook` for `instagram_manage_comments` (the seller's IG must be Business/Creator **and linked
   to a Facebook Page**), or `instagram` for `instagram_business_manage_comments` (no Page needed).
2. Add the OAuth redirect URI `https://your-domain/instagram/callback` (Facebook Login → Settings →
   Valid OAuth Redirect URIs, or Instagram → Business login settings).
3. Webhooks → object **Instagram** → callback `https://your-domain/webhook/instagram`, verify token as
   configured → subscribe to the `comments` field.
4. The app must be in **Live** mode for comment webhooks from real sellers (in Development mode only app
   role users' accounts send events).
5. A seller types `connect instagram` in WhatsApp, opens the link, approves — the bot confirms in chat.
   New comments then arrive as leads (`comment leads`, `lead 1 converted`) or support queries with a
   one-tap public reply.

## WhatsApp Cloud API setup

1. Create a Meta App → add the **WhatsApp** product → get a test phone number (or
   attach your own business number).
2. Deploy this API somewhere reachable over HTTPS (see Deployment below).
3. In the Meta App Dashboard, configure the webhook:
   - Callback URL: `https://your-domain/webhook/whatsapp`
   - Verify token: same value as `WhatsApp:VerifyToken`
   - Subscribe to the `messages` field.
4. Copy the phone number ID and a permanent access token into
   `WhatsApp:PhoneNumberId` / `WhatsApp:AccessToken`.

## Deployment (VPS, alongside an existing app e.g. "ai-tutor")

Two options — pick whichever matches how the rest of your VPS is set up. If you already
run another .NET app there as a plain systemd service (not Dockerized), option A keeps
this one consistent with it and avoids running a second database container.

### Option A — systemd + shared SQL Server (matches an ai-tutor-style deployment)

If SQL Server is already running in Docker on the VPS (bound to `127.0.0.1:1433`), reuse
that instance — just add a new database for this app instead of standing up a second
SQL Server container:

```bash
docker exec -it <sqlserver-container> /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P '<sa-password>' \
  -Q "CREATE DATABASE OrderTrackerBot"
```

Publish and install as a systemd service:

```bash
dotnet publish src/OrderTrackerBot.Api -c Release -o /opt/order-tracker-bot/publish
sudo cp deploy/order-tracker-bot.service.example /etc/systemd/system/order-tracker-bot.service
sudo nano /etc/systemd/system/order-tracker-bot.service   # fill in the Environment= secrets
sudo systemctl daemon-reload
sudo systemctl enable --now order-tracker-bot
```

Then nginx (see `deploy/nginx.order-tracker-bot.conf.example`, proxies to `127.0.0.1:5001`
— one port per app, same pattern as an existing app on `:5000`):

```bash
sudo cp deploy/nginx.order-tracker-bot.conf.example /etc/nginx/sites-available/order-tracker-bot.conf
sudo nano /etc/nginx/sites-available/order-tracker-bot.conf   # set your real subdomain
sudo ln -s /etc/nginx/sites-available/order-tracker-bot.conf /etc/nginx/sites-enabled/
sudo nginx -t && sudo systemctl reload nginx
sudo certbot --nginx -d order-tracker.yourdomain.com
```

EF Core migrations run automatically on startup (`Database:AutoMigrate`, default `true`).

### Option B — fully Dockerized (self-contained, Sqlite)

Simpler if this is the only app on the box: `Dockerfile` + `docker-compose.yml` in this repo run the API alone,
bound to `127.0.0.1`, with a **Sqlite** database on the `/data` volume (no database container; fine for a pilot,
single instance). For SQL Server use Option A. SQL Server 2022 was checked end to end in a container: all
27 migrations apply on startup and the webhook flow works.

```bash
cp .env.example .env   # fill in WhatsApp + OpenAI credentials
export GIT_SHA=$(git rev-parse HEAD)   # shown by the bot's "version" command; unset = "unknown"
docker compose up -d --build
```

Then the same nginx step as above, but proxying to `127.0.0.1:8091` (the port
`docker-compose.yml` publishes) instead of `:5001`.

### Generating a new migration after a model change

```bash
dotnet tool install --global dotnet-ef   # once
dotnet ef migrations add <Name> \
  --project src/OrderTrackerBot.Infrastructure \
  --startup-project src/OrderTrackerBot.Api \
  --context AppDbContext \
  --output-dir Persistence/Migrations
```

## Backups and auto-restore

Backups are on by default (Sqlite only; off in Development). Until the Google Drive values below are set they go to `Backup:LocalFolder`
(default: `backups` next to the database, `/data/backups` in Docker). That covers a damaged file, **not** a lost volume or server: set up Drive for production.

With `Backup:Enabled=true` the app saves a gzip snapshot of the database (to the Drive folder once it is set up) every
`IntervalHours` (default 6, so a restore loses at most ~6 h) and keeps the newest `KeepCount` (default 40). On every start,
**before the database is opened**, it checks the file with `PRAGMA integrity_check`; if the file is corrupt or missing it is
replaced by the newest backup that downloads and passes its own integrity check (the damaged file is kept next to it as
`<db>.corrupt-<time>`) and the founder gets alert `OTB-5003`. Other codes: `OTB-5002` backup failed (alerted at most every 6 h),
`OTB-5004` corrupt or missing and not restorable: **the app then refuses to start** (also when Drive cannot be reached), so it
never carries on with an empty database. To start anyway, restore a file by hand or set `BACKUP_ENABLED=false`. A healthy database never contacts Drive at start. A fresh install with no backups just
creates a new database. The database also runs in WAL mode (`Database:SqliteWal`, default on).

One-time setup (about 10 minutes):

1. [Google Cloud Console](https://console.cloud.google.com) -> new project -> enable **Google Drive API**.
2. OAuth consent screen -> External -> add yourself as a user -> **Publish app** (status "In production"). Left in "Testing", Google expires the refresh token after 7 days and backups silently stop.
3. Credentials -> Create OAuth client ID -> *Web application* -> authorised redirect URI `https://developers.google.com/oauthplayground`. Note the client id and secret.
4. Open the [OAuth Playground](https://developers.google.com/oauthplayground) -> gear icon -> tick *Use your own OAuth credentials* and paste both -> in Step 1 enter the scope `https://www.googleapis.com/auth/drive.file` -> Authorize -> *Exchange authorization code for tokens* -> copy the **Refresh token**.
5. In Drive create a folder (e.g. `order-bot-backups`); its id is the last part of the folder URL.
6. On the server put these in `.env` next to `docker-compose.yml` and run `docker compose up -d`:
   `BACKUP_ENABLED=true`, `BACKUP_FOLDER_ID=...`, `BACKUP_CLIENT_ID=...`, `BACKUP_CLIENT_SECRET=...`, `BACKUP_REFRESH_TOKEN=...`

The `drive.file` scope only lets the bot see files it created itself, so it cannot read the rest of the Drive. Manual restore:
download a `.db.gz` from the folder, `gunzip` it, stop the app and replace the `.db` file.

## Free first 100 sellers and hourly media limits

`BILLING_FREE_SELLER_LIMIT` (default 20): the first N sellers (by registration order) are free with no time limit and never see a trial, plan or
subscription message. Seller N+1 onwards gets the normal 14-day trial and plans (keep `BILLING_ENABLED=true`). Set it to 0 to turn the free tier off.
Any seller can be moved by hand, in either direction, with `PUT /api/admin/sellers/{id}/subscription` (admin key header):
- `{"plan": "Trial"}`: back to trial. A new trial of `Billing:TrialDays` starts if the old one has ended.
- `{"plan": "Basic", "subscriptionActiveUntil": "2026-11-19T00:00:00Z"}` (or `Pro`): paid until that date.
- `{"plan": "Free"}`: free, no expiry, never billed.
Sellers among the first N (`BILLING_FREE_SELLER_LIMIT`) stay free whatever their plan. Trial-ending and weekly messages still reach only sellers who wrote in the last 24 hours.

Hourly caps per seller, rolling one hour, in memory (a restart resets them). Texts, voice notes and screenshots each have a count cap
(`MEDIA_TEXT_PER_HOUR` 150, `MEDIA_VOICE_PER_HOUR` 30, `MEDIA_IMAGE_PER_HOUR` 15; 0 = unlimited). On top of that, one USD budget per hour covers all three:
`MEDIA_FREE_USD_PER_HOUR` (default 1.00) for free sellers and `MEDIA_PAID_USD_PER_HOUR` (default 5.00) for trial and paid sellers. Each use costs an
estimate (`MediaLimits:TextUsd` 0.002, `VoiceUsd` 0.015, `ImageUsd` 0.01): these are estimates, not the OpenAI bill, so check them against the price page.
At the default numbers the three count caps add up to about $0.90, so the budget only binds if the estimates are too low. Over a limit the seller is told
to wait N minutes, and no paid call is made. Logo/banner pictures are not counted.

**Shop-wide cap.** All sellers together may spend `OPENAI_SHOP_USD_PER_HOUR` (2.00) per rolling hour and `OPENAI_SHOP_USD_PER_DAY` (10.00)
per 24 hours (`OpenAi:ShopUsdPerHour` / `ShopUsdPerDay`, 0 = no cap). At a cap no AI call is sent until older spend ages out: typed
commands keep working, other messages and voice notes get the usual "AI unavailable" handling. The founder gets `OTB-3005` at 80% and
`OTB-3006` at the cap, each at most hourly. Spend is estimated from `OpenAi:Prices`; a successful call that cannot be priced counts
`OpenAi:UnpricedCallUsd` (0.015). A restart reads the last day back from `AiCallLogs` (calls made outside a seller's message are not
logged there). Each app instance counts only its own calls.

## Error log (CSV, Google Drive, email)

With `ErrorLog:Enabled=true` (on in `docker-compose.yml`) every reported issue (`OTB-xxxx`, see below) becomes a row in a daily file
`errors-YYYY-MM-DD.csv` (Pakistan date) in `/data/logs` (the data volume): time (UTC and local), code, severity, seller business name and phone,
problem, detail, error. Every occurrence is kept, even ones the founder webhook skips because of its 10-minute cooldown.

- **Drive:** when the Drive backup credentials are set (`BACKUP_FOLDER_ID` etc.), each day's file is uploaded every 5 minutes to the `error-logs`
  subfolder of the backup folder, replacing the same file as it grows. Open it in Google Sheets.
- **Email:** set `ERRORLOG_EMAIL_TO`, `ERRORLOG_SMTP_USER` and `ERRORLOG_SMTP_PASSWORD` in `.env`. For Gmail the password is an
  **app password** (Google account -> Security -> 2-Step Verification on -> App passwords), not the normal password; the sender is the SMTP user.
  Only **errors** are emailed (warnings stay in the file), as one digest per 10 minutes at most.
- A failed upload or email is retried on the next flush and never creates a new issue (no loops).
- **Test it:** set `ERRORLOG_TEST_TOKEN=<random string>` in `.env`, recreate the container, then
  `curl -X POST http://127.0.0.1:8091/internal/test-error -H "X-Test-Token: <the token>"` reports one dummy `OTB-1001` error through the whole path
  (CSV within 5 minutes, Drive, email). Without the token the endpoint does not exist; remove the token when done.
- **New seller email:** with the same SMTP settings, `ERRORLOG_EMAIL_TO` also gets one email per brand-new seller the moment their number first
  messages the bot (phone, time, total sellers). It is sent in the background, so it never delays the seller's reply; a failure is only logged.

## Alerts and issue codes

Every failure is logged as `[OTB-xxxx] ...` and, when `FounderAlerts:WebhookUrl` is set (e.g. an n8n webhook that
forwards to Telegram/WhatsApp/email), posted as JSON: `code`, `title`, `severity`, `seller_phone`, `business_name`,
`seller_id`, `detail`, `error`, `occurred_at` and a human-readable `message`. The same code + seller is posted at most
once per 10 minutes. When a seller's message fails, the bot quotes the code back to them. Trace with
`SELECT * FROM MessageLogs WHERE Phone = '<seller_phone>' ORDER BY CreatedAt DESC`.

| Code | Meaning | Severity |
|---|---|---|
| OTB-1001 | Inbound text message processing failed | error |
| OTB-1002 | Screenshot processing failed | error |
| OTB-1003 | WhatsApp Flow submission failed | error |
| OTB-1004 | Reply to unsupported media (voice/file) failed | warning |
| OTB-2001 | WhatsApp rejected an outbound message (e.g. outside the 24h window) | warning |
| OTB-2002 | WhatsApp send threw (network/exception) | error |
| OTB-2003 | WhatsApp access token rejected (401/403) — renew the token | error |
| OTB-3001 | OpenAI order analysis failed (bot fell back to a clarification prompt) | error |
| OTB-4001 | Instagram comment processing failed | error |
| OTB-5001 | Scheduled job (weekly summary / trial reminder / token refresh) failed | error |

Codes live in `IssueCodes` (`Application/Abstractions/IIssueReporter.cs`); never renumber a shipped code.

## Shortcuts: quick buttons and "/" commands

Sellers shouldn't have to remember command words:

- **Quick-action buttons** — after a finished reply (nothing pending, and the reply didn't already carry its own buttons/list) the bot
  adds three tappable buttons: *Guide · Naya order · Menu* (Urdu-script labels for Urdu sellers). The first time it explains
  them; `shortcut off` / `shortcut on` turns them off/on per seller. Global switch: `Features:ShortcutButtons` (default `true`). Order-draft Save / Edit / Cancel buttons: `Features:ConfirmButtons`; did-you-mean product taps: `Features:SuggestionButtons` (both default `true`).
  The button labels are real commands — a tapped button arrives as that text.
- **"/" commands** — WhatsApp lists a business's commands when the user types `/`. Register them once per phone number (they map to
  the typed commands via `CommandParser.SlashCommands`; keep the two in sync — a test checks that):

```bash
curl -X POST "https://graph.facebook.com/v23.0/$PHONE_NUMBER_ID/conversational_automation" \
  -H "Authorization: Bearer $WHATSAPP_ACCESS_TOKEN" -H "Content-Type: application/json" \
  -d @deploy/whatsapp-conversational-components.json
```

  The same file also sets three ice breakers (tappable prompts WhatsApp shows in a chat that has no messages yet).

## Receipt settings, thermal printers and email receipts

Per-seller commands (all in chat, Roman Urdu / English): `receipt settings`, `receipt size 80mm|58mm|A5|A4`, `receipt header <line>` (under the shop name), `receipt contact <line>` (email / phones / address line), `receipt footer <line>` (`off` to clear each),
`note 12 <text>` (order note, also printed on the receipt; `note 12 off`), `email ali@shop.com`, `email receipt 12 [to buyer@mail.com]`, `printer` (how to print).

- The bot never talks to a printer. It makes the PDF in the chosen paper size (80mm / 58mm are continuous-height thermal rolls) and the seller prints it
  from their phone (e.g. RawBT / Bluetooth Print for Bluetooth thermal printers) or computer. The `printer` command explains the steps.
- Email is off until `MerchantEmail:SmtpUser` and `MerchantEmail:SmtpPassword` are set (compose: `MERCHANT_EMAIL_USER`, `MERCHANT_EMAIL_PASSWORD`; host/port default to Gmail STARTTLS 587).
  Gmail SMTP is fine to try it; for real volume use a transactional provider (SES, SendGrid, Resend) on your own domain with SPF/DKIM. At most 20 emails per seller per hour (in memory).
  By default a receipt goes to the seller's own saved address; it goes to someone else only when the seller types that address in the command.
- New `Sellers` columns `Email`, `ReceiptSize`, `ReceiptFooter`, `ReceiptHeader`, `ReceiptContact` are added on Sqlite by the patcher; **SQL Server needs a migration**. `reset account` clears them.

## Labels, barcode scanner and cash drawer

- **Labels:** `label 12` (parcel label PDF: from/to, COD amount, items, tracking), `business label` (shop sticker), `label size 4x6|a6|50x30`. Print on a 4x6 thermal label printer or an A6 sheet.
- **Scanner:** give each product a code once (`barcode Lawn Suit 8961234567890`), then scan with a USB/Bluetooth scanner (it types the code into the WhatsApp chat). Each scan adds a piece to a cart;
  `scan done` starts the order, `scan cart`, `scan clear`. Codes that are not a product's barcode are ignored by the scanner logic. Reading barcodes from photos is not supported.
- **Cash drawer:** `drawer open 5000`, `cash in 500 <why>`, `cash out 300 <why>`, `cash sale 1200`, `drawer` (what it should hold), `drawer close <counted>` (shows the difference), `drawer history`.
  COD orders marked paid while the drawer is open count as cash; bank/wallet payments do not. New tables `CashDrawerSessions` and `CashMovements`: Sqlite patcher creates them, SQL Server needs a migration.

## Courier / gateway payouts

`payout pending` (what couriers still owe for delivered COD orders, by courier), `payout 11700 TCS orders 1 2 3 fee 300` (money arrived: orders settle, are marked paid, and the amount is checked against what they should have brought),
`payouts` / `payout list`, `payout skip 12 13` (cash came directly), `payout undo`. New table `Payouts` and `Orders.PayoutId` / `PayoutSettledAt`: Sqlite patcher creates them, SQL Server needs a migration.

## Known limitations / roadmap

These match the spec's own version tags (V2/V3/V4) and are intentionally out of scope
for this first pass:

- **Weekly summary** (proactive, scheduled) — not wired to a scheduler yet; the query
  logic would reuse `SendTodaysSummaryAsync`-style aggregation, triggered by a hosted
  `BackgroundService`/cron instead of an inbound message.
- **Safepay payment gateway** — `payment link` degrades gracefully to a placeholder
  message when a seller has a Safepay payment method; wiring the real hosted-checkout
  API call and webhook-driven auto-confirmation is a follow-up.
- **WhatsApp broadcast** — `broadcast: ...` records the campaign intent but does not
  call Meta's template-message API; Meta requires a pre-approved message template for
  any send outside the 24h customer-service window, which needs to be set up per seller
  first.
- **Customer sentiment logging** (screen "10d" in the spec) — schema (`CustomerFeedback`)
  is in place; no command wires it up yet.
- **Multiple unresolved catalog products in one order** — if an order names two products
  neither of which matches the catalog, only the first is walked through the
  add-new/map-existing flow; this is a rare case for the typical 1–2 item order.
- Day-boundary calculations (`orders today`, `today's summary`) use UTC, not a
  per-seller timezone.
