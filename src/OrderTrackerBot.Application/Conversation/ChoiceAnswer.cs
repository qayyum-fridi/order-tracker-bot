namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// Reads the answer to a "1 or 2" question the way a seller may write it: "1", "1.", "1️⃣", Urdu digits "١" / "۱", "pehla", "doosra", "option 2".
/// Exact answers only: a longer sentence is never read as 1 or 2.
/// </summary>
internal static class ChoiceAnswer
{
    private static readonly Dictionary<string, int> Words = new(StringComparer.Ordinal)
    {
        ["1"] = 1, ["ek"] = 1, ["one"] = 1, ["first"] = 1, ["pehla"] = 1, ["pehli"] = 1, ["pahla"] = 1, ["pehla wala"] = 1, ["پہلا"] = 1, ["پہلی"] = 1, ["ایک"] = 1,
        ["2"] = 2, ["do"] = 2, ["two"] = 2, ["second"] = 2, ["doosra"] = 2, ["dusra"] = 2, ["doosri"] = 2, ["dusri"] = 2, ["doosra wala"] = 2, ["دوسرا"] = 2, ["دوسری"] = 2, ["دو"] = 2,
    };

    /// <summary>1 or 2, or null when the message is not exactly one of the two answers.</summary>
    public static int? Parse(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var chars = new List<char>();
        foreach (var c in message.Trim())
        {
            if (c is '️' or '⃣') continue; // keycap emoji: "1️⃣" is "1" + variation selector + combining keycap
            chars.Add(c is >= '٠' and <= '٩' ? (char)('0' + (c - '٠')) : c is >= '۰' and <= '۹' ? (char)('0' + (c - '۰')) : char.ToLowerInvariant(c));
        }
        var text = string.Concat(chars).Trim(' ', '.', ',', '!', '?', ')', '(', ':', '-', '،', '۔', '؟', '#');
        foreach (var prefix in new[] { "option ", "number ", "no. ", "no " })
            if (text.StartsWith(prefix, StringComparison.Ordinal)) { text = text[prefix.Length..].Trim(); break; }
        return Words.TryGetValue(text, out var n) ? n : null;
    }
}
