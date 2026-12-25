namespace TriliumREA;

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

            string? vaultPath = null;
            string? exportDir = null;
            string? initialQuery = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--vault", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    vaultPath = args[++i];
                }
                else if (args[i].Equals("--export-preview", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    exportDir = args[++i];
                }
                else if (!args[i].StartsWith("--", StringComparison.Ordinal) && initialQuery == null)
                {
                    initialQuery = args[i];
                }
            }

            ApplicationConfiguration.Initialize();

            if (!string.IsNullOrWhiteSpace(exportDir))
            {
                using var previewForm = new MainForm(vaultPath, initialQuery);
                previewForm.Show();
                Application.DoEvents();
                previewForm.ExportPreviews(exportDir);
                return;
            }

            Application.Run(new MainForm(vaultPath, initialQuery));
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
            "NOREA", "TriliumREA", "error.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"{DateTime.Now:O}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }

        MessageBox.Show(
            $"Si è verificato un errore inatteso in TriliumREA:\n\n{exception.Message}",
            "TriliumREA",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }
}
