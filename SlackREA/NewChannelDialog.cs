using NoreaDesign;

namespace SlackREA;

internal sealed class NewChannelDialog : Form
{
    private readonly TextBox _txtName = new() { AccessibleName = "Nome del canale o contatto" };
    private readonly ComboBox _cbKind = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Tipo canale" };
    private readonly TextBox _txtTopic = new() { AccessibleName = "Argomento o descrizione" };
    private readonly TextBox _txtRemoteId = new() { AccessibleName = "ID canale Slack remoto opzionale" };
    private readonly NoreaFluentButton _btnOk = new() { Kind = NoreaButtonKind.Primary, Text = "Crea", AccessibleName = "Crea canale" };
    private readonly NoreaFluentButton _btnCancel = new() { Kind = NoreaButtonKind.Secondary, Text = "Annulla", AccessibleName = "Annulla" };

    public string ChannelName => _txtName.Text.Trim();
    public ChannelKind SelectedKind => _cbKind.SelectedIndex switch
    {
        1 => ChannelKind.PrivateChannel,
        2 => ChannelKind.DirectMessage,
        _ => ChannelKind.PublicChannel
    };
    public string Topic => _txtTopic.Text.Trim();
    public string? RemoteChannelId => string.IsNullOrWhiteSpace(_txtRemoteId.Text) ? null : _txtRemoteId.Text.Trim();

    public NewChannelDialog(NoreaPalette palette)
    {
        Text = "Nuovo canale o messaggio diretto";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(440, 290);
        BackColor = palette.CardBg;
        ForeColor = palette.TextPrimary;
        Font = NoreaStyles.CreateUiFont(9.5f);

        _cbKind.Items.AddRange(["Canale pubblico (#)", "Canale privato (🔒)", "Messaggio diretto (@)"]);
        _cbKind.SelectedIndex = 0;

        int pad = 20;
        int w = ClientSize.Width - pad * 2;
        int y = 18;

        var lblName = MakeLabel("Nome", pad, y, palette);
        y += 22;
        _txtName.Bounds = new Rectangle(pad, y, w, 28);
        StyleInput(_txtName, palette);
        y += 38;

        var lblKind = MakeLabel("Tipo", pad, y, palette);
        y += 22;
        _cbKind.Bounds = new Rectangle(pad, y, w, 28);
        _cbKind.BackColor = palette.InputBg;
        _cbKind.ForeColor = palette.TextPrimary;
        y += 38;

        var lblTopic = MakeLabel("Argomento (opzionale)", pad, y, palette);
        y += 22;
        _txtTopic.Bounds = new Rectangle(pad, y, w, 28);
        StyleInput(_txtTopic, palette);
        y += 38;

        var lblRemote = MakeLabel("ID canale Slack remoto (opzionale, es. C0123456)", pad, y, palette);
        y += 22;
        _txtRemoteId.Bounds = new Rectangle(pad, y, w, 28);
        StyleInput(_txtRemoteId, palette);
        y += 42;

        _btnCancel.Bounds = new Rectangle(ClientSize.Width - pad - 188, y, 88, 32);
        _btnOk.Bounds = new Rectangle(ClientSize.Width - pad - 92, y, 92, 32);
        _btnCancel.ApplyPalette(palette);
        _btnOk.ApplyPalette(palette);
        _btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        _btnOk.Clicked += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_txtName.Text))
            {
                MessageBox.Show(this, "Inserisci un nome valido.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };

        Controls.AddRange([lblName, _txtName, lblKind, _cbKind, lblTopic, _txtTopic, lblRemote, _txtRemoteId, _btnCancel, _btnOk]);
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, palette);
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            else if (e.KeyCode == Keys.Enter && !_btnCancel.Focused) { _btnOk.PerformClick(); }
        };
    }

    private static Label MakeLabel(string text, int x, int y, NoreaPalette p) => new()
    {
        Text = text,
        Location = new Point(x, y),
        AutoSize = true,
        ForeColor = p.TextMuted,
        Font = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold)
    };

    private static void StyleInput(TextBox tb, NoreaPalette p)
    {
        tb.BackColor = p.InputBg;
        tb.ForeColor = p.TextPrimary;
        tb.BorderStyle = BorderStyle.FixedSingle;
    }
}
