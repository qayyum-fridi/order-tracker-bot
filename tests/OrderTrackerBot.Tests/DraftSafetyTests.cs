using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Ai;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

// A draft waiting for YES is saved only by the seller's own yes and dropped only by an exact cancel word or the "Haan, cancel karein" tap:
// a word found inside a sentence does neither. No AI is configured here, so only the code's own rules decide.
public sealed class DraftSafetyTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();

    public void Dispose() => _dbFactory.Dispose();

    private async Task<(AppDbContext Db, Func<string, Task> Type, Func<string, Task> Speak)> AtConfirmationAsync()
    {
        var db = _dbFactory.CreateContext();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        db.Products.Add(new Product { SellerId = seller.Id, Name = "Shirt", Price = 1800 });
        var session = seller.Session!;
        session.State = ConversationState.AwaitingOrderConfirmation;
        session.ContextJson = new SessionContextData
        {
            PendingOrderAskedAt = DateTime.UtcNow,
            PendingOrder = new PendingOrderData { CustomerName = "Hina", Phone = "03001234567",
                Items = { new PendingOrderItemData { ProductName = "Shirt", Quantity = 1, UnitPrice = 1800 } } },
        }.ToJson();
        session.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        var ai = new Mock<IAiOrderAssistant>();
        ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        var media = new Mock<IWhatsAppMediaClient>();
        var said = "";
        var notes = 0;
        media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ((byte[] Bytes, string MimeType)?)(System.Text.Encoding.UTF8.GetBytes($"note-{++notes}" + new string('.', 4096)), "audio/ogg"));
        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.Setup(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => said);
        var features = new FeatureOptions { MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false, DynamicAnswers = true };
        ConversationEngine Engine() => new(db, ai.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), media: media.Object, features: features,
            transcriber: transcriber.Object);

        return (db,
            async text => await Engine().HandleIncomingMessageAsync(Phone, text, default),
            async transcript =>
            {
                said = transcript;
                await Engine().HandleAudioMessageAsync(Phone, "media-1", $"wamid-{transcript.Length}");
            });
    }

    private static async Task AssertDraftWaitsAsync(AppDbContext db)
    {
        var session = await db.Sessions.AsNoTracking().SingleAsync();
        Assert.Equal(0, await db.Orders.CountAsync());
        Assert.NotNull(SessionContextData.FromJson(session.ContextJson).PendingOrder);
    }

    [Theory]
    [InlineData("address change kar do ji")]
    [InlineData("ji pehle price batao")]
    [InlineData("ok lekin color badlo")]
    [InlineData("ha ye kis ka hai")]
    [InlineData("stop wali shirt")]
    [InlineData("cash mat likhna")]
    [InlineData("chhoro price wali baat")]
    public async Task ASpokenSentence_NeitherSavesNorDropsTheDraft(string transcript)
    {
        var (db, _, speak) = await AtConfirmationAsync();
        using var _db = db;

        await speak(transcript);

        await AssertDraftWaitsAsync(db);
    }

    [Theory]
    [InlineData("back side pe naam likhna hai")]
    [InlineData("chhoro price, 2 shirt kar do")]
    [InlineData("shuru se batata hun")]
    [InlineData("cancel hua tha pichla wala")]
    [InlineData("rehne do delivery, khud le jayegi")]
    [InlineData("back pack 2 aur dal do")]
    public async Task ASentenceOpeningWithALeavePhrase_AsksBeforeDropping(string message)
    {
        var (db, type, _) = await AtConfirmationAsync();
        using var _db = db;

        await type(message);

        await AssertDraftWaitsAsync(db);
        Assert.Contains(_sent, m => m.Contains(MessageTemplates.Get("midflow.cancelask")));

        await type(ConversationEngine.CancelDraftTap);

        Assert.Null(SessionContextData.FromJson((await db.Sessions.AsNoTracking().SingleAsync()).ContextJson).PendingOrder);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("nahi")]
    [InlineData("rehne do")]
    public async Task AnExactCancelWord_StillDropsAtOnce(string message)
    {
        var (db, type, _) = await AtConfirmationAsync();
        using var _db = db;

        await type(message);

        Assert.Null(SessionContextData.FromJson((await db.Sessions.AsNoTracking().SingleAsync()).ContextJson).PendingOrder);
    }
}
