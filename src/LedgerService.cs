using Microsoft.EntityFrameworkCore;
using Bedrock;
using Coin;
using Settle.Data;

namespace Settle;

internal sealed class LedgerService(ISettleDbFactory dbf, ITenantContext tenant, TimeProvider time, Microsoft.Extensions.Options.IOptions<SettleOptions> options) : ILedger
{
    public async Task<LedgerAccount> GetOrCreateAccountAsync(string code, string name, AccountType type, string currency, CancellationToken ct = default)
    {
        var tenantId = tenant.RequireTenantId();
        var cur = CurrencyInfo.Get(currency).Code;
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("Account code is required.");
        for (var attempt = 0; ; attempt++)
        {
            await using var db = dbf.CreateTenant();
            var row = await db.Accounts.SingleOrDefaultAsync(a => a.Code == code, ct);
            if (row is not null)
            {
                if (row.Type != type || row.Currency != cur) throw new SettleException($"Account '{code}' exists as {row.Type}/{row.Currency}, not {type}/{cur}.");
                return Map(row);
            }
            db.Accounts.Add(row = new AccountRow { Id = Guid.NewGuid(), TenantId = tenantId, Code = code, Name = name, Type = type, Currency = cur, CreatedAt = time.GetUtcNow() });
            try { await db.SaveChangesAsync(ct); return Map(row); }
            catch (DbUpdateException) when (attempt < 3) { /* created concurrently: read it back */ }
        }
    }

    public async Task<LedgerAccount?> GetAccountAsync(string code, CancellationToken ct = default)
    {
        await using var db = Db();
        var row = await db.Accounts.SingleOrDefaultAsync(a => a.Code == code, ct);
        return row is null ? null : Map(row);
    }

    public Task<LedgerTransaction> PostAsync(PostRequest request, CancellationToken ct = default) => PostCoreAsync(request, null, [], ct);

    internal async Task<LedgerTransaction> PostCoreAsync(PostRequest req, Guid? reverses, IReadOnlyCollection<string> nonNegative, CancellationToken ct)
    {
        var tenantId = tenant.RequireTenantId();
        Validate(req);

        for (var attempt = 0; ; attempt++)
        {
            await using var db = dbf.CreateTenant();

            var existing = await db.Transactions.SingleOrDefaultAsync(t => t.Reference == req.Reference, ct);
            var codes = req.Entries.Select(e => e.AccountCode).Distinct().ToList();
            var accounts = await db.Accounts.Where(a => codes.Contains(a.Code)).ToListAsync(ct);
            if (existing is not null) return await ReturnExisting(db, existing, req, accounts, ct);

            foreach (var c in codes) if (accounts.All(a => a.Code != c)) throw new AccountNotFoundException(c);
            var byCode = accounts.ToDictionary(a => a.Code);
            foreach (var e in req.Entries)
                if (byCode[e.AccountCode].Currency != e.Amount.CurrencyCode) throw new UnbalancedTransactionException($"Entry for '{e.AccountCode}' is in {e.Amount.CurrencyCode} but the account is {byCode[e.AccountCode].Currency}.");

            // "no overdraw" guards evaluated against the account rows we are about to version-bump: a racing posting makes our save fail and we retry
            foreach (var code in nonNegative)
            {
                var acct = byCode[code];
                var before = await NaturalBalance(db, acct, null, ct);
                var delta = req.Entries.Where(e => e.AccountCode == code).Sum(e => (e.Direction == EntryDirection.Debit) == IsDebitNormal(acct.Type) ? e.Amount.Amount : -e.Amount.Amount);
                if (before + delta < 0) throw new InsufficientFundsException(code, new Money(before, acct.Currency), new Money(-delta, acct.Currency));
            }

            var postedAt = req.PostedAt ?? time.GetUtcNow();
            var tx = new TransactionRow { Id = Guid.NewGuid(), TenantId = tenantId, Reference = req.Reference, Description = req.Description, Kind = req.Kind, PostedAt = postedAt, ReversesId = reverses };
            db.Transactions.Add(tx);
            foreach (var e in req.Entries)
                db.Entries.Add(new EntryRow { Id = Guid.NewGuid(), TenantId = tenantId, TransactionId = tx.Id, AccountId = byCode[e.AccountCode].Id, Direction = e.Direction, Amount = e.Amount.Amount, Currency = e.Amount.CurrencyCode, PostedAt = postedAt });
            foreach (var a in accounts) a.Version++;

            try
            {
                await db.SaveChangesAsync(ct);
                return await Load(db, tx, ct);
            }
            catch (Exception ex) when (ex is DbUpdateException && attempt < options.Value.MaxPostAttempts) { /* raced on the accounts or the reference: re-evaluate from scratch */ }
        }
    }

