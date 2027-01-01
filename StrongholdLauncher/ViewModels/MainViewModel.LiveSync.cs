using System.Windows.Threading;
using StrongholdLauncher.Core.Models;
using StrongholdLauncher.Services;

namespace StrongholdLauncher.ViewModels;

/// <summary>
/// Lightweight, zero-socket live synchronization driven by GET /api/pulse/{gameId} with HTTP ETag/304.
/// - Foreground focused window: checks every ~5s (+0..2s jitter)
/// - Visible unfocused window (e.g. side-by-side / Monitor 2): checks every ~12s (+0..2s jitter)
/// - Minimized window: slows to ~60s
/// - Window reactivated: checks immediately if >=2s elapsed since last poll
/// - Offline / server errors: exponential backoff 10s -> 20s -> 40s -> 90s
/// Heavy payloads (launcher check, 4.4 MB signed game manifest, content.json, announcements list)
/// are ONLY fetched when their individual stamp actually changes.
/// </summary>
public sealed partial class MainViewModel
{
    private const int PulseForegroundSec = 5;
    private const int PulseUnfocusedVisibleSec = 12;
    private const int PulseMinimizedSec = 60;
    private const int PulseMaxBackoffSec = 90;
    private const int PulseFocusMinGapSec = 2;

    private DispatcherTimer? _livePulseTimer;
    private bool _liveSyncStarted;
    private bool _isLiveSyncRunning;
    private bool _isWindowForeground = true;
    private bool _isWindowMinimized;
    private int _pulseBackoffSec;
    private DateTime _lastPulseAttemptUtc = DateTime.MinValue;
    private string? _lastPulseETag;
    private string? _lastLauncherStamp;
    private string? _lastGameManifestStamp;
    private string? _lastContentStamp;
    private string? _lastAnnouncementsStamp;
    private bool _pulseEndpointMissing;
    private readonly Random _pulseJitter = new();

    private void InitializeLiveSyncSubsystem(bool skipOnlineInit)
    {
        // In offline mode the pulse poller never starts — nothing may reach the server.
        if (skipOnlineInit || OfflineMode.Enabled || _liveSyncStarted) return;
        _liveSyncStarted = true;

        _livePulseTimer = new DispatcherTimer();
        _livePulseTimer.Tick += async (_, _) => await RunLivePulseAsync(force: false);
        ScheduleNextPulse(explicitBaseSec: PulseForegroundSec);
    }

    public void OnWindowPresenceChanged(bool isActive, bool isMinimized)
    {
        _isWindowForeground = isActive && !isMinimized;
        _isWindowMinimized = isMinimized;
        if (!_liveSyncStarted) return;

        if (_isWindowForeground)
        {
            var elapsed = (DateTime.UtcNow - _lastPulseAttemptUtc).TotalSeconds;
            if (elapsed >= PulseFocusMinGapSec && !_isLiveSyncRunning)
                _ = RunLivePulseAsync(force: true);
            else
                ScheduleNextPulse(Math.Max(1, PulseForegroundSec - (int)elapsed));
        }
        else
        {
            ScheduleNextPulse(isMinimized ? PulseMinimizedSec : PulseUnfocusedVisibleSec);
        }
    }

    private void ScheduleNextPulse(int? explicitBaseSec = null)
    {
        if (_livePulseTimer == null) return;
        int baseSec = explicitBaseSec
            ?? (_pulseBackoffSec > 0
                ? _pulseBackoffSec
                : (_isWindowForeground
                    ? PulseForegroundSec
                    : (_isWindowMinimized ? PulseMinimizedSec : PulseUnfocusedVisibleSec)));
        int jitter = _isWindowMinimized ? _pulseJitter.Next(0, 5) : _pulseJitter.Next(0, 2);
        _livePulseTimer.Stop();
        _livePulseTimer.Interval = TimeSpan.FromSeconds(Math.Max(2, baseSec + jitter));
        _livePulseTimer.Start();
    }

