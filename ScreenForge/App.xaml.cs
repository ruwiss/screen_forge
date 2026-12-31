using System.IO;
using System.Threading;
using System.Windows;
using ScreenForge.Background;
using ScreenForge.Hotkeys;
using ScreenForge.Settings;
using ScreenForge.Tray;
using ScreenForge.Windows;
using Velopack;

namespace ScreenForge;

public partial class App : Application
{
    private const string MutexName = "ScreenForge_SingleInstance_Mutex_8e0f7a12";
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;
    private TrayIconService? _tray;
    private HotkeyService? _hotkeys;
    private Presenter.PresenterService? _presenter;
    private Subtitle.SubtitleService? _subtitle;

    public static AppSettings Settings { get; private set; } = new();

    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build()
            .SetArgs(args)
            .Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // ---- Tek örnek kontrolü ----
        var editPath = BackgroundFiles.ReadArgument(e.Args);
        _instanceMutex = new Mutex(true, MutexName, out _ownsInstanceMutex);
        if (!_ownsInstanceMutex)
        {
            if (editPath != null && BackgroundEditBridge.TrySend(editPath))
            {
                Shutdown();
                return;
            }

            MessageBox.Show("ScreenForge zaten çalışıyor. Sistem tepsisini kontrol edin.",
                "ScreenForge", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);
        LoadEnvFile();

        Settings = AppSettings.Load(out bool isFirstRun);
        Settings.Subtitle.Enabled = false;
        Settings.Save();
        ScreenForge.Settings.StartupManager.SetEnabled(Settings.LaunchAtStartup);

        // ---- Tepsi ikonu ----
        _tray = new TrayIconService(Settings);
        _tray.CaptureRegionRequested += OnCaptureRegion;
        _tray.CaptureFullScreenRequested += OnCaptureFullScreen;
        _tray.CollageRequested += OnCollage;
        _tray.ColorPickerRequested += OnColorPicker;
        _tray.TrayUploadRequested += OnTrayUpload;
        _tray.QuickTranslateRequested += OnQuickTranslate;
        _tray.BackgroundEditRequested += OnBackgroundEditPick;
        _tray.SettingsRequested += OnSettings;
        _tray.AboutRequested += OnAbout;
        _tray.ExitRequested += OnExit;
        _tray.GameModeChanged += OnGameModeChanged;
        _tray.PresenterEnabledChanged += OnPresenterEnabledChanged;
        _tray.SubtitleEnabledChanged += OnSubtitleEnabledChanged;
        _subtitle = new Subtitle.SubtitleService(() => Settings, on => _tray?.SetSubtitleChecked(on));

        // ---- Global kısayollar ----
        _presenter = new Presenter.PresenterService(() => Settings);
        _hotkeys = new HotkeyService();
        RegisterHotkeys();

        // İlk açılışta bölge yakalama kısayolunu bildir
        if (isFirstRun)
        {
            var regionKey = Settings.RegionHotkey.ToString();
            _tray.ShowMessage("ScreenForge'a Hoş Geldiniz",
                $"Bölge yakalamak için {regionKey} kısayolunu kullanabilirsiniz.");
        }

        _tray.GetAvailableUpdate = () => Updates.AutoUpdateService.AvailableVersion;
        _tray.UpdateRequested += () => _ = Updates.AutoUpdateService.ApplyAvailableAsync();
        Updates.AutoUpdateService.CheckOnStartup(() => Dispatcher.Invoke(Shutdown));

        ShellBackgroundMenu.Register();
        BackgroundEditBridge.StartServer(path => Dispatcher.BeginInvoke(() => OpenBackgroundEditor(path)));
        if (editPath != null)
            Dispatcher.BeginInvoke(() => OpenBackgroundEditor(editPath));
    }

