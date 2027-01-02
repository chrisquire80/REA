namespace EverythingREA;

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
            string? exportContentDir = null;
            string? contentQuery = null;
            var queryParts = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--export-preview", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    exportDir = args[++i];
                else if (args[i].Equals("--export-content-preview", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    exportContentDir = args[++i];
                else if (args[i].Equals("--query", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    contentQuery = args[++i];
                else if (!args[i].StartsWith("--", StringComparison.Ordinal))
                    queryParts.Add(args[i]);
            }

            string initialQuery = string.Join(" ", queryParts);
            ApplicationConfiguration.Initialize();

            if (!string.IsNullOrWhiteSpace(exportContentDir))
            {
                using var previewForm = new MainForm("", settingsOverride: null, autoIndexOnShow: false);
                previewForm.Show();
                Application.DoEvents();
                previewForm.RunExportContentPreview(exportContentDir, contentQuery ?? initialQuery);
                return;
            }

            if (!string.IsNullOrWhiteSpace(exportDir))
            {
                using var previewForm = new MainForm(initialQuery, settingsOverride: null, autoIndexOnShow: false);
                previewForm.Show();
                Application.DoEvents();
                previewForm.RunExportPreview(exportDir);
                return;
            }

            Application.Run(new MainForm(initialQuery));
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
            "NOREA", "EverythingREA", "error.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"{DateTime.Now:O}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }

        MessageBox.Show(
            $"Si è verificato un errore inatteso in EverythingREA:\n\n{exception.Message}",
            "EverythingREA",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }
}
