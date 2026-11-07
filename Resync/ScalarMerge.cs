namespace SlayTheDivergence.Resync;

internal enum ScalarMergeOutcome { Keep, Write, Defer }

internal static class ScalarMerge
{
    public static ScalarMergeOutcome Evaluate(int host, int? baseline, int now, bool mayHaveReset,
        out int target, bool allowLocalDelta = true)
    {
        target = now;
        if (baseline == null)
        {
            target = host;
            return target == now ? ScalarMergeOutcome.Keep : ScalarMergeOutcome.Write;
        }
        if (baseline.Value == host) return ScalarMergeOutcome.Keep;
        if (mayHaveReset)
        {
            return now == host ? ScalarMergeOutcome.Keep : ScalarMergeOutcome.Defer;
        }
        if (now == baseline.Value)
        {
            target = host;
            return ScalarMergeOutcome.Write;
        }
        // A heal/damage delta loses information at an HP cap. Even if both peers have converged, adding the observed
        // delta to the old host HP can introduce fresh drift. Wait for a checkpoint taken after that operation.
        if (!allowLocalDelta) return ScalarMergeOutcome.Defer;
        target = host + (now - baseline.Value);
        return target == now ? ScalarMergeOutcome.Keep : ScalarMergeOutcome.Write;
    }
}
