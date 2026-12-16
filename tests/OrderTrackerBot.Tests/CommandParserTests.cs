using OrderTrackerBot.Application.Conversation;
using Xunit;

namespace OrderTrackerBot.Tests;

public class CommandParserTests
{
    [Theory]
    [InlineData("Shirt 200 and pants 800", "Shirt - 200\npants - 800")]
    [InlineData("Shirt - 300 and pant- 500", "Shirt - 300\npant- 500")]
    [InlineData("Shirt 300, pant 500", "Shirt - 300\npant - 500")]
    [InlineData("Shirt 300 aur Pant 500 aur Cap 150", "Shirt - 300\nPant - 500\nCap - 150")]
    public void ParsesInlineProductsOnOneLine(string message, string expectedLines)
    {
        var cmd = CommandParser.TryParse(message);

        Assert.Equal(CommandKind.AddProductsBulk, cmd!.Kind);
        Assert.Equal(expectedLines, cmd.Text);
    }

    [Theory]
    [InlineData("Ayesha 2 lawn suit aur 1 shirt")]
    [InlineData("Ayesha 200 and Bilal, 0300-1234567")]
    [InlineData("Ayesha, 2 suit, 0300-1234567")]
    [InlineData("wo 20 aur 30")]
    public void InlineProducts_DoesNotSwallowOrders(string message)
    {
        Assert.NotEqual(CommandKind.AddProductsBulk, CommandParser.TryParse(message)?.Kind);
    }

