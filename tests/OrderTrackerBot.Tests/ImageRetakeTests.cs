using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// A blurry or dark picture is not sent to the paid vision call: the seller is asked for a clearer one.
public class ImageRetakeTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly List<string> _sent = new();

    public void Dispose() => _dbFactory.Dispose();

    private async Task<(ConversationEngine Engine, Mock<IAiOrderAssistant> Ai, Mock<IImagePreprocessor> Images)> SetUpAsync(ImageProblem problem, byte[]? resized = null)
    {
        var db = _dbFactory.CreateContext();
        db.Sellers.Add(new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = "Ali Store", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle, ContextJson = new SessionContextData().ToJson() }
        });
        await db.SaveChangesAsync();
        var sender = new Mock<IWhatsAppSender>();
        sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
        var media = new Mock<IWhatsAppMediaClient>();
        media.Setup(m => m.DownloadAsync("m1", It.IsAny<CancellationToken>())).ReturnsAsync((new byte[] { 9, 9, 9 }, "image/png"));
        var images = new Mock<IImagePreprocessor>();
        images.Setup(i => i.Prepare(It.IsAny<byte[]>(), It.IsAny<string>())).Returns(new PreparedImage(resized ?? new byte[] { 9, 9, 9 }, "image/jpeg", problem));
        var ai = new Mock<IAiOrderAssistant>();
        var engine = new ConversationEngine(db, ai.Object, sender.Object, Mock.Of<IFounderAlertNotifier>(), media: media.Object, images: images.Object);
        return (engine, ai, images);
    }

    [Theory]
    [InlineData(ImageProblem.TooBlurry, "dhundli")]
    [InlineData(ImageProblem.TooDark, "andheri")]
    public async Task A_bad_picture_asks_for_a_retake_and_never_reaches_the_vision_call(ImageProblem problem, string word)
    {
        var (engine, ai, _) = await SetUpAsync(problem);

        await engine.HandleImageMessageAsync(Phone, "m1", null, default);

        Assert.Contains(_sent, m => m.Contains(word));
        ai.Verify(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
        ai.Verify(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
