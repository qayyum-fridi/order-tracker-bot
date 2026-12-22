using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Formatting;

namespace OrderTrackerBot.Application.Templates;

/// <summary>
/// Hand-written English and Urdu-script wording. The files are <c>Templates/Translations/&lt;language&gt;/&lt;file&gt;.json</c>: any grouping of
/// keys is fine (a key must be defined once per language), each key has the same placeholders as its <c>Templates/Messages</c> template.
/// <c>industry-profiles.json</c> holds the kind-of-shop wording.
/// A rendered Roman Urdu message is matched back to its template: the template's fixed text must match the whole message, and what fills
/// the placeholders is kept. A shop title or tip that arrives as an argument is swapped for its hand-written translation. A message that no
/// template matches is not translated here; the caller sends it through the AI translator as before.
/// </summary>
public static class MessageTranslations
{
    private const string ResourcePrefix = "Templates.Translations.";
    private const string JsonExtension = ".json";
    private const string IndustryFile = "industry-profiles.json";
    // A template with slots and less fixed text than this would match almost any message, so it is never matched. A fixed word ("aaj") matches only itself.
    private const int MinFixedLength = 4;
    private const string ParagraphBreak = "\n\n";
    private static readonly Regex PlaceholderPattern = new(@"\{(\d+)\}", RegexOptions.Compiled);
    // A numbered slot, or a shop token ([[sample]]) that the translation keeps as the product name the seller wrote.
    private static readonly Regex SlotOrToken = new(@"\{(\d+)\}|\[\[(\w+)\]\]", RegexOptions.Compiled);
    // A line of a multi-line argument: its bullet or number ("• ", "1. ") and the text after it.
    private static readonly Regex LinePrefix = new(@"^(\s*(?:[•\-\*]|\d+[.)])?\s*)(.*)$", RegexOptions.Singleline);
    // A line of the numbered list under a choice question: "1️⃣ " and the option.
    private static readonly Regex KeycapLine = new("^([0-9]\uFE0F\u20E3 )(.+)$");

    /// <summary>The languages that have translations (every seller-facing language other than Roman Urdu).</summary>
    internal static readonly string[] Languages = { Lang.English, Lang.UrduScript };

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> EmbeddedTexts = LoadTexts();
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, ShopTranslation>> EmbeddedShops = LoadShopTranslations();
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> EmbeddedShopJsonTexts = LoadShopJson();
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> EmbeddedShopWording =
        BuildShopWording(IndustryProfiles.All.Append(IndustryProfiles.General).ToList(), EmbeddedShops, strict: true);
    // The texts, shop wording and matchers in use: the shipped ones, replaced at runtime from the MessageTemplateRows table (see TemplateStore).
    private static volatile State _state = new(EmbeddedTexts, EmbeddedShopWording, BuildMatchers());

    private sealed record State(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Texts,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Shop,
        IReadOnlyList<Matcher> Matchers);

    /// <summary>The translation texts shipped in the build, per language (the seed and the fallback for the database rows).</summary>
    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> EmbeddedTranslationTexts => EmbeddedTexts;

    /// <summary>The kind-of-shop translations shipped in the build, as JSON text per language and key (the seed for the database rows).</summary>
    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> EmbeddedShopJson => EmbeddedShopJsonTexts;

    /// <summary>
    /// Swaps the translation texts and the kind-of-shop wording in use, and rebuilds the matchers from the Roman Urdu texts now in use (TemplateStore).
    /// Roman Urdu must be swapped first.
    /// </summary>
    internal static void ReplaceTexts(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> texts,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> shop) =>
        _state = new State(texts, shop, BuildMatchers());

    /// <summary>The kind-of-shop wording shipped in the build, per language (the reset value for TemplateStore).</summary>
    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> EmbeddedShopWordingFor => EmbeddedShopWording;