    [Theory]
    [InlineData("orders today", CommandKind.OrdersToday)]
    [InlineData("Orders Today", CommandKind.OrdersToday)]
    [InlineData("today orders", CommandKind.OrdersToday)]
    [InlineData("Today Orders?", CommandKind.OrdersToday)]
    [InlineData("pending orders", CommandKind.PendingOrders)]
    [InlineData("catalog", CommandKind.Catalog)]
    [InlineData("undo", CommandKind.Undo)]
    [InlineData("help", CommandKind.Help)]
    [InlineData("menu", CommandKind.Menu)]
    [InlineData("discount list", CommandKind.DiscountList)]
    [InlineData("loyal customers", CommandKind.LoyalCustomers)]
    [InlineData("unpaid orders", CommandKind.UnpaidOrders)]
    [InlineData("cod pending", CommandKind.CodPending)]
    [InlineData("trending products", CommandKind.TrendingProducts)]
    [InlineData("slow movers", CommandKind.SlowMovers)]
    public void ParsesSimpleCommands(string message, CommandKind expected)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(expected, parsed!.Kind);
    }

    [Theory]
    [InlineData("Orders today.", CommandKind.OrdersToday)]
    [InlineData("orders today?", CommandKind.OrdersToday)]
    [InlineData("aaj ke orders!", CommandKind.OrdersToday)]
    [InlineData("acha orders today", CommandKind.OrdersToday)]
    [InlineData("bhai suno, pending orders.", CommandKind.PendingOrders)]
    [InlineData("assalam o alaikum catalog", CommandKind.Catalog)]
    [InlineData("please undo...", CommandKind.Undo)]
    [InlineData("آج کے آرڈرز۔", CommandKind.OrdersToday)]
    public void IgnoresSpokenFillerAndSentencePunctuation(string message, CommandKind expected)
    {
        Assert.Equal(expected, CommandParser.TryParse(message)?.Kind);
    }

    [Theory]
    [InlineData("3 Piece Lawn Suit - 3500", "3 Piece Lawn Suit", 3500)]
    [InlineData("Design 1203 - 3500", "Design 1203", 3500)]
    [InlineData("Lawn Suit 2-piece - 2500", "Lawn Suit 2-piece", 2500)]
    [InlineData("3 Piece Lawn - 3500, stock 5", "3 Piece Lawn", 3500)]
    [InlineData("Design 1203 - Rs. 3500, cost 2400, category lawn", "Design 1203", 3500)]
    public void ProductNamesMayContainDigits(string line, string name, int price)
    {
        Assert.True(CommandParser.TryParseProductLine(line, out ProductLine? p));
        Assert.Equal(name, p!.Name);
        Assert.Equal(price, p.Price);
    }

    [Theory]
    [InlineData("order 12 - 500")]
    [InlineData("House 5 - 300")]
    [InlineData("Rs 500 - 300")]
    [InlineData("12345 - 500")]
    public void DigitNamesThatAreNotProducts_StayRejected(string line) => Assert.False(CommandParser.TryParseProductLine(line, out ProductLine? _));

    [Theory]
    [InlineData("Lawn Suit 3pc - 3500, cost 2400, stock 20, category lawn")]
    [InlineData("Shirt - 1800, cost 1100, stock 15, category stitched")]
    [InlineData("Stole - 600")]
    public void OnboardingExampleLines_AreProductLines(string line) => Assert.Equal(CommandKind.AddProduct, CommandParser.TryParse(line)!.Kind);

    [Theory]
    [InlineData("expenses this week", CommandKind.ExpenseList, "thisweek")]
    [InlineData("expenses yesterday", CommandKind.ExpenseList, "yesterday")]
    [InlineData("losses last month", CommandKind.LossList, "lastmonth")]
    [InlineData("nuqsan 7 din", CommandKind.LossList, "7d")]
    [InlineData("wages last week", CommandKind.WageList, "lastweek")]
    [InlineData("tankhwah pichle mahine", CommandKind.WageList, "lastmonth")]
    public void ExpensesLossesWagesTakeAnyPeriod(string message, CommandKind kind, string period)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(kind, parsed!.Kind);
        Assert.Equal(period, parsed.Text);
    }

    [Theory]
    [InlineData("Wages Ali ki 5000 dihari", "Ali", 5000)]
    [InlineData("Ali ko 3 din 1500", "Ali", 4500)]
    [InlineData("salary Ali 5000", "Ali", 5000)]
    [InlineData("wages Asif 1200 daily", "Asif", 1200)]
    public void WageForms_KeepTheWorkerName_AndTheTotal(string message, string worker, decimal total)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.Wage, parsed!.Kind);
        Assert.Equal(worker, parsed.Text);
        Assert.Equal(total, parsed.Amount);
    }

    [Fact]
    public void LossReason_StainedIsKeptAsTheReason()
    {
        var parsed = CommandParser.TryParse("nuqsan 1 fabric roll stained");
        Assert.Equal(CommandKind.Loss, parsed!.Kind);
        Assert.Equal("fabric roll", parsed.Text);
        Assert.Equal("stained", parsed.Text2);
    }

    [Theory]
    [InlineData("products this week", "thisweek")]
    [InlineData("products last month", "lastmonth")]
    [InlineData("trending products 7 days", "7d")]
    [InlineData("top products yesterday", "yesterday")]
    public void ProductsWithAnyPeriod_ParsesToTrendingProducts(string message, string period)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.TrendingProducts, parsed!.Kind);
        Assert.Equal(period, parsed.Text);
    }

    [Theory]
    [InlineData("orders this week", "thisweek")]
    [InlineData("orders last week", "lastweek")]
    [InlineData("orders this month", "thismonth")]
    [InlineData("orders tomorrow", "tomorrow")]
    [InlineData("orders 7 days", "7d")]
    [InlineData("orders kal", "yesterday")]
    [InlineData("آرڈرز پچھلے ہفتے", "lastweek")]
    public void OrdersWithAnyPeriod_ParsesToTheOrderList(string message, string period)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.OrdersToday, parsed!.Kind);
        Assert.Equal(period, parsed.Text);
    }

    [Fact]
    public void FillerIsStrippedBeforeACustomerName()
    {
        var parsed = CommandParser.TryParse("acha Sara ka order deliver ho gaya.");
        Assert.Equal(CommandKind.FuzzyStatusUpdate, parsed!.Kind);
        Assert.Equal("Sara", parsed.Text);
    }

    [Fact]
    public void FirstNameThatLooksLikeAFillerIsKept()
    {
        Assert.Equal("Zara", CommandParser.TryParse("Zara ka order deliver ho gaya")!.Text);
    }

    [Fact]
    public void OrderMarkedDeliveredKeepsItsNumberWithFillerAndPunctuation()
    {
        var parsed = CommandParser.TryParse("bhai order 12 deliver ho gaya.");
        Assert.Equal(CommandKind.MarkStatus, parsed!.Kind);
        Assert.Equal(12, parsed.Number);
        Assert.Equal("delivered", parsed.Text);
    }

    [Theory]
    [InlineData("Sara ka order deliver nahi hua")]
    [InlineData("Sara ka order abhi tak pending hai")]
    [InlineData("Bilal ka order kab ship hoga")]
    [InlineData("Bilal ka order ship kab hoga?")]
    [InlineData("kya Hassan ka order deliver ho gaya")]
    [InlineData("Hassan ka order deliver ho gaya?")]
    [InlineData("Ayesha ka order wapas nahi aaya")]
    [InlineData("Sara ka order cancel mat karo")]
    public void StatusQuestionsAndNegationsAreNotStatusUpdates(string message)
    {
        Assert.NotEqual(CommandKind.FuzzyStatusUpdate, CommandParser.TryParse(message)?.Kind);
    }

    [Theory]
    [InlineData("Sara ka order deliver ho gaya", "deliver")]
    [InlineData("Bilal ka order ship kar diya.", "ship")]
    [InlineData("Ayesha ka order wapas aa gaya", "return")]
    public void StatementsStillUpdateTheStatus(string message, string expectedKeyword)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.FuzzyStatusUpdate, parsed!.Kind);
        Assert.Equal(expectedKeyword, parsed.Text2);
    }

    [Fact]
    public void QuestionAboutACustomerFieldIsNotAnUpdate()
    {
        Assert.NotEqual(CommandKind.CustomerUpdate, CommandParser.TryParse("Sara ka address Lahore?")?.Kind);
        Assert.Equal(CommandKind.CustomerUpdate, CommandParser.TryParse("Sara ka address Lahore")?.Kind);
    }

    [Fact]
    public void ParsesMarkStatus_WithOrderNumberAndKeyword()
    {
        var parsed = CommandParser.TryParse("mark 3 shipped");
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.MarkStatus, parsed!.Kind);
        Assert.Equal(3, parsed.Number);
        Assert.Equal("shipped", parsed.Text);
    }

    [Theory]
    [InlineData("mark 13 completed")]
    [InlineData("order 13 complete ho gaya")]
    [InlineData("mark 13 mukammal")]
    [InlineData("آرڈر 13 مکمل ہو گیا")]
    public void CompleteWording_MeansDelivered_NotShipped(string message)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.MarkStatus, parsed!.Kind);
        Assert.Equal(13, parsed.Number);
        Assert.Equal("delivered", parsed.Text);
    }

    [Theory]
    [InlineData("status", null)]
    [InlineData("update status", null)]
    [InlineData("status 13", 13)]
    [InlineData("order 13 status", 13)]
    [InlineData("mark 13", 13)]
    [InlineData("اسٹیٹس 13", 13)]
    public void StatusPicker_ParsedWithOrOutAnOrderNumber(string message, int? number)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.StatusPicker, parsed!.Kind);
        Assert.Equal(number, parsed.Number);
    }

    [Theory]
    [InlineData("kal ke kitne orders the?", "yesterday")]
    [InlineData("کل کے کتنے آرڈرز تھے؟", "yesterday")]
    [InlineData("kal kitne orders aaye", "yesterday")]
    [InlineData("aaj kitne orders aaye?", null)]
    [InlineData("pichle mahine ke kitne orders the", "lastmonth")]
    public void CountQuestionsAboutOrders_MapToThePeriodReport(string message, string? period)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.OrdersToday, parsed!.Kind);
        Assert.Equal(period, parsed.Text);
    }

    [Theory]
    // orders
    [InlineData("orders last quarter", CommandKind.OrdersToday, "lastquarter")]
    [InlineData("orders this week", CommandKind.OrdersToday, "thisweek")]
    [InlineData("orders is hafte", CommandKind.OrdersToday, "thisweek")]
    [InlineData("pichle hafte ke orders", CommandKind.OrdersToday, "lastweek")]
    [InlineData("آرڈرز پچھلے ہفتے", CommandKind.OrdersToday, "lastweek")]
    [InlineData("پچھلے مہینے کے آرڈرز", CommandKind.OrdersToday, "lastmonth")]
    [InlineData("orders this year", CommandKind.OrdersToday, "thisyear")]
    [InlineData("orders last 15 days", CommandKind.OrdersToday, "15d")]
    [InlineData("pichle 3 mahine ke orders", CommandKind.OrdersToday, "3m")]
    [InlineData("orders tomorrow", CommandKind.OrdersToday, "tomorrow")]
    [InlineData("agle din ke orders", CommandKind.OrdersToday, "tomorrow")]
    [InlineData("orders parso", CommandKind.OrdersToday, "d-2")]
    [InlineData("orders 1 May 2026 se 15 May 2026", CommandKind.OrdersToday, "range:2026-05-01..2026-05-15")]
    [InlineData("1 مئی 2026 سے 15 مئی 2026 تک کے آرڈرز", CommandKind.OrdersToday, "range:2026-05-01..2026-05-15")]
    // summary / sales
    [InlineData("summary last year", CommandKind.TodaysSummary, "lastyear")]
    [InlineData("sales this quarter", CommandKind.TodaysSummary, "thisquarter")]
    [InlineData("pichle saal ki sales", CommandKind.TodaysSummary, "lastyear")]
    [InlineData("سیلز پچھلے ہفتے", CommandKind.TodaysSummary, "lastweek")]
    // profit
    [InlineData("profit last week", CommandKind.Profit, "lastweek")]
    [InlineData("profit last quarter", CommandKind.Profit, "lastquarter")]
    [InlineData("munafa is saal", CommandKind.Profit, "thisyear")]
    [InlineData("pichle hafte ka profit", CommandKind.Profit, "lastweek")]
    [InlineData("منافع پچھلے سال", CommandKind.Profit, "lastyear")]
    // expenses / net
    [InlineData("expenses last quarter", CommandKind.ExpenseList, "lastquarter")]
    [InlineData("kharcha pichle hafte", CommandKind.ExpenseList, "lastweek")]
    [InlineData("kal ka kharcha", CommandKind.ExpenseList, "yesterday")]
    [InlineData("اخراجات پچھلے مہینے", CommandKind.ExpenseList, "lastmonth")]
    [InlineData("net last quarter", CommandKind.MonthlyNet, "lastquarter")]
    // customers / discounts / products
    [InlineData("customers last month", CommandKind.CustomerList, "lastmonth")]
    [InlineData("pichle hafte ke customers", CommandKind.CustomerList, "lastweek")]
    [InlineData("گاہک پچھلے مہینے", CommandKind.CustomerList, "lastmonth")]
    [InlineData("discounts last month", CommandKind.DiscountPerformance, "lastmonth")]
    [InlineData("discount report this year", CommandKind.DiscountPerformance, "thisyear")]
    [InlineData("ڈسکاؤنٹس پچھلے مہینے", CommandKind.DiscountPerformance, "lastmonth")]
    [InlineData("trending products last 30 days", CommandKind.TrendingProducts, "30d")]
    [InlineData("trending products pichle hafte", CommandKind.TrendingProducts, "lastweek")]
    [InlineData("slow movers 14 din", CommandKind.SlowMovers, "14d")]
    public void ReportsTakeAnyPeriod_InEnglishRomanUrduAndUrduScript(string message, CommandKind kind, string key)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(kind, parsed!.Kind);
        Assert.Equal(key, parsed.Text);
    }

    [Theory]
    [InlineData("Ayesha ka order")]
    [InlineData("orders 12")]
    [InlineData("customers list")]
    [InlineData("customer Hassan")]
    [InlineData("expense 500 packaging")]
    [InlineData("Hassan ke orders")]
    public void NamesAndNumbers_AreNotTakenForAPeriod(string message)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.True(parsed is null || parsed.Text is null || parsed.Kind is not (CommandKind.OrdersToday or CommandKind.CustomerList or CommandKind.ExpenseList),
            $"{message} -> {parsed?.Kind} {parsed?.Text}");
    }

    [Theory]
    [InlineData("export orders last quarter", "orders", "lastquarter")]
    [InlineData("export orders this year", "orders", "thisyear")]
    [InlineData("export orders 1 May 2026 se 15 May 2026", "orders", "range:2026-05-01..2026-05-15")]
    [InlineData("export orders pichle hafte", "orders", "lastweek")]
    [InlineData("export orders 30 days", "orders", "30d")]
    public void ExportTakesAnyPeriod(string message, string datasets, string period)
    {
        var export = CommandParser.TryParse(message)!.Export!;
        Assert.Equal(datasets, string.Join(",", export.Datasets));
        Assert.Equal(period, export.Period);
    }

    [Fact]
    public void OrderNumberAlone_StillShowsTheOrder_NotTheStatusPicker() =>
        Assert.Equal(CommandKind.OrderDetail, CommandParser.TryParse("order 13")!.Kind);

    [Fact]
    public void ParsesAddProduct_WithNameAndPrice()
    {
        var parsed = CommandParser.TryParse("add product: Lawn Suit - 3500");
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.AddProduct, parsed!.Kind);
        Assert.Equal("Lawn Suit", parsed.Text);
        Assert.Equal(3500m, parsed.Amount);
    }

    [Fact]
    public void ParsesCancelOrder_WithNumber()
    {
        var parsed = CommandParser.TryParse("cancel order 5");
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.CancelOrder, parsed!.Kind);
        Assert.Equal(5, parsed.Number);
    }

    [Fact]
    public void ParsesCustomerOrderLookup_RomanUrduPattern()
    {
        var parsed = CommandParser.TryParse("ayesha ka order");
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.CustomerOrderLookup, parsed!.Kind);
        Assert.Equal("ayesha", parsed.Text);
    }

    [Fact]
    public void ParsesFuzzyStatusUpdate_BeforeGenericLookup()
    {
        var parsed = CommandParser.TryParse("ayesha ka order deliver ho gaya");
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.FuzzyStatusUpdate, parsed!.Kind);
        Assert.Equal("ayesha", parsed.Text);
        Assert.Equal("deliver", parsed.Text2);
    }

    [Fact]
    public void ParsesCreateDiscount_RawTextForFurtherParsing()
    {
        var parsed = CommandParser.TryParse("create discount: EID10, 10 percent, expires 15 days");
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.CreateDiscount, parsed!.Kind);
        Assert.Equal("EID10, 10 percent, expires 15 days", parsed.Text);
    }

    [Fact]
    public void FreeformOrderText_DoesNotMatchAnyDeterministicCommand()
    {
        var parsed = CommandParser.TryParse("Sara, 1 shirt, 03009876543, Gulberg Lahore");
        Assert.Null(parsed);
    }

    [Theory]
    [InlineData("yes", true)]
    [InlineData("YES", true)]
    [InlineData("haan", true)]
    [InlineData("no", false)]
    public void IsAffirmative_RecognisesCommonConfirmations(string message, bool expected)
    {
        Assert.Equal(expected, CommandParser.IsAffirmative(message));
    }

    [Theory]
    [InlineData("aaj ke orders", CommandKind.OrdersToday, null)]
    [InlineData("آج کے آرڈرز", CommandKind.OrdersToday, null)]
    [InlineData("kal ke orders", CommandKind.OrdersToday, "yesterday")]
    [InlineData("orders yesterday", CommandKind.OrdersToday, "yesterday")]
    [InlineData("کل کے آرڈرز", CommandKind.OrdersToday, "yesterday")]
    [InlineData("pichle mahine ke orders", CommandKind.OrdersToday, "lastmonth")]
    [InlineData("orders last month", CommandKind.OrdersToday, "lastmonth")]
    [InlineData("kal ka summary", CommandKind.TodaysSummary, "yesterday")]
    [InlineData("آج کا خلاصہ", CommandKind.TodaysSummary, null)]
    [InlineData("کل کا خلاصہ", CommandKind.TodaysSummary, "yesterday")]
    [InlineData("last month summary", CommandKind.TodaysSummary, "lastmonth")]
    [InlineData("پچھلے مہینے کا خلاصہ", CommandKind.TodaysSummary, "lastmonth")]
    [InlineData("پینڈنگ آرڈر", CommandKind.PendingOrders, null)]
    [InlineData("ہفتہ وار خلاصہ", CommandKind.WeeklySummary, null)]
    public void ParsesReportPeriods_RomanUrduAndUrduScript(string message, CommandKind kind, string? period)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(kind, parsed!.Kind);
        Assert.Equal(period, parsed.Text);
    }

    [Theory]
    [InlineData("mark 3 bhej diya", 3, "shipped")]
    [InlineData("mark 3 deliver ho gaya", 3, "delivered")]
    [InlineData("آرڈر 3 شپ ہو گیا", 3, "shipped")]
    [InlineData("آرڈر ۳ ڈیلیور ہو گیا", 3, "delivered")]
    [InlineData("آرڈر 12 پیڈ", 12, "paid")]
    [InlineData("order 4 shipped", 4, "shipped")]
    [InlineData("mark 3 shipped", 3, "shipped")]
    public void ParsesMarkStatus_Synonyms(string message, int number, string status)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.MarkStatus, parsed!.Kind);
        Assert.Equal(number, parsed.Number);
        Assert.Equal(status, parsed.Text);
    }

    [Fact]
    public void MarkStatus_WithUnknownVerb_FallsThrough()
    {
        Assert.NotEqual(CommandKind.MarkStatus, CommandParser.TryParse("order 3 shirt 2500")?.Kind);
    }

    [Theory]
    [InlineData("Ayesha کا آرڈر", CommandKind.CustomerOrderLookup, "Ayesha")]
    [InlineData("عائشہ کی آرڈر", CommandKind.CustomerOrderLookup, "عائشہ")]
    [InlineData("Ayesha کا ٹریکنگ", CommandKind.TrackingLookup, "Ayesha")]
    public void ParsesUrduScriptCustomerLookups(string message, CommandKind kind, string name)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(kind, parsed!.Kind);
        Assert.Equal(name, parsed.Text);
    }

    [Theory]
    [InlineData("Ayesha کا آرڈر ڈیلیور ہو گیا", "deliver")]
    [InlineData("Ayesha کا آرڈر شپ ہو گیا", "ship")]
    [InlineData("ayesha ka order bhej diya", "ship")]
    public void ParsesFuzzyStatusUpdate_UrduWords(string message, string keyword)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.FuzzyStatusUpdate, parsed!.Kind);
        Assert.Equal("Ayesha", parsed.Text, ignoreCase: true);
        Assert.Equal(keyword, parsed.Text2);
    }

    [Theory]
    [InlineData("receipt", null, null)]
    [InlineData("Receipt 12", 12, null)]
    [InlineData("receipt #12", 12, null)]
    [InlineData("rasid 3", 3, null)]
    [InlineData("invoice 7", 7, null)]
    [InlineData("رسید 5", 5, null)]
    [InlineData("receipt Ayesha", null, "Ayesha")]
    [InlineData("Ayesha ki receipt", null, "Ayesha")]
    [InlineData("📄 order receipt 4", 4, null)]
    public void ParsesReceiptCommand(string message, int? number, string? name)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.Receipt, parsed!.Kind);
        Assert.Equal(number, parsed.Number);
        Assert.Equal(name, parsed.Text);
    }

    [Theory]
    [InlineData("logo", CommandKind.BrandingHelp, "logo")]
    [InlineData("Banner", CommandKind.BrandingHelp, "banner")]
    [InlineData("receipt logo", CommandKind.BrandingHelp, "logo")]
    [InlineData("لوگو", CommandKind.BrandingHelp, "logo")]
    [InlineData("remove logo", CommandKind.RemoveBranding, "logo")]
    [InlineData("banner hatao", CommandKind.RemoveBranding, "banner")]
    [InlineData("delete receipt banner", CommandKind.RemoveBranding, "banner")]
    public void ParsesBrandingCommands(string message, CommandKind kind, string text)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(kind, parsed!.Kind);
        Assert.Equal(text, parsed.Text);
    }

    [Theory]
    [InlineData("logo", true, "logo")]
    [InlineData("Receipt Banner", true, "banner")]
    [InlineData("بینر", true, "banner")]
    [InlineData("Ayesha ka order", false, "")]
    [InlineData(null, false, "")]
    public void ParsesBrandingCaption(string? caption, bool expected, string kind)
    {
        Assert.Equal(expected, CommandParser.TryParseBrandingCaption(caption, out var parsedKind));
        Assert.Equal(kind, parsedKind);
    }

    [Fact]
    public void ReceiptWithCustomerNamedLogo_StillBrandingHelp()
    {
        // "receipt logo" is the branding help, not a receipt for a customer called "logo".
        Assert.Equal(CommandKind.BrandingHelp, CommandParser.TryParse("receipt logo")!.Kind);
    }

    [Theory]
    [InlineData("receipt par apna logo lagana hai", "logo")]
    [InlineData("bill mein banner kaise lagaon", "banner")]
    [InlineData("receipt par image lagani hai", null)]
    [InlineData("invoice mein apni tasveer chahiye", null)]
    [InlineData("mujhe logo add karna hai", "logo")]
    [InlineData("رسید پر لوگو لگانا ہے", "logo")]
    public void ParsesBrandingWishInFreeText(string message, string? kind)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.BrandingHelp, parsed!.Kind);
        Assert.Equal(kind, parsed.Text);
    }

    [Theory]
    [InlineData("Logo T-shirt - 1500")]
    [InlineData("Ayesha ka order logo wala 2 suit")]
    [InlineData("Banner Stand - 2500")]
    public void BrandingWish_DoesNotHijackProductsOrOrders(string message)
    {
        Assert.NotEqual(CommandKind.BrandingHelp, CommandParser.TryParse(message)?.Kind);
    }

    [Theory]
    [InlineData("ye mera logo hai", true, "logo")]
    [InlineData("receipt ke liye banner", true, "banner")]
    [InlineData("order screenshot Ayesha 2 suit 03001234567 aaj ke liye", false, "")]
    public void BrandingCaption_AcceptsShortSentences(string caption, bool expected, string kind)
    {
        Assert.Equal(expected, CommandParser.TryParseBrandingCaption(caption, out var parsed));
        Assert.Equal(kind, parsed);
    }

    [Theory]
    [InlineData("export", "", null)]
    [InlineData("Export", "", null)]
    [InlineData("excel", "", null)]
    [InlineData("export orders", "orders", null)]
    [InlineData("export orders customers", "orders,customers", null)]
    [InlineData("export orders, catalog and discounts", "orders,catalog,discounts", null)]
    [InlineData("export all", "orders,customers,catalog,discounts,expenses", null)]
    [InlineData("export sab kuch", "orders,customers,catalog,discounts,expenses", null)]
    [InlineData("export orders 30 days", "orders", "30d")]
    [InlineData("export orders last month", "orders", "lastmonth")]
    [InlineData("export orders pichle mahine", "orders", "lastmonth")]
    [InlineData("export orders today", "orders", "today")]
    [InlineData("export orders kal", "orders", "yesterday")]
    [InlineData("download customers", "customers", null)]
    [InlineData("customers export", "customers", null)]
    [InlineData("catalog excel", "catalog", null)]
    [InlineData("ایکسپورٹ کیٹلاگ", "catalog", null)]
    [InlineData("📊 export products", "catalog", null)]
    public void ParsesExport(string message, string datasets, string? period)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.NotNull(parsed);
        Assert.Equal(CommandKind.Export, parsed!.Kind);
        Assert.Equal(datasets, string.Join(",", parsed.Export!.Datasets));
        Assert.Equal(period, parsed.Export.Period);
    }

    [Theory]
    [InlineData("Ayesha excel")]
    [InlineData("customer export now please")]
    [InlineData("Excel Sheet Set - 1500")]
    public void Export_DoesNotHijackOtherMessages(string message)
    {
        Assert.NotEqual(CommandKind.Export, CommandParser.TryParse(message)?.Kind);
    }

    [Theory]
    [InlineData("📋 Menu", CommandKind.Menu)]
    [InlineData("➕ Naya order", CommandKind.NewOrderHelp)]
    [InlineData("➕ New order", CommandKind.NewOrderHelp)]
    [InlineData("📦 Orders today", CommandKind.OrdersToday)]
    [InlineData("📋 Menu", CommandKind.Menu)]
    [InlineData("📋 مینو", CommandKind.Menu)]
    [InlineData("📖 Guide", CommandKind.Guide)]
    [InlineData("📖 گائیڈ", CommandKind.Guide)]
    [InlineData("➕ نیا آرڈر", CommandKind.NewOrderHelp)]
    [InlineData("📦 آج کے آرڈرز", CommandKind.OrdersToday)]
    public void ShortcutButtonLabels_AreRealCommands(string label, CommandKind kind)
    {
        Assert.Equal(kind, CommandParser.TryParse(label)?.Kind);
    }

    [Fact]
    public void SlashCommands_AllResolveToRealCommands_WithWhatsAppSafeNames()
    {
        Assert.InRange(CommandParser.SlashCommands.Count, 1, 30);
        foreach (var (name, description, text) in CommandParser.SlashCommands)
        {
            Assert.Matches("^[a-z0-9]{1,20}$", name);
            Assert.InRange(description.Length, 1, 100);
            Assert.NotNull(CommandParser.TryParse("/" + name));
            Assert.Equal(CommandParser.TryParse(text)!.Kind, CommandParser.TryParse("/" + name)!.Kind);
        }
        Assert.Equal(CommandKind.OrdersToday, CommandParser.TryParse("/orders")!.Kind);
        Assert.Equal(CommandKind.NewOrderHelp, CommandParser.TryParse("/NewOrder")!.Kind);
        Assert.Null(CommandParser.TryParse("/doesnotexist"));
    }

    [Theory]
    [InlineData("shortcut off", "off")]
    [InlineData("shortcuts on", "on")]
    [InlineData("shortcut band", "off")]
    [InlineData("quick actions chalu", "on")]
    public void ParsesShortcutToggle(string message, string value)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.Shortcuts, parsed!.Kind);
        Assert.Equal(value, parsed.Text);
    }

    [Theory]
    [InlineData("mark 3 returned")]
    [InlineData("mark 3 return ho gaya")]
    [InlineData("mark 3 wapas aa gaya")]
    [InlineData("آرڈر 3 واپس آ گیا")]
    [InlineData("order 3 wapas")]
    public void ParsesMarkReturned(string message)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.MarkStatus, parsed!.Kind);
        Assert.Equal(3, parsed.Number);
        Assert.Equal("returned", parsed.Text);
    }

    [Theory]
    [InlineData("Ayesha ka order wapas aa gaya", "return")]
    [InlineData("Ayesha کا آرڈر واپس آ گیا", "return")]
    [InlineData("Ayesha ka order deliver ho gaya", "deliver")]
    public void FuzzyStatusUpdate_KnowsReturns(string message, string keyword)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.FuzzyStatusUpdate, parsed!.Kind);
        Assert.Equal(keyword, parsed.Text2);
    }

    [Theory]
    [InlineData("delivery 200", 200)]
    [InlineData("Delivery charges: Rs 250", 250)]
    [InlineData("delivery fee 150", 150)]
    [InlineData("free delivery", 0)]
    [InlineData("delivery free", 0)]
    [InlineData("ڈیلیوری 180", 180)]
    public void ParsesDeliveryChargeDefault(string message, int amount)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.DeliveryCharge, parsed!.Kind);
        Assert.Equal(amount, parsed.Amount);
    }

    [Fact]
    public void DeliveryChargeAlone_ShowsCurrentSetting()
    {
        var parsed = CommandParser.TryParse("delivery charge");
        Assert.Equal(CommandKind.DeliveryCharge, parsed!.Kind);
        Assert.Null(parsed.Amount);
    }

    [Theory]
    [InlineData("order 12 delivery 300", 12, 300)]
    [InlineData("12 delivery 0", 12, 0)]
    [InlineData("order 12 delivery free", 12, 0)]
    [InlineData("order #12 free delivery", 12, 0)]
    public void ParsesSavedOrderDeliveryCharge(string message, int id, int amount)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.OrderDeliveryCharge, parsed!.Kind);
        Assert.Equal(id, parsed.Number);
        Assert.Equal(amount, parsed.Amount);
    }

    [Theory]
    [InlineData("mark 3 delivered", "delivered")]
    [InlineData("mark 3 deliver ho gaya", "delivered")]
    public void Delivery_DoesNotBreakDeliveredStatus(string message, string status)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.MarkStatus, parsed!.Kind);
        Assert.Equal(status, parsed.Text);
    }

    [Theory]
    [InlineData("Sara, 1 shirt, 03001234567, delivery 300", 300)]
    [InlineData("Sara 2 suit 0300-1234567 Gulberg, delivery charges 250", 250)]
    [InlineData("Ayesha 1 lawn suit +200 delivery", 200)]
    [InlineData("Bilal, 1 shirt, 03001234567, free delivery", 0)]
    [InlineData("Bilal 1 shirt delivery Rs 40", 40)]
    [InlineData("Sana, 1 suit, 03001234567, ڈیلیوری 180", 180)]
    [InlineData("Sana 1 suit delivery: ۲۵۰", 250)]
    public void FindsDeliveryChargeInsideOrderText(string message, int expected)
    {
        Assert.True(CommandParser.TryFindDeliveryInOrderText(message, out var amount));
        Assert.Equal(expected, amount);
    }

    [Theory]
    [InlineData("delivery -5000")]
    [InlineData("delivery - 200")]
    [InlineData("delivery: -200")]
    public void RefusesNegativeDeliveryAmount(string message)
    {
        Assert.False(CommandParser.TryParseDeliveryAmount(message, out _));
    }

    [Theory]
    [InlineData("Sara 1 suit, delivery -5000, 03001234567")]
    [InlineData("Sara 1 suit, -300 delivery, 03001234567")]
    public void NeverReadsNegativeDeliveryInOrderTextAsPositive(string message)
    {
        Assert.False(CommandParser.TryFindDeliveryInOrderText(message, out _));
    }

    [Theory]
    [InlineData("Sara, 1 shirt, 03001234567")]
    [InlineData("Sara 1 shirt, delivery 15 tareekh ko, 03001234567")]
    [InlineData("Sara 1 shirt, delivery date 20 oct")]
    [InlineData("Sara 1 shirt 03001234567 delivery jaldi chahiye")]
    [InlineData("Sara, 2 suit deliver kar dena, 03001234567")]
    public void IgnoresDatesPhonesAndPlainMentionsOfDelivery(string message)
    {
        Assert.False(CommandParser.TryFindDeliveryInOrderText(message, out _));
    }

    [Theory]
    [InlineData("edit order 12", 12)]
    [InlineData("Edit Order #12", 12)]
    [InlineData("order 12 edit", 12)]
    [InlineData("order 12 badlo", 12)]
    [InlineData("change order 7", 7)]
    [InlineData("edit order", null)]
    [InlineData("آرڈر 12 تبدیل", 12)]
    [InlineData("✏️ edit order 3", 3)]
    public void ParsesEditOrder(string message, int? number)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.EditOrder, parsed!.Kind);
        Assert.Equal(number, parsed.Number);
    }

    [Theory]
    [InlineData("1 = 3", "qty", 1, 3, null, null)]
    [InlineData("qty 2 = 5", "qty", 2, 5, null, null)]
    [InlineData("item 1 ko 4", "qty", 1, 4, null, null)]
    [InlineData("price 1 = 1500", "price", 1, null, 1500, null)]
    [InlineData("rate 2 1200", "price", 2, null, 1200, null)]
    [InlineData("remove 2", "remove", 2, null, null, null)]
    [InlineData("2 hatao", "remove", 2, null, null, null)]
    [InlineData("add Shirt 2", "add", null, 2, null, "Shirt")]
    [InlineData("add 2 Shirt", "add", null, 2, null, "Shirt")]
    [InlineData("add Sugar 5 kg", "add", null, 1, null, "Sugar 5 kg")]
    [InlineData("phone 0300-111 2222", "phone", null, null, null, "03001112222")]
    [InlineData("address House 5, Gulberg", "address", null, null, null, "House 5, Gulberg")]
    [InlineData("name Sara Khan", "name", null, null, null, "Sara Khan")]
    [InlineData("delivery 250", "delivery", null, null, 250, null)]
    [InlineData("free delivery", "delivery", null, null, 0, null)]
    [InlineData("payment jazzcash", "payment", null, null, null, "jazzcash")]
    [InlineData("done", "done", null, null, null, null)]
    [InlineData("bas", "done", null, null, null, null)]
    public void ParsesOrderEditInstructions(string message, string kind, int? item, int? qty, int? amount, string? text)
    {
        Assert.True(CommandParser.TryParseOrderEdit(message, out var change));
        Assert.Equal(kind, change.Kind);
        Assert.Equal(item, change.Item);
        Assert.Equal(qty, change.Quantity);
        Assert.Equal(amount, change.Amount is null ? null : (int?)change.Amount);
        Assert.Equal(text, change.Text);
    }

    [Fact]
    public void EditOrder_DoesNotStealOtherOrderCommands()
    {
        Assert.Equal(CommandKind.MarkStatus, CommandParser.TryParse("mark 12 shipped")!.Kind);
        Assert.Equal(CommandKind.OrderDeliveryCharge, CommandParser.TryParse("order 12 delivery 300")!.Kind);
        Assert.Equal(CommandKind.CancelOrder, CommandParser.TryParse("cancel order 12")!.Kind);
        Assert.False(CommandParser.TryParseOrderEdit("orders today", out _));
    }

    [Theory]
    [InlineData("order 12", 12)]
    [InlineData("Order #5", 5)]
    [InlineData("#7", 7)]
    [InlineData("آرڈر 12", 12)]
    public void ParsesOrderDetail(string message, int number)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.OrderDetail, parsed!.Kind);
        Assert.Equal(number, parsed.Number);
    }

    [Theory]
    [InlineData("order 12 advance 500", 12, 500)]
    [InlineData("12 paid 1000", 12, 1000)]
    [InlineData("order #12 mila 300 rs", 12, 300)]
    [InlineData("advance 500 order 12", 12, 500)]
    [InlineData("payment Rs 750 for order 3", 3, 750)]
    public void ParsesOrderPayment(string message, int id, int amount)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.OrderPayment, parsed!.Kind);
        Assert.Equal(id, parsed.Number);
        Assert.Equal(amount, parsed.Amount);
    }

    [Fact]
    public void OrderPaymentAndDetail_DoNotStealOtherCommands()
    {
        Assert.Equal("paid", CommandParser.TryParse("mark 12 paid")!.Text);
        Assert.Equal(CommandKind.MarkStatus, CommandParser.TryParse("order 12 paid")!.Kind);
        Assert.Equal(CommandKind.OrderDeliveryCharge, CommandParser.TryParse("order 12 delivery 300")!.Kind);
        Assert.Equal(CommandKind.EditOrder, CommandParser.TryParse("order 12 edit")!.Kind);
        Assert.Equal(CommandKind.OrdersToday, CommandParser.TryParse("orders today")!.Kind);
    }

    [Theory]
    [InlineData("exchange 12 1 to L", 12, "1", "L")]
    [InlineData("size exchange 12 #2 to color white", 12, "2", "color white")]
    public void SizeExchange_ParsesOrderItemAndVariant(string text, int order, string item, string variant)
    {
        var parsed = CommandParser.TryParse(text);
        Assert.Equal(CommandKind.SizeExchange, parsed!.Kind);
        Assert.Equal(order, parsed.Number);
        Assert.Equal(item, parsed.Text);
        Assert.Equal(variant, parsed.Text2);
    }

    [Theory]
    [InlineData("Sara, 1 shirt, 03001234567, advance 500 jazzcash", 500)]
    [InlineData("Sara 2 suit 0300-1234567, 1000 advance diya", 1000)]
    [InlineData("Sara 1 shirt advance paid Rs 300", 300)]
    [InlineData("Sana 1 suit ایڈوانس 400", 400)]
    public void FindsAdvanceInsideOrderText(string message, int expected)
    {
        Assert.True(CommandParser.TryFindAdvanceInOrderText(message, out var amount));
        Assert.Equal(expected, amount);
    }

    [Theory]
    [InlineData("Sara, 1 shirt, 03001234567, advance jazzcash se karegi")]
    [InlineData("Sara 1 shirt advance 03001234567")]
    [InlineData("Sara 1 shirt, 0300-1234567")]
    public void NoAdvance_WhenNoAmountIsStated(string message)
    {
        Assert.False(CommandParser.TryFindAdvanceInOrderText(message, out _));
    }

    [Theory]
    [InlineData("stock", null, null, null)]
    [InlineData("inventory", null, null, null)]
    [InlineData("stock Shirt 20", "Shirt", "set", 20)]
    [InlineData("stock: Lawn Suit = 5", "Lawn Suit", "set", 5)]
    [InlineData("Shirt stock 20", "Shirt", "set", 20)]
    [InlineData("Shirt ka stock 15", "Shirt", "set", 15)]
    [InlineData("stock Shirt +10", "Shirt", "add", 10)]
    [InlineData("stock Shirt off", "Shirt", "off", null)]
    // A minus right before the number takes stock away; it is not a product called "stock Shirt" priced 5.
    [InlineData("stock Shirt -5", "Shirt", "add", -5)]
    [InlineData("Shirt ka stock -3", "Shirt", "add", -3)]
    // A dash with spaces is only a separator, as in "stock: Lawn Suit = 5".
    [InlineData("stock Shirt - 5", "Shirt", "set", 5)]
    public void ParsesStockCommands(string message, string? product, string? mode, int? amount)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.Stock, parsed!.Kind);
        Assert.Equal(product, parsed.Text);
        Assert.Equal(mode, parsed.Text2);
        Assert.Equal(amount, parsed.Amount is null ? null : (int?)parsed.Amount);
    }

    [Fact]
    public void Stock_DoesNotStealProductLines()
    {
        Assert.Equal(CommandKind.AddProduct, CommandParser.TryParse("Shirt - 1800")!.Kind);
        Assert.Equal(CommandKind.AddProduct, CommandParser.TryParse("Sugar 5 kg - 500")!.Kind);
    }

    [Theory]
    [InlineData("Sara ka phone 0300-111 2222", "Sara", "phone", "03001112222")]
    [InlineData("Sara ka naya number 03001112222", "Sara", "phone", "03001112222")]
    [InlineData("Ayesha Khan ka address House 5, Gulberg", "Ayesha Khan", "address", "House 5, Gulberg")]
    [InlineData("Bilal ki city Karachi", "Bilal", "city", "Karachi")]
    [InlineData("customer Sara phone 03001112222", "Sara", "phone", "03001112222")]
    [InlineData("customer Sara name Sara Khan", "Sara", "name", "Sara Khan")]
    [InlineData("Sara کا پتہ گلبرگ لاہور", "Sara", "address", "گلبرگ لاہور")]
    public void ParsesCustomerUpdate(string message, string who, string field, string value)
    {
        var parsed = CommandParser.TryParse(message);
        Assert.Equal(CommandKind.CustomerUpdate, parsed!.Kind);
        Assert.Equal(who, parsed.Text);
        Assert.Equal(field, parsed.Text2);
        Assert.Equal(value, parsed.Text3);
    }

    [Theory]
    [InlineData("Sara ka phone kya hai")]
    [InlineData("Sara ka phone abc")]
    [InlineData("Sara ka address?")]
    public void CustomerUpdate_IgnoresQuestionsAndBadPhones(string message)
    {
        Assert.NotEqual(CommandKind.CustomerUpdate, CommandParser.TryParse(message)?.Kind);
    }

    [Fact]
    public void CustomerUpdate_DoesNotStealOtherCustomerCommands()
    {
        Assert.Equal(CommandKind.CustomerOrderLookup, CommandParser.TryParse("Sara ka order")!.Kind);
        Assert.Equal(CommandKind.TrackingLookup, CommandParser.TryParse("Sara ka tracking")!.Kind);
        Assert.Equal(CommandKind.CustomerDetail, CommandParser.TryParse("customer Sara")!.Kind);
        Assert.Equal(CommandKind.FuzzyStatusUpdate, CommandParser.TryParse("Sara ka order deliver ho gaya")!.Kind);
    }
}

