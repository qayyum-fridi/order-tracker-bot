using OrderTrackerBot.Application.Safety;
using OrderTrackerBot.Application.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OrderTrackerBot.Application.Agent;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

// Features:ModelFirst. One understanding call for a message (typed, spoken or a screenshot), with the core jobs (orders, customers, catalog, day summary)
// run from its fields. "shadow" only logs the decision; "on" runs it. For an idle seller whose words are no typed command this call is the whole answer;
// in any other state an action it cannot run returns false and the older pipeline answers.
public partial class ConversationEngine
{
    private const int ModelFirstCatalogShortlist = 60;

    /// <param name="fromVoice">The text is a voice transcript.</param>
    /// <param name="image">A screenshot sent with the text (its caption); the picture is read too.</param>
    /// <param name="beforeRun">Runs once the action is known and is going to run (e.g. the voice echo), so it is only sent when the new path answers.</param>
    /// <param name="parkOnly">A typed sentence at a YES / NO step: understood only to be parked (ConversationEngine.Parking.cs), never run here.</param>
    /// <summary>Lines of recent chat sent to the understanding call: the last few turns, enough for "wohi" or a YES / NO, no more (latency and tokens).</summary>
    private const int TurnHistoryLines = 4;

    /// <summary>
    /// Typed input that needs no understanding call: an exact command ("orders today", "menu", "cancel") or a bare amount ("1200").
    /// These take the rule path, so they answer in well under a second.
    /// </summary>
    internal static bool SkipsModelFirst(string message, bool fromVoice = false) =>
        IsExactCommand(message) || CommandParser.IsExactHowTo(message) || (!fromVoice && (PlainAmount.IsMatch(message.Trim()) || FixedMenuWords.Contains(message.Trim())));

