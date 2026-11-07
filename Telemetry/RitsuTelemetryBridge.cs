using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace SlayTheDivergence.Telemetry;

// RitsuLib types never enter this assembly's references or public method signatures.
internal sealed class RitsuTelemetryBridge
{
    internal const string RequestId = "resync_diagnostics";
    private const string Prefix = "STS2RitsuLib.Telemetry.";
    private readonly object _client;
    private readonly MethodInfo _isEnabled;
    private readonly MethodInfo _capture;

    private RitsuTelemetryBridge(object client, MethodInfo isEnabled, MethodInfo capture)
    {
        _client = client;
        _isEnabled = isEnabled;
        _capture = capture;
    }

    internal static RitsuTelemetryBridge? TryCreate(string? host, string? projectToken, IEnumerable<Assembly> assemblies)
    {
        if (string.IsNullOrWhiteSpace(projectToken) ||
            !Uri.TryCreate(host, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return null;

        var assembly = assemblies.FirstOrDefault(a => a.GetType(Prefix + "TelemetryApi") != null);
        if (assembly == null) return null;
        Type Type(string name) => assembly.GetType(Prefix + name, throwOnError: true)!;
        var applicantType = Type("TelemetryApplicant");
        var requestType = Type("TelemetryRequest");
        var categoryType = Type("TelemetryDataCategory");
        var clientType = Type("ITelemetryClient");
        var isEnabled = clientType.GetMethod("IsEnabled", new[] { typeof(string) })!;
        var capture = clientType.GetMethod("Capture", new[]
        {
            typeof(string), typeof(string), typeof(IReadOnlyDictionary<string, object?>)
        })!;
        if (isEnabled == null || capture == null) return null;

        object Request(string id, string description)
        {
            var request = Activator.CreateInstance(requestType)!;
            requestType.GetProperty("RequestId")!.SetValue(request, id);
            requestType.GetProperty("Category")!.SetValue(request, Enum.Parse(categoryType, "Diagnostics"));
            requestType.GetProperty("Description")!.SetValue(request, description);
            return request;
        }

        var requests = Array.CreateInstance(requestType, 1);
        requests.SetValue(Request(RequestId,
            "Send bounded repair counts, field categories, checkpoint IDs, timings and matching-checksum/disconnect outcomes " +
            "to PostHog through the displayed endpoint. Includes RitsuLib's anonymous install/session and system metadata. " +
            "No player IDs, gameplay snapshots, logs or diagnostic ZIPs are added by this mod."), 0);
        var applicant = Activator.CreateInstance(applicantType)!;
        applicantType.GetProperty("ApplicantId")!.SetValue(applicant, MainFile.ModId);
        applicantType.GetProperty("OwnerModId")!.SetValue(applicant, MainFile.ModId);
        applicantType.GetProperty("DisplayName")!.SetValue(applicant, "Slay the Divergence diagnostics");
        applicantType.GetProperty("Adapter")!.SetValue(applicant,
            Activator.CreateInstance(Type("PostHogTelemetryAdapter"), new object[] { uri.AbsoluteUri, projectToken }));
        applicantType.GetProperty("Requests")!.SetValue(applicant, requests);
        Type("TelemetryRegistry").GetMethod("RegisterApplicant", new[] { applicantType })!.Invoke(null, new[] { applicant });
        var client = Type("TelemetryApi").GetMethod("GetClient", new[] { typeof(string) })!
            .Invoke(null, new object[] { MainFile.ModId })!;
        return new RitsuTelemetryBridge(client, isEnabled, capture);
    }

    internal bool IsEnabled() => (bool)(_isEnabled.Invoke(_client, new object[] { RequestId }) ?? false);

    internal void Capture(string name, IReadOnlyDictionary<string, object?> properties)
    {
        if (IsEnabled()) _capture.Invoke(_client, new object[] { name, RequestId, properties });
    }
}
