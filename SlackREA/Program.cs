using NoreaDesign;

namespace SlackREA;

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

            string? workspacePath = null;
            string? exportDir = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--workspace", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    workspacePath = args[++i];
                else if (args[i].Equals("--export-preview", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    exportDir = args[++i];
            }

            ApplicationConfiguration.Initialize();

            if (!string.IsNullOrWhiteSpace(exportDir))
            {
                using var previewForm = new MainForm(workspacePath, initialPalette: NoreaStyles.Dark);
                previewForm.Show();
                Application.DoEvents();
                previewForm.ExportPreview(exportDir);
                return;
            }

            Application.Run(new MainForm(workspacePath));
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
            "NOREA", "SlackREA", "error.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"[{DateTime.UtcNow:O}] {exception}\n\n");
        }
        catch { }

        MessageBox.Show(
            $"Errore imprevisto in SlackREA:\n{exception.Message}\n\nLog: {logPath}",
            "SlackREA — Errore",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }
}
