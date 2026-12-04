# Seller message wording review (2026-12-04)

Analysis only. No message or code changed. Full list of all 1429 messages (key, file:line, current text, content type, flags):
`docs/message-wording-inventory.csv`.

Method: automated pattern scan of all Roman Urdu messages, manual reading of the main files (menu, onboarding, guidance, order-flow,
commands, howto, voice-confirm, model-first; some only in part), code trace for the DB and AI paths. Flags are pattern hits: check each
before editing. English and Urdu-script quality was not reviewed (every key exists in both).

## Final wording principles

1. Explain the problem in everyday Roman Urdu.
2. Tell the seller exactly what to do next.
3. Include a real, valid, copyable command wherever useful.
4. Keep command keywords, numbers, placeholders and syntax unchanged.
5. Ask one question at a time.
6. Never suggest an operation the bot does not support.
7. For uncertain financial or destructive actions, ask for confirmation instead of guessing.
8. Keep messages short, clear and practical for WhatsApp.

Status (2026-12-04): the top 12 problems, the "Reply" / "price updated" instructions and the other flagged hard words, English status lines,
`<x>` placeholders and spelling / example-word variants are reworded. The inventory CSV was regenerated afterwards: 62 messages still carry a
pattern flag, mostly `tech-word` (COD, margin) and `long`; those were left as they are. Unflagged messages were not checked against the
principles. "reply" as a noun or command is unchanged. The tables below describe the wording before these changes.

## 1. DB-bound and AI-bound

| Layer | What | Where |
|---|---|---|
| DB wording | All 1429 messages, both translations and industry wording are seeded into `MessageTemplateRows`. An active row overrides the JSON. A changed JSON text only reaches rows nobody edited. Synced on each scheduler tick. | `Templates/TemplateStore.cs` |
| Static | 571 messages with no slots | inventory CSV |
| Dynamic | 850 messages with `{0}` slots, filled by code: DB data (orders, money, names), the seller's own words, or examples. Not classified slot by slot. | inventory CSV |
| AI | 8 keys flagged `AI`, below | |

| AI text | Key / place | Fallback |
|---|---|---|
| Drafted reply to a buyer question | `support.001` (`ConversationEngine.Support.cs:25`) | template reply; seller confirms |
| Clarifying question, fully AI-written | `model-first.clarify` (`ConversationEngine.ModelFirst.cs:510`) | none for wording |
| Command guess | `ai-guess.001` | seller taps to confirm |
| Voice transcript, understood steps, matched name | `voice-heard.001`, `voice-heard.002`, `voice-confirm.020` | |
| Picture reading | `voice-confirm.021` | seller says YES |
| "🤖 Insight" on trending report | `ConversationEngine.Flows.cs:204` | line omitted |
| "🤖 Suggestion" on slow movers (`flows.010`) | `ConversationEngine.Flows.cs:237` | fixed text in code |
| Translation of text with no hand-written match | `TranslatingSender.cs` | Roman Urdu original; rejected if numbers change |

Side finding: `Flows.cs:205`, `:238` and the `📈 Trending` headers at `:201-202` are prose literals in code, so they are not DB-editable.
The fallback "Suggestion: Inpe discount code try karein..." is one of them.

## 2. Main problems, in priority order

| # | Current | Where | Better |
|---|---|---|---|
| 1 | `Reply YES to save, ya EDIT to fix.` | order-flow.050 | `Save ke liye YES likhein. Badalne ke liye EDIT likhein.` |
| 2 | `Customer ka naam missing — bataiye?` | order-flow.006 | `Customer ka naam kya hai? Naam likh kar bhejein.` |
| 3 | `✅ Order #{0} marked as PAID.` | commands.030 | `✅ Order #{0} ki payment mil gayi.` |
| 4 | `✅ {0} price updated: {1} → {2}` | commands.027 | `✅ {0} ki qeemat badal gayi: {1} → {2}` |
| 5 | `...(AI service available nahi)...` | onboarding.001 | `⚠️ Abhi main yeh order parh nahi pa raha. Thori der baad dobara bhejein.` |
| 6 | `Bot aapke jawab ka muntazir hai...` | guidance.017 | `Upar wale sawal ka jawab dein, ya "cancel" likhein.` |
| 7 | `Maazrat, samajh nahi aaya.` | onboarding.019 | `Maaf kijiye, ...` (as the other 59) |
| 8 | `Thoda confusion hai — 2 alag orders...` | order-flow.003 | `Yeh 2 alag orders hain, ya 1 order?` |
| 9 | `drawer close <gine hue paise>` | cash-drawer.004 | `Shaam ko likhein: drawer close 12000` |
| 10 | `receipt size 80mm\|58mm\|A5\|A4`, `[text]` | menu.settings | one real example per line |
| 11 | `Yeh koi order nahi mila.` style dead ends | e.g. commands2.013, flows.005, customfields.028 | add what to type next (project tone rule) |
| 12 | `menu.reports` mixes bullets, English commands and prose | menu.json:6 | same layout as `menu.orders`: heading, then command lines |

## 3. Consistency (pick one word, use everywhere)

| Idea | Used now (count) | Suggest |
|---|---|---|
| example | jaise 151, e.g. 17, misaal 6, Format: 2, maslan 1 | Jaise |
| price | price 92, qeemat 26, rate 21 | price |
| save | save 114, darj 19 | save |
| cancel | cancel 76, mansookh 4, khatam kar 1 | cancel |
| change | badal 50, edit 20, tabdeeli 11 | badlein |
| details | detail 21, tafseel 17, maloomat 3 | tafseel |
| this | Yeh 156, Ye 18 | Yeh |
| yes | `YES` 52, `Haan ke liye` 14 (overlaps) | `Haan ke liye YES, nahi ke liye NO` |
| spelling | qism/qisam, zaban/zubaan, bohat/bohot | qism, zaban, bohot |

Hard words to replace: muntazir, marhala (step), ikhtiyari (zaroori nahi), daryaft (pooch), mansookh (cancel), ankon / hindse (digits),
bamuqabla (muqabla), muddat (time), wasooli (mila hua paisa), rehnumai (madad), mukammal (poora).

## 4. Format standard to adopt

1. First line: icon + result ("✅ Order save ho gaya (#12)").
2. One fact per line.
3. Last line: one next step, with a real example to copy.
4. One question per message.
5. Fixed icons: ✅ done, ⚠️ problem, ❓ question, ℹ️ info.
6. About 10 lines at most; longer help splits by button. 11 messages exceed 500 characters or 14 lines.
7. Onboarding first message shows both scripts (onboarding.030/031): intentional before language choice, keep.

## 5. Scan counts (205 messages flagged; one can have several flags)

| Flag | Count |
|---|---|
| tech / business jargon (includes COD, margin: some are fine for sellers) | 42 |
| English sentence or status word | 41 |
| formal / rare word | 35 |
| `<x>`, `[x]`, `a\|b` syntax | 32 |
| spelling variant | 28 |
| mixed example label | 25 |
| "Reply" | 13 |
| too long | 11 |

## 6. If wording is changed later

- Tests match fragments such as "nahi mila" and "samajh nahi aaya": keep them.
- Update English and Urdu-script files with the same slots.
- Rows edited in the database will not receive the new JSON text.
- AI text (section 1) is improved in the prompt, not in templates.
