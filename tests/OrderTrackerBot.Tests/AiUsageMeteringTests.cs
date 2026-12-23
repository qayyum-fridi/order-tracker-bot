using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OrderTrackerBot.Api.Admin;
using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Infrastructure.Ai;

namespace OrderTrackerBot.Tests;

/// <summary>AI usage metering: every HTTP attempt is timed and priced onto the message's trace; missing usage stays unknown, never zero.</summary>
public class AiUsageMeteringTests
{
    private static readonly OpenAiOptions Options = new()
    {
        ApiKey = "test",
        Prices = new(StringComparer.OrdinalIgnoreCase)
        {
            ["gpt-4o-mini"] = new AiTokenRate { InputPerMillion = 0.15m, OutputPerMillion = 0.60m },
            ["text-embedding-3-small"] = new AiTokenRate { InputPerMillion = 0.02m, OutputPerMillion = 0m },
        },
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpClient Metered(HttpMessageHandler inner) =>
        new(new AiUsageHandler(Microsoft.Extensions.Options.Options.Create(Options)) { InnerHandler = inner });

    private static HttpRequestMessage Post(string path, string model)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.openai.com/v1/{path}") { Content = new StringContent("{}") };
        request.Options.Set(AiUsageHandler.ModelKey, model);
        return request;
    }

    [Fact]
    public void ParseUsage_ReadsChatAndTranscriptionShapes_AndReturnsNullWithoutUsage()
    {
        Assert.Equal((120, 30, 0), AiUsageHandler.ParseUsage("""{"usage":{"prompt_tokens":120,"completion_tokens":30}}"""));
        Assert.Equal((50, 0, 0), AiUsageHandler.ParseUsage("""{"usage":{"prompt_tokens":50,"total_tokens":50}}"""));
        Assert.Equal((400, 12, 0), AiUsageHandler.ParseUsage("""{"text":"x","usage":{"type":"tokens","input_tokens":400,"output_tokens":12}}"""));
        Assert.Null(AiUsageHandler.ParseUsage("""{"text":"x","usage":{"type":"duration","seconds":9}}"""));
        Assert.Null(AiUsageHandler.ParseUsage("""{"choices":[]}"""));
        Assert.Equal((8258, 223, 7957), AiUsageHandler.ParseUsage("""{"usage":{"prompt_tokens":8258,"completion_tokens":223,"prompt_tokens_details":{"cached_tokens":7957}}}"""));
        Assert.Null(AiUsageHandler.ParseUsage("not json"));
        Assert.Null(AiUsageHandler.ParseUsage("[1,2]"));
    }

    [Fact]
    public void EstimateUsd_UsesTheModelRate_AndIsUnknownForAModelWithoutOne()
    {
        Assert.Equal(0.000036m, AiUsageHandler.EstimateUsd(Options.Prices, "gpt-4o-mini", 120, 30));
        Assert.Null(AiUsageHandler.EstimateUsd(Options.Prices, "gpt-transcribe", 120, 30));
        Assert.Null(AiUsageHandler.EstimateUsd(Options.Prices, null, 120, 30));

        // Cached input has its own rate; without one it is charged like the rest.
        var rates = new Dictionary<string, AiTokenRate> { ["m"] = new() { InputPerMillion = 0.75m, CachedInputPerMillion = 0.075m, OutputPerMillion = 4.5m }, ["n"] = new() { InputPerMillion = 0.75m, OutputPerMillion = 4.5m } };
        Assert.Equal(0.001826025m, AiUsageHandler.EstimateUsd(rates, "m", 8258, 223, 7957));
        Assert.Equal(0.007197m, AiUsageHandler.EstimateUsd(rates, "n", 8258, 223, 7957));
    }

    [Fact]
    public async Task SuccessfulCall_IsRecordedWithTokensAndCost_AndTheClientStillReadsTheBody()
    {
        var trace = new ConversationTrace();
        ConversationTrace.Current = trace;
        var http = Metered(new StubHandler(_ => Json(HttpStatusCode.OK, """{"choices":[{"message":{"content":"hi"}}],"usage":{"prompt_tokens":120,"completion_tokens":30}}""")));

        using var response = await http.SendAsync(Post("chat/completions", "gpt-4o-mini"));
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>();

        Assert.Equal("hi", body!["choices"]![0]!["message"]!["content"]!.GetValue<string>());
        var call = Assert.Single(trace.ApiCalls);
        Assert.Equal(("chat/completions", "gpt-4o-mini", 200, 120, 30), (call.Endpoint, call.Model, call.StatusCode, call.PromptTokens!.Value, call.CompletionTokens!.Value));
        Assert.Equal(0.000036m, call.EstimatedUsd);
    }

