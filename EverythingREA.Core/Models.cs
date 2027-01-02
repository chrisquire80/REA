using System.Text.Json;

namespace EverythingREA;

public sealed record FileIndexEntry(
    string Name,
    string Directory,
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    DateTime ModifiedUtc,
    string Extension);

public enum QuickCategory
{
    All,
    Folders,
    Files,
    Code,
    Documents,
    Images,
    Archives
}

public sealed record SearchOptions(
    bool MatchCase = false,
    bool MatchPath = false,
    bool UseRegex = false,
    QuickCategory Category = QuickCategory.All,
    int MaxResults = 200_000);

public enum SortField
{
    Name,
    Directory,
    Size,
    Modified,
    Extension
}

public sealed class EverythingSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public List<string> IndexedRoots { get; set; } = [];
    public List<string> ExcludedFolderNames { get; set; } =
    [
        "$Recycle.Bin",
        "System Volume Information",
        "WinSxS",
        ".git",
        "node_modules"
    ];
    public bool WatchFileSystem { get; set; } = true;
    public bool IncludeHidden { get; set; } = false;

    public static readonly IReadOnlyList<string> SupportedContentExtensions = [".txt", ".md", ".pdf", ".docx"];

    // Ricerca nel contenuto (SQLite FTS5): disattivata e con cartelle vuote di default.
    // PDF e DOCX restano disabilitati di default anche sui profili migrati.
    public bool ContentIndexingEnabled { get; set; } = false;
    public List<string> ContentIndexedRoots { get; set; } = [];
    public List<string> ContentExtensions { get; set; } = [".txt", ".md"];
    public long ContentMaxFileBytes { get; set; } = 2L * 1024 * 1024;
    public long ContentMaxRichFileBytes { get; set; } = 20L * 1024 * 1024;
    public int ContentMaxPdfPages { get; set; } = 200;
    public long ContentMaxDocxXmlBytes { get; set; } = 32L * 1024 * 1024;
    public int ContentMaxExtractedTextBytes { get; set; } = 2 * 1024 * 1024;
    public int ContentExtractionTimeoutSeconds { get; set; } = 15;
    public int ContentMaxWorkers { get; set; } = 2;
    public long ContentWorkerMaxMemoryBytes { get; set; } = 384L * 1024 * 1024;
    public long ContentMaxIndexBytes { get; set; } = 256L * 1024 * 1024;

    public static string SettingsPath
    {
        get
        {
            string? overridePath = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
            return string.IsNullOrWhiteSpace(overridePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EverythingREA", "settings.json")
                : Path.GetFullPath(overridePath);
        }
    }

    public static string IndexCachePath
    {
        get
        {
            string? overridePath = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
            return string.IsNullOrWhiteSpace(overridePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EverythingREA", "index.json")
                : Path.GetFullPath(overridePath);
        }
    }

    public static string ContentIndexPath
    {
        get
        {
            string? overridePath = Environment.GetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH");
            return string.IsNullOrWhiteSpace(overridePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EverythingREA", "content-index.db")
                : Path.GetFullPath(overridePath);
        }
    }

    public static EverythingSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<EverythingSettings>(File.ReadAllText(SettingsPath), JsonOptions);
                if (loaded != null)
                {
                    loaded.IndexedRoots = NormalizeRoots(loaded.IndexedRoots);
                    loaded.ExcludedFolderNames ??= [];
                    if (loaded.IndexedRoots.Count == 0)
                        loaded.IndexedRoots = GetDefaultRoots();

                    // ContentIndexedRoots resta intenzionalmente VUOTO finché l'utente non seleziona cartelle esplicite.
                    // ContentExtensions non attiva mai PDF/DOCX sui profili migrati e rispetta un eventuale [] esplicito.
                    loaded.ContentIndexedRoots = NormalizeRoots(loaded.ContentIndexedRoots);
                    loaded.ContentExtensions = NormalizeExtensions(loaded.ContentExtensions, fallbackToDefaultWhenNull: true);
                    if (loaded.ContentMaxFileBytes < 1024)
                        loaded.ContentMaxFileBytes = 2L * 1024 * 1024;
                    if (loaded.ContentMaxRichFileBytes < 1024)
                        loaded.ContentMaxRichFileBytes = 20L * 1024 * 1024;
                    if (loaded.ContentMaxPdfPages < 1)
                        loaded.ContentMaxPdfPages = 200;
                    if (loaded.ContentMaxDocxXmlBytes < 64L * 1024)
                        loaded.ContentMaxDocxXmlBytes = 32L * 1024 * 1024;
                    if (loaded.ContentMaxExtractedTextBytes < 1024)
                        loaded.ContentMaxExtractedTextBytes = 2 * 1024 * 1024;
                    if (loaded.ContentExtractionTimeoutSeconds < 1)
                        loaded.ContentExtractionTimeoutSeconds = 15;
                    loaded.ContentMaxWorkers = Math.Clamp(loaded.ContentMaxWorkers, 1, 2);
                    if (loaded.ContentWorkerMaxMemoryBytes < 64L * 1024 * 1024)
                        loaded.ContentWorkerMaxMemoryBytes = 384L * 1024 * 1024;
                    if (loaded.ContentMaxIndexBytes < 64L * 1024)
                        loaded.ContentMaxIndexBytes = 256L * 1024 * 1024;
                    return loaded;
                }
            }
        }
        catch
        {
        }

        return new EverythingSettings { IndexedRoots = GetDefaultRoots() };
    }

    public void Save()
    {
        string dir = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(dir);
        string tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        if (File.Exists(SettingsPath))
            File.Replace(tmp, SettingsPath, null);
        else
            File.Move(tmp, SettingsPath);
    }

    public static List<string> GetDefaultRoots()
    {
        var roots = new List<string>();
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile) && Directory.Exists(userProfile))
            roots.Add(userProfile);

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady && drive.DriveType == DriveType.Fixed &&
                    !string.Equals(drive.RootDirectory.FullName, Path.GetPathRoot(userProfile), StringComparison.OrdinalIgnoreCase))
                {
                    roots.Add(drive.RootDirectory.FullName);
                }
            }
            catch { }
        }

        return NormalizeRoots(roots);
    }

    public static List<string> NormalizeRoots(IEnumerable<string>? roots)
    {
        var result = new List<string>();
        if (roots == null) return result;
        foreach (var raw in roots)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                string full = Path.GetFullPath(raw.Trim());
                if (Directory.Exists(full) && !result.Contains(full, StringComparer.OrdinalIgnoreCase))
                    result.Add(full);
            }
            catch { }
        }
        return result;
    }

    public bool HasContentExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return false;
        string norm = extension.Trim().ToLowerInvariant();
        if (!norm.StartsWith('.')) norm = "." + norm;
        return ContentExtensions.Contains(norm, StringComparer.OrdinalIgnoreCase);
    }

    public long GetMaxFileBytesForExtension(string extension)
    {
        string norm = (extension ?? "").Trim().ToLowerInvariant();
        if (!norm.StartsWith('.') && norm.Length > 0) norm = "." + norm;
        return norm is ".pdf" or ".docx"
            ? Math.Max(1024L, ContentMaxRichFileBytes)
            : Math.Max(1024L, ContentMaxFileBytes);
    }

    public static List<string> NormalizeExtensions(IEnumerable<string>? extensions, bool fallbackToDefaultWhenNull = true)
    {
        if (extensions is null)
            return fallbackToDefaultWhenNull ? [".txt", ".md"] : [];

        var result = new List<string>();
        foreach (string raw in extensions)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string ext = raw.Trim().ToLowerInvariant();
            if (!ext.StartsWith('.')) ext = "." + ext;
            if (!SupportedContentExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                continue;
            if (!result.Contains(ext, StringComparer.OrdinalIgnoreCase))
                result.Add(ext);
        }
        return result;
    }
}
