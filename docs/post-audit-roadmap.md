# Post-audit roadmap (2026-12-24)

Follows `docs/mvp-launch-audit.md` (2026-12-15). The MVP **code guardrails are complete**; what is left is operations, live checks and
real-seller evidence. The audit verdict still stands: go for a supervised first customer, not for unsupervised use.

## Code guardrails: done

Full offline run on 2026-12-24: **7,143 passed, 24 skipped, 0 failed** (7,167 total). The skipped tests are opt-in (live OpenAI / WhatsApp, performance).

| Guardrail | State | Where |
|---|---|---|
| `Discounts` | Off in every deployed config (also `Loyalty`, `Payments`, `OldDataImport`); a typed command answers "not active" | `appsettings*.json`, `MvpScopeGuardrailTests` |
| `LedgerOcr` | Off in every deployed config | `appsettings*.json`, `MvpScopeGuardrailTests` |
| Voice confirmations | Status, payment and customer edits heard in a voice note, and all risky commands, wait for a YES | `ActionRisk.VoiceConfirmCommands` / `RiskyCommands`, `ActionRiskTests` |
| Outbound tags | `[STG]` on Staging, none on Production, `[DEV]` everywhere else | `WhatsAppSender`, `OutboundLimitsTests` |
| Customer purge tenant scope | Order deletion filters on `SellerId` | `ConversationEngine.Customers.cs`, `PurgeExpiredCustomersAsync` |

Feature freeze applies through all three phases: no new scorer, intent rule or edge-case logic without 3+ real seller failures (`CLAUDE.md`).

## Phase 1: production ops and live Meta smoke test

- [ ] Rotate the OpenAI key named in the audit; keep it only in the server environment
- [ ] Set `WHATSAPP_APP_SECRET`, `WHATSAPP_VERIFY_TOKEN`, `ADMIN_API_KEY`, `FOUNDER_ALERTS_WEBHOOK_URL`
- [ ] Configure Drive backup and restore one backup into a scratch copy. Compose has backups on by default, but without the Drive values they go to the same volume as the database, so a lost volume loses both
- [ ] Deploy one instance on Sqlite with `GIT_SHA` set; `/health` and `version` answer. `appsettings.Production.json` says `SqlServer`: keep the Sqlite override from `docker-compose.yml` / `deploy/order-tracker-bot.service.example`
- [ ] Meta smoke test on the real number: text, button tap, voice note and photo in; reply, buttons and document out; no `[DEV]` / `[STG]` tag
- [ ] Run `LiveShopkeeperE2E` once (`RUN_LIVE_E2E`, see `CLAUDE.md`)
- [ ] Re-run both live turn evals. The audit's 92% / 82% were measured on `gpt-4o-mini`; the default is now `gpt-5.4-mini`, so they do not describe the current setup
- [ ] Time `docs/first-run-checklist.md` on a fresh number

**Exit:** every box ticked, one full order (create, ship, mark paid, day summary) done on the live number, and one restore proven.

## Phase 2: two-week supervised pilot and `NotUnderstood` log mining

- [ ] One shop, one number, chats read daily. Tell the seller: typed commands always work, voice is in testing, messages are logged for fixing
- [ ] Daily: the queries in `docs/LAUNCH_MONITORING.md` plus the `NotUnderstood` log lines
- [ ] Record each real failure (date, seller, what was typed). The same failure 3+ times gets a fix: a row in `TurnUnderstandingEval.Cases`, then the prompt / action list, never a keyword guard
- [ ] Re-run the live evals after each prompt change
- [ ] Review every voice order by hand

**Exit:** 14 days with no wrong saved amount, lost order or cross-seller data; live evals at their gates (95% / 90%); first-message order success rate recorded for the full 14 days.

## Phase 3: real-audio eval and multi-shop scaling

- [ ] Build a labelled set of real voice notes from the pilot, with the seller's consent, kept out of git. Today's voice evals start from typed transcripts and do not measure speech-to-text
- [ ] Measure audio to saved order, with amounts and quantities scored separately; set the gate before the first run
- [ ] Add shops in small steps, checking latency, OpenAI cost per shop and the daily queries at each step
- [ ] Before a second app instance: the per-sender lock is in-process, so add sticky routing or a DB lock
- [ ] Before SQL Server: apply the migrations to a live server copy first (never done, per `CLAUDE.md`)

**Exit:** voice gate met on real audio, and several shops running without daily hand-holding.
