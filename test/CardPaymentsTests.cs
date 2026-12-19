using System.Net;
using System.Security.Cryptography;
using System.Text;
using Coin;
using Microsoft.Extensions.Options;
using Settle.Cards;
using Settle.Cards.Stripe;

namespace Settle.Tests;

/// <summary>Records Stripe requests and answers them from a queue.</summary>
internal sealed class FakeStripe : HttpMessageHandler
{
    public List<(HttpMethod Method, string Path, Dictionary<string, string> Form, Dictionary<string, string> Headers)> Requests { get; } = [];
    public Queue<(HttpStatusCode Status, string Body)> Answers { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var form = request.Content is null ? [] : (await request.Content.ReadAsStringAsync(cancellationToken)).Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).ToDictionary(p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p[1]));
        Requests.Add((request.Method, request.RequestUri!.PathAndQuery, form, request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value))));
        var (status, body) = Answers.Dequeue();
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}

public sealed class CardPaymentsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static (StripeCardPayments Cards, FakeStripe Stripe) Stripe()
    {
        var fake = new FakeStripe();
        var options = new StripeOptions { SecretKey = "sk_test_123" };
        options.WebhookSecrets.Add("whsec_platform");
        options.WebhookSecrets.Add("whsec_connect");
        return (new StripeCardPayments(new HttpClient(fake), Options.Create(options), new FakeTime(Now)), fake);
    }

    [Fact]
    public async Task A_terminal_payment_is_created_on_the_merchants_account_with_the_fee_and_sent_to_the_reader()
    {
        var (cards, stripe) = Stripe();
        stripe.Answers.Enqueue((HttpStatusCode.OK, """{"id":"pi_1","status":"requires_payment_method","amount":4960,"currency":"eur","metadata":{"reference":"T1-000002"}}"""));
        stripe.Answers.Enqueue((HttpStatusCode.OK, """{"id":"tmr_1","action":{"status":"in_progress"}}"""));

        var payment = await cards.StartTerminalPaymentAsync(new TerminalPaymentRequest("T1-000002", "tmr_1", new Money(49.60m, "EUR"), "Tartu store T1-000002", "acct_9", new Money(0.20m, "EUR")));

        Assert.Equal(new CardPayment("pi_1", "T1-000002", CardPaymentState.Pending, new Money(49.60m, "EUR")), payment);
        var (method, path, form, headers) = stripe.Requests[0];
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal("/v1/payment_intents", path);
        Assert.Equal("4960", form["amount"]);
        Assert.Equal("eur", form["currency"]);
        Assert.Equal("card_present", form["payment_method_types[0]"]);
        Assert.Equal("20", form["application_fee_amount"]);
        Assert.Equal("T1-000002", form["metadata[reference]"]);
        Assert.Equal("acct_9", headers["Stripe-Account"]);
        Assert.Equal("payment:T1-000002", headers["Idempotency-Key"]);
        Assert.Equal("Bearer sk_test_123", headers["Authorization"]);
        Assert.Equal("/v1/terminal/readers/tmr_1/process_payment_intent", stripe.Requests[1].Path);
        Assert.Equal("pi_1", stripe.Requests[1].Form["payment_intent"]);
    }

    [Fact]
    public async Task A_declined_saved_card_comes_back_as_failed_not_as_an_error()
    {
        var (cards, stripe) = Stripe();
        stripe.Answers.Enqueue((HttpStatusCode.PaymentRequired, """
            {"error":{"type":"card_error","code":"card_declined","message":"Your card was declined.","payment_intent":{"id":"pi_2","status":"requires_payment_method","amount":2900,"currency":"eur",
             "last_payment_error":{"message":"Your card was declined."},"metadata":{"reference":"bill-2026-12"}}}}
            """));
        var payment = await cards.ChargeSavedCardAsync(new SavedCardCharge("bill-2026-12", "cus_1", "pm_1", new Money(29m, "EUR"), "Example December 2026"));
        Assert.Equal(CardPaymentState.Failed, payment.State);
        Assert.Equal("pi_2", payment.PaymentRef);
        Assert.Equal("Your card was declined.", payment.FailureReason);
        Assert.Equal("true", stripe.Requests[0].Form["off_session"]);

        stripe.Answers.Enqueue((HttpStatusCode.Unauthorized, """{"error":{"type":"invalid_request_error","message":"Invalid API Key provided."}}"""));
        Assert.False((await Assert.ThrowsAnyAsync<CardProviderException>(() => cards.GetPaymentAsync("pi_2"))).Declined);
    }

    [Fact]
    public async Task A_checkout_saves_the_card_for_later_and_reads_back_the_card()
    {
        var (cards, stripe) = Stripe();
        stripe.Answers.Enqueue((HttpStatusCode.OK, """{"id":"cs_1","url":"https://checkout.stripe.com/c/pay/cs_1"}"""));
        var checkout = await cards.CreateCheckoutAsync(new CheckoutRequest("card:org-1", null, "Card for Example", new Uri("https://app.test/ok"), new Uri("https://app.test/no"), "cus_1", SaveCard: true));
        Assert.Equal(new Uri("https://checkout.stripe.com/c/pay/cs_1"), checkout.Url);
        Assert.Equal("setup", stripe.Requests[0].Form["mode"]);
        Assert.Equal("cus_1", stripe.Requests[0].Form["customer"]);

        stripe.Answers.Enqueue((HttpStatusCode.OK, """
            {"id":"cs_1","status":"complete","payment_status":"no_payment_required","client_reference_id":"card:org-1","customer":"cus_1","setup_intent":{"id":"seti_1","payment_method":"pm_7"}}
            """));
        Assert.Equal(new CheckoutResult("cs_1", "card:org-1", CardPaymentState.Succeeded, null, "cus_1", "pm_7", null), await cards.GetCheckoutAsync("cs_1"));
        await Assert.ThrowsAsync<ArgumentException>(() => cards.CreateCheckoutAsync(new CheckoutRequest("x", null, "x", new Uri("https://a.test"), new Uri("https://a.test"))));
    }

    [Fact]
    public void Webhooks_are_accepted_only_with_a_fresh_signature_from_one_of_the_endpoint_secrets()
    {
        var (cards, _) = Stripe();
        var payload = """{"id":"evt_1","type":"payment_intent.succeeded","account":"acct_9","data":{"object":{"id":"pi_1","amount_received":4960,"currency":"eur","metadata":{"reference":"T1-000002"}}}}""";
        string Sign(string secret, DateTimeOffset at)
        {
            var t = at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            return "t=" + t + ",v1=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(t + "." + payload)));
        }

        Assert.Equal(new CardEvent("evt_1", CardEventKind.PaymentSucceeded, "payment_intent.succeeded", "T1-000002", null, "pi_1", "acct_9",
            new Money(49.60m, "EUR")), cards.ParseWebhook(payload, Sign("whsec_connect", Now)));
        Assert.Throws<CardWebhookException>(() => cards.ParseWebhook(payload, Sign("whsec_other", Now)));
        Assert.Throws<CardWebhookException>(() => cards.ParseWebhook(payload, Sign("whsec_platform", Now.AddMinutes(-10))));
        Assert.Throws<CardWebhookException>(() => cards.ParseWebhook(payload.Replace("4960", "1", StringComparison.Ordinal), Sign("whsec_platform", Now)));
        Assert.Throws<CardWebhookException>(() => cards.ParseWebhook(payload, null));
    }

    [Fact]
    public async Task The_in_memory_double_takes_terminal_payments_saved_cards_and_refunds_once_per_reference()
    {
        var cards = new InMemoryCardPayments();
        await Assert.ThrowsAnyAsync<CardProviderException>(() => cards.StartTerminalPaymentAsync(new TerminalPaymentRequest("S1", "tmr_1", new Money(10m, "EUR"), "x")));
        cards.OnlineReaders.Add("tmr_1");
        var started = await cards.StartTerminalPaymentAsync(new TerminalPaymentRequest("S1", "tmr_1", new Money(10m, "EUR"), "x"));
        Assert.Equal(CardPaymentState.Pending, started.State);
        Assert.Equal(started.PaymentRef, (await cards.StartTerminalPaymentAsync(new TerminalPaymentRequest("S1", "tmr_1", new Money(10m, "EUR"), "x"))).PaymentRef);
        Assert.Equal(CardPaymentState.Succeeded, cards.PresentCard(started.PaymentRef).State);

        Assert.Equal(CardPaymentState.Succeeded, (await cards.RefundAsync(new CardRefundRequest("R1", started.PaymentRef, new Money(4m, "EUR")))).State);
        Assert.Equal(started.PaymentRef + ":R1", (await cards.RefundAsync(new CardRefundRequest("R1", started.PaymentRef, new Money(4m, "EUR")))).RefundRef);
        await Assert.ThrowsAnyAsync<CardProviderException>(() => cards.RefundAsync(new CardRefundRequest("R2", started.PaymentRef, new Money(7m, "EUR"))));

        cards.DecliningCustomers.Add("cus_bad");
        Assert.Equal(CardPaymentState.Failed, (await cards.ChargeSavedCardAsync(new SavedCardCharge("B1", "cus_bad", "pm_1", new Money(29m, "EUR"), "x"))).State);
        Assert.Equal(CardPaymentState.Succeeded, (await cards.ChargeSavedCardAsync(new SavedCardCharge("B2", "cus_ok", "pm_1", new Money(29m, "EUR"), "x"))).State);
    }
}
