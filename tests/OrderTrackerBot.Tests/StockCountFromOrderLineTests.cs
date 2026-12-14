using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

public class StockCountFromOrderLineTests
{
    [Theory]
    [InlineData("record_loss", """[{"name":"frock","stock":null}]""", "2", 2)]
    [InlineData("record_loss", "[]", "2", 2)]
    [InlineData("set_stock", """[{"name":"frock","stock":100}]""", "2", 100)]
    [InlineData("record_loss", """[{"name":"frock","stock":null}]""", "null", null)]
    public void A_count_written_as_an_order_line_is_read_only_when_the_product_has_none(string action, string products, string quantity, int? expected)
    {
        var turn = OpenAiTurnInterpreter.Parse(
            $$"""{"actions":[{"action":"{{action}}","products":{{products}},"orders":[{"items":[{"product_name":"frock","quantity":{{quantity}}}]}]}]}""");

        var product = Assert.Single(turn!.Products);
        Assert.Equal("frock", product.Name);
        Assert.Equal(expected, product.Stock);
        Assert.Empty(turn.Orders);
    }
}
