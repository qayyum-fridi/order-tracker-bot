using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>
/// Switches and keys of the live end-to-end run. Keys come from environment variables, else from appsettings.Development.json of the API project
/// (never committed). <c>RUN_LIVE_E2E=true</c> and an OpenAI key are needed; WhatsApp is only used when its token, phone number id and
/// <c>LIVE_WHATSAPP_TEST_PHONE</c> are all set.
/// </summary>
internal sealed class LiveE2ESettings
{
    public required string OpenAiKey { get; init; }
    public string WhatsAppToken { get; init; } = "";
    public string PhoneNumberId { get; init; } = "";
    public string TestPhone { get; init; } = "";
    public string GraphUrl { get; init; } = "";
    /// <summary>The run stops calling OpenAI at this estimated cost (LIVE_E2E_MAX_USD, default 1).</summary>
    public decimal MaxUsd { get; init; }

    public bool SendsToWhatsApp => WhatsAppToken.Length > 0 && PhoneNumberId.Length > 0 && TestPhone.Length > 0;

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    public static string? WhyOff =>
        !string.Equals(Env("RUN_LIVE_E2E"), "true", StringComparison.OrdinalIgnoreCase) ? "Live run: set RUN_LIVE_E2E=true (real OpenAI, costs money)."
        : Load().OpenAiKey.Length == 0 ? "Live run: no OpenAI key (OPENAI_API_KEY or OpenAi:ApiKey in appsettings.Development.json)." : null;

    public static LiveE2ESettings Load()
    {
        var file = Settings();
        return new LiveE2ESettings
        {
            OpenAiKey = Env("OPENAI_API_KEY") ?? file["OpenAi:ApiKey"] ?? "",
            WhatsAppToken = Env("WHATSAPP_ACCESS_TOKEN") ?? file["WhatsApp:AccessToken"] ?? "",
            PhoneNumberId = Env("WHATSAPP_PHONE_NUMBER_ID") ?? file["WhatsApp:PhoneNumberId"] ?? "",
            TestPhone = (Env("LIVE_WHATSAPP_TEST_PHONE") ?? file["LIVE_WHATSAPP_TEST_PHONE"] ?? "").TrimStart('+'),
            GraphUrl = file["WhatsApp:GraphApiBaseUrl"]!.TrimEnd('/'),
            MaxUsd = decimal.Parse(Env("LIVE_E2E_MAX_USD") ?? "1", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    private static IConfigurationRoot Settings([CallerFilePath] string here = "")
    {
        var api = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "OrderTrackerBot.Api"));
        return new ConfigurationBuilder().SetBasePath(api).AddJsonFile("appsettings.json").AddJsonFile("appsettings.Development.json", optional: true).Build();
    }

    /// <summary>The production settings (models, prices, limits) with the test's own database, key and spend cap. No development flags.</summary>
    public IConfiguration Configuration(string connectionString, [CallerFilePath] string here = "") => new ConfigurationBuilder()
        .SetBasePath(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "OrderTrackerBot.Api"))).AddJsonFile("appsettings.json")
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "Sqlite", ["ConnectionStrings:Default"] = connectionString, ["Backup:Enabled"] = "false", ["OpenAi:ApiKey"] = OpenAiKey,
            ["OpenAi:ShopUsdPerHour"] = MaxUsd.ToString(System.Globalization.CultureInfo.InvariantCulture), ["OpenAi:ShopUsdPerDay"] = MaxUsd.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).Build();
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class LiveE2EFactAttribute : FactAttribute
{
    public LiveE2EFactAttribute() => Skip = LiveE2ESettings.WhyOff;
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class LiveE2ETheoryAttribute : TheoryAttribute
{
    public LiveE2ETheoryAttribute() => Skip = LiveE2ESettings.WhyOff;
}
