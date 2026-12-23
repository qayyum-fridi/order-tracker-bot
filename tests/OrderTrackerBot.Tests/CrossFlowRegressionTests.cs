using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Tests.Confirmation;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Several features chained in one seller session: each flow must end without leaving state that changes what the next one does.</summary>
public class CrossFlowRegressionTests : IDisposable
{
    private const string Phone = "923001234567";

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly Mock<ITurnInterpreter> _turn = new();
    private readonly List<string> _sent = new();

    public CrossFlowRegressionTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(Phone, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, sections, _) =>
                _sent.Add(body + "\n" + string.Join("\n", sections.SelectMany(s => s.Rows).Select(r => r.ToString()))))
            .Returns(Task.CompletedTask);
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _ai.Setup(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading());
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((new byte[3000], "image/jpeg"));
    }

    public void Dispose() => _dbFactory.Dispose();

    private async Task<ConversationEngine> OnboardAsync(AppDbContext db)
    {
        var plain = new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(), media: _media.Object, features: new FeatureOptions { LedgerOcr = true, ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = false });
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha.collections", "Lawn Suit - 3500", "done" })
            await plain.HandleIncomingMessageAsync(Phone, m, default);
        return new ConversationEngine(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(), media: _media.Object,
            features: new FeatureOptions { LedgerOcr = true, ModelFirst = "on", AiFirst = "on" }, turn: _turn.Object);
    }

    private void ModelReadsPictureAs(TurnAction? action) =>
        _turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsNotNull<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(action);

    private static TurnAction ProductPicture(string name, decimal price, string? sku = null)
    {
        var product = new AiNewProduct { Name = name, Price = price };
        if (sku is not null) product.Attributes["sku"] = sku;
        return new TurnAction { Action = TurnAction.AddProduct, Products = { product } };
    }

    private static Seller TheSeller(AppDbContext db) => db.Sellers.Include(s => s.Session).Single();
    private static SessionContextData Ctx(AppDbContext db) => SessionContextData.FromJson(TheSeller(db).Session!.ContextJson);

    private static async Task SetSessionAsync(AppDbContext db, ConversationState state, SessionContextData ctx)
    {
        var session = TheSeller(db).Session!;
        session.State = state;
        session.ContextJson = ctx.ToJson();
        session.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    private void ClearObservations()
    {
        _sent.Clear();
        _ai.Invocations.Clear();
        _media.Invocations.Clear();
    }

    // 1. ledger photo -> ignored -> product screenshot -> Yes -> Catalog
    [Fact]
    public async Task Ignored_ledger_photo_does_not_hijack_the_catalog_tap_after_a_product_save()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        ModelReadsPictureAs(new TurnAction { Action = TurnAction.RegisterPage });
        await engine.HandleImageMessageAsync(Phone, "ledger-photo", null, default);
        Assert.Equal(new[] { "ledger-photo" }, Ctx(db).PendingPictureMediaIds!);

        ModelReadsPictureAs(ProductPicture("Khaddar Shawl Premium", 8990));
        await engine.HandleImageMessageAsync(Phone, "product", null, default);
        Assert.Null(Ctx(db).PendingPictureMediaIds);

        await engine.HandleIncomingMessageAsync(Phone, "✅ Yes", default);
        Assert.True(await db.Products.AnyAsync(p => p.Name.Contains("Khaddar")), string.Join("\n---\n", _sent));

        ClearObservations();
        await engine.HandleIncomingMessageAsync(Phone, "📋 Catalog", default);

        _media.Verify(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _ai.Verify(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(_sent, m => m.Contains("Khaddar") && m.Contains("Lawn Suit"));
    }

    // A real WhatsApp tap arrives as its bare value with the id of the prompt that sent it: "Catalog" from another message is not the word "catalog".
    [Fact]
    public async Task A_tap_from_another_prompt_is_not_a_picture_label()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        ModelReadsPictureAs(null);
        await engine.RunTurnAsync(Phone, null, null, () => engine.HandleImageMessageAsync(Phone, "old-photo", null, default), default);
        Assert.NotNull(Ctx(db).PendingPicturePromptId);

        ClearObservations();
        await engine.RunTurnAsync(Phone, "catalog", "some-older-prompt", () => engine.HandleIncomingMessageAsync(Phone, "catalog", default), default);

        _media.Verify(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Null(Ctx(db).PendingPictureMediaIds);
    }

    // 2. duplicate product screenshot
    [Fact]
    public async Task Duplicate_product_screenshot_by_name_warns_before_yes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);

        ClearObservations();
        ModelReadsPictureAs(ProductPicture("LAWN - SUIT", 3500));
        await engine.HandleImageMessageAsync(Phone, "dup", null, default);

        Assert.Contains(_sent, m => m.Contains("pehle se catalog mein"));
        Assert.Equal(1, await db.Products.CountAsync());
    }

    [Fact]
    public async Task Duplicate_product_screenshot_by_site_sku_warns_and_does_not_make_a_second_listing()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        ModelReadsPictureAs(ProductPicture("Sapphire Khaddar Shawl", 8990, "U3PEK24V1"));
        await engine.HandleImageMessageAsync(Phone, "first", null, default);
        await engine.HandleIncomingMessageAsync(Phone, "Yes", default);
        Assert.Equal(2, await db.Products.CountAsync());

        ClearObservations();
        ModelReadsPictureAs(ProductPicture("Khaddar Shawl New Arrival", 8990, "u3pek24v1"));
        await engine.HandleImageMessageAsync(Phone, "second", null, default);
        Assert.Contains(_sent, m => m.Contains("pehle se catalog mein") && m.Contains("Sapphire Khaddar Shawl"));

        await engine.HandleIncomingMessageAsync(Phone, "Yes", default);
        Assert.Equal(2, await db.Products.CountAsync());
    }

    // 3. ledger photo -> [Roznamcha]
    [Fact]
    public async Task Roznamcha_tap_on_the_ledger_prompt_runs_the_ledger_reader()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        ModelReadsPictureAs(new TurnAction { Action = TurnAction.RegisterPage });
        await engine.HandleImageMessageAsync(Phone, "ledger-photo", null, default);

        ClearObservations();
        await engine.HandleIncomingMessageAsync(Phone, "📒 Roznamcha", default);

        _ai.Verify(a => a.ReadPictureAsync(PictureLabels.Ledger, It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Once);
        _turn.Verify(t => t.UnderstandAsync(It.IsAny<TurnContext>(), "📒 Roznamcha", null, It.IsAny<CancellationToken>()), Times.Never);
    }

    // 4. product choice tap
    [Theory]
    [InlineData("Silk Suit Rs.8500")]
    [InlineData("🔹 Silk Suit Rs.8500")]
    public async Task Product_choice_tap_resolves_the_draft_without_a_clash_or_an_internal_name(string tap)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        db.Products.Add(new Product { SellerId = TheSeller(db).Id, Name = "Silk Suit", Price = 8500, UnitType = "piece", UnitQty = 1 });
        await SetSessionAsync(db, ConversationState.AwaitingOrderMissingFields, new SessionContextData
        {
            PendingOrder = new PendingOrderData
            {
                CustomerName = "Sara", Phone = "03001234567",
                Items = { new PendingOrderItemData { ProductName = "silky", Quantity = 1, UnitPrice = -1 } }
            },
            PendingMissingField = "ProductChoice",
            PendingNewProductName = "silky",
            ProductSuggestions = new() { new ProductSuggestion { Title = "Silk Suit Rs.8500", Label = "Silk Suit" } },
        });

        ClearObservations();
        await engine.HandleIncomingMessageAsync(Phone, tap, default);

        var ctx = Ctx(db);
        Assert.Null(ctx.ClashText);
        Assert.Null(ctx.ClashRequest);
        Assert.NotEqual("ProductChoice", ctx.PendingMissingField);
        Assert.Contains(ctx.PendingOrder!.Items, i => i.ProductName.Contains("Silk Suit"));
        Assert.DoesNotContain(_sent, m => m.Contains("ProductChoice"));
    }

    [Theory]
    [InlineData("ProductChoice")]
    [InlineData("VariantChoice")]
    [InlineData("PriceChoice")]
    [InlineData("DeliveryChoice")]
    [InlineData("CustomerMatch")]
    [InlineData("NewProductPrice")]
    [InlineData("MappedProductName")]
    [InlineData("CustomerName")]
    [InlineData("SomeFieldAddedLater")]
    public void No_internal_field_or_state_name_reaches_resume_text_or_the_model_situation(string field)
    {
        var ctx = new SessionContextData { PendingMissingField = field, PendingOrder = new PendingOrderData() };
        var seller = new Seller { WhatsAppPhoneNumber = Phone, OnboardingComplete = true, Session = new ConversationSession { State = ConversationState.AwaitingOrderMissingFields } };

        Assert.DoesNotContain(field, ConversationEngine.GuidanceFor(ConversationState.AwaitingOrderMissingFields, ctx, seller));
        Assert.DoesNotContain(field, ConversationEngine.DescribeVoiceSituation(seller, ctx));
    }

    [Fact]
    public void No_state_name_reaches_resume_text_or_the_model_situation()
    {
        foreach (var state in Enum.GetValues<ConversationState>().Where(s => s != ConversationState.Idle))
        {
            var ctx = new SessionContextData();
            var seller = new Seller { WhatsAppPhoneNumber = Phone, OnboardingComplete = true, Session = new ConversationSession { State = state } };
            Assert.DoesNotContain(state.ToString(), ConversationEngine.GuidanceFor(state, ctx, seller));
            Assert.DoesNotContain(state.ToString(), ConversationEngine.DescribeVoiceSituation(seller, ctx));
        }
    }

    // 5. OTB-1005
    [Theory]
    [InlineData(ConversationState.AwaitingModelStatusConfirmation)]
    [InlineData(ConversationState.AwaitingVoiceConfirmation)]
    [InlineData(ConversationState.OnboardingAddProduct)]
    [InlineData(ConversationState.Idle)]
    public async Task After_a_failed_message_the_seller_is_still_onboarded_and_menu_works(ConversationState stuckIn)
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await SetSessionAsync(db, stuckIn, new SessionContextData
        {
            ModelEdit = new ModelEditData { Kind = TurnAction.Undo },
            PendingVoiceSteps = new() { "expense 500 chai" },
            PendingPictureMediaIds = new() { "old-photo" },
            PendingPictureAt = DateTime.UtcNow,
            ShortcutsOff = true,
        });

        await engine.RecoverAfterFailureAsync(Phone);

        var seller = TheSeller(db);
        Assert.True(seller.OnboardingComplete);
        Assert.Equal("Ayesha Collections", seller.BusinessName);
        Assert.Equal(ConversationState.Idle, seller.Session!.State);
        var ctx = Ctx(db);
        Assert.Null(ctx.ModelEdit);
        Assert.Null(ctx.PendingVoiceSteps);
        Assert.Null(ctx.PendingPictureMediaIds);
        Assert.True(ctx.ShortcutsOff);

        ClearObservations();
        await engine.HandleIncomingMessageAsync(Phone, "Menu", default);
        Assert.NotEmpty(_sent);
        Assert.DoesNotContain(_sent, m => m.Contains("\"start\" likhein"));
    }

    [Fact]
    public async Task A_failed_message_does_not_throw_away_an_unsaved_order_draft()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        await SetSessionAsync(db, ConversationState.AwaitingOrderConfirmation, new SessionContextData
        {
            PendingOrder = new PendingOrderData { CustomerName = "Sara" },
            ModelEdit = new ModelEditData { Kind = TurnAction.Undo },
        });

        await engine.RecoverAfterFailureAsync(Phone);

        Assert.Equal(ConversationState.AwaitingOrderConfirmation, TheSeller(db).Session!.State);
        Assert.Equal("Sara", Ctx(db).PendingOrder?.CustomerName);
        Assert.Null(Ctx(db).ModelEdit);
    }

    // The lifecycle contract itself: an abandoned question's payload must not survive into a later question and be run by its YES.
    [Fact]
    public async Task An_abandoned_screenshot_product_is_not_saved_by_a_later_unrelated_yes()
    {
        using var db = _dbFactory.CreateContext();
        var engine = await OnboardAsync(db);
        ModelReadsPictureAs(ProductPicture("Abandoned Shawl", 4200));
        await engine.HandleImageMessageAsync(Phone, "product", null, default);
        Assert.NotNull(Ctx(db).ModelEdit);

        await engine.HandleIncomingMessageAsync(Phone, "band karo", default);
        Assert.Equal(ConversationState.Idle, TheSeller(db).Session!.State);
        Assert.Null(Ctx(db).ModelEdit);
        Assert.False(await db.Products.AnyAsync(p => p.Name.Contains("Abandoned")));
    }

    [Fact]
    public void Every_session_field_is_either_durable_or_cleared_by_ClearTransientState()
    {
        var ctx = new SessionContextData();
        var writable = typeof(SessionContextData).GetProperties().Where(p => p.CanWrite).Select(p => p.Name).ToHashSet();
        Assert.Empty(SessionContextData.DurableFields.Except(writable));

        ctx.ShortcutsOff = true;
        ctx.LearnedPhrases = new() { ["a"] = "menu" };
        ctx.ResolvedTaps = new() { "p|Yes" };
        ctx.PendingOrder = new PendingOrderData();
        ctx.ModelEdit = new ModelEditData();
        ctx.PendingProductJson = "[]";
        ctx.ModelQueue.Add(new QueuedModelTurn(new TurnAction { Action = TurnAction.ShowCatalog }, "catalog"));

        ctx.ClearTransientState();

        var fresh = new SessionContextData();
        foreach (var property in typeof(SessionContextData).GetProperties().Where(p => p.CanWrite && !SessionContextData.DurableFields.Contains(p.Name)))
            Assert.Equal(JsonSerializer.Serialize(property.GetValue(fresh)), JsonSerializer.Serialize(property.GetValue(ctx)));
        Assert.True(ctx.ShortcutsOff);
        Assert.NotNull(ctx.LearnedPhrases);
        Assert.NotNull(ctx.ResolvedTaps);
    }

    // looks_like_ledger needs 4+ rows, whatever the reader's flag says.
    [Theory]
    [InlineData(true, 1, false)]
    [InlineData(true, 3, false)]
    [InlineData(true, 4, true)]
    [InlineData(true, null, true)]
    [InlineData(false, 12, false)]
    public void Ledger_needs_four_rows(bool flag, int? rows, bool expected) =>
        Assert.Equal(expected, ConversationEngine.LooksLikeRegisterPage(new AiMessageAnalysis { LooksLikeLedger = flag, LedgerRows = rows }));
}