    [Fact]
    public async Task PictureCall_IsTaggedWithItsMediaIdAndKind_AndTextCallIsNot()
    {
        var trace = new ConversationTrace();
        ConversationTrace.Current = trace;
        var http = Metered(new StubHandler(_ => Json(HttpStatusCode.OK, """{"usage":{"prompt_tokens":10,"completion_tokens":1}}""")));

        trace.SetMedia("media-123");
        using (ConversationTrace.TagAiKind("read:ledger"))
            (await http.SendAsync(Post("chat/completions", "gpt-4o-mini"))).Dispose();
        (await http.SendAsync(Post("chat/completions", "gpt-4o-mini"))).Dispose();

        var rows = trace.ToAiCallRows(DateTime.UtcNow);
        Assert.Equal(("media-123", "read:ledger"), (rows[0].MediaId, rows[0].Kind));
        Assert.Equal((null, null), (rows[1].MediaId, rows[1].Kind));
    }

    [Fact]
    public async Task AnswerWithoutUsage_IsRecordedAsUnknown_NotZero()
    {
        var trace = new ConversationTrace();
        ConversationTrace.Current = trace;
        var http = Metered(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) }));

        using var response = await http.SendAsync(Post("audio/speech", "gpt-4o-mini-tts"));

        Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        var call = Assert.Single(trace.ApiCalls);
        Assert.Equal(200, call.StatusCode);
        Assert.Null(call.PromptTokens);
        Assert.Null(call.CompletionTokens);
        Assert.Null(call.EstimatedUsd);
    }

    [Fact]
    public async Task FailedCall_KeepsItsTime_AndTheErrorStillReachesTheClient()
    {
        var trace = new ConversationTrace();
        ConversationTrace.Current = trace;
        var http = Metered(new StubHandler(_ => throw new HttpRequestException("connection dropped")));

        await Assert.ThrowsAsync<HttpRequestException>(() => http.SendAsync(Post("chat/completions", "gpt-4o-mini")));

        var call = Assert.Single(trace.ApiCalls);
        Assert.Equal(0, call.StatusCode);
        Assert.True(call.Ms >= 0);
        Assert.Null(call.EstimatedUsd);
    }

    [Fact]
    public async Task ErrorAnswer_IsRecordedWithItsStatus_AndNoTokens()
    {
        var trace = new ConversationTrace();
        ConversationTrace.Current = trace;
        var http = Metered(new StubHandler(_ => Json(HttpStatusCode.TooManyRequests, """{"error":{"message":"slow down"},"usage":{"prompt_tokens":9}}""")));

        using var response = await http.SendAsync(Post("chat/completions", "gpt-4o-mini"));

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        var call = Assert.Single(trace.ApiCalls);
        Assert.Equal(429, call.StatusCode);
        Assert.Null(call.PromptTokens);
    }

    [Fact]
    public async Task OutsideAMessage_NothingIsRecordedAndTheCallPassesThrough()
    {
        ConversationTrace.Current = null;
        var stub = new StubHandler(_ => Json(HttpStatusCode.OK, """{"usage":{"prompt_tokens":1}}"""));

        using var response = await Metered(stub).SendAsync(Post("chat/completions", "gpt-4o-mini"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public async Task ClientRetry_IsCountedAsTwoAttempts_WithTheModelTheClientAskedFor()
    {
        var trace = new ConversationTrace();
        ConversationTrace.Current = trace;
        var attempt = 0;
        var stub = new StubHandler(_ => ++attempt == 1
            ? Json(HttpStatusCode.InternalServerError, "{}")
            : Json(HttpStatusCode.OK, """{"data":[{"embedding":[0.1,0.2]}],"usage":{"prompt_tokens":8,"total_tokens":8}}"""));
        var options = new OpenAiOptions { ApiKey = "test", Prices = Options.Prices };
        var ai = new OpenAiOrderAssistant(
            new HttpClient(new AiUsageHandler(Microsoft.Extensions.Options.Options.Create(options)) { InnerHandler = stub }),
            Microsoft.Extensions.Options.Options.Create(options), NullLogger<OpenAiOrderAssistant>.Instance, Mock.Of<IIssueReporter>()) { RetryDelay = TimeSpan.Zero };

        var vectors = await ai.EmbedAsync(new[] { "lawn suit" });

        Assert.NotNull(vectors);
        Assert.Equal(new[] { 500, 200 }, trace.ApiCalls.Select(c => c.StatusCode));
        Assert.All(trace.ApiCalls, c => Assert.Equal(("embeddings", "text-embedding-3-small"), (c.Endpoint, c.Model)));
        Assert.Equal(8, trace.ApiCalls[1].PromptTokens);
    }

    [Fact]
    public void AiCallRows_CarryTheTraceAndTheSeller()
    {
        var trace = new ConversationTrace();
        trace.ForSeller(7);
        trace.ForSeller(9);   // the first seller loaded for the message owns its calls
        trace.RecordApiCall(new AiApiCall("chat/completions", "gpt-4o-mini", 300, 200, 100, 20, 0.00003m));

        var row = Assert.Single(trace.ToAiCallRows(DateTime.UtcNow));

        Assert.Equal((trace.TraceId, 7, 300), (row.TraceId, row.SellerId!.Value, row.Ms));
    }

    [Fact]
    public void Percentiles_UseNearestRank()
    {
        var p = AiUsageReport.Percentiles(Enumerable.Range(1, 100).Select(i => (double)i));
        Assert.Equal((50d, 95d), (p.P50!.Value, p.P95!.Value));
        Assert.Equal((null, null), (AiUsageReport.Percentiles(Array.Empty<double>()).P50, AiUsageReport.Percentiles(Array.Empty<double>()).P95));
    }

    [Fact]
    public async Task Report_GroupsCostByModelAndSeller_AndKeepsUnpricedCallsOutOfTheTotal()
    {
        using var factory = new TestDbContextFactory();
        await using var db = factory.CreateContext();
        var now = DateTime.UtcNow;
        db.PipelineTraces.AddRange(
            new PipelineTrace { TraceId = "a", CreatedAt = now, TotalMs = 800, Outcome = "Executed" },
            new PipelineTrace { TraceId = "b", CreatedAt = now, TotalMs = 2400, Outcome = "Clarified" },
            new PipelineTrace { TraceId = "old", CreatedAt = now.AddDays(-30), TotalMs = 9999, Outcome = "Executed" });
        db.AiCallLogs.AddRange(
            new AiCallLog { TraceId = "a", SellerId = 1, CreatedAt = now, Endpoint = "chat/completions", Model = "gpt-4o-mini", Ms = 500, StatusCode = 200, PromptTokens = 1000, CompletionTokens = 100, EstimatedUsd = 0.0002m },
            new AiCallLog { TraceId = "b", SellerId = 2, CreatedAt = now, Endpoint = "chat/completions", Model = "gpt-4o-mini", Ms = 900, StatusCode = 500 },
            new AiCallLog { TraceId = "b", SellerId = 2, CreatedAt = now, Endpoint = "chat/completions", Model = "gpt-4o-mini", Ms = 700, StatusCode = 200, PromptTokens = 2000, CompletionTokens = 200, EstimatedUsd = 0.0004m },
            new AiCallLog { TraceId = "b", SellerId = 2, CreatedAt = now, Endpoint = "audio/transcriptions", Model = "gpt-transcribe", Ms = 1200, StatusCode = 200, PromptTokens = 300, CompletionTokens = 20 },
            new AiCallLog { TraceId = "old", SellerId = 1, CreatedAt = now.AddDays(-30), Endpoint = "chat/completions", Model = "gpt-4o", Ms = 1, StatusCode = 200, EstimatedUsd = 5m });
        await db.SaveChangesAsync();

        var report = await AiUsageReport.BuildAsync(db, 7, now.AddMinutes(1), CancellationToken.None);

        Assert.Equal(2, report.Messages);
        Assert.Equal(4, report.AiCalls);
        Assert.Equal(1, report.FailedAiCalls);
        Assert.Equal(1, report.UnpricedCalls);
        Assert.Equal(0.0006m, report.EstimatedUsd);
        // Message "b" has an unpriced transcription, so only "a" has a known per-message cost.
        Assert.Equal(0.0002, report.UsdPerMessage.P95!.Value, 6);
        var mini = Assert.Single(report.ByModel, g => g.Key == "gpt-4o-mini");
        Assert.Equal((3, 1, 3000L, 0.0006m), (mini.Calls, mini.FailedCalls, mini.PromptTokens, mini.EstimatedUsd));
        Assert.Equal(1, Assert.Single(report.ByModel, g => g.Key == "gpt-transcribe").UnpricedCalls);
        Assert.Equal(new[] { "2", "1" }, report.BySeller.Select(s => s.Key));
    }
}
