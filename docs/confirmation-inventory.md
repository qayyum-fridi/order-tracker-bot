# Confirmation inventory

**Status: inventory, 2026-12-04, at commit `7782845`. Uncommitted. Identifies gaps; fixes nothing and approves nothing. A second pass the same day traced the rows first left open; what is still untraced is listed in section 4.**

## How to read this

| Mark | Meaning |
|---|---|
| **[C]** | Confirmed: read in the code. [C] alone is not runtime-proven. |
| **[T]** | Also shown by a test run (section 3.1). |
| **[I]** | Inferred from code that was read, with a step not traced. |
| **[U]** | Unverified or not traced. |

Paths are under `src/OrderTrackerBot.Application/Conversation/` unless noted. `CE` = `ConversationEngine`. "ctx" = `SessionContextData`, stored as JSON in `Sessions.ContextJson`. "Tests" lists test files that reference the flow; unless a test is named, its assertions were not reviewed. `Confirmation/ConfirmationAcceptanceTests.cs` is opt-in (`OTB_CONFIRM_ACCEPT=1`) and describes **target** rules, not current behaviour.

## 0. Behaviour shared by all flows

### Words

- [C] Yes (`CommandParser.cs:2414-2435`): yes, y, ha, haan, han, hanji, ji, jee, "ji haan", ہاں, جی and close variants.
- [C] No: no, n, nahi, nahin, nhi, nai, نہیں.
- [C] Acknowledgement (ok, okay, theek hai, 👍, ✅) counts as consent for the single order draft (`CE.OrderFlow.cs:906`).

### Buttons

- [C] Outbound button ids are `btn_1`…; inbound keeps only the title (`WhatsAppWebhookPayload.cs:104`). A tap is the same as typing its label; no tap identifies which question it came from.
- [C] "✅ Save / ✏️ Edit / ❌ Cancel" act only in `AwaitingOrderConfirmation`, otherwise `engine.002` (`CE.cs:305-315`). Pending product reads them first (`CE.ProductConfirm.cs:109`).
- [C] `AskYesNoAsync` sends "Yes"/"No" buttons when `Features:ConfirmButtons` (default true, `CE.cs:980`) and the body is ≤ 1000 characters (`CE.cs:886-892`).

### Order of processing

[C] `CE.cs:112-543`: inactive seller → cut-off queued turn report → miss-tap learning → **word-fix answer** → **voice/picture confirmation** → core: usage cap → button label restore → sales mode → tapped job → tap cart → **pending product** → product suggestion taps → draft buttons → guidance → account reset command (from any state) → login/logout → onboarding → billing → stale guided answer → expiry drops → leave-draft check → picture label → typed parking → AI yes/no → mid-flow AI routing → state handler → save.

[C] Handler replies are sent before the end-of-turn `PersistAsync` save, except where a handler saves itself.

### AI and voice reading of yes/no

- [C] With `Features:DynamicAnswers` (on in `appsettings.json`), a reply of ≤ 6 words with no digits can be read as yes/no by AI in: order draft, multi-order, duplicate, loyalty, support reply, import (`CE.DynamicAnswers.cs:20-34`). It must quote words from the message. This conflicts with the target test `Order_an_AI_that_reads_free_text_as_yes_cannot_authorise_the_write`.
- [C] Spoken everyday yes/no (≤ 3 words) maps to "yes"/"no" for all `Awaiting*Confirmation` states **except** model confirmation (`CE.Media.cs:540-588`). [U] What a spoken "haan" does at a model confirmation: it goes to the AI rewrite; result not traced.
- [C] Mid-flow AI routing (`CE.OrderFlow.cs` ~1900-2000) can classify a longer reply as new order / cancel / other, reset flow context and go Idle. Covers most confirmation states; **not** reset, voice, model confirmation. Obvious replies (yes/no/ack, ≤ 2 words, ≤ 3 digits, buttons, phone) skip it.

### Parking and queue

- [C] Typed new request at model, cancel, bulk, duplicate, COD or delete-customer questions is queued and the question stays (`CE.Parking.cs:28-40`). Voice parking covers more states (`:15-22`).
- [C] `ctx.ModelQueue` entries are `(TurnAction, Message)` with no timestamp, size limit or visible expiry. A turn cut off mid-run is reported, not re-run.

### Delivery, concurrency, storage

- [C] One message per sender at a time, in-process lock; message id claimed before handling (`WebhookMessageGate.cs:34-70`). Several instances are not covered.
- [C] A message that had started before a crash is not re-run; the seller gets an interrupted notice (`WebhookInbox.cs:137-153`). A crash between a domain commit and the end-of-turn save can leave the question open with the action already done [I].
- [C] Concurrency tokens exist only on `Order.Version`, `Product.StockQty`, `ConfirmationRecord.Version`. `ConversationSession` has none.
- [C] `ConfirmationRecords` / `SafetyGateway` serve only typed cancel and model status change. `PendingActions` holds guided questions, not approvals. Everything else lives in ctx.

