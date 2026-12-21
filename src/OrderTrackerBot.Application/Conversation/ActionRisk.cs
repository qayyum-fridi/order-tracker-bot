using System.Text.RegularExpressions;
using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// One list of actions that change money or order state. Voice steps use it to decide whether a YES is needed before they run,
/// and the voice rewrite gate uses it to decide whether a refused rewrite may be offered as choices.
/// </summary>
public static class ActionRisk
{
    public static readonly IReadOnlySet<CommandKind> RiskyCommands = new HashSet<CommandKind>
    {
        // Basic operations (mark one order shipped or paid, advance, counter sale, customer phone or address fix) are NOT here:
        // they run straight away from voice, so the daily work never waits for a YES.
        CommandKind.MarkAllPendingShipped, CommandKind.FuzzyStatusUpdate, CommandKind.CancelOrder,
        CommandKind.DeleteProduct, CommandKind.DeleteCustomer, CommandKind.EditProduct, CommandKind.PriceTiers,
        CommandKind.OrderDeliveryCharge, CommandKind.OrderCourierFee, CommandKind.SupplierSet, CommandKind.Broadcast,
        CommandKind.CashDrawer, CommandKind.CashMovement, CommandKind.Payout, CommandKind.ExpenseEdit, CommandKind.ExpenseDelete, CommandKind.CounterReturn,
        CommandKind.StaffRemove, CommandKind.OrderTaxWithheld
    };

    // Money-changing words only. A step that is not a parsed command (e.g. "price 5000") still counts as risky when it names one of these.
    private static readonly Regex RiskyWord = new(
        @"\b(price|rate|delivery|discount|cancel|edit|returned|remove)\b",
        RegexOptions.IgnoreCase);

    /// <summary>Commands whose whole text is the instruction, so a "nahi" / "mat" / "galat" in it means the seller took it back. Not free-text ones (broadcast, names, delivery "nahi").</summary>
    public static readonly IReadOnlySet<CommandKind> RetractionSensitive = new HashSet<CommandKind>
    {
        CommandKind.MarkStatus, CommandKind.MarkAllPendingShipped, CommandKind.CancelOrder, CommandKind.OrderPayment
    };

