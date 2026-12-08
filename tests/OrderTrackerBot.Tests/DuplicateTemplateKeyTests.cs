using System.Text.Json;
using OrderTrackerBot.Application.Templates;
using Xunit;

namespace OrderTrackerBot.Tests;

public class DuplicateTemplateKeyTests
{
    // A key written twice in one JSON file does not fail the loader: the later text silently replaces the earlier one.
    [Fact]
    public void NoTemplateFile_DefinesAKeyTwice()
    {
        var assembly = typeof(MessageTemplates).Assembly;
        var files = assembly.GetManifestResourceNames()
            .Where(n => n.EndsWith(".json", StringComparison.Ordinal) && n.Contains("Templates.", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(files);

        var duplicates = new List<string>();
        foreach (var file in files)
        {
            using var doc = JsonDocument.Parse(assembly.GetManifestResourceStream(file)!);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            duplicates.AddRange(doc.RootElement.EnumerateObject().GroupBy(p => p.Name).Where(g => g.Count() > 1).Select(g => $"{file}: {g.Key}"));
        }
        Assert.Empty(duplicates);
    }
}
