using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// A text reply that quotes a photo the seller sent ("try again") reads that photo again; a photo that can no longer be fetched gets a re-send request.
public class QuotedPhotoRereadTests : IDisposable
{
    private const string Phone = "923001234567";
    private const string PhotoMessageId = "wamid.photo1";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();

    public void Dispose() => _dbFactory.Dispose();

    private async Task<ConversationEngine> SetUpAsync(RecentPhoto? kept)
    {
        var db = _dbFactory.CreateContext();
        var ctx = new SessionContextData();
        if (kept is not null) ctx.RecentPhotos = new List<RecentPhoto> { kept };
        db.Sellers.Add(new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = "Ali Store", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle, ContextJson = ctx.ToJson() }
        });
        await db.SaveChangesAsync();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        var images = new Mock<IImagePreprocessor>();
        images.Setup(i => i.Prepare(It.IsAny<byte[]>(), It.IsAny<string>()))
            .Returns((byte[] bytes, string mime) => new PreparedImage(bytes, mime, ImageProblem.None));
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        return new ConversationEngine(db, _ai.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), media: _media.Object, images: images.Object);
    }

    private static RecentPhoto Photo(DateTime at, string mediaId = "m1") => new(PhotoMessageId, mediaId, at);

    [Fact]
    public async Task Try_again_quoting_a_stored_photo_reads_that_photo_again_with_the_reply_as_its_note()
    {
        _media.Setup(m => m.DownloadAsync("m1", It.IsAny<CancellationToken>())).ReturnsAsync(((byte[] Bytes, string MimeType)?)(new byte[] { 9, 9, 9 }, "image/png"));
        var engine = await SetUpAsync(Photo(DateTime.UtcNow));

        await engine.HandleIncomingMessageAsync(Phone, "try again", default, null, PhotoMessageId);

        _media.Verify(m => m.DownloadAsync("m1", It.IsAny<CancellationToken>()), Times.Once);
        _ai.Verify(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(),
            It.Is<AiImageInput>(i => i.Caption == "try again"), It.IsAny<CancellationToken>()), Times.Once);
        Assert.DoesNotContain(_sent, m => m.Contains("Kya karna hai"));
    }

    [Fact]
    public async Task Quoted_photo_older_than_the_window_asks_for_it_to_be_sent_again()
    {
        var engine = await SetUpAsync(Photo(DateTime.UtcNow.AddDays(-30)));

        await engine.HandleIncomingMessageAsync(Phone, "dobara check karo", default, null, PhotoMessageId);

        _media.Verify(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _ai.Verify(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(_sent, m => m.Contains(MessageTemplates.Get("media.013")));
    }

    [Fact]
    public async Task Quoted_photo_whose_media_can_no_longer_be_downloaded_asks_for_it_to_be_sent_again()
    {
        _media.Setup(m => m.DownloadAsync("m1", It.IsAny<CancellationToken>())).ReturnsAsync(((byte[] Bytes, string MimeType)?)null);
        var engine = await SetUpAsync(Photo(DateTime.UtcNow));

        await engine.HandleIncomingMessageAsync(Phone, "try again", default, null, PhotoMessageId);

        _media.Verify(m => m.DownloadAsync("m1", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains(_sent, m => m.Contains(MessageTemplates.Get("media.013")));
        Assert.DoesNotContain(_sent, m => m.Contains("Kya karna hai"));
    }
}
