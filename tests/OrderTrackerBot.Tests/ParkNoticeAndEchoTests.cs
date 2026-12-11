using System.Linq;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using Xunit;

namespace OrderTrackerBot.Tests;

public class ParkNoticeAndEchoTests
{
    [Fact]
    public void PickQuestion_OptionCountIsTheStoredListLength_NotHardcodedOneOrTwo()
    {
        var ctx = new SessionContextData { ClarificationOptions = new List<string> { "#1031 Sara", "#1030 Ali", "#1029 Hina" } };

        Assert.Equal(3, ConversationEngine.OptionCount(ctx));
        var guidance = MessageTemplates.Get("guidance.012", ConversationEngine.OptionCount(ctx));
        Assert.Contains("1 se 3", guidance);
        Assert.DoesNotContain("1 ya 2", guidance);
    }

    [Fact]
    public void ParkedNotice_WithThreeOptions_SaysOneToThree_AndOffersCancel()
    {
        var text = MessageTemplates.Get("park.004", 3);

        Assert.Contains("(1 se 3)", text);
        Assert.Contains("❌ Cancel", text);
        Assert.DoesNotContain("1 ya 2", text);
        Assert.StartsWith(MessageTemplates.Get("park.001", "").Split('\n')[0], text);
    }

    [Fact]
    public void OptionCount_WithoutAStoredList_DefaultsToTwo()
    {
        Assert.Equal(2, ConversationEngine.OptionCount(new SessionContextData()));
    }

    [Fact]
    public void VoiceEcho_AsciiTranscript_KeepsThePlainForm()
    {
        Assert.Equal("🎤 Maine suna: \"delivery 200\"", ConversationEngine.VoiceEcho("delivery 200"));
    }

    [Fact]
    public void VoiceEcho_UrduScriptTranscript_IsWrappedInRtlIsolates()
    {
        const string urdu = "آرڈر 5 شپ کر دو";

        var echo = ConversationEngine.VoiceEcho(urdu);

        Assert.StartsWith("🎤 Maine suna: ⁨\"", echo);
        Assert.EndsWith("\"⁩", echo);
        Assert.Contains(urdu, echo);
        Assert.Equal(1, echo.Count(c => c == '\u2068'));
    }
}
