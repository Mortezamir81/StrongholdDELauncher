using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using StrongholdLauncher.Core.Models;
using StrongholdLauncher.Core.Security;

namespace StrongholdLauncher.Services;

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

    public string BuildObjectUrl(string gameId, string objectPath)
    {
        if (!PathSafety.TryNormalizeRelative(objectPath, out var clean))
            throw new InvalidOperationException($"Unsafe objectPath: {objectPath}");
        return $"{BaseUrl}/api/game/{Uri.EscapeDataString(gameId)}/objects/{clean}";
    }

    public string ResolveMediaUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;
        if (rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return rawUrl;
        return $"{BaseUrl}/{(rawUrl.TrimStart('/'))}";
    }

    public async Task<(GameManifest Manifest, bool SignatureValid)> GetSignedManifestAsync(string gameId, CancellationToken ct = default)
    {
        var env = await Http.GetFromJsonAsync<SignedManifestEnvelope>(
            $"{BaseUrl}/api/game/{Uri.EscapeDataString(gameId)}/manifest", ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("مانیفست بازی خالی است.");

        bool sigValid = false;
        if (!string.IsNullOrWhiteSpace(_settings.ManifestPublicKeyBase64))
        {
            sigValid = ManifestSigner.VerifyUtf8(env.ManifestJson, env.SignatureBase64, _settings.ManifestPublicKeyBase64);
            if (_settings.RequireManifestSignature && !sigValid)
                throw new InvalidDataException("امضای دیجیتال مانیفست نامعتبر است! عملیات برای امنیت متوقف شد.");
        }
        else if (_settings.RequireManifestSignature)
        {
            throw new InvalidDataException("کلید عمومی امضای مانیفست در تنظیمات لانچر وارد نشده است.");
        }

        var manifest = JsonSerializer.Deserialize<GameManifest>(env.ManifestJson)
            ?? throw new InvalidDataException("ساختار مانیفست قابل خواندن نیست.");
        return (manifest, sigValid);
    }

    public async Task<GameContentDto?> GetContentAsync(string gameId, CancellationToken ct = default)
    {
        try
        {
            return await Http.GetFromJsonAsync<GameContentDto>(
                $"{BaseUrl}/api/game/{Uri.EscapeDataString(gameId)}/content", ct).ConfigureAwait(false);
        }
        catch { return null; }
    }

    // --- Auth ---
    public async Task<(bool Ok, string? Error, StoredSession? Session)> LoginAsync(string username, string password, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.PostAsJsonAsync($"{BaseUrl}/api/auth/login", new { username, password }, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, ExtractMsg(text) ?? "ورود ناموفق بود.", null);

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
        catch (Exception ex) { return (false, $"خطا در ارتباط با سرور: {ex.Message}", null); }
    }

    public async Task<(bool Ok, string? Error, StoredSession? Session)> RegisterAsync(
        string username, string email, string phone, string password, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.PostAsJsonAsync($"{BaseUrl}/api/auth/register", new { username, email, phone, password }, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, ExtractMsg(text) ?? "ثبت‌نام ناموفق بود.", null);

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
        catch (Exception ex) { return (false, $"خطا در ارتباط با سرور: {ex.Message}", null); }
    }

    public async Task LogoutAsync()
    {
        try { using var _ = await Http.PostAsync($"{BaseUrl}/api/auth/logout", null).ConfigureAwait(false); } catch { }
    }

    // --- Tickets ---
    public async Task<List<TicketSummaryDto>> GetMyTicketsAsync(CancellationToken ct = default)
    {
        return await Http.GetFromJsonAsync<List<TicketSummaryDto>>($"{BaseUrl}/api/tickets/mine", ct).ConfigureAwait(false) ?? [];
    }

    public async Task<TicketDetailDto?> GetTicketDetailAsync(long id, CancellationToken ct = default)
    {
        return await Http.GetFromJsonAsync<TicketDetailDto>($"{BaseUrl}/api/tickets/{id}", ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string? Error, long Id)> CreateTicketAsync(
        string title, string category, string body, string? systemInfo, string? attachmentPath, CancellationToken ct = default)
    {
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
                return (false, ExtractMsg(text) ?? "ثبت تیکت ناموفق بود.", 0);
            using var doc = JsonDocument.Parse(text);
            return (true, null, doc.RootElement.GetProperty("id").GetInt64());
        }
        catch (Exception ex) { return (false, ex.Message, 0); }
        finally { if (attStream != null) await attStream.DisposeAsync(); }
    }

    public async Task<(bool Ok, string? Error)> ReplyTicketAsync(long id, string body, string? attachmentPath, CancellationToken ct = default)
    {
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
            return resp.IsSuccessStatusCode ? (true, null) : (false, ExtractMsg(text) ?? "ارسال پاسخ ناموفق بود.");
        }
        catch (Exception ex) { return (false, ex.Message); }
        finally { if (attStream != null) await attStream.DisposeAsync(); }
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
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        };

        if (s.AllowInsecureLocalhostDev)
        {
            handler.ServerCertificateCustomValidationCallback = (req, _, _, errors) =>
            {
                if (errors == System.Net.Security.SslPolicyErrors.None) return true;
                var host = req.RequestUri?.Host ?? "";
                return host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                       host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
            };
        }

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        if (!string.IsNullOrWhiteSpace(token))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("StrongholdLegendsLauncher/1.0");
        return client;
    }

    public void Dispose() => Http.Dispose();
}
