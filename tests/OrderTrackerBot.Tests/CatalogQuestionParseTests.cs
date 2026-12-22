using OrderTrackerBot.Infrastructure.Ai;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>"chini ka rate kya hai": the product the model names must reach the engine, which then answers for that product only.</summary>
public class CatalogQuestionParseTests
{
    [Fact]
    public void One_named_product_is_kept_by_name_only()
    {
        var turn = OpenAiTurnInterpreter.Parse("""{"actions":[{"action":"show_catalog","products":[{"name":"Sugar","price":160,"stock":5}]}]}""");

        var product = Assert.Single(turn!.Products);
        Assert.Equal("Sugar", product.Name);
        Assert.Null(product.Price);
        Assert.Null(product.Stock);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"name":"Sugar"},{"name":"Ghee"}]""")]
    public void No_product_or_a_copied_list_shows_the_whole_catalog(string products)
    {
        var turn = OpenAiTurnInterpreter.Parse($$"""{"actions":[{"action":"show_catalog","products":{{products}}}]}""");

        Assert.Empty(turn!.Products);
    }
}