### Message ownership

No component picks one owner for a message. Each pending item is offered the message in a fixed order, and the first that takes it wins.

| Order | Claimant | Takes | Left pending when it does not take it? |
|---|---|---|---|
| 1 | Word fix / AI guess | yes, no; runs before everything | No: cleared by any message [C] |
| 2 | Voice/picture question (its state) | yes label, yes, no; other text drops it | No [C] |
| 3 | Sales-mode answer | its words; "1"/"2" only on the next message | Partly [C] |
| 4 | Tapped job | a number, when Idle (price writes; others become commands) | No: cleared by the next message reaching this step [C] |
| 5 | Tap cart (Idle) | cart taps, quantities, product words | No on a non-cart message [C] |
| 6 | Pending product (**any state**) | yes, no, "cost N", corrections | No: other text drops it, then continues down [C] |
| 7 | Draft buttons, account reset, billing | their own words | — |
| 8 | Draft expiry/leave, picture label, parking, AI yes/no, mid-flow routing | may rewrite, queue or reset | — |
| 9 | Current `ConversationState` handler | per flow | per flow |
| 10 | Idle claimants: agent awaiting/pending, order-for-customer, price wait | product lines, amounts | per flow |

- [C] A bare number while Idle goes to a tapped price job before a price wait.
- [I] With a pending product beside a state question, "yes" saves the product and leaves the state question open; an unrelated message destroys the pending product and is then read as the state's answer. [U] Which command sequences actually produce that pair; no test of it was run.
- [C] `ResetFlowContext` (`CE.Media.cs:1509-1521`) does not clear `ModelEdit`, `ConfirmationId`, bulk, cancel, COD, loyalty or delete-customer payloads; they stay in ctx after the state changes.
- [C] Images, documents, form submissions and the client API do not pass through this order. [C] The client API changes order status (`Api/Client/ClientOrderStatus.cs`, `ClientBulkOrders.cs`) and is not behind the webhook's per-sender lock, so it can change a bulk or COD target while the question is open.

## 1. `Awaiting*Confirmation` flows

Field order: **Trigger/prompt · Payload · Yes / No / button / other · Expiry, stale target · Atomic, reversible, external · Tests · Gaps/uncertainty**.

### 1.1 Order draft (`AwaitingOrderConfirmation`)
- **Trigger:** complete draft; preview with Save/Edit/Cancel buttons. `CE.OrderFlow.cs:780-800, 903-1060`.
- **Payload:** `PendingOrder`, `PendingOrderAskedAt`. Items carry product ids where matched.
- **Replies:** [C] yes or acknowledgement saves; edits (advance, delivery, discount, field, item) change and re-show; cancel words or a real command leave the draft (`:850-888`); numbered cancel run is refused; other replies re-show.
- **Expiry/stale:** [C] yes valid 20 min (`DraftConfirmation.IsFresh`); 20 min idle drop (`CE.cs:383`). Stock re-checked at save. [T] **A changed preview does not restart the 10 minutes** (`Order_a_changed_preview_restarts_the_ten_minutes` fails). [U] Price/customer drift between preview and save.
- **Effect:** [C] save runs in a transaction. [I] undoable via normal undo. No buyer message.
- **Tests:** acceptance tests (order block), `ConfirmationPolicyTests`, `ConfirmButtonTests`, `ConversationEngineTests`, `OrderCrashWindowTests`.

### 1.2 Multi-order (`AwaitingMultiOrderConfirmation`)
- **Trigger:** several complete drafts, numbered list, text only. `CE.OrderFlow.cs:249-259, 1068-1100`.
- **Payload:** `MultiOrders`.
- **Replies:** [C] yes saves all; a number saves that one and reports the others left out; otherwise `order-flow.014`, question kept. Commands/cancel can leave it (`:850-888`).
- **Expiry/stale:** [C] no `IsFresh` check; the 20 min idle drop requires `PendingOrder`, which this path does not set → **no expiry** [I]. Stock re-checked.
- **Effect:** [C] all-or-nothing transaction.
- **Tests:** `SaveTransactionTests` (`MultiOrder_FailureOnSecondOrder_SavesNeither`, `MultiOrder_Confirmed_SavesBoth`). Expiry/stale not in the acceptance suite.

