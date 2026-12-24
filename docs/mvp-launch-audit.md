# MVP launch audit: ready for the first customer? (2026-12-15)

> Snapshot of 2026-12-15. Current status and next steps: `docs/post-audit-roadmap.md`.

Scope: `main` at `581d16c`, run locally on Windows. Everything marked **measured** was run today; **read** means I read the code or config and ran nothing; **not checked** means no evidence either way.

## Verdict

**Conditional go for a supervised first customer (you watching the chat, one number, one shop). Not a go for unsupervised use.**

The plumbing is solid: build clean, every non-live test passes, the money / stock / undo / webhook paths are tested, and every write is confirmed before it saves. What is not yet proven is the AI's reading of real seller speech: the model-first understanding step misses its own accuracy gates, and voice has never been measured on real speech. Fix the three "before first customer" items, then onboard with eyes on the logs.

## Measured today

| Check | Result |
|---|---|
| `dotnet build` | 0 warnings, 0 errors |
| `dotnet test` (all, offline) | **6,171 passed, 0 failed, 40 skipped** (3 min 7 s). `CLAUDE.md` still says about 4,500 / 8: stale |
| Live eval, `TurnUnderstandingEval` (156 hand-written sentences, `gpt-4o-mini`) | **144/156 = 92%**; gate is 95%, so it **fails** |
| Live eval, `TurnFixtureEval` (300 labelled messages, production path) | **247/300 = 82%** (CI 78–86%); gate 90%, so it **fails** |
| Same eval, wrong number or name | 2 of 62 rows that carry one (3.2%); plan limit is 2% |
| Same eval by group | order 91%, status 92%, catalog 96%, day 87%, payment 84%, **chat 65%, out-of-scope 68%**; sentences the model had to read 68%, sentences the parser caught 95% |
| Model latency (turn call only) | median 3.1 s, worst 10.7 s |
| OpenAI key | works (the 401 from 2026-12-08 is gone) |

How to read the accuracy numbers: a wrong reading does not write bad data, because every order, status change and cancel is shown with Save / Yes first. The cost of a miss is a clarifying question or a "samajh nahi aaya", not a wrong order. Three of the 12 misses in the 156 set were right-action-wrong-field-label rows (the eval counts them wrong) and the 300 set is cleaner than real speech, so the true real-world rate is probably worse, not better. Only the pilot tells you.

Misses worth fixing in the prompt (not with keyword rules, per `CLAUDE.md`): `kal wala order rehne dein` (cancel read as a question), `us ka number … add kar do` (edit_customer read as add_customer), `frock ka stock 100 kar do` and `Add 20 pieces of Pepsi 1.5L` (stock change read as a question), bare `nahi yaar`.

## Findings

### Fix before the first customer

1. **A live OpenAI key sits in plaintext in `src/OrderTrackerBot.Api/appsettings.json`.** It is **not** in git: the file is marked skip-worktree locally, `HEAD` has no `sk-proj-` match and the history has none. The danger is that skip-worktree hides it: one `git update-index --no-skip-worktree` plus a commit publishes it to the public-looking GitHub remote. It was also read into tooling transcripts during this audit. Action: **rotate the key**, put the new one only in an environment variable / `.env` (docker compose already reads `OPENAI_API_KEY`), and clear the file's value.
2. **Backups are off by default** (`Backup__Enabled: false` in `docker-compose.yml`, `Backup:Enabled` false in `appsettings.json`). Production runs Sqlite in a single Docker volume, so a lost volume loses every order. Turn Drive backup on and do one restore test before the customer's first real order. *(read)*
3. **Decide the accuracy bar and the supervised-pilot rules.** 82–92% on clean test sentences is below your own gates (90% / 95%). Either improve the prompt until the two evals pass, or launch knowing roughly one in five loose sentences gets a question instead of an answer, and tell the customer that the typed fixed commands (`orders today`, `mark 3 shipped`) always work.

### Fix in the first week

