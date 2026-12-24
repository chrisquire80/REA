namespace SettleREA;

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

            string? workspaceDir = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--workspace", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    workspaceDir = args[++i];
                else if (!args[i].StartsWith("--", StringComparison.Ordinal) && Directory.Exists(args[i]) && workspaceDir == null)
                    workspaceDir = args[i];
            }

            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm(workspaceDir));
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
            "NOREA", "SettleREA", "error.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"{DateTime.Now:O}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }

        MessageBox.Show(
            $"Si è verificato un errore inatteso in SettleREA:\n\n{exception.Message}",
            "SettleREA",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }
}
