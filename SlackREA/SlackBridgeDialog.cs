using NoreaDesign;

namespace SlackREA;

internal sealed class SlackBridgeDialog : Form
{
    private readonly SlackWorkspaceStore _store;
    private readonly SlackApiClient _apiClient;
    private readonly NoreaPalette _palette;

    private readonly Label _lblTokenStatus = new() { AutoSize = true };
    private readonly TextBox _txtBotToken = new() { UseSystemPasswordChar = true, AccessibleName = "Nuovo Slack Bot Token (xoxb-...)" };
    private readonly Label _lblHookStatus = new() { AutoSize = true };
    private readonly TextBox _txtWebhook = new() { UseSystemPasswordChar = true, AccessibleName = "Nuovo Incoming Webhook URL" };
    private readonly TextBox _txtRemoteCh = new() { AccessibleName = "ID canale Slack predefinito" };
    private readonly CheckBox _chkAutoSync = new() { AutoSize = true, Text = "Sincronizza automaticamente all'apertura (solo con Bot Token)" };
    private readonly Label _lblFeedback = new() { AutoSize = false };

    private readonly NoreaFluentButton _btnTest = new() { Kind = NoreaButtonKind.Secondary, Text = "Verifica auth.test", AccessibleName = "Verifica connessione con auth.test" };
    private readonly NoreaFluentButton _btnClear = new() { Kind = NoreaButtonKind.Danger, Text = "Rimuovi credenziali", AccessibleName = "Rimuovi token e webhook salvati" };
    private readonly NoreaFluentButton _btnCancel = new() { Kind = NoreaButtonKind.Secondary, Text = "Chiudi", AccessibleName = "Chiudi finestra" };
    private readonly NoreaFluentButton _btnSave = new() { Kind = NoreaButtonKind.Primary, Text = "Salva (DPAPI)", AccessibleName = "Salva credenziali cifrate con Windows DPAPI" };

    public SlackBridgeDialog(SlackWorkspaceStore store, SlackApiClient apiClient, NoreaPalette palette)
    {
        _store = store;
        _apiClient = apiClient;
        _palette = palette;

        Text = "Bridge Slack (Opzionale · Cifratura Windows DPAPI)";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(540, 410);
        BackColor = palette.CardBg;
        ForeColor = palette.TextPrimary;
        Font = NoreaStyles.CreateUiFont(9.5f);

        int pad = 22;
        int w = ClientSize.Width - pad * 2;
        int y = 16;

        var info = new Label
        {
            Text = "Token Bot (xoxb-...) e Incoming Webhook URL sono cifrati localmente con Windows DPAPI (utente corrente) prima di essere salvati su disco. I segreti in chiaro non vengono mai mostrati né registrati.",
            Location = new Point(pad, y),
            Size = new Size(w, 42),
            ForeColor = palette.TextMuted,
            Font = NoreaStyles.CreateUiFont(8.8f)
        };
        y += 50;

        var lblTok = MakeHeading("Bot Token Slack (opzionale, per auth.test / sync / chat.postMessage)", pad, y);
        y += 20;
        _lblTokenStatus.Location = new Point(pad, y);
        _lblTokenStatus.ForeColor = palette.BrandBlue;
        y += 20;
        _txtBotToken.Bounds = new Rectangle(pad, y, w, 28);
        StyleInput(_txtBotToken);
        y += 38;

        var lblHook = MakeHeading("Incoming Webhook URL (opzionale, https://hooks.slack.com/services/...)", pad, y);
        y += 20;
        _lblHookStatus.Location = new Point(pad, y);
        _lblHookStatus.ForeColor = palette.BrandBlue;
        y += 20;
        _txtWebhook.Bounds = new Rectangle(pad, y, w, 28);
        StyleInput(_txtWebhook);
        y += 38;

        var lblCh = MakeHeading("ID canale Slack remoto predefinito (opzionale, es. C0123456)", pad, y);
        y += 20;
        _txtRemoteCh.Bounds = new Rectangle(pad, y, w, 28);
        StyleInput(_txtRemoteCh);
        y += 36;

        _chkAutoSync.Location = new Point(pad, y);
        _chkAutoSync.ForeColor = palette.TextPrimary;
        y += 30;

        _lblFeedback.Bounds = new Rectangle(pad, y, w, 34);
        _lblFeedback.ForeColor = palette.TextMuted;
        _lblFeedback.Font = NoreaStyles.CreateUiFont(8.8f);
        y += 40;

        _btnTest.Bounds = new Rectangle(pad, y, 132, 32);
        _btnClear.Bounds = new Rectangle(pad + 140, y, 146, 32);
        _btnCancel.Bounds = new Rectangle(ClientSize.Width - pad - 188, y, 80, 32);
        _btnSave.Bounds = new Rectangle(ClientSize.Width - pad - 102, y, 102, 32);
        foreach (var b in new[] { _btnTest, _btnClear, _btnCancel, _btnSave })
            b.ApplyPalette(palette);

        _btnSave.Clicked += (_, _) => SaveBridge();
        _btnClear.Clicked += (_, _) => ClearCredentials();
        _btnTest.Clicked += async (_, _) => await TestConnectionAsync();
        _btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.OK; Close(); };

