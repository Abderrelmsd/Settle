using Coin;
using Settle.Data;

namespace Settle;

public static class AccountCodes
{
    public static string Clearing(string currency) => $"platform:clearing:{currency}";
    public static string Fees(string currency) => $"platform:fees:{currency}";
    public static string PayoutsPending(string currency) => $"payouts:pending:{currency}";
    public static string Payable(string partyId, string currency) => $"party:{partyId}:payable:{currency}";
}

/// <summary>Double-entry ledger, stored through Bedrock regardless of which provider is wired in. Acts on the ambient tenant.</summary>
public interface ILedger
{
    /// <summary>Returns the account with that code, creating it if needed (an existing account must agree on type and currency).</summary>
    Task<LedgerAccount> GetOrCreateAccountAsync(string code, string name, AccountType type, string currency, CancellationToken ct = default);
    Task<LedgerAccount?> GetAccountAsync(string code, CancellationToken ct = default);

    /// <summary>Posts an immutable, balanced transaction. Idempotent by <see cref="PostRequest.Reference"/>.</summary>
    Task<LedgerTransaction> PostAsync(PostRequest request, CancellationToken ct = default);

    /// <summary>Corrections are new transactions: posts the mirror image of the original (once — repeating returns the same reversal).</summary>
    Task<LedgerTransaction> ReverseAsync(string reference, string reason, CancellationToken ct = default);

    Task<LedgerTransaction?> GetTransactionAsync(string reference, CancellationToken ct = default);
    Task<AccountBalance> GetBalanceAsync(string accountCode, DateTimeOffset? asOf = null, CancellationToken ct = default);
    Task<IReadOnlyList<LedgerEntry>> ListEntriesAsync(string accountCode, DateTimeOffset? from = null, DateTimeOffset? to = null, int skip = 0, int take = 100, CancellationToken ct = default);
    Task<TrialBalance> GetTrialBalanceAsync(CancellationToken ct = default);
}

public sealed record Party(string PartyId, string Name, string Currency, string ProviderAccountRef, DateTimeOffset CreatedAt);

public interface IParties
{
    /// <summary>Creates the party's provider account and ledger payable account. Idempotent.</summary>
    Task<Party> RegisterAsync(string partyId, string name, string currency, CancellationToken ct = default);
    Task<Party?> GetAsync(string partyId, CancellationToken ct = default);
    Task<IReadOnlyList<Party>> ListAsync(CancellationToken ct = default);
}

public interface IPayoutDestinations
{
    /// <summary>Stores the sensitive <paramref name="details"/> (bank account, wallet, token…) in Keep and keeps only a reference. Details are never persisted by Settle.</summary>
    Task<PayoutDestination> RegisterAsync(string partyId, string kind, string label, string details, CancellationToken ct = default);
    Task<IReadOnlyList<PayoutDestination>> ListAsync(string partyId, CancellationToken ct = default);
    /// <summary>Removes the destination and revokes its secret. Refused while a payout to it is still in progress.</summary>
    Task DeleteAsync(Guid destinationId, CancellationToken ct = default);
}

public enum SplitKind
{
    /// <summary>Share of the payment, in percent (0–100, up to two decimals).</summary>
    Percent,
    /// <summary>A fixed amount in the payment's currency.</summary>
    Fixed,
    /// <summary>Whatever is left after the other legs (at most one per settlement).</summary>
    Remainder,
}

/// <param name="PartyId">A registered party, or <see cref="SettlementRequest.PlatformParty"/> for the platform's own fee (booked as revenue).</param>
public sealed record SplitLeg(string PartyId, SplitKind Kind, decimal Value = 0m);

public sealed class SettlementRequest
{
    public const string PlatformParty = "platform";
    /// <summary>Unique per tenant. Repeating a settled reference returns the original result.</summary>
    public required string Reference { get; init; }
    public required Money Payment { get; init; }
    public required IReadOnlyList<SplitLeg> Legs { get; init; }
    public string Description { get; init; } = "Payment settlement";
}

public sealed record SettlementLegResult(string PartyId, Money Amount);
public sealed record SettlementResult(string Reference, LedgerTransaction Transaction, IReadOnlyList<SettlementLegResult> Legs);

public interface ISettlementService
{
    /// <summary>
    /// Splits a received payment among parties and the platform, exactly (largest-remainder allocation — no cent lost), posts it to the ledger and
    /// records each party's share with the provider. If the provider fails, the ledger posting is reversed and <see cref="ProviderException"/> is thrown
    /// (retry with a new reference).
    /// </summary>
    Task<SettlementResult> SettleAsync(SettlementRequest request, CancellationToken ct = default);

    /// <summary>Reverses a settlement in full (ledger + provider). Refused if a party has already been paid out of the funds.</summary>
    Task RefundAsync(string settlementReference, string reason, CancellationToken ct = default);
}

public sealed class PayoutRequest
{
    public required string Reference { get; init; }
    public required string PartyId { get; init; }
    public required Money Amount { get; init; }
    public required Guid DestinationId { get; init; }
}

public sealed record Payout(Guid Id, string Reference, string PartyId, Money Amount, Guid DestinationId, PayoutStatus Status, string? ProviderRef, string? Error, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public interface IPayouts
{
    /// <summary>
    /// Reserves the amount from the party's payable balance (atomically — no overdraw under concurrency) and asks the provider to pay it out.
    /// Provider errors are compensated (reservation reversed) and thrown as <see cref="ProviderException"/>. Idempotent by reference.
    /// </summary>
    Task<Payout> RequestAsync(PayoutRequest request, CancellationToken ct = default);

    /// <summary>Provider confirmed the money left: settles the reservation against the platform's clearing balance. Idempotent.</summary>
    Task<Payout> MarkPaidAsync(string reference, CancellationToken ct = default);

    /// <summary>Provider reported failure: returns the money to the party's payable balance. Idempotent.</summary>
    Task<Payout> MarkFailedAsync(string reference, string reason, CancellationToken ct = default);

    /// <summary>Re-drives payouts left in <c>Requested</c> by a crash between reservation and provider call (the provider call is idempotent on reference).</summary>
    Task<int> ResumeRequestedAsync(CancellationToken ct = default);

    Task<Payout?> GetAsync(string reference, CancellationToken ct = default);
    Task<IReadOnlyList<Payout>> ListAsync(string partyId, int skip = 0, int take = 50, CancellationToken ct = default);
}

public sealed record ReconciliationResult(string PartyId, Money Ledger, Money Provider, Money Difference)
{
    public bool Matched => Difference.IsZero;
}

public interface IReconciliation
{
    /// <summary>Compares the ledger's payable balance for the party with the provider's own balance for their account.</summary>
    Task<ReconciliationResult> ReconcilePartyAsync(string partyId, CancellationToken ct = default);
}
