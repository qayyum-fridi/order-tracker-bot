using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderTrackerBot.Api;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Ai;
using OrderTrackerBot.Infrastructure.Backup;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>What a production install gets from the files it is set up with: docker-compose.yml, .env.production.example, appsettings.json, /health/ready.</summary>
public class DeploymentConfigTests
{
    private static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OrderTrackerBot.sln"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, relative);
    }

    private static HashSet<string> ComposeVariables() =>
        Regex.Matches(File.ReadAllText(RepoFile("docker-compose.yml")), @"\$\{([A-Z0-9_]+)").Select(m => m.Groups[1].Value).ToHashSet();

    private static HashSet<string> EnvKeys(string file) =>
        File.ReadAllLines(RepoFile(file)).Select(l => Regex.Match(l, @"^([A-Z0-9_]+)=")).Where(m => m.Success).Select(m => m.Groups[1].Value).ToHashSet();

    [Fact]
    public void Compose_exposes_every_quota_with_the_same_default_as_the_code()
    {
        var compose = File.ReadAllText(RepoFile("docker-compose.yml"));
        foreach (var (section, options) in new (string, object)[] { (AiQuotaOptions.SectionName, new AiQuotaOptions()), (ImageQuotaOptions.SectionName, new ImageQuotaOptions()) })
            foreach (var property in options.GetType().GetProperties())
                Assert.Matches($@"{section}__{property.Name}: ""\$\{{[A-Z_]+:-{property.GetValue(options)}\}}""", compose);
    }

    [Fact]
    public void Appsettings_matches_the_quota_defaults_and_switches_backups_on()
    {
        var settings = new ConfigurationBuilder().AddJsonFile(RepoFile("src/OrderTrackerBot.Api/appsettings.json")).Build();
        Assert.Equal(300, settings.GetSection(ImageQuotaOptions.SectionName).Get<ImageQuotaOptions>()!.Free);
        Assert.Equal(300, new ImageQuotaOptions().Free);
        Assert.Contains("IMAGE_QUOTA_FREE=300", File.ReadAllLines(RepoFile(".env.production.example")));
        Assert.Equal(3000, settings.GetSection(AiQuotaOptions.SectionName).Get<AiQuotaOptions>()!.Free);
        Assert.True(settings.GetSection(BackupOptions.SectionName).Get<BackupOptions>()!.Enabled);
        Assert.True(new BackupOptions().Enabled);
        Assert.Contains("${BACKUP_ENABLED:-true}", File.ReadAllText(RepoFile("docker-compose.yml")));
    }

    [Theory]
    [InlineData("FOUNDER_ALERTS_WEBHOOK_URL")]
    [InlineData("ADMIN_API_KEY")]
    [InlineData("SUPPORT_WHATSAPP_NUMBER")]
    [InlineData("SUPPORT_EMAIL")]
    [InlineData("SUPPORT_HOURS")]
    public void The_production_template_names_the_alert_admin_and_support_settings(string key) =>
        Assert.Contains(key, EnvKeys(".env.production.example"));

    [Fact]
    public void Every_key_of_the_production_template_is_read_by_compose() =>
        Assert.Empty(EnvKeys(".env.production.example").Except(ComposeVariables()));

    [Theory]
    [InlineData("sk-proj-Ab12Cd34Ef56Gh78Ij90", 200, "configured")]
    [InlineData("", 503, "missing")]
    [InlineData("   ", 503, "missing")]
    [InlineData("sk-your-key-here-000000000", 503, "placeholder")]
    [InlineData("ChangeMe_Strong123!", 503, "placeholder")]
    [InlineData("<openai key>", 503, "placeholder")]
    [InlineData("sk-xxxxxxxxxxxxxxxxxxxxxxxx", 503, "placeholder")]
    [InlineData("test", 503, "placeholder")]
    public async Task Ready_answers_503_until_a_real_looking_OpenAi_key_is_set_and_never_shows_it(string key, int status, string state)
    {
        var openAi = new FakeOpenAi(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var options = Options.Create(new OpenAiOptions { ApiKey = key });

        var (code, body) = await ReadyAsync(options, new OpenAiKeyCheck(new HttpClient(openAi), options, TimeProvider.System));

        Assert.Equal(status, code);
        Assert.Equal(status == 200 ? 1 : 0, openAi.Calls);
        Assert.Contains($"\"openai_key\":\"{state}\"", body);
        if (key.Trim().Length > 4) Assert.DoesNotContain(key, body);
    }

    private const string LiveLookingKey = "sk-proj-Ab12Cd34Ef56Gh78Ij90";

    [Theory]
    [InlineData(200, 200, "configured")]
    [InlineData(401, 503, "rejected")]
    [InlineData(403, 200, "configured")]
    [InlineData(429, 200, "unverified")]
    [InlineData(500, 200, "unverified")]
    [InlineData(0, 200, "unverified")] // no network
    public async Task Ready_flags_a_key_OpenAi_refuses_but_not_an_OpenAi_outage(int openAiStatus, int status, string state)
    {
        var openAi = new FakeOpenAi(_ => openAiStatus == 0 ? throw new HttpRequestException("offline") : new HttpResponseMessage((HttpStatusCode)openAiStatus));
        var options = Options.Create(new OpenAiOptions { ApiKey = LiveLookingKey });

        var (code, body) = await ReadyAsync(options, new OpenAiKeyCheck(new HttpClient(openAi), options, TimeProvider.System));

        Assert.Equal(status, code);
        Assert.Contains($"\"openai_key\":\"{state}\"", body);
        Assert.DoesNotContain(LiveLookingKey, body);
        Assert.Equal("GET https://api.openai.com/v1/models", openAi.Last);
    }

    [Fact]
    public async Task Probes_share_one_cached_key_check_and_a_replaced_answer_is_asked_again_later()
    {
        var status = HttpStatusCode.Unauthorized;
        var openAi = new FakeOpenAi(_ => new HttpResponseMessage(status));
        var clock = new MovableClock();
        var check = new OpenAiKeyCheck(new HttpClient(openAi), Options.Create(new OpenAiOptions { ApiKey = LiveLookingKey }), clock);

        Assert.All(await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => check.VerdictAsync())), v => Assert.Equal(OpenAiKeyVerdict.Rejected, v));
        Assert.Equal(1, openAi.Calls);

        status = HttpStatusCode.InternalServerError;
        clock.Now += OpenAiKeyCheck.KeepAnswer;
        Assert.Equal(OpenAiKeyVerdict.Unverified, await check.VerdictAsync());

        status = HttpStatusCode.OK;
        clock.Now += OpenAiKeyCheck.KeepNoAnswer;
        Assert.Equal(OpenAiKeyVerdict.Accepted, await check.VerdictAsync());
        Assert.Equal(3, openAi.Calls);
    }

    private static async Task<(int Status, string Body)> ReadyAsync(IOptions<OpenAiOptions> options, OpenAiKeyCheck check)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        await (await Readiness.Check(options, check, default)).ExecuteAsync(http);
        http.Response.Body.Position = 0;
        return (http.Response.StatusCode, await new StreamReader(http.Response.Body).ReadToEndAsync());
    }

    private sealed class MovableClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeOpenAi(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls;
        public string? Last;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Last = $"{request.Method} {request.RequestUri}";
            return Task.FromResult(answer(request));
        }
    }

    [Fact]
    public void Another_provider_behind_BaseUrl_may_use_its_own_key_form() =>
        Assert.Equal(OpenAiKeyState.Configured, new OpenAiOptions { BaseUrl = "http://localhost:4000/v1", ApiKey = "local-gateway-token" }.KeyState);
}
