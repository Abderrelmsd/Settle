namespace Settle.Testing;

/// <summary>Thrown by the contract suite, listing every check the implementation failed.</summary>
public sealed class ContractViolationException(string message) : Exception(message);

internal static class Check
{
    public static void That(bool condition, string failure)
    {
        if (!condition) throw new ContractViolationException(failure);
    }

    public static async Task RunAllAsync(string contract, IEnumerable<(string Name, Func<Task> Run)> checks)
    {
        var failures = new List<string>();
        foreach (var (name, run) in checks)
        {
            try { await run(); }
            catch (Exception ex) { failures.Add($"{name}: {ex.Message}"); }
        }
        if (failures.Count > 0)
            throw new ContractViolationException($"{contract} contract violated:{Environment.NewLine}" + string.Join(Environment.NewLine, failures.Select(f => "  - " + f)));
    }
}