    private void ResetLivePulseBaseline(ApiClient.PulseFetchResult? initialPulse)
    {
        // Called right after startup/manual InitializeOnlineAsync so even changes occurring seconds
        // after launch trigger an immediate fetch on the very next pulse.
        _pulseBackoffSec = 0;
        _pulseEndpointMissing = initialPulse?.EndpointMissing ?? false;
        _lastPulseAttemptUtc = DateTime.UtcNow;
        if (initialPulse is { Ok: true, NotModified: false, Pulse: { } p })
        {
            _lastPulseETag = initialPulse.ETag;
            _lastLauncherStamp = p.LauncherStamp;
            _lastGameManifestStamp = p.GameManifestStamp;
            _lastContentStamp = p.ContentStamp;
            _lastAnnouncementsStamp = p.AnnouncementsStamp;
        }
        else
        {
            _lastPulseETag = null;
        }
    }

    private async Task RunLivePulseAsync(bool force)
    {
        if (_isLiveSyncRunning) return;
        if (!force && (DateTime.UtcNow - _lastPulseAttemptUtc).TotalSeconds < 2) return;

        _isLiveSyncRunning = true;
        _lastPulseAttemptUtc = DateTime.UtcNow;
        try
        {
            var result = await _api.GetPulseAsync(GameId, _lastPulseETag);

            // Graceful fallback for older servers that don't have /api/pulse yet:
            // quietly refresh announcements + launcher check every ~60s without spamming errors.
            if (result.EndpointMissing)
            {
                _pulseEndpointMissing = true;
                _pulseBackoffSec = 60;
                if (!_isApplyingLauncherUpdate)
                {
                    var fallbackUpd = await _launcherUpdater.CheckAsync();
                    if (fallbackUpd != null) ApplyLauncherUpdateInfo(fallbackUpd);
                }
                await RefreshAnnouncementsSilentAsync();
                return;
            }

            if (!result.Ok)
            {
                _pulseBackoffSec = _pulseBackoffSec == 0
                    ? PulseForegroundSec * 2
                    : Math.Min(PulseMaxBackoffSec, _pulseBackoffSec * 2);
                IsServerOnline = false;
                return;
            }

            // Server responded cleanly (200 or 304)
            _pulseBackoffSec = 0;
            bool wasOffline = !IsServerOnline;
            IsServerOnline = true;

            if (result.NotModified)
                return;

            var p = result.Pulse;
            if (p == null) return;

            bool isFirstPulse = _lastLauncherStamp == null && _lastGameManifestStamp == null
                                && _lastContentStamp == null && _lastAnnouncementsStamp == null;

            bool launcherChanged = !string.Equals(_lastLauncherStamp, p.LauncherStamp, StringComparison.Ordinal);
            bool gameChanged = !string.Equals(_lastGameManifestStamp, p.GameManifestStamp, StringComparison.Ordinal);
            bool contentChanged = !string.Equals(_lastContentStamp, p.ContentStamp, StringComparison.Ordinal);
            bool annChanged = !string.Equals(_lastAnnouncementsStamp, p.AnnouncementsStamp, StringComparison.Ordinal);

            var currentStamps = new LivePulseStamps(
                _lastPulseETag, _lastLauncherStamp, _lastGameManifestStamp, _lastContentStamp, _lastAnnouncementsStamp);
            var incomingStamps = new LivePulseStamps(
                result.ETag, p.LauncherStamp, p.GameManifestStamp, p.ContentStamp, p.AnnouncementsStamp);

            // On the very first pulse right after InitializeOnlineAsync succeeded, only record the baseline
            // unless we were previously offline and need to catch up.
            if (isFirstPulse && !wasOffline)
            {
                ApplyMergedPulseStamps(MergePulseStamps(currentStamps, incomingStamps, true, true, true, true));
                return;
            }

            bool needAnn = annChanged || wasOffline;
            bool needLauncher = launcherChanged || wasOffline;
            bool needGame = gameChanged || wasOffline;
            bool needContent = contentChanged || wasOffline;

            Task<bool>? annTask = needAnn ? RefreshAnnouncementsSilentAsync() : null;
            Task<bool>? launcherTask = (needLauncher && !_isApplyingLauncherUpdate) ? RefreshLauncherUpdateLiveAsync() : null;
            Task<bool>? gameTask = (needGame && !_isBusy) ? RefreshGameManifestLiveAsync() : null;
            Task<bool>? contentTask = needContent ? RefreshContentLiveAsync() : null;

            var pending = new List<Task>();
            if (annTask != null) pending.Add(annTask);
            if (launcherTask != null) pending.Add(launcherTask);
            if (gameTask != null) pending.Add(gameTask);
            if (contentTask != null) pending.Add(contentTask);
            if (pending.Count > 0)
                await Task.WhenAll(pending);

            bool annHandled = !needAnn || (annTask?.Result ?? false);
            bool launcherHandled = !needLauncher || (launcherTask?.Result ?? false);
            bool gameHandled = !needGame || (gameTask?.Result ?? false);
            bool contentHandled = !needContent || (contentTask?.Result ?? false);

            ApplyMergedPulseStamps(MergePulseStamps(currentStamps, incomingStamps, launcherHandled, gameHandled, contentHandled, annHandled));
        }
        catch
        {
            _pulseBackoffSec = _pulseBackoffSec == 0
                ? PulseForegroundSec * 2
                : Math.Min(PulseMaxBackoffSec, _pulseBackoffSec * 2);
        }
        finally
        {
            _isLiveSyncRunning = false;
            ScheduleNextPulse();
        }
    }

