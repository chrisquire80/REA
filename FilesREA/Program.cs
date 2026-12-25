namespace FilesREA;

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

            string? exportDir = GetArgValue(args, "--export-preview");
            string? initialPath = args.FirstOrDefault(a =>
                !a.StartsWith("--", StringComparison.Ordinal) &&
                !string.Equals(a, exportDir, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(a));

            ApplicationConfiguration.Initialize();

            if (!string.IsNullOrWhiteSpace(exportDir))
            {
                using var previewForm = new MainForm(initialPath);
                previewForm.Show();
                Application.DoEvents();
                previewForm.ExportPreviews(exportDir);
                return;
            }

            Application.Run(new MainForm(initialPath));
        }
        catch (Exception exception)
        {
            ReportUnhandledException(exception);
        }
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static void ReportUnhandledException(Exception exception)
    {
        if (Interlocked.Exchange(ref _exceptionReported, 1) != 0) return;

        string logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NOREA", "FilesREA", "error.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"{DateTime.Now:O}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }

        MessageBox.Show(
            $"Si è verificato un errore inatteso in FilesREA:\n\n{exception.Message}",
            "FilesREA",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }
}
