using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EvaPulse.Core.Ipv4;

/// <summary>What the elevated helper is asked to do. Only these operations exist.</summary>
public enum Ipv4Operation
{
    /// <summary>Apply an edited configuration, a profile or "Return to DHCP".</summary>
    Apply,

    /// <summary>Put back the configuration captured before the last change.</summary>
    Restore,

    /// <summary>Renew the DHCP lease (no configuration change). Target is ignored.</summary>
    Renew,

    /// <summary>Release then renew the DHCP lease (interrupts connectivity; a new address is not guaranteed). Target is ignored.</summary>
    ReleaseRenew,
}

/// <summary>
/// One change request for the elevated helper. Structured and validated on both sides; it never contains a command
/// line. The helper re-reads the interface and refuses to write when <see cref="ExpectedFingerprint"/> no longer
/// matches (the configuration changed since the user reviewed it).
/// </summary>
public sealed record Ipv4ChangeRequest
{
    public const string Contract = "evapulse.ipv4change";
    public const int Version = 1;

    public required Guid RequestId { get; init; }

    public required Ipv4Operation Operation { get; init; }

    /// <summary>Stable interface identity (GUID). Never retargeted.</summary>
    public required string AdapterId { get; init; }

    public string AdapterName { get; init; } = string.Empty;

    public required string ExpectedFingerprint { get; init; }

    public required Ipv4Target Target { get; init; }

    public IReadOnlySet<Ipv4Acknowledgement> Acknowledgements { get; init; } = new HashSet<Ipv4Acknowledgement>();

    public string ToJsonString() => new JsonObject
    {
        ["contract"] = Contract,
        ["version"] = Version,
        ["requestId"] = RequestId.ToString("D"),
        ["operation"] = OperationName(Operation),
        ["adapterId"] = AdapterId,
        ["adapterName"] = AdapterName,
        ["expectedFingerprint"] = ExpectedFingerprint,
        ["target"] = Target.ToJson(),
        ["acknowledgements"] = new JsonArray(Acknowledgements.Order().Select(a => (JsonNode?)JsonValue.Create(a.ToString())).ToArray()),
    }.ToJsonString();

    public static string OperationName(Ipv4Operation operation) => operation switch
    {
        Ipv4Operation.Restore => "restore",
        Ipv4Operation.Renew => "renew",
        Ipv4Operation.ReleaseRenew => "releaseRenew",
        _ => "apply",
    };

    /// <summary>Parses a request strictly; any unknown contract, version, operation or malformed field gives null.</summary>
    /// <param name="json">Request text.</param>
    public static Ipv4ChangeRequest? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 64 * 1024)
        {
            return null;
        }

        JsonObject? o;
        try
        {
            o = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        if (o is null || JsonRead.Text(o, "contract") != Contract || JsonRead.Int(o, "version") != Version
            || !Guid.TryParse(JsonRead.Text(o, "requestId"), out var id)
            || JsonRead.Text(o, "adapterId") is not { Length: > 2 and < 100 } adapterId
            || JsonRead.Text(o, "expectedFingerprint") is not { } fingerprint
            || Ipv4Target.FromJson(o["target"]) is not { } target)
        {
            return null;
        }

        var operation = JsonRead.Text(o, "operation") switch
        {
            "apply" => Ipv4Operation.Apply,
            "restore" => Ipv4Operation.Restore,
            "renew" => Ipv4Operation.Renew,
            "releaseRenew" => Ipv4Operation.ReleaseRenew,
            _ => (Ipv4Operation?)null,
        };
        if (operation is null)
        {
            return null;
        }

        var acknowledgements = new HashSet<Ipv4Acknowledgement>();
        try
        {
            foreach (var text in JsonRead.Strings(o, "acknowledgements"))
            {
                if (!Enum.TryParse<Ipv4Acknowledgement>(text, ignoreCase: false, out var ack) || !Enum.IsDefined(ack))
                {
                    return null;
                }

                acknowledgements.Add(ack);
            }
        }
        catch (FormatException)
        {
            return null;
        }

        return new Ipv4ChangeRequest
        {
            RequestId = id,
            Operation = operation.Value,
            AdapterId = adapterId,
            AdapterName = JsonRead.Text(o, "adapterName") ?? string.Empty,
            ExpectedFingerprint = fingerprint,
            Target = target,
            Acknowledgements = acknowledgements,
        };
    }
}

