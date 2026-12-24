using System.Diagnostics;
using NoreaDesign;

namespace NoreaLauncher;

public sealed partial class MainForm
{
    void ShowPendingDeferredUpdateStatus() =>
        DisplayDeferredUpdateStatus(CloudUpdateService.ConsumeDeferredUpdateStatus());

    internal void DisplayDeferredUpdateStatus(DeferredUpdateStatus? deferred)
    {
        if (deferred is null) return;

        if (deferred.Success)
        {
            _infoBar.ShowMessage(deferred.Message, InfoBarControl.BarType.Success, _theme);
        }
        else if (!string.IsNullOrEmpty(deferred.PreservedBackupDir) && Directory.Exists(deferred.PreservedBackupDir))
        {
            string backupDir = deferred.PreservedBackupDir;
            _infoBar.ShowMessage(
                deferred.Message,
                InfoBarControl.BarType.Error,
                _theme,
                actionText: "Apri backup",
                action: () => Process.Start("explorer.exe", $"\"{backupDir}\""));
        }
        else
        {
            _infoBar.ShowMessage(deferred.Message, InfoBarControl.BarType.Error, _theme);
        }
    }

    async Task CheckCloudUpdatesAsync(bool manual = false)
    {
        if (!CatalogPolicy.ShouldCheckCloudUpdates(manual, _settings.CheckCloudUpdatesOnStartup))
            return;

        if (manual)
        {
            _infoBar.ShowMessage("Verifica disponibilità aggiornamenti su GitHub...", InfoBarControl.BarType.Info, _theme);
        }

        string currentVer = "v" + (typeof(MainForm).Assembly.GetName().Version?.ToString(3) ?? "3.0.0");
        var check = await CloudUpdateService.CheckForUpdatesAsync(_settings.GitHubRepo, currentVer, _settings.IncludePreReleases);
        if (check.NotFound)
        {
            _infoBar.ShowMessage(
                $"{check.Error} Quello della suite è {LauncherSettings.DefaultGitHubRepo} (Impostazioni → Aggiornamenti cloud).",
                InfoBarControl.BarType.Error,
                _theme);
            return;
        }

        var release = check.Release;
        if (release != null && release.IsUpdateAvailable)
        {
            _settings.LastCloudCheckUtc = DateTime.UtcNow;
            _settings.Save();

            var flyout = new UpdateNotificationFlyout(
                appName: "NotepadREA",
                oldVersion: currentVer,
                newVersion: release.RemoteVersion,
                author: "by NOREA",
                changelogUrl: release.ReleasePageUrl,
                changelogText: release.Changelog,
                appIcon: Icon,
                accentColor: Color.FromArgb(197, 22, 45));

            flyout.PositionAtBottomRight(this);
            flyout.Show(this);

            var progress = new Progress<int>(pct =>
            {
                flyout.SetProgress(pct, $"Downloading and installing update ({pct}%)...");
                _infoBar.ShowMessage($"Download aggiornamento {release.RemoteVersion}: {pct}%", InfoBarControl.BarType.Info, _theme);
            });

            string targetDir = _settings.InstallFolder;
            var result = await CloudUpdateService.DownloadAndApplyUpdateAsync(release, targetDir, progress);
            if (result.Success)
            {
                flyout.SetCompleted(result.Message);
                _infoBar.ShowMessage(result.Message, InfoBarControl.BarType.Success, _theme);
                if (result.RestartRequired)
                    QuitApplication();
                else
                    ReloadCatalog();
            }
            else
            {
                flyout.SetError($"Update failed: {result.Message}");
                _infoBar.ShowMessage(result.Message, InfoBarControl.BarType.Error, _theme);
            }
        }
        else if (manual && check.Error is not null)
        {
            _infoBar.ShowMessage(check.Error, InfoBarControl.BarType.Error, _theme);
        }
        else if (manual)
        {
            _infoBar.ShowMessage($"Nessun aggiornamento trovato. La suite locale è già all'ultima versione ({currentVer}).", InfoBarControl.BarType.Success, _theme);
        }
    }

