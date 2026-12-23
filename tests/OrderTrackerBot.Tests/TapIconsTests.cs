using System.Text.Json;
using OrderTrackerBot.Infrastructure.WhatsApp;
using Xunit;

namespace OrderTrackerBot.Tests;

public class TapIconsTests
{
    [Theory]
    [InlineData("Baad mein karein", "⏰ Baad mein karein")]
    [InlineData("Zaban tabdeel karein", "🌐 Zaban badlein")]
    [InlineData("Setup shuru karein", "🚀 Setup karein")]
    [InlineData("Yes", "✅ Yes")]
    [InlineData("No", "❌ No")]
    [InlineData("Nahi", "❌ Nahi")]
    [InlineData("Edit", "✏️ Edit")]
    [InlineData("Main Menu", "📋 Main Menu")]
    [InlineData("✅ Save", "✅ Save")]
    [InlineData("📖 Guide dekhein", "📖 Guide dekhein")]
    [InlineData("کچھ اور", "🔹 کچھ اور")]
    public void Title_GetsOneIcon(string label, string expected) => Assert.Equal(expected, TapIcons.Decorate(label, 20));

    [Theory]
    [InlineData(20)]
    [InlineData(24)]
    public void LongTitle_StaysInsideTheLimit(int max)
    {
        var shown = TapIcons.Decorate("Bohat hi lamba sa koi jawab yahan", max);
        Assert.StartsWith("🔹 ", shown);
        Assert.True(shown.Length <= max);
    }

    [Theory]
    [InlineData("add product details", "🛍️ Add product")]
    [InlineData("Mark #1234 shipped", "Mark #1234 shipped")]
    [InlineData("inactive customers", "inactive customers")]
    public void Label_ThatFitsAlone_IsNeverCutForItsIcon(string label, string expected) => Assert.Equal(expected, TapIcons.Decorate(label, 20));

    [Theory]
    [InlineData("🛍️ add product details", "🛍️ add product…")]
    [InlineData("Order #12 - Muhammad Ahmed", "Order #12 -…")]
    [InlineData("Supercalifragilisticexpialidocious", "Supercalifragilisti…")]
    [InlineData("✅ Save", "✅ Save")]
    public void Shorten_CutsAfterAWholeWord(string title, string expected)
    {
        Assert.Equal(expected, TapIcons.Shorten(title, 20));
        Assert.True(expected.Length <= 20);
    }

    /// <summary>Every fixed button label in the engine fits WhatsApp's 20 UTF-16 units as written, so none is ever cut on the way out.</summary>
    [Fact]
    public void EveryFixedButtonLabel_FitsTwentyUnits()
    {
        const System.Reflection.BindingFlags Statics = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var labels = typeof(OrderTrackerBot.Application.Conversation.ConversationEngine).GetFields(Statics)
            .Where(f => f.Name.EndsWith("Buttons") || f.Name.EndsWith("ButtonLabels") || f.Name.EndsWith("Tap") || f.Name.EndsWith("ButtonTitle"))
            .SelectMany(f => f.GetValue(null) switch
            {
                string one => new[] { (f.Name, Label: one) },
                IEnumerable<string> many => many.Select(l => (f.Name, Label: l)),
                _ => Array.Empty<(string, string)>()
            }).ToList();
        Assert.True(labels.Count > 30, $"only {labels.Count} labels found");
        Assert.All(labels, l => Assert.True(l.Label.Length <= 20 && TapIcons.Decorate(l.Label, 20).Length <= 20, $"{l.Name}: \"{l.Label}\" is {l.Label.Length}"));
    }

    [Fact]
    public void ButtonsThatWouldLookTheSame_KeepTheirLabels()
    {
        var labels = new[] { "Bohat hi lamba jawab pehla", "Bohat hi lamba jawab doosra" };
        Assert.Equal(labels, TapIcons.DecorateButtons(labels));
    }

    [Theory]
    [InlineData("lbl:Zaban tabdeel karein", "🌐 Zaban badlein", "Zaban tabdeel karein")]
    [InlineData("lbl:Yes", "✅ Yes", "Yes")]
    [InlineData("btn_1", "✅ Save", "✅ Save")]
    public void Tap_ComesBackAsTheLabelTheEngineSent(string id, string title, string expected)
    {
        var json = JsonSerializer.Serialize(new
        {
            entry = new[] { new { changes = new[] { new { value = new { messages = new[] { new
            {
                id = "m1", from = "923001234567", type = "interactive",
                interactive = new { type = "button_reply", button_reply = new { id, title } }
            } } } } } } }
        });
        var payload = JsonSerializer.Deserialize<WhatsAppWebhookPayload>(json)!;
        Assert.Equal(expected, Assert.Single(payload.ExtractTextMessages()).Text);
    }
}
