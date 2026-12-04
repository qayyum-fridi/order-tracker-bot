using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OrderTrackerBot.Application.Conversation;
using OrderTrackerBot.Infrastructure.Catalog;
using Xunit;

namespace OrderTrackerBot.Tests;

public class CatalogSheetImporterTests
{
    private sealed class Stub(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    [Theory]
    [InlineData("Sugar,\"1,500\"", "Sugar", 1500)]
    [InlineData("\"Rice, Basmati\",500", "Rice Basmati", 500)]
    [InlineData("Product,Price\r\nOil,450.5", "Oil", 450.5)]
    public async Task QuotedCells_KeepTheRealNameAndPrice(string csv, string name, double price)
    {
        var importer = new CatalogSheetImporter(new HttpClient(new Stub(csv)), NullLogger<CatalogSheetImporter>.Instance);

        var line = Assert.Single((await importer.FetchProductLinesAsync("https://docs.google.com/spreadsheets/d/abc/edit"))!);

        Assert.True(CommandParser.TryParseProductLine(line, out var parsedName, out var parsedPrice));
        Assert.Equal(name, parsedName);
        Assert.Equal((decimal)price, parsedPrice);
    }
}