### 1.3 Duplicate order (`AwaitingDuplicateOrderConfirmation`)
- **Trigger:** similar recent order; `order-flow.008` lists "1️⃣ save / 2️⃣ cancel", sent through `AskYesNoAsync` (`CE.OrderFlow.cs:593-600`).
- **Payload:** `PendingOrder` with `DuplicateOfOrderId`.
- **Replies:** [C] only "1" saves, "2" drops; Help/Menu run; **everything else, including "Yes"/"No", gets `order-flow.019` and the question stays** (`:1674-1712`).
- **GAP [C by reading, not executed]:** with `ConfirmButtons` on (default), the buttons shown are "Yes" and "No", and neither is accepted. AI-read and spoken yes/no also arrive as "yes"/"no" and are rejected. No mapping to 1/2 was found.
- **Expiry/stale:** [C] none seen (not in the idle-drop list). Stock re-checked on "1".
- **Effect:** same save as 1.1.
- **Tests:** `ConversationEngineTests.DuplicateOrderConfirmation_HelpOrMenu_...` (uses "1"; its engine has `ConfirmButtons` off), `ConfirmationHarness`, `RealShopSimulationTests`. No test of the buttons found.

### 1.4 Typed cancel (`AwaitingCancelConfirmation`)
- **Trigger:** cancel command. `CE.Commands2.cs:16-103`.
- **Payload:** `ConfirmationRecords` row (id in `ConfirmationId`); legacy `CancelOrderId`.
- **Replies:** [C] yes cancels; any non-yes rejects (`commands2.002`) unless parked first.
- **Expiry/stale:** [C] gateway: 10 min and order version. Legacy branch: existence only.
- **Effect:** [C] `ActionLog` (undoable), stock footprint, correction record.
- **Tests:** acceptance tests (cancel block), `ConfirmationScopeTests`, `TurnDecisionTests`, `VoiceYesNoTests`.
- **Gaps:** [C] `AuthorizeAsync` does not close earlier pending records; `ReauthorizeAsync` does not check the record's `Action`.

### 1.5 Bulk status (`AwaitingBulkStatusConfirmation`)
- **Trigger:** mark all pending shipped (`CE.Commands2.cs:157-174`), all today delivered (`:118-132`), "deliver all shipped" tap (`CE.TapFlow.cs` `AskDeliverAllShippedAsync`).
- **Payload:** `BulkStatusOrderIds`, `BulkStatusTarget` (not set by the shipped trigger).
- **Replies:** [C] yes applies; non-yes drops (`:177-210`).
- **Expiry/stale:** [C] none. Delivered path keeps only orders still Shipped. **Shipped path excludes only Cancelled/Returned, so an order delivered meanwhile goes back to Shipped.**
- **Effect:** [C] delivered path adds `ActionLog` (undoable); **shipped path adds none**. Applies stock.
- **Tests:** acceptance `Bulk_*`, `ConfirmationScopeTests`.

### 1.6 COD collected (`AwaitingCodCollectedConfirmation`)
- **Trigger:** `CE.Commands.cs` ~1828-1838. **Payload:** `CodCollectedOrderId`.
- **Replies:** [C] yes marks fully paid; non-yes runs a non-negative command, otherwise silent (`CE.Flows.cs:12-31`).
- **Expiry/stale:** [C] none; no status re-check.
- **Effect:** [C] `MarkFullyPaid` (undoable).
- **Tests:** `ConfirmationScopeTests`, `SimulationFindingsTests`, `LabelScanDrawerTests`, `MockupFeatureTests`.

### 1.7 Account reset (`AwaitingResetConfirmation`)
- **Trigger:** reset command from any state. `CE.Commands2.cs:626-675`, `ResetConfirmation.cs`.
- **Payload:** `ResetAskedAt`, `ResetGenerationId`.
- **Replies:** [C] yes executes; non-yes aborts (`commands2.033`).
- **Expiry/stale:** [C] 10 min, generation id, atomic claim on the session.
- **Effect:** [C] one `SaveChanges`; **irreversible**.
- **Tests:** `ResetConfirmationTests` (window, generation, repeat yes, no), `ClaimAcrossConnectionsTests`.

### 1.8 Delete customer (`AwaitingDeleteCustomerConfirmation`)
- **Trigger:** delete command. `CE.Customers.cs:138-175`. **Payload:** `DeleteCustomerId`.
- **Replies:** [C] yes soft-deletes (purging expired customers first, a side effect); non-yes drops.
- **Expiry/stale:** [C] no expiry. [C] The customer is reloaded without a `DeletedAt` filter, so a YES for an already removed customer sets a new removal date (restarting the restore window).
- **Effect:** [C] restorable 30 days; purge is permanent.
- **Tests:** `ConfirmationScopeTests`, `VoiceYesNoTests`, `MockupFeatureTests`.