    /// <summary>Reads one kind-of-shop translation JSON text; false when it has no title, menu tip, data line and tips.</summary>
    internal static bool TryParseShop(string json, out ShopTranslation shop)
    {
        shop = null!;
        try
        {
            var parsed = JsonSerializer.Deserialize<ShopTranslation>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Title) || string.IsNullOrWhiteSpace(parsed.MenuTip)
                || parsed.DataFocus is null || parsed.Tips is null) return false;
            shop = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The hand-written <paramref name="language"/> text of the template that <paramref name="text"/> was rendered from, with the same arguments.
    /// False when no template matches or it has no translation (the caller then asks the AI).
    /// </summary>
    public static bool TryTranslate(string text, string language, out string translated)
    {
        translated = text;
        var state = _state;
        if (!state.Texts.TryGetValue(language, out var texts) || !state.Shop.TryGetValue(language, out var shop)) return false;

        // A shop title on its own is a row of the kind-of-shop list.
        if (shop.TryGetValue(text, out var title)) { translated = title; return true; }
        // A question with its numbered shop list below: the question is the template, each line a shop title.
        if (TryTranslateShopList(text, language, shop, out translated)) return true;
        translated = text;

        // Several rendered templates sent as one message (the guide's steps) are translated paragraph by paragraph.
        if (text.Contains(ParagraphBreak) && TryTranslateParagraphs(text, language, out translated)) return true;
        translated = text;

        if (TryMatchTemplate(text, language, state, texts, shop, out translated, out var known)) return true;
        translated = text;
        if (known) return false;
        // A message of lines, each a template of its own (the data check), is translated line by line; blank lines stay.
        if (text.Contains('\n') && TryTranslateLines(text, language, out translated)) return true;
        translated = text;
        // Templates joined in one message ("... ka status SHIPPED" + the tracking question + the undo hint), some of them several lines long.
        if (!text.Contains('\n')) return false;
        var parts = TranslateKnownParts(text, language, out var complete);
        if (complete) translated = parts;
        return complete;
    }

