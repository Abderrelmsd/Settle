using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Coin;
using Microsoft.Extensions.Options;

namespace Settle.Cards.Stripe;

/// <summary>
/// <see cref="ICardPayments"/> on Stripe's REST API (no Stripe SDK): Connect accounts for merchants, with direct charges
/// on their accounts and the platform's application fee; Checkout for hosted payments and saving cards; off-session
/// PaymentIntents for saved cards; Terminal server-driven payments on registered readers; refunds; webhooks checked
/// against <c>Stripe-Signature</c> (HMAC-SHA256 of <c>{timestamp}.{payload}</c>). Each write sends the platform's
/// reference as the <c>Idempotency-Key</c> and as <c>metadata[reference]</c>.
/// </summary>
public sealed class StripeCardPayments(HttpClient http, IOptions<StripeOptions> options, TimeProvider time) : ICardPayments
{
    private readonly StripeOptions _options = options.Value;

    public string Provider => "stripe";

    public async Task<MerchantAccount> CreateMerchantAsync(CreateMerchantRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var json = await SendAsync(HttpMethod.Post, "v1/accounts", [("type", _options.MerchantAccountType), ("country", request.CountryCode.ToUpperInvariant()),
            ("metadata[reference]", request.Reference)], "merchant:" + request.Reference, null, cancellationToken).ConfigureAwait(false);
        return Merchant(json.RootElement);
    }

    public async Task<MerchantAccount> GetMerchantAsync(string merchantRef, CancellationToken cancellationToken = default)
    {
        using var json = await SendAsync(HttpMethod.Get, "v1/accounts/" + Uri.EscapeDataString(merchantRef), [], null, null, cancellationToken).ConfigureAwait(false);
        return Merchant(json.RootElement);
    }

    public async Task<Uri> MerchantOnboardingLinkAsync(string merchantRef, Uri returnUrl, Uri refreshUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(returnUrl);
        ArgumentNullException.ThrowIfNull(refreshUrl);
        using var json = await SendAsync(HttpMethod.Post, "v1/account_links", [("account", merchantRef), ("refresh_url", refreshUrl.ToString()), ("return_url", returnUrl.ToString()),
            ("type", "account_onboarding")], null, null, cancellationToken).ConfigureAwait(false);
        return new Uri(Text(json.RootElement, "url") ?? throw new CardProviderException("Stripe gave no onboarding link."));
    }

    public async Task<string> CreateCustomerAsync(string reference, string? merchantRef = null, CancellationToken cancellationToken = default)
    {
        using var json = await SendAsync(HttpMethod.Post, "v1/customers", [("metadata[reference]", reference)], "customer:" + reference, merchantRef, cancellationToken).ConfigureAwait(false);
        return Text(json.RootElement, "id")!;
    }

    public async Task<HostedCheckout> CreateCheckoutAsync(CheckoutRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<(string, string)>
        {
            ("success_url", request.SuccessUrl.ToString()), ("cancel_url", request.CancelUrl.ToString()), ("client_reference_id", request.Reference), ("metadata[reference]", request.Reference),
        };
        if (request.CustomerRef is { } customer)
        {
            form.Add(("customer", customer));
        }

        if (request.Amount is { } amount)
        {
            form.AddRange([("mode", "payment"), ("line_items[0][quantity]", "1"), ("line_items[0][price_data][currency]", Currency(amount)),
                ("line_items[0][price_data][unit_amount]", Minor(amount)), ("line_items[0][price_data][product_data][name]", request.Description),
                ("payment_intent_data[metadata][reference]", request.Reference), ("payment_intent_data[description]", request.Description)]);
            if (request.SaveCard)
            {
                form.Add(("payment_intent_data[setup_future_usage]", "off_session"));
                if (request.CustomerRef is null)
                {
                    form.Add(("customer_creation", "always"));
                }
            }

            if (request.PlatformFee is { } fee)
            {
                form.Add(("payment_intent_data[application_fee_amount]", Minor(fee)));
            }
        }
        else
        {
            if (!request.SaveCard || request.CustomerRef is null)
            {
                throw new ArgumentException("A checkout without an amount saves a card, on a customer.", nameof(request));
            }

            form.AddRange([("mode", "setup"), ("payment_method_types[0]", "card"), ("setup_intent_data[metadata][reference]", request.Reference)]);
        }

        using var json = await SendAsync(HttpMethod.Post, "v1/checkout/sessions", form, "checkout:" + request.Reference, request.MerchantRef, cancellationToken).ConfigureAwait(false);
        return new HostedCheckout(Text(json.RootElement, "id")!, new Uri(Text(json.RootElement, "url")!));
    }

