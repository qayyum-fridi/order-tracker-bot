using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// The message router: one WhatsApp message in, zero or more WhatsApp replies out.
/// Deterministic commands (<see cref="CommandParser"/>) are answered directly from the
/// database. Anything else is handed to the AI assistant to extract an order or ask a
/// clarifying question. A non-Idle <see cref="ConversationState"/> means the seller is
/// mid-flow (onboarding, confirming an order, ...) and takes priority over both.
/// </summary>
public partial class ConversationEngine
{
    private readonly IAppDbContext _db;
    private readonly IAiOrderAssistant _ai;
    private readonly Semantics.SemanticIndex _semantics;
    private readonly ITurnInterpreter? _turnInterpreter;
    private readonly ISellerDataCache? _sellerCache;
    private readonly ISpeechSynthesizer? _speech;
    /// <summary>The last text reply of this turn: a voice note's answer is spoken from it (see <see cref="SpeakReplyAsync"/>).</summary>
    private string? _lastReply;
    private readonly IWhatsAppSender _sender;
    private readonly TranslatingSender _translator;
    private readonly IFounderAlertNotifier _founderAlerts;
    private readonly BillingOptions _billing;
    private readonly IWhatsAppMediaClient? _media;
    private readonly IImagePreprocessor? _images;
    private readonly IInstagramClient _instagram;
    private readonly ICatalogSheetImporter? _catalogSheets;
    private readonly IReceiptPdfGenerator? _receiptPdf;
    private readonly IExportFileWriter? _exportWriter;
    private readonly IImportFileReader? _importReader;
    private readonly FeatureOptions _features;
    private readonly IIssueReporter? _issues;
    private readonly Microsoft.Extensions.Logging.ILogger<ConversationEngine>? _logger;
    private static readonly TimeSpan PendingPriceWindow = TimeSpan.FromMinutes(10);
    private static readonly System.Text.RegularExpressions.Regex BareAmount = new(@"^(?:rs\.?\s*|pkr\s*)?(?<n>\d[\d,]*(?:\.\d+)?)(?:\s*(?:rs|rupay|rupees|روپے))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private DateTime? _sentAtUtc;
    private List<string>? _nextActions;

    /// <summary>The time to stamp on a record made by this turn: the real send time of a delayed message (within 3 days, never in the future), else now.</summary>
    private DateTime RecordTimeUtc()
    {
        var now = DateTime.UtcNow;
        return _sentAtUtc is { } sent && sent <= now && now - sent <= TimeSpan.FromDays(3) ? sent : now;
    }
    private readonly INewSellerNotifier? _newSellers;
    private readonly MediaRateLimiter? _mediaLimiter;
    private readonly TimeProvider _clock;
    private readonly IAudioTranscriber? _transcriber;
    private readonly IMerchantEmailSender? _email;
    private readonly MessageLoggingSender _turn;
    private Seller? _turnSeller;
    /// <summary>Set when this turn put an open order draft on hold to answer a side question (see route "other" in ConversationEngine.OrderFlow.cs).</summary>
    private bool _draftPutOnHold;
    private SessionContextData? _turnCtx;

    public ConversationEngine(IAppDbContext db, IAiOrderAssistant ai, IWhatsAppSender sender, IFounderAlertNotifier founderAlerts,
        BillingOptions? billing = null, IWhatsAppMediaClient? media = null, IInstagramClient? instagram = null, ICatalogSheetImporter? catalogSheets = null,
        IReceiptPdfGenerator? receiptPdf = null, IExportFileWriter? exportWriter = null, FeatureOptions? features = null,
        IIssueReporter? issues = null, IAudioTranscriber? transcriber = null, IImportFileReader? importReader = null,
        INewSellerNotifier? newSellers = null, MediaRateLimiter? mediaLimiter = null, TimeProvider? clock = null,
        IMerchantEmailSender? emailSender = null, Microsoft.Extensions.Logging.ILogger<ConversationEngine>? logger = null, BuildInfo? build = null,
        DashboardOptions? dashboard = null, SupportOptions? support = null, ITurnInterpreter? turn = null, ISpeechSynthesizer? speech = null,
        Semantics.SemanticIndex? semantics = null, ISellerDataCache? sellerCache = null, IImagePreprocessor? images = null,
        ImageQuotaOptions? imageQuota = null, AiQuotaOptions? aiQuota = null)
    {
        _imageQuota = imageQuota;
        _aiQuota = aiQuota;
        _turnInterpreter = turn;
        _sellerCache = sellerCache;
        _speech = speech;
        _support = support ?? new SupportOptions();
        _build = build ?? new BuildInfo();
        _dashboard = dashboard ?? new DashboardOptions();
        _logger = logger;
        _email = emailSender;
        _clock = clock ?? TimeProvider.System;
        _newSellers = newSellers;
        _mediaLimiter = mediaLimiter;
        _db = db;
        _ai = ai;
        _semantics = semantics ?? new Semantics.SemanticIndex(ai);
        _turn = new MessageLoggingSender(sender, db);
        _sender = _translator = new TranslatingSender(_turn, ai);
        _turn.Restore = _translator.RestoreButtonLabel;
        _founderAlerts = founderAlerts;
        _billing = billing ?? new BillingOptions();
        _media = media;
        _images = images;
        _instagram = instagram ?? new NullInstagramClient();
        _catalogSheets = catalogSheets;
        _receiptPdf = receiptPdf;
        _exportWriter = exportWriter;
        _issues = issues;
        _transcriber = transcriber;
        _importReader = importReader;
        // Unconfigured (e.g. unit tests) means off; the app registers FeatureOptions with its real defaults.
        _features = features ?? new FeatureOptions { ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = false, SetupNudges = false, IndustryQuestion = false };
    }

    private static readonly ConversationState[] OnboardingStates =
    {
        ConversationState.OnboardingBusinessName, ConversationState.OnboardingLanguage, ConversationState.OnboardingOptionalDetails,
        ConversationState.OnboardingCatalogSize, ConversationState.OnboardingAddProduct, ConversationState.OnboardingStartChoice,
        ConversationState.OnboardingIndustry
    };

    /// <summary>
    /// <paramref name="sentAtUtc"/> is when the message was really sent. A seller whose phone was offline sends entries that arrive much later;
    /// records created from them (orders, expenses) keep the send time, not the arrival time.
    /// </summary>
    /// <summary>Stage 9: what this message did. The engine is created per message (per worker scope), so this is that message's trace.</summary>
    public ConversationTrace Trace { get; } = new();

    public async Task HandleIncomingMessageAsync(string fromPhoneNumber, string rawMessage, CancellationToken ct = default, DateTime? sentAtUtc = null, string? replyToId = null)
    {
        _sentAtUtc = sentAtUtc;
        _nextActions = null;
        _turn.Reset();
        _turnSeller = null;
        _turnCtx = null;
        _stockWarnings.Clear();
        _turnMissed = false;
        _turnTracked = false;
        _turnVotes = new List<LearnedKeywordVote>();
        _turnRouteIntent = null;
        _turnGuess = null;
        _agentRun = null;
        ResetAiTextUnit();
        // The seller's kind of shop for every reply this message produces (templates, LLM prompts, the transcriber).
        var scopedSeller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        using var industry = SellerIndustry.Use(scopedSeller.BusinessType);
        // A disabled or cancelled seller gets the block reply only: no held question, queued action or follow-up runs.
        if (scopedSeller.Status != SellerStatus.Active)
        {
            await HandleIncomingCoreAsync(fromPhoneNumber, rawMessage, ct);
            return;
        }
        // A reply quoting a photo the bot kept: that photo is read again, with this text as its note. Any other reply is routed as usual.
        if (replyToId is not null && await TryRereadQuotedPhotoAsync(scopedSeller, fromPhoneNumber, replyToId, rawMessage, ct))
            return;
        var isTapText = _tapText is not null && _tapText == rawMessage;
        rawMessage = UndecorateTap(scopedSeller, rawMessage);
        if (isTapText) _tapText = rawMessage;
        var pictureWait = await BeginPictureWaitAsync(scopedSeller, rawMessage, ct);
        await ReportCutOffQueuedTurnAsync(fromPhoneNumber, ct);
        await LearnFromMissTapAsync(fromPhoneNumber, rawMessage, ct);
        _confirmedCommand = false;
        // An answer to "did you mean ...?": Yes continues with the corrected message, No has already sent the usual options.
        var (answered, corrected) = await TakeWordFixAnswerAsync(fromPhoneNumber, rawMessage, ct);
        if (corrected is not null) rawMessage = corrected;
        else if (answered) return;
        if (await TryHandleVoiceConfirmationAsync(fromPhoneNumber, rawMessage, ct))
        {
            // A request parked while that question was open runs now (ConversationEngine.Parking.cs). The YES answered the question, not the parked request.
            await DrainModelQueueAsync(fromPhoneNumber, ct);
            return;
        }
        var answeredDraft = IsOrderDraftState((await LoadOrCreateSellerAsync(fromPhoneNumber, ct)).Session!.State);
        _draftPutOnHold = false;
        await HandleIncomingCoreAsync(fromPhoneNumber, rawMessage, ct);
        await EndPictureWaitAsync(fromPhoneNumber, pictureWait, rawMessage, ct);
        if (_draftPutOnHold) await HoldParkedVoiceStepsAsync(fromPhoneNumber, ct);
        // The rest of a multi-request message runs once any question it opened has been answered.
        await DrainModelQueueAsync(fromPhoneNumber, ct);
        if (_agentRun is not null)
        {
            await RunAgentPlanAsync(fromPhoneNumber, ct);
            return;
        }
        await ResumeVoiceContinueAsync(fromPhoneNumber, answeredDraft, ct);
        await FlushStockWarningsAsync(fromPhoneNumber, ct, _turnSeller is null ? null : Industry(_turnSeller));
        await RunAutoStepAsync(fromPhoneNumber, ct);
        if (await TrackMissesAsync(fromPhoneNumber, ct)) return;
        await TrySendShortcutBarAsync(fromPhoneNumber, ct);
    }

    /// <summary>Set when this turn ended in a "not understood" reply (see <see cref="LogNotUnderstood"/>).</summary>
    private bool _turnMissed;
    private bool _turnTracked;

    /// <summary>
    /// Counts messages in a row the bot did not understand. On the second, a short guide with three taps follows the normal reply, so a tired seller is never
    /// left retyping the same thing: new order, today's account, or the menu. Returns true when the guide was sent.
    /// </summary>
    private async Task<bool> TrackMissesAsync(string fromPhoneNumber, CancellationToken ct)
    {
        // A voice note that ran its steps as typed messages was already counted by the last of them.
        if (_turnTracked) return false;
        _turnTracked = true;
        var seller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        if (seller.Session is not { } session) return false;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        var before = ctx.ConsecutiveMisses;
        ctx.ConsecutiveMisses = _turnMissed ? before + 1 : 0;
        var guide = _turnMissed && seller.OnboardingComplete && ctx.ConsecutiveMisses >= 2;
        if (guide) ctx.ConsecutiveMisses = 0;
        if (ctx.ConsecutiveMisses != before) await PersistAsync(session, ctx, ct);
        if (!guide) return false;

        await SendChoicesAsync(fromPhoneNumber, MessageTemplates.Get("voice-confirm.028", Industry(seller).MainLine),
            GuideChoices.Select(c => new ChoiceOption(c.Label, c.Value)).ToList(), ct);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    // The daily jobs in the seller's own words. Each value is a command the parser already knows (a test checks it), and the bare ones
    // (expenses, wages, stock) answer with how to write an entry, so a tap also teaches the sentence.
    internal static readonly (string Label, string Value)[] GuideChoices =
    {
        ("Naya order", "Naya order"), ("Aaj ka hisaab", "Aaj ka hisaab"), ("Kharcha likhna", "expenses"),
        ("Tankhwah dena", "wages"), ("Paisa lena hai", "unpaid orders"), ("Deliver ho gaye?", "shipped orders"), ("Stock dekhna", "stock"), ("Menu", "menu"),
    };

    /// <summary>One log line for a message the bot did not understand: <c>grep NotUnderstood</c> in the server log lists the real phrasings to teach it.</summary>
    private void LogNotUnderstood(string path, ConversationState state, string? text)
    {
        // A rule the AI overruled is not a miss for the seller: the message still goes on to be answered.
        if (!path.StartsWith("rule-overruled", StringComparison.Ordinal)) _turnMissed = true;
        if (!_features.TurnLog || string.IsNullOrWhiteSpace(text)) return;
        _logger?.LogInformation("NotUnderstood path={Path} state={State} length={Length}", path, state, text.Length);
    }

    private static readonly TimeSpan DraftExpiry = TimeSpan.FromHours(2);

    private async Task HandleIncomingCoreAsync(string fromPhoneNumber, string rawMessage, CancellationToken ct)
    {
        // A typed backslash-n (copied from code or a template) is meant as a line break.
        var message = InputTextNormalizer.Normalize(rawMessage);
        if (message.Length == 0) return;

        var typedCommand = CommandParser.TryParse(message);
        if (typedCommand is not null) Trace.SelectAction(typedCommand.Kind.ToString());
        var inputPipeline = ConversationPipeline.Analyze(message, command: typedCommand);
        _logger?.LogInformation("ConversationPipeline input={InputKind} stage={Stage} entities={Entities} candidates={Candidates}",
            "text", inputPipeline.Stage, inputPipeline.Entities.Count, inputPipeline.Candidates.Count);

        // Read before this message is logged: the gap since the seller's previous message decides the welcome-back below.
        var previousInboundAt = await LastInboundAtAsync(fromPhoneNumber, ct);
        // The log keeps the seller's own text (audit); only invisible characters are dropped, as before normalization was added.
        _db.MessageLogs.Add(new MessageLog { Phone = fromPhoneNumber, Direction = "inbound", RawText = TextHygiene.StripInvisible(rawMessage ?? string.Empty).Trim() });
        var seller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        if (await TryBlockInactiveSellerAsync(seller, ct)) return;
        await SendWelcomeBackIfDueAsync(seller, previousInboundAt, ct);
        await SendPendingNoticesAsync(seller, ct);
        // Every text counts against the seller's hourly text cap and USD budget, before any AI call can be made for it.
        if (!TryTakeUsage(seller, fromPhoneNumber, MediaKind.Text, out var textDecision, out var textWait))
        {
            await ReplyAsync(seller, UsageLimitText(seller, MediaKind.Text, textDecision, textWait), ct);
            await _db.SaveChangesAsync(ct);
            return;
        }
        message = _translator.RestoreButtonLabel(message);
        _tappedMessage = _tapText is not null && _tapText == rawMessage ? message.Trim() : null;

        var session = seller.Session!;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        // The guided ❌ Cancel tap leaves an open question exactly as the typed word "cancel" does (it must not reach the "no" / tap readers first).
        // The same tap under a "what is its price?" question (no preview open, which has its own Cancel).
        if (message == GuidedCancelTap && (GuidedStates.Contains(session.State)
            || session.State is ConversationState.Idle or ConversationState.OnboardingAddProduct && ctx.PendingProductJson is null && ctx.PendingPriceProducts is { Count: > 0 }))
            message = "cancel";
        _turnSeller = seller;
        _turnCtx = ctx;
        // Whatever was open is lost with the unreadable state, so this message ("yes"?) is not read as an answer to anything.
        if (!SessionContextData.IsReadable(session.ContextJson))
        {
            _logger?.LogWarning("Session context was unreadable and has been reset");
            SetState(session, ConversationState.Idle);
            await ReplyAsync(seller, MessageTemplates.Get("commands2.session.reset"), ct);
            await PersistAsync(session, ctx, ct);
            return;
        }

        message = DiscardAnswer(session.State, ctx, message) ?? message;

        // The answer to "do you ship too?" asked at the end of setup.
        // "1" / "2" typed instead of a tap mean the first / second choice (shop only, delivery too), but only as the very next message:
        // a later "1" answers whatever was asked since, and so does a number while a picture waits for its type.
        var numberIsForUs = ctx.SalesModeJustAsked && ctx.PendingPictureMediaIds is not { Count: > 0 };
        var typedSalesMode = numberIsForUs ? message.Trim() switch { "1" or "١" or "۱" => "counter", "2" or "٢" or "۲" => "delivery", _ => null } : null;
        var wrongNumber = numberIsForUs && typedSalesMode is null && message.Trim() is { Length: 1 } digit && char.IsDigit(digit[0]);
        ctx.SalesModeJustAsked = false;
        if (ctx.AwaitingSalesMode && wrongNumber)
        {
            ctx.SalesModeJustAsked = true;
            await AskSalesModeAsync(seller, ct);
            await PersistAsync(session, ctx, ct);
            return;
        }
        if (ctx.AwaitingSalesMode && (ReadSalesMode(message) ?? typedSalesMode) is { } salesMode)
        {
            ctx.AwaitingSalesMode = false;
            seller.SalesMode = salesMode;
            await _db.SaveChangesAsync(ct);
            await ReplyAsync(seller, MessageTemplates.Get(salesMode == "counter" ? "sales-mode.counter.done" : "sales-mode.delivery.done"), ct);
            await SendPendingSetupDoneAsync(seller, ctx, ct);
            await PersistAsync(session, ctx, ct);
            return;
        }
        // The question was passed over: the completion screen (trial, disclaimer) still goes out, then the message is handled as usual.
        await SendPendingSetupDoneAsync(seller, ctx, ct);

        // The one message after a tapped job (see ConversationEngine.TapFlow.cs): handled there, or rewritten as the command it means.
        var (tapHandled, tapMessage) = await TryTapJobAnswerAsync(seller, session, ctx, message, ct);
        if (tapHandled)
        {
            await PersistAsync(session, ctx, ct);
            return;
        }
        message = tapMessage;

        // A separate request (new customer) while work is unsaved: held and asked about, never read as an item of the draft (ConversationEngine.IntentClash.cs).
        if (await TryHandleCustomerClashAsync(seller, session, ctx, message, ct))
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        // Before anything else reads them: the taps of the "cancel this draft?" question (ConversationEngine.MidFlow.cs).
        if (HasUnsavedWork(session.State, ctx))
        {
            if (message == KeepDraftTap)
            {
                await ReplyAsync(seller, MessageTemplates.Get("midflow.kept"), ct);
                await PersistAsync(session, ctx, ct);
                return;
            }
            message = message == CancelDraftTap ? "cancel" : message == SkipDetailTap ? "skip" : message;
        }

        // A product line waiting for YES: saved on YES, dropped on NO (see ConversationEngine.ProductConfirm.cs).
        if (await TryHandlePendingProductAsync(seller, ctx, message, ct))
        {
            if (ctx.PendingProductJson is null) ForgetPictures(ctx); // saved or canceled
            await PersistAsync(session, ctx, ct); // the saved products and the cleared pending state must reach the database
            return;
        }

        // Button titles are stored as written ("…" included), so a tap is matched on the raw text, not the NFKC-normalized one ("…" → "...").
        var tapText = TextHygiene.StripInvisible(rawMessage ?? string.Empty).Trim();

        // "1 3" / "sab" right after the "Paid karein" picker: each named order is marked paid like its own "mark N paid" tap.
        if (ctx.PaidPickOrderIds is { Count: > 0 } paidIds)
        {
            var picked = session.State == ConversationState.Idle ? TryParseMarkPaidPick(message.Trim(), ctx.PaidPickFirstNumber, paidIds) : null;
            ctx.PaidPickOrderIds = null;
            if (picked is not null)
            {
                await SendAsOneReplyAsync(seller, async () =>
                {
                    foreach (var id in picked)
                        await HandleMarkStatusAsync(seller, session, ctx, new ParsedCommand { Kind = CommandKind.MarkStatus, Number = id, Text = "paid", Text2 = "id" }, ct);
                }, ct);
                await PersistAsync(session, ctx, ct);
                return;
            }
        }

        // A tap-by-tap order in progress (ConversationEngine.TapFlow.cs): product taps, "➕ 1 aur", a number, "✅ Order banayein".
        if (await TryTapCartAsync(seller, session, ctx, message, tapText, ct))
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        // A tap on a product button: an answer to the unknown-product question ("2 <product>" / "1"), or one of the customer's usual items after "order for Sara"
        // (read as her items). With no such question waiting it is a stale tap.
        if (ctx.ProductSuggestions is { Count: > 0 } offered
            && (tapText == NewProductButtonTitle || offered.Any(o => o.Title == tapText)))
        {
            var tappedTitle = tapText;
            if (session.State == ConversationState.AwaitingOrderMissingFields && ctx.PendingMissingField == "ProductChoice")
                message = tappedTitle == NewProductButtonTitle ? "1" : "2 " + offered.First(o => o.Title == tappedTitle).Label;
            else if (session.State == ConversationState.Idle && ctx.OrderForCustomer is not null && tappedTitle != NewProductButtonTitle)
                // Read as typed items, where a comma starts the next item: "Kurta (White, M)" stays one product.
            {
                message = offered.First(o => o.Title == tappedTitle).Label.Replace(",", "");
                _tappedMessage = null; // read as typed items from here on
            }
            else
            {
                await ReplyAsync(seller, MessageTemplates.Get("engine.001"), ct);
                await PersistAsync(session, ctx, ct);
                return;
            }
        }

        // A tap on the draft's Save / Edit / Cancel buttons arrives as its label: it acts as typed yes / edit / cancel, and is told apart from a stale tap.
        if (Array.IndexOf(ConfirmButtonLabels, message.Trim()) is var tapped and >= 0)
        {
            if (session.State == ConversationState.AwaitingOrderConfirmation && tapped == 2 && HasUnsavedWork(session.State, ctx))
            {
                // A tap on Cancel is asked once more before the draft goes; the confirm tap then cancels it (see ConversationEngine.MidFlow.cs).
                await AskBeforeDiscardAsync(seller, session.State, ctx, ct);
                await PersistAsync(session, ctx, ct);
                return;
            }
            if (session.State == ConversationState.AwaitingOrderConfirmation) message = ConfirmButtonCommands[tapped];
            else
            {
                await ReplyAsync(seller, MessageTemplates.Get("engine.002"), ct);
                await PersistAsync(session, ctx, ct);
                return;
            }
        }

        // "kya karun" / "kaise karun" / "?" — a tip for the current step, from any state, without touching it.
        if (CommandParser.IsGuidanceRequest(message))
        {
            await SendContextualGuideAsync(seller, session, ctx, ct);
            await PersistAsync(session, ctx, ct);
            return;
        }

        if (session.State != ConversationState.AwaitingResetConfirmation
            && CommandParser.TryParse(message)?.Kind == CommandKind.ResetAccount)
        {
            await StartResetAsync(seller, session, ctx, ct);
            await PersistAsync(session, ctx, ct);
            return;
        }

        // "login" and "dashboard logout" work at every step, including onboarding: the dashboard only needs the WhatsApp number.
        var dashboardKind = CommandParser.TryParse(message)?.Kind;
        if (dashboardKind is CommandKind.ClientLogin or CommandKind.ClientLogout)
        {
            if (dashboardKind == CommandKind.ClientLogin) await HandleClientLoginAsync(seller, ct);
            else await HandleClientLogoutAsync(seller, ct);
            await PersistAsync(session, ctx, ct);
            return;
        }

        // City / kind of shop asked after a late shop name: setup was already left, so a command closes the question and runs as usual.
        if (seller.OnboardingComplete && session.State is ConversationState.OnboardingOptionalDetails or ConversationState.OnboardingIndustry
            && CommandParser.TryParse(message) is { Kind: not (CommandKind.AddProduct or CommandKind.Industry) })
            SetState(session, ConversationState.Idle);

        // An incomplete seller normally always routes to the onboarding handler — except a state that
        // has its own handler elsewhere (currently just the guide, reachable as a mid-onboarding escape
        // hatch): otherwise the very next message after opening it would fall to HandleOnboardingAsync's
        // default case and restart onboarding from scratch instead of reaching that handler.
        if (OnboardingStates.Contains(session.State)
            || (!seller.OnboardingComplete && session.State is not (ConversationState.AwaitingGuideStep or ConversationState.AwaitingImportConfirmation)))
        {
            await HandleOnboardingAsync(seller, session, ctx, message, ct);
            await PersistAsync(session, ctx, ct);
            return;
        }

        // "reset account" itself is allowed past billing (above), so its YES/NO must be too — otherwise an
        // expired-trial seller sees the paywall instead of the reset.
        if (session.State != ConversationState.AwaitingResetConfirmation
            && await TryHandleBillingAsync(seller, session, ctx, message, ct))
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        if (await TrySaveDeferredShopNameAsync(seller, session, message, ct))
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        // The order named after "kis order ka advance?": the kept amount joins it as the existing advance command (ConversationEngine.PendingAdvance.cs).
        if (ctx.PendingAdvance is not null && session.State == ConversationState.Idle && await TakePendingAdvanceAsync(seller, ctx, message, ct) is { } advanceCommand)
            message = advanceCommand;
        // Only an amount after "how much did Sara pay?" is that order's payment; a sentence is read by the model with the question still open.
        else if (ctx.PaymentAsk is { } paymentAsk && session.State == ConversationState.Idle && BareAmount.Match(message.Trim()) is { Success: true } paidAmount)
        {
            ctx.PaymentAsk = null;
            if (_clock.GetUtcNow().UtcDateTime - paymentAsk.At <= PickQuestionExpiry) message = $"order {paymentAsk.OrderId} advance {paidAmount.Groups["n"].Value.Replace(",", "")}";
        }

        // Stage 6: a tap or number answering a guided question that has expired is not run as a new message; the seller is asked to start again.
        if (await TryReplyStaleGuidedAnswerAsync(seller, session, ctx, message, ct))
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        // A 1 / 2 pick question left open for a long time is dropped, so it cannot swallow every later message (ConversationEngine.Parking.cs).
        await DropExpiredPickQuestionAsync(seller, session, ctx, ct);
        // The same for a YES / NO the model path asked (payment, expense, price, delete, ...): a YES sent much later must not change anything.
        // A bare YES / NO answered that dead question: the expiry reply is the whole answer, it is not read as a new message.
        var answersYesNo = CommandParser.IsAffirmative(message) || CommandParser.IsNegative(message);
        if (await DropExpiredModelConfirmationAsync(seller, session, ctx, answersYesNo, ct) && answersYesNo)
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        // The taps of the "already in the catalog" warning on a product screenshot: read here, before AI-first and the AI yes / no reading could take them.
        if (session.State == ConversationState.AwaitingModelStatusConfirmation && ctx.ModelEdit?.Kind == PictureDuplicateKind
            && PictureDuplicateChoice(message) is not null)
        {
            await HandleModelStatusConfirmationAsync(seller, session, ctx, message, ct);
            await PersistAsync(session, ctx, ct);
            return;
        }

        // An order draft left waiting for a long time is dropped: a phone or name sent hours later must not be taken as its answer.
        if (session.State is ConversationState.AwaitingOrderConfirmation or ConversationState.AwaitingOrderMissingFields
                or ConversationState.AwaitingOrderGroupingChoice or ConversationState.AwaitingMultiOrderConfirmation
            && ctx.PendingOrder is not null && DateTime.UtcNow - session.UpdatedAt > DraftExpiry)
        {
            ctx.PendingOrder = null;
            ctx.QueuedOrders = null;
            ctx.PendingMissingField = null;
            ctx.PendingNewProductName = null;
            SetState(session, ConversationState.Idle);
            await ReplyAsync(seller, MessageTemplates.Get("order-flow.draftexpired"), ct);
            // A bare YES / NO (or a tap on an old Yes) answered that dead draft: the expiry reply is the whole answer. It is not read again as small talk.
            if (answersYesNo)
            {
                await PersistAsync(session, ctx, ct);
                return;
            }
        }

        // A draft state with no draft behind it (left by an earlier turn) would answer every message as if an order were waiting.
        if (session.State is ConversationState.AwaitingOrderConfirmation or ConversationState.AwaitingOrderMissingFields && ctx.PendingOrder is null)
            SetState(session, ConversationState.Idle);

        // Before anything below can read the message as the waiting picture's type.
        if (LeavesPictureQuestion(ctx, message))
        {
            ForgetPictures(ctx);
            // The type list goes with the picture: its options must not catch the command ("catalog" is not "Products ki list").
            if (session.State == ConversationState.AwaitingClarificationChoice)
            {
                ctx.ClarificationOptions = null;
                SetState(session, ConversationState.Idle);
            }
        }

        // AI-first: free text goes to the turn interpreter before the keyword layers below. Taps and bare yes / no / number answers stay deterministic.
        if (UsesAiFirst(seller, message) && !AnswersVariantQuestion(ctx, message) && !AnswersPictureLabelQuestion(session, ctx, message) && await TryModelFirstAsync(seller, session, ctx, message, ct, parkOnly: HasOpenPrompt(session.State, ctx), aiFirst: true))
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        if (session.State is ConversationState.AwaitingOrderConfirmation or ConversationState.AwaitingOrderMissingFields
                or ConversationState.AwaitingOrderGroupingChoice or ConversationState.AwaitingMultiOrderConfirmation
            && await TryLeaveOrderDraftAsync(seller, session, ctx, message, ct))
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        // "cancel" / "band karo" leave any open question that holds no draft (ConversationEngine.IntentClash.cs).
        if (await TryEscapeQuestionAsync(seller, session, ctx, message, ct))
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        // A picture sent without a type word leaves the bot idle or asking "what is this?" (the clarification state): a type word right after it labels the picture.
        // The reply is read the same way as any choice list: a typed type word, then its number, an exact label, or the AI by meaning.
        string? pictureKind = null;
        if (ctx.PendingPictureMediaIds is { Count: > 0 } && session.State is ConversationState.Idle or ConversationState.AwaitingClarificationChoice)
            // "no" to "which type is it?" means none of them (no product or order card is open here).
            pictureKind = CommandParser.IsNegative(message) && !HasUnsavedWork(session.State, ctx) ? PictureLabels.Other
                : PictureLabels.TryParseReply(message, out var typedKind) ? typedKind
                : await ResolveChoiceAsync(seller, ctx, message, PictureTypeChoices, allowNumber: true, ct);
        if (pictureKind is not null)
        {
            if (session.State == ConversationState.AwaitingClarificationChoice)
            {
                ctx.ClarificationOptions = null;
                SetState(session, ConversationState.Idle);
            }
            if (await TryHandlePictureLabelAsync(seller, session, ctx, pictureKind, ct))
            {
                await PersistAsync(session, ctx, ct);
                return;
            }
        }

        // A typed sentence while a question is open is read by the understanding call: a mid-flow answer runs in this step, and a new request at a
        // YES / NO step is kept for after the answer (ConversationEngine.Parking.cs), before the yes / no reading below could drop it.
        if (await TryUnderstandTypedAsync(seller, session, ctx, message, ct))
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        // A reply that is not a plain yes / no word is read by the AI (with a quoted proof) instead of being asked again.
        if (await TryReadYesNoAsync(seller, session, ctx, message, ct) is { } readAnswer)
        {
            if (readAnswer == "no" && HasUnsavedWork(session.State, ctx))
            {
                await AskBeforeDiscardAsync(seller, session.State, ctx, ct);
                await PersistAsync(session, ctx, ct);
                return;
            }
            message = readAnswer;
        }

        if (await TryRouteMidFlowReplyAsync(seller, session, ctx, message, ct))
        {
            await PersistAsync(session, ctx, ct);
            return;
        }

        var stateBefore = session.State;
        var contextBefore = ctx.ToJson();
        _guidedThisTurn = false;
        await RouteToStateHandlerAsync(seller, session, ctx, message, rawMessage!, ct);
        await NoteQuestionProgressAsync(seller, session, ctx, stateBefore, contextBefore, ct);

        await PersistAsync(session, ctx, ct);
    }

    /// <summary>
    /// Runs the seller's reply in the step the bot is waiting on (one handler per state). Also the way a mid-flow answer from the understanding call
    /// reaches that step (ConversationEngine.ModelFirst.cs): the same words, handled the same as typed.
    /// </summary>
    private async Task RouteToStateHandlerAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, string rawMessage, CancellationToken ct)
    {
        switch (session.State)
        {
            case ConversationState.AwaitingOrderConfirmation:
                await HandleOrderConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingOrderMissingFields:
                await HandleOrderMissingFieldAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingOrderGroupingChoice:
                await HandleOrderGroupingChoiceAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingMultiOrderConfirmation:
                await HandleMultiOrderConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingClarificationChoice:
                await HandleClarificationChoiceAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingCancelConfirmation:
                await HandleCancelConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingBulkStatusConfirmation:
                await HandleBulkStatusConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingDuplicateOrderConfirmation:
                await HandleDuplicateOrderConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingCodCollectedConfirmation:
                await HandleCodCollectedConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingRuntimeFilterChoice:
                await HandleRuntimeFilterChoiceAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingCustomDateRange:
                await HandleCustomDateRangeAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingBroadcastChannelChoice:
                await HandleBroadcastChannelChoiceAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingBroadcastAudienceChoice:
                await HandleBroadcastAudienceChoiceAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingDiscountDetails:
                await HandleDiscountDetailsAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingCustomFieldChoice:
                await HandleCustomFieldChoiceAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingResetConfirmation:
                await HandleResetConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingBusinessInfo:
                await HandleBusinessInfoAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingReceiptOrderChoice:
                await HandleReceiptOrderChoiceAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingDeleteCustomerConfirmation:
                await HandleDeleteCustomerConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingLoyaltyDiscountConfirmation:
                await HandleLoyaltyDiscountConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingSupportReplyConfirmation:
                await HandleSupportReplyConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingSupportReplyEdit:
                // The reply is sent and stored as the seller wrote it: no dash or digit folding (normalization is for parsing only).
                await HandleSupportReplyEditAsync(seller, session, ctx, TextHygiene.StripInvisible(rawMessage ?? string.Empty).Trim(), ct);
                break;
            case ConversationState.AwaitingLanguageChoice:
                await HandleLanguageChoiceAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingPaymentMethodInput:
                await HandlePaymentMethodInputAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingGuideStep:
                await HandleGuideStepAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingOrderEdit:
                await HandleOrderEditAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingModelStatusConfirmation:
                await HandleModelStatusConfirmationAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingReceiptDesign:
                await HandleReceiptDesignAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingSupportQueryPick:
                await HandleSupportQueryPickAsync(seller, session, ctx, message, ct);
                break;
            case ConversationState.AwaitingImportConfirmation:
                await HandleImportConfirmationAsync(seller, session, ctx, message, ct);
                break;
            default:
                await HandleIdleAsync(seller, session, ctx, message, ct);
                break;
        }
    }

    /// <summary>A disabled or cancelled seller gets the block reply and nothing else, whatever they sent. Saves the reply and the inbound log row.</summary>
    private async Task<bool> TryBlockInactiveSellerAsync(Seller seller, CancellationToken ct)
    {
        if (seller.Status == SellerStatus.Active) return false;
        _translator.Seller = seller;
        await ReplyAsync(seller, MessageTemplates.Get(seller.Status == SellerStatus.Cancelled ? "engine.004" : "engine.005"), ct);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<Seller> LoadOrCreateSellerAsync(string phone, CancellationToken ct)
    {
        var seller = await _db.Sellers
            .Include(s => s.Session)
            .FirstOrDefaultAsync(s => s.WhatsAppPhoneNumber == phone, ct);

        if (seller is null)
        {
            seller = new Seller { WhatsAppPhoneNumber = phone, LastWeeklySummaryAt = DateTime.UtcNow }; // no weekly summary in the week the shop joins
            seller.Session = new ConversationSession { State = ConversationState.Idle };
            _db.Sellers.Add(seller);
            await _db.SaveChangesAsync(ct);
            if (_newSellers is not null)
                await _newSellers.SellerRegisteredAsync(phone, await _db.Sellers.CountAsync(ct), ct);
        }

        _translator.Seller = seller;
        Trace.ForSeller(seller.Id);
        return seller;
    }

    public async Task HandleUnsupportedMediaAsync(string fromPhoneNumber, string mediaType, CancellationToken ct = default)
    {
        var example = Industry(await LoadOrCreateSellerAsync(fromPhoneNumber, ct)).OrderExample;
        await _sender.SendTextMessageAsync(fromPhoneNumber, mediaType switch
        {
            "audio" => MessageTemplates.Get("engine.media.audio", example),
            "image" => MessageTemplates.Get("engine.media.image", example),
            _ => MessageTemplates.Get("engine.006")
        }, ct);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Screen 3c: something threw while handling a message — tell the seller instead of going silent.</summary>
    /// <summary>Sent while this seller's previous message is still being handled, so the reply is not mistaken for a lost one.</summary>
    public async Task SendWaitingNoticeAsync(string fromPhoneNumber, CancellationToken ct = default)
    {
        await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        await _sender.SendTextMessageAsync(fromPhoneNumber, MessageTemplates.Get("engine.waiting"), ct);
    }

    /// <summary>
    /// A server restart cut this seller's message off. The message may have saved an order before that, so the orders of the last
    /// minutes are named and nothing is saved twice.
    /// </summary>
    public async Task SendInterruptedNoticeAsync(string fromPhoneNumber, bool voice, CancellationToken ct = default)
    {
        var seller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        var since = DateTime.UtcNow.AddMinutes(-10);
        var recent = await _db.Orders.Where(o => o.SellerId == seller.Id && o.CreatedAt >= since)
            .OrderByDescending(o => o.Id).Take(5).Select(o => o.Id).ToListAsync(ct);
        var saved = recent.Count > 0
            ? MessageTemplates.Get("engine.interrupted.saved", string.Join(", ", recent.Select(id => "#" + id)))
            : MessageTemplates.Get("engine.interrupted.none");
        await _sender.SendTextMessageAsync(fromPhoneNumber,
            MessageTemplates.Get("engine.interrupted", voice ? "voice note" : "message") + "\n\n" + saved, ct);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Stage 7: a save lost a race with another change (the order or a confirmation changed while the message was handled). The failed save
    /// changed nothing, so the seller is asked to send the command again.
    /// </summary>
    public Task SendChangedRecordNoticeAsync(string fromPhoneNumber, CancellationToken ct = default) =>
        _sender.SendTextMessageAsync(fromPhoneNumber, MessageTemplates.Get("guided.gateway.stale"), ct);

    /// <summary>
    /// Run after a message failed or timed out (OTB-1001..1005), in a fresh scope: whatever half-finished question the failure left behind is closed,
    /// so the next message is read normally. An unsaved order or product draft is the seller's work and stays, as does setup still in progress.
    /// </summary>
    public async Task RecoverAfterFailureAsync(string fromPhoneNumber, CancellationToken ct = default)
    {
        var seller = await _db.Sellers.Include(s => s.Session).FirstOrDefaultAsync(s => s.WhatsAppPhoneNumber == fromPhoneNumber, ct);
        if (seller?.Session is not { } session || !seller.OnboardingComplete) return;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        if (!HasUnsavedWork(session.State, ctx))
        {
            ctx.ClearTransientState();
            SetState(session, ConversationState.Idle);
        }
        await PersistAsync(session, ctx, ct);
    }

    public Task SendSystemErrorAsync(string fromPhoneNumber, string? issueCode = null, CancellationToken ct = default) =>
        _sender.SendTextMessageAsync(fromPhoneNumber,
            MessageTemplates.Get("engine.003", (issueCode is null ? "" : $"\n\nSupport ko batana ho to yeh code bataein: {issueCode}")), ct);

    // Only amounts, one per line or comma: "80, 70, 120" / "Rs 80\nRs 70". Anything else is not a price list.
    private static List<decimal>? TryReadAmountList(string message)
    {
        var parts = Regex.Split(message.Trim(), @",(?!\d{3}(?!\d))|[;\n]+").Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (parts.Count < 2) return null;
        var amounts = new List<decimal>();
        foreach (var part in parts)
        {
            if (BareAmount.Match(part) is not { Success: true } m) return null;
            if (!decimal.TryParse(m.Groups["n"].Value.Replace(",", ""), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var v) || v <= 0) return null;
            amounts.Add(v);
        }
        return amounts;
    }

    private async Task HandleIdleAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        // Waiting for new products' prices, but the seller clearly asks for something else ("Kashif ka naya order likho"): park the price
        // question for this turn so the message is read on its own, and put it back unless this turn started its own price question.
        // An old price question is dropped first: a number sent much later (a stock quantity, say) must not be read as that product's price.
        if (ctx.PendingPriceSetAt is { } askedAt && _clock.GetUtcNow().UtcDateTime - askedAt > PendingPriceWindow)
        {
            ctx.PendingPriceProducts = null;
            ctx.PendingPriceSetAt = null;
        }
        var parkedPrices = ctx.PendingPriceProducts is { Count: > 0 } && CommonWordPathRouter.ShouldLeavePriceWait(message) ? ctx.PendingPriceProducts : null;
        if (parkedPrices is not null) ctx.PendingPriceProducts = null;
        try
        {
            await HandleIdleCoreAsync(seller, session, ctx, message, ct);
        }
        finally
        {
            if (parkedPrices is not null) ctx.PendingPriceProducts ??= parkedPrices;
        }
    }

    // Three or more lines and a header line naming both a name and a phone column ("Customer Name Phone Number City Address").
    private static bool LooksLikePastedCustomerTable(string message)
    {
        var lines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 3) return false;
        var header = lines[0];
        return Regex.IsMatch(header, @"\bname\b", RegexOptions.IgnoreCase)
            && Regex.IsMatch(header, @"(phone|mobile|number|contact)", RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// An answer to "what is its price?" that plain code can read: no / cancel drops the waiting products; for ONE waiting product, an amount
    /// ("9000", "nau sau pachaas") is its price, and so is an amount with details ("3500, cost 2200, stock 15", "Shawl - 3500, category winter").
    /// </summary>
    private async Task<bool> TryHandlePriceWaitReplyAsync(Seller seller, SessionContextData ctx, string message, CancellationToken ct)
    {
        if (ctx.PendingPriceProducts is not { Count: > 0 } waiting) return false;
        if (ctx.PendingPriceSetAt is { } askedAt && _clock.GetUtcNow().UtcDateTime - askedAt > PendingPriceWindow) return false;
        var text = message.Trim();
        if (CommandParser.IsNegative(text) || text.Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            ctx.PendingPriceProducts = null;
            ctx.PendingPriceSetAt = null;
            ctx.PendingProductExtras = null;
            await ReplyAsync(seller, MessageTemplates.Get("commands.051"), ct);
            return true;
        }
        if (waiting.Count != 1) return false;
        var name = waiting[0];
        // "Price 2400": the field that was asked for, written before its value.
        text = message = PriceLabel.Replace(text, "");
        if (ReadPriceAnswer(message) is { } amount)
        {
            await HandleNewProductsAsync(seller, ctx, new[] { new AiNewProduct { Name = name, Price = amount } }, message, ct);
            return true;
        }
        if (ReadPriceWithDetails(name, text) is not { } line) return false;
        var extras = new Dictionary<string, ProductExtras>(ctx.PendingProductExtras ?? new(), StringComparer.OrdinalIgnoreCase);
        extras.TryGetValue(name, out var earlier);
        extras[name] = MergeExtras(earlier, line.Extras)!;
        ctx.PendingProductExtras = extras;
        await HandleNewProductsAsync(seller, ctx, new[] { new AiNewProduct { Name = name, Price = line.Price } }, null, ct);
        return true;
    }

    // The reply is read by the product-line parser with a stand-in name, so the waiting product's own name (digits, a colour word) is never re-parsed.
    private static ProductLine? ReadPriceWithDetails(string name, string text)
    {
        var rest = Regex.Replace(text, "^" + Regex.Escape(name) + @"\s*[-–=:,]\s*", "", RegexOptions.IgnoreCase);
        if (!Regex.IsMatch(rest, @"^(?:rs\.?\s*|pkr\s*)?\d", RegexOptions.IgnoreCase) || rest.Contains('\n')) return null;
        rest = Regex.Replace(rest, @"(?<=\d),(?=\d{3}(?!\d))", "");
        return CommandParser.TryParseProductLine("Item - " + rest, out var line)
            && line is { Name: "Item", UnitType: "piece", Price: > 0, Extras: not null } ? line : null;
    }

    private static readonly System.Text.RegularExpressions.Regex PriceLabel = new(@"^(?:price|qeemat|qimat|rate|قیمت|ریٹ)\s*(?:hai|is|ہے)?\s*[:=\-–]?\s*(?=\S)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>"Price 2400": a price with its label and nothing else.</summary>
    private static bool IsLabelledPrice(string message) => PriceLabel.IsMatch(message.Trim()) && ReadPriceAnswer(PriceLabel.Replace(message.Trim(), "")) is not null;

    private static decimal? ReadPriceAnswer(string message) =>
        BareAmount.Match(message.Trim()) is { Success: true } bare
        && decimal.TryParse(bare.Groups["n"].Value.Replace(",", ""), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var digits)
            ? digits > 0 ? digits : null
            : message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 6 ? SpokenNumbers.PriceAmount(message.Trim().TrimEnd('.', '!', '۔')) : null;

    private async Task HandleIdleCoreAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        var decision = TurnGate.DecideTyped(message);
        if (decision.Kind == DecisionKind.Reject)
        {
            await ReplyAsync(seller, decision.Message!, ct);
            return;
        }

        // "mark 99 shipped aur mark 12 shipped": each status runs in order, as if typed one by one.
        if (CommandParser.TryParseStatusBatch(message) is { } statusBatch)
        {
            await RunStatusBatchAsync(seller, session, ctx, async () =>
            {
                foreach (var status in statusBatch) await HandleMarkStatusAsync(seller, session, ctx, status, ct);
            }, ct);
            return;
        }
        // "Sara ke sab orders delivered": her open orders are listed for YES (ConversationEngine.Commands2.cs).
        if (CommandParser.TryParseCustomerBulkStatus(message) is { } customerBulk)
        {
            await AskCustomerBulkStatusAsync(seller, session, ctx, customerBulk.Customer, customerBulk.Status, ct);
            return;
        }

        if (await TryHandlePictureLabelAsync(seller, session, ctx, message, ct)) return;
        if (await TryHandleAgentAwaitingAsync(seller, session, ctx, message, ct)) return;
        if (await TryResumeAgentPendingAsync(seller, session, ctx, message, ct)) return;
        if (await TryHandleOrderForCustomerItemsAsync(seller, session, ctx, message, ct)) return;
        if (await TryHandleItemsOnlyAsync(seller, session, ctx, message, ct)) return;
        if (await TryHandleBackReferenceOrderAsync(seller, ctx, message, ct)) return;

        // A customer table copied from a chat or an app: its columns run together, so no rows can be read from it safely. Say to send a file instead.
        if (LooksLikePastedCustomerTable(message))
        {
            await ReplyAsync(seller, MessageTemplates.Get("import.030"), ct);
            return;
        }

        if (await TryHandlePriceWaitReplyAsync(seller, ctx, message, ct)) return;

        // Waiting for several new products' prices and the seller sends one amount per product in the same order ("80, 70, 120, 500, 600"): each price goes to its product.
        if (ctx.PendingPriceProducts is { Count: > 1 } many && TryReadAmountList(message) is { } amounts && amounts.Count == many.Count)
        {
            await HandleNewProductsAsync(seller, ctx, many.Select((name, i) => new AiNewProduct { Name = name, Price = amounts[i] }).ToList(), message, ct);
            return;
        }

        // A scanner types a product's barcode as a message: a code that is some product's barcode goes to the scan cart.
        if (await TryHandleScannedCodeAsync(seller, ctx, message, ct)) return;

        if (_confirmedCommand && CommandParser.TryParse(message) is { } accepted)
        {
            await ExecuteCommandAsync(seller, session, ctx, accepted, ct);
            return;
        }

        if (await TryModelFirstAsync(seller, session, ctx, message, ct)) return;

        var command = CommandParser.TryParse(message);
        // A sentence the rules do not know but THIS seller once taught (by picking the right option) is understood without asking again.
        if (command is null && LearnedCommandFor(ctx, message) is { } learnedCommand)
        {
            _logger?.LogInformation("Learned phrase used: {Kind}", learnedCommand.Kind);
            await ExecuteCommandAsync(seller, session, ctx, learnedCommand, ct);
            return;
        }
        // A button no question or command claims any more: say so, never guess what it meant.
        if (command is null && IsTapped(message))
        {
            await ReplyAsync(seller, MessageTemplates.Get("engine.001"), ct);
            return;
        }
        // Not the exact sentence but a close one ("aaj ki sales dikha do" after "aaj ki sale dikhao"): the AI says whether it is the same request.
        if (command is null && SimilarLearnedPhrase(ctx, message) is { } similar
            && await _ai.ConfirmSamePhraseAsync(similar.Phrase, message, ct) == true
            && CommandParser.TryParse(similar.Command) is { } similarCommand && !ActionRisk.RiskyCommands.Contains(similarCommand.Kind))
        {
            _logger?.LogInformation("Learned phrase used (similar): {Kind}", similarCommand.Kind);
            await ExecuteCommandAsync(seller, session, ctx, similarCommand, ct);
            RecordPipelineOutcome(ConversationPipeline.Analyze(message, command: similarCommand), ConversationPipelineStage.Execute);
            return;
        }
        // Level 3 prototype: no shared words at all, but the same MEANING as something this seller taught.
        if (command is null && await SemanticLearnedCandidateAsync(ctx, message, ct) is { } semantic
            && await _ai.ConfirmSamePhraseAsync(semantic.Phrase, message, ct) == true
            && CommandParser.TryParse(semantic.Command) is { } semanticCommand && !ActionRisk.RiskyCommands.Contains(semanticCommand.Kind))
        {
            _logger?.LogInformation("Learned phrase used (semantic): {Kind} score {Score:0.00}", semanticCommand.Kind, semantic.Score);
            await ExecuteCommandAsync(seller, session, ctx, semanticCommand, ct);
            RecordPipelineOutcome(ConversationPipeline.Analyze(message, command: semanticCommand), ConversationPipelineStage.Execute);
            return;
        }
        if (command is not null)
        {
            // A loose rule (keywords in any order) may have matched a sentence that is really something else, e.g. an order: ask the AI before running it.
            if (await LooseRuleMatchIsWrongAsync(command, message, ct))
            {
                LogNotUnderstood("rule-overruled-" + command.Kind, session.State, message);
                await HandleFreeformMessageAsync(seller, session, ctx, message, ct);
                return;
            }
            await ExecuteCommandAsync(seller, session, ctx, command, ct);
            RecordPipelineOutcome(ConversationPipeline.Analyze(message, command: command), ConversationPipelineStage.Execute);
            return;
        }

        // A reply button of a question that is no longer open ("All" after the COD question was answered): say so, do not guess what it meant.
        if (PickerLabels.Contains(message.Trim()))
        {
            await ReplyAsync(seller, MessageTemplates.Get("engine.001"), ct);
            return;
        }

        await HandleFreeformMessageAsync(seller, session, ctx, message, ct);
    }

    // Labels of the bot's pick-lists (COD age, slow-mover days, broadcast channel and audience, guide choice). They are only
    // meaningful while their question is open, and that question is not held in state, so a tap later is just text.
    private static readonly IReadOnlySet<string> PickerLabels = new HashSet<string>(StringComparer.Ordinal)
    {
        "All", "3+ days", "7+ days", "7 days", "14 days", "30 days", "WhatsApp", "SMS", "Dono", "Poora guide", "Sirf orders"
    };

    /// <summary>The text of a loose-rule match that was RUN (confirmed by the AI, unknown, or too short to check), for reviewing false positives. Same switch as <c>NotUnderstood</c>.</summary>
    private void LogRuleText(string tag, CommandKind kind, bool? fits, string text)
    {
        if (!_features.TurnLog) return;
        _logger?.LogInformation("{Tag} kind={Kind} fits={Fits} text={Text}", tag, kind, fits?.ToString() ?? "n/a", text.Length > 300 ? text[..300] : text);
    }

    // Commands the parser finds by LOOSE rules (keyword combinations, fuzzy names). Exact commands ("orders today", "mark 3 shipped") are never second-guessed.
    /// <summary>A loose-rule match on a message of at least this many words is checked by the AI first (was 5; 3 so short ambiguous phrases like "customer status bhejo" are covered).</summary>
    private const int LooseRuleMinWords = 3;

    // Internal so the understanding evals route a message exactly as the engine does (exact command first, the model for the rest).
    internal static readonly HashSet<CommandKind> LooseRuleKinds = new()
    {
        CommandKind.Insight, CommandKind.FuzzyStatusUpdate, CommandKind.CustomerOrderLookup, CommandKind.ProductReport, CommandKind.CustomerSearch, CommandKind.OrderSearch, CommandKind.HowTo
    };

    /// <summary>A typed command that runs without the understanding call: a parser match that is neither a loose rule nor a sentence a broad rule swallowed.</summary>
    internal static bool IsExactCommand(string message) =>
        CommandParser.TryParse(message) is { } command && !LooseRuleKinds.Contains(command.Kind) && !CarriesSentence(message, command);

    /// <summary>The most words a free argument (a name, a note, a search) has in a typed command; more reads as a sentence.</summary>
    private const int MaxFreeArgumentWords = 3;

    // "expense 500 ...", "expense: ...": the amount or a colon right after the command word is typed syntax, so its note may be any length.
    private static readonly Regex AnchoredArgument = new(@"^\S+\s*(?::|(?:rs\.?\s*)?\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// "customer ...", "bill ...", "expense ...", "search ..." accept any text after the command word. A long or comma-broken argument
    /// is what the seller is saying, not a name: the understanding call reads it. Judged by shape only, with no word list.
    /// </summary>
    private static bool CarriesSentence(string message, ParsedCommand command)
    {
        var text = message.Trim();
        var argument = command.Kind switch
        {
            CommandKind.CustomerDetail or CommandKind.Receipt or CommandKind.Expense => command.Text,
            // "catalog search ..." / "products find ..." names the catalog, so it is typed syntax.
            CommandKind.Catalog when command.Text?.StartsWith("q:", StringComparison.Ordinal) == true
                && !text.StartsWith("catalog", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("products", StringComparison.OrdinalIgnoreCase) => command.Text[2..],
            _ => null,
        };
        if (argument is null || AnchoredArgument.IsMatch(text)) return false;
        return argument.Contains(',') || argument.Contains('،')
            || argument.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > MaxFreeArgumentWords;
    }

    // Phase 4 of the dynamic-understanding plan: report and list commands only (they change nothing), so a wrong "no" from the AI costs a re-read by the order reader, never data.
    private static readonly HashSet<CommandKind> ReadOnlyReportKinds = new()
    {
        CommandKind.Profit, CommandKind.Margin, CommandKind.CategorySales, CommandKind.TodaysSummary, CommandKind.TrendingProducts, CommandKind.SlowMovers,
        CommandKind.CustomerList, CommandKind.CustomerDetail, CommandKind.UnpaidOrders, CommandKind.CodPending, CommandKind.PendingOrders, CommandKind.ExpenseList,
        CommandKind.LossList, CommandKind.WageList, CommandKind.EnquiryReport, CommandKind.MonthlyNet, CommandKind.DiscountPerformance, CommandKind.LoyalCustomers,
        CommandKind.CustomerFeedbackList, CommandKind.DiscountList, CommandKind.TrackingLookup, CommandKind.OrderDetail, CommandKind.CatalogFilter,
    };

    private async Task<bool> LooseRuleMatchIsWrongAsync(ParsedCommand command, string message, CancellationToken ct)
    {
        if (!LooseRuleKinds.Contains(command.Kind) && !(_features.RuleSecondOpinionReports && ReadOnlyReportKinds.Contains(command.Kind))) return false;
        // HowTo is a loose kind, but "add product" (the button) is exact syntax: the AI read it as "show the catalog".
        if (CommandParser.IsExactHowTo(message) || IsTapped(message)) return false;
        if (message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < LooseRuleMinWords)
        {
            // Too short for the AI check (fewer than LooseRuleMinWords words): only recorded (with the text, Features:TurnLog) so the owner can see which short phrases the loose rules take.
            LogRuleText("RuleShort", command.Kind, null, message);
            return false;
        }
        var fits = await _ai.ConfirmCommandMatchAsync(message, command.Kind.ToString(), ct);
        _logger?.LogInformation("RuleCheck kind={Kind} fits={Fits}", command.Kind, fits?.ToString() ?? "unknown");
        if (fits != false) LogRuleText("RuleConfirmed", command.Kind, fits, message);
        return fits == false;
    }

    private async Task PersistAsync(ConversationSession session, SessionContextData ctx, CancellationToken ct)
    {
        // A draft's clock starts when it is first persisted, and stops when the draft is gone.
        if (ctx.PendingOrder is null) ctx.PendingOrderAskedAt = null;
        else ctx.PendingOrderAskedAt ??= _clock.GetUtcNow().UtcDateTime;
        // An open pick question keeps its first-asked time even while parked messages keep the session busy (UpdatedAt moves on every message).
        if (session.State == ConversationState.AwaitingClarificationChoice) ctx.PickAskedAt ??= _clock.GetUtcNow().UtcDateTime;
        else ctx.PickAskedAt = null;
        if (session.State == ConversationState.AwaitingModelStatusConfirmation) ctx.ModelConfirmAskedAt ??= _clock.GetUtcNow().UtcDateTime;
        else ctx.ModelConfirmAskedAt = null;
        ctx.ClearClosedQuestions(session.State);
        session.ContextJson = ctx.ToJson();
        session.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private readonly BuildInfo _build;
    private readonly DashboardOptions _dashboard;
    private readonly SupportOptions _support;

    /// <summary>While set, replies are collected here instead of sent (a ledger page books many rows and answers once).</summary>
    private List<string>? _batchReplies;

    private Task ReplyAsync(Seller seller, string text, CancellationToken ct)
    {
        if (_batchReplies is not null) { _batchReplies.Add(text); return Task.CompletedTask; }
        _lastReply = text;
        return _sender.SendTextMessageAsync(seller.WhatsAppPhoneNumber, text, ct);
    }

    private static readonly string[] YesNoButtons = { "Yes", "No" };

    /// <summary>
    /// A yes / no question the bot waits on: the same text with Yes / No tap buttons (a tap arrives as "Yes" / "No", which the confirmation handlers already read),
    /// so a seller need not type or speak the answer. Typed and spoken answers still work; with buttons off (or a body too long for them) it is the plain text as before.
    /// </summary>
    private Task AskYesNoAsync(Seller seller, string text, CancellationToken ct)
    {
        _lastReply = text;
        return _features.ConfirmButtons && text.Length <= MaxButtonBodyLength
            ? _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, text, YesNoButtons, ct)
            : _sender.SendTextMessageAsync(seller.WhatsAppPhoneNumber, text, ct);
    }

    private static void SetState(ConversationSession session, ConversationState state) => session.State = state;

    /// <summary>Records every outbound message in message_log (saved with the engine's next SaveChanges).</summary>
    private sealed class MessageLoggingSender : IWhatsAppSender
    {
        private readonly IWhatsAppSender _inner;
        private readonly IAppDbContext _db;

        public Task SendTypingIndicatorAsync(string inboundMessageId, CancellationToken cancellationToken = default) =>
            _inner.SendTypingIndicatorAsync(inboundMessageId, cancellationToken);

        public MessageLoggingSender(IWhatsAppSender inner, IAppDbContext db)
        {
            _inner = inner;
            _db = db;
        }

        /// <summary>What this turn sent: any message at all, and whether one already carried tappable options.</summary>
        public int Sent { get; private set; }
        /// <summary>Set while <see cref="RunTurnAsync"/> runs: told what kind of taps each sent message carries.</summary>
        public PromptScope? Scope { get; set; }

        /// <summary>A translated label back to the label the engine wrote.</summary>
        public Func<string, string> Restore { get; set; } = value => value;

        private void NoteTaps(string phone, IEnumerable<string> values)
        {
            if (Scope is not { } scope || !scope.AppliesTo(phone)) return;
            foreach (var value in values)
            {
                var kind = ClassifyTap(Restore(value));
                scope.SentAnswers |= kind == TapKind.Answer;
                scope.SentCommands |= kind == TapKind.Command;
            }
        }
        public bool Interactive { get; private set; }
        public void Reset() { Sent = 0; Interactive = false; }

        private void Log(string phone, string text, bool interactive = false)
        {
            Sent++;
            Interactive |= interactive;
            _db.MessageLogs.Add(new MessageLog { Phone = phone, Direction = "outbound", RawText = text });
        }

        public Task SendTextMessageAsync(string toPhoneNumber, string text, CancellationToken cancellationToken = default)
        {
            Log(toPhoneNumber, text);
            return _inner.SendTextMessageAsync(toPhoneNumber, text, cancellationToken);
        }

        public Task SendListMessageAsync(string toPhoneNumber, string bodyText, string buttonLabel, IReadOnlyList<MenuSection> sections, CancellationToken cancellationToken = default)
        {
            Log(toPhoneNumber, bodyText, interactive: true);
            NoteTaps(toPhoneNumber, sections.SelectMany(s => s.Rows).Select(r => r.Id));
            return _inner.SendListMessageAsync(toPhoneNumber, bodyText, buttonLabel, sections, cancellationToken);
        }

        public Task<bool> SendFlowMessageAsync(string toPhoneNumber, string flowKind, string bodyText, string ctaLabel, CancellationToken cancellationToken = default)
        {
            Log(toPhoneNumber, $"[form {flowKind}] {bodyText}", interactive: true);
            return _inner.SendFlowMessageAsync(toPhoneNumber, flowKind, bodyText, ctaLabel, cancellationToken);
        }

        public Task SendButtonsMessageAsync(string toPhoneNumber, string bodyText, IReadOnlyList<string> buttonLabels, CancellationToken cancellationToken = default)
        {
            Log(toPhoneNumber, $"{bodyText} [{string.Join(" | ", buttonLabels)}]", interactive: true);
            NoteTaps(toPhoneNumber, buttonLabels);
            return _inner.SendButtonsMessageAsync(toPhoneNumber, bodyText, buttonLabels, cancellationToken);
        }

        public Task<bool> SendTemplateMessageAsync(string toPhoneNumber, IReadOnlyList<string> bodyParameters, string templateKey = WhatsAppTemplateKeys.Broadcast, CancellationToken cancellationToken = default)
        {
            Log(toPhoneNumber, $"[template {templateKey}] {string.Join(" | ", bodyParameters)}");
            return _inner.SendTemplateMessageAsync(toPhoneNumber, bodyParameters, templateKey, cancellationToken);
        }

        public Task<bool> SendDocumentAsync(string toPhoneNumber, byte[] content, string fileName, string mimeType, string? caption, CancellationToken cancellationToken = default)
        {
            Log(toPhoneNumber, $"[document {fileName}] {caption}");
            return _inner.SendDocumentAsync(toPhoneNumber, content, fileName, mimeType, caption, cancellationToken);
        }

        public Task<bool> SendVoiceNoteAsync(string toPhoneNumber, byte[] audio, CancellationToken cancellationToken = default)
        {
            Log(toPhoneNumber, "[voice note]");
            return _inner.SendVoiceNoteAsync(toPhoneNumber, audio, cancellationToken);
        }
    }
}

/// <summary>SaaS billing for the bot itself: free trial, then Basic/Pro paid to the founder's wallet (confirmed manually).</summary>
/// <summary>Feature flags (config section "Features").</summary>
public sealed class FeatureOptions
{
    public const string SectionName = "Features";

    /// <summary>Quick-action buttons (Guide / New order / Menu) after finished replies.</summary>
    public bool ShortcutButtons { get; set; } = true;

    /// <summary>Store masked messages the bot could not place, for the learning report (P1). Changes no reply.</summary>
    public bool UnplacedCapture { get; set; } = false;

    /// <summary>Secret for the seller hash of captured messages. Empty means nothing is captured.</summary>
    public string UnplacedCaptureSalt { get; set; } = "";

    /// <summary>Save / Edit / Cancel as tap buttons under an order draft (typed YES / EDIT / cancel keep working).</summary>
    public bool ConfirmButtons { get; set; } = true;

    /// <summary>Did-you-mean taps (nearest catalog products) when an order names a product that is not in the catalog; the typed hint is used when off.</summary>
    public bool SuggestionButtons { get; set; } = true;

    /// <summary>Once-a-day reminder after a saved order when products lack a cost price (profit reports need it); <c>data check</c> works either way.</summary>
    public bool SetupNudges { get; set; }

    /// <summary>At 9 pm Pakistan time, a seller who logged an order or expense today gets today's close (and a tap for money still owed), once a day, inside the 24-hour window only.</summary>
    public bool DailyCloseNudge { get; set; }

    /// <summary>Setup asks the kind of shop right after the shop name (taps); off = the old flow without that question (unit tests).</summary>
    public bool IndustryQuestion { get; set; }

    /// <summary>
    /// A reply that is not one of the plain yes / no words ("jee bilkul sahi hai") to a harmless yes / no question is read by the AI, which must quote the words it based
    /// that on; the engine checks the quote is in the message. Off in code (unit tests keep the old flow), on in appsettings. Cancel / reset / delete questions never use it.
    /// </summary>
    public bool DynamicAnswers { get; set; }

    /// <summary>
    /// Read-only report / list commands found by a keyword rule on a sentence of 3+ words are checked by the AI ("does this really ask for that?") before they run, like the
    /// loose rules already are, so a rule cannot take a sentence that means something else. Nothing that changes data is included. Off in code, on in appsettings.
    /// </summary>
    public bool RuleSecondOpinionReports { get; set; }

    /// <summary>
    /// The intent router is told about THIS seller (kind of shop, some of its products, what the bot was doing, the last messages) besides the message, so it can say what the
    /// message is about. Off in code (unit tests keep the old call), on in appsettings.
    /// </summary>
    public bool RouterContext { get; set; }

    /// <summary>Learns how this seller answers the price question and applies the answer they always give without asking (see <c>StrategyPolicy</c>); off = always ask.</summary>
    public bool StrategyLearning { get; set; }

    /// <summary>A product line is shown back (name, colour, price, stock) and saved only after YES; off = saved straight away (unit tests).</summary>
    public bool ProductConfirmation { get; set; }

    /// <summary>Instagram connect, comment leads and the Meta webhooks. Off = "connect instagram" says it is not active, comments are ignored and the Instagram endpoints answer 404.</summary>
    public bool Instagram { get; set; }

    /// <summary>The "📥 Purana data" button on the first setup screen. Off = the button is hidden (MVP); typing "purana data" / "import" still works.</summary>
    public bool OldDataImport { get; set; } = true;

    /// <summary>
    /// Handwritten register / Roznamcha pages: the "📒 Roznamcha" tap, the register read (Kharcha / income rows) and the ledger caption. Off = the photo is
    /// answered as an ordinary product or order picture, nothing is read from the register. On in code so unit tests keep the ledger flow; appsettings
    /// sets it false (MVP: not verified on real handwriting).
    /// </summary>
    public bool LedgerOcr { get; set; } = false;

    /// <summary>MVP cut: the features that are off for now (loyalty, payments, payouts, drawer, labels, Instagram, import, walk-in, forms, scan) answer one "not available yet" reply when typed, not only hidden from menus. Off in code so existing tests keep their behaviour; on in appsettings.</summary>
    public bool MvpOnly { get; set; }

    /// <summary>The AI order reader may answer cancel_order / undo (run through the intent router), and is told to read number words as digits. Off in code and in appsettings until measured.</summary>
    public bool AiCancelUndo { get; set; }

    /// <summary>The one-call turn interpreter (ITurnInterpreter) is consulted for core messages: off = today's pipeline only; shadow = logged beside it; on = it decides. Off in code and appsettings until measured.</summary>
    public string ModelFirst { get; set; } = "off";

    /// <summary>"on" (needs ModelFirst "on"): every typed or spoken message that is not a tap or a bare yes / no / number goes to the turn interpreter before the keyword command parser and the state handlers; they run only when it is unavailable or places nothing. On by default; it does nothing unless ModelFirst is "on".</summary>
    public string AiFirst { get; set; } = "on";

    /// <summary>Short replies (see the spoken-reply list) are also sent as a voice note; the typed text is always sent too. Off until the voice-note send path exists.</summary>
    public bool SpokenReplies { get; set; }

    /// <summary>Discounts: codes, category sales and a hand-given discount on an order. Off = not offered anywhere, and none can be applied (one already saved on an order stays, and can be removed).</summary>
    public bool Discounts { get; set; } = false;

    /// <summary>Menu: loyalty rows (add loyalty rule, loyal customers). Off = hidden from the menu; the typed commands still work.</summary>
    public bool Loyalty { get; set; } = false;

    /// <summary>Menu: payment rows (Payments category, payment link, payment methods, courier payouts). Off = hidden from the menu; the typed commands still work. Unpaid / COD lists stay.</summary>
    public bool Payments { get; set; } = false;

    /// <summary>Menu: courier payout rows (payout pending). Off = hidden from the menu; the typed commands still work.</summary>
    public bool Payouts { get; set; } = false;

    /// <summary>Menu: cash drawer rows (drawer). Off = hidden from the menu; the typed commands still work.</summary>
    public bool Drawer { get; set; } = false;

    /// <summary>Menu: label rows (shipping label, business label). Off = hidden from the menu; the typed commands still work.</summary>
    public bool Labels { get; set; } = false;

    /// <summary>A short "listening" message the moment a voice note arrives, so a long transcription is not silent. Off = no extra message (unit tests).</summary>
    public bool VoiceAck { get; set; }

    /// <summary>
    /// Voice, idle seller: a small call first says what KIND of note it is. A chat remark is answered without asking the big rewrite to invent steps; a command goes to the
    /// intent catalog (the model picks an action and fills slots, the engine builds the command, the amount guard still applies); an order or anything unclear goes to the
    /// full rewrite as before. Off in code so existing tests keep their behaviour.
    /// </summary>
    public bool VoiceIntentFirst { get; set; }

    /// <summary>
    /// A message nothing else placed goes to the planner (ConversationEngine.Agent.cs): it plans steps from the seller's own data, the verifier checks them, and they run as typed
    /// messages. Off in code and in appsettings until it has been tried with the real model.
    /// </summary>
    public bool Agent { get; set; }

    /// <summary>Log every message the bot could NOT understand (path, state and the seller's text) so the owner can see which real phrasings fail. The log holds seller text: keep it off if that is not acceptable. Off = nothing logged (unit tests).</summary>
    public bool TurnLog { get; set; }

    /// <summary>Prototype: a sentence that means the same as a taught phrase (found with embeddings, confirmed by the AI) runs the taught command. Off = nothing changes (unit tests).</summary>
    public bool SemanticLearning { get; set; }

    /// <summary>Meaning-based fallback for product and customer names when exact and fuzzy matching find nothing. Off = nothing changes.</summary>
    public bool SemanticMatching { get; set; } = true;

    /// <summary>Public link to the illustrated English/Urdu guide, sent with the Guide command. Empty = no link.</summary>
    public string GuideUrl { get; set; } = "";
}

public sealed class BillingOptions
{
    public const string SectionName = "Billing";

    public bool Enabled { get; set; } = true;
    public int TrialDays { get; set; } = 14;
    /// <summary>The first N sellers (by id) are free with no time limit and never see plans or trial messages. 0 = off.</summary>
    public int FreeSellerLimit { get; set; }
    public decimal BasicPrice { get; set; } = 300;
    public decimal ProPrice { get; set; } = 600;
    /// <summary>JazzCash/Easypaisa number sellers pay the subscription to.</summary>
    public string PaymentNumber { get; set; } = "";
    public string PaymentName { get; set; } = "Order Assistant";
}
