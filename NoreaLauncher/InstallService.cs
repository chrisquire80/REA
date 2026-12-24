using System.Diagnostics;
using System.Text.Json;

namespace NoreaLauncher;

public sealed class AppManifestItem
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string ExePath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public DateTime InstalledUtc { get; set; }
    public string? PreviousVersion { get; set; }
    public string? PreviousSha256 { get; set; }
}

internal sealed class RollbackSnapshotMeta
{
    public string Version { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public DateTime CapturedUtc { get; set; }
    public List<string> RelativeFiles { get; set; } = [];
}

public static class InstallService
{
    internal const string RollbackSnapshotDirName = ".rollback_prev";
    private const string SnapshotMetaFileName = "snapshot.json";

    static string DefaultManifestPath => Path.Combine(LauncherSettings.AppDataDir, "manifest.json");
    static readonly object Sync = new();
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static Dictionary<string, AppManifestItem> LoadManifest(string? manifestPath = null)
    {
        string path = manifestPath ?? DefaultManifestPath;
        lock (Sync)
        {
            if (!File.Exists(path))
                return new(StringComparer.OrdinalIgnoreCase);

            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, AppManifestItem>>(File.ReadAllText(path))
                       ?? new(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Log.Warn($"Errore caricamento manifest {path}", ex);
                throw new InvalidDataException($"Impossibile leggere il manifest di installazione: {ex.Message}", ex);
            }
        }
    }

