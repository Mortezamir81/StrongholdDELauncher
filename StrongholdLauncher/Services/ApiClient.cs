using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrongholdLauncher.Core.Models;
using StrongholdLauncher.Core.Security;

namespace StrongholdLauncher.Services;

public sealed record PackEntryLocation(string PackFile, long PackSize, long Offset, int Length);
public sealed record PackFileDescriptor(string File, long Size);

public sealed class GamePackIndex
{
    public string ManifestVersion { get; init; } = string.Empty;
    public List<PackFileDescriptor> Packs { get; init; } = [];
    public Dictionary<string, PackEntryLocation> EntriesBySha { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ApiClient : IDisposable
{
    private LauncherSettings _settings;
    private string? _token;
    public HttpClient Http { get; private set; }

    public ApiClient(LauncherSettings settings, string? token)
    {
        _settings = settings;
        _token = token;
        Http = BuildClient(settings, token);
    }

    public void UpdateConfig(LauncherSettings settings, string? token)
    {
        _settings = settings;
        _token = token;
        var old = Http;
        Http = BuildClient(settings, token);
        old.Dispose();
    }

    public void SetToken(string? token)
    {
        _token = token;
        Http.DefaultRequestHeaders.Authorization = string.IsNullOrWhiteSpace(token)
            ? null
            : new AuthenticationHeaderValue("Bearer", token);
    }

    public static string ResolveEffectiveBaseUrl(LauncherSettings s)
    {
#if DEBUG
        if (s.UseLocalServerInDebug && !string.IsNullOrWhiteSpace(s.LocalServerBaseUrl))
            return s.LocalServerBaseUrl.Trim().TrimEnd('/');
#endif
        return s.ServerBaseUrl.Trim().TrimEnd('/');
    }

    public string BaseUrl => ResolveEffectiveBaseUrl(_settings);

    private static readonly Regex SafePackFileRx = new(
        @"^pack-[0-9]{3,6}(?:-[0-9a-f]{8,64})?\.bin$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsSafePackFileName(string? name)
        => !string.IsNullOrWhiteSpace(name) && SafePackFileRx.IsMatch(name);

    public string BuildObjectUrl(string gameId, string objectPath)
    {
        if (!PathSafety.TryNormalizeRelative(objectPath, out var clean))
            throw new InvalidOperationException($"Unsafe objectPath: {objectPath}");
        return $"{BaseUrl}/api/game/{Uri.EscapeDataString(gameId)}/objects/{clean}";
    }

    public string BuildPackIndexUrl(string gameId)
        => $"{BaseUrl}/game-packs/{Uri.EscapeDataString(gameId.ToLowerInvariant())}/index.json?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

    public string BuildPackUrl(string gameId, string packFile)
    {
        if (!IsSafePackFileName(packFile))
            throw new InvalidOperationException($"Unsafe packFile: {packFile}");
        return $"{BaseUrl}/game-packs/{Uri.EscapeDataString(gameId.ToLowerInvariant())}/{packFile}";
    }

    public async Task<GamePackIndex?> TryGetPackIndexAsync(string gameId, CancellationToken ct = default, Action<string>? diagLog = null)
    {
        if (OfflineMode.Enabled) return null; // fully offline: no server communication
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var resp = await Http.GetAsync(BuildPackIndexUrl(gameId), HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            var httpVer = resp.Version.ToString();
            var xCache = resp.Headers.TryGetValues("X-Cache", out var xc) ? string.Join(",", xc) : "-";
            var srvTiming = resp.Headers.TryGetValues("Server-Timing", out var st) ? string.Join(",", st) : "-";
            if (!resp.IsSuccessStatusCode)
            {
                diagLog?.Invoke($"status={(int)resp.StatusCode} http={httpVer} cache={xCache} timing={srvTiming} ms={sw.ElapsedMilliseconds}");
                if ((int)resp.StatusCode >= 500)
                    TelemetryService.Instance.ReportEvent("download", "warning", "pack_index_http_error", $"HTTP_{(int)resp.StatusCode}", $"Pack index returned HTTP {(int)resp.StatusCode} for {gameId}");
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                diagLog?.Invoke($"invalid_root http={httpVer} ms={sw.ElapsedMilliseconds}");
                return null;
            }
            if (!root.TryGetProperty("format", out var fmtProp) || fmtProp.GetInt32() != 1)
            {
                diagLog?.Invoke($"unsupported_format http={httpVer} ms={sw.ElapsedMilliseconds}");
                return null;
            }
            if (!root.TryGetProperty("packs", out var packsProp) || packsProp.ValueKind != JsonValueKind.Array)
            {
                diagLog?.Invoke($"missing_packs http={httpVer} ms={sw.ElapsedMilliseconds}");
                return null;
            }

            var manifestVersion = root.TryGetProperty("manifestVersion", out var mvProp) && mvProp.ValueKind == JsonValueKind.String
                ? mvProp.GetString() ?? string.Empty
                : string.Empty;

            var packs = new List<PackFileDescriptor>();
            var entriesBySha = new Dictionary<string, PackEntryLocation>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in packsProp.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) continue;
                if (!p.TryGetProperty("file", out var fileProp) || fileProp.ValueKind != JsonValueKind.String) continue;
                var fileName = fileProp.GetString() ?? string.Empty;
                if (!IsSafePackFileName(fileName)) continue;
                if (!p.TryGetProperty("size", out var sizeProp) || !sizeProp.TryGetInt64(out var packSize) || packSize < 0) continue;
                if (!p.TryGetProperty("entries", out var entriesProp) || entriesProp.ValueKind != JsonValueKind.Array) continue;

                packs.Add(new PackFileDescriptor(fileName, packSize));
                foreach (var e in entriesProp.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 3) continue;
                    var sha = e[0].ValueKind == JsonValueKind.String ? e[0].GetString() ?? string.Empty : string.Empty;
                    if (!PathSafety.IsSafeSha256Hex(sha)) continue;
                    if (!e[1].TryGetInt64(out var offset) || !e[2].TryGetInt32(out var length)) continue;
                    if (offset < 0 || length < 0 || offset > packSize - length) continue;

                    entriesBySha.TryAdd(sha, new PackEntryLocation(fileName, packSize, offset, length));
                }
            }

            diagLog?.Invoke($"status=200 http={httpVer} cache={xCache} timing={srvTiming} manifest={manifestVersion} packs={packs.Count} entries={entriesBySha.Count} ms={sw.ElapsedMilliseconds}");
            return entriesBySha.Count > 0
                ? new GamePackIndex { ManifestVersion = manifestVersion, Packs = packs, EntriesBySha = entriesBySha }
                : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            diagLog?.Invoke($"error={ex.GetType().Name}:{ex.Message} ms={sw.ElapsedMilliseconds}");
            TelemetryService.Instance.LogLocalOnly("warning", "download", "pack_index_error", $"TryGetPackIndexAsync failed for {gameId}", ex);
            return null;
        }
    }

