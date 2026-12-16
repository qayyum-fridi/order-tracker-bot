using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// "cancel" with nothing open is answered plainly, not with a "which did you mean?" guess.
public class BareCancelTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();

    [Theory]
    [InlineData("cancel")]
    [InlineData("Cancel.")]
    [InlineData("stop")]
    public async Task BareCancel_WhenIdle_SaysThereIsNothingToCancel(string text)
    {
        var sent = new List<string>();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => sent.Add(t)).Returns(Task.CompletedTask);
        using var db = _dbFactory.CreateContext();
        db.Sellers.Add(new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collections", OnboardingComplete = true, Session = new ConversationSession { State = ConversationState.Idle } });
        await db.SaveChangesAsync();
        var ai = new Mock<IAiOrderAssistant>();
        ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        var engine = new ConversationEngine(db, ai.Object, sender.Object, Mock.Of<IFounderAlertNotifier>());

        await engine.HandleIncomingMessageAsync(Phone, text, default);

        Assert.Contains(sent, m => m.Contains("cancel 12"));
        Assert.DoesNotContain(sent, m => m.Contains("Yeh wazeh nahi ho saka"));
    }

    public void Dispose() => _dbFactory.Dispose();
}
