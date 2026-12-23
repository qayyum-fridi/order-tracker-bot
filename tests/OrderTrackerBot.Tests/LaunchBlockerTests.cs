using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

// The four launch blockers of docs/mvp-e2e-test-cases.md (B1-B4). The model's answer is given; only the engine's own rules decide.
public sealed class LaunchBlockerTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly AppDbContext _db;
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<ITurnInterpreter> _turn = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly Mock<IAudioTranscriber> _transcriber = new();
    private readonly List<string> _sent = new();
    private int _notes;

    public LaunchBlockerTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, b, _, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        _transcriber.Setup(t => t.IsConfigured).Returns(true);
        _db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "City Mobiles", OnboardingComplete = true, Session = new ConversationSession { State = ConversationState.Idle } };
        _db.Sellers.Add(seller);
        _db.SaveChanges();
        foreach (var (name, price) in new[] { ("Samsung A15", 52000m), ("Samsung A25", 78000m), ("Charger", 1200m), ("Blue Shirt", 1800m), ("Red Shirt", 1900m) })
            _db.Products.Add(new Product { SellerId = seller.Id, Name = name, Price = price });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _dbFactory.Dispose();
    }

    private ConversationEngine Engine() => new(_db, new Mock<IAiOrderAssistant>().Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(), media: _media.Object,
        features: new FeatureOptions { ModelFirst = "on", MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false }, transcriber: _transcriber.Object, turn: _turn.Object);

    private Task TypeAsync(string message) => Engine().HandleIncomingMessageAsync(Phone, message, default);

    private Task SpeakAsync(string transcript)
    {
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ((byte[] Bytes, string MimeType)?)(System.Text.Encoding.UTF8.GetBytes($"note-{++_notes}" + new string('.', 4096)), "audio/ogg"));
        _transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(transcript);
        return Engine().HandleAudioMessageAsync(Phone, "media", $"wamid-{_notes}");
    }

    private Task SayAsync(string message, TurnAction understood)
    {
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), message, It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>())).ReturnsAsync(understood);
        return TypeAsync(message);
    }

    private SessionContextData Ctx() => SessionContextData.FromJson(_db.Sessions.AsNoTracking().Single().ContextJson);

    private static TurnAction Order(string product, int quantity = 1, string address = "Murree Road", decimal? delivery = null) => new()
    {
        Action = TurnAction.CreateOrder,
        Orders =
        {
            new AiOrderDraft
            {
                CustomerName = "Rizwan", Phone = "03335557778", Address = address, DeliveryCharge = delivery,
                Items = { new AiOrderItemDraft { ProductName = product, Quantity = quantity } },
            },
        },
    };

    private async Task DraftAsync() => await SayAsync("Rizwan, 1 Charger, 03335557778, Murree Road", Order("Charger"));

    // B1

    [Theory]
    [InlineData("yes")]
    [InlineData("haan")]
    [InlineData("Haan.")]
    [InlineData("ہاں")]
    public async Task Yes_to_the_cancel_question_cancels_and_never_saves(string yes)
    {
        await DraftAsync();
        await TypeAsync("❌ Cancel");
        Assert.Contains(MessageTemplates.Get("midflow.cancelask"), _sent[^1]);

        await TypeAsync(yes);

        Assert.Empty(_db.Orders);
        Assert.Null(Ctx().PendingOrder);
    }

    [Fact]
    public async Task Spoken_yes_to_the_cancel_question_cancels()
    {
        await DraftAsync();
        await TypeAsync("❌ Cancel");

        await SpeakAsync("haan");

        Assert.Empty(_db.Orders);
        Assert.Null(Ctx().PendingOrder);
    }

    [Fact]
    public async Task No_to_the_cancel_question_keeps_the_draft_and_the_next_yes_saves_it()
    {
        await DraftAsync();
        await TypeAsync("❌ Cancel");

        await TypeAsync("nahi");
        Assert.NotNull(Ctx().PendingOrder);

        await TypeAsync("yes");
        Assert.Equal(1, await _db.Orders.CountAsync());
    }

    [Fact]
    public async Task A_yes_after_something_else_was_said_answers_the_order_again()
    {
        await DraftAsync();
        await TypeAsync("❌ Cancel");
        await TypeAsync("ok");

        await TypeAsync("yes");

        Assert.Equal(1, await _db.Orders.CountAsync());
    }

    // B2

    [Theory]
    [InlineData(null)]
    [InlineData("order 5 baje ka")]
    public async Task An_order_screenshot_becomes_a_draft_with_the_pictures_figures(string? caption)
    {
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsNotNull<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Order("Charger", 2, delivery: 250));

        await Engine().HandleImageMessageAsync(Phone, "shot", caption, default);

        var draft = Assert.IsType<PendingOrderData>(Ctx().PendingOrder);
        Assert.Equal(("Rizwan", 2, 250m), (draft.CustomerName, draft.Items.Single().Quantity, draft.DeliveryCharge));
        Assert.Empty(_db.Orders); // shown for Save, never saved from the picture alone
    }

    [Fact]
    public async Task A_figure_the_seller_did_not_type_is_still_refused_for_text()
    {
        await SayAsync("Rizwan, 1 Charger, 03335557778, Murree Road", Order("Charger", delivery: 250));

        Assert.Null(Ctx().PendingOrder);
    }

    // B3

    [Theory]
    [InlineData("Rizwan, 1 Charger, 03335557778, House 5 Murree Road", "House 5 Murree Road")]
    [InlineData("Rizwan, 1 Charger, 03335557778, House 5 Murree Road", "House No 5, Murree Road")] // address reworded by the model
    [InlineData("Rizwan, Charger, 03335557778, Phase 4 DHA", "Phase 4 DHA")]
    public async Task The_house_number_is_not_the_quantity(string message, string address)
    {
        await SayAsync(message, Order("Charger", address: address));

        Assert.Equal(1, Assert.IsType<PendingOrderData>(Ctx().PendingOrder).Items.Single().Quantity);
    }

    [Fact]
    public async Task A_quantity_the_model_dropped_is_still_asked_about()
    {
        await SayAsync("Rizwan, 5 Charger, 03335557778, Murree Road", Order("Charger"));

        Assert.Null(Ctx().PendingOrder);
    }

    // B4

    [Theory]
    [InlineData("Samsung A15")] // the model copied a catalog name
    [InlineData("Samsung")]     // the model kept the seller's word
    public async Task A_name_two_products_share_is_asked_not_guessed(string fromModel)
    {
        await SayAsync("Rizwan, 1 Samsung, 03335557778, Murree Road", Order(fromModel));

        Assert.Contains("Samsung A15", _sent[^1]);
        Assert.Contains("Samsung A25", _sent[^1]);

        await TypeAsync("2");
        Assert.Equal(("Samsung A25", 78000m), (Ctx().PendingOrder!.Items.Single().ProductName, Ctx().PendingOrder!.Items.Single().UnitPrice));
    }

    [Theory]
    [InlineData("Rizwan, 1 Samsung A15, 03335557778, Murree Road", "Samsung A15")]
    [InlineData("Rizwan, 1 samsung a-15, 03335557778, Murree Road", "Samsung A15")]
    [InlineData("Rizwan, 1 neeli shirt, 03335557778, Murree Road", "Blue Shirt")]
    [InlineData("Rizwan, 1 charger, 03335557778, Murree Road", "Charger")]
    public async Task A_product_the_seller_did_name_is_not_asked_again(string message, string product)
    {
        await SayAsync(message, Order(product));

        Assert.Equal(product, Assert.IsType<PendingOrderData>(Ctx().PendingOrder).Items.Single().ProductName);
        Assert.Equal(ConversationState.AwaitingOrderConfirmation, _db.Sessions.AsNoTracking().Single().State);
    }
}
