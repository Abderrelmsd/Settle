using Microsoft.Extensions.Hosting;

namespace Settle;

internal static class InMemoryGuard
{
    /// <summary>
    /// Refuses the in-memory provider when the app runs in a host whose environment is not Development, unless explicitly allowed.
    /// Without a host (plain tests, tools) the environment is unknown and nothing is refused.
    /// </summary>
    public static void Check(IServiceProvider services, bool allowed)
    {
        var environment = services.GetService(typeof(IHostEnvironment)) as IHostEnvironment;
        if (allowed || environment is null || environment.IsDevelopment()) return;
        throw new InvalidOperationException(
            "Settle is using its in-memory settlement provider, which moves no real money and forgets everything on restart, and the environment is not Development. Register your own ISettlementProvider adapter instead of calling AddSettleInMemoryProvider (Settle.Testing has the contract tests it must pass), or set SettleOptions.AllowInMemoryProvider to true to accept this.");
    }
}