### 1.9 Loyalty discount (`AwaitingLoyaltyDiscountConfirmation`)
- **Trigger:** after a save, text only. `CE.OrderFlow.cs` ~1815-1875. **Payload:** `LoyaltyOrderId`, `LoyaltyDiscountPercent`.
- **Replies:** [C] yes applies to the current total; non-yes runs a command, else `order-flow.030`.
- **Expiry/stale:** [C] none; order re-loaded by id and seller; **no status check (cancelled order not excluded)**.
- **Effect:** [C] changes discount and total; no `ActionLog` seen → [I] not undoable.
- **Tests:** `ConfirmationScopeTests`, `MvpCutLeakTests`.

### 1.10 Support reply (`AwaitingSupportReplyConfirmation`, `…ReplyEdit`)
- **Trigger:** forwarded query or query pick. `CE.Support.cs:20-200`. **Payload:** `SupportQueryId`.
- **Replies:** [C] yes / "send" words deliver; "edit" → next text is **delivered with no second confirmation** ("cancel" aborts); no/skip drops; anything else drops and is handled normally.
- **Expiry/stale:** [C] no expiry; no already-replied check seen.
- **Effect:** [C] Instagram comment reply is **external and irreversible**; otherwise text is handed to the seller.
- **Stale:** [C] the prompt is cleared before delivery, so a second YES finds nothing; the query's status is not checked before delivering.
- **Tests:** `SupportAndInstagramTests`.

### 1.11 File import (`AwaitingImportConfirmation`)
- **Trigger:** document upload; summary with Yes/No buttons. `CE.Import.cs:145-255`.
- **Payload:** `PendingImportMediaId`, `PendingImportFileName`, `ImportReturnState` (opens over another state).
- **Replies:** [C] yes re-downloads, re-plans, saves; non-yes restores the prior state.
- **Expiry/stale:** [C] none; re-planning checks current rows. So the saved plan can differ from the summary shown [I].
- **Effect:** [C] undoable (`UndoDataImportAsync`). [C] Two commits: data first, then the undo `ActionLog` (`CE.ClientImport.cs:86-102`); [I] a crash between leaves an import with no undo.
- **Tests:** `DataImportTests`.
- **Second file:** [I] no guard seen before `ImportReturnState = session.State` (`CE.Import.cs:169-172`), so a second file makes the return state this same question with no payload left; one later message is then consumed.
- **Uncertain:** [U] expired Meta media.

### 1.12 Voice / picture / planner steps (`AwaitingVoiceConfirmation`)
- **Trigger:** risky voice steps, picture reads, planner steps marked confirm (`CE.VoiceConfirm.cs`, `CE.Pictures.cs` ~270-310, `CE.Agent.cs` `RunAgentPlanAsync`). Planner steps before the first confirm step run without YES [C].
- **Payload:** `PendingVoiceSteps` (typed command text), `…FromPicture`, `…ParkedAt`, `…SentAt`, `…LogId`, `…YesLabel`.
- **Replies:** [C] yes label or yes word runs; no/"cancel" drops; anything else drops and is processed. More pictures add to the same list.
- **Expiry/stale:** [C] 10 min, or newest `ActionLog` id changed. [I] changes that write no `ActionLog` are not detected. Targets are resolved when the step runs, not when shown [I].
- **Effect:** [C] pending cleared before running (at most once); **steps run one by one, not atomic**; reversibility and external effects depend on each step.
- **Resume:** [C] if a step opens an order draft, the rest wait in `PendingVoiceContinue` (+`At`, `SentAt`) and resume after the draft is answered, within 10 min, **without a second YES**; a failed order edit stops the run.
- **Tests:** `AgentExecutorTests`, `MockupFeatureTests`, `VoiceYesNoTests`. No test referencing the resume path was found.

### 1.13 Model confirmation (`AwaitingModelStatusConfirmation`)
- **Trigger:** model-path actions (`CE.ModelFirst.cs` ~660-1216), spoken order edit (`CE.OrderEditSpeech.cs:106`), size exchange (`CE.Exchange.cs:143`), screenshot products (`CE.PictureProducts.cs:61`), negated write ("held").
- **Payload:** `ModelEdit` (kinds: HeldNegated, EditProduct, EditCustomer, DeleteProduct, RestoreProduct, RecordPayment, RecordExpense, MonthlyExpense, RecordLoss, SetStock, SetDelivery, RecordPayout, SetTracking, EditOrder, ExchangeSize, PictureProductKind) or `ModelStatusOrderId/Value`; `ConfirmationId` (used only for the latter); `ModelConfirmAskedAt`.
- **Replies:** [C] yes runs; non-yes drops (`:1219-1360`).
- **Expiry/stale:** [C] 10 min (`CE.Parking.cs:101-120`). No comparison with previous values. Stock reduction preview is computed at ask time.
- **Tests:** `ParkAndSpokenTests`, `ScoredChoiceTests`, `VariantMatchTests`; behaviour tests not mapped kind by kind [U].

