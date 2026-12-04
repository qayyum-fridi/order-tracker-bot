using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

/// <summary>Sentences from Fixtures/multilingual-intents.csv that a broad parser rule used to claim as another command.</summary>
public class ParserClaimTests
{
    // Add, search, status-update and delivery-charge sentences: not a list view and not "start a new order". The model reads them.
    [Theory]
    [InlineData("Add Kids Shoes to my product list.")]
    [InlineData("Kids Shoes کو میری پروڈکٹ فہرست میں شامل کریں۔")]
    [InlineData("Kids Shoes ko meri product list mein shamil karein.")]
    [InlineData("Meri customer list mein Bilal ko search karein.")]
    [InlineData("میری گاہکوں کی فہرست میں Bilal تلاش کریں۔")]
    [InlineData("Ali کو پارسل مل گیا ہے، آرڈر اپ ڈیٹ کریں۔")]
    [InlineData("Make delivery free for new orders.")]
    [InlineData("نئے آرڈرز کے لیے ڈیلیوری مفت کر دیں۔")]
    [InlineData("Naye orders ke liye delivery free kar dein.")]
    public void Sentence_is_left_to_the_model(string message) => Assert.Null(CommandParser.TryParse(message));

    [Theory]
    [InlineData("Set order 48 status to delivered.", 48, "delivered")]
    [InlineData("set order #12 status shipped", 12, "shipped")]
    public void Set_order_status_marks_the_order(string message, int order, string status)
    {
        var parsed = CommandParser.TryParse(message)!;
        Assert.Equal(CommandKind.MarkStatus, parsed.Kind);
        Assert.Equal(order, parsed.Number);
        Assert.Equal(status, parsed.Text, ignoreCase: true);
    }

    // The neighbours the narrowed rules must keep.
    [Theory]
    [InlineData("product list dikhao", CommandKind.Catalog)]
    [InlineData("show my customer list", CommandKind.CustomerList)]
    [InlineData("naya order bana dein", CommandKind.NewOrderHelp)]
    [InlineData("delivery wala naya order bana do", CommandKind.NewOrderHelp)]
    [InlineData("naya parcel order bana do", CommandKind.NewOrderHelp)]
    [InlineData("ڈیلیوری والا نیا آرڈر بنا دیں", CommandKind.NewOrderHelp)]
    [InlineData("set order 12 Gift = yes", CommandKind.CustomFieldSet)]
    [InlineData("set order 12 status = packed", CommandKind.CustomFieldSet)]
    [InlineData("set order 12", CommandKind.CustomFieldSet)]
    public void Neighbouring_commands_are_unchanged(string message, CommandKind kind) => Assert.Equal(kind, CommandParser.TryParse(message)?.Kind);
}
