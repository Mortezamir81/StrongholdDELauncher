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
        if (skipOnlineInit || _liveSyncStarted) return;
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

            _lastPulseETag = result.ETag;
            var p = result.Pulse;
            if (p == null) return;

            bool isFirstPulse = _lastLauncherStamp == null && _lastGameManifestStamp == null
                                && _lastContentStamp == null && _lastAnnouncementsStamp == null;

            bool launcherChanged = !string.Equals(_lastLauncherStamp, p.LauncherStamp, StringComparison.Ordinal);
            bool gameChanged = !string.Equals(_lastGameManifestStamp, p.GameManifestStamp, StringComparison.Ordinal);
            bool contentChanged = !string.Equals(_lastContentStamp, p.ContentStamp, StringComparison.Ordinal);
            bool annChanged = !string.Equals(_lastAnnouncementsStamp, p.AnnouncementsStamp, StringComparison.Ordinal);

            _lastLauncherStamp = p.LauncherStamp;
            _lastGameManifestStamp = p.GameManifestStamp;
            _lastContentStamp = p.ContentStamp;
            _lastAnnouncementsStamp = p.AnnouncementsStamp;

            // On the very first pulse right after InitializeOnlineAsync succeeded, only record the baseline
            // unless we were previously offline and need to catch up.
            if (isFirstPulse && !wasOffline)
                return;

            var tasks = new List<Task>();

            if (annChanged || wasOffline)
                tasks.Add(RefreshAnnouncementsSilentAsync());

            if ((launcherChanged || wasOffline) && !_isApplyingLauncherUpdate)
                tasks.Add(RefreshLauncherUpdateLiveAsync());

            if ((gameChanged || wasOffline) && !_isBusy)
                tasks.Add(RefreshGameManifestLiveAsync());

            if (contentChanged || wasOffline)
                tasks.Add(RefreshContentLiveAsync());

            if (tasks.Count > 0)
                await Task.WhenAll(tasks);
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

    private async Task RefreshAnnouncementsSilentAsync()
    {
        var items = await _api.GetAnnouncementsAsync(30);
        if (items != null)
        {
            _announcementsLoadedOnce = true;
            ApplyAnnouncements(items);
        }
    }

    private async Task RefreshLauncherUpdateLiveAsync()
    {
        var upd = await _launcherUpdater.CheckAsync();
        if (upd != null) ApplyLauncherUpdateInfo(upd);
    }

    private async Task RefreshGameManifestLiveAsync()
    {
        try
        {
            var (manifest, _) = await _api.GetSignedManifestAsync(GameId);
            ApplyGameManifest(manifest);
            UpdatePrimaryButtonLabel();
        }
        catch (Exception ex)
        {
            TelemetryService.Instance.LogLocalOnly("warning", "launcher", "live_manifest_refresh_error", "Live manifest refresh failed", ex);
        }
    }

    private async Task RefreshContentLiveAsync()
    {
        var content = await _api.GetContentAsync(GameId);
        if (content != null) ApplyContent(content);
    }
}
