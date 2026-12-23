using System.Globalization;

namespace OrderTrackerBot.Infrastructure.WhatsApp;

/// <summary>
/// Puts an icon on every tappable title (reply buttons, list rows, the list's open button), so none is left plain.
/// Display only: a decorated button carries its real label in the button id, and a list row is answered by its own id.
/// </summary>
internal static class TapIcons
{
    public const string LabelIdPrefix = "lbl:";
    private const string Default = "🔹";

    // Labels that would not fit beside an icon get shorter wording instead of being cut.
    private static readonly Dictionary<string, string> Shorter = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Zaban tabdeel karein"] = "🌐 Zaban badlein",
        ["Setup shuru karein"] = "🚀 Setup karein",
        ["Pehle guide dekhein"] = "📖 Guide dekhein",
        ["1 order, sab items"] = "📦 1 order mein",
        ["add product details"] = "🛍️ Add product",
        ["add product detail"] = "🛍️ Add product",
    };

    // First match wins: the specific words come before the general ones (cancel order before order).
    private static readonly (string Icon, string[] Words)[] Rules =
    {
        ("❌", new[] { "cancel", "nahi", "galti", "band karein", "کینسل", "منسوخ", "نہیں", "بند" }),
        ("✏️", new[] { "edit", "badlein", "update", "ترمیم", "تبدیلی" }),
        ("🌐", new[] { "language", "zaban", "roman urdu", "english", "اردو", "زبان" }),
        ("⏰", new[] { "baad mein", "later", "بعد میں" }),
        ("📖", new[] { "guide", "گائیڈ", "رہنمائی" }),
        ("📋", new[] { "menu", "list", "options", "مینو", "فہرست" }),
        ("➡️", new[] { "next", "agla", "اگلا" }),
        ("🚀", new[] { "setup", "shuru", "start", "سیٹ اپ", "شروع" }),
        ("💰", new[] { "payment", "paid", "unpaid", "cod", "paisa", "payout", "drawer", "profit", "ادائیگی", "پیسے" }),
        ("🧾", new[] { "receipt", "label", "printer", "رسید" }),
        ("📊", new[] { "summary", "hisaab", "report", "audit", "sehat", "net", "days", "din", "rozana", "حساب", "رپورٹ" }),
        ("💸", new[] { "expense", "kharch", "خرچ" }),
        ("🎟️", new[] { "discount", "loyal", "campaign", "ڈسکاؤنٹ" }),
        ("👤", new[] { "customer", "support", "گاہک", "کسٹمر" }),
        ("🛍️", new[] { "product", "catalog", "stock", "scan", "bikne", "پروڈکٹ", "کیٹلاگ", "اسٹاک" }),
        ("📦", new[] { "order", "آرڈر" }),
        ("💬", new[] { "whatsapp", "sms", "reply", "bhejein", "جواب" }),
        ("🏪", new[] { "business", "dukaan", "counter", "walk-in", "کاروبار", "دکان" }),
        ("📁", new[] { "export", "import", "file", "data", "ڈیٹا", "فائل" }),
        ("⭐", new[] { "subscribe", "plan", "پلان" }),
        ("✅", new[] { "yes", "haan", "save", "done", "confirm", "theek", "all", "dono", "sab", "ہاں", "محفوظ" }),
    };

    public static string Decorate(string title, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(title) || HasIcon(title)) return title;
        if (Shorter.TryGetValue(title.Trim(), out var shorter)) return shorter;

        var icon = IconFor(title);
        var room = maxLength - icon.Length - 1;
        if (title.Length <= room) return $"{icon} {title}";
        // The whole wording without an icon reads better than a cut one with it.
        return title.Length <= maxLength ? title : $"{icon} {Shorten(title, room)}";
    }

    /// <summary>At most <paramref name="max"/> UTF-16 units (what WhatsApp counts), cut after a whole word where there is one, never inside an emoji.</summary>
    public static string Shorten(string title, int max)
    {
        if (title.Length <= max) return title;
        var cut = max - 1;
        var space = title.LastIndexOf(' ', cut);
        if (space >= max / 2) cut = space;
        else if (char.IsHighSurrogate(title[cut - 1])) cut--;
        return title[..cut].TrimEnd() + "…";
    }

    /// <summary>Titles for one message's buttons. WhatsApp refuses two equal titles, so labels that would collide stay as they are.</summary>
    public static IReadOnlyList<string> DecorateButtons(IReadOnlyList<string> labels)
    {
        var shown = labels.Select(l => Decorate(l, 20)).ToList();
        return shown.Distinct().Count() == shown.Count ? shown : labels;
    }

    private static string IconFor(string title)
    {
        var text = title.ToLowerInvariant();
        if (text.Trim() == "no") return "❌"; // exact: as a word start it would match "notes"
        foreach (var (icon, words) in Rules)
            if (words.Any(w => ContainsWord(text, w))) return icon;
        return Default;
    }

    // A match must start a word, so "all" is not found inside "walk" and "net" not inside "cabinet".
    private static bool ContainsWord(string text, string word)
    {
        for (var i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + 1, StringComparison.Ordinal))
            if (i == 0 || !char.IsLetter(text[i - 1])) return true;
        return false;
    }

    private static bool HasIcon(string title) =>
        title.EnumerateRunes().Any(r => System.Text.Rune.GetUnicodeCategory(r) == UnicodeCategory.OtherSymbol);
}