**Per kind** ("one save" = written with the end-of-turn save, together with the state change; replies go out before it):

| Kind | Re-checked on YES | Commit | Undo record |
|---|---|---|---|
| Price (EditProduct) | product live | one save | `ProductPriceChanged` |
| Delete product | product live | one save | **none** |
| Restore product | seller owns it | one save | **none** |
| Expense | nothing | expense, then log (two) | `ExpenseAdded` |
| Monthly expense | nothing | session data only | **none** |
| Loss | product live | loss and stock, then log (two) | `LossLogged` |
| Stock | product live | one save; `StockQty` is a concurrency token | **none** |
| Delivery, default | nothing | one save | **none** |
| Delivery, order | order exists, not dispatched | one save | **none seen** |
| Payout | linked orders: status, COD, not settled | payout row, then orders (two) [I: crash between leaves an unlinked payout] | own "payout undo" |
| Tracking | order ownership only | one save | **none** |
| Payment | order ownership; handler checks status | one save | payment log |
| Order edit | not cancelled, returned or dispatched | lines applied one by one, no save seen between [I] | `OrderEdited` [I] |
| Size exchange | item and variant | one save | `ActionLog` |
| Customer edit | customer live | one save | `CustomerUpdated`; previous value not compared |
| Screenshot products | each line re-parsed | categories commit first; products later [I] | **none seen** |
| Held negated write | as the held action | as that action | as that action |
| Gateway status | gateway re-authorizes | status handler | status log |

[I] A save in the middle of a handler also persists the new Idle state, so a repeated YES should not re-apply the action; the old payload stays in ctx.

## 2. Approval without an `Awaiting*Confirmation` state

### 2.1 Pending product
- **Trigger:** `Features:ProductConfirmation` (on); "✅ Save / ❌ Cancel", possibly a cost question. `CE.ProductConfirm.cs`.
- **Payload:** `PendingProductJson`, `PendingVariantJson`. No ids; lines are typed product data.
- **Replies:** [C] handled before the state switch, so it coexists with another open state. Yes → variant question or save; "cost N" re-shows; correction re-shows; no/"cancel" drops; anything else, **including "ok"**, drops it and processes the message.
- **Expiry/stale:** [C][T] **no timestamp or expiry** (`Product_a_late_yes_after_ten_minutes_saves_nothing` fails). [T] "ok", "👍", "theek hai", "yes please" and unrelated text drop it. [I] matching happens at save; previewed old price not re-checked.
- **Effect:** [I] no save inside `HandleAddProductAsync`, so lines are written together at end of turn.
- **Tests:** acceptance `Product_*`, `ConversationEngineTests`.

### 2.2 Word fix / AI guess
- **Trigger:** one misspelt keyword, or a low-confidence route. "✅ Haan, sahi hai / ❌ Nahi". `CE.WordFix.cs`, `CE.Intents.cs:57-61, 256-258`.
- **Payload:** `PendingWordFix` (original, corrected, intent, time).
- **Replies:** [C] read before every other confirmation; cleared and saved on any next message; yes runs the corrected message or command and learns from it; no → options; other → ignored.
- **Expiry:** [C] 10 min.
- **Gaps:** [C] the No label equals the voice-confirmation No label, and the flow can sit beside another pending question; a plain "yes" is taken here first. [C] The AI-guess assignment at `CE.Intents.cs:58-61` has no `RiskyCommands` filter, unlike the learned-phrase paths. [C] Intents without slots whose kind is risky include `cash undo` and `payout undo`; offered as a guess, one "yes" runs them with no further question (the guess text shows the command). Mark-all-shipped asks again.
- **Tests:** `WordFixTests`, `AiGuessTests`, `DidYouMeanTests`.

### 2.3 Price wait
- **Trigger:** product named without price. **Payload:** `PendingPriceProducts`, `PendingPriceSetAt`, `PendingProductExtras`.
- **Replies:** [C] a bare amount **saves the product(s) with no further YES**; no/"cancel" drops; some messages park it (`CE.cs:625-708`).
- **Expiry:** [C] 10 min. **Tests:** `ConversationEngineTests`, `MockupFeatureTests`.

