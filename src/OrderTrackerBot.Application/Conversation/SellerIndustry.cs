using System.Text.RegularExpressions;

namespace OrderTrackerBot.Application.Conversation;

/// <summary>
/// The seller's kind of shop for the message being handled, carried in an <see cref="AsyncLocal{T}"/> so that code far from the
/// engine (message templates, LLM prompts, the transcriber) can use the seller's own sample products without a new parameter.
/// Set with <see cref="Use"/> at each inbound entry point; outside a scope the <see cref="IndustryProfiles.General"/> profile applies.
/// </summary>
public static class SellerIndustry
{
    private static readonly AsyncLocal<IndustryProfile?> Scoped = new();
    private static readonly Regex TokenPattern = new(@"\[\[(\w+)\]\]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Commerce words of the shop's trade, appended to the Whisper hint (the cap is 600 characters, see the transcriber).</summary>
    private static readonly IReadOnlyDictionary<string, string> VoiceVocabulary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["clothing"] = "thaan, gaz, unstitched, 3-piece, lawn, stitched, dupatta, kurti, shawl",
        ["electronics"] = "watt, charger, handsfree, warranty, IMEI, battery, mAh, earphones",
        ["grocery"] = "kilo, pao, adha kilo, katta, dabba, khula, litre, dozen",
        ["food"] = "dozen, box, tray, pack, cake, patties, pao",
        ["beauty"] = "shade, serum, kit, bottle, pouch, sachet",
        ["hardware"] = "bag, bori, kilo, pipe, meter, fitting, katta",
    };

    /// <summary>The profile in use for the current message.</summary>
    public static IndustryProfile Current => Scoped.Value ?? IndustryProfiles.General;

    /// <summary>The Whisper vocabulary for the current shop; empty for the general shop.</summary>
    public static string VoiceTerms => VoiceVocabulary.TryGetValue(Current.Key, out var terms) ? terms : string.Empty;

    /// <summary>Scopes the profile for <paramref name="businessType"/> until disposed (the previous scope is restored).</summary>
    public static IDisposable Use(string? businessType) => Use(IndustryProfiles.Resolve(businessType));

    public static IDisposable Use(IndustryProfile profile)
    {
        var previous = Scoped.Value;
        Scoped.Value = profile;
        return new Restore(previous);
    }

    /// <summary>Replaces every <c>[[name]]</c> token in <paramref name="text"/> with the current shop's value; unknown tokens stay as typed.</summary>
    public static string Fill(string text) =>
        text.Contains("[[", StringComparison.Ordinal)
            ? TokenPattern.Replace(text, m => Current.Token(m.Groups[1].Value) ?? m.Value)
            : text;

    private sealed class Restore(IndustryProfile? previous) : IDisposable
    {
        public void Dispose() => Scoped.Value = previous;
    }
}
