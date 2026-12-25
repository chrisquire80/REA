using NoreaDesign;

namespace NoreaLauncher;

public sealed partial class MainForm
{
    void RebuildTrayMenu()
    {
        _trayMenu.Items.Clear();
        _trayMenu.Items.Add("Apri NOREA Launcher", null, (_, _) => RestoreFromTray());
        _trayMenu.Items.Add(new ToolStripSeparator());
        foreach (var app in _apps.Where(a => a.IsInstalled || a.HasDistBuild))
        {
            var a = app;
            _trayMenu.Items.Add($"Avvia {a.DisplayName} ({a.Version})", null, (_, _) => LaunchApp(a));
        }
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(_settings.ShowFloatingDock ? "Nascondi NOREA Dock" : "Mostra NOREA Dock", null, (_, _) => SetDockVisible(!_settings.ShowFloatingDock));
        _trayMenu.Items.Add("Impostazioni...", null, (_, _) => { RestoreFromTray(); ToggleSettings(true); });
        _trayMenu.Items.Add("Esci da NOREA Launcher", null, (_, _) => QuitApplication());
        NoreaFluentChrome.ApplyMenuTheme(_trayMenu, _theme.Palette);
    }

    void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => ApplyTheme()); } catch { }
    }

    LauncherTheme ResolveActiveTheme(LauncherTheme? explicitTheme)
    {
        var baseTheme = explicitTheme ?? LauncherTheme.FromAppearance(_settings.Appearance);
        var resolved = NoreaFluentChrome.ResolvePalette(baseTheme.Palette, HighContrastOverride);
        return ReferenceEquals(resolved, baseTheme.Palette) ? baseTheme : LauncherTheme.FromPalette(resolved);
    }

    internal void ApplyTheme(LauncherTheme? explicitTheme = null, bool skipDetailRebind = false)
    {
        _theme = ResolveActiveTheme(explicitTheme);
        NoreaFluentChrome.ApplyWindows11Frame(this, _theme.Palette);

        SuspendLayout();
        BackColor = _theme.Bg;
        ForeColor = _theme.TextPrimary;

        _headerPanel.BackColor = _theme.HeaderBg;
        _brandLabel.ForeColor = _theme.TextPrimary;
        _searchBox.ApplyPalette(_theme.Palette);
        _btnRefresh.ApplyPalette(_theme.Palette);
        _btnTheme.IconGlyph = _theme.IsDark ? "sun" : "moon";
        _btnTheme.Text = _theme.IsDark ? "Chiaro" : "Scuro";
        _btnTheme.AccessibleName = _theme.IsDark ? "Passa al tema chiaro" : "Passa al tema scuro";
        _btnTheme.ApplyPalette(_theme.Palette);
        _btnSettings.ApplyPalette(_theme.Palette);

        _infoBar.ApplyTheme(_theme);

        _mainHost.BackColor = _theme.Bg;
        _leftCard.ApplyPalette(_theme.Palette, usePanelBg: true);
        _filterBar.BackColor = _theme.PanelBg;
        _filterAllBtn.ApplyPalette(_theme.Palette);
        _filterInstalledBtn.ApplyPalette(_theme.Palette);
        _filterReadyBtn.ApplyPalette(_theme.Palette);
        _filterRunningBtn.ApplyPalette(_theme.Palette);
        _sidebarList.BackColor = _theme.PanelBg;
        if (!skipDetailRebind)
        {
            foreach (var item in _rowControls)
                item.SetTheme(_theme);
        }

        _emptyStatePanel.ApplyPalette(_theme.Palette);
        _emptyTitle.BackColor = _theme.CardBg;
        _emptyTitle.ForeColor = _theme.TextPrimary;
        _emptySub.BackColor = _theme.CardBg;
        _emptySub.ForeColor = _theme.TextSecondary;
        _btnResetFilters.ApplyPalette(_theme.Palette);

        if (!skipDetailRebind)
            _detailView.SetTheme(_theme);
        _settingsView?.SetTheme(_theme);
        if (_dockForm is not null && !_dockForm.IsDisposed)
            _dockForm.ApplyTheme(_theme);

        _statusBar.BackColor = _theme.HeaderBg;
        _statusLeftLabel.BackColor = _theme.HeaderBg;
        _statusLeftLabel.ForeColor = _theme.TextMuted;
        _statusRightLabel.BackColor = _theme.HeaderBg;
        _statusRightLabel.ForeColor = _theme.TextMuted;

        if (_trayMenu.Visible)
            NoreaFluentChrome.ApplyMenuTheme(_trayMenu, _theme.Palette);

        ResumeLayout(true);
        Invalidate(true);
    }

    internal void SetDockVisible(bool visible, bool persist = true)
    {
        _settings.ShowFloatingDock = visible;
        if (persist) _settings.Save();
        _settingsView?.LoadFromSettings();
        SyncDockFromSettings();
    }

    internal void SyncDockFromSettings()
    {
        if (!_settings.ShowFloatingDock)
        {
            if (_dockForm is not null && !_dockForm.IsDisposed)
            {
                _dockForm.Close();
                _dockForm.Dispose();
            }
            _dockForm = null;
            return;
        }

        if (_dockForm is null || _dockForm.IsDisposed)
        {
            var dock = new NoreaDockForm(_theme, _apps, _settings.DockPosition, _settings.DockAutoHide);
            dock.AppLaunchRequested += (_, app) => LaunchApp(app);
            dock.OpenLauncherRequested += (_, _) => RestoreFromTray();
            dock.HideDockRequested += (_, _) => SetDockVisible(false, persist: _persistOnClose);
            dock.PreferencesChanged += (_, prefs) =>
            {
                _settings.DockPosition = prefs.Position;
                _settings.DockAutoHide = prefs.AutoHide;
                if (_persistOnClose) _settings.Save();
                _settingsView?.LoadFromSettings();
            };
            _dockForm = dock;
            dock.Show();
        }
        else
        {
            _dockForm.ApplyTheme(_theme);
            _dockForm.ApplyPosition(_settings.DockPosition, _settings.DockAutoHide);
            _dockForm.UpdateApps(_apps);
            if (!_dockForm.Visible) _dockForm.Show();
        }
    }

    public void ExportPreviews(string outDir) =>
        PreviewExporter.ExportPreviews(this, outDir);

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_persistOnClose)
        {
            _settings.Maximized = WindowState == FormWindowState.Maximized;
            _settings.Bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            _settings.Save();
        }

        if (!_forceQuit && _settings.KeepInTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        if (_trayIcon is not null) _trayIcon.Visible = false;
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_enableBackgroundServices)
                Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _procTimer.Dispose();
            if (_dockForm is not null && !_dockForm.IsDisposed)
            {
                _dockForm.Close();
                _dockForm.Dispose();
                _dockForm = null;
            }
            _trayIcon?.Dispose();
            _trayMenu.Dispose();
            _brandFont.Dispose();
            _badgeFont.Dispose();
            _bodyFont.Dispose();
            _bodyBoldFont.Dispose();
            _pillFont.Dispose();
            _emptyTitleFont.Dispose();
            _footerFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