### 2.4 Tapped-job follow-ups
- **Trigger:** tapping a row or job. **Payload:** `TapJob` (a string, **no timestamp**).
- **Replies:** [C] after a price row, the next processed text containing a number **changes the price immediately: no YES, no `ActionLog`, no expiry** (`CE.TapFlow.cs` `TryTapJobAnswerAsync`). Restock, expense, wage and tracking replies are rewritten into commands and run under those commands' rules. The job is cleared by the next message that reaches this step.
- **Stale:** [C] product re-loaded by id and seller only. [T] write after 48 hours.
- **Tests:** `FirstRunTests` references `TapJob`; the delayed-price case was not found [U].

### 2.5 Tap cart / order for customer
- **Payload:** `OrderForCustomer` (timestamp), `TapCart`.
- [C] Ends in the normal draft (1.1); 10 min on typed items (`CE.WalkIn.cs:195-215`). No write before YES. [U] cart expiry on taps (each tap refreshes the time).

### 2.6 Order edit mode, shared customer change
- **Trigger:** name/phone/address edit when the customer has other orders (`CE.OrderEdit.cs:141-147`). **Payload:** `EditPendingCustomerChange`.
- **Replies:** [C] yes applies; refusal keeps; anything else discards the pending change and is read as an edit (`:100-110`). **No timestamp.** [I] no edit-mode expiry seen. Other edit-mode changes apply as typed, without YES [I].
- **Effect:** changes a customer record shared by orders. [U] undo.
- **Tests:** none found referencing it [U].

### 2.7 Broadcast
- **Trigger:** broadcast command → channel → audience (`CE.Campaigns.cs:15-111`). **Payload:** `BroadcastMessageText`, `BroadcastChannel`.
- **Replies:** [C] **choosing audience 1/2/3 sends immediately; no final YES**. Commands leave; other text re-asks (audience) or drops (channel).
- **Expiry/stale:** [C] none seen; audience computed at send.
- **Effect:** [C] **external, irreversible** template messages to buyers (SMS recorded as not configured). `Campaign` rows are saved only after the loop; [I] a crash mid-send loses the record of what was sent.
- **Note:** CLAUDE.md says the bot never messages buyers; this path does [C code]. [U] whether it is enabled or configured in production.
- **Tests:** `MockupFeatureTests.Broadcast_*`.

### 2.8 Receipt order choice (`AwaitingReceiptOrderChoice`)
- **Payload:** `ReceiptCandidateOrderIds`, amount, provider, transaction id.
- [C] **Picking a number marks that order fully paid**, whatever the receipt amount; no YES, no expiry, no status check (`CE.Media.cs:1465-1499`). [I] undoable via `MarkFullyPaid`. **Tests:** none found referencing it [U].

### 2.9 Subscription "paid"
- [C] In `AwaitingSubscriptionPayment`, a "paid" word **extends the subscription by one month on the seller's word** and alerts the founder to verify (`CE.Billing.cs:85-150`). `SelectedPlan` has no timestamp. Applies only where billing applies [C]. [U] production setting.

### 2.10 Guided questions and pick lists
- **Payload:** `GuidedTurn`, `PendingActionId` (+ `PendingActions` table), `ClarificationOptions`, `PickAskedAt`. See 2.16.
- **Tests:** `GuidedQuestionTests`, `GuidedPendingActionTests`, `Clarification*Tests`.

### 2.11 Parked requests
- [C] Not approvals. A YES approves only the open question; the queued request runs afterwards and asks its own. No age limit, so an old request can start much later. **Tests:** `ParkAndSpokenTests`, `MultiActionAndSpeechTests`.

### 2.12 Planner (`Features:Agent`)
- [C] Verdicts (`Agent/PlanVerifier.cs`): **add product, add expense, add customer and draft order run without a planner YES**; editing an existing product waits for YES. A draft order still ends in 1.1; add product still meets product confirmation where it applies [I]. The verifier checks that amounts were said.
- [C] "I will send them one by one" mode saves each matching product command; 10 min window. A pending planner question is resumed within 10 min.
- **Tests:** `AgentExecutorTests`.

### 2.13 Trusted picture expense
- [C] With `Features:StrategyLearning` (on), a single picture-read expense of at most Rs.20,000 is **saved without a tap** once the trust bound reaches 0.8; the seller is told how to undo, and undo counts against trust.
- [C] **The automatic save is itself counted as a "yes"** (`CE.Strategy.cs`, `RunAutoStepAsync`), so trust grows without the seller answering.

### 2.14 Writes on a single reply or submission