public class NewProductPrefixTests
{
    [Theory]
    [InlineData("naya product: Shirt - 1800", "Shirt", 1800)]
    [InlineData("new product: Stole - 600, cost 300,", "Stole", 600)]
    [InlineData("Naya Product : Shawl - 2,200", "Shawl", 2200)]
    [InlineData("naya maal: Chiffon Dupatta - 1200", "Chiffon Dupatta", 1200)]
    [InlineData("nayi cheez: Chiffon Dupatta - 1200", "Chiffon Dupatta", 1200)]
    [InlineData("nai chiz: Chiffon Dupatta - 1200", "Chiffon Dupatta", 1200)]
    [InlineData("نیا مال: Chiffon Dupatta - 1200", "Chiffon Dupatta", 1200)]
    [InlineData("نئی چیز: Chiffon Dupatta - 1200", "Chiffon Dupatta", 1200)]
    public void TheMenuWording_AddsAProduct(string text, string name, int price)
    {
        var parsed = CommandParser.TryParse(text)!;
        Assert.Equal(CommandKind.AddProduct, parsed.Kind);
        Assert.Equal(name, parsed.Text);
        Assert.Equal(price, parsed.Amount);
    }

    [Theory]
    [InlineData("naya product hai Shirt")]
    [InlineData("naya product: Shirt")]
    public void SentencesWithoutAPrice_AreNotProductLines(string text) =>
        Assert.NotEqual(CommandKind.AddProduct, CommandParser.TryParse(text)?.Kind);
}