        Controls.AddRange([info, lblTok, _lblTokenStatus, _txtBotToken, lblHook, _lblHookStatus, _txtWebhook, lblCh, _txtRemoteCh, _chkAutoSync, _lblFeedback, _btnTest, _btnClear, _btnCancel, _btnSave]);
        RefreshStatus();
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, palette);
    }

    private void RefreshStatus()
    {
        var cfg = _store.GetBridgeConfig();
        _lblTokenStatus.Text = cfg.HasBotToken
            ? $"Salvato (DPAPI): {cfg.BotTokenMasked}" + (string.IsNullOrWhiteSpace(cfg.RemoteTeamName) ? "" : $" · Workspace: {cfg.RemoteTeamName}")
            : "Nessun Bot Token configurato.";
        _lblHookStatus.Text = cfg.HasWebhook
            ? $"Salvato (DPAPI): {cfg.WebhookUrlMasked}"
            : "Nessun Incoming Webhook configurato.";
        _txtRemoteCh.Text = cfg.DefaultRemoteChannelId ?? "";
        _chkAutoSync.Checked = cfg.AutoSyncOnOpen;
        _btnTest.Enabled = cfg.HasBotToken;
        _btnClear.Enabled = cfg.IsConfigured;
    }

    private void SaveBridge()
    {
        try
        {
            _store.ConfigureBridge(
                botToken: string.IsNullOrWhiteSpace(_txtBotToken.Text) ? null : _txtBotToken.Text,
                webhookUrl: string.IsNullOrWhiteSpace(_txtWebhook.Text) ? null : _txtWebhook.Text,
                defaultRemoteChannelId: _txtRemoteCh.Text,
                autoSyncOnOpen: _chkAutoSync.Checked);
            _txtBotToken.Clear();
            _txtWebhook.Clear();
            RefreshStatus();
            _lblFeedback.ForeColor = _palette.StatusGreen;
            _lblFeedback.Text = "Configurazione salvata e cifrata con Windows DPAPI.";
        }
        catch (Exception ex)
        {
            _lblFeedback.ForeColor = _palette.StatusCoral;
            _lblFeedback.Text = ex.Message;
        }
    }

    private void ClearCredentials()
    {
        _store.ConfigureBridge(
            defaultRemoteChannelId: "",
            remoteTeamName: "",
            autoSyncOnOpen: false,
            clearBotToken: true,
            clearWebhook: true);
        _txtBotToken.Clear();
        _txtWebhook.Clear();
        RefreshStatus();
        _lblFeedback.ForeColor = _palette.TextMuted;
        _lblFeedback.Text = "Credenziali locali rimosse.";
    }

    private async Task TestConnectionAsync()
    {
        string? token = _store.GetDecryptedBotToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            _lblFeedback.ForeColor = _palette.StatusCoral;
            _lblFeedback.Text = "Salva prima un Bot Token valido.";
            return;
        }

        _btnTest.Enabled = false;
        _lblFeedback.ForeColor = _palette.TextMuted;
        _lblFeedback.Text = "Verifica auth.test in corso...";
        try
        {
            var res = await _apiClient.TestAuthAsync(token);
            if (res.Ok)
            {
                _store.ConfigureBridge(remoteTeamName: res.Team, autoSyncOnOpen: _chkAutoSync.Checked);
                RefreshStatus();
                _lblFeedback.ForeColor = _palette.StatusGreen;
                _lblFeedback.Text = $"Connesso a {res.Team} come @{res.User}.";
            }
            else
            {
                _lblFeedback.ForeColor = _palette.StatusCoral;
                _lblFeedback.Text = $"auth.test rifiutato: {res.Error}";
            }
        }
        catch (Exception ex)
        {
            _lblFeedback.ForeColor = _palette.StatusCoral;
            _lblFeedback.Text = $"Errore rete: {ex.Message}";
        }
        finally
        {
            _btnTest.Enabled = _store.GetBridgeConfig().HasBotToken;
        }
    }

    private Label MakeHeading(string text, int x, int y) => new()
    {
        Text = text,
        Location = new Point(x, y),
        AutoSize = true,
        ForeColor = _palette.TextPrimary,
        Font = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold)
    };

    private void StyleInput(TextBox tb)
    {
        tb.BackColor = _palette.InputBg;
        tb.ForeColor = _palette.TextPrimary;
        tb.BorderStyle = BorderStyle.FixedSingle;
    }
}
