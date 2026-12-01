using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OrderTrackerBot.Domain.Entities;

namespace OrderTrackerBot.Application.Abstractions;

public interface IAppDbContext
{
    DbSet<Seller> Sellers { get; }
    DbSet<ConversationSession> Sessions { get; }
    DbSet<Product> Products { get; }
    DbSet<ProductImage> ProductImages { get; }
    DbSet<CustomerPhoto> CustomerPhotos { get; }
    DbSet<Customer> Customers { get; }
    DbSet<Order> Orders { get; }
    DbSet<OrderItem> OrderItems { get; }
    DbSet<Discount> Discounts { get; }
    DbSet<Category> Categories { get; }
    DbSet<ProductAlias> ProductAliases { get; }
    DbSet<LoyaltyRule> LoyaltyRules { get; }
    DbSet<SellerPaymentMethod> PaymentMethods { get; }
    DbSet<ActionLog> ActionLogs { get; }
    DbSet<MerchantFeedback> MerchantFeedbacks { get; }
    DbSet<CustomerFeedback> CustomerFeedbacks { get; }
    DbSet<PriceTier> PriceTiers { get; }
    DbSet<Campaign> Campaigns { get; }
    DbSet<CampaignSend> CampaignSends { get; }
    DbSet<MessageLog> MessageLogs { get; }
    DbSet<ProcessedWebhookMessage> ProcessedWebhookMessages { get; }
    DbSet<PendingWebhookMessage> PendingWebhookMessages { get; }
    DbSet<InstagramConnection> InstagramConnections { get; }
    DbSet<CommentLead> CommentLeads { get; }
    DbSet<SupportQuery> SupportQueries { get; }
    DbSet<SellerBranding> SellerBrandings { get; }
    DbSet<Expense> Expenses { get; }
    DbSet<CounterReturn> CounterReturns { get; }
    DbSet<BuyerEnquiry> BuyerEnquiries { get; }
    DbSet<Loss> Losses { get; }
    DbSet<WageEntry> WageEntries { get; }
    DbSet<StaffMember> StaffMembers { get; }
    DbSet<CashDrawerSession> CashDrawerSessions { get; }
    DbSet<CashMovement> CashMovements { get; }
    DbSet<Payout> Payouts { get; }
    DbSet<UnplacedUtterance> UnplacedUtterances { get; }
    DbSet<StrategyStat> StrategyStats { get; }
    DbSet<UnknownNumberWord> UnknownNumberWords { get; }
    DbSet<LearnedKeyword> LearnedKeywords { get; }
    DbSet<KeywordRule> KeywordRules { get; }
    DbSet<MessageTemplateRow> MessageTemplateRows { get; }
    DbSet<FeatureAreaRow> FeatureAreas { get; }
    DbSet<LearnedKeywordVote> LearnedKeywordVotes { get; }
    DbSet<RouterDecision> RouterDecisions { get; }
    DbSet<PendingActionRecord> PendingActions { get; }
    DbSet<ConfirmationRecord> ConfirmationRecords { get; }
    DbSet<PipelineTrace> PipelineTraces { get; }
    DbSet<AiCallLog> AiCallLogs { get; }

    /// <summary>Transactions for a save that must commit or roll back as one (see ConversationEngine.InSaveTransactionAsync).</summary>
    DatabaseFacade Database { get; }
    DbSet<CustomField> CustomFields { get; }
    DbSet<CustomFieldValue> CustomFieldValues { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
