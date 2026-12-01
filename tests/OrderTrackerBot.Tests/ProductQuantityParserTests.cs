using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Ordered quantity versus measurement and listing words, on the text alone.</summary>
public class ProductQuantityParserTests
{
    [Theory]
    [InlineData("3 Polo Shirt White M", 3)]
    [InlineData("Order 3 Polo Shirt White M", 3)]
    [InlineData("qty 3 Polo Shirt", 3)]
    [InlineData("quantity: 4 polo", 4)]
    [InlineData("x3 Polo Shirt", 3)]
    [InlineData("Polo Shirt x 3", 3)]
    [InlineData("Polo Shirt 3 pcs", 3)]
    [InlineData("3 pieces polo", 3)]
    [InlineData("3 packs polo", 3)]
    [InlineData("3pcs polo", 3)]
    public void Reads_ordered_quantity(string text, int expected)
    {
        var r = ProductQuantityParser.Parse(text);
        Assert.Equal(expected, r.OrderedQuantity);
        Assert.False(r.NeedsClarification);
    }

    [Theory]
    [InlineData("2.5m cloth")]
    [InlineData("1.15m fabric")]
    [InlineData("0.7 meter lawn")]
    public void Measurement_is_not_a_quantity(string text)
    {
        var r = ProductQuantityParser.Parse(text);
        Assert.Null(r.OrderedQuantity);
        Assert.NotNull(r.Measurement);
        Assert.False(r.NeedsClarification);
    }

    [Theory]
    [InlineData("3 cloth 2.5m", 3, 2.5)]
    [InlineData("qty 2 lawn 1.15 m", 2, 1.15)]
    public void Quantity_and_measurement_are_separate(string text, int qty, decimal metres)
    {
        var r = ProductQuantityParser.Parse(text);
        Assert.Equal(qty, r.OrderedQuantity);
        Assert.Equal(metres, r.Measurement!.Value);
        Assert.Equal("m", r.Measurement.Unit);
    }

    [Theory]
    [InlineData("0.7m")]
    [InlineData("Polo Shirt M")]
    [InlineData("Polo Shirt 2XL white")]
    [InlineData("Polo 2.5 pcs")]
    public void Missing_or_non_quantity_numbers_give_no_quantity(string text)
    {
        var r = ProductQuantityParser.Parse(text);
        Assert.Null(r.OrderedQuantity);
        Assert.False(r.NeedsClarification);
    }

    [Theory]
    [InlineData("2 Polo Shirt qty 3")]
    [InlineData("3 pcs polo 2 pcs")]
    [InlineData("2 Polo 3 pack")]
    public void Two_different_quantities_need_clarification(string text)
    {
        var r = ProductQuantityParser.Parse(text);
        Assert.Null(r.OrderedQuantity);
        Assert.True(r.NeedsClarification);
    }

    [Theory]
    [InlineData("0 Polo")]
    [InlineData("1000 Polo")]
    public void Out_of_range_quantity_needs_clarification(string text)
    {
        var r = ProductQuantityParser.Parse(text);
        Assert.Null(r.OrderedQuantity);
        Assert.True(r.NeedsClarification);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Empty_text_gives_nothing(string? text)
    {
        var r = ProductQuantityParser.Parse(text);
        Assert.Null(r.OrderedQuantity);
        Assert.Null(r.Measurement);
        Assert.False(r.NeedsClarification);
    }
}
