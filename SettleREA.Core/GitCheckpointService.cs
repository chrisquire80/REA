using System.Diagnostics;

namespace SettleREA;

/// <summary>
/// Gestisce i checkpoint Git e il rollback sicuro sullo workspace Markdown di SettleREA.
/// </summary>
public static class GitCheckpointService
{
    public static bool IsGitAvailable()
    {
        var (ok, _) = RunGit(Environment.CurrentDirectory, "--version");
        return ok;
    }

    public static bool EnsureRepository(string workspaceDir)
    {
        Directory.CreateDirectory(workspaceDir);
        if (Directory.Exists(Path.Combine(workspaceDir, ".git")))
            return true;

        var (ok, _) = RunGit(workspaceDir, "init");
        if (!ok) return false;

        RunGit(workspaceDir, "config user.name \"SettleREA\"");
        RunGit(workspaceDir, "config user.email \"settle@norea.local\"");
        return true;
    }

    public static (bool Ok, string Message) CreateCheckpoint(string workspaceDir, string? message = null)
    {
        if (!EnsureRepository(workspaceDir))
            return (false, "Git non disponibile nel sistema.");

        var (addOk, addOut) = RunGit(workspaceDir, "add -A");
        if (!addOk) return (false, addOut);

        var (statusOk, statusOut) = RunGit(workspaceDir, "status --porcelain");
        if (statusOk && string.IsNullOrWhiteSpace(statusOut))
            return (true, "Nessuna modifica da salvare nel checkpoint.");

        string commitMsg = string.IsNullOrWhiteSpace(message)
            ? $"Checkpoint {DateTime.Now:yyyy-MM-dd HH:mm:ss}"
            : message.Trim().Replace("\"", "'");

        var (commitOk, commitOut) = RunGit(workspaceDir, $"commit -m \"{commitMsg}\"");
        return commitOk
            ? (true, $"Checkpoint creato: {commitMsg}")
            : (false, commitOut);
    }

    public static List<GitCheckpointInfo> ListCheckpoints(string workspaceDir, int limit = 30)
    {
        if (!Directory.Exists(Path.Combine(workspaceDir, ".git")))
            return [];

        var (ok, output) = RunGit(workspaceDir, $"log -n {Math.Clamp(limit, 1, 100)} --pretty=format:\"%h|%ad|%s\" --date=short");
        if (!ok || string.IsNullOrWhiteSpace(output))
            return [];

        var list = new List<GitCheckpointInfo>();
        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('|', 3);
            if (parts.Length == 3)
                list.Add(new GitCheckpointInfo(parts[0].Trim(), parts[1].Trim(), parts[2].Trim()));
        }
        return list;
    }

    public static (bool Ok, string Message) RollbackToCheckpoint(string workspaceDir, string commitHash)
    {
        if (string.IsNullOrWhiteSpace(commitHash))
            return (false, "Hash checkpoint non valido.");

        // Salva prima uno snapshot di sicurezza dello stato corrente
        CreateCheckpoint(workspaceDir, $"Pre-rollback safety ({DateTime.Now:HH:mm:ss})");

        string safeHash = new(commitHash.Trim().Where(char.IsLetterOrDigit).ToArray());
        var (ok, output) = RunGit(workspaceDir, $"checkout {safeHash} -- .");
        if (!ok) return (false, output);

        CreateCheckpoint(workspaceDir, $"Rollback a {safeHash}");
        return (true, $"Ripristinato stato del checkpoint {safeHash}.");
    }

    private static (bool Ok, string Output) RunGit(string workingDir, string args)
    {
        try
        {
            var psi = new ProcessStartInfo("git", args)
            {
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "Impossibile avviare git.");

            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(); } catch { }
                return (false, "Timeout esecuzione git.");
            }
            return (proc.ExitCode == 0, string.IsNullOrWhiteSpace(stdout) ? stderr.Trim() : stdout.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