    public async Task<CheckoutResult> GetCheckoutAsync(string checkoutRef, string? merchantRef = null, CancellationToken cancellationToken = default)
    {
        using var json = await SendAsync(HttpMethod.Get, "v1/checkout/sessions/" + Uri.EscapeDataString(checkoutRef) + "?expand[]=setup_intent&expand[]=payment_intent", [], null, merchantRef,
            cancellationToken).ConfigureAwait(false);
        var session = json.RootElement;
        var status = Text(session, "status");
        var paid = Text(session, "payment_status") is "paid" or "no_payment_required";
        var state = status == "complete" && paid ? CardPaymentState.Succeeded : status == "expired" ? CardPaymentState.Canceled : CardPaymentState.Pending;
        var intent = session.TryGetProperty("payment_intent", out var pi) ? pi : default;
        var setup = session.TryGetProperty("setup_intent", out var si) ? si : default;
        var paymentRef = intent.ValueKind == JsonValueKind.Object ? Text(intent, "id") : intent.ValueKind == JsonValueKind.String ? intent.GetString() : null;
        var card = setup.ValueKind == JsonValueKind.Object ? Id(setup, "payment_method") : intent.ValueKind == JsonValueKind.Object ? Id(intent, "payment_method") : null;
        Money? amount = session.TryGetProperty("amount_total", out var total) && total.ValueKind == JsonValueKind.Number ? FromMinor(total.GetInt64(), Text(session, "currency")!) : null;
        return new CheckoutResult(Text(session, "id")!, Text(session, "client_reference_id") ?? Metadata(session) ?? string.Empty, state, paymentRef, Id(session, "customer"), card, amount);
    }

    public async Task<CardPayment> ChargeSavedCardAsync(SavedCardCharge request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<(string, string)>
        {
            ("amount", Minor(request.Amount)), ("currency", Currency(request.Amount)), ("customer", request.CustomerRef), ("payment_method", request.CardRef), ("off_session", "true"),
            ("confirm", "true"), ("description", request.Description), ("metadata[reference]", request.Reference), ("expand[]", "latest_charge"),
        };
        if (request.PlatformFee is { } fee)
        {
            form.Add(("application_fee_amount", Minor(fee)));
        }

        try
        {
            using var json = await SendAsync(HttpMethod.Post, "v1/payment_intents", form, "payment:" + request.Reference, request.MerchantRef, cancellationToken).ConfigureAwait(false);
            return Payment(json.RootElement, request.Reference);
        }
        catch (StripeErrorException e) when (e.Declined)
        {
            // A decline or a bank asking for authentication: the payment intent is in the error, its state says which.
            return e.PaymentIntent is { } intent
                ? Payment(intent, request.Reference) with { FailureReason = e.Message }
                : new CardPayment(string.Empty, request.Reference, CardPaymentState.Failed, request.Amount, e.Message);
        }
    }

    public async Task<CardPayment> StartTerminalPaymentAsync(TerminalPaymentRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<(string, string)>
        {
            ("amount", Minor(request.Amount)), ("currency", Currency(request.Amount)), ("payment_method_types[0]", "card_present"), ("capture_method", "automatic"),
            ("description", request.Description), ("metadata[reference]", request.Reference),
        };
        if (request.PlatformFee is { } fee)
        {
            form.Add(("application_fee_amount", Minor(fee)));
        }

        using var created = await SendAsync(HttpMethod.Post, "v1/payment_intents", form, "payment:" + request.Reference, request.MerchantRef, cancellationToken).ConfigureAwait(false);
        var payment = Payment(created.RootElement, request.Reference);
        using var _ = await SendAsync(HttpMethod.Post, "v1/terminal/readers/" + Uri.EscapeDataString(request.ReaderRef) + "/process_payment_intent", [("payment_intent", payment.PaymentRef)],
            "process:" + request.Reference, request.MerchantRef, cancellationToken).ConfigureAwait(false);
        return payment;
    }

    public async Task<CardPayment> GetPaymentAsync(string paymentRef, string? merchantRef = null, CancellationToken cancellationToken = default)
    {
        using var json = await SendAsync(HttpMethod.Get, "v1/payment_intents/" + Uri.EscapeDataString(paymentRef) + "?expand[]=latest_charge", [], null, merchantRef, cancellationToken).ConfigureAwait(false);
        return Payment(json.RootElement, null);
    }