    /// <summary>Menu and report words typed as-is. Rule matches that the understanding call may correct, so they are listed here.</summary>
    private static readonly HashSet<string> FixedMenuWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "menu", "udhaar list", "low stock", "orders today", "aaj ka hisaab"
    };

    private static readonly System.Text.RegularExpressions.Regex PlainAmount =
        new(@"^(?:rs\.?\s*)?\d[\d,]*(?:\.\d{1,2})?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Pick questions (a customer, an order, a filter) that take a number or a name: a sentence that is clearly another request leaves them.</summary>
    private static readonly HashSet<ConversationState> LeavablePickStates = new()
    {
        ConversationState.AwaitingClarificationChoice, ConversationState.AwaitingReceiptOrderChoice, ConversationState.AwaitingRuntimeFilterChoice,
    };

    /// <summary>Requests that never ride on the model's "switch" reading while a draft is open: they edit or extend that very draft.</summary>
    private static readonly HashSet<string> DraftOwnActions = new() { TurnAction.CreateOrder, TurnAction.EditOrder, TurnAction.ExchangeSize };

    /// <summary>The model read the message as leaving the open question for a new request (phase 2: TurnDisposition.SwitchOrEscape).</summary>
    internal static bool IsSwitchRequest(Seller seller, ConversationState state, SessionContextData ctx, TurnAction action) =>
        seller.OnboardingComplete && action.Disposition == TurnAction.SwitchOrEscape && state != ConversationState.Idle
        && !VerbatimStates.Contains(state) && !TypedParkStates.Contains(state) && ctx.ActionChoice is null
        && RequestActions.Contains(action.Action) && !DraftOwnActions.Contains(action.Action) && action.Also.Count == 0 && !NeedsActionChoice(action);

    internal static bool LeavesPickForRequest(Seller seller, ConversationState state, SessionContextData ctx, TurnAction action, string message) =>
        seller.OnboardingComplete && !HasUnsavedWork(state, ctx) && ctx.ActionChoice is null
        && (LeavablePickStates.Contains(state) && RequestActions.Contains(action.Action) && action.Also.Count == 0 && !NeedsActionChoice(action)
            || IsSwitchRequest(seller, state, ctx, action))
        && message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2;

    /// <summary>AI-first is really running: the flag, the model-first path and an interpreter. The C# overrides that stand down under it check this.</summary>
    private bool AiFirstActive => _features.AiFirst == "on" && _features.ModelFirst == "on" && _turnInterpreter is not null;

    /// <summary>
    /// Taps and answers that are not sentences: a button label, a yes / no / thanks, a bare number, a cancel word. Everything else goes to the interpreter first
    /// when Features:AiFirst is on.
    /// </summary>
    private bool UsesAiFirst(Seller seller, string message)
    {
        if (!AiFirstActive || !seller.OnboardingComplete) return false;
        if (seller.Session is { } open && VerbatimStates.Contains(open.State)) return false;
        return !IsTapped(message) && !IsDeterministicAnswer(message);
    }

    /// <summary>A tap, or a bare yes / no / thanks / cancel / number: read by the step or command handler, never sent to the interpreter first.</summary>
    internal static bool IsDeterministicAnswer(string message)
    {
        var text = message.Trim().Trim('.', '!', '?', '،', '۔', ' ');
        // A pasted block that is command syntax (a bulk product list) or a customer table is read by code; other text on several lines is for the model.
        if (text.Contains('\n') && (CommandParser.TryParse(message) is not null || LooksLikePastedCustomerTable(message))) return true;
        // "skip" is the word the bot's own questions tell the seller to type.
        if (DoneOrSkip.IsMatch(text)) return true;
        // "edit" is what the Edit button sends.
        return text.Length == 0 || text.Equals("edit", StringComparison.OrdinalIgnoreCase) || GuidedTapToken.IsMatch(text) || IsDraftSyntax(text) || IsTapLabel(text) || CommandParser.IsAffirmative(text) || CommandParser.IsNegative(text)
               || CommandParser.IsAcknowledgement(text) || CancelWords.Contains(text) || JustANumber.IsMatch(text);
    }

    /// <summary>The value a guided-question row sends back: "#12" / "@5" / "%7" / "~9" (variant match) or "~new". Never free text for the interpreter.</summary>
    private static readonly System.Text.RegularExpressions.Regex GuidedTapToken = new(@"^[#@%~](?:\d{1,9}|new)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool IsTapLabel(string text) =>
        Array.IndexOf(ConfirmButtonLabels, text) >= 0 || text is ClashFinishTap or ClashCompleteTap or ClashDiscardTap or CancelDraftTap or KeepDraftTap or SkipDetailTap
            or GuidedCancelTap or LoopExitTap or LoopMenuTap or RegressYesTap or RegressNoTap or StuckCancelTap or StuckSkipTap
        || ActionLabels.Values.Contains(text, StringComparer.OrdinalIgnoreCase) || LegacyActionLabels.Contains(text)
        // Quick-bar and suggestion buttons arrive as their label: at most 20 characters, and they parse as a command (the CLAUDE.md rule for SuggestNext).
        || text.Length <= 20 && CommandParser.TryParse(text) is not null;

    private async Task<bool> TryModelFirstAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct,
        bool fromVoice = false, AiImageInput? image = null, bool fromScreenshot = false, Func<Task>? beforeRun = null, bool parkOnly = false, bool aiFirst = false,
        string? mediaId = null)
    {
        message = InputTextNormalizer.Normalize(message);
        if (_turnInterpreter is null || _features.ModelFirst is not ("shadow" or "on")) return false;
        if (image is null && IsTapped(message)) return false;
        // Exact typed commands ("orders today", "mark 3 shipped") keep their fast path; loose keyword rules are asked about. A picture is never an exact command.
        if (image is null && !aiFirst && SkipsModelFirst(message, fromVoice)) return false;
        // A text read by the model takes its unit first; used up, the seller gets the guide and no model call is made.
        if (image is null && !await ChargeAiTextAsync(seller, ct))
        {
            await ReplyAsync(seller, AiQuotaGuideText(seller), ct);
            return true;
        }

        var catalog = await LoadCatalogAsync(seller, ct);
        var context = await BuildTurnContextAsync(seller, ctx, catalog, message, fromVoice, null, ct);

        Task<TurnAction?> Understand() => fromVoice
            ? VoiceStageAsync("TurnInterpretMs", VoiceRetryStageBudget, t => Trace.AiAsync(() => _turnInterpreter.UnderstandAsync(context, message, image, t)), ct)
            : Trace.AiAsync(() => _turnInterpreter.UnderstandAsync(context, message, image, ct));
        // A picture has its own quota (ConversationEngine.ImageQuota.cs) and takes no text unit.
        var action = image is null ? await MeteredReadAsync(seller, Understand, a => a is not null) : await Understand();
        // Metadata only: the message holds customer names and phone numbers, so its text is never logged.
        _logger?.LogInformation("ModelFirst {Mode}: action={Action} actions={Count} length={Length} all={All}", _features.ModelFirst, action?.Action ?? "none",
            action is null ? 0 : 1 + action.Also.Count, message.Length, action is null ? "" : string.Join(",", new[] { action.Action }.Concat(action.Also.Select(a => a.Action))));
        if (_features.ModelFirst != "on") return false;
        // A register page: none of its rows is run as an expense, order or product. The seller picks how it is read.
        if (action is not null && action.Also.Prepend(action).FirstOrDefault(a => a.Action == TurnAction.RegisterPage) is { } register)
        {
            // Too few rows for a register: the picture reader below reads it instead.
            if (image is null || !IsLedgerSized(register.LedgerRows)) return false;
            await AskLedgerPictureAsync(seller, ctx, mediaId ?? "", ct);
            return true;
        }
        if (image is null && seller.OnboardingComplete && session.State == ConversationState.Idle) action = CompoundExpenses.Check(action, message);
        if (action is not null) VerifyOrderReferences(action, message, context.OrderIds);
        if (action is not null && image is null)
        {
            RepairTakenBackAmount(action, message);
            DropPriceReadAsDelivery(action, message);
            action = AnswerPaymentAsk(session, ctx, action, message);
        }
        // Lost or upset: help for the step they are on. Nothing changes, so it is answered at any step.
        if (action is { Action: TurnAction.Confused, Also.Count: 0 } && image is null)
        {
            if (beforeRun is not null) await beforeRun();
            await SendConfusedHelpAsync(seller, session, ctx, ct);
            return true;
        }
        if (action is not null && image is null && await TryEditOpenDraftAsync(seller, session, ctx, action, catalog, message, beforeRun, ct))
            return true;
        if (action is null) return !parkOnly && !aiFirst && image is null && await TryReportAiDownAsync(seller, session, ctx, message, beforeRun, ct);
        // A mid-flow answer (a value, a skip, a YES or a NO to the open question) is run by the step the bot is on, never parked or re-read as a request.
        if (HasOpenPrompt(session.State, ctx) && action.Action is TurnAction.ProvideField or TurnAction.SkipField or TurnAction.ConfirmAction or TurnAction.RejectAction
            && action.Also.Count == 0)
            return await RunMidFlowAnswerAsync(seller, session, ctx, action, message, fromVoice, beforeRun, ct);
        if (seller.OnboardingComplete && HasOpenPrompt(session.State, ctx)
            && action.Action is TurnAction.ProvideField or TurnAction.SkipField or TurnAction.ConfirmAction
            && action.Also.Any(a => RequestActions.Contains(a.Action)))
            return await RunAnswerThenQueueAsync(seller, session, ctx, action, message, fromVoice, beforeRun, ct);
        action = DropCopiedQuestions(action, context.RecentExchanges);
        // Not for a picture: its product name is read off the image, so a word the bot has said before is no sign it was copied.
        if (image is null) RepairNamesCopiedFromChat(action, message, context.RecentExchanges);

        // A picture the model cannot place as a core job (a menu / price list, a catalog page) is read by the picture flow below, which can
        // extract product rows. Answering "not my job" here would drop the photo. Typed text keeps its replies.
        if (image is not null && action.Action is TurnAction.OutOfScope or TurnAction.Clarify or TurnAction.HelpOrChat && action.Also.Count == 0)
            return false;
        // This call has no ledger rule, so a register page can come back as an order. The picture reader below has one and decides.
        if (image is not null)
        {
            var orders = action.Also.Prepend(action).Where(a => a.Action == TurnAction.CreateOrder).SelectMany(a => a.Orders).ToList();
            if (LooksLikeRegisterPage(new AiMessageAnalysis { Order = orders.FirstOrDefault(), AdditionalOrders = orders.Skip(1).ToList() }))
                return false;
        }

        // The actions offered in an open "which one?" question are the context the candidates are checked against (Stage 3, context feature).
        var offered = ctx.ActionChoice?.Options.Select(o => o.Action).ToList();
        var pipeline = ConversationPipeline.Analyze(message, action, context: offered is null ? null : new CandidateContext(offered));
        _logger?.LogInformation("ConversationPipeline stage={Stage} candidates={Candidates} entities={Entities} missing={Missing} reason={Reason}",
            pipeline.Stage, pipeline.Candidates.Count, pipeline.Entities.Count, pipeline.MissingFields.Count, pipeline.Reason ?? "none");

        // An idle, set-up seller whose words are no typed command gets the whole answer from this one call: a question, a how-to or "not yet",
        // never the older keyword router or voice rewrite (they guessed a command from loose words, e.g. "contact number" became a support request).
        // A typed new request at a pick question that holds no unsaved work ("purnah orders" while "Customer chunein" is open): the pick is left and the
        // request runs as from idle. A draft is never dropped here (HasUnsavedWork keeps its own Finish / Discard question).
        // The model read "switch" while a draft is open: the draft is paused behind the two clash buttons, never dropped.
        if (parkOnly && image is null && HasUnsavedWork(session.State, ctx) && ctx.ClashRequest is null && IsSwitchRequest(seller, session.State, ctx, action))
        {
            if (beforeRun is not null) await beforeRun();
            ctx.ClashRequest = new QueuedModelTurn(Plain(action), message);
            await SendChoicesAsync(seller.WhatsAppPhoneNumber, MessageTemplates.Get("clash.askrequest", message.Length > 40 ? message[..40] + "…" : message),
                ClashChoices(session.State), ct);
            return true;
        }
        if (parkOnly && image is null && LeavesPickForRequest(seller, session.State, ctx, action, message))
        {
            ResetFlowContext(ctx);
            SetState(session, ConversationState.Idle);
            parkOnly = false;
        }
        var final = image is null && seller.OnboardingComplete && session.State == ConversationState.Idle
            && (CommandParser.TryParse(message) is not { } typed || CarriesSentence(message, typed));
        var actions = MergeOrderActions(action);
        // One action is left after filler was dropped or several orders were merged: that one is the turn's action.
        if (actions.Count == 1 && !ReferenceEquals(actions[0], action)) action = actions[0];
        if (parkOnly) return image is null && TypedParkStates.Contains(session.State) && await TryParkAsync(seller, session, ctx, actions, message, beforeRun, ct);

        // A new request while a YES / NO or a tap is open: keep it, ask the open question again, run it once that is answered (ConversationEngine.Parking.cs).
        if (!final && image is null && session.State != ConversationState.Idle && await TryParkAsync(seller, session, ctx, actions, message, beforeRun, ct))
            return true;

        // Not sure enough, or two actions close in score: ask which one is meant, with taps, instead of running a guess (ConversationEngine.ActionChoice.cs).
        if (final && actions.Count == 1)
        {
            // "order 4 cancel mat karna": the seller said not to. Nothing runs and no cancel tap is offered; the open state is left as it is.
            if (action.Action == TurnAction.CancelOrder && ActionRisk.IsNegatedCancel(message) && SaidOrderId(action, message) is { } keptOrderId)
            {
                if (beforeRun is not null) await beforeRun();
                await ReplyAsync(seller, MessageTemplates.Get("order-notes.cancel.kept", keptOrderId), ct);
                RecordPipelineOutcome(pipeline, ConversationPipelineStage.RecordOutcome);
                return true;
            }
            if (await TryAskWhichActionAsync(seller, session, ctx, action, message, fromVoice, beforeRun, ct))
            {
                RecordPipelineOutcome(pipeline, ConversationPipelineStage.Ambiguous);
                return true;
            }
            RecordModelDecision(action.Action, action.Score, "mf_run");
        }

        if (actions.Count == 1)
        {
            var runnable = await CanRunAsync(seller, action, message, ct);
            // Understood, but a detail is missing or fits several records: ask with taps instead of the generic reply (ConversationEngine.Guided.cs).
            if (final && (!runnable || await NeedsCustomerChoiceAsync(seller, action, ct)) && await TryGuideAsync(seller, session, ctx, action, message, beforeRun, ct))
            {
                RecordPipelineOutcome(pipeline, ConversationPipelineStage.MissingFields);
                return true;
            }
            if (!runnable && !final)
            {
                RecordPipelineOutcome(pipeline, ConversationPipelineStage.SafetyValidation);
                return false;
            }
            if (beforeRun is not null) await beforeRun();
            if (runnable && await RunTurnActionAsync(seller, session, ctx, action, catalog, message, ct, fromScreenshot, image: image))
            {
                RecordPipelineOutcome(pipeline, ConversationPipelineStage.Execute);
                return true;
            }
            if (!final) return false;
            if (action.Action == TurnAction.OutOfScope && image is null)
            {
                // No action of the model's list fits, but the catalog has far more commands: it may place the message; failing that, offer the closest actions the model scored.
                if (await TryRunRoutedIntentAsync(seller, session, ctx, message, ct, askOnKeywordMatch: true))
                {
                    RecordModelDecision(action.Action, action.Score, "mf_catalog");
                    return true;
                }
                if (await TryAskWhichActionAsync(seller, session, ctx, action, message, fromVoice, null, ct, decline: true)) return true;
            }
            RecordPipelineOutcome(pipeline, ConversationPipelineStage.RecordOutcome);
            // "chaar hazaar ka advance" with no order: the amount is kept and the unpaid orders are offered, so the answer needs no second amount.
            if (action.Action == TurnAction.Clarify && await TryParkAdvanceAsync(seller, session, ctx, message, ct)) return true;
            await ReplyNotRunAsync(seller, action, ct);
            return true;
        }

        // Several requests in one message: all of them must be runnable, or the older pipeline answers the whole message (unless this one is final).
        var ready = new List<bool>();
        foreach (var a in actions) ready.Add(await CanRunAsync(seller, a, message, ct));
        if (!ready.All(r => r) && !final)
        {
            RecordPipelineOutcome(pipeline, ConversationPipelineStage.SafetyValidation);
            return false;
        }
        if (beforeRun is not null) await beforeRun();
        // Each request in its turn: one missing a detail asks its guided question when it comes up; the ones after it wait in the queue.
        _notRunReplies = new HashSet<string>();
        for (var i = 0; i < actions.Count; i++)
            await RunOrQueueAsync(seller, session, ctx, actions[i], catalog, message, ct, fromScreenshot, guide: final);
        _notRunReplies = null;
        RecordPipelineOutcome(pipeline, ConversationPipelineStage.Execute);
        return true;
    }

    /// <summary>
    /// The understanding call gave nothing (no key, network, quota, an unreadable reply). An idle seller whose words are no typed command is told so;
    /// the older readers and keyword rules do not guess in its place. Typed commands and phrases this seller taught still run, and a seller who is
    /// mid-flow or in onboarding is left to that step.
    /// </summary>
    private async Task<bool> TryReportAiDownAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message,
        Func<Task>? beforeRun, CancellationToken ct)
    {
        if (!seller.OnboardingComplete || session.State != ConversationState.Idle) return false;
        if (CommandParser.TryParse(message) is { } typed ? !CarriesSentence(message, typed) : LearnedCommandFor(ctx, message) is not null) return false;
        // "yes", "cancel", "done": an answer with no question open needs no AI, so it is not reported as the AI being down.
        var word = message.Trim();
        if (CommandParser.IsAffirmative(word) || CommandParser.IsNegative(word) || CancelWords.Contains(word) || DoneOrSkip.IsMatch(word))
        {
            if (beforeRun is not null) await beforeRun();
            await ReplyAsync(seller, MessageTemplates.Get("engine.nothingopen"), ct);
            return true;
        }
        if (_issues is not null) await _issues.ReportAsync(Abstractions.IssueCodes.UnderstandingUnavailable, seller.WhatsAppPhoneNumber, null, null, ct);
        await RecordUnplacedAsync(seller, "model_ai_unavailable", message, null, null, ct);
        if (beforeRun is not null) await beforeRun();
        await ReplyAsync(seller, MessageTemplates.Get("model-first.unavailable"), ct);
        return true;
    }

    /// <summary>
    /// The model sometimes copies a word from the bot's own earlier example lines into a product name the seller did not say ("lawn suit" came back as
    /// "3 Piece Lawn Suit" because the bot's catalog help shows that example). Leading / trailing words of a product name that the seller's message does not
    /// contain, but the bot's recent lines do, are dropped. Anything the bot never said is left alone (a spelling the model chose is not touched).
    /// </summary>
    internal static void RepairNamesCopiedFromChat(TurnAction action, string message, IReadOnlyList<string> recentExchanges)
    {
        static string Norm(string w) => new string(w.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        var botWords = recentExchanges.Where(l => l.StartsWith("Bot: ", StringComparison.Ordinal))
            .SelectMany(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Select(Norm).Where(w => w.Length > 0).ToHashSet();
        if (botWords.Count == 0) return;
        var said = message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Norm).Where(w => w.Length > 0).ToHashSet();
        foreach (var a in new[] { action }.Concat(action.Also))
        {
            if (a.Action is not (TurnAction.AddProduct or TurnAction.EditProduct or TurnAction.AddStock)) continue;
            for (var i = 0; i < a.Products.Count; i++)
            {
                var tokens = a.Products[i].Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
                bool Copied(string t) => Norm(t) is { Length: > 0 } n && !said.Contains(n) && botWords.Contains(n);
                var start = 0;
                var end = tokens.Count;
                while (end - start > 1 && Copied(tokens[start])) start++;
                while (end - start > 1 && Copied(tokens[end - 1])) end--;
                if (start == 0 && end == tokens.Count) continue;
                a.Products[i] = a.Products[i].WithName(string.Join(" ", tokens.Skip(start).Take(end - start)));
            }
        }
    }

    /// <summary>
    /// The model sometimes returns the bot's own earlier questions from the recent chat as further requests of the new message; each reply then
    /// carried one more of them. A clarify whose question the bot already sent is dropped when anything else is left. Alone it is kept (a re-ask).
    /// </summary>
    internal static TurnAction DropCopiedQuestions(TurnAction first, IReadOnlyList<string> recentExchanges)
    {
        // A clarify means nothing was understood, so one riding beside a real action is the model inventing a question ("Sara ka phone number?"
        // after an address edit); the real action stands alone.
        if (first.Action != TurnAction.Clarify) first.Also.RemoveAll(a => a.Action == TurnAction.Clarify);
        bool Copied(TurnAction a) => a.Action == TurnAction.Clarify && !string.IsNullOrWhiteSpace(a.Question)
            && recentExchanges.Any(line => line.StartsWith("Bot: ", StringComparison.Ordinal) && line.Contains(a.Question.Trim(), StringComparison.OrdinalIgnoreCase));
        var all = new List<TurnAction> { first };
        all.AddRange(first.Also);
        var fresh = all.Where(a => !Copied(a)).ToList();
        if (fresh.Count == 0 || fresh.Count == all.Count) return first;
        var head = fresh[0];
        head.Also.Clear();
        head.Also.AddRange(fresh.Skip(1));
        return head;
    }

    private void RecordPipelineOutcome(ConversationPipelineResult pipeline, ConversationPipelineStage outcome)
    {
        Trace.ReachedStage(outcome);
        _logger?.LogInformation("ConversationPipeline outcome={Outcome} inputStage={InputStage} candidateCount={CandidateCount} reason={Reason}",
            outcome, pipeline.Stage, pipeline.Candidates.Count, pipeline.Reason ?? "none");
    }

    /// <summary>
    /// "..., total pandrah" after a new product sometimes comes back as a second add_stock step. It is that product's stock: run on its own it
    /// looks for a product that still waits for the seller's YES and answers "nahi mila".
    /// </summary>
    private static List<TurnAction> FoldStockIntoNewProducts(List<TurnAction> actions)
    {
        var result = new List<TurnAction>(actions);
        foreach (var stock in actions.Where(a => a.Action == TurnAction.AddStock && a.Products is [{ Stock: > 0 }]))
        {
            var said = stock.Products[0];
            // The model often fills the stock in the add_product too: the same count then makes the add_stock a duplicate, not a different count.
            bool Takes(AiNewProduct p) => (p.Stock is null || p.Stock == said.Stock) && string.Equals(p.Name.Trim(), said.Name.Trim(), StringComparison.OrdinalIgnoreCase);
            if (result.FirstOrDefault(a => a.Action == TurnAction.AddProduct && a.Products.Any(Takes)) is not { } added) continue;
            // Changed in place: the action object (its score and further actions) stays the turn's own.
            var at = added.Products.FindIndex(Takes);
            if (added.Products[at].Stock is null) added.Products[at] = added.Products[at].WithStock(said.Stock, said.StockWords);
            result.Remove(stock);
        }
        return result;
    }

    /// <summary>
    /// All new products of one message go into the first add_product, so they are shown and saved on one YES: a second preview would replace the
    /// first one's waiting product. The model sometimes reads the same product twice; those entries become one, keeping every detail either has.
    /// </summary>
    private static List<TurnAction> MergeNewProducts(List<TurnAction> actions)
    {
        if (actions.FirstOrDefault(a => a.Action == TurnAction.AddProduct) is not { } first) return actions;
        var products = new List<AiNewProduct>();
        foreach (var p in actions.Where(a => a.Action == TurnAction.AddProduct).SelectMany(a => a.Products))
        {
            var at = products.FindIndex(p.IsSameListing);
            if (at < 0) products.Add(p);
            else products[at] = products[at].FilledFrom(p);
        }
        // Changed in place: the action object (its score and further actions) stays the turn's own.
        first.Products.Clear();
        first.Products.AddRange(products);
        return actions.Where(a => a.Action != TurnAction.AddProduct || ReferenceEquals(a, first)).ToList();
    }

    /// <summary>
    /// The actions of one message in order. Several create_order entries become one, so the draft handler takes them as one order with extra customers
    /// (the same as a typed multi-customer order) instead of each one replacing the draft before it.
    /// </summary>
    internal static List<TurnAction> MergeOrderActions(TurnAction first)
    {
        var all = new List<TurnAction> { first };
        all.AddRange(first.Also);
        all = FoldStockIntoNewProducts(all);
        // "help / not my job" next to a real action is filler for the clause the model could not place: running it would add a help text after the answer.
        var core = all.Where(a => a.Action is not (TurnAction.HelpOrChat or TurnAction.OutOfScope)).ToList();
        if (core.Count > 0 && core.Count < all.Count) all = core;
        // A clarify is meant to be the only action. One beside a real action (whichever comes first) is the model inventing a question
        // ("stock ya pack ki baat?") after the product it already understood: the real action stands alone.
        var real = all.Where(a => a.Action != TurnAction.Clarify).ToList();
        if (real.Count > 0 && real.Count < all.Count) all = real;
        all = MergeNewProducts(all);
        // "profit and pending payments summary" can come back as the same summary twice: it is one answer.
        all = all.Where((a, i) => a.Action != TurnAction.ShowSummary
            || all.FindIndex(b => b.Action == TurnAction.ShowSummary && ModelFirstPeriod(b.Period) == ModelFirstPeriod(a.Period)) == i).ToList();
        if (all.Count(a => a.Action == TurnAction.CreateOrder) < 2) return all;
        var orders = all.Where(a => a.Action == TurnAction.CreateOrder).SelectMany(a => a.Orders).ToList();
        // The merged order is only as sure as the first of its parts.
        var lead = all.First(a => a.Action == TurnAction.CreateOrder);
        var merged = new TurnAction { Action = TurnAction.CreateOrder, Orders = orders, Score = lead.Score, Alternatives = lead.Alternatives };
        var result = new List<TurnAction>();
        var placed = false;
        foreach (var a in all)
        {
            if (a.Action != TurnAction.CreateOrder) { result.Add(a); continue; }
            if (!placed) { result.Add(merged); placed = true; }
        }
        return result;
    }

    /// <summary>
    /// Runs one action now, unless a yes/no question is open or earlier actions of this message are still waiting: then it waits in
    /// <see cref="SessionContextData.ModelQueue"/> and runs once the seller's answer has been handled (<see cref="DrainModelQueueAsync"/>).
    /// </summary>
    private async Task RunOrQueueAsync(Seller seller, ConversationSession session, SessionContextData ctx, TurnAction action, List<CatalogEntry> catalog,
        string message, CancellationToken ct, bool fromScreenshot, bool guide = true)
    {
        if (session.State != ConversationState.Idle || ctx.ModelQueue.Count > 0)
        {
            ctx.ModelQueue.Add(new QueuedModelTurn(Plain(action), message));
            return;
        }
        await RunOrGuideAsync(seller, session, ctx, action, catalog, message, ct, fromScreenshot, guide);
    }

    /// <summary>
    /// Runs one action now. When <paramref name="guide"/> is on and a detail is missing or fits several records, the guided question is asked instead
    /// (ConversationEngine.Guided.cs); it leaves a question open, so the actions after it wait in the queue until it is answered.
    /// </summary>
    private async Task RunOrGuideAsync(Seller seller, ConversationSession session, SessionContextData ctx, TurnAction action, List<CatalogEntry> catalog,
        string message, CancellationToken ct, bool fromScreenshot, bool guide, bool queued = false)
    {
        if (guide && (!await CanRunAsync(seller, action, message, ct) || await NeedsCustomerChoiceAsync(seller, action, ct))
            && await TryGuideAsync(seller, session, ctx, action, message, null, ct))
            return;
        if (!await CanRunAsync(seller, action, message, ct) || !await RunTurnActionAsync(seller, session, ctx, action, catalog, message, ct, fromScreenshot))
        {
            // A held request that cannot run after the first one was answered: name it, instead of the generic "samajh nahi aayi".
            if (queued) await ReplyAsync(seller, MessageTemplates.Get("queue.002", message.Length > 120 ? message[..120] + "…" : message), ct);
            else await ReplyNotRunAsync(seller, action, ct);
        }
    }

    /// <summary>
    /// "03001234567 aur Sara ka order bhi": the further requests are queued, then the answer runs in the open step. The queue is drained at the
    /// end of the message, or after the answer to the next question. An answer that cannot run here leaves nothing queued.
    /// </summary>
    private async Task<bool> RunAnswerThenQueueAsync(Seller seller, ConversationSession session, SessionContextData ctx, TurnAction action,
        string message, bool fromVoice, Func<Task>? beforeRun, CancellationToken ct)
    {
        var queued = action.Also.Where(a => RequestActions.Contains(a.Action)).Select(a => new QueuedModelTurn(Plain(a), message)).ToList();
        ctx.ModelQueue.AddRange(queued);
        if (!await RunMidFlowAnswerAsync(seller, session, ctx, Plain(action), message, fromVoice, beforeRun, ct, compound: true))
        {
            ctx.ModelQueue.RemoveAll(queued.Contains);
            return false;
        }
        // Another question is open now: say the new request is not lost.
        if (session.State != ConversationState.Idle && ctx.ModelQueue.Count > 0)
            await SendParkedNoticeAsync(seller, session, ctx, ct);
        return true;
    }

    /// <summary>A copy of the action without the list of further actions (the queue keeps one action per entry).</summary>
    private static TurnAction Plain(TurnAction action) => new()
    {
        Action = action.Action, Orders = action.Orders, Products = action.Products, OrderId = action.OrderId, CustomerName = action.CustomerName,
        Status = action.Status, Period = action.Period, PendingOnly = action.PendingOnly, Customer = action.Customer, Field = action.Field,
        Value = action.Value, Topic = action.Topic, OrderByReference = action.OrderByReference, OrderRefVerified = action.OrderRefVerified, PaidHalf = action.PaidHalf, Question = action.Question, OrderEdits = action.OrderEdits, ItemName = action.ItemName,
        Amount = action.Amount, PaidInFull = action.PaidInFull, Courier = action.Courier, Score = action.Score,
    };

    /// <summary>
    /// Runs the queued actions of the same message once no question is open, in order. A queued action that opens a yes/no question stops the loop
    /// until that answer; the rest stay queued. Called at the end of every incoming message.
    /// </summary>
    /// <remarks>A YES to the open question approves that question only: held actions are never run as pre-confirmed, so their own safety checks still apply.</remarks>
    private async Task DrainModelQueueAsync(string fromPhoneNumber, CancellationToken ct)
    {
        var seller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        if (seller.Session is not { } session) return;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        // A queued request never runs over an unsaved draft or a product waiting for Save: it waits until that is answered.
        if (ctx.ModelQueue.Count == 0 || session.State != ConversationState.Idle || HasUnsavedWork(session.State, ctx)) return;
        var catalog = await LoadCatalogAsync(seller, ct);
        while (ctx.ModelQueue.Count > 0 && session.State == ConversationState.Idle && !HasUnsavedWork(session.State, ctx))
        {
            var next = ctx.ModelQueue[0];
            ctx.ModelQueue.RemoveAt(0);
            ctx.RunningTurn = next;
            await PersistAsync(session, ctx, ct);
            await RunOrGuideAsync(seller, session, ctx, next.Action, catalog, next.Message, ct, false, guide: seller.OnboardingComplete, queued: true);
            ctx.RunningTurn = null;
            await PersistAsync(session, ctx, ct);
        }
    }

    /// <summary>
    /// A queued action left marked as running was cut off by a crash or restart. It is not re-run (it may already have saved something):
    /// the seller is told which request it was and to check before sending it again. Called at the start of every message.
    /// </summary>
    private async Task ReportCutOffQueuedTurnAsync(string fromPhoneNumber, CancellationToken ct)
    {
        var seller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        if (seller.Session is not { } session) return;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        if (ctx.RunningTurn is not { } cutOff) return;
        ctx.RunningTurn = null;
        await PersistAsync(session, ctx, ct);
        await ReplyAsync(seller, MessageTemplates.Get("queue.001", cutOff.Message), ct);
    }

    /// <summary>True when the action has the details its handler needs, so the echo ("Maine suna") is sent only when this path answers.</summary>
    private async Task<bool> CanRunAsync(Seller seller, TurnAction action, string message, CancellationToken ct) => action.Action switch
    {
        TurnAction.CreateOrder => action.Orders.Count > 0,
        TurnAction.AddProduct => action.Products.Count > 0,
        TurnAction.EditProduct => action.Products.Count > 0 && action.Products[0].Price is > 0,
        TurnAction.AddStock => action.Products.Count > 0 && (action.Products[0].Stock is > 0 || action.Products[0].StockPacks is > 0),
        TurnAction.Undo or TurnAction.SendReceipt or TurnAction.Confused => true,
        TurnAction.ShowCatalog or TurnAction.ShowSummary or TurnAction.ShowOrders or TurnAction.ShowCustomer or TurnAction.HowTo or TurnAction.ContactSupport => true,
        TurnAction.ShowOrder => SaidOrderId(action, message) is not null || await ModelCustomerAsync(seller, action.CustomerName, ct) is not null,
        TurnAction.UpdateStatus => action.Status is not null && (SaidOrderId(action, message) is not null
                                   || (SaidName(action.CustomerName, message) && await ModelCustomerAsync(seller, action.CustomerName, ct) is not null)),
        // Same lookup as the run below (the resolved customer's latest order), so "runnable" never promises an order the run cannot find.
        TurnAction.CancelOrder => SaidOrderId(action, message) is not null
            || (SaidName(action.CustomerName, message) && await ModelCustomerAsync(seller, action.CustomerName, ct) is { } cancelFor
                && await FindLatestOrderByCustomerNameAsync(seller, cancelFor.Name, ct) is not null),
        TurnAction.AddCustomer => action.Customer is not null,
        TurnAction.EditCustomer => action.CustomerName is not null && action.Field is not null && !string.IsNullOrWhiteSpace(action.Value),
        TurnAction.EditOrder => action.OrderEdits.Count > 0 && (SaidOrderId(action, message) is not null
                                || (SaidName(action.CustomerName, message) && await FindLatestOrderByCustomerNameAsync(seller, action.CustomerName!, ct) is not null)),
        TurnAction.ExchangeSize => action.ItemName is not null && !string.IsNullOrWhiteSpace(action.Value) && (SaidOrderId(action, message) is not null
                                || (SaidName(action.CustomerName, message) && await FindLatestOrderByCustomerNameAsync(seller, action.CustomerName!, ct) is not null)),
        TurnAction.CreateCategory => !string.IsNullOrWhiteSpace(action.Value),
        TurnAction.DeleteProduct => action.Products.Count > 0 && !string.IsNullOrWhiteSpace(action.Products[0].Name),
        TurnAction.DeleteCustomer => !string.IsNullOrWhiteSpace(action.CustomerName),
        // Money: an amount the seller said (digits or words), or "poora / COD aa gaya"; and an order: its number said, or the named customer's unpaid one.
        TurnAction.RecordPayment => (action.PaidInFull || action.PaidHalf || action.Amount is > 0 && SaidNumbers(message).Contains((long)Math.Round(action.Amount.Value, MidpointRounding.AwayFromZero)))
                                    && await ModelPaymentOrderAsync(seller, action, message, ct) is not null,
        TurnAction.CodPending => true,
        TurnAction.RecordPayout => action.Amount is > 0 && SaidNumbers(message).Contains((long)Math.Round(action.Amount.Value, MidpointRounding.AwayFromZero)),
        TurnAction.RecordExpense or TurnAction.MonthlyExpense => !string.IsNullOrWhiteSpace(action.Value)
            && action.Amount is > 0 && SaidNumbers(message).Contains((long)Math.Round(action.Amount.Value, MidpointRounding.AwayFromZero)),
        // The tracking number must be in the seller's words (it is copied, never made up), and the order must be found.
        TurnAction.SetTracking => !string.IsNullOrWhiteSpace(action.Value) && Compact(message).Contains(Compact(action.Value), StringComparison.OrdinalIgnoreCase)
                                  && await ModelTrackingOrderAsync(seller, action, message, ct) is not null,
        TurnAction.RestoreProduct => action.Products.Count > 0 && !string.IsNullOrWhiteSpace(action.Products[0].Name),
        TurnAction.RestoreCustomer => !string.IsNullOrWhiteSpace(action.CustomerName),
        TurnAction.RecordLoss => SaidLoss(action, message),
        TurnAction.SetStock => SaidStock(action, message),
        // With an order number or a customer from the model, that order must be found: a miss never turns into a change of the usual charge.
        TurnAction.SetDelivery => SaidDelivery(action, message)
                                  && (IsDefaultDelivery(action) || await ModelTrackingOrderAsync(seller, action, message, ct) is not null),
        _ => false,
    };

    /// <summary>A product is named and the pieces written off are a count the seller said.</summary>
    private static bool SaidLoss(TurnAction action, string message) =>
        action.Products is [{ Stock: > 0 and var pieces } lost, ..] && !string.IsNullOrWhiteSpace(lost.Name) && SaidNumbers(message).Contains(pieces);

    /// <summary>A product is named and the figure was said; a total of 0 needs a "zero" word or a said zero, and taking off 0 is nothing.</summary>
    private static bool SaidStock(TurnAction action, string message) =>
        action.Products is [{ Stock: { } count } counted, ..] && !string.IsNullOrWhiteSpace(counted.Name)
        && (count > 0 ? SaidNumbers(message).Contains(count) : action.Value != "reduce" && (FreeWord.IsMatch(message) || SaidNumbers(message).Contains(0)));

    private static readonly System.Text.RegularExpressions.Regex FreeWord = new(
        @"(?<![\p{L}])(?:free|muft|zero|sifar|مفت|فری|صفر)(?![\p{L}])",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The delivery charge is a figure the seller said; 0 needs a "free" word or a said zero.</summary>
    private static bool SaidDelivery(TurnAction action, string message) => action.Amount switch
    {
        0 => FreeWord.IsMatch(message) || SaidNumbers(message).Contains(0),
        { } charge => SaidNumbers(message).Contains((long)Math.Round(charge, MidpointRounding.AwayFromZero)),
        _ => false,
    };

    private static bool IsDefaultDelivery(TurnAction action) => action.OrderId is null && string.IsNullOrWhiteSpace(action.CustomerName);

    private static string DeliveryText(decimal charge) => charge > 0 ? Formatters.Money(charge) : "free";

    private static string Compact(string text) => new(text.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());

    /// <summary>The order a tracking number is for: its number said, or the named customer's latest order that is not cancelled or returned.</summary>
    private async Task<Order?> ModelTrackingOrderAsync(Seller seller, TurnAction action, string message, CancellationToken ct)
    {
        if (SaidOrderId(action, message) is { } id)
            return await _db.Orders.Include(o => o.Customer).FirstOrDefaultAsync(o => o.SellerId == seller.Id && o.Id == id, ct);
        if (!SaidName(action.CustomerName, message) || await ModelCustomerAsync(seller, action.CustomerName, ct) is not { } customer) return null;
        return await _db.Orders.Include(o => o.Customer)
            .Where(o => o.SellerId == seller.Id && o.CustomerId == customer.Id && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// The order a payment is for: the number the seller said, or the named customer's latest order that is not paid yet (and not cancelled or returned).
    /// Null when neither points at one.
    /// </summary>
    private async Task<Order?> ModelPaymentOrderAsync(Seller seller, TurnAction action, string message, CancellationToken ct)
    {
        if (SaidOrderId(action, message) is { } id)
        {
            if (await new ReferenceResolver(_db).ResolveOrderAsync(seller.Id, id, ct) is not { Status: ReferenceStatus.Resolved, Id: { } ownedId }) return null;
            return await _db.Orders.Include(o => o.Customer).FirstOrDefaultAsync(o => o.Id == ownedId, ct);
        }
        if (!SaidName(action.CustomerName, message) || await ModelCustomerAsync(seller, action.CustomerName, ct) is not { } customer) return null;
        return await _db.Orders.Include(o => o.Customer)
            .Where(o => o.SellerId == seller.Id && o.CustomerId == customer.Id && o.PaymentStatus != PaymentStatus.Paid
                        && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).FirstOrDefaultAsync(ct);
    }

    private sealed record OpenDebt(Customer Customer, List<Order> Orders);

    /// <summary>The named buyer's open (not paid, not cancelled / returned) orders, oldest first, when there are several and no order number was said.</summary>
    private async Task<OpenDebt?> ModelOpenDebtAsync(Seller seller, TurnAction action, string message, CancellationToken ct)
    {
        if (SaidOrderId(action, message) is not null) return null;
        if (!SaidName(action.CustomerName, message) || await ModelCustomerAsync(seller, action.CustomerName, ct) is not { } customer) return null;
        var orders = await OpenOrdersOfAsync(seller, customer.Id, ct);
        return orders.Count > 1 ? new OpenDebt(customer, orders) : null;
    }

    private Task<List<Order>> OpenOrdersOfAsync(Seller seller, int customerId, CancellationToken ct) =>
        _db.Orders.Include(o => o.Customer)
            .Where(o => o.SellerId == seller.Id && o.CustomerId == customerId && o.PaymentStatus != PaymentStatus.Paid
                        && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .OrderBy(o => o.CreatedAt).ThenBy(o => o.Id).ToListAsync(ct);

    /// <summary>After YES: pays the buyer's open orders oldest first (all of them when no amount), every full payment through <see cref="MarkFullyPaid"/>.</summary>
    private async Task SettleCustomerDebtAsync(Seller seller, int customerId, ModelEditData edit, CancellationToken ct)
    {
        var orders = await OpenOrdersOfAsync(seller, customerId, ct);
        if (orders.Count == 0) { await ReplyAsync(seller, MessageTemplates.Get("model-settle.none", edit.Name), ct); return; }
        var left = edit.Amount ?? decimal.MaxValue;
        decimal taken = 0;
        var touched = 0;
        foreach (var order in orders)
        {
            if (left <= 0) break;
            var balance = OrderMoney.Balance(order);
            if (left >= balance) { taken += MarkFullyPaid(seller, order); left -= balance; }
            else { LogPaymentChange(seller, order); order.AmountPaid += left; taken += left; left = 0; }
            touched++;
        }
        await ReplyAsync(seller, MessageTemplates.Get("model-settle.done", edit.Name, touched, Formatters.Money(taken), Formatters.Money(orders.Sum(OrderMoney.Balance))), ct);
    }

    /// <summary>
    /// The order number the model returned, only when the seller said that number (digits or words: "order 3", "teen number", "تین نمبر").
    /// A number the seller never said is not used ("تین نمبر آرڈر پہنچ گیا" once came back as order 1): the customer's latest order, or a question, answers instead.
    /// </summary>
    internal static int? SaidOrderId(TurnAction action, string message)
    {
        if (action.OrderId is not { } id) return null;
        if (action.OrderRefVerified) return id;
        var normalized = InputTextNormalizer.Normalize(message);
        if (!HasExplicitOrderReference(normalized)) return null;
        return SpokenNumbers.DigitAmounts(normalized).Contains(id) || SpokenNumbers.Amounts(normalized).Contains(id) || SpokenNumbers.SmallCounts(normalized).Contains(id) ? id : null;
    }

    // Whole words only ("numbers" in a sentence is not "num"), plus "#12".
    private static readonly System.Text.RegularExpressions.Regex OrderReference = new(
        @"(?<![\p{L}])(?:orders?|odr|number|num|no|nambar|numbar|id|آرڈر|نمبر)(?![\p{L}])|#\s*\d",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool HasExplicitOrderReference(string message) => OrderReference.IsMatch(message);

    /// <summary>The reply when nothing ran: the model's own question, or what the bot can do, so the seller is never left with a guess.</summary>
    /// <summary>Asks the seller when the words state one quantity that no drafted item carries. Writes nothing.</summary>
    private async Task<bool> ReplyQuantityUnmatchedAsync(Seller seller, TurnAction action, string message, List<CatalogEntry> catalog, CancellationToken ct)
    {
        var items = action.Orders.SelectMany(o => o.Items).ToList();
        // "2.5kg": the model can only return a whole number, so the fraction would be rounded without a word.
        if (UnkeptFraction(message, items, catalog) is { } fraction)
        {
            await ReplyAsync(seller, MessageTemplates.Get("model-qty.fraction", fraction), ct);
            return true;
        }
        var prices = items.Where(i => i.StatedUnitPrice is not null).Select(i => i.StatedUnitPrice!.Value).ToList();
        // "House 5" in the address is never a quantity.
        var withoutAddress = action.Orders.Select(o => o.Address?.Trim()).Where(a => !string.IsNullOrEmpty(a))
            .Aggregate(message, (text, address) => text.Replace(address!, " ", StringComparison.OrdinalIgnoreCase));
        if (ProductQuantityParser.UnmatchedQuantity(withoutAddress, items.Select(i => i.Quantity), prices, ListingNumbers(catalog, message)) is not { } said) return false;
        var drafted = string.Join(", ", items.Select(i => i.Quantity).Distinct());
        await ReplyAsync(seller, MessageTemplates.Get("model-qty.001", said.ToString(), drafted), ct);
        return true;
    }

    private static readonly System.Text.RegularExpressions.Regex TypedFraction = new(@"(?<![\d.,/])(?<n>\d{1,3}\.\d{1,2})(?![\d]|[.,/]\d)\s*(?:kg|kilo|gm?|gram|l|ltr|lit(?:er|re)|dozen|darjan|meter|gaz)?\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>A typed fraction that is neither a pack size in the catalog ("Pepsi 1.5L") nor a price of the order; null when there is none.</summary>
    private static string? UnkeptFraction(string message, IReadOnlyList<AiOrderItemDraft> items, IReadOnlyList<CatalogEntry> catalog)
    {
        foreach (System.Text.RegularExpressions.Match m in TypedFraction.Matches(message))
        {
            var typed = m.Groups["n"].Value;
            var value = decimal.Parse(typed, System.Globalization.CultureInfo.InvariantCulture);
            if (value == decimal.Truncate(value) || items.Any(i => i.StatedUnitPrice == value)) continue;
            if (catalog.Any(e => e.Product.UnitQty == value || e.Product.Name.Contains(typed, StringComparison.Ordinal) || e.Product.Size?.Contains(typed, StringComparison.Ordinal) == true)) continue;
            return m.Value.Trim();
        }
        return null;
    }

    /// <summary>
    /// The whole-number size and pack count of each listing the line names (case-insensitive). Those numbers describe the listing, not the order.
    /// </summary>
    private static List<int> ListingNumbers(IReadOnlyList<CatalogEntry> catalog, string message)
    {
        var lower = message.ToLowerInvariant();
        var numbers = new List<int>();
        foreach (var entry in catalog)
        {
            var name = entry.Product.Name?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(name) || !lower.Contains(name, StringComparison.Ordinal)) continue;
            var pack = entry.Product.UnitQty;
            // A plain listing sold by the piece has pack 1 by default: that is no number of its name, and ignoring it would hide "1 shirt".
            var plain = pack == 1 && entry.Product.UnitType == "piece";
            if (!plain && pack > 0 && pack == decimal.Truncate(pack) && pack <= ProductQuantityParser.MaxQuantity) numbers.Add((int)pack);
            if (int.TryParse(entry.Product.Size, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size)) numbers.Add(size);
        }
        return numbers;
    }

    private async Task ReplyNotRunAsync(Seller seller, TurnAction action, CancellationToken ct)
    {
        var profile = Industry(seller);
        var reply = action.Action switch
        {
            TurnAction.Clarify when !string.IsNullOrWhiteSpace(action.Question) => MessageTemplates.Get("model-first.clarify", action.Question!.Trim()),
            TurnAction.HelpOrChat => MessageTemplates.Get("model-first.help", profile.MainLine, profile.OrderExample),
            TurnAction.OutOfScope => MessageTemplates.Get("model-first.scope", profile.MainLine, profile.OrderExample),
            TurnAction.Undo => MessageTemplates.Get("model-first.howto.undo"),
            _ => MessageTemplates.Get("model-first.unclear", profile.MainLine, profile.OrderExample),
        };
        if (_notRunReplies?.Add(reply) == false) return;
        await ReplyAsync(seller, reply, ct);
    }

    /// <summary>What was already answered for a request of this message that could not run: two such requests get one "samajh nahi aayi", not two.</summary>
    private HashSet<string>? _notRunReplies;

    /// <summary>"chini ka rate kya hai", "black kurti S mein kitne piece bache": that product's price and stock, or its variants; else a catalog search.</summary>
    private async Task ShowOneProductAsync(Seller seller, SessionContextData ctx, string name, CancellationToken ct)
    {
        var (product, variants) = await FindProductMatchAsync(seller, name, ct);
        if (product is not null) variants = [product];
        if (variants.Count == 0) { await HandleCatalogAsync(seller, ctx, "q:" + name, ct); return; }
        await ReplyAsync(seller, MessageTemplates.Get("product-one.001", string.Join("\n", variants.Select(p =>
            $"• {Formatters.Isolate(Formatters.ProductLabel(p))} - {Formatters.Money(p.Price)}" + (p.StockQty is { } q ? $" (stock {q})" : "")))), ct);
    }

    private const int CustomerOrdersShown = 10;

    /// <summary>"pichle haftay Zara ne kya mangwaya tha": that buyer's latest orders of the period, never everyone's.</summary>
    private async Task ShowCustomerOrdersAsync(Seller seller, SessionContextData ctx, Customer customer, string? period, CancellationToken ct)
    {
        var (start, end) = ReportRange(seller, period);
        var orders = await _db.Orders.AsNoTracking().Include(o => o.Customer).Include(o => o.Items)
            .Where(o => o.SellerId == seller.Id && o.CustomerId == customer.Id && o.CreatedAt >= start && o.CreatedAt < end)
            .OrderByDescending(o => o.CreatedAt).Take(CustomerOrdersShown).ToListAsync(ct);
        var label = PeriodLabel(seller, period);
        if (orders.Count == 0) { await ReplyAsync(seller, MessageTemplates.Get("model-orders.customer.none", customer.Name, label), ct); return; }
        ctx.LastListOrderIds = orders.Select(o => o.Id).ToList();
        await ReplyAsync(seller, MessageTemplates.Get("model-orders.customer", customer.Name, label,
            string.Join("\n", orders.Select((o, i) => Formatters.OrderLine(i + 1, o, seller.TimeZoneId ?? SellerClock.DefaultTimeZoneId)))), ct);
    }

    /// <summary>The saved customer the model's name points at: an exact name, or the only customer whose name contains it. Null when none or several match.</summary>
    private async Task<Customer?> ModelCustomerAsync(Seller seller, string? name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (await new ReferenceResolver(_db).ResolveCustomerAsync(seller.Id, name, ct) is not { Status: ReferenceStatus.Resolved, Id: { } id }) return null;
        return await _db.Customers.FirstOrDefaultAsync(c => c.Id == id && c.SellerId == seller.Id && c.DeletedAt == null, ct);
    }

    /// <summary>Actions this path runs without a YES. The rest (money, status, edits, deletes) always ask first, so a "nahi" there costs nothing.</summary>
    private static readonly HashSet<string> UnconfirmedWrites = new()
    {
        TurnAction.AddProduct, TurnAction.AddStock, TurnAction.AddCustomer, TurnAction.RestoreCustomer, TurnAction.CreateCategory,
    };

    /// <summary>The held question names what it is about: several held writes from one message would otherwise ask in identical words and read as a loop.</summary>
    internal static string HeldLabelForTests(TurnAction action) => HeldLabel(action);

    private static string HeldLabel(TurnAction action)
    {
        var label = ActionLabels.GetValueOrDefault(action.Action, action.Action);
        var about = action.Products.Count > 0
            ? string.Join("; ", action.Products.Select(p => string.Join(" ", new[] { p.Name }
                .Concat(p.Attributes.Values).Concat(p.Colors).Concat(p.Sizes)
                // A pack count ("2 carton") is not a piece count, so it is shown with its pack word.
                .Append(p.Stock is { } n ? $"x {n} {p.PackName}".TrimEnd() : "")
                .Where(x => !string.IsNullOrWhiteSpace(x)))
                // The seller sees the money figures before saying YES, so a misheard price is caught here, not after the save.
                + (p.Price is { } price ? $", Price {Formatters.Money(price)}" : "")
                + (p.Cost is { } cost ? $", Cost {Formatters.Money(cost)}" : "")))
            : action.Customer?.Name ?? action.CustomerName ?? action.Value;
        return string.IsNullOrWhiteSpace(about) ? label : $"{label} ({about})";
    }

    internal const string HeldNegatedKind = "held_negated";

    /// <summary>Runs the four core actions with the handlers the typed commands already use. False = not one of them (or not enough detail): the older pipeline answers.</summary>
    /// <param name="confirmed">The seller already said YES to this action (a held one): it is not held again.</param>
    private async Task<bool> RunTurnActionAsync(Seller seller, ConversationSession session, SessionContextData ctx, TurnAction action,
        List<CatalogEntry> catalog, string message, CancellationToken ct, bool fromScreenshot, bool confirmed = false, AiImageInput? image = null)
    {
        Trace.SelectAction(action.Action);
        // A price, cost or delivery charge the model returned must be a figure the seller actually said. Otherwise nothing runs; the seller is asked.
        // Figures and details taken from the shop's own records are not "unsaid": the catalog price of an item, the usual delivery charge,
        // and a saved customer's name and phone ("Bilal ko do frock" comes back as Bilal Ahmed, his number and Rs.1800 each).
        var savedCustomers = await _db.Customers.Where(c => c.SellerId == seller.Id && c.DeletedAt == null).Select(c => new { c.Name, c.Phone }).ToListAsync(ct);
        var recordAmounts = catalog.Select(c => (long)Math.Round(c.Product.Price, MidpointRounding.AwayFromZero))
            .Concat(catalog.Select(c => ProductPack.Of(c.Product)?.Price).Where(p => p is not null).Select(p => (long)Math.Round(p!.Value, MidpointRounding.AwayFromZero)))
            .Append((long)Math.Round(seller.DefaultDeliveryCharge, MidpointRounding.AwayFromZero)).ToHashSet();
        // A product that comes in a carton / box: the per-piece cost, stock and price are worked out here from what the seller said about the pack.
        var saidNumbers = SaidNumbers(message);
        var derivedFigures = new List<decimal>();
        var asRead = action;
        if (action.Action == TurnAction.AddProduct)
        {
            var perPiece = action.Products.Select(p => ProductPack.FromModel(p, saidNumbers)).ToList();
            derivedFigures.AddRange(perPiece.SelectMany(p => p.Derived));
            action = new TurnAction { Action = action.Action, Products = perPiece.Select(p => p.Product).ToList() };
        }
        // A product screenshot: its figures are in the picture, not in the words, so they are shown for YES instead of refused as unsaid.
        if ((fromScreenshot || IsPastedProductBlock(message)) && action.Action == TurnAction.AddProduct && action.Products.Count > 0)
        {
            // Three or more rows is a menu / price list: the one understanding call returns only a handful of them, so read it with the dedicated
            // picture reader (every column, categories). It takes a use like any picture read; with fewer rows or over the cap the quick read stands.
            if (image is not null && action.Products.Count >= MinAutoPriceListRows && CanParkPictureSteps(session, ctx)
                && TryTakeUsage(seller, seller.WhatsAppPhoneNumber, MediaKind.Image, out _, out _))
            {
                var listReading = await ReadPriceListAsync(seller, image, ct);
                await ApplyAliasesToReadingAsync(seller, listReading, ct);
                var listStep = IsRealPriceList(listReading) ? BuildPictureStep(PictureLabels.Products, listReading, "") : null;
                if (listStep is not null && listStep.Split('\n').Length >= MinAutoPriceListRows)
                {
                    ctx.PendingPictureMediaIds = null;
                    ctx.PendingPictureAt = null;
                    await ParkPictureStepsAsync(seller, session, ctx, PictureLabels.Products, new List<string> { listStep }, 0, ct,
                        DoubtfulPictureLines(PictureLabels.Products, listReading));
                    return true;
                }
                RefundUsage(seller.WhatsAppPhoneNumber, MediaKind.Image);
            }
            await ProposeScreenshotProductsAsync(seller, session, ctx, action, ct);
            return true;
        }

        var recordPhones = savedCustomers.Select(c => new string((c.Phone ?? "").Where(char.IsDigit).ToArray())).Where(d => d.Length >= 7)
            .Select(d => d.Length > 10 ? d[^10..] : d).ToHashSet(StringComparer.Ordinal);
        var recordNames = savedCustomers.Select(c => c.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        RepairDictatedPhones(action, message);
        DropUnknownCost(action, message);
        // A per-piece price worked out from a pack is never among the said amounts: it is not a misread, and the pack price must not replace it.
        if (!(action.Products is [{ Price: { } piece }] && derivedFigures.Contains(piece))) RepairSpokenPrices(action, message);
        // An order screenshot: its figures, name and phone are in the picture, not in the words. The order is shown for Save / Cancel like any other.
        var readFromPicture = fromScreenshot && action.Action == TurnAction.CreateOrder;
        var unquoted = readFromPicture ? new List<string>() : UnquotedFigureTexts(confirmed, action, message, recordAmounts, derivedFigures)
            .Concat(UnquotedDetails(action, message, recordPhones, recordNames)).ToList();
        if (unquoted.Count > 0)
        {
            // A cost sentence whose figure the model put elsewhere (often the catalog price copied into cost): the reply must not echo that
            // unsaid figure as if the seller had said it; it asks for the cost line to be typed.
            if (PlanVerifier.CostWords.IsMatch(message) && SaidNumbers(message).Count > 0)
            {
                var costProduct = action.Products.FirstOrDefault()?.Name;
                await ReplyAsync(seller, MessageTemplates.Get("model-cost.001", costProduct ?? "product"), ct);
                return true;
            }
            // The seller said no figure at all: the figure the model came up with is not theirs, so it is never echoed back ("saaf nahi mili: 1200").
            if (SaidNumbers(message).Count == 0)
            {
                // "Pehle product ko save karna hai": with no card open, the product typed a moment ago is shown for Save / Cancel. Nothing is saved here.
                if (action.Action == TurnAction.AddProduct && ctx.PendingProductJson is null && !HasUnsavedWork(session.State, ctx)
                    && await RecentUnsavedProductLinesAsync(seller, ct) is { } recovered)
                {
                    await AskProductConfirmationAsync(seller, ctx, recovered, ct);
                    return true;
                }
                await ReplyAsync(seller, action.Action == TurnAction.AddProduct
                    ? MessageTemplates.Get("model-product.nodraft", IndustryProfiles.Resolve(seller.BusinessType).CostLine)
                    : MessageTemplates.Get("model-amount.002"), ct);
                return true;
            }
            await ReplyAsync(seller, MessageTemplates.Get("model-amount.001", string.Join(", ", unquoted)), ct);
            return true;
        }

        // The message also says no / don't / wrong: the model may have read the opposite of what was meant ("frock 5 aur nahi aayi"). A write that would
        // run straight away waits for YES instead. A product screenshot or pasted page was already shown for YES (above).
        // Asked only after the number repairs and the figure check above, so the question shows the figures that will be saved.
        if (!confirmed && UnconfirmedWrites.Contains(action.Action) && ActionRisk.SaysNo(message))
        {
            // Figures worked out from a pack are not in the seller's words, so the YES run must work them out again from the action as read.
            var held = derivedFigures.Count == 0 ? action : asRead;
            ctx.ModelEdit = new ModelEditData { Kind = HeldNegatedKind, Held = new QueuedModelTurn(Plain(held), message) };
            SetState(session, ConversationState.AwaitingModelStatusConfirmation);
            await AskYesNoAsync(seller, MessageTemplates.Get("model-held.001", HeldLabel(action)), ct);
            return true;
        }
        var orderId = SaidOrderId(action, message);
        // Remembered for "us ka" / "wahi order" in the next messages.
        if (orderId is { } talked) RememberOrder(ctx, talked);
        if (await ModelCustomerAsync(seller, action.CustomerName, ct) is { } talkedAbout) RememberCustomer(ctx, talkedAbout.Id);
        switch (action.Action)
        {
            case TurnAction.Confused:
                await SendConfusedHelpAsync(seller, session, ctx, ct);
                return true;

            case TurnAction.Undo:
                await AskModelUndoAsync(seller, session, ctx, ct);
                return true;

            case TurnAction.SendReceipt:
                await SendModelReceiptAsync(seller, ctx, action, orderId, ct);
                return true;

            case TurnAction.CreateOrder when action.Orders.Count > 0:
                if (!readFromPicture && await ReplyQuantityUnmatchedAsync(seller, action, message, catalog, ct)) return true;
                await HandleAnalysisAsync(seller, session, ctx,
                    new AiMessageAnalysis { Intent = "new_order", IsOrderAttempt = true, Order = action.Orders[0], AdditionalOrders = action.Orders.Skip(1).ToList() },
                    catalog, fromScreenshot, ct, message);
                return true;

            case TurnAction.AddProduct when action.Products.Count > 0:
                // The handler keeps only numbers and details found in the seller's words; the figures worked out from the pack are added to those words.
                var support = derivedFigures.Select(d => d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
                    .Concat(action.Products.SelectMany(p => p.Attributes.Where(a => ProductPack.IsPackKey(a.Key)).Select(a => a.Value)));
                await HandleNewProductsAsync(seller, ctx, action.Products, string.Join(' ', support.Prepend(message)), ct);
                return true;

            case TurnAction.AddStock when action.Products.Count > 0:
                await HandleModelStockAsync(seller, session, ctx, action.Products[0], saidNumbers, confirmed, ct);
                return true;

            case TurnAction.ShowCatalog when action.Products.Count > 0 && !string.IsNullOrWhiteSpace(action.Products[0].Name):
                await ShowOneProductAsync(seller, ctx, action.Products[0].Name.Trim(), ct);
                return true;

            case TurnAction.ShowCatalog:
                await HandleCatalogAsync(seller, ctx, null, ct);
                return true;

            case TurnAction.ShowSummary:
                await HandleTodaysSummaryAsync(seller, ModelFirstPeriod(action.Period), ct);
                return true;

            case TurnAction.ShowOrders when !action.PendingOnly && action.Period is null && await ModelCustomerAsync(seller, action.CustomerName, ct) is { } orderCustomer:
                await HandleCustomerOrderLookupAsync(seller, new ParsedCommand { Kind = CommandKind.CustomerOrderLookup, Text = orderCustomer.Name }, ct);
                return true;

            case TurnAction.ShowOrders when !action.PendingOnly && await ModelCustomerAsync(seller, action.CustomerName, ct) is { } periodCustomer:
                await ShowCustomerOrdersAsync(seller, ctx, periodCustomer, ModelFirstPeriod(action.Period), ct);
                return true;

            case TurnAction.ShowOrders when action.PendingOnly:
                await HandlePendingOrdersAsync(seller, ctx, ct);
                return true;

            case TurnAction.ShowOrders:
                await HandleOrdersTodayAsync(seller, ctx, ModelFirstPeriod(action.Period), ct);
                return true;

            case TurnAction.ShowOrder when orderId is { } showId:
                await HandleOrderDetailAsync(seller, ctx, showId, ct);
                return true;

            case TurnAction.ShowOrder when await ModelCustomerAsync(seller, action.CustomerName, ct) is { } detailCustomer:
                await HandleCustomerOrderLookupAsync(seller, new ParsedCommand { Kind = CommandKind.CustomerOrderLookup, Text = detailCustomer.Name }, ct);
                return true;

            case TurnAction.UpdateStatus when orderId is { } statusId && action.Status is not null:
                // A status the model picked (maybe from a misheard voice note) waits for YES/NO before the order changes.
                await AskStatusConfirmationAsync(seller, session, ctx, statusId, action.Status,
                    MessageTemplates.Get("model-status.001", statusId, action.Status), ct);
                return true;

            case TurnAction.CancelOrder when orderId is { } cancelId:
                await HandleCancelOrderRequestAsync(seller, session, ctx,
                    new ParsedCommand { Kind = CommandKind.CancelOrder, Number = cancelId }, ct);
                return true;

            case TurnAction.CancelOrder when SaidName(action.CustomerName, message)
                                             && await ModelCustomerAsync(seller, action.CustomerName, ct) is { } cancelCustomer
                                             && await FindLatestOrderByCustomerNameAsync(seller, cancelCustomer.Name, ct) is { } latestCancel:
                await HandleCancelOrderRequestAsync(seller, session, ctx,
                    new ParsedCommand { Kind = CommandKind.CancelOrder, Number = latestCancel.Id }, ct);
                return true;

            case TurnAction.UpdateStatus when action.Status is not null && SaidName(action.CustomerName, message)
                                              && await ModelCustomerAsync(seller, action.CustomerName, ct) is { } statusCustomer
                                              && await FindLatestOrderByCustomerNameAsync(seller, statusCustomer.Name, ct) is { } latest:
                await AskStatusConfirmationAsync(seller, session, ctx, latest.Id, action.Status,
                    MessageTemplates.Get("model-status.002", latest.Id, statusCustomer.Name, action.Status), ct);
                return true;

            case TurnAction.EditProduct when action.Products.Count > 0 && action.Products[0].Price is > 0:
                // The question is bound to one product (by id): a name that fits several variants or none is never asked about.
                var (repriced, priceVariants) = await FindProductMatchAsync(seller, action.Products[0].Name, ct);
                if (repriced is null && priceVariants.Count > 1) { await ReplyVariantChoiceAsync(seller, action.Products[0].Name, priceVariants, ct); return true; }
                if (repriced is null) { await ReplyAsync(seller, MessageTemplates.Get("commands.026", action.Products[0].Name), ct); return true; }
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.EditProduct, Name = Formatters.ProductLabel(repriced), ProductId = repriced.Id, Amount = action.Products[0].Price };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get("model-edit.001", Formatters.ProductLabel(repriced), Formatters.Money(action.Products[0].Price!.Value), Formatters.Money(repriced.Price)), ct);
                return true;

            case TurnAction.AddCustomer when action.Customer is { } buyer:
                await HandleCustomerAddAsync(seller,
                    new ParsedCommand { Kind = CommandKind.CustomerAdd, Text = buyer.Name, Text2 = buyer.Phone, Text3 = buyer.Address, Text4 = buyer.City }, ct);
                return true;

            case TurnAction.EditCustomer when action.CustomerName is { } editName && action.Field is { } field && !string.IsNullOrWhiteSpace(action.Value):
                var newValue = action.Value!.Trim();
                if (field == "phone" && !IsPlausiblePhone(newValue))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("model-edit.003", newValue), ct);
                    return true;
                }
                // The question is bound to one resolved customer (by id); an unknown or ambiguous name is never asked about, let alone updated by name.
                if (await ModelCustomerAsync(seller, editName, ct) is not { } editCustomer)
                {
                    await ReplyAsync(seller, MessageTemplates.Get("customers.003", editName), ct);
                    return true;
                }
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.EditCustomer, Name = editCustomer.Name, CustomerId = editCustomer.Id, Field = field, Value = newValue };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get("model-edit.002", ctx.ModelEdit.Name, ModelFieldLabel(field), newValue), ct);
                return true;

            case TurnAction.ShowCustomer when await ModelCustomerAsync(seller, action.CustomerName, ct) is { } shown:
                await HandleCustomerDetailAsync(seller, ctx, new ParsedCommand { Kind = CommandKind.CustomerDetail, Text = shown.Name }, ct);
                return true;

            case TurnAction.ShowCustomer when !string.IsNullOrWhiteSpace(action.CustomerName):
                await HandleCustomerSearchAsync(seller, action.CustomerName!.Trim(), ct);
                return true;

            case TurnAction.ShowCustomer:
                await HandleCustomerListAsync(seller, ctx, ct);
                return true;

            case TurnAction.EditOrder when action.OrderEdits.Count > 0:
                await ProposeOrderEditAsync(seller, session, ctx, action, orderId, message, ct);
                return true;

            case TurnAction.ExchangeSize:
                await ProposeSizeExchangeAsync(seller, session, ctx, action, orderId, ct);
                return true;

            case TurnAction.CreateCategory:
                await HandleCreateCategoryAsync(seller, action.Value!, ct);
                return true;

            case TurnAction.DeleteProduct when action.Products.Count > 0:
                // The product is found first (a variant name lists its sizes / colours); it is taken off the list only after YES.
                var (doomed, variants) = await FindProductMatchAsync(seller, action.Products[0].Name, ct);
                if (doomed is null && variants.Count > 1) { await ReplyVariantChoiceAsync(seller, action.Products[0].Name, variants, ct); return true; }
                if (doomed is null) { await ReplyAsync(seller, MessageTemplates.Get("commands.022", action.Products[0].Name), ct); return true; }
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.DeleteProduct, Name = Formatters.ProductLabel(doomed), ProductId = doomed.Id };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get("model-delete.001", Formatters.ProductLabel(doomed)), ct);
                return true;

            case TurnAction.RestoreProduct when action.Products.Count > 0:
                // Only a product taken off the list can come back; it is switched on again after YES.
                var wanted = action.Products[0].Name.Trim();
                var shop = await _db.Products.Where(p => p.SellerId == seller.Id).ToListAsync(ct);
                bool Named(Product p) => string.Equals(Formatters.ProductLabel(p), wanted, StringComparison.OrdinalIgnoreCase)
                                         || p.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase);
                if (shop.FirstOrDefault(p => p.IsActive && Named(p)) is { } live && !shop.Any(p => !p.IsActive && Named(p)))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("model-restore.004", Formatters.ProductLabel(live)), ct);
                    return true;
                }
                // An exact name wins; otherwise the partial matches must be one product. Several are listed and the seller types the full name.
                var removed = shop.Where(p => !p.IsActive && Named(p)).ToList();
                var exact = removed.Where(p => string.Equals(Formatters.ProductLabel(p), wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                var fits = exact.Count > 0 ? exact : removed;
                if (fits.Count == 0)
                {
                    await ReplyAsync(seller, MessageTemplates.Get("model-restore.003", wanted), ct);
                    return true;
                }
                if (fits.Count > 1)
                {
                    await ReplyAsync(seller, MessageTemplates.Get("model-restore.005", wanted, string.Join("\n", fits.Select(p => "• " + Formatters.ProductLabel(p)))), ct);
                    return true;
                }
                var gone = fits[0];
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.RestoreProduct, Name = Formatters.ProductLabel(gone), ProductId = gone.Id };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get("model-restore.001", Formatters.ProductLabel(gone)), ct);
                return true;

            case TurnAction.RestoreCustomer when !string.IsNullOrWhiteSpace(action.CustomerName):
                // The typed "restore customer" flow: within the restore window, the newest removed customer of that name.
                await HandleRestoreCustomerAsync(seller, action.CustomerName!.Trim(), ct);
                return true;

            case TurnAction.DeleteCustomer when !string.IsNullOrWhiteSpace(action.CustomerName):
                // The typed "delete customer" flow: it finds the customer, asks YES, and keeps them restorable for a while.
                await HandleDeleteCustomerRequestAsync(seller, session, ctx, new ParsedCommand
                {
                    Kind = CommandKind.DeleteCustomer, Text = (await ModelCustomerAsync(seller, action.CustomerName, ct))?.Name ?? action.CustomerName!.Trim(),
                }, ct);
                return true;

            case TurnAction.RecordPayment when await ModelOpenDebtAsync(seller, action, message, ct) is { } debt:
                // One buyer with several open orders ("Hassan ka udhaar clear kar do"): the money is spread oldest order first, after YES.
                var debtTotal = debt.Orders.Sum(OrderMoney.Balance);
                var debtAmount = action.Amount is > 0 ? action.Amount : action.PaidHalf ? Math.Round(debtTotal / 2, 0, MidpointRounding.AwayFromZero) : null;
                var settleAll = action.PaidInFull || debtAmount is null;
                if (!settleAll && debtAmount!.Value > debtTotal)
                {
                    await ReplyAsync(seller, MessageTemplates.Get("model-settle.over", debt.Customer.Name, Formatters.Money(debtTotal)), ct);
                    return true;
                }
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.RecordPayment, CustomerId = debt.Customer.Id, Name = debt.Customer.Name, Amount = settleAll ? null : debtAmount };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, settleAll
                    ? MessageTemplates.Get("model-settle.full", debt.Customer.Name, debt.Orders.Count, Formatters.Money(debtTotal))
                    : MessageTemplates.Get("model-settle.amount", debt.Customer.Name, debt.Orders.Count, Formatters.Money(debtAmount!.Value), Formatters.Money(debtTotal - debtAmount.Value)), ct);
                return true;

            case TurnAction.RecordPayment when await ModelPaymentOrderAsync(seller, action, message, ct) is { } payOrder:
                if (payOrder.PaymentStatus == PaymentStatus.Paid)
                {
                    await ReplyAsync(seller, MessageTemplates.Get("order-payments.002", payOrder.Id, Formatters.Money(payOrder.Total)), ct);
                    return true;
                }
                // Money changes only after YES; the question says what will be left to pay.
                var owed = OrderMoney.Balance(payOrder);
                var payAmount = action.Amount is > 0 ? action.Amount : action.PaidHalf ? Math.Round(owed / 2, 0, MidpointRounding.AwayFromZero) : null;
                var full = action.PaidInFull || payAmount is null;
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.RecordPayment, OrderId = payOrder.Id, Amount = full ? null : payAmount };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, full
                    ? MessageTemplates.Get("model-pay.full", payOrder.Id, payOrder.Customer?.Name, Formatters.Money(owed))
                    : MessageTemplates.Get("model-pay.amount", payOrder.Id, payOrder.Customer?.Name, Formatters.Money(payAmount!.Value),
                        Formatters.Money(Math.Max(0, owed - payAmount.Value))), ct);
                return true;

            case TurnAction.CodPending when action.Value == TurnAction.OwedByCustomers:
                await InsightCustomerBalanceAsync(seller, "", ct);
                return true;

            case TurnAction.CodPending:
                // What each courier still owes for delivered COD parcels (ConversationEngine.Payouts.cs).
                await HandlePayoutAsync(seller, new ParsedCommand { Kind = CommandKind.Payout, Text = "pending" }, ct);
                return true;

            case TurnAction.RecordExpense when action.Amount is > 0 && !string.IsNullOrWhiteSpace(action.Value):
            case TurnAction.MonthlyExpense when action.Amount is > 0 && !string.IsNullOrWhiteSpace(action.Value):
                // Money written from a spoken or loose sentence waits for YES (a misheard 15,000 / 50,000 must not be saved); then the same handler as the typed command runs.
                var expenseNote = action.Value!.Trim();
                ctx.ModelEdit = new ModelEditData { Kind = action.Action, Name = expenseNote, Amount = action.Amount };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get(action.Action == TurnAction.MonthlyExpense ? "model-expense.002" : "model-expense.001",
                    expenseNote, Formatters.Money(action.Amount.Value)), ct);
                return true;

            case TurnAction.RecordLoss when SaidLoss(action, message):
                // Stock is written off only after YES, against the one product the question names.
                var (lost, lostVariants) = await FindProductMatchAsync(seller, action.Products[0].Name, ct);
                if (lost is null && lostVariants.Count > 1) { await ReplyVariantChoiceAsync(seller, action.Products[0].Name, lostVariants, ct); return true; }
                if (lost is null) { await ReplyAsync(seller, MessageTemplates.Get("commands.022", action.Products[0].Name), ct); return true; }
                var pieces = action.Products[0].Stock!.Value;
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.RecordLoss, Name = Formatters.ProductLabel(lost), ProductId = lost.Id, Amount = pieces, Value = action.Value?.Trim() };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get("model-loss.001", pieces, Formatters.ProductLabel(lost)), ct);
                return true;

            case TurnAction.SetStock when SaidStock(action, message):
                // A count correction overwrites the figure, so it waits for YES with the old and new stock shown.
                var (stocked, stockedVariants) = await FindProductMatchAsync(seller, action.Products[0].Name, ct);
                if (stocked is null && stockedVariants.Count > 1) { await ReplyVariantChoiceAsync(seller, action.Products[0].Name, stockedVariants, ct); return true; }
                if (stocked is null) { await ReplyAsync(seller, MessageTemplates.Get("commands.022", action.Products[0].Name), ct); return true; }
                var said = action.Products[0].Stock!.Value;
                var reduce = action.Value == "reduce";
                if (reduce && stocked.StockQty is null) { await ReplyAsync(seller, MessageTemplates.Get("guided.stock", Industry(seller).SimpleProductName), ct); return true; }
                var after = reduce ? Math.Max(0, stocked.StockQty!.Value - said) : said;
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.SetStock, Name = Formatters.ProductLabel(stocked), ProductId = stocked.Id, Amount = reduce ? -said : said, Value = reduce ? "add" : "set" };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get("model-stock.001", Formatters.ProductLabel(stocked), stocked.StockQty?.ToString() ?? "-", after), ct);
                return true;

            case TurnAction.SetDelivery when SaidDelivery(action, message) && IsDefaultDelivery(action):
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.SetDelivery, Amount = action.Amount };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get("model-delivery.001", DeliveryText(action.Amount!.Value)), ct);
                return true;

            case TurnAction.SetDelivery when SaidDelivery(action, message) && await ModelTrackingOrderAsync(seller, action, message, ct) is { } charged:
                if (IsDispatched(charged))
                {
                    await ReplyAsync(seller, MessageTemplates.Get("delivery.002", charged.Id, Formatters.Status(charged.Status), charged.Id), ct);
                    return true;
                }
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.SetDelivery, OrderId = charged.Id, Amount = action.Amount };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get("model-delivery.002", charged.Id, charged.Customer?.Name, DeliveryText(action.Amount!.Value)), ct);
                return true;

            case TurnAction.RecordPayout when action.Amount is > 0:
                var courier = string.IsNullOrWhiteSpace(action.Courier) ? "Courier" : action.Courier.Trim();
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.RecordPayout, Name = courier, Amount = action.Amount };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get("model-payout.001", courier, Formatters.Money(action.Amount.Value)), ct);
                return true;

            case TurnAction.SetTracking when await ModelTrackingOrderAsync(seller, action, message, ct) is { } tracked:
                var trackingCourier = string.IsNullOrWhiteSpace(action.Courier) ? tracked.TrackingCourier ?? "Courier" : action.Courier.Trim();
                ctx.ModelEdit = new ModelEditData { Kind = TurnAction.SetTracking, OrderId = tracked.Id, Name = trackingCourier, Value = action.Value!.Trim() };
                SetState(session, ConversationState.AwaitingModelStatusConfirmation);
                await AskYesNoAsync(seller, MessageTemplates.Get("model-tracking.001", tracked.Id, tracked.Customer?.Name, trackingCourier, action.Value!.Trim()), ct);
                return true;

            case TurnAction.HowTo:
                var profile = Industry(seller);
                var topic = action.Topic is not null && action.Topic != "other" ? action.Topic : "other";
                // Each topic's text takes only the examples it shows, from this seller's kind of shop.
                var examples = topic switch
                {
                    TurnAction.AddProduct => new object[] { profile.MainLine, profile.MainName },
                    TurnAction.EditProduct => new object[] { profile.MainName },
                    TurnAction.AddStock => new object[] { profile.MainName, profile.SecondName },
                    TurnAction.CreateOrder => new object[] { profile.OrderExample },
                    "other" => new object[] { profile.MainLine, profile.OrderExample },
                    _ => Array.Empty<object>(),
                };
                await ReplyAsync(seller, MessageTemplates.Get("model-first.howto." + topic.Replace("_", ""), examples), ct);
                return true;

            case TurnAction.ContactSupport:
                await HandleSupportContactAsync(seller, ctx, new ParsedCommand { Kind = CommandKind.SupportContact }, ct);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// True when some word of the name is in the message, by sound (so "Sara" in Roman matches an Urdu-script transcript). A status change is offered for a
    /// customer's latest order only when the seller named that customer: the model once added a customer nobody mentioned to "تین نمبر آرڈر پہنچ گیا".
    /// </summary>
    internal static bool SaidName(string? name, string message)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var said = SoundMatch.Keys(message).ToHashSet(StringComparer.Ordinal);
        return SoundMatch.Keys(name).Any(said.Contains);
    }

    /// <summary>Every number the seller said, in digits or in words (amounts and small counts).</summary>
    internal static IReadOnlySet<long> SaidNumbers(string message) =>
        SpokenNumbers.DigitAmounts(message).Concat(SpokenNumbers.Amounts(message)).Concat(SpokenNumbers.SmallCounts(message).Select(c => (long)c)).ToHashSet();

    /// <summary>
    /// "tel ke 2 carton aur aaye" / "frock 5 aur aa gayi": stock added to one existing product, in pieces or in whole packs (packs x the product's pieces
    /// per pack). The count must be a number the seller said; packs of a product with no pack size are asked about, never guessed.
    /// </summary>
    private async Task HandleModelStockAsync(Seller seller, ConversationSession session, SessionContextData ctx, AiNewProduct said, IReadOnlySet<long> saidNumbers, bool confirmed, CancellationToken ct)
    {
        var wanted = said.Name.Trim();
        var products = await _db.Products.Where(p => p.SellerId == seller.Id && p.IsActive).ToListAsync(ct);
        var matches = products.Where(p => string.Equals(p.Name, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        // The catalog label the model was shown ("Kurti (Black, S)"), or the pack as the seller writes it ("Atta 10kg").
        if (matches.Count != 1 && (await FindProductMatchAsync(seller, wanted, ct)).Product is { } labelled) matches = [labelled];
        if (matches.Count == 0) matches = products.Where(p => p.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1)
        {
            await ReplyAsync(seller, matches.Count == 0
                ? MessageTemplates.Get("commands.026", wanted)
                : MessageTemplates.Get("stock.005", wanted, string.Join(", ", matches.Select(Formatters.ProductLabel))), ct);
            return;
        }

        var product = matches[0];
        var pack = ProductPack.Of(product);
        int pieces;
        if (said.StockPacks is { } packs && packs > 0 && saidNumbers.Contains(packs))
        {
            if (pack is null)
            {
                await ReplyAsync(seller, MessageTemplates.Get("pack.001", Formatters.ProductLabel(product)), ct);
                return;
            }
            pieces = packs * pack.Qty;
        }
        else if (said.Stock is { } count && count > 0 && saidNumbers.Contains(count)) pieces = count;
        else
        {
            await ReplyAsync(seller, MessageTemplates.Get("pack.002", Formatters.ProductLabel(product)), ct);
            return;
        }

        if (confirmed)
        {
            // The seller already said YES to this held action: no second question.
            product.StockQty = (product.StockQty ?? 0) + pieces;
            await ReplyAsync(seller, MessageTemplates.Get("pack.003", Formatters.ProductLabel(product), pieces, pack?.StockText(product.StockQty.Value) ?? product.StockQty.Value.ToString()), ct);
            return;
        }
        // Stock moves only after YES, with the old and new figure in the question.
        ctx.ModelEdit = new ModelEditData { Kind = TurnAction.SetStock, Name = Formatters.ProductLabel(product), ProductId = product.Id, Amount = pieces, Value = "add" };
        SetState(session, ConversationState.AwaitingModelStatusConfirmation);
        await AskYesNoAsync(seller, MessageTemplates.Get("model-stock.001", Formatters.ProductLabel(product), product.StockQty?.ToString() ?? "-", (product.StockQty ?? 0) + pieces), ct);
    }

    private static string ModelFieldLabel(string field) => field switch { "phone" => "phone", "address" => "address", "city" => "shehar", _ => "naam" };

    /// <summary>
    /// The money figures the model returned (unit prices, delivery charges, product prices and costs) that the message does not contain, in digits or in words.
    /// Quantities are not checked: a small count is often not written as an amount. Zero (free delivery) is not an amount to check.
    /// </summary>
    /// <param name="recordAmounts">Order figures the shop's records already hold (catalog prices, the usual delivery charge): never "unsaid" in an order.</param>
    /// <param name="derived">Per-piece figures the engine itself worked out from a pack (<see cref="ProductPack.FromModel"/>): not the model's, so not checked.</param>
    /// <summary>
    /// The unquoted amounts as text. An action the seller already confirmed with YES (<paramref name="confirmed"/>) is not re-checked against
    /// its old message: its figures came from the product the seller approved, so the check would only stop a confirmed save.
    /// </summary>
    internal static IEnumerable<string> UnquotedFigureTexts(bool confirmed, TurnAction action, string message, IReadOnlySet<long>? recordAmounts = null, IReadOnlyList<decimal>? derived = null)
        => confirmed ? Array.Empty<string>() : UnquotedAmounts(action, message, recordAmounts, derived).Select(a => a.ToString());

    internal static IReadOnlyList<long> UnquotedAmounts(TurnAction action, string message, IReadOnlySet<long>? recordAmounts = null, IReadOnlyList<decimal>? derived = null)
    {
        // A bare YES / NO / Cancel (or its button label) carries no figures of its own. Any price the model attaches to it came from the
        // product or picture already shown for YES, not from the words, so it is not "unsaid" and must not stop the save with a clarification.
        if (CommandParser.IsAffirmative(message) || CommandParser.IsNegative(message)
            || Array.IndexOf(ConfirmButtonLabels, message.Trim()) >= 0)
            return Array.Empty<long>();
        var said = SpokenNumbers.Amounts(message);
        var figures = new List<decimal>();
        foreach (var order in action.Orders)
        {
            if (order.DeliveryCharge is { } delivery && recordAmounts?.Contains((long)Math.Round(delivery, MidpointRounding.AwayFromZero)) != true) figures.Add(delivery);
            // Money received is never taken from the shop's records: it must be in the seller's words.
            if (order.AdvancePaid is { } advance) figures.Add(advance);
            foreach (var item in order.Items)
                if (item.StatedUnitPrice is { } unitPrice && recordAmounts?.Contains((long)Math.Round(unitPrice, MidpointRounding.AwayFromZero)) != true) figures.Add(unitPrice);
        }
        foreach (var product in action.Products)
        {
            if (product.Price is { } price && derived?.Contains(price) != true) figures.Add(price);
            if (product.Cost is { } cost && derived?.Contains(cost) != true) figures.Add(cost);
        }
        return figures
            .Where(f => f > 0)
            .Select(f => (long)Math.Round(f, MidpointRounding.AwayFromZero))
            .Where(v => !said.Contains(v))
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// "khareed abhi yaad nahi": the seller has no cost to give, yet the model sometimes fills one in, and that unsaid figure would stop the whole
    /// product. With one product its cost is dropped; with several, only a cost the seller did not say.
    /// </summary>
    internal static void DropUnknownCost(TurnAction action, string message)
    {
        if (action.Action != TurnAction.AddProduct || !ActionRisk.SaysCostUnknown(message)) return;
        var said = SpokenNumbers.Amounts(message);
        for (var i = 0; i < action.Products.Count; i++)
            if (action.Products[i].Cost is { } cost && (action.Products.Count == 1 || !said.Contains((long)Math.Round(cost, MidpointRounding.AwayFromZero))))
                action.Products[i] = action.Products[i].WithCost(null);
    }

    /// <summary>
    /// "2500 likhein, nahi sorry 2800": when the model returned the amount the seller took back and exactly one other amount is left, that one is meant.
    /// </summary>
    internal static void RepairTakenBackAmount(TurnAction action, string message)
    {
        var takenBack = SpokenNumbers.RetractedAmounts(message);
        if (takenBack.Count == 0) return;
        var left = SpokenNumbers.Amounts(message).Except(takenBack).Except(SpokenNumbers.NegatedAmounts(message)).ToList();
        if (left.Count != 1) return;
        decimal? Meant(decimal? read) => read is { } figure && takenBack.Contains((long)Math.Round(figure, MidpointRounding.AwayFromZero)) ? left[0] : read;
        action.Amount = Meant(action.Amount);
        foreach (var edit in action.OrderEdits) edit.Price = Meant(edit.Price);
        foreach (var item in action.Orders.SelectMany(o => o.Items)) item.StatedUnitPrice = Meant(item.StatedUnitPrice);
    }

    // "naye orders ki delivery 300 kar do" beside a new order is the shop's own charge, not that order's.
    private static readonly System.Text.RegularExpressions.Regex EveryOrderWords = new(@"\b(?:orders|har\s+order|sab|sabhi|hamesha|default|always|every|all)\b|آرڈرز|ہر\s+آرڈر|سب|ہمیشہ", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// "ek suit 3500, delivery mila ke": the model sometimes puts the one amount said in both the price and the delivery charge, which doubles the total.
    /// An amount said once is the price only.
    /// </summary>
    internal static void DropPriceReadAsDelivery(TurnAction action, string message)
    {
        foreach (var order in action.Orders)
            if (order.DeliveryCharge is > 0 and var charge && order.Items.Any(i => i.StatedUnitPrice == charge || i.StatedUnitPrice * i.Quantity == charge)
                && SpokenNumbers.TimesSaid(message, (long)charge) == 1)
                order.DeliveryCharge = null;

        // The same words can also come back as a separate set_delivery beside the new order. That order is not saved yet, so there is no charge to change:
        // a charge the seller really said goes on the order, anything else ("delivery mila ke") is dropped, so the order itself still runs.
        if (action.Action != TurnAction.CreateOrder || action.Orders.Count != 1) return;
        var draft = action.Orders[0];
        foreach (var extra in action.Also.Where(a => a.Action == TurnAction.SetDelivery && a.OrderId is null && !EveryOrderWords.IsMatch(message)
                     && (string.IsNullOrWhiteSpace(a.CustomerName) || SaidName(a.CustomerName, draft.CustomerName ?? ""))).ToList())
        {
            action.Also.Remove(extra);
            var isPrice = draft.Items.Any(i => i.StatedUnitPrice == extra.Amount || i.StatedUnitPrice * i.Quantity == extra.Amount) && SpokenNumbers.TimesSaid(message, (long)(extra.Amount ?? 0)) == 1;
            if (extra.Amount is > 0 && !isPrice && SaidDelivery(extra, message)) draft.DeliveryCharge ??= extra.Amount;
        }
    }

    /// <summary>
    /// The model often misreads a price said in Urdu number words ("bais sau" = 2200 came back as 250). When the one price it returned for a new product is not
    /// among the amounts the seller said, and exactly one said amount is left over (not the cost, the stock, or one the seller took back), that amount is the price.
    /// Anything less clear is left alone, so the figure check below still asks. The seller sees the draft and says YES before anything is saved.
    /// </summary>
    internal static void RepairSpokenPrices(TurnAction action, string message)
    {
        if (action.Action != TurnAction.AddProduct || action.Products.Count != 1) return;
        var product = action.Products[0];
        var said = SpokenNumbers.Amounts(message);
        if (product.Price is not { } price || price <= 0 || said.Contains((long)Math.Round(price, MidpointRounding.AwayFromZero))) return;
        var left = new HashSet<long>(said);
        left.ExceptWith(SpokenNumbers.RetractedAmounts(message));
        var refused = SpokenNumbers.NegatedAmounts(message);
        // Several refused amounts and no cost: whatever is left may well be the cost, so it is not taken as the price.
        if (product.Cost is null && refused.Count > 1) return;
        left.ExceptWith(refused);
        if (product.Stock is { } stock) left.Remove(stock);
        if (product.Cost is { } cost)
        {
            if (!said.Contains((long)Math.Round(cost, MidpointRounding.AwayFromZero))) return; // the cost is unreliable too: do not guess
            left.Remove((long)Math.Round(cost, MidpointRounding.AwayFromZero));
        }
        else if (left.Count == 2 && CostAndPriceByCueWords(message, left) is { } split)
        {
            // Two amounts left and no cost: the words after each one say which is the cost and which the selling price.
            action.Products[0] = product.WithPrice(split.Price).WithCost(split.Cost);
            return;
        }
        if (left.Count != 1) return;
        action.Products[0] = product.WithPrice(left.First());
    }

    private static readonly HashSet<string> SellCues = new(StringComparer.Ordinal) { "bechna", "bechni", "bechta", "bechti", "bech", "nikalta", "nikalti", "bikta", "bikti", "sale", "price", "qeemat", "rate" };
    private static readonly HashSet<string> CostCues = new(StringComparer.Ordinal) { "para", "parta", "parti", "padta", "aata", "aati", "milta", "milti", "lagat", "khareed", "kharid", "cost", "buy" };

    /// <summary>The cost and the price when exactly one of the two amounts is followed by a buying word and the other by a selling word; otherwise null.</summary>
    private static (long Cost, long Price)? CostAndPriceByCueWords(string message, IReadOnlySet<long> two)
    {
        long? cost = null, price = null;
        foreach (var (value, after) in SpokenNumbers.AmountsWithFollowingWords(message))
        {
            if (!two.Contains(value)) continue;
            var isCost = after.Any(CostCues.Contains);
            var isSell = after.Any(SellCues.Contains);
            if (isCost == isSell) return null;
            if (isCost) { if (cost is not null) return null; cost = value; }
            else { if (price is not null) return null; price = value; }
        }
        return cost is { } c && price is { } p ? (c, p) : null;
    }

    /// <summary>
    /// A phone the seller dictated digit by digit is taken from their words: the model often garbles a long spoken number, and the number
    /// the seller said is the truth. Only replaces a phone the model returned; adds none, and does nothing when the words hold no single phone.
    /// </summary>
    internal static void RepairDictatedPhones(TurnAction action, string message)
    {
        if (SpokenNumbers.DictatedPhone(message) is not { } spoken) return;
        foreach (var order in action.Orders)
            if (order.Phone is not null) order.Phone = spoken;
        if (action.Customer?.Phone is not null) action.Customer.Phone = spoken;
        if (action.Field == "phone" && action.Value is not null) action.Value = spoken;
    }

    /// <summary>
    /// The phone numbers and customer names the model returned that the message does not contain. A phone is matched on its last 10 digits;
    /// a name is matched by sound (so an Urdu-script transcript still matches a Roman name). Empty when none are missing.
    /// </summary>
    /// <param name="recordPhones">Last 10 digits of saved customers' phones.</param>
    /// <param name="recordNames">Saved customers' names: the model returns the saved name for a customer the seller named in short.</param>
    internal static IReadOnlyList<string> UnquotedDetails(TurnAction action, string message, IReadOnlySet<string>? recordPhones = null, IReadOnlySet<string>? recordNames = null)
    {
        var missing = new List<string>();
        var messageDigits = SpokenNumbers.SpokenDigits(message);
        var messageSounds = SoundMatch.Keys(message).ToHashSet(StringComparer.Ordinal);

        foreach (var order in action.Orders)
        {
            if (order.Phone is { } phone && new string(phone.Where(char.IsDigit).ToArray()) is { Length: >= 7 } digits)
            {
                var last10 = digits.Length > 10 ? digits[^10..] : digits;
                if (!messageDigits.Contains(last10, StringComparison.Ordinal) && recordPhones?.Contains(last10) != true) missing.Add(phone);
            }
            if (order.CustomerName is { } name && recordNames?.Contains(name.Trim()) != true
                && SoundMatch.Keys(name) is { Count: > 0 } keys && keys.Any(k => !messageSounds.Contains(k)))
                missing.Add(name);
        }
        var phones = new List<string?> { action.Customer?.Phone, action.Field == "phone" ? action.Value : null };
        foreach (var phone in phones)
            if (phone is not null && new string(phone.Where(char.IsDigit).ToArray()) is { Length: >= 7 } digits)
            {
                var last10 = digits.Length > 10 ? digits[^10..] : digits;
                if (!messageDigits.Contains(last10, StringComparison.Ordinal)) missing.Add(phone);
            }
        if (action.Customer?.Name is { } newName && SoundMatch.Keys(newName) is { Count: > 0 } newKeys && newKeys.Any(k => !messageSounds.Contains(k)))
            missing.Add(newName);
        return missing.Distinct().ToList();
    }

    /// <summary>
    /// Stage 7: a status change the model picked waits for YES, bound to a ConfirmationRecord. The gateway checks the seller owns the order;
    /// the question is refused (with the order not found reply) when it does not.
    /// </summary>
    private async Task AskStatusConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, int orderId, string status,
        string question, CancellationToken ct)
    {
        var decision = await new SafetyGateway(_db).AuthorizeAsync(seller, seller.WhatsAppPhoneNumber, TurnAction.UpdateStatus, orderId, status,
            _clock.GetUtcNow().UtcDateTime, ct);
        if (decision.Decision != SafetyDecision.RequireConfirmation)
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands.028", orderId), ct);
            return;
        }
        ctx.ConfirmationId = decision.ConfirmationId;
        SetState(session, ConversationState.AwaitingModelStatusConfirmation);
        await AskYesNoAsync(seller, question + (status == "returned" ? await WholeOrderReturnNoteAsync(seller, orderId, ct) : ""), ct);
    }

    /// <summary>"1 suit wapas kar diya" of a 2-piece order: a returned order is the whole order, so the question says so and names the way for some pieces.</summary>
    private async Task<string> WholeOrderReturnNoteAsync(Seller seller, int orderId, CancellationToken ct)
    {
        var order = await _db.Orders.AsNoTracking().Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == orderId && o.SellerId == seller.Id, ct);
        var pieces = order?.Items.Sum(i => i.Quantity) ?? 0;
        if (order is null || pieces < 2) return "";
        // Money came in: the counter return takes the refund off the sale and the cash. Nothing paid yet: the order itself gets smaller.
        return order.PaymentStatus == PaymentStatus.Paid
            ? MessageTemplates.Get("model-status.whole.paid", pieces, order.Items.OrderBy(i => i.Id).First().ProductNameSnapshot)
            : MessageTemplates.Get("model-status.whole.unpaid", pieces, orderId);
    }

    /// <summary>The seller's answer to a status change the model picked: only YES runs it; anything else leaves the order as it was.</summary>
    private async Task HandleModelStatusConfirmationAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        SetState(session, ConversationState.Idle);
        // A gateway confirmation is only the open question when no older payload is waiting on the same state.
        if (ctx.ConfirmationId is { } confirmationId && ctx.ModelEdit is null && ctx.ModelStatusOrderId is null)
        {
            ctx.ConfirmationId = null;
            await HandleGatewayStatusAsync(seller, session, ctx, confirmationId, message, ct);
            return;
        }
        var orderId = ctx.ModelStatusOrderId;
        var status = ctx.ModelStatusValue;
        ctx.ModelStatusOrderId = null;
        ctx.ModelStatusValue = null;
        var edit = ctx.ModelEdit;
        ctx.ModelEdit = null;
        if (edit is { Kind: PictureDuplicateKind })
        {
            await HandlePictureDuplicateAsync(seller, session, ctx, edit, message, ct);
            return;
        }
        if (edit is not null && CommandParser.IsAffirmative(message))
        {
            if (edit.Kind == HeldNegatedKind && edit.Held is { } held)
            {
                if (!await RunTurnActionAsync(seller, session, ctx, held.Action, await LoadCatalogAsync(seller, ct), held.Message, ct, false, confirmed: true))
                    await ReplyNotRunAsync(seller, held.Action, ct);
            }
            else if (edit.Kind is TurnAction.EditProduct or TurnAction.DeleteProduct)
            {
                // Applied to the product the question named, checked again now: it must still be this seller's live product.
                var target = edit.ProductId is { } productId
                    ? await _db.Products.FirstOrDefaultAsync(p => p.Id == productId && p.SellerId == seller.Id && p.IsActive, ct) : null;
                if (target is null) await ReplyAsync(seller, MessageTemplates.Get(edit.Kind == TurnAction.EditProduct ? "commands.026" : "commands.022", edit.Name), ct);
                else if (edit.Kind == TurnAction.DeleteProduct) await RemoveProductAsync(seller, target, ct);
                else if (edit.Amount is { } newPrice) await ChangeProductPriceAsync(seller, target, newPrice, ct);
            }
            else if (edit.Kind == TurnAction.RecordExpense && edit.Amount is { } spent)
                await HandleExpenseAsync(seller, new ParsedCommand { Kind = CommandKind.Expense, Text = edit.Name, Amount = spent }, ct);
            else if (edit.Kind == TurnAction.MonthlyExpense && edit.Amount is { } monthly)
                await HandleRecurringExpenseAsync(seller, ctx, new ParsedCommand { Kind = CommandKind.RecurringExpense, Text = edit.Name.ToLowerInvariant(), Amount = monthly }, ct);
            else if (edit.Kind == TurnAction.RecordLoss && edit.Amount is { } written)
            {
                if (await _db.Products.AnyAsync(p => p.Id == edit.ProductId && p.SellerId == seller.Id && p.IsActive, ct))
                    await HandleLossAsync(seller, new ParsedCommand { Kind = CommandKind.Loss, Text = edit.Name, Amount = written, Text2 = edit.Value }, ct);
                else await ReplyAsync(seller, MessageTemplates.Get("commands.022", edit.Name), ct);
            }
            else if (edit.Kind == TurnAction.SetStock && edit.Amount is { } figure)
            {
                if (await _db.Products.AnyAsync(p => p.Id == edit.ProductId && p.SellerId == seller.Id && p.IsActive, ct))
                    await HandleStockAsync(seller, new ParsedCommand { Kind = CommandKind.Stock, Text = edit.Name, Text2 = edit.Value, Amount = figure }, ct);
                else await ReplyAsync(seller, MessageTemplates.Get("commands.022", edit.Name), ct);
            }
            else if (edit.Kind == TurnAction.SetDelivery && edit.Amount is { } fee)
            {
                if (edit.OrderId is { } chargedId)
                {
                    // A real order id, never a position in the last list.
                    ctx.LastListOrderIds = null;
                    await HandleOrderDeliveryChargeAsync(seller, ctx, chargedId, fee, ct);
                }
                else await HandleDeliveryChargeAsync(seller, fee, ct);
            }
            else if (edit.Kind == TurnAction.RecordPayout && edit.Amount is { } payout)
                await HandlePayoutAsync(seller, new ParsedCommand { Kind = CommandKind.Payout, Text = "record", Amount = payout, Text2 = edit.Name }, ct);
            else if (edit.Kind == TurnAction.SetTracking && edit.OrderId is { } trackedId
                     && await _db.Orders.FirstOrDefaultAsync(o => o.Id == trackedId && o.SellerId == seller.Id, ct) is { } trackedOrder)
            {
                trackedOrder.TrackingCourier = edit.Name;
                trackedOrder.TrackingNumber = edit.Value;
                await ReplyAsync(seller, MessageTemplates.Get("commands2.020", trackedOrder.TrackingCourier, trackedOrder.TrackingNumber), ct);
            }
            else if (edit.Kind == TurnAction.RecordPayment && edit.OrderId is null && edit.CustomerId is { } settleCustomerId)
                await SettleCustomerDebtAsync(seller, settleCustomerId, edit, ct);
            else if (edit.Kind == TurnAction.RecordPayment && edit.OrderId is { } paidOrderId)
            {
                // The model's order number is a real order id, never a position in the last list the seller saw.
                ctx.LastListOrderIds = null;
                // Checked again right before the money changes: the order must still belong to this seller.
                if (await new ReferenceResolver(_db).ResolveOrderAsync(seller.Id, paidOrderId, ct) is not { Status: ReferenceStatus.Resolved })
                {
                    await ReplyAsync(seller, MessageTemplates.Get("commands.028", paidOrderId), ct);
                    return;
                }
                if (edit.Amount is { } received) await HandleOrderPaymentAsync(seller, ctx, paidOrderId, received, ct);
                else await HandleMarkStatusAsync(seller, session, ctx, new ParsedCommand { Kind = CommandKind.MarkStatus, Number = paidOrderId, Text = "paid" }, ct);
            }
            else if (edit.Kind == TurnAction.RestoreProduct)
            {
                // The one removed product shown in the question.
                if (edit.ProductId is { } backId && await _db.Products.FirstOrDefaultAsync(p => p.Id == backId && p.SellerId == seller.Id, ct) is { } back)
                {
                    back.IsActive = true;
                    await ReplyAsync(seller, MessageTemplates.Get("model-restore.002", Formatters.ProductLabel(back)), ct);
                }
            }
            else if (edit.Kind == TurnAction.Undo)
                await RunModelUndoAsync(seller, edit, ct);
            else if (edit.Kind == TurnAction.EditOrder)
                await ApplyModelOrderEditAsync(seller, session, ctx, edit, ct);
            else if (edit.Kind == PictureProductKind)
                await SaveScreenshotProductsAsync(seller, ctx, edit.Lines, edit.Field, ct);
            else if (edit.Kind == TurnAction.ExchangeSize)
                await HandleSizeExchangeAsync(seller, ctx, new ParsedCommand { Kind = CommandKind.SizeExchange, Number = edit.OrderId, Text = edit.ItemNo?.ToString(), Text2 = edit.Value }, ct);
            else if (edit.Kind == TurnAction.EditCustomer)
            {
                // Applied to the customer the question named, reloaded by id now: it must still be this seller's live customer. Never looked up by name.
                var target = edit.CustomerId is { } customerId
                    ? await _db.Customers.FirstOrDefaultAsync(c => c.Id == customerId && c.SellerId == seller.Id && c.DeletedAt == null, ct) : null;
                if (target is null || edit.Field is null) await ReplyAsync(seller, MessageTemplates.Get("customers.003", edit.Name), ct);
                else await ApplyCustomerUpdateAsync(seller, ctx, target, edit.Field, edit.Value, ct);
            }
            return;
        }
        if (edit is { Kind: PictureProductKind })
        {
            // Not a YES: nothing from the screenshot is saved. A corrected line sent next is read as typed.
            await ReplyAsync(seller, MessageTemplates.Get("picture-product.003"), ct);
            return;
        }
        if (edit is not null || orderId is null || status is null || !CommandParser.IsAffirmative(message))
        {
            await ReplyAsync(seller, MessageTemplates.Get("commands2.005"), ct);
            return;
        }
        // The confirmed order is a real order id: without this, a list shown earlier would turn "12" into the 12th row's order.
        ctx.LastListOrderIds = null;
        await HandleMarkStatusAsync(seller, session, ctx,
            new ParsedCommand { Kind = CommandKind.MarkStatus, Number = orderId, Text = status }, ct);
    }

    /// <summary>Stage 7: a YES runs the status change only if the gateway still allows it for the order it was asked about.</summary>
    private async Task HandleGatewayStatusAsync(Seller seller, ConversationSession session, SessionContextData ctx, string confirmationId, string message,
        CancellationToken ct)
    {
        var gateway = new SafetyGateway(_db);
        if (!CommandParser.IsAffirmative(message))
        {
            await gateway.RejectAsync(confirmationId, ct);
            await ReplyAsync(seller, MessageTemplates.Get("commands2.005"), ct);
            return;
        }
        var result = await gateway.ReauthorizeAsync(seller, seller.WhatsAppPhoneNumber, confirmationId, _clock.GetUtcNow().UtcDateTime, ct);
        if (result.Decision != SafetyDecision.Allow || result.OrderId is not { } orderId || result.Value is not { } status)
        {
            await ReplyGatewayRefusalAsync(seller, result.Decision, ct);
            return;
        }
        ctx.LastListOrderIds = null;
        await HandleMarkStatusAsync(seller, session, ctx, new ParsedCommand { Kind = CommandKind.MarkStatus, Number = orderId, Text = status }, ct);
    }

    /// <summary>The model's period name mapped to the phrase the report code reads; null = today.</summary>
    /// <summary>The interpreter's period as a <see cref="ReportPeriods"/> key: an unknown key would silently show today.</summary>
    internal static string? ModelFirstPeriod(string? period) => period switch
    {
        "yesterday" => "yesterday",
        "last_month" => "lastmonth",
        "this_week" => "thisweek",
        "last_week" => "lastweek",
        "this_month" => "thismonth",
        "last_7_days" => "7d",
        "last_30_days" => "30d",
        _ => null,
    };
}