    public string ResolveMediaUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;
        // In offline mode never hand the UI a remote URL — WPF image controls would fetch it over the network.
        if (OfflineMode.Enabled &&
            (rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            return string.Empty;
        if (rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return rawUrl;
        return $"{BaseUrl}/{(rawUrl.TrimStart('/'))}";
    }

    public const string EmbeddedManifestPublicKey = "7puNcV0hVMi/LRbr5+J1QBT6IQsRJyOmrjJ6q3hGFgk=";

    public async Task<(GameManifest Manifest, bool SignatureValid)> GetSignedManifestAsync(string gameId, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            throw new InvalidOperationException("در حالت آفلاین، مانیفست از سرور در دسترس نیست.");

        var env = await Http.GetFromJsonAsync<SignedManifestEnvelope>(
            $"{BaseUrl}/api/game/{Uri.EscapeDataString(gameId)}/manifest", ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("مانیفست بازی خالی است.");

        // Always verify manifest authenticity with the embedded Ed25519 release public key
        var sigValid = ManifestSigner.VerifyUtf8(env.ManifestJson, env.SignatureBase64, EmbeddedManifestPublicKey);
        if (!sigValid)
            throw new InvalidDataException("امضای دیجیتال مانیفست نامعتبر است! عملیات برای امنیت متوقف شد.");

        var manifest = JsonSerializer.Deserialize<GameManifest>(env.ManifestJson)
            ?? throw new InvalidDataException("ساختار مانیفست قابل خواندن نیست.");
        return (manifest, sigValid);
    }

    public async Task<GameContentDto?> GetContentAsync(string gameId, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled) return null; // fully offline: no server communication
        try
        {
            return await Http.GetFromJsonAsync<GameContentDto>(
                $"{BaseUrl}/api/game/{Uri.EscapeDataString(gameId)}/content", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(
                ex, "launcher", "content_fetch_error", "warning",
                $"Failed to fetch content for {gameId}", skipIfTransientOffline: true);
            return null;
        }
    }

    public async Task<List<AnnouncementItemDto>?> GetAnnouncementsAsync(int limit = 30, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled) return null; // fully offline: no server communication
        try
        {
            var res = await Http.GetFromJsonAsync<AnnouncementsResponseDto>(
                $"{BaseUrl}/api/announcements?limit={Math.Clamp(limit, 1, 100)}", ct).ConfigureAwait(false);
            return res?.Items ?? [];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch
        {
            // Keep announcement polling completely silent when offline or on older servers lacking /api/announcements.
            return null;
        }
    }

    public sealed record PulseFetchResult(bool Ok, bool NotModified, string? ETag, ServerPulseDto? Pulse, bool EndpointMissing = false);

    public async Task<PulseFetchResult> GetPulseAsync(string gameId, string? ifNoneMatch, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return new PulseFetchResult(Ok: false, NotModified: false, ETag: null, Pulse: null);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"{BaseUrl}/api/pulse/{Uri.EscapeDataString(gameId)}?launcherProject=strongholdlauncher");
            if (!string.IsNullOrWhiteSpace(ifNoneMatch))
                req.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);

            using var resp = await Http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotModified)
                return new PulseFetchResult(Ok: true, NotModified: true, ETag: ifNoneMatch, Pulse: null);

            if (resp.StatusCode == HttpStatusCode.NotFound)
                return new PulseFetchResult(Ok: false, NotModified: false, ETag: null, Pulse: null, EndpointMissing: true);

            if (!resp.IsSuccessStatusCode)
                return new PulseFetchResult(Ok: false, NotModified: false, ETag: null, Pulse: null);

            var etag = resp.Headers.ETag?.Tag;
            var dto = await resp.Content.ReadFromJsonAsync<ServerPulseDto>(cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            return dto != null
                ? new PulseFetchResult(Ok: true, NotModified: false, ETag: etag, Pulse: dto)
                : new PulseFetchResult(Ok: false, NotModified: false, ETag: null, Pulse: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new PulseFetchResult(Ok: false, NotModified: false, ETag: null, Pulse: null);
        }
        catch
        {
            return new PulseFetchResult(Ok: false, NotModified: false, ETag: null, Pulse: null);
        }
    }

    public sealed class DiagnosticsPolicyDto
    {
        public bool CollectAll { get; set; }
        public List<string> CollectUsers { get; set; } = [];
        public List<string> CollectDevices { get; set; } = [];
        public bool AutoAnomalies { get; set; } = true;

        // Optional one-shot forensic session fields (backward-compatible with older servers).
        public string? DiagSessionId { get; set; }
        public string? Reason { get; set; }
        public bool? ForceD3dDiag { get; set; }
        public bool? CaptureScreenshots { get; set; }
        public bool? AutoBisect { get; set; }
        public bool? BlackScreenDetect { get; set; }
        public bool? FlickerDetect { get; set; }
        // Optional deep CPU/GPU performance profiling flags (default false — zero overhead unless explicitly targeted).
        public bool? EnableGpuProbe { get; set; }
        public bool? EnableFunctionTimes { get; set; }
        public bool? EnableDeepProfile { get; set; }
        public bool? EnableFrametimes { get; set; }
        public bool? EnableFreezeWatch { get; set; }
        /// <summary>
        /// Optional temporary single-session override: "none", "compat_dxvk", "safe_shaders",
        /// "safe_ui", "no_lock_bypass", "no_fastpost", "vanilla_hooks".
        /// </summary>
        public string? BisectMode { get; set; }
    }

    public async Task<DiagnosticsPolicyDto?> GetDiagnosticsPolicyAsync(
        string? username = null,
        string? deviceId = null,
        CancellationToken ct = default)
    {
        if (OfflineMode.Enabled) return null; // fully offline: no server communication
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var qs = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(username)) qs.Add($"username={Uri.EscapeDataString(username.Trim())}");
            if (!string.IsNullOrWhiteSpace(deviceId)) qs.Add($"deviceId={Uri.EscapeDataString(deviceId.Trim())}");
            var url = $"{BaseUrl}/api/telemetry/diagnostics-policy" + (qs.Count > 0 ? "?" + string.Join("&", qs) : string.Empty);
            return await Http.GetFromJsonAsync<DiagnosticsPolicyDto>(url, timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public sealed record DiagCaptureUploadResult(
        bool Ok,
        int StatusCode,
        long? CaptureId,
        int SavedFiles,
        int ExpectedFiles,
        string? ErrorMessage);

    public async Task<bool> SendDiagCaptureAsync(
        string metaJson,
        IReadOnlyList<(string FileName, string ContentType, byte[] Bytes)> files,
        CancellationToken ct = default)
        => (await SendDiagCaptureDetailedAsync(metaJson, files, timeoutSeconds: 30, ct).ConfigureAwait(false)).Ok;

    public async Task<DiagCaptureUploadResult> SendDiagCaptureDetailedAsync(
        string metaJson,
        IReadOnlyList<(string FileName, string ContentType, byte[] Bytes)> files,
        int timeoutSeconds = 90,
        CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return new DiagCaptureUploadResult(Ok: false, StatusCode: 0, CaptureId: null,
                SavedFiles: 0, ExpectedFiles: files.Count, ErrorMessage: OfflineMode.BlockedMessage);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 180)));
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(metaJson, System.Text.Encoding.UTF8, "application/json"), "meta");
            foreach (var (fileName, contentType, bytes) in files)
            {
                var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
                form.Add(content, "files", fileName);
            }
            using var resp = await Http.PostAsync($"{BaseUrl}/api/telemetry/diag-capture", form, timeoutCts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var serverMsg = ExtractMsg(body);
                TelemetryService.Instance.LogLocalOnly("warning", "game", "forensic_upload_http",
                    $"diag-capture upload failed: HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} (files={files.Count}) msg={serverMsg}");
                return new DiagCaptureUploadResult(
                    Ok: false,
                    StatusCode: (int)resp.StatusCode,
                    CaptureId: null,
                    SavedFiles: 0,
                    ExpectedFiles: files.Count,
                    ErrorMessage: string.IsNullOrWhiteSpace(serverMsg)
                        ? $"سرور پاسخ خطا داد (HTTP {(int)resp.StatusCode})."
                        : $"خطای سرور (HTTP {(int)resp.StatusCode}): {serverMsg}");
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                var r = doc.RootElement;
                bool okFlag = r.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                long? id = r.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var idVal) ? idVal : null;
                int saved = r.TryGetProperty("files", out var fEl) && fEl.TryGetInt32(out var fVal) ? fVal : 0;

                if (!okFlag || !id.HasValue || id.Value <= 0)
                {
                    TelemetryService.Instance.LogLocalOnly("warning", "game", "forensic_upload_bad_ack",
                        $"diag-capture returned HTTP 200 without valid confirmation: {body}");
                    return new DiagCaptureUploadResult(false, (int)resp.StatusCode, id, saved, files.Count,
                        "سرور تاییدیه معتبری برای ثبت فایل‌ها برنگرداند.");
                }
                if (files.Count > 0 && saved <= 0)
                {
                    TelemetryService.Instance.LogLocalOnly("warning", "game", "forensic_upload_zero_files",
                        $"diag-capture #{id} saved 0 of {files.Count} files.");
                    return new DiagCaptureUploadResult(false, (int)resp.StatusCode, id, 0, files.Count,
                        $"سرور درخواست را گرفت (#{id}) اما هیچ فایلی ذخیره نشد (0/{files.Count}).");
                }
                return new DiagCaptureUploadResult(true, (int)resp.StatusCode, id, saved, files.Count, null);
            }
            catch (Exception pex)
            {
                TelemetryService.Instance.LogLocalOnly("warning", "game", "forensic_upload_parse",
                    $"diag-capture returned unparseable 200 body: {body}", pex);
                return new DiagCaptureUploadResult(false, (int)resp.StatusCode, null, 0, files.Count,
                    "پاسخ سرور قابل تایید نبود (JSON نامعتبر).");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "game", "forensic_upload_timeout",
                $"diag-capture upload timed out after {timeoutSeconds}s (files={files.Count})");
            return new DiagCaptureUploadResult(false, 0, null, 0, files.Count,
                $"زمان ارسال به پایان رسید ({timeoutSeconds} ثانیه). سرعت یا پایداری اینترنت را بررسی کنید.");
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "game", "forensic_upload_error",
                $"diag-capture upload threw exception (files={files.Count})", ex);
            return new DiagCaptureUploadResult(false, 0, null, 0, files.Count,
                $"خطا در ارتباط با سرور: {ex.Message}");
        }
    }

    public async Task<bool> SendPerfReportAsync(object payload, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled) return false; // fully offline: no server communication
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var resp = await Http.PostAsJsonAsync($"{BaseUrl}/api/telemetry/perf", payload, timeoutCts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    // --- Auth ---
    public async Task<(bool Ok, string? Error, StoredSession? Session)> LoginAsync(string username, string password, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return (false, OfflineMode.BlockedMessage, null); // fully offline: no server communication
        try
        {
            using var resp = await Http.PostAsJsonAsync($"{BaseUrl}/api/auth/login", new { username, password }, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode >= 500)
                    TelemetryService.Instance.ReportEvent("auth", "error", "auth_server_error", $"HTTP_{(int)resp.StatusCode}", $"Login returned HTTP {(int)resp.StatusCode}", details: text.Length > 1000 ? text[..1000] : text);
                return (false, ExtractMsg(text) ?? "ورود ناموفق بود.", null);
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var exp = DateTime.TryParse(root.GetProperty("expiresUtc").GetString(), out var d) ? d.ToUniversalTime() : DateTime.UtcNow.AddDays(90);
            var sess = new StoredSession(
                root.GetProperty("token").GetString() ?? "",
                root.GetProperty("username").GetString() ?? username,
                root.TryGetProperty("role", out var r) ? r.GetString() ?? "user" : "user",
                exp);
            return (true, null, sess);
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(ex, "auth", "login_exception", "error", "Login request failed", skipIfTransientOffline: true);
            return (false, $"خطا در ارتباط با سرور: {ex.Message}", null);
        }
    }

    public async Task<(bool Ok, string? Error, StoredSession? Session)> RegisterAsync(
        string username, string email, string phone, string password, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return (false, OfflineMode.BlockedMessage, null); // fully offline: no server communication
        try
        {
            using var resp = await Http.PostAsJsonAsync($"{BaseUrl}/api/auth/register", new { username, email, phone, password }, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode >= 500)
                    TelemetryService.Instance.ReportEvent("auth", "error", "auth_server_error", $"HTTP_{(int)resp.StatusCode}", $"Register returned HTTP {(int)resp.StatusCode}", details: text.Length > 1000 ? text[..1000] : text);
                return (false, ExtractMsg(text) ?? "ثبت‌نام ناموفق بود.", null);
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var exp = DateTime.TryParse(root.GetProperty("expiresUtc").GetString(), out var d) ? d.ToUniversalTime() : DateTime.UtcNow.AddDays(90);
            var sess = new StoredSession(
                root.GetProperty("token").GetString() ?? "",
                root.GetProperty("username").GetString() ?? username,
                root.TryGetProperty("role", out var r) ? r.GetString() ?? "user" : "user",
                exp);
            return (true, null, sess);
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.ReportException(ex, "auth", "register_exception", "error", "Register request failed", skipIfTransientOffline: true);
            return (false, $"خطا در ارتباط با سرور: {ex.Message}", null);
        }
    }

    public async Task LogoutAsync()
    {
        if (OfflineMode.Enabled) return; // fully offline: no server communication
        try { using var _ = await Http.PostAsync($"{BaseUrl}/api/auth/logout", null).ConfigureAwait(false); } catch { }
    }

    // --- Telemetry & Error Reporting ---
    public async Task<(bool Ok, int StatusCode, ErrorReportBatchResponseDto? Body)> SendErrorReportsBatchAsync(
        IReadOnlyList<ErrorReportDto> reports, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return (false, 0, null); // fully offline: reports are logged locally only
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await Http.PostAsJsonAsync(
            $"{BaseUrl}/api/telemetry/errors/batch",
            new ErrorReportBatchDto { Reports = reports.ToList() },
            timeoutCts.Token).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
            return (false, (int)resp.StatusCode, null);

        ErrorReportBatchResponseDto? body = null;
        try
        {
            body = await resp.Content.ReadFromJsonAsync<ErrorReportBatchResponseDto>(cancellationToken: timeoutCts.Token).ConfigureAwait(false);
        }
        catch { }
        return (true, (int)resp.StatusCode, body);
    }

    // --- Tickets ---
    public async Task<List<TicketSummaryDto>> GetMyTicketsAsync(CancellationToken ct = default)
    {
        if (OfflineMode.Enabled) return []; // fully offline: no server communication
        return await Http.GetFromJsonAsync<List<TicketSummaryDto>>($"{BaseUrl}/api/tickets/mine", ct).ConfigureAwait(false) ?? [];
    }

    public async Task<TicketDetailDto?> GetTicketDetailAsync(long id, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled) return null; // fully offline: no server communication
        return await Http.GetFromJsonAsync<TicketDetailDto>($"{BaseUrl}/api/tickets/{id}", ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string? Error, long Id)> CreateTicketAsync(
        string title, string category, string body, string? systemInfo, string? attachmentPath, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return (false, OfflineMode.BlockedMessage, 0); // fully offline: no server communication
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(title), "title");
        form.Add(new StringContent(category), "category");
        form.Add(new StringContent(body), "body");
        if (!string.IsNullOrWhiteSpace(systemInfo))
            form.Add(new StringContent(systemInfo), "systemInfo");

        FileStream? attStream = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(attachmentPath) && File.Exists(attachmentPath))
            {
                attStream = File.OpenRead(attachmentPath);
                form.Add(new StreamContent(attStream), "attachment", Path.GetFileName(attachmentPath));
            }
            using var resp = await Http.PostAsync($"{BaseUrl}/api/tickets", form, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode >= 500)
                    TelemetryService.Instance.ReportEvent("ticket", "error", "ticket_server_error", $"HTTP_{(int)resp.StatusCode}", $"CreateTicket returned HTTP {(int)resp.StatusCode}", details: text.Length > 1000 ? text[..1000] : text);
                return (false, ExtractMsg(text) ?? "ثبت تیکت ناموفق بود.", 0);
            }
            using var doc = JsonDocument.Parse(text);
            return (true, null, doc.RootElement.GetProperty("id").GetInt64());
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
                TelemetryService.Instance.ReportException(ex, "ticket", "ticket_create_error", "error", "CreateTicket failed", skipIfTransientOffline: true);
            return (false, ex.Message, 0);
        }
        finally { if (attStream != null) await attStream.DisposeAsync(); }
    }

    public async Task<(bool Ok, string? Error)> ReplyTicketAsync(long id, string body, string? attachmentPath, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return (false, OfflineMode.BlockedMessage); // fully offline: no server communication
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(body), "body");
        FileStream? attStream = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(attachmentPath) && File.Exists(attachmentPath))
            {
                attStream = File.OpenRead(attachmentPath);
                form.Add(new StreamContent(attStream), "attachment", Path.GetFileName(attachmentPath));
            }
            using var resp = await Http.PostAsync($"{BaseUrl}/api/tickets/{id}/reply", form, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode && (int)resp.StatusCode >= 500)
                TelemetryService.Instance.ReportEvent("ticket", "error", "ticket_server_error", $"HTTP_{(int)resp.StatusCode}", $"ReplyTicket #{id} returned HTTP {(int)resp.StatusCode}", details: text.Length > 1000 ? text[..1000] : text);
            return resp.IsSuccessStatusCode ? (true, null) : (false, ExtractMsg(text) ?? "ارسال پاسخ ناموفق بود.");
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
                TelemetryService.Instance.ReportException(ex, "ticket", "ticket_reply_error", "error", $"ReplyTicket #{id} failed", skipIfTransientOffline: true);
            return (false, ex.Message);
        }
        finally { if (attStream != null) await attStream.DisposeAsync(); }
    }

    public async Task<(bool Ok, string? Error, List<ReplaySummaryDto> Items)> GetServerReplaysAsync(bool asAdmin, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return (false, OfflineMode.BlockedMessage, []); // fully offline: no server communication
        var path = asAdmin
            ? $"{BaseUrl}/api/admin/replays?page=1&pageSize=100"
            : $"{BaseUrl}/api/replays/public?page=1&pageSize=100";
        try
        {
            using var resp = await Http.GetAsync(path, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return (false, ExtractMsg(err) ?? $"HTTP {(int)resp.StatusCode}", []);
            }
            var data = await resp.Content.ReadFromJsonAsync<ReplayListResponseDto>(cancellationToken: ct).ConfigureAwait(false);
            return (true, null, data?.Items ?? []);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, []);
        }
    }

    public async Task<(bool Ok, string? Error)> DownloadReplayAsync(long id, bool asAdmin, string destPath, CancellationToken ct = default)
    {
        if (OfflineMode.Enabled)
            return (false, OfflineMode.BlockedMessage); // fully offline: no server communication
        var url = asAdmin
            ? $"{BaseUrl}/api/admin/replays/{id}/download"
            : $"{BaseUrl}/api/replays/public/{id}/download";
        var tmp = destPath + ".tmp";
        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, $"HTTP {(int)resp.StatusCode}");

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }
            File.Move(tmp, destPath, overwrite: true);
            return (true, null);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return (false, ex.Message);
        }
    }

    private static string? ExtractMsg(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("message", out var m)) return m.GetString();
            if (doc.RootElement.TryGetProperty("Message", out var m2)) return m2.GetString();
        }
        catch { }
        return null;
    }

    private static HttpClient BuildClient(LauncherSettings s, string? token)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            MaxConnectionsPerServer = 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            // In offline mode never open a socket: fail fast at the transport layer with zero
            // DNS lookups (system or DoH) and zero TCP attempts.
            ConnectCallback = OfflineMode.Enabled
                ? static (_, _) => throw new InvalidOperationException(OfflineMode.BlockedMessage)
                : ConnectWithDnsResilienceAsync
        };

        if (s.AllowInsecureLocalhostDev)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (sender, _, _, errors) =>
            {
                if (errors == SslPolicyErrors.None) return true;
                if (sender is SslStream ssl)
                {
                    var host = ssl.TargetHostName;
                    return host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                           host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
                }
                return false;
            };
        }

        if (OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(6, 2))
            handler.SslOptions.EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12;

        var client = new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = TimeSpan.FromMinutes(10)
        };
        if (!string.IsNullOrWhiteSpace(token))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("StrongholdLegendsLauncher/1.0");
        return client;
    }

    private static readonly HttpClient DohHttp = new(new SocketsHttpHandler
    {
        SslOptions = { EnabledSslProtocols = OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(6, 2)
            ? System.Security.Authentication.SslProtocols.Tls12
            : System.Security.Authentication.SslProtocols.None },
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(3)
    };

    internal static bool IsPublicIpv4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        if (b[0] is 0 or 10 or 127) return false;
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false; // CGNAT
        if (b[0] == 169 && b[1] == 254) return false;               // Link-local
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;  // RFC1918
        if (b[0] == 192 && b[1] == 168) return false;               // RFC1918
        if (b[0] >= 224) return false;                              // Multicast / reserved
        return true;
    }

    internal static IPAddress[] ParseDohIpv4Response(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Answer", out var ans) || ans.ValueKind != JsonValueKind.Array)
                return [];
            var list = new List<IPAddress>();
            foreach (var item in ans.EnumerateArray())
            {
                if (item.TryGetProperty("type", out var t) && t.GetInt32() != 1) continue; // A record
                if (!item.TryGetProperty("data", out var d)) continue;
                var s = d.GetString();
                if (!string.IsNullOrWhiteSpace(s) && IPAddress.TryParse(s, out var ip) && IsPublicIpv4(ip))
                    list.Add(ip);
            }
            return [.. list];
        }
        catch
        {
            return [];
        }
    }

    private static bool IsTransientDnsError(SocketException ex)
        => ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain or SocketError.NoRecovery;

    private static async Task<IPAddress[]> ResolveWithDohFallbackAsync(string host, CancellationToken ct)
    {
        var endpoints = new[]
        {
            $"https://8.8.8.8/resolve?name={Uri.EscapeDataString(host)}&type=A",
            $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}&type=A"
        };
        foreach (var ep in endpoints)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, ep);
                req.Headers.Accept.ParseAdd("application/dns-json");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                using var resp = await DohHttp.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var ips = ParseDohIpv4Response(body);
                if (ips.Length > 0) return ips;
            }
            catch { }
        }
        return [];
    }

    private static readonly ConcurrentDictionary<string, (IPAddress[] Ips, DateTime ExpiresUtc)> DohCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim DohLookupLock = new(1, 1);

    private static async Task<IPAddress[]> ResolveWithDohFallbackCachedAsync(string host, CancellationToken ct)
    {
        if (DohCache.TryGetValue(host, out var cached) && cached.ExpiresUtc > DateTime.UtcNow && cached.Ips.Length > 0)
            return cached.Ips;

        await DohLookupLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DohCache.TryGetValue(host, out cached) && cached.ExpiresUtc > DateTime.UtcNow && cached.Ips.Length > 0)
                return cached.Ips;

            var ips = await ResolveWithDohFallbackAsync(host, ct).ConfigureAwait(false);
            if (ips.Length > 0)
                DohCache[host] = (ips, DateTime.UtcNow.AddMinutes(2));
            return ips;
        }
        finally
        {
            DohLookupLock.Release();
        }
    }

    private static async ValueTask<Stream> ConnectWithDnsResilienceAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var host = ctx.DnsEndPoint.Host;
        var port = ctx.DnsEndPoint.Port;
        IPAddress[] candidates;
        bool usedDohCache = false;

        if (IPAddress.TryParse(host, out var literal))
        {
            candidates = [literal];
        }
        else
        {
            SocketException? lastDnsErr = null;
            candidates = [];
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var all = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                    var v4 = all.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
                    var v6 = all.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6).ToArray();
                    candidates = [.. v4, .. v6];
                    if (candidates.Length > 0) break;
                }
                catch (SocketException ex) when (IsTransientDnsError(ex))
                {
                    lastDnsErr = ex;
                    if (attempt == 0)
                        await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }

            if (candidates.Length == 0 &&
                !host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                var dohIps = await ResolveWithDohFallbackCachedAsync(host, ct).ConfigureAwait(false);
                if (dohIps.Length > 0)
                {
                    candidates = dohIps;
                    usedDohCache = true;
                    TelemetryService.Instance.LogLocalOnly("warning", "network", "dns_doh_fallback",
                        $"System DNS failed ({lastDnsErr?.SocketErrorCode ?? SocketError.NoData}) for {host}; resolved {dohIps.Length} IPv4 via DoH.");
                }
                else
                {
                    throw lastDnsErr ?? new SocketException((int)SocketError.NoData);
                }
            }
            else if (candidates.Length == 0)
            {
                throw lastDnsErr ?? new SocketException((int)SocketError.HostNotFound);
            }
        }

        Exception? lastConnectErr = null;
        foreach (var ip in candidates)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(ip, port, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastConnectErr = ex;
                if (ct.IsCancellationRequested) throw;
            }
        }
        if (usedDohCache)
            DohCache.TryRemove(host, out _);
        throw lastConnectErr ?? new SocketException((int)SocketError.HostUnreachable);
    }

    public void Dispose() => Http.Dispose();
}