    void LaunchApp(AppEntry app, bool runAsAdmin = false)
    {
        var exe = app.InstalledExePath ?? app.DistExePath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            _infoBar.ShowMessage($"L'eseguibile di {app.DisplayName} non è stato trovato.", InfoBarControl.BarType.Error, _theme);
            return;
        }

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
            };
            if (runAsAdmin) psi.Verb = "runas";
            var p = Process.Start(psi);
            if (p != null)
            {
                app.IsRunning = true;
                app.RunningPid = p.Id;
                try
                {
                    p.EnableRaisingEvents = true;
                    p.Exited += (_, _) =>
                    {
                        try
                        {
                            if (IsHandleCreated && !IsDisposed)
                                BeginInvoke(() => { app.IsRunning = false; app.RunningPid = null; CheckProcessStatus(); });
                        }
                        catch { }
                    };
                }
                catch { }
            }
            _infoBar.ShowMessage($"{app.DisplayName} avviato con successo.", InfoBarControl.BarType.Success, _theme);
            CheckProcessStatus();
        }
        catch (Exception ex)
        {
            _infoBar.ShowMessage($"Errore nell'avvio di {app.DisplayName}: {ex.Message}", InfoBarControl.BarType.Error, _theme);
        }
    }

    void LaunchAppCustomArgs(AppEntry app)
    {
        string? input = PromptCustomArgs(app.DisplayName);
        if (input is null) return;

        var exe = app.InstalledExePath ?? app.DistExePath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return;

        try
        {
            var psi = new ProcessStartInfo(exe, input)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
            };
            var p = Process.Start(psi);
            if (p != null)
            {
                app.IsRunning = true;
                app.RunningPid = p.Id;
                try
                {
                    p.EnableRaisingEvents = true;
                    p.Exited += (_, _) =>
                    {
                        try
                        {
                            if (IsHandleCreated && !IsDisposed)
                                BeginInvoke(() => { app.IsRunning = false; app.RunningPid = null; CheckProcessStatus(); });
                        }
                        catch { }
                    };
                }
                catch { }
            }
            _infoBar.ShowMessage($"{app.DisplayName} avviato con argomenti: {input}", InfoBarControl.BarType.Info, _theme);
            CheckProcessStatus();
        }
        catch (Exception ex)
        {
            _infoBar.ShowMessage($"Errore: {ex.Message}", InfoBarControl.BarType.Error, _theme);
        }
    }

    string? PromptCustomArgs(string appName)
    {
        float s = DeviceDpi / 96f;
        using var dlg = new Form
        {
            Text = $"Avvia {appName}",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size((int)(430 * s), (int)(148 * s)),
            BackColor = _theme.Bg,
            ForeColor = _theme.TextPrimary,
            Font = NoreaStyles.CreateUiFont(9.2f)
        };
        dlg.HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(dlg, _theme.Palette);

        var lbl = new Label
        {
            Text = "Inserisci argomenti CLI da passare all'applicazione:",
            Location = new Point((int)(18 * s), (int)(18 * s)),
            AutoSize = true,
            ForeColor = _theme.TextSecondary,
            BackColor = _theme.Bg
        };
        var inputBox = new NoreaCardPanel
        {
            CornerRadius = 6,
            FillColor = _theme.InputBg,
            BorderColor = _theme.BorderStrong,
            Bounds = new Rectangle((int)(18 * s), (int)(46 * s), (int)(394 * s), (int)(32 * s))
        };
        var tb = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = _theme.InputBg,
            ForeColor = _theme.TextPrimary,
            Font = NoreaStyles.CreateDataFont(9f),
            AccessibleName = $"Argomenti CLI per {appName}"
        };
        tb.Bounds = new Rectangle((int)(10 * s), (inputBox.Height - tb.PreferredHeight) / 2, inputBox.Width - (int)(20 * s), tb.PreferredHeight);
        inputBox.Controls.Add(tb);

        var btnOk = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Primary,
            IconGlyph = "play",
            Text = "Avvia",
            Font = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold),
            Bounds = new Rectangle((int)(310 * s), (int)(96 * s), (int)(102 * s), (int)(34 * s)),
            AccessibleName = "Avvia con argomenti"
        };
        btnOk.ApplyPalette(_theme.Palette);

        var btnCancel = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Secondary,
            Text = "Annulla",
            Font = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold),
            Bounds = new Rectangle((int)(200 * s), (int)(96 * s), (int)(100 * s), (int)(34 * s)),
            AccessibleName = "Annulla avvio"
        };
        btnCancel.ApplyPalette(_theme.Palette);

        btnOk.Clicked += (_, _) => { dlg.DialogResult = DialogResult.OK; dlg.Close(); };
        btnCancel.Clicked += (_, _) => { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); };
        dlg.KeyPreview = true;
        dlg.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { dlg.DialogResult = DialogResult.OK; dlg.Close(); }
            else if (e.KeyCode == Keys.Escape) { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); }
        };

        dlg.Controls.AddRange([lbl, inputBox, btnCancel, btnOk]);
        dlg.Shown += (_, _) => tb.Focus();

        return dlg.ShowDialog(this) == DialogResult.OK ? tb.Text : null;
    }

    void StopAppProcess(AppEntry app)
    {
        try
        {
            var procs = Process.GetProcessesByName(app.Id)
                .Where(p =>
                {
                    try
                    {
                        string? fn = p.MainModule?.FileName;
                        return !string.IsNullOrEmpty(fn) &&
                               (string.Equals(fn, app.InstalledExePath, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(fn, app.DistExePath, StringComparison.OrdinalIgnoreCase));
                    }
                    catch { return true; }
                }).ToList();

            if (procs.Count == 0)
            {
                _infoBar.ShowMessage($"Nessun processo attivo di {app.DisplayName} trovato.", InfoBarControl.BarType.Info, _theme);
                CheckProcessStatus();
                return;
            }

            foreach (var p in procs)
            {
                try { p.CloseMainWindow(); } catch { }
            }

            bool allExited = true;
            foreach (var p in procs)
            {
                try
                {
                    if (!p.WaitForExit(2500)) allExited = false;
                }
                catch { }
            }

            if (!allExited)
            {
                if (MessageBox.Show(this,
                    $"Il processo {app.DisplayName} non risponde alla chiusura ordinata.\nVuoi forzare l'arresto immediato? Le eventuali modifiche non salvate andranno perse.",
                    "Forza arresto processo", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                {
                    foreach (var p in procs)
                    {
                        try { if (!p.HasExited) p.Kill(); } catch { }
                    }
                    _infoBar.ShowMessage($"Processo {app.DisplayName} arrestato forzatamente.", InfoBarControl.BarType.Warning, _theme);
                }
            }
            else
            {
                _infoBar.ShowMessage($"Processo {app.DisplayName} chiuso regolarmente.", InfoBarControl.BarType.Success, _theme);
            }

            foreach (var p in procs) p.Dispose();
            CheckProcessStatus();
        }
        catch (Exception ex)
        {
            Log.Error($"Errore arresto {app.DisplayName}", ex);
            _infoBar.ShowMessage($"Impossibile arrestare il processo: {ex.Message}", InfoBarControl.BarType.Error, _theme);
        }
    }

    async Task InstallOrUpdateApp(AppEntry app)
    {
        if (app.IsOperating) return;
        app.IsOperating = true;
        _detailView.SetApp(app, _theme);
        _infoBar.ShowMessage($"Installazione di {app.DisplayName} in corso...", InfoBarControl.BarType.Info, _theme);

        string oldVer = app.Version;
        string loadedNotes = ReleaseNotes.Load();
        string newVer = string.IsNullOrWhiteSpace(ReleaseNotes.ForVersion(loadedNotes, app.Version))
            ? ReleaseNotes.LatestPair(loadedNotes).Current
            : app.Version;
        if (string.IsNullOrWhiteSpace(newVer)) newVer = app.Version;
        string changelog = ReleaseNotes.ForVersion(loadedNotes, newVer);
        if (string.IsNullOrWhiteSpace(changelog)) changelog = ReleaseNotes.LatestPair(loadedNotes).Body;
        var flyout = new UpdateNotificationFlyout(
            appName: app.DisplayName,
            oldVersion: oldVer,
            newVersion: newVer,
            author: app.AuthorBadge.StartsWith("BY ", StringComparison.OrdinalIgnoreCase)
                ? "by " + app.AuthorBadge[3..]
                : app.AuthorBadge,
            changelogUrl: "https://github.com/chrisquire80/REA/releases",
            changelogText: changelog,
            appIcon: Icon,
            accentColor: Color.FromArgb(197, 22, 45));

        flyout.PositionAtBottomRight(this);
        flyout.Show(this);
        flyout.SetProgress(40, "Downloading and installing update...");

        var (success, msg) = await InstallService.InstallOrUpdateAppAsync(app, _settings);
        app.IsOperating = false;
        ReloadCatalog();

        if (success)
        {
            flyout.SetCompleted("Update downloaded and installed successfully!");
            _infoBar.ShowMessage(msg, InfoBarControl.BarType.Success, _theme);
        }
        else
        {
            flyout.SetError(msg);
            _infoBar.ShowMessage(msg, InfoBarControl.BarType.Error, _theme);
        }
    }

    async Task UninstallApp(AppEntry app)
    {
        if (MessageBox.Show(this,
            $"Confermi la disinstallazione di {app.DisplayName}?\nVerranno rimosse le associazioni file e la cartella del programma.",
            $"Disinstalla {app.DisplayName}", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        app.IsOperating = true;
        _detailView.SetApp(app, _theme);
        _infoBar.ShowMessage($"Disinstallazione di {app.DisplayName} in corso...", InfoBarControl.BarType.Info, _theme);

        var (success, msg) = await InstallService.UninstallAppAsync(app);
        app.IsOperating = false;
        ReloadCatalog();

        if (success)
            _infoBar.ShowMessage(msg, InfoBarControl.BarType.Success, _theme);
        else
            _infoBar.ShowMessage(msg, InfoBarControl.BarType.Error, _theme);
    }

    void OpenAppSourceOrAnalysis(AppEntry app)
    {
        if (app.ResolvedAnalysisFile != null && File.Exists(app.ResolvedAnalysisFile))
        {
            var notepadRea = _apps.FirstOrDefault(a => a.Id == "NotepadREA")?.InstalledExePath
                          ?? Path.Combine(_settings.WorkspaceDir ?? "", "dist", "NotepadREA.exe");
            if (File.Exists(notepadRea))
                Process.Start(notepadRea, $"\"{app.ResolvedAnalysisFile}\"");
            else
                Process.Start(new ProcessStartInfo(app.ResolvedAnalysisFile) { UseShellExecute = true });
        }
        else
        {
            _infoBar.ShowMessage("Nessun report di analisi statica trovato per questa applicazione.", InfoBarControl.BarType.Info, _theme);
        }
    }

    void ShowAppBinFolder(AppEntry app)
    {
        var exe = app.InstalledExePath ?? app.DistExePath;
        if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            Process.Start("explorer.exe", $"/select,\"{exe}\"");
        else
            _infoBar.ShowMessage("Cartella binari non disponibile.", InfoBarControl.BarType.Warning, _theme);
    }

    void CleanAppCache(AppEntry app)
    {
        var cfgDir = app.GetConfigAndBackupDir();
        if (Directory.Exists(cfgDir))
        {
            try
            {
                var bakDir = Path.Combine(cfgDir, "backup");
                if (Directory.Exists(bakDir)) Directory.Delete(bakDir, recursive: true);
                _infoBar.ShowMessage($"File temporanei e backup di {app.DisplayName} ripuliti.", InfoBarControl.BarType.Success, _theme);
            }
            catch (Exception ex)
            {
                Log.Error("Errore pulizia cache", ex);
                _infoBar.ShowMessage($"Errore pulizia: {ex.Message}", InfoBarControl.BarType.Error, _theme);
            }
        }
        else
        {
            _infoBar.ShowMessage("Nessuna cache presente per questa applicazione.", InfoBarControl.BarType.Info, _theme);
        }
    }

    void VerifyAppIntegrity(AppEntry app)
    {
        var res = InstallService.VerifyIntegrity(app);
        if (res.Valid)
        {
            app.Sha256Short = res.Hash.Length >= 16 ? res.Hash[..16] + "..." : res.Hash;
            _detailView.SetApp(app, _theme);
            _infoBar.ShowMessage(res.Message, InfoBarControl.BarType.Success, _theme,
                actionText: "Copia Hash", action: () => Clipboard.SetText(res.Hash));
        }
        else
        {
            _infoBar.ShowMessage(res.Message, InfoBarControl.BarType.Error, _theme);
        }
    }

    void RollbackAppVersion(AppEntry app)
    {
        var res = InstallService.RollbackApp(app);
        if (res.Success)
        {
            ReloadCatalog();
            _infoBar.ShowMessage(res.Message, InfoBarControl.BarType.Success, _theme);
        }
        else
        {
            _infoBar.ShowMessage(res.Message, InfoBarControl.BarType.Error, _theme);
        }
    }
}
