namespace FilesREA;

/// <summary>
/// Utility per rappresentare e validare percorsi virtuali all'interno di archivi ZIP (es. <c>C:\dir\arch.zip::sub/folder</c>).
/// </summary>
public static class ZipVirtualPath
{
    public const string Separator = "::";

    public static bool IsVirtualPath(string? path) =>
        TryParse(path, out _, out _);

    public static bool TryParse(string? path, out string zipFilePath, out string internalDir)
    {
        zipFilePath = "";
        internalDir = "";
        if (string.IsNullOrWhiteSpace(path)) return false;

        int sepIdx = path.IndexOf(Separator, StringComparison.Ordinal);
        if (sepIdx <= 0) return false;

        string candidateZip = path[..sepIdx].Trim();
        if (!candidateZip.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return false;

        // Avoid breaking on drive letters or invalid prefixes
        if (candidateZip.Length < 5) return false;

        string rawInternal = path[(sepIdx + Separator.Length)..];
        if (!TryNormalizeInternalPath(rawInternal, out string normalized))
            return false;

        zipFilePath = Path.GetFullPath(candidateZip);
        internalDir = normalized;
        return true;
    }

    public static string Combine(string zipFilePath, string internalPath = "")
    {
        string fullZip = Path.GetFullPath(zipFilePath);
        if (!TryNormalizeInternalPath(internalPath, out string normalized))
            throw new InvalidDataException($"Percorso interno ZIP non sicuro: {internalPath}");

        return string.IsNullOrEmpty(normalized)
            ? fullZip + Separator
            : fullZip + Separator + normalized;
    }

    public static string? GetParent(string virtualPath)
    {
        if (!TryParse(virtualPath, out string zipFilePath, out string internalDir))
            return null;

        if (string.IsNullOrEmpty(internalDir))
            return Path.GetDirectoryName(zipFilePath);

        int lastSlash = internalDir.LastIndexOf('/');
        if (lastSlash < 0)
            return Combine(zipFilePath, "");

        return Combine(zipFilePath, internalDir[..lastSlash]);
    }

    internal static bool TryNormalizeInternalPath(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return true;

        string slash = raw.Replace('\\', '/').Trim().Trim('/');
        if (string.IsNullOrEmpty(slash)) return true;

        var parts = slash.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(parts.Length);
        foreach (string p in parts)
        {
            if (p == ".") continue;
            if (p == "..") return false;
            clean.Add(p);
        }
        normalized = string.Join('/', clean);
        return true;
    }
}
