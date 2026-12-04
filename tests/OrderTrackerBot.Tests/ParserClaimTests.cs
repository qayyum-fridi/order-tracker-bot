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

    // From multilingual-intents-v2.csv: item, price, balance, report and payment sentences that a broad rule took.
    [Theory]
    [InlineData("Add Lawn Suit to the order")]
    [InlineData("Lawn Suit آرڈر میں شامل کریں")]
    [InlineData("Kids Shoes is order mein shamil karein")]
    [InlineData("Add four bottles to the order")]
    [InlineData("Order mein chaar bottles shamil karein")]
    [InlineData("صرف اس آرڈر کی قیمت تبدیل کریں")]
    [InlineData("Sirf is order ki price tabdeel karein")]
    [InlineData("غیر ضروری آرڈر لائن صاف کریں")]
    [InlineData("Ghair zaroori order line saaf karein")]
    [InlineData("آرڈر پہنچا دیا گیا نشان زد کریں")]
    [InlineData("Add shipping charges to the order")]
    [InlineData("آرڈر میں شپنگ کے اخراجات شامل کریں")]
    [InlineData("Order mein shipping ke ikhrajaat shamil karein")]
    [InlineData("Create a purchase order for Karim Traders")]
    [InlineData("Karim Traders کے لیے خریداری کا آرڈر بنائیں")]
    [InlineData("Karim Traders ke liye khareedari ka order banayein")]
    [InlineData("Hazf ki gayi order ki cheez bahaal karein")]
    [InlineData("Naye customer ka order shamil karein")]
    [InlineData("گاہک کی یہ خریداری درج کریں")]
    [InlineData("Prepare a new customer transaction")]
    [InlineData("گاہک کا نیا لین دین تیار کریں")]
    [InlineData("گاہک کا کل قرض معلوم کریں")]
    [InlineData("The customer requested a new delivery date")]
    [InlineData("Customer paid only half")]
    [InlineData("Customer ki tafseelat dikhayein")]
    [InlineData("Customer ka khata kholein")]
    [InlineData("Aakhri indraj hata dein")]
    [InlineData("Ghalat indraj hata dein")]
    [InlineData("Sirf yeh cheez hata dein")]
    [InlineData("Find all unfulfilled orders")]
    [InlineData("Find the delayed orders")]
    [InlineData("Find the total receivable")]
    [InlineData("Find the slow-moving products")]
    [InlineData("Find the highest-value order")]
    [InlineData("Find repeat customers")]
    [InlineData("Find stock differences")]
    [InlineData("Show the profit by product")]
    [InlineData("Show low-stock items")]
    [InlineData("Show the stock count by product")]
    [InlineData("ہر پروڈکٹ کے حساب سے اسٹاک کی تعداد دکھائیں")]
    [InlineData("سب سے زیادہ فروخت ہونے والی پروڈکٹس دکھائیں")]
    [InlineData("Sab se zyada farokht hone wali products dikhayein")]
    [InlineData("گاہک کے کھاتے کا بیلنس دکھائیں")]
    [InlineData("Show overdue customer accounts")]
    [InlineData("Show the customer purchase summary")]
    [InlineData("گاہکوں کی خریداری کا خلاصہ دکھائیں")]
    [InlineData("Show the customer ledger")]
    [InlineData("گاہک کا کھاتہ دکھائیں")]
    [InlineData("Dukan par mosool hone wali adaigi shamil karein")]
    [InlineData("Open a new bill for customer Ali.")]
    [InlineData("کسٹمر Ali کا نیا بل بنائیں۔")]
    [InlineData("یہ آرڈر مکمل کیے بغیر بند کر دیں۔")]
    public void Detailed_sentence_is_left_to_the_model(string message) => Assert.False(ConversationEngine.IsExactCommand(message), CommandParser.TryParse(message)?.Kind.ToString());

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
    [InlineData("نیا آرڈر بنا دیں", CommandKind.NewOrderHelp)]
    [InlineData("Show the expense summary", CommandKind.ExpenseList)]
    [InlineData("find chini", CommandKind.Catalog)]
    [InlineData("show my products", CommandKind.Catalog)]
    [InlineData("products dikhao", CommandKind.Catalog)]
    [InlineData("customers dikhao", CommandKind.CustomerList)]
    [InlineData("customer Sara", CommandKind.CustomerDetail)]
    [InlineData("Bag hata do", CommandKind.DeleteProduct)]
    [InlineData("dukan par 2 shirt", CommandKind.WalkInSale)]
    [InlineData("naya customer bana dein", CommandKind.DetailedForm)]
    [InlineData("Make a fresh invoice order", CommandKind.NewOrderHelp)]
    [InlineData("یہ آرڈر ابھی درج کریں", CommandKind.NewOrderHelp)]
    [InlineData("How do I create an order?", CommandKind.NewOrderHelp)]
    public void Neighbouring_commands_are_unchanged(string message, CommandKind kind) => Assert.Equal(kind, CommandParser.TryParse(message)?.Kind);
}
