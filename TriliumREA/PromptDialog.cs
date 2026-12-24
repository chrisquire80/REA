using NoreaDesign;

namespace TriliumREA;

internal sealed class PromptDialog : Form
{
    private readonly TextBox _input;

    public string Value => _input.Text;

    public PromptDialog(string title, string prompt, NoreaPalette palette, string initialValue = "", bool isPassword = false)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(440, 168);

        NoreaStyles.ApplyForm(this, palette);

        var lbl = new Label
        {
            Text = prompt,
            Location = new Point(20, 18),
            Size = new Size(400, 36),
            AutoEllipsis = true
        };
        NoreaStyles.StyleLabel(lbl, palette, heading: false);

        _input = new TextBox
        {
            Text = initialValue,
            Location = new Point(20, 60),
            Size = new Size(400, 30),
            UseSystemPasswordChar = isPassword
        };
        NoreaStyles.StyleInput(_input, palette);

        var btnCancel = new Button
        {
            Text = "Annulla",
            DialogResult = DialogResult.Cancel,
            Location = new Point(220, 112),
            Size = new Size(94, 34)
        };
        NoreaStyles.StyleButton(btnCancel, palette, NoreaButtonStyle.Secondary);

        var btnOk = new Button
        {
            Text = "Conferma",
            DialogResult = DialogResult.OK,
            Location = new Point(324, 112),
            Size = new Size(96, 34)
        };
        NoreaStyles.StyleButton(btnOk, palette, NoreaButtonStyle.Primary);

        Controls.AddRange([lbl, _input, btnCancel, btnOk]);
        AcceptButton = btnOk;
        CancelButton = btnCancel;
    }

    public static string? ShowPrompt(IWin32Window owner, string title, string prompt, NoreaPalette palette, string initialValue = "", bool isPassword = false)
    {
        using var dlg = new PromptDialog(title, prompt, palette, initialValue, isPassword);
        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.Value : null;
    }
}
