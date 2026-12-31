using System.Windows;
using System.Windows.Controls;
using ScreenForge.Settings;

namespace ScreenForge.Tray;

public partial class TrayMenu : ContextMenu
{
    public TrayMenu() => InitializeComponent();

    internal void Refresh(AppSettings settings, string? updateVersion)
    {
        GameMode.IsChecked = settings.GameModeEnabled;
        Presenter.IsChecked = settings.Presenter.Enabled;
        Subtitle.IsChecked = settings.Subtitle.Enabled;
        RegionCapture.InputGestureText = Shortcut(settings.RegionHotkey, GameMode.IsChecked);
        FullCapture.InputGestureText = Shortcut(settings.FullScreenHotkey, GameMode.IsChecked);
        FreeCanvas.InputGestureText = Shortcut(settings.CollageHotkey);
        Translate.InputGestureText = Shortcut(settings.QuickTranslateHotkey);
        Update.Visibility = string.IsNullOrWhiteSpace(updateVersion) ? Visibility.Collapsed : Visibility.Visible;
        Update.Header = $"Güncelleme mevcut ({updateVersion})";
    }

    private static string Shortcut(HotkeyConfig key, bool paused = false) =>
        !key.IsValid ? "" : paused ? "Duraklatıldı" : key.ToString().Replace(" + ", "+");
}
