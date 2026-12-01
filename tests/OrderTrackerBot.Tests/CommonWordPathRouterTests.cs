using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class CommonWordPathRouterTests
{
    [Theory]
    [InlineData("Naya order: Ayesha, 2 piece suit, +92 372 1479874, COD")]
    [InlineData("Naya order: Ayesha, 2 piece suit, 0372 1479874, COD")]
    [InlineData("Naya order: Ayesha, 2 piece suit, 03721479874, COD")]
    [InlineData("Naya order: Ayesha, 2 piece suit, +923721479874, COD")]
    public void Phone_numbers_leave_the_price_wait(string message)
    {
        Assert.True(CommonWordPathRouter.ShouldLeavePriceWait(message));
    }
}
