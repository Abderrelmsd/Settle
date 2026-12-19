using Coin;

namespace Settle.Testing;

/// <summary>
/// The behaviour Settle relies on from an <see cref="ISettlementProvider"/>. Call <see cref="VerifyAsync"/> from one test in your own
/// test project (any test framework), against the provider's sandbox; it throws <see cref="ContractViolationException"/> listing every
/// failed check.
/// </summary>
/// <remarks>
/// Every check creates its own party and unique references, so a sandbox shared between runs is fine. The contract fixes how the
/// provider's balance moves, because Settle's reconciliation compares it with the ledger: a payment adds to the balance, a refund and
/// a payout subtract from it, and each currency has its own balance. If your provider reports balances differently, translate that in
/// the adapter. An adapter that cannot make a sandbox move balances this way cannot be reconciled by Settle.
/// </remarks>
public static class SettlementProviderContract
{
    public static Task VerifyAsync(Func<ISettlementProvider> create, string currency = "EUR", string otherCurrency = "USD", CancellationToken ct = default) =>
        Check.RunAllAsync("ISettlementProvider", Checks(create, currency, otherCurrency, ct));

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private static async Task<ProviderAccount> NewAccount(ISettlementProvider p, string currency, CancellationToken ct) =>
        await p.CreateAccountAsync(new CreateAccountRequest(Unique("party"), "Contract test party", currency), ct);

    private static IEnumerable<(string, Func<Task>)> Checks(Func<ISettlementProvider> create, string eur, string usd, CancellationToken ct)
    {
        yield return ("The provider has a name", () =>
        {
            Check.That(!string.IsNullOrWhiteSpace(create().Name), "Name must not be empty.");
            return Task.CompletedTask;
        });

        yield return ("CreateAccount returns a reference for the party and is repeatable", async () =>
        {
            var p = create(); var party = Unique("party");
            var first = await p.CreateAccountAsync(new CreateAccountRequest(party, "Contract test party", eur), ct);
            Check.That(!string.IsNullOrWhiteSpace(first.AccountRef) && first.PartyId == party, "The account must carry a reference and the party id that was asked for.");
            var again = await p.CreateAccountAsync(new CreateAccountRequest(party, "Contract test party", eur), ct);
            Check.That(again.AccountRef == first.AccountRef, "Creating an account for the same party twice must return the same account, not a second one.");
            var other = await NewAccount(p, eur, ct);
            Check.That(other.AccountRef != first.AccountRef, "Different parties must get different accounts.");
        });

        yield return ("A new account has a zero balance in the asked currency", async () =>
        {
            var p = create(); var acct = await NewAccount(p, eur, ct);
            var balance = await p.GetLedgerBalanceAsync(acct.AccountRef, eur, ct);
            Check.That(balance.Amount == 0m && balance.CurrencyCode == eur, $"A new account must report a zero {eur} balance.");
        });

        yield return ("A payment adds to the balance and is idempotent on its reference", async () =>
        {
            var p = create(); var acct = await NewAccount(p, eur, ct); var reference = Unique("pay");
            var request = new RecordTransactionRequest(reference, ProviderTransactionType.Payment, acct.AccountRef, new Money(100m, eur), "Contract test payment");
            var first = await p.RecordTransactionAsync(request, ct);
            Check.That(first.Reference == reference && first.Amount == request.Amount && !string.IsNullOrWhiteSpace(first.ProviderRef), "The transaction must echo the reference and amount and carry a provider reference.");
            Check.That((await p.GetLedgerBalanceAsync(acct.AccountRef, eur, ct)).Amount == 100m, "A 100 payment must raise the balance to 100.");
            var again = await p.RecordTransactionAsync(request, ct);
            Check.That(again.ProviderRef == first.ProviderRef, "Recording the same reference twice must return the same transaction.");
            Check.That((await p.GetLedgerBalanceAsync(acct.AccountRef, eur, ct)).Amount == 100m, "Recording the same reference twice must not count it twice.");
        });

        yield return ("A refund subtracts from the balance", async () =>
        {
            var p = create(); var acct = await NewAccount(p, eur, ct);
            await p.RecordTransactionAsync(new RecordTransactionRequest(Unique("pay"), ProviderTransactionType.Payment, acct.AccountRef, new Money(100m, eur), "Payment"), ct);
            await p.RecordTransactionAsync(new RecordTransactionRequest(Unique("ref"), ProviderTransactionType.Refund, acct.AccountRef, new Money(30m, eur), "Refund"), ct);
            Check.That((await p.GetLedgerBalanceAsync(acct.AccountRef, eur, ct)).Amount == 70m, "A 30 refund after a 100 payment must leave 70.");
        });

        yield return ("Each currency has its own balance", async () =>
        {
            var p = create(); var acct = await NewAccount(p, eur, ct);
            await p.RecordTransactionAsync(new RecordTransactionRequest(Unique("pay"), ProviderTransactionType.Payment, acct.AccountRef, new Money(50m, eur), "Payment"), ct);
            var other = await p.GetLedgerBalanceAsync(acct.AccountRef, usd, ct);
            Check.That(other.Amount == 0m && other.CurrencyCode == usd, $"A {eur} payment must not change the {usd} balance.");
        });

        yield return ("A payout subtracts from the balance and is idempotent on its reference", async () =>
        {
            var p = create(); var acct = await NewAccount(p, eur, ct);
            await p.RecordTransactionAsync(new RecordTransactionRequest(Unique("pay"), ProviderTransactionType.Payment, acct.AccountRef, new Money(100m, eur), "Payment"), ct);
            var destination = new PayoutDestination(Guid.NewGuid(), Unique("party"), "iban", "Main account", Unique("keep-ref"));
            var request = new InitiatePayoutRequest(Unique("po"), acct.AccountRef, new Money(40m, eur), destination, _ => Task.FromResult("contract-test-destination"));
            var first = await p.InitiatePayoutAsync(request, ct);
            Check.That(!string.IsNullOrWhiteSpace(first.ProviderRef), "A payout must carry a provider reference.");
            Check.That(first.State != ProviderPayoutState.Failed, "A payout to a valid destination must not start Failed.");
            Check.That((await p.GetLedgerBalanceAsync(acct.AccountRef, eur, ct)).Amount == 60m, "A 40 payout from 100 must leave 60.");
            var again = await p.InitiatePayoutAsync(request, ct);
            Check.That(again.ProviderRef == first.ProviderRef, "Initiating the same payout reference twice must return the same payout.");
            Check.That((await p.GetLedgerBalanceAsync(acct.AccountRef, eur, ct)).Amount == 60m, "Initiating the same payout reference twice must not pay out twice.");
        });
    }
}
