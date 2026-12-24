using NoreaDesign;

namespace TriliumREA;

internal sealed class PromptDialog : Form
{
    private readonly TextBox _input;

    public string Value => _input.Text;

    public PromptDialog(string title, string prompt, NoreaPalette palette, string initialValue = "", bool isPassword = false)
    {
        float s = DeviceDpi / 96f;
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size((int)(450 * s), (int)(164 * s));
        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;
        Font = NoreaStyles.CreateUiFont(9.2f);
        KeyPreview = true;

        var lbl = new Label
        {
            Text = prompt,
            Location = new Point((int)(20 * s), (int)(16 * s)),
            Size = new Size((int)(410 * s), (int)(32 * s)),
            ForeColor = palette.TextSecondary,
            BackColor = palette.Bg,
            AutoEllipsis = true,
            UseMnemonic = false
        };

        var inputBox = new NoreaCardPanel
        {
            CornerRadius = 6,
            FillColor = palette.InputBg,
            BorderColor = palette.BorderStrong,
            Bounds = new Rectangle((int)(20 * s), (int)(54 * s), (int)(410 * s), (int)(34 * s))
        };
        _input = new TextBox
        {
            Text = initialValue,
            BorderStyle = BorderStyle.None,
            BackColor = palette.InputBg,
            ForeColor = palette.TextPrimary,
            Font = NoreaStyles.CreateUiFont(9.5f),
            UseSystemPasswordChar = isPassword,
            AccessibleName = prompt
        };
        _input.Bounds = new Rectangle((int)(10 * s), (inputBox.Height - _input.PreferredHeight) / 2, inputBox.Width - (int)(20 * s), _input.PreferredHeight);
        inputBox.Controls.Add(_input);

        var btnCancel = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Secondary,
            Text = "Annulla",
            Font = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold),
            Bounds = new Rectangle((int)(222 * s), (int)(108 * s), (int)(98 * s), (int)(34 * s)),
            AccessibleName = "Annulla"
        };
        btnCancel.ApplyPalette(palette);
        btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        var btnOk = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Primary,
            IconGlyph = "check",
            Text = "Conferma",
            Font = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold),
            Bounds = new Rectangle((int)(328 * s), (int)(108 * s), (int)(102 * s), (int)(34 * s)),
            AccessibleName = "Conferma"
        };
        btnOk.ApplyPalette(palette);
        btnOk.Clicked += (_, _) => { DialogResult = DialogResult.OK; Close(); };

        Controls.AddRange([lbl, inputBox, btnCancel, btnOk]);
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, palette);
        Shown += (_, _) => { _input.Focus(); _input.SelectAll(); };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { DialogResult = DialogResult.OK; Close(); }
            else if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
        };
    }

    public static string? ShowPrompt(IWin32Window owner, string title, string prompt, NoreaPalette palette, string initialValue = "", bool isPassword = false)
    {
        using var dlg = new PromptDialog(title, prompt, palette, initialValue, isPassword);
        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.Value : null;
    }
}
