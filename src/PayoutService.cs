using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Bedrock;
using Coin;
using Settle.Data;

namespace Settle;

internal sealed class PayoutService(ISettleDbFactory dbf, LedgerService ledger, ISettlementProvider provider, PayoutDestinationService destinations,
    ITenantContext tenant, TimeProvider time, ILogger<PayoutService> logger) : IPayouts
{
    private static string ReserveRef(string reference) => $"payout:{reference}:reserve";
    private static string PaidRef(string reference) => $"payout:{reference}:paid";

    public async Task<Payout> RequestAsync(PayoutRequest req, CancellationToken ct = default)
    {
        var tenantId = tenant.RequireTenantId();
        if (string.IsNullOrWhiteSpace(req.Reference)) throw new ArgumentException("Reference is required.");
        if (req.Amount.Amount <= 0 || req.Amount != req.Amount.Round()) throw new SettleException("The payout amount must be positive and rounded to the currency's minor units.");
        var cur = req.Amount.CurrencyCode;

        await using var db = dbf.CreateTenant();
        var existing = await db.Payouts.SingleOrDefaultAsync(p => p.Reference == req.Reference, ct);
        if (existing is not null)
        {
            if (existing.PartyId != req.PartyId || existing.Amount != req.Amount.Amount || existing.Currency != cur || existing.DestinationId != req.DestinationId) throw new ReferenceConflictException(req.Reference);
            if (existing.Status == PayoutStatus.Requested) return await Drive(existing.Id, ct); // a previous attempt stopped before the provider call
            return Map(existing);
        }

        var party = await db.Parties.SingleOrDefaultAsync(p => p.PartyId == req.PartyId, ct) ?? throw new NotFoundException($"Party '{req.PartyId}'");
        if (party.Currency != cur) throw new SettleException($"Party '{req.PartyId}' is set up in {party.Currency}, not {cur}.");
        var dest = await db.Destinations.SingleOrDefaultAsync(d => d.Id == req.DestinationId && d.PartyId == req.PartyId, ct) ?? throw new NotFoundException("Destination for this party");

        await ledger.GetOrCreateAccountAsync(AccountCodes.PayoutsPending(cur), "Payouts in transit", AccountType.Liability, cur, ct);
        var payable = AccountCodes.Payable(req.PartyId, cur);

        // Reserve atomically: the "payable must not go negative" guard runs against the same account rows the posting version-bumps.
        await ledger.PostCoreAsync(new PostRequest
        {
            Reference = ReserveRef(req.Reference), Description = $"Payout {req.Reference} to {req.PartyId}", Kind = "payout-reserve",
            Entries = [new(payable, EntryDirection.Debit, req.Amount), new(AccountCodes.PayoutsPending(cur), EntryDirection.Credit, req.Amount)],
        }, null, [payable], ct);

        var now = time.GetUtcNow();
        var row = new PayoutRow { Id = Guid.NewGuid(), TenantId = tenantId, Reference = req.Reference, PartyId = req.PartyId, Amount = req.Amount.Amount, Currency = cur, DestinationId = dest.Id, Status = PayoutStatus.Requested, CreatedAt = now, UpdatedAt = now };
        db.Payouts.Add(row);
        await db.SaveChangesAsync(ct);
        return await Drive(row.Id, ct);
    }

    /// <summary>Calls the provider for a Requested payout and applies the outcome (idempotent on the provider side).</summary>
    private async Task<Payout> Drive(Guid payoutId, CancellationToken ct)
    {
        await using var db = dbf.CreateTenant();
        var row = await db.Payouts.SingleAsync(p => p.Id == payoutId, ct);
        var party = await db.Parties.SingleAsync(p => p.PartyId == row.PartyId, ct);
        var dest = await db.Destinations.SingleOrDefaultAsync(d => d.Id == row.DestinationId, ct);
        var amount = new Money(row.Amount, row.Currency);

        ProviderPayout result;
        try
        {
            if (dest is null) throw new SettleException("The payout destination no longer exists.");
            var pd = new PayoutDestination(dest.Id, dest.PartyId, dest.Kind, dest.Label, dest.KeepRef);
            result = await provider.InitiatePayoutAsync(new InitiatePayoutRequest(row.Reference, party.ProviderAccountRef, amount, pd, c => destinations.RevealAsync(dest.KeepRef, c)), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Provider refused payout {Reference}; releasing the reservation", row.Reference);
            await Fail(row, ex.Message);
            throw new ProviderException($"The provider failed to initiate payout '{row.Reference}'; the reserved amount was returned to {row.PartyId}.", ex);
        }

        row.ProviderRef = result.ProviderRef;
        row.Status = PayoutStatus.Initiated;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);

        return result.State switch
        {
            ProviderPayoutState.Paid => await MarkPaidAsync(row.Reference, ct),
            ProviderPayoutState.Failed => await MarkFailedAsync(row.Reference, result.FailureReason ?? "Provider reported failure.", ct),
            _ => Map(row),
        };
    }

    public async Task<Payout> MarkPaidAsync(string reference, CancellationToken ct = default)
    {
        await using var db = dbf.CreateTenant();
        var row = await Require(db, reference, ct);
        if (row.Status == PayoutStatus.Paid) return Map(row);
        if (row.Status == PayoutStatus.Failed) throw new InvalidStateException($"Payout '{reference}' already failed.");
        if (row.Status == PayoutStatus.Requested) throw new InvalidStateException($"Payout '{reference}' has not been handed to the provider yet.");

        var cur = row.Currency;
        var amount = new Money(row.Amount, cur);
        await ledger.PostAsync(new PostRequest
        {
            Reference = PaidRef(reference), Description = $"Payout {reference} paid", Kind = "payout-paid",
            Entries = [new(AccountCodes.PayoutsPending(cur), EntryDirection.Debit, amount), new(AccountCodes.Clearing(cur), EntryDirection.Credit, amount)],
        }, ct);
        row.Status = PayoutStatus.Paid; row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return Map(row);
    }

    public async Task<Payout> MarkFailedAsync(string reference, string reason, CancellationToken ct = default)
    {
        await using var db = dbf.CreateTenant();
        var row = await Require(db, reference, ct);
        if (row.Status == PayoutStatus.Failed) return Map(row);
        if (row.Status == PayoutStatus.Paid) throw new InvalidStateException($"Payout '{reference}' was already paid; refunds are handled outside the payout.");
        await Fail(row, reason);
        return Map(await Require(dbf.CreateTenant(), reference, ct));
    }

    private async Task Fail(PayoutRow row, string reason)
    {
        await ledger.ReverseAsync(ReserveRef(row.Reference), $"payout failed: {reason}"); // money goes back to the party's payable balance
        await using var db = dbf.CreateTenant();
        var fresh = await db.Payouts.SingleAsync(p => p.Id == row.Id);
        fresh.Status = PayoutStatus.Failed; fresh.Error = reason; fresh.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync();
    }

    public async Task<int> ResumeRequestedAsync(CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        var ids = await db.Payouts.Where(p => p.Status == PayoutStatus.Requested).Select(p => p.Id).ToListAsync(ct);
        var done = 0;
        foreach (var id in ids)
            try { await Drive(id, ct); done++; }
            catch (ProviderException) { done++; }  // it failed and was compensated: also resolved
        return done;
    }

    public async Task<Payout?> GetAsync(string reference, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        var row = await db.Payouts.SingleOrDefaultAsync(p => p.Reference == reference, ct);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<Payout>> ListAsync(string partyId, int skip = 0, int take = 50, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        return [.. (await db.Payouts.Where(p => p.PartyId == partyId).OrderByDescending(p => p.CreatedAt).Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct)).Select(Map)];
    }

    private static async Task<PayoutRow> Require(SettleDb db, string reference, CancellationToken ct)
        => await db.Payouts.SingleOrDefaultAsync(p => p.Reference == reference, ct) ?? throw new NotFoundException($"Payout '{reference}'");

    private static Payout Map(PayoutRow r) => new(r.Id, r.Reference, r.PartyId, new Money(r.Amount, r.Currency), r.DestinationId, r.Status, r.ProviderRef, r.Error, r.CreatedAt, r.UpdatedAt);
}

internal sealed class ReconciliationService(ISettleDbFactory dbf, ILedger ledger, ISettlementProvider provider, ITenantContext tenant) : IReconciliation
{
    public async Task<ReconciliationResult> ReconcilePartyAsync(string partyId, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        var party = await db.Parties.SingleOrDefaultAsync(p => p.PartyId == partyId, ct) ?? throw new NotFoundException($"Party '{partyId}'");
        var ours = (await ledger.GetBalanceAsync(AccountCodes.Payable(partyId, party.Currency), null, ct)).Balance;
        var theirs = await provider.GetLedgerBalanceAsync(party.ProviderAccountRef, party.Currency, ct);
        return new ReconciliationResult(partyId, ours, theirs, ours - theirs);
    }
}
