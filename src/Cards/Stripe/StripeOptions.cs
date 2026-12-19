namespace Settle.Cards.Stripe;

/// <summary>The platform's Stripe account: its secret key, the signing secrets of its webhook endpoints, and the API version to pin.</summary>
public sealed class StripeOptions
{
    public const string SectionName = "Settle:Stripe";

    /// <summary>The platform account's secret key (<c>sk_live_…</c> or <c>sk_test_…</c>); from a secret store, never from source.</summary>
    public string SecretKey { get; set; } = string.Empty;

    /// <summary>Signing secrets (<c>whsec_…</c>) of the webhook endpoints: the platform's own and the one for connected accounts.</summary>
    public IList<string> WebhookSecrets { get; } = [];

    public Uri ApiBase { get; set; } = new("https://api.stripe.com/");

    /// <summary>The <c>Stripe-Version</c> to send; none uses the account's default.</summary>
    public string? ApiVersion { get; set; }

    /// <summary>How old a webhook's timestamp may be (replay protection).</summary>
    public TimeSpan WebhookTolerance { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The merchant account type created for businesses (<c>standard</c>: the business owns its Stripe account).</summary>
    public string MerchantAccountType { get; set; } = "standard";
}
