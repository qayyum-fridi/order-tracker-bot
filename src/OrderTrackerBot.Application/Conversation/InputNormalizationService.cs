using System.Globalization;
using System.Text.RegularExpressions;

namespace OrderTrackerBot.Application.Conversation;

public enum InputModality
{
    Text,
    Voice,
    ImageCaption,
}

/// <summary>
/// The seller's message as received (<see cref="Original"/>, kept unchanged) and as normalized (<see cref="Text"/>, the only form the
/// parser and the model read). Each rewrite is one that keeps the meaning; anything ambiguous is left as the seller said it.
/// </summary>
public sealed record NormalizedInput(string Original, string Text, InputModality Modality, string Language);

/// <summary>
/// Single entry point for text, voice-transcript and image-caption input. Steps run in order; each owns one kind of rewrite.
/// Spoken amount words ("pachas hazar") are not rewritten here: <see cref="SpokenNumbers"/> reads them in context, because
/// a bare number word can be an order number ("order number aik do teen").
/// </summary>
public static class InputNormalizationService
{
    public static NormalizedInput Normalize(string? raw, InputModality modality = InputModality.Text)
    {
        var text = InputTextNormalizer.Normalize(raw);
        if (modality == InputModality.Voice) text = VoiceTranscriptNormalizer.Normalize(text);
        text = CurrencyNormalizer.Normalize(text);
        text = NumberNormalizer.Normalize(text);
        return new NormalizedInput(raw ?? string.Empty, text, modality, DetectLanguage(text));
    }

    // Urdu script means Urdu; anything else is Roman Urdu or English, which the parser handles together.
    private static string DetectLanguage(string text) =>
        text.Any(c => c is >= '؀' and <= 'ۿ') ? "ur" : "roman";
}

