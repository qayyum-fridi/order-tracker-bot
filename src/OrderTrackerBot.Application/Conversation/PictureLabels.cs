using System.Text.RegularExpressions;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// The word that tells the bot what a picture is: expense, wages, customer, order or other. It comes as the picture's caption, or as the next
/// short text or voice message ("yeh expense hai"). Plain word lists, no AI: the model only reads the picture once the type is known.
/// </summary>
public static class PictureLabels
{
    public const string Expense = "expense";
    public const string Wages = "wages";
    public const string Customer = "customer";
    public const string Order = "order";
    public const string Other = "other";
    public const string Products = "products";
    public const string Ledger = "ledger";

    private static readonly Dictionary<string, string> Words = new(StringComparer.OrdinalIgnoreCase)
    {
        ["expense"] = Expense, ["expenses"] = Expense, ["kharcha"] = Expense, ["kharch"] = Expense, ["خرچ"] = Expense, ["خرچہ"] = Expense, ["bill"] = Expense,
        ["wage"] = Wages, ["wages"] = Wages, ["salary"] = Wages, ["salaries"] = Wages, ["tankhwah"] = Wages, ["tankhah"] = Wages, ["tankwa"] = Wages, ["dihari"] = Wages, ["تنخواہ"] = Wages,
        ["customer"] = Customer, ["client"] = Customer, ["gahak"] = Customer, ["گاہک"] = Customer, ["کسٹمر"] = Customer, ["خریدار"] = Customer,
        ["order"] = Order, ["orders"] = Order, ["آرڈر"] = Order,
        ["other"] = Other, ["misc"] = Other, ["baqi"] = Other, ["دیگر"] = Other, ["cancel"] = Other,
        ["product"] = Products, ["products"] = Products, ["catalog"] = Products, ["catalogue"] = Products, ["pricelist"] = Products, ["ratelist"] = Products,
        ["saman"] = Products, ["maal"] = Products, ["پروڈکٹ"] = Products, ["پروڈکٹس"] = Products, ["سامان"] = Products,
        ["ledger"] = Ledger, ["register"] = Ledger, ["roznamcha"] = Ledger, ["rozname"] = Ledger, ["hisaab"] = Ledger, ["hisab"] = Ledger, ["khata"] = Ledger, ["cashbook"] = Ledger,
        ["روزنامچہ"] = Ledger, ["حساب"] = Ledger, ["کھاتہ"] = Ledger,
    };

    // Words that open a screen when typed alone. As an answer to "what is this picture?" they leave the question ("catalog" shows the catalog, it never
    // reads the picture as a product list). As a picture's caption they keep their type.
    private static readonly HashSet<string> Navigation = new(StringComparer.OrdinalIgnoreCase) { "catalog", "catalogue", "orders", "menu", "help" };

    /// <summary>"orders" alone is not a command of its own (the AI places it), yet it never answers what a picture is.</summary>
    public static bool IsNavigation(string message) => Tokens(message) is [var only] && Navigation.Contains(only);

    // Filler around the label word: "yeh expense hai", "mark as wages", "this is a customer".
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "yeh", "ye", "this", "is", "it", "isay", "ise", "ek", "a", "an", "as", "mark", "marked", "hai", "hain", "ka", "ki", "ke", "karo", "kar", "do", "label", "type",
        "picture", "pic", "photo", "tasveer", "ko", "add", "save", "read", "karein", "karen", "naya", "mein", "یہ", "ہے", "ہیں", "ایک", "کا", "کی", "کے",
    };

    private static string[] Tokens(string text) =>
        Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(t => t.Length > 0).ToArray();

    /// <summary>A short reply that is only the label ("expense", "yeh wages hai", "mark as customer"). Anything with another word or a number is not a label.</summary>
    public static bool TryParseReply(string? message, out string kind)
    {
        kind = "";
        if (string.IsNullOrWhiteSpace(message)) return false;
        var tokens = Tokens(message);
        if (tokens.Length is 0 or > 6) return false;
        if (IsNavigation(message)) return false;
        var rest = tokens.Where(t => !Filler.Contains(t)).ToArray();
        // Several words count only when every one names the same type ("Hisaab / register").
        if (rest.Length == 0 || !Words.TryGetValue(rest[0], out var found)
            || !rest.All(t => Words.TryGetValue(t, out var other) && other == found)) return false;
        kind = found;
        return true;
    }

    /// <summary>A caption that starts with the label ("expense", "wages Ali", "kharcha petrol 500"); <paramref name="note"/> is what follows it.</summary>
    public static bool TryParseCaption(string? caption, out string kind, out string note)
    {
        kind = ""; note = "";
        if (string.IsNullOrWhiteSpace(caption)) return false;
        if (TryParseReply(caption, out kind)) return true;
        var parts = caption.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !Words.TryGetValue(parts[0].Trim(':', ',', '-'), out var found)) return false;
        kind = found;
        note = parts.Length > 1 ? parts[1].Trim() : "";
        if (note.Length > 120) note = note[..120];
        return true;
    }
}
