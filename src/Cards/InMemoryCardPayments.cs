using System.Collections.Concurrent;
using System.Text.Json;
using Coin;

namespace Settle.Cards;

/// <summary>
/// Development and test double for <see cref="ICardPayments"/>: merchants are ready at once, hosted checkouts complete
/// when <see cref="CompleteCheckout"/> is called (or a test page visits them), terminal payments succeed when
/// <see cref="PresentCard"/> is called (or at once with <see cref="ApproveTerminalAtOnce"/>), saved cards are charged
/// unless their customer is in <see cref="DecliningCustomers"/>. Idempotent by reference. Webhooks are JSON
/// <c>{ "id", "kind", "reference", "checkoutRef", "paymentRef", "merchantRef", "amount", "currency" }</c> signed with
/// <see cref="WebhookSecret"/> as the whole signature.
/// </summary>
public sealed class InMemoryCardPayments : ICardPayments
{
    private readonly ConcurrentDictionary<string, MerchantAccount> _merchants = new();
    private readonly ConcurrentDictionary<string, (CheckoutRequest Request, CheckoutResult Result)> _checkouts = new();
    private readonly ConcurrentDictionary<string, CardPayment> _payments = new();
    private readonly ConcurrentDictionary<string, string> _byReference = new();
    private readonly ConcurrentDictionary<string, CardRefund> _refunds = new();
    private int _sequence;

    public string Provider => "in-memory";

    public bool ApproveTerminalAtOnce { get; set; }

    public string WebhookSecret { get; set; } = "whsec_test";

    public HashSet<string> DecliningCustomers { get; } = [];

    /// <summary>Readers that answer as online; any other reader is offline.</summary>
    public HashSet<string> OnlineReaders { get; } = [];

    public IReadOnlyCollection<CardRefund> Refunds => [.. _refunds.Values];

    public Task<MerchantAccount> CreateMerchantAsync(CreateMerchantRequest request, CancellationToken cancellationToken = default)
    {
        var id = _byReference.GetOrAdd("merchant:" + request.Reference, _ => "acct_" + Next());
        return Task.FromResult(_merchants.GetOrAdd(id, _ => new MerchantAccount(id, false, false, false)));
    }

    public Task<MerchantAccount> GetMerchantAsync(string merchantRef, CancellationToken cancellationToken = default) =>
        Task.FromResult(_merchants.TryGetValue(merchantRef, out var merchant) ? merchant : throw new CardProviderException("No such merchant.", "resource_missing"));

    /// <summary>The merchant finished the provider's onboarding (the test's stand-in for the business entering its details).</summary>
    public void CompleteOnboarding(string merchantRef) => _merchants[merchantRef] = new MerchantAccount(merchantRef, true, true, true);

    public Task<Uri> MerchantOnboardingLinkAsync(string merchantRef, Uri returnUrl, Uri refreshUrl, CancellationToken cancellationToken = default) =>
        Task.FromResult(new Uri("https://cards.invalid/onboarding/" + merchantRef + "?return=" + Uri.EscapeDataString(returnUrl.ToString())));