/// <summary>Removes speech-recognition fillers from a transcript. Only standalone filler words are removed, never inside a word.</summary>
public static class VoiceTranscriptNormalizer
{
    private static readonly Regex Filler = new(
        @"(?<![\p{L}\p{N}])(?:um+|uh+|hm+|mm+|ah+|er+m?)(?![\p{L}\p{N}])[,.]?\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // "ثنا کا آرڈر لکھ لو۔ ٹو لان سوٹ": an English count the speech model wrote in Urdu letters was read as part of the item name (1 piece saved, not 2).
    // Only where a count stands: at the start of a clause, after "aur" or after "write", before a word. Kept as said: before another number or an amount word
    // (a dictated phone, "ٹو تھاؤزنڈ") and in names that start with a number ("تھری پیس سوٹ", "ٹو ایکس ایل", "فائیو جی"). "فور" and "ایٹ" are also "for" and "at" ("ایٹ گلبرگ"): they need an item word, see <see cref="ItemCountNormalizer"/>.
    private static readonly Regex EnglishCount = new(
        @"(?<=(?:^|[.،,۔:؛!؟\n]|(?<!\p{L})(?:اور|لکھو|لکھیں|لکھ\s+لو|لکھ\s+لیں|لکھ\s+دیں|لکھ\s+دو))\s*)(?<!\p{L})(?:ون|ٹو|تھری|فائیو|فائو|سکس|سیون|نائن)(?=\s+\p{L})" +
        @"(?!\s+(?:زیرو|ون|ٹو|تھری|فور|فائیو|سکس|سیون|ایٹ|نائن|ڈبل|ٹرپل|سو|ہزار|لاکھ|ہنڈرڈ|تھاؤزنڈ|تھاوزنڈ|تھاؤزینڈ|پوائنٹ|پیس|پیسز|ایکس|جی|فیز|پلائی|ان|ٹائم)(?!\p{L}))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string Normalize(string text)
    {
        var cleaned = Filler.Replace(text, string.Empty).Trim();
        cleaned = EnglishCount.Replace(cleaned, ItemCountNormalizer.AsDigit);
        return cleaned.Length == 0 ? text : cleaned;
    }
}

/// <summary>
/// English counts in Urdu letters in front of an item, typed or spoken: "فور لان سوٹ" is 4, "ثنا کو ٹو بلیک شرٹ" is 2, "ایٹ پیس" is 8, "ٹو تھری پیس سوٹ" is 2 of a
/// three-piece suit. The item word is the proof, so "فور" / "ایٹ" ("for" / "at") count only here: "پرائس فور لان سوٹ" and "ایٹ گلبرگ" stay.
/// "ون / ٹو / تھری / فور پیس" is the kind of suit, never a count.
/// </summary>
public static class ItemCountNormalizer
{
    private const string Descriptors = "لان|کھدر|کاٹن|لینن|سلک|شیفون|ویلوٹ|جارجٹ|واش|ڈینم|ایمبرائیڈرڈ|پرنٹڈ|پلین|بلیک|وائٹ|ریڈ|بلیو|گرین|پنک|کالے|کالی|کالا|سفید|لال|نیلے|نیلی|سبز|لیڈیز|جینٹس|کڈز|سمال|میڈیم|لارج|پولو|چاکلیٹ|چکن|بیف";
    private const string Nouns = @"سوٹ|سوٹس|سوٹوں|شرٹ|شرٹس|ٹی\s*شرٹ|کرتا|کرتے|کرتی|کرتیاں|دوپٹہ|دوپٹے|شال|شالیں|ٹراؤزر|پینٹ|جینز|عبایا|عبائے|حجاب|فراک|جوڑا|جوڑے|جوتے|بیگ|بیگز|گھڑی|گھڑیاں|موبائل|چارجر|ہینڈ\s*فری|کور|کورز|کیک|برگر|پیزا|بوتل|بوتلیں|ڈبہ|ڈبے|پیکٹ|کارٹن|کلو|درجن|میٹر|لیٹر";

    // Where a count stands: the start of a clause, after "aur", "ko" / "ne" / "liye", or "write".
    private static readonly Regex Count = new(
        @"(?<=(?:^|[.،,۔:؛!؟\n]|(?<!\p{L})(?:اور|کو|نے|لیے|لئے|لکھو|لکھیں|لکھ\s+لو|لکھ\s+لیں|لکھ\s+دیں|لکھ\s+دو))\s*)(?<!\p{L})" +
        @"(?:(?:ون|ٹو|تھری|فور|فائیو|فائو|سکس|سیون|ایٹ|نائن|ٹین)(?=\s+(?:ون|ٹو|تھری|فور)\s+پیس(?!\p{L})|(?:\s+(?:" + Descriptors + @")){0,3}\s+(?:" + Nouns + @")(?!\p{L}))" +
        @"|(?:فائیو|فائو|سکس|سیون|ایٹ|نائن|ٹین)(?=\s+پیس(?!\p{L})))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string Normalize(string text) => Count.Replace(text, AsDigit);

    internal static string AsDigit(Match m) =>
        SpokenNumbers.EnglishDigitInUrduLetters(m.Value) is { } n ? n.ToString(CultureInfo.InvariantCulture) : m.Value;
}

/// <summary>Currency markers around an amount: "Rs. 5,000/-" becomes "5,000" and is then grouped by <see cref="NumberNormalizer"/>.</summary>
public static class CurrencyNormalizer
{
    private static readonly Regex Prefix = new(@"(?<![\p{L}\p{N}])(?:Rs|PKR|₨)\.?\s*(?=\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Suffix = new(@"(?<=\d)\s*/-(?![\p{L}\p{N}])", RegexOptions.Compiled);

    public static string Normalize(string text) => Suffix.Replace(Prefix.Replace(text, string.Empty), string.Empty);
}

/// <summary>Writes thousands-grouped amounts as plain digits ("5,000" becomes "5000"). Groups must be exactly three digits, so "1,23" is untouched.</summary>
public static class NumberNormalizer
{
    private static readonly Regex Grouped = new(@"(?<![\p{L}\p{N},])\d{1,3}(?:,\d{3})+(?![\p{N}])", RegexOptions.Compiled);

    public static string Normalize(string text) => Grouped.Replace(text, m => m.Value.Replace(",", string.Empty));
}