public class ProductLineEndingInStockTests
{
    [Theory]
    [InlineData("Stole - 600, cost 300, stock 50", "Stole", 600)]
    [InlineData("Shirt - 1800, stock 10", "Shirt", 1800)]
    [InlineData("Stole - 600, cost 300,", "Stole", 600)]
    public void AProductLineWithTrailingStock_IsAProduct_NotAStockCommand(string text, string name, int price)
    {
        var parsed = CommandParser.TryParse(text)!;
        Assert.Equal(CommandKind.AddProduct, parsed.Kind);
        Assert.Equal(name, parsed.Text);
        Assert.Equal(price, parsed.Amount);
    }

    [Theory]
    [InlineData("Shirt stock 20")]
    [InlineData("stock Shirt 20")]
    [InlineData("Shirt ka stock 20")]
    [InlineData("stock Shirt +10")]
    public void PlainStockCommands_AreUnchanged(string text) => Assert.Equal(CommandKind.Stock, CommandParser.TryParse(text)!.Kind);

    // "sab ... delivered" marks every order of today; a customer's name with ka / ke / ki narrows it to that customer, so it is not that bulk change.
    [Theory]
    [InlineData("Sara ke sab orders delivered", false)]
    [InlineData("Bilal ka sab maal deliver ho gaya", false)]
    [InlineData("سارہ کے سب آرڈر delivered", false)]
    [InlineData("sab aaj wale delivered", true)]
    [InlineData("inka status delivered kar do", true)]
    [InlineData("mark all today delivered", true)]
    [InlineData("aaj ke sab delivered karo", true)]
    public void BulkTodayDelivered_IsNotACustomersOrders(string text, bool bulk) =>
        Assert.Equal(bulk, CommandParser.TryParse(text)?.Kind == CommandKind.MarkAllTodayDelivered);
}


