using System.Net;
using System.Windows;

namespace StrongholdLauncher;

public partial class App : Application
{
    public static string? PreviewOutputDir { get; private set; }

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

        base.OnStartup(e);
    }
}
