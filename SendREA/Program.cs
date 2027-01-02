using NoreaDesign;

namespace SendREA;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        string? exportDir = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--export-preview", StringComparison.OrdinalIgnoreCase))
            {
                exportDir = args[i + 1];
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(exportDir))
        {
            var settings = new SendSettings
            {
                Alias = "PC-Ufficio-NOREA",
                DestinationDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "SendREA"),
                EnableUdpDiscovery = false,
                AllowLoopbackForTests = true
            };
            using var identity = SendIdentity.CreateNew(persistInUserKeyStore: false);
            using var form = new MainForm(identity, settings, autoLoadInterfaces: true, initialPalette: NoreaStyles.Dark)
            {
                Opacity = 0,
                ShowInTaskbar = false
            };
            form.Show();
            Application.DoEvents();
            form.RunExportPreview(exportDir);
            form.Close();
            return 0;
        }

        using var persistedIdentity = SendIdentityStore.LoadOrCreate();
        var defaultSettings = new SendSettings();
        Application.Run(new MainForm(persistedIdentity, defaultSettings));
        return 0;
    }
}