    public static void SaveManifest(Dictionary<string, AppManifestItem> manifest, string? manifestPath = null)
    {
        string path = manifestPath ?? DefaultManifestPath;
        lock (Sync)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string temp = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(manifest, JsonOpts));
                LauncherSettings.ReplaceFile(temp, path);
            }
            finally
            {
                LauncherSettings.DeleteTemporaryFile(temp);
            }
        }
    }

    public static Task<(bool Success, string Message)> InstallOrUpdateAppAsync(AppEntry app, LauncherSettings settings) =>
        InstallOrUpdateAppAsync(app, settings, installRootDir: null, manifestPath: null);

    public static async Task<(bool Success, string Message)> InstallOrUpdateAppAsync(
        AppEntry app,
        LauncherSettings settings,
        string? installRootDir,
        string? manifestPath)
    {
        string? sourceExe = app.DistExePath;
        if (string.IsNullOrEmpty(sourceExe) || !File.Exists(sourceExe))
            return (false, $"Eseguibile compilato di {app.DisplayName} non trovato in dist.");

        string programsRoot = installRootDir
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        string installDir = Path.Combine(programsRoot, app.Id);
        string targetExe = Path.Combine(installDir, app.Id + ".exe");
        string prevExe = targetExe + ".prev";
        string snapshotDir = Path.Combine(installDir, RollbackSnapshotDirName);

        bool hadExistingInstall = File.Exists(targetExe);
        string? txBackupDir = null;
        string? previousVersion = null;
        string? previousSha = null;

        try
        {
            Directory.CreateDirectory(installDir);

            // Fail-fast se il manifest è corrotto o illeggibile prima di toccare i file
            var manifest = LoadManifest(manifestPath);
            if (manifest.TryGetValue(app.Id, out var existingItem))
            {
                previousVersion = existingItem.Version;
                previousSha = existingItem.Sha256;
            }
            else if (hadExistingInstall)
            {
                previousVersion = ReadFileVersion(targetExe);
                previousSha = LauncherUtil.ComputeFileSha256(targetExe);
            }

            // Cattura snapshot completo dell'installazione corrente (exe + DLL + runtimes) per rollback sicuro
            if (hadExistingInstall)
            {
                txBackupDir = Path.Combine(installDir, $".tx_backup_{Guid.NewGuid():N}");
                CaptureInstallSnapshot(installDir, targetExe, txBackupDir, previousVersion ?? "", previousSha ?? "");
            }

            // 1. Sostituisce l'eseguibile principale con verifica SHA-256
            string srcHash = ReplaceVerifiedBinary(sourceExe, targetExe, prevExe);

            // 2. Copia runtimes e tutte le DLL senza ignorare errori
            string? sourceDir = Path.GetDirectoryName(sourceExe);
            if (!string.IsNullOrEmpty(sourceDir))
            {
                string sourceRuntimes = Path.Combine(sourceDir, "runtimes");
                if (Directory.Exists(sourceRuntimes))
                    CopyDirectoryStrict(sourceRuntimes, Path.Combine(installDir, "runtimes"));

                foreach (var dll in Directory.GetFiles(sourceDir, "*.dll"))
                    CopyFileVerified(dll, Path.Combine(installDir, Path.GetFileName(dll)));
            }

            // 3. Copia icona se presente
            string? projDir = app.ResolvedProjectDir;
            if (projDir != null)
            {
                string iconPath = Path.Combine(projDir, "app.ico");
                if (File.Exists(iconPath))
                    CopyFileVerified(iconPath, Path.Combine(installDir, app.Id + ".ico"));
            }

            // 4. Registra nel manifest (errori propagati: niente falsi successi)
            manifest[app.Id] = new AppManifestItem
            {
                Id = app.Id,
                Version = app.Version,
                ExePath = targetExe,
                Sha256 = srcHash,
                InstalledUtc = DateTime.UtcNow,
                PreviousVersion = hadExistingInstall ? previousVersion : null,
                PreviousSha256 = hadExistingInstall ? previousSha : null
            };
            SaveManifest(manifest, manifestPath);

            // 5. Promuove lo snapshot della versione precedente in .rollback_prev per il rollback locale
            if (txBackupDir != null && Directory.Exists(txBackupDir))
            {
                PromoteSnapshot(txBackupDir, snapshotDir);
                txBackupDir = null;
            }

            // 6. Esecuzione dello script di installazione associazioni se configurato
            if (!string.IsNullOrEmpty(app.ResolvedInstallScript) && File.Exists(app.ResolvedInstallScript) &&
                settings.InstallFormat.Contains("Associazioni", StringComparison.OrdinalIgnoreCase))
            {
                await RunPowerShellScriptAsync(app.ResolvedInstallScript, targetExe);
            }

            // 7. Collegamento Desktop se richiesto
            if (settings.InstallFormat.Contains("Desktop", StringComparison.OrdinalIgnoreCase))
            {
                CreateDesktopShortcut(app.DisplayName, targetExe);
            }

            app.InstalledExePath = targetExe;
            return (true, $"{app.DisplayName} installato con successo!");
        }
        catch (Exception ex)
        {
            Log.Error($"Errore durante l'installazione di {app.DisplayName}; avvio ripristino.", ex);
            string rollbackNote = "";
            if (txBackupDir != null && Directory.Exists(txBackupDir))
            {
                var restoreErrors = RestoreSnapshotFiles(txBackupDir, installDir);
                if (restoreErrors.Count == 0)
                {
                    TryDeleteDirectory(txBackupDir);
                    rollbackNote = " Installazione precedente ripristinata.";
                }
                else
                {
                    // Conserva il backup se anche il ripristino fallisce
                    rollbackNote = $" Ripristino incompleto ({string.Join("; ", restoreErrors)}). Backup conservato in: {txBackupDir}";
                }
            }
            return (false, $"Errore installazione: {ex.Message}{rollbackNote}");
        }
    }

    public static (bool Success, string Message) RollbackApp(AppEntry app, string? manifestPath = null) =>
        RollbackAppCore(app, manifestPath, onBeforeManifestSave: null);

    internal static (bool Success, string Message) RollbackAppForTest(
        AppEntry app,
        string? manifestPath,
        Action<string>? onBeforeManifestSave) =>
        RollbackAppCore(app, manifestPath, onBeforeManifestSave);

    private static (bool Success, string Message) RollbackAppCore(
        AppEntry app,
        string? manifestPath,
        Action<string>? onBeforeManifestSave)
    {
        if (!app.HasRollback || app.InstalledExePath == null || app.RollbackExePath == null)
            return (false, "Nessuna versione precedente (.prev) disponibile per il rollback.");

        string curExe = app.InstalledExePath;
        string prevExe = app.RollbackExePath;
        string installDir = Path.GetDirectoryName(curExe)
            ?? throw new InvalidOperationException("Cartella di installazione non valida.");
        string snapshotDir = Path.Combine(installDir, RollbackSnapshotDirName);

        try
        {
            var manifest = LoadManifest(manifestPath);
            manifest.TryGetValue(app.Id, out var existingItem);

            string? restoredVersion = null;
            string restoredHash;

            if (Directory.Exists(snapshotDir) && File.Exists(Path.Combine(snapshotDir, SnapshotMetaFileName)))
            {
                // Rollback completo: ripristina exe + tutte le DLL + runtimes dallo snapshot
                var meta = JsonSerializer.Deserialize<RollbackSnapshotMeta>(
                    File.ReadAllText(Path.Combine(snapshotDir, SnapshotMetaFileName)));
                restoredVersion = !string.IsNullOrWhiteSpace(meta?.Version) ? meta!.Version : existingItem?.PreviousVersion;

                // Salva uno snapshot temporaneo dello stato corrente prima di sovrascrivere
                string swapBackup = Path.Combine(installDir, $".rb_swap_{Guid.NewGuid():N}");
                CaptureInstallSnapshot(installDir, curExe, swapBackup, existingItem?.Version ?? app.Version, existingItem?.Sha256 ?? "");

                try
                {
                    var errors = RestoreSnapshotFiles(snapshotDir, installDir);
                    if (errors.Count > 0)
                        throw new IOException("Errore durante il ripristino dei file: " + string.Join("; ", errors));

                    // Aggiorna .prev con l'eseguibile appena sostituito per consentire un eventuale contro-rollback
                    string swappedExe = Path.Combine(swapBackup, Path.GetFileName(curExe));
                    if (File.Exists(swappedExe))
                        CopyFileVerified(swappedExe, prevExe);

                    restoredHash = LauncherUtil.ComputeFileSha256(curExe);

                    if (string.IsNullOrWhiteSpace(restoredVersion))
                        restoredVersion = ReadFileVersion(curExe) ?? existingItem?.Version ?? app.Version;

                    manifest[app.Id] = new AppManifestItem
                    {
                        Id = app.Id,
                        Version = restoredVersion,
                        ExePath = curExe,
                        Sha256 = restoredHash,
                        InstalledUtc = DateTime.UtcNow,
                        PreviousVersion = existingItem?.Version,
                        PreviousSha256 = existingItem?.Sha256
                    };

                    onBeforeManifestSave?.Invoke(installDir);
                    SaveManifest(manifest, manifestPath);

                    PromoteSnapshot(swapBackup, snapshotDir);
                }
                catch (Exception innerEx)
                {
                    Log.Error("Errore durante il rollback completo; avvio ripristino dello stato corrente.", innerEx);
                    if (Directory.Exists(swapBackup))
                    {
                        var revertErrors = RestoreSnapshotFiles(swapBackup, installDir);
                        string originalPrevExe = Path.Combine(snapshotDir, Path.GetFileName(curExe));
                        if (File.Exists(originalPrevExe))
                        {
                            try { CopyFileVerified(originalPrevExe, prevExe); }
                            catch (Exception prevEx) { revertErrors.Add($"{Path.GetFileName(prevExe)}: {prevEx.Message}"); }
                        }

                        if (revertErrors.Count == 0)
                        {
                            TryDeleteDirectory(swapBackup);
                            return (false, $"Errore rollback: {innerEx.Message} Stato corrente ripristinato.");
                        }

                        try
                        {
                            var lines = new List<string>
                            {
                                $"Errore rollback originale: {innerEx.Message}",
                                $"Data UTC: {DateTime.UtcNow:O}",
                                $"Directory di installazione: {installDir}",
                                "Errori ripristino stato corrente:"
                            };
                            lines.AddRange(revertErrors);
                            File.WriteAllLines(Path.Combine(swapBackup, "recovery-info.txt"), lines);
                        }
                        catch (Exception infoEx)
                        {
                            Log.Warn($"Impossibile scrivere recovery-info.txt in {swapBackup}", infoEx);
                        }

                        return (false, $"Errore rollback: {innerEx.Message} Ripristino stato corrente incompleto ({string.Join("; ", revertErrors)}). Snapshot di recupero conservato in: {swapBackup}");
                    }
                    throw;
                }
            }
            else
            {
                // Fallback retrocompatibile per installazioni pre-2.6.3 con solo .prev
                restoredHash = ReplaceVerifiedBinary(prevExe, curExe, prevExe, requireExistingTarget: true);
                restoredVersion = existingItem?.PreviousVersion ?? ReadFileVersion(curExe) ?? existingItem?.Version ?? app.Version;

                manifest[app.Id] = new AppManifestItem
                {
                    Id = app.Id,
                    Version = restoredVersion,
                    ExePath = curExe,
                    Sha256 = restoredHash,
                    InstalledUtc = DateTime.UtcNow,
                    PreviousVersion = existingItem?.Version,
                    PreviousSha256 = existingItem?.Sha256
                };

                try
                {
                    onBeforeManifestSave?.Invoke(installDir);
                    SaveManifest(manifest, manifestPath);
                }
                catch (Exception manifestEx)
                {
                    try
                    {
                        ReplaceVerifiedBinary(prevExe, curExe, prevExe, requireExistingTarget: true);
                        return (false, $"Errore rollback: {manifestEx.Message} Eseguibile precedente ripristinato.");
                    }
                    catch (Exception revertEx)
                    {
                        return (false, $"Errore rollback: {manifestEx.Message} Ripristino dell'eseguibile fallito ({revertEx.Message}). Backup disponibile in: {prevExe}");
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(restoredVersion))
                app.Version = restoredVersion;

            return (true, $"Rollback di {app.DisplayName} alla versione {app.Version} completato con successo.");
        }
        catch (Exception ex)
        {
            Log.Error("Errore durante il rollback", ex);
            return (false, $"Errore rollback: {ex.Message}");
        }
    }

    /// <summary>
    /// Copia e verifica il binario in staging, poi sostituisce la destinazione conservando
    /// il precedente in .prev in un'unica operazione. Vale anche per il rollback.
    /// </summary>
    public static string ReplaceVerifiedBinary(string source, string destination, string backup, bool requireExistingTarget = false)
    {
        string staged = destination + $".{Guid.NewGuid():N}.new";
        try
        {
            string sourceHash = LauncherUtil.ComputeFileSha256(source);
            File.Copy(source, staged, overwrite: false);
            if (!string.Equals(sourceHash, LauncherUtil.ComputeFileSha256(staged), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Verifica integrità fallita durante la copia.");

            if (File.Exists(destination) || requireExistingTarget)
                File.Replace(staged, destination, backup);
            else
                File.Move(staged, destination);

            return sourceHash;
        }
        finally
        {
            LauncherSettings.DeleteTemporaryFile(staged);
        }
    }

    public static Task<(bool Success, string Message)> UninstallAppAsync(AppEntry app) =>
        UninstallAppAsync(app, manifestPath: null);

    public static Task<(bool Success, string Message)> UninstallAppAsync(AppEntry app, string? manifestPath) =>
        UninstallAppCoreAsync(app, manifestPath, onBeforeTrashDelete: null);

    internal static Task<(bool Success, string Message)> UninstallAppForTestAsync(
        AppEntry app,
        string? manifestPath,
        Action<string>? onBeforeTrashDelete) =>
        UninstallAppCoreAsync(app, manifestPath, onBeforeTrashDelete);

    private static async Task<(bool Success, string Message)> UninstallAppCoreAsync(
        AppEntry app,
        string? manifestPath,
        Action<string>? onBeforeTrashDelete)
    {
        string? installDir = null;
        string? stagedTrashDir = null;
        bool manifestCommitted = false;

        // Fase pre-commit: sposta la cartella in staging e aggiorna il manifest.
        // Qualsiasi errore qui ripristina integralmente stagedTrashDir senza alcuna cancellazione avvenuta.
        try
        {
            if (!string.IsNullOrEmpty(app.ResolvedUninstallScript) && File.Exists(app.ResolvedUninstallScript))
            {
                await RunPowerShellScriptAsync(app.ResolvedUninstallScript, app.InstalledExePath ?? "");
            }

            if (!string.IsNullOrEmpty(app.InstalledExePath))
            {
                installDir = Path.GetDirectoryName(app.InstalledExePath);
                if (!string.IsNullOrEmpty(installDir) && Directory.Exists(installDir))
                {
                    stagedTrashDir = installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + $".uninstall_{Guid.NewGuid():N}";
                    Directory.Move(installDir, stagedTrashDir);
                }
            }

            var manifest = LoadManifest(manifestPath);
            if (manifest.Remove(app.Id))
                SaveManifest(manifest, manifestPath);

            // Commit point: il manifest riflette ufficialmente la rimozione.
            manifestCommitted = true;
            app.InstalledExePath = null;
        }
        catch (Exception ex)
        {
            Log.Error("Errore durante la disinstallazione (fase pre-commit)", ex);
            string restoreNote = "";
            if (!manifestCommitted &&
                stagedTrashDir != null && Directory.Exists(stagedTrashDir) &&
                !string.IsNullOrEmpty(installDir) && !Directory.Exists(installDir))
            {
                try
                {
                    Directory.Move(stagedTrashDir, installDir);
                    restoreNote = " Tutti i file precedenti sono stati ripristinati.";
                }
                catch (Exception restoreEx)
                {
                    Log.Error($"Ripristino cartella di installazione fallito da {stagedTrashDir}", restoreEx);
                    restoreNote = $" Ripristino automatico non riuscito ({restoreEx.Message}). File conservati in: {stagedTrashDir}";
                }
            }
            return (false, $"Errore disinstallazione: {ex.Message}{restoreNote}");
        }

        // Fase post-commit: la disinstallazione è già confermata nel manifest.
        // Se la cancellazione finale fallisce, NON ripristinare mai una cartella parzialmente svuotata.
        if (stagedTrashDir != null && Directory.Exists(stagedTrashDir))
        {
            onBeforeTrashDelete?.Invoke(stagedTrashDir);
            try
            {
                Directory.Delete(stagedTrashDir, recursive: true);
                if (Directory.Exists(stagedTrashDir))
                    throw new IOException($"La cartella temporanea non è stata rimossa: {stagedTrashDir}");
            }
            catch (Exception deleteEx)
            {
                Log.Warn($"Pulizia finale post-disinstallazione incompleta per {stagedTrashDir}", deleteEx);
                return (false, $"Disinstallazione registrata nel manifest, ma la pulizia finale della cartella temporanea non è riuscita: {deleteEx.Message}. Residuo da rimuovere in: {stagedTrashDir}");
            }
        }

        return (true, $"{app.DisplayName} disinstallato con successo.");
    }

    public static (bool Valid, string Hash, string Message) VerifyIntegrity(AppEntry app, string? manifestPath = null)
    {
        string? exe = app.InstalledExePath ?? app.DistExePath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            return (false, "", "Binario non trovato sul disco.");

        string currentHash = LauncherUtil.ComputeFileSha256(exe);
        var manifest = LoadManifest(manifestPath);

        if (manifest.TryGetValue(app.Id, out var item) && !string.IsNullOrEmpty(item.Sha256))
        {
            if (string.Equals(currentHash, item.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return (true, currentHash, $"Integrità verificata: coincide con l'hash di rilascio registrato ({currentHash[..8]}...).");
            }
            return (false, currentHash, $"Attenzione: l'hash attuale ({currentHash[..8]}...) non coincide con quello registrato ({item.Sha256[..8]}...)!");
        }

        // Nessun hash precedente: lo registriamo come baseline
        manifest[app.Id] = new AppManifestItem
        {
            Id = app.Id,
            Version = app.Version,
            ExePath = exe,
            Sha256 = currentHash,
            InstalledUtc = DateTime.UtcNow
        };
        SaveManifest(manifest, manifestPath);

        return (true, currentHash, $"Nessun hash di riferimento trovato: registrato l'hash attuale ({currentHash[..8]}...) come baseline.");
    }

    static void CaptureInstallSnapshot(string installDir, string exePath, string snapshotDir, string version, string sha256)
    {
        Directory.CreateDirectory(snapshotDir);
        var meta = new RollbackSnapshotMeta
        {
            Version = version,
            Sha256 = sha256,
            CapturedUtc = DateTime.UtcNow
        };

        void CaptureFile(string srcFull)
        {
            string rel = Path.GetRelativePath(installDir, srcFull);
            string dstFull = Path.Combine(snapshotDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
            File.Copy(srcFull, dstFull, overwrite: true);
            meta.RelativeFiles.Add(rel);
        }

        if (File.Exists(exePath))
            CaptureFile(exePath);

        foreach (string dll in Directory.GetFiles(installDir, "*.dll"))
            CaptureFile(dll);

        string runtimesDir = Path.Combine(installDir, "runtimes");
        if (Directory.Exists(runtimesDir))
        {
            foreach (string file in Directory.GetFiles(runtimesDir, "*", SearchOption.AllDirectories))
                CaptureFile(file);
        }

        File.WriteAllText(Path.Combine(snapshotDir, SnapshotMetaFileName), JsonSerializer.Serialize(meta, JsonOpts));
    }

    static List<string> RestoreSnapshotFiles(string snapshotDir, string installDir)
    {
        var errors = new List<string>();
        foreach (string src in Directory.GetFiles(snapshotDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(snapshotDir, src);
            if (string.Equals(rel, SnapshotMetaFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            string dest = Path.Combine(installDir, rel);
            try
            {
                CopyFileVerified(src, dest);
            }
            catch (Exception ex)
            {
                errors.Add($"{rel}: {ex.Message}");
            }
        }
        return errors;
    }

    static void PromoteSnapshot(string sourceSnapshotDir, string finalSnapshotDir)
    {
        string? oldDir = null;
        if (Directory.Exists(finalSnapshotDir))
        {
            oldDir = finalSnapshotDir + $".old_{Guid.NewGuid():N}";
            Directory.Move(finalSnapshotDir, oldDir);
        }

        try
        {
            Directory.Move(sourceSnapshotDir, finalSnapshotDir);
            if (oldDir != null) TryDeleteDirectory(oldDir);
        }
        catch
        {
            if (oldDir != null && !Directory.Exists(finalSnapshotDir) && Directory.Exists(oldDir))
            {
                try { Directory.Move(oldDir, finalSnapshotDir); } catch { }
            }
            throw;
        }
    }

    static void CopyFileVerified(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string staged = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            string expectedHash = LauncherUtil.ComputeFileSha256(source);
            File.Copy(source, staged, overwrite: false);
            if (!string.Equals(expectedHash, LauncherUtil.ComputeFileSha256(staged), StringComparison.OrdinalIgnoreCase))
                throw new IOException($"Verifica SHA-256 fallita durante la copia di {Path.GetFileName(destination)}.");

            File.Move(staged, destination, overwrite: true);
        }
        finally
        {
            LauncherSettings.DeleteTemporaryFile(staged);
        }
    }

    static string? ReadFileVersion(string exePath)
    {
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(exePath);
            string? raw = !string.IsNullOrWhiteSpace(fvi.ProductVersion) ? fvi.ProductVersion : fvi.FileVersion;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string clean = raw.Split('+')[0].Trim();
            return string.IsNullOrEmpty(clean) ? null : "v" + clean.TrimStart('v', 'V');
        }
        catch
        {
            return null;
        }
    }

    static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"Impossibile eliminare la directory temporanea {path}", ex);
        }
    }

    static async Task RunPowerShellScriptAsync(string scriptPath, string targetExe)
    {
        await Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Sorgente \"{targetExe}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(10000);
            }
            catch (Exception ex)
            {
                Log.Warn($"Errore esecuzione script {scriptPath}", ex);
            }
        });
    }

    static void CreateDesktopShortcut(string name, string targetPath)
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string linkPath = Path.Combine(desktop, $"{name}.lnk");
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return;
            var shortcut = shell.CreateShortcut(linkPath);
            shortcut.TargetPath = targetPath;
            shortcut.WorkingDirectory = Path.GetDirectoryName(targetPath);
            shortcut.IconLocation = targetPath + ",0";
            shortcut.Save();
        }
        catch (Exception ex)
        {
            Log.Warn("Errore creazione collegamento Desktop", ex);
        }
    }

    public static void CopyDirectory(string sourceDir, string destinationDir) =>
        CopyDirectoryStrict(sourceDir, destinationDir);

    static void CopyDirectoryStrict(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string dest = Path.Combine(destinationDir, Path.GetFileName(file));
            CopyFileVerified(file, dest);
        }
        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            string dest = Path.Combine(destinationDir, Path.GetFileName(subDir));
            CopyDirectoryStrict(subDir, dest);
        }
    }
}
