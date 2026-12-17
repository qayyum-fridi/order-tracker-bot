using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// Live 9:42 / 9:45 PM: a set-up seller whose product card was still waiting (the voice turn had failed) was answered with
// 'Setup shuru karne ke liye "start" likhein'. That text is the guidance of a seller who has not finished setup.
public class OnboardedSellerNeverToldToStartTests
{
    private const string Phone = "923001234567";
    private const string Frustrated = "بھئی یہ کیوں نہیں آرہا کچھ بھی، کیا ہوگیا ہے؟ اتنا کیا کہہ دیا ہے اس کو؟";

    private static async Task<(List<string> Text, List<(string Body, string[] Buttons)> Buttons)> RunAsync(bool onboarded, bool pendingProduct, TurnAction answer)
    {
        using var factory = new TestDbContextFactory();
        using var db = factory.CreateContext();
        var ctx = new SessionContextData();
        if (pendingProduct) ctx.PendingProductJson = "[]";
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "qayyum fridi Boutique", BusinessType = "Clothing", OnboardingComplete = onboarded,
            Session = new ConversationSession { State = ConversationState.Idle, ContextJson = ctx.ToJson() } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();

        var text = new List<string>();
        var buttons = new List<(string, string[])>();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => text.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, l, _) => buttons.Add((b, l.ToArray()))).Returns(Task.CompletedTask);
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>())).ReturnsAsync(answer);
        var ai = new Mock<IAiOrderAssistant>();
        ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        var engine = new ConversationEngine(db, ai.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(),
            features: new FeatureOptions { ModelFirst = "on", MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false }, turn: turn.Object);

        await engine.HandleIncomingMessageAsync(Phone, Frustrated, default);
        return (text, buttons);
    }

    [Theory]
    [InlineData(TurnAction.Confused, true)]
    [InlineData(TurnAction.Confused, false)]
    [InlineData(TurnAction.SkipField, true)]
    public async Task SetUpSeller_IsNeverAskedToTypeStart(string action, bool pendingProduct)
    {
        var (text, buttons) = await RunAsync(onboarded: true, pendingProduct, new TurnAction { Action = action, Score = 10 });

        Assert.NotEmpty(text.Concat(buttons.Select(b => b.Body)));
        Assert.DoesNotContain(text.Concat(buttons.Select(b => b.Body)), m => m.Contains("\"start\""));
    }

    [Fact]
    public async Task Seller_WhoHasNotStarted_IsMovedIntoSetup_NotShownUndoCancelMenu()
    {
        var (text, buttons) = await RunAsync(onboarded: false, pendingProduct: false, new TurnAction { Action = TurnAction.Confused, Score = 10 });

        Assert.DoesNotContain(buttons, b => b.Buttons.Contains("Undo") || b.Buttons.Contains("Cancel"));
        Assert.DoesNotContain(text.Concat(buttons.Select(b => b.Body)), m => m.Contains("\"start\""));
    }
}
