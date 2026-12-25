using System.Globalization;
using System.Text.RegularExpressions;

namespace FilesREA;

public enum BulkRenameCaseMode
{
    Keep,
    Lower,
    Upper,
    Title
}

public sealed record BulkRenameOptions(
    string FindText = "",
    string ReplaceText = "",
    bool UseRegex = false,
    bool CaseSensitive = false,
    string Prefix = "",
    string Suffix = "",
    bool AddCounter = false,
    int CounterStart = 1,
    int CounterPadding = 2,
    string CounterSeparator = "_",
    BulkRenameCaseMode CaseMode = BulkRenameCaseMode.Keep,
    bool IncludeExtension = false);

public sealed record BulkRenamePlanItem(
    string SourcePath,
    string OriginalName,
    string ProposedName,
    string TargetPath,
    bool HasChange,
    string? Error);

public sealed record BulkRenameResult(
    bool Success,
    int RenamedCount,
    string Message,
    IReadOnlyList<FileOperationStep> AppliedSteps,
    IReadOnlyList<string>? RecoveryNotes = null);

/// <summary>
/// Motore di rinomina massiva con anteprima, rilevamento collisioni (anche tardive) e rinomina atomica a 2 fasi.
/// </summary>
public static class BulkRenameService
{
    internal static Action<string, string>? BeforeMoveForTest { get; set; }

    public static IReadOnlyList<BulkRenamePlanItem> BuildPlan(IEnumerable<string> paths, BulkRenameOptions options)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(options);

