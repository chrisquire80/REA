using System.Windows.Forms;
using NoreaDesign;
using SlackREA;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class SlackReaUiTests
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
    public void SlackRea_ChannelsComposerThreadsReactionsPinsSearchThemesAndAccessibility()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea-slack-ui-").FullName;
        try
        {
            string wsPath = Path.Combine(tempDir, "workspace.json");
            RunSta(() =>
            {
                using var form = new SlackREA.MainForm(wsPath, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Accessibility & TabStop
                Assert.False(string.IsNullOrWhiteSpace(form.SearchBoxControl.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.BridgeButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ThreadButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ExportButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ThemeButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.NewChannelButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ComposerTextBox.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SendButton.AccessibleName));

                // Non-overlapping cards
                Assert.False(form.SidebarCard.Bounds.IntersectsWith(form.CenterCard.Bounds));
                Assert.True(form.DrawerVisible);
                Assert.False(form.CenterCard.Bounds.IntersectsWith(form.DrawerCard.Bounds));

                // Channel selection & posting
                Assert.True(form.SelectChannelByName("sviluppo"));
                int before = form.VisibleMessageCount;
                Assert.True(form.PostFromComposer("Nuovo messaggio di test UI"));
                Assert.Equal(before + 1, form.VisibleMessageCount);

                // Thread drawer + reply + reaction + pin
                Assert.True(form.OpenThreadForSelected());
                Assert.True(form.PostThreadReply("Risposta nel thread UI"));
                Assert.Equal(1, form.ThreadReplyCount);
                Assert.True(form.ToggleReactionOnSelected("👍"));
                Assert.True(form.TogglePinOnSelected());

                // Search filter
                form.ApplySearchQuery("in:#sviluppo has:pin");
                Assert.Equal(1, form.SearchResultCount);

                // Themes: Dark -> Light -> HighContrast
                form.ApplyTheme(NoreaStyles.Light);
                Assert.Equal(NoreaStyles.Light.Bg, form.BackColor);
                Assert.Equal("Scuro", form.ThemeButton.Text);

                form.HighContrastOverride = true;
                form.ApplyTheme(NoreaStyles.Light);
                Assert.Equal(NoreaFluentChrome.HighContrastPalette.Bg, form.BackColor);
                Assert.Equal("HighContrast", form.CurrentPalette.Name);

                form.HighContrastOverride = false;
                form.ApplyTheme(NoreaStyles.Dark);
                Assert.Equal(NoreaStyles.Dark.Bg, form.BackColor);

                // Shortcuts
                form.SearchBoxControl.Text = "abc";
                Assert.True(form.HandleKeyShortcut(Keys.Escape));
                Assert.Equal("", form.SearchBoxControl.Text);

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
