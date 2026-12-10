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
    public static bool SaysNo(string message) => Negation.IsMatch(FieldAbsent.Replace(NotKnown.Replace(message, " "), " "));

    /// <summary>True when the step names a money or order-state word, or parses to a risky command.</summary>
    public static bool IsRiskyStep(string step) =>
        RiskyWord.IsMatch(step) || CommandParser.TryParse(step) is { } command && RiskyCommands.Contains(command.Kind);
}
