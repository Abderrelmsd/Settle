using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Bedrock;
using Settle.Cards;
using Settle.Cards.Stripe;
using Settle.Data;

namespace Settle;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the ledger, settlement, payouts, parties, destinations and reconciliation. Requires Coin (money type), Keep (payout secrets), Bedrock, and an
    /// <see cref="ISettlementProvider"/> — Settle ships only the interface and <see cref="InMemorySettlementProvider"/>; wire a real adapter per product.
    /// </summary>
    public static IServiceCollection AddSettle(this IServiceCollection services, Action<SettleOptions>? configure = null)
    {
        var o = services.AddOptions<SettleOptions>();
        if (configure is not null) o.Configure(configure);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<LedgerService>();
        services.TryAddSingleton<ILedger>(sp => sp.GetRequiredService<LedgerService>());
        services.TryAddSingleton<IParties, PartyService>();
        services.TryAddSingleton<PayoutDestinationService>();
        services.TryAddSingleton<IPayoutDestinations>(sp => sp.GetRequiredService<PayoutDestinationService>());
        services.TryAddSingleton<ISettlementService, SettlementService>();
        services.TryAddSingleton<IPayouts, PayoutService>();
        services.TryAddSingleton<IReconciliation, ReconciliationService>();
        return services;
    }

    /// <summary>The in-memory provider double for development and tests. Refused outside the Development environment unless <see cref="SettleOptions.AllowInMemoryProvider"/> is set.</summary>
    public static IServiceCollection AddSettleInMemoryProvider(this IServiceCollection services)
    {
        services.TryAddSingleton(sp =>
        {
            InMemoryGuard.Check(sp, sp.GetService<IOptions<SettleOptions>>()?.Value.AllowInMemoryProvider ?? false);
            return new InMemorySettlementProvider();
        });
        services.TryAddSingleton<ISettlementProvider>(sp => sp.GetRequiredService<InMemorySettlementProvider>());
        return services;
    }

    /// <summary>Card payments on the in-memory double (development and tests): <see cref="InMemoryCardPayments"/> as <see cref="ICardPayments"/>. Refused outside the Development environment unless <see cref="SettleOptions.AllowInMemoryProvider"/> is set.</summary>
    public static IServiceCollection AddSettleInMemoryCards(this IServiceCollection services)
    {
        services.TryAddSingleton(sp =>
        {
            InMemoryGuard.Check(sp, sp.GetService<IOptions<SettleOptions>>()?.Value.AllowInMemoryProvider ?? false);
            return new InMemoryCardPayments();
        });
        services.TryAddSingleton<ICardPayments>(sp => sp.GetRequiredService<InMemoryCardPayments>());
        return services;
    }

    /// <summary>Card payments on Stripe (<see cref="StripeCardPayments"/>): the platform's secret key and webhook secrets in <see cref="StripeOptions"/>.</summary>
    public static IServiceCollection AddSettleStripeCards(this IServiceCollection services, Action<StripeOptions> configure)
    {
        services.AddOptions<StripeOptions>().Configure(configure);
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient<ICardPayments, StripeCardPayments>(client => client.Timeout = TimeSpan.FromSeconds(30));
        return services;
    }

    /// <summary>Ledger/party/payout storage in Postgres through Bedrock (RLS + append-only triggers on ledger tables).</summary>
    public static IServiceCollection AddSettleBedrockData(this IServiceCollection services)
    {
        services.AddBedrockDbContext<SettleDb>(o => o.AddInterceptors(new LedgerImmutabilityInterceptor()));
        services.TryAddSingleton<ISettleDbFactory, BedrockSettleDbFactory>();
        return services;
    }
}
