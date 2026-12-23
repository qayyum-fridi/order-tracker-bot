using OrderTrackerBot.Application.Conversation;

namespace OrderTrackerBot.Tests;

/// <summary>A price sentence sent right after a photo belongs to that photo (live run: "Its price should be 2800" got a question instead).</summary>
public class PicturePriceTests
{
    [Theory]
    [InlineData("Is ki price 2800 rakhni hai", "Price 2800")]
    [InlineData("iski qeemat 2800 hai", "Price 2800")]
    [InlineData("Its price should be 2800", "Price 2800")]
    [InlineData("Its price is Rs 2,800.", "Price 2800")]
    [InlineData("اس کی قیمت 2800 رکھنی ہے", "Price 2800")]
    [InlineData("Price 2800", "Price 2800")]
    public void AOnlyPriceSentence_IsThePicturesPrice(string message, string caption) =>
        Assert.Equal(caption, ConversationEngine.PicturePrice(message));

    [Theory]
    [InlineData("is ki price kya hai")]
    [InlineData("Lawn suit ki price 2800 rakhni hai")]
    [InlineData("Is ki price 2800 aur Ali ko 2 bhej do")]
    public void AnythingElse_IsNot(string message) => Assert.Null(ConversationEngine.PicturePrice(message));
}