    public Task<string> CreateCustomerAsync(string reference, string? merchantRef = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(_byReference.GetOrAdd("customer:" + merchantRef + ":" + reference, _ => "cus_" + Next()));

    public Task<HostedCheckout> CreateCheckoutAsync(CheckoutRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = _byReference.GetOrAdd("checkout:" + request.Reference, _ => "cs_" + Next());
        _checkouts.TryAdd(id, (request, new CheckoutResult(id, request.Reference, CardPaymentState.Pending, null, request.CustomerRef, null, request.Amount)));
        return Task.FromResult(new HostedCheckout(id, new Uri("https://cards.invalid/checkout/" + id)));
    }

    /// <summary>The payer finished the hosted page: paid (and the card saved when asked) or, with <paramref name="paid"/> false, gave up.</summary>
    public CheckoutResult CompleteCheckout(string checkoutRef, bool paid = true)
    {
        var (request, result) = _checkouts[checkoutRef];
        var customer = result.CustomerRef ?? (request.SaveCard ? "cus_" + Next() : null);
        string? payment = null;
        if (paid && request.Amount is { } amount)
        {
            payment = "pi_" + Next();
            _payments[payment] = new CardPayment(payment, request.Reference, CardPaymentState.Succeeded, amount, CardLabel: "VISA •••• 4242");
        }

        var done = result with
        {
            State = paid ? CardPaymentState.Succeeded : CardPaymentState.Canceled, PaymentRef = payment, CustomerRef = customer,
            CardRef = paid && request.SaveCard ? "pm_" + Next() : null,
        };
        _checkouts[checkoutRef] = (request, done);
        return done;
    }

    public Task<CheckoutResult> GetCheckoutAsync(string checkoutRef, string? merchantRef = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(_checkouts.TryGetValue(checkoutRef, out var checkout) ? checkout.Result : throw new CardProviderException("No such checkout.", "resource_missing"));

    public Task<CardPayment> ChargeSavedCardAsync(SavedCardCharge request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = _byReference.GetOrAdd("payment:" + request.Reference, _ => "pi_" + Next());
        return Task.FromResult(_payments.GetOrAdd(id, _ => DecliningCustomers.Contains(request.CustomerRef)
            ? new CardPayment(id, request.Reference, CardPaymentState.Failed, request.Amount, "Your card was declined.")
            : new CardPayment(id, request.Reference, CardPaymentState.Succeeded, request.Amount, CardLabel: "VISA •••• 4242")));
    }

    public Task<CardPayment> StartTerminalPaymentAsync(TerminalPaymentRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!OnlineReaders.Contains(request.ReaderRef))
        {
            throw new CardProviderException("The card reader is offline.", "terminal_reader_offline");
        }

        var id = _byReference.GetOrAdd("payment:" + request.Reference, _ => "pi_" + Next());
        return Task.FromResult(_payments.GetOrAdd(id, _ => new CardPayment(id, request.Reference, ApproveTerminalAtOnce ? CardPaymentState.Succeeded : CardPaymentState.Pending, request.Amount,
            CardLabel: ApproveTerminalAtOnce ? "VISA •••• 4242" : null)));
    }

    /// <summary>The customer tapped or inserted the card at the reader: approved, or with <paramref name="approved"/> false declined.</summary>
    public CardPayment PresentCard(string paymentRef, bool approved = true) =>
        _payments[paymentRef] = _payments[paymentRef] with
        {
            State = approved ? CardPaymentState.Succeeded : CardPaymentState.Failed, FailureReason = approved ? null : "Your card was declined.",
            CardLabel = approved ? "VISA •••• 4242" : null,
        };

    public Task<CardPayment> GetPaymentAsync(string paymentRef, string? merchantRef = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(_payments.TryGetValue(paymentRef, out var payment) ? payment : throw new CardProviderException("No such payment.", "resource_missing"));

    public Task CancelTerminalPaymentAsync(string readerRef, string paymentRef, string? merchantRef = null, CancellationToken cancellationToken = default)
    {
        if (_payments.TryGetValue(paymentRef, out var payment) && payment.State is CardPaymentState.Pending or CardPaymentState.RequiresAction)
        {
            _payments[paymentRef] = payment with { State = CardPaymentState.Canceled };
        }

        return Task.CompletedTask;
    }

    public Task<CardRefund> RefundAsync(CardRefundRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_payments.TryGetValue(request.PaymentRef, out var payment) || payment.State != CardPaymentState.Succeeded)
        {
            throw new CardProviderException("Only a payment that went through can be refunded.", "charge_not_refundable");
        }

        var refunded = _refunds.Values.Where(r => r.RefundRef.StartsWith(request.PaymentRef + ":", StringComparison.Ordinal)).Sum(r => r.Amount.Amount);
        var id = request.PaymentRef + ":" + request.Reference;
        if (!_refunds.ContainsKey(id) && refunded + request.Amount.Amount > payment.Amount.Amount)
        {
            throw new CardProviderException("The refund is more than is left of the payment.", "amount_too_large");
        }

        return Task.FromResult(_refunds.GetOrAdd(id, _ => new CardRefund(id, request.Reference, CardPaymentState.Succeeded, request.Amount)));
    }

    public Task<TerminalReader> GetReaderAsync(string readerRef, string? merchantRef = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new TerminalReader(readerRef, readerRef, OnlineReaders.Contains(readerRef)));

    public CardEvent ParseWebhook(string payload, string? signature)
    {
        if (signature != WebhookSecret)
        {
            throw new CardWebhookException("The webhook signature does not match.");
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var kind = Enum.TryParse<CardEventKind>(Text("kind"), out var parsed) ? parsed : CardEventKind.Other;
            Money? amount = root.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number && Text("currency") is { } currency ? new Money(a.GetDecimal(), currency) : null;
            return new CardEvent(Text("id") ?? "evt_" + Next(), kind, Text("kind") ?? "other", Text("reference"), Text("checkoutRef"), Text("paymentRef"), Text("merchantRef"), amount);
        }
        catch (JsonException e)
        {
            throw new CardWebhookException("The webhook is not JSON: " + e.Message);
        }
    }

    private string Next() => Interlocked.Increment(ref _sequence).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
}
