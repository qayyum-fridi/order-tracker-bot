using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Monthly picture quota: 1 unit a picture, 3 for a price-list / register read, checked before the download, reset each Pakistan-time month.</summary>
public class ImageQuotaTests : IDisposable
{
    private const string Phone = "923001110001";

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IFounderAlertNotifier> _founder = new();
    private readonly Mock<IAudioTranscriber> _transcriber = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly List<string> _sent = new();
    private int _downloads;

    public ImageQuotaTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        _transcriber.Setup(t => t.IsConfigured).Returns(true);
        _transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("orders today");
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { var bytes = new byte[4096]; bytes[0] = (byte)(++_downloads); return ((byte[] Bytes, string MimeType)?)(bytes, "image/jpeg"); });
        // The picture reader answers, so every picture counts as a paid read that ran.
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { LooksLikeLedger = true, LedgerRows = 10 });
        _ai.Setup(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPictureReading());
    }

    public void Dispose() => _dbFactory.Dispose();

    private ConversationEngine Engine(AppDbContext db, ImageQuotaOptions? quota, BillingOptions? billing = null) =>
        new(db, _ai.Object, _sender.Object, _founder.Object, billing ?? new BillingOptions { Enabled = false }, _media.Object,
            transcriber: _transcriber.Object, imageQuota: quota, features: new FeatureOptions { LedgerOcr = true, ShortcutButtons = false, ConfirmButtons = false, SuggestionButtons = false });

    private static async Task OnboardAsync(ConversationEngine engine)
    {
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha", "Lawn Suit - 3500", "done", "Sirf dukaan par" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
    }

    private static Task<Domain.Entities.Seller> SellerAsync(AppDbContext db) => db.Sellers.AsNoTracking().FirstAsync(s => s.WhatsAppPhoneNumber == Phone);

    [Theory]
    [InlineData(null)]
    [InlineData("products")]
    [InlineData("kharcha")]
    [InlineData("roznamcha")]
    public async Task A_picture_the_AI_gave_no_answer_for_costs_nothing(string? caption)
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new ImageQuotaOptions { Free = 10 });
        await OnboardAsync(engine);
        _ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { AiUnavailable = true });
        _ai.Setup(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AiPictureReading?)null);

        await engine.HandleImageMessageAsync(Phone, "img-1", caption);

        Assert.Equal(0, (await SellerAsync(db)).ImagesUsed);
    }

    [Fact]
    public async Task A_picture_over_the_quota_is_refused_before_the_download_and_the_paid_read()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new ImageQuotaOptions { Free = 2 });
        await OnboardAsync(engine);
        _sent.Clear();

        await engine.HandleImageMessageAsync(Phone, "img-1", null);
        await engine.HandleImageMessageAsync(Phone, "img-2", null);
        await engine.HandleImageMessageAsync(Phone, "img-3", null);

        Assert.Equal(2, _downloads);   // the third was refused before the download
        _ai.Verify(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Single(_sent, m => m.Contains("2 screenshots ki hadd poori"));
        Assert.Equal(2, (await SellerAsync(db)).ImagesUsed);   // a read that ran is not given back, even when it found nothing
    }

    [Fact]
    public async Task The_eighty_percent_notice_is_sent_once_a_month()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new ImageQuotaOptions { Free = 10 });
        await OnboardAsync(engine);

        for (var i = 1; i <= 7; i++) await engine.HandleImageMessageAsync(Phone, $"img-{i}", null);
        Assert.DoesNotContain(_sent, m => m.Contains("istemal ho chuki hain"));

        await engine.HandleImageMessageAsync(Phone, "img-8", null);
        await engine.HandleImageMessageAsync(Phone, "img-9", null);

        Assert.Single(_sent, m => m.Contains("10 screenshots mein se 8 istemal ho chuki hain, 2 baqi hain"));
        Assert.NotNull((await SellerAsync(db)).ImageQuotaWarnedAt);
    }

    [Fact]
    public async Task At_the_limit_pictures_stop_but_text_and_voice_still_work()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new ImageQuotaOptions { Free = 1 });
        await OnboardAsync(engine);
        await engine.HandleImageMessageAsync(Phone, "img-1", null);
        _sent.Clear();

        await engine.HandleImageMessageAsync(Phone, "img-2", null);
        Assert.Single(_sent, m => m.Contains("hadd poori ho gayi"));

        _sent.Clear();
        await engine.HandleIncomingMessageAsync(Phone, "orders today", default);
        await engine.HandleAudioMessageAsync(Phone, "voice-1");

        Assert.DoesNotContain(_sent, m => m.Contains("screenshots ki hadd"));
        Assert.NotEmpty(_sent);
        _transcriber.Verify(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task The_same_picture_is_charged_once()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new ImageQuotaOptions { Free = 10 });
        await OnboardAsync(engine);

        await engine.HandleImageMessageAsync(Phone, "img-same", null);
        await engine.HandleImageMessageAsync(Phone, "img-same", null);

        Assert.Equal(1, (await SellerAsync(db)).ImagesUsed);
    }

    [Fact]
    public async Task A_price_list_read_costs_three_units_in_total_and_a_repeat_does_not_charge_again()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new ImageQuotaOptions { Free = 10 });
        await OnboardAsync(engine);

        await engine.HandleImageMessageAsync(Phone, "menu-1", "products");
        Assert.Equal(ImageQuotaOptions.HeavyReadUnits, (await SellerAsync(db)).ImagesUsed);

        await engine.HandleImageMessageAsync(Phone, "menu-1", "products");   // same picture again (a tap, a resend)
        Assert.Equal(ImageQuotaOptions.HeavyReadUnits, (await SellerAsync(db)).ImagesUsed);

        await engine.HandleImageMessageAsync(Phone, "menu-2", "products");   // another picture is charged in full
        Assert.Equal(2 * ImageQuotaOptions.HeavyReadUnits, (await SellerAsync(db)).ImagesUsed);
    }

    [Fact]
    public async Task A_register_page_read_costs_three_units()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new ImageQuotaOptions { Free = 10 });
        await OnboardAsync(engine);

        await engine.HandleImageMessageAsync(Phone, "page-1", "ledger");

        Assert.Equal(3, (await SellerAsync(db)).ImagesUsed);
    }

    [Fact]
    public async Task A_picture_with_no_paid_read_gives_its_unit_back()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new ImageQuotaOptions { Free = 10 });
        await OnboardAsync(engine);

        await engine.HandleImageMessageAsync(Phone, "q-1", "yeh color milega?");   // a question about a product: no read
        Assert.Equal(0, (await SellerAsync(db)).ImagesUsed);

        _media.Setup(m => m.DownloadAsync("lost", It.IsAny<CancellationToken>())).ReturnsAsync(((byte[] Bytes, string MimeType)?)null);
        await engine.HandleImageMessageAsync(Phone, "lost", null);   // the download failed
        Assert.Equal(0, (await SellerAsync(db)).ImagesUsed);
    }

    [Fact]
    public async Task A_new_month_starts_a_new_count()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new ImageQuotaOptions { Free = 2 });
        await OnboardAsync(engine);
        await engine.HandleImageMessageAsync(Phone, "img-1", null);
        await engine.HandleImageMessageAsync(Phone, "img-2", null);

        var seller = await db.Sellers.FirstAsync();
        seller.ImagePeriodStart = DateTime.UtcNow.AddMonths(-1);
        seller.ImageQuotaWarnedAt = DateTime.UtcNow.AddMonths(-1);
        await db.SaveChangesAsync();
        _sent.Clear();

        await engine.HandleImageMessageAsync(Phone, "img-3", null);

        Assert.DoesNotContain(_sent, m => m.Contains("hadd poori"));
        var after = await SellerAsync(db);
        Assert.Equal(1, after.ImagesUsed);
        Assert.Null(after.ImageQuotaWarnedAt);
        Assert.True(after.ImagePeriodStart > DateTime.UtcNow.AddMonths(-1));
    }

    [Fact]
    public async Task Each_plan_has_its_own_limit_and_its_own_message()
    {
        using var db = _dbFactory.CreateContext();
        var quota = new ImageQuotaOptions { Trial = 1, Basic = 2, Pro = 3, Free = 4 };
        var engine = Engine(db, quota, new BillingOptions { Enabled = true });
        await OnboardAsync(engine);
        var seller = await db.Sellers.FirstAsync();
        seller.SubscriptionActiveUntil = DateTime.UtcNow.AddDays(10);
        await db.SaveChangesAsync();

        // Trial: 1 picture, then the upgrade message.
        seller.Plan = SubscriptionPlan.Trial; seller.SubscriptionActiveUntil = null; await db.SaveChangesAsync();
        await engine.HandleImageMessageAsync(Phone, "t-1", null);
        _sent.Clear();
        await engine.HandleImageMessageAsync(Phone, "t-2", null);
        Assert.Single(_sent, m => m.Contains("1 screenshots ki hadd poori") && m.Contains("'subscribe'") && m.Contains("Pro: Rs.600"));

        // Pro: 3 pictures, then the support message (nothing higher to buy).
        seller.Plan = SubscriptionPlan.Pro; seller.SubscriptionActiveUntil = DateTime.UtcNow.AddDays(10); seller.ImagesUsed = 3; await db.SaveChangesAsync();
        _sent.Clear();
        await engine.HandleImageMessageAsync(Phone, "p-1", null);
        Assert.Single(_sent, m => m.Contains("3 screenshots ki hadd poori") && m.Contains("'support'") && !m.Contains("Pro: Rs."));

        // Basic: 2.
        seller.Plan = SubscriptionPlan.Basic; seller.ImagesUsed = 2; await db.SaveChangesAsync();
        _sent.Clear();
        await engine.HandleImageMessageAsync(Phone, "b-1", null);
        Assert.Single(_sent, m => m.Contains("2 screenshots ki hadd poori") && m.Contains("'subscribe'"));
    }

    [Fact]
    public async Task Without_quota_options_nothing_is_counted_or_refused()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, null);
        await OnboardAsync(engine);

        for (var i = 0; i < 5; i++) await engine.HandleImageMessageAsync(Phone, $"img-{i}", null);

        Assert.Equal(0, (await SellerAsync(db)).ImagesUsed);
        Assert.Equal(5, _downloads);
    }

    [Fact]
    public void The_quota_messages_fill_their_slots()
    {
        Assert.Contains("8 istemal", MessageTemplates.Get("usage.005", 10, 8, 2));
        Assert.Contains("Rs.600", MessageTemplates.Get("usage.006", 30, "600", "1 January"));
        Assert.Contains("1 January", MessageTemplates.Get("usage.007", 30, "1 January"));
    }
}