| Flow | Writes immediately? | Notes |
|---|---|---|
| Missing field: new product price or product line | [C] yes, a catalog product, committed before the draft is confirmed | no `ActionLog`; product stays if the draft is dropped [I] |
| Grouping choice | [C] no | leads to 1.1 |
| Discount details | [C] yes, once the text parses | no YES |
| Business info | [C] yes, any non-command text | no YES |
| Payment method input | [C] yes | no YES |
| Receipt design | [C] yes | preview is sent after the change |
| Custom field value | [C] yes | has an undo type (`CustomFieldChanged`) |
| Runtime filter, custom date | [C] date range: read only; [I] runtime filter likewise | — |
| Guide steps, support query pick | [I] no write; pick leads to 1.10 | — |
| Model add stock | [C] yes, without YES | a negated sentence is held for YES (1.13) |
| Model status / cancel / product price / delete | [C] ask first | — |

### 2.15 WhatsApp form submissions (`CE.Forms.cs`)
- [C] **Saved on submit**, with no preview and no regard to any open question; no `ActionLog` seen.
- [C] The product form updates a matching product and **overwrites stock, category and unit type with the form values, so an omitted stock turns stock tracking off**.
- [C] The customer form matches by phone or name and overwrites name and phone.
- [C] The order form saves an order directly; no stock-shortfall check was seen in it.
- **Tests:** not reviewed [U].

### 2.16 Guided answers and other prompts
- [C] Pick questions expire after 10 min; value questions have a 30 min TTL and 2 invalid replies. [C] A filled guided action goes through `CanRunAsync` and the same `RunTurnActionAsync` as a model action, so it asks or writes exactly as that action does.
- [C] Photo kind choice: 10 min, 5 pages; leads to 1.12 or 2.13. Miss choices: 10 min learning window; risky intents excluded.

## 3. Gaps found (not fixed)

**Update 2026-12-07:** under `Features:MvpOnly` (on in `appsettings.json`) the flows behind gaps 1, 3, 4 (the bulk-ship path) and 5 are switched off, including questions left open from before: broadcast, tapped price, "mark all pending as shipped" and payment from a receipt screenshot (`MvpCutRiskyFlowTests`). The code behind them is unchanged, so the gaps return if the flag is off, and the opt-in defect tests below still fail. Gap 2: the duplicate question now sends different button labels; its tests here are out of date.

**Update 2026-12-08:** order saving needs an explicit yes (typed, tapped or a spoken yes word). "ok", "theek hai", 👍, ✅ keep the draft, and no model reading, typed or spoken, can supply the yes for the order draft, multi-order or duplicate question. This changes the "Acknowledgement" line in section 0 and the order part of gap 10; loyalty, support reply and import still accept an AI-read yes.

**Update 2026-12-10:** a waiting product and both bulk status questions now expire with the order draft window (20 min, `DraftConfirmation`), so those parts of gap 7 and of sections 1.5 and 2.1 are closed (`PendingExpiryTests`). The other flows in gap 7 still have no expiry.

Ordered by likely consequence. Found by code reading. Gaps 1-5, the AI-read YES in 10 (order draft only), 15, 20 and the pending-product and bulk part of 7 were shown by tests (sections 3.1, 3.2). The rest are from code reading only.

1. Broadcast sends to buyers on an audience number, with no final YES (2.7).
2. Duplicate-order buttons "Yes"/"No" are not accepted by the handler (1.3).
3. Tapped price job has no expiry and writes without YES or undo record (2.4).
4. Bulk ship can move a delivered order back to Shipped and records no `ActionLog` (1.5).
5. Receipt choice marks an order fully paid without comparing the amount (2.8).
6. Loyalty YES can discount a cancelled order, any time later (1.9).
7. No expiry: multi-order, duplicate, bulk, COD, delete customer, loyalty, support reply, import, pending product, shared customer change, broadcast, receipt choice.
8. Parked queue and voice resume can act long after, or without a fresh YES (1.12, 2.11).
9. Several pending items can be open at once (word fix, pending product, price wait, tapped job beside a state), so one reply's target depends on processing order (0).
10. AI-read yes can authorise writes in order draft, multi-order, loyalty, support reply and import (0; duplicate reads it but rejects "yes").
11. Support reply edit sends with no second confirmation (1.10).
12. Subscription extends on an unverified "paid" (2.9).
13. Gateway records are not superseded and `Action` is not re-checked (1.4).

Found in the second pass:

14. Form submissions write immediately; the product form can silently stop stock tracking (2.15).
15. A corrupt `ContextJson` makes message handling throw (`FromJson` has no recovery) [T]; [I] the seller stays stuck because nothing rewrites it.
16. The trusted-expense path counts its own automatic save as approval (2.13).
17. The planner records expenses, products and customers without YES (2.12).
18. No undo record for: product delete/restore, stock set, delivery charge, tracking, monthly expense, tapped price, forms (1.13, 2.4, 2.15).
19. Commit-then-log or two-step commits: expense, loss, payout, import (1.11, 1.13).
20. A changed order preview does not restart the confirmation window [T] (1.1).
21. YES on delete customer can restart the restore window; a second import file leaves a dangling question (1.8, 1.11).
22. No single message owner (section 0).

