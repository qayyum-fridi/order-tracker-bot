using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Infrastructure.WhatsApp;
using System.Text.RegularExpressions;
using Xunit;

namespace OrderTrackerBot.Tests.Confirmation;

// Stage P0 of the confirmation-reliability work. These acceptance tests state the TARGET behaviour (strict deterministic YES, preserve on
// unresolved replies, one 10-minute clock capped at 30, exactly-once writes, safe recovery from corrupt state). Several fail today on purpose:
// they demonstrate the defects P1-P4 fix. They are opt-in so the default suite stays green: set OTB_CONFIRM_ACCEPT=1 to run them.
// Remove the opt-in (and flip ConfirmationPolicyTests, which still pins "ok" as consent) when P1 lands.

/// <summary>Skipped unless OTB_CONFIRM_ACCEPT=1.</summary>
public sealed class AcceptanceFactAttribute : FactAttribute
{
    public AcceptanceFactAttribute()
    {
        if (!ConfirmationHarness.AcceptanceEnabled) Skip = "Confirmation acceptance test: set OTB_CONFIRM_ACCEPT=1 to run (P0).";
    }
}

/// <summary>Skipped unless OTB_CONFIRM_ACCEPT=1.</summary>
public sealed class AcceptanceTheoryAttribute : TheoryAttribute
{
    public AcceptanceTheoryAttribute()
    {
        if (!ConfirmationHarness.AcceptanceEnabled) Skip = "Confirmation acceptance test: set OTB_CONFIRM_ACCEPT=1 to run (P0).";
    }
}

/// <summary>A clock the test moves by hand. The engine reads it for every expiry decision that already uses TimeProvider.</summary>
public sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now;
    public ManualClock(DateTimeOffset start) => _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// One seller, one engine per message and one DbContext per message (as the webhook worker runs it), a fake clock, a recording sender with
/// fault injection, and a switchable AI stub. Reads back through a fresh context so nothing is seen that was not committed.
/// </summary>
public sealed class ConfirmationHarness : IDisposable
{
    public const string Phone = "923001234567";

    public static bool AcceptanceEnabled => Environment.GetEnvironmentVariable("OTB_CONFIRM_ACCEPT") == "1";

    public readonly ManualClock Clock = new(new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero));
    public readonly Mock<IAiOrderAssistant> Ai = new();
    public readonly Mock<IWhatsAppSender> Sender = new();
    public readonly List<string> Sent = new();
    public readonly List<IReadOnlyList<string>> ButtonSets = new();

    /// <summary>Throw from the sender (once) when the next outbound text matches. Models a WhatsApp send failure after the write committed.</summary>
    public Func<string, bool>? FailNextSendWhen { get; set; }

    public FeatureOptions Features { get; } = new()
    {
        ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = false, SetupNudges = false, IndustryQuestion = false,
        ProductConfirmation = true,
    };

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly ServiceProvider _services;
    private readonly WebhookMessageGate _gate;

    public ConfirmationHarness()
    {
        Sender.Setup(s => s.SendTextMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>((_, text, _) => Record(text));
        Sender.Setup(s => s.SendButtonsMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, IReadOnlyList<string>, CancellationToken>((_, body, labels, _) => { ButtonSets.Add(labels); return Record(body); });
        Ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<AiAnalysisContext, string, CancellationToken>((_, m, _) => Task.FromResult(Analyze(m)));

        var services = new ServiceCollection();
        services.AddScoped<IAppDbContext>(_ => _dbFactory.CreateContext());
        _services = services.BuildServiceProvider();
        _gate = new WebhookMessageGate(_services.GetRequiredService<IServiceScopeFactory>());
    }

    private Task Record(string text)
    {
        Sent.Add(text);
        if (FailNextSendWhen is { } fail && fail(text))
        {
            FailNextSendWhen = null;
            throw new HttpRequestException("simulated WhatsApp send failure");
        }
        return Task.CompletedTask;
    }

    // Only "ORDER Shirt <n>" becomes an order draft; everything else is "unclear" (same convention as ConfirmationPolicyTests).
    private static AiMessageAnalysis Analyze(string m)
    {
        var order = Regex.Match(m, @"^ORDER Shirt (\d+)$");
        if (order.Success)
            return new AiMessageAnalysis
            {
                Intent = "new_order",
                IsOrderAttempt = true,
                Order = new AiOrderDraft
                {
                    CustomerName = "Sara",
                    Phone = "03001112222",
                    Items = { new AiOrderItemDraft { ProductName = "Shirt", Quantity = int.Parse(order.Groups[1].Value) } },
                },
            };
        return new AiMessageAnalysis { Intent = "unclear", IsOrderAttempt = false };
    }

    public AppDbContext NewDb() => _dbFactory.CreateContext();

    public ConversationEngine NewEngine(AppDbContext db) =>
        new(db, Ai.Object, Sender.Object, new Mock<IFounderAlertNotifier>().Object, features: Features, clock: Clock);

    /// <summary>One message, its own engine and DbContext.</summary>
    public async Task SendAsync(string text)
    {
        using var db = NewDb();
        await NewEngine(db).HandleIncomingMessageAsync(Phone, text, default);
    }

    /// <summary>One webhook message through the gate, the way the worker runs it. False = dropped as already processed.</summary>
    public Task<bool> DeliverAsync(string messageId, string text) =>
        _gate.RunOnceAsync(Phone, messageId, async () =>
        {
            using var db = NewDb();
            await NewEngine(db).HandleIncomingMessageAsync(Phone, text, default);
        }, default);

    public async Task OnboardAsync()
    {
        // Onboarding adds its first product directly; with product confirmation on it would wait for YES and "done" would drop it.
        var confirmProducts = Features.ProductConfirmation;
        Features.ProductConfirmation = false;
        foreach (var step in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "skip", "Shirt - 1800", "done" })
            await SendAsync(step);
        Features.ProductConfirmation = confirmProducts;
        // Track stock so a repeated write is visible as a double deduction.
        using var db = NewDb();
        (await db.Products.SingleAsync(p => p.Name == "Shirt")).StockQty = 100;
        await db.SaveChangesAsync();
    }

    /// <summary>An order saved through the normal draft + YES path.</summary>
    public async Task SaveOrderAsync(int quantity = 1)
    {
        await SendAsync($"ORDER Shirt {quantity}");
        await SendAsync("yes");
        // A second order for the same buyer is first checked as a possible duplicate ("1" = it is new, show the slip).
        if ((await SessionAsync()).State == ConversationState.AwaitingDuplicateOrderConfirmation)
        {
            await SendAsync("1");
            await SendAsync("yes");
        }
    }

    public async Task<(ConversationState State, SessionContextData Ctx)> SessionAsync()
    {
        using var db = NewDb();
        var session = await db.Sessions.AsNoTracking().SingleAsync();
        return (session.State, SessionContextData.FromJson(session.ContextJson));
    }

    public async Task<int> OrderCountAsync()
    {
        using var db = NewDb();
        return await db.Orders.CountAsync();
    }

    public async Task<int> ProductCountAsync(string name)
    {
        using var db = NewDb();
        return await db.Products.CountAsync(p => p.Name == name);
    }

    public void ClearSent()
    {
        Sent.Clear();
        ButtonSets.Clear();
    }

    public void Dispose()
    {
        _services.Dispose();
        _dbFactory.Dispose();
    }
}