4. **Latency.** Median 3.1 s per free-text turn, worst 10.7 s, on top of WhatsApp delivery. A seller will feel the long ones. Send a "typing" or short acknowledgement for turns that go to the model, or test `gpt-4o` against `gpt-4o-mini` on cost and speed using the existing eval (it prints both).
5. **Seller text is logged** (`Features:TurnLog` on, `NotUnderstood … text=`). It is useful for fixing misses, but it is the seller's private business chat. Tell the customer, or turn it off for them.
6. **Voice is unmeasured on real speech.** The voice eval rows are typed transcripts. The 2026-12-08 test found Urdu spoken amounts misread (`بائیس سو` as 250). Since then the code checks spoken amounts in code (`SpokenNumbers`, quote checks), so a bad amount is stopped rather than saved, but the pass rate on real recordings is unknown. For the first customer, say "type orders; voice is in testing" or review each voice order yourself.
7. **First-run timing never recorded.** `docs/first-run-checklist.md` has its result lines empty. Time one real onboarding on a fresh number.
8. **Test baseline in `CLAUDE.md` is stale** (about 4,500 / 8 vs 6,171 / 40). Update after you decide the numbers above.

### Known, accepted for a first customer

9. Database choice: `appsettings.json` defaults to SQL Server with `changeme` as the password, but docker-compose overrides to Sqlite, so a Docker deploy uses Sqlite. Do not run the default config on a server. No migration has been applied to a live SQL Server (not verifiable here). Stay on Sqlite for the pilot.
10. The webhook lock is in-process: run **one** app instance only.
11. Partly covered or uncovered cases from the 2026-11-27 QA audit that are still open: TC25 (no duplicate customer after PhoneLater), TC32 ("free de do" cannot zero a price), TC35 (decimal quantity of a piece-sold product), TC37–38 (three buyers; per-buyer missing phone), TC60 (worker killed mid-save). The four hard gaps from that audit (stock oversell, zero or negative quantity, no quantity limit, same-name customers) are fixed.
12. Payments, discounts and loyalty are off (`Features:Payments/Discounts/Loyalty` false) and `MvpOnly` is on: the customer gets order, status, day summary, catalog. Say so up front.

## What is in good shape *(read, and covered by passing tests)*

- **Webhook security:** signature required outside Development; an empty verify token never matches; Meta retries de-duplicated by message id; messages persisted before the 200.
- **Admin API:** disabled (503) until `Admin:ApiKey` is set; Swagger is Development-only.
- **Money and stock:** one `OrderMoney` source, stock footprint deltas on every edit, oversell guard, rollback on failed save, undo restores stock, double-tap saves once.
- **AI cost control:** per-shop USD caps (`ShopUsdPerHour` 2.00, `ShopUsdPerDay` 10.00) and per-type media limits; free sellers capped at 20.
- **Degradation:** with no key or an OpenAI outage the fixed commands still work and the rest gets a clear message, not a guess.
- **Pakistan time** through `SellerClock`; error log on by default in docker-compose.

## Go-live checklist

- [ ] Rotate the OpenAI key; store it only in the environment; blank it in `appsettings.json`
- [ ] Set `WHATSAPP_APP_SECRET`, `WHATSAPP_VERIFY_TOKEN`, `ADMIN_API_KEY`, `FOUNDER_ALERTS_WEBHOOK_URL` in the server `.env`
- [ ] `BACKUP_ENABLED=true` with Drive credentials; restore once into a scratch copy
- [ ] `docker compose up -d --build` with `GIT_SHA` set; `/health` and `version` answer
- [ ] Send the real WhatsApp number a first message end to end (never done against Meta's live API in these tests)
- [ ] Time the first-run checklist on a fresh number
- [ ] Tell the customer: typed commands always work, voice is in testing, text is logged for fixing
- [ ] Watch `NotUnderstood` lines daily for two weeks; every miss becomes a row in `TurnUnderstandingEval.Cases`
- [ ] Re-run both live evals after each prompt change (`OTB_TURN_EVAL=1`, `OTB_TURN_LIVE=1`, `OPENAI_API_KEY` set), then update the baseline in `CLAUDE.md`

## Not checked

Real WhatsApp delivery and templates approved by Meta, real recorded voice, the deployed server (nginx, TLS, firewall), SQL Server upgrade on live data, behaviour under two simultaneous sellers, and the client dashboard login.
