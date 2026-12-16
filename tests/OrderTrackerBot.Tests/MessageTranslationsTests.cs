using System.Text.RegularExpressions;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Formatting;
using OrderTrackerBot.Application.Templates;
using Xunit;

namespace OrderTrackerBot.Tests;

public class MessageTranslationsTests
{
    [Theory]
    [InlineData(Lang.English)]
    [InlineData(Lang.UrduScript)]
    public void EveryTemplate_HasAHandWrittenTranslation_AndNoExtraKey(string language)
    {
        var texts = MessageTranslations.TextsFor(language);
        var missing = MessageTemplates.All.Keys.Where(k => !texts.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0, $"{language}: no translation for {missing.Count} keys, e.g. {string.Join(", ", missing.Take(10))}");
        Assert.Empty(texts.Keys.Where(k => !MessageTemplates.All.ContainsKey(k)));
    }

    [Theory]
    [InlineData(Lang.English)]
    [InlineData(Lang.UrduScript)]
    public void EveryTranslation_KeepsThePlaceholdersAndTheNumbers(string language)
    {
        foreach (var (key, text) in MessageTranslations.TextsFor(language))
        {
            var roman = MessageTemplates.All[key];
            Assert.True(Sorted(Placeholders(roman)).SequenceEqual(Sorted(Placeholders(text))), $"{language} {key}: placeholders differ");
            Assert.True(Sorted(Digits(roman)).SequenceEqual(Sorted(Digits(text))), $"{language} {key}: numbers differ");
        }
    }

    [Theory]
    [InlineData(Lang.English)]
    [InlineData(Lang.UrduScript)]
    public void ShopWording_CoversEveryKindOfShop(string language)
    {
        var wording = MessageTranslations.ShopWordingFor(language);
        foreach (var profile in IndustryProfiles.All.Append(IndustryProfiles.General))
        {
            Assert.True(wording.ContainsKey(profile.Title), $"{language} {profile.Key}: title");
            Assert.True(wording.ContainsKey(profile.MenuTip), $"{language} {profile.Key}: menu tip");
            Assert.True(wording.ContainsKey(profile.DataFocus), $"{language} {profile.Key}: data focus");
            foreach (var tip in profile.Tips)
                Assert.True(wording.ContainsKey(tip), $"{language} {profile.Key}: tip \"{tip}\"");
        }
    }

    [Fact]
    public void TryTranslate_UsesTheTranslation_AndKeepsTheArguments()
    {
        var roman = MessageTemplates.Get("order-payments.004", "7", "Ayesha", "Rs.500", "", "");
        Assert.True(MessageTranslations.TryTranslate(roman, Lang.English, out var english));
        Assert.Equal("✅ Order #7 (Ayesha): Rs.500 received — now fully PAID.", english);
    }

    [Fact]
    public void TryTranslate_SwapsAShopTipForItsTranslation_InTheMenu()
    {
        var grocery = IndustryProfiles.ByKey("grocery");
        var roman = MessageTemplates.Get("commands.042", grocery.MenuTip, "Ayesha Collections", grocery.Title);

        Assert.True(MessageTranslations.TryTranslate(roman, Lang.English, out var english));
        Assert.Contains(MessageTranslations.ShopWordingFor(Lang.English)[grocery.MenuTip], english);
        Assert.DoesNotContain(grocery.MenuTip, english);
    }

    [Fact]
    public void TryTranslate_TranslatesEveryStepOfTheGuide_WhenSentAsOneMessage()
    {
        var steps = new[]
        {
            MessageTemplates.Get("guide.006", MessageTemplates.Get("guide.004", "Hamza, 1 fast charger 20w, 03001234567, Saddar Rawalpindi", "Hamza ke liye 1 fast charger 20w")),
            MessageTemplates.Get("guide.007", "Smart Watch - 5500", "Smart Watch ki qeemat 5500 rupay"),
            MessageTemplates.Get("guide.008"),
            MessageTemplates.Get("guide.009")
        };
        // Each step is sent as its own message (a step has blank lines inside, so it is not joined with the others).
        foreach (var (step, number) in steps.Select((x, i) => (x, i + 1)))
        {
            Assert.True(MessageTranslations.TryTranslate(step, Lang.UrduScript, out var urdu), step);
            Assert.Contains($"مرحلہ {number}/4", urdu);
            Assert.True(MessageTranslations.TryTranslate(step, Lang.English, out var english), step);
            Assert.Contains($"Step {number}/4", english);
        }
        Assert.True(MessageTranslations.TryTranslate(steps[0], Lang.UrduScript, out var first));
        Assert.Contains("03001234567", first);
        Assert.DoesNotContain("Likh kar", first);
    }

    [Fact]
    public void TryTranslate_TranslatesTheProductStep_WithItsRepeatedPlaceholderAndBusinessSummary()
    {
        var summary = string.Join(", ", "Sargodha", MessageTemplates.Get("onboarding.business", "Food / Bakery"), "@qayyumfareedi");
        var roman = MessageTemplates.Get("onboarding.010", summary,
            MessageTemplates.Get("onboarding.021", MessageTemplates.Get("product.formats", "Brownies Box - 1200")));

        Assert.True(MessageTranslations.TryTranslate(roman, Lang.UrduScript, out var urdu));
        Assert.Contains("کھانے پینے / بیکری کاروبار", urdu);
        Assert.Contains("@qayyumfareedi", urdu);
        Assert.Contains("Brownies Box - 1200", urdu);
        Assert.DoesNotContain("Product add karne ke tareeqe", urdu);
        Assert.DoesNotContain("Theek hai, ab products", urdu);
        Assert.DoesNotContain("Sab products ho jayein", urdu);
    }

    [Fact]
    public void TryTranslate_TranslatesTheDataCheckLineByLine()
    {
        var roman = MessageTemplates.Get("setup-check.005", 1, 2, 0)
            + "\n\n" + MessageTemplates.Get("setup-check.007", 2, 5, "Lawn Suit - 3500, cost 2400")
            + "\n" + MessageTemplates.Get("setup-check.013")
            + "\n\n" + MessageTemplates.Get("setup-check.003")
            + "\n" + MessageTemplates.Get("setup-check.018", 1, "Shirt");

        Assert.True(MessageTranslations.TryTranslate(roman, Lang.UrduScript, out var urdu));
        Assert.Contains("قیمتِ خرید نہیں: 2/5", urdu);
        Assert.Contains("پرانے آرڈرز", urdu);
        Assert.Contains("غلط / شک والی اندراجات", urdu);
        Assert.DoesNotContain("Cost price", urdu);
        Assert.DoesNotContain("Price 0", urdu);
    }

    [Fact]
    public void TryTranslate_TextNoTemplateMatches_IsLeftForTheAi()
    {
        const string text = "Kuch bhi likha hua, koi template nahi.";
        Assert.False(MessageTranslations.TryTranslate(text, Lang.English, out var translated));
        Assert.Equal(text, translated);
    }

    private static List<string> Placeholders(string text) =>
        Regex.Matches(text, @"\{\d+\}").Select(m => m.Value).ToList();

    private static List<string> Digits(string text) =>
        Regex.Matches(text, @"\d+").Select(m => m.Value).ToList();

    private static List<string> Sorted(List<string> values) => values.OrderBy(v => v, StringComparer.Ordinal).ToList();
}
