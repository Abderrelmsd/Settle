namespace Settle;

public sealed class SettleOptions
{
    public const string SectionName = "Settle";

    /// <summary>Keep principal Settle reads payout-destination secrets as (granted per secret).</summary>
    public string KeepPrincipal { get; set; } = "settle";

    /// <summary>Optimistic-concurrency retries when postings race on the same accounts.</summary>
    public int MaxPostAttempts { get; set; } = 5;
}
