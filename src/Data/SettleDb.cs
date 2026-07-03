using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Bedrock;

namespace Settle.Data;

public class AccountRow : ITenantScoped
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public AccountType Type { get; set; }
    public string Currency { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Bumped by every posting that touches the account. A concurrency token: two racing postings/payout reservations can't both win.</summary>
    public int Version { get; set; }
}

public class TransactionRow : ITenantScoped
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string Reference { get; set; } = "";
    public string Description { get; set; } = "";
    public string Kind { get; set; } = "";
    public DateTimeOffset PostedAt { get; set; }
    public Guid? ReversesId { get; set; }
}

public class EntryRow : ITenantScoped
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public Guid TransactionId { get; set; }
    public Guid AccountId { get; set; }
    public EntryDirection Direction { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "";
    public DateTimeOffset PostedAt { get; set; }
}

public class PartyRow : ITenantScoped
{
    public string PartyId { get; set; } = "";
    public string TenantId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Currency { get; set; } = "";
    public string ProviderAccountRef { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public class DestinationRow : ITenantScoped
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string PartyId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
    public string KeepRef { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public enum PayoutStatus { Requested, Initiated, Paid, Failed }

public class PayoutRow : ITenantScoped
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string Reference { get; set; } = "";
    public string PartyId { get; set; } = "";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "";
    public Guid DestinationId { get; set; }
    public PayoutStatus Status { get; set; }
    public string? ProviderRef { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SettleDb(DbContextOptions<SettleDb> options, ITenantContext tenant) : BedrockDbContext(options, tenant)
{
    public DbSet<AccountRow> Accounts => Set<AccountRow>();
    public DbSet<TransactionRow> Transactions => Set<TransactionRow>();
    public DbSet<EntryRow> Entries => Set<EntryRow>();
    public DbSet<PartyRow> Parties => Set<PartyRow>();
    public DbSet<DestinationRow> Destinations => Set<DestinationRow>();
    public DbSet<PayoutRow> Payouts => Set<PayoutRow>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<AccountRow>(e =>
        {
            e.ToTable("settle_accounts"); e.HasKey(x => x.Id); e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.Code).HasMaxLength(200); e.Property(x => x.Currency).HasMaxLength(3);
            e.HasIndex(x => new { x.TenantId, x.Code }).IsUnique();
        });
        mb.Entity<TransactionRow>(e =>
        {
            e.ToTable("settle_transactions"); e.HasKey(x => x.Id); e.Property(x => x.Reference).HasMaxLength(200);
            e.HasIndex(x => new { x.TenantId, x.Reference }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.PostedAt });
        });
        mb.Entity<EntryRow>(e =>
        {
            e.ToTable("settle_entries"); e.HasKey(x => x.Id); e.Property(x => x.Amount).HasPrecision(28, 8); e.Property(x => x.Currency).HasMaxLength(3);
            e.HasIndex(x => new { x.TenantId, x.AccountId, x.PostedAt });
            e.HasIndex(x => x.TransactionId);
        });
        mb.Entity<PartyRow>(e => { e.ToTable("settle_parties"); e.HasKey(x => new { x.TenantId, x.PartyId }); e.Property(x => x.PartyId).HasMaxLength(200); });
        mb.Entity<DestinationRow>(e => { e.ToTable("settle_destinations"); e.HasKey(x => x.Id); e.HasIndex(x => new { x.TenantId, x.PartyId }); });
        mb.Entity<PayoutRow>(e =>
        {
            e.ToTable("settle_payouts"); e.HasKey(x => x.Id); e.Property(x => x.Amount).HasPrecision(28, 8); e.Property(x => x.Reference).HasMaxLength(200);
            e.HasIndex(x => new { x.TenantId, x.Reference }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.PartyId, x.CreatedAt });
        });
        base.OnModelCreating(mb);
    }

    /// <summary>DDL + RLS + triggers making the ledger append-only at the database level (transactions and entries can never be updated or deleted).</summary>
    public string GenerateSchemaScript() => this.GenerateScript() + Environment.NewLine + ImmutabilitySql;

    public const string ImmutabilitySql = """
        CREATE OR REPLACE FUNCTION settle_forbid_mutation() RETURNS trigger AS $$
        BEGIN
          RAISE EXCEPTION '% is append-only: % is not allowed (post a reversing transaction instead)', TG_TABLE_NAME, TG_OP USING ERRCODE = 'integrity_constraint_violation';
        END $$ LANGUAGE plpgsql;
        DROP TRIGGER IF EXISTS settle_transactions_immutable ON settle_transactions;
        CREATE TRIGGER settle_transactions_immutable BEFORE UPDATE OR DELETE ON settle_transactions FOR EACH ROW EXECUTE FUNCTION settle_forbid_mutation();
        DROP TRIGGER IF EXISTS settle_entries_immutable ON settle_entries;
        CREATE TRIGGER settle_entries_immutable BEFORE UPDATE OR DELETE ON settle_entries FOR EACH ROW EXECUTE FUNCTION settle_forbid_mutation();
        """;
}

/// <summary>App-level twin of the DB triggers: posted transactions and entries can never change. Corrections are new, reversing transactions.</summary>
public sealed class LedgerImmutabilityInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData e, InterceptionResult<int> r) { Check(e.Context); return r; }
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> r, CancellationToken ct = default) { Check(e.Context); return ValueTask.FromResult(r); }

    private static void Check(DbContext? db)
    {
        if (db is null) return;
        foreach (var entry in db.ChangeTracker.Entries())
            if (entry.Entity is TransactionRow or EntryRow && entry.State is EntityState.Modified or EntityState.Deleted)
                throw new SettleException("Posted ledger transactions are immutable; post a reversing transaction instead.");
    }
}

public interface ISettleDbFactory
{
    SettleDb CreateTenant();
}

internal sealed class BedrockSettleDbFactory(IBedrockDbContextFactory<SettleDb> inner) : ISettleDbFactory
{
    public SettleDb CreateTenant() => inner.CreateTenant();
}
