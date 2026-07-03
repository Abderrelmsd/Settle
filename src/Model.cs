using Coin;

namespace Settle;

public enum AccountType { Asset, Liability, Revenue, Expense, Equity }
public enum EntryDirection { Debit, Credit }

public sealed record LedgerAccount(Guid Id, string Code, string Name, AccountType Type, string Currency, DateTimeOffset CreatedAt)
{
    /// <summary>Assets and expenses grow with debits; everything else grows with credits.</summary>
    public bool DebitNormal => Type is AccountType.Asset or AccountType.Expense;
}

public sealed record EntryRequest(string AccountCode, EntryDirection Direction, Money Amount);

/// <summary>A balanced set of entries. Every currency must balance on its own (debits = credits); there is no implicit FX.</summary>
public sealed class PostRequest
{
    /// <summary>Unique per tenant: posting the same reference again with the same entries returns the original (idempotent); different entries are a conflict.</summary>
    public required string Reference { get; init; }
    public required string Description { get; init; }
    public required IReadOnlyList<EntryRequest> Entries { get; init; }
    public string Kind { get; init; } = "manual";
    public DateTimeOffset? PostedAt { get; init; }
}

public sealed record LedgerEntry(Guid Id, Guid TransactionId, Guid AccountId, string AccountCode, EntryDirection Direction, Money Amount, DateTimeOffset PostedAt);

public sealed record LedgerTransaction(Guid Id, string Reference, string Description, string Kind, DateTimeOffset PostedAt, Guid? ReversesId, IReadOnlyList<LedgerEntry> Entries);

/// <param name="Balance">The account's natural balance: positive means "normal" (debit-normal accounts: debits − credits; credit-normal: credits − debits).</param>
public sealed record AccountBalance(LedgerAccount Account, Money Debits, Money Credits, Money Balance);

public sealed record TrialBalance(IReadOnlyDictionary<string, Money> DebitsByCurrency, IReadOnlyDictionary<string, Money> CreditsByCurrency)
{
    public bool IsBalanced => DebitsByCurrency.All(kv => CreditsByCurrency.TryGetValue(kv.Key, out var c) && c == kv.Value) && CreditsByCurrency.Keys.All(DebitsByCurrency.ContainsKey);
}

public class SettleException(string message) : Exception(message);
public sealed class UnbalancedTransactionException(string message) : SettleException(message);
public sealed class AccountNotFoundException(string code) : SettleException($"Ledger account '{code}' does not exist.");
public sealed class ReferenceConflictException(string reference) : SettleException($"Reference '{reference}' was already used for a different transaction.");
public sealed class InsufficientFundsException(string party, Money available, Money requested) : SettleException($"{party} has {available} available; {requested} was requested.");
public sealed class SplitException(string message) : SettleException(message);
public sealed class ProviderException(string message, Exception? inner = null) : SettleException(message);
public sealed class NotFoundException(string what) : SettleException($"{what} was not found.");
public sealed class InvalidStateException(string message) : SettleException(message);
