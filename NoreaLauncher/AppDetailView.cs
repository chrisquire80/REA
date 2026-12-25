using NoreaDesign;

namespace NoreaLauncher;

public sealed class AppDetailView : Panel
{
    AppEntry? _app;
    LauncherTheme _theme = LauncherTheme.Dark;
    bool _relayouting;
    bool _guideBuilt;

    readonly Panel _scrollPanel = new() { Dock = DockStyle.Fill, AutoScroll = true };

    // Hero Card
    readonly NoreaCardPanel _heroCard = new() { CornerRadius = 10 };
    readonly Panel _heroIconBox = new() { BackColor = Color.Transparent, AccessibleName = "Icona applicazione selezionata" };
    readonly Label _heroTitle = new() { AutoSize = true, BackColor = Color.Transparent, UseMnemonic = false };
    readonly Label _heroVersionPill = new() { BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleCenter };
    readonly Label _heroStatusPill = new() { BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleCenter };
    readonly Label _heroTagline = new() { AutoSize = false, BackColor = Color.Transparent, UseMnemonic = false };
    readonly Label _heroDesc = new() { AutoSize = false, BackColor = Color.Transparent, UseMnemonic = false };

    readonly NoreaFluentButton _btnOpenMain = new() { Kind = NoreaButtonKind.Primary, AccessibleName = "Azione principale applicazione" };
    readonly NoreaFluentButton _btnOpenSplit = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "chevron-down", AccessibleName = "Altre opzioni di avvio" };
    readonly NoreaFluentButton _btnFolder = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Cartella", AccessibleName = "Apri cartella binari" };
    readonly NoreaFluentButton _btnAnalysis = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "doc", Text = "Report analisi", AccessibleName = "Apri report di analisi statica" };
    readonly NoreaFluentButton _btnMore = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "more", AccessibleName = "Azioni aggiuntive applicazione" };

    // Live Process Telemetry Card
    readonly NoreaCardPanel _telemetryCard = new() { CornerRadius = 10, Visible = false };
    readonly Panel _telemetryAccent = new();
    readonly Label _telemetryHeader = new() { AutoSize = true, UseMnemonic = false };
    readonly Label _telemetryStats = new() { AutoSize = true, UseMnemonic = false };

    // Status & Info Card
    readonly NoreaCardPanel _statusCard = new() { CornerRadius = 10 };
    readonly Label _statusSectionTitle = new() { Text = "Stato e disponibilità", AutoSize = true, UseMnemonic = false };
    readonly TableLayoutPanel _statusGrid = new() { ColumnCount = 2, RowCount = 0, Margin = Padding.Empty };

    // Collapsible Analysis Card
    readonly NoreaExpanderCard _analysisExpander = new("Analisi statica", expanded: true);
    readonly TableLayoutPanel _analysisGrid = new() { ColumnCount = 2, RowCount = 0, Dock = DockStyle.Fill, Margin = Padding.Empty };

    // Collapsible Quick Guide Card
    readonly NoreaExpanderCard _guideExpander = new("Guida rapida & CLI", expanded: false);
    readonly Panel _guideInnerPanel = new() { Dock = DockStyle.Fill };

    // Empty state label
    readonly Label _emptyLabel = new()
    {
        Text = "Seleziona un'applicazione dalla barra laterale.",
        AutoSize = true,
        Visible = false,
        UseMnemonic = false
    };

    readonly Font _heroTitleFont = NoreaStyles.CreateUiFont(17f, FontStyle.Bold);
    readonly Font _pillFont = NoreaStyles.CreateUiFont(8.1f, FontStyle.Bold);
    readonly Font _taglineFont = NoreaStyles.CreateUiFont(10f, FontStyle.Regular);
    readonly Font _sectionFont = NoreaStyles.CreateUiFont(10.2f, FontStyle.Bold);
    readonly Font _bodyFont = NoreaStyles.CreateUiFont(9.2f, FontStyle.Regular);
    readonly Font _bodyBoldFont = NoreaStyles.CreateUiFont(9.2f, FontStyle.Bold);
    readonly Font _monoFont = NoreaStyles.CreateDataFont(8.7f, FontStyle.Regular);
    readonly Font _monoBoldFont = NoreaStyles.CreateDataFont(8.3f, FontStyle.Bold);
    readonly Font _smallFont = NoreaStyles.CreateUiFont(8.4f, FontStyle.Regular);

    readonly System.Windows.Forms.Timer _telemetryTimer = new() { Interval = 1500 };

    public event EventHandler<AppEntry>? OpenRequested;
    public event EventHandler<AppEntry>? InstallRequested;
    public event EventHandler<AppEntry>? UpdateRequested;
    public event EventHandler<AppEntry>? UninstallRequested;
    public event EventHandler<AppEntry>? OpenAsAdminRequested;
    public event EventHandler<AppEntry>? OpenCustomArgsRequested;
    public event EventHandler<AppEntry>? StopProcessRequested;
    public event EventHandler<AppEntry>? AnalysisRequested;
    public event EventHandler<AppEntry>? ShowBinFolderRequested;
    public event EventHandler<AppEntry>? CleanCacheRequested;
    public event EventHandler<AppEntry>? VerifyIntegrityRequested;
    public event EventHandler<AppEntry>? RollbackRequested;
    public event EventHandler<(AppEntry App, string FilePath)>? OpenRecentFileRequested;
    public event EventHandler<bool>? PathConfigChanged;
    public event EventHandler<string>? InfoRequested;

    public NoreaFluentButton PrimaryActionButton => _btnOpenMain;
    public NoreaFluentButton FolderButton => _btnFolder;
    public NoreaFluentButton AnalysisButton => _btnAnalysis;
    public NoreaFluentButton MoreButton => _btnMore;
    public NoreaExpanderCard AnalysisExpander => _analysisExpander;
    public NoreaExpanderCard GuideExpander => _guideExpander;

    public AppDetailView()
    {
        Dock = DockStyle.None;
        DoubleBuffered = true;

        BuildControls();

        _telemetryTimer.Tick += (_, _) =>
        {
            if (_app is { IsRunning: true } && Visible && IsHandleCreated)
                RefreshTelemetry();
        };
        _telemetryTimer.Start();
    }

    int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    void BuildControls()
    {
        _heroIconBox.Paint += (_, e) =>
        {
            if (_app is null) return;
            NoreaFluentChrome.DrawVectorAppIcon(
                e.Graphics,
                new RectangleF(0, 0, _heroIconBox.Width, _heroIconBox.Height),
                _app.IconType,
                _app.AccentHex,
                _theme.IsDark,
                isDimmed: !_app.IsInstalled && !_app.HasDistBuild);
        };

        _heroTitle.Font = _heroTitleFont;
        _heroVersionPill.Font = _pillFont;
        _heroVersionPill.Paint += (_, e) =>
        {
            if (_app is null) return;
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            var bg = _app.IsCanary ? _theme.VersionCanaryBg : _theme.VersionStableBg;
            var fg = _app.IsCanary ? _theme.VersionCanaryFg : _theme.VersionStableFg;
            NoreaFluentChrome.DrawPill(
                e.Graphics,
                _heroVersionPill.Text,
                new RectangleF(0.5f, 0.5f, _heroVersionPill.Width - 1.5f, _heroVersionPill.Height - 1.5f),
                bg, fg, _pillFont);
        };

        _heroStatusPill.Font = _pillFont;
        _heroStatusPill.Paint += (_, e) =>
        {
            if (_app is null) return;
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            Color fg = GetStatusAccent(_app);
            Color bg = NoreaFluentChrome.LerpColor(_theme.CardBg, fg, _theme.IsDark ? 0.22f : 0.14f);
            NoreaFluentChrome.DrawPill(
                e.Graphics,
                _heroStatusPill.Text,
                new RectangleF(0.5f, 0.5f, _heroStatusPill.Width - 1.5f, _heroStatusPill.Height - 1.5f),
                bg, fg, _pillFont);
        };

        _heroTagline.Font = _taglineFont;
        _heroDesc.Font = _bodyFont;

        _btnOpenMain.Font = _bodyBoldFont;
        _btnOpenMain.Clicked += (_, _) =>
        {
            if (_app is null || _app.IsOperating) return;
            if (_app.IsRunning) StopProcessRequested?.Invoke(this, _app);
            else if (_app.HasUpdate) UpdateRequested?.Invoke(this, _app);
            else if (_app.IsInstalled) OpenRequested?.Invoke(this, _app);
            else InstallRequested?.Invoke(this, _app);
        };

        _btnOpenSplit.Font = _bodyFont;
        _btnOpenSplit.Clicked += (_, _) => ShowSplitMenu();

        _btnFolder.Font = _bodyBoldFont;
        _btnFolder.Clicked += (_, _) => { if (_app is not null) ShowBinFolderRequested?.Invoke(this, _app); };

        _btnAnalysis.Font = _bodyBoldFont;
        _btnAnalysis.Clicked += (_, _) => { if (_app is not null) AnalysisRequested?.Invoke(this, _app); };

        _btnMore.Font = _bodyBoldFont;
        _btnMore.Clicked += (_, _) => ShowMoreMenu();

        _heroCard.Controls.AddRange([
            _heroIconBox, _heroTitle, _heroVersionPill, _heroStatusPill,
            _heroTagline, _heroDesc,
            _btnOpenMain, _btnOpenSplit, _btnFolder, _btnAnalysis, _btnMore
        ]);

        // Live Telemetry
        _telemetryHeader.Font = _monoBoldFont;
        _telemetryStats.Font = _bodyBoldFont;
        _telemetryCard.Controls.AddRange([_telemetryAccent, _telemetryHeader, _telemetryStats]);

        // Status Card
        _statusSectionTitle.Font = _sectionFont;
        _statusGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(175)));
        _statusGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _statusCard.Controls.AddRange([_statusSectionTitle, _statusGrid]);

        // Analysis Expander
        _analysisExpander.ExpandedChanged += (_, _) => LayoutCards();
        _analysisGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(175)));
        _analysisGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _analysisExpander.ContentHost.Controls.Add(_analysisGrid);

        // Quick Guide Expander (lazy-built on expand)
        _guideExpander.ExpandedChanged += (_, _) =>
        {
            if (_guideExpander.IsExpanded && !_guideBuilt && _app?.UsageGuide is not null)
            {
                BuildGuideContent(_app.UsageGuide);
                _guideBuilt = true;
            }
            LayoutCards();
        };
        _guideExpander.ContentHost.Controls.Add(_guideInnerPanel);

        _emptyLabel.Font = _taglineFont;

        _scrollPanel.Controls.AddRange([_heroCard, _telemetryCard, _statusCard, _analysisExpander, _guideExpander, _emptyLabel]);
        _scrollPanel.Resize += (_, _) => LayoutCards();
        Controls.Add(_scrollPanel);
    }

    Color GetStatusAccent(AppEntry app) =>
        app.IsRunning ? _theme.StatusGreen :
        app.HasUpdate ? _theme.StatusAmber :
        app.IsInstalled ? _theme.StatusGreen :
        app.HasDistBuild ? _theme.BrandBlue :
        _theme.TextMuted;

    string GetStatusText(AppEntry app) =>
        app.IsOperating ? "Operazione..." :
        app.IsRunning ? "In esecuzione" :
        app.HasUpdate ? "Aggiornamento" :
        app.IsInstalled ? "Installata" :
        app.HasDistBuild ? "Pronta" :
        app.HasProject ? "Solo sorgente" : "Non disponibile";

    public void SetApp(AppEntry? app, LauncherTheme theme)
    {
        _app = app;
        _theme = theme;
        _scrollPanel.AutoScrollPosition = Point.Empty;
        ApplyVisualStyles();
        PopulateContent();
    }

    public void SetTheme(LauncherTheme theme)
    {
        _theme = theme;
        ApplyVisualStyles();
        PopulateContent();
    }

    void ApplyVisualStyles()
    {
        BackColor = _theme.Bg;
        _scrollPanel.BackColor = _theme.Bg;
        _emptyLabel.ForeColor = _theme.TextMuted;
        _emptyLabel.BackColor = _theme.Bg;

        _heroCard.ApplyPalette(_theme.Palette);
        _heroIconBox.BackColor = _theme.CardBg;
        _heroTitle.BackColor = _theme.CardBg;
        _heroTitle.ForeColor = _theme.TextPrimary;
        _heroVersionPill.BackColor = _theme.CardBg;
        _heroStatusPill.BackColor = _theme.CardBg;
        _heroTagline.BackColor = _theme.CardBg;
        _heroTagline.ForeColor = _theme.TextSecondary;
        _heroDesc.BackColor = _theme.CardBg;
        _heroDesc.ForeColor = _theme.TextMuted;

        _btnOpenMain.ApplyPalette(_theme.Palette);
        _btnOpenSplit.ApplyPalette(_theme.Palette);
        _btnFolder.ApplyPalette(_theme.Palette);
        _btnAnalysis.ApplyPalette(_theme.Palette);
        _btnMore.ApplyPalette(_theme.Palette);

        _telemetryCard.ApplyPalette(_theme.Palette);
        _telemetryAccent.BackColor = _theme.StatusGreen;
        _telemetryHeader.BackColor = _theme.CardBg;
        _telemetryHeader.ForeColor = _theme.StatusGreen;
        _telemetryStats.BackColor = _theme.CardBg;
        _telemetryStats.ForeColor = _theme.TextPrimary;

        _statusCard.ApplyPalette(_theme.Palette);
        _statusSectionTitle.BackColor = _theme.CardBg;
        _statusSectionTitle.ForeColor = _theme.TextPrimary;
        _statusGrid.BackColor = _theme.CardBg;

        _analysisExpander.ApplyPalette(_theme.Palette);
        _analysisGrid.BackColor = _theme.CardBg;

        _guideExpander.ApplyPalette(_theme.Palette);
        _guideInnerPanel.BackColor = _theme.CardBg;
    }

    void PopulateContent()
    {
        bool has = _app is not null;
        _emptyLabel.Visible = !has;
        _heroCard.Visible = has;
        _statusCard.Visible = has;

        if (_app is null)
        {
            _telemetryCard.Visible = false;
            _analysisExpander.Visible = false;
            _guideExpander.Visible = false;
            LayoutCards();
            return;
        }

        // Primary action button state
        bool isRunning = _app.IsRunning;
        bool isOperating = _app.IsOperating;

        if (isOperating)
        {
            _btnOpenMain.Text = "Attendere...";
            _btnOpenMain.IconGlyph = "refresh";
            _btnOpenMain.Kind = NoreaButtonKind.Secondary;
            _btnOpenMain.Enabled = false;
            _btnOpenMain.AccessibleName = "Operazione in corso";
        }
        else if (isRunning)
        {
            _btnOpenMain.Text = "Arresta";
            _btnOpenMain.IconGlyph = "stop";
            _btnOpenMain.Kind = NoreaButtonKind.Danger;
            _btnOpenMain.Enabled = true;
            _btnOpenMain.AccessibleName = $"Arresta processo {_app.DisplayName}";
        }
        else if (_app.HasUpdate)
        {
            _btnOpenMain.Text = "Aggiorna";
            _btnOpenMain.IconGlyph = "download";
            _btnOpenMain.Kind = NoreaButtonKind.Primary;
            _btnOpenMain.Enabled = true;
            _btnOpenMain.AccessibleName = $"Aggiorna {_app.DisplayName}";
        }
        else if (_app.IsInstalled)
        {
            _btnOpenMain.Text = "Apri";
            _btnOpenMain.IconGlyph = "play";
            _btnOpenMain.Kind = NoreaButtonKind.Primary;
            _btnOpenMain.Enabled = true;
            _btnOpenMain.AccessibleName = $"Apri {_app.DisplayName}";
        }
        else
        {
            _btnOpenMain.Text = "Installa";
            _btnOpenMain.IconGlyph = "download";
            _btnOpenMain.Kind = NoreaButtonKind.Primary;
            _btnOpenMain.Enabled = _app.CanBuildOrInstall;
            _btnOpenMain.AccessibleName = $"Installa {_app.DisplayName}";
        }

        bool hasExe = _app.IsInstalled || _app.HasDistBuild;
        _btnOpenSplit.Enabled = hasExe && !isOperating;
        _btnFolder.Enabled = hasExe;

        bool hasAnalysisFile = !string.IsNullOrEmpty(_app.ResolvedAnalysisFile) && File.Exists(_app.ResolvedAnalysisFile);
        _btnAnalysis.Visible = hasAnalysisFile;
        _btnAnalysis.Enabled = hasAnalysisFile;

        _heroIconBox.Invalidate();
        _heroTitle.Text = _app.DisplayName;
        _heroVersionPill.Text = _app.Version;
        _heroStatusPill.Text = GetStatusText(_app);
        _heroVersionPill.Invalidate();
        _heroStatusPill.Invalidate();

        _heroTagline.Text = string.IsNullOrWhiteSpace(_app.Tagline)
            ? _app.Runtime
            : $"{_app.Tagline} · {_app.Runtime}";
        _heroDesc.Text = _app.Description;

        RefreshTelemetry(relayout: false);

        // Status rows
        string rawBinPath = _app.InstalledExePath ?? _app.DistExePath ?? "Non compilato";
        string sanitizedPath = LauncherUtil.AnonymizePath(rawBinPath);
        string integrityText = !string.IsNullOrEmpty(_app.Sha256Short)
            ? $"SHA-256: {_app.Sha256Short}"
            : "Verifica integrità disponibile nel menu •••";
        string procText = _app.IsRunning
            ? _app.RunningPid is { } pid ? $"In esecuzione (PID {pid})" : "In esecuzione"
            : "Non in esecuzione";

        PopulateKeyValueGrid(_statusGrid, [
            ("Stato installazione", _app.IsInstalled ? "Installata localmente (%LocalAppData%)" : _app.HasDistBuild ? "Pronta per installazione (build locale)" : "Solo progetto sorgente", false),
            ("Percorso binario", sanitizedPath, true),
            ("Dimensione su disco", $"{_app.EstimatedSizeMb:0.##} MB", false),
            ("Ultimo aggiornamento", _app.LastUpdatedText.Trim(), false),
            ("Integrità binario", integrityText, !string.IsNullOrEmpty(_app.Sha256Short)),
            ("Processo", procText, false)
        ]);

        // Analysis expander
        bool hasAnalysis = _app.Analysis is { Rows.Count: > 0 };
        _analysisExpander.Visible = hasAnalysis;
        if (hasAnalysis)
        {
            _analysisExpander.Title = _app.Analysis!.Title;
            PopulateKeyValueGrid(_analysisGrid,
                _app.Analysis.Rows.Select(r => (r.Label, r.Value, false)).ToList());
        }

        // Quick Guide expander
        bool hasGuide = _app.UsageGuide is not null &&
            (_app.UsageGuide.Examples.Count > 0 || _app.UsageGuide.Notes.Count > 0 || !string.IsNullOrWhiteSpace(_app.UsageGuide.Introduction));
        _guideBuilt = false;
        _guideExpander.Visible = hasGuide;
        if (hasGuide)
        {
            _guideExpander.Title = _app.UsageGuide!.Title;
            if (_guideExpander.IsExpanded)
            {
                BuildGuideContent(_app.UsageGuide);
                _guideBuilt = true;
            }
            else if (_guideInnerPanel.Controls.Count > 0)
            {
                _guideInnerPanel.SuspendLayout();
                while (_guideInnerPanel.Controls.Count > 0)
                {
                    var c = _guideInnerPanel.Controls[0];
                    _guideInnerPanel.Controls.RemoveAt(0);
                    c.Dispose();
                }
                _guideInnerPanel.ResumeLayout(false);
            }
        }

        LayoutCards();
    }

    void RefreshTelemetry(bool relayout = true)
    {
        bool show = false;
        if (_app is { IsRunning: true } && ProcessTelemetryGate.Enabled)
        {
            var telem = LauncherUtil.GetProcessTelemetry(_app.RunningPid);
            if (telem.HasValue)
            {
                _telemetryHeader.Text = $"IN ESECUZIONE · PID {_app.RunningPid}";
                _telemetryStats.Text = $"RAM: {telem.Value.RamMb:0.0} MB   ·   Uptime: {telem.Value.Uptime.Hours:D2}:{telem.Value.Uptime.Minutes:D2}:{telem.Value.Uptime.Seconds:D2}   ·   Thread: {telem.Value.ThreadCount}";
                show = true;
            }
        }
        if (_telemetryCard.Visible != show)
        {
            _telemetryCard.Visible = show;
            if (relayout) LayoutCards();
        }
    }

    void PopulateKeyValueGrid(TableLayoutPanel grid, IReadOnlyList<(string Label, string Value, bool Monospace)> rows)
    {
        grid.SuspendLayout();
        while (grid.Controls.Count > 0)
        {
            var c = grid.Controls[0];
            grid.Controls.RemoveAt(0);
            c.Dispose();
        }
        grid.ColumnStyles[0].Width = S(175);
        grid.RowStyles.Clear();
        grid.RowCount = rows.Count;

        for (int i = 0; i < rows.Count; i++)
        {
            var (label, value, mono) = rows[i];
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var lbl = new Label
            {
                Text = label,
                Font = _bodyFont,
                ForeColor = _theme.TextMuted,
                BackColor = _theme.CardBg,
                AutoSize = true,
                Margin = new Padding(0, S(4), S(12), S(4)),
                UseMnemonic = false
            };

            var val = new Label
            {
                Text = value,
                Font = mono ? _monoFont : _bodyBoldFont,
                ForeColor = _theme.TextPrimary,
                BackColor = _theme.CardBg,
                AutoSize = true,
                Margin = new Padding(0, S(4), 0, S(4)),
                UseMnemonic = false
            };

            grid.Controls.Add(lbl, 0, i);
            grid.Controls.Add(val, 1, i);
        }
        grid.ResumeLayout(true);
    }

    void BuildGuideContent(UsageGuide guide)
    {
        _guideInnerPanel.SuspendLayout();
        while (_guideInnerPanel.Controls.Count > 0)
        {
            var c = _guideInnerPanel.Controls[0];
            _guideInnerPanel.Controls.RemoveAt(0);
            c.Dispose();
        }

        if (!string.IsNullOrWhiteSpace(guide.Introduction))
        {
            _guideInnerPanel.Controls.Add(new Label
            {
                Tag = "intro",
                Text = guide.Introduction,
                Font = _bodyFont,
                ForeColor = _theme.TextSecondary,
                BackColor = _theme.CardBg,
                UseMnemonic = false
            });
        }

        foreach (var ex in guide.Examples)
        {
            var card = new NoreaCardPanel
            {
                Tag = "example",
                CornerRadius = 7,
                FillColor = _theme.InputBg,
                BorderColor = _theme.Border
            };
            var tLbl = new Label { Text = ex.Title, Font = _bodyBoldFont, ForeColor = _theme.TextPrimary, BackColor = _theme.InputBg, AutoSize = true, UseMnemonic = false };
            var cmdLbl = new Label { Text = ex.Command, Font = _monoFont, ForeColor = _theme.BrandBlue, BackColor = _theme.InputBg, AutoSize = true, UseMnemonic = false };
            var descLbl = new Label { Text = ex.Description, Font = _smallFont, ForeColor = _theme.TextMuted, BackColor = _theme.InputBg, AutoSize = false, UseMnemonic = false };
            var copyBtn = new NoreaFluentButton { Kind = NoreaButtonKind.Secondary, IconGlyph = "copy", Text = "Copia", Font = NoreaStyles.CreateUiFont(7.8f, FontStyle.Bold), AccessibleName = $"Copia comando {ex.Title}" };
            copyBtn.ApplyPalette(_theme.Palette);
            string cmdText = ex.Command;
            copyBtn.Clicked += (_, _) =>
            {
                try
                {
                    Clipboard.SetText(cmdText);
                    InfoRequested?.Invoke(this, "Comando copiato negli appunti.");
                }
                catch { }
            };
            card.Controls.AddRange([tLbl, cmdLbl, descLbl, copyBtn]);
            _guideInnerPanel.Controls.Add(card);
        }

        foreach (var note in guide.Notes)
        {
            _guideInnerPanel.Controls.Add(new Label
            {
                Tag = "note",
                Text = "• " + note,
                Font = _smallFont,
                ForeColor = _theme.TextMuted,
                BackColor = _theme.CardBg,
                UseMnemonic = false
            });
        }

        _guideInnerPanel.ResumeLayout(true);
    }

    void LayoutCards()
    {
        if (_relayouting) return;
        _relayouting = true;
        try
        {
            if (_emptyLabel.Visible)
            {
                _emptyLabel.Location = new Point(S(24), S(24));
                _scrollPanel.AutoScrollMinSize = Size.Empty;
                return;
            }

            int baseW = Math.Max(S(280), _scrollPanel.ClientSize.Width - S(4));
            int gap = S(12);
            int y = LayoutCardsPass(baseW, gap);

            int w = y > _scrollPanel.ClientSize.Height
                ? Math.Max(S(280), _scrollPanel.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - S(8))
                : baseW;
            if (w != baseW)
                y = LayoutCardsPass(w, gap);

            _scrollPanel.AutoScrollMinSize = new Size(0, y);
        }
        finally
        {
            _relayouting = false;
        }
    }

    int LayoutCardsPass(int w, int gap)
    {
        int y = 0;

        if (_heroCard.Visible)
        {
            int pad = S(16);
            int iconSize = S(56);
            _heroIconBox.Bounds = new Rectangle(pad + S(4), pad + S(2), iconSize, iconSize);

            int tx = _heroIconBox.Right + S(18);
            int availW = Math.Max(S(160), w - tx - pad - S(4));
            _heroTitle.Location = new Point(tx, pad);

            var vSz = TextRenderer.MeasureText(_heroVersionPill.Text, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            _heroVersionPill.Bounds = new Rectangle(_heroTitle.Right + S(10), _heroTitle.Top + S(7), vSz.Width + S(16), S(22));

            var sSz = TextRenderer.MeasureText(_heroStatusPill.Text, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            _heroStatusPill.Bounds = new Rectangle(_heroVersionPill.Right + S(8), _heroVersionPill.Top, sSz.Width + S(18), S(22));

            int tagH = MeasureWrappedHeight(_heroTagline.Text, _heroTagline.Font, availW);
            _heroTagline.Bounds = new Rectangle(tx, _heroTitle.Bottom + S(3), availW, Math.Max(S(18), tagH));

            int descH = MeasureWrappedHeight(_heroDesc.Text, _heroDesc.Font, availW);
            _heroDesc.Bounds = new Rectangle(tx, _heroTagline.Bottom + S(5), availW, Math.Max(S(18), descH));

            int btnY = Math.Max(_heroIconBox.Bottom, _heroDesc.Bottom) + S(12);
            int btnH = S(34);
            int maxBtnRight = w - pad - S(4) - S(46);

            _btnOpenMain.Bounds = new Rectangle(tx, btnY, S(112), btnH);
            _btnOpenSplit.Bounds = new Rectangle(_btnOpenMain.Right + S(4), btnY, S(34), btnH);

            int rowBottom = btnY + btnH;
            int nextX = _btnOpenSplit.Right + S(10);
            int folderW = S(108);
            if (nextX + folderW > maxBtnRight)
            {
                nextX = tx;
                btnY += btnH + S(8);
            }
            _btnFolder.Bounds = new Rectangle(nextX, btnY, folderW, btnH);
            nextX = _btnFolder.Right + S(10);
            rowBottom = Math.Max(rowBottom, _btnFolder.Bottom);

            if (_btnAnalysis.Visible)
            {
                int anW = S(138);
                if (nextX + anW > maxBtnRight)
                {
                    nextX = tx;
                    btnY += btnH + S(8);
                }
                _btnAnalysis.Bounds = new Rectangle(nextX, btnY, anW, btnH);
                rowBottom = Math.Max(rowBottom, _btnAnalysis.Bottom);
            }

            _btnMore.Bounds = new Rectangle(w - pad - S(4) - S(38), _btnOpenMain.Top, S(38), btnH);
            rowBottom = Math.Max(rowBottom, _btnMore.Bottom);

            _heroCard.Bounds = new Rectangle(0, y, w, rowBottom + pad);
            y += _heroCard.Height + gap;
        }

        if (_telemetryCard.Visible)
        {
            int pad = S(16);
            int ch = S(62);
            _telemetryCard.Bounds = new Rectangle(0, y, w, ch);
            _telemetryAccent.Bounds = new Rectangle(0, S(10), S(4), ch - S(20));
            _telemetryHeader.Location = new Point(pad + S(4), S(12));
            _telemetryStats.Location = new Point(pad + S(4), S(32));
            y += _telemetryCard.Height + gap;
        }

        if (_statusCard.Visible)
        {
            int pad = S(20);
            _statusSectionTitle.Location = new Point(pad, S(14));
            int gridW = Math.Max(S(180), w - pad * 2);
            _statusGrid.Bounds = new Rectangle(pad, _statusSectionTitle.Bottom + S(8), gridW, 0);
            _statusGrid.Height = _statusGrid.GetPreferredSize(new Size(gridW, 0)).Height + S(2);
            _statusCard.Bounds = new Rectangle(0, y, w, _statusGrid.Bottom + S(14));
            y += _statusCard.Height + gap;
        }

        if (_analysisExpander.Visible)
        {
            _analysisExpander.Width = w;
            int innerW = Math.Max(S(180), w - S(40));
            int gh = _analysisGrid.GetPreferredSize(new Size(innerW, 0)).Height + S(4);
            _analysisExpander.SetContentHeight(gh);
            _analysisExpander.Location = new Point(0, y);
            y += _analysisExpander.Height + gap;
        }

        if (_guideExpander.Visible)
        {
            _guideExpander.Width = w;
            int innerW = Math.Max(S(180), w - S(40));
            int gy = S(4);
            foreach (Control c in _guideInnerPanel.Controls)
            {
                if (c.Tag as string is "intro" or "note")
                {
                    int h = MeasureWrappedHeight(c.Text, c.Font, innerW);
                    c.Bounds = new Rectangle(0, gy, innerW, h + S(2));
                    gy += h + S(8);
                }
                else if (c.Tag as string == "example" && c is NoreaCardPanel card)
                {
                    int pad = S(10);
                    int copyW = S(78);
                    int tH = S(18);
                    int cmdH = S(20);
                    var desc = card.Controls[2];
                    int descW = Math.Max(80, innerW - pad * 2);
                    int dH = MeasureWrappedHeight(desc.Text, desc.Font, descW);
                    card.Controls[0].Location = new Point(pad, pad);
                    card.Controls[1].Location = new Point(pad, pad + tH + S(3));
                    desc.Bounds = new Rectangle(pad, pad + tH + cmdH + S(6), descW, dH + S(2));
                    card.Controls[3].Bounds = new Rectangle(innerW - pad - copyW, pad + S(2), copyW, S(28));
                    int ch = pad + tH + cmdH + dH + pad + S(8);
                    card.Bounds = new Rectangle(0, gy, innerW, ch);
                    gy += ch + S(8);
                }
            }
            _guideExpander.SetContentHeight(gy + S(4));
            _guideExpander.Location = new Point(0, y);
            y += _guideExpander.Height + gap;
        }

        return y;
    }

    static int MeasureWrappedHeight(string text, Font font, int maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        return TextRenderer.MeasureText(text, font, new Size(Math.Max(20, maxWidth), int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Height;
    }

    void ShowSplitMenu()
    {
        if (_app is null) return;
        var cm = new ContextMenuStrip();
        cm.Items.Add("Esegui come Amministratore", null, (_, _) => OpenAsAdminRequested?.Invoke(this, _app));
        cm.Items.Add("Avvia con parametri custom...", null, (_, _) => OpenCustomArgsRequested?.Invoke(this, _app));
        NoreaFluentChrome.ApplyMenuTheme(cm, _theme.Palette);
        cm.Show(_btnOpenSplit, new Point(0, _btnOpenSplit.Height));
    }

    void ShowMoreMenu()
    {
        if (_app is null) return;
        var cm = new ContextMenuStrip();

        var recent = LauncherUtil.GetRecentFiles(_app.Id);
        if (recent.Count > 0)
        {
            var recentMenu = new ToolStripMenuItem("File Recenti");
            foreach (var r in recent)
            {
                string filePath = r;
                string display = Path.GetFileName(filePath) + " (" + LauncherUtil.AnonymizePath(Path.GetDirectoryName(filePath) ?? "") + ")";
                recentMenu.DropDownItems.Add(display, null, (_, _) => OpenRecentFileRequested?.Invoke(this, (_app, filePath)));
            }
            cm.Items.Add(recentMenu);
            cm.Items.Add(new ToolStripSeparator());
        }

        cm.Items.Add("Mostra cartella binari", null, (_, _) => ShowBinFolderRequested?.Invoke(this, _app));
        cm.Items.Add("Copia percorso binario", null, (_, _) =>
        {
            var exe = _app.InstalledExePath ?? _app.DistExePath;
            if (!string.IsNullOrEmpty(exe))
            {
                try { Clipboard.SetText(exe); InfoRequested?.Invoke(this, "Percorso binario copiato negli appunti."); }
                catch { }
            }
        });
        cm.Items.Add("Verifica integrità file", null, (_, _) => VerifyIntegrityRequested?.Invoke(this, _app));
        cm.Items.Add("Pulisci cache e file temporanei", null, (_, _) => CleanCacheRequested?.Invoke(this, _app));

        cm.Items.Add(new ToolStripSeparator());
        bool isPathConfigured = LauncherUtil.IsPathConfigured();
        string pathText = isPathConfigured ? "Rimuovi dal PATH utente (Terminale CLI)" : "Aggiungi al PATH utente (Terminale CLI)";
        cm.Items.Add(pathText, null, (_, _) =>
        {
            bool ok = LauncherUtil.SetUserPathConfigured(!isPathConfigured);
            PathConfigChanged?.Invoke(this, ok);
        });

        if (_app.HasRollback)
        {
            cm.Items.Add(new ToolStripSeparator());
            cm.Items.Add("Rollback alla versione precedente", null, (_, _) => RollbackRequested?.Invoke(this, _app));
        }

        if (_app.IsInstalled)
        {
            cm.Items.Add(new ToolStripSeparator());
            cm.Items.Add("Disinstalla applicazione...", null, (_, _) => UninstallRequested?.Invoke(this, _app));
        }

        NoreaFluentChrome.ApplyMenuTheme(cm, _theme.Palette);
        cm.Show(_btnMore, new Point(0, _btnMore.Height));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _telemetryTimer.Dispose();
            _heroTitleFont.Dispose();
            _pillFont.Dispose();
            _taglineFont.Dispose();
            _sectionFont.Dispose();
            _bodyFont.Dispose();
            _bodyBoldFont.Dispose();
            _monoFont.Dispose();
            _monoBoldFont.Dispose();
            _smallFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