/// <summary>How a change ended.</summary>
public enum Ipv4ChangeOutcome
{
    /// <summary>Written and read back as requested.</summary>
    Applied,

    /// <summary>Refused before writing anything (validation, changed configuration, missing interface).</summary>
    Rejected,

    /// <summary>A step failed; the previous configuration was restored and read back.</summary>
    RolledBack,

    /// <summary>A step failed and the previous configuration could not be fully restored.</summary>
    RollbackFailed,

    /// <summary>The administrator prompt (UAC) was cancelled: nothing was written.</summary>
    Cancelled,

    /// <summary>The helper is missing or could not be started: nothing was written.</summary>
    Unavailable,

    /// <summary>No answer from the helper in time: the result is unknown; the configuration is read back.</summary>
    TimedOut,

    /// <summary>An operation without rollback (DHCP renew) failed; the configuration was not changed by EVA Pulse.</summary>
    Failed,
}

/// <summary>One executed step.</summary>
/// <param name="Description">"Set static address 192.168.1.50/24, gateway 192.168.1.1".</param>
/// <param name="ExitCode">Exit code of the built-in tool.</param>
/// <param name="Output">Its output, trimmed.</param>
public sealed record Ipv4StepRecord(string Description, int ExitCode, string Output)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Result of a change, as reported by the helper (or by the launcher when the helper never ran).</summary>
public sealed record Ipv4ChangeResult
{
    public const string Contract = "evapulse.ipv4change.result";

    public required Guid RequestId { get; init; }

    public required Ipv4ChangeOutcome Outcome { get; init; }

    public required string Message { get; init; }

    public IReadOnlyList<Ipv4StepRecord> Steps { get; init; } = [];

    public IReadOnlyList<Ipv4StepRecord> RollbackSteps { get; init; } = [];

    /// <summary>Configuration captured right before writing (kept for "Restore previous configuration").</summary>
    public Ipv4Snapshot? Before { get; init; }

    /// <summary>Configuration read back after the change (or after the rollback).</summary>
    public Ipv4Snapshot? After { get; init; }

    /// <summary>True when something may have been written.</summary>
    public bool MayHaveChanged => Outcome is Ipv4ChangeOutcome.Applied or Ipv4ChangeOutcome.RolledBack or Ipv4ChangeOutcome.RollbackFailed or Ipv4ChangeOutcome.TimedOut or Ipv4ChangeOutcome.Failed;

    public static Ipv4ChangeResult NotWritten(Guid requestId, Ipv4ChangeOutcome outcome, string message) =>
        new() { RequestId = requestId, Outcome = outcome, Message = message };

    public string ToJsonString() => new JsonObject
    {
        ["contract"] = Contract,
        ["version"] = Ipv4ChangeRequest.Version,
        ["requestId"] = RequestId.ToString("D"),
        ["outcome"] = Outcome.ToString(),
        ["message"] = Message,
        ["steps"] = StepsJson(Steps),
        ["rollbackSteps"] = StepsJson(RollbackSteps),
        ["before"] = Before?.ToJson(),
        ["after"] = After?.ToJson(),
    }.ToJsonString();

