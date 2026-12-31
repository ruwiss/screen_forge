using System.Windows;
using ScreenForge.Settings;
using H.NotifyIcon;

namespace ScreenForge.Tray;

/// <summary>
/// Sistem tepsisi ikonu ve sağ-tık menüsü. Uygulamanın görünen tek kalıcı yüzeyi.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly TaskbarIcon _icon;

    public event Action? CaptureRegionRequested;
    public event Action? CaptureFullScreenRequested;
    public event Action? CollageRequested;
    public event Action? ColorPickerRequested;
    public event Action? TrayUploadRequested;
    public event Action? QuickTranslateRequested;
    public event Action? BackgroundEditRequested;
    public event Action? SettingsRequested;
    public event Action? AboutRequested;
    public event Action? ExitRequested;
    public event Action? UpdateRequested;
    public Func<string?>? GetAvailableUpdate { get; set; }
    public event Action<bool>? PresenterEnabledChanged;
    public event Action<bool>? GameModeChanged;
    public event Action<bool>? SubtitleEnabledChanged;
    private readonly TrayMenu _menu = new();

    public TrayIconService(AppSettings settings)
    {
        _icon = new TaskbarIcon
        {
            ToolTipText = "ScreenForge",
            Icon = LoadIconNative(),
            NoLeftClickDelay = true,
            ContextMenu = _menu,
            LeftClickCommand = new RelayCommandLite(() => CaptureRegionRequested?.Invoke()),
        };

        _menu.RegionCapture.Click += (_, _) => CaptureRegionRequested?.Invoke();
        _menu.FullCapture.Click += (_, _) => CaptureFullScreenRequested?.Invoke();
        _menu.FreeCanvas.Click += (_, _) => CollageRequested?.Invoke();
        _menu.Picker.Click += (_, _) => ColorPickerRequested?.Invoke();
        _menu.Upload.Click += (_, _) => TrayUploadRequested?.Invoke();
        _menu.Translate.Click += (_, _) => QuickTranslateRequested?.Invoke();
        _menu.BackgroundEdit.Click += (_, _) => BackgroundEditRequested?.Invoke();
        _menu.GameMode.Click += (_, _) =>
        {
            GameModeChanged?.Invoke(_menu.GameMode.IsChecked);
            UpdateTooltip();
        };
        _menu.Presenter.Click += (_, _) => PresenterEnabledChanged?.Invoke(_menu.Presenter.IsChecked);
        _menu.Subtitle.Click += (_, _) => SubtitleEnabledChanged?.Invoke(_menu.Subtitle.IsChecked);
        _menu.Preferences.Click += (_, _) => SettingsRequested?.Invoke();
        _menu.About.Click += (_, _) => AboutRequested?.Invoke();
        _menu.Exit.Click += (_, _) => ExitRequested?.Invoke();
        _menu.Update.Click += (_, _) => UpdateRequested?.Invoke();
        _menu.Opened += (_, _) => _menu.Refresh(settings, GetAvailableUpdate?.Invoke());
        _menu.Refresh(settings, null);
        UpdateTooltip();
        _icon.ForceCreate();
    }

    private void UpdateTooltip() =>
        _icon.ToolTipText = _menu.GameMode.IsChecked ? "ScreenForge · Oyun modu açık" : "ScreenForge";

    public void SetSubtitleChecked(bool on) => _menu.Subtitle.IsChecked = on;

    private static System.Drawing.Icon LoadIconNative()
    {
        var uri = new Uri("pack://application:,,,/Resources/app.ico", UriKind.Absolute);
        var sri = Application.GetResourceStream(uri);
        return new System.Drawing.Icon(sri!.Stream, new System.Drawing.Size(256, 256));
    }

    /// <summary>Tepsi balonu / kısa bildirim.</summary>
    public void ShowMessage(string title, string message)
    {
        try
        {
            _icon.ShowNotification(title, message);
        }
        catch
        {
            // Bildirim başarısızsa yut.
        }
    }

    public void Dispose()
    {
        _icon.Dispose();
    }
}

/// <summary>Basit, bağımlılıksız ICommand — tray sol tık için.</summary>
internal sealed class RelayCommandLite : System.Windows.Input.ICommand
{
    private readonly Action _action;
    public RelayCommandLite(Action action) => _action = action;
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => _action();
}