    public async Task CancelTerminalPaymentAsync(string readerRef, string paymentRef, string? merchantRef = null, CancellationToken cancellationToken = default)
    {
        try
        {
            using var _ = await SendAsync(HttpMethod.Post, "v1/terminal/readers/" + Uri.EscapeDataString(readerRef) + "/cancel_action", [], null, merchantRef, cancellationToken).ConfigureAwait(false);
        }
        catch (CardProviderException)
        {
            // The reader had nothing on its screen, or is offline: the payment intent is canceled below either way.
        }

        try
        {
            using var _ = await SendAsync(HttpMethod.Post, "v1/payment_intents/" + Uri.EscapeDataString(paymentRef) + "/cancel", [], null, merchantRef, cancellationToken).ConfigureAwait(false);
        }
        catch (CardProviderException e) when (e.Code == "payment_intent_unexpected_state")
        {
            // Already canceled, or it went through meanwhile: the caller reads its state.
        }
    }

    public async Task<CardRefund> RefundAsync(CardRefundRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<(string, string)> { ("payment_intent", request.PaymentRef), ("amount", Minor(request.Amount)), ("metadata[reference]", request.Reference) };
        if (request.MerchantRef is not null)
        {
            form.Add(("refund_application_fee", "true"));
        }

        using var json = await SendAsync(HttpMethod.Post, "v1/refunds", form, "refund:" + request.Reference, request.MerchantRef, cancellationToken).ConfigureAwait(false);
        var refund = json.RootElement;
        var state = Text(refund, "status") switch
        {
            "succeeded" => CardPaymentState.Succeeded,
            "failed" => CardPaymentState.Failed,
            "canceled" => CardPaymentState.Canceled,
            _ => CardPaymentState.Pending,
        };
        return new CardRefund(Text(refund, "id")!, request.Reference, state, FromMinor(refund.GetProperty("amount").GetInt64(), Text(refund, "currency")!));
    }

    public async Task<TerminalReader> GetReaderAsync(string readerRef, string? merchantRef = null, CancellationToken cancellationToken = default)
    {
        using var json = await SendAsync(HttpMethod.Get, "v1/terminal/readers/" + Uri.EscapeDataString(readerRef), [], null, merchantRef, cancellationToken).ConfigureAwait(false);
        return new TerminalReader(readerRef, Text(json.RootElement, "label") ?? readerRef, Text(json.RootElement, "status") == "online");
    }

