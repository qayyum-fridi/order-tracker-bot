using System.Runtime.CompilerServices;

namespace OrderTrackerBot.Tests;

/// <summary>
/// Runs before any test in this assembly. Marks the test process as the Testing environment so host-aware code
/// (outbound [DEV]/[STG] tagging, Development-only Swagger) never behaves as if it were a dev or production run.
/// Tests use in-memory or temp-file SQLite only, so ordertrackerbot.dev.db is never opened.
/// </summary>
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void Init() => Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Testing");
}
