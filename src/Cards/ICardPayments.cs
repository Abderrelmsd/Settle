namespace Settle.Cards;

/// <summary>
/// Card acceptance, provider-agnostic: merchants (businesses taking payments on their own provider account through the
/// platform), hosted checkout pages and saved cards (the card never reaches the platform: PCI SAQ A), merchant-initiated
/// charges, card terminals, refunds and signed webhooks. Every request carries the platform's <c>Reference</c> and is
/// idempotent by it. Settle ships <see cref="InMemoryCardPayments"/> and the Stripe adapter.
/// </summary>
public interface ICardPayments
{
    string Provider { get; }

    Task<MerchantAccount> CreateMerchantAsync(CreateMerchantRequest request, CancellationToken cancellationToken = default);

    Task<MerchantAccount> GetMerchantAsync(string merchantRef, CancellationToken cancellationToken = default);

    /// <summary>The provider's page where the business enters its details; it comes back to <paramref name="returnUrl"/> (or <paramref name="refreshUrl"/> when the link expired).</summary>
    Task<Uri> MerchantOnboardingLinkAsync(string merchantRef, Uri returnUrl, Uri refreshUrl, CancellationToken cancellationToken = default);

    /// <summary>A customer record to save cards on (the platform's reference only; on a merchant's account when given).</summary>
    Task<string> CreateCustomerAsync(string reference, string? merchantRef = null, CancellationToken cancellationToken = default);

    Task<HostedCheckout> CreateCheckoutAsync(CheckoutRequest request, CancellationToken cancellationToken = default);

    Task<CheckoutResult> GetCheckoutAsync(string checkoutRef, string? merchantRef = null, CancellationToken cancellationToken = default);

    /// <summary>Charges a saved card; a decline comes back as <see cref="CardPaymentState.Failed"/> (or <see cref="CardPaymentState.RequiresAction"/>), not as an exception.</summary>
    Task<CardPayment> ChargeSavedCardAsync(SavedCardCharge request, CancellationToken cancellationToken = default);

    /// <summary>Sends the amount to the reader; the payment is <see cref="CardPaymentState.Pending"/> until the card is presented (poll <see cref="GetPaymentAsync"/>).</summary>
    Task<CardPayment> StartTerminalPaymentAsync(TerminalPaymentRequest request, CancellationToken cancellationToken = default);

    Task<CardPayment> GetPaymentAsync(string paymentRef, string? merchantRef = null, CancellationToken cancellationToken = default);

    /// <summary>Stops a terminal payment that has not gone through (the reader clears its screen).</summary>
    Task CancelTerminalPaymentAsync(string readerRef, string paymentRef, string? merchantRef = null, CancellationToken cancellationToken = default);

    Task<CardRefund> RefundAsync(CardRefundRequest request, CancellationToken cancellationToken = default);

    Task<TerminalReader> GetReaderAsync(string readerRef, string? merchantRef = null, CancellationToken cancellationToken = default);

    /// <summary>Checks the webhook's signature and reads it; throws <see cref="CardWebhookException"/> when it is not genuine.</summary>
    CardEvent ParseWebhook(string payload, string? signature);
}
