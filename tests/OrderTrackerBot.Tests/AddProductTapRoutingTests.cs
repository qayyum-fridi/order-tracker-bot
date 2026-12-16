using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// "🛍️ Add product" under a save confirmation is an exact how-to command: it must not be read by the model, which answered it with the catalog.
public class AddProductTapRoutingTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<ITurnInterpreter> _turn = new();
    private readonly List<string> _sent = new();

    public AddProductTapRoutingTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        // What went wrong live: the model reads the tap as "show the catalog", and the loose-rule check says the how-to does not fit.
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TurnAction { Action = TurnAction.ShowCatalog });
        _ai.Setup(a => a.ConfirmCommandMatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
    }

    [Theory]
    [InlineData("🛍️ Add product", "on")]
    [InlineData("add product", "on")]
    [InlineData("🛍️ Add product", "off")]
    public async Task The_tap_opens_the_add_product_prompt_without_any_model_call(string message, string modelFirst)
    {
        using var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", OnboardingComplete = true, Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        db.SaveChanges();
        db.Products.Add(new Product { SellerId = seller.Id, Name = "Chiffon Dupatta", Price = 3500 });
        db.SaveChanges();

        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(),
            features: new FeatureOptions { ModelFirst = modelFirst, AiFirst = modelFirst, MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false },
            turn: _turn.Object);
        await engine.HandleIncomingMessageAsync(Phone, message, default);

        var sent = string.Join("\n", _sent);
        Assert.Contains("Product add karne ke tareeqe", sent);
        Assert.DoesNotContain("Chiffon Dupatta", sent);
        _turn.Verify(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()), Times.Never);
        _ai.Verify(a => a.ConfirmCommandMatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("🛍️ Add product", true)]
    [InlineData("new products", true)]
    [InlineData("product kaise add karun", false)]
    [InlineData("add product aur catalog bhi dikhao", false)]
    public void Only_the_anchored_syntax_is_an_exact_how_to(string message, bool exact) =>
        Assert.Equal(exact, CommandParser.IsExactHowTo(message));

    public void Dispose() => _dbFactory.Dispose();
}
