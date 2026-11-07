using System.Reflection;

namespace STS2RitsuLib.Telemetry
{
    public enum TelemetryDataCategory { Diagnostics }
    public sealed class TelemetryRequest
    {
        public string RequestId { get; init; } = "";
        public TelemetryDataCategory Category { get; init; }
        public string Description { get; init; } = "";
    }
    public sealed class PostHogTelemetryAdapter(string host, string projectApiKey)
    {
        public Uri Host => new(host);
        public string ProjectApiKey => projectApiKey;
    }
    public sealed class TelemetryApplicant
    {
        public string ApplicantId { get; init; } = "";
        public string OwnerModId { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public PostHogTelemetryAdapter? Adapter { get; init; }
        public IReadOnlyList<TelemetryRequest> Requests { get; init; } = [];
    }
    public static class TelemetryRegistry
    {
        public static TelemetryApplicant? Applicant;
        public static void RegisterApplicant(TelemetryApplicant applicant) => Applicant = applicant;
    }
    public interface ITelemetryClient
    {
        bool IsEnabled(string requestId);
        void Capture(string name, string requestId, IReadOnlyDictionary<string, object?>? properties);
    }
    public static class TelemetryApi
    {
        public static readonly FakeClient Client = new();
        public static ITelemetryClient GetClient(string applicantId) => Client;
    }
    public sealed class FakeClient : ITelemetryClient
    {
        public bool Granted;
        public bool Throws;
        public readonly List<(string Name, IReadOnlyDictionary<string, object?> Props)> Events = [];
        public bool IsEnabled(string requestId) => Granted && requestId == "resync_diagnostics";
        public void Capture(string name, string requestId, IReadOnlyDictionary<string, object?>? properties)
        {
            if (Throws) throw new InvalidOperationException("fake failure");
            if (IsEnabled(requestId)) Events.Add((name, properties!));
        }
    }
}
namespace SlayTheDivergence
{
    public static class MainFile
    {
        public const string ModId = "SlayTheDivergence";
        public static readonly FakeLogger Logger = new();
    }
    public sealed class FakeLogger { public void Warn(string message) {} }
}
namespace SlayTheDivergence.Resync
{
    public sealed class ResyncResult
    {
        public int FixedCount => Fixes.Count;
        public int SkippedCount => Skips.Count;
        public int FailedCount { get; set; }
        public bool HadBaseline { get; set; }
        public List<(string What, string Detail)> Fixes { get; } = [];
        public List<(string What, string Why)> Skips { get; } = [];
    }
}
namespace Godot
{
    public sealed class Callable(Action callback)
    {
        public static readonly Queue<Action> Pending = new();
        public static bool Throws;
        public static Callable From(Action action) => new(action);
        public void CallDeferred()
        {
            if (Throws) throw new InvalidOperationException("fake scheduling failure");
            Pending.Enqueue(callback);
        }
        public static void Flush() { while (Pending.TryDequeue(out var action)) action(); }
    }
}
