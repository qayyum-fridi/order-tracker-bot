using Microsoft.EntityFrameworkCore;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Time;
using OrderTrackerBot.Infrastructure.Ai;
using OrderTrackerBot.Infrastructure.Persistence;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Monthly AI unit quota (text 1, voice note 1 for the transcript and 1 more when the model reads it) and gpt-transcribe duration pricing.</summary>
public class AiQuotaTests : IDisposable
{
    private const string Phone = "923001110077";

    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly Mock<IFounderAlertNotifier> _founder = new();
    private readonly Mock<IAudioTranscriber> _transcriber = new();
    private readonly Mock<IWhatsAppMediaClient> _media = new();
    private readonly List<string> _sent = new();

    public AiQuotaTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, text, _) => _sent.Add(text)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, body, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendListMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<MenuSection>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, IReadOnlyList<MenuSection>, CancellationToken>((_, body, _, _, _) => _sent.Add(body)).Returns(Task.CompletedTask);
        _transcriber.Setup(t => t.IsConfigured).Returns(true);
        _transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("meri baat suno zara");
        _media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ((byte[] Bytes, string MimeType)?)(new byte[4096], "audio/ogg; codecs=opus"));
    }

    public void Dispose() => _dbFactory.Dispose();

    private ConversationEngine Engine(AppDbContext db, AiQuotaOptions quota) =>
        new(db, _ai.Object, _sender.Object, _founder.Object, new BillingOptions { Enabled = false }, _media.Object,
            transcriber: _transcriber.Object, aiQuota: quota);

    private static async Task OnboardAsync(ConversationEngine engine)
    {
        foreach (var m in new[] { "start", "Roman Urdu", "Setup shuru karein", "Ayesha Collections", "Lahore, Clothing, @ayesha", "Lawn Suit - 3500", "done", "Sirf dukaan par" })
            await engine.HandleIncomingMessageAsync(Phone, m, default);
    }

    /// <summary>Sets this month's AI usage directly. The period is set to the current month so the lazy monthly reset does not clear it.</summary>
    private static async Task SetUsageAsync(AppDbContext db, int used)
    {
        var seller = await db.Sellers.FirstAsync(s => s.WhatsAppPhoneNumber == Phone);
        seller.ImagePeriodStart = SellerClock.CurrentMonthRangeUtc(null, DateTime.UtcNow).StartUtc;
        seller.AiUnitsUsed = used;
        await db.SaveChangesAsync();
    }

    private static Task<Domain.Entities.Seller> SellerAsync(AppDbContext db) => db.Sellers.AsNoTracking().FirstAsync(s => s.WhatsAppPhoneNumber == Phone);

    [Fact]
    public async Task Free_text_at_the_limit_gets_the_guide_and_no_model_call()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new AiQuotaOptions { Free = 5 });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 5);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "meri baat suno zara", default);

        Assert.Single(_sent, m => m.Contains("AI units poori ho gayi hain") && m.Contains("orders today"));
        _ai.Verify(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(5, (await SellerAsync(db)).AiUnitsUsed);
    }

    [Fact]
    public async Task Typed_commands_stay_free_at_the_limit()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new AiQuotaOptions { Free = 5 });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 5);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "orders today", default);

        Assert.DoesNotContain(_sent, m => m.Contains("AI units"));
        Assert.Equal(5, (await SellerAsync(db)).AiUnitsUsed);
    }

    [Fact]
    public async Task Voice_at_the_limit_is_not_transcribed_and_costs_nothing()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new AiQuotaOptions { Free = 5 });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 5);
        _sent.Clear();

        await engine.HandleAudioMessageAsync(Phone, "voice-1");

        Assert.Single(_sent, m => m.Contains("AI units ki hadd poori ho gayi hai"));
        _transcriber.Verify(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(5, (await SellerAsync(db)).AiUnitsUsed);
    }

    [Fact]
    public async Task Free_text_takes_one_unit_and_the_eighty_percent_notice_is_sent_once()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new AiQuotaOptions { Free = 10 });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 7);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear" });
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "meri baat suno zara", default);

        Assert.Equal(8, (await SellerAsync(db)).AiUnitsUsed);
        Assert.Single(_sent, m => m.Contains("10 AI units mein se 8 istemal ho chuki hain"));
    }

    // --- A free seller is never sent to "subscribe", which only answers that the account is free ---

    [Fact]
    public void The_free_plan_has_3000_units_a_month() => Assert.Equal(3000, new AiQuotaOptions().Free);

    [Fact]
    public async Task A_free_seller_at_the_limit_is_shown_taps_commands_and_support_never_subscribe()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new AiQuotaOptions { Free = 5 });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 5);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "meri baat suno zara", default);
        await engine.HandleAudioMessageAsync(Phone, "voice-1");

        Assert.Equal(2, _sent.Count(m => m.Contains("Is mahine ki 5 AI units") && m.Contains("naya order") && m.Contains("support")));
        Assert.DoesNotContain(_sent, m => m.Contains("subscribe"));
        // Every command the reply names really runs without the AI.
        foreach (var command in new[] { "naya order", "orders today", "mark 3 shipped", "menu", "support" }) Assert.NotNull(CommandParser.TryParse(command));
    }

    [Fact]
    public async Task A_billed_seller_below_Pro_is_still_told_how_to_upgrade()
    {
        using var db = _dbFactory.CreateContext();
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founder.Object, new BillingOptions { Enabled = true, FreeSellerLimit = 0 }, _media.Object,
            transcriber: _transcriber.Object, aiQuota: new AiQuotaOptions { Trial = 5 });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 5);
        _sent.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "meri baat suno zara", default);

        Assert.Single(_sent, m => m.Contains("AI units poori") && m.Contains("subscribe"));
    }

    // --- A call that fails costs nothing ---

    [Fact]
    public async Task A_failed_text_reading_gives_its_unit_back()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new AiQuotaOptions { Free = 100 });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 7);
        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { AiUnavailable = true });

        for (var i = 0; i < 3; i++) await engine.HandleIncomingMessageAsync(Phone, "meri baat suno zara", default);

        _ai.Verify(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), "meri baat suno zara", It.IsAny<CancellationToken>()), Times.Exactly(3));
        Assert.Equal(7, (await SellerAsync(db)).AiUnitsUsed);
    }

    [Fact]
    public async Task A_text_reading_that_throws_leaves_no_unit_used()
    {
        using (var db = _dbFactory.CreateContext())
        {
            var engine = Engine(db, new AiQuotaOptions { Free = 100 });
            await OnboardAsync(engine);
            await SetUsageAsync(db, 7);
            _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException("OpenAI did not answer"));
            await Assert.ThrowsAsync<TimeoutException>(() => engine.HandleIncomingMessageAsync(Phone, "meri baat suno zara", default));
            await db.SaveChangesAsync();
        }
        using var fresh = _dbFactory.CreateContext();
        Assert.Equal(7, (await SellerAsync(fresh)).AiUnitsUsed);
    }

    [Theory]
    [InlineData(false, 7)]   // the understanding call and every reader after it are down
    [InlineData(true, 8)]    // the understanding call answered: one unit, whatever a later call does
    public async Task Model_first_reading_is_paid_only_when_it_answers(bool answers, int expected)
    {
        using var db = _dbFactory.CreateContext();
        var turn = new Mock<ITurnInterpreter>();
        var engine = new ConversationEngine(db, _ai.Object, _sender.Object, _founder.Object, new BillingOptions { Enabled = false }, _media.Object,
            transcriber: _transcriber.Object, aiQuota: new AiQuotaOptions { Free = 100 }, turn: turn.Object,
            features: new FeatureOptions { ModelFirst = "on", ShortcutButtons = false, SetupNudges = false, IndustryQuestion = false });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 7);
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(answers ? new TurnAction { Action = TurnAction.HelpOrChat } : null);
        turn.Invocations.Clear();

        await engine.HandleIncomingMessageAsync(Phone, "meri baat suno zara", default);

        Assert.NotEmpty(turn.Invocations);
        Assert.Equal(expected, (await SellerAsync(db)).AiUnitsUsed);
    }

    [Fact]
    public async Task A_voice_note_that_could_not_be_transcribed_gives_both_units_back()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new AiQuotaOptions { Free = 100 });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 7);
        _transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        await engine.HandleAudioMessageAsync(Phone, "voice-1");

        Assert.Equal(7, (await SellerAsync(db)).AiUnitsUsed);
    }

    [Fact]
    public async Task A_voice_note_that_timed_out_gives_both_units_back()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new AiQuotaOptions { Free = 100 });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 7);
        _transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await engine.HandleAudioMessageAsync(Phone, "voice-1");

        Assert.Equal(7, (await SellerAsync(db)).AiUnitsUsed);
    }

    [Fact]
    public async Task A_transcribed_voice_note_whose_reading_failed_pays_for_the_transcript_only()
    {
        using var db = _dbFactory.CreateContext();
        var engine = Engine(db, new AiQuotaOptions { Free = 100 });
        await OnboardAsync(engine);
        await SetUsageAsync(db, 7);

        _ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { AiUnavailable = true });

        await engine.HandleAudioMessageAsync(Phone, "voice-1");

        Assert.Equal(8, (await SellerAsync(db)).AiUnitsUsed);
    }

    [Fact]
    public void Gpt_transcribe_is_priced_by_audio_duration()
    {
        const string answer = """{"text":"orders today","usage":{"type":"duration","seconds":120}}""";
        var prices = new Dictionary<string, AiTokenRate>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpt-transcribe"] = new() { AudioUsdPerMinute = 0.0045m }
        };

        Assert.Equal(120.0, AiUsageHandler.ParseAudioSeconds(answer));
        Assert.Null(AiUsageHandler.ParseAudioSeconds("""{"text":"x","usage":{"type":"tokens","input_tokens":4}}"""));
        Assert.Equal(0.009m, AiUsageHandler.EstimateAudioUsd(prices, "gpt-transcribe", 120.0));
        Assert.Null(AiUsageHandler.EstimateAudioUsd(prices, "whisper-1", 120.0));
    }
}
