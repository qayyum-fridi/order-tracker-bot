using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Tests.Confirmation;
using Xunit;

namespace OrderTrackerBot.Tests;

// Every open question that takes free text can be left with ❌ Cancel or a typed exit word, and an invalid answer gets the guided
// refusal (what is open, what to type, how to leave) with the ❌ Cancel button attached.
public class GuidedRefusalTests : IDisposable
{
    private const string Phone = "923001234598";

    public static IEnumerable<object[]> GuidedStateCases() =>
        ConversationEngine.GuidedStates.Select(s => new object[] { s });

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IFounderAlertNotifier> _founderAlerts = new();

    public GuidedRefusalTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
    }

    public void Dispose() => _dbFactory.Dispose();

    private async Task<ConversationEngine> OnboardAndParkAsync(AppDbContext db, ConversationState state)
    {
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founderAlerts.Object);
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha.collections", "Lawn Suit - 3500", "done" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
        var session = await db.Sessions.FirstAsync(s => s.Seller!.WhatsAppPhoneNumber == Phone);
        session.State = state;
        session.ContextJson = null;
        await db.SaveChangesAsync();
        return engine;
    }

    private static async Task<ConversationState> StateAsync(AppDbContext db) =>
        (await db.Sessions.AsNoTracking().FirstAsync(s => s.Seller!.WhatsAppPhoneNumber == Phone)).State;

    [Theory]
    [MemberData(nameof(GuidedStateCases))]
    public async Task Cancel_word_leaves_every_guided_state_to_idle(ConversationState state)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAndParkAsync(db, state);

        await engine.HandleIncomingMessageAsync(Phone, "cancel", default);

        Assert.Equal(ConversationState.Idle, await StateAsync(db));
    }

    [Theory]
    [MemberData(nameof(GuidedStateCases))]
    public async Task Cancel_button_tap_leaves_every_guided_state_to_idle(ConversationState state)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAndParkAsync(db, state);

        await engine.HandleIncomingMessageAsync(Phone, "❌ Cancel", default);

        Assert.Equal(ConversationState.Idle, await StateAsync(db));
    }

    [Theory]
    [InlineData("nahi")]
    [InlineData("band karo")]
    [InlineData("menu")]
    public async Task Exit_words_leave_a_guided_state(string word)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAndParkAsync(db, ConversationState.AwaitingCustomDateRange);

        await engine.HandleIncomingMessageAsync(Phone, word, default);

        Assert.Equal(ConversationState.Idle, await StateAsync(db));
    }

    [Theory]
    [InlineData(ConversationState.AwaitingReceiptDesign)]
    public async Task Invalid_answer_keeps_the_state_and_sends_guided_refusal_with_cancel_button(ConversationState state)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAndParkAsync(db, state);
        _sender.Invocations.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "zzz qqq", default);

        Assert.Equal(state, await StateAsync(db));
        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.Is<string>(b => b.Contains("Aise likhein")),
            It.Is<IReadOnlyList<string>>(b => b.SequenceEqual(new[] { ConversationEngine.GuidedCancelTap })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Unreadable_date_range_gets_guided_refusal_and_stays_open()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAndParkAsync(db, ConversationState.AwaitingCustomDateRange);
        _sender.Invocations.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "kabhi nahi wala waqt", default);

        Assert.Equal(ConversationState.AwaitingCustomDateRange, await StateAsync(db));
        _sender.Verify(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(),
            It.Is<IReadOnlyList<string>>(b => b.SequenceEqual(new[] { ConversationEngine.GuidedCancelTap })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Guided_refusal_template_has_three_parts_and_fits_whatsapp_body_limit()
    {
        var body = MessageTemplates.Get("guided.refusal", MessageTemplates.Get("guidance.018"), "\"1 May se 15 May\"");
        Assert.Contains("⚠️", body);
        Assert.Contains("✅", body);
        Assert.Contains("❌ Cancel", body);
        Assert.True(body.Length <= 1024);
        Assert.True(ConversationEngine.GuidedCancelTap.Length <= 20);
    }
}