    /// <summary>Parses a helper result; null when it is not a valid result for <paramref name="expectedRequestId"/>.</summary>
    /// <param name="json">Result text.</param>
    /// <param name="expectedRequestId">Request it must answer.</param>
    public static Ipv4ChangeResult? Parse(string? json, Guid expectedRequestId)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject o || JsonRead.Text(o, "contract") != Contract
                || !Guid.TryParse(JsonRead.Text(o, "requestId"), out var id) || id != expectedRequestId
                || !Enum.TryParse<Ipv4ChangeOutcome>(JsonRead.Text(o, "outcome"), out var outcome) || !Enum.IsDefined(outcome))
            {
                return null;
            }

            return new Ipv4ChangeResult
            {
                RequestId = id,
                Outcome = outcome,
                Message = JsonRead.Text(o, "message") ?? string.Empty,
                Steps = ParseSteps(o["steps"]),
                RollbackSteps = ParseSteps(o["rollbackSteps"]),
                Before = Ipv4Snapshot.FromJson(o["before"]),
                After = Ipv4Snapshot.FromJson(o["after"]),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonArray StepsJson(IEnumerable<Ipv4StepRecord> steps) => new(steps.Select(s => (JsonNode?)new JsonObject
    {
        ["description"] = s.Description,
        ["exitCode"] = s.ExitCode,
        ["output"] = s.Output,
    }).ToArray());

    private static IReadOnlyList<Ipv4StepRecord> ParseSteps(JsonNode? node) =>
        node is JsonArray a
            ? a.OfType<JsonObject>().Select(s => new Ipv4StepRecord(
                JsonRead.Text(s, "description") ?? string.Empty, JsonRead.Int(s, "exitCode") ?? -1, JsonRead.Text(s, "output") ?? string.Empty)).ToArray()
            : [];

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Outcome}: {Message}");
}

/// <summary>
/// Command line and file naming between EvaPulse.exe and the elevated helper. The helper accepts exactly
/// "--request &lt;file&gt; --sha256 &lt;hex&gt; --result &lt;file&gt;", where both files are in the same folder and named after the
/// request id ("ipv4-&lt;id&gt;.request.json" / ".result.json"); the result file must not exist yet.
/// </summary>
public static class Ipv4HelperProtocol
{
    public const int MaximumRequestBytes = 64 * 1024;

    /// <summary>Parses the helper's command line strictly.</summary>
    /// <param name="args">Arguments.</param>
    /// <param name="requestPath">Request file.</param>
    /// <param name="sha256">Expected SHA-256 of the request bytes (hex).</param>
    /// <param name="resultPath">Result file to create.</param>
    public static bool TryParseArguments(IReadOnlyList<string> args, out string requestPath, out string sha256, out string resultPath)
    {
        ArgumentNullException.ThrowIfNull(args);
        requestPath = sha256 = resultPath = string.Empty;
        if (args.Count != 6 || args[0] != "--request" || args[2] != "--sha256" || args[4] != "--result")
        {
            return false;
        }

        requestPath = args[1];
        sha256 = args[3];
        resultPath = args[5];
        return sha256.Length == 64 && sha256.All(Uri.IsHexDigit)
               && Path.IsPathFullyQualified(requestPath) && Path.IsPathFullyQualified(resultPath);
    }

    /// <summary>Request id from the file names, when both follow the convention and share a folder.</summary>
    /// <param name="requestPath">Request file.</param>
    /// <param name="resultPath">Result file.</param>
    public static Guid? IdFromPaths(string requestPath, string resultPath)
    {
        ArgumentNullException.ThrowIfNull(requestPath);
        ArgumentNullException.ThrowIfNull(resultPath);
        var requestName = Path.GetFileName(requestPath);
        var resultName = Path.GetFileName(resultPath);
        if (!string.Equals(Path.GetDirectoryName(requestPath), Path.GetDirectoryName(resultPath), StringComparison.OrdinalIgnoreCase)
            || !requestName.StartsWith("ipv4-", StringComparison.Ordinal) || !requestName.EndsWith(".request.json", StringComparison.Ordinal)
            || !resultName.StartsWith("ipv4-", StringComparison.Ordinal) || !resultName.EndsWith(".result.json", StringComparison.Ordinal))
        {
            return null;
        }

        var requestId = requestName["ipv4-".Length..^".request.json".Length];
        var resultId = resultName["ipv4-".Length..^".result.json".Length];
        return requestId.Length == 32 && requestId == resultId && Guid.TryParseExact(requestId, "N", out var id) ? id : null;
    }
}
