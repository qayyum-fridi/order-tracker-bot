using OrderTrackerBot.Infrastructure.Pdf;
using Xunit;

namespace OrderTrackerBot.Tests;

public class ReceiptLtrTests
{
    private const char Lrm = '‎';

    [Fact]
    public void MixedLine_IsWrappedInLeftToRightMarks_SoEnglishPunctuationStaysPut()
    {
        var wrapped = ReceiptPdfGenerator.Ltr("No. 2 / نمبر");

        Assert.Equal(Lrm, wrapped[0]);
        Assert.Equal(Lrm, wrapped[^1]);
        Assert.Contains("No. 2 / نمبر", wrapped);
    }

    [Fact]
    public void Thanks_KeepsTheExclamationMarkInsideTheWrappedText()
    {
        var wrapped = ReceiptPdfGenerator.Ltr("Thank you for shopping with Qayyum shop! / خریداری کا شکریہ!");

        Assert.Contains("shop! /", wrapped);
        Assert.StartsWith(Lrm.ToString(), wrapped);
    }
}
