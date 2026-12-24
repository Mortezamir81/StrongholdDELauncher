using System.Net;
using System.Windows;
using System.Windows.Threading;
using StrongholdLauncher.Services;

namespace StrongholdLauncher;

public partial class App : Application
{
    public static string? PreviewOutputDir { get; private set; }
    private int _handlingDispatcherCrash;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Ensure TLS 1.2+ on older Windows 7 SP1 environments
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;

#if DEBUG
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i].Equals("--render-previews", StringComparison.OrdinalIgnoreCase))
                PreviewOutputDir = e.Args[i + 1];
        }
#endif

        TelemetryService.Instance.Initialize(uploadEnabled: PreviewOutputDir == null);
        HookGlobalExceptionHandlers();

        base.OnStartup(e);
    }

    private void HookGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (Interlocked.Exchange(ref _handlingDispatcherCrash, 1) != 0)
        {
            e.Handled = true;
            return;
        }

        try
        {
            var reportId = TelemetryService.Instance.ReportException(
                e.Exception,
                source: "launcher",
                category: "unhandled_dispatcher",
                severity: "fatal",
                customMessage: "Unhandled WPF UI thread exception",
                logBundle: TelemetryService.BuildLauncherLogBundle(includeDownloadLog: true),
                blockBrieflyOnFatal: true);

            if (PreviewOutputDir == null)
            {
                var shortId = string.IsNullOrEmpty(reportId) ? "—" : reportId[..Math.Min(10, reportId.Length)];
                var result = MessageBox.Show(
                    $"یک خطای غیرمنتظره در لانچر رخ داد.\n\n" +
                    $"گزارش فنی خطا با شناسه زیر در فایل لاگ ذخیره شد و به‌صورت خودکار برای پشتیبانی ارسال می‌شود:\n" +
                    $"کد پیگیری: {shortId}\n\n" +
                    $"آیا می‌خواهید لانچر بسته شود؟ (پیشنهاد می‌شود «بله» را بزنید تا لانچر در وضعیت سالم دوباره اجرا شود.)",
                    "خطای غیرمنتظره — Stronghold Legends Launcher",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Error,
                    MessageBoxResult.Yes,
                    MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);

                if (result == MessageBoxResult.Yes)
                {
                    e.Handled = true;
                    Shutdown(1);
                    return;
                }
            }

            e.Handled = true;
        }
        catch
        {
            e.Handled = true;
        }
        finally
        {
            Interlocked.Exchange(ref _handlingDispatcherCrash, 0);
        }
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            if (e.ExceptionObject is Exception ex)
            {
                TelemetryService.Instance.ReportException(
                    ex,
                    source: "launcher",
                    category: "unhandled_domain",
                    severity: "fatal",
                    customMessage: $"Unhandled AppDomain exception (IsTerminating={e.IsTerminating})",
                    logBundle: TelemetryService.BuildLauncherLogBundle(includeDownloadLog: true),
                    blockBrieflyOnFatal: true);
            }
            else
            {
                TelemetryService.Instance.ReportEvent(
                    source: "launcher",
                    severity: "fatal",
                    category: "unhandled_domain",
                    errorType: "NonExceptionObject",
                    message: $"Unhandled non-Exception object: {e.ExceptionObject} (IsTerminating={e.IsTerminating})",
                    logBundle: TelemetryService.BuildLauncherLogBundle(includeDownloadLog: true),
                    blockBrieflyOnFatal: true);
            }
        }
        catch { }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            var agg = e.Exception.Flatten();
            var realErrors = agg.InnerExceptions.Where(x => x is not OperationCanceledException).ToList();
            if (realErrors.Count > 0)
            {
                var first = realErrors[0];
                TelemetryService.Instance.ReportException(
                    first,
                    source: "launcher",
                    category: "unobserved_task",
                    severity: "error",
                    customMessage: realErrors.Count > 1
                        ? $"Unobserved background task exception (+{realErrors.Count - 1} more)"
                        : "Unobserved background task exception",
                    skipIfTransientOffline: true);
            }
            e.SetObserved();
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            // Quick best-effort flush of any pending error reports before exit
            TelemetryService.Instance.FlushBlockingForCrash(TimeSpan.FromMilliseconds(1500));
            TelemetryService.Instance.Dispose();
        }
        catch { }
        base.OnExit(e);
    }
}
