namespace Everywhere.Harness;

/// <summary>
/// Shares a model-facing preview budget among tool outputs without changing their order.
/// </summary>
internal static class ToolOutputBudget
{
    /// <summary>
    /// Allocates up to each requested length by water-filling. Short outputs stay intact and
    /// unused tokens go to longer outputs. Ties for the last tokens follow the original order.
    /// </summary>
    public static int[] Allocate(int[] lengths, int budget)
    {
        var allocations = (int[])lengths.Clone();
        if (lengths.AsValueEnumerable().Sum(static length => (long)length) <= budget) return allocations;

        // Find the common cap on a sorted copy. Once the smallest remaining output exceeds
        // its fair share, all remaining outputs can use that share.
        Array.Sort(allocations);
        var remaining = allocations.Length;
        foreach (var length in allocations)
        {
            if (length > budget / remaining) break;
            budget -= length;
            remaining--;
        }

        var (share, remainder) = Math.DivRem(budget, remaining);
        for (var i = 0; i < lengths.Length; i++)
        {
            allocations[i] = Math.Min(lengths[i], share);
            if (remainder == 0 || lengths[i] <= share) continue;

            allocations[i]++;
            remainder--;
        }

        return allocations;
    }
}
