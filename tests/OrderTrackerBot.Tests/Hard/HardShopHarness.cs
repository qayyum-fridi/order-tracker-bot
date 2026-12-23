using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;

namespace OrderTrackerBot.Tests.Hard;

/// <summary>
/// One seeded shop for the hard suites: Ayesha (order, Rs.5000) and Bilal (order, Rs.5000), both pending and unpaid.
/// The model's answers are scripted per message, so no key is needed: these tests pin what the engine does with an answer.
/// </summary>
internal sealed class HardShopHarness : IDisposable
{
    public const string Phone = "923001234567";

    private readonly TestDbContextFactory _factory = new();
    public AppDbContext Db { get; }
    public Seller Seller { get; }
    public List<string> Sent { get; } = new();
    public Dictionary<string, TurnAction> Model { get; } = new();
    public Mock<IAiOrderAssistant> Ai { get; } = new();
    public Mock<IWhatsAppSender> Sender { get; } = new();
    public int AyeshaOrder { get; }
    public int BilalOrder { get; }
    public bool MvpOnly { get; set; } = true;
    public bool ShortcutButtons { get; set; }

    public HardShopHarness()
    {
        Db = _factory.CreateContext();
        Seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "Clothing", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle } };
        Db.Sellers.Add(Seller);
        Db.SaveChanges();
        var suit = new Product { SellerId = Seller.Id, Name = "Lawn Suit", Price = 5000 };
        Db.Products.AddRange(suit,
            new Product { SellerId = Seller.Id, Name = "Chiffon Dupatta", Price = 1200 },
            new Product { SellerId = Seller.Id, Name = "Gift Box", Price = 1500 });
        Db.SaveChanges();
        var ids = new List<int>();
        foreach (var (name, phone) in new[] { ("Ayesha Bibi", "03331112233"), ("Bilal Ahmed", "03215557788") })
        {
            var customer = new Customer { SellerId = Seller.Id, Name = name, Phone = phone, Address = "Multan" };
            Db.Customers.Add(customer);
            Db.SaveChanges();
            var order = new Order { SellerId = Seller.Id, CustomerId = customer.Id, CreatedAt = DateTime.UtcNow.AddHours(-3 + ids.Count), Subtotal = 5000, Total = 5000 };
            order.Items.Add(new OrderItem { ProductId = suit.Id, ProductNameSnapshot = "Lawn Suit", UnitPrice = 5000, Quantity = 1 });
            Db.Orders.Add(order);
            Db.SaveChanges();
            ids.Add(order.Id);
        }
        (AyeshaOrder, BilalOrder) = (ids[0], ids[1]);

        Sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => Sent.Add(t)).Returns(Task.CompletedTask);
        Sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => Sent.Add(b)).Returns(Task.CompletedTask);
        Sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, b, _, _, _) => Sent.Add(b)).Returns(Task.CompletedTask);
        Ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        Ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        Ai.Setup(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading());
    }

    private ConversationEngine Engine(string? transcript = null, bool modelFirst = true)
    {
        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TurnContext _, string text, AiImageInput? _, CancellationToken _) => Model.GetValueOrDefault(text));
        var media = new Mock<IWhatsAppMediaClient>();
        media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new byte[3000], transcript is null ? "image/jpeg" : "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.SetupGet(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(transcript ?? "");
        return new ConversationEngine(Db, Ai.Object, Sender.Object, Mock.Of<IFounderAlertNotifier>(), media: media.Object, transcriber: transcriber.Object,
            features: new FeatureOptions { ModelFirst = modelFirst ? "on" : "off", MvpOnly = MvpOnly, ShortcutButtons = ShortcutButtons, ConfirmButtons = false, SuggestionButtons = false, VoiceAck = false },
            turn: turn.Object);
    }

    public Task Say(string message) => Engine().HandleIncomingMessageAsync(Phone, message, default);

    public Task Say(string message, TurnAction understood)
    {
        Model[message] = understood;
        return Say(message);
    }

    public Task Hear(string transcript, TurnAction understood)
    {
        Model[transcript] = understood;
        return Engine(transcript).HandleAudioMessageAsync(Phone, "voice-1");
    }

    /// <summary>A picture read by the picture pipeline (no understanding call), as in PictureIntentAcceptanceTests.</summary>
    public Task Photo(string? caption = null) => Engine(modelFirst: false).HandleImageMessageAsync(Phone, "photo-1", caption);

    /// <summary>An uncaptioned picture read by the understanding call.</summary>
    public Task Screenshot(TurnAction understood)
    {
        Model[""] = understood;
        return Engine().HandleImageMessageAsync(Phone, "shot-1", null);
    }

    public Task<Order> OrderById(int id) => Db.Orders.AsNoTracking().Include(o => o.Items).Include(o => o.Customer).SingleAsync(o => o.Id == id);
    public Task<int> OrderCount() => Db.Orders.CountAsync();
    public ConversationState State => Seller.Session!.State;
    public SessionContextData Ctx => SessionContextData.FromJson(Seller.Session!.ContextJson);

    /// <summary>Everything a message could silently damage, in one comparable string.</summary>
    public async Task<string> Fingerprint()
    {
        var orders = await Db.Orders.AsNoTracking().OrderBy(o => o.Id).Select(o => $"{o.Id}:{o.Status}:{o.PaymentStatus}:{o.AmountPaid}:{o.Total}:{o.TrackingNumber}").ToListAsync();
        var products = await Db.Products.AsNoTracking().OrderBy(p => p.Id).Select(p => $"{p.Name}:{p.Price}:{p.IsActive}:{p.StockQty}").ToListAsync();
        var customers = await Db.Customers.AsNoTracking().OrderBy(c => c.Id).Select(c => $"{c.Name}:{c.Phone}:{c.Address}:{c.DeletedAt}").ToListAsync();
        return string.Join("|", orders.Concat(products).Concat(customers)) + "|expenses=" + await Db.Expenses.CountAsync();
    }

    public static TurnAction Order(string name, string product, int quantity, string phone = "03001234567", decimal? delivery = null) => new()
    {
        Action = TurnAction.CreateOrder,
        Orders = { new AiOrderDraft { CustomerName = name, Phone = phone, DeliveryCharge = delivery, Items = { new AiOrderItemDraft { ProductName = product, MatchedCatalogProductName = product, Quantity = quantity } } } },
    };

    public void Dispose()
    {
        Db.Dispose();
        _factory.Dispose();
    }
}
