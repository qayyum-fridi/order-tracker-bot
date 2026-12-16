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
