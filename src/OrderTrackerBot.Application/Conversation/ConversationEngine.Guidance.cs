using OrderTrackerBot.Domain.Entities;
using OrderTrackerBot.Domain.Enums;
using OrderTrackerBot.Application.Templates;

namespace OrderTrackerBot.Application.Conversation;

// "kya karun" / "kaise karun" / "?" (typed or spoken): a short tip for exactly where the seller is right now. It never changes the state,
// so a half-finished order or setup step survives the question.
public partial class ConversationEngine
{
    private async Task SendContextualGuideAsync(Seller seller, ConversationSession session, SessionContextData ctx, CancellationToken ct)
    {
        // A finished seller with nothing pending just gets the normal command list.
        if (session.State == ConversationState.Idle && seller.OnboardingComplete)
        {
            await ExecuteCommandAsync(seller, session, ctx, new ParsedCommand { Kind = CommandKind.Help }, ct);
            return;
        }

        await ReplyAsync(seller,
            MessageTemplates.Get("guidance.001", GuidanceFor(session.State, ctx, seller, _features.Discounts)), ct);
    }

    /// <summary>How many numbered options the open question shows ("1 se {n}"): the stored pick list, else the default two.</summary>
    internal static int OptionCount(SessionContextData ctx) => (ctx.ClarificationOptions ?? DefaultClarificationOptions.ToList()).Count;

    /// <summary>What the draft is waiting for, in the seller's words. Never the internal field name.</summary>
    private static string MissingFieldLabel(string? field) => field switch
    {
        "CustomerName" => MessageTemplates.Get("midflow.field.name"),
        "Phone" => MessageTemplates.Get("midflow.field.phone"),
        "Address" => MessageTemplates.Get("midflow.field.address"),
        "NewProductPrice" => MessageTemplates.Get("midflow.field.price"),
        "MappedProductName" => MessageTemplates.Get("midflow.field.product"),
        "ProductChoice" or "VariantChoice" or "PriceChoice" or "DeliveryChoice" or "CustomerMatch" => MessageTemplates.Get("midflow.field.choice"),
        _ => MessageTemplates.Get("midflow.field.name"),
    };

    /// <summary>The same for the text given to the model, in English. Never the internal field name: a model repeats what it is shown.</summary>
    private static string MissingFieldForModel(string? field) => field switch
    {
        "Address" => "the buyer's address",
        "NewProductPrice" => "the price of a new product",
        "MappedProductName" => "which catalog product is meant",
        "ProductChoice" => "whether the unknown product is new or one of the catalog products offered",
        "VariantChoice" => "which size or colour of the product",
        "PriceChoice" => "which price to use",
        "DeliveryChoice" => "which delivery charge to use",
        "CustomerMatch" => "whether the buyer is an existing customer",
        _ => "the buyer's name or phone",
    };

    internal static string GuidanceFor(ConversationState state, SessionContextData ctx, Seller? seller = null, bool discounts = false) => state switch
    {
        // Only a seller who has not finished setup is told to type "start"; a set-up seller is never sent back to it.
        ConversationState.Idle when ctx.PendingProductJson is not null => MessageTemplates.Get("guidance.idle.product"),
        ConversationState.Idle when seller?.OnboardingComplete == true => MessageTemplates.Get("guidance.idle.ready"),
        ConversationState.Idle => MessageTemplates.Get("guidance.002"),
        ConversationState.OnboardingLanguage or ConversationState.AwaitingLanguageChoice => MessageTemplates.Get("guidance.003"),
        ConversationState.OnboardingStartChoice => MessageTemplates.Get("guidance.004"),
        ConversationState.OnboardingBusinessName => MessageTemplates.Get("guidance.005"),
        ConversationState.OnboardingIndustry => MessageTemplates.Get("guidance.006"),
        ConversationState.OnboardingOptionalDetails => MessageTemplates.Get("guidance.007"),
        ConversationState.OnboardingCatalogSize => MessageTemplates.Get("guidance.008"),
        ConversationState.OnboardingAddProduct =>
            MessageTemplates.Get("guidance.product.add", IndustryProfiles.Resolve(seller?.BusinessType).MainLine),
        ConversationState.AwaitingOrderConfirmation =>
            MessageTemplates.Get("guidance.009"),
        ConversationState.AwaitingOrderMissingFields =>
            MessageTemplates.Get("guidance.010", MissingFieldLabel(ctx.PendingMissingField)),
        ConversationState.AwaitingMultiOrderConfirmation => MessageTemplates.Get("guidance.011"),
        ConversationState.AwaitingClarificationChoice or ConversationState.AwaitingOrderGroupingChoice or ConversationState.AwaitingRuntimeFilterChoice
            or ConversationState.AwaitingBroadcastAudienceChoice or ConversationState.AwaitingBroadcastChannelChoice or ConversationState.AwaitingReceiptOrderChoice
            or ConversationState.AwaitingSupportQueryPick => MessageTemplates.Get("guidance.012", OptionCount(ctx)),
        ConversationState.AwaitingDuplicateOrderConfirmation => MessageTemplates.Get("guidance.dup"),
        ConversationState.AwaitingCancelConfirmation or ConversationState.AwaitingBulkStatusConfirmation
            or ConversationState.AwaitingCodCollectedConfirmation or ConversationState.AwaitingResetConfirmation or ConversationState.AwaitingDeleteCustomerConfirmation
            or ConversationState.AwaitingLoyaltyDiscountConfirmation or ConversationState.AwaitingSupportReplyConfirmation
            or ConversationState.AwaitingImportConfirmation => MessageTemplates.Get("guidance.013"),
        ConversationState.AwaitingVoiceConfirmation => MessageTemplates.Get("guidance.014"),
        ConversationState.AwaitingOrderEdit => OrderEditHelpText(discounts),
        ConversationState.AwaitingReceiptDesign => ReceiptDesignHelp,
        ConversationState.AwaitingDiscountDetails => MessageTemplates.Get("guidance.015"),
        ConversationState.AwaitingPaymentMethodInput => MessageTemplates.Get("guidance.016"),
        _ when GuidedOpenKey(state) is { } openKey => MessageTemplates.Get(openKey),
        _ => MessageTemplates.Get("guidance.017")
    };
}
