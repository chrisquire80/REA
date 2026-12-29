using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using NoreaDesign;

namespace SlackREA;

public sealed class MainForm : Form
{
    private enum DrawerMode { None, Thread, Search, Pins }

    private readonly SlackWorkspaceStore _store;
    private readonly SlackApiClient _apiClient;
    private NoreaPalette _palette;
    private DrawerMode _drawerMode = DrawerMode.Thread;
    private string _selectedChannelId = "";
    private string? _activeThreadParentId;
    private List<SlackChannel> _channels = [];
    private List<SlackMessage> _channelMessages = [];
    private List<SlackMessage> _threadReplies = [];
    private List<SlackSearchHit> _searchHits = [];
    private List<SlackMessage> _pinnedMessages = [];
    private readonly List<SlackAttachment> _pendingAttachments = [];

    // Header
    private readonly Panel _headerPanel = new() { Dock = DockStyle.Top };
    private readonly Panel _appIconBox = new() { BackColor = Color.Transparent, AccessibleName = "Logo SlackREA" };
    private readonly Label _brandLabel = new() { Text = "SlackREA", AutoSize = true, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly Label _versionBadge = new() { Text = GetSuiteVersionTag(), BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleCenter };
    private readonly NoreaSearchBox _searchBox = new()
    {
        PlaceholderText = "Cerca messaggi... (in:#generale from:@tu has:pin)",
        ShortcutChipText = "Ctrl+K",
        AccessibleName = "Cerca nei messaggi e canali"
    };
    private readonly NoreaFluentButton _btnBridge = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "settings", Text = "Bridge Slack", AccessibleName = "Configura bridge Slack con Windows DPAPI" };
    private readonly NoreaFluentButton _btnThread = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sidebar", Text = "Thread", IsActive = true, AccessibleName = "Mostra o nascondi pannello thread (Ctrl+Shift+T)" };
    private readonly NoreaFluentButton _btnExport = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "download", Text = "Esporta", AccessibleName = "Esporta canale in Markdown (Ctrl+E)" };
    private readonly NoreaFluentButton _btnTheme = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sun", Text = "Chiaro", AccessibleName = "Cambia tema chiaro o scuro" };

    // Body host & 3 rounded NoreaDesign cards
    private readonly Panel _bodyHost = new() { Dock = DockStyle.Fill };
    private readonly NoreaCardPanel _sidebarCard = new();
    private readonly NoreaCardPanel _centerCard = new();
    private readonly NoreaCardPanel _drawerCard = new();

    // Sidebar controls
    private readonly Label _wsTitleLabel = new() { AutoSize = false, BackColor = Color.Transparent };
    private readonly NoreaFluentButton _btnNewChannel = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "plus", Text = "Canale", AccessibleName = "Crea nuovo canale o messaggio diretto (Ctrl+N)" };
    private readonly ListBox _channelList = new() { BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false, AccessibleName = "Elenco canali e messaggi diretti" };
    private readonly ComboBox _cbPresence = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, DrawMode = DrawMode.OwnerDrawFixed, AccessibleName = "Stato presenza utente" };
    private readonly Panel _presenceDot = new() { BackColor = Color.Transparent };

    // Center controls
    private readonly Panel _channelHeader = new() { BackColor = Color.Transparent };
    private readonly Label _channelTitle = new() { AutoSize = true, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly Label _channelTopic = new() { AutoSize = false, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly NoreaFluentButton _btnPins = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "tag", Text = "Fissati", AccessibleName = "Mostra messaggi fissati del canale" };
    private readonly NoreaFluentButton _btnSync = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", Text = "Sincronizza", AccessibleName = "Sincronizza messaggi dal canale Slack collegato" };
    private readonly ListBox _messageList = new() { BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawVariable, IntegralHeight = false, AccessibleName = "Timeline messaggi del canale" };

    // Quick message action bar
    private readonly Panel _msgActionBar = new() { BackColor = Color.Transparent };
    private readonly NoreaFluentButton _btnReply = new() { Kind = NoreaButtonKind.Secondary, Text = "Thread", AccessibleName = "Rispondi nel thread del messaggio selezionato" };
    private readonly NoreaFluentButton _btnReactUp = new() { Kind = NoreaButtonKind.Secondary, Text = "👍", AccessibleName = "Aggiungi o rimuovi reazione pollice in su" };
    private readonly NoreaFluentButton _btnReactCheck = new() { Kind = NoreaButtonKind.Secondary, Text = "✅", AccessibleName = "Aggiungi o rimuovi reazione spunta verde" };
    private readonly NoreaFluentButton _btnPin = new() { Kind = NoreaButtonKind.Secondary, Text = "Fissa", AccessibleName = "Fissa o rimuovi fissaggio del messaggio selezionato" };
    private readonly NoreaFluentButton _btnEdit = new() { Kind = NoreaButtonKind.Secondary, Text = "Modifica", AccessibleName = "Modifica testo del messaggio selezionato" };

    // Composer
    private readonly Panel _composerPanel = new() { BackColor = Color.Transparent };
    private readonly TextBox _composerBox = new() { Multiline = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Componi un nuovo messaggio (Ctrl+Invio per inviare)" };
    private readonly Label _attachmentLabel = new() { AutoSize = false, BackColor = Color.Transparent };
    private readonly NoreaFluentButton _btnAttach = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "plus", Text = "Allega", AccessibleName = "Allega file al messaggio" };
    private readonly CheckBox _chkSendRemote = new() { AutoSize = true, Text = "Invia anche a Slack", AccessibleName = "Invia copia del messaggio al bridge Slack configurato" };
    private readonly NoreaFluentButton _btnSend = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "play", Text = "Invia", AccessibleName = "Invia messaggio (Ctrl+Invio)" };

    // Right drawer (Thread / Search / Pins)
    private readonly Label _drawerTitle = new() { AutoSize = true, BackColor = Color.Transparent };
    private readonly NoreaFluentButton _btnCloseDrawer = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "close", AccessibleName = "Chiudi pannello laterale" };
    private readonly ListBox _drawerList = new() { BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawVariable, IntegralHeight = false, AccessibleName = "Contenuto pannello thread, ricerca o messaggi fissati" };
    private readonly Panel _threadReplyPanel = new() { BackColor = Color.Transparent };
    private readonly TextBox _threadReplyBox = new() { Multiline = true, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Scrivi una risposta nel thread" };
    private readonly NoreaFluentButton _btnSendReply = new() { Kind = NoreaButtonKind.Primary, Text = "Rispondi", AccessibleName = "Invia risposta nel thread" };

    // Status bar
    private readonly Panel _statusBar = new() { Dock = DockStyle.Bottom };
    private readonly Label _statusLabel = new() { AutoSize = false, BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleLeft };

    // Fonts
    private readonly Font _brandFont = NoreaStyles.CreateUiFont(12.5f, FontStyle.Bold);
    private readonly Font _badgeFont = NoreaStyles.CreateUiFont(7.6f, FontStyle.Bold);
    private readonly Font _titleFont = NoreaStyles.CreateUiFont(11.5f, FontStyle.Bold);
    private readonly Font _bodyFont = NoreaStyles.CreateUiFont(9.2f, FontStyle.Regular);
    private readonly Font _boldFont = NoreaStyles.CreateUiFont(9.2f, FontStyle.Bold);
    private readonly Font _smallFont = NoreaStyles.CreateUiFont(8.2f, FontStyle.Regular);

    // Internal test accessors
    internal bool? HighContrastOverride { get; set; }
    internal SlackWorkspaceStore WorkspaceStore => _store;
    internal string SelectedChannelId => _selectedChannelId;
    internal int VisibleMessageCount => _channelMessages.Count;
    internal int ThreadReplyCount => _threadReplies.Count;
    internal int SearchResultCount => _searchHits.Count;
    internal bool DrawerVisible => _drawerMode != DrawerMode.None && _drawerCard.Visible;
    internal NoreaPalette CurrentPalette => _palette;
    internal NoreaCardPanel SidebarCard => _sidebarCard;
    internal NoreaCardPanel CenterCard => _centerCard;
    internal NoreaCardPanel DrawerCard => _drawerCard;
    internal NoreaSearchBox SearchBoxControl => _searchBox;
    internal TextBox ComposerTextBox => _composerBox;
    internal NoreaFluentButton SendButton => _btnSend;
    internal NoreaFluentButton ThemeButton => _btnTheme;
    internal NoreaFluentButton BridgeButton => _btnBridge;
    internal NoreaFluentButton NewChannelButton => _btnNewChannel;
    internal NoreaFluentButton ThreadButton => _btnThread;
    internal NoreaFluentButton ExportButton => _btnExport;
    internal CheckBox SendRemoteCheckBox => _chkSendRemote;
    internal string StatusText => _statusLabel.Text;
    internal Task<RemoteSendOutcome> SendRemoteFromComposerForTestAsync() => SendRemoteFromComposerAsync();
    internal Task<RemoteSyncOutcome> SyncCurrentChannelForTestAsync() => SyncCurrentChannelAsync();

    private static string GetSuiteVersionTag() =>
        "v" + (typeof(MainForm).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0] ?? "3.2.0");

    public MainForm(string? workspacePath = null, NoreaPalette? initialPalette = null, SlackApiClient? apiClient = null)
    {
        _store = new SlackWorkspaceStore(workspacePath, seedIfEmpty: true);
        _apiClient = apiClient ?? new SlackApiClient();
        _palette = initialPalette ?? NoreaStyles.Dark;

        Text = "SlackREA — Messaggistica Workspace Local-First";
        MinimumSize = new Size(920, 600);
        Size = new Size(1280, 780);
        StartPosition = FormStartPosition.CenterScreen;
        Font = _bodyFont;
        KeyPreview = true;
        DoubleBuffered = true;

        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoPath)) Icon = new Icon(icoPath);
        }
        catch { }

        BuildUi();
        WireEvents();
        LoadWorkspaceData();
        ApplyTheme(_palette);
        LayoutChrome();

        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        Resize += (_, _) => LayoutChrome();
        KeyDown += (_, e) =>
        {
            if (HandleKeyShortcut(e.KeyData))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void BuildUi()
    {
        _appIconBox.Paint += (_, e) =>
            NoreaFluentChrome.DrawVectorAppIcon(e.Graphics, new RectangleF(0, 0, _appIconBox.Width, _appIconBox.Height), "chat", "#435BD2", _palette.IsDark);
        _headerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border);
            e.Graphics.DrawLine(pen, 0, _headerPanel.Height - 1, _headerPanel.Width, _headerPanel.Height - 1);
        };
        _headerPanel.Controls.AddRange([_appIconBox, _brandLabel, _versionBadge, _searchBox, _btnBridge, _btnThread, _btnExport, _btnTheme]);

        _cbPresence.Items.AddRange(["Online", "Assente", "Occupato", "Offline"]);
        _cbPresence.SelectedIndex = 0;
        _cbPresence.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            Color bg = (e.State & DrawItemState.Selected) != 0 ? _palette.CardSelectedBg : _palette.InputBg;
            using var b = new SolidBrush(bg);
            e.Graphics.FillRectangle(b, e.Bounds);
            TextRenderer.DrawText(e.Graphics, _cbPresence.Items[e.Index]?.ToString() ?? "", _bodyFont, e.Bounds, _palette.TextPrimary, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        };
        _presenceDot.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            Color dot = _cbPresence.SelectedIndex switch
            {
                1 => _palette.StatusAmber,
                2 => _palette.StatusCoral,
                3 => _palette.TextMuted,
                _ => _palette.StatusGreen
            };
            using var b = new SolidBrush(dot);
            e.Graphics.FillEllipse(b, 1, 1, _presenceDot.Width - 2, _presenceDot.Height - 2);
        };
        _sidebarCard.Controls.AddRange([_wsTitleLabel, _btnNewChannel, _channelList, _presenceDot, _cbPresence]);

        _channelHeader.Controls.AddRange([_channelTitle, _channelTopic, _btnPins, _btnSync]);
        _msgActionBar.Controls.AddRange([_btnReply, _btnReactUp, _btnReactCheck, _btnPin, _btnEdit]);
        _composerPanel.Controls.AddRange([_composerBox, _attachmentLabel, _btnAttach, _chkSendRemote, _btnSend]);
        _centerCard.Controls.AddRange([_channelHeader, _messageList, _msgActionBar, _composerPanel]);

        _threadReplyPanel.Controls.AddRange([_threadReplyBox, _btnSendReply]);
        _drawerCard.Controls.AddRange([_drawerTitle, _btnCloseDrawer, _drawerList, _threadReplyPanel]);

        _bodyHost.Controls.AddRange([_sidebarCard, _centerCard, _drawerCard]);

        _statusBar.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border);
            e.Graphics.DrawLine(pen, 0, 0, _statusBar.Width, 0);
        };
        _statusBar.Controls.Add(_statusLabel);

        Controls.AddRange([_bodyHost, _statusBar, _headerPanel]);
    }

    private void WireEvents()
    {
        _btnTheme.Clicked += (_, _) => ApplyTheme(_palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark);
        _btnBridge.Clicked += (_, _) => OpenBridgeDialog();
        _btnThread.Clicked += (_, _) => ToggleThreadDrawer();
        _btnExport.Clicked += (_, _) => ExportCurrentChannel();
        _btnNewChannel.Clicked += (_, _) => OpenNewChannelDialog();
        _btnPins.Clicked += (_, _) => ShowPinsDrawer();
        _btnSync.Clicked += async (_, _) => await SyncCurrentChannelAsync();
        _btnCloseDrawer.Clicked += (_, _) => { _drawerMode = DrawerMode.None; LayoutChrome(); };

        _searchBox.QueryChanged += (_, _) =>
        {
            string q = _searchBox.Text.Trim();
            if (q.Length == 0)
            {
                if (_drawerMode == DrawerMode.Search)
                {
                    _drawerMode = _activeThreadParentId != null ? DrawerMode.Thread : DrawerMode.None;
                    RefreshDrawer();
                    LayoutChrome();
                }
            }
            else if (q.Length >= 2)
            {
                ApplySearchQuery(q);
            }
        };
        _searchBox.InnerTextBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                ApplySearchQuery(_searchBox.Text.Trim());
            }
        };

        _channelList.SelectedIndexChanged += (_, _) =>
        {
            if (_channelList.SelectedIndex >= 0 && _channelList.SelectedIndex < _channels.Count)
                SelectChannel(_channels[_channelList.SelectedIndex].Id);
        };
        _channelList.DrawItem += DrawChannelItem;

        _cbPresence.SelectedIndexChanged += (_, _) =>
        {
            var status = _cbPresence.SelectedIndex switch
            {
                1 => PresenceStatus.Away,
                2 => PresenceStatus.Busy,
                3 => PresenceStatus.Offline,
                _ => PresenceStatus.Online
            };
            _store.SetPresence(_store.GetSnapshot().CurrentUserHandle, status);
            _presenceDot.Invalidate();
            SetStatus($"Stato aggiornato: {_cbPresence.Text}");
        };

        _messageList.MeasureItem += MeasureMessageItem;
        _messageList.DrawItem += DrawMessageItem;
        _messageList.SelectedIndexChanged += (_, _) => UpdateActionBarState();
        _messageList.DoubleClick += (_, _) => OpenThreadForSelected();

        _btnReply.Clicked += (_, _) => OpenThreadForSelected();
        _btnReactUp.Clicked += (_, _) => ToggleReactionOnSelected("👍");
        _btnReactCheck.Clicked += (_, _) => ToggleReactionOnSelected("✅");
        _btnPin.Clicked += (_, _) => TogglePinOnSelected();
        _btnEdit.Clicked += (_, _) => EditSelectedMessage();

        _btnAttach.Clicked += (_, _) => AttachFile();
        _btnSend.Clicked += async (_, _) => await PostFromComposerAsync();
        _composerBox.KeyDown += async (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                await PostFromComposerAsync();
            }
        };

        _drawerList.MeasureItem += MeasureDrawerItem;
        _drawerList.DrawItem += DrawDrawerItem;
        _drawerList.DoubleClick += (_, _) => ActivateDrawerSelection();
        _btnSendReply.Clicked += (_, _) =>
        {
            if (PostThreadReply(_threadReplyBox.Text))
                _threadReplyBox.Clear();
        };
        _threadReplyBox.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                if (PostThreadReply(_threadReplyBox.Text))
                    _threadReplyBox.Clear();
            }
        };
    }

    private void LoadWorkspaceData()
    {
        var snap = _store.GetSnapshot();
        _wsTitleLabel.Text = "Canali";
        _channels = _store.GetChannels().ToList();
        RefreshChannelList();
        RefreshBridgeControls();

        if (string.IsNullOrEmpty(_selectedChannelId) && _channels.Count > 0)
        {
            var initial = _channels.FirstOrDefault(c => c.Name.Equals("generale", StringComparison.OrdinalIgnoreCase))
                ?? _channels.FirstOrDefault(c => _store.GetChannelMessages(c.Id).Count > 0)
                ?? _channels[0];
            SelectChannel(initial.Id);
            if (_channelMessages.Count > 0)
            {
                _messageList.SelectedIndex = 0;
                _activeThreadParentId = _channelMessages[0].Id;
                _threadReplies = _store.GetThreadReplies(_activeThreadParentId).ToList();
            }
            RefreshDrawer();
        }
    }

    private void RefreshChannelList()
    {
        _channelList.BeginUpdate();
        _channelList.Items.Clear();
        foreach (var ch in _channels)
            _channelList.Items.Add(ch);
        int idx = _channels.FindIndex(c => c.Id.Equals(_selectedChannelId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _channelList.SelectedIndex = idx;
        _channelList.EndUpdate();
    }

    private void RefreshBridgeControls()
    {
        var cfg = _store.GetBridgeConfig();
        _chkSendRemote.Enabled = cfg.IsConfigured;
        _chkSendRemote.ForeColor = cfg.IsConfigured ? _palette.TextSecondary : _palette.TextMuted;
        if (!cfg.IsConfigured) _chkSendRemote.Checked = false;
        _btnSync.Visible = cfg.HasBotToken;
        _btnBridge.Text = cfg.IsConfigured ? "Bridge: ON" : "Bridge Slack";
        _btnBridge.IsActive = cfg.IsConfigured;
        _btnBridge.Invalidate();
        LayoutCenterCard();
    }

    internal bool SelectChannelByName(string name)
    {
        var ch = _store.FindChannel(name);
        if (ch == null) return false;
        SelectChannel(ch.Id);
        return true;
    }

    private void SelectChannel(string channelId)
    {
        var ch = _channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase));
        if (ch == null) return;

        _selectedChannelId = ch.Id;
        int idx = _channels.FindIndex(c => c.Id == ch.Id);
        if (_channelList.SelectedIndex != idx) _channelList.SelectedIndex = idx;

        _channelTitle.Text = ch.DisplayName;
        _channelTopic.Text = string.IsNullOrWhiteSpace(ch.Topic) ? "Conversazione locale" : ch.Topic;
        RefreshMessages();
        SetStatus($"{ch.DisplayName} · {(_channelMessages.Count == 1 ? "1 messaggio" : $"{_channelMessages.Count} messaggi")}");
    }

    private void RefreshMessages()
    {
        if (string.IsNullOrEmpty(_selectedChannelId)) return;
        string? prevSelectedId = GetSelectedMessage()?.Id;
        _channelMessages = _store.GetChannelMessages(_selectedChannelId).ToList();

        _messageList.BeginUpdate();
        _messageList.Items.Clear();
        foreach (var m in _channelMessages)
            _messageList.Items.Add(m);

        int sel = prevSelectedId == null
            ? (_channelMessages.Count > 0 ? _channelMessages.Count - 1 : -1)
            : _channelMessages.FindIndex(m => m.Id == prevSelectedId);
        if (sel >= 0 && sel < _messageList.Items.Count)
            _messageList.SelectedIndex = sel;
        _messageList.EndUpdate();

        UpdateActionBarState();
        if (_drawerMode == DrawerMode.Pins) RefreshDrawer();
    }

    private SlackMessage? GetSelectedMessage()
    {
        int i = _messageList.SelectedIndex;
        return i >= 0 && i < _channelMessages.Count ? _channelMessages[i] : null;
    }

    private void UpdateActionBarState()
    {
        bool has = GetSelectedMessage() != null;
        _btnReply.Enabled = has;
        _btnReactUp.Enabled = has;
        _btnReactCheck.Enabled = has;
        _btnPin.Enabled = has;
        _btnEdit.Enabled = has;
    }

    internal bool PostFromComposer(string? overrideText = null)
    {
        string text = (overrideText ?? _composerBox.Text).Trim();
        if (string.IsNullOrEmpty(text) && _pendingAttachments.Count == 0) return false;
        if (string.IsNullOrEmpty(_selectedChannelId)) return false;

        _store.PostMessage(_selectedChannelId, null, text, attachments: _pendingAttachments);
        _pendingAttachments.Clear();
        _attachmentLabel.Text = "";
        if (overrideText == null) _composerBox.Clear();
        RefreshMessages();
        if (_channelMessages.Count > 0) _messageList.SelectedIndex = _channelMessages.Count - 1;
        SetStatus("Messaggio salvato localmente.");
        return true;
    }

    private async Task PostFromComposerAsync()
    {
        if (!_chkSendRemote.Checked)
        {
            PostFromComposer();
            return;
        }

        await SendRemoteFromComposerAsync();
    }

    private async Task<RemoteSendOutcome> SendRemoteFromComposerAsync()
    {
        string text = _composerBox.Text.Trim();
        if (string.IsNullOrEmpty(text) && _pendingAttachments.Count == 0)
            return new RemoteSendOutcome(false, MessageDeliveryState.Failed, null, "Il messaggio è vuoto.");
        if (string.IsNullOrEmpty(_selectedChannelId))
            return new RemoteSendOutcome(false, MessageDeliveryState.Failed, null, "Nessun canale selezionato.");

        SetStatus("Verifica destinazione e invio a Slack in corso...");
        var attachmentsCopy = _pendingAttachments.ToList();
        var outcome = await SlackSyncCoordinator.SendRemoteAsync(
            _store,
            _apiClient,
            _selectedChannelId,
            text,
            attachments: attachmentsCopy);

        if (outcome.Confirmed)
        {
            _pendingAttachments.Clear();
            _attachmentLabel.Text = "";
            _composerBox.Clear();
            RefreshMessages();
            if (_channelMessages.Count > 0) _messageList.SelectedIndex = _channelMessages.Count - 1;
            string tsInfo = outcome.Message?.RemoteTs ?? "";
            SetStatus(outcome.ReconciledFromHistory
                ? $"Confermato su Slack tramite riconciliazione (ts {tsInfo})."
                : $"Inviato e confermato su Slack (ts {tsInfo}).");
        }
        else
        {
            // Keep draft & destination intact in composer on error or uncertain outcome!
            RefreshMessages();
            string label = outcome.State == MessageDeliveryState.Uncertain ? "Esito incerto Slack" : "Invio Slack fallito";
            SetStatus($"{label}: {SlackApiClient.SanitizeSecrets(outcome.Error)} — bozza conservata.");
        }
        return outcome;
    }

    private void AttachFile()
    {
        using var dlg = new OpenFileDialog { Title = "Allega file al messaggio", Multiselect = true };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        foreach (string path in dlg.FileNames)
        {
            var fi = new FileInfo(path);
            _pendingAttachments.Add(new SlackAttachment
            {
                FileName = fi.Name,
                LocalPath = fi.FullName,
                SizeBytes = fi.Exists ? fi.Length : 0
            });
        }
        _attachmentLabel.Text = $"Allegati: {string.Join(", ", _pendingAttachments.Select(a => a.FileName))}";
    }

    internal bool OpenThreadForSelected()
    {
        var msg = GetSelectedMessage();
        if (msg == null) return false;
        _activeThreadParentId = msg.Id;
        _drawerMode = DrawerMode.Thread;
        _btnThread.IsActive = true;
        RefreshDrawer();
        LayoutChrome();
        return true;
    }

    internal bool PostThreadReply(string text)
    {
        if (string.IsNullOrWhiteSpace(_activeThreadParentId) || string.IsNullOrWhiteSpace(text)) return false;
        var parent = _store.GetMessage(_activeThreadParentId);
        if (parent == null) return false;
        _store.PostMessage(parent.ChannelId, null, text.Trim(), parentMessageId: parent.Id);
        RefreshMessages();
        RefreshDrawer();
        SetStatus("Risposta inviata nel thread.");
        return true;
    }

    internal bool ToggleReactionOnSelected(string emoji)
    {
        var msg = GetSelectedMessage();
        if (msg == null) return false;
        bool ok = _store.ToggleReaction(msg.Id, emoji);
        RefreshMessages();
        return ok;
    }

    internal bool TogglePinOnSelected()
    {
        var msg = GetSelectedMessage();
        if (msg == null) return false;
        bool ok = _store.TogglePin(msg.Id);
        RefreshMessages();
        SetStatus(ok ? "Stato fissaggio aggiornato." : "Impossibile aggiornare il fissaggio.");
        return ok;
    }

    private void EditSelectedMessage()
    {
        var msg = GetSelectedMessage();
        if (msg == null) return;
        using var dlg = new Form
        {
            Text = "Modifica messaggio",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(420, 170),
            BackColor = _palette.CardBg,
            ForeColor = _palette.TextPrimary,
            MaximizeBox = false,
            MinimizeBox = false
        };
        var tb = new TextBox
        {
            Multiline = true,
            Text = msg.Text,
            Bounds = new Rectangle(16, 16, 388, 92),
            BackColor = _palette.InputBg,
            ForeColor = _palette.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle
        };
        var ok = new NoreaFluentButton { Kind = NoreaButtonKind.Primary, Text = "Salva", Bounds = new Rectangle(314, 120, 90, 32) };
        ok.ApplyPalette(_palette);
        ok.Clicked += (_, _) => { dlg.DialogResult = DialogResult.OK; dlg.Close(); };
        dlg.Controls.AddRange([tb, ok]);
        if (dlg.ShowDialog(this) == DialogResult.OK && _store.EditMessage(msg.Id, tb.Text))
        {
            RefreshMessages();
            SetStatus("Messaggio modificato.");
        }
    }

    internal void ApplySearchQuery(string query)
    {
        _searchHits = _store.Search(query).ToList();
        _drawerMode = DrawerMode.Search;
        RefreshDrawer();
        LayoutChrome();
        SetStatus($"Ricerca '{query}': {_searchHits.Count} risultati.");
    }

    private void ShowPinsDrawer()
    {
        _pinnedMessages = _store.GetPinnedMessages(_selectedChannelId).ToList();
        _drawerMode = DrawerMode.Pins;
        RefreshDrawer();
        LayoutChrome();
    }

    private void ToggleThreadDrawer()
    {
        if (_drawerMode == DrawerMode.Thread)
        {
            _drawerMode = DrawerMode.None;
            _btnThread.IsActive = false;
        }
        else
        {
            _activeThreadParentId ??= GetSelectedMessage()?.Id;
            _drawerMode = DrawerMode.Thread;
            _btnThread.IsActive = true;
            RefreshDrawer();
        }
        _btnThread.Invalidate();
        LayoutChrome();
    }

    private void RefreshDrawer()
    {
        _drawerList.BeginUpdate();
        _drawerList.Items.Clear();

        switch (_drawerMode)
        {
            case DrawerMode.Thread:
                _drawerTitle.Text = "Thread";
                _threadReplyPanel.Visible = true;
                if (!string.IsNullOrEmpty(_activeThreadParentId) && _store.GetMessage(_activeThreadParentId) is { } parent)
                {
                    _drawerList.Items.Add(parent);
                    _threadReplies = _store.GetThreadReplies(parent.Id).ToList();
                    foreach (var r in _threadReplies)
                        _drawerList.Items.Add(r);
                }
                else
                {
                    _threadReplies = [];
                }
                break;

            case DrawerMode.Search:
                _drawerTitle.Text = $"Ricerca ({_searchHits.Count})";
                _threadReplyPanel.Visible = false;
                foreach (var hit in _searchHits)
                    _drawerList.Items.Add(hit);
                break;

            case DrawerMode.Pins:
                _pinnedMessages = _store.GetPinnedMessages(_selectedChannelId).ToList();
                _drawerTitle.Text = $"Fissati ({_pinnedMessages.Count})";
                _threadReplyPanel.Visible = false;
                foreach (var pm in _pinnedMessages)
                    _drawerList.Items.Add(pm);
                break;
        }
        _drawerList.EndUpdate();
    }

    private void ActivateDrawerSelection()
    {
        if (_drawerMode == DrawerMode.Search && _drawerList.SelectedIndex >= 0 && _drawerList.SelectedIndex < _searchHits.Count)
        {
            var hit = _searchHits[_drawerList.SelectedIndex];
            SelectChannel(hit.Channel.Id);
            int idx = _channelMessages.FindIndex(m => m.Id == hit.Message.Id);
            if (idx >= 0) _messageList.SelectedIndex = idx;
        }
    }

    private void OpenNewChannelDialog()
    {
        using var dlg = new NewChannelDialog(_palette);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var ch = _store.CreateChannel(dlg.ChannelName, dlg.SelectedKind, dlg.Topic, dlg.RemoteChannelId);
        _channels = _store.GetChannels().ToList();
        RefreshChannelList();
        SelectChannel(ch.Id);
    }

    private void OpenBridgeDialog()
    {
        using var dlg = new SlackBridgeDialog(_store, _apiClient, _palette);
        dlg.ShowDialog(this);
        RefreshBridgeControls();
    }

    private async Task<RemoteSyncOutcome> SyncCurrentChannelAsync()
    {
        if (string.IsNullOrWhiteSpace(_selectedChannelId))
        {
            SetStatus("Nessun canale selezionato.");
            return new RemoteSyncOutcome(false, 0, 0, 0, null, "Nessun canale selezionato.");
        }

        SetStatus("Sincronizzazione paginata da Slack in corso...");
        var outcome = await SlackSyncCoordinator.SyncChannelHistoryAsync(_store, _apiClient, _selectedChannelId);
        _channels = _store.GetChannels().ToList();
        RefreshMessages();

        if (outcome.Complete)
        {
            SetStatus($"Sincronizzazione completata ({outcome.PagesFetched} pagine): {outcome.AddedCount} nuovi, {outcome.ReconciledCount} riconciliati.");
        }
        else
        {
            SetStatus($"Sincronizzazione incompleta ({outcome.PagesFetched} pagine salvate, {outcome.AddedCount} nuovi): {SlackApiClient.SanitizeSecrets(outcome.Error)}");
        }
        return outcome;
    }

    private void ExportCurrentChannel()
    {
        var ch = _channels.FirstOrDefault(c => c.Id == _selectedChannelId);
        if (ch == null) return;
        using var dlg = new SaveFileDialog
        {
            Title = "Esporta canale in Markdown",
            Filter = "Markdown (*.md)|*.md",
            FileName = $"{ch.Name}.md"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(dlg.FileName, _store.ExportChannelMarkdown(ch.Id));
        SetStatus($"Esportato in {Path.GetFileName(dlg.FileName)}");
    }

    internal bool HandleKeyShortcut(Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.K)) { _searchBox.InnerTextBox.Focus(); _searchBox.InnerTextBox.SelectAll(); return true; }
        if (keyData == (Keys.Control | Keys.N)) { OpenNewChannelDialog(); return true; }
        if (keyData == (Keys.Control | Keys.E)) { ExportCurrentChannel(); return true; }
        if (keyData == (Keys.Control | Keys.Shift | Keys.T)) { ToggleThreadDrawer(); return true; }
        if (keyData == Keys.Escape && !string.IsNullOrEmpty(_searchBox.Text)) { _searchBox.ClearInput(); return true; }
        return false;
    }

    internal void ApplyTheme(NoreaPalette requested)
    {
        bool hc = HighContrastOverride ?? SystemInformation.HighContrast;
        _palette = hc ? NoreaFluentChrome.HighContrastPalette : requested;

        BackColor = _palette.Bg;
        ForeColor = _palette.TextPrimary;
        _headerPanel.BackColor = _palette.HeaderBg;
        _bodyHost.BackColor = _palette.Bg;
        _statusBar.BackColor = _palette.HeaderBg;
        _statusLabel.ForeColor = _palette.TextMuted;

        _brandLabel.Font = _brandFont;
        _brandLabel.ForeColor = _palette.TextPrimary;
        _versionBadge.Font = _badgeFont;
        _versionBadge.BackColor = _palette.BadgeBg;
        _versionBadge.ForeColor = _palette.BadgeFg;

        _searchBox.ApplyPalette(_palette);
        _btnTheme.Text = _palette.IsDark ? "Chiaro" : "Scuro";
        _btnTheme.IconGlyph = _palette.IsDark ? "sun" : "moon";

        foreach (var b in new[] { _btnBridge, _btnThread, _btnExport, _btnTheme, _btnNewChannel, _btnPins, _btnSync, _btnReply, _btnReactUp, _btnReactCheck, _btnPin, _btnEdit, _btnAttach, _btnSend, _btnCloseDrawer, _btnSendReply })
            b.ApplyPalette(_palette);

        foreach (var card in new[] { _sidebarCard, _centerCard, _drawerCard })
            card.ApplyPalette(_palette);

        _wsTitleLabel.Font = _boldFont;
        _wsTitleLabel.ForeColor = _palette.TextPrimary;
        _wsTitleLabel.TextAlign = ContentAlignment.MiddleLeft;
        _channelList.BackColor = _palette.CardBg;
        _channelList.ForeColor = _palette.TextPrimary;
        _cbPresence.BackColor = _palette.InputBg;
        _cbPresence.ForeColor = _palette.TextPrimary;

        _channelTitle.Font = _titleFont;
        _channelTitle.ForeColor = _palette.TextPrimary;
        _channelTopic.Font = _smallFont;
        _channelTopic.ForeColor = _palette.TextMuted;
        _messageList.BackColor = _palette.CardBg;
        _messageList.ForeColor = _palette.TextPrimary;

        _composerBox.BackColor = _palette.InputBg;
        _composerBox.ForeColor = _palette.TextPrimary;
        _attachmentLabel.ForeColor = _palette.TextMuted;
        _attachmentLabel.Font = _smallFont;
        _chkSendRemote.ForeColor = _chkSendRemote.Enabled ? _palette.TextSecondary : _palette.TextMuted;
        _chkSendRemote.BackColor = _palette.CardBg;

        _drawerTitle.Font = _titleFont;
        _drawerTitle.ForeColor = _palette.TextPrimary;
        _drawerList.BackColor = _palette.CardBg;
        _drawerList.ForeColor = _palette.TextPrimary;
        _threadReplyBox.BackColor = _palette.InputBg;
        _threadReplyBox.ForeColor = _palette.TextPrimary;

        _channelList.Invalidate();
        _messageList.Invalidate();
        _drawerList.Invalidate();
        _presenceDot.Invalidate();
        _headerPanel.Invalidate();
        _statusBar.Invalidate();
        if (IsHandleCreated) NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
    }

    private void LayoutChrome()
    {
        int headerH = S(58);
        _headerPanel.Height = headerH;
        int pad = S(14);
        int gap = S(8);
        int btnH = S(32);
        int by = (headerH - btnH) / 2;

        _appIconBox.Bounds = new Rectangle(pad, (headerH - S(28)) / 2, S(28), S(28));
        _brandLabel.Location = new Point(_appIconBox.Right + S(10), (headerH - _brandLabel.PreferredHeight) / 2);
        _versionBadge.Bounds = new Rectangle(_brandLabel.Right + S(8), (headerH - S(20)) / 2, S(50), S(20));

        int rx = _headerPanel.ClientSize.Width - pad;
        _btnTheme.Bounds = new Rectangle(rx - S(82), by, S(82), btnH); rx = _btnTheme.Left - gap;
        _btnExport.Bounds = new Rectangle(rx - S(86), by, S(86), btnH); rx = _btnExport.Left - gap;
        _btnThread.Bounds = new Rectangle(rx - S(86), by, S(86), btnH); rx = _btnThread.Left - gap;
        _btnBridge.Bounds = new Rectangle(rx - S(112), by, S(112), btnH); rx = _btnBridge.Left - S(12);

        int searchLeft = _versionBadge.Right + S(16);
        int searchW = Math.Clamp(rx - searchLeft, S(180), S(420));
        _searchBox.Bounds = new Rectangle(searchLeft, (headerH - S(34)) / 2, searchW, S(34));

        _statusBar.Height = S(26);
        _statusLabel.Bounds = new Rectangle(pad, 0, Math.Max(100, _statusBar.ClientSize.Width - pad * 2), _statusBar.Height);

        int bodyW = _bodyHost.ClientSize.Width;
        int bodyH = _bodyHost.ClientSize.Height;
        int margin = S(12);
        int cardGap = S(10);
        int innerH = Math.Max(100, bodyH - margin * 2);

        int sidebarW = Math.Clamp(S(230), 190, 260);
        bool showDrawer = _drawerMode != DrawerMode.None;
        int drawerW = showDrawer ? Math.Clamp(S(310), 250, 360) : 0;

        _sidebarCard.Bounds = new Rectangle(margin, margin, sidebarW, innerH);
        int centerLeft = _sidebarCard.Right + cardGap;
        int centerW = Math.Max(260, bodyW - centerLeft - margin - (showDrawer ? drawerW + cardGap : 0));
        _centerCard.Bounds = new Rectangle(centerLeft, margin, centerW, innerH);

        _drawerCard.Visible = showDrawer;
        if (showDrawer)
            _drawerCard.Bounds = new Rectangle(_centerCard.Right + cardGap, margin, drawerW, innerH);

        LayoutSidebarCard();
        LayoutCenterCard();
        if (showDrawer) LayoutDrawerCard();
    }

    private void LayoutSidebarCard()
    {
        int pad = S(12);
        int w = Math.Max(100, _sidebarCard.ClientSize.Width - pad * 2);
        _wsTitleLabel.Bounds = new Rectangle(pad, pad, Math.Max(80, w - S(82)), S(28));
        _btnNewChannel.Bounds = new Rectangle(_sidebarCard.ClientSize.Width - pad - S(76), pad, S(76), S(28));

        int footerY = _sidebarCard.ClientSize.Height - pad - S(28);
        _presenceDot.Bounds = new Rectangle(pad + S(2), footerY + S(8), S(12), S(12));
        _cbPresence.Bounds = new Rectangle(pad + S(22), footerY, Math.Max(80, w - S(22)), S(26));

        int listTop = _wsTitleLabel.Bottom + S(10);
        _channelList.ItemHeight = S(30);
        _channelList.Bounds = new Rectangle(S(6), listTop, _sidebarCard.ClientSize.Width - S(12), Math.Max(40, footerY - listTop - S(10)));
    }

    private void LayoutCenterCard()
    {
        int pad = S(14);
        int w = Math.Max(160, _centerCard.ClientSize.Width - pad * 2);

        _channelHeader.Bounds = new Rectangle(pad, S(10), w, S(46));
        _channelTitle.Location = new Point(0, S(2));
        int hdrRight = w;
        if (_btnSync.Visible)
        {
            _btnSync.Bounds = new Rectangle(hdrRight - S(104), S(7), S(104), S(30));
            hdrRight = _btnSync.Left - S(6);
        }
        _btnPins.Bounds = new Rectangle(hdrRight - S(80), S(7), S(80), S(30));
        _channelTopic.Bounds = new Rectangle(0, S(25), Math.Max(80, _btnPins.Left - S(12)), S(18));

        int composerH = S(106);
        int actionBarH = S(34);
        _composerPanel.Bounds = new Rectangle(pad, _centerCard.ClientSize.Height - pad - composerH, w, composerH);
        _composerBox.Bounds = new Rectangle(0, 0, w, S(64));
        _btnAttach.Bounds = new Rectangle(0, S(72), S(80), S(30));
        _chkSendRemote.Location = new Point(_btnAttach.Right + S(10), S(77));
        _btnSend.Bounds = new Rectangle(w - S(94), S(72), S(94), S(30));
        int attLeft = _chkSendRemote.Right + S(10);
        _attachmentLabel.Bounds = new Rectangle(attLeft, S(78), Math.Max(0, _btnSend.Left - attLeft - S(8)), S(20));

        _msgActionBar.Bounds = new Rectangle(pad, _composerPanel.Top - actionBarH - S(4), w, actionBarH);
        int ax = 0;
        _btnReply.Bounds = new Rectangle(ax, S(2), S(74), S(28)); ax = _btnReply.Right + S(6);
        _btnReactUp.Bounds = new Rectangle(ax, S(2), S(42), S(28)); ax = _btnReactUp.Right + S(4);
        _btnReactCheck.Bounds = new Rectangle(ax, S(2), S(42), S(28)); ax = _btnReactCheck.Right + S(6);
        _btnPin.Bounds = new Rectangle(ax, S(2), S(64), S(28)); ax = _btnPin.Right + S(6);
        _btnEdit.Bounds = new Rectangle(ax, S(2), S(78), S(28));

        int msgTop = _channelHeader.Bottom + S(6);
        _messageList.Bounds = new Rectangle(pad, msgTop, w, Math.Max(60, _msgActionBar.Top - msgTop - S(6)));
    }

    private void LayoutDrawerCard()
    {
        int pad = S(12);
        int w = Math.Max(120, _drawerCard.ClientSize.Width - pad * 2);
        _drawerTitle.Location = new Point(pad, S(13));
        _btnCloseDrawer.Bounds = new Rectangle(_drawerCard.ClientSize.Width - pad - S(28), S(10), S(28), S(28));

        int listTop = S(46);
        if (_threadReplyPanel.Visible)
        {
            int replyH = S(92);
            _threadReplyPanel.Bounds = new Rectangle(pad, _drawerCard.ClientSize.Height - pad - replyH, w, replyH);
            _threadReplyBox.Bounds = new Rectangle(0, 0, w, S(54));
            _btnSendReply.Bounds = new Rectangle(w - S(90), S(60), S(90), S(30));
            _drawerList.Bounds = new Rectangle(pad, listTop, w, Math.Max(50, _threadReplyPanel.Top - listTop - S(8)));
        }
        else
        {
            _drawerList.Bounds = new Rectangle(pad, listTop, w, Math.Max(50, _drawerCard.ClientSize.Height - listTop - pad));
        }
    }

    private void DrawChannelItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _channels.Count) return;
        var ch = _channels[e.Index];
        bool selected = (e.State & DrawItemState.Selected) != 0;
        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);

        using (var bg = new SolidBrush(_palette.CardBg))
            g.FillRectangle(bg, e.Bounds);

        if (selected)
        {
            var pillRect = new RectangleF(e.Bounds.X + S(2), e.Bounds.Y + S(2), e.Bounds.Width - S(4), e.Bounds.Height - S(4));
            using var path = GraphicsHelper.RoundRect(pillRect, S(6));
            using var sel = new SolidBrush(_palette.CardSelectedBg);
            g.FillPath(sel, path);
        }

        Color fg = selected ? _palette.TextPrimary : _palette.TextSecondary;
        TextRenderer.DrawText(
            g,
            ch.DisplayName,
            selected ? _boldFont : _bodyFont,
            new Rectangle(e.Bounds.X + S(12), e.Bounds.Y, e.Bounds.Width - S(18), e.Bounds.Height),
            fg,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void MeasureMessageItem(object? sender, MeasureItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _channelMessages.Count) return;
        var m = _channelMessages[e.Index];
        int textW = Math.Max(140, _messageList.ClientSize.Width - S(64));
        var sz = TextRenderer.MeasureText(m.Text, _bodyFont, new Size(textW, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        int extra = 0;
        if (m.Attachments.Count > 0) extra += S(20);
        if (m.Reactions.Count > 0 || _store.GetReplyCount(m.Id) > 0) extra += S(24);
        e.ItemHeight = Math.Max(S(58), S(34) + sz.Height + extra + S(10));
    }

    private void DrawMessageItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _channelMessages.Count) return;
        var m = _channelMessages[e.Index];
        bool selected = (e.State & DrawItemState.Selected) != 0;
        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);

        using (var bg = new SolidBrush(selected ? _palette.CardHoverBg : _palette.CardBg))
            g.FillRectangle(bg, e.Bounds);

        int x = e.Bounds.X + S(8);
        int y = e.Bounds.Y + S(8);

        // Avatar circle
        Color avColor = m.Author.Equals("norea-bot", StringComparison.OrdinalIgnoreCase) ? _palette.BrandBlue : _palette.BrandRed;
        using (var ab = new SolidBrush(avColor))
            g.FillEllipse(ab, x, y, S(30), S(30));
        string initial = m.Author.Length > 0 ? m.Author[..1].ToUpperInvariant() : "?";
        TextRenderer.DrawText(g, initial, _boldFont, new Rectangle(x, y, S(30), S(30)), Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        int tx = x + S(42);
        int tw = Math.Max(100, e.Bounds.Width - tx - S(8));
        string deliveryBadge = m.DeliveryState switch
        {
            MessageDeliveryState.Pending => "  ·  ⏳ In attesa",
            MessageDeliveryState.Sent => "  ·  ✓ Slack",
            MessageDeliveryState.Failed => "  ·  ⚠ Fallito",
            MessageDeliveryState.Uncertain => "  ·  ❓ Esito incerto",
            _ => m.Origin == "slack" ? "  ·  Slack" : ""
        };
        string meta = $"@{m.Author}   {m.CreatedUtc.ToLocalTime():HH:mm}"
            + (m.EditedUtc != null ? "  (modificato)" : "")
            + (m.IsPinned ? "  ·  📌 Fissato" : "")
            + deliveryBadge;
        TextRenderer.DrawText(g, meta, _boldFont, new Rectangle(tx, y - S(1), tw, S(19)), _palette.TextPrimary, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        var bodyRect = new Rectangle(tx, y + S(20), tw, e.Bounds.Bottom - (y + S(24)));
        var bodySz = TextRenderer.MeasureText(m.Text, _bodyFont, new Size(tw, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, m.Text, _bodyFont, bodyRect, _palette.TextSecondary, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);

        int chipY = y + S(24) + bodySz.Height;
        if (m.Attachments.Count > 0)
        {
            TextRenderer.DrawText(g, "📎 " + string.Join(", ", m.Attachments.Select(a => a.FileName)), _smallFont, new Rectangle(tx, chipY, tw, S(18)), _palette.BrandBlue, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            chipY += S(20);
        }

        int cx = tx;
        foreach (var kv in m.Reactions)
        {
            string label = $"{kv.Key} {kv.Value.Count}";
            var rsz = TextRenderer.MeasureText(label, _smallFont);
            var pill = new RectangleF(cx, chipY, rsz.Width + S(12), S(20));
            using var path = GraphicsHelper.RoundRect(pill, S(9));
            using var pb = new SolidBrush(_palette.BadgeBg);
            g.FillPath(pb, path);
            TextRenderer.DrawText(g, label, _smallFont, Rectangle.Round(pill), _palette.BadgeFg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            cx += (int)pill.Width + S(6);
        }

        int replyCount = _store.GetReplyCount(m.Id);
        if (replyCount > 0)
        {
            string rLabel = replyCount == 1 ? "💬 1 risposta" : $"💬 {replyCount} risposte";
            TextRenderer.DrawText(g, rLabel, _smallFont, new Rectangle(cx + S(2), chipY, Math.Max(80, tw - (cx - tx)), S(20)), _palette.BrandBlue, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        using var sep = new Pen(Color.FromArgb(40, _palette.Border));
        g.DrawLine(sep, e.Bounds.X + S(8), e.Bounds.Bottom - 1, e.Bounds.Right - S(8), e.Bounds.Bottom - 1);
    }

    private void MeasureDrawerItem(object? sender, MeasureItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _drawerList.Items.Count) return;
        string text = _drawerList.Items[e.Index] switch
        {
            SlackMessage m => m.Text,
            SlackSearchHit h => $"{h.Channel.DisplayName} · {h.Message.Text}",
            _ => ""
        };
        int tw = Math.Max(100, _drawerList.ClientSize.Width - S(16));
        var sz = TextRenderer.MeasureText(text, _bodyFont, new Size(tw, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        e.ItemHeight = Math.Max(S(50), S(28) + sz.Height + S(12));
    }

    private void DrawDrawerItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _drawerList.Items.Count) return;
        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using (var bg = new SolidBrush(selected ? _palette.CardHoverBg : _palette.CardBg))
            g.FillRectangle(bg, e.Bounds);

        string header;
        string body;
        if (_drawerList.Items[e.Index] is SlackSearchHit hit)
        {
            header = $"{hit.Channel.DisplayName} · @{hit.Message.Author}";
            body = hit.Message.Text;
        }
        else if (_drawerList.Items[e.Index] is SlackMessage m)
        {
            header = $"@{m.Author} · {m.CreatedUtc.ToLocalTime():HH:mm}" + (m.IsPinned ? " · 📌" : "");
            body = m.Text;
        }
        else return;

        int pad = S(6);
        int tw = Math.Max(80, e.Bounds.Width - pad * 2);
        TextRenderer.DrawText(g, header, _boldFont, new Rectangle(e.Bounds.X + pad, e.Bounds.Y + S(6), tw, S(18)), _palette.BrandBlue, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, body, _bodyFont, new Rectangle(e.Bounds.X + pad, e.Bounds.Y + S(25), tw, e.Bounds.Height - S(30)), _palette.TextSecondary, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        using var sep = new Pen(Color.FromArgb(40, _palette.Border));
        g.DrawLine(sep, e.Bounds.X + S(4), e.Bounds.Bottom - 1, e.Bounds.Right - S(4), e.Bounds.Bottom - 1);
    }

    private void SetStatus(string text) => _statusLabel.Text = text;

    public void ExportPreview(string outDir)
    {
        Directory.CreateDirectory(outDir);
        Size = new Size(1280, 780);
        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        RefreshDrawer();
        _channelList.Refresh();
        _messageList.Refresh();
        _drawerList.Refresh();
        Application.DoEvents();
        using (var bmp = new Bitmap(Width, Height))
        {
            DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
            bmp.Save(Path.Combine(outDir, "slackrea_dark.png"), ImageFormat.Png);
        }

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        RefreshDrawer();
        _channelList.Refresh();
        _messageList.Refresh();
        _drawerList.Refresh();
        Application.DoEvents();
        using (var bmp = new Bitmap(Width, Height))
        {
            DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
            bmp.Save(Path.Combine(outDir, "slackrea_light.png"), ImageFormat.Png);
        }
    }
}
