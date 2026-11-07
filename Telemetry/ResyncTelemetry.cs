using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using Godot;
using SlayTheDivergence.Resync;

namespace SlayTheDivergence.Telemetry;

public static class ResyncTelemetry
{
    private const int MaxEventsPerRun = 128;
    private const int MaxPendingEvents = 16;
    private static readonly Dictionary<ulong, Incident> HostIncidents = new();
    private static RitsuTelemetryBridge? _bridge;
    private static string _runId = Guid.NewGuid().ToString("N");
    private static int _events;
    private static int _pending;
    private static int _attempt;
    private static bool _incompatible;
    private static readonly string ModVersion = ReadModVersion();

    private static string ReadModVersion()
    {
        try
        {
            using var stream = typeof(ResyncTelemetry).Assembly.GetManifestResourceStream("SlayTheDivergence.ModManifest.json");
            if (stream == null) return "unknown";
            using var manifest = JsonDocument.Parse(stream);
            return manifest.RootElement.GetProperty("version").GetString() ?? "unknown";
        }
        catch (Exception) { return "unknown"; }
    }

    public static void Initialize()
    {
        if (_bridge != null || _incompatible) return;
        try
        {
            var metadata = typeof(ResyncTelemetry).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToList();
            var host = metadata.FirstOrDefault(a => a.Key == "SlayTheDivergence.PostHogHost")?.Value;
            var projectToken = metadata.FirstOrDefault(a => a.Key == "SlayTheDivergence.PostHogProjectToken")?.Value;
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(projectToken)) return;
            _bridge = RitsuTelemetryBridge.TryCreate(host, projectToken, AppDomain.CurrentDomain.GetAssemblies());
        }
        catch (Exception e)
        {
            _incompatible = true;
            MainFile.Logger.Warn($"Optional RitsuLib telemetry unavailable: {e.GetType().Name}");
        }
    }

    public static void ResetRun()
    {
        HostIncidents.Clear();
        _runId = Guid.NewGuid().ToString("N");
        _events = 0;
        _attempt = 0;
        Initialize(); // All mods may not have loaded when our initializer ran.
    }

    public static void RepairAttempt(uint checksumId, uint nextChecksumId, ResyncResult result,
        double applyMilliseconds, double diagnosticsMilliseconds)
    {
        if (_bridge == null) return;
        Emit("resync.repair_attempt", new()
        {
            ["role"] = "client",
            ["checksum_id"] = checksumId,
            ["checkpoint_age"] = nextChecksumId > checksumId ? nextChecksumId - checksumId - 1 : 0,
            ["attempt"] = ++_attempt,
            ["fixed_count"] = result.FixedCount,
            ["skipped_count"] = result.SkippedCount,
            ["failed_count"] = result.FailedCount,
            ["had_baseline"] = result.HadBaseline,
            ["fixed_fields"] = Categories(result.Fixes.Select(f => f.What), FieldCategory),
            ["skipped_fields"] = Categories(result.Skips.Select(s => s.What), FieldCategory),
            ["skip_reasons"] = Categories(result.Skips.Select(s => s.Why), SkipReason),
            ["apply_ms"] = BoundedTime(applyMilliseconds),
            ["diagnostics_ms"] = BoundedTime(diagnosticsMilliseconds),
        });
    }

    public static void HostDivergence(ulong peerId, uint checksumId, int strikes, bool kicked,
        double diagnosticsMilliseconds = 0)
    {
        if (_bridge == null) return;
        if (!HostIncidents.TryGetValue(peerId, out var incident))
        {
            if (HostIncidents.Count >= 16) return;
            incident = new Incident(Guid.NewGuid().ToString("N"), Stopwatch.GetTimestamp());
            HostIncidents[peerId] = incident;
        }
        Emit(kicked ? "resync.disconnected" : "resync.divergence", new()
        {
            ["role"] = "host",
            ["incident_id"] = incident.Id,
            ["checksum_id"] = checksumId,
            ["strikes"] = strikes,
            ["diagnostics_ms"] = BoundedTime(diagnosticsMilliseconds),
            ["elapsed_ms"] = BoundedTime(Stopwatch.GetElapsedTime(incident.Started).TotalMilliseconds),
        });
        if (kicked) HostIncidents.Remove(peerId);
    }

    public static void HostRecovered(ulong peerId, uint checksumId)
    {
        if (_bridge == null) return;
        if (!HostIncidents.Remove(peerId, out var incident)) return;
        Emit("resync.checksum_matched", new()
        {
            ["role"] = "host",
            ["incident_id"] = incident.Id,
            ["checksum_id"] = checksumId,
            ["elapsed_ms"] = BoundedTime(Stopwatch.GetElapsedTime(incident.Started).TotalMilliseconds),
        });
    }

    private static string Categories(IEnumerable<string> values, Func<string, string> classify) =>
        string.Join(",", values.Select(classify).Distinct().OrderBy(v => v, StringComparer.Ordinal).Take(16));

    private static string FieldCategory(string value)
    {
        var text = value.ToLowerInvariant();
        if (text.Contains("rng")) return "rng";
        if (text.Contains("card") || text.Contains("pile")) return "cards";
        if (text.Contains("orb")) return "orbs";
        if (text.Contains("power")) return "powers";
        if (text.Contains("relic")) return "relics";
        if (text.Contains("potion")) return "potions";
        if (text.Contains("energy")) return "energy";
        if (text.Contains("stars")) return "stars";
        if (text.Contains("gold")) return "gold";
        if (text.Contains("hp")) return "hp";
        if (text.Contains("block")) return "block";
        if (text.Contains("choice") || text.Contains("reward") || text.Contains("marker")) return "sync_markers";
        if (text.Contains("turn") || text.Contains("phase") || text.Contains("combat")) return "combat_flow";
        if (text.Contains("creature") || text.Contains("enemy")) return "creatures";
        return "other";
    }

    private static string SkipReason(string value)
    {
        var text = value.ToLowerInvariant();
        if (text.Contains("capped healing")) return "health_progress";
        if (text.Contains("turn") || text.Contains("phase")) return "turn_changed";
        if (text.Contains("changed locally")) return "local_progress";
        if (text.Contains("reset")) return "stream_reset";
        if (text.Contains("no card id") || text.Contains("no card ids") || text.Contains("no card id layout")) return "missing_card_ids";
        if (text.Contains("limit")) return "limit";
        if (text.Contains("count") || text.Contains("slots")) return "shape_mismatch";
        return "unsupported";
    }

    private static double BoundedTime(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 86_400_000) : 0;

    private static void Emit(string name, Dictionary<string, object?> properties)
    {
        var bridge = _bridge;
        if (bridge == null || _events >= MaxEventsPerRun || Volatile.Read(ref _pending) >= MaxPendingEvents) return;
        bool reserved = false;
        try
        {
            if (!bridge.IsEnabled()) return;
            properties["run_id"] = _runId;
            properties["mod_version"] = ModVersion;
            properties["event_id"] = Guid.NewGuid().ToString("N");
            properties["$process_person_profile"] = false;
            _events++;
            Interlocked.Increment(ref _pending);
            reserved = true;
            // RitsuLib's Capture builds metadata and writes its local queue. Defer that work until after repair.
            Callable.From(() =>
            {
                try { bridge.Capture(name, properties); }
                catch (Exception) { /* Telemetry must never interrupt gameplay. */ }
                finally { Interlocked.Decrement(ref _pending); }
            }).CallDeferred();
        }
        catch (Exception)
        {
            if (reserved) Interlocked.Decrement(ref _pending);
            // Optional diagnostics must never interrupt gameplay, including with an incompatible RitsuLib build.
        }
    }

    private sealed record Incident(string Id, long Started);
}
