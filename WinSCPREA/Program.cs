using NoreaDesign;

namespace WinSCPREA;

internal static class Program
{
    private static int _exceptionReported;

    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) => ReportUnhandledException(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception exception)
                    ReportUnhandledException(exception);
            };

            string? exportDir = null;
            string? localDir = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--export-preview", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    exportDir = args[++i];
                else if (args[i].Equals("--local-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    localDir = args[++i];
            }

            ApplicationConfiguration.Initialize();

            if (!string.IsNullOrWhiteSpace(exportDir))
            {
                using var previewForm = new MainForm(localDirOverride: localDir, initialPalette: NoreaStyles.Dark);
                previewForm.Show();
                Application.DoEvents();
                previewForm.RunExportPreview(exportDir);
                return;
            }

            Application.Run(new MainForm(localDirOverride: localDir));
        }
        catch (Exception exception)
        {
            ReportUnhandledException(exception);
        }
    }

    private static void ReportUnhandledException(Exception exception)
    {
        if (Interlocked.Exchange(ref _exceptionReported, 1) != 0) return;

        string logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NOREA", "WinSCPREA", "error.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"{DateTime.Now:O}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }

        try
        {
            MessageBox.Show(
                $"WinSCPREA si è interrotto a causa di un errore.\n\n{exception.Message}\n\nDettagli registrati in:\n{logPath}",
                "Errore WinSCPREA", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch { }
    }
}