    public async Task<LedgerTransaction> ReverseAsync(string reference, string reason, CancellationToken ct = default)
    {
        var original = await GetTransactionAsync(reference, ct) ?? throw new NotFoundException($"Transaction '{reference}'");
        if (original.ReversesId is not null) throw new InvalidStateException("A reversal cannot itself be reversed; post a new transaction instead.");
        return await PostCoreAsync(new PostRequest
        {
            Reference = $"reversal:{reference}", Description = $"Reversal of {reference}: {reason}", Kind = "reversal",
            Entries = [.. original.Entries.Select(e => new EntryRequest(e.AccountCode, e.Direction == EntryDirection.Debit ? EntryDirection.Credit : EntryDirection.Debit, e.Amount))],
        }, original.Id, [], ct);
    }

    public async Task<LedgerTransaction?> GetTransactionAsync(string reference, CancellationToken ct = default)
    {
        await using var db = Db();
        var tx = await db.Transactions.SingleOrDefaultAsync(t => t.Reference == reference, ct);
        return tx is null ? null : await Load(db, tx, ct);
    }

    public async Task<AccountBalance> GetBalanceAsync(string accountCode, DateTimeOffset? asOf = null, CancellationToken ct = default)
    {
        await using var db = Db();
        var acct = await db.Accounts.SingleOrDefaultAsync(a => a.Code == accountCode, ct) ?? throw new AccountNotFoundException(accountCode);
        var entries = await db.Entries.Where(e => e.AccountId == acct.Id && (asOf == null || e.PostedAt <= asOf)).ToListAsync(ct);
        var debits = entries.Where(e => e.Direction == EntryDirection.Debit).Sum(e => e.Amount);
        var credits = entries.Where(e => e.Direction == EntryDirection.Credit).Sum(e => e.Amount);
        var natural = IsDebitNormal(acct.Type) ? debits - credits : credits - debits;
        return new AccountBalance(Map(acct), new Money(debits, acct.Currency), new Money(credits, acct.Currency), new Money(natural, acct.Currency));
    }

