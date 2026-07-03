using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Bedrock;
using Cipher;
using Coin;
using Keep;
using Mesh;
using Settle.Data;

namespace Settle.Tests;

public sealed class FakeTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

internal sealed class InMemorySettleDb(InMemoryDatabaseRoot root, string name, ITenantContext ambient) : ISettleDbFactory
{
    public SettleDb CreateTenant() => new(new DbContextOptionsBuilder<SettleDb>().UseInMemoryDatabase(name, root)
        .AddInterceptors(new TenantSaveChangesInterceptor(ambient), new LedgerImmutabilityInterceptor()).Options, ambient);
}

public sealed class Env : IAsyncDisposable
{
    public FakeTime Time { get; } = new(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
    public ServiceProvider Sp { get; }
    public InMemorySettlementProvider Provider => Sp.GetRequiredService<InMemorySettlementProvider>();
    public ITenantContextAccessor Tenants => Sp.GetRequiredService<ITenantContextAccessor>();
    public ILedger Ledger => Sp.GetRequiredService<ILedger>();
    public IParties Parties => Sp.GetRequiredService<IParties>();
    public IPayoutDestinations Destinations => Sp.GetRequiredService<IPayoutDestinations>();
    public ISettlementService Settlement => Sp.GetRequiredService<ISettlementService>();
    public IPayouts Payouts => Sp.GetRequiredService<IPayouts>();
    public IReconciliation Reconciliation => Sp.GetRequiredService<IReconciliation>();
    public ISettleDbFactory Db => Sp.GetRequiredService<ISettleDbFactory>();

    public Env(Action<IServiceCollection>? more = null)
    {
        var s = new ServiceCollection();
        s.AddLogging(b => b.SetMinimumLevel(LogLevel.None));
        s.AddSingleton<TimeProvider>(Time);
        s.AddCipher(); s.AddMesh(); s.AddKeep();
        var ambient = new AmbientTenantContext();
        s.AddSingleton(ambient); s.AddSingleton<ITenantContextAccessor>(ambient); s.AddSingleton<ITenantContext>(ambient);
        s.AddSingleton<ISettleDbFactory>(new InMemorySettleDb(new InMemoryDatabaseRoot(), Guid.NewGuid().ToString(), ambient));
        s.AddSettleInMemoryProvider();
        s.AddSettle();
        more?.Invoke(s);
        Sp = s.BuildServiceProvider();
    }

    public static Money Eur(decimal a) => new(a, "EUR");
    public static Money Usd(decimal a) => new(a, "USD");

    /// <summary>Registers sellers (default alice and bob) in the current tenant — the caller sets the tenant (AsyncLocal changes don't flow out of async helpers).</summary>
    public async Task SeedParties(params string[] parties)
    {
        foreach (var p in parties.Length == 0 ? ["alice", "bob"] : parties) await Parties.RegisterAsync(p, p.ToUpperInvariant(), "EUR");
    }

    public Task<SettlementResult> Settle(string reference, decimal payment, params SplitLeg[] legs)
        => Settlement.SettleAsync(new SettlementRequest { Reference = reference, Payment = Eur(payment), Legs = legs });

    public async Task<decimal> Balance(string code) => (await Ledger.GetBalanceAsync(code)).Balance.Amount;

    public ValueTask DisposeAsync() => Sp.DisposeAsync();
}

public class LedgerTests
{
    private static async Task Chart(Env env)
    {
        await env.Ledger.GetOrCreateAccountAsync("cash", "Cash", AccountType.Asset, "EUR");
        await env.Ledger.GetOrCreateAccountAsync("owed", "Owed", AccountType.Liability, "EUR");
        await env.Ledger.GetOrCreateAccountAsync("sales", "Sales", AccountType.Revenue, "EUR");
        await env.Ledger.GetOrCreateAccountAsync("usd-cash", "USD cash", AccountType.Asset, "USD");
        await env.Ledger.GetOrCreateAccountAsync("usd-sales", "USD sales", AccountType.Revenue, "USD");
    }

    private static PostRequest Sale(string reference, decimal amount) => new()
    {
        Reference = reference, Description = "sale",
        Entries = [new("cash", EntryDirection.Debit, Env.Eur(amount)), new("sales", EntryDirection.Credit, Env.Eur(amount))],
    };

    [Fact]
    public async Task Balanced_transactions_post_and_balances_follow_each_accounts_natural_side()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        await Chart(env);
        var tx = await env.Ledger.PostAsync(Sale("s1", 100));

