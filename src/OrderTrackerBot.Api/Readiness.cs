using Microsoft.Extensions.Options;
using OrderTrackerBot.Infrastructure.Ai;

namespace OrderTrackerBot.Api;

/// <summary>
/// GET /health/ready: 200 when the bot can do its AI work, 503 when the OpenAI key is missing, a template value, or refused by OpenAI (401).
/// OpenAI's answer is cached (<see cref="OpenAiKeyCheck"/>). When OpenAI cannot be reached the answer stays 200 with <c>openai_key: "unverified"</c>:
/// their outage is no reason to restart the bot. /health stays the plain liveness check. The key itself is never in the answer.
/// </summary>
public static class Readiness
{
    public static async Task<IResult> Check(IOptions<OpenAiOptions> openAi, OpenAiKeyCheck keyCheck, CancellationToken ct)
    {
        var state = openAi.Value.KeyState;
        var verdict = state == OpenAiKeyState.Configured ? await keyCheck.VerdictAsync(ct) : OpenAiKeyVerdict.Rejected;
        var ready = verdict != OpenAiKeyVerdict.Rejected;
        var shown = state != OpenAiKeyState.Configured ? state.ToString()
            : verdict == OpenAiKeyVerdict.Accepted ? nameof(OpenAiKeyState.Configured) : verdict.ToString();
        return Results.Json(new { status = ready ? "ready" : "not_ready", openai_key = shown.ToLowerInvariant() },
            statusCode: ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
    }
}
