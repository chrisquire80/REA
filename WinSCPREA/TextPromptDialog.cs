using NoreaDesign;

namespace WinSCPREA;

internal sealed class TextPromptDialog : Form
{
    private readonly TextBox _input;
    private readonly Font _uiFont = NoreaStyles.CreateUiFont(9.2f);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold);

    public string Value => _input.Text;

    public TextPromptDialog(string title, string prompt, string initialValue = "", NoreaPalette? palette = null)
    {
        var p = palette ?? NoreaStyles.CurrentPalette;
        Text = title;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = p.Bg;
        ForeColor = p.TextPrimary;
        Font = _uiFont;

        ClientSize = new Size(S(460), S(168));
        int pad = S(18);
        int cw = ClientSize.Width - pad * 2;

        var lbl = new Label
        {
            Text = prompt,
            Location = new Point(pad, S(18)),
            Size = new Size(cw, S(24)),
            ForeColor = p.TextPrimary,
            BackColor = p.Bg,
            Font = _uiFont,
            UseMnemonic = false
        };

        var inputCard = new NoreaCardPanel
        {
            CornerRadius = 7,
            FillColor = p.InputBg,
            BorderColor = p.Border,
            Bounds = new Rectangle(pad, S(48), cw, S(36))
        };
        _input = new TextBox
        {
            Text = initialValue,
            BorderStyle = BorderStyle.None,
            BackColor = p.InputBg,
            ForeColor = p.TextPrimary,
            Font = _uiFont,
            AccessibleName = prompt
        };
        _input.Bounds = new Rectangle(S(10), (inputCard.Height - _input.PreferredHeight) / 2, cw - S(20), _input.PreferredHeight);
        inputCard.Controls.Add(_input);

        var btnCancel = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Secondary,
            Text = "Annulla",
            Font = _btnFont,
            Bounds = new Rectangle(ClientSize.Width - pad - S(202), S(112), S(96), S(34)),
            AccessibleName = "Annulla"
        };
        btnCancel.ApplyPalette(p);
        btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        var btnOk = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Primary,
            Text = "Conferma",
            Font = _btnFont,
            Bounds = new Rectangle(ClientSize.Width - pad - S(98), S(112), S(98), S(34)),
            AccessibleName = "Conferma"
        };
        btnOk.ApplyPalette(p);
        btnOk.Clicked += (_, _) => { DialogResult = DialogResult.OK; Close(); };

        var hiddenAccept = new Button { Size = Size.Empty, Location = new Point(-10, -10), TabStop = false, DialogResult = DialogResult.OK };
        var hiddenCancel = new Button { Size = Size.Empty, Location = new Point(-10, -10), TabStop = false, DialogResult = DialogResult.Cancel };
        AcceptButton = hiddenAccept;
        CancelButton = hiddenCancel;

        Controls.AddRange([lbl, inputCard, btnCancel, btnOk, hiddenAccept, hiddenCancel]);
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, p);
        Shown += (_, _) => { _input.Focus(); _input.SelectAll(); };
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiFont.Dispose();
            _btnFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