    private static readonly Regex Retraction = new(
        @"(?<![\p{L}\p{N}])(?:nahi|nahin|nhi|nai|mat|galat|sorry|wrong|dont|don't|not)(?![\p{L}\p{N}])|نہیں|مت|غلط",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True when the message parses to a retraction-sensitive command but also says the seller took it back ("mark 5 shipped, nahi sorry").</summary>
    public static bool IsRetractedCommand(string message) =>
        CommandParser.TryParse(message) is { } command && RetractionSensitive.Contains(command.Kind) && Retraction.IsMatch(message);

    // Whole words only, Urdu script included ("مت" is inside "قیمت"). Not "nai" (also "new": "nai frock") and not "sorry" (a polite opener).
    private static readonly Regex Negation = new(
        @"(?<![\p{L}\p{N}])(?:nahi|nahin|nhi|mat|galat|wrong|dont|don't|not|نہیں|مت|غلط)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // "I don't know / remember it" ("khareed abhi yaad nahi") says a detail is missing, not that the request is taken back.
    private static readonly Regex NotKnown = new(
        @"(?<![\p{L}\p{N}])(?:(?:yaad|pata|maloom|malum|یاد|پتا|پتہ|معلوم)\s+(?:nahi|nahin|nhi|نہیں)|(?:nahi|nahin|nhi|نہیں)\s+(?:yaad|pata|maloom|malum|یاد|پتا|پتہ|معلوم))(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // "number nahi hai", "phone nahi", "ابھی نمبر نہیں": a data field is absent, the action itself is not refused. The negation must close the
    // clause (optionally "hai"), so "number nahi badalna" / "address mat badlo" still count as a refusal.
    private static readonly Regex FieldAbsent = new(
        @"(?<![\p{L}\p{N}])(?:number|nmbr|nambar|no|phone|phn|mobile|contact|address|adress|pata|email|mail|naam|name|نمبر|فون|موبائل|ایڈریس|پتہ|پتا|نام|ای میل)"
        + @"(?:\s+(?:abhi|ka|ki|ke|to|bhi|mere\s+paas|معلوم|ابھی|کا|کی|کے|تو|بھی))*\s+(?:nahi|nahin|nhi|نہیں)(?:\s+(?:hai|hain|he|ہے|ہیں))?(?=\s*(?:$|[,.;\n،۔!?]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>True when one clause names the cost and says it is not known or remembered ("khareed abhi yaad nahi", "cost pata nahi").</summary>
    public static bool SaysCostUnknown(string message) =>
        message.Split(',', '.', ';', '\n', '،', '۔').Any(clause => NotKnown.IsMatch(clause) && Agent.PlanVerifier.CostWords.IsMatch(clause));

    /// <summary>
    /// True when the message says no / don't / wrong anywhere. An action the model read from such a message may be the opposite of what was meant
    /// ("frock 5 aur nahi aayi"), so a write that would run without a YES asks first. "Yaad / pata / maloom nahi" alone does not count.
    /// </summary>
    public static bool SaysNo(string message) =>
        Negation.IsMatch(NameCorrection.Replace(NumberCorrection.Replace(FieldAbsent.Replace(NotKnown.Replace(message, " "), " "), " "), " "));

    private const string Gap = @"[\s,.…،]";

    private static string NumberToken() =>
        @"(?:\d+(?:[.,]\d+)*|" + string.Join("|", SpokenNumbers.NumberWords.OrderByDescending(w => w.Length).Select(Regex.Escape)) + ")";

    // A word that makes a number an amount of money ("saintees sau", "do hazar"): a corrected price still asks first.
    private const string MoneyWord = @"(?:sau|saw|hazar|hazaar|hajar|lakh|lac|crore|karod|hundred|thousand)(?![\p{L}\p{N}])";

    // Quantities only: one or two digits, or a small number word, never followed by "sau" / "hazar".
    private static string QuantityToken() =>
        @"(?:\d{1,2}(?!\d)|" + string.Join("|", SpokenNumbers.NumberWords.OrderByDescending(w => w.Length).Select(Regex.Escape)) + ")";

    // "ek nahi do shirt", "ek shirt... nahi ek": a "nahi" between two quantities corrects a count, it does not refuse the action.
    // Only the "nahi" is removed, so a chain ("ek shirt nahi ek nahi do") is read as corrections throughout. A corrected price ("1200 nahi 1500",
    // "saintees sau nahi paintees sau") is not exempt: those still ask for YES with the repaired figures.
    private static readonly Regex NumberCorrection = new(
        @"(?<=(?<![\p{L}\p{N}])" + QuantityToken() + @"(?![\p{L}\p{N}])(?:" + Gap + @"+(?!" + MoneyWord + @")\p{L}+){0,2}" + Gap + @"*)(?:nahi|nahin|nhi|نہیں)"
        + @"(?=" + Gap + @"+" + QuantityToken() + @"(?![\p{L}\p{N}])(?!" + Gap + @"+" + MoneyWord + @"))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // The same pairs, read out for the confirmation card ("ek" -> "do shirt"). Lookahead only, so a chain ("ek nahi do nahi teen") gives every pair.
    private static readonly Regex CorrectionPair = new(
        @"(?<![\p{L}\p{N}])(?=(?<from>" + NumberToken() + @")(?![\p{L}\p{N}])(?<noun>(?:" + Gap + @"+\p{L}+){0,2})" + Gap + @"*(?:nahi|nahin|nhi|نہیں)" + Gap
        + @"+(?<to>" + NumberToken() + @")(?![\p{L}\p{N}])(?:" + Gap + @"+(?!(?:nahi|nahin|nhi)(?![\p{L}\p{N}]))(?<item>\p{L}+))?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>The values the seller took back and what replaced them ("ek shirt nahi, do shirt" gives "ek shirt" and "do shirt").</summary>
    public static IReadOnlyList<(string From, string To)> SelfCorrections(string message) =>
        CorrectionPair.Matches(NotKnown.Replace(message, " ")).Select(m => (
            (m.Groups["from"].Value + m.Groups["noun"].Value).Trim(' ', ',', '.', '…', '،'),
            (m.Groups["to"].Value + (m.Groups["item"].Success ? " " + m.Groups["item"].Value : "")).Trim())).ToList();

    // "order 4 cancel mat karna": an explicit "do not" paired with a cancel word. The order is left alone and the seller is told so (no question, no Cancel tap).
    private static readonly Regex DoNot = new(
        @"(?<![\p{L}\p{N}])(?:mat|nahi|nahin|nhi)\s+(?:karna|karo|karein|kijiye|kijiyega|kariye|kro|krna|karni)(?![\p{L}\p{N}])|مت\s+کر|نہیں\s+کر",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CancelWord = new(
        @"(?<![\p{L}\p{N}])(?:cancel|radd|rad)(?![\p{L}\p{N}])|کینسل|منسوخ|رد\s+کر",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>True for "order chaar cancel mat karna": a cancel word with an explicit "mat / nahi karna" after it.</summary>
    public static bool IsNegatedCancel(string message) => DoNot.IsMatch(message) && CancelWord.IsMatch(message);

    // "Ali nahi Usman": two capitalised names around "nahi" (case-sensitive, so a lower-case "frock nahi aayi" is still a refusal).
    private static readonly Regex NameCorrection = new(
        @"(?<=(?<![\p{L}\p{N}])\p{Lu}\p{L}+" + Gap + @"+)(?i:nahi|nahin|nhi)(?=" + Gap + @"+\p{Lu}\p{L}+)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Voice-only: a status change (shipped, delivered, paid, advance) or a customer edit (phone, address, name, city). A misheard order number
    /// would change the wrong order, so these always wait for YES when they come from a voice note.
    /// </summary>
    public static readonly IReadOnlySet<CommandKind> VoiceConfirmCommands = new HashSet<CommandKind>
    {
        CommandKind.MarkStatus, CommandKind.FuzzyStatusUpdate, CommandKind.OrderPayment, CommandKind.CustomerUpdate
    };

    /// <summary>True when the step names a money or order-state word, parses to a risky command, or is a voice-confirm command.</summary>
    public static bool IsRiskyStep(string step) =>
        RiskyWord.IsMatch(step)
        || CommandParser.TryParse(step) is { } command && (RiskyCommands.Contains(command.Kind) || VoiceConfirmCommands.Contains(command.Kind));
}
