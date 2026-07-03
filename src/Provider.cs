using Coin;

namespace Settle;

public sealed record CreateAccountRequest(string PartyId, string Name, string Currency, IReadOnlyDictionary<string, string>? Metadata = null);
/// <summary>The provider's handle for a party's account (e.g. a connected-account id).</summary>
public sealed record ProviderAccount(string AccountRef, string PartyId);

public enum ProviderTransactionType { Payment, Transfer, Fee, Refund }
public sealed record RecordTransactionRequest(string Reference, ProviderTransactionType Type, string AccountRef, Money Amount, string Description);
public sealed record ProviderTransaction(string ProviderRef, string Reference, Money Amount);

public sealed record PayoutDestination(Guid Id, string PartyId, string Kind, string Label, string KeepRef);
public sealed record InitiatePayoutRequest(string Reference, string AccountRef, Money Amount, PayoutDestination Destination, Func<CancellationToken, Task<string>> RevealDestination);

public enum ProviderPayoutState { Pending, Paid, Failed }
public sealed record ProviderPayout(string ProviderRef, ProviderPayoutState State, string? FailureReason = null);

/// <summary>
/// The provider-agnostic settlement surface. Settle ships <b>no concrete payment-provider adapter</b> in v0.1 — only this interface and an in-memory double.
/// Implementations must be idempotent on <c>Reference</c>. Payout destination details are secrets held in Keep: call <c>RevealDestination</c> only at the moment of use.
/// </summary>
public interface ISettlementProvider
{
    string Name { get; }
    Task<ProviderAccount> CreateAccountAsync(CreateAccountRequest request, CancellationToken cancellationToken = default);
    Task<ProviderTransaction> RecordTransactionAsync(RecordTransactionRequest request, CancellationToken cancellationToken = default);
    Task<ProviderPayout> InitiatePayoutAsync(InitiatePayoutRequest request, CancellationToken cancellationToken = default);
    /// <summary>The provider's own view of what it holds/owes for the account (used for reconciliation).</summary>
    Task<Money> GetLedgerBalanceAsync(string accountRef, string currency, CancellationToken cancellationToken = default);
}

/// <summary>Development/testing double: keeps balances in memory, supports failure injection.</summary>
public sealed class InMemorySettlementProvider : ISettlementProvider
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ProviderAccount> _accounts = new();
    private readonly Dictionary<string, decimal> _balances = new();
    private readonly Dictionary<string, ProviderTransaction> _transactions = new();
    private readonly Dictionary<string, ProviderPayout> _payouts = new();
    private int _seq;

    public string Name => "in-memory";
    public Func<string, Exception?>? FailOn { get; set; }
    /// <summary>State new payouts start in (default Pending: they complete when the test calls <see cref="CompletePayout"/>).</summary>
    public ProviderPayoutState NewPayoutState { get; set; } = ProviderPayoutState.Pending;
    public List<string> RevealedDestinations { get; } = [];
    public IReadOnlyDictionary<string, ProviderPayout> Payouts { get { lock (_gate) return new Dictionary<string, ProviderPayout>(_payouts); } }

    public Task<ProviderAccount> CreateAccountAsync(CreateAccountRequest r, CancellationToken ct = default)
    {
        if (FailOn?.Invoke("CreateAccount") is { } ex) throw ex;
        lock (_gate)
        {
            var existing = _accounts.Values.FirstOrDefault(a => a.PartyId == r.PartyId);
            return Task.FromResult(existing ?? (_accounts[$"acct_{++_seq}"] = new ProviderAccount($"acct_{_seq}", r.PartyId)));
        }
    }

    public Task<ProviderTransaction> RecordTransactionAsync(RecordTransactionRequest r, CancellationToken ct = default)
    {
        if (FailOn?.Invoke("RecordTransaction") is { } ex) throw ex;
        lock (_gate)
        {
            if (_transactions.TryGetValue(r.Reference, out var existing)) return Task.FromResult(existing); // idempotent
            var sign = r.Type is ProviderTransactionType.Refund ? -1 : 1;
            _balances[Key(r.AccountRef, r.Amount.CurrencyCode)] = _balances.GetValueOrDefault(Key(r.AccountRef, r.Amount.CurrencyCode)) + sign * r.Amount.Amount;
            return Task.FromResult(_transactions[r.Reference] = new ProviderTransaction($"txn_{++_seq}", r.Reference, r.Amount));
        }
    }

    public async Task<ProviderPayout> InitiatePayoutAsync(InitiatePayoutRequest r, CancellationToken ct = default)
    {
        if (FailOn?.Invoke("InitiatePayout") is { } ex) throw ex;
        var details = await r.RevealDestination(ct); // a real adapter would send these to the provider; the double just records that it was allowed to read them
        lock (_gate)
        {
            RevealedDestinations.Add(details);
            if (_payouts.TryGetValue(r.Reference, out var existing)) return existing;
            var key = Key(r.AccountRef, r.Amount.CurrencyCode);
            _balances[key] = _balances.GetValueOrDefault(key) - r.Amount.Amount;
            return _payouts[r.Reference] = new ProviderPayout($"po_{++_seq}", NewPayoutState);
        }
    }

    public Task<Money> GetLedgerBalanceAsync(string accountRef, string currency, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(new Money(_balances.GetValueOrDefault(Key(accountRef, currency)), currency));
    }

    public void CompletePayout(string reference, ProviderPayoutState state, string? reason = null)
    {
        lock (_gate) _payouts[reference] = _payouts[reference] with { State = state, FailureReason = reason };
    }

    /// <summary>Test hook: change the provider's balance behind Settle's back (to exercise reconciliation).</summary>
    public void Adjust(string accountRef, Money delta)
    {
        lock (_gate) _balances[Key(accountRef, delta.CurrencyCode)] = _balances.GetValueOrDefault(Key(accountRef, delta.CurrencyCode)) + delta.Amount;
    }

    private static string Key(string accountRef, string currency) => $"{accountRef}|{currency}";
}