### 3.1 Test evidence (2026-12-04, `7782845`, no production change)

Run: `OTB_CONFIRM_ACCEPT=1 dotnet test --filter "FullyQualifiedName~HighRisk|FullyQualifiedName~Bulk_ship_does_not_move|FullyQualifiedName~cannot_authorise_the_write"` → 14 run, 8 failed (target tests), 6 passed (path tests). Normal suite: 5,360 passed, 43 skipped, 0 failed.

| Finding | Defect test (fails = reproduced) | Observed | Path test (passes) |
|---|---|---|---|
| Broadcast, no final YES | `Broadcast_choosing_the_audience_sends_nothing_before_a_final_yes` | 1 template send | `Today_broadcast_sends_on_the_audience_number` |
| Tapped price | `Tapped_price_a_number_alone_does_not_change_the_price` (0 h, 48 h) | 1800 → 3000 | `Today_a_number_two_days_after_the_price_tap_...` (also no new `ActionLog`) |
| Receipt | `Receipt_for_less_than_the_balance_does_not_mark_the_order_paid` | Rs.500 receipt, Rs.1,800 order → Paid | `Today_a_500_receipt_marks_an_1800_order_paid` |
| AI-read YES | `ConfirmationAcceptanceTests.Order_an_AI_that_reads_free_text_as_yes_cannot_authorise_the_write` | order saved | `Today_an_ai_read_yes_saves_the_order_draft` |
| Bulk ship | `ConfirmationAcceptanceTests.Bulk_ship_does_not_move_an_order_that_changed_after_the_preview` | Delivered → Shipped | `Today_bulk_ship_moves_an_order_delivered_...` |
| Duplicate buttons | `Duplicate_question_accepts_its_own_yes_button`, `..._no_button` | question stays open | `Today_the_duplicate_question_rejects_yes_and_accepts_1` |

New tests: `tests/OrderTrackerBot.Tests/Confirmation/HighRiskFindingTests.cs` (opt-in, uncommitted).

Limits: in-memory SQLite; AI, WhatsApp and media are mocks. The AI test shows what the engine does when the model answers "yes", not how often it does. The bulk test changes the order directly in the database; which real channel can do that during an open question was not traced. Target behaviour for broadcast, tapped price, receipt and AI-read YES is a product decision the defect tests assume.

### 3.2 Existing acceptance tests, current result

`OTB_CONFIRM_ACCEPT=1 dotnet test --filter "FullyQualifiedName~ConfirmationAcceptanceTests"`: 36 run, **17 passed, 19 failed**. These are target rules, so a failure is a gap against the target.

| Failing | Cases |
|---|---|
| Order draft: "ok", "okay", "theek hai", "👍", "✅" save the order | 5 |
| Order draft: AI-read yes saves; changed preview does not restart the clock | 2 |
| Pending product: "ok", "👍", "theek hai", "yes please", unrelated text do not keep it | 5 |
| Pending product: late yes saves | 1 |
| Cancel: "ok", "theek hai", unrelated text do not keep the question | 3 |
| Bulk: late yes applies; changed order is moved | 2 |
| Corrupt context JSON throws `JsonException` | 1 |

Passing: explicit yes variants, "yess"/"yes please" not saving an order, stray text keeping the order draft, order and cancel late yes, two YES messages writing once, no repeated write after a failed reply (order, product), the 30-minute and stray-message clock cases.

## 4. Still open

- Not reproduced: gaps 6, 11-14, 16-19, 21, 22 (gap 7 only for pending product and bulk).
- [U] Which sequences produce two pending items at once, and what each reply then does.
- [U] What a spoken "haan" does at a model confirmation (it goes to the AI rewrite).
- [U] Internals of order edit and size exchange under partial failure; screenshot product save atomicity.
- [U] Onboarding steps, language choice, client login and the admin API were not inventoried as write paths.
- [U] Test assertions outside `ConfirmationAcceptanceTests` and `HighRiskFindingTests` were not reviewed; "tests" lines are mostly reference matches.
- [U] Production flag and configuration values; only repository defaults and `appsettings.json` were considered.

## 5. Related document

`docs/confirmation-identity-design.md` (the uncommitted design draft) was **not on disk** when this inventory was written. It was not removed by a command in the session that wrote it, as far as its transcript shows.