    public CardEvent ParseWebhook(string payload, string? signature)
    {
        ArgumentNullException.ThrowIfNull(payload);
        Verify(payload, signature);
        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            var type = Text(root, "type") ?? string.Empty;
            var item = root.GetProperty("data").GetProperty("object");
            var merchant = Text(root, "account");
            Money? Amount(string field) => item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && Text(item, "currency") is { } currency
                ? FromMinor(value.GetInt64(), currency) : null;
            return type switch
            {
                "checkout.session.completed" or "checkout.session.async_payment_succeeded" => new CardEvent(Text(root, "id")!, CardEventKind.CheckoutCompleted, type,
                    Text(item, "client_reference_id") ?? Metadata(item), Text(item, "id"), Id(item, "payment_intent"), merchant, Amount("amount_total")),
                "payment_intent.succeeded" => new CardEvent(Text(root, "id")!, CardEventKind.PaymentSucceeded, type, Metadata(item), null, Text(item, "id"), merchant, Amount("amount_received")),
                "payment_intent.payment_failed" => new CardEvent(Text(root, "id")!, CardEventKind.PaymentFailed, type, Metadata(item), null, Text(item, "id"), merchant, Amount("amount")),
                "charge.refunded" => new CardEvent(Text(root, "id")!, CardEventKind.Refunded, type, Metadata(item), null, Id(item, "payment_intent"), merchant, Amount("amount_refunded")),
                "account.updated" => new CardEvent(Text(root, "id")!, CardEventKind.MerchantUpdated, type, Metadata(item), null, null, Text(item, "id"), null),
                _ => new CardEvent(Text(root, "id") ?? string.Empty, CardEventKind.Other, type, null, null, null, merchant, null),
            };
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new CardWebhookException("The webhook cannot be read: " + e.Message);
        }
    }

    /// <summary>
    /// <c>Stripe-Signature: t=1700000000,v1=hex,v1=hex</c>: one <c>v1</c> must be the HMAC-SHA256 of <c>{t}.{payload}</c>
    /// with one of the endpoint secrets, and <c>t</c> within the tolerance of now.
    /// </summary>
    private void Verify(string payload, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature) || _options.WebhookSecrets.Count == 0)
        {
            throw new CardWebhookException("The webhook is not signed, or no webhook secret is configured.");
        }

        var parts = signature.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToList();
        var stamp = parts.FirstOrDefault(p => p[0] == "t")?[1];
        if (!long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || (time.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(seconds)).Duration() > _options.WebhookTolerance)
        {
            throw new CardWebhookException("The webhook's timestamp is missing or too old.");
        }

        var signed = Encoding.UTF8.GetBytes(stamp + "." + payload);
        var expected = parts.Where(p => p[0] == "v1").Select(p => p[1]).ToList();
        foreach (var secret in _options.WebhookSecrets)
        {
            var hash = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed));
            if (expected.Any(e => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(e), Encoding.ASCII.GetBytes(hash))))
            {
                return;
            }
        }

        throw new CardWebhookException("The webhook signature does not match.");
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, IReadOnlyList<(string Key, string Value)> form, string? idempotencyKey, string? merchantRef,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_options.SecretKey))
        {
            throw new CardProviderException("Stripe is not configured: set Settle:Stripe:SecretKey.", "not_configured");
        }

        using var message = new HttpRequestMessage(method, new Uri(_options.ApiBase, path));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.SecretKey);
        if (_options.ApiVersion is { } version)
        {
            message.Headers.Add("Stripe-Version", version);
        }

        if (merchantRef is not null)
        {
            message.Headers.Add("Stripe-Account", merchantRef);
        }

        if (method == HttpMethod.Post)
        {
            if (idempotencyKey is not null)
            {
                message.Headers.Add("Idempotency-Key", idempotencyKey);
            }

            message.Content = new FormUrlEncodedContent(form.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
        }

        using var response = await http.SendAsync(message, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new CardProviderException($"Stripe answered {(int)response.StatusCode} without JSON.");
        }

        if (response.IsSuccessStatusCode)
        {
            return json;
        }

        using (json)
        {
            var error = json.RootElement.TryGetProperty("error", out var e) ? e : default;
            var type = error.ValueKind == JsonValueKind.Object ? Text(error, "type") : null;
            var code = error.ValueKind == JsonValueKind.Object ? Text(error, "code") : null;
            var text = (error.ValueKind == JsonValueKind.Object ? Text(error, "message") : null) ?? $"Stripe answered {(int)response.StatusCode}.";
            var intent = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("payment_intent", out var pi) && pi.ValueKind == JsonValueKind.Object ? pi.Clone() : (JsonElement?)null;
            throw new StripeErrorException(text, code, type == "card_error", intent);
        }
    }

    private static CardPayment Payment(JsonElement intent, string? reference)
    {
        var status = Text(intent, "status");
        var failure = intent.TryGetProperty("last_payment_error", out var error) && error.ValueKind == JsonValueKind.Object ? Text(error, "message") : null;
        var state = status switch
        {
            "succeeded" => CardPaymentState.Succeeded,
            "canceled" => CardPaymentState.Canceled,
            "requires_action" => CardPaymentState.RequiresAction,
            "requires_payment_method" when failure is not null => CardPaymentState.Failed,
            _ => CardPaymentState.Pending,
        };
        string? label = null;
        if (intent.TryGetProperty("latest_charge", out var charge) && charge.ValueKind == JsonValueKind.Object
            && charge.TryGetProperty("payment_method_details", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            var card = details.TryGetProperty("card_present", out var present) ? present : details.TryGetProperty("card", out var online) ? online : default;
            if (card.ValueKind == JsonValueKind.Object)
            {
                label = (Text(card, "brand") ?? "card").ToUpperInvariant() + " •••• " + Text(card, "last4");
            }
        }

        return new CardPayment(Text(intent, "id")!, reference ?? Metadata(intent) ?? string.Empty, state, FromMinor(intent.GetProperty("amount").GetInt64(), Text(intent, "currency")!), failure, label);
    }

    private static MerchantAccount Merchant(JsonElement account) =>
        new(Text(account, "id")!, Flag(account, "charges_enabled"), Flag(account, "payouts_enabled"), Flag(account, "details_submitted"));

    private static bool Flag(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A field that is an id, or an expanded object with one.</summary>
    private static string? Id(JsonElement item, string name) =>
        !item.TryGetProperty(name, out var value) ? null : value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Object ? Text(value, "id") : null;

    private static string? Metadata(JsonElement item) =>
        item.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object ? Text(metadata, "reference") : null;

    private static string Minor(Money amount) => amount.ToMinor().ToString(CultureInfo.InvariantCulture);

    private static string Currency(Money amount) => amount.CurrencyCode.ToLowerInvariant();

    private static Money FromMinor(long minor, string currency) => Money.FromMinor(minor, currency.ToUpperInvariant());

    /// <summary>A Stripe error, with the payment intent it concerns when it was a card decline.</summary>
    private sealed class StripeErrorException(string message, string? code, bool declined, JsonElement? paymentIntent) : CardProviderException(message, code, declined)
    {
        public JsonElement? PaymentIntent { get; } = paymentIntent;
    }
}
