namespace OrderTrackerBot.Application.Formatting;

public static class Lang
{
    public const string RomanUrdu = "roman_urdu";
    public const string English = "english";
    public const string UrduScript = "urdu_script";

    public static readonly string[] ButtonLabels = { "Roman Urdu", "English", "اردو" };

    public static string Resolve(string raw)
    {
        var text = raw.Trim().ToLowerInvariant();
        if (text.Contains("اردو") || text.Contains("urdu script")) return UrduScript;
        if (text.Contains("english")) return English;
        return RomanUrdu;
    }

    // Words that may surround a language name without changing which one was named.
    private static readonly string[] Filler = { "please", "plz", "language", "zaban", "mein", "me", "زبان", "میں" };

    /// <summary>
    /// A seller's answer to the language question: a button, its number, or a clearly named language. Anything else (two languages, "not english",
    /// a greeting) is false, so the question is asked again instead of guessing.
    /// </summary>
    public static bool TryResolve(string raw, out string language)
    {
        var words = new string(raw.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Filler.Contains(w));
        language = string.Join(' ', words) switch
        {
            "roman urdu" or "roman" or "رومن اردو" or "1" => RomanUrdu,
            "english" or "انگلش" or "انگریزی" or "2" => English,
            "urdu" or "urdu script" or "اردو" or "3" => UrduScript,
            _ => ""
        };
        return language.Length > 0;
    }

    public static string Normalize(string? stored) => stored switch
    {
        UrduScript => UrduScript,
        English => English,
        _ => RomanUrdu
    };
}
