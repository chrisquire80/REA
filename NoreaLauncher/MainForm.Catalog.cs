using System.Diagnostics;
using NoreaDesign;

namespace NoreaLauncher;

public sealed partial class MainForm
{
    public void ReloadCatalog()
    {
        _apps = CatalogService.LoadApps(_settings);
        UpdateFilterLabels();
        FilterSidebarList();
        UpdateStatusBarText();
        _statusBar.Invalidate();
        _dockForm?.UpdateApps(_apps);
    }

    internal void SetFilter(string filter)
    {
        _activeFilter = filter;
        _filterAllBtn.IsActive = _activeFilter == "ALL";
        _filterInstalledBtn.IsActive = _activeFilter == "INSTALLED";
        _filterReadyBtn.IsActive = _activeFilter == "READY";
        _filterRunningBtn.IsActive = _activeFilter == "RUNNING";
        FilterSidebarList();
    }

    void UpdateFilterLabels()
    {
        int total = _apps.Count;
        int installed = _apps.Count(a => a.IsInstalled);
        int ready = _apps.Count(a => a.CanBuildOrInstall);
        int running = _apps.Count(a => a.IsRunning);

        _filterAllBtn.Text = $"Tutte ({total})";
        _filterInstalledBtn.Text = $"Installate ({installed})";
        _filterReadyBtn.Text = $"Pronte ({ready})";
        _filterRunningBtn.Text = $"Attive ({running})";
        LayoutFilterButtons();
    }

    void UpdateStatusBarText()
    {
        int total = _apps.Count;
        int installed = _apps.Count(a => a.IsInstalled);
        int ready = _apps.Count(a => a.CanBuildOrInstall);
        int running = _apps.Count(a => a.IsRunning);

        _statusLeftLabel.Text = $"{total} app · {installed} installate · {ready} pronte · {running} in esecuzione · Workspace sincronizzato";
        string catPath = CatalogService.GetCatalogPath(_settings);
        _statusRightLabel.Text = $"Catalogo: {Path.GetFileName(catPath)}";
    }

