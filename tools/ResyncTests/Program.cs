using SlayTheDivergence.Resync;

var tests = new (string Name, Action Run)[]
{
    ("fresh HP drift heals", () =>
        Merge(5, 8, 8, advanced: false, allowDelta: false, ScalarMergeOutcome.Write, 5)),
    ("capped healing does not turn matching HP into drift", () =>
    {
        int host = Math.Min(10, 5 + 5);
        int client = Math.Min(10, 8 + 5);
        Equal(host, client);
        Merge(5, 8, client, advanced: false, allowDelta: false, ScalarMergeOutcome.Defer, host);
    }),
    ("changed HP waits for a fresh checkpoint then subsequent damage stays aligned", () =>
    {
        int host = 5 + 1;
        int client = 8 + 1;
        Equal(ScalarMergeOutcome.Defer, ScalarMerge.Evaluate(5, 8, client, false, out _, false));
        int baseline = client;
        var outcome = ScalarMerge.Evaluate(host, baseline, client, false, out int repaired, false);
        Equal(ScalarMergeOutcome.Write, outcome);
        client = repaired;
        // Continue the two peers from their independently retained values, after the fresh repair.
        host = Math.Max(0, host - 2);
        client = Math.Max(0, client - 2);
        Equal(host, client);
        Merge(host, client, client, false, false, ScalarMergeOutcome.Keep, client);
    }),
    ("later checkpoints protect HP even after it returned to baseline", () =>
    {
        int host = Math.Min(10, 5 + 5) - 2;
        int client = Math.Min(10, 8 + 5) - 2;
        Equal(8, host);
        Equal(8, client);
        Merge(5, 8, client, advanced: true, allowDelta: false, ScalarMergeOutcome.Defer, host);
    }),
    ("capped heal and damage combinations cannot be disturbed by an old HP snapshot", () =>
    {
        for (int host = 1; host <= 10; host++)
        for (int baseline = 1; baseline <= 10; baseline++)
        for (int healing = 0; healing <= 10; healing++)
        for (int damage = 0; damage <= 10; damage++)
        {
            int hostNow = Math.Max(0, Math.Min(10, host + healing) - damage);
            int clientNow = Math.Max(0, Math.Min(10, baseline + healing) - damage);
            if (hostNow != clientNow) continue;
            var outcome = ScalarMerge.Evaluate(host, baseline, clientNow, true, out int target, false);
            Equal(clientNow, target);
            if (outcome == ScalarMergeOutcome.Write) throw new Exception("Old HP snapshot rewrote converged peers");
        }
    }),
    ("additive progress remains intact", () =>
        Merge(5, 8, 9, false, true, ScalarMergeOutcome.Write, 6)),
    ("an additive counter equalling old host value is not proof of convergence", () =>
        Merge(5, 8, 5, false, true, ScalarMergeOutcome.Write, 2)),
    ("a field aligned at the checkpoint retains later progress", () =>
        Merge(5, 5, 9, false, true, ScalarMergeOutcome.Keep, 9)),
    ("turn reset landing on baseline is deferred", () =>
        Merge(3, 5, 5, true, true, ScalarMergeOutcome.Defer, 5)),
    ("turn reset already matching host is kept", () =>
        Merge(3, 5, 3, true, true, ScalarMergeOutcome.Keep, 3)),
    ("duplicate and reordered echoes count once", () =>
    {
        var recovery = new RecoverySequence();
        Equal(true, recovery.TryDiverge(8));
        Equal(false, recovery.TryDiverge(8));
        Equal(false, recovery.TryDiverge(7));
        Equal(1, recovery.Strikes);
        Equal(true, recovery.TryDiverge(9));
        Equal(2, recovery.Strikes);
    }),
    ("old matches cannot clear a newer divergence", () =>
    {
        var recovery = new RecoverySequence();
        recovery.TryDiverge(8);
        Equal(false, recovery.Match(7));
        Equal(false, recovery.Match(8));
        Equal(1, recovery.Strikes);
        Equal(true, recovery.Match(9));
        Equal(0, recovery.Strikes);
        Equal(false, recovery.Match(9));
    }),
    ("late pre-recovery echo cannot reopen an incident", () =>
    {
        var recovery = new RecoverySequence();
        recovery.TryDiverge(8);
        recovery.Match(10);
        Equal(false, recovery.TryDiverge(9));
        Equal(false, recovery.TryDiverge(10));
        Equal(0, recovery.Strikes);
        Equal(true, recovery.TryDiverge(11));
        Equal(1, recovery.Strikes);
    }),
    ("match arriving before its older echo prevents a false strike", () =>
    {
        var recovery = new RecoverySequence();
        Equal(false, recovery.Match(10));
        Equal(false, recovery.TryDiverge(9));
        Equal(0, recovery.Strikes);
    }),
    ("duplicate unsuccessful repairs are suppressed", () =>
    {
        var repair = new RepairSequence();
        Equal(true, repair.TryHandle(8));
        Equal(false, repair.TryHandle(8));
        Equal(false, repair.TryHandle(7));
        Equal(true, repair.TryHandle(9));
    }),
    ("all pre-repair snapshots are fenced and the first fresh one is accepted", () =>
    {
        var repair = new RepairSequence();
        repair.TryHandle(8);
        repair.AppliedBefore(12);
        Equal(false, repair.TryHandle(9));
        Equal(false, repair.TryHandle(11));
        Equal(true, repair.TryHandle(12));
        Equal(false, repair.TryHandle(12));
        repair.AppliedBefore(10);
        Equal(12u, repair.Fence);
    }),
    ("new runs and different peers have independent ordering", () =>
    {
        var first = new RepairSequence();
        first.TryHandle(8);
        first.AppliedBefore(12);
        Equal(true, new RepairSequence().TryHandle(0));
        var firstPeer = new RecoverySequence();
        firstPeer.Match(20);
        Equal(true, new RecoverySequence().TryDiverge(0));
    }),
};

int failures = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception e) { failures++; Console.Error.WriteLine($"FAIL {name}: {e.Message}"); }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} recovery regressions passed");
return failures == 0 ? 0 : 1;

static void Merge(int host, int? baseline, int now, bool advanced, bool allowDelta,
    ScalarMergeOutcome expected, int expectedValue)
{
    var actual = ScalarMerge.Evaluate(host, baseline, now, advanced, out int target, allowDelta);
    Equal(expected, actual);
    Equal(expectedValue, target);
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"expected {expected}, got {actual}");
}
