using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Coin;
using Settle.Cards;
using Settle.Testing;

namespace Settle.Tests;

public class ProviderGuardTests
{
    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static ServiceProvider Build(string? environment, Action<SettleOptions>? configure = null)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSettle(configure);
        s.AddSettleInMemoryProvider();
        if (environment is not null) s.AddSingleton<IHostEnvironment>(new FakeEnvironment(environment));
        return s.BuildServiceProvider();
    }

    [Fact]
    public void In_memory_provider_is_refused_in_production() =>
        Assert.Throws<InvalidOperationException>(() => Build("Production").GetRequiredService<ISettlementProvider>());

    [Fact]
    public void In_memory_provider_is_allowed_in_development() =>
        Assert.IsType<InMemorySettlementProvider>(Build("Development").GetRequiredService<ISettlementProvider>());

    [Fact]
    public void In_memory_provider_is_allowed_in_production_when_opted_in() =>
        Assert.IsType<InMemorySettlementProvider>(Build("Production", o => o.AllowInMemoryProvider = true).GetRequiredService<ISettlementProvider>());

    [Fact]
    public void In_memory_provider_is_allowed_without_a_host() =>
        Assert.IsType<InMemorySettlementProvider>(Build(null).GetRequiredService<ISettlementProvider>());

    [Fact]
    public void In_memory_cards_are_refused_in_production()
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSettle();
        s.AddSettleInMemoryCards();
        s.AddSingleton<IHostEnvironment>(new FakeEnvironment("Production"));
        using var sp = s.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<ICardPayments>());
    }

    [Fact]
    public void In_memory_cards_are_allowed_in_development()
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSettle();
        s.AddSettleInMemoryCards();
        s.AddSingleton<IHostEnvironment>(new FakeEnvironment("Development"));
        using var sp = s.BuildServiceProvider();
        Assert.IsType<InMemoryCardPayments>(sp.GetRequiredService<ICardPayments>());
    }

    [Fact]
    public void The_double_and_the_interface_are_the_same_instance()
    {
        using var sp = Build("Development");
        Assert.Same(sp.GetRequiredService<InMemorySettlementProvider>(), sp.GetRequiredService<ISettlementProvider>());
    }
}

public class SettlementProviderContractTests
{
    [Fact]
    public Task In_memory_provider_satisfies_the_contract() => SettlementProviderContract.VerifyAsync(() => _shared);

    private static readonly InMemorySettlementProvider _shared = new();

    [Fact]
    public async Task A_provider_that_double_counts_a_reference_fails_the_contract()
    {
        var ex = await Assert.ThrowsAsync<ContractViolationException>(() => SettlementProviderContract.VerifyAsync(() => new DoubleCounts()));
        Assert.Contains("twice", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DoubleCounts : ISettlementProvider
    {
        private readonly InMemorySettlementProvider _inner = new();
        public string Name => _inner.Name;
        public Task<ProviderAccount> CreateAccountAsync(CreateAccountRequest r, CancellationToken ct = default) => _inner.CreateAccountAsync(r, ct);
        public async Task<ProviderTransaction> RecordTransactionAsync(RecordTransactionRequest r, CancellationToken ct = default) =>
            await _inner.RecordTransactionAsync(r with { Reference = r.Reference + Guid.NewGuid().ToString("N") }, ct) with { Reference = r.Reference };
        public Task<ProviderPayout> InitiatePayoutAsync(InitiatePayoutRequest r, CancellationToken ct = default) => _inner.InitiatePayoutAsync(r, ct);
        public Task<Money> GetLedgerBalanceAsync(string accountRef, string currency, CancellationToken ct = default) => _inner.GetLedgerBalanceAsync(accountRef, currency, ct);
    }
}
