namespace SlayTheDivergence.Resync;

/// <summary>Host-side checkpoint ordering, retained after recovery so a late echo cannot reopen an old incident.</summary>
internal sealed class RecoverySequence
{
    private uint? _lastDivergence;
    private uint? _lastMatch;

    public int Strikes { get; private set; }

    public bool TryDiverge(uint checksumId)
    {
        if ((_lastMatch.HasValue && checksumId <= _lastMatch.Value) ||
            (_lastDivergence.HasValue && checksumId <= _lastDivergence.Value)) return false;
        _lastDivergence = checksumId;
        Strikes++;
        return true;
    }

    public bool Match(uint checksumId)
    {
        if (_lastMatch.HasValue && checksumId <= _lastMatch.Value) return false;
        _lastMatch = checksumId;
        if (_lastDivergence.HasValue && checksumId <= _lastDivergence.Value) return false;
        bool recovered = Strikes > 0;
        Strikes = 0;
        return recovered;
    }
}

/// <summary>Client-side duplicate suppression, including attempts that could not write any field.</summary>
internal sealed class RepairSequence
{
    private uint? _lastHandled;

    public uint Fence { get; private set; }

    public bool TryHandle(uint checksumId)
    {
        if (checksumId < Fence || (_lastHandled.HasValue && checksumId <= _lastHandled.Value)) return false;
        _lastHandled = checksumId;
        return true;
    }

    public void AppliedBefore(uint nextChecksumId)
    {
        if (nextChecksumId > Fence) Fence = nextChecksumId;
    }
}
