using System.Text.Json.Serialization;

namespace StrongholdLauncher.Core.Models;

public sealed class ErrorReportDto
{
    [JsonPropertyName("reportId")]
    public string ReportId { get; set; } = string.Empty;

    /// <summary>launcher | game | download | updater | cache | config | auth | ticket</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = "launcher";

    /// <summary>fatal | error | warning</summary>
    [JsonPropertyName("severity")]
    public string Severity { get; set; } = "error";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "general";

    [JsonPropertyName("errorType")]
    public string ErrorType { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("details")]
    public string? Details { get; set; }

    [JsonPropertyName("logBundle")]
    public string? LogBundle { get; set; }

    [JsonPropertyName("systemInfo")]
    public string? SystemInfo { get; set; }

    [JsonPropertyName("fingerprint")]
    public string? Fingerprint { get; set; }

    [JsonPropertyName("launcherVersion")]
    public string LauncherVersion { get; set; } = string.Empty;

    [JsonPropertyName("gameVersion")]
    public string GameVersion { get; set; } = string.Empty;

    [JsonPropertyName("clientUsername")]
    public string? ClientUsername { get; set; }

    [JsonPropertyName("deviceId")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("exitCode")]
    public long? ExitCode { get; set; }

    [JsonPropertyName("sessionDurationSec")]
    public double? SessionDurationSec { get; set; }

    [JsonPropertyName("occurredUtc")]
    public string OccurredUtc { get; set; } = string.Empty;
}

public sealed class ErrorReportBatchDto
{
    [JsonPropertyName("reports")]
    public List<ErrorReportDto> Reports { get; set; } = [];
}

public sealed class ErrorReportBatchResponseDto
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("acceptedIds")]
    public List<string> AcceptedIds { get; set; } = [];

    [JsonPropertyName("duplicateIds")]
    public List<string> DuplicateIds { get; set; } = [];
}
