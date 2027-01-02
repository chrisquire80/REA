using System.Net;
using System.Windows.Forms;
using NoreaDesign;
using SendREA;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class SendReaUiTests
{
    static void RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
            throw new AggregateException("STA test failed", captured);
    }

    [Fact]
    public void SendRea_StartsOffline_SwitchesViews_SupportsThemesAndA11y_NoOverlap()
    {
        RunSta(() =>
        {
            using var identity = SendIdentity.CreateNew(persistInUserKeyStore: false);
            var settings = new SendSettings
            {
                Alias = "Test-PC",
                EnableUdpDiscovery = false,
                AllowLoopbackForTests = true
            };

            using var form = new SendREA.MainForm(identity, settings, autoLoadInterfaces: true, initialPalette: NoreaStyles.Dark)
            {
                Opacity = 0,
                ShowInTaskbar = false
            };
            form.Show();
            Application.DoEvents();

            // Avvio strettamente offline.
            Assert.False(form.Node.IsOnline);
            Assert.Contains("Offline", form.NetStateText);
            Assert.Equal(SendREA.MainForm.SendViewMode.Send, form.CurrentView);

            // Accessibility names presenti.
            Assert.False(string.IsNullOrWhiteSpace(form.TabSendButton.AccessibleName));
            Assert.False(string.IsNullOrWhiteSpace(form.TabReceiveButton.AccessibleName));
            Assert.False(string.IsNullOrWhiteSpace(form.ToggleOnlineButton.AccessibleName));
            Assert.False(string.IsNullOrWhiteSpace(form.SendButton.AccessibleName));
            Assert.False(string.IsNullOrWhiteSpace(form.CopyTextButton.AccessibleName));

            // Nessuna sovrapposizione card in vista Invia (coordinate schermo reali).
            Assert.False(form.PeersCard.Bounds.IntersectsWith(form.ComposeCard.Bounds));
            Assert.False(form.NavCard.RectangleToScreen(form.NavCard.ClientRectangle)
                .IntersectsWith(form.PeersCard.RectangleToScreen(form.PeersCard.ClientRectangle)));

            // Scorciatoia Alt+2 -> vista Ricevi, nessuna sovrapposizione e PIN separati/validati.
            Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.D2));
            Application.DoEvents();
            Assert.Equal(SendREA.MainForm.SendViewMode.Receive, form.CurrentView);
            Assert.False(form.IdentityCard.Bounds.IntersectsWith(form.HistoryCard.Bounds));
            Assert.NotSame(form.ReceivePinBox, form.TargetPinBox);
            form.RequirePinCheckBox.Checked = true;
            form.ReceivePinBox.Text = "";
            Assert.False(form.ApplyPinSettings());
            Assert.False(form.RequirePinCheckBox.Checked);
            Assert.False(settings.RequirePin);

            form.ReceivePinBox.Text = "654321";
            form.RequirePinCheckBox.Checked = true;
            Assert.True(form.ApplyPinSettings());
            Assert.True(settings.RequirePin);
            Assert.Equal("654321", settings.Pin);
            Assert.Equal("", form.TargetPinBox.Text);

            // Scorciatoia Alt+1 -> vista Invia.
            Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.D1));
            Assert.Equal(SendREA.MainForm.SendViewMode.Send, form.CurrentView);

            // Temi: Light -> Alto Contrasto -> Dark.
            form.ApplyTheme(NoreaStyles.Light);
            Assert.Equal(NoreaStyles.Light.Bg, form.BackColor);
            form.HighContrastOverride = true;
            form.ApplyTheme(NoreaStyles.Light);
            Assert.Equal(NoreaFluentChrome.HighContrastPalette.Bg, form.BackColor);
            form.HighContrastOverride = false;
            form.ApplyTheme(NoreaStyles.Dark);

            // Nessuna modifica automatica della clipboard o apertura file.
            form.Close();
        });
    }
}