    private void OnBackgroundEditPick()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Görüntüler|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.heic",
            Title = "Arka planını kaldır",
        };
        if (dialog.ShowDialog() == true)
            OpenBackgroundEditor(dialog.FileName);
    }

    private void OpenBackgroundEditor(string path)
    {
        if (!File.Exists(path))
        {
            _tray?.ShowMessage("ScreenForge", "Dosya bulunamadı.");
            return;
        }

        var window = new BackgroundEditWindow(path);
        window.Show();
        window.Activate();
    }

    /// <summary>Ayarlardaki tüm kısayolları (yeniden) kaydeder.</summary>
    public void RegisterHotkeys()
    {
        if (_hotkeys == null) return;
        _hotkeys.UnregisterAll();
        if (_settingsWindow != null) return;
        if (!Settings.GameModeEnabled)
        {
            _hotkeys.Register(Settings.RegionHotkey, OnRegionHotkey, "Bölge yakalama");
            _hotkeys.Register(Settings.FullScreenHotkey, OnCaptureFullScreen, "Tam ekran yakalama");
            _hotkeys.Register(Settings.FullScreenUploadHotkey, OnCaptureFullScreenUpload, "Tam ekran anında yükleme");
        }
        _hotkeys.Register(Settings.CollageHotkey, OnCollage, "Kolaj / yerleştirme");
        _hotkeys.Register(Settings.QuickTranslateHotkey, OnQuickTranslate, "Hızlı çeviri");
        RegisterPresenterHotkeys();

        if (_hotkeys.FailedRegistrations.Count > 0)
        {
            _tray?.ShowMessage("Kısayol uyarısı",
                "Bazı kısayollar kaydedilemedi (başka uygulamada kullanılıyor olabilir):\n" +
                string.Join("\n", _hotkeys.FailedRegistrations));
        }
    }

    private void OnGameModeChanged(bool enabled)
    {
        Settings.GameModeEnabled = enabled;
        Settings.Save();
        RegisterHotkeys();
        if (enabled)
            _tray?.ShowMessage("Oyun modu etkinleştirildi", "Ekran alıntısı kısayolları geçici olarak kapatıldı.");
        else if (_hotkeys?.FailedRegistrations.Count == 0)
            _tray?.ShowMessage("Oyun modu kapatıldı", _settingsWindow == null
                ? "Ekran alıntısı kısayolları yeniden etkinleştirildi."
                : "Kısayollar ayarlar penceresini kapattığınızda etkinleşecek.");
    }

    private void OnPresenterEnabledChanged(bool enabled)
    {
        Settings.Presenter.Enabled = enabled;
        Settings.Save();
        if (!enabled)
            _presenter?.Cancel();
        RegisterHotkeys();
    }

    private void OnSubtitleEnabledChanged(bool enabled)
    {
        if (enabled && _captureInProgress)
        {
            _tray?.SetSubtitleChecked(false);
            return;
        }
        _subtitle?.SetEnabled(enabled);
    }

    private void RegisterPresenterHotkeys()
    {
        if (_hotkeys == null || _presenter == null) return;
        var p = Settings.Presenter;
        if (!p.Enabled) return;
        var svc = _presenter;
        if (p.PenEnabled)
            _hotkeys.Register(p.PenHotkey, () => svc.ToggleTool(Presenter.PresenterTool.Pen), "Kalem");
        if (p.LaserEnabled)
            _hotkeys.Register(p.LaserHotkey, () => svc.ToggleTool(Presenter.PresenterTool.Laser), "Lazer");
        if (p.RectangleEnabled)
            _hotkeys.Register(p.RectangleHotkey, () => svc.ToggleTool(Presenter.PresenterTool.Rectangle), "Dikdörtgen");
        if (p.EllipseEnabled)
            _hotkeys.Register(p.EllipseHotkey, () => svc.ToggleTool(Presenter.PresenterTool.Ellipse), "Daire");
        if (p.ArrowEnabled)
            _hotkeys.Register(p.ArrowHotkey, () => svc.ToggleTool(Presenter.PresenterTool.Arrow), "Ok");
        if (p.LineEnabled)
            _hotkeys.Register(p.LineHotkey, () => svc.ToggleTool(Presenter.PresenterTool.Line), "Çizgi");
        if (p.SpotlightEnabled)
            _hotkeys.Register(p.SpotlightHotkey, svc.ToggleSpotlight, "Spotlight");
        if (p.CancelEnabled && !IsPresenterSessionEscape(p.CancelHotkey))
            _hotkeys.Register(p.CancelHotkey, svc.Cancel, "Sunum iptal");
        foreach (var bind in p.ColorBinds)
        {
            string hex = bind.Color;
            _hotkeys.Register(bind.Hotkey, () => svc.ApplyColor(hex), "Kalem rengi");
        }
    }

    private static bool IsPresenterSessionEscape(HotkeyConfig config) =>
        config.IsValid
        && config.Modifiers == ScreenForge.Settings.ModifierKeys.None
        && string.Equals(config.Key, "Escape", StringComparison.OrdinalIgnoreCase);

    private bool _captureInProgress;

    // Serbest mod sahnesi — oturum boyunca bellekte hatırlanır.
    private Editor.Scene? _freeScene;

    private void OnRegionHotkey()
    {
        // Alt+Shift bırakılmadan S tekrar basılırsa Windows yine WM_HOTKEY gönderir.
        if (_captureInProgress && Settings.RegionHotkey.Key.Equals("S", StringComparison.OrdinalIgnoreCase))
        {
            Windows.OfType<CaptureOverlayWindow>().FirstOrDefault(w => w.IsActive)?.TryEnterFreeMode();
            return;
        }
        OnCaptureRegion();
    }

    private void OnCaptureRegion() => OpenCaptureOverlay(ScreenForge.Windows.CaptureMode.Region);

    private void OnCaptureFullScreen() => OpenCaptureOverlay(ScreenForge.Windows.CaptureMode.FullScreen);

    private void OnCollage() => OpenCaptureOverlay(ScreenForge.Windows.CaptureMode.Free);

    private void OnColorPicker()
    {
        var picker = new Windows.ColorPickerOverlayWindow();
        picker.Show();
    }

    private void OnTrayUpload()
    {
        var uploader = new Windows.FileDropUploadWindow();
        uploader.Show();
    }

    /// <summary>
    /// Lightshot tarzı birleşik ekran-üstü yakalama katmanını açar. Mod seçim çubuğundan da
    /// değiştirilebilir. Ayrı editör penceresi açılmaz.
    /// </summary>
    private void OpenCaptureOverlay(ScreenForge.Windows.CaptureMode mode)
    {
        if (_captureInProgress) return;
        _captureInProgress = true;
        try
        {
            var bounds = Capture.ScreenCapture.VirtualScreenBounds;
            // Serbest mod doğrudan açıldığında tam masaüstü BitBlt + BitmapSource kopyasına gerek yok.
            var full = mode == ScreenForge.Windows.CaptureMode.Free
                ? null
                : Capture.ScreenCapture.CaptureVirtualScreen(bounds, Settings.ShowCursor);
            var overlay = new ScreenForge.Windows.CaptureOverlayWindow(full, bounds, Settings, mode);
            // Serbest sahne oturum boyunca bellekte kalır (Esc sonrası korunur).
            overlay.FreeSceneProvider = () => _freeScene;
            overlay.FreeSceneSink = s => _freeScene = s;
            overlay.Closed += (_, _) => _captureInProgress = false;
            overlay.Show();
            overlay.Activate();
        }
        catch (Exception ex)
        {
            _captureInProgress = false;
            _tray?.ShowMessage("Hata", "Yakalama başarısız: " + ex.Message);
        }
    }

    private async void OnCaptureFullScreenUpload()
    {
        if (_captureInProgress) return;
        _captureInProgress = true;
        Windows.UploadToastWindow? toast = null;
        try
        {
            byte[] bytes;
            string mime = "image/png";
            var bounds = Capture.ScreenCapture.VirtualScreenBounds;
            var full = Capture.ScreenCapture.CaptureVirtualScreen(bounds, Settings.ShowCursor);
            using (var sk = Capture.ScreenCapture.Crop(full, new Rectangle(0, 0, bounds.Width, bounds.Height)))
            {
                var upload = await Task.Run(() => Editor.ImageExporter.EncodeForUpload(sk)).ConfigureAwait(true);
                bytes = upload.Bytes;
                mime = upload.MimeType;
            }

            toast = new Windows.UploadToastWindow();
            toast.Show();

            Upload.IUploadProvider provider = new Upload.LitterboxUploadProvider();
            var result = await provider.UploadAsync(bytes, mime, toast.ReportProgress);

            toast.ShowResult(result.Url);
            if (Settings.AutoCopyLinkAfterUpload)
            {
                try { Clipboard.SetText(result.Url); toast.SetCopied(); }
                catch (Exception ex) { _tray?.ShowMessage("Pano uyarısı", "Bağlantı yüklendi ancak kopyalanamadı: " + ex.Message); }
            }
            if (Settings.AutoCloseUploadWindow) toast.AutoCloseSoon();
        }
        catch (Exception ex)
        {
            toast?.Close();
            _tray?.ShowMessage("Yükleme hatası", ex.Message);
        }
        finally
        {
            _captureInProgress = false;
        }
    }

    private Windows.SettingsWindow? _settingsWindow;
    private Windows.AboutWindow? _aboutWindow;
    private Windows.QuickTranslateWindow? _quickTranslate;
    private bool _quickTranslateInProgress;

    private async void OnQuickTranslate()
    {
        if (_quickTranslateInProgress) return;
        _quickTranslateInProgress = true;
        try
        {
            string? selected = null;
            try
            {
                selected = await Translate.ForegroundSelectionReader.TryCaptureAsync();
            }
            catch
            {
                selected = null;
            }

            ShowQuickTranslate(selected);
        }
        finally
        {
            _quickTranslateInProgress = false;
        }
    }

    /// <summary>Üst çubuktaki hızlı çeviriyi açar ve verilen metni kutuya yazar.</summary>
    internal void ShowQuickTranslate(string? text, Windows.QuickTranslatePrepared? prepared = null)
    {
        try
        {
            if (_quickTranslate != null)
            {
                if (prepared != null)
                    _quickTranslate.ShowIncomingTranslation(text, prepared.Value);
                else
                    _quickTranslate.UseIncomingText(text);
                return;
            }

            _quickTranslate = new Windows.QuickTranslateWindow(Settings, text, prepared);
            _quickTranslate.Closed += (_, _) => _quickTranslate = null;
            _quickTranslate.Show();
            _quickTranslate.Activate();
        }
        catch
        {
            _quickTranslate?.Close();
            _quickTranslate = null;
        }
    }

    private void OnSettings()
    {
        if (_settingsWindow != null) { _settingsWindow.Activate(); return; }
        _hotkeys?.UnregisterAll();
        _settingsWindow = new Windows.SettingsWindow(Settings, () => { }, () => _presenter?.Cancel());
        _settingsWindow.Closed += (_, _) => { _settingsWindow = null; RegisterHotkeys(); };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void OnAbout()
    {
        if (_aboutWindow != null) { _aboutWindow.Activate(); return; }
        _aboutWindow = new Windows.AboutWindow();
        _aboutWindow.Closed += (_, _) => _aboutWindow = null;
        _aboutWindow.Show();
        _aboutWindow.Activate();
    }

    private void OnExit()
    {
        Shutdown();
    }

    private static void LoadEnvFile()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            var envPath = Path.Combine(dir, ".env");
            if (File.Exists(envPath))
            {
                foreach (var line in File.ReadAllLines(envPath, System.Text.Encoding.UTF8))
                {
                    var trimmed = line.Trim();
                    if (trimmed.Length == 0 || trimmed[0] == '#') continue;
                    var eq = trimmed.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = trimmed[..eq].Trim();
                    var val = trimmed[(eq + 1)..].Trim();
                    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
                        Environment.SetEnvironmentVariable(key, val);
                }
                return;
            }
            dir = Path.GetDirectoryName(dir);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Translate.GoogleTranslateVisualClient.DisposeSharedOnExit();
        _subtitle?.Dispose();
        _presenter?.Dispose();
        _hotkeys?.Dispose();
        _tray?.Dispose();
        if (_ownsInstanceMutex)
            _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
