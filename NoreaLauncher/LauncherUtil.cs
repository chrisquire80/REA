using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NoreaLauncher;

public static class LauncherUtil
{
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        UIntPtr wParam,
        string lParam,
        uint fuFlags,
        uint uTimeout,
        out UIntPtr lpdwResult);

    private const int HWND_BROADCAST = 0xffff;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    public static string AnonymizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData) && path.StartsWith(localAppData, StringComparison.OrdinalIgnoreCase))
            return "%LocalAppData%" + path[localAppData.Length..];

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData) && path.StartsWith(appData, StringComparison.OrdinalIgnoreCase))
            return "%AppData%" + path[appData.Length..];

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile) && path.StartsWith(userProfile, StringComparison.OrdinalIgnoreCase))
            return "%UserProfile%" + path[userProfile.Length..];

        return path;
    }

    public static (string Prefix, string Suffix) SplitReaName(string id)
    {
        if (string.IsNullOrEmpty(id)) return ("", "");
        if (id.EndsWith("REA", StringComparison.OrdinalIgnoreCase) && id.Length > 3)
            return (id[..^3], id[^3..].ToUpperInvariant());
        return (id, "");
    }

    public static string NormalizeVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion)) return "v1.0.0";
        string clean = rawVersion.Trim();
        if (clean.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            return "v" + clean[1..].ToLowerInvariant();
        return "v" + clean.ToLowerInvariant();
    }

    public static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexStringLower(hash);
    }

    public static int CompareVersions(string v1, string v2)
    {
        static (Version? Core, string Pre) SplitSemVer(string raw)
        {
            string s = raw.Trim().TrimStart('v', 'V');
            int plusIdx = s.IndexOf('+');
            if (plusIdx >= 0) s = s[..plusIdx];
            int dashIdx = s.IndexOf('-');
            string coreStr = dashIdx >= 0 ? s[..dashIdx] : s;
            string pre = dashIdx >= 0 ? s[(dashIdx + 1)..] : "";
            return (Version.TryParse(coreStr, out var v) ? v : null, pre);
        }

        static Version NormalizeCore(Version v) =>
            new(v.Major, v.Minor, v.Build < 0 ? 0 : v.Build, v.Revision < 0 ? 0 : v.Revision);

        var (core1, pre1) = SplitSemVer(v1);
        var (core2, pre2) = SplitSemVer(v2);

        if (core1 is not null && core2 is not null)
        {
            int cmp = NormalizeCore(core1).CompareTo(NormalizeCore(core2));
            if (cmp != 0) return cmp;

            bool empty1 = string.IsNullOrEmpty(pre1);
            bool empty2 = string.IsNullOrEmpty(pre2);
            if (empty1 && empty2) return 0;
            if (empty1) return 1;
            if (empty2) return -1;

            string[] seg1 = pre1.Split('.');
            string[] seg2 = pre2.Split('.');
            int count = Math.Min(seg1.Length, seg2.Length);
            for (int i = 0; i < count; i++)
            {
                bool num1 = int.TryParse(seg1[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n1);
                bool num2 = int.TryParse(seg2[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n2);
                int segCmp = (num1 && num2) ? n1.CompareTo(n2)
                    : num1 ? -1
                    : num2 ? 1
                    : string.Compare(seg1[i], seg2[i], StringComparison.OrdinalIgnoreCase);
                if (segCmp != 0) return segCmp;
            }
            return seg1.Length.CompareTo(seg2.Length);
        }

        string c1 = v1.Trim().TrimStart('v', 'V');
        string c2 = v2.Trim().TrimStart('v', 'V');
        return string.Compare(c1, c2, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPathConfigured()
    {
        try
        {
            var userPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
            var paths = userPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string npDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "NotepadREA");
            return paths.Any(p => string.Equals(p.TrimEnd('\\', '/'), npDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    public static bool SetUserPathConfigured(bool enable)
    {
        try
        {
            var userPath = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
            var paths = userPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

            string npDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "NotepadREA");
            string noreaDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "NOREA");

            paths.RemoveAll(p => string.Equals(p.TrimEnd('\\', '/'), npDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(p.TrimEnd('\\', '/'), noreaDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));

            if (enable)
            {
                if (Directory.Exists(npDir)) paths.Add(npDir);
                if (Directory.Exists(noreaDir)) paths.Add(noreaDir);
            }

            Environment.SetEnvironmentVariable("Path", string.Join(";", paths), EnvironmentVariableTarget.User);
            BroadcastEnvironmentChange();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Errore durante la configurazione del PATH utente", ex);
            return false;
        }
    }

    public static void BroadcastEnvironmentChange()
    {
        try
        {
            SendMessageTimeout(
                (IntPtr)HWND_BROADCAST,
                WM_SETTINGCHANGE,
                UIntPtr.Zero,
                "Environment",
                SMTO_ABORTIFHUNG,
                1500,
                out _);
        }
        catch { }
    }

    public static List<string> GetRecentFiles(string appId)
    {
        var list = new List<string>();
        try
        {
            if (string.Equals(appId, "NotepadREA", StringComparison.OrdinalIgnoreCase))
            {
                string settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NotepadREA", "settings.json");
                if (File.Exists(settingsPath))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settingsPath));
                    if (doc.RootElement.TryGetProperty("RecentFiles", out var rf) && rf.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var item in rf.EnumerateArray())
                        {
                            string? p = item.GetString();
                            if (!string.IsNullOrEmpty(p) && File.Exists(p))
                            {
                                list.Add(p);
                                if (list.Count >= 5) break;
                            }
                        }
                    }
                }
            }
        }
        catch { }
        return list;
    }

    public static (double RamMb, TimeSpan Uptime, int ThreadCount)? GetProcessTelemetry(int? pid)
    {
        if (!ProcessTelemetryGate.Enabled) return null;
        if (pid is null or <= 0) return null;
        try
        {
            using var p = Process.GetProcessById(pid.Value);
            if (p.HasExited) return null;

            double ramMb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 1);
            TimeSpan uptime = DateTime.Now - p.StartTime;
            int threads = p.Threads.Count;

            return (ramMb, uptime, threads);
        }
        catch { return null; }
    }
}
