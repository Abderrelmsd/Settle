using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Bedrock;
using Coin;
using Keep;
using Settle.Data;

namespace Settle;

internal sealed class PartyService(ISettleDbFactory dbf, ILedger ledger, ISettlementProvider provider, ITenantContext tenant, TimeProvider time) : IParties
{
    public async Task<Party> RegisterAsync(string partyId, string name, string currency, CancellationToken ct = default)
    {
        var tenantId = tenant.RequireTenantId();
        if (string.IsNullOrWhiteSpace(partyId) || partyId == SettlementRequest.PlatformParty || partyId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new ArgumentException($"Party id must be letters, digits, '-', '_' or '.', and not '{SettlementRequest.PlatformParty}'.");
        var cur = CurrencyInfo.Get(currency).Code;

        await using var db = dbf.CreateTenant();
        var existing = await db.Parties.SingleOrDefaultAsync(p => p.PartyId == partyId, ct);
        if (existing is not null)
            return existing.Currency == cur ? Map(existing) : throw new SettleException($"Party '{partyId}' is already registered in {existing.Currency}.");

        await ledger.GetOrCreateAccountAsync(AccountCodes.Payable(partyId, cur), $"{name} — amounts owed", AccountType.Liability, cur, ct);
        ProviderAccount account;
        try { account = await provider.CreateAccountAsync(new CreateAccountRequest(partyId, name, cur), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new ProviderException($"The provider could not create an account for '{partyId}'.", ex); }

        var row = new PartyRow { TenantId = tenantId, PartyId = partyId, Name = name, Currency = cur, ProviderAccountRef = account.AccountRef, CreatedAt = time.GetUtcNow() };
        db.Parties.Add(row);
        await db.SaveChangesAsync(ct);
        return Map(row);
    }

    public async Task<Party?> GetAsync(string partyId, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        var row = await db.Parties.SingleOrDefaultAsync(p => p.PartyId == partyId, ct);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<Party>> ListAsync(CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        return [.. (await db.Parties.OrderBy(p => p.PartyId).ToListAsync(ct)).Select(Map)];
    }

    private static Party Map(PartyRow r) => new(r.PartyId, r.Name, r.Currency, r.ProviderAccountRef, r.CreatedAt);
}

internal sealed class PayoutDestinationService(ISettleDbFactory dbf, ISecretAdmin keepAdmin, ISecretVault keep, ITenantContext tenant, IOptions<SettleOptions> options, TimeProvider time) : IPayoutDestinations
{
    public async Task<PayoutDestination> RegisterAsync(string partyId, string kind, string label, string details, CancellationToken ct = default)
    {
        var tenantId = tenant.RequireTenantId();
        if (string.IsNullOrWhiteSpace(details)) throw new ArgumentException("Destination details are required.");
        await using var db = dbf.CreateTenant();
        if (!await db.Parties.AnyAsync(p => p.PartyId == partyId, ct)) throw new NotFoundException($"Party '{partyId}'");

        var id = Guid.NewGuid();
        var keepRef = $"settle/{tenantId}/{partyId}/dest/{id:N}";
        await keepAdmin.PutAsync(keepRef, Encoding.UTF8.GetBytes(details), ct);          // the only place the details ever live
        await keepAdmin.GrantAsync(options.Value.KeepPrincipal, keepRef, ct);

        db.Destinations.Add(new DestinationRow { Id = id, TenantId = tenantId, PartyId = partyId, Kind = kind, Label = label, KeepRef = keepRef, CreatedAt = time.GetUtcNow() });
        await db.SaveChangesAsync(ct);
        return new PayoutDestination(id, partyId, kind, label, keepRef);
    }

    public async Task<IReadOnlyList<PayoutDestination>> ListAsync(string partyId, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        return [.. (await db.Destinations.Where(d => d.PartyId == partyId).OrderBy(d => d.CreatedAt).ToListAsync(ct)).Select(d => new PayoutDestination(d.Id, d.PartyId, d.Kind, d.Label, d.KeepRef))];
    }

    public async Task DeleteAsync(Guid destinationId, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        var d = await db.Destinations.SingleOrDefaultAsync(x => x.Id == destinationId, ct) ?? throw new NotFoundException("Destination");
        if (await db.Payouts.AnyAsync(p => p.DestinationId == destinationId && (p.Status == PayoutStatus.Requested || p.Status == PayoutStatus.Initiated), ct))
            throw new InvalidStateException("A payout to this destination is still in progress.");
        db.Destinations.Remove(d);
        await db.SaveChangesAsync(ct);
        await keepAdmin.RevokeAsync(d.KeepRef, ct);
    }

    /// <summary>For provider calls: reads the secret at the moment of use, as Settle's own Keep principal.</summary>
    internal async Task<string> RevealAsync(string keepRef, CancellationToken ct) => (await keep.GetAsync(options.Value.KeepPrincipal, keepRef, ct)).AsString();
}

internal sealed class SettlementService(ISettleDbFactory dbf, LedgerService ledger, ISettlementProvider provider, ITenantContext tenant, ILogger<SettlementService> logger) : ISettlementService
{
    private static string TxRef(string reference) => $"settle:{reference}";

    public async Task<SettlementResult> SettleAsync(SettlementRequest req, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        if (string.IsNullOrWhiteSpace(req.Reference)) throw new ArgumentException("Reference is required.");
        var cur = req.Payment.CurrencyCode;
        if (req.Payment.Amount <= 0) throw new SplitException("The payment must be positive.");

        var amounts = Compute(req);
        var parties = await LoadParties(amounts.Select(a => a.PartyId).Where(p => p != SettlementRequest.PlatformParty), cur, ct);

        await ledger.GetOrCreateAccountAsync(AccountCodes.Clearing(cur), "Funds held at the provider", AccountType.Asset, cur, ct);
        await ledger.GetOrCreateAccountAsync(AccountCodes.Fees(cur), "Platform fees", AccountType.Revenue, cur, ct);

        var entries = new List<EntryRequest> { new(AccountCodes.Clearing(cur), EntryDirection.Debit, req.Payment) };
        foreach (var (partyId, amount) in amounts)
            entries.Add(new EntryRequest(partyId == SettlementRequest.PlatformParty ? AccountCodes.Fees(cur) : AccountCodes.Payable(partyId, cur), EntryDirection.Credit, amount));

        var existing = await ledger.GetTransactionAsync(TxRef(req.Reference), ct);
        if (existing is not null && await ledger.GetTransactionAsync($"reversal:{TxRef(req.Reference)}", ct) is not null)
            throw new InvalidStateException($"Settlement '{req.Reference}' was reversed; use a new reference.");

        var tx = await ledger.PostAsync(new PostRequest { Reference = TxRef(req.Reference), Description = req.Description, Kind = "settlement", Entries = entries }, ct);
        if (existing is not null) return new SettlementResult(req.Reference, tx, [.. amounts.Select(a => new SettlementLegResult(a.PartyId, a.Amount))]); // idempotent repeat

        try
        {
            foreach (var (partyId, amount) in amounts.Where(a => a.PartyId != SettlementRequest.PlatformParty))
                await provider.RecordTransactionAsync(new RecordTransactionRequest($"{req.Reference}:{partyId}", ProviderTransactionType.Transfer, parties[partyId].ProviderAccountRef, amount, req.Description), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Provider failed while recording settlement {Reference}; reversing the ledger posting", req.Reference);
            await ledger.ReverseAsync(TxRef(req.Reference), "provider failure", CancellationToken.None);
            throw new ProviderException($"The provider failed to record settlement '{req.Reference}'; the ledger posting was reversed.", ex);
        }
        return new SettlementResult(req.Reference, tx, [.. amounts.Select(a => new SettlementLegResult(a.PartyId, a.Amount))]);
    }

    public async Task RefundAsync(string reference, string reason, CancellationToken ct = default)
    {
        var original = await ledger.GetTransactionAsync(TxRef(reference), ct) ?? throw new NotFoundException($"Settlement '{reference}'");
        var cur = original.Entries[0].Amount.CurrencyCode;

        // refuse if any party has already been paid out of these funds (their payable would go negative)
        var credits = original.Entries.Where(e => e.Direction == EntryDirection.Credit).ToList();
        foreach (var c in credits)
        {
            var bal = await ledger.GetBalanceAsync(c.AccountCode, null, ct);
            if (bal.Balance < c.Amount) throw new InsufficientFundsException(c.AccountCode, bal.Balance, c.Amount);
        }

        await ledger.ReverseAsync(TxRef(reference), reason, ct);
        await using var db = dbf.CreateTenant();
        var parties = (await db.Parties.ToListAsync(ct)).ToDictionary(p => AccountCodes.Payable(p.PartyId, cur), p => p);
        foreach (var c in credits.Where(c => parties.ContainsKey(c.AccountCode)))
            await provider.RecordTransactionAsync(new RecordTransactionRequest($"{reference}:{parties[c.AccountCode].PartyId}:refund", ProviderTransactionType.Refund, parties[c.AccountCode].ProviderAccountRef, c.Amount, reason), ct);
    }

    private async Task<Dictionary<string, PartyRow>> LoadParties(IEnumerable<string> ids, string currency, CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        await using var db = dbf.CreateTenant();
        var rows = (await db.Parties.Where(p => wanted.Contains(p.PartyId)).ToListAsync(ct)).ToDictionary(p => p.PartyId);
        foreach (var id in wanted)
        {
            if (!rows.TryGetValue(id, out var row)) throw new NotFoundException($"Party '{id}' (register it first)");
            if (row.Currency != currency) throw new SplitException($"Party '{id}' is set up in {row.Currency}, but the payment is in {currency}.");
        }
        return rows;
    }

    /// <summary>Exact split: fixed legs first, percent legs by largest remainder on the payment, the remainder leg takes the rest.</summary>
    internal static List<(string PartyId, Money Amount)> Compute(SettlementRequest req)
    {
        var payment = req.Payment;
        if (payment != payment.Round()) throw new SplitException("The payment must be rounded to the currency's minor units.");
        var legs = req.Legs;
        if (legs is not { Count: > 0 }) throw new SplitException("At least one split leg is required.");
        if (legs.Count(l => l.Kind == SplitKind.Remainder) > 1) throw new SplitException("Only one Remainder leg is allowed.");
        if (legs.Any(l => l.Kind != SplitKind.Remainder && l.Value < 0)) throw new SplitException("Leg values must not be negative.");

        var amounts = new decimal[legs.Count];
        var fixedTotal = legs.Where(l => l.Kind == SplitKind.Fixed).Sum(l => l.Value);
        foreach (var (l, i) in legs.Select((l, i) => (l, i)).Where(x => x.l.Kind == SplitKind.Fixed))
        {
            if (new Money(l.Value, payment.CurrencyCode) != new Money(l.Value, payment.CurrencyCode).Round()) throw new SplitException("Fixed amounts must be rounded to the currency's minor units.");
            amounts[i] = l.Value;
        }

        var pctIdx = legs.Select((l, i) => (l, i)).Where(x => x.l.Kind == SplitKind.Percent).Select(x => x.i).ToList();
        var pctTotal = pctIdx.Sum(i => legs[i].Value);
        if (pctTotal > 100m) throw new SplitException("Percentages add up to more than 100%.");
        if (pctIdx.Count > 0 && pctTotal > 0)
        {
            var percentAmount = (payment * (pctTotal / 100m)).Round();                      // what the percent legs get in total
            var weights = pctIdx.Select(i => (int)decimal.Round(legs[i].Value * 100m)).ToArray();   // basis points
            var shares = percentAmount.Allocate(weights.Any(w => w > 0) ? weights : Enumerable.Repeat(1, weights.Length).ToArray());
            for (var k = 0; k < pctIdx.Count; k++) amounts[pctIdx[k]] = shares[k].Amount;
        }

        var allocated = amounts.Sum();
        var left = payment.Amount - allocated;
        if (left < 0) throw new SplitException($"The legs add up to {allocated}, which is more than the payment of {payment.Amount}.");
        var rem = legs.Select((l, i) => (l, i)).FirstOrDefault(x => x.l.Kind == SplitKind.Remainder);
        if (rem.l is not null) amounts[rem.i] = left;
        else if (left != 0) throw new SplitException($"The legs add up to {allocated} of {payment.Amount}: add a Remainder leg (or make them sum exactly).");

        return [.. legs.Select((l, i) => (l.PartyId, new Money(amounts[i], payment.CurrencyCode))).Where(x => x.Item2.Amount > 0)];
    }
}
