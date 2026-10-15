using System.Windows;
using System.Windows.Controls;
using ScreenForge.Settings;
using ScreenForge.Windows;

namespace ScreenForge.Tests;

[Collection("WPF")]
public sealed class QuickTranslateWindowTests
{
    [Fact]
    public void Constructor_WithSelectedText_SeedsInputBox()
    {
        WpfRunner.Run(() =>
        {
            // Seçili metin kurucuda yazılıyor; zamanlayıcılar ondan önce hazır olmalı.
            var window = new QuickTranslateWindow(new AppSettings(), "Merhaba dünya");

            var input = (TextBox)window.FindName("TxtInput")!;
            Assert.Equal("Merhaba dünya", input.Text);

            window.Close();
        });
    }

    [Fact]
    public void UseIncomingText_ReplacesExistingInput()
    {
        WpfRunner.Run(() =>
        {
            var window = new QuickTranslateWindow(new AppSettings(), "ilk");
            window.UseIncomingText("ikinci metin");

            var input = (TextBox)window.FindName("TxtInput")!;
            Assert.Equal("ikinci metin", input.Text);

            window.Close();
        });
    }

    [Fact]
    public void Constructor_WithPreparedTranslation_ShowsResultImmediately()
    {
        WpfRunner.Run(() =>
        {
            var prepared = new QuickTranslatePrepared("Hello world", "tr", "en");
            var window = new QuickTranslateWindow(new AppSettings(), "Merhaba dünya", prepared);

            var input = (TextBox)window.FindName("TxtInput")!;
            var result = (TextBox)window.FindName("TxtResult")!;
            var status = (TextBlock)window.FindName("TxtStatus")!;
            var langs = (TextBlock)window.FindName("TxtLangs")!;
            var host = (System.Windows.Controls.Border)window.FindName("ResultHost")!;

            Assert.Equal("Merhaba dünya", input.Text);
            Assert.Equal("Hello world", result.Text);
            Assert.Equal("", status.Text);
            Assert.Equal("tr → en", langs.Text);
            Assert.Equal(Visibility.Visible, host.Visibility);

            window.Close();
        });
    }

    [Fact]
    public void CopyButton_UsesIconInsteadOfLabel()
    {
        WpfRunner.Run(() =>
        {
            var window = new QuickTranslateWindow(new AppSettings());
            var button = (Button)window.FindName("BtnCopy")!;

            Assert.IsType<System.Windows.Shapes.Path>(button.Content);
            Assert.Equal("Çeviriyi kopyala", button.ToolTip);

            window.Close();
        });
    }
}