        Assert.Equal(2, tx.Entries.Count);
        Assert.Equal(100, await env.Balance("cash"));      // asset: debit-normal
        Assert.Equal(100, await env.Balance("sales"));     // revenue: credit-normal
        var cash = await env.Ledger.GetBalanceAsync("cash");
        Assert.Equal((Env.Eur(100), Env.Eur(0)), (cash.Debits, cash.Credits));

        await env.Ledger.PostAsync(new PostRequest { Reference = "refund", Description = "r", Entries = [new("sales", EntryDirection.Debit, Env.Eur(30)), new("cash", EntryDirection.Credit, Env.Eur(30))] });
        Assert.Equal(70, await env.Balance("cash"));
        Assert.Equal(70, await env.Balance("sales"));
        Assert.True((await env.Ledger.GetTrialBalanceAsync()).IsBalanced);
    }

    [Fact]
    public async Task Unbalanced_or_malformed_transactions_are_rejected()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        await Chart(env);

        Task<LedgerTransaction> Post(params EntryRequest[] e) => env.Ledger.PostAsync(new PostRequest { Reference = Guid.NewGuid().ToString(), Description = "x", Entries = e });
        await Assert.ThrowsAsync<UnbalancedTransactionException>(() => Post(new EntryRequest("cash", EntryDirection.Debit, Env.Eur(10)), new EntryRequest("sales", EntryDirection.Credit, Env.Eur(9.99m))));
        await Assert.ThrowsAsync<UnbalancedTransactionException>(() => Post(new EntryRequest("cash", EntryDirection.Debit, Env.Eur(10))));                       // one entry
        await Assert.ThrowsAsync<UnbalancedTransactionException>(() => Post(new EntryRequest("cash", EntryDirection.Debit, Env.Eur(0)), new EntryRequest("sales", EntryDirection.Credit, Env.Eur(0))));
        await Assert.ThrowsAsync<UnbalancedTransactionException>(() => Post(new EntryRequest("cash", EntryDirection.Debit, Env.Eur(-5)), new EntryRequest("sales", EntryDirection.Credit, Env.Eur(-5))));
        await Assert.ThrowsAsync<UnbalancedTransactionException>(() => Post(new EntryRequest("cash", EntryDirection.Debit, Env.Usd(10)), new EntryRequest("sales", EntryDirection.Credit, Env.Usd(10)))); // USD into EUR accounts
        await Assert.ThrowsAsync<UnbalancedTransactionException>(() => Post(new EntryRequest("cash", EntryDirection.Debit, Env.Eur(10)), new EntryRequest("usd-sales", EntryDirection.Credit, Env.Usd(10)))); // no implicit FX
        await Assert.ThrowsAsync<AccountNotFoundException>(() => Post(new EntryRequest("cash", EntryDirection.Debit, Env.Eur(1)), new EntryRequest("ghost", EntryDirection.Credit, Env.Eur(1))));
        Assert.Equal(0, await env.Balance("cash"));
    }

    [Fact]
    public async Task Each_currency_must_balance_on_its_own_within_one_transaction()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        await Chart(env);
        var tx = await env.Ledger.PostAsync(new PostRequest
        {
            Reference = "multi", Description = "two currencies",
            Entries = [new("cash", EntryDirection.Debit, Env.Eur(10)), new("sales", EntryDirection.Credit, Env.Eur(10)), new("usd-cash", EntryDirection.Debit, Env.Usd(20)), new("usd-sales", EntryDirection.Credit, Env.Usd(20))],
        });
        Assert.Equal(4, tx.Entries.Count);
        var tb = await env.Ledger.GetTrialBalanceAsync();
        Assert.True(tb.IsBalanced);
        Assert.Equal((Env.Eur(10), Env.Usd(20)), (tb.DebitsByCurrency["EUR"], tb.DebitsByCurrency["USD"]));
    }

    [Fact]
    public async Task Posting_is_idempotent_by_reference_and_conflicting_reuse_is_refused()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        await Chart(env);
        var first = await env.Ledger.PostAsync(Sale("s1", 100));
        var again = await env.Ledger.PostAsync(Sale("s1", 100));
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(100, await env.Balance("cash"));                                  // posted once
        await Assert.ThrowsAsync<ReferenceConflictException>(() => env.Ledger.PostAsync(Sale("s1", 101)));
    }

    [Fact]
    public async Task Reversal_mirrors_the_entries_once_and_restores_balances()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        await Chart(env);
        await env.Ledger.PostAsync(Sale("s1", 100));

        var rev = await env.Ledger.ReverseAsync("s1", "customer cancelled");
        Assert.Equal(("reversal", "reversal:s1"), (rev.Kind, rev.Reference));
        Assert.NotNull(rev.ReversesId);
        Assert.Equal(0, await env.Balance("cash"));
        Assert.Equal(0, await env.Balance("sales"));
        Assert.Equal(rev.Id, (await env.Ledger.ReverseAsync("s1", "again")).Id);        // idempotent
        await Assert.ThrowsAsync<InvalidStateException>(() => env.Ledger.ReverseAsync("reversal:s1", "undo the undo"));
        await Assert.ThrowsAsync<NotFoundException>(() => env.Ledger.ReverseAsync("nope", "x"));
        Assert.True((await env.Ledger.GetTrialBalanceAsync()).IsBalanced);
    }

    [Fact]
    public async Task Posted_transactions_and_entries_can_never_be_changed_or_deleted()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        await Chart(env);
        await env.Ledger.PostAsync(Sale("s1", 100));

        await using (var db = env.Db.CreateTenant())
        {
            (await db.Entries.FirstAsync()).Amount = 1;
            await Assert.ThrowsAsync<SettleException>(() => db.SaveChangesAsync());
        }
        await using (var db = env.Db.CreateTenant())
        {
            db.Transactions.Remove(await db.Transactions.FirstAsync());
            await Assert.ThrowsAsync<SettleException>(() => db.SaveChangesAsync());
        }
        Assert.Equal(100, await env.Balance("cash"));
    }

    [Fact]
    public async Task Accounts_are_tenant_scoped_and_agree_on_type_and_currency()
    {
        await using var env = new Env();
        using (env.Tenants.Use("acme")) { await Chart(env); await env.Ledger.PostAsync(Sale("s1", 100)); }
        using (env.Tenants.Use("globex"))
        {
            Assert.Null(await env.Ledger.GetAccountAsync("cash"));
            await Assert.ThrowsAsync<AccountNotFoundException>(() => env.Ledger.GetBalanceAsync("cash"));
            await env.Ledger.GetOrCreateAccountAsync("cash", "Cash", AccountType.Asset, "EUR");
            Assert.Equal(0, await env.Balance("cash"));
            Assert.Null(await env.Ledger.GetTransactionAsync("s1"));
        }
        using (env.Tenants.Use("acme"))
        {
            await Assert.ThrowsAsync<SettleException>(() => env.Ledger.GetOrCreateAccountAsync("cash", "Cash", AccountType.Liability, "EUR"));
            await Assert.ThrowsAsync<SettleException>(() => env.Ledger.GetOrCreateAccountAsync("cash", "Cash", AccountType.Asset, "USD"));
            Assert.Equal(100, await env.Balance("cash"));
        }
        await Assert.ThrowsAsync<TenantContextMissingException>(() => env.Ledger.GetBalanceAsync("cash"));
    }

    [Fact]
    public async Task Balances_can_be_asked_as_of_a_time_and_entries_listed_in_pages()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        await Chart(env);
        var t0 = env.Time.Now;
        for (var i = 1; i <= 5; i++) { await env.Ledger.PostAsync(Sale($"s{i}", 10)); env.Time.Advance(TimeSpan.FromHours(1)); }

        Assert.Equal(30, (await env.Ledger.GetBalanceAsync("cash", t0.AddHours(2).AddMinutes(30))).Balance.Amount);
        Assert.Equal(50, await env.Balance("cash"));
        var page = await env.Ledger.ListEntriesAsync("cash", skip: 1, take: 2);
        Assert.Equal([t0.AddHours(1), t0.AddHours(2)], page.Select(e => e.PostedAt));
        Assert.Equal(2, (await env.Ledger.ListEntriesAsync("cash", from: t0.AddHours(3))).Count);
    }

    [Fact]
    public async Task Concurrent_postings_all_land_and_the_books_stay_balanced()
    {
        await using var env = new Env();
        using (env.Tenants.Use("acme")) await Chart(env);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            using var _ = env.Tenants.Use("acme");
            await env.Ledger.PostAsync(Sale($"c{i}", 5));
        })));
        using var __ = env.Tenants.Use("acme");
        Assert.Equal(100, await env.Balance("cash"));
        Assert.True((await env.Ledger.GetTrialBalanceAsync()).IsBalanced);
    }
}