public class ProductLineSanityTests
{
    [Theory]
    [InlineData("Shirt - -5")]
    [InlineData("Shirt -- 5")]
    [InlineData("Shirt = ")]
    [InlineData("- 500")]
    public void TyposThatWouldSaveAJunkProduct_AreNotProductLines(string text)
    {
        Assert.False(CommandParser.TryParseProductLine(text, out ProductLine? _));
        Assert.NotEqual(CommandKind.AddProduct, CommandParser.TryParse(text)?.Kind);
    }

    [Theory]
    [InlineData("Shirt - 1")]
    [InlineData("Polo Shirt - 500, cost 300, stock 10")]
    [InlineData("Sugar 5 kg - 500")]
    public void RealProductLines_StillParse(string text) => Assert.True(CommandParser.TryParseProductLine(text, out ProductLine? _));
}

public class TrailingRemarkTests
{
    [Theory]
    [InlineData("cancel 3 (confirm)", CommandKind.CancelOrder)]
    [InlineData("cancel 3 (yes)", CommandKind.CancelOrder)]
    [InlineData("mark 2 shipped (ok)", CommandKind.MarkStatus)]
    [InlineData("orders today (done)", CommandKind.OrdersToday)]
    public void ABracketedConfirmationRemark_IsIgnored(string text, CommandKind kind) => Assert.Equal(kind, CommandParser.TryParse(text)?.Kind);
}


public class FlatOffDiscountTests
{
    [Theory]
    [InlineData("SAVE200 200 off", "SAVE200, Rs.200 flat")]
    [InlineData("SAVE200, Rs. 200 off", "SAVE200, Rs.200 flat")]
    [InlineData("EID10 10%", "EID10, 10 percent")]
    [InlineData("EID10, 10 percent", "EID10, 10 percent")]
    [InlineData("WELCOME50, Rs.50 flat", "WELCOME50, Rs.50 flat")]
    public void DiscountSpecs_AreNormalised(string spec, string expected) => Assert.Equal(expected, CommandParser.NormalizeDiscountSpec(spec));

    [Fact]
    public void AFlatOffDiscount_ParsesAsACreateDiscountCommand() =>
        Assert.Equal(CommandKind.CreateDiscount, CommandParser.TryParse("create discount: SAVE200 200 off")?.Kind);
}
