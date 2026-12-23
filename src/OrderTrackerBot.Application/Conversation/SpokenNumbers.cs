using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// Reads amounts out of a voice transcript whether the speech model wrote them as digits ("3500") or as words ("teen hazar paanch sau",
/// "three thousand five hundred", "تین ہزار پانچ سو"). Used to check that an AI rewrite of a voice note neither loses nor invents an amount.
/// It is a safety check, not a translator: an unknown number word simply means "no amount found", and the caller then fails safe.
/// </summary>
public static class SpokenNumbers
{
    public const long MinAmount = 100;
    public const long MaxAmount = 999_999;

    private static readonly Dictionary<string, decimal> Words = BuildWords();
    private static readonly Dictionary<string, long> Multipliers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sau"] = 100, ["so"] = 100, ["sou"] = 100, ["hundred"] = 100, ["سو"] = 100,
        ["hazar"] = 1_000, ["hazaar"] = 1_000, ["hajar"] = 1_000, ["hajaar"] = 1_000, ["hazzar"] = 1_000, ["thousand"] = 1_000, ["ہزار"] = 1_000,
        ["lakh"] = 100_000, ["lac"] = 100_000, ["lakhs"] = 100_000, ["lakkh"] = 100_000, ["لاکھ"] = 100_000
    };

    private static Dictionary<string, decimal> BuildWords()
    {
        var map = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        void Add(decimal value, params string[] spellings) { foreach (var s in spellings) map[s] = value; }

        // English
        string[] english = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen",
            "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen" };
        for (var i = 0; i < english.Length; i++) Add(i, english[i]);
        string[] englishTens = { "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety" };
        for (var i = 0; i < englishTens.Length; i++) Add((i + 2) * 10, englishTens[i]);

        // Roman Urdu 0-99 (spellings vary; the common ones)
        Add(0, "sifar", "sifr");
        Add(1, "ek", "aik", "yakum", "yekam", "یکم"); Add(2, "do"); Add(3, "teen"); Add(4, "char", "chaar"); Add(5, "paanch", "panch", "panj"); Add(6, "chhe", "chay", "chhay", "che", "chah");
        Add(7, "saat"); Add(8, "aath", "ath"); Add(9, "nau"); Add(10, "das");
        Add(11, "gyarah", "gyara"); Add(12, "barah", "bara"); Add(13, "terah", "tera"); Add(14, "chaudah", "chaudha"); Add(15, "pandrah", "pandra");
        Add(16, "solah", "sola"); Add(17, "satrah", "satra"); Add(18, "atharah", "athara"); Add(19, "unnees", "unnis", "unees");
        Add(20, "bees"); Add(21, "ikkees", "ikees"); Add(22, "baees", "bais"); Add(23, "teis", "tayees", "teyis"); Add(24, "chaubees", "chobees");
        Add(25, "pachees", "pachchis", "pacheess"); Add(26, "chhabbees", "chabbees"); Add(27, "sattaees", "sataees"); Add(28, "attaees", "athaees"); Add(29, "untees", "unatees");
        Add(30, "tees", "tis"); Add(31, "ikatees", "iktees"); Add(32, "battees"); Add(33, "taintees", "tentees"); Add(34, "chauntees"); Add(35, "paintees", "pentees", "paintis", "pentis", "پینتیس", "پنتیس");
        Add(36, "chhattees", "chattees"); Add(37, "saintees"); Add(38, "artees"); Add(39, "unchalees");
        Add(40, "chalees", "chalis"); Add(41, "iktalees"); Add(42, "bayalees"); Add(43, "taintalees", "tentalees"); Add(44, "chawalees"); Add(45, "paintalees", "pentalees");
        Add(46, "chhiyalees"); Add(47, "saintalees"); Add(48, "artalees"); Add(49, "unchaas");
        Add(50, "pachaas", "pachas", "pachas"); Add(51, "ikyawan"); Add(52, "bawan"); Add(53, "tirpan"); Add(54, "chauwan"); Add(55, "pachpan"); Add(56, "chhappan");
        Add(57, "sattawan"); Add(58, "atthawan"); Add(59, "unsath");
        Add(60, "saath", "sath"); Add(61, "iksath"); Add(62, "basath"); Add(63, "tirsath"); Add(64, "chausath"); Add(65, "painsath"); Add(66, "chhiyasath");
        Add(67, "sarsath"); Add(68, "arsath"); Add(69, "unhattar");
        Add(70, "sattar"); Add(71, "ikhattar"); Add(72, "bahattar"); Add(73, "tihattar"); Add(74, "chauhattar"); Add(75, "pachhattar"); Add(76, "chhihattar");
        Add(77, "satattar"); Add(78, "athattar"); Add(79, "unasi");
        Add(80, "assi"); Add(81, "ikyasi"); Add(82, "bayasi"); Add(83, "tirasi"); Add(84, "chaurasi"); Add(85, "pachasi"); Add(86, "chhiyasi"); Add(87, "sattasi");
        Add(88, "atthasi"); Add(89, "nawasi");
        Add(90, "nabbe"); Add(91, "ikyanwe"); Add(92, "bayanwe"); Add(93, "tiranwe"); Add(94, "chauranwe"); Add(95, "pachanwe"); Add(96, "chhiyanwe");
        Add(97, "sattanwe"); Add(98, "atthanwe"); Add(99, "ninnanwe", "ninyanwe");

        // Punjabi spellings that differ from Roman Urdu ("dass hazaar", "atth sau", "vee hazaar"). "saath"/"sath" stay 60; "satt" is 7.
        Add(1, "ikk"); Add(2, "dho"); Add(3, "tinn", "tin"); Add(7, "satt"); Add(8, "atth"); Add(10, "dass"); Add(20, "vee", "veeh", "vih"); Add(40, "chali");

        // More spellings the speech model and Punjabi speakers produce. Only forms that cannot be another number or an everyday word.
        Add(1, "ik"); Add(5, "paanj", "panjj"); Add(6, "chheh", "chhey"); Add(10, "dus", "duss"); Add(12, "baarah"); Add(20, "bis");

        // "one and a half / two and a half": dedh sau = 150, dhai hazar = 2500
        Add(1.5m, "dedh", "derh", "derh", "dedah"); Add(2.5m, "dhai", "dhaai", "adhai", "arhai", "ardhai", "اڑھائی", "اڑہائی", "اڑائی");

        // Urdu script 0-10 and the round tens
        Add(0, "صفر"); Add(1, "ایک"); Add(2, "دو"); Add(3, "تین"); Add(4, "چار"); Add(5, "پانچ"); Add(6, "چھ"); Add(7, "سات"); Add(8, "آٹھ"); Add(9, "نو"); Add(10, "دس"); Add(10, "دیس");
        Add(20, "بیس"); Add(30, "تیس"); Add(40, "چالیس"); Add(50, "پچاس"); Add(60, "ساٹھ"); Add(70, "ستر"); Add(80, "اسی"); Add(90, "نوے");
        Add(1.5m, "ڈیڑھ"); Add(2.5m, "ڈھائی");

        // Urdu script 11-99 (the unit-and-ten words: "بائیس سو" = 2,200). Without them an amount in Urdu script was not read at all.
        string[] urdu11To99 =
        {
            "گیارہ", "بارہ", "تیرہ", "چودہ", "پندرہ", "سولہ", "سترہ", "اٹھارہ", "انیس",                                   // 11-19
            "اکیس", "بائیس", "تئیس", "چوبیس", "پچیس", "چھبیس", "ستائیس", "اٹھائیس", "انتیس",                              // 21-29
            "اکتیس", "بتیس", "تینتیس", "چونتیس", "پینتیس", "چھتیس", "سینتیس", "اڑتیس", "انتالیس",                          // 31-39
            "اکتالیس", "بیالیس", "تینتالیس", "چوالیس", "پینتالیس", "چھیالیس", "سینتالیس", "اڑتالیس", "انچاس",              // 41-49
            "اکاون", "باون", "ترپن", "چون", "پچپن", "چھپن", "ستاون", "اٹھاون", "انسٹھ",                                    // 51-59
            "اکسٹھ", "باسٹھ", "تریسٹھ", "چونسٹھ", "پینسٹھ", "چھیاسٹھ", "سڑسٹھ", "اڑسٹھ", "انہتر",                          // 61-69
            "اکہتر", "بہتر", "تہتر", "چوہتر", "پچھتر", "چھہتر", "ستتر", "اٹھہتر", "اناسی",                                 // 71-79
            "اکیاسی", "بیاسی", "تراسی", "چوراسی", "پچاسی", "چھیاسی", "ستاسی", "اٹھاسی", "نواسی",                           // 81-89
            "اکانوے", "بانوے", "ترانوے", "چورانوے", "پچانوے", "چھیانوے", "ستانوے", "اٹھانوے", "ننانوے"                    // 91-99
        };
        for (var i = 0; i < urdu11To99.Length; i++)
        {
            var tens = i < 9 ? 10 : (i / 9 + 1) * 10;
            var value = i < 9 ? 11 + i : tens + (i % 9) + 1;
            Add(value, urdu11To99[i]);
        }
        // "بہتر" (better) and "چون" (since) are everyday words: reading them as 72 / 54 would invent counts, so those two stay unknown (fail safe).
        map.Remove("بہتر"); map.Remove("چون");
        return map;
    }

    public static bool IsMultiplier(string word) => Multipliers.ContainsKey(word);
    public static bool IsNumberWord(string word) => Words.ContainsKey(word) || FractionWords.ContainsKey(word);

    /// <summary>
    /// The digits of a phone-like sequence said or written in the message: digit characters plus single-digit words ("zero teen zero zero ek" = "03001"),
    /// in order. Words that are not single digits are skipped. Used only to check that a number the model returned was really said.
    /// </summary>
    public static string SpokenDigits(string text)
    {
        var sb = new System.Text.StringBuilder();
        var afterDigit = false;
        foreach (var raw in System.Text.RegularExpressions.Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{Nd}]+"))
        {
            if (raw.Length == 0) continue;
            if (raw.All(char.IsDigit)) { sb.Append(raw); afterDigit = raw.Length == 1; continue; }
            if (Words.TryGetValue(raw, out var value) && value is >= 0 and <= 9) { sb.Append((int)value); afterDigit = true; continue; }
            // A phone said as "zero teen sau" is 0300: "<digit> sau" is that digit and two zeros.
            if (afterDigit && Multipliers.TryGetValue(raw, out var mult) && mult == 100) sb.Append("00");
            afterDigit = false;
        }
        return sb.ToString();
    }

    // Typed groups: "0333-9876543, 1 suit" ends at the 11th digit (the 1 is a quantity), and "2, 0333-9876543" starts at 0333.
    private static bool StartsPhone(string group) => group.Length >= 4 && group.StartsWith("03", StringComparison.Ordinal);
    private static bool IsWholePhone(System.Text.StringBuilder run) => run.Length == 11 && run[0] == '0' && run[1] == '3' || run.Length == 12 && run[0] == '9' && run[1] == '2';

    /// <summary>
    /// The one phone number dictated digit by digit ("zero teen do ek, paanch paanch paanch, saat saat, aath aath", "double"/"triple" repeat,
    /// "teen sau" is 300): its digits, or null when the text holds no such run or more than one. A mobile is 10 to 12 digits.
    /// </summary>
    public static string? DictatedPhone(string text)
    {
        var runs = new List<string>();
        var run = new System.Text.StringBuilder();
        var afterDigit = false;
        var repeat = 1;
        void Flush() { if (run.Length >= 10 && run.Length <= 12) runs.Add(run.ToString()); run.Clear(); afterDigit = false; repeat = 1; }
        foreach (var raw in System.Text.RegularExpressions.Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{Nd}]+"))
        {
            if (raw.Length == 0) continue;
            if (raw is "double" or "triple") { repeat = raw == "double" ? 2 : 3; continue; }
            if (raw.All(char.IsDigit)) { if (StartsPhone(raw)) Flush(); run.Append(raw); if (raw.Length < 10 && !IsWholePhone(run)) afterDigit = raw.Length == 1; else Flush(); repeat = 1; continue; }
            if (Words.TryGetValue(raw, out var value) && value is >= 0 and <= 9 && value == decimal.Truncate(value))
            { run.Append(((int)value).ToString()[0], repeat); afterDigit = true; repeat = 1; continue; }
            if (afterDigit && Multipliers.TryGetValue(raw, out var mult) && mult == 100) { run.Append("00"); afterDigit = false; continue; }
            Flush();
        }
        Flush();
        return runs.Count == 1 ? runs[0] : null;
    }

    private static readonly Regex PhoneContext = new(@"(?<![\p{L}\p{N}])(?:phone|mobile|number|nambar|numbar|فون|موبائل|نمبر)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex WordRun = new(@"[\p{L}\p{Nd}]+", RegexOptions.Compiled);

    /// <summary>
    /// A phone dictated digit by digit next to "phone / number / mobile" is written out as digits in the sentence
    /// ("phone zero teen zero zero ek ek ek do do do do" becomes "phone 03001112222"), so the order reader sees one clean number.
    /// Same rules as <see cref="DictatedPhone"/> (one run of 10 to 12 digits, "double" / "triple", "teen sau"); any other text is returned unchanged.
    /// </summary>
    public static string StitchDictatedPhone(string text)
    {
        if (!PhoneContext.IsMatch(text)) return text;
        var runs = new List<(int Start, int End, string Digits)>();
        var run = new System.Text.StringBuilder();
        int start = -1, end = -1, repeat = 1;
        var afterDigit = false;
        void Add(string digits, System.Text.RegularExpressions.Match m)
        {
            if (start < 0) start = m.Index;
            end = m.Index + m.Length;
            run.Append(digits);
        }
        void Flush()
        {
            if (run.Length is >= 10 and <= 12) runs.Add((start, end, run.ToString()));
            run.Clear(); start = -1; end = -1; afterDigit = false; repeat = 1;
        }
        foreach (System.Text.RegularExpressions.Match m in WordRun.Matches(text))
        {
            var raw = m.Value.ToLowerInvariant();
            if (raw is "double" or "triple") { if (start < 0) start = m.Index; repeat = raw == "double" ? 2 : 3; continue; }
            if (raw.All(char.IsDigit)) { if (StartsPhone(raw)) Flush(); Add(raw, m); if (raw.Length < 10 && !IsWholePhone(run)) afterDigit = raw.Length == 1; else Flush(); repeat = 1; continue; }
            if (Words.TryGetValue(raw, out var value) && value is >= 0 and <= 9 && value == decimal.Truncate(value))
            { Add(new string(((int)value).ToString()[0], repeat), m); afterDigit = true; repeat = 1; continue; }
            if (afterDigit && Multipliers.TryGetValue(raw, out var mult) && mult == 100) { Add("00", m); afterDigit = false; continue; }
            Flush();
        }
        Flush();
        return runs.Count == 1 ? text[..runs[0].Start] + runs[0].Digits + text[runs[0].End..] : text;
    }

    // "sadhe teen hazar" = 3,500; "sawa teen hazar" = 3,250; "paune chaar hazar" = 3,750. Spellings vary (saadhe, saṛhay, sāṛhe...).
    // Only the spelling with its diacritics removed is listed: Normalize strips combining marks before tokenising.
    private static readonly Dictionary<string, decimal> FractionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sadhe"] = 0.5m, ["saadhe"] = 0.5m, ["saade"] = 0.5m, ["sade"] = 0.5m, ["saarhe"] = 0.5m, ["sadhay"] = 0.5m, ["saadhay"] = 0.5m, ["sarhay"] = 0.5m, ["sarhe"] = 0.5m, ["sarhey"] = 0.5m,
        ["ساڑھے"] = 0.5m,
        ["sawa"] = 0.25m, ["سوا"] = 0.25m,
        ["paune"] = -0.25m, ["pauney"] = -0.25m, ["پونے"] = -0.25m,
    };
    public static IEnumerable<string> NumberWords => Words.Keys;
    public static IEnumerable<string> MultiplierWords => Multipliers.Keys;

    private static readonly Regex Token = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled);
    private static readonly Regex GroupedDigits = new(@"(?<=\d),(?=\d{3}(?!\d))", RegexOptions.Compiled);

    private static string AsciiDigits(string s) =>
        new(s.Select(c => char.IsDigit(c) ? (char)('0' + (int)char.GetNumericValue(c)) : c).ToArray());

    // "saṛhay" and "sāṛhe" are Latin letters with combining marks, which split a token: drop the marks so every spelling tokenises the same.
    // Only Latin letters are decomposed; Urdu script is left alone, because its hamza and other marks are part of the letters.
    private static string StripMarks(string s) =>
        new(s.SelectMany(c => c < 'ɐ' || c is >= 'Ḁ' and <= 'ỿ'
            ? c.ToString().Normalize(NormalizationForm.FormD).Where(d => d is < '̀' or > 'ͯ')
            : new[] { c }).ToArray());

    // "3.5 hazaar", "3.5k" and "3k" are one amount each, and a word count cannot read the decimal: rewrite them to digits before tokenising.
    // Whole "3 hazar" is left to WordSpans, which already reads it.
    private static readonly Regex DecimalThousand = new(@"(?<![\d.])(\d{1,3})\.(\d{1,2})\s*(?:k|hazar|hazaar|hajar)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WholeK = new(@"(?<![\d.])(\d{1,3})\s*k\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string ExpandThousands(string text)
    {
        text = DecimalThousand.Replace(text, m =>
        {
            var whole = decimal.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var fraction = decimal.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) / (decimal)Math.Pow(10, m.Groups[2].Length);
            return decimal.ToInt64((whole + fraction) * 1000m).ToString(CultureInfo.InvariantCulture);
        });
        return WholeK.Replace(text, m => (long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 1000).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>An amount found in a transcript: its value and the first/last token it covers (token positions, inclusive).</summary>
    public readonly record struct AmountSpan(long Value, int Start, int End);

    // "ke sath hazar" = "with a thousand", not 60,000: a particle right before "sath/saath" means it is the word "with".
    private static readonly HashSet<string> SixtyWords = new(StringComparer.OrdinalIgnoreCase) { "sath", "saath", "ساٹھ" };
    private static readonly HashSet<string> SixtyBlockers = new(StringComparer.OrdinalIgnoreCase)
    {
        "ke", "ki", "ka", "ko", "se", "mein", "me", "par", "pe", "uske", "iske", "unke", "inke", "mere", "tere", "apke", "aapke", "hamare", "humare",
        "us", "is", "un", "in", "hum", "wo", "woh", "ap", "aap", "tum", "sab"
    };

    // Words that say "an id / code / number follows", so a run of single digits is an identifier and not three separate counts.
    private static readonly HashSet<string> IdMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "order", "id", "number", "no", "nambar", "numbar", "account", "code", "tracking", "phone", "mobile", "cnic", "card", "otp", "pin", "receipt", "invoice",
        "آرڈر", "نمبر", "اکاؤنٹ", "کوڈ", "آئی"
    };

    // "410 nahi, 420": the seller took the first amount back.
    private static readonly HashSet<string> RetractionMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "nahi", "nahin", "nahee", "nai", "no", "mat", "matlab", "sorry", "galat", "نہیں", "نہی", "مت", "مطلب", "غلط"
    };

    // "chay sau, tees adad": a comma and then a number with its count word is a count, not the rest of the amount (it would read 680). The tokens
    // have no commas, so a word that is no number is put there to end the amount.
    private static readonly Regex CountAfterComma = new(@"[,،](?=\s*[\p{L}\p{N}]+\s+(?:adad|pieces?|pcs|dana|daane|daanay|jora|jori|joray|jorray|sets?|عدد|پیس|دانے|جوڑے)(?![\p{L}]))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string Normalize(string text) =>
        CountAfterComma.Replace(ExpandThousands(GroupedDigits.Replace(AsciiDigits(StripMarks(text)), "")), " qtybreak ");

    private static List<string> Tokens(string text)
    {
        var words = Token.Matches(Normalize(text)).Select(m => m.Value).ToList();
        // "2 tin ghee": after a number "tin" is the container unit, not the spoken 3 ("tinn" is always 3). A placeholder keeps it out of every number reading.
        for (var i = 1; i < words.Count; i++)
            if (words[i] == "tin" && words[i - 1].All(char.IsDigit)) words[i] = "tin-unit";
        return FuzzyNumberWords(words);
    }

    // Words never corrected by the one-edit match: one letter apart from a number word of another value ("saat" 7 / "saath" 60), or everyday words that sit next to an amount.
    private static readonly HashSet<string> NeverFuzzy = new(StringComparer.OrdinalIgnoreCase)
    {
        "saat", "saath", "sath", "satt", "sati", "sathi", "saathi", "saathy", "sabit", "sirf", "sabse", "bahut", "bohat", "aathwan", "rupay", "rupaye", "rupees", "paise", "paisay",
    };

    /// <summary>
    /// A misspelt number word right beside "sau / hazar / lakh" ("ikhatar hazar") is read as the one number word it is a single letter away from.
    /// Only a Latin word of 5+ letters, only next to a multiplier, and only when every number word one edit away has the same value: a word that could be
    /// two different numbers ("saat" / "saath"), or no number, stays unknown so the note is refused as before.
    /// </summary>
    private static List<string> FuzzyNumberWords(List<string> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            var word = tokens[i];
            if (word.Length < 5 || !word.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z')) continue;
            if (Words.ContainsKey(word) || FractionWords.ContainsKey(word) || Multipliers.ContainsKey(word) || NotAmountWords.Contains(word) || NeverFuzzy.Contains(word)) continue;
            var nextToMultiplier = (i + 1 < tokens.Count && Multipliers.ContainsKey(tokens[i + 1])) || (i > 0 && Multipliers.ContainsKey(tokens[i - 1]));
            if (!nextToMultiplier) continue;
            var lower = word.ToLowerInvariant();
            var near = Words.Where(w => w.Key.Length >= 4 && w.Key.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') && TextDistance.Levenshtein(lower, w.Key) == 1).ToList();
            if (near.Count > 0 && near.Select(w => w.Value).Distinct().Count() == 1) tokens[i] = near[0].Key.ToLowerInvariant();
        }
        return tokens;
    }

    private static List<AmountSpan> DigitSpans(IReadOnlyList<string> tokens)
    {
        var spans = new List<AmountSpan>();
        for (var i = 0; i < tokens.Count; i++)
            if (tokens[i].Length is >= 3 and <= 6 && tokens[i].All(char.IsDigit)
                && long.TryParse(tokens[i], NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= MinAmount)
                spans.Add(new AmountSpan(v, i, i));
        return spans;
    }

    /// <summary>Words that count things: a small number right before one of them is a quantity.</summary>
    private static readonly HashSet<string> CountWords = new(StringComparer.OrdinalIgnoreCase) { "adad", "piece", "pieces", "pcs", "pc", "jorray", "jorre", "jora", "dana", "dane", "عدد" };

    private static List<AmountSpan> WordSpans(IReadOnlyList<string> tokens)
    {
        var spans = new List<AmountSpan>();
        decimal total = 0, current = 0;
        var sawMultiplier = false;
        var sawNumber = false;
        decimal fraction = 0; // "sadhe" / "sawa" / "paune" pending for the next plain number
        var start = -1;
        var last = -1;
        decimal? lastPlain = null; // value of the previous plain number word (not a multiplier), to tell "twenty five" from "do paanch"

        void Flush()
        {
            if (sawMultiplier && sawNumber)
            {
                var value = total + current;
                if (value >= MinAmount && value <= MaxAmount && value == decimal.Truncate(value)) spans.Add(new AmountSpan((long)value, start, last));
            }
            total = 0; current = 0; sawMultiplier = false; sawNumber = false; fraction = 0; lastPlain = null; start = -1;
        }

        // Two plain numbers in a row are separate numbers ("kar do paanch sau" = do, then 500), except English "twenty five".
        void StartsNewNumber(decimal value)
        {
            if (lastPlain is { } prev && !(prev >= 20 && prev < 100 && prev % 10 == 0 && value is >= 1 and < 10)) Flush();
        }

        void Take(int index) { if (start < 0) start = index; last = index; }

        // One amount holds hundreds once: another "N sau" after them is the next amount, even with the comma lost ("paintees sau, saintees sau").
        void EndBeforeAnotherHundred(int numberAt)
        {
            if (current >= 100 && numberAt + 1 < tokens.Count && Multipliers.TryGetValue(tokens[numberAt + 1], out var m) && m == 100) Flush();
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var word = tokens[i];
            if (Multipliers.TryGetValue(word, out var multiplier))
            {
                if (!sawNumber && !sawMultiplier) continue; // a bare "sau" / "hazar" says nothing
                Take(i);
                sawMultiplier = true;
                lastPlain = null;
                var baseValue = current == 0 ? 1 + fraction : current; // "sadhe hazar" alone = 1.5 thousand
                fraction = 0;
                if (multiplier == 100) current = baseValue * 100;
                else { total += baseValue * multiplier; current = 0; }
            }
            else if (FractionWords.TryGetValue(word, out var part))
            {
                EndBeforeAnotherHundred(i + 1);
                Take(i);
                fraction = part;
                sawNumber = true;
            }
            else if (SixtyWords.Contains(word)
                     && !(i + 1 < tokens.Count && Multipliers.ContainsKey(tokens[i + 1]) && !(i > 0 && SixtyBlockers.Contains(tokens[i - 1]))))
            {
                Flush(); // "sath" is 60 only as "sath hazar" and not after "ke/uske/...": otherwise it is the word "with"
            }
            else if (Words.TryGetValue(word, out var value))
            {
                EndBeforeAnotherHundred(i);
                // "sarhay chay sau, tees adad": a number right before a counting word is the count (30 pieces), not the tail of the amount before it (680).
                if (sawMultiplier && i + 1 < tokens.Count && CountWords.Contains(tokens[i + 1])) Flush();
                StartsNewNumber(value);
                Take(i);
                current += value + fraction;
                fraction = 0;
                sawNumber = true;
                lastPlain = value;
            }
            else if (word.All(char.IsDigit) && word.Length <= 3 && decimal.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var digits))
            {
                EndBeforeAnotherHundred(i);
                if (sawMultiplier && i + 1 < tokens.Count && CountWords.Contains(tokens[i + 1])) Flush();
                StartsNewNumber(digits);
                Take(i);
                current += digits;
                sawNumber = true;
                lastPlain = digits;
            }
            else
            {
                Flush();
            }
        }
        Flush();
        return spans;
    }

    /// <summary>Runs of single digits (as words or characters, with "double"/"triple" repeating the next digit): token range plus the digit string.</summary>
    private static List<(int Start, int End, string Digits)> DigitRuns(IReadOnlyList<string> tokens)
    {
        var runs = new List<(int, int, string)>();
        var digits = new System.Text.StringBuilder();
        var start = -1;

        void Flush(int end)
        {
            if (digits.Length > 0) runs.Add((start, end, digits.ToString()));
            digits.Clear();
            start = -1;
        }

        static int? Single(string token) =>
            Words.TryGetValue(token, out var w) && w is >= 0 and <= 9 && w == decimal.Truncate(w) ? (int)w
            : token.Length == 1 && char.IsDigit(token[0]) ? token[0] - '0' : null;

        for (var i = 0; i < tokens.Count; i++)
        {
            var repeat = tokens[i].Equals("double", StringComparison.OrdinalIgnoreCase) ? 2 : tokens[i].Equals("triple", StringComparison.OrdinalIgnoreCase) ? 3 : 1;
            var digitIndex = repeat > 1 ? i + 1 : i;
            if (digitIndex < tokens.Count && Single(tokens[digitIndex]) is { } digit)
            {
                if (start < 0) start = i;
                digits.Append(digit.ToString()[0], repeat);
                i = digitIndex;
            }
            else Flush(i - 1);
        }
        Flush(tokens.Count - 1);
        return runs;
    }

    private static List<AmountSpan> DictatedSpans(IReadOnlyList<string> tokens)
    {
        var spans = new List<AmountSpan>();
        foreach (var (start, end, digits) in DigitRuns(tokens))
        {
            if (digits.Length is < 3 or > 6 || !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var v) || v < MinAmount) continue;
            // "order nau nau nau" is an id; "ek do teen piece" is three separate counts and must not become 123.
            var hasMarker = Enumerable.Range(Math.Max(0, start - 3), start - Math.Max(0, start - 3)).Any(k => IdMarkers.Contains(tokens[k]));
            if (hasMarker) spans.Add(new AmountSpan(v, start, end));
        }
        return spans;
    }

    /// <summary>Amounts (100..999,999) written as 3-6 digit numbers ("3500", "3,500", Urdu digits).</summary>
    public static IReadOnlySet<long> DigitAmounts(string text) => DigitSpans(Tokens(text)).Select(s => s.Value).ToHashSet();

    /// <summary>The one amount said in words, with the text around it; null when there is none or more than one.</summary>
    public static (long Value, string Around)? OnlyWordAmount(string text)
    {
        var tokens = Tokens(text);
        return WordSpans(tokens) is [var span] ? (span.Value, string.Join(" ", tokens.Where((_, i) => i < span.Start || i > span.End))) : null;
    }

    /// <summary>How many times an amount is said, in digits or words.</summary>
    public static int TimesSaid(string text, long amount)
    {
        var tokens = Tokens(text);
        return DigitSpans(tokens).Concat(WordSpans(tokens)).Where(s => s.Value == amount).Select(s => s.Start).Distinct().Count();
    }

    /// <summary>
    /// Amounts spoken in words, e.g. "teen sau" 300, "do hazar paanch sau" 2500, "dhai hazar" 2500, "sadhe teen hazar" 3500,
    /// "three thousand five hundred", "تین ہزار پانچ سو". Only phrases containing sau/hazar/lakh (or hundred/thousand) count,
    /// so everyday words such as "kar do" are never read as a number. "sath/saath" counts as 60 only in "sath hazar" and never after
    /// "ke/uske/..." ("uske sath hazar rupay" = with a thousand rupees).
    /// </summary>
    public static IReadOnlySet<long> WordAmounts(string text) => WordSpans(Tokens(text)).Select(s => s.Value).ToHashSet();

    /// <summary>
    /// The spoken amounts built on a fraction ("sarhay chay sau" 650, "sawa teen hazar" 3250, "dhai sau" 250), each with its words, so the
    /// understanding call can be handed the figure instead of working the fraction out itself.
    /// </summary>
    public static IReadOnlyList<(string Phrase, long Value)> FractionAmounts(string text)
    {
        var tokens = Tokens(text);
        return WordSpans(tokens)
            .Select(s => (Words: tokens.GetRange(s.Start, s.End - s.Start + 1), s.Value))
            .Where(s => s.Words.Any(w => FractionWords.ContainsKey(w) || (Words.TryGetValue(w, out var v) && v != decimal.Truncate(v))))
            .Select(s => (string.Join(" ", s.Words), s.Value))
            .ToList();
    }

    /// <summary>
    /// Ids dictated one digit at a time ("order nau nau nau" = 999, "order one zero five" = 105; "double"/"triple" repeat a digit):
    /// 3-6 digits, and only right after an id word (order, id, number, account, ...), so "ek do teen piece" stays three counts.
    /// These only widen what the seller is taken to have said; they are never required to survive a rewrite. Longer runs are phone/account numbers, never amounts.
    /// </summary>
    public static IReadOnlySet<long> DictatedDigitAmounts(string text) => DictatedSpans(Tokens(text)).Select(s => s.Value).ToHashSet();

    // Everyday words that can sit right before "sau/hazar/lakh" without being a number: "mere paas hazar rupay", "ke hazar".
    private static readonly HashSet<string> NotAmountWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ke", "ki", "ka", "ko", "se", "mein", "me", "par", "pe", "paas", "wale", "wali", "wala", "sath", "saath", "aur", "ya", "bhi", "tak", "kuch",
        // Price and count words said before "sau" / "hazar": "jis ki qeemat sau rupay hai" is 100, not an unknown number word.
        "qeemat", "qimat", "qemat", "قیمت", "price", "rate", "stock", "cost", "rupay", "rupees", "rs", "hai", "hain", "hay", "ہے", "ہیں", "taqreeban", "taqriban", "تقریباً", "kor", "کور", "kareeb", "قریب",
    };

    /// <summary>
    /// Words said right before a multiplier ("sau", "hazar", "lakh") that are neither a number word nor an everyday particle: "ikhattar hazar"
    /// when that spelling is not in the list. Such an amount cannot be read, so a rewrite of the note cannot be checked against it.
    /// Empty when every amount-like word is known.
    /// </summary>
    public static IReadOnlyList<string> UnknownAmountWords(string text)
    {
        var tokens = Tokens(text);
        var unknown = new List<string>();
        for (var i = 1; i < tokens.Count; i++)
        {
            if (!Multipliers.ContainsKey(tokens[i])) continue;
            var word = tokens[i - 1];
            if (word.Length < 3 || word.Any(char.IsDigit) || IsNumberWord(word) || IsMultiplier(word) || NotAmountWords.Contains(word)) continue;
            unknown.Add(word);
        }
        return unknown;
    }

    /// <summary>
    /// Each amount in the text with the words that follow it (up to <paramref name="window"/> words, stopping at the next amount), lower-cased.
    /// The words after an amount say what it is for ("chabbees sau ka ek para" = cost, "paintees sau mein bechna hai" = price).
    /// </summary>
    public static IReadOnlyList<(long Value, IReadOnlyList<string> After)> AmountsWithFollowingWords(string text, int window = 4)
    {
        var tokens = Tokens(text);
        var words = WordSpans(tokens);
        var all = DigitSpans(tokens).Where(d => !words.Any(w => d.Start >= w.Start && d.End <= w.End)).Concat(words).OrderBy(x => x.Start).ToList();
        var result = new List<(long, IReadOnlyList<string>)>();
        for (var i = 0; i < all.Count; i++)
        {
            var limit = i + 1 < all.Count ? all[i + 1].Start : tokens.Count;
            var after = tokens.Skip(all[i].End + 1).Take(Math.Min(window, Math.Max(0, limit - all[i].End - 1))).Select(t => t.ToLowerInvariant()).ToList();
            result.Add((all[i].Value, after));
        }
        return result;
    }

    /// <summary>Every amount in the text, however it was written (digits, number words, or an id dictated digit by digit).</summary>
    public static IReadOnlySet<long> Amounts(string text)
    {
        var tokens = Tokens(text);
        var words = WordSpans(tokens);
        // A digit run inside a spoken amount is part of it: "3 hazar 500" is 3500, not 3500 and 500.
        var all = new HashSet<long>(DigitSpans(tokens).Where(d => !words.Any(w => d.Start >= w.Start && d.End <= w.End)).Select(s => s.Value));
        all.UnionWith(words.Select(s => s.Value));
        all.UnionWith(DictatedSpans(tokens).Select(s => s.Value));
        return all;
    }

    // Words that may stand beside a price that is the whole answer ("nau sau pachaas rupay").
    private static readonly HashSet<string> PriceAnswerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "rs", "pkr", "rupay", "rupaye", "rupees", "ka", "ki", "mein", "me", "hai", "price", "rate", "qeemat", "روپے", "کا", "کی", "میں", "ہے", "قیمت",
    };

    /// <summary>The amount when the text is one spoken or written amount and nothing else ("nau sau pachaas", "paintis sau rupay"); otherwise null.</summary>
    public static long? LoneAmount(string text)
    {
        var tokens = Tokens(text);
        if (tokens.Any(t => !(IsNumberWord(t) || IsMultiplier(t) || PriceAnswerWords.Contains(t) || t.All(char.IsDigit)))) return null;
        return Amounts(text) is { Count: 1 } one ? one.Single() : null;
    }

    /// <summary>
    /// The price in a short spoken or written reply, whatever else is said around it ("اس کی قیمت بارہ سو روپے", "lagbhag barah sau", "ساڑھے چار ہزار"): the one amount the
    /// text holds, or null when it holds none, several, a taken-back one or a number word this reader does not know (the caller then fails safe or asks the AI).
    /// Amounts are composed from their parts (units, hundreds, thousands, "dedh / dhai / sadhe / sawa / paune"), not looked up as whole phrases.
    /// </summary>
    public static decimal? PriceAmount(string text)
    {
        if (RetractedAmounts(text).Count > 0 || NegatedAmounts(text).Count > 0 || UnknownAmountWords(text).Count > 0) return null;
        // A price is one number in one phrase. A list ("Ali, 1 shirt, advance 5000") or a second number is a sentence about something else.
        if (Regex.IsMatch(text, @",(?!\d{3}(?!\d))|\n") || Tokens(text).Count(t => t.All(char.IsDigit)) > 1) return null;
        var all = Amounts(text);
        if (all.Count > 1) return null;
        if (all.Count == 1) return all.Single();
        // A small price said as one word ("pachas rupay"): only in a short reply, and "do" (also "give") needs a currency word beside it.
        var tokens = Tokens(text);
        var numbers = tokens.Where(t => Words.ContainsKey(t)).ToList();
        if (tokens.Count > 5 || numbers.Count != 1 || tokens.Any(Multipliers.ContainsKey)) return null;
        var value = Words[numbers[0]];
        var currency = tokens.Any(t => t is "rupay" or "rupaye" or "rupees" or "rs" or "روپے" or "روپیہ");
        return value > 0 && value < MinAmount && value == decimal.Truncate(value) && (value != 2 || currency) ? value : null;
    }

    /// <summary>How many words after the negation a corrected amount may appear. A correction spoken in words ("char sau bees") may follow a short
    /// story; a correction written as digits must come right after, so an unrelated later number is not mistaken for one.</summary>
    private const int RetractionWordHorizon = 20;
    private const int RetractionDigitHorizon = 5;

    /// <summary>
    /// Amounts the seller took back: an amount followed within five words by "nahi/mat/matlab/sorry/galat" and then, within twenty words (a spoken amount) or five (digits), a different amount
    /// ("char sau das nahi, char sau bees", or with a short story in between: "char sau das tha... nahi... aslam bhai ka phone aaya... char sau bees").
    /// A rewrite may leave these out. A plain "500 nahi chahiye" with no replacement is not a retraction.
    /// </summary>
    public static IReadOnlySet<long> RetractedAmounts(string text)
    {
        var tokens = Tokens(text);
        var wordSpans = WordSpans(tokens).ToList();
        var wordStarts = wordSpans.Select(w => w.Start).ToHashSet();
        var spans = DigitSpans(tokens).Concat(wordSpans).OrderBy(s => s.Start).ToList();
        var retracted = new HashSet<long>();
        foreach (var span in spans)
        {
            var marker = Enumerable.Range(span.End + 1, 5).FirstOrDefault(k => k < tokens.Count && RetractionMarkers.Contains(tokens[k]), -1);
            if (marker < 0) continue;
            if (spans.Any(t => t.Value != span.Value && t.Start > marker && t.Start <= marker + (wordStarts.Contains(t.Start) ? RetractionWordHorizon : RetractionDigitHorizon))) retracted.Add(span.Value);
        }
        return retracted;
    }

    // "mat karna" / "nahi chahiye": the seller does not want this amount.
    private static readonly HashSet<string> NegationMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "mat", "nahi", "nahin", "nahee", "nai", "na", "مت", "نہیں"
    };

    // Words that list amounts together, so one refusal covers them all ("500 ya 600 nahi").
    private static readonly HashSet<string> AmountJoiners = new(StringComparer.OrdinalIgnoreCase) { "aur", "ya", "or", "and", "اور", "یا" };

    /// <summary>
    /// Amounts the seller refused without naming a replacement: "Paanch hazaar mat karna" or "500 nahi chahiye" (a negation within three words after the amount).
    /// With another amount in between, the refusal is that one's ("paintees sau, saintees sau nahi" refuses only 3700), unless the two are joined by aur / ya.
    /// A rewrite must not set one of them. Amounts taken back with a replacement are in <see cref="RetractedAmounts"/> instead.
    /// </summary>
    public static IReadOnlySet<long> NegatedAmounts(string text)
    {
        var tokens = Tokens(text);
        var retracted = RetractedAmounts(text);
        var negated = new HashSet<long>();
        var spans = DigitSpans(tokens).Concat(WordSpans(tokens)).ToList();
        foreach (var span in spans)
        {
            if (retracted.Contains(span.Value)) continue;
            var marker = Enumerable.Range(span.End + 1, 3).FirstOrDefault(k => k < tokens.Count && NegationMarkers.Contains(tokens[k]), -1);
            if (marker < 0) continue;
            var next = spans.Where(t => t.Start > span.End && t.Start < marker).OrderBy(t => t.Start).Select(t => (int?)t.Start).FirstOrDefault();
            if (next is { } start && !(start > span.End + 1 && tokens.Skip(span.End + 1).Take(start - span.End - 1).All(AmountJoiners.Contains))) continue;
            negated.Add(span.Value);
        }
        return negated;
    }

    // Words a seller adds around a spoken pick ("tisre NUMBER wala MERE hai"); none of them changes the number.
    private static readonly HashSet<string> ChoiceFiller = new(StringComparer.OrdinalIgnoreCase)
    {
        "number", "nambar", "numbar", "wala", "wali", "wale", "mere", "meri", "mera", "hai", "hain", "chahiye", "option", "ye", "yeh", "ka", "ki", "ke",
        "bola", "boli", "bole", "tha", "thi", "the", "main", "mein", "ne", "bhi", "sirf",
        "نمبر", "والا", "والی", "والے", "میرے", "میری", "میرا", "ہے", "ہیں", "چاہیے", "یہ",
        "بولا", "بولی", "بولے", "تھا", "تھی", "تھے", "میں", "نے", "بھی", "صرف",
        // "ji number one wala select karte hain / kar do": the polite and the "pick it" words around a pick.
        "ji", "jee", "select", "karte", "karti", "karein", "karen", "karo", "kijiye", "kijiyega", "kar", "please", "plz", "choose", "chunein", "chun", "lo", "lein",
        "جی", "سلیکٹ", "کرتے", "کرتی", "کریں", "کرو", "کیجیے", "کیجئے", "کر", "پلیز", "چنیں", "چنیے", "لو", "لیں",
    };

    // English number words as the speech model writes them in Urdu script ("نمبر ون"). Only read as a pick from a list: in an amount "ون" would be noise.
    private static readonly Dictionary<string, int> ChoiceUrduScriptEnglish = new()
    {
        ["ون"] = 1, ["ٹو"] = 2, ["تھری"] = 3, ["فور"] = 4, ["فائیو"] = 5, ["فائو"] = 5, ["سکس"] = 6, ["سیون"] = 7, ["ایٹ"] = 8, ["نائن"] = 9, ["ٹین"] = 10,
    };

    /// <summary>"ٹو" = 2: an English digit word in Urdu letters. The caller decides whether it stands where a count does.</summary>
    internal static int? EnglishDigitInUrduLetters(string word) => ChoiceUrduScriptEnglish.TryGetValue(word, out var n) ? n : null;

    /// <summary>
    /// The pick from a numbered list the bot showed: "tisre number wala mere hai" = 3, "teen" = 3, "3" = 3, "pehla wala" = 1. Null unless the words are
    /// one pick (1-9) plus filler, so a sentence that names an amount, an order or a product is never read as a choice.
    /// </summary>
    public static int? ChoiceNumber(string text)
    {
        int? pick = null;
        string? previous = null;
        foreach (var token in Tokens(text))
        {
            var before = previous;
            previous = token;
            if (ChoiceFiller.Contains(token)) continue;
            // "kar do" / "کر دو" is "do it", not the number two.
            if ((token is "do" or "دو") && (before is "kar" or "کر" or "karo" or "کرو")) continue;
            int? value =
                ChoiceUrduScriptEnglish.TryGetValue(token, out var english) ? english
                : Ordinals.TryGetValue(token, out var ordinal) ? ordinal
                : int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var digit) ? digit
                : Words.TryGetValue(token, out var word) && word == decimal.Truncate(word) ? (int)word
                : null;
            if (value is null || pick is not null) return null;
            pick = value;
        }
        return pick is >= 1 and <= 9 ? pick : null;
    }

    // "pehla wala" = 1, "doosra" = 2: a choice from a list the bot showed.
    private static readonly Dictionary<string, int> Ordinals = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pehla"] = 1, ["pehli"] = 1, ["پہلا"] = 1, ["پہلی"] = 1,
        ["dusra"] = 2, ["doosra"] = 2, ["dosra"] = 2, ["dusri"] = 2, ["doosri"] = 2, ["dusre"] = 2, ["doosre"] = 2, ["دوسرا"] = 2, ["دوسری"] = 2, ["دوسرے"] = 2,
        ["teesra"] = 3, ["teesri"] = 3, ["teesre"] = 3, ["tisra"] = 3, ["tisri"] = 3, ["tisre"] = 3, ["تیسرا"] = 3, ["تیسری"] = 3, ["تیسرے"] = 3,
        ["chautha"] = 4, ["chauthi"] = 4, ["chauthe"] = 4, ["چوتھا"] = 4, ["چوتھی"] = 4, ["چوتھے"] = 4,
    };

    // Small counts (0-99, as words, digits or ordinals) that are not part of a spoken amount: "teen piece" is 3, "teen hazaar" is not a count.
    private static List<(int Value, int Index)> SmallSpans(IReadOnlyList<string> tokens, IReadOnlyList<AmountSpan> amountSpans)
    {
        var spans = new List<(int, int)>();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (amountSpans.Any(a => i >= a.Start && i <= a.End)) continue;
            var word = tokens[i];
            if (Ordinals.TryGetValue(word, out var ordinal)) spans.Add((ordinal, i));
            else if (word.Length <= 2 && word.All(char.IsDigit) && int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var digits)) spans.Add((digits, i));
            else if (Words.TryGetValue(word, out var value) && value == decimal.Truncate(value) && value is >= 0 and <= 99) spans.Add(((int)value, i));
        }
        return spans;
    }

    /// <summary>The small counts the seller said (see <see cref="SmallSpans"/>), e.g. "teen piece chahiye" = {3}.</summary>
    public static IReadOnlySet<int> SmallCounts(string text)
    {
        var tokens = Tokens(text);
        return SmallSpans(tokens, WordSpans(tokens)).Select(s => s.Value).ToHashSet();
    }

    /// <summary>Counts the seller took back with a replacement ("teen nahi, do"): same rule as <see cref="RetractedAmounts"/>.</summary>
    public static IReadOnlySet<int> RetractedCounts(string text)
    {
        var tokens = Tokens(text);
        var spans = SmallSpans(tokens, WordSpans(tokens));
        var retracted = new HashSet<int>();
        foreach (var span in spans)
        {
            var marker = Enumerable.Range(span.Index + 1, 5).FirstOrDefault(k => k < tokens.Count && RetractionMarkers.Contains(tokens[k]), -1);
            if (marker < 0) continue;
            if (spans.Any(t => t.Value != span.Value && t.Index > marker && t.Index <= marker + RetractionWordHorizon)) retracted.Add(span.Value);
        }
        return retracted;
    }

    /// <summary>Counts refused without a replacement ("teen nahi chahiye"): a negation within three words after the count.</summary>
    public static IReadOnlySet<int> NegatedCounts(string text)
    {
        var tokens = Tokens(text);
        var spans = SmallSpans(tokens, WordSpans(tokens));
        var retracted = RetractedCounts(text);
        var negated = new HashSet<int>();
        foreach (var span in spans)
        {
            if (retracted.Contains(span.Value)) continue;
            if (Enumerable.Range(span.Index + 1, 3).Any(k => k < tokens.Count && NegationMarkers.Contains(tokens[k]))) negated.Add(span.Value);
        }
        return negated;
    }

    /// <summary>The text with the given digit amounts blanked out (used so a retracted amount need not survive a rewrite).</summary>
    public static string RemoveDigitAmounts(string text, IReadOnlySet<long> amounts) =>
        amounts.Aggregate(AsciiDigits(text), (current, a) => Regex.Replace(current, $@"(?<![\d,]){a}(?![\d,])", " "));

    /// <summary>Hides phone/account numbers dictated as words ("zero three zero zero ...", "double zero triple nine ...") when 7 or more digits run together.</summary>
    public static string MaskSpokenDigits(string text, int minDigits = 7)
    {
        var matches = Token.Matches(AsciiDigits(text)).ToList();
        var runs = DigitRuns(matches.Select(m => m.Value).ToList()).Where(r => r.Digits.Length >= minDigits).OrderByDescending(r => r.Start).ToList();
        var result = text;
        foreach (var (start, end, _) in runs)
        {
            var from = matches[start].Index;
            var to = matches[end].Index + matches[end].Length;
            result = result[..from] + "<phone>" + result[to..];
        }
        return result;
    }
}
