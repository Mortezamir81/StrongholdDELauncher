namespace StrongholdLauncher.Services;

/// <summary>
/// Central, process-wide gate for the launcher's fully-offline mode.
///
/// When <see cref="Enabled"/> is true the launcher never communicates with any server:
/// every HTTP API call is short-circuited before any DNS/TCP work, telemetry reports are
/// kept local-only, and network-dependent subsystems (live pulse sync, update checks,
/// announcements, auth, tickets, replay downloads) are skipped entirely.
/// Game content must already be present in the configured install directory.
/// </summary>
public static class OfflineMode
{
    /// <summary>When true, the launcher runs completely offline with zero server communication.</summary>
    public static volatile bool Enabled;

    /// <summary>User-facing message shown when an online-only action is blocked in offline mode.</summary>
    public static string BlockedMessage =>
        "در حالت آفلاین، این عمل نیازمند ارتباط با سرور است و امکان انجام ندارد.";
}
