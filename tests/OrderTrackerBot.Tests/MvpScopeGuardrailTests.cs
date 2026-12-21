using System.IO;
using Moq;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Application.Templates;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using Xunit;

namespace OrderTrackerBot.Tests;

// MVP scope guardrails: a switched-off feature answers "not active" for typed commands, the register (roznamcha) reading and spreadsheet
// uploads stay off by default, and a voice note that changes an order's status or a customer's details waits for YES.
public class MvpScopeGuardrailTests : IDisposable
{
    private const string Phone = "923001234567";
    private readonly TestDbContextFactory _dbFactory = new();
    private readonly Mock<IWhatsAppSender> _sender = new();
    private readonly Mock<IAiOrderAssistant> _ai = new();
    private readonly List<string> _sent = new();

    public MvpScopeGuardrailTests()
    {
        _sender.Setup(s => s.SendTextMessageAsync(Phone, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, t, _) => _sent.Add(t)).Returns(Task.CompletedTask);
        _sender.Setup(s => s.SendButtonsMessageAsync(Phone, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyList<string>, CancellationToken>((_, b, _, _) => _sent.Add(b)).Returns(Task.CompletedTask);
    }

    public void Dispose() => _dbFactory.Dispose();

    private ConversationEngine CreateEngine(AppDbContext db, FeatureOptions features) =>
        new(db, _ai.Object, _sender.Object, Mock.Of<IFounderAlertNotifier>(), features: features);

    private async Task<AppDbContext> SetupSellerAsync()
    {
        var db = _dbFactory.CreateContext();
        db.Sellers.Add(new Seller
        {
            WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", OnboardingComplete = true,
            Session = new ConversationSession { State = ConversationState.Idle },
        });
        await db.SaveChangesAsync();
        return db;
    }

    // The MVP flags are on in code only where the unit tests need them; every deployed config must switch them off.
    [Theory]
    [InlineData("src/OrderTrackerBot.Api/appsettings.json")]
    [InlineData("src/OrderTrackerBot.Api/appsettings.Staging.json")]
    [InlineData("src/OrderTrackerBot.Api/appsettings.Production.json")]
    public void Mvp_flags_are_off_in_every_deployed_config(string relativePath)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(FindRepoFile(relativePath)));
        var features = doc.RootElement.GetProperty("Features");
        foreach (var flag in new[] { "OldDataImport", "LedgerOcr", "Discounts", "Loyalty", "Payments" })
            Assert.False(features.GetProperty(flag).GetBoolean(), $"{flag} must be false in {relativePath}");
    }

    private static string FindRepoFile(string relativePath)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"{relativePath} not found above {AppContext.BaseDirectory}");
    }

    [Theory]
    [InlineData("discount list")]
    [InlineData("loyal customers")]
    [InlineData("payment link")]
    [InlineData("create loyalty")]
    public async Task Typed_command_of_a_switched_off_feature_answers_not_active(string message)
    {
        using var db = await SetupSellerAsync();
        var engine = CreateEngine(db, new FeatureOptions { MvpOnly = true, ShortcutButtons = false, SuggestionButtons = false });

        await engine.HandleIncomingMessageAsync(Phone, message, default);

        var sent = string.Join("\n", _sent);
        Assert.Contains(MessageTemplates.Get("feature.inactive"), sent);
    }

    [Fact]
    public async Task Spreadsheet_upload_is_not_processed_when_old_data_import_is_off()
    {
        using var db = await SetupSellerAsync();
        var engine = CreateEngine(db, new FeatureOptions { OldDataImport = false, MvpOnly = true });

        await engine.HandleDocumentMessageAsync(Phone, "media-1", "customers.xlsx", null, default);

        Assert.Contains(MessageTemplates.Get("feature.inactive"), string.Join("\n", _sent));
    }

    [Theory]
    [InlineData("mark 3 shipped")]
    [InlineData("order 12 advance 500")]
    [InlineData("Sara ka phone 03001234567")]
    public void Voice_status_payment_and_customer_edits_are_risky_steps(string step)
    {
        Assert.True(ActionRisk.IsRiskyStep(step));
    }

    [Theory]
    [InlineData("aaj ka hisaab")]
    [InlineData("expense 500 packaging")]
    public void Reports_and_expenses_are_not_forced_to_yes(string step)
    {
        Assert.False(ActionRisk.IsRiskyStep(step));
    }
}
