using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class ChoiceAnswerTests
{
    [Theory]
    [InlineData("1", 1)] [InlineData(" 2 ", 2)] [InlineData("1.", 1)] [InlineData("2!", 2)]
    [InlineData("1️⃣", 1)] [InlineData("2️⃣", 2)] [InlineData("١", 1)] [InlineData("۲", 2)]
    [InlineData("pehla", 1)] [InlineData("Doosra", 2)] [InlineData("dusra wala", null)] [InlineData("option 2", 2)] [InlineData("number 1", 1)]
    [InlineData("پہلا", 1)] [InlineData("دوسرا", 2)]
    [InlineData("yes", null)] [InlineData("haan", null)] [InlineData("shirt 0", null)] [InlineData("lawn suit 3 ayesha 03001234567", null)] [InlineData("", null)] [InlineData("3", null)]
    public void Parse_ReadsOnlyExactOneOrTwoAnswers(string text, int? expected) => Assert.Equal(expected, ChoiceAnswer.Parse(text));
}