        var sourceList = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath)
            .ToList();

        Regex? regex = null;
        string? regexError = null;
        if (options.UseRegex && !string.IsNullOrEmpty(options.FindText))
        {
            try
            {
                var rxOpts = RegexOptions.CultureInvariant;
                if (!options.CaseSensitive) rxOpts |= RegexOptions.IgnoreCase;
                regex = new Regex(options.FindText, rxOpts, TimeSpan.FromMilliseconds(250));
            }
            catch (Exception ex)
            {
                regexError = $"Regex non valida: {ex.Message}";
            }
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var batchSources = new HashSet<string>(sourceList, StringComparer.OrdinalIgnoreCase);
        var rawItems = new List<(string SourcePath, string OriginalName, string ProposedName, string TargetPath, bool HasChange, string? Error)>(sourceList.Count);

        for (int i = 0; i < sourceList.Count; i++)
        {
            string full = sourceList[i];
            bool isDir = Directory.Exists(full);
            string origName = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string parent = Path.GetDirectoryName(full) ?? "";

            if (regexError != null)
            {
                rawItems.Add((full, origName, origName, full, false, regexError));
                continue;
            }

            string stem;
            string ext;
            if (isDir || options.IncludeExtension)
            {
                stem = origName;
                ext = "";
            }
            else
            {
                stem = Path.GetFileNameWithoutExtension(origName);
                ext = Path.GetExtension(origName);
            }

            string updated = stem;
            string? itemError = null;

            if (!string.IsNullOrEmpty(options.FindText))
            {
                if (regex != null)
                {
                    try { updated = regex.Replace(updated, options.ReplaceText ?? ""); }
                    catch (RegexMatchTimeoutException) { itemError = "Timeout espressione regolare."; }
                }
                else
                {
                    var comp = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                    updated = updated.Replace(options.FindText, options.ReplaceText ?? "", comp);
                }
            }

            if (itemError == null)
            {
                updated = (options.Prefix ?? "") + updated + (options.Suffix ?? "");
                if (options.AddCounter)
                {
                    int pad = Math.Clamp(options.CounterPadding, 1, 8);
                    string num = (options.CounterStart + i).ToString(CultureInfo.InvariantCulture).PadLeft(pad, '0');
                    updated = $"{updated}{options.CounterSeparator}{num}";
                }

                updated = options.CaseMode switch
                {
                    BulkRenameCaseMode.Lower => updated.ToLowerInvariant(),
                    BulkRenameCaseMode.Upper => updated.ToUpperInvariant(),
                    BulkRenameCaseMode.Title => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(updated.ToLower(CultureInfo.CurrentCulture)),
                    _ => updated
                };
            }

            string proposedName = updated + ext;
            if (itemError == null)
            {
                if (string.IsNullOrWhiteSpace(proposedName) || proposedName is "." or "..")
                    itemError = "Nome vuoto o non valido.";
                else if (proposedName.IndexOfAny(invalidChars) >= 0)
                    itemError = "Contiene caratteri non validi.";
            }

            string targetPath = string.IsNullOrEmpty(parent) ? proposedName : Path.Combine(parent, proposedName);
            bool hasChange = !string.Equals(origName, proposedName, StringComparison.Ordinal);
            rawItems.Add((full, origName, proposedName, targetPath, hasChange, itemError));
        }

        // Detect duplicate targets within the batch
        var targetCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in rawItems)
        {
            if (item.Error != null) continue;
            targetCounts[item.TargetPath] = targetCounts.GetValueOrDefault(item.TargetPath) + 1;
        }

        var result = new List<BulkRenamePlanItem>(rawItems.Count);
        foreach (var item in rawItems)
        {
            string? err = item.Error;
            if (err == null && targetCounts.GetValueOrDefault(item.TargetPath) > 1)
            {
                err = "Collisione con un altro elemento selezionato.";
            }
            else if (err == null && item.HasChange)
            {
                bool sameCaseInsensitive = string.Equals(item.SourcePath, item.TargetPath, StringComparison.OrdinalIgnoreCase);
                bool existsOutsideBatch = (File.Exists(item.TargetPath) || Directory.Exists(item.TargetPath))
                                          && !batchSources.Contains(item.TargetPath)
                                          && !sameCaseInsensitive;
                if (existsOutsideBatch)
                    err = "Esiste già un file o cartella con questo nome.";
            }

            result.Add(new BulkRenamePlanItem(item.SourcePath, item.OriginalName, item.ProposedName, item.TargetPath, item.HasChange, err));
        }

        return result;
    }

    public static BulkRenameResult ExecutePlan(
        IReadOnlyList<BulkRenamePlanItem> plan,
        FileTagStore? tagStore = null,
        FileOperationHistory? history = null)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var firstError = plan.FirstOrDefault(p => !string.IsNullOrEmpty(p.Error));
        if (firstError != null)
            return new BulkRenameResult(false, 0, $"Piano non valido ({firstError.OriginalName}): {firstError.Error}", []);

        var toRename = plan.Where(p => p.HasChange).ToList();
        if (toRename.Count == 0)
            return new BulkRenameResult(true, 0, "Nessun elemento da rinominare.", []);

        // Re-validate live disk collisions right before Phase 1 (catches files created after BuildPlan)
        var batchSources = new HashSet<string>(toRename.Select(p => Path.GetFullPath(p.SourcePath)), StringComparer.OrdinalIgnoreCase);
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in toRename)
        {
            string src = Path.GetFullPath(item.SourcePath);
            string dst = Path.GetFullPath(item.TargetPath);
            if (!seenTargets.Add(dst))
                return new BulkRenameResult(false, 0, $"Collisione interna sul target '{Path.GetFileName(dst)}'.", []);

            bool sameCaseInsensitive = string.Equals(src, dst, StringComparison.OrdinalIgnoreCase);
            bool existsOutsideBatch = (File.Exists(dst) || Directory.Exists(dst))
                                      && !batchSources.Contains(dst)
                                      && !sameCaseInsensitive;
            if (existsOutsideBatch)
                return new BulkRenameResult(false, 0, $"Collisione rilevata prima dell'esecuzione: '{Path.GetFileName(dst)}' esiste già.", []);
        }

        var staged = new List<(BulkRenamePlanItem Item, string TempPath, bool IsDir)>(toRename.Count);
        var committed = new List<(BulkRenamePlanItem Item, string TempPath, bool IsDir)>(toRename.Count);

        try
        {
            // Phase 1: move every source to a unique temporary sibling name
            foreach (var item in toRename)
            {
                bool isDir = Directory.Exists(item.SourcePath);
                if (!isDir && !File.Exists(item.SourcePath))
                    throw new FileNotFoundException("Elemento sorgente non trovato.", item.SourcePath);

                string parent = Path.GetDirectoryName(item.SourcePath)
                    ?? throw new InvalidOperationException("Cartella genitore non valida.");
                string tempPath = Path.Combine(parent, $".norea_rename_tmp_{Guid.NewGuid():N}");
                BeforeMoveForTest?.Invoke(item.SourcePath, tempPath);
                FileOperationHistory.MovePathRaw(item.SourcePath, tempPath, isDir);
                staged.Add((item, tempPath, isDir));
            }

            // Phase 2: move every staged item to its final target
            foreach (var entry in staged)
            {
                BeforeMoveForTest?.Invoke(entry.TempPath, entry.Item.TargetPath);
                FileOperationHistory.MovePathRaw(entry.TempPath, entry.Item.TargetPath, entry.IsDir);
                committed.Add(entry);
            }
        }
        catch (Exception ex)
        {
            var recovery = new List<string>();
            // Best-effort rollback in reverse order
            for (int i = committed.Count - 1; i >= 0; i--)
            {
                var c = committed[i];
                try
                {
                    if (File.Exists(c.Item.TargetPath) || Directory.Exists(c.Item.TargetPath))
                        FileOperationHistory.MovePathRaw(c.Item.TargetPath, c.TempPath, c.IsDir);
                }
                catch (Exception rbEx)
                {
                    recovery.Add($"Ripristino target fallito: {c.Item.TargetPath} -> {c.Item.SourcePath} ({rbEx.Message})");
                }
            }
            for (int i = staged.Count - 1; i >= 0; i--)
            {
                var s = staged[i];
                try
                {
                    if (File.Exists(s.TempPath) || Directory.Exists(s.TempPath))
                        FileOperationHistory.MovePathRaw(s.TempPath, s.Item.SourcePath, s.IsDir);
                }
                catch (Exception rbEx)
                {
                    recovery.Add($"File temporaneo da recuperare manualmente: {s.TempPath} -> {s.Item.SourcePath} ({rbEx.Message})");
                }
            }

            string msg = recovery.Count > 0
                ? $"Errore rinomina massiva con rollback parziale (vedi RecoveryNotes): {ex.Message}"
                : $"Errore rinomina massiva (ripristinato): {ex.Message}";
            return new BulkRenameResult(false, 0, msg, [], recovery.Count > 0 ? recovery : null);
        }

        var steps = new List<FileOperationStep>(committed.Count);
        foreach (var entry in committed)
        {
            tagStore?.UpdateMovedPath(entry.Item.SourcePath, entry.Item.TargetPath);
            steps.Add(new FileOperationStep(entry.Item.SourcePath, entry.Item.TargetPath));
        }

        history?.Record(new FileOperationRecord(
            FileOperationKind.BulkRename,
            $"Rinomina massiva ({steps.Count} elementi)",
            steps,
            DateTime.UtcNow));

        return new BulkRenameResult(true, steps.Count, $"Rinominati {steps.Count} elementi.", steps);
    }
}
