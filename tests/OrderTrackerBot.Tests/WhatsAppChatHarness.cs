using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OrderTrackerBot.Api;
using OrderTrackerBot.Api.Controllers;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Ai;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Infrastructure;
using OrderTrackerBot.Infrastructure.Persistence;
using OrderTrackerBot.Infrastructure.WhatsApp;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// One seller's phone. Cloud API webhook payloads go through the real controller, inbox, queue, worker service, sender gate and engine, and the
/// replies leave through the real <see cref="WhatsAppSender"/> to a fake Graph API. So the buttons tapped here are the ones WhatsApp would have
/// shown. The feature flags are the live ones (appsettings.json). OpenAI is a table: what the model answers to a text, a picture or a voice note.
/// </summary>
internal sealed class WhatsAppChatHarness : IAsyncDisposable
{
    private static int _phones;

    /// <summary>A number of its own: the per-sender lock is shared by the whole process, so another test class on the same number would look like an earlier message.</summary>
    public readonly string Phone = $"92300{7_000_000 + Interlocked.Increment(ref _phones)}";

    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"otb-chat-{Guid.NewGuid():N}.db");
    private readonly ServiceProvider _services;
    private readonly WebhookWorkQueue _queue = new();
    private readonly WebhookInbox _inbox;
    private readonly WebhookWorkerService _worker;
    private readonly FakeGraph _graph = new();
    private int _next;

    public FeatureOptions Features { get; } = LiveFeatures();
    /// <summary>What the understanding call answers for a text or a transcript. A text that is not here gets no answer (the AI is down).</summary>
    public Dictionary<string, TurnAction> Model { get; } = new();
    /// <summary>What the understanding call reads in a picture, by media id.</summary>
    public Dictionary<string, TurnAction> Pictures { get; } = new();
    /// <summary>What the picture reader (second step) answers, by media id.</summary>
    public Dictionary<string, AiMessageAnalysis> PictureAnalysis { get; } = new();
    /// <summary>What the labelled read ("this is a product") answers, by media id; it is given the seller's words that went along.</summary>
    public Dictionary<string, Func<string?, AiPictureReading>> PictureReadings { get; } = new();
    /// <summary>What the speech model hears in a voice note, by media id.</summary>
    public Dictionary<string, string?> Transcripts { get; } = new();
    /// <summary>How long the understanding call takes.</summary>
    public TimeSpan ModelDelay { get; set; }
    public List<string> ModelCalls { get; } = new();

    /// <summary>Pictures and voice notes with real bytes, by media id. Any other id gets stand-in bytes that only the mocks can read.</summary>
    public Dictionary<string, (byte[] Bytes, string MimeType)> MediaFiles { get; } = new();

    /// <param name="live">Set: the real OpenAI services, and the real WhatsApp for every reply when a test phone is configured. Null: offline.</param>
    public WhatsAppChatHarness(LiveE2ESettings? live = null)
    {
        _graph.Live = live is { SendsToWhatsApp: true } ? live : null;
        using (var db = Db()) db.Database.EnsureCreated();

        var ai = new Mock<IAiOrderAssistant>();
        ai.Setup(a => a.AnalyzeMessageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiMessageAnalysis { Intent = "unclear", AiUnavailable = true });
        ai.Setup(a => a.AnalyzeImageAsync(It.IsAny<AiAnalysisContext>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AiAnalysisContext _, AiImageInput image, CancellationToken _) => PictureAnalysis.GetValueOrDefault(MediaIdIn(image.Bytes)) ?? new AiMessageAnalysis { Intent = "unclear" });
        ai.Setup(a => a.ReadPictureAsync(It.IsAny<string>(), It.IsAny<AiImageInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, AiImageInput image, CancellationToken _) => PictureReadings.GetValueOrDefault(MediaIdIn(image.Bytes))?.Invoke(image.Caption) ?? new AiPictureReading());

        var turn = new Mock<ITurnInterpreter>();
        turn.Setup(t => t.UnderstandAsync(It.IsAny<TurnContext>(), It.IsAny<string>(), It.IsAny<AiImageInput?>(), It.IsAny<CancellationToken>()))
            .Returns(async (TurnContext _, string text, AiImageInput? image, CancellationToken ct) =>
            {
                lock (ModelCalls) ModelCalls.Add(image is null ? text : MediaIdIn(image.Bytes));
                if (ModelDelay > TimeSpan.Zero) await Task.Delay(ModelDelay, ct);
                return image is null ? Model.GetValueOrDefault(text) : Pictures.GetValueOrDefault(MediaIdIn(image.Bytes));
            });

        var media = new Mock<IWhatsAppMediaClient>();
        media.Setup(m => m.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => MediaFiles.TryGetValue(id, out var file) ? file : (Encoding.UTF8.GetBytes(id.PadRight(4096)), Transcripts.ContainsKey(id) ? "audio/ogg" : "image/jpeg"));

        var transcriber = new Mock<IAudioTranscriber>();
        transcriber.Setup(t => t.IsConfigured).Returns(true);
        transcriber.Setup(t => t.TranscribeAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[] audio, string _, IReadOnlyList<string>? _, CancellationToken _) => Transcripts.GetValueOrDefault(MediaIdIn(audio)));

        var services = new ServiceCollection();
        if (live is not null)
        {
            services.AddLogging();
            services.AddInfrastructure(live.Configuration($"Data Source={_dbFile}"));
            services.AddSingleton(Features);
        }
        services.AddScoped<IAppDbContext>(_ => Db());
        services.AddScoped<WebhookMessageGate>();
        services.AddSingleton(Mock.Of<IIssueReporter>());
        if (live is not null)
        {
            services.AddScoped<IWhatsAppSender>(_ => Sender());
            services.AddSingleton(media.Object);
        }
        else services.AddScoped(p => new ConversationEngine(p.GetRequiredService<IAppDbContext>(), ai.Object, Sender(), Mock.Of<IFounderAlertNotifier>(),
            features: Features, turn: turn.Object, media: media.Object, transcriber: transcriber.Object));
        _services = services.BuildServiceProvider();
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        _inbox = new WebhookInbox(scopes, _queue);
        _worker = new WebhookWorkerService(_queue, _inbox, scopes, NullLogger<WebhookWorkerService>.Instance);
        _worker.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await _worker.StopAsync(CancellationToken.None);
        _worker.Dispose();
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbFile);
    }

    private static string MediaIdIn(byte[] bytes) => Encoding.UTF8.GetString(bytes).Trim();

    private static FeatureOptions LiveFeatures([CallerFilePath] string here = "")
    {
        var settings = Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "OrderTrackerBot.Api", "appsettings.json");
        return new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(settings)).Build().GetSection(FeatureOptions.SectionName).Get<FeatureOptions>()!;
    }

    public AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_dbFile}").Options);

    public async Task<T> QueryAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        using var db = Db();
        return await query(db);
    }

    /// <summary>A shop that finished its setup, with these products.</summary>
    public async Task SeedAsync(params (string Name, decimal Price)[] products)
    {
        using var db = Db();
        var seller = new Seller { WhatsAppPhoneNumber = Phone, BusinessName = "Ayesha Collection", BusinessType = "clothing", SalesMode = "delivery", OnboardingComplete = true, Session = new ConversationSession { State = ConversationState.Idle } };
        db.Sellers.Add(seller);
        await db.SaveChangesAsync();
        foreach (var (name, price) in products) db.Products.Add(new Product { SellerId = seller.Id, Name = name, Price = price });
        await db.SaveChangesAsync();
    }

    public async Task<int> SeedOrderAsync(string customer, decimal total)
    {
        using var db = Db();
        var seller = await db.Sellers.SingleAsync();
        var order = new Order
        {
            SellerId = seller.Id, Customer = new Customer { SellerId = seller.Id, Name = customer, Phone = "03001112222", Address = "Lahore" },
            Subtotal = total, Total = total, Items = { new OrderItem { ProductNameSnapshot = "Suit", Quantity = 1, UnitPrice = total } },
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    public async Task<(ConversationState State, SessionContextData Ctx)> SessionAsync() =>
        await QueryAsync(async db => { var s = await db.Sessions.AsNoTracking().SingleAsync(); return (s.State, SessionContextData.FromJson(s.ContextJson)); });

    /// <summary>Everything a message could have written in the shop's records.</summary>
    public Task<string> RecordsAsync() => QueryAsync(async db => string.Join("|",
        await db.Orders.CountAsync(), await db.Customers.CountAsync(), await db.Products.CountAsync(), await db.Expenses.CountAsync()));

    // ---- what the seller does ----

    public string NewId() => $"wamid.in{Interlocked.Increment(ref _next)}";

    public object Text(string text, string? id = null, string? quoting = null) => quoting is null
        ? new { id = id ?? NewId(), from = Phone, type = "text", text = new { body = text } }
        : new { id = id ?? NewId(), from = Phone, type = "text", text = new { body = text }, context = new { id = quoting } };

    public object Tap(Option option, string? id = null) => option.IsRow
        ? new { id = id ?? NewId(), from = Phone, type = "interactive", context = new { id = option.MessageId }, interactive = new { type = "list_reply", list_reply = new { id = option.Id, title = option.Title } } }
        : new { id = id ?? NewId(), from = Phone, type = "interactive", context = new { id = option.MessageId }, interactive = new { type = "button_reply", button_reply = new { id = option.Id, title = option.Title } } };

    public object Photo(string mediaId, string? caption = null) => new { id = NewId(), from = Phone, type = "image", image = new { id = mediaId, mime_type = "image/jpeg", caption } };

    public object Voice(string mediaId) => new { id = NewId(), from = Phone, type = "audio", audio = new { id = mediaId, mime_type = "audio/ogg" } };

    /// <summary>POSTs the messages in one webhook payload. The worker handles them in the background.</summary>
    public async Task PostAsync(params object[] messages)
    {
        var controller = new WhatsAppWebhookController(Options.Create(new WhatsAppOptions()), NullLogger<WhatsAppWebhookController>.Instance, _inbox,
            Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Development"), Mock.Of<IIssueReporter>())
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        controller.HttpContext.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { entry = new[] { new { changes = new[] { new { value = new { messages } } } } } }));
        Assert.IsType<OkResult>(await controller.Receive(CancellationToken.None));
    }

    /// <summary>Waits until every accepted message was handled, then returns what the bot said since the last call.</summary>
    public async Task<string> SettleAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (await QueryAsync(db => db.PendingWebhookMessages.AnyAsync()))
        {
            Assert.True(DateTime.UtcNow < deadline, "the worker did not finish");
            await Task.Delay(5);
        }
        var said = SaidSince(_heard);
        LastTurn = _graph.Sent.Skip(_heard).Select(Describe).ToList();
        _heard = _graph.Count;
        AssertEveryTitleFits();
        return said;
    }

    private int _heard;

    /// <summary>The messages the bot sent in the last turn, one per message.</summary>
    public IReadOnlyList<string> LastTurn { get; private set; } = Array.Empty<string>();

    /// <summary>Why Meta did not take a message of the bot; empty when every one got 200 and a wamid (always empty offline).</summary>
    public IReadOnlyList<string> Refused => _graph.Refused;

    public async Task<string> SendAsync(params object[] messages)
    {
        await PostAsync(messages);
        return await SettleAsync();
    }

    public Task<string> SayAsync(string text) => SendAsync(Text(text));
    public Task<string> TapAsync(string title) => SendAsync(Tap(Button(title)));
    public Task<string> SendPhotoAsync(string mediaId, string? caption = null) => SendAsync(Photo(mediaId, caption));

    public Task<string> SpeakAsync(string transcript)
    {
        var id = $"note-{NewId()}";
        Transcripts[id] = transcript;
        return SendAsync(Voice(id));
    }

    // ---- what the seller sees ----

    /// <summary>One tappable option: the message it belongs to and the id / title WhatsApp echoes back.</summary>
    internal sealed record Option(string MessageId, string Id, string Title, bool IsRow);

    public IReadOnlyList<Option> AllOptions()
    {
        var found = new List<Option>();
        var sent = _graph.Sent;
        for (var i = 0; i < sent.Count; i++)
        {
            if (!sent[i].TryGetProperty("interactive", out var interactive)) continue;
            var action = interactive.GetProperty("action");
            if (action.TryGetProperty("buttons", out var buttons))
                found.AddRange(buttons.EnumerateArray().Select(b => b.GetProperty("reply")).Select(r => new Option(_graph.IdOf(i), r.GetProperty("id").GetString()!, r.GetProperty("title").GetString()!, false)));
            if (action.TryGetProperty("sections", out var sections))
                found.AddRange(sections.EnumerateArray().SelectMany(s => s.GetProperty("rows").EnumerateArray()).Select(r => new Option(_graph.IdOf(i), r.GetProperty("id").GetString()!, r.GetProperty("title").GetString()!, true)));
        }
        return found;
    }

    /// <summary>The newest option whose title contains the words.</summary>
    public Option Button(string title) => AllOptions().LastOrDefault(t => t.Title.Contains(title, StringComparison.OrdinalIgnoreCase) || t.Id.Contains(title, StringComparison.OrdinalIgnoreCase))
        ?? throw new Xunit.Sdk.XunitException($"no button \"{title}\" in:\n{Transcript}");

    public int MessagesSent => _graph.Count;

    /// <summary>The whole chat as sent by the bot, for a failing test.</summary>
    public string Transcript => SaidSince(0);

    private string SaidSince(int skip) => string.Join("\n---\n", _graph.Sent.Skip(skip).Select(Describe));

    private static string Describe(JsonElement m)
    {
        if (m.TryGetProperty("text", out var t)) return t.GetProperty("body").GetString()!;
        if (!m.TryGetProperty("interactive", out var i)) return m.GetRawText();
        var action = i.GetProperty("action");
        var titles = action.TryGetProperty("buttons", out var buttons) ? buttons.EnumerateArray().Select(b => b.GetProperty("reply").GetProperty("title").GetString())
            : action.TryGetProperty("sections", out var sections) ? sections.EnumerateArray().SelectMany(s => s.GetProperty("rows").EnumerateArray()).Select(r => r.GetProperty("title").GetString())
            : Array.Empty<string?>();
        return $"{i.GetProperty("body").GetProperty("text").GetString()} [{string.Join(" | ", titles)}]";
    }

    /// <summary>WhatsApp refuses a button title over 20 characters or a row title over 24; the shop owner must never see a cut button.</summary>
    private void AssertEveryTitleFits()
    {
        foreach (var message in AllOptions().GroupBy(o => o.MessageId))
        {
            Assert.True(message.Count(o => !o.IsRow) <= 3, "more than 3 reply buttons");
            Assert.True(message.Count(o => o.IsRow) <= 10, "more than 10 list rows");
        }
        foreach (var option in AllOptions())
        {
            Assert.True(option.Title.Length <= (option.IsRow ? 24 : 20), $"title over WhatsApp's limit: \"{option.Title}\"");
            Assert.False(!option.IsRow && (option.Title.Contains('…') || option.Title.Contains("...")), $"cut button title: \"{option.Title}\"");
        }
    }

    private WhatsAppSender Sender() => new(new HttpClient(_graph, disposeHandler: false),
        Options.Create(new WhatsAppOptions { AccessToken = "test", PhoneNumberId = "1", GraphApiBaseUrl = "https://graph.test" }),
        Mock.Of<IOptionsMonitor<WhatsAppTemplatesOptions>>(), NullLogger<WhatsAppSender>.Instance, Mock.Of<IIssueReporter>(), Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Production"));

    private sealed class FakeGraph : HttpMessageHandler
    {
        private static readonly HttpClient Meta = new() { Timeout = TimeSpan.FromSeconds(30) };
        private readonly Dictionary<int, string> _realIds = new();
        private readonly List<string> _refused = new();

        /// <summary>Set: every message also goes to the test phone through the real Graph API, and Meta's answer is the bot's answer.</summary>
        public LiveE2ESettings? Live { get; set; }
        public IReadOnlyList<string> Refused { get { lock (_sent) return _refused.ToList(); } }
        public string IdOf(int index) { lock (_sent) return _realIds.GetValueOrDefault(index + 1) ?? $"wamid.out{index + 1}"; }

        private readonly List<JsonElement> _sent = new();
        public IReadOnlyList<JsonElement> Sent { get { lock (_sent) return _sent.ToList(); } }
        public int Count { get { lock (_sent) return _sent.Count; } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
            var json = JsonDocument.Parse(body).RootElement.Clone();
            var n = 0;
            // The "typing…" signal is no message.
            if (json.TryGetProperty("to", out _)) lock (_sent) { _sent.Add(json); n = _sent.Count; }
            if (Live is not null && n > 0) return await ForwardAsync(body, n, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"messages\":[{{\"id\":\"wamid.out{n}\"}}]}}", Encoding.UTF8, "application/json") };
        }

        // Meta takes about one message per 6 seconds to the same phone (error 131056 above that); a day is some 60 messages.
        private static readonly TimeSpan PairInterval = TimeSpan.FromSeconds(6.2);
        private static readonly SemaphoreSlim Pace = new(1, 1);
        private static DateTime _lastSent = DateTime.MinValue;

        private async Task<HttpResponseMessage> ForwardAsync(string body, int n, CancellationToken ct)
        {
            var message = System.Text.Json.Nodes.JsonNode.Parse(body)!;
            message["to"] = Live!.TestPhone;
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Live.GraphUrl}/{Live.PhoneNumberId}/messages") { Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Live.WhatsAppToken);
            await Pace.WaitAsync(ct);
            try
            {
                var wait = _lastSent + PairInterval - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                _lastSent = DateTime.UtcNow;
            }
            finally { Pace.Release(); }
            var response = await Meta.SendAsync(request, ct);
            var answer = await response.Content.ReadAsStringAsync(ct);
            var id = response.StatusCode == HttpStatusCode.OK ? System.Text.Json.Nodes.JsonNode.Parse(answer)?["messages"]?[0]?["id"]?.GetValue<string>() : null;
            lock (_sent)
            {
                if (id?.StartsWith("wamid.", StringComparison.Ordinal) == true) _realIds[n] = id;
                else _refused.Add($"message {n}: HTTP {(int)response.StatusCode} {answer}");
            }
            return new HttpResponseMessage(response.StatusCode) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
