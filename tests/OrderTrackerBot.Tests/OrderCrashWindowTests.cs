using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// The window between "the order is committed" and "the session context is written": a failure there (a send that throws, a crash)
/// must not leave the seller still "awaiting confirmation", or the next YES would save the same order again.
/// </summary>
public class OrderCrashWindowTests : IDisposable
{
    private const string Phone = "923001234567";
    private const string Draft = "new order: Sara Khan, Shirt 2, 03001112222, Model Town Lahore";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();

    public OrderCrashWindowTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), Draft, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis
            {
                Intent = "new_order",
                IsOrderAttempt = true,
                Order = new AiOrderDraft
                {
                    CustomerName = "Sara Khan", Phone = "03001112222", Address = "Model Town Lahore",
                    Items = { new AiOrderItemDraft { ProductName = "Shirt", Quantity = 2 } }
                }
            });
    }

    private ConversationEngine Engine(AppDbContext db) =>
        new(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(), features: new FeatureOptions { ShortcutButtons = false, ConfirmButtons = true });

    [Fact]
    public async Task ReplyFailsAfterTheOrderIsCommitted_NextYes_DoesNotSaveItAgain()
    {
        using (var setup = _dbFactory.CreateContext())
        {
            var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collections", OnboardingComplete = true, Session = new ConversationSession { State = ConversationState.Idle } };
            setup.Sellers.Add(seller);
            await setup.SaveChangesAsync();
            setup.Products.Add(new Product { SellerId = seller.Id, Name = "Shirt", Price = 1800 });
            await setup.SaveChangesAsync();
            await Engine(setup).HandleIncomingMessageAsync(Phone, Draft, default);
        }

        // The "saved" reply throws: everything after the commit (PersistAsync) never runs, as in a crash.
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.Is<string>(t => t.Contains("Order saved")), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("simulated crash after commit"));
        using (var crashing = _dbFactory.CreateContext())
        {
            try { await Engine(crashing).HandleIncomingMessageAsync(Phone, "yes", default); } catch (InvalidOperationException) { }
        }

        // "Restart": a fresh context and engine read only what was persisted.
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        using var after = _dbFactory.CreateContext();
        Assert.Equal(1, await after.Orders.CountAsync());
        var state = (await after.Sessions.AsNoTracking().FirstAsync()).State;
        await Engine(after).HandleIncomingMessageAsync(Phone, "yes", default);

        Assert.Equal(1, await after.Orders.CountAsync());
        Assert.NotEqual(ConversationState.AwaitingOrderConfirmation, state);
    }

    public void Dispose() => _dbFactory.Dispose();
}
