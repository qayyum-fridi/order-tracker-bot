using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Time;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

// A picture the seller labels as an expense, wages or a customer: the caption, or a short text / voice message sent after it, names the type;
// the AI then reads the picture for that type's fields only, and the typed command it builds waits for YES (the voice-confirm mechanism)
// before anything is saved. "order" reads the picture as an order screenshot, "other" saves nothing.
// Several pictures at once: each one arrives as its own message. Unlabelled ones are remembered (up to MaxPendingPictures) and one label covers
// them all; labelled ones add their command to the steps already waiting for the same YES.
public partial class ConversationEngine
{
    private static readonly TimeSpan PictureLabelWindow = TimeSpan.FromHours(2);

    /// <summary>Pictures a single label covers, and steps one YES covers.</summary>
    internal const int MaxPendingPictures = 5;
    private const int MaxPictureSteps = 10;
    /// <summary>One ledger page: the YES list must fit one interactive body (1024 characters), and the reader returns at most this many rows.</summary>
    internal const int MaxLedgerSteps = 15;
    internal const string LedgerSaveLabel = "✅ Haan, save karein";
    internal const string LedgerCancelLabel = "❌ Cancel";

    /// <summary>Remembers an unlabelled picture for the next type word; pictures older than the window are forgotten.</summary>
    private void RememberPicture(SessionContextData ctx, string mediaId)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var ids = ctx.PendingPictureAt is { } at && now - at <= PictureLabelWindow ? ctx.PendingPictureMediaIds ?? new List<string>() : new List<string>();
        ids.Remove(mediaId);
        ids.Add(mediaId);
        ctx.PendingPictureMediaIds = ids.TakeLast(MaxPendingPictures).ToList();
        ctx.PendingPictureAt = now;
        ctx.PendingPictureIsRegister = false;
    }

    private static void ForgetPictures(SessionContextData ctx)
    {
        ctx.PendingPictureMediaIds = null;
        ctx.PendingPictureAt = null;
        ctx.PendingPictureIsRegister = false;
        ctx.PendingPicturePromptId = null;
    }

    /// <summary>A newer picture that the bot answered closes the question about the older ones; one it asked about joins them.</summary>
    private static void ForgetAnsweredPictures(SessionContextData ctx, string mediaId)
    {
        if (ctx.PendingPictureMediaIds?.Contains(mediaId) != true) ForgetPictures(ctx);
    }

    /// <summary>
    /// A message that starts something else instead of answering "what is this picture?": a command that is not a type word, or a 📋 navigation
    /// tap ("📋 Catalog" would otherwise read as the type word "catalog"; no type button carries that icon).
    /// </summary>
    private static bool LeavesPictureQuestion(SessionContextData ctx, string message)
    {
        if (ctx.PendingPictureMediaIds is not { Count: > 0 }) return false;
        var text = message.Trim();
        if (text.StartsWith("📋", StringComparison.Ordinal) || PictureLabels.IsNavigation(text)) return true;
        return !PictureLabels.TryParseReply(text, out _)
            && !PictureTypeChoices.Any(c => c.Label.Equals(text, StringComparison.OrdinalIgnoreCase))
            && CommandParser.TryParse(text) is not null;
    }

    // A remembered picture waits for exactly one thing: the seller's next message saying what it is. Anything else they do ends the wait.
    private static string? PictureWaitKey(SessionContextData ctx) =>
        ctx.PendingPictureMediaIds is { Count: > 0 } ids ? $"{ctx.PendingPictureAt:O}|{string.Join('|', ids)}" : null;

    /// <summary>A button title (it starts with an icon) that is not one of the photo prompt's own: "📋 Catalog" from another message, never the word "catalog".</summary>
    private static bool IsForeignButtonTitle(string message)
    {
        var text = message.Trim();
        if (text.Length == 0 || System.Text.Rune.GetUnicodeCategory(text.EnumerateRunes().First()) != UnicodeCategory.OtherSymbol) return false;
        // "📒 Hisaab" is the ledger button's earlier label: it is still on messages already delivered.
        return !PhotoIdleButtons.Concat(LedgerPhotoButtons).Append("📒 Hisaab").Concat(PictureTypeChoices.Select(c => c.Label))
            .Any(own => ButtonWords(own) == ButtonWords(text));
    }

    /// <summary>Before a text message is read: a foreign button ends the wait at once. Returns what is waiting, for <see cref="EndPictureWaitAsync"/>.</summary>
    private async Task<string?> BeginPictureWaitAsync(Seller seller, string rawMessage, CancellationToken ct)
    {
        if (seller.Session is not { } session || !SessionContextData.IsReadable(session.ContextJson)) return null;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        if (PictureWaitKey(ctx) is not { } key) return null;
        if (!IsForeignButtonTitle(rawMessage ?? "")) return key;
        ForgetPictures(ctx);
        await PersistAsync(session, ctx, ct);
        return null;
    }

    /// <summary>After the message: the same pictures still waiting means it was not their label. A "what do I do?" or an open pick question keeps them.</summary>
    private async Task EndPictureWaitAsync(string fromPhoneNumber, string? waited, string? message, CancellationToken ct)
    {
        if (waited is null || message is not null && CommandParser.IsGuidanceRequest(message)) return;
        var seller = await LoadOrCreateSellerAsync(fromPhoneNumber, ct);
        if (seller.Session is not { } session || session.State == ConversationState.AwaitingClarificationChoice) return;
        var ctx = SessionContextData.FromJson(session.ContextJson);
        if (PictureWaitKey(ctx) != waited) return;
        ForgetPictures(ctx);
        await PersistAsync(session, ctx, ct);
    }

    // "Is ki price 2800 rakhni hai", "Its price should be 2800", "اس کی قیمت 2800 رکھنی ہے": "it" is the picture just sent.
    private static readonly System.Text.RegularExpressions.Regex ItsPrice = new(
        @"^(?:its|is\s*ki|is\s*ka|اس\s*کی|اس\s*کا)\s+(?:price|rate|qeemat|qimat|قیمت|ریٹ|پرائس)\s+(?:(?:is|should\s+be|will\s+be)\s+)?(?<amount>.+?)(?:\s+(?:rakhni|rakhna|rakh|رکھنی|رکھنا|رکھ))?(?:\s+(?:hai|do|dein|ہے|دو|دیں))?\s*[.!۔]*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The caption for a waiting picture when the message is only its price, or null.</summary>
    internal static string? PicturePrice(string message) =>
        IsLabelledPrice(message) ? message.Trim()
        : ItsPrice.Match(message.Trim()) is { Success: true } m && ReadPriceAnswer(m.Groups["amount"].Value) is { } price
            ? "Price " + price.ToString("0.##", CultureInfo.InvariantCulture) : null;

    /// <summary>A type word or a type button's label while a remembered picture waits for it: read by the label handler, never by the turn interpreter.</summary>
    private static bool AnswersPictureLabelQuestion(ConversationSession session, SessionContextData ctx, string message) =>
        ctx.PendingPictureMediaIds is { Count: > 0 }
        && session.State is ConversationState.Idle or ConversationState.AwaitingClarificationChoice
        && (PictureLabels.TryParseReply(message, out _) || PicturePrice(message) is not null || PictureTypeChoices.Any(c => c.Label.Equals(message.Trim(), StringComparison.OrdinalIgnoreCase)));

    /// <summary>True when fresh remembered pictures exist and <paramref name="message"/> is only a type word: they are then read as that type.</summary>
    private async Task<bool> TryHandlePictureLabelAsync(Seller seller, ConversationSession session, SessionContextData ctx, string message, CancellationToken ct)
    {
        if (ctx.PendingPictureMediaIds is not { Count: > 0 } mediaIds) return false;
        if (ctx.PendingPictureAt is not { } at || _clock.GetUtcNow().UtcDateTime - at > PictureLabelWindow)
        {
            ctx.PendingPictureMediaIds = null;
            ctx.PendingPictureAt = null;
            return false;
        }
        // "Price 2400" for the picture just sent: it is a product, and the price goes along as its caption.
        var priceNote = PicturePrice(message) ?? "";
        if (!PictureLabels.TryParseReply(message, out var kind))
        {
            if (priceNote.Length == 0) return false;
            kind = PictureLabels.Products;
        }

        // "Kharcha" for a register page means its خرچ rows; for any other picture it is one bill.
        var kharchaRowsOnly = kind == PictureLabels.Expense && ctx.PendingPictureIsRegister;
        if (kharchaRowsOnly) kind = PictureLabels.Ledger;
        ctx.PendingPictureMediaIds = null;
        ctx.PendingPictureAt = null;
        if (kind == PictureLabels.Other)
        {
            await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.023"), ct);
            return true;
        }
        if (kind != PictureLabels.Order && !CanParkPictureSteps(session, ctx))
        {
            await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.025"), ct);
            return true;
        }

        // An order is read from the newest picture only; the other types read every remembered picture.
        var ids = kind == PictureLabels.Order ? mediaIds.TakeLast(1).ToList() : mediaIds;
        var steps = new List<string>();
        var doubtful = new HashSet<string>();
        var failed = 0;
        _pictureAiDown = false;
        var income = new List<AiLedgerEntry>();
        foreach (var id in ids)
        {
            // A picture already charged when it arrived is not charged again for the tap that labels it.
            _quotaMediaId = id;
            _quotaCtx = ctx;
            if (!TryTakeImageQuota(seller, ctx, id, out var quotaCharged, out var quotaRefusal))
            {
                await ReplyAsync(seller, quotaRefusal!, ct);
                break;
            }
            if (!TryTakeUsage(seller, seller.WhatsAppPhoneNumber, MediaKind.Image, out var decision, out var wait))
            {
                if (quotaCharged) RefundImageQuota(seller, ctx, id);
                await ReplyAsync(seller, UsageLimitText(seller, MediaKind.Image, decision, wait), ct);
                break;
            }
            var media = _media is null ? null : await _media.DownloadAsync(id, ct);
            Trace.SetMedia(id);
            if (media is not null && await PrepareImageAsync(seller, media.Value, askRetake: false, ct) is { } shrunk) media = shrunk;
            if (media is null) { failed++; continue; }
            if (kind == PictureLabels.Order)
            {
                await ApplyPictureLabelAsync(seller, session, ctx, kind, "", media.Value, ct, id);
                return true;
            }
            if (kind == PictureLabels.Ledger)
            {
                var (ledgerSteps, ledgerDoubtful, ledgerIncome) = await ReadLedgerStepsAsync(seller, "", media.Value, ct);
                if (!kharchaRowsOnly) income.AddRange(ledgerIncome);
                if (ledgerSteps.Count > 0) { steps.AddRange(ledgerSteps); doubtful.UnionWith(ledgerDoubtful); }
                else if (kharchaRowsOnly || ledgerIncome.Count == 0) failed++;
                continue;
            }
            var (step, stepDoubtful) = await ReadPictureStepAsync(seller, kind, priceNote, media.Value, ct);
            if (step is null) failed++; else { steps.Add(step); doubtful.UnionWith(stepDoubtful); }
        }
        await ShowLedgerIncomeAsync(seller, income, ct);
        await ParkPictureStepsAsync(seller, session, ctx, kind, steps, failed, ct, doubtful);
        return true;
    }

    /// <summary>One labelled picture (its caption named the type): read it and add the result to the steps waiting for YES.</summary>
    /// <returns>True when the picture was read for a type that needs a reading and nothing usable came out of it.</returns>
    private async Task<bool> ApplyPictureLabelAsync(Seller seller, ConversationSession session, SessionContextData ctx, string kind, string note,
        (byte[] Bytes, string MimeType) media, CancellationToken ct, string? mediaId = null)
    {
        // Register (roznamcha) reading is off for MVP: a ledger label, typed or tapped, saves and reads nothing.
        if (kind == PictureLabels.Ledger && !_features.LedgerOcr)
        {
            await RefusePictureAsync(seller, ctx, MessageTemplates.Get("ledger.off"), ct);
            return true;
        }
        if (kind == PictureLabels.Other)
        {
            await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.023"), ct);
            return false;
        }

        if (kind == PictureLabels.Order)
        {
            ResetFlowContext(ctx);
            SetState(session, ConversationState.Idle);
            var catalog = await LoadCatalogAsync(seller, ct);
            var analysis = await _ai.AnalyzeImageAsync(AiContext(seller, catalog), new AiImageInput(media.Bytes, media.MimeType, string.IsNullOrWhiteSpace(note) ? "order" : note), ct);
            if (analysis.Receipt is { Amount: > 0 } receipt) await StartReceiptMatchAsync(seller, session, ctx, receipt, ct);
            else if (analysis.Order is null && analysis.AiUnavailable) await ReportPictureAiDownAsync(seller, ct);
            else if (LooksLikeRegisterPage(analysis))
            {
                // Many unrelated rows and no customer: this is a ledger page, not one order. Nothing is saved; the seller picks what to read.
                await AskLedgerPictureAsync(seller, ctx, mediaId ?? "", ct, offerOrder: false);
            }
            else await HandleAnalysisAsync(seller, session, ctx, analysis, catalog, fromScreenshot: true, ct);
            return false;
        }

        // Parking replaces the state: only from idle (or from a wait that earlier pictures made), so a half-finished order draft is never dropped by a photo.
        if (!CanParkPictureSteps(session, ctx))
        {
            await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.025"), ct);
            return false;
        }

        if (kind == PictureLabels.Ledger)
        {
            var (ledgerSteps, ledgerDoubtful, ledgerIncome) = await ReadLedgerStepsAsync(seller, note, media, ct);
            await ShowLedgerIncomeAsync(seller, ledgerIncome, ct);
            var nothingRead = ledgerSteps.Count == 0 && ledgerIncome.Count == 0;
            await ParkPictureStepsAsync(seller, session, ctx, kind, ledgerSteps, nothingRead ? 1 : 0, ct, ledgerDoubtful);
            return nothingRead;
        }

        var (step, doubtful) = await ReadPictureStepAsync(seller, kind, note, media, ct);
        // A captioned product photo ("Add product") opens the same multi-page window as the tap, so the next pages of the menu read as products
        // instead of falling through to order text. A tap already set it; do not reset its page count.
        if (kind == PictureLabels.Products && step is not null && ctx.PendingPhotoKind is null)
        {
            ctx.PendingPhotoKind = kind;
            ctx.PendingPhotoAt = _clock.GetUtcNow().UtcDateTime;
            ctx.PendingPhotoPages = 1;
        }
        await ParkPictureStepsAsync(seller, session, ctx, kind, step is null ? new List<string>() : new List<string> { step }, step is null ? 1 : 0, ct, doubtful);
        return step is null;
    }

    /// <summary>
    /// Shrinks an oversized picture before the paid vision call. A blurry or dark one is not sent: the seller is asked once for a clearer photo (null result).
    /// Without a preprocessor the picture goes on unchanged.
    /// </summary>
    private async Task<(byte[] Bytes, string MimeType)?> PrepareImageAsync(Seller seller, (byte[] Bytes, string MimeType) media, bool askRetake, CancellationToken ct)
    {
        if (_images is null) return media;
        var prepared = _images.Prepare(media.Bytes, media.MimeType);
        if (prepared.Problem == Abstractions.ImageProblem.None) return (prepared.Bytes, prepared.MimeType);
        if (askRetake) await ReplyAsync(seller, MessageTemplates.Get(prepared.Problem == Abstractions.ImageProblem.TooDark ? "photo.retake.dark" : "photo.retake.blur"), ct);
        return null;
    }

    /// <summary>A picture read as an order that is really a register page: the reader said so, or it found many item rows and no customer name, phone or address in any of its orders.</summary>
    internal static bool LooksLikeRegisterPage(AiMessageAnalysis analysis)
    {
        if (analysis.LooksLikeLedger) return IsLedgerSized(analysis.LedgerRows);
        var orders = analysis.AdditionalOrders.Prepend(analysis.Order).OfType<AiOrderDraft>().ToList();
        return orders.Any(o => o.Items.Count > MaxItemsWithoutCustomer)
            && orders.All(o => string.IsNullOrWhiteSpace(o.CustomerName) && string.IsNullOrWhiteSpace(o.Phone) && string.IsNullOrWhiteSpace(o.Address));
    }

    private const int MaxItemsWithoutCustomer = 3;

    /// <summary>A register has several entries. A reader that counted fewer was looking at a product or a box, whatever it flagged; no count = the flag stands.</summary>
    internal static bool IsLedgerSized(int? rows) => rows is null or >= MinLedgerRows;
    internal const int MinLedgerRows = 4;

    private static bool CanParkPictureSteps(ConversationSession session, SessionContextData ctx) =>
        session.State == ConversationState.Idle
        || (session.State == ConversationState.AwaitingVoiceConfirmation && ctx.PendingVoiceFromPicture && ctx.PendingVoiceSteps is { Count: > 0 });

    private async Task<(string? Step, HashSet<string> Doubtful)> ReadPictureStepAsync(Seller seller, string kind, string note, (byte[] Bytes, string MimeType) media, CancellationToken ct)
    {
        if (kind == PictureLabels.Products) await ChargeHeavyReadAsync(seller, ct);
        var reading = await _ai.ReadPictureAsync(kind, new AiImageInput(media.Bytes, media.MimeType, string.IsNullOrWhiteSpace(note) ? null : note), ct);
        if (reading is null) NotePictureAiDown(seller);
        else if (kind == PictureLabels.Products) await ApplyAliasesToReadingAsync(seller, reading, ct);
        return (BuildPictureStep(kind, reading, note), DoubtfulPictureLines(kind, reading));
    }

    /// <summary>Set when a picture read of this message got no answer from the AI, as opposed to an answer with nothing usable in it.</summary>
    private bool _pictureAiDown;

    private void NotePictureAiDown(Seller seller)
    {
        _pictureAiDown = true;
        RefundUnreadPicture(seller);
    }

    /// <summary>The picture reader is unavailable: the seller is told so, the founder hears about it, and nothing stays charged for the picture.</summary>
    private async Task ReportPictureAiDownAsync(Seller seller, CancellationToken ct)
    {
        NotePictureAiDown(seller);
        if (_issues is not null)
            await _issues.ReportAsync(Abstractions.IssueCodes.OpenAiAnalysisFailed, seller.WhatsAppPhoneNumber, "picture read unavailable", null, ct);
        await ReplyAsync(seller, MessageTemplates.Get("media.011"), ct);
    }

    /// <summary>A picture that read as nothing under another type is tried as a ledger page (one extra read, only after a failure). True when rows were found and parked behind YES.</summary>
    private async Task<bool> TryReadAsLedgerAsync(Seller seller, ConversationSession session, SessionContextData ctx, (byte[] Bytes, string MimeType) media, CancellationToken ct)
    {
        var (steps, doubtful, income) = await ReadLedgerStepsAsync(seller, "", media, ct);
        if (steps.Count == 0) return false;
        await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.039"), ct);
        await ShowLedgerIncomeAsync(seller, income, ct);
        await ParkPictureStepsAsync(seller, session, ctx, PictureLabels.Ledger, steps, 0, ct, doubtful);
        return true;
    }

    /// <summary>
    /// A ledger page: one dated expense command per row of its money-out column, behind one YES. A row an earlier save already holds
    /// (same day, amount and note) is left out, so the same page sent twice is not booked twice.
    /// </summary>
    private async Task<(List<string> Steps, HashSet<string> Doubtful, List<AiLedgerEntry> Income)> ReadLedgerStepsAsync(Seller seller, string note, (byte[] Bytes, string MimeType) media, CancellationToken ct)
    {
        if (_features.VoiceAck) await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.037"), ct);
        await ChargeHeavyReadAsync(seller, ct);
        var reading = await _ai.ReadPictureAsync(PictureLabels.Ledger, new AiImageInput(media.Bytes, media.MimeType, string.IsNullOrWhiteSpace(note) ? null : note), ct);
        if (reading is null) NotePictureAiDown(seller);
        var skipped = new List<string>();
        var rows = BuildLedgerSteps(reading, DateTime.UtcNow, skipped);
        // A row left out for its date is named, never dropped silently.
        if (skipped.Count > 0)
            await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.041", skipped.Count, ExpenseDates.MaxDaysBack, string.Join("\n", skipped.Take(8).Select(x => "• " + x))), ct);
        var steps = new List<string>();
        var doubtful = new HashSet<string>();
        foreach (var (step, isDoubtful) in rows)
        {
            if (await LedgerRowAlreadySavedAsync(seller, step, ct)) continue;
            steps.Add(step);
            if (isDoubtful) doubtful.Add(step);
        }
        var income = (reading?.Entries ?? new List<AiLedgerEntry>()).Where(e => e.Income && e.Amount is > 0).Take(MaxLedgerSteps).ToList();
        return (steps, doubtful, income);
    }

    /// <summary>The page's آمدن rows, as their own message before the YES. They are shown only: sales are recorded from orders, so none is saved.</summary>
    private async Task ShowLedgerIncomeAsync(Seller seller, IReadOnlyList<AiLedgerEntry> income, CancellationToken ct)
    {
        if (income.Count == 0) return;
        var lines = string.Join("\n", income.Select(e => $"• {Formatters.Money(e.Amount!.Value)} {LedgerNote(e.Note)}".TrimEnd()));
        await ReplyAsync(seller, MessageTemplates.Get("photo.ledger.income", lines, Formatters.Money(income.Sum(e => e.Amount!.Value))), ct);
    }

    private async Task<bool> LedgerRowAlreadySavedAsync(Seller seller, string step, CancellationToken ct)
    {
        var cmd = CommandParser.TryParse(step);
        if (cmd is not { Kind: CommandKind.Expense, Amount: { } amount } || !ExpenseDates.TryResolve(cmd.Text2, DateTime.UtcNow, out var day)) return false;
        var start = ExpenseDates.NoonUtc(day).AddHours(-12);
        var end = start.AddDays(1);
        var text = string.IsNullOrWhiteSpace(cmd.Text) ? null : cmd.Text.Trim();
        return await _db.Expenses.AsNoTracking().AnyAsync(x => x.SellerId == seller.Id && x.CreatedAt >= start && x.CreatedAt < end && x.Amount == amount && x.Note == text, ct);
    }

    /// <summary>
    /// The expense commands of a ledger reading's money-out rows ("expense 500 chai on 28/11/2026"), each with whether it needs a second look.
    /// A row with a blank date cell takes the page's header date, or today (marked) when the page shows none. A row without a readable amount,
    /// or whose own written date is impossible, is left out.
    /// </summary>
    internal static List<(string Step, bool Doubtful)> BuildLedgerSteps(AiPictureReading? reading, DateTime utcNow, List<string>? skipped = null)
    {
        var steps = new List<(string, bool)>();
        var pageHasDate = ExpenseDates.TryResolve(reading?.PageDate, utcNow, out var pageDay);
        if (!pageHasDate) pageDay = SellerClock.LocalToday(null, utcNow);
        var guessed = RepeatedGuessNotes(reading);
        foreach (var entry in reading?.Entries ?? new List<AiLedgerEntry>())
        {
            if (entry.Income || entry.Amount is not { } amount || amount <= 0) continue;
            // A blank date cell takes the page date, or today when the page shows none (the list states that date once, so rows are not marked for it).
            var day = pageDay;
            if (!string.IsNullOrWhiteSpace(entry.Date) && !ExpenseDates.TryResolve(entry.Date, utcNow, out day))
            {
                skipped?.Add($"{amount.ToString("0.##", CultureInfo.InvariantCulture)} {CleanPictureText(entry.Note, 40)} ({entry.Date.Trim()[..Math.Min(entry.Date.Trim().Length, 20)]})".Replace("  ", " "));
                continue;
            }
            var name = LedgerNote(entry.Note);
            if (guessed.Contains(name)) name = "";
            var step = $"expense {amount.ToString("0.##", CultureInfo.InvariantCulture)} {name} on {day:dd/MM/yyyy}".Replace("  ", " ");
            if (CommandParser.TryParse(step) is not { Kind: CommandKind.Expense, Text2: not null }) continue;
            // Doubtful: the reader was unsure of the row, or could not make out its name (the seller must look at it before YES).
            steps.Add((step, entry.Confidence is < DoubtfulConfidence || name.Length == 0));
            if (steps.Count == MaxLedgerSteps) break;
        }
        return steps;
    }

    /// <summary>
    /// One note on 3+ money-out rows and on at least half of them is the reader repeating a guess for lines it could not read, not three identical lines:
    /// such a note is dropped from every row (the amounts stay), so it is never saved as a name.
    /// </summary>
    private static HashSet<string> RepeatedGuessNotes(AiPictureReading? reading)
    {
        var notes = (reading?.Entries ?? new List<AiLedgerEntry>()).Where(e => !e.Income && e.Amount is > 0)
            .Select(e => LedgerNote(e.Note)).Where(n => n.Length > 0).ToList();
        var total = (reading?.Entries ?? new List<AiLedgerEntry>()).Count(e => !e.Income && e.Amount is > 0);
        return notes.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() >= 3 && g.Count() * 2 >= total)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Below this the reader was not sure of a row: the list shows it with a mark. Display only; YES is still needed for every row.</summary>
    internal const double DoubtfulConfidence = 0.75;

    /// <summary>The product lines (as <see cref="BuildPictureStep"/> writes them) the reader was unsure of.</summary>
    internal static HashSet<string> DoubtfulPictureLines(string kind, AiPictureReading? reading) =>
        kind != PictureLabels.Products || reading is null
            ? new HashSet<string>()
            : reading.Products.Where(p => p.Confidence is < DoubtfulConfidence && ProductPictureLine(p) is not null).Select(p => ProductPictureLine(p)!).ToHashSet();

    // A row "name" that is only a serial: "1", "آئٹم 12", "item 3", "No. 4", "پہلا", "dosra". Ledger pages have a serial column the reader takes for names.
    private static readonly Regex SerialName = new(
        @"^(?:(?:آئٹم|item|no|sr|sno|number|نمبر|سیریل)\.?\s*)?\d+$"
        + @"|^(?:پہلا|دوسرا|تیسرا|چوتھا|پانچواں|چھٹا|ساتواں|آٹھواں|نواں|دسواں|pehla|pahla|dosra|doosra|teesra|tisra|chautha|panchwa|panchwan|chhata|chhatta|satwa|satwan|athwa|athwan|nawan|nawa|daswan|daswa)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// A picture nobody labelled is shown as a price list only when its rows have different, real names. A ledger / cash-book page has many rows
    /// but the reader cannot read the names, so it repeats one guess ("چائے" on every row) or takes the serial column ("آئٹم 1", "پہلا", "دوسرا") for names;
    /// such a list is not shown for YES.
    /// </summary>
    internal static bool IsRealPriceList(AiPictureReading? reading)
    {
        var names = reading?.Products.Where(p => p.Price is not null).Select(p => CleanPictureText(p.Name, 60).ToLowerInvariant())
            .Where(n => n.Length > 0).ToList() ?? new List<string>();
        var real = names.Where(n => !SerialName.IsMatch(n)).Distinct().Count();
        return names.Count > 0 && real * 2 > names.Count;
    }

    private static string? ProductPictureLine(AiPictureProduct p)
    {
        if (p.Price is null || CleanPictureText(p.Name, 60).Length < 2) return null;
        return $"{CleanPictureText(p.Name, 60)} - {p.Price.Value.ToString("0.##", CultureInfo.InvariantCulture)}"
               + (p.Cost is { } productCost ? $", cost {productCost.ToString("0.##", CultureInfo.InvariantCulture)}" : "")
               + (CleanPictureText(p.Category, 40) is { Length: >= 2 } productCategory ? $", category {productCategory}" : "");
    }

    /// <summary>Marks doubtful lines (❓) and lines naming a product the seller already has ("(update)": its price will change), so both are seen before YES. Returns whether any mark was added.</summary>
    private async Task<(string Text, bool Marked)> MarkProductLinesAsync(Seller seller, string shown, HashSet<string> doubtful, CancellationToken ct)
    {
        var marked = false;
        var lines = new List<string>();
        foreach (var line in shown.Split('\n'))
        {
            var text = line;
            var body = line.TrimStart('•', ' ');
            if (doubtful.Contains(body)) { text = "❓ " + text.TrimStart(); marked = true; }
            if (CommandParser.TryParseProductLine(body, out ProductLine? parsed))
            {
                // Same resolution as the save: an existing listing is repriced ("(update)"); an ambiguous one is skipped by the save, so it is marked doubtful.
                var (_, _, existing, ambiguous) = await ResolveListingAsync(seller, parsed!, ct);
                if (existing is not null) { text += " (update)"; marked = true; }
                else if (ambiguous && !text.StartsWith("❓")) { text = "❓ " + text.TrimStart(); marked = true; }
            }
            lines.Add(text);
        }
        return (string.Join("\n", lines), marked);
    }

    /// <summary>Parks the commands read from pictures behind one YES (joining those already waiting from earlier pictures), or says what could not be read.</summary>
    private async Task ParkPictureStepsAsync(Seller seller, ConversationSession session, SessionContextData ctx, string kind, List<string> steps, int failed, CancellationToken ct, HashSet<string>? doubtful = null)
    {
        if (steps.Count == 0)
        {
            // The reader gave no answer at all (network, key, limit): that says nothing about the photo, so it is not called unclear.
            if (failed > 0 && _pictureAiDown) await ReportPictureAiDownAsync(seller, ct);
            else if (failed > 0) await ReplyAsync(seller, MessageTemplates.Get("voice-confirm.022", PictureExample(kind)), ct);
            return;
        }

        // A small expense from a seller who has confirmed these every time is saved without the tap (see ExpenseConfirmTrustedAsync); the caller runs it after the turn.
        if (kind == PictureLabels.Expense && steps.Count == 1 && failed == 0 && session.State == ConversationState.Idle
            && CommandParser.TryParse(steps[0]) is { Kind: CommandKind.Expense, Amount: > 0 } expense && expense.Amount <= AutoExpenseMax
            && await ExpenseConfirmTrustedAsync(seller, ct))
        {
            _autoRunStep = steps[0];
            return;
        }

        var waiting = session.State == ConversationState.AwaitingVoiceConfirmation && ctx.PendingVoiceFromPicture ? ctx.PendingVoiceSteps ?? new List<string>() : new List<string>();
        var all = waiting.Concat(steps.Where(s => !waiting.Contains(s))).Take(kind == PictureLabels.Ledger ? MaxLedgerSteps : MaxPictureSteps).ToList();

        ctx.PendingVoiceSteps = all;
        ctx.PendingVoiceFromPicture = true;
        ctx.PendingVoiceYesLabel = kind == PictureLabels.Ledger ? LedgerSaveLabel : YesButtonLabel(all);
        ctx.PendingVoiceParkedAt = DateTime.UtcNow;
        ctx.PendingVoiceSentAt = _sentAtUtc;
        ctx.PendingVoiceLogId = await NewestActionLogIdAsync(seller.Id, ct);
        SetState(session, ConversationState.AwaitingVoiceConfirmation);
        var shown = all.Count == 1 ? all[0] : "\n" + string.Join("\n", all.Select(s => $"• {s}"));
        var marked = false;
        if (kind == PictureLabels.Ledger) (shown, marked) = LedgerListText(all, doubtful ?? new HashSet<string>(), DateTime.UtcNow);
        if (kind == PictureLabels.Products) (shown, marked) = await MarkProductLinesAsync(seller, shown, doubtful ?? new HashSet<string>(), ct);
        var text = MessageTemplates.Get("media.002", MessageTemplates.Get("voice-confirm.021", kind, shown));
        if (failed > 0) text = MessageTemplates.Get("voice-confirm.027", failed) + "\n" + text;
        // What the reports need for an exact result, said where the seller is already looking at the products.
        if (kind == PictureLabels.Products) text += "\n\n" + MessageTemplates.Get("voice-confirm.035", Industry(seller).CostLine, Industry(seller).MainName);
        // Every picture read is a machine reading: names, phones and prices can be wrong, so the list is checked before YES.
        text += "\n\n" + MessageTemplates.Get("photo.006");
        if (marked) text += "\n" + MessageTemplates.Get("photo.007");
        await _sender.SendButtonsMessageAsync(seller.WhatsAppPhoneNumber, text, new[] { ctx.PendingVoiceYesLabel, kind == PictureLabels.Ledger ? LedgerCancelLabel : NoButtonLabel }, ct);
    }

    /// <summary>
    /// The ledger rows the seller checks before YES: one line per row ("• پرنٹ — Rs.40"), the date once at the top (a row with another date keeps its own),
    /// a ❓ only on the unclear rows, and the total at the bottom. The saved command is unchanged; this is the list only.
    /// </summary>
    internal static (string Text, bool Marked) LedgerListText(IReadOnlyList<string> steps, HashSet<string> doubtful, DateTime utcNow)
    {
        var rows = steps.Select(s => (Cmd: CommandParser.TryParse(s), Doubtful: doubtful.Contains(s)))
            .Where(r => r.Cmd is { Kind: CommandKind.Expense, Amount: not null })
            .Select(r => (Amount: r.Cmd!.Amount!.Value, Name: CleanPictureText(r.Cmd.Text, 40), Day: ExpenseDates.TryResolve(r.Cmd.Text2, utcNow, out var d) ? d : (DateTime?)null, r.Doubtful))
            .ToList();
        if (rows.Count == 0) return (string.Join("\n", steps.Select(s => "• " + s)), false);
        var header = rows.Where(r => r.Day is not null).GroupBy(r => r.Day).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key
                     ?? SellerClock.LocalToday(null, utcNow);
        var lines = rows.Select(r =>
        {
            // The Urdu name is wrapped in RTL isolates so the number and "Rs." never reorder around it.
            var name = r.Name.Length == 0 ? MessageTemplates.Get("photo.ledger.noname") : "\u2067" + r.Name + "\u2069";
            var day = r.Day is { } rd && rd != header ? $" ({rd:dd/MM})" : "";
            return $"{(r.Doubtful ? "❓" : "•")} {name} — {Formatters.Money(r.Amount)}{day}";
        });
        var total = rows.Sum(r => r.Amount);
        var text = "\n" + MessageTemplates.Get("photo.ledger.date", header.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)) + "\n"
                   + string.Join("\n", lines) + "\n" + MessageTemplates.Get("photo.ledger.total", Formatters.Money(total), rows.Count);
        return (text, rows.Any(r => r.Doubtful));
    }

    private static string PictureExample(string kind) => kind switch
    {
        PictureLabels.Expense => "expense 500 packaging",
        PictureLabels.Wages => "wages Ali 5000",
        PictureLabels.Ledger => "expense 500 chai on 28/11",
        PictureLabels.Products => $"{SellerIndustry.Current.SimpleProductName} - 3500, cost 2400",
        _ => "customer add Sara, Model Town Lahore, 03001234567",
    };

    // A ledger note the reader could not read ("[غیر واضح]") or filled with a generic placeholder ("آئٹم", "item") says nothing: it is left blank, never saved as a name.
    private static readonly Regex NoNote = new(@"^(?:غیر واضح|آئٹم|ائٹم|items?|unclear|illegible|unknown)$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string LedgerNote(string? note)
    {
        var cleaned = CleanPictureText(note, 40);
        return NoNote.IsMatch(cleaned) ? "" : cleaned;
    }

    private static readonly Regex NotWordChars = new(@"[^\p{L}\p{N} .'-]+", RegexOptions.Compiled);

    private static string CleanPictureText(string? text, int max)
    {
        var cleaned = NotWordChars.Replace(text ?? "", " ").Trim();
        cleaned = Regex.Replace(cleaned, @"\s+", " ");
        return cleaned.Length > max ? cleaned[..max].Trim() : cleaned;
    }

    /// <summary>
    /// The typed command for what was read, or null when a needed field is missing or the command does not parse as the expected kind. Plain code: the model
    /// only supplied the fields. The seller sees the command and says YES before it runs.
    /// </summary>
    internal static string? BuildPictureStep(string kind, AiPictureReading? reading, string note)
    {
        if (reading is null) return null;
        string? step;
        CommandKind expected;
        switch (kind)
        {
            case PictureLabels.Expense:
                if (reading.Amount is not { } amount || amount <= 0) return null;
                step = $"expense {amount.ToString("0.##", CultureInfo.InvariantCulture)} {CleanPictureText(reading.Note ?? note, 40)}".Trim();
                expected = CommandKind.Expense;
                break;
            case PictureLabels.Wages:
                var worker = CleanPictureText(reading.Name, 40);
                if (worker.Length < 2 || reading.Amount is not { } pay || pay <= 0) return null;
                step = $"wages {worker} {pay.ToString("0.##", CultureInfo.InvariantCulture)}";
                expected = CommandKind.Wage;
                break;
            case PictureLabels.Products:
                // One product per line ("Lawn Suit - 3500, cost 2400"); a line the product parser would not accept is left out, so the rest still go in together.
                var lines = reading.Products
                    .Select(ProductPictureLine).OfType<string>()
                    // Asked of the product-line parser, not the command parser: "Chai - 150" alone is also how an expense is typed.
                    .Where(l => CommandParser.TryParseProductLine(l, out ProductLine? _))
                    .Take(60).ToList();
                if (lines.Count == 0) return null;
                step = string.Join("\n", lines);
                if (lines.Count == 1 && CommandParser.TryParse(step)?.Kind != CommandKind.AddProduct) step = "add product: " + step;
                expected = lines.Count == 1 ? CommandKind.AddProduct : CommandKind.AddProductsBulk;
                break;
            case PictureLabels.Customer:
                var name = CleanPictureText(reading.Name, 40);
                if (name.Length < 2) return null;
                var phone = Regex.Replace(reading.Phone ?? "", @"\D", "");
                var parts = new List<string> { name };
                var place = string.Join(" ", new[] { reading.Address, reading.City }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => CleanPictureText(p, 60)));
                if (place.Length > 0) parts.Add(place);
                if (IsPlausiblePhone(phone)) parts.Add(phone);
                step = "customer add " + string.Join(", ", parts);
                expected = CommandKind.CustomerAdd;
                break;
            default:
                return null;
        }
        return CommandParser.TryParse(step)?.Kind == expected ? step : null;
    }
}