    /// <summary>The template the whole text was rendered from. <paramref name="known"/> is true when one matched, translated or not.</summary>
    private static bool TryMatchTemplate(string text, string language, State state, IReadOnlyDictionary<string, string> texts,
        IReadOnlyDictionary<string, string> shop, out string translated, out bool known)
    {
        translated = text;
        known = false;
        foreach (var matcher in state.Matchers)
        {
            if (!text.StartsWith(matcher.Head, StringComparison.Ordinal)) continue;
            var match = matcher.Pattern.Match(text);
            if (!match.Success) continue;
            known = true;
            if (!texts.TryGetValue(matcher.Key, out var template)) return false;

            var args = new string[matcher.ArgumentCount];
            foreach (var slot in matcher.ArgumentSlots)
            {
                args[slot] = TranslateArgument(match.Groups[GroupName(slot)].Value, language, shop);
            }

            var complete = true;
            translated = PlaceholderPattern.Replace(template, p =>
            {
                var index = int.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture);
                if (index < args.Length) return args[index];
                complete = false;
                return p.Value;
            });
            if (complete)
            {
                foreach (var token in matcher.Tokens)
                    translated = translated.Replace($"[[{token}]]", match.Groups[TokenGroup(token)].Value, StringComparison.Ordinal);
                return true;
            }
            translated = text;
            return false;
        }
        return false;
    }

    // The longest template inside a joined message that is looked for, in lines.
    private const int MaxPartLines = 8;
    // A template listed as a point of a message ("• Payment: COD farz ki").
    private const string Bullet = "• ";

    /// <summary>
    /// A message made of several templates and data (a list of products, then two tips): every run of lines that is a template is translated, the
    /// other lines stay as they are. <paramref name="complete"/> is true when no line with words was left.
    /// </summary>
    internal static string TranslateKnownParts(string text, string language, out bool complete)
    {
        complete = true;
        var state = _state;
        if (!state.Texts.TryGetValue(language, out var texts) || !state.Shop.TryGetValue(language, out var shop)) { complete = false; return text; }
        var lines = text.Split('\n');
        var result = new List<string>();
        for (var i = 0; i < lines.Length;)
        {
            var taken = 0;
            for (var length = Math.Min(MaxPartLines, lines.Length - i); length > 0 && taken == 0 && !string.IsNullOrWhiteSpace(lines[i]); length--)
            {
                if (string.IsNullOrWhiteSpace(lines[i + length - 1])) continue;
                // The whole text was already tried by the caller.
                if (length == lines.Length) continue;
                var run = string.Join('\n', lines, i, length);
                // A template added to the end of another starts with its own line breaks ("\n\nAgar tracking number hai ...").
                if (length == 1 && run.StartsWith(Bullet, StringComparison.Ordinal) && TryMatchTemplate(run[Bullet.Length..], language, state, texts, shop, out var note, out _))
                {
                    result.Add(Bullet + note);
                    taken = 1;
                    break;
                }
                foreach (var breaks in new[] { "", "\n", ParagraphBreak })
                {
                    if (!TryMatchTemplate(breaks + run, language, state, texts, shop, out var part, out _)) continue;
                    result.Add(part.StartsWith(breaks, StringComparison.Ordinal) ? part[breaks.Length..] : part);
                    taken = length;
                    break;
                }
            }
            if (taken == 0)
            {
                result.Add(lines[i]);
                complete &= !lines[i].Any(char.IsLetter);
                taken = 1;
            }
            i += taken;
        }
        return string.Join('\n', result);
    }

    // The button labels the engine matches on, as templates: the way back from a translated label.
    private const string ButtonKeyPrefix = "button.";

    /// <summary>"✅ Make the order" -> "✅ Order banayein": the label in the code for a hand-written translated one.</summary>
    internal static bool TryRestoreButton(string label, string language, out string original)
    {
        original = label;
        if (!_state.Texts.TryGetValue(language, out var texts)) return false;
        foreach (var (key, translated) in texts)
        {
            if (!key.StartsWith(ButtonKeyPrefix, StringComparison.Ordinal) || !MessageTemplates.All.TryGetValue(key, out var roman)) continue;
            var pattern = "\\A" + Regex.Escape(translated).Replace("\\{0}", "(.+)") + "\\z";
            if (Regex.Match(label, pattern) is not { Success: true } match) continue;
            original = roman.Replace("{0}", match.Groups[1].Value);
            return true;
        }
        return false;
    }

    private static bool TryTranslateShopList(string text, string language, IReadOnlyDictionary<string, string> shop, out string translated)
    {
        translated = text;
        var cut = text.LastIndexOf(ParagraphBreak, StringComparison.Ordinal);
        if (cut <= 0) return false;
        var lines = text[(cut + ParagraphBreak.Length)..].Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = KeycapLine.Match(lines[i]);
            if (!line.Success || !shop.TryGetValue(line.Groups[2].Value, out var option)) return false;
            lines[i] = line.Groups[1].Value + option;
        }
        if (!TryTranslate(text[..cut], language, out var question)) return false;
        translated = question + ParagraphBreak + string.Join("\n", lines);
        return true;
    }

    private static bool TryTranslateLines(string text, string language, out string translated)
    {
        translated = text;
        var lines = text.Split('\n');
        var result = new string[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) { result[i] = lines[i]; continue; }
            if (!TryTranslate(lines[i], language, out result[i])) return false;
        }
        translated = string.Join("\n", result);
        return true;
    }

    /// <summary>
    /// A paragraph-joined message translates only when every paragraph is a template of its own; otherwise the caller matches it as a whole.
    /// </summary>
    private static bool TryTranslateParagraphs(string text, string language, out string translated)
    {
        translated = text;
        var parts = text.Split(ParagraphBreak);
        var result = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!TryTranslate(parts[i], language, out result[i])) return false;
        }
        translated = string.Join(ParagraphBreak, result);
        return true;
    }

    /// <summary>
    /// An argument that is itself a rendered template (a guide step inside a step header) is translated too. A comma list (the business summary:
    /// city, "Kiryana business", handle) is translated part by part. Anything else is localised as before.
    /// </summary>
    private static string TranslateArgument(string value, string language, IReadOnlyDictionary<string, string> shop)
    {
        if (TryTranslate(value, language, out var translated)) return translated;
        // The rest of a joined message held by one slot (the catalog's rows and the tips under them).
        if (value.Contains('\n') && TranslateKnownParts(value, language, out _) is var parts && parts != value) return parts;
        var localized = Localize(value, shop);
        if (localized != value || !value.Contains(", ")) return localized;
        return string.Join(", ", value.Split(", ").Select(part => TryTranslate(part, language, out var piece) ? piece : Localize(part, shop)));
    }

    private static string GroupName(int slot) => "arg" + slot.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// A shop title or tip passed as an argument is swapped for its translation, alone or one per line behind a bullet ("• tip").
    /// Anything else (product lines, names, amounts) is kept exactly as it was.
    /// </summary>
    private static string Localize(string value, IReadOnlyDictionary<string, string> wording)
    {
        if (wording.TryGetValue(value, out var whole)) return whole;
        if (!value.Contains('\n')) return value;
        return string.Join("\n", value.Split('\n').Select(line =>
        {
            var m = LinePrefix.Match(line);
            return m.Groups[1].Value + (wording.TryGetValue(m.Groups[2].Value, out var translated) ? translated : m.Groups[2].Value);
        }));
    }

    /// <summary>Every key with its hand-written text for <paramref name="language"/> (used by the tests).</summary>
    internal static IReadOnlyDictionary<string, string> TextsFor(string language) =>
        _state.Texts.TryGetValue(language, out var texts) ? texts : new Dictionary<string, string>();

    /// <summary>Roman Urdu shop title, tip and data line to its translation, for <paramref name="language"/> (used by the tests).</summary>
    internal static IReadOnlyDictionary<string, string> ShopWordingFor(string language) =>
        _state.Shop.TryGetValue(language, out var shop) ? shop : new Dictionary<string, string>();

    private static IEnumerable<string> TranslationResources(Assembly assembly) =>
        assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(JsonExtension, StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal);

    /// <summary>"Templates.Translations.english.commands.json" -> ("english", "commands.json").</summary>
    private static (string Language, string File) Split(string resource)
    {
        var rest = resource.Substring(ResourcePrefix.Length);
        var dot = rest.IndexOf('.');
        return (rest[..dot], rest[(dot + 1)..]);
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LoadTexts()
    {
        var assembly = typeof(MessageTranslations).Assembly;
        var options = new JsonSerializerOptions();
        var loaded = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var resource in TranslationResources(assembly))
        {
            var (language, file) = Split(resource);
            if (file == IndustryFile) continue;
            if (!loaded.TryGetValue(language, out var entries)) loaded[language] = entries = new Dictionary<string, string>(StringComparer.Ordinal);

            using var stream = assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"Translation file {resource} is missing from the build.");
            var translations = JsonSerializer.Deserialize<Dictionary<string, string>>(stream, options)
                ?? throw new InvalidOperationException($"Translation file {resource} is empty.");
            foreach (var (key, text) in translations)
            {
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidOperationException($"Translation \"{key}\" in {resource} is empty.");
                if (!entries.TryAdd(key, text))
                    throw new InvalidOperationException($"Translation key \"{key}\" in {resource} is already defined in another file.");
            }
        }
        return loaded.ToDictionary(p => p.Key, p => (IReadOnlyDictionary<string, string>)p.Value, StringComparer.Ordinal);
    }

    /// <summary>The shipped kind-of-shop translations, per language and kind of shop key.</summary>
    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, ShopTranslation>> LoadShopTranslations()
    {
        var assembly = typeof(MessageTranslations).Assembly;
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var result = new Dictionary<string, IReadOnlyDictionary<string, ShopTranslation>>(StringComparer.Ordinal);
        foreach (var language in Languages)
        {
            var resource = $"{ResourcePrefix}{language}.{IndustryFile}";
            using var stream = assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"Translation file {resource} is missing from the build.");
            result[language] = JsonSerializer.Deserialize<Dictionary<string, ShopTranslation>>(stream, options)
                ?? throw new InvalidOperationException($"Translation file {resource} is empty.");
        }
        return result;
    }

    /// <summary>The shipped kind-of-shop translations as JSON text, per language and key (each value is its own JSON object).</summary>
    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LoadShopJson()
    {
        var assembly = typeof(MessageTranslations).Assembly;
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var language in Languages)
        {
            var resource = $"{ResourcePrefix}{language}.{IndustryFile}";
            using var stream = assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"Translation file {resource} is missing from the build.");
            using var doc = JsonDocument.Parse(stream);
            result[language] = doc.RootElement.EnumerateObject()
                .ToDictionary(p => p.Name, p => p.Value.GetRawText(), StringComparer.Ordinal);
        }
        return result;
    }

    /// <summary>
    /// Pairs each Roman Urdu shop title, tip and data line with its translation, for every kind of shop. Strict (the shipped files): a kind of shop
    /// without a translation fails. Not strict (the database): it is left out, so its Roman Urdu text is sent as it is.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> BuildShopWording(
        IReadOnlyList<IndustryProfile> profiles, IReadOnlyDictionary<string, IReadOnlyDictionary<string, ShopTranslation>> shopsByLanguage, bool strict)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (language, shops) in shopsByLanguage)
        {
            var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var profile in profiles)
            {
                if (!shops.TryGetValue(profile.Key, out var shop))
                {
                    if (strict) throw new InvalidOperationException($"Translation file for {language} has no entry for the kind of shop \"{profile.Key}\".");
                    continue;
                }
                pairs.TryAdd(profile.Title, shop.Title);
                pairs.TryAdd(profile.MenuTip, shop.MenuTip);
                pairs.TryAdd(profile.DataFocus, shop.DataFocus);
                for (var i = 0; i < profile.Tips.Length && i < shop.Tips.Length; i++)
                    pairs.TryAdd(profile.Tips[i], shop.Tips[i]);
            }
            result[language] = pairs;
        }
        return result;
    }

    private static IReadOnlyList<Matcher> BuildMatchers() =>
        MessageTemplates.All
            .Select(pair => BuildMatcher(pair.Key, pair.Value))
            .Where(m => m is not null)
            .Select(m => m!)
            .OrderByDescending(m => m.FixedLength)
            .ToArray();

    /// <summary>
    /// The Roman template as a regex: the fixed text escaped, each placeholder a named capture. A placeholder used again (product.formats shows the
    /// same product name twice) is a back-reference, so both uses must be the same text. Null when the template cannot be matched safely.
    /// </summary>
    private static Matcher? BuildMatcher(string key, string template)
    {
        var pattern = new StringBuilder("\\A");
        var slots = new List<int>();
        var fixedLength = 0;
        var last = 0;
        var tokens = new List<string>();
        // A card row is one line: with a multi-line slot the first row would swallow the rows below it, leaving them untranslated.
        var slotText = key.StartsWith("product.row.", StringComparison.Ordinal) ? "[^\\n]*?" : ".*?";
        foreach (Match m in SlotOrToken.Matches(template))
        {
            var literal = template[last..m.Index];
            // "baqi {5}.{6}": the dot in "Rs.2,600" is part of the amount, not the end of the sentence.
            if (last > 0 && literal.StartsWith('.')) pattern.Append("(?<!\\bRs)");
            pattern.Append(Regex.Escape(literal));
            fixedLength += literal.Count(c => !char.IsWhiteSpace(c));
            if (m.Groups[1].Success)
            {
                var slot = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                pattern.Append(slots.Contains(slot) ? $"\\k<{GroupName(slot)}>" : $"(?<{GroupName(slot)}>{slotText})");
                slots.Add(slot);
            }
            else
            {
                var token = m.Groups[2].Value;
                pattern.Append(tokens.Contains(token) ? $"\\k<{TokenGroup(token)}>" : $"(?<{TokenGroup(token)}>.*?)");
                tokens.Add(token);
            }
            last = m.Index + m.Length;
        }
        var tail = template[last..];
        if (last > 0 && tail.StartsWith('.')) pattern.Append("(?<!\\bRs)");
        pattern.Append(Regex.Escape(tail)).Append("\\z");
        fixedLength += tail.Count(c => !char.IsWhiteSpace(c));

        if (fixedLength == 0 || fixedLength < MinFixedLength && (slots.Count > 0 || tokens.Count > 0)) return null;
        var regex = new Regex(pattern.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
        var distinct = slots.Distinct().ToArray();
        return new Matcher(key, regex, SlotOrToken.Match(template) is { Success: true } firstSlot ? template[..firstSlot.Index] : template, fixedLength, distinct, distinct.Length == 0 ? 0 : distinct.Max() + 1, tokens.Distinct().ToArray());
    }

    private sealed record Matcher(string Key, Regex Pattern, string Head, int FixedLength, int[] ArgumentSlots, int ArgumentCount, string[] Tokens);

    private static string TokenGroup(string token) => "t_" + token;

    internal sealed record ShopTranslation(string Title, string MenuTip, string DataFocus, string[] Tips);
}