    internal readonly record struct LivePulseStamps(
        string? ETag,
        string? Launcher,
        string? GameManifest,
        string? Content,
        string? Announcements);

    internal static LivePulseStamps MergePulseStamps(
        LivePulseStamps current,
        LivePulseStamps incoming,
        bool launcherHandled,
        bool gameHandled,
        bool contentHandled,
        bool annHandled)
    {
        bool allHandled = launcherHandled && gameHandled && contentHandled && annHandled;
        return new LivePulseStamps(
            ETag: allHandled ? incoming.ETag : current.ETag,
            Launcher: launcherHandled ? incoming.Launcher : current.Launcher,
            GameManifest: gameHandled ? incoming.GameManifest : current.GameManifest,
            Content: contentHandled ? incoming.Content : current.Content,
            Announcements: annHandled ? incoming.Announcements : current.Announcements);
    }

    private void ApplyMergedPulseStamps(LivePulseStamps merged)
    {
        _lastPulseETag = merged.ETag;
        _lastLauncherStamp = merged.Launcher;
        _lastGameManifestStamp = merged.GameManifest;
        _lastContentStamp = merged.Content;
        _lastAnnouncementsStamp = merged.Announcements;
    }

    private async Task<bool> RefreshAnnouncementsSilentAsync()
    {
        var items = await _api.GetAnnouncementsAsync(30);
        if (items == null) return false;
        _announcementsLoadedOnce = true;
        ApplyAnnouncements(items);
        return true;
    }

    private async Task<bool> RefreshLauncherUpdateLiveAsync()
    {
        var upd = await _launcherUpdater.CheckAsync();
        if (upd == null) return false;
        ApplyLauncherUpdateInfo(upd);
        return true;
    }

    private async Task<bool> RefreshGameManifestLiveAsync()
    {
        try
        {
            var (manifest, _) = await _api.GetSignedManifestAsync(GameId);
            ApplyGameManifest(manifest);
            UpdatePrimaryButtonLabel();
            return true;
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "launcher", "live_manifest_refresh_error", "Live manifest refresh failed", ex);
            return false;
        }
    }

    private async Task<bool> RefreshContentLiveAsync()
    {
        var content = await _api.GetContentAsync(GameId);
        if (content == null) return false;
        ApplyContent(content);
        return true;
    }
}