    void FilterSidebarList()
    {
        _sidebarList.SuspendLayout();
        foreach (var old in _rowControls)
        {
            _sidebarList.Controls.Remove(old);
            old.Dispose();
        }
        _rowControls.Clear();

        string q = _searchBox.Text.Trim();
        IEnumerable<AppEntry> filtered = _apps;

        filtered = _activeFilter switch
        {
            "INSTALLED" => filtered.Where(a => a.IsInstalled),
            "READY" => filtered.Where(a => a.CanBuildOrInstall),
            "RUNNING" => filtered.Where(a => a.IsRunning),
            _ => filtered
        };

        if (!string.IsNullOrEmpty(q))
        {
            filtered = filtered.Where(a =>
                a.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Tagline.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Runtime.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Version.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.ToList();

        if (list.Count == 0)
        {
            _detailView.Visible = false;
            _emptyStatePanel.Visible = true;
            _selectedApp = null;
        }
        else
        {
            _emptyStatePanel.Visible = false;
            _detailView.Visible = true;

            var defaultApp = list.FirstOrDefault(a => a.IsInstalled) ?? list[0];
            var target = _selectedApp is not null && list.Contains(_selectedApp) ? _selectedApp : defaultApp;

            foreach (var app in list)
            {
                var item = new AppListSideItem(app, _theme)
                {
                    IsSelected = app == target
                };
                item.SnapAnimation();
                var a = app;
                item.Click += (_, _) => SelectApp(a);
                item.Activated += (_, _) => LaunchApp(a);
                _rowControls.Add(item);
                _sidebarList.Controls.Add(item);
            }

            LayoutSidebarRows();
            SelectApp(target);
        }

        _sidebarList.ResumeLayout(true);
    }

    internal void SelectApp(AppEntry app)
    {
        _selectedApp = app;
        foreach (var item in _rowControls)
            item.IsSelected = item.App == app;
        _detailView.SetApp(app, _theme);
    }

    internal void ToggleSettings(bool showSettings)
    {
        _inSettings = showSettings;
        _mainHost.Visible = !showSettings;
        if (showSettings)
        {
            var sv = EnsureSettingsView();
            sv.Visible = true;
            sv.LoadFromSettings();
        }
        else if (_settingsView is not null)
        {
            _settingsView.Visible = false;
        }
        _btnSettings.IsActive = showSettings;
        _searchBox.Enabled = !showSettings;
        if (!showSettings)
            ReloadCatalog();
    }

    void ToggleQuickTheme()
    {
        _settings.Appearance = _theme.IsDark ? "Light" : "Dark";
        _settings.Save();
        _settingsView?.LoadFromSettings();
        ApplyTheme();
    }

    void OpenCommandPalette()
    {
        using var cp = new CommandPaletteForm(
            _apps,
            _theme,
            onSyncCatalog: ReloadCatalog,
            onOpenSettings: () => ToggleSettings(true),
            onOpenWorkspace: () =>
            {
                var ws = _settings.WorkspaceDir ?? LauncherSettings.DetectWorkspaceDir();
                if (Directory.Exists(ws)) Process.Start("explorer.exe", ws);
            },
            onCheckCloudUpdates: () => _ = CheckCloudUpdatesAsync(manual: true),
            onShowUpdateDemo: ShowUpdateFlyoutDemo,
            onToggleTheme: ToggleQuickTheme,
            onToggleDock: () => SetDockVisible(!_settings.ShowFloatingDock));
        cp.ShowDialog(this);
    }

    public void ShowUpdateFlyoutDemo()
    {
        var notes = ReleaseNotes.LatestPair(ReleaseNotes.Load());
        var flyout = new UpdateNotificationFlyout(
            appName: "NOREA",
            oldVersion: notes.Previous,
            newVersion: notes.Current,
            author: "by NOREA",
            changelogUrl: "https://github.com/chrisquire80/REA/releases",
            changelogText: notes.Body,
            appIcon: Icon,
            accentColor: Color.FromArgb(197, 22, 45));

        flyout.PositionAtBottomRight(this);
        flyout.Show(this);

        var timer = new System.Windows.Forms.Timer { Interval = 1100 };
        int step = 0;
        timer.Tick += (_, _) =>
        {
            step++;
            if (step == 1) flyout.SetProgress(35, "Downloading and installing update (35%)...");
            else if (step == 2) flyout.SetProgress(78, "Downloading and installing update (78%)...");
            else if (step >= 3)
            {
                timer.Stop();
                timer.Dispose();
                flyout.SetCompleted("Update downloaded and installed successfully!");
            }
        };
        timer.Start();
    }

    void ConfigureAiBridge()
    {
        try
        {
            var noreaCli = Path.Combine(AppContext.BaseDirectory, "norea.exe");
            if (!File.Exists(noreaCli))
            {
                var ws = _settings.WorkspaceDir ?? LauncherSettings.DetectWorkspaceDir();
                noreaCli = Path.Combine(ws, "dist", "norea.exe");
            }

            if (File.Exists(noreaCli))
            {
                var psi = new ProcessStartInfo(noreaCli, "setup-ai")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using var proc = Process.Start(psi);
                string outText = proc?.StandardOutput.ReadToEnd() ?? "";
                proc?.WaitForExit(5000);
                _infoBar.ShowMessage("Integrazione AI configurata per Claude Code e Antigravity!", InfoBarControl.BarType.Success, _theme);
                MessageBox.Show(this, outText, "Configurazione AI Bridge Completata", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                _infoBar.ShowMessage("Eseguibile norea.exe non trovato in dist/", InfoBarControl.BarType.Error, _theme);
            }
        }
        catch (Exception ex)
        {
            _infoBar.ShowMessage($"Errore configurazione AI: {ex.Message}", InfoBarControl.BarType.Error, _theme);
        }
    }
}