public class SettlementTests
{
    [Fact]
    public async Task Fee_and_remainder_split_posts_to_the_ledger_and_records_the_sellers_share_with_the_provider()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme"); await env.SeedParties();
        var result = await env.Settle("order-1", 100, new SplitLeg("platform", SplitKind.Percent, 10), new SplitLeg("alice", SplitKind.Remainder));

        Assert.Equal([("platform", Env.Eur(10)), ("alice", Env.Eur(90))], result.Legs.Select(l => (l.PartyId, l.Amount)));
        Assert.Equal(100, await env.Balance(AccountCodes.Clearing("EUR")));       // funds held at the provider
        Assert.Equal(10, await env.Balance(AccountCodes.Fees("EUR")));            // platform revenue
        Assert.Equal(90, await env.Balance(AccountCodes.Payable("alice", "EUR")));
        Assert.Equal(0, await env.Balance(AccountCodes.Payable("bob", "EUR")));
        Assert.True((await env.Ledger.GetTrialBalanceAsync()).IsBalanced);

        var alice = await env.Parties.GetAsync("alice");
        Assert.Equal(Env.Eur(90), await env.Provider.GetLedgerBalanceAsync(alice!.ProviderAccountRef, "EUR"));
    }

    [Fact]
    public async Task Marketplace_split_with_fixed_percent_and_remainder_legs()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme"); await env.SeedParties();
        var r = await env.Settle("order-2", 200, new SplitLeg("platform", SplitKind.Fixed, 5), new SplitLeg("alice", SplitKind.Percent, 60), new SplitLeg("bob", SplitKind.Remainder));
        Assert.Equal([("platform", 5m), ("alice", 120m), ("bob", 75m)], r.Legs.Select(l => (l.PartyId, l.Amount.Amount)));
    }

    [Fact]
    public async Task Splits_are_exact_to_the_cent_for_any_amount_and_ratio()
    {
        var rnd = new Random(42);
        for (var i = 0; i < 400; i++)
        {
            var payment = Money.FromMinor(rnd.Next(1, 10_000_000), "EUR");
            var pcts = new[] { rnd.Next(0, 34), rnd.Next(0, 34), rnd.Next(0, 33) }.Select(p => p + (decimal)rnd.Next(0, 100) / 100m).ToArray();
            var legs = new[] { new SplitLeg("platform", SplitKind.Percent, pcts[0]), new SplitLeg("alice", SplitKind.Percent, pcts[1]), new SplitLeg("bob", SplitKind.Percent, pcts[2]), new SplitLeg("carol", SplitKind.Remainder) };
            var amounts = SettlementService.Compute(new SettlementRequest { Reference = "r", Payment = payment, Legs = legs });
            Assert.Equal(payment, Money.Sum(amounts.Select(a => a.Amount), "EUR"));   // nothing created, nothing lost
            Assert.All(amounts, a => Assert.Equal(a.Amount, a.Amount.Round()));       // whole minor units
        }
    }

    [Fact]
    public async Task Invalid_splits_are_rejected_before_anything_is_posted()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme"); await env.SeedParties();
        await Assert.ThrowsAsync<SplitException>(() => env.Settle("a", 100, new SplitLeg("alice", SplitKind.Percent, 60), new SplitLeg("bob", SplitKind.Percent, 50)));       // > 100%
        await Assert.ThrowsAsync<SplitException>(() => env.Settle("b", 100, new SplitLeg("alice", SplitKind.Remainder), new SplitLeg("bob", SplitKind.Remainder)));           // two remainders
        await Assert.ThrowsAsync<SplitException>(() => env.Settle("c", 100, new SplitLeg("alice", SplitKind.Percent, 50)));                                                  // 50 left unassigned
        await Assert.ThrowsAsync<SplitException>(() => env.Settle("d", 100, new SplitLeg("alice", SplitKind.Fixed, 120), new SplitLeg("bob", SplitKind.Remainder)));           // fixed > payment
        await Assert.ThrowsAsync<SplitException>(() => env.Settle("e", 100, new SplitLeg("alice", SplitKind.Fixed, -1), new SplitLeg("bob", SplitKind.Remainder)));
        await Assert.ThrowsAsync<SplitException>(() => env.Settle("f", 0));
        await Assert.ThrowsAsync<SplitException>(() => env.Settlement.SettleAsync(new SettlementRequest { Reference = "g", Payment = Env.Eur(10.005m), Legs = [new("alice", SplitKind.Remainder)] }));
        await Assert.ThrowsAsync<NotFoundException>(() => env.Settle("h", 100, new SplitLeg("ghost", SplitKind.Remainder)));
        await Assert.ThrowsAsync<SplitException>(() => env.Settlement.SettleAsync(new SettlementRequest { Reference = "i", Payment = Env.Usd(10), Legs = [new("alice", SplitKind.Remainder)] })); // alice is a EUR party
        Assert.Null(await env.Ledger.GetTransactionAsync("settle:a"));
        Assert.True((await env.Ledger.GetTrialBalanceAsync()).IsBalanced);
    }

    [Fact]
    public async Task Settling_the_same_reference_again_changes_nothing()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme"); await env.SeedParties();
        var a = await env.Settle("order-1", 100, new SplitLeg("alice", SplitKind.Remainder));
        var b = await env.Settle("order-1", 100, new SplitLeg("alice", SplitKind.Remainder));
        Assert.Equal(a.Transaction.Id, b.Transaction.Id);
        Assert.Equal(100, await env.Balance(AccountCodes.Payable("alice", "EUR")));
        var alice = await env.Parties.GetAsync("alice");
        Assert.Equal(Env.Eur(100), await env.Provider.GetLedgerBalanceAsync(alice!.ProviderAccountRef, "EUR"));   // provider recorded once too
        await Assert.ThrowsAsync<ReferenceConflictException>(() => env.Settle("order-1", 100, new SplitLeg("bob", SplitKind.Remainder)));
    }

    [Fact]
    public async Task Provider_failure_reverses_the_posting_and_the_reference_cannot_be_reused()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme"); await env.SeedParties();
        env.Provider.FailOn = op => op == "RecordTransaction" ? new InvalidOperationException("provider down") : null;

        await Assert.ThrowsAsync<ProviderException>(() => env.Settle("order-9", 100, new SplitLeg("alice", SplitKind.Remainder)));
        Assert.Equal(0, await env.Balance(AccountCodes.Payable("alice", "EUR")));                 // compensated
        Assert.Equal(0, await env.Balance(AccountCodes.Clearing("EUR")));
        Assert.NotNull(await env.Ledger.GetTransactionAsync("reversal:settle:order-9"));          // the audit trail shows both
        await Assert.ThrowsAsync<InvalidStateException>(() => env.Settle("order-9", 100, new SplitLeg("alice", SplitKind.Remainder)));

        env.Provider.FailOn = null;
        await env.Settle("order-9b", 100, new SplitLeg("alice", SplitKind.Remainder));
        Assert.Equal(100, await env.Balance(AccountCodes.Payable("alice", "EUR")));
    }

    [Fact]
    public async Task Refund_reverses_ledger_and_provider_unless_the_seller_was_already_paid_out()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme"); await env.SeedParties();
        await env.Settle("order-1", 100, new SplitLeg("platform", SplitKind.Percent, 10), new SplitLeg("alice", SplitKind.Remainder));
        var alice = await env.Parties.GetAsync("alice");

        await env.Settlement.RefundAsync("order-1", "customer returned goods");
        Assert.Equal(0, await env.Balance(AccountCodes.Payable("alice", "EUR")));
        Assert.Equal(0, await env.Balance(AccountCodes.Fees("EUR")));
        Assert.Equal(0, await env.Balance(AccountCodes.Clearing("EUR")));
        Assert.Equal(Env.Eur(0), await env.Provider.GetLedgerBalanceAsync(alice!.ProviderAccountRef, "EUR"));

        await env.Settle("order-2", 100, new SplitLeg("alice", SplitKind.Remainder));
        var dest = await env.Destinations.RegisterAsync("alice", "iban", "Main", "DE89370400440532013000");
        await env.Payouts.RequestAsync(new PayoutRequest { Reference = "po-1", PartyId = "alice", Amount = Env.Eur(60), DestinationId = dest.Id });
        await Assert.ThrowsAsync<InsufficientFundsException>(() => env.Settlement.RefundAsync("order-2", "too late"));   // 60 of the 100 already left
        await Assert.ThrowsAsync<NotFoundException>(() => env.Settlement.RefundAsync("nope", "x"));
    }
}

