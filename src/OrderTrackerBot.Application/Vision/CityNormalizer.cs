using System.Text.RegularExpressions;

namespace OrderTrackerBot.Application.Vision;

/// <summary>Pakistani city names as sellers write them (spelling variants, common short forms, Urdu script) mapped to one canonical name.</summary>
public static class CityNormalizer
{
    private static readonly (string Canonical, string[] Aliases)[] Cities =
    {
        ("Lahore", new[] { "lahore", "lhr", "lahor", "lhore", "لاہور", "لاهور" }),
        ("Karachi", new[] { "karachi", "krachi", "khi", "کراچی" }),
        ("Faisalabad", new[] { "faisalabad", "fsd", "faislabad", "lyallpur", "فیصل آباد", "فیصل‌آباد" }),
        ("Rawalpindi", new[] { "rawalpindi", "rwp", "pindi", "rawalpndi", "راولپنڈی" }),
        ("Islamabad", new[] { "islamabad", "isb", "اسلام آباد", "اسلام‌آباد" }),
        ("Sargodha", new[] { "sargodha", "sargoda", "sgd", "سرگودھا" }),
        ("Multan", new[] { "multan", "multn", "ملتان" }),
        ("Gujranwala", new[] { "gujranwala", "gujrawala", "grw", "گوجرانوالہ" }),
        ("Gujrat", new[] { "gujrat", "گجرات" }),
        ("Peshawar", new[] { "peshawar", "psh", "پشاور" }),
        ("Hyderabad", new[] { "hyderabad", "hyd", "حیدرآباد" }),
        ("Quetta", new[] { "quetta", "کوئٹہ" }),
        ("Sialkot", new[] { "sialkot", "skt", "سیالکوٹ" }),
        ("Bahawalpur", new[] { "bahawalpur", "بہاولپور" }),
        ("Sukkur", new[] { "sukkur", "سکھر" }),
        ("Larkana", new[] { "larkana", "لاڑکانہ" }),
        ("Sheikhupura", new[] { "sheikhupura", "shaikhupura", "شیخوپورہ" }),
        ("Okara", new[] { "okara", "اوکاڑہ" }),
    };

    private static readonly Regex Separators = new(@"[\s,.\-/()،]+", RegexOptions.CultureInvariant);

    /// <summary>The canonical city for a spelling or short form; the trimmed input when it is not a known city; null when empty.</summary>
    public static string? Normalize(string? raw)
    {
        var key = Key(raw);
        if (key.Length == 0) return null;
        foreach (var (canonical, aliases) in Cities)
            if (aliases.Any(a => a == key)) return canonical;
        return raw!.Trim();
    }

    /// <summary>The first known city named in free text such as an address ("House 4, Gulberg, Lhr"). Null when none is named.</summary>
    public static string? FindIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var key = Key(text);
        var words = Separators.Split(key).ToHashSet();
        foreach (var (canonical, aliases) in Cities)
            foreach (var alias in aliases)
                if (alias.Contains(' ') || alias.Contains('‌') ? key.Contains(alias) : words.Contains(alias))
                    return canonical;
        return null;
    }

    private static string Key(string? s) => (s ?? "").Trim().ToLowerInvariant();
}
