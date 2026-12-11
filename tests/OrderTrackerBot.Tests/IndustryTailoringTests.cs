using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Industry tailoring: no clothing literal leaks into generic wording, unit words, the alias fix, and shop-scoped examples.</summary>
public class IndustryTailoringTests
{
    private static readonly Regex ClothingLeak = new(@"Shirt|Lawn|Frock|Stole", RegexOptions.CultureInvariant);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OrderTrackerBot.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("OrderTrackerBot.sln not found above the test binaries.");
    }

    // (a) Guard: generic message templates, translations outside the per-industry wording, and seller-visible C# code.
    [Fact]
    public void Generic_templates_and_translations_have_no_clothing_literals()
    {
        var root = Path.Combine(RepoRoot(), "src", "OrderTrackerBot.Application", "Templates");
        var files = Directory.EnumerateFiles(Path.Combine(root, "Messages"), "*.json")
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "Translations"), "*.json", SearchOption.AllDirectories))
            .Where(f => Path.GetFileName(f) != "industry-profiles.json" && !f.Contains(Path.Combine("Templates", "Industries")));

        var leaks = files.SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, i, line)))
            .Where(x => ClothingLeak.IsMatch(x.line))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}")
            .ToList();

        Assert.True(leaks.Count == 0, "Clothing literal in generic wording: " + string.Join(", ", leaks.Take(20)));
    }

    [Fact]
    public void Seller_visible_csharp_has_no_clothing_literals()
    {
        var src = Path.Combine(RepoRoot(), "src");
        var files = Directory.EnumerateFiles(Path.Combine(src, "OrderTrackerBot.Application", "Conversation"), "*.cs")
            .Concat(Directory.EnumerateFiles(Path.Combine(src, "OrderTrackerBot.Infrastructure", "Ai"), "*.cs"));

        var leaks = files.SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, i, line)))
            .Where(x => !x.line.TrimStart().StartsWith("//", StringComparison.Ordinal) && ClothingLeak.IsMatch(x.line.Split("//")[0]))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}")
            .ToList();

        Assert.True(leaks.Count == 0, "Clothing literal in seller-visible code: " + string.Join(", ", leaks.Take(20)));
    }

    // (b) One unit table: the new Pakistani units, and "tin" as a container word only (the spoken number 3 is "tinn").
    [Theory]
    [InlineData("than", "thaan")]
    [InlineData("thans", "thaan")]
    [InlineData("watt", "watt")]
    [InlineData("w", "watt")]
    [InlineData("katta", "katta")]
    [InlineData("dabba", "dabba")]
    [InlineData("box", "box")]
    [InlineData("set", "set")]
    [InlineData("pair", "pair")]
    [InlineData("half", "half")]
    [InlineData("full", "full")]
    [InlineData("tin", "tin")]
    [InlineData("kilograms", "kg")]
    [InlineData("gram", "gram")]
    public void Unit_words_map_to_one_canonical_unit(string word, string unit)
    {
        Assert.Equal(unit, UnitRegistry.Normalize(word));
        Assert.Equal(unit, CommandParser.NormalizeUnit(word));
    }

    [Theory]
    [InlineData("tin ghee")]
    [InlineData("tinn ghee")]
    public void Standalone_tin_and_tinn_are_the_spoken_three(string text)
    {
        Assert.Contains(3, SpokenNumbers.SmallCounts(text));
    }

    [Fact]
    public void Tin_after_a_number_is_a_container_not_three()
    {
        Assert.DoesNotContain(3, SpokenNumbers.SmallCounts("2 tin ghee"));
        
    }

    [Fact]
    public void Spoken_three_is_not_a_unit()
    {
        Assert.Null(UnitRegistry.Normalize("tinn"));
        Assert.Null(UnitRegistry.Normalize("   "));
    }

    // (c) "watch shop" no longer resolves to Beauty; a watch strap still does.
    [Theory]
    [InlineData("watch shop", "general")]
    [InlineData("watch strap ki dukaan", "beauty")]
    [InlineData("jewellery", "beauty")]
    [InlineData("lawn boutique", "clothing")]
    public void Watch_alias_no_longer_captures_watch_shops(string businessType, string expectedKey)
    {
        Assert.Equal(expectedKey, IndustryProfiles.Resolve(businessType).Key);
    }

    [Theory]
    [InlineData("clothing", true)]
    [InlineData("food", true)]
    [InlineData("beauty", true)]
    [InlineData("grocery", false)]
    [InlineData("hardware", false)]
    [InlineData("electronics", false)]
    public void Delivery_heavy_kinds_of_shop_are_flagged(string key, bool deliveryHeavy)
    {
        Assert.Equal(deliveryHeavy, IndustryProfiles.ByKey(key).DeliveryHeavy);
    }

    // (d) Shop-scoped examples: templates, prompts and the Whisper hint follow the seller's kind of shop.
    [Fact]
    public void Shop_tokens_follow_the_seller_scope()
    {
        var clothing = IndustryProfiles.ByKey("clothing");
        using (SellerIndustry.Use("Lawn boutique"))
        {
            Assert.Equal(clothing.SimpleProductName, SellerIndustry.Fill("[[sample]]"));
            Assert.Equal(clothing.Options, SellerIndustry.Fill("[[options]]"));
            var key = MessageTemplates.All.First(kv => kv.Value.Contains("[[sample]]")).Key;
            Assert.DoesNotContain("[[", MessageTemplates.Get(key));
            Assert.Contains(clothing.SimpleProductName, MessageTemplates.Get(key));
        }
        // Outside a scope the general shop applies, and unknown tokens stay as typed.
        Assert.Equal(IndustryProfiles.General.SimpleProductName, SellerIndustry.Fill("[[sample]]"));
        Assert.Equal("[[nope]]", SellerIndustry.Fill("[[nope]]"));
    }

    [Fact]
    public void Shop_scope_restores_the_previous_profile()
    {
        using (SellerIndustry.Use("grocery"))
        {
            using (SellerIndustry.Use("clothing")) Assert.Equal("clothing", SellerIndustry.Current.Key);
            Assert.Equal("grocery", SellerIndustry.Current.Key);
        }
    }

    [Fact]
    public void Whisper_hint_gets_the_shop_vocabulary_within_the_cap()
    {
        using (SellerIndustry.Use("clothing"))
        {
            var hint = OpenAiAudioTranscriber.AddShopTerms("Urdu voice order.");
            Assert.Contains("thaan", hint);
            Assert.Contains("unstitched", hint);
            Assert.True(hint.Length <= 600);
        }
        using (SellerIndustry.Use("electronics"))
        {
            Assert.Contains("warranty", OpenAiAudioTranscriber.AddShopTerms("x"));
        }
        using (SellerIndustry.Use((string?)null))
        {
            Assert.Equal("x", OpenAiAudioTranscriber.AddShopTerms("x"));
        }
        using (SellerIndustry.Use("grocery"))
        {
            var longStyle = new string('a', 595);
            Assert.Equal(longStyle, OpenAiAudioTranscriber.AddShopTerms(longStyle));
        }
    }
}