public class PayoutTests
{
    /// <summary>Seeds alice with <paramref name="funds"/> and one destination. The caller must already be inside the "acme" tenant scope.</summary>
    private static async Task<PayoutDestination> Fund(Env env, decimal funds = 100)
    {
        await env.SeedParties();
        await env.Settle("order-1", funds, new SplitLeg("alice", SplitKind.Remainder));
        return await env.Destinations.RegisterAsync("alice", "iban", "Main account", "DE89370400440532013000");
    }

    private static PayoutRequest Req(string reference, decimal amount, Guid dest, string party = "alice") => new() { Reference = reference, PartyId = party, Amount = Env.Eur(amount), DestinationId = dest };

    [Fact]
    public async Task Destination_details_live_only_in_keep_and_are_read_by_the_provider_at_the_moment_of_use()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env);

        Assert.StartsWith("settle/acme/alice/dest/", dest.KeepRef);
        await using (var db = env.Db.CreateTenant())
        {
            var row = await db.Destinations.SingleAsync();
            Assert.DoesNotContain("DE89", string.Join("|", row.Kind, row.Label, row.KeepRef));     // nothing sensitive in Settle's own data
        }
        Assert.Equal("DE89370400440532013000", (await env.Sp.GetRequiredService<ISecretVault>().GetAsync("settle", dest.KeepRef)).AsString());
        await Assert.ThrowsAsync<SecretAccessDeniedException>(() => env.Sp.GetRequiredService<ISecretVault>().GetAsync("intruder", dest.KeepRef));

        await env.Payouts.RequestAsync(Req("po-1", 40, dest.Id));
        Assert.Equal(["DE89370400440532013000"], env.Provider.RevealedDestinations);
    }

    [Fact]
    public async Task Requesting_a_payout_reserves_funds_then_paid_settles_against_the_clearing_balance()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env, 100);

        var po = await env.Payouts.RequestAsync(Req("po-1", 70, dest.Id));
        Assert.Equal(PayoutStatus.Initiated, po.Status);
        Assert.NotNull(po.ProviderRef);
        Assert.Equal(30, await env.Balance(AccountCodes.Payable("alice", "EUR")));          // reserved immediately
        Assert.Equal(70, await env.Balance(AccountCodes.PayoutsPending("EUR")));
        Assert.Equal(100, await env.Balance(AccountCodes.Clearing("EUR")));                  // cash hasn't left yet

        var paid = await env.Payouts.MarkPaidAsync("po-1");
        Assert.Equal(PayoutStatus.Paid, paid.Status);
        Assert.Equal(0, await env.Balance(AccountCodes.PayoutsPending("EUR")));
        Assert.Equal(30, await env.Balance(AccountCodes.Clearing("EUR")));                   // 100 received − 70 paid out = what we still hold for alice
        Assert.Equal(PayoutStatus.Paid, (await env.Payouts.MarkPaidAsync("po-1")).Status);   // idempotent
        Assert.Equal(30, await env.Balance(AccountCodes.Clearing("EUR")));
        Assert.True((await env.Ledger.GetTrialBalanceAsync()).IsBalanced);
        Assert.Equal(["po-1"], (await env.Payouts.ListAsync("alice")).Select(p => p.Reference));
    }

    [Fact]
    public async Task Payouts_cannot_exceed_the_available_balance_including_earlier_reservations()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env, 100);

        await env.Payouts.RequestAsync(Req("po-1", 80, dest.Id));
        await Assert.ThrowsAsync<InsufficientFundsException>(() => env.Payouts.RequestAsync(Req("po-2", 30, dest.Id)));
        Assert.Null(await env.Payouts.GetAsync("po-2"));
        Assert.Equal(20, await env.Balance(AccountCodes.Payable("alice", "EUR")));
        await env.Payouts.RequestAsync(Req("po-3", 20, dest.Id));                            // exactly what's left is fine
        Assert.Equal(0, await env.Balance(AccountCodes.Payable("alice", "EUR")));
    }

    [Fact]
    public async Task Provider_failure_at_initiation_returns_the_money_and_marks_the_payout_failed()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env, 100);
        env.Provider.FailOn = op => op == "InitiatePayout" ? new InvalidOperationException("bank unreachable") : null;

        await Assert.ThrowsAsync<ProviderException>(() => env.Payouts.RequestAsync(Req("po-1", 60, dest.Id)));

        Assert.Equal(100, await env.Balance(AccountCodes.Payable("alice", "EUR")));         // restored
        Assert.Equal(0, await env.Balance(AccountCodes.PayoutsPending("EUR")));
        var po = (await env.Payouts.GetAsync("po-1"))!;
        Assert.Equal(PayoutStatus.Failed, po.Status);
        Assert.Contains("bank unreachable", po.Error);
        env.Provider.FailOn = null;
        Assert.Equal(PayoutStatus.Initiated, (await env.Payouts.RequestAsync(Req("po-2", 60, dest.Id))).Status);   // a fresh reference works
    }

    [Fact]
    public async Task Failure_reported_later_by_the_provider_releases_the_reservation_exactly_once()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env, 100);
        await env.Payouts.RequestAsync(Req("po-1", 60, dest.Id));

        var failed = await env.Payouts.MarkFailedAsync("po-1", "account closed");
        Assert.Equal((PayoutStatus.Failed, "account closed"), (failed.Status, failed.Error));
        Assert.Equal(100, await env.Balance(AccountCodes.Payable("alice", "EUR")));
        Assert.Equal(PayoutStatus.Failed, (await env.Payouts.MarkFailedAsync("po-1", "again")).Status);          // idempotent
        Assert.Equal(100, await env.Balance(AccountCodes.Payable("alice", "EUR")));                                // not restored twice
        await Assert.ThrowsAsync<InvalidStateException>(() => env.Payouts.MarkPaidAsync("po-1"));
        await Assert.ThrowsAsync<NotFoundException>(() => env.Payouts.MarkPaidAsync("nope"));
    }

    [Fact]
    public async Task A_paid_payout_cannot_be_failed_and_immediate_provider_outcomes_are_applied()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env, 100);
        await env.Payouts.RequestAsync(Req("po-1", 10, dest.Id));
        await env.Payouts.MarkPaidAsync("po-1");
        await Assert.ThrowsAsync<InvalidStateException>(() => env.Payouts.MarkFailedAsync("po-1", "x"));

        env.Provider.NewPayoutState = ProviderPayoutState.Paid;
        Assert.Equal(PayoutStatus.Paid, (await env.Payouts.RequestAsync(Req("po-2", 10, dest.Id))).Status);       // instant provider
        env.Provider.NewPayoutState = ProviderPayoutState.Failed;
        var bad = await env.Payouts.RequestAsync(Req("po-3", 10, dest.Id));
        Assert.Equal(PayoutStatus.Failed, bad.Status);
        Assert.Equal(80, await env.Balance(AccountCodes.Payable("alice", "EUR")));                                 // only po-1 and po-2 are gone
    }

    [Fact]
    public async Task Requests_are_idempotent_by_reference_and_conflicting_reuse_is_refused()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env, 100);
        var a = await env.Payouts.RequestAsync(Req("po-1", 40, dest.Id));
        var b = await env.Payouts.RequestAsync(Req("po-1", 40, dest.Id));
        Assert.Equal(a.Id, b.Id);
        Assert.Equal(60, await env.Balance(AccountCodes.Payable("alice", "EUR")));           // reserved once
        Assert.Single(env.Provider.Payouts);
        await Assert.ThrowsAsync<ReferenceConflictException>(() => env.Payouts.RequestAsync(Req("po-1", 41, dest.Id)));
    }

    [Fact]
    public async Task Validation_of_party_destination_currency_and_amount()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env, 100);
        await env.Parties.RegisterAsync("bob", "Bob", "EUR");
        await Assert.ThrowsAsync<NotFoundException>(() => env.Payouts.RequestAsync(Req("a", 10, dest.Id, party: "bob")));     // alice's destination
        await Assert.ThrowsAsync<NotFoundException>(() => env.Payouts.RequestAsync(Req("b", 10, dest.Id, party: "ghost")));
        await Assert.ThrowsAsync<SettleException>(() => env.Payouts.RequestAsync(new PayoutRequest { Reference = "c", PartyId = "alice", Amount = Env.Usd(10), DestinationId = dest.Id }));
        await Assert.ThrowsAsync<SettleException>(() => env.Payouts.RequestAsync(Req("d", 0, dest.Id)));
        await Assert.ThrowsAsync<SettleException>(() => env.Payouts.RequestAsync(Req("e", 10.005m, dest.Id)));
        Assert.Equal(100, await env.Balance(AccountCodes.Payable("alice", "EUR")));
    }

    [Fact]
    public async Task Destinations_cannot_be_deleted_mid_payout_and_deletion_revokes_the_secret()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env, 100);
        await env.Payouts.RequestAsync(Req("po-1", 10, dest.Id));
        await Assert.ThrowsAsync<InvalidStateException>(() => env.Destinations.DeleteAsync(dest.Id));

        await env.Payouts.MarkPaidAsync("po-1");
        await env.Destinations.DeleteAsync(dest.Id);
        Assert.Empty(await env.Destinations.ListAsync("alice"));
        await Assert.ThrowsAsync<SecretAccessDeniedException>(() => env.Sp.GetRequiredService<ISecretVault>().GetAsync("settle", dest.KeepRef)); // secret revoked in Keep
        await Assert.ThrowsAsync<NotFoundException>(() => env.Destinations.DeleteAsync(dest.Id));
    }

    [Fact]
    public async Task Payouts_stuck_between_reservation_and_provider_call_are_resumed()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env, 100);
        env.Provider.FailOn = op => op == "InitiatePayout" ? new OperationCanceledException("process killed") : null;   // simulates a crash: not compensated
        await Assert.ThrowsAsync<OperationCanceledException>(() => env.Payouts.RequestAsync(Req("po-1", 25, dest.Id)));
        Assert.Equal(PayoutStatus.Requested, (await env.Payouts.GetAsync("po-1"))!.Status);
        Assert.Equal(75, await env.Balance(AccountCodes.Payable("alice", "EUR")));           // reserved, so the customer can't double-spend meanwhile

        env.Provider.FailOn = null;
        Assert.Equal(1, await env.Payouts.ResumeRequestedAsync());
        Assert.Equal(PayoutStatus.Initiated, (await env.Payouts.GetAsync("po-1"))!.Status);
        Assert.Single(env.Provider.Payouts);
        Assert.Equal(0, await env.Payouts.ResumeRequestedAsync());
    }

    [Fact]
    public async Task Reconciliation_compares_the_ledger_with_the_providers_own_balance()
    {
        var env = new Env(); await using var _e = env; using var _s = env.Tenants.Use("acme"); var dest = await Fund(env, 100);
        await env.Payouts.RequestAsync(Req("po-1", 40, dest.Id));

        var ok = await env.Reconciliation.ReconcilePartyAsync("alice");
        Assert.Equal((Env.Eur(60), Env.Eur(60), true), (ok.Ledger, ok.Provider, ok.Matched));

        var alice = await env.Parties.GetAsync("alice");
        env.Provider.Adjust(alice!.ProviderAccountRef, Env.Eur(-5));                         // the provider quietly deducted something
        var off = await env.Reconciliation.ReconcilePartyAsync("alice");
        Assert.False(off.Matched);
        Assert.Equal(Env.Eur(5), off.Difference);
        await Assert.ThrowsAsync<NotFoundException>(() => env.Reconciliation.ReconcilePartyAsync("ghost"));
    }

    [Fact]
    public async Task Everything_is_tenant_isolated()
    {
        var env = new Env(); await using var _e = env;
        Guid destId;
        using (env.Tenants.Use("acme"))
        {
            var dest = await Fund(env, 100);
            destId = dest.Id;
            await env.Payouts.RequestAsync(Req("po-1", 10, dest.Id));
        }
        using (env.Tenants.Use("globex"))
        {
            Assert.Null(await env.Payouts.GetAsync("po-1"));
            Assert.Empty(await env.Parties.ListAsync());
            await Assert.ThrowsAsync<NotFoundException>(() => env.Payouts.MarkPaidAsync("po-1"));
            await Assert.ThrowsAsync<NotFoundException>(() => env.Destinations.DeleteAsync(destId));
        }
    }

    [Fact]
    public async Task Party_registration_is_idempotent_validated_and_creates_provider_and_ledger_accounts()
    {
        await using var env = new Env();
        using var _ = env.Tenants.Use("acme");
        var a = await env.Parties.RegisterAsync("alice", "Alice", "eur");
        var b = await env.Parties.RegisterAsync("alice", "Alice", "EUR");
        Assert.Equal(a.ProviderAccountRef, b.ProviderAccountRef);
        Assert.NotNull(await env.Ledger.GetAccountAsync(AccountCodes.Payable("alice", "EUR")));
        await Assert.ThrowsAsync<SettleException>(() => env.Parties.RegisterAsync("alice", "Alice", "USD"));
        await Assert.ThrowsAsync<ArgumentException>(() => env.Parties.RegisterAsync("platform", "x", "EUR"));
        await Assert.ThrowsAsync<ArgumentException>(() => env.Parties.RegisterAsync("bad id!", "x", "EUR"));
        await Assert.ThrowsAsync<UnknownCurrencyException>(() => env.Parties.RegisterAsync("carol", "x", "ZZZ"));
    }

    [Fact]
    public void Schema_script_is_rls_protected_and_the_ledger_is_append_only()
    {
        var options = new DbContextOptionsBuilder<SettleDb>().UseNpgsql("Host=localhost;Database=x").Options;
        using var db = new SettleDb(options, new FixedTenantContext("t"));
        var script = db.GenerateSchemaScript();
        foreach (var t in new[] { "settle_accounts", "settle_transactions", "settle_entries", "settle_parties", "settle_destinations", "settle_payouts" })
            Assert.Contains($"ALTER TABLE \"public\".\"{t}\" FORCE ROW LEVEL SECURITY", script);
        Assert.Contains("BEFORE UPDATE OR DELETE ON settle_entries", script);
        Assert.Contains("BEFORE UPDATE OR DELETE ON settle_transactions", script);
    }
}