    public async Task<IReadOnlyList<LedgerEntry>> ListEntriesAsync(string accountCode, DateTimeOffset? from = null, DateTimeOffset? to = null, int skip = 0, int take = 100, CancellationToken ct = default)
    {
        await using var db = Db();
        var acct = await db.Accounts.SingleOrDefaultAsync(a => a.Code == accountCode, ct) ?? throw new AccountNotFoundException(accountCode);
        var rows = await db.Entries.Where(e => e.AccountId == acct.Id && (from == null || e.PostedAt >= from) && (to == null || e.PostedAt < to))
            .OrderBy(e => e.PostedAt).ThenBy(e => e.Id).Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 1000)).ToListAsync(ct);
        return [.. rows.Select(r => new LedgerEntry(r.Id, r.TransactionId, r.AccountId, acct.Code, r.Direction, new Money(r.Amount, r.Currency), r.PostedAt))];
    }

    public async Task<TrialBalance> GetTrialBalanceAsync(CancellationToken ct = default)
    {
        await using var db = Db();
        var entries = await db.Entries.ToListAsync(ct);
        Dictionary<string, Money> Sum(EntryDirection d) => entries.Where(e => e.Direction == d).GroupBy(e => e.Currency).ToDictionary(g => g.Key, g => new Money(g.Sum(e => e.Amount), g.Key));
        return new TrialBalance(Sum(EntryDirection.Debit), Sum(EntryDirection.Credit));
    }

    // ---- helpers -------------------------------------------------------------------------------------------

    private SettleDb Db() { tenant.RequireTenantId(); return dbf.CreateTenant(); }

    private static void Validate(PostRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Reference)) throw new ArgumentException("Reference is required.");
        if (req.Entries is not { Count: >= 2 }) throw new UnbalancedTransactionException("A transaction needs at least two entries.");
        if (req.Entries.Any(e => e.Amount.Amount <= 0)) throw new UnbalancedTransactionException("Entry amounts must be positive (direction carries the sign).");
        foreach (var g in req.Entries.GroupBy(e => e.Amount.CurrencyCode))
        {
            var debits = g.Where(e => e.Direction == EntryDirection.Debit).Sum(e => e.Amount.Amount);
            var credits = g.Where(e => e.Direction == EntryDirection.Credit).Sum(e => e.Amount.Amount);
            if (debits != credits) throw new UnbalancedTransactionException($"{g.Key}: debits {debits} ≠ credits {credits}.");
        }
    }

    private async Task<LedgerTransaction> ReturnExisting(SettleDb db, TransactionRow existing, PostRequest req, List<AccountRow> accounts, CancellationToken ct)
    {
        var loaded = await Load(db, existing, ct);
        static string Sig(IEnumerable<(string Code, EntryDirection Dir, decimal Amount, string Cur)> e) => string.Join("|", e.Order().Select(x => $"{x.Code}/{x.Dir}/{x.Amount}/{x.Cur}"));
        var a = Sig(loaded.Entries.Select(e => (e.AccountCode, e.Direction, e.Amount.Amount, e.Amount.CurrencyCode)));
        var b = Sig(req.Entries.Select(e => (e.AccountCode, e.Direction, e.Amount.Amount, e.Amount.CurrencyCode)));
        return a == b ? loaded : throw new ReferenceConflictException(req.Reference);
    }

    private async Task<LedgerTransaction> Load(SettleDb db, TransactionRow tx, CancellationToken ct)
    {
        var entries = await db.Entries.Where(e => e.TransactionId == tx.Id).ToListAsync(ct);
        var ids = entries.Select(e => e.AccountId).Distinct().ToList();
        var codes = (await db.Accounts.Where(a => ids.Contains(a.Id)).ToListAsync(ct)).ToDictionary(a => a.Id, a => a.Code);
        return new LedgerTransaction(tx.Id, tx.Reference, tx.Description, tx.Kind, tx.PostedAt, tx.ReversesId,
            [.. entries.OrderBy(e => e.Direction).ThenBy(e => codes[e.AccountId], StringComparer.Ordinal).Select(e => new LedgerEntry(e.Id, tx.Id, e.AccountId, codes[e.AccountId], e.Direction, new Money(e.Amount, e.Currency), e.PostedAt))]);
    }

    private static async Task<decimal> NaturalBalance(SettleDb db, AccountRow acct, DateTimeOffset? asOf, CancellationToken ct)
    {
        var entries = await db.Entries.Where(e => e.AccountId == acct.Id && (asOf == null || e.PostedAt <= asOf)).ToListAsync(ct);
        var debits = entries.Where(e => e.Direction == EntryDirection.Debit).Sum(e => e.Amount);
        var credits = entries.Where(e => e.Direction == EntryDirection.Credit).Sum(e => e.Amount);
        return IsDebitNormal(acct.Type) ? debits - credits : credits - debits;
    }

    private static bool IsDebitNormal(AccountType t) => t is AccountType.Asset or AccountType.Expense;
    private static LedgerAccount Map(AccountRow r) => new(r.Id, r.Code, r.Name, r.Type, r.Currency, r.CreatedAt);
}
