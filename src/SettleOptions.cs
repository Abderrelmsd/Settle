namespace Settle;

public sealed class SettleOptions
{
    public const string SectionName = "Settle";

    /// <summary>Keep principal Settle reads payout-destination secrets as (granted per secret).</summary>
    public string KeepPrincipal { get; set; } = "settle";

    /// <summary>
    /// Allow the in-memory provider and card doubles outside the Development environment. By default Settle refuses it there, because it moves no
    /// real money. Register your own <see cref="ISettlementProvider"/> adapter instead.
    /// </summary>
    public bool AllowInMemoryProvider { get; set; }

    /// <summary>Optimistic-concurrency retries when postings race on the same accounts.</summary>
    public int MaxPostAttempts { get; set; } = 5;
}
