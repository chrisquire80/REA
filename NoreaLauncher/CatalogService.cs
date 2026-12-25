using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Microsoft.Win32;

namespace NoreaLauncher;

public static partial class CatalogService
{
    static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static string GetCatalogPath(LauncherSettings settings)
    {
        var ws = settings.WorkspaceDir ?? LauncherSettings.DetectWorkspaceDir();
        var wsCatalog = Path.Combine(ws, "norea_catalog.json");
        if (File.Exists(wsCatalog) || Directory.Exists(ws)) return wsCatalog;
        Directory.CreateDirectory(LauncherSettings.AppDataDir);
        return Path.Combine(LauncherSettings.AppDataDir, "norea_catalog.json");
    }

    public static List<AppEntry> LoadApps(LauncherSettings settings)
    {
        var ws = settings.WorkspaceDir ?? LauncherSettings.DetectWorkspaceDir();
        var catalogPath = GetCatalogPath(settings);
        List<AppEntry> list = [];
        bool catalogExists = File.Exists(catalogPath);

        if (catalogExists)
        {
            try
            {
                list = JsonSerializer.Deserialize<List<AppEntry>>(File.ReadAllText(catalogPath), JsonOpts)
                    ?? throw new JsonException("Il catalogo è vuoto o non contiene un array valido.");
            }
            catch (Exception ex)
            {
                Log.Warn($"Catalogo non valido in {catalogPath}; il file originale verrà preservato.", ex);
                LauncherSettings.PreserveCorruptFile(catalogPath);
                list = [];
            }
        }

        if (list.Count == 0)
        {
            list = GetDefaultCatalog();
            if (!catalogExists) SaveCatalog(settings, list);
        }

        if (Directory.Exists(ws))
            DiscoverWorkspaceProjects(ws, list, settings);

        foreach (var app in list)
            ResolveAppState(app, ws, settings);

        list.RemoveAll(a => !CatalogPolicy.ShouldShow(a.Id, a.IsPlanned, a.IsInstalled, a.HasDistBuild, a.HasProject));
        RefreshRunningProcesses(list);

        return list;
    }

    public static bool RefreshRunningProcesses(IEnumerable<AppEntry> apps)
    {
        bool changed = false;
        var appList = apps as IList<AppEntry> ?? apps.ToList();
        if (appList.Count == 0) return false;

        var byId = new Dictionary<string, List<AppEntry>>(StringComparer.OrdinalIgnoreCase);
        var matched = new Dictionary<AppEntry, (bool Running, int? Pid)>();
        foreach (var app in appList)
        {
            if (!byId.TryGetValue(app.Id, out var bucket))
            {
                bucket = [];
                byId[app.Id] = bucket;
            }
            bucket.Add(app);
            matched[app] = (false, null);
        }

        Process[]? allProcs = null;
        try
        {
            allProcs = Process.GetProcesses();
            foreach (var p in allProcs)
            {
                if (!byId.TryGetValue(p.ProcessName, out var bucket)) continue;
                foreach (var app in bucket)
                {
                    if (matched[app].Running) continue;
                    try
                    {
                        string? fn = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(fn) &&
                            (string.Equals(fn, app.InstalledExePath, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(fn, app.DistExePath, StringComparison.OrdinalIgnoreCase)))
                        {
                            matched[app] = (true, p.Id);
                        }
                    }
                    catch
                    {
                        // Se non possiamo accedere a MainModule (permessi), consideriamo comunque il processo
                        matched[app] = (true, p.Id);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Errore verifica stato processi", ex);
        }
        finally
        {
            if (allProcs is not null)
            {
                foreach (var p in allProcs) p.Dispose();
            }
        }

        foreach (var app in appList)
        {
            var (running, pid) = matched[app];
            if (app.IsRunning != running || app.RunningPid != pid)
            {
                app.IsRunning = running;
                app.RunningPid = pid;
                changed = true;
            }
        }
        return changed;
    }

    public static string ComputeFileSha256(string path) => LauncherUtil.ComputeFileSha256(path);

    public static void SaveCatalog(LauncherSettings settings, List<AppEntry> apps)
    {
        string? temp = null;
        try
        {
            var path = GetCatalogPath(settings);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temp = path + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(apps, JsonOpts));
            LauncherSettings.ReplaceFile(temp, path);
        }
        catch (Exception ex) { Log.Warn("Impossibile salvare il catalogo NOREA.", ex); }
        finally { LauncherSettings.DeleteTemporaryFile(temp); }
    }
}
