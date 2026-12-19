using Coin;

namespace Settle.Cards;

/// <summary>Where a card payment stands.</summary>
public enum CardPaymentState
{
    /// <summary>Started, waiting for the card (a terminal, a hosted page) or for the provider.</summary>
    Pending,
    /// <summary>The cardholder must authenticate (3-D Secure) before it can go through.</summary>
    RequiresAction,
    Succeeded,
    /// <summary>Declined or failed; <see cref="CardPayment.FailureReason"/> says why.</summary>
    Failed,
    Canceled,
}

/// <summary>A business that takes card payments through the platform (a connected account), and whether it can yet.</summary>
public sealed record MerchantAccount(string MerchantRef, bool ChargesEnabled, bool PayoutsEnabled, bool DetailsSubmitted);

/// <summary>Opens a merchant account for a business: its country (ISO 3166-1 alpha-2) and the platform's reference for it (no personal data).</summary>
public sealed record CreateMerchantRequest(string Reference, string CountryCode);

/// <summary>
/// A payment page hosted by the provider (the card never reaches the platform). <see cref="Amount"/> null with
/// <see cref="SaveCard"/> saves a card for later charges without taking money; otherwise it charges the amount and,
/// with <see cref="SaveCard"/>, keeps the card for later charges (the first payment's strong authentication covers them).
/// On a merchant's account (<see cref="MerchantRef"/>) the platform takes <see cref="PlatformFee"/>.
/// </summary>
public sealed record CheckoutRequest(
    string Reference,
    Money? Amount,
    string Description,
    Uri SuccessUrl,
    Uri CancelUrl,
    string? CustomerRef = null,
    bool SaveCard = false,
    string? MerchantRef = null,
    Money? PlatformFee = null);

/// <summary>A hosted payment page: its reference and the address to send the payer to.</summary>
public sealed record HostedCheckout(string CheckoutRef, Uri Url);

/// <summary>How a hosted checkout ended: paid or card saved, and what to charge later (customer and card references).</summary>
public sealed record CheckoutResult(string CheckoutRef, string Reference, CardPaymentState State, string? PaymentRef, string? CustomerRef, string? CardRef, Money? Amount);

/// <summary>A charge to a card saved earlier, without the cardholder present (merchant-initiated).</summary>
public sealed record SavedCardCharge(string Reference, string CustomerRef, string CardRef, Money Amount, string Description, string? MerchantRef = null, Money? PlatformFee = null);

/// <summary>A payment on a card terminal (a reader registered with the provider), on a merchant's account when given.</summary>
public sealed record TerminalPaymentRequest(string Reference, string ReaderRef, Money Amount, string Description, string? MerchantRef = null, Money? PlatformFee = null);

/// <summary>A card payment as the provider has it.</summary>
public sealed record CardPayment(string PaymentRef, string Reference, CardPaymentState State, Money Amount, string? FailureReason = null, string? CardLabel = null);

/// <summary>Pays back part or all of a card payment.</summary>
public sealed record CardRefundRequest(string Reference, string PaymentRef, Money Amount, string? MerchantRef = null);

public sealed record CardRefund(string RefundRef, string Reference, CardPaymentState State, Money Amount);

/// <summary>A card terminal and whether it is reachable now.</summary>
public sealed record TerminalReader(string ReaderRef, string Label, bool Online);

/// <summary>What happened at the provider, from a signed webhook.</summary>
public enum CardEventKind
{
    CheckoutCompleted,
    PaymentSucceeded,
    PaymentFailed,
    Refunded,
    MerchantUpdated,
    /// <summary>Anything the platform does not act on.</summary>
    Other,
}

/// <summary>A webhook the provider sent, its signature checked: what happened and to what (references only).</summary>
public sealed record CardEvent(string EventId, CardEventKind Kind, string ProviderType, string? Reference, string? CheckoutRef, string? PaymentRef, string? MerchantRef, Money? Amount);

/// <summary>A webhook that is not from the provider (bad or old signature) or cannot be read.</summary>
public sealed class CardWebhookException(string message) : Exception(message);

/// <summary>The provider refused or failed a request; <see cref="Code"/> is its own error code when it gave one.</summary>
public class CardProviderException(string message, string? code = null, bool declined = false) : Exception(message)
{
    public string? Code { get; } = code;

    /// <summary>The card was declined (not a fault of the platform or the provider).</summary>
    public bool Declined { get; } = declined;
}
