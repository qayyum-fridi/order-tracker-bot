using Microsoft.Extensions.Configuration;
using OrderTrackerBot.Infrastructure.Ai;

namespace OrderTrackerBot.Tests;

/// <summary>The model that re-reads a Hindi-script voice note is a setting: the one in use is retired by its provider on 26 Feb 2027.</summary>
public class OpenAiConfigTests
{
    private static string Settings()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "OrderTrackerBot.Api", "appsettings.json"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "src", "OrderTrackerBot.Api", "appsettings.json");
    }

    [Fact]
    public void TranscriptionUrduModel_ComesFromAppSettings_AndAnotherSourceReplacesIt()
    {
        Assert.Equal("", new OpenAiOptions().TranscriptionUrduModel);

        var shipped = new ConfigurationBuilder().AddJsonFile(Settings()).Build();
        Assert.False(string.IsNullOrWhiteSpace(shipped.GetSection("OpenAi").Get<OpenAiOptions>()!.TranscriptionUrduModel));

        var changed = new ConfigurationBuilder().AddJsonFile(Settings())
            .AddInMemoryCollection(new Dictionary<string, string?> { ["OpenAi:TranscriptionUrduModel"] = "next-model" }).Build();
        Assert.Equal("next-model", changed.GetSection("OpenAi").Get<OpenAiOptions>()!.TranscriptionUrduModel);
    }
}
