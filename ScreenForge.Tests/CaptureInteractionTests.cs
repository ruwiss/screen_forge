using System.Drawing;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenForge.Capture;
using ScreenForge.Editor;
using ScreenForge.Settings;
using ScreenForge.Tray;
using ScreenForge.Windows;
using SkiaSharp;

namespace ScreenForge.Tests;

[Collection("WPF")]
public sealed class CaptureInteractionTests
{
    [Fact]
    public void GameMode_PreservesCaptureKeysAndShowsOtherShortcuts()
    {
        WpfRunner.Run(() =>
        {
            var settings = AppSettings.Deserialize("""{"GameModeEnabled":true}""")!;
            settings.FullScreenHotkey.Key = "F9";
            settings.CollageHotkey.Key = "F8";
            var menu = new TrayMenu();
            menu.Refresh(settings, "1.3.0");

            Assert.True(menu.GameMode.IsChecked);
            Assert.Equal("Duraklatıldı", menu.RegionCapture.InputGestureText);
            Assert.Equal("Duraklatıldı", menu.FullCapture.InputGestureText);
            Assert.True(menu.RegionCapture.IsEnabled);
            Assert.True(menu.FullCapture.IsEnabled);
            Assert.Equal("F8", menu.FreeCanvas.InputGestureText);
            Assert.Equal("Alt+Shift+T", menu.Translate.InputGestureText);
            Assert.Equal(Visibility.Visible, menu.Update.Visibility);

            settings.GameModeEnabled = false;
            menu.Refresh(settings, null);
            Assert.False(menu.GameMode.IsChecked);
            Assert.Equal("Alt+Shift+S", menu.RegionCapture.InputGestureText);
            Assert.Equal("F9", menu.FullCapture.InputGestureText);
            Assert.Equal(Visibility.Collapsed, menu.Update.Visibility);
        });
    }

    [Fact]
    public void RegionShortcut_EntersFreeCanvasOnlyBeforeEditing()
    {
        WpfRunner.Run(() =>
        {
            var window = new CaptureOverlayWindow(null, new Rectangle(0, 0, 640, 400), new AppSettings())
            {
                // Mevcut sahne kullanarak gerçek panoya dokunma.
                FreeSceneProvider = () => new Scene { CanvasSize = new SKSize(640, 400) },
            };
            Assert.True(window.TryEnterFreeMode());
            Assert.IsType<InteractiveCanvas>(window.EditHost.Child);
            Assert.False(window.TryEnterFreeMode());
        });
    }

    [Fact]
    public void Crop_CopiesOnlySelectedRowsAndPreservesChannelOrder()
    {
        byte[] pixels =
        [
            0, 0, 0, 255, 10, 20, 30, 255, 0, 0, 0, 255,
            0, 0, 0, 255, 40, 50, 60, 255, 0, 0, 0, 255,
        ];
        var source = BitmapSource.Create(3, 2, 96, 96, PixelFormats.Pbgra32, null, pixels, 12);
        using var crop = ScreenCapture.Crop(source, new Rectangle(1, 0, 1, 2));
        Assert.Equal(1, crop.Width);
        Assert.Equal(2, crop.Height);
        Assert.Equal(new SKColor(30, 20, 10), crop.GetPixel(0, 0));
        Assert.Equal(new SKColor(60, 50, 40), crop.GetPixel(0, 1));
    }
}
