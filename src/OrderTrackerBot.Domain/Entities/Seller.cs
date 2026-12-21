using OrderTrackerBot.Domain.Enums;

namespace OrderTrackerBot.Domain.Entities;

/// <summary>The merchant — the only party with a WhatsApp chat with the bot.</summary>
public class Seller
{
    public int Id { get; set; }
    public required string WhatsAppPhoneNumber { get; set; }
    public string? BusinessName { get; set; }
    public bool OnboardingComplete { get; set; }
    /// <summary>"counter" = sells only at the shop (no phone or address asked for an order); "delivery" = ships too; null = not asked yet.</summary>
    public string? SalesMode { get; set; }
    public string PreferredLanguage { get; set; } = "roman_urdu";
    public string? City { get; set; }
    /// <summary>IANA zone used for "today" boundaries; all stored timestamps stay UTC.</summary>
    public string TimeZoneId { get; set; } = "Asia/Karachi";
    public string? BusinessType { get; set; }
    public string? InstagramHandle { get; set; }
    /// <summary>Delivery charge added to every new order unless changed on that order ("delivery 200" sets it, "free delivery" clears it).</summary>
    public decimal DefaultDeliveryCharge { get; set; }
    /// <summary>National Tax Number printed on receipts (optional; online sellers need one to use couriers/marketplaces).</summary>
    public string? Ntn { get; set; }
    /// <summary>Sales Tax Registration Number; only sales-tax-registered sellers may issue a tax invoice.</summary>
    public string? Strn { get; set; }
    /// <summary>Percent of sales tax included in the seller's prices (e.g. 18). 0 = not charging sales tax, receipts stay plain receipts.</summary>
    public decimal SalesTaxRate { get; set; }
    /// <summary>The seller's own email address: receipts are emailed here by default ("email ali@shop.com"). Cleared by "reset account".</summary>
    public string? Email { get; set; }
    /// <summary>Receipt paper: null/"A5" (default), "A4", "80mm" or "58mm" thermal roll ("receipt size 80mm").</summary>
    public string? ReceiptSize { get; set; }
    /// <summary>Line printed at the bottom of every receipt instead of the default thank-you ("receipt footer ...").</summary>
    public string? ReceiptFooter { get; set; }
    /// <summary>The seller's own receipt look (colour, title, layout, what to show) as JSON; null = standard look ("receipt design").</summary>
    public string? ReceiptDesignJson { get; set; }
    /// <summary>Short line printed under the shop name on every receipt ("receipt header ...").</summary>
    public string? ReceiptHeader { get; set; }
    /// <summary>Contact line printed under the shop name, e.g. email and extra phone numbers ("receipt contact ...").</summary>
    public string? ReceiptContact { get; set; }
    /// <summary>Label sheet for shipping / business labels: null/"4x6" (default), "A6" or "50x30" (mm sticker) ("label size a6").</summary>
    public string? LabelSize { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Free trial end; null until onboarding completes (trial starts then).</summary>
    public DateTime? TrialEndsAt { get; set; }
    public SubscriptionPlan Plan { get; set; } = SubscriptionPlan.Trial;
    public SellerStatus Status { get; set; } = SellerStatus.Active;
    public DateTime? SubscriptionActiveUntil { get; set; }
    public DateTime? TrialReminderSentAt { get; set; }
    public DateTime? LastWeeklySummaryAt { get; set; }
    /// <summary>UTC instant of the Pakistan-time month that <see cref="ImagesUsed"/> counts. A different month resets the count (lazily, on the next picture).</summary>
    public DateTime? ImagePeriodStart { get; set; }
    /// <summary>Image units used in the current month: 1 per picture, 3 for a picture that needed a price-list or register read.</summary>
    public int ImagesUsed { get; set; }
    /// <summary>When the 80% notice was sent for the current month; null = not sent yet.</summary>
    public DateTime? ImageQuotaWarnedAt { get; set; }
    /// <summary>AI units used in the current month (<see cref="ImagePeriodStart"/> is the same period): 1 per AI-read text, 2 per voice note transcribed.</summary>
    public int AiUnitsUsed { get; set; }
    /// <summary>When the 80% AI notice was sent for the current month; null = not sent yet.</summary>
    public DateTime? AiQuotaWarnedAt { get; set; }
    /// <summary>SHA-256 of the client dashboard bearer token (null = none issued). The token itself is never stored.</summary>
    public string? ClientApiTokenHash { get; set; }
    /// <summary>Salted SHA-256 of the WhatsApp login code waiting for this seller (null = none). Cleared on use.</summary>
    public string? ClientLoginCodeHash { get; set; }
    public DateTime? ClientLoginCodeSentAt { get; set; }
    public DateTime? ClientLoginCodeExpiresAt { get; set; }
    /// <summary>Wrong codes typed against the current login code. The code stops working after five.</summary>
    public int ClientLoginAttempts { get; set; }

    public ConversationSession? Session { get; set; }
    public ICollection<Product> Products { get; set; } = new List<Product>();
    public ICollection<Customer> Customers { get; set; } = new List<Customer>();
    public ICollection<Order> Orders { get; set; } = new List<Order>();
    public ICollection<Discount> Discounts { get; set; } = new List<Discount>();
    public ICollection<LoyaltyRule> LoyaltyRules { get; set; } = new List<LoyaltyRule>();
    public ICollection<SellerPaymentMethod> PaymentMethods { get; set; } = new List<SellerPaymentMethod>();
}

/// <summary>Persists where a seller is mid-flow so the bot can resume after a days-long gap.</summary>
public class ConversationSession
{
    public int Id { get; set; }
    public int SellerId { get; set; }
    public Seller? Seller { get; set; }
    public ConversationState State { get; set; } = ConversationState.Idle;
    /// <summary>JSON-serialized scratch data for the in-flight flow (draft order, clarification options, pending product name...).</summary>
    public string? ContextJson { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class Product
{
    public int Id { get; set; }
    public int SellerId { get; set; }
    /// <summary>The code printed on the item and read by a scanner. Separate from Sku; the seller can change it.</summary>
    public string? Barcode { get; set; }
    public Seller? Seller { get; set; }
    public required string Name { get; set; }
    public decimal Price { get; set; }
    /// <summary>Price for buyers in price group A / B / C; null = the regular <see cref="Price"/>.</summary>
    public decimal? PriceA { get; set; }
    public decimal? PriceB { get; set; }
    public decimal? PriceC { get; set; }
    /// <summary>Price group (A, B or C) a new sale uses for this product; null = the regular price.</summary>
    public string? DefaultPriceGroup { get; set; }
    /// <summary>sale | service. null = sale.</summary>
    public string? ItemKind { get; set; }
    /// <summary>The price a buyer in this group pays: the group's level when set, else <see cref="Price"/>.</summary>
    public decimal PriceFor(string? group) => group switch
    {
        "A" => PriceA ?? Price,
        "B" => PriceB ?? Price,
        "C" => PriceC ?? Price,
        _ => Price
    };
    /// <summary>piece | kg | gram | dozen | liter | meter | yard | pack — the catalog listing is the atomic sellable unit.</summary>
    public string UnitType { get; set; } = "piece";
    /// <summary>How many units one listing holds, e.g. 5 for a "Sugar 5kg" pack.</summary>
    public decimal UnitQty { get; set; } = 1;
    public string? Category { get; set; }
    public string? Size { get; set; }
    public string? Color { get; set; }
    public string? Sku { get; set; }
    public int? StockQty { get; set; }
    /// <summary>What the seller paid for one listing (seller-only: never shown to buyers or on receipts).</summary>
    public decimal? CostPrice { get; set; }
    /// <summary>Seller-defined extra attributes ("fabric": "cotton") as a JSON object of name -> value; Color/Size/Category/Sku have their own columns.</summary>
    public string? AttributesJson { get; set; }
    /// <summary>The price before the sale. Shown as "was X, now Y" when set and above <see cref="Price"/>; null = no regular price.</summary>
    public decimal? RegularPrice { get; set; }
    /// <summary>Who the product is for: kids, men, women, unisex (clothing and lawn).</summary>
    public string? AgeGroup { get; set; }
    /// <summary>The size chart as the seller writes it, e.g. "S 36, M 38, L 40".</summary>
    public string? SizeChart { get; set; }
    /// <summary>Last date the stock may be sold (grocery, beauty, food).</summary>
    public DateTime? ExpiryDate { get; set; }
    /// <summary>The manufacturer's batch or lot number (grocery, beauty).</summary>
    public string? BatchNumber { get; set; }
    /// <summary>Warranty length in months (electronics).</summary>
    public int? WarrantyMonths { get; set; }
    /// <summary>Model name or number (electronics, hardware).</summary>
    public string? Model { get; set; }
    /// <summary>Brand or maker (electronics, hardware, beauty).</summary>
    public string? Brand { get; set; }
    /// <summary>Minutes to prepare a made-to-order item (food and bakery).</summary>
    public int? PrepMinutes { get; set; }
    /// <summary>True when the item is made after the order (food and bakery); null = not said.</summary>
    public bool? MadeToOrder { get; set; }
    /// <summary>Allergens the item contains, as the seller writes them (food and bakery).</summary>
    public string? Allergens { get; set; }
    /// <summary>Length x width x height as the seller writes it, e.g. "30 x 20 x 10 cm" (hardware).</summary>
    public string? Dimensions { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>The seller's logo/banner for PDF receipts. Its own table so the image bytes aren't loaded with the Seller on every message.</summary>
public class SellerBranding
{
    public int Id { get; set; }
    public int SellerId { get; set; }
    public byte[]? Logo { get; set; }
    public byte[]? Banner { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A business cost the seller logged ("expense 500 packaging"). Category is the first word of the note, lower-cased, so the monthly net can group them.</summary>
public class Expense
{
    public int Id { get; set; }
    public int SellerId { get; set; }
    public decimal Amount { get; set; }
    public required string Category { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Stock written off (damaged, expired, stolen). UnitCost is copied from the product when logged, so later cost changes don't rewrite history.</summary>
public class Loss
{
    public int Id { get; set; }
    public int SellerId { get; set; }
    public int? ProductId { get; set; }
    public required string ProductName { get; set; }
    public int Quantity { get; set; }
    public decimal UnitCost { get; set; }
    public string? Reason { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Pay given to a worker ("Ali ki 5000 dihari"). Amount is the total paid; Days is set for daily-rate entries.</summary>
public class WageEntry
{
    public int Id { get; set; }
    public int SellerId { get; set; }
    public required string WorkerName { get; set; }
    public decimal Amount { get; set; }
    public int? Days { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class Customer
{
    public int Id { get; set; }
    public int SellerId { get; set; }
    public Seller? Seller { get; set; }
    /// <summary>The longest customer name kept. SQL Server's indexed column rejects a longer value, in a lookup as well as in a save.</summary>
    public const int MaxNameLength = 200;

    private string _name = "";
    public required string Name { get => _name; set => _name = FitName(value); }

    /// <summary>Cuts a name to <see cref="MaxNameLength"/> without splitting an emoji. Shorter names and null come back unchanged.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(name))]
    public static string? FitName(string? name) =>
        name is null || name.Length <= MaxNameLength ? name
        : name[..(char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength)].TrimEnd();

    public string? Phone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    /// <summary>The buyer's own email, for "email receipt 12 to buyer". Saved with "Sara ka email sara@mail.com".</summary>
    public string? Email { get; set; }
    public string? PreferredContact { get; set; }
    public string? Notes { get; set; }
    /// <summary>Which price group (A, B or C) this buyer pays; null = regular price.</summary>
    public string? PriceGroup { get; set; }

    /// <summary>Soft delete: hidden from customer views, restorable for 30 days, then purged.</summary>
    public DateTime? DeletedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<Order> Orders { get; set; } = new List<Order>();
}

/// <summary>Wholesale/bulk pricing: the per-unit rate for orders of at least <see cref="MinQty"/> units.</summary>
public class PriceTier
{
    public int Id { get; set; }
    public int ProductId { get; set; }
    public Product? Product { get; set; }
    public decimal MinQty { get; set; }
    public decimal PricePerUnit { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
