using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using SkiaSharp;
using ScreenForge.Capture;
using ScreenForge.Editor;
using ScreenForge.Settings;
using ScreenForge.Record;
using ScreenForge.Translate;
using ScreenForge.Search;
using ScreenForge.Upload;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace ScreenForge.Windows;

/// <summary>Yakalama modu (overlay açılışında seçilir; seçim öncesi değiştirilebilir).</summary>
public enum CaptureMode { Region, FullScreen, Free }

/// <summary>
/// Lightshot tarzı birleşik ekran-üstü yakalama + düzenleme katmanı. Tek pencere, üç mod
/// (Bölgesel / Tam ekran / Serbest), ayrı editör penceresi yok.
/// </summary>
public partial class CaptureOverlayWindow : Window
{
    [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

    // Pencere algılama (bölge seçimi öncesi hover)
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out WinRect lpRect);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
    // Başlık için WM_GETTEXT yok: hedef pencere kilitliyse SendMessage UI thread'i sonsuza dek bekletir.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int InternalGetWindowText(IntPtr hWnd, char[] lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    // DWM extended frame bounds — gölge hariç görünür çerçeve (Windows 10+)
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out WinRect pvAttribute, int cbAttribute);
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint GA_ROOT = 2;
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WinRect { public int Left, Top, Right, Bottom; }

    private enum Phase { Select, Edit }
    private enum PendingFreeExportAction { Copy, Save, Upload }

    private Bitmap? _screenshot;
    private bool _ownsScreenshot;
    private readonly Rectangle _virtualBounds;
    private Rectangle _windowBounds;
    private Rectangle[] _monitorBounds;
    private readonly AppSettings _settings;
    private WpfRect _cachedUiMonitorDip = WpfRect.Empty;
    private double _lastOptionBarX = double.NaN;
    private double _lastOptionBarY = double.NaN;

    private CaptureMode _mode;
    private Phase _phase = Phase.Select;
    private bool _dragging;
    private bool _pendingNewSelection;
    private bool _newSelectionArmed;
    private WpfPoint _start;

    private WpfRect _selDip;
    private Rectangle _pixelRegion;
    private Scene? _scene;
    private InteractiveCanvas? _canvas;
    private bool _textEditing;   // inline metin düzenleme açıkken araç kısayollarını engelle
    private PendingFreeExportAction? _pendingFreeExportAction;
    private bool _pendingFreeExportTransparent;
    private SKRect? _pendingExportCrop;
    /// <summary>Serbest modda Ctrl+C ile kopyalanan sahne öğeleri (çoklu seçim, z-sırası).</summary>
    private List<SceneItem>? _itemClipboard;
    private uint _itemClipboardSeq;
    private int _copyOpId;
    private bool _pasteBusy;
    /// <summary>Tuval üzerinde son bilinen fare noktası (alan dışı yapıştırmada kullanılır).</summary>
    private SKPoint? _lastScenePointer;
    private CancellationTokenSource? _toastCts;
    private Button? _recorderButton;
    private Button? _reverseSearchButton;
    private bool _exportBusy;
    private bool _exportCloseAllowed;
    private bool _searchBusy;
    private bool _ocrBusy;
    private CancellationTokenSource? _searchCts;
    private ReverseImageSearch? _reverseSearch;

    // Pencere algılama — sadece ilk Region+Select fazında aktif
    private bool _windowHoverActive = true;
    private List<(IntPtr hwnd, WpfRect dip)> _visibleWindows = new();
    private WpfRect _hoveredWindowDip = WpfRect.Empty;
    private readonly IntPtr _foregroundWindowAtOpen;
    // Pencere tıklandı ama henüz commit edilmedi (sürüklemeye başlarsa iptal)
    private bool _windowClickPending;
    private WpfRect _windowClickBounds;
    private bool _selResizing;
    private int _selResizeEdge = -1; // 0=top,1=right,2=bottom,3=left,4=TL,5=TR,6=BR,7=BL
    private bool _selMoving;
    private bool _selMovePending;
    private bool _selMoveCtrlClick;
    private WpfPoint _selMoveGrab;
    private FrameworkElement? _translateSplit;
    private VisualTranslatePickerPopup? _translateMenu;
    private FrameworkElement? _textSplit;
    private TextExtractPickerPopup? _textMenu;

    private readonly Dictionary<EditorTool, ToggleButton> _toolButtons = new();
    private bool _toolbarDragging;
    private WpfPoint _toolbarDragStart;
    private bool _toolbarMoved;        // kullanıcı araç çubuğunu sürükledi mi (tam ekran/serbest)
    private WpfPoint _toolbarPos;      // kullanıcının seçtiği konum
    private bool _translateViewOpen;
    private bool _translateBusy;
    private bool _panelsPosQueued;
    private int _lastSizeW = int.MinValue, _lastSizeH = int.MinValue;
    private double _pixelScaleX = 1, _pixelScaleY = 1;
    /// <summary>
    /// Çeviri kapatılırken (X/Esc/dim) aynı tıklamanın MouseUp'ı seçimi yeniden
    /// açmasın / araçları geri getirmesin diye kısa süreli giriş kilidi.
    /// </summary>
    private bool _suspendCaptureInput;
    private CancellationTokenSource? _translateCts;
    private GoogleLensClient? _lensClient;
    private double _translateBaseLeft;
    private double _translateBaseTop;
    private string? _lastTranslatedText;
    /// <summary>Son çevrilmiş PNG (Ctrl+C ile panoya kopyalamak için, tam kalite).</summary>
    private byte[]? _lastTranslatedPng;
    private CancellationTokenSource? _copyFeedbackCts;
    private int _translateZoomAnim;

    private static System.Windows.Input.Cursor RegionCursor => WhiteCrossCursor.Instance;

    public CaptureOverlayWindow(Bitmap? screenshot, Rectangle virtualBounds, AppSettings settings, CaptureMode mode = CaptureMode.Region)
    {
        InitializeComponent();
        // Dokunmatik basılı tutma, sürüklemeyi sağ tık sanıp seçimi yutabiliyor.
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        _screenshot = screenshot;
        _virtualBounds = virtualBounds;
        _monitorBounds = Screen.AllScreens.Select(s => s.Bounds).ToArray();
        _windowBounds = mode == CaptureMode.Free
            ? GetCursorMonitorPxBounds(virtualBounds, _monitorBounds)
            : virtualBounds;
        _settings = settings;
        _mode = mode;
        Cursor = RegionCursor;
        var foreground = GetForegroundWindow();
        _foregroundWindowAtOpen = foreground == IntPtr.Zero ? IntPtr.Zero : GetAncestor(foreground, GA_ROOT);
        if (screenshot != null && mode != CaptureMode.Free)
            ScreenImage.Source = ScreenCapture.ToBitmapSource(screenshot);

        Loaded += OnLoaded;
        SourceInitialized += OnSourceInitialized;
        Closed += (_, _) =>
        {
            _translateCts?.Cancel();
            _translateCts?.Dispose();
            _translateCts = null;
            _copyFeedbackCts?.Cancel();
            _copyFeedbackCts?.Dispose();
            _copyFeedbackCts = null;
            _searchCts?.Cancel();
            _searchCts?.Dispose();
            _searchCts = null;
            _reverseSearch?.Dispose();
            _reverseSearch = null;
            _lensClient?.Dispose();
            _lensClient = null;
            DetachSceneEvents(_scene);
            if (_mode != CaptureMode.Free)
                _scene?.DisposeBackground();
            if (_ownsScreenshot)
            {
                _screenshot?.Dispose();
                _screenshot = null;
                _ownsScreenshot = false;
            }
            _scene = null;
            _canvas = null;
        };
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        PreviewMouseDown += OnPreviewSelectionMoveDown;
        PreviewMouseUp += OnPreviewSelectionMoveUp;
        PreviewKeyDown += OnPreviewKeyDown;
        KeyDown += OnKeyDown;

        if (_mode == CaptureMode.Region)
            ToolbarGrip.Visibility = System.Windows.Visibility.Collapsed;
        ToolbarGrip.MouseLeftButtonDown += OnToolbarGripDown;
        ToolbarGrip.MouseMove += OnToolbarGripMove;
        ToolbarGrip.MouseLeftButtonUp += OnToolbarGripUp;
        CropApplyButton.Click += (_, _) => CommitSceneCropUi();
        CropCancelButton.Click += (_, _) => CancelSceneCropUi();
    }

    private void OnToolbarGripDown(object sender, MouseButtonEventArgs e)
    {
        _toolbarDragging = true;
        _toolbarDragStart = e.GetPosition(Root);
        ToolbarGrip.CaptureMouse();
        e.Handled = true;
    }

    private void OnToolbarGripMove(object sender, MouseEventArgs e)
    {
        if (!_toolbarDragging) return;
        var pos = e.GetPosition(Root);
        double dx = pos.X - _toolbarDragStart.X;
        double dy = pos.Y - _toolbarDragStart.Y;
        double nx = Canvas.GetLeft(Toolbar) + dx;
        double ny = Canvas.GetTop(Toolbar) + dy;
        Canvas.SetLeft(Toolbar, nx);
        Canvas.SetTop(Toolbar, ny);
        ApplyOverlayChromeScale();
        ClampToolbar(ref nx, ref ny);
        Canvas.SetLeft(Toolbar, nx);
        Canvas.SetTop(Toolbar, ny);
        _toolbarMoved = true;
        _toolbarPos = new WpfPoint(nx, ny);
        _toolbarDragStart = pos;
        if (CropActionBar.Visibility == Visibility.Visible)
            PositionCropActionBar();
        e.Handled = true;
    }

    private void OnToolbarGripUp(object sender, MouseButtonEventArgs e)
    {
        if (!_toolbarDragging) return;
        _toolbarDragging = false;
        ToolbarGrip.ReleaseMouseCapture();
        e.Handled = true;
    }

    /// <summary>
    /// Serbest kırpma + bekleyen Kopyala iken Ctrl+C = Onayla.
    /// Save/Upload kırpmasında Ctrl+C no-op kalır.
    /// </summary>
    internal static bool ShouldCommitSceneCropOnCopyHotkey(
        bool isSceneCropping,
        bool pendingCopy,
        Key key,
        ModifierKeys modifiers)
    {
        return isSceneCropping
            && pendingCopy
            && key == Key.C
            && (modifiers & ModifierKeys.Control) == ModifierKeys.Control;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Çeviri sonucu açıkken Esc her şeyden önce kapatır (odak kaybı olmasın)
        if (e.Key == Key.Escape && _translateViewOpen)
        {
            CloseTranslateView();
            e.Handled = true;
            return;
        }

        // Sahne kırpma klavye işleme
        if (_canvas != null && _canvas.IsSceneCropping)
        {
            if (e.Key == Key.Return || e.Key == Key.Enter)
            {
                CommitSceneCropUi();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                CancelSceneCropUi();
                e.Handled = true;
                return;
            }
            if (ShouldCommitSceneCropOnCopyHotkey(
                isSceneCropping: true,
                pendingCopy: _pendingFreeExportAction == PendingFreeExportAction.Copy,
                key: e.Key,
                modifiers: Keyboard.Modifiers))
            {
                CommitSceneCropUi();
                e.Handled = true;
                return;
            }
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape) return;
        if (_canvas != null && _canvas.IsCropping)
        {
            _canvas.CancelCrop();
            e.Handled = true;
        }
        else if (_textEditing)
        {
            _textBox?.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next));
            CommitTextEdit();
            e.Handled = true;
        }
        else if (_canvas != null && _canvas.Tool != EditorTool.Select)
        {
            // Sticky araç: 1. Esc soft-select temizler, 2. Esc Select'e döner.
            if (_canvas.Selection.Count > 0)
                _canvas.ClearSelection();
            else
                _canvas.Tool = EditorTool.Select;
            e.Handled = true;
        }
        else if (!_exportBusy)
        {
            Close();
            e.Handled = true;
        }
        else
        {
            e.Handled = true;
        }
    }

    // ===================== Pencere algılama =====================
    private void BuildWindowList()
    {
        if (_mode != CaptureMode.Region) return;
        var hwndSelf = new WindowInteropHelper(this).Handle;
        var hwndShell = GetShellWindow();
        var hwnd = _foregroundWindowAtOpen;
        var list = new List<(IntPtr, WpfRect)>();

        // EnumWindows içinden GetWindowText / DWM çağırmak, hedef (veya pencere
        // yöneticisi) meşgulken UI thread'i kilitliyordu: artı imleç kalıyor, seçim gelmiyordu.
        if (hwnd != IntPtr.Zero && hwnd != hwndSelf && hwnd != hwndShell
            && IsWindow(hwnd) && IsWindowVisible(hwnd) && !IsIconic(hwnd)
            && HasWindowTitle(hwnd) && TryGetWindowDipRect(hwnd, out var dip))
        {
            list.Add((hwnd, dip));
        }

        _visibleWindows = list;
    }

    /// <summary>Pencere başlığı var mı? Hedef thread'e mesaj atmaz, bu yüzden kilitli pencerede takılmaz.</summary>
    private static bool HasWindowTitle(IntPtr hwnd)
    {
        var buf = new char[8];
        return InternalGetWindowText(hwnd, buf, buf.Length) > 0;
    }

    private bool TryGetWindowDipRect(IntPtr hwnd, out WpfRect dip)
    {
        dip = WpfRect.Empty;
        if (!TryGetWindowBounds(hwnd, out var r))
            return false;

        int pw = r.Right - r.Left, ph = r.Bottom - r.Top;
        if (pw <= 0 || ph <= 0) return false;

        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX;
        double sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;
        dip = new WpfRect(
            (r.Left - _windowBounds.X) / sx,
            (r.Top - _windowBounds.Y) / sy,
            pw / sx,
            ph / sy);
        return true;
    }

    /// <summary>Gölgesiz çerçeve. Yanıt vermeyen pencerede DWM'e hiç girilmez.</summary>
    private static bool TryGetWindowBounds(IntPtr hwnd, out WinRect rect)
    {
        if (!IsHungAppWindow(hwnd)
            && DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<WinRect>()) == 0
            && rect.Right > rect.Left && rect.Bottom > rect.Top)
            return true;

        return GetWindowRect(hwnd, out rect);
    }

    private void UpdateWindowHover(WpfPoint pos)
    {
        if (_visibleWindows.Count == 0) return;
        WpfRect found = WpfRect.Empty;
        var overlayBounds = new WpfRect(0, 0, ActualWidth, ActualHeight);
        foreach (var (_, rect) in _visibleWindows)
        {
            if (rect.Contains(pos))
            {
                var clamped = WpfRect.Intersect(rect, overlayBounds);
                if (!clamped.IsEmpty && clamped.Width > 0 && clamped.Height > 0)
                { found = clamped; break; }
            }
        }

        if (found == _hoveredWindowDip) return;
        _hoveredWindowDip = found;

        if (found.IsEmpty || found.Width < 1 || found.Height < 1)
        {
            WinHoverBorder.Visibility = Visibility.Collapsed;
            return;
        }
        WinHoverBorder.Visibility = Visibility.Visible;
        WinHoverBorder.Width = found.Width;
        WinHoverBorder.Height = found.Height;
        Canvas.SetLeft(WinHoverBorder, found.X);
        Canvas.SetTop(WinHoverBorder, found.Y);
    }

    private void DisableWindowHover()
    {
        _windowHoverActive = false;
        _visibleWindows = null!;
        WinHoverBorder.Visibility = Visibility.Collapsed;
        _hoveredWindowDip = WpfRect.Empty;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(OverlayInputHook);
        MoveWindow(hwnd, _windowBounds.X, _windowBounds.Y, _windowBounds.Width, _windowBounds.Height, true);
    }

    private static Rectangle GetCursorMonitorPxBounds(Rectangle fallback, Rectangle[] monitors)
    {
        try
        {
            var pt = System.Windows.Forms.Cursor.Position;
            foreach (var b in monitors)
            {
                if (b.Contains(pt))
                    return b;
            }
            var screen = Screen.FromPoint(pt);
            if (screen.Bounds.Width > 0 && screen.Bounds.Height > 0)
                return screen.Bounds;
        }
        catch { /* fallback */ }
        return monitors.Length > 0 ? monitors[0] : fallback;
    }

    private void SetOverlayWindowBounds(Rectangle targetPx)
    {
        if (_windowBounds == targetPx)
            return;
        _windowBounds = targetPx;
        _cachedUiMonitorDip = WpfRect.Empty;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            MoveWindow(hwnd, _windowBounds.X, _windowBounds.Y, _windowBounds.Width, _windowBounds.Height, true);
            UpdateLayout();
        }
    }

    /// <summary>
    /// Tepsi / ertelenmiş kısayolda pencere öne gelmezse Windows tıklamayı yutup yalnızca
    /// odak ister. Artı imleç durur, sürükleme hiç başlamaz. MA_ACTIVATE mesajı yer.
    /// </summary>
    private IntPtr OverlayInputHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_ACTIVATE = 1;
        if (msg != WM_MOUSEACTIVATE) return IntPtr.Zero;
        handled = true;
        return new IntPtr(MA_ACTIVATE);
    }

    private void EnsureForeground()
    {
        WindowFocusHelper.TryBringToFront(this, keepTopmost: true);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _cachedUiMonitorDip = WpfRect.Empty;
        _monitorBounds = Screen.AllScreens.Select(s => s.Bounds).ToArray();
        _lastOptionBarX = double.NaN;
        _lastOptionBarY = double.NaN;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        ScreenImage.Width = ActualWidth;
        ScreenImage.Height = ActualHeight;
        CachePixelScale();
        UpdateDimRects(WpfRect.Empty);
        BuildModeBar();
        ApplyMode();
        EnsureForeground();
        BuildWindowList();
    }

    // ===================== Mod çubuğu =====================
    private void BuildModeBar()
    {
        ModeStack.Children.Clear();
        AddModeButton("IconRegion", "Bölgesel", CaptureMode.Region);
        AddModeButton("IconFullscreen", "Tam ekran", CaptureMode.FullScreen);
        AddModeButton("IconLayers", "Serbest", CaptureMode.Free);
    }

    private void AddModeButton(string icon, string label, CaptureMode mode)
    {
        var btn = new ToggleButton
        {
            IsChecked = _mode == mode, Cursor = Cursors.Hand, Height = 34,
            Padding = new Thickness(10, 0, 12, 0), Margin = new Thickness(1),
            Foreground = System.Windows.Media.Brushes.White, Background = System.Windows.Media.Brushes.Transparent,
            ToolTip = label,
            Style = TryFindResource("ModeChip") as Style,
        };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource(icon), Stroke = System.Windows.Media.Brushes.White, StrokeThickness = 1.8,
            Width = 17, Height = 17, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        });
        sp.Children.Add(new TextBlock { Text = label, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Foreground = System.Windows.Media.Brushes.White });
        btn.Content = sp;
        btn.Click += (_, _) => { _mode = mode; _toolbarMoved = false; ApplyMode(); };
        ModeStack.Children.Add(btn);
    }

    private void ApplyMode()
    {
        // Mod butonlarının seçili halini güncelle.
        int i = 0;
        foreach (ToggleButton b in ModeStack.Children.OfType<ToggleButton>())
            b.IsChecked = (CaptureMode)i++ == _mode;

        // Pencere algılama sadece Region modunda geçerli
        if (_mode != CaptureMode.Region && _windowHoverActive)
            DisableWindowHover();

        ResetSelection();
        // Sürükleme tutamağı sadece tam ekran/serbest modlarda.
        ToolbarGrip.Visibility = _mode == CaptureMode.Region
            ? System.Windows.Visibility.Collapsed
            : System.Windows.Visibility.Visible;
        if (_mode == CaptureMode.FullScreen)
        {
            EnsureScreenshotLoaded();
            ScreenImage.Visibility = Visibility.Visible;
            SetOverlayWindowBounds(_virtualBounds);
            HintText.Text = "Tam ekran — düzenlemeye başlayın";
            _selDip = new WpfRect(0, 0, ActualWidth, ActualHeight);
            _pixelRegion = new Rectangle(0, 0, _screenshot!.Width, _screenshot.Height);
            EnterEditPhase(useScreenshotBackground: true);
        }
        else if (_mode == CaptureMode.Free)
        {
            // Serbest mod yalnızca imlecin olduğu monitörde açılır:
            // Win+V bu monitörde açılır, simge ve yapıştırılan resimler iki monitör arasına düşmez,
            // ikinci monitör serbest kalır ve tuval boyutu tek monitörle sınırlanır.
            ScreenImage.Visibility = Visibility.Collapsed;
            SetOverlayWindowBounds(GetCursorMonitorPxBounds(_virtualBounds, _monitorBounds));
            HintText.Text = "Serbest — Ctrl+C öğe · Ctrl+V yapıştır · Ctrl+D çoğalt · toolbar = dışa aktar";
            _selDip = new WpfRect(0, 0, ActualWidth, ActualHeight);
            _pixelRegion = new Rectangle(0, 0, _windowBounds.Width, _windowBounds.Height);
            EnterEditPhase(useScreenshotBackground: false);
        }
        else
        {
            EnsureScreenshotLoaded();
            ScreenImage.Visibility = Visibility.Visible;
            SetOverlayWindowBounds(_virtualBounds);
            HintText.Text = "Alan seçmek için sürükleyin";
            Cursor = RegionCursor;
            ActionBar.Visibility = Visibility.Collapsed;
            ModeBar.Visibility = Visibility.Visible;
            HintBox.Visibility = Visibility.Visible;
            CropActionBar.Visibility = Visibility.Collapsed;
            // Ölçüm kesinleşsin diye yerleşimi bir sonraki layout turunda yap.
            Dispatcher.BeginInvoke(() => PositionTopBars(), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void PositionTopBars()
    {
        // Çoklu monitör: sanal masaüstü ortası değil, imlecin olduğu monitör.
        ApplyOverlayChromeScale();
        var mon = GetUiMonitorDip();
        ModeBar.UpdateLayout();
        PlaceTopCenterOnMonitor(ModeBar, mon, topInset: 18);

        HintBox.UpdateLayout();
        double hintTop = Canvas.GetTop(ModeBar) + ChromeScale.LayoutSize(ModeBar).Height + 10;
        PlaceTopCenterOnMonitor(HintBox, mon, topInset: hintTop - mon.Top);
    }

    // ===================== Faz 1: Seçim (sadece Bölgesel) =====================
    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Çeviri sonucu açıkken veya kapatma tıklaması sürerken seçim/resize yok
        if (_translateViewOpen || _suspendCaptureInput) { e.Handled = true; return; }
        if (_selMovePending || _selMoving) { e.Handled = true; return; }
        if (_mode != CaptureMode.Region) return;

        var pos = e.GetPosition(Root);

        // Pencere algılama: ilk tıklamada hover'ı kapat
        // Hover'da pencere varsa önce onu seç; ama kullanıcı sürüklemeye başlarsa
        // serbest seçime geç (OnMouseMove 4px eşiğinde _windowClickPending → false)
        if (_windowHoverActive && _phase == Phase.Select)
        {
            var hovered = _hoveredWindowDip;
            DisableWindowHover();
            if (!hovered.IsEmpty && hovered.Width >= 50 && hovered.Height >= 50)
            {
                // Hemen commit etme — fare bırakıldığında commit olacak
                _windowClickPending = true;
                _windowClickBounds = hovered;
                _dragging = true;
                _start = pos;
                CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        // Edit fazında: kenar resize veya yeni seçim
        if (_phase == Phase.Edit)
        {
            int edge = HitSelectionEdge(pos);
            if (edge >= 0)
            {
                if (_canvas != null)
                    _canvas.Tool = EditorTool.Select;
                _selResizing = true;
                _selResizeEdge = edge;
                _start = pos;
                EditHost.Visibility = Visibility.Collapsed;
                Toolbar.Visibility = Visibility.Collapsed;
                ActionBar.Visibility = Visibility.Collapsed;
                OptionBar.Visibility = Visibility.Collapsed;
                SelectionBorder.Opacity = 1.0;
                CaptureMouse();
                e.Handled = true;
                return;
            }
            // Dim bölgesine tıklama → yeni seçim HAZIRLIĞI. Mevcut bölgeyi henüz
            // bozma; sadece gerçek bir sürükleme başlarsa (OnMouseMove) yeni seçime geç.
            // Böylece bölge dışına tek tık mevcut seçimi yok etmez.
            if (!_selDip.Contains(pos))
            {
                _pendingNewSelection = true;
                _newSelectionArmed = false;
                _dragging = true;
                _start = pos;
                CaptureMouse();
                e.Handled = true;
                return;
            }
            return;
        }

        if (_phase != Phase.Select) return;
        _dragging = true;
        _start = pos;
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(Root);

        if (_translateViewOpen || _suspendCaptureInput)
        {
            if (_translateViewOpen) Cursor = Cursors.Arrow;
            return;
        }

        if (_selMovePending || _selMoving)
        {
            if (_selMovePending && (Math.Abs(pos.X - _start.X) >= 4 || Math.Abs(pos.Y - _start.Y) >= 4))
                BeginSelectionMove();
            if (_selMoving)
                MoveSelectionTo(pos);
            return;
        }

        if (_windowHoverActive && _mode == CaptureMode.Region && _phase == Phase.Select && !_dragging)
            UpdateWindowHover(pos);

        // MouseDown yutulduysa (odak çalma, dokunmatik) basılı sürükleme yine seçim başlatsın.
        if (!_dragging && _phase == Phase.Select && _mode == CaptureMode.Region
            && e.LeftButton == MouseButtonState.Pressed
            && !_translateViewOpen && !_suspendCaptureInput
            && !_selMovePending && !_selMoving
            && !IsOverlayChrome(e.OriginalSource as DependencyObject))
        {
            _dragging = true;
            _start = pos;
            try { if (!IsMouseCaptured) CaptureMouse(); } catch { /* ignore */ }
        }

        if (_selResizing)
        {
            ResizeSelection(pos);
            return;
        }

        // Edit fazında kenar cursor'ı güncelle
        if (_phase == Phase.Edit && !_dragging && _mode == CaptureMode.Region)
        {
            int edge = HitSelectionEdge(pos);
            if (edge >= 0)
            {
                Cursor = edge switch { 0 or 2 => Cursors.SizeNS, 1 or 3 => Cursors.SizeWE, 4 or 6 => Cursors.SizeNWSE, _ => Cursors.SizeNESW };
                return;
            }
            if (!_selDip.Contains(pos))
                Cursor = RegionCursor;
        }

        if (!_dragging) return;

        // Pencere click pending: sürükleme başladıysa serbest seçime geç
        if (_windowClickPending)
        {
            if (Math.Abs(pos.X - _start.X) < 4 && Math.Abs(pos.Y - _start.Y) < 4) return;
            _windowClickPending = false;
            _windowClickBounds = WpfRect.Empty;
        }

        // Yeni seçim hazırlığı: ancak gerçek bir sürükleme başlayınca mevcut bölgeyi bırak.
        if (_pendingNewSelection && !_newSelectionArmed)
        {
            if (Math.Abs(pos.X - _start.X) < 4 && Math.Abs(pos.Y - _start.Y) < 4) return;
            _newSelectionArmed = true;
            Toolbar.Visibility = Visibility.Collapsed;
            ActionBar.Visibility = Visibility.Collapsed;
            OptionBar.Visibility = Visibility.Collapsed;
            EditHost.Visibility = Visibility.Collapsed;
            SelectionBorder.Visibility = Visibility.Collapsed;
            UpdateDimRects(WpfRect.Empty);
        }

        if (_phase == Phase.Select || _pendingNewSelection)
        {
            HideSelectChrome();
            UpdateSelectionVisual(MakeRect(_start, pos));
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        // Çeviri kapatma tıklamasının MouseUp'ı seçim/edit'e sızmasın
        if (_suspendCaptureInput)
        {
            _suspendCaptureInput = false;
            _dragging = false;
            _pendingNewSelection = false;
            _newSelectionArmed = false;
            _windowClickPending = false;
            _selResizing = false;
            try { if (IsMouseCaptured) ReleaseMouseCapture(); } catch { /* ignore */ }
            e.Handled = true;
            return;
        }

        // Pencere tıklama — sürükleme olmadıysa window bounds'u seç
        if (_windowClickPending)
        {
            _windowClickPending = false;
            _dragging = false;
            ReleaseMouseCapture();
            var bounds = _windowClickBounds;
            _windowClickBounds = WpfRect.Empty;
            if (!bounds.IsEmpty)
            {
                _selDip = bounds;
                _pixelRegion = ToPixelRegion(bounds);
                EnterEditPhase(useScreenshotBackground: true);
            }
            return;
        }

        if (_pendingNewSelection)
        {
            _pendingNewSelection = false;
            _dragging = false;
            bool armed = _newSelectionArmed;
            _newSelectionArmed = false;
            ReleaseMouseCapture();
            var newRect = MakeRect(_start, e.GetPosition(Root));
            if (!armed || !IsUsableSelection(newRect))
            {
                SizeBadge.Visibility = Visibility.Collapsed;
                EditHost.Visibility = Visibility.Visible;
                SelectionBorder.Visibility = Visibility.Visible;
                UpdateDimRects(_selDip);
                Toolbar.Visibility = Visibility.Visible;
                ActionBar.Visibility = Visibility.Visible;
                // Seçim bölgesi dışına tek tık: seçili öğe + option paneli korunsun.
                BuildOptionBar();
                PositionPanels();
                return;
            }
            LeaveEditPhase();
            _selDip = newRect;
            _pixelRegion = ToPixelRegion(newRect);
            EnterEditPhase(useScreenshotBackground: true);
            return;
        }

        if (_selResizing)
        {
            _selResizing = false;
            _selResizeEdge = -1;
            ReleaseMouseCapture();
            if (!IsUsableSelection(_selDip)) { LeaveEditPhase(); ResetSelection(); return; }
            Cursor = Cursors.Arrow;
            _pixelRegion = ToPixelRegion(_selDip);
            RebuildEditForNewRegion();
            return;
        }

        if (_phase != Phase.Select || !_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();

        var rect = MakeRect(_start, e.GetPosition(Root));
        if (!IsUsableSelection(rect))
        {
            ResetSelection();
            ShowSelectChrome();
            return;
        }

        _selDip = rect;
        _pixelRegion = ToPixelRegion(rect);
        EnterEditPhase(useScreenshotBackground: true);
    }

    /// <summary>
    /// Bölge seçimi geçerli mi?
    /// Her iki kenar da küçükse (yanlış tıklama / nokta) reddet;
    /// genişlik veya yükseklikten en az biri yeterince uzunsa (ince şeritler dahil) kabul et.
    /// </summary>
    private static bool IsUsableSelection(WpfRect rect)
    {
        // Mutlak minimum: 0 veya 1 px'lik "seçim" anlamsız; crop bozulmasın.
        const double minDim = 2;
        // En az bir kenarın "gerçek seçim" sayılması için eşik (DIP).
        const double minExtent = 50;

        if (rect.Width < minDim || rect.Height < minDim)
            return false;

        // Eski mantık: width>=50 AND height>=50 → ince şeritleri (ör. 200×12) reddediyordu.
        // Yeni: en az bir kenar uzunsa kabul (status bar, dar panel, satır seçimi vb.).
        return rect.Width >= minExtent || rect.Height >= minExtent;
    }

    private int HitSelectionEdge(WpfPoint p)
    {
        if (_translateViewOpen) return -1;
        // Seçim çerçevesi gizliyken resize “aktif seçim” hissi verme
        if (SelectionBorder.Visibility != Visibility.Visible) return -1;
        if (_selDip.Width < 2 || _selDip.Height < 2) return -1;
        const double tol = 7;
        double l = _selDip.X, t = _selDip.Y, r = _selDip.X + _selDip.Width, b = _selDip.Y + _selDip.Height;
        bool nearL = Math.Abs(p.X - l) <= tol && p.Y >= t - tol && p.Y <= b + tol;
        bool nearR = Math.Abs(p.X - r) <= tol && p.Y >= t - tol && p.Y <= b + tol;
        bool nearT = Math.Abs(p.Y - t) <= tol && p.X >= l - tol && p.X <= r + tol;
        bool nearB = Math.Abs(p.Y - b) <= tol && p.X >= l - tol && p.X <= r + tol;
        if (nearT && nearL) return 4; // TL
        if (nearT && nearR) return 5; // TR
        if (nearB && nearR) return 6; // BR
        if (nearB && nearL) return 7; // BL
        if (nearT) return 0;
        if (nearR) return 1;
        if (nearB) return 2;
        if (nearL) return 3;
        return -1;
    }

    private void ResizeSelection(WpfPoint p)
    {
        double l = _selDip.X, t = _selDip.Y, r = _selDip.X + _selDip.Width, b = _selDip.Y + _selDip.Height;
        switch (_selResizeEdge)
        {
            case 0: t = p.Y; break; // top
            case 1: r = p.X; break; // right
            case 2: b = p.Y; break; // bottom
            case 3: l = p.X; break; // left
            case 4: t = p.Y; l = p.X; break; // TL
            case 5: t = p.Y; r = p.X; break; // TR
            case 6: b = p.Y; r = p.X; break; // BR
            case 7: b = p.Y; l = p.X; break; // BL
        }
        _selDip = new WpfRect(Math.Min(l, r), Math.Min(t, b), Math.Abs(r - l), Math.Abs(b - t));
        UpdateSelectionVisual(_selDip);
        QueuePositionPanels();
    }

    private void OnPreviewSelectionMoveDown(object sender, MouseButtonEventArgs e)
    {
        if (_translateViewOpen || _suspendCaptureInput || _textEditing) return;
        if (_mode != CaptureMode.Region || _phase != Phase.Edit) return;
        if (_selResizing || _dragging || _selMoving || _selMovePending) return;
        if (CropActionBar.Visibility == Visibility.Visible) return;

        bool middle = e.ChangedButton == MouseButton.Middle;
        bool ctrlLeft = e.ChangedButton == MouseButton.Left
            && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        if (!middle && !ctrlLeft) return;

        var pos = e.GetPosition(Root);
        if (IsOverlayChrome(e.OriginalSource as DependencyObject)) return;
        if (!_selDip.Contains(pos) && HitSelectionEdge(pos) < 0) return;
        if (ctrlLeft && HitSelectionEdge(pos) >= 0) return;

        _selMovePending = true;
        _selMoveCtrlClick = ctrlLeft;
        _selMoving = false;
        _start = pos;
        _selMoveGrab = new WpfPoint(pos.X - _selDip.X, pos.Y - _selDip.Y);
        Cursor = Cursors.SizeAll;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnPreviewSelectionMoveUp(object sender, MouseButtonEventArgs e)
    {
        if (!_selMovePending && !_selMoving) return;
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Middle)) return;
        FinishSelectionMove();
        e.Handled = true;
    }

    private void BeginSelectionMove()
    {
        _selMovePending = false;
        _selMoving = true;
        EditHost.Visibility = Visibility.Collapsed;
        Toolbar.Visibility = Visibility.Collapsed;
        ActionBar.Visibility = Visibility.Collapsed;
        OptionBar.Visibility = Visibility.Collapsed;
        SelectionBorder.Opacity = 1.0;
        Cursor = Cursors.SizeAll;
    }

    private void MoveSelectionTo(WpfPoint pos)
    {
        double nx = pos.X - _selMoveGrab.X;
        double ny = pos.Y - _selMoveGrab.Y;
        double maxX = Math.Max(0, ActualWidth - _selDip.Width);
        double maxY = Math.Max(0, ActualHeight - _selDip.Height);
        _selDip = new WpfRect(Math.Clamp(nx, 0, maxX), Math.Clamp(ny, 0, maxY), _selDip.Width, _selDip.Height);
        UpdateSelectionVisual(_selDip);
    }

    private void FinishSelectionMove()
    {
        bool pending = _selMovePending;
        bool moving = _selMoving;
        bool ctrlClick = _selMoveCtrlClick;
        var origin = _start;
        _selMovePending = false;
        _selMoving = false;
        _selMoveCtrlClick = false;
        try { if (IsMouseCaptured) ReleaseMouseCapture(); } catch { /* ignore */ }
        Cursor = Cursors.Arrow;
        if (!pending && !moving) return;
        if (pending)
        {
            if (ctrlClick)
                TryToggleSelectionAt(origin);
            return;
        }
        if (!IsUsableSelection(_selDip))
        {
            LeaveEditPhase();
            ResetSelection();
            return;
        }
        _pixelRegion = ToPixelRegion(_selDip);
        RebuildEditForNewRegion();
    }

    private void TryToggleSelectionAt(WpfPoint rootPos)
    {
        if (_canvas == null || _scene == null || !_canvas.IsVisible) return;
        try
        {
            var local = Root.TransformToVisual(_canvas).Transform(rootPos);
            var hit = _scene.HitTest(_canvas.PointToScene(local));
            if (hit != null)
                _canvas.ToggleSelection(hit);
        }
        catch { /* tuval hazır değil */ }
    }

    private bool IsOverlayChrome(DependencyObject? src)
    {
        while (src != null)
        {
            if (ReferenceEquals(src, Toolbar) || ReferenceEquals(src, ActionBar)
                || ReferenceEquals(src, ToolActionBox) || ReferenceEquals(src, ExportActionBox)
                || ReferenceEquals(src, OptionBar) || ReferenceEquals(src, ModeBar)
                || ReferenceEquals(src, CropActionBar) || ReferenceEquals(src, HintBox))
                return true;
            src = VisualTreeHelper.GetParent(src);
        }
        return false;
    }

    private void LeaveEditPhase()
    {
        DetachSceneEvents(_scene);
        if (_mode != CaptureMode.Free)
            _scene?.DisposeBackground();
        _phase = Phase.Select;
        Cursor = RegionCursor;
        EditHost.Child = null;
        EditHost.Visibility = Visibility.Collapsed;
        Toolbar.Visibility = Visibility.Collapsed;
        ActionBar.Visibility = Visibility.Collapsed;
        OptionBar.Visibility = Visibility.Collapsed;
        CropActionBar.Visibility = Visibility.Collapsed;
        SelectionBorder.Visibility = Visibility.Collapsed;
        SizeBadge.Visibility = Visibility.Collapsed;
        PlaceholderPanel.Visibility = Visibility.Collapsed;
        _canvas = null;
        _scene = null;
        ResetSelection();
    }

    private void RebuildEditForNewRegion()
    {
        DetachSceneEvents(_scene);
        if (_mode != CaptureMode.Free)
            _scene?.DisposeBackground();
        EnsureScreenshotLoaded();
        using var cropped = ScreenCapture.Crop(_screenshot!, _pixelRegion);
        var newScene = new Scene { Background = ToSkBitmap(cropped) };
        _scene = newScene;
        AttachSceneEvents(_scene, syncPlaceholder: false);
        _canvas = new InteractiveCanvas(_scene, _settings.ToolStyles) { Layout = LayoutMode.OneToOne };
        WireCanvasEvents(_canvas);
        EditHost.Child = _canvas;
        EditHost.Visibility = Visibility.Visible;
        Canvas.SetLeft(EditHost, _selDip.X);
        Canvas.SetTop(EditHost, _selDip.Y);
        EditHost.Width = _selDip.Width;
        EditHost.Height = _selDip.Height;
        SelectionBorder.Visibility = Visibility.Visible;
        SelectionBorder.Opacity = 0.35;
        SelectionBorder.Width = _selDip.Width;
        SelectionBorder.Height = _selDip.Height;
        Canvas.SetLeft(SelectionBorder, _selDip.X);
        Canvas.SetTop(SelectionBorder, _selDip.Y);
        BuildToolbar();
        BuildActionBar();
        BuildOptionBar();
        CropActionBar.Visibility = Visibility.Collapsed;
        UpdateDimRects(_selDip);
        PositionPanels();
        _canvas.Focus();
    }

    private static WpfRect MakeRect(WpfPoint a, WpfPoint b)
    {
        double x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        return new WpfRect(x, y, Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
    }

    private void UpdateDimRects(WpfRect hole)
    {
        double w = ActualWidth, h = ActualHeight;
        if (hole.IsEmpty || hole.Width <= 0 || hole.Height <= 0)
        {
            DimTop.Width = w; DimTop.Height = h;
            Canvas.SetLeft(DimTop, 0); Canvas.SetTop(DimTop, 0);
            DimBottom.Height = 0; DimLeft.Width = 0; DimRight.Width = 0;
            return;
        }
        // Top
        DimTop.Width = w; DimTop.Height = Math.Max(0, hole.Y);
        Canvas.SetLeft(DimTop, 0); Canvas.SetTop(DimTop, 0);
        // Bottom
        double botY = hole.Y + hole.Height;
        DimBottom.Width = w; DimBottom.Height = Math.Max(0, h - botY);
        Canvas.SetLeft(DimBottom, 0); Canvas.SetTop(DimBottom, botY);
        // Left
        DimLeft.Width = Math.Max(0, hole.X); DimLeft.Height = hole.Height;
        Canvas.SetLeft(DimLeft, 0); Canvas.SetTop(DimLeft, hole.Y);
        // Right
        double rightX = hole.X + hole.Width;
        DimRight.Width = Math.Max(0, w - rightX); DimRight.Height = hole.Height;
        Canvas.SetLeft(DimRight, rightX); Canvas.SetTop(DimRight, hole.Y);
    }

    private void HideSelectChrome()
    {
        if (ModeBar.Visibility == Visibility.Visible)
            ModeBar.Visibility = Visibility.Collapsed;
        if (HintBox.Visibility == Visibility.Visible)
            HintBox.Visibility = Visibility.Collapsed;
    }

    private void ShowSelectChrome()
    {
        if (_phase != Phase.Select || _mode != CaptureMode.Region) return;
        ModeBar.Visibility = Visibility.Visible;
        HintBox.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() => PositionTopBars(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void UpdateSelectionVisual(WpfRect rect)
    {
        UpdateDimRects(rect);
        SelectionBorder.Visibility = Visibility.Visible;
        SelectionBorder.Opacity = 1.0;
        SelectionBorder.Width = rect.Width;
        SelectionBorder.Height = rect.Height;
        Canvas.SetLeft(SelectionBorder, rect.X);
        Canvas.SetTop(SelectionBorder, rect.Y);

        var px = ToPixelRegion(rect);
        if (px.Width != _lastSizeW || px.Height != _lastSizeH)
        {
            _lastSizeW = px.Width;
            _lastSizeH = px.Height;
            SizeText.Text = $"{px.Width} × {px.Height}";
        }
        SizeBadge.Visibility = Visibility.Visible;
        double by = rect.Y - 26 < 0 ? rect.Y + 6 : rect.Y - 26;
        Canvas.SetLeft(SizeBadge, rect.X);
        Canvas.SetTop(SizeBadge, by);
    }

    private void ResetSelection()
    {
        UpdateDimRects(WpfRect.Empty);
        SelectionBorder.Visibility = Visibility.Collapsed;
        SizeBadge.Visibility = Visibility.Collapsed;
    }

    private void EnsureScreenshotLoaded()
    {
        if (_screenshot == null)
        {
            _screenshot = ScreenCapture.CaptureVirtualScreen(_settings.ShowCursor);
            _ownsScreenshot = true;
        }
        if (ScreenImage.Source == null)
            ScreenImage.Source = ScreenCapture.ToBitmapSource(_screenshot);
    }

    private void CachePixelScale()
    {
        if (ActualWidth > 0 && ActualHeight > 0 && _screenshot != null)
        {
            _pixelScaleX = _screenshot.Width / ActualWidth;
            _pixelScaleY = _screenshot.Height / ActualHeight;
        }
    }

    private Rectangle ToPixelRegion(WpfRect rect)
    {
        if (_screenshot == null)
            return new Rectangle(0, 0, Math.Max(1, _windowBounds.Width), Math.Max(1, _windowBounds.Height));
        double sx = _pixelScaleX, sy = _pixelScaleY;
        if (sx <= 0 || sy <= 0)
        {
            CachePixelScale();
            sx = _pixelScaleX;
            sy = _pixelScaleY;
        }
        var r = new Rectangle(
            (int)Math.Round(rect.X * sx), (int)Math.Round(rect.Y * sy),
            (int)Math.Round(rect.Width * sx), (int)Math.Round(rect.Height * sy));
        r.Intersect(new Rectangle(0, 0, _screenshot.Width, _screenshot.Height));
        return r;
    }

    // ===================== Faz 2: Düzenleme =====================
    private void EnterEditPhase(bool useScreenshotBackground)
    {
        _phase = Phase.Edit;
        Cursor = Cursors.Arrow;
        HintBox.Visibility = Visibility.Collapsed;
        ModeBar.Visibility = Visibility.Collapsed;   // mod çubuğu sadece seçim öncesi
        SizeBadge.Visibility = Visibility.Collapsed;

        bool free = _mode == CaptureMode.Free;
        if (free)
        {
            SelectionBorder.Visibility = Visibility.Collapsed;
            UpdateDimRects(WpfRect.Empty);
        }
        else
        {
            SelectionBorder.Visibility = Visibility.Visible;
            SelectionBorder.Opacity = 0.35;
                UpdateDimRects(_selDip);
            SelectionBorder.Width = _selDip.Width;
            SelectionBorder.Height = _selDip.Height;
            Canvas.SetLeft(SelectionBorder, _selDip.X);
            Canvas.SetTop(SelectionBorder, _selDip.Y);
        }

        // Sahne
        DetachSceneEvents(_scene);
        bool reusedFreeScene = false;
        if (free)
        {
            // Serbest sahne oturum boyunca App'te saklanır (Esc sonrası korunur).
            if (FreeSceneProvider?.Invoke() is { } existing)
            {
                _scene = existing;
                reusedFreeScene = true;
            }
            else
            {
                _scene = new Scene { CanvasSize = new SKSize((float)_selDip.Width, (float)_selDip.Height) };
                FreeSceneSink?.Invoke(_scene);
            }
            SyncFreeCanvasToOverlay();
            EnsureFreeBackgroundColor(_scene);
        }
        else
        {
            EnsureScreenshotLoaded();
            using var cropped = ScreenCapture.Crop(_screenshot!, _pixelRegion);
            _scene = new Scene { Background = ToSkBitmap(cropped) };
        }
        AttachSceneEvents(_scene, syncPlaceholder: free);

        _canvas = new InteractiveCanvas(_scene, _settings.ToolStyles) { Layout = LayoutMode.OneToOne };
        WireCanvasEvents(_canvas);

        EditHost.Child = _canvas;
        EditHost.Visibility = Visibility.Visible;
        Canvas.SetLeft(EditHost, _selDip.X);
        Canvas.SetTop(EditHost, _selDip.Y);
        EditHost.Width = _selDip.Width;
        EditHost.Height = _selDip.Height;

        bool fullLike = free || _mode == CaptureMode.FullScreen;
        ToolStack.Orientation = fullLike ? Orientation.Horizontal : Orientation.Vertical;

        BuildToolbar();
        BuildActionBar();
        BuildOptionBar();
        CropActionBar.Visibility = Visibility.Collapsed;
        PositionPanels();

        // Serbest mod placeholder
        if (free)
        {
            SyncPlaceholder();
        }

        // Serbest mod ilk açılışta panodaki resmi yerleştir (yeniden kullanılan sahnede değil).
        if (free && !reusedFreeScene) TryPasteImage(centerInActiveArea: true);

        _canvas.Focus();
    }

    /// <summary>App, serbest sahneyi sağlamak/saklamak için bunları bağlar (oturum belleği).</summary>
    public Func<Scene?>? FreeSceneProvider { get; set; }
    public Action<Scene>? FreeSceneSink { get; set; }

    private void AttachSceneEvents(Scene scene, bool syncPlaceholder)
    {
        scene.Changed += OnSceneChanged;
        if (syncPlaceholder)
            scene.Changed += SyncPlaceholder;
    }

    private void DetachSceneEvents(Scene? scene)
    {
        if (scene == null) return;
        scene.Changed -= OnSceneChanged;
        scene.Changed -= SyncPlaceholder;
    }

    private void OnSceneChanged()
    {
        if (OptionBar.Visibility == Visibility.Visible)
            PositionOptionBarFast();
    }

    private void WireCanvasEvents(InteractiveCanvas canvas)
    {
        canvas.TextEditRequested += OnTextEditRequested;
        canvas.CropRequested += img => canvas.BeginCrop(img);
        canvas.SelectionChanged += () => BuildOptionBar();
        canvas.ToolChanged += () => { SyncToolButtons(); BuildOptionBar(); };
        // ItemMoved zaten kare başına bir kez gelir; şerit aynı tick'te hızlı yoldan yerleşir.
        canvas.ItemMoved += () => PositionOptionBarFast();
        canvas.SceneCropCommitted += OnSceneCropCommitted;
        canvas.MouseMove += TrackCanvasPointer;
    }

    private void OnSceneCropCommitted(SKRect cropRect)
    {
        if (_mode != CaptureMode.Free || _scene == null) return;

        // Dışa aktarma kırpması sahneyi küçültmez — iptal edilince tuval tam kalır.
        if (_pendingFreeExportAction != null)
        {
            _pendingExportCrop = cropRect;
            FinishPendingFreeExport();
            return;
        }

        _selDip = new WpfRect(
            _selDip.X + cropRect.Left,
            _selDip.Y + cropRect.Top,
            cropRect.Width,
            cropRect.Height);

        Canvas.SetLeft(EditHost, _selDip.X);
        Canvas.SetTop(EditHost, _selDip.Y);
        EditHost.Width = _selDip.Width;
        EditHost.Height = _selDip.Height;

        SyncPlaceholder();
        BuildOptionBar();
        PositionPanels();
        _canvas?.Focus();
    }

    private SKColor CurrentFreeBackgroundColor()
    {
        if (_scene?.BackgroundColor is { Alpha: > 0 } sceneBg) return sceneBg;
        var saved = InteractiveCanvas.ColorFromHex(_settings.ToolStyles.FreeBackgroundColor);
        return saved.Alpha > 0 ? saved : new SKColor(0x1F, 0x24, 0x30);
    }

    private void EnsureFreeBackgroundColor(Scene scene)
    {
        if (scene.BackgroundColor.Alpha == 0)
            scene.BackgroundColor = CurrentFreeBackgroundColor();
    }

    /// <summary>Önceki kırpma veya farklı monitör oturumundan kalan tuvali aktif monitöre uyarlar.</summary>
    private void SyncFreeCanvasToOverlay()
    {
        if (_scene == null || _mode != CaptureMode.Free) return;
        var size = new SKSize((float)_selDip.Width, (float)_selDip.Height);
        bool changed = false;
        if (Math.Abs(_scene.CanvasSize.Width - size.Width) > 0.5f
            || Math.Abs(_scene.CanvasSize.Height - size.Height) > 0.5f)
        {
            _scene.CanvasSize = size;
            changed = true;
        }
        if (ClampOutOfBoundsItems(_scene, size))
            changed = true;
        if (changed)
            _scene.RaiseChanged();
    }

    /// <summary>Daha büyük bir monitörde yerleştirilmiş öğelerin küçük monitörde ekran dışında kaybolmasını önler.</summary>
    internal static bool ClampOutOfBoundsItems(Scene scene, SKSize canvasSize)
    {
        if (canvasSize.Width < 16f || canvasSize.Height < 16f || scene.Items.Count == 0)
            return false;
        bool moved = false;
        const float margin = 8f;
        foreach (var item in scene.Items)
        {
            var b = item.Bounds;
            if (b.Width <= 0 || b.Height <= 0) continue;
            float dx = 0f, dy = 0f;
            if (b.Left > canvasSize.Width - margin)
                dx = Math.Max(0f, canvasSize.Width - b.Width - margin) - b.Left;
            else if (b.Right < margin)
                dx = margin - b.Left;

            if (b.Top > canvasSize.Height - margin)
                dy = Math.Max(0f, canvasSize.Height - b.Height - margin) - b.Top;
            else if (b.Bottom < margin)
                dy = margin - b.Top;

            if (Math.Abs(dx) > 0.5f || Math.Abs(dy) > 0.5f)
            {
                item.Move(dx, dy);
                moved = true;
            }
        }
        return moved;
    }

    private void BeginSceneCropUi()
        => BeginSceneCropUi(null, transparent: false);

    private void BeginSceneCropUi(PendingFreeExportAction? pendingAction, bool transparent = false)
    {
        if (_canvas == null) return;
        _pendingFreeExportAction = pendingAction;
        _pendingFreeExportTransparent = transparent;
        _canvas.BeginSceneCrop();
        Toolbar.Visibility = Visibility.Collapsed;
        ActionBar.Visibility = Visibility.Collapsed;
        OptionBar.Visibility = Visibility.Collapsed;
        PlaceholderPanel.Visibility = Visibility.Collapsed;
        CropActionBar.Visibility = Visibility.Visible;
        PositionPanels();
        _canvas.Focus();
    }

    private void CommitSceneCropUi()
    {
        if (_canvas == null) return;
        CropActionBar.Visibility = Visibility.Collapsed;
        bool hadPendingAction = _pendingFreeExportAction != null;
        bool applied = _canvas.CommitSceneCrop(persist: !hadPendingAction);
        if (!applied)
        {
            _pendingFreeExportAction = null;
            _pendingFreeExportTransparent = false;
            _pendingExportCrop = null;
            RestoreAfterSceneCropUi();
            return;
        }

        if (!hadPendingAction)
        {
            RestoreAfterSceneCropUi();
            _canvas.Focus();
        }
    }

    private void CancelSceneCropUi()
    {
        if (_canvas == null) return;
        _canvas.CancelSceneCrop();
        CropActionBar.Visibility = Visibility.Collapsed;
        _pendingFreeExportAction = null;
        _pendingFreeExportTransparent = false;
        _pendingExportCrop = null;
        RestoreAfterSceneCropUi();
        _canvas.Focus();
    }

    private void ToggleSceneCropUi()
    {
        if (_canvas == null) return;
        if (_canvas.IsSceneCropping) CommitSceneCropUi();
        else BeginSceneCropUi();
    }

    private void RestoreAfterSceneCropUi()
    {
        if (_phase != Phase.Edit || _canvas == null) return;
        Toolbar.Visibility = Visibility.Visible;
        ActionBar.Visibility = Visibility.Visible;
        SyncPlaceholder();
        BuildOptionBar();
        PositionPanels();
    }

    private static SKBitmap ToSkBitmap(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
            System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var info = new SKImageInfo(bmp.Width, bmp.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var sk = new SKBitmap(info);
            unsafe { Buffer.MemoryCopy((void*)data.Scan0, (void*)sk.GetPixels(), sk.ByteCount, data.Stride * bmp.Height); }
            return sk;
        }
        finally { bmp.UnlockBits(data); }
    }

    // ---- Araç şeridi (dikey, sadece araçlar) ----
    private static readonly (EditorTool tool, string icon, string name, string key)[] Tools =
    {
        (EditorTool.Select,    "IconCursor",      "Seç / Taşı", "V"),
        (EditorTool.Rectangle, "IconSquare",      "Dikdörtgen", "R"),
        (EditorTool.Ellipse,   "IconCircle",      "Elips",      "O"),
        (EditorTool.Arrow,     "IconArrow",       "Ok",         "A"),
        (EditorTool.Line,      "IconLine",        "Çizgi",      "L"),
        (EditorTool.Pen,       "IconPen",         "Kalem",      "P"),
        (EditorTool.Highlight, "IconHighlighter", "Fosforlu",   "H"),
        (EditorTool.Text,      "IconText",        "Metin",      "T"),
        (EditorTool.Step,      "IconStep",        "Adım",       "S"),
        (EditorTool.Blur,      "IconBlur",        "Bulanıklaştır", "B"),
    };

    private void BuildToolbar()
    {
        ToolStack.Children.Clear();
        _toolButtons.Clear();
        foreach (var (tool, icon, name, key) in Tools)
        {
            var btn = new ToggleButton
            {
                Style = (Style)FindResource("IconToolButton"),
                Tag = FindResource(icon),
                IsChecked = tool == (_canvas?.Tool ?? EditorTool.Select),
            };
            btn.Click += (_, _) => { if (_canvas != null) _canvas.Tool = tool; };
            string stickyHint = tool == EditorTool.Select
                ? $"{name}  [{key}]"
                : $"{name}  [{key}]  · sticky · Esc: seçimi kaldır · V: seçim aracı";
            AttachHint(btn, stickyHint);
            _toolButtons[tool] = btn;
            ToolStack.Children.Add(btn);
        }
        // Serbest modda arkaplan rengi
        if (_mode == CaptureMode.Free)
        {
            ToolStack.Children.Add(MakeFreeBackgroundButton());
        }

        Toolbar.Visibility = Visibility.Visible;
    }

    private Button MakeFreeBackgroundButton()
    {
        var color = CurrentFreeBackgroundColor();
        var swatch = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(color.Alpha, color.Red, color.Green, color.Blue)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(210, 255, 255, 255)),
            BorderThickness = new Thickness(1),
        };

        var btn = new Button
        {
            Style = TryFindResource("ActionChip") as Style,
            Width = 36,
            Height = 36,
            Margin = new Thickness(2),
            Padding = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = swatch,
            Cursor = Cursors.Hand,
        };
        btn.Click += (_, _) => OpenFreeBackgroundPicker(btn, swatch);
        AttachHint(btn, "Arkaplan rengi");
        return btn;
    }

    private void SyncToolButtons()
    {
        foreach (var (tool, btn) in _toolButtons)
            btn.IsChecked = tool == _canvas?.Tool;
    }

    // ---- Seçenek şeridi (yatay, seçimin altında) ----
    private void BuildOptionBar()
    {
        if (_canvas == null) return;
        OptionStack.Children.Clear();
        var style = _settings.ToolStyles;
        var sel = _canvas.SelectedItem;
        var all = _canvas.Selection;
        var tool = _canvas.Tool;
        bool hasSelection = sel != null;

        if (!hasSelection && tool == EditorTool.Select && _mode != CaptureMode.Free)
        {
            OptionBar.Visibility = Visibility.Collapsed;
            return;
        }

        bool multi = all.Count > 1;
        bool allSameType = multi && all.All(s => s.GetType() == all[0].GetType());

        bool hasStrokeable = hasSelection
            ? all.Any(s => s is RectItem or EllipseItem or LineItem or FreehandItem)
            : tool is EditorTool.Rectangle or EditorTool.Ellipse or EditorTool.Line or EditorTool.Arrow or EditorTool.Pen or EditorTool.Highlight;
        bool hasFillable = hasSelection
            ? all.Any(s => s is RectItem or EllipseItem)
            : tool is EditorTool.Rectangle or EditorTool.Ellipse;
        bool allText = allSameType && sel is TextItem;
        bool allStep = allSameType && sel is StepItem;
        bool allArrow = allSameType && sel is ArrowItem;
        bool allBlur = allSameType && sel is BlurItem;
        bool anyColorable = hasSelection
            ? all.Any(s => s is not BlurItem and not ImageItem)
            : tool is EditorTool.Rectangle or EditorTool.Ellipse or EditorTool.Line or EditorTool.Arrow
                or EditorTool.Pen or EditorTool.Highlight or EditorTool.Text or EditorTool.Step;

        // Renk paleti
        bool showColor = !multi
            ? (hasSelection
                ? ((tool != EditorTool.Select && tool != EditorTool.Blur) || (sel is not BlurItem and not ImageItem))
                : anyColorable)
            : anyColorable;
        if (showColor)
        {
            AddColorRow(c =>
            {
                string hex = InteractiveCanvas.HexFromColor(c);
                if (!multi)
                {
                    if (tool == EditorTool.Step || sel is StepItem)
                    { if (sel is StepItem si) si.BadgeColor = c; style.StepColor = hex; }
                    else
                    {
                        if (sel != null) sel.StrokeColor = c;
                        if (tool == EditorTool.Text || sel is TextItem) style.TextColor = hex;
                        else style.StrokeColor = hex;
                    }
                }
                else
                {
                    foreach (var s in all)
                    {
                        if (s is StepItem si) si.BadgeColor = c;
                        else if (s is not BlurItem and not ImageItem) s.StrokeColor = c;
                    }
                    style.StrokeColor = hex;
                }
                _scene?.RaiseChanged();
            });
        }

        // Dolgu rengi — Rect ve Ellipse
        bool fillRelevant = !multi
            ? (tool is EditorTool.Rectangle or EditorTool.Ellipse || sel is RectItem or EllipseItem)
            : hasFillable;
        if (fillRelevant)
        {
            AddSep();
            var curFill = sel?.FillColor ?? SKColors.Transparent;
            var strokeForFill = sel?.StrokeColor ?? InteractiveCanvas.ColorFromHex(style.StrokeColor);
            AddFillSwatch(curFill, strokeForFill, c =>
            {
                foreach (var s in all)
                    if (s is RectItem or EllipseItem) s.FillColor = c;
                style.FillColor = InteractiveCanvas.HexFromColor(c);
                _scene?.RaiseChanged();
            });
        }

        // Kalınlık slider
        bool strokeRelevant = !multi
            ? (tool is EditorTool.Rectangle or EditorTool.Ellipse or EditorTool.Line
                or EditorTool.Arrow or EditorTool.Pen or EditorTool.Highlight
                || sel is RectItem or EllipseItem or LineItem or FreehandItem)
            : hasStrokeable;
        if (strokeRelevant)
        {
            AddSep();
            AddSlider(null, sel?.StrokeWidth ?? style.StrokeWidth, 1, 24, v =>
            {
                foreach (var s in all)
                    if (s is RectItem or EllipseItem or LineItem or FreehandItem) s.StrokeWidth = (float)v;
                style.StrokeWidth = v; _scene?.RaiseChanged();
            });
        }

        // Ok uç boyutu — tek veya hepsi ok
        if (!multi ? (tool == EditorTool.Arrow || sel is ArrowItem) : allArrow)
        {
            AddSep();
            AddSlider(null, (sel as ArrowItem)?.HeadScale ?? style.ArrowHeadScale, 0.5, 3, v =>
            {
                foreach (var s in all)
                    if (s is ArrowItem a) a.HeadScale = (float)v;
                style.ArrowHeadScale = v; _scene?.RaiseChanged();
            });
        }

        // Metin — tek veya hepsi metin
        if (!multi ? (tool == EditorTool.Text || sel is TextItem) : allText)
        {
            AddSep();
            AddChip("B", (sel as TextItem)?.Bold ?? style.FontBold, b =>
            {
                foreach (var s in all) if (s is TextItem ti) ti.Bold = b;
                style.FontBold = b; _scene?.RaiseChanged();
            }, bold: true);
            AddChip("I", (sel as TextItem)?.Italic ?? style.FontItalic, b =>
            {
                foreach (var s in all) if (s is TextItem ti) ti.Italic = b;
                style.FontItalic = b;
                _scene?.RaiseChanged();
            }, italic: true);
            AddSep();
            AddTextAlignmentControls(all, style, (sel as TextItem)?.TextAlignment ?? style.TextAlignment);
            AddSep();
            AddFontCombo();
            AddSep();
            AddEffectToggle(BuildShadowIcon(), "Gölge", (sel as TextItem)?.Shadow ?? style.TextShadow, b =>
            {
                foreach (var s in all) if (s is TextItem ti) ti.Shadow = b;
                style.TextShadow = b; _scene?.RaiseChanged();
            });
            AddEffectToggle(BuildStrokeIcon(), "Kontur", (sel as TextItem)?.StrokeText ?? style.TextStroke, b =>
            {
                foreach (var s in all) if (s is TextItem ti) ti.StrokeText = b;
                style.TextStroke = b; _scene?.RaiseChanged();
            });
            AddRibbonToggle(sel as TextItem, style);
        }

        // Step — tek veya hepsi step
        if (!multi ? (tool == EditorTool.Step || sel is StepItem) : allStep)
        {
            AddSep();
            var cur = (sel as StepItem)?.Shape ?? style.StepShape;
            var shapeButtons = new List<ToggleButton>();
            foreach (var (icon, tip, shape) in new[] {
                ("IconStepCircle", "Daire", StepShape.Circle),
                ("IconStepSquare", "Kare", StepShape.Square),
                ("IconStepBubble", "Balon", StepShape.Bubble) })
            {
                var s = shape;
                var btn = MakeIconChipButton(icon, tip, cur == s);
                btn.Click += (_, _) =>
                {
                    foreach (var it in all) if (it is StepItem si) si.Shape = s;
                    style.StepShape = s;
                    foreach (var ob in shapeButtons) ob.IsChecked = false;
                    btn.IsChecked = true; _scene?.RaiseChanged();
                };
                shapeButtons.Add(btn);
                OptionStack.Children.Add(btn);
            }
            AddSep();
            var resetBtn = MakeIconChipButton("", "Sıfırla", false);
            resetBtn.IsChecked = false;
            if (resetBtn.Content is Viewbox) resetBtn.Content = null;
            resetBtn.Content = new TextBlock
            {
                Text = "↺ Sıfırla", FontSize = 10.5,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9A, 0xA4, 0xB8)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 4, 0),
            };
            resetBtn.Width = double.NaN;
            resetBtn.Click += (_, _) =>
            {
                if (_scene == null) return;
                _scene.ResetStepCounter();
                resetBtn.IsChecked = false;
            };
            AttachHint(resetBtn, "Sayacı sıfırla (sonraki adım 1'den başlar)");
            OptionStack.Children.Add(resetBtn);
        }

        // Blur — tek veya hepsi blur
        if (!multi ? (tool == EditorTool.Blur || sel is BlurItem) : allBlur)
        {
            AddSep();
            AddSlider(null, (sel as BlurItem)?.Strength ?? style.BlurStrength, 2, 8, v =>
            {
                foreach (var s in all) if (s is BlurItem bi) bi.Strength = (float)v;
                style.BlurStrength = v; _scene?.RaiseChanged();
            });
            AddChip("Piksel", (sel as BlurItem)?.Pixelate ?? style.BlurPixelate, b =>
            {
                foreach (var s in all) if (s is BlurItem bi) bi.Pixelate = b;
                style.BlurPixelate = b; _scene?.RaiseChanged();
            });
        }

        // Opaklık — sadece seçili öğe(ler); kaydedilmez, yeni öğe her zaman %100.
        // Blur için gizle.
        bool blurOnly = (!multi && (tool == EditorTool.Blur || sel is BlurItem))
            || (multi && allBlur);
        if (!blurOnly && hasSelection)
        {
            AddSep();
            double curOpacityPct = sel!.Opacity * 100.0;
            AddOpacityNumber(curOpacityPct, pct =>
            {
                float op = (float)Math.Clamp(pct / 100.0, 0, 1);
                foreach (var s in all)
                    if (s is not BlurItem)
                        s.Opacity = op;
                // style.Opacity'ye yazma — kalıcı hafızada tutulmaz
                _scene?.RaiseChanged();
            });
        }

        // Baştaki separator(lar)ı kaldır
        while (OptionStack.Children.Count > 0 && OptionStack.Children[0] is Border sep && sep.Width == 1)
            OptionStack.Children.RemoveAt(0);
        while (OptionStack.Children.Count > 0 && OptionStack.Children[OptionStack.Children.Count - 1] is Border tailSep && tailSep.Width == 1)
            OptionStack.Children.RemoveAt(OptionStack.Children.Count - 1);

        OptionBar.Visibility = OptionStack.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.BeginInvoke(() => PositionPanels(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // ---- Üst aksiyon çubuğu (Kopyala/Kaydet/Yükle) ----
    private void BuildActionBar()
    {
        ToolActionStack.Children.Clear();
        ExportActionStack.Children.Clear();
        _recorderButton = null;
        _textSplit = null;
        _textMenu?.Close();
        if (_mode is CaptureMode.Region or CaptureMode.FullScreen
            && (_settings.Gif.Enabled || _settings.Video.Enabled))
        {
            bool gif = _settings.Gif.Enabled;
            bool video = _settings.Video.Enabled;
            string label = gif && video ? "Kaydedici" : gif ? "GIF Kaydet" : "Video Kaydet";
            string tip = gif && video ? "GIF veya ekran kaydı" : gif ? "GIF kaydı başlat" : "Video kaydı başlat";
            _recorderButton = MakeCmd("IconRecord", label, tip, OpenRecorderPicker);
            ToolActionStack.Children.Add(_recorderButton);
        }
        // Çevir: seçili bölgeyi Google Lens ile çevirip aynı yerde göster
        if (_mode is CaptureMode.Region or CaptureMode.FullScreen)
        {
            _translateSplit = MakeTranslateSplit(() => _ = DoTranslateAsync(null));
            ToolActionStack.Children.Add(_translateSplit);
            _textSplit = MakeTextSplit(() => _ = DoExtractTextAsync(TextExtractKind.Copy));
            ToolActionStack.Children.Add(_textSplit);
        }
        _reverseSearchButton = MakeCmd("IconSearch", "Tersten Ara",
            "Yandex Görseller veya Google Lens (varsayılan tarayıcı)",
            OpenReverseSearchPicker);
        ToolActionStack.Children.Add(_reverseSearchButton);
        if (_mode == CaptureMode.Free)
            ToolActionStack.Children.Add(MakeCmd("IconTrash", "Temizle", "Sahneyi temizle (iç pano kalır)", DoClearScene));
        ExportActionStack.Children.Add(MakeCmd("IconCopy", "Kopyala",
            _mode == CaptureMode.Free
                ? "Dışa aktar / panoya kopyala · seçili öğe için Ctrl+C"
                : "Kopyala (Ctrl+C)",
            DoCopy));
        ExportActionStack.Children.Add(MakeCmd("IconSave", "Kaydet", "Kaydet (Ctrl+S)", DoSave));
        ExportActionStack.Children.Add(MakeCmd("IconCloud", "Bulut", "Buluta Yükle", DoUpload, accent: true));
        ExportActionStack.Children.Add(MakeCmd("IconClose", "Kapat", "Kapat (Esc)", () => Close()));
        ActionBar.Visibility = Visibility.Visible;
    }

    private void OnTranslateCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CloseTranslateView();
    }

    private void OnTranslateDimClick(object sender, MouseButtonEventArgs e)
    {
        // Görselin dışına tıklanınca kapat (host tıklamasını yutmasın diye host üstte)
        if (e.OriginalSource == TranslateDim || ReferenceEquals(sender, TranslateDim))
        {
            CloseTranslateView();
            e.Handled = true;
        }
    }

    private void OnTranslateCopyClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastTranslatedText))
        {
            ShowToast("Kopyalanacak metin yok");
            return;
        }
        try
        {
            Clipboard.SetText(_lastTranslatedText);
            FlashCopyButtonFeedback();
        }
        catch (Exception ex)
        {
            ShowToast("Kopyalanamadı: " + ex.Message);
        }
    }

    private void OnTranslateCopyImageClick(object sender, RoutedEventArgs e)
    {
        if (!TryCopyTranslatedImage(out string? error))
        {
            ShowToast(error ?? "Kopyalanacak resim yok");
            return;
        }
        FlashActionLabel(TranslateCopyImageLabel, TranslateCopyImageButton, "Kopyalandı", "Resmi Kopyala",
            "Panoya kopyalandı", "Çevrilmiş resmi panoya kopyala");
    }

    private void OnTranslateSaveImageClick(object sender, RoutedEventArgs e)
    {
        if (_lastTranslatedPng is not { Length: > 32 })
        {
            ShowToast("Kaydedilecek resim yok");
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"ScreenForge_ceviri_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            Filter = "PNG|*.png",
            InitialDirectory = Directory.Exists(_settings.SaveDirectory) ? _settings.SaveDirectory : null,
        };

        bool? saved;
        bool wasTopmost = Topmost;
        try
        {
            Topmost = false;
            saved = dlg.ShowDialog(this);
        }
        finally
        {
            Topmost = wasTopmost;
        }

        if (saved != true)
            return;

        try
        {
            File.WriteAllBytes(dlg.FileName, _lastTranslatedPng);
            FlashActionLabel(TranslateSaveImageLabel, TranslateSaveImageButton, "Kaydedildi", "Resmi Kaydet",
                "Resim kaydedildi", "Çevrilmiş resmi kaydet");
        }
        catch (Exception ex)
        {
            ShowToast("Kaydedilemedi: " + ex.Message);
        }
    }

    /// <summary>Kopyala butonunda kısa süreli "Kopyalandı" geri bildirimi.</summary>
    private void FlashCopyButtonFeedback()
        => FlashActionLabel(TranslateCopyLabel, TranslateCopyButton, "Kopyalandı", "Metni kopyala",
            "Panoya kopyalandı", "Çevrilmiş metni panoya kopyala");

    private async void FlashActionLabel(
        TextBlock? label, Button button, string done, string idle, string doneTip, string idleTip)
    {
        ResetActionLabels();
        _copyFeedbackCts = new CancellationTokenSource();
        var ct = _copyFeedbackCts.Token;

        if (label != null)
            label.Text = done;
        button.ToolTip = doneTip;

        try
        {
            await Task.Delay(1600, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;
            if (label != null)
                label.Text = idle;
            button.ToolTip = idleTip;
        }
        catch (OperationCanceledException) { /* ignore */ }
    }

    private void ResetCopyButtonLabel() => ResetActionLabels();

    private void ResetActionLabels()
    {
        _copyFeedbackCts?.Cancel();
        if (TranslateCopyLabel != null)
            TranslateCopyLabel.Text = "Metni kopyala";
        TranslateCopyButton.ToolTip = "Çevrilmiş metni panoya kopyala";
        if (TranslateCopyImageLabel != null)
            TranslateCopyImageLabel.Text = "Resmi Kopyala";
        TranslateCopyImageButton.ToolTip = "Çevrilmiş resmi panoya kopyala";
        if (TranslateSaveImageLabel != null)
            TranslateSaveImageLabel.Text = "Resmi Kaydet";
        TranslateSaveImageButton.ToolTip = "Çevrilmiş resmi kaydet";
    }

    private void OnTranslateHostMouseEnter(object sender, MouseEventArgs e)
        => SetTranslateHostZoom(true);

    private void OnTranslateHostMouseLeave(object sender, MouseEventArgs e)
        => SetTranslateHostZoom(false);

    /// <summary>
    /// Hover zoom: ~1.35x, aktif monitör içinde kalır.
    /// </summary>
    private void SetTranslateHostZoom(bool zoomed, bool animate = true)
    {
        if (TranslateHostScale == null) return;

        double w = Math.Max(1, TranslateResultHost.Width);
        double h = Math.Max(1, TranslateResultHost.Height);
        var z = TranslateResultLayout.Zoom(GetUiMonitorDip(), w, h, zoomed);

        _translateBaseLeft = z.Left;
        _translateBaseTop = z.Top;

        System.Windows.Controls.Panel.SetZIndex(TranslateResultHost, zoomed && z.Scale > 1.01 ? 1000 : 50);
        System.Windows.Controls.Panel.SetZIndex(TranslateDim, 40);
        System.Windows.Controls.Panel.SetZIndex(TranslateCloseButton, 1100);
        System.Windows.Controls.Panel.SetZIndex(TranslateActionBar, 1100);

        if (!animate)
        {
            ClearTranslateZoomAnimation();
            TranslateHostScale.ScaleX = z.Scale;
            TranslateHostScale.ScaleY = z.Scale;
            Canvas.SetLeft(TranslateResultHost, z.Left);
            Canvas.SetTop(TranslateResultHost, z.Top);
            return;
        }

        int gen = ++_translateZoomAnim;
        AnimateTranslateProp(TranslateHostScale, ScaleTransform.ScaleXProperty, z.Scale, gen);
        AnimateTranslateProp(TranslateHostScale, ScaleTransform.ScaleYProperty, z.Scale, gen);
        AnimateTranslateProp(TranslateResultHost, Canvas.LeftProperty, z.Left, gen);
        AnimateTranslateProp(TranslateResultHost, Canvas.TopProperty, z.Top, gen);
    }

    private void ClearTranslateZoomAnimation()
    {
        _translateZoomAnim++;
        TranslateHostScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        TranslateHostScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        TranslateResultHost.BeginAnimation(Canvas.LeftProperty, null);
        TranslateResultHost.BeginAnimation(Canvas.TopProperty, null);
    }

    private void AnimateTranslateProp(IAnimatable target, DependencyProperty prop, double to, int gen)
    {
        var obj = (DependencyObject)target;
        double from = (double)obj.GetValue(prop);
        if (double.IsNaN(from) || Math.Abs(from - to) < 0.01)
        {
            target.BeginAnimation(prop, null);
            obj.SetValue(prop, to);
            return;
        }

        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd,
        };
        anim.Completed += (_, _) =>
        {
            if (gen != _translateZoomAnim) return;
            target.BeginAnimation(prop, null);
            obj.SetValue(prop, to);
        };
        target.BeginAnimation(prop, anim);
    }

    /// <summary>
    /// Seçim boyutuna yakın göster; aktif monitörde ortala, sanal masaüstünde değil.
    /// </summary>
    private void LayoutCenteredTranslateImage(BitmapSource image)
    {
        var mon = GetUiMonitorDip();
        var host = TranslateResultLayout.Host(
            mon, image.PixelWidth, image.PixelHeight, _selDip.Width, _selDip.Height);

        _translateBaseLeft = host.Left;
        _translateBaseTop = host.Top;
        TranslateResultHost.Width = host.Width;
        TranslateResultHost.Height = host.Height;
        TranslateResultImage.Clip = new RectangleGeometry(new Rect(0, 0, host.Width, host.Height), 13, 13);
        Canvas.SetLeft(TranslateResultHost, host.Left);
        Canvas.SetTop(TranslateResultHost, host.Top);

        PlaceTranslateChrome(mon);
    }

    private void PlaceTranslateChrome(WpfRect mon)
    {
        TranslateActionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double barW = TranslateActionBar.DesiredSize.Width > 1 ? TranslateActionBar.DesiredSize.Width : 480;
        double barH = TranslateActionBar.DesiredSize.Height > 1 ? TranslateActionBar.DesiredSize.Height : 40;
        var chrome = TranslateResultLayout.Chrome(mon, barW, barH);
        Canvas.SetLeft(TranslateCloseButton, chrome.CloseLeft);
        Canvas.SetTop(TranslateCloseButton, chrome.CloseTop);
        Canvas.SetLeft(TranslateActionBar, chrome.CopyLeft);
        Canvas.SetTop(TranslateActionBar, chrome.CopyTop);
    }

    private void SuppressRegionSelectionChrome()
    {
        _selResizing = false;
        _selResizeEdge = -1;
        _dragging = false;
        _pendingNewSelection = false;
        _newSelectionArmed = false;
        _windowClickPending = false;
        try { if (IsMouseCaptured) ReleaseMouseCapture(); } catch { /* ignore */ }

        SelectionBorder.Visibility = Visibility.Collapsed;
        SelectionBorder.Opacity = 0.35;
        SizeBadge.Visibility = Visibility.Collapsed;
        WinHoverBorder.Visibility = Visibility.Collapsed;
        Cursor = Cursors.Arrow;
    }

    private void CloseTranslateView()
    {
        // Çeviri sonucu kapatılınca yakalama oturumu da bitsin.
        // Bölgesel seçim ekranına (ModeBar + "Alan seçmek…") geri dönmek istemiyoruz —
        // kullanıcı X/Esc/dim ile işi bitirmiş oluyor.
        _translateCts?.Cancel();
        _translateViewOpen = false;
        _suspendCaptureInput = true;
        HideTranslateChrome();
        try { Close(); } catch { /* already closing */ }
    }

    private void HideTranslateChrome()
    {
        SetTranslateHostZoom(false, animate: false);
        TranslateDim.Visibility = Visibility.Collapsed;
        TranslateResultHost.Visibility = Visibility.Collapsed;
        TranslateCloseButton.Visibility = Visibility.Collapsed;
        TranslateActionBar.Visibility = Visibility.Collapsed;
        TranslateResultImage.Source = null;
        _lastTranslatedText = null;
        _lastTranslatedPng = null;
        ResetCopyButtonLabel();
    }

    /// <summary>Çeviri sonucu açıkken Ctrl+C → çevrilmiş görseli panoya koy, sonra overlay'i kapat.</summary>
    private void CopyTranslatedImageToClipboard()
    {
        if (!TryCopyTranslatedImage(out string? error))
        {
            ShowToast(error ?? "Kopyalanacak resim yok");
            return;
        }

        CloseTranslateView();
    }

    private bool TryCopyTranslatedImage(out string? error)
    {
        error = null;
        try
        {
            if (_lastTranslatedPng is { Length: > 32 })
            {
                using var sk = SKBitmap.Decode(_lastTranslatedPng)
                    ?? throw new InvalidOperationException("PNG çözülemedi.");
                ImageExporter.CopyToClipboard(sk);
                return true;
            }

            if (TranslateResultImage.Source is BitmapSource bmp)
            {
                Clipboard.SetImage(bmp);
                return true;
            }

            error = "Kopyalanacak resim yok";
            return false;
        }
        catch (Exception ex)
        {
            error = "Kopyalanamadı: " + ex.Message;
            return false;
        }
    }

    private void ShowTranslateResult(BitmapSource image, WpfRect regionDip)
    {
        _ = regionDip; // konum seçim kutusu değil; aktif monitör ortası
        _translateViewOpen = true;
        SuppressRegionSelectionChrome();

        UpdateDimRects(WpfRect.Empty);
        ModeBar.Visibility = Visibility.Collapsed;
        HintBox.Visibility = Visibility.Collapsed;
        Toolbar.Visibility = Visibility.Collapsed;
        ActionBar.Visibility = Visibility.Collapsed;
        OptionBar.Visibility = Visibility.Collapsed;
        EditHost.Visibility = Visibility.Collapsed;
        SelectionBorder.Visibility = Visibility.Collapsed;
        SizeBadge.Visibility = Visibility.Collapsed;

        // Tam ekran koyu
        TranslateDim.Width = ActualWidth;
        TranslateDim.Height = ActualHeight;
        Canvas.SetLeft(TranslateDim, 0);
        Canvas.SetTop(TranslateDim, 0);
        TranslateDim.Visibility = Visibility.Visible;
        TranslateDim.IsHitTestVisible = true;
        System.Windows.Controls.Panel.SetZIndex(TranslateDim, 40);

        TranslateResultImage.Source = image;
        TranslateResultImage.Stretch = System.Windows.Media.Stretch.Uniform;
        RenderOptions.SetBitmapScalingMode(TranslateResultImage, BitmapScalingMode.HighQuality);
        LayoutCenteredTranslateImage(image);
        TranslateResultHost.Visibility = Visibility.Visible;
        System.Windows.Controls.Panel.SetZIndex(TranslateResultHost, 50);
        SetTranslateHostZoom(false, animate: false);

        TranslateCloseButton.Visibility = Visibility.Visible;
        TranslateActionBar.Visibility = Visibility.Visible;
        bool hasImage = _lastTranslatedPng is { Length: > 32 } || TranslateResultImage.Source != null;
        TranslateCopyImageButton.IsEnabled = hasImage;
        TranslateSaveImageButton.IsEnabled = _lastTranslatedPng is { Length: > 32 };
        TranslateCopyButton.IsEnabled = !string.IsNullOrWhiteSpace(_lastTranslatedText);
        TranslateCopyButton.Opacity = TranslateCopyButton.IsEnabled ? 1.0 : 0.45;
        ResetCopyButtonLabel();
        System.Windows.Controls.Panel.SetZIndex(TranslateCloseButton, 1100);
        System.Windows.Controls.Panel.SetZIndex(TranslateActionBar, 1100);
        PlaceTranslateChrome(GetUiMonitorDip());

        Focusable = true;
        Activate();
        Focus();
        Keyboard.Focus(this);
    }

    /// <summary>
    /// Çeviriye giden piksel: ekran kırpımının ham pikselleri.
    /// Gerçek test (508×425 YouTube kartı): native → tarayıcıyla aynı punto/yerleşim;
    /// upscale (1.5–2×) Google çıktısını bozuyor veya boş dönüyordu. Sadece dev kırpımı küçült.
    /// </summary>
    private SKBitmap CaptureSelectionBitmapForTranslate()
    {
        var region = ToPixelRegion(_selDip);
        if (region.Width <= 0 || region.Height <= 0)
            throw new InvalidOperationException("Seçim bölgesi boş.");

        if (_screenshot == null)
            throw new InvalidOperationException("Ekran görüntüsü hazır değil.");
        if (_mode == CaptureMode.FullScreen)
            region = new Rectangle(0, 0, _screenshot.Width, _screenshot.Height);

        using var cropped = ScreenCapture.Crop(_screenshot, region);
        var sk = ToSkBitmap(cropped);

        // Aşırı büyük (multi-monitor tam ekran vb.): Google limitine yaklaştır
        int maxEdge = Math.Max(sk.Width, sk.Height);
        if (maxEdge <= 2000 || maxEdge <= 0)
            return sk;

        double factor = 2000.0 / maxEdge;
        int nw = Math.Max(1, (int)Math.Round(sk.Width * factor));
        int nh = Math.Max(1, (int)Math.Round(sk.Height * factor));
        var scaled = new SKBitmap(nw, nh, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(scaled))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(sk, SKRect.Create(nw, nh),
                new SKSamplingOptions(SKCubicResampler.Mitchell));
        }
        sk.Dispose();
        return scaled;
    }

    private async Task DoTranslateAsync(string? targetCode)
    {
        if (_translateBusy || _phase != Phase.Edit) return;
        if (_mode == CaptureMode.Free)
        {
            ShowToast("Çeviri serbest modda desteklenmiyor");
            return;
        }
        if (_selDip.Width < 2 || _selDip.Height < 2)
        {
            ShowToast("Önce bir alan seçin");
            return;
        }

        _translateBusy = true;
        _translateCts?.Cancel();
        _translateCts = new CancellationTokenSource();
        var ct = _translateCts.Token;

        try
        {
            string targetLang = string.IsNullOrWhiteSpace(targetCode)
                ? VisualTranslateRecents.ActiveCode(_settings)
                : targetCode.Trim();
            string? sourceLang = null;

            ShowBusyToast(FormatTranslatingMessage(targetLang));

            var visualClient = GoogleTranslateVisualClient.Shared;
            _lensClient ??= new GoogleLensClient();

            // Kırpma UI iş parçacığında bağımsız SKBitmap üretir; PNG kodlama arka planda (_screenshot yarış riski yok).
            int imgW, imgH;
            byte[] pngBytes;
            using (var cropBmp = CaptureSelectionBitmapForTranslate())
            {
                imgW = cropBmp.Width;
                imgH = cropBmp.Height;
                pngBytes = await Task.Run(() =>
                {
                    using var skImage = SKImage.FromBitmap(cropBmp);
                    using var pngData = skImage.Encode(SKEncodedImageFormat.Png, 100)
                        ?? throw new InvalidOperationException("PNG kodlanamadı.");
                    return pngData.ToArray();
                }, ct).ConfigureAwait(true);
            }

            // Paralel: görsel (Google web) + metin (Lens, kopyala için)
            var visualTask = visualClient.TranslatePngAsync(pngBytes, targetLang, sourceLang, ct);
            var lensTask = _lensClient.TranslateImageAsync(
                pngBytes, imgW, imgH, targetLang, sourceLang, ct);

            BitmapSource src;
            string tip;
            _lastTranslatedText = null;
            _lastTranslatedPng = null;

            try
            {
                byte[] translatedPng = await visualTask.ConfigureAwait(true);
                if (ct.IsCancellationRequested) return;
                _lastTranslatedPng = translatedPng;
                src = PngBytesToBitmapSource(translatedPng);
                tip = "Çeviri tamam · Ctrl+C resim";

                try
                {
                    var lensFinished = await Task.WhenAny(lensTask, Task.Delay(2000, ct)).ConfigureAwait(true);
                    if (lensFinished == lensTask && lensTask.IsCompletedSuccessfully)
                    {
                        var lr = await lensTask.ConfigureAwait(true);
                        _lastTranslatedText = lr.TranslatedText ?? lr.OcrText;
                    }
                }
                catch { /* metin opsiyonel */ }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                ShowBusyToast("Yedek motorla çevriliyor…");
                var result = await lensTask.ConfigureAwait(true);
                if (ct.IsCancellationRequested) return;
                _lastTranslatedText = result.TranslatedText ?? result.OcrText;
                using var regionBmp = SKBitmap.Decode(pngBytes)
                    ?? throw new InvalidOperationException("PNG çözülemedi.");
                using var translated = TranslateOverlayRenderer.Render(regionBmp, result);
                using var skImg = SKImage.FromBitmap(translated);
                using var enc = skImg.Encode(SKEncodedImageFormat.Png, 100)
                    ?? throw new InvalidOperationException("PNG kodlanamadı.");
                _lastTranslatedPng = enc.ToArray();
                src = PngBytesToBitmapSource(_lastTranslatedPng);
                tip = string.IsNullOrWhiteSpace(_lastTranslatedText)
                    ? "Çeviri tamam · Ctrl+C resim"
                    : (_lastTranslatedText.Length > 80 ? _lastTranslatedText[..80] + "…" : _lastTranslatedText);
            }

            if (string.IsNullOrWhiteSpace(_lastTranslatedText) && !lensTask.IsCompleted)
            {
                _ = lensTask.ContinueWith(t =>
                {
                    if (!t.IsCompletedSuccessfully) return;
                    _lastTranslatedText = t.Result.TranslatedText ?? t.Result.OcrText;
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (!_translateViewOpen) return;
                        TranslateCopyButton.IsEnabled = !string.IsNullOrWhiteSpace(_lastTranslatedText);
                        TranslateCopyButton.Opacity = TranslateCopyButton.IsEnabled ? 1.0 : 0.45;
                    });
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }

            ShowTranslateResult(src, _selDip);
            ShowToast(tip);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* kullanıcı iptali */ }
        catch (Exception ex)
        {
            // Hata veya ağ zaman aşımında spinner'ı kapatıp panelleri geri getir
            if (_translateViewOpen) CloseTranslateView();
            ShowToast("Çeviri başarısız: " + ex.Message);
        }
        finally
        {
            _translateBusy = false;
        }
    }

    private static BitmapSource SkiaToBitmapSource(SKBitmap bmp)
    {
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("Bitmap encode failed.");
        return PngBytesToBitmapSource(data.ToArray());
    }

    private static BitmapSource PngBytesToBitmapSource(byte[] png)
    {
        var ms = new System.IO.MemoryStream(png);
        var dec = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = dec.Frames[0];
        frame.Freeze();
        return frame;
    }

    private void OpenRecorderPicker()
    {
        if (_recorderButton == null) return;
        if (_settings.Gif.Enabled && !_settings.Video.Enabled)
        {
            StartRecording(RecordingKind.Gif);
            return;
        }
        if (_settings.Video.Enabled && !_settings.Gif.Enabled)
        {
            StartRecording(RecordingKind.Video);
            return;
        }
        new RecorderPickerPopup(
            _recorderButton,
            this,
            _settings,
            onGif: () => StartRecording(RecordingKind.Gif),
            onVideo: () => StartRecording(RecordingKind.Video)).Open();
    }

    private void OpenReverseSearchPicker()
    {
        if (_reverseSearchButton == null) return;
        new ReverseSearchPickerPopup(
            _reverseSearchButton,
            this,
            onYandex: () => _ = DoReverseSearchAsync(ReverseSearchEngine.Yandex),
            onGoogle: () => _ = DoReverseSearchAsync(ReverseSearchEngine.GoogleLens)).Open();
    }

    private async Task DoReverseSearchAsync(ReverseSearchEngine engine)
    {
        if (_searchBusy || _phase != Phase.Edit) return;
        if (_mode != CaptureMode.Free && (_selDip.Width < 2 || _selDip.Height < 2))
        {
            ShowToast("Önce bir alan seçin");
            return;
        }
        if (_scene == null) return;

        _searchBusy = true;
        try
        {
            // Sahne UI iş parçacığında bağımsız bitmap'e çizilir; PNG kodlama arka planda (_scene dispose yarışı yok).
            using var bmp = RenderWithBackground(transparent: false);
            byte[] png = await Task.Run(() =>
            {
                using var data = ImageExporter.Encode(bmp, ImageFormat.Png, 100);
                return data.ToArray();
            }).ConfigureAwait(true);
            if (_exportBusy || !IsLoaded)
            {
                _searchBusy = false;
                return;
            }
            var toast = new StatusToastWindow();
            toast.ShowBusy("Görsel aranıyor…");
            Hide();
            Close();
            toast.Activate();
            _ = FinishReverseSearchAsync(toast, png, engine);
        }
        catch (Exception ex)
        {
            _searchBusy = false;
            ShowToast("Ters arama başarısız: " + ex.Message);
        }
    }

    private static async Task FinishReverseSearchAsync(StatusToastWindow toast, byte[] png, ReverseSearchEngine engine)
    {
        try
        {
            using var search = new ReverseImageSearch();
            var url = await search.SearchAsync(png, engine, CancellationToken.None).ConfigureAwait(false);
            await RunOnToastAsync(toast, () =>
            {
                ReverseImageSearch.OpenInDefaultBrowser(url);
                toast.Close();
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnToastAsync(toast, () => toast.ShowResult("Ters arama başarısız: " + ex.Message))
                .ConfigureAwait(false);
        }
    }

    private enum TextExtractKind { Copy, Translate }

    private async Task DoExtractTextAsync(TextExtractKind kind)
    {
        _textMenu?.Close();
        if (_ocrBusy || _translateBusy || _phase != Phase.Edit) return;
        if (_mode == CaptureMode.Free)
        {
            ShowToast("Metin çıkarma serbest modda desteklenmiyor");
            return;
        }
        if (_selDip.Width < 2 || _selDip.Height < 2)
        {
            ShowToast("Önce bir alan seçin");
            return;
        }

        _ocrBusy = true;
        try
        {
            // Kırpma UI iş parçacığında bağımsız SKBitmap üretir; PNG kodlama arka planda (_screenshot yarış riski yok).
            using var regionBmp = CaptureSelectionBitmapForTranslate();
            int imgW = regionBmp.Width, imgH = regionBmp.Height;
            byte[] pngBytes = await Task.Run(() =>
            {
                using var skImage = SKImage.FromBitmap(regionBmp);
                using var pngData = skImage.Encode(SKEncodedImageFormat.Png, 100)
                    ?? throw new InvalidOperationException("PNG kodlanamadı.");
                return pngData.ToArray();
            }).ConfigureAwait(true);
            if (_exportBusy || !IsLoaded)
            {
                _ocrBusy = false;
                return;
            }

            var toast = new StatusToastWindow();
            toast.ShowBusy("Metin çıkarılıyor…");
            Hide();
            Close();
            toast.Activate();
            _ = FinishExtractTextAsync(toast, pngBytes, imgW, imgH, kind);
        }
        catch (Exception ex)
        {
            _ocrBusy = false;
            ShowToast("Metin çıkarılamadı: " + ex.Message);
        }
    }

    private static async Task FinishExtractTextAsync(
        StatusToastWindow toast, byte[] pngBytes, int imgW, int imgH, TextExtractKind kind)
    {
        try
        {
            using var lens = new GoogleLensClient();
            var result = await lens.ExtractTextAsync(pngBytes, imgW, imgH).ConfigureAwait(false);
            string text = (result.OcrText ?? "").Trim();
            if (string.IsNullOrEmpty(text))
            {
                await RunOnToastAsync(toast, () => toast.ShowResult("Bu alanda metin yok")).ConfigureAwait(false);
                return;
            }

            if (kind == TextExtractKind.Translate)
            {
                await RunOnToastAsync(toast, () => toast.ShowBusy("Çevriliyor…")).ConfigureAwait(false);
                QuickTranslatePrepared? prepared = null;
                try
                {
                    prepared = await QuickTranslateWindow.PrepareAsync(App.Settings, text).ConfigureAwait(false);
                }
                catch
                {
                    prepared = null;
                }

                await RunOnToastAsync(toast, () =>
                {
                    if (Application.Current is not App app)
                    {
                        toast.ShowResult("Çeviri açılamadı");
                        return;
                    }

                    toast.Close();
                    app.ShowQuickTranslate(text, prepared);
                }).ConfigureAwait(false);
                return;
            }

            await RunOnToastAsync(toast, () =>
            {
                Clipboard.SetText(text);
                toast.ShowResult("Metin kopyalandı");
            }).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("empty OCR", StringComparison.OrdinalIgnoreCase)
            || (ex.InnerException?.Message.Contains("empty OCR", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            await RunOnToastAsync(toast, () => toast.ShowResult("Bu alanda metin yok")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnToastAsync(toast, () => toast.ShowResult("Metin çıkarılamadı: " + ex.Message))
                .ConfigureAwait(false);
        }
    }

    private static Task RunOnToastAsync(StatusToastWindow toast, Action update)
    {
        var dispatcher = toast.Dispatcher ?? Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            update();
            return Task.CompletedTask;
        }
        return dispatcher.InvokeAsync(update).Task;
    }

    private void StartRecording(RecordingKind kind)
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var pixelRegion = new System.Drawing.Rectangle(
            (int)Math.Round(_selDip.X      * dpi.DpiScaleX) + _windowBounds.X,
            (int)Math.Round(_selDip.Y      * dpi.DpiScaleY) + _windowBounds.Y,
            (int)Math.Round(_selDip.Width  * dpi.DpiScaleX),
            (int)Math.Round(_selDip.Height * dpi.DpiScaleY));
        var dipRegion = _selDip;
        var settings = _settings;
        if (kind == RecordingKind.Gif && !settings.Gif.Enabled)
            return;
        if (kind == RecordingKind.Video && !settings.Video.Enabled)
            return;
        Close();

        if (pixelRegion.Width <= 0 || pixelRegion.Height <= 0)
            return;

        if (kind == RecordingKind.Gif)
            RecordingLauncher.StartGif(settings, pixelRegion, dipRegion);
        else
            RecordingLauncher.StartVideo(settings, pixelRegion, dipRegion);
    }

    // Temel 6 renk
    private static readonly string[] Palette =
    {
        "#FFE5484D", // kırmızı
        "#FFF2D600", // sarı
        "#FF2FBF71", // yeşil
        "#FF2F6FED", // mavi
        "#FF000000", // siyah
        "#FFFFFFFF", // beyaz
    };

    private void OpenFreeBackgroundPicker(UIElement placementTarget, Border swatch)
    {
        if (_scene == null) return;
        var color = CurrentFreeBackgroundColor();
        var init = System.Windows.Media.Color.FromRgb(color.Red, color.Green, color.Blue);
        var picker = new ColorPickerPopup(placementTarget, init, wc =>
        {
            var sk = new SKColor(wc.R, wc.G, wc.B, 255);
            _scene.BackgroundColor = sk;
            _settings.ToolStyles.FreeBackgroundColor = InteractiveCanvas.HexFromColor(sk);
            swatch.Background = new SolidColorBrush(wc);
            _scene.RaiseChanged();
        });
        picker.Open();
    }

    private void AddColorRow(Action<SKColor> onPick)
    {
        var target = OptionStack;
        foreach (var hex in Palette)
        {
            var c = InteractiveCanvas.ColorFromHex(hex);
            var sw = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Margin = new Thickness(1.5, 0, 1.5, 0),
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x5E, 0x70)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand, ToolTip = hex,
                VerticalAlignment = VerticalAlignment.Center,
            };
            sw.MouseLeftButtonDown += (_, _) => onPick(c);
            target.Children.Add(sw);
        }

        var plus = new Button
        {
            Width = 22, Height = 22, Margin = new Thickness(3, 0, 1, 0), Cursor = Cursors.Hand,
            ToolTip = "Özel renk", Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = BuildPaletteIcon(16),
        };
        plus.Click += (_, _) =>
        {
            var init = InteractiveCanvas.ColorFromHex(_settings.ToolStyles.StrokeColor);
            var wpfInit = System.Windows.Media.Color.FromRgb(init.Red, init.Green, init.Blue);
            var picker = new ColorPickerPopup(plus, wpfInit, wc => onPick(new SKColor(wc.R, wc.G, wc.B, 255)));
            picker.Open();
        };
        target.Children.Add(plus);
    }

    private void AddSlider(string? label, double value, double min, double max, Action<double> onChange)
    {
        if (label != null)
            OptionStack.Children.Add(new TextBlock { Text = label, Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9A, 0xA4, 0xB8)), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 4, 0) });
        var s = new Slider { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Width = 56, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 1, 0) };
        if (TryFindResource("ToolSlider") is Style sliderStyle) s.Style = sliderStyle;
        var valLabel = new TextBlock { Text = ((int)Math.Round(s.Value)).ToString(), Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9A, 0xA4, 0xB8)), FontSize = 10, VerticalAlignment = VerticalAlignment.Center, MinWidth = 14, Margin = new Thickness(0, 0, 1, 0) };
        s.ValueChanged += (_, e) => { onChange(e.NewValue); valLabel.Text = ((int)Math.Round(e.NewValue)).ToString(); };
        OptionStack.Children.Add(s);
        OptionStack.Children.Add(valLabel);
    }

    /// <summary>Opacity 0–100 sayı kutusu (slider yok).</summary>
    private void AddOpacityNumber(double percent, Action<double> onChange)
    {
        var muted = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9A, 0xA4, 0xB8));
        OptionStack.Children.Add(new TextBlock
        {
            Text = "Op",
            Foreground = muted,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 3, 0),
        });

        int display = (int)Math.Round(Math.Clamp(percent, 0, 100));
        var box = new TextBox
        {
            Text = display.ToString(),
            Width = 36,
            Height = 24,
            FontSize = 11,
            Padding = new Thickness(4, 2, 2, 2),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 1, 0),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1A, 0x1D, 0x26)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x42, 0x54)),
            BorderThickness = new Thickness(1),
            CaretBrush = System.Windows.Media.Brushes.White,
            MaxLength = 3,
        };

        void Apply()
        {
            string raw = box.Text.Trim().TrimEnd('%');
            if (!int.TryParse(raw, out int v))
            {
                box.Text = display.ToString();
                return;
            }
            v = Math.Clamp(v, 0, 100);
            display = v;
            box.Text = v.ToString();
            onChange(v);
        }

        box.PreviewTextInput += (_, e) =>
        {
            e.Handled = e.Text.Any(ch => !char.IsDigit(ch));
        };
        System.Windows.DataObject.AddPastingHandler(box, (_, e) =>
        {
            if (e.DataObject.GetDataPresent(System.Windows.DataFormats.Text))
            {
                string t = (e.DataObject.GetData(System.Windows.DataFormats.Text) as string ?? "").Trim();
                if (t.Length == 0 || t.Any(ch => !char.IsDigit(ch)))
                    e.CancelCommand();
            }
            else e.CancelCommand();
        });
        box.LostKeyboardFocus += (_, _) => Apply();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Apply();
                // Odak tuvalde kalsın — kısayollar bozulmasın
                _canvas?.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                box.Text = display.ToString();
                _canvas?.Focus();
                e.Handled = true;
            }
        };

        NumericDrag.Attach(box, 0, 100, v =>
        {
            display = (int)v;
            box.Text = display.ToString();
            onChange(display);
        }, pixelsPerUnit: 3.0, integer: true);

        OptionStack.Children.Add(box);
        OptionStack.Children.Add(new TextBlock
        {
            Text = "%",
            Foreground = muted,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0),
        });
        AttachHint(box, "Opaklık (0–100)");
    }

    private static readonly string[] Fonts = { "Segoe UI", "Arial", "Calibri", "Consolas", "Comic Sans MS", "Georgia", "Impact", "Verdana" };

    private void AddFontCombo()
    {
        var target = OptionStack;
        var combo = new ComboBox
        {
            Width = 108, Height = 24, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0),
            Style = TryFindResource("DarkComboBox") as Style,
        };
        foreach (var f in Fonts) combo.Items.Add(f);
        combo.SelectedItem = (_canvas?.SelectedItem as TextItem)?.FontFamily ?? _settings.ToolStyles.FontFamily;
        if (combo.SelectedItem == null) combo.SelectedIndex = 0;
        combo.SelectionChanged += (_, _) =>
        {
            string fam = combo.SelectedItem?.ToString() ?? "Segoe UI";
            if (_canvas?.SelectedItem is TextItem ti) ti.FontFamily = fam; else _settings.ToolStyles.FontFamily = fam;
            _scene?.RaiseChanged();
        };
        target.Children.Add(combo);
    }

    private void AddChip(string label, bool active, Action<bool> onToggle, bool bold = false, bool italic = false)
    {
        var target = OptionStack;
        var b = new ToggleButton
        {
            Content = label, IsChecked = active, Cursor = Cursors.Hand,
            MinWidth = 24, Height = 24, Margin = new Thickness(1, 0, 1, 0), Padding = new Thickness(5, 0, 5, 0),
            Foreground = System.Windows.Media.Brushes.White, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            Style = TryFindResource("ModeChip") as Style,
        };
        if (bold) b.FontWeight = FontWeights.Bold;
        if (italic) b.FontStyle = FontStyles.Italic;
        b.Click += (_, _) => onToggle(b.IsChecked == true);
        AttachHint(b, label);
        target.Children.Add(b);
    }

    private void AddTextAlignmentControls(IReadOnlyCollection<SceneItem> items, ToolStyleMemory style, TextAlignmentMode current)
    {
        foreach (var mode in new[] { TextAlignmentMode.Left, TextAlignmentMode.Center, TextAlignmentMode.Right })
        {
            var btn = new ToggleButton
            {
                Content = BuildTextAlignIcon(mode),
                IsChecked = current == mode,
                Cursor = Cursors.Hand,
                Width = 26,
                Height = 26,
                Margin = new Thickness(1, 0, 1, 0),
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Style = TryFindResource("ModeChip") as Style,
            };
            btn.Click += (_, _) =>
            {
                foreach (var s in items)
                    if (s is TextItem ti) ti.TextAlignment = mode;
                style.TextAlignment = mode;
                if (_editingItem != null)
                    _editingItem.TextAlignment = mode;
                if (_textBox != null)
                    _textBox.TextAlignment = ToWpfTextAlignment(mode);
                _scene?.RaiseChanged();
                BuildOptionBar();
            };
            AttachHint(btn, mode switch
            {
                TextAlignmentMode.Center => "Ortala",
                TextAlignmentMode.Right => "Sağa hizala",
                _ => "Sola hizala",
            });
            OptionStack.Children.Add(btn);
        }
    }

    private static UIElement BuildTextAlignIcon(TextAlignmentMode mode)
    {
        var canvas = new System.Windows.Controls.Canvas { Width = 16, Height = 16 };
        double[] widths = { 14, 10, 13 };
        double[] tops = { 3, 7, 11 };
        for (int i = 0; i < widths.Length; i++)
        {
            double left = mode switch
            {
                TextAlignmentMode.Center => (16 - widths[i]) / 2,
                TextAlignmentMode.Right => 16 - widths[i],
                _ => 0,
            };
            var line = new Border
            {
                Width = widths[i],
                Height = 1.8,
                CornerRadius = new CornerRadius(0.9),
                Background = System.Windows.Media.Brushes.White,
            };
            System.Windows.Controls.Canvas.SetLeft(line, left);
            System.Windows.Controls.Canvas.SetTop(line, tops[i]);
            canvas.Children.Add(line);
        }
        return canvas;
    }

    private void AddMiniColorSwatch(SKColor color, Action<SKColor> onPick)
    {
        var target = OptionStack;
        var sw = new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(4), Margin = new Thickness(2, 0, 2, 0),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(color.Alpha, color.Red, color.Green, color.Blue)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x5E, 0x70)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
        };
        sw.MouseLeftButtonDown += (_, _) =>
        {
            var wpfInit = System.Windows.Media.Color.FromArgb(color.Alpha, color.Red, color.Green, color.Blue);
            var picker = new ColorPickerPopup(sw, wpfInit, wc =>
            {
                var skc = new SKColor(wc.R, wc.G, wc.B, 255);
                sw.Background = new SolidColorBrush(wc);
                onPick(skc);
            });
            picker.Open();
        };
        target.Children.Add(sw);
    }

    private void AddLevelChips(int current, Action<int> onChange)
    {
        var target = OptionStack;
        var labels = new[] { "S", "M", "L" };
        var buttons = new List<ToggleButton>();
        for (int i = 0; i < 3; i++)
        {
            int lvl = i;
            var b = new ToggleButton
            {
                Content = labels[i], IsChecked = lvl == current, Cursor = Cursors.Hand,
                Width = 22, Height = 22, Margin = new Thickness(1, 0, 1, 0), Padding = new Thickness(0),
                Foreground = System.Windows.Media.Brushes.White, FontSize = 10, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Style = TryFindResource("ModeChip") as Style,
            };
            b.Click += (_, _) =>
            {
                foreach (var ob in buttons) ob.IsChecked = false;
                b.IsChecked = true;
                onChange(lvl);
            };
            buttons.Add(b);
            target.Children.Add(b);
        }
    }

    private ToggleButton MakeIconChipButton(string iconKey, string tooltip, bool active, bool filled = false)
    {
        var geo = TryFindResource(iconKey) as System.Windows.Media.Geometry;
        var path = new System.Windows.Shapes.Path
        {
            Data = geo, Stroke = System.Windows.Media.Brushes.White, StrokeThickness = filled ? 1.5 : 1.8,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Fill = filled ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Transparent,
            Width = 24, Height = 24, Stretch = Stretch.Uniform,
        };
        var tb = new ToggleButton
        {
            Content = new Viewbox { Width = 14, Height = 14, Child = path },
            IsChecked = active, Cursor = Cursors.Hand,
            Width = 26, Height = 26, Margin = new Thickness(1, 0, 1, 0), Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Style = TryFindResource("ModeChip") as Style,
        };
        AttachHint(tb, tooltip);
        return tb;
    }

    private void AddEffectToggle(UIElement icon, string tooltip, bool active, Action<bool> onToggle)
    {
        var btn = new ToggleButton
        {
            Content = icon, IsChecked = active, Cursor = Cursors.Hand,
            Width = 28, Height = 28, Margin = new Thickness(1, 0, 1, 0), Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Style = TryFindResource("ModeChip") as Style,
        };
        btn.Click += (_, _) => onToggle(btn.IsChecked == true);
        AttachHint(btn, tooltip);
        OptionStack.Children.Add(btn);
    }

    private void AddRibbonToggle(TextItem? sel, ToolStyleMemory style)
    {
        bool active = sel?.Ribbon ?? style.TextRibbon;
        var ribbonSk = sel?.RibbonColor ?? InteractiveCanvas.ColorFromHex(style.TextRibbonColor);

        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(BuildRibbonIcon());
        if (active)
        {
            var swatch = new Border
            {
                Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Margin = new Thickness(3, 0, 0, 0),
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(ribbonSk.Alpha, ribbonSk.Red, ribbonSk.Green, ribbonSk.Blue)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x5E, 0x70)), BorderThickness = new Thickness(0.5),
            };
            sp.Children.Add(swatch);
        }

        var btn = new ToggleButton
        {
            Content = sp, IsChecked = active, Cursor = Cursors.Hand,
            Height = 28, Margin = new Thickness(1, 0, 1, 0), Padding = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Style = TryFindResource("ModeChip") as Style,
        };
        btn.Click += (_, _) =>
        {
            bool nowOn = btn.IsChecked == true;
            if (sel != null) sel.Ribbon = nowOn;
            style.TextRibbon = nowOn;
            _scene?.RaiseChanged();
            if (nowOn)
            {
                var initWpf = System.Windows.Media.Color.FromArgb(ribbonSk.Alpha, ribbonSk.Red, ribbonSk.Green, ribbonSk.Blue);
                var picker = new ColorPickerPopup(btn, initWpf, wc =>
                {
                    var sk = new SKColor(wc.R, wc.G, wc.B, 200);
                    if (sel != null) sel.RibbonColor = sk;
                    style.TextRibbonColor = InteractiveCanvas.HexFromColor(sk);
                    _scene?.RaiseChanged();
                    BuildOptionBar();
                });
                picker.Open();
            }
            else BuildOptionBar();
        };
        AttachHint(btn, "Arkaplan  [Tıkla = aç/kapat + renk seç]");
        OptionStack.Children.Add(btn);
    }

    // Gölge ikonu: arka kare (koyu) + ön kare (açık), offset — referanstaki gibi
    private static UIElement BuildShadowIcon()
    {
        var canvas = new System.Windows.Controls.Canvas { Width = 16, Height = 16 };
        canvas.Children.Add(new Border
        {
            Width = 11, Height = 11, CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x55, 0x55)),
        });
        System.Windows.Controls.Canvas.SetLeft(canvas.Children[0], 4);
        System.Windows.Controls.Canvas.SetTop(canvas.Children[0], 4);
        canvas.Children.Add(new Border
        {
            Width = 11, Height = 11, CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD0, 0xD0, 0xD0)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x2A, 0x2A)),
            BorderThickness = new Thickness(1),
        });
        System.Windows.Controls.Canvas.SetLeft(canvas.Children[1], 1);
        System.Windows.Controls.Canvas.SetTop(canvas.Children[1], 1);
        return canvas;
    }

    // Kontur ikonu: iç içe iki kare çerçeve
    private static UIElement BuildStrokeIcon()
    {
        var grid = new Grid { Width = 16, Height = 16 };
        grid.Children.Add(new Border
        {
            Width = 15, Height = 15, CornerRadius = new CornerRadius(3),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD0, 0xD0, 0xD0)),
            BorderThickness = new Thickness(1.5), Background = System.Windows.Media.Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        });
        grid.Children.Add(new Border
        {
            Width = 9, Height = 9, CornerRadius = new CornerRadius(1.5),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD0, 0xD0, 0xD0)),
            BorderThickness = new Thickness(1), Background = System.Windows.Media.Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        });
        return grid;
    }

    // Arkaplan/Şerit ikonu: checkerboard pattern kare
    private static UIElement BuildRibbonIcon()
    {
        var grid = new Grid { Width = 16, Height = 16 };
        var canvas = new System.Windows.Controls.Canvas { Width = 14, Height = 14, ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var white = System.Windows.Media.Brushes.White;
        var gray = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88));
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
            {
                var rect = new System.Windows.Shapes.Rectangle { Width = 5, Height = 5, Fill = (r + c) % 2 == 0 ? white : gray };
                System.Windows.Controls.Canvas.SetLeft(rect, c * 5);
                System.Windows.Controls.Canvas.SetTop(rect, r * 5);
                canvas.Children.Add(rect);
            }
        var border = new Border
        {
            Width = 14, Height = 14, CornerRadius = new CornerRadius(3),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD0, 0xD0, 0xD0)),
            BorderThickness = new Thickness(0.8), Child = canvas,
            ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(border);
        return grid;
    }

    private void AddFillSwatch(SKColor current, SKColor strokeFallback, Action<SKColor> onPick)
    {
        bool isTransparent = current.Alpha < 10;
        UIElement inner;
        if (isTransparent)
        {
            var cv = new System.Windows.Controls.Canvas { Width = 16, Height = 16, ClipToBounds = true };
            var wb = System.Windows.Media.Brushes.White;
            var gb = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x99, 0x99, 0x99));
            for (int r = 0; r < 4; r++)
                for (int c2 = 0; c2 < 4; c2++)
                {
                    var sq = new System.Windows.Shapes.Rectangle { Width = 4, Height = 4, Fill = (r + c2) % 2 == 0 ? wb : gb };
                    System.Windows.Controls.Canvas.SetLeft(sq, c2 * 4);
                    System.Windows.Controls.Canvas.SetTop(sq, r * 4);
                    cv.Children.Add(sq);
                }
            inner = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(2), BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x5E, 0x70)), BorderThickness = new Thickness(1), Child = cv, ClipToBounds = true };
        }
        else
        {
            inner = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(current.Alpha, current.Red, current.Green, current.Blue)), BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x5E, 0x70)), BorderThickness = new Thickness(1) };
        }
        var btn = new Button
        {
            Width = 24, Height = 24, Padding = new Thickness(0), Margin = new Thickness(2, 0, 2, 0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Content = inner, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
            Template = new ControlTemplate(typeof(Button))
            {
                VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) { Name = "cp" },
            },
        };
        btn.Click += (_, _) =>
        {
            if (!isTransparent)
            {
                onPick(SKColors.Transparent);
                BuildOptionBar();
                return;
            }
            var curStroke = _canvas?.SelectedItem?.StrokeColor ?? InteractiveCanvas.ColorFromHex(_settings.ToolStyles.StrokeColor);
            var fillColor = new SKColor(curStroke.Red, curStroke.Green, curStroke.Blue, 255);
            onPick(fillColor);
            BuildOptionBar();
            var initColor = System.Windows.Media.Color.FromRgb(curStroke.Red, curStroke.Green, curStroke.Blue);
            var picker = new ColorPickerPopup(btn, initColor, wc =>
            {
                onPick(new SKColor(wc.R, wc.G, wc.B, 255));
                BuildOptionBar();
            });
            picker.Open();
        };
        AttachHint(btn, "Dolgu  [Tıkla = aç/kapat + renk seç]");
        OptionStack.Children.Add(btn);
    }

    // Renk tekerleği palette ikonu — SVG'deki 8 renk dilimi + ortadaki gri halka
    private static System.Windows.Controls.Image BuildPaletteIcon(double size)
    {
        // 512x512 viewBox → normalize 0..1, sonra size ile scale
        double s = size / 512.0;
        var dg = new DrawingGroup();
        void Slice(string pathData, byte r, byte g, byte b)
        {
            var geo = Geometry.Parse(pathData).Clone(); // frozen olabilir — klonla
            geo.Transform = new ScaleTransform(s, s);
            dg.Children.Add(new GeometryDrawing(new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b)), null, geo));
        }
        // Gri dış halka + iç boşluk
        Slice("M256,0C114.615,0,0,114.615,0,256s114.615,256,256,256s256-114.615,256-256S397.385,0,256,0z M256,336.842c-44.648,0-80.842-36.194-80.842-80.842s36.194-80.842,80.842-80.842s80.842,36.194,80.842,80.842S300.648,336.842,256,336.842z", 0xD8, 0xD8, 0xDA);
        // Mor dilim (sol üst)
        Slice("M282.947,188.632h220.076C485.09,122.726,441.507,67.394,383.64,34.044L229.053,188.632H282.947z", 0xD4, 0xB6, 0xE6);
        // Pembe dilim
        Slice("M229.053,188.632L383.639,34.044C346.068,12.39,302.482,0,256,0c-23.319,0-45.899,3.135-67.368,8.978v220.075L229.053,188.632z", 0xEB, 0xAF, 0xD1);
        // Kırmızı dilim
        Slice("M188.632,229.053V8.978C122.726,26.91,67.394,70.493,34.045,128.36l154.586,154.588V229.053z", 0xE0, 0x71, 0x88);
        // Açık mavi dilim
        Slice("M503.024,188.632H282.947v0.001h0.958l39.463,40.42L477.955,383.64C499.611,346.068,512,302.482,512,256C512,232.681,508.865,210.099,503.024,188.632z", 0xB4, 0xD8, 0xF1);
        // Turkuaz dilim
        Slice("M323.368,282.947v220.075c65.905-17.932,121.238-61.517,154.586-119.382L323.368,229.053V282.947z", 0xAC, 0xFF, 0xF4);
        // Yeşil dilim
        Slice("M282.947,323.368L128.361,477.956C165.932,499.61,209.518,512,256,512c23.319,0,45.899-3.135,67.368-8.977V282.947L282.947,323.368z", 0x95, 0xD5, 0xA7);
        // Sarı dilim
        Slice("M229.053,323.368H8.976C26.91,389.274,70.493,444.606,128.36,477.956l154.588-154.588H229.053z", 0xF8, 0xE9, 0x9B);
        // Turuncu dilim
        Slice("M188.632,282.947L34.045,128.36C12.389,165.932,0,209.518,0,256c0,23.319,3.135,45.901,8.976,67.368h220.076L188.632,282.947z", 0xEF, 0xC2, 0x7B);
        // Koyu mor üst dilim
        Slice("M503.024,188.632C485.09,122.726,441.507,67.394,383.64,34.044L256,161.684v26.947h26.947H503.024z", 0xB6, 0x81, 0xD5);
        // Açık pembe üst dilim
        Slice("M383.639,34.044C346.068,12.39,302.482,0,256,0v161.684L383.639,34.044z", 0xE5, 0x92, 0xBF);
        // Açık yeşil sağ alt
        Slice("M256,350.316V512c23.319,0,45.899-3.135,67.368-8.977V282.947l-40.421,40.421L256,350.316z", 0x80, 0xCB, 0x93);
        // Sarı küçük
        Slice("M282.947,323.368 L256,323.368 L256,350.316 Z", 0xF6, 0xE2, 0x7D);

        dg.ClipGeometry = new EllipseGeometry(new System.Windows.Point(size / 2, size / 2), size / 2 + 0.5, size / 2 + 0.5);
        var di = new DrawingImage(dg);
        di.Freeze();
        return new System.Windows.Controls.Image { Source = di, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
    }

    private void AddSep()
    {
        OptionStack.Children.Add(new Border
        {
            Width = 1, Height = 18, Margin = new Thickness(4, 0, 4, 0),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x42, 0x54)),
            VerticalAlignment = VerticalAlignment.Center,
        });
    }

    private string VisualTranslateTip()
    {
        string label = TranslateLanguageDefaults.Label(VisualTranslateRecents.ActiveCode(_settings));
        return $"Seçili alanı {label} diline çevir";
    }

    private FrameworkElement MakeTranslateSplit(Action onClick)
    {
        var main = MakeCmd("IconTranslate", "Görsel Çeviri", VisualTranslateTip(), onClick);
        main.MouseEnter += (_, _) => SetHoverHint(VisualTranslateTip());
        var chevron = new Button
        {
            Cursor = Cursors.Hand,
            Width = 22,
            Height = 34,
            Margin = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Style = TryFindResource("ActionChip") as Style,
            ToolTip = "Çevrilecek dil",
        };
        chevron.Content = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M4 7 L8 11 L12 7"),
            Stroke = System.Windows.Media.Brushes.White,
            StrokeThickness = 1.6,
            Width = 10,
            Height = 10,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        };
        chevron.Click += (_, _) => ToggleVisualTranslateMenu();
        var split = new StackPanel { Orientation = Orientation.Horizontal };
        split.Children.Add(main);
        split.Children.Add(chevron);
        return split;
    }

    private FrameworkElement MakeTextSplit(Action onClick)
    {
        var main = MakeCmd("IconOcr", "Metin", "Seçili alandaki yazıyı panoya kopyala", onClick);
        var chevron = new Button
        {
            Cursor = Cursors.Hand,
            Width = 22,
            Height = 34,
            Margin = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Style = TryFindResource("ActionChip") as Style,
            ToolTip = "Metni kopyala veya çevir",
        };
        chevron.Content = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M4 7 L8 11 L12 7"),
            Stroke = System.Windows.Media.Brushes.White,
            StrokeThickness = 1.6,
            Width = 10,
            Height = 10,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        };
        chevron.Click += (_, _) => ToggleTextExtractMenu();
        var split = new StackPanel { Orientation = Orientation.Horizontal };
        split.Children.Add(main);
        split.Children.Add(chevron);
        return split;
    }

    private void ToggleTextExtractMenu()
    {
        if (_textMenu?.IsOpen == true)
        {
            _textMenu.Close();
            return;
        }
        if (_textSplit == null || _ocrBusy || _translateBusy) return;
        _translateMenu?.Close();
        _textMenu = new TextExtractPickerPopup(
            _textSplit,
            this,
            onCopy: () => _ = DoExtractTextAsync(TextExtractKind.Copy),
            onTranslate: () => _ = DoExtractTextAsync(TextExtractKind.Translate));
        _textMenu.Open();
    }

    private void ToggleVisualTranslateMenu()
    {
        if (_translateMenu?.IsOpen == true)
        {
            _translateMenu.Close();
            return;
        }
        if (_translateSplit == null || _translateBusy) return;
        _textMenu?.Close();
        string active = VisualTranslateRecents.ActiveCode(_settings);
        _translateMenu = new VisualTranslatePickerPopup(
            _translateSplit,
            this,
            active,
            VisualTranslateRecents.Visible(_settings),
            code =>
            {
                VisualTranslateRecents.SetSession(_settings, code);
                if (!string.Equals(code, VisualTranslateRecents.NativeCode(_settings), StringComparison.OrdinalIgnoreCase))
                {
                    VisualTranslateRecents.Remember(_settings, code);
                    _settings.Save();
                }
                _ = DoTranslateAsync(code);
            });
        _translateMenu.Open();
    }

    private Button MakeCmd(string icon, string label, string tip, Action onClick, bool accent = false)
    {
        var b = new Button
        {
            Cursor = Cursors.Hand, Height = 34,
            Padding = new Thickness(10, 0, 12, 0), Margin = new Thickness(1),
            Foreground = System.Windows.Media.Brushes.White,
            Background = accent ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEA, 0x6F, 0x12)) : System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Style = TryFindResource("ActionChip") as Style,
        };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource(icon), Stroke = System.Windows.Media.Brushes.White, StrokeThickness = 1.8,
            Width = 17, Height = 17, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        });
        sp.Children.Add(new TextBlock { Text = label, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Foreground = System.Windows.Media.Brushes.White });
        b.Content = sp;
        b.Click += (_, _) => onClick();
        AttachHint(b, tip);
        return b;
    }

    // ---- Sahne (içerik piksel) → ekran (Canvas DIP) dönüşümü ----
    private double SceneScaleX => _scene == null || _scene.Width <= 0 ? 1 : _selDip.Width / _scene.Width;
    private double SceneScaleY => _scene == null || _scene.Height <= 0 ? 1 : _selDip.Height / _scene.Height;

    private WpfRect SceneRectToScreen(SKRect r)
    {
        // Tuvalin kendi (uniform) dönüşümü — bağımsız X/Y ölçeği opacity barını resmin altına kaçırıyordu.
        if (_canvas != null && _canvas.ActualWidth > 0 && _canvas.ActualHeight > 0)
        {
            var local = _canvas.SceneRectToWpf(r);
            return new WpfRect(_selDip.X + local.X, _selDip.Y + local.Y, local.Width, local.Height);
        }

        double sx = SceneScaleX, sy = SceneScaleY;
        return new WpfRect(
            _selDip.X + r.Left * sx, _selDip.Y + r.Top * sy,
            r.Width * sx, r.Height * sy);
    }

    private (double sx, double sy) SceneViewScale()
    {
        if (_canvas != null && _canvas.ActualWidth > 0 && _scene is { Width: > 0, Height: > 0 })
        {
            var local = _canvas.SceneRectToWpf(new SKRect(0, 0, _scene.Width, _scene.Height));
            return (local.Width / _scene.Width, local.Height / _scene.Height);
        }
        return (SceneScaleX, SceneScaleY);
    }

    private void QueuePositionPanels()
    {
        if (_panelsPosQueued) return;
        _panelsPosQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _panelsPosQueued = false;
            if (IsVisible) PositionPanels();
        }, System.Windows.Threading.DispatcherPriority.Render);
    }

    // ---- Panel konumlandırma ----
    // ===================== Hover etiket =====================
    private void SetHoverHint(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            HoverLabel.Visibility = Visibility.Collapsed;
        }
        else
        {
            HoverText.Text = text;
            HoverLabel.Visibility = Visibility.Visible;
            HoverLabel.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            double labelWidth = HoverLabel.DesiredSize.Width > 0 ? HoverLabel.DesiredSize.Width : HoverLabel.ActualWidth;
            var mon = GetUiMonitorDip();
            Canvas.SetLeft(HoverLabel, mon.Right - labelWidth - 12);
            Canvas.SetTop(HoverLabel, mon.Top + 12);
        }
    }

    /// <summary>Bir WPF kontrolüne hover etiket bağlar.</summary>
    private void AttachHint(FrameworkElement el, string hint)
    {
        el.MouseEnter += (_, _) => SetHoverHint(hint);
        el.MouseLeave += (_, _) => SetHoverHint(null);
        el.ToolTip = null; // system tooltip'i kapat
    }

    private void SyncPlaceholder()
    {
        bool show = _mode == CaptureMode.Free && _scene != null && _scene.Items.Count == 0;
        PlaceholderPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            PlaceholderPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double pw = PlaceholderPanel.DesiredSize.Width;
            double ph = PlaceholderPanel.DesiredSize.Height;
            var mon = GetUiMonitorDip();
            Canvas.SetLeft(PlaceholderPanel, Math.Round(mon.Left + (mon.Width - pw) / 2));
            Canvas.SetTop(PlaceholderPanel, Math.Round(mon.Top + (mon.Height - ph) / 2));
        }
    }

    // Araç çubuğunu (tercihen hedef monitörde) görünür alan içinde tutar.
    private void ClampToolbar(ref double x, ref double y, WpfRect? clampTo = null)
    {
        const double gap = 6;
        var tb = ChromeScale.LayoutSize(Toolbar);
        double w = tb.Width, h = tb.Height;
        var area = clampTo ?? new WpfRect(0, 0, ActualWidth, ActualHeight);
        double minX = area.Left + gap;
        double minY = area.Top + gap;
        double maxX = Math.Max(minX, area.Right - w - gap);
        double maxY = Math.Max(minY, area.Bottom - h - gap);
        x = Math.Clamp(x, minX, maxX);
        y = Math.Clamp(y, minY, maxY);
    }

    /// <summary>
    /// UI panelleri için hedef monitör (overlay DIP uzayı).
    /// Bölgesel seçim varsa en çok örtüşen monitör; aksi halde imlecin monitörü.
    /// </summary>
    private WpfRect GetUiMonitorDip()
    {
        // Serbest mod penceresi zaten tek aktif monitöre hizalıdır.
        if (_mode == CaptureMode.Free && ActualWidth > 0 && ActualHeight > 0)
            return new WpfRect(0, 0, ActualWidth, ActualHeight);

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        double sx = Math.Max(0.01, dpi.DpiScaleX);
        double sy = Math.Max(0.01, dpi.DpiScaleY);

        // Gerçek kısmi seçim mi (tüm sanal masaüstü değil)?
        bool hasLocalSel = _selDip.Width >= 2 && _selDip.Height >= 2
            && (_selDip.Width < ActualWidth - 2 || _selDip.Height < ActualHeight - 2);

        Rectangle areaPx;
        if (hasLocalSel)
        {
            areaPx = new Rectangle(
                (int)Math.Round(_selDip.X * sx) + _windowBounds.X,
                (int)Math.Round(_selDip.Y * sy) + _windowBounds.Y,
                Math.Max(1, (int)Math.Round(_selDip.Width * sx)),
                Math.Max(1, (int)Math.Round(_selDip.Height * sy)));
        }
        else
        {
            var p = System.Windows.Forms.Cursor.Position;
            areaPx = new Rectangle(p.X, p.Y, 1, 1);
        }

        Rectangle bestBounds = _monitorBounds.Length > 0 ? _monitorBounds[0] : _windowBounds;
        if (areaPx.Width <= 1 && areaPx.Height <= 1)
        {
            var pt = new System.Drawing.Point(areaPx.X, areaPx.Y);
            bool matched = false;
            foreach (var b in _monitorBounds)
            {
                if (b.Contains(pt)) { bestBounds = b; matched = true; break; }
            }
            if (!matched)
                bestBounds = Screen.FromPoint(pt).Bounds;
        }
        else
        {
            long bestArea = 0;
            foreach (var b in _monitorBounds)
            {
                var inter = Rectangle.Intersect(b, areaPx);
                long area = (long)inter.Width * inter.Height;
                if (area > bestArea)
                {
                    bestArea = area;
                    bestBounds = b;
                }
            }
            if (bestArea == 0)
            {
                bestBounds = Screen.FromPoint(new System.Drawing.Point(
                    areaPx.X + areaPx.Width / 2,
                    areaPx.Y + areaPx.Height / 2)).Bounds;
            }
        }

        return new WpfRect(
            (bestBounds.X - _windowBounds.X) / sx,
            (bestBounds.Y - _windowBounds.Y) / sy,
            bestBounds.Width / sx,
            bestBounds.Height / sy);
    }

    /// <summary>
    /// Overlay chrome'una monitör/pencere DPI oranı. Yakalama koordinatlarına dokunmaz.
    /// </summary>
    private void ApplyOverlayChromeScale()
    {
        double scale = OverlayChromeScale();
        ChromeScale.Apply(Toolbar, scale);
        ChromeScale.Apply(ToolActionBox, scale);
        ChromeScale.Apply(ExportActionBox, scale);
        ChromeScale.Apply(ModeBar, scale);
        ChromeScale.Apply(CropActionBar, scale);
        ChromeScale.Apply(OptionBar, scale);
        ChromeScale.Apply(ToastBanner, scale);
    }

    private double OverlayChromeScale()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double dipX, dipY;
        if (Toolbar.Visibility == Visibility.Visible
            && _toolbarMoved
            && !double.IsNaN(Canvas.GetLeft(Toolbar))
            && !double.IsNaN(Canvas.GetTop(Toolbar)))
        {
            dipX = Canvas.GetLeft(Toolbar);
            dipY = Canvas.GetTop(Toolbar);
        }
        else
        {
            var mon = GetUiMonitorDip();
            dipX = mon.Left + mon.Width / 2;
            dipY = mon.Top + 40;
        }

        int sx = _windowBounds.X + (int)Math.Round(dipX * dpi.DpiScaleX);
        int sy = _windowBounds.Y + (int)Math.Round(dipY * dpi.DpiScaleY);
        return ChromeScale.ForScreenPoint(this, sx, sy);
    }

    /// <summary>Elemanı monitörün üst-ortasına yerleştirir (DIP).</summary>
    private static void PlaceTopCenterOnMonitor(FrameworkElement el, WpfRect mon, double topInset = 18)
    {
        const double gap = 6;
        var sz = ChromeScale.LayoutSize(el);
        double w = sz.Width, h = sz.Height;
        double x = Math.Round(mon.Left + (mon.Width - w) / 2);
        double y = mon.Top + topInset;
        double maxX = Math.Max(mon.Left + gap, mon.Right - w - gap);
        double maxY = Math.Max(mon.Top + gap, mon.Bottom - h - gap);
        x = Math.Clamp(x, mon.Left + gap, maxX);
        y = Math.Clamp(y, mon.Top + gap, maxY);
        Canvas.SetLeft(el, x);
        Canvas.SetTop(el, y);
    }

    private void PositionPanels()
    {
        const double gap = 10;
        bool free = _mode == CaptureMode.Free;
        ApplyOverlayChromeScale();
        var mon = GetUiMonitorDip();
        _cachedUiMonitorDip = mon;

        Toolbar.UpdateLayout();
        var tb = ChromeScale.LayoutSize(Toolbar);
        double tbW = tb.Width, tbH = tb.Height;
        if (ActionBar.ActualWidth <= 0) ActionBar.UpdateLayout();
        bool hasOpt = OptionBar.Visibility == Visibility.Visible;

        // Önce toolbar — ActionBar onunla çakışmamak için konumu bilmeli.
        bool fullLike = free || _mode == CaptureMode.FullScreen;
        if (fullLike)
        {
            double tbX, tbY;
            if (_toolbarMoved)
            {
                // Kullanıcının sürüklediği konumu koru (ekrana yeniden sığdır)
                tbX = _toolbarPos.X; tbY = _toolbarPos.Y;
                ClampToolbar(ref tbX, ref tbY); // tüm sanal alan içinde kalsın
            }
            else
            {
                tbX = Math.Round(mon.Left + (mon.Width - tbW) / 2);
                tbY = mon.Bottom - tbH - 24;
                ClampToolbar(ref tbX, ref tbY, mon);
            }
            Canvas.SetLeft(Toolbar, tbX);
            Canvas.SetTop(Toolbar, tbY);
        }
        else
        {
            PositionRegionToolbar(mon, gap, tbW, tbH);
        }

        PositionActionBar(mon);

        if (CropActionBar.Visibility == Visibility.Visible)
            PositionCropActionBar(mon);

        if (hasOpt) PositionOptionBar(mon);
    }

    /// <summary>Bölgesel: araç şeridini seçimin yanına (küçük seçimde üste hizalı).</summary>
    private void PositionRegionToolbar(WpfRect mon, double gap, double tbW, double tbH)
    {
        double tbX = _selDip.Right + gap;
        if (tbX + tbW > mon.Right - gap)
            tbX = _selDip.X - gap - tbW;
        if (tbX < mon.Left + gap)
            tbX = Math.Max(mon.Left + gap, mon.Right - tbW - gap);

        // Küçük seçim: alta hizalamak toolbar'ı seçimin üstüne uzatır; üste hizala.
        double tbY = _selDip.Height >= tbH
            ? _selDip.Y + (_selDip.Height - tbH) / 2
            : _selDip.Y;
        if (tbY + tbH > mon.Bottom - gap)
            tbY = mon.Bottom - tbH - gap;
        if (tbY < mon.Top + gap)
            tbY = mon.Top + gap;

        ClampToolbar(ref tbX, ref tbY, mon);
        Canvas.SetLeft(Toolbar, tbX);
        Canvas.SetTop(Toolbar, tbY);
    }

    private void PositionActionBar(WpfRect mon)
    {
        const double gap = 8;
        Canvas.SetLeft(ActionBar, 0);
        Canvas.SetTop(ActionBar, 0);
        ActionBar.Width = Math.Max(1, ActualWidth);
        ActionBar.Height = Math.Max(1, ActualHeight);

        ToolActionBox.UpdateLayout();
        ExportActionBox.UpdateLayout();
        var tool = ChromeScale.LayoutSize(ToolActionBox);
        var exp = ChromeScale.LayoutSize(ExportActionBox);
        if (exp.Width <= 0 || exp.Height <= 0) return;

        bool hasLocalSel = _mode == CaptureMode.Region
            && _selDip.Width >= 2 && _selDip.Height >= 2
            && (_selDip.Width < ActualWidth - 2 || _selDip.Height < ActualHeight - 2);
        var exportAtTop = TopCenterRect(mon, exp.Width, exp.Height, 18);

        double tx = 0, ty = 0;
        bool dockTools = !hasLocalSel || tool.Width <= 0
            || !TryPlaceToolsNearSelection(mon, tool.Width, tool.Height, gap, exportAtTop, out tx, out ty);

        if (dockTools)
            PlaceExportAndToolsAtTop(mon, tool.Width, tool.Height, exp.Width, exp.Height, gap);
        else
        {
            Canvas.SetLeft(ExportActionBox, exportAtTop.X);
            Canvas.SetTop(ExportActionBox, exportAtTop.Y);
            Canvas.SetLeft(ToolActionBox, Math.Round(tx));
            Canvas.SetTop(ToolActionBox, Math.Round(ty));
        }
    }

    private void PlaceExportAndToolsAtTop(WpfRect mon, double toolW, double toolH, double expW, double expH, double gap)
    {
        double h = Math.Max(toolH, expH);
        double pairW = toolW > 0 ? toolW + gap + expW : expW;
        double x = Math.Clamp(
            mon.Left + (mon.Width - pairW) / 2,
            mon.Left + gap,
            Math.Max(mon.Left + gap, mon.Right - pairW - gap));
        double y = Math.Clamp(mon.Top + 18, mon.Top + gap, Math.Max(mon.Top + gap, mon.Bottom - h - gap));
        if (toolW > 0)
        {
            Canvas.SetLeft(ToolActionBox, Math.Round(x));
            Canvas.SetTop(ToolActionBox, Math.Round(y));
            Canvas.SetLeft(ExportActionBox, Math.Round(x + toolW + gap));
        }
        else
            Canvas.SetLeft(ExportActionBox, Math.Round(x));
        Canvas.SetTop(ExportActionBox, Math.Round(y));
    }

    private bool TryPlaceToolsNearSelection(WpfRect mon, double w, double h, double gap, WpfRect exportAtTop, out double bestX, out double bestY)
    {
        bestX = mon.Left + gap;
        bestY = mon.Top + 18;
        if (w <= 0 || h <= 0) return false;

        WpfRect? tb = null;
        if (Toolbar.Visibility == Visibility.Visible && Toolbar.ActualWidth > 0)
        {
            var tbSize = ChromeScale.LayoutSize(Toolbar);
            tb = new WpfRect(Canvas.GetLeft(Toolbar), Canvas.GetTop(Toolbar), tbSize.Width, tbSize.Height);
        }

        double blockTop = _selDip.Y;
        double blockBottom = _selDip.Bottom;
        double blockLeft = _selDip.X;
        double blockRight = _selDip.Right;
        if (tb.HasValue)
        {
            blockTop = Math.Min(blockTop, tb.Value.Y);
            blockBottom = Math.Max(blockBottom, tb.Value.Bottom);
            blockLeft = Math.Min(blockLeft, tb.Value.X);
            blockRight = Math.Max(blockRight, tb.Value.Right);
        }

        double cx = _selDip.X + _selDip.Width / 2;
        var candidates = new (double x, double y)[]
        {
            (cx - w / 2, blockTop - h - gap),
            (_selDip.X, blockTop - h - gap),
            (cx - w / 2, blockBottom + gap),
            (_selDip.X, blockBottom + gap),
            (blockLeft - w - gap, _selDip.Y),
            (blockRight + gap, _selDip.Y),
        };

        double bestScore = double.NegativeInfinity;
        bool found = false;
        foreach (var (rawX, rawY) in candidates)
        {
            double maxX = Math.Max(mon.Left + gap, mon.Right - w - gap);
            double maxY = Math.Max(mon.Top + gap, mon.Bottom - h - gap);
            bool fits = rawX >= mon.Left + gap - 1 && rawX <= maxX + 1
                && rawY >= mon.Top + gap - 1 && rawY <= maxY + 1;
            double x = Math.Clamp(rawX, mon.Left + gap, maxX);
            double y = Math.Clamp(rawY, mon.Top + gap, maxY);
            var rect = new WpfRect(x, y, w, h);
            if (rect.IntersectsWith(_selDip)) continue;
            if (tb.HasValue && rect.IntersectsWith(tb.Value)) continue;
            if (rect.IntersectsWith(exportAtTop)) continue;
            if (!fits) continue;

            double dx = (rect.Left + rect.Width / 2) - cx;
            double dy = (rect.Top + rect.Height / 2) - (_selDip.Y + _selDip.Height / 2);
            double score = -Math.Sqrt(dx * dx + dy * dy);
            if (rect.Bottom <= _selDip.Y + 1) score += 40;
            else if (rect.Top >= blockBottom - 1) score += 24;

            if (score > bestScore)
            {
                bestScore = score;
                bestX = x;
                bestY = y;
                found = true;
            }
        }
        return found;
    }

    private static WpfRect TopCenterRect(WpfRect mon, double w, double h, double topInset)
    {
        const double gap = 6;
        double x = Math.Clamp(mon.Left + (mon.Width - w) / 2, mon.Left + gap, Math.Max(mon.Left + gap, mon.Right - w - gap));
        double y = Math.Clamp(mon.Top + topInset, mon.Top + gap, Math.Max(mon.Top + gap, mon.Bottom - h - gap));
        return new WpfRect(Math.Round(x), Math.Round(y), w, h);
    }

    private void PositionCropActionBar(WpfRect? monOpt = null)
    {
        const double gap = 8;
        ApplyOverlayChromeScale();
        var mon = monOpt ?? GetUiMonitorDip();
        CropActionBar.UpdateLayout();
        var cb = ChromeScale.LayoutSize(CropActionBar);
        double cbW = cb.Width;
        double cbH = cb.Height;
        if (Toolbar.Visibility != Visibility.Visible)
        {
            PlaceTopCenterOnMonitor(CropActionBar, mon, topInset: 18);
            return;
        }

        double tbX = Canvas.GetLeft(Toolbar);
        double tbY = Canvas.GetTop(Toolbar);
        var tbSize = ChromeScale.LayoutSize(Toolbar);
        double tbW = tbSize.Width;
        double tbH = tbSize.Height;

        double x = tbX + (tbW - cbW) / 2;
        double y = tbY - cbH - gap;
        if (y < mon.Top + gap) y = tbY + tbH + gap;
        x = Math.Clamp(x, mon.Left + gap, Math.Max(mon.Left + gap, mon.Right - cbW - gap));
        y = Math.Clamp(y, mon.Top + gap, Math.Max(mon.Top + gap, mon.Bottom - cbH - gap));

        Canvas.SetLeft(CropActionBar, Math.Round(x));
        Canvas.SetTop(CropActionBar, Math.Round(y));
    }

    /// <summary>Sürükleme/yazma sırasında hızlı şerit konumlama (DPI/chrome scale yalnızca monitör değişince).</summary>
    private void PositionOptionBarFast()
    {
        var mon = !_cachedUiMonitorDip.IsEmpty && _cachedUiMonitorDip.Width > 0
            ? _cachedUiMonitorDip
            : GetUiMonitorDip();
        bool skipScale = true;

        // Tam ekran modda öğe başka monitöre sürüklendiyse hedef monitör ve ölçeği yenile.
        if (_mode != CaptureMode.Free && _canvas?.SelectedItem is { } sel)
        {
            var r = SceneRectToScreen(sel.Bounds);
            var center = new WpfPoint(r.Left + r.Width / 2, r.Top + r.Height / 2);
            if (!mon.Contains(center))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                double sx = Math.Max(0.01, dpi.DpiScaleX);
                double sy = Math.Max(0.01, dpi.DpiScaleY);
                var pt = new System.Drawing.Point(
                    _windowBounds.X + (int)Math.Round(center.X * sx),
                    _windowBounds.Y + (int)Math.Round(center.Y * sy));
                foreach (var b in _monitorBounds)
                {
                    if (b.Contains(pt))
                    {
                        mon = new WpfRect(
                            (b.X - _windowBounds.X) / sx,
                            (b.Y - _windowBounds.Y) / sy,
                            b.Width / sx,
                            b.Height / sy);
                        _cachedUiMonitorDip = mon;
                        skipScale = false;
                        break;
                    }
                }
            }
        }

        PositionOptionBar(mon, skipChromeScale: skipScale);
    }

    /// <summary>Seçenek şeridini seçili öğenin (varsa) hemen altına; yoksa makul varsayılana konumlar.</summary>
    private void PositionOptionBar(WpfRect? monOpt = null, bool skipChromeScale = false)
    {
        const double gap = 8;
        if (monOpt == null && !skipChromeScale)
            ApplyOverlayChromeScale();
        var mon = monOpt ?? GetUiMonitorDip();
        // UpdateLayout sadece boyut henüz ölçülmemişse veya içerik değiştiyse zorla; sürükleme sırasında ActualWidth geçerli
        if (!OptionBar.IsMeasureValid || OptionBar.ActualWidth <= 0 || OptionBar.ActualHeight <= 0)
            OptionBar.UpdateLayout();
        var ob = ChromeScale.LayoutSize(OptionBar);
        double obW = ob.Width, obH = ob.Height;

        // Çapa dikdörtgeni: seçili öğe varsa onun ekran kutusu; yoksa serbest=monitör alt-orta, bölge=seçim.
        WpfRect anchor;
        if (_canvas?.SelectedItem is { } sel)
            anchor = SceneRectToScreen(sel.Bounds);
        else if (_mode == CaptureMode.Free)
            anchor = new WpfRect(mon.Left + (mon.Width - obW) / 2, mon.Bottom - 120, obW, 0);
        else
            anchor = _selDip;

        double obX = anchor.Left + (anchor.Width - obW) / 2;   // öğe altında ortalı
        double obY = anchor.Bottom + gap;

        // Hedef monitöre sığdır
        if (obX < mon.Left + gap) obX = mon.Left + gap;
        if (obX + obW > mon.Right - gap) obX = mon.Right - obW - gap;
        if (obY + obH > mon.Bottom - gap) obY = anchor.Top - gap - obH;  // alta sığmazsa üste
        if (obY < mon.Top + gap) obY = mon.Top + gap;

        // Araç çubuğuyla çakışırsa sola kaydır
        var tbSize = ChromeScale.LayoutSize(Toolbar);
        var tbRect = new WpfRect(Canvas.GetLeft(Toolbar), Canvas.GetTop(Toolbar), tbSize.Width, tbSize.Height);
        var obRect = new WpfRect(obX, obY, obW, obH);
        if (tbRect.IntersectsWith(obRect))
        {
            double alt = tbRect.Left - gap - obW;
            if (alt >= mon.Left + gap) obX = alt;
        }

        obX = Math.Round(obX);
        obY = Math.Round(obY);
        if (double.IsNaN(_lastOptionBarX) || Math.Abs(obX - _lastOptionBarX) >= 0.5)
        {
            _lastOptionBarX = obX;
            Canvas.SetLeft(OptionBar, obX);
        }
        if (double.IsNaN(_lastOptionBarY) || Math.Abs(obY - _lastOptionBarY) >= 0.5)
        {
            _lastOptionBarY = obY;
            Canvas.SetTop(OptionBar, obY);
        }
    }

    // ===================== Serbest mod: öğe kopyala / yapıştır / çoğalt =====================
    private async void CopySelectedItems()
    {
        if (_scene == null || _canvas == null || _canvas.Selection.Count == 0) return;

        // Z-sırası korunarak kopyala (yapıştırınca aynı üst üste biniş).
        var ordered = SceneClipboard.OrderBySceneZ(_scene, _canvas.Selection);
        var copied = ordered.Select(s => s.Clone()).ToList();
        _itemClipboard = copied;
        uint beforeSeq = GetClipboardSequenceNumber();
        _itemClipboardSeq = beforeSeq;
        int opId = ++_copyOpId;
        nint ownerHwnd = new WindowInteropHelper(this).Handle;

        // Sistem panosuna da PNG koy — başka uygulamaya yapıştırılabilir.
        // Bitmap UI'da; PNG/DIB encode havuzda, SetClipboardData bu iş parçacığında.
        try
        {
            using var bmp = SceneClipboard.RenderSelectionBitmap(copied);
            using var payload = await Task.Run(() => ImageExporter.PrepareClipboardPayload(bmp)).ConfigureAwait(true);
            // Bu arada kullanıcı başka kopyalama veya Win+V yaptıysa yeni panoyu ezme.
            if (opId == _copyOpId && GetClipboardSequenceNumber() == beforeSeq)
            {
                payload.Publish(ownerHwnd);
                _itemClipboardSeq = GetClipboardSequenceNumber();
            }
        }
        catch
        {
            // Sistem panosu başarısız olsa da iç clipboard çalışır.
        }

        if (IsLoaded && opId == _copyOpId)
        {
            ShowToast(copied.Count == 1
                ? "1 öğe kopyalandı"
                : $"{copied.Count} öğe kopyalandı");
        }
    }

    private void DuplicateSelectedItems()
    {
        if (_scene == null || _canvas == null || _canvas.Selection.Count == 0) return;

        var ordered = SceneClipboard.OrderBySceneZ(_scene, _canvas.Selection);
        var clones = ordered.Select(s => s.Clone()).ToList();
        var union = SceneClipboard.UnionBounds(clones);
        var (dx, dy) = SceneClipboard.ComputeDuplicateOffset(union, _scene.Width, _scene.Height);
        foreach (var c in clones)
            c.Move(dx, dy);

        var actions = clones.Select(c => (IUndoableAction)new AddItemAction(c)).ToList();
        _scene.Apply(actions.Count == 1 ? actions[0] : new CompositeAction(actions));
        _canvas.SetSelection(clones);
        ShowToast(clones.Count == 1 ? "1 öğe çoğaltıldı" : $"{clones.Count} öğe çoğaltıldı");
    }

    private async void TryPasteImage(bool centerInActiveArea = false)
    {
        if (_scene == null || _pasteBusy) return;
        _pasteBusy = true;
        try
        {
            // Sistem panosu dışarıdan (ör. Win+V ile) değiştiyse iç panoyu değil yeni resmi yapıştır.
            if (!centerInActiveArea && _itemClipboard is { Count: > 0 } && GetClipboardSequenceNumber() == _itemClipboardSeq)
            {
                PasteSceneItems(_itemClipboard);
                return;
            }

            var targetScene = _scene;
            var area = GetActivePasteAreaScene();
            var anchor = centerInActiveArea ? new SKPoint(area.MidX, area.MidY) : GetPasteAnchorScenePoint(area);

            var sk = await ImageExporter.TryGetClipboardBitmapAsync(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(true);
            if (sk == null) return;
            if (!IsLoaded || !ReferenceEquals(_scene, targetScene))
            {
                sk.Dispose();
                return;
            }

            var rect = ComputePastedImageRect(sk.Width, sk.Height, area, anchor);
            var item = new ImageItem { Bitmap = sk, Bounds = rect };
            targetScene.Apply(new AddItemAction(item));
            _canvas?.SetSelection(item);
            ShowToast("Resim yapıştırıldı");
        }
        catch { }
        finally
        {
            _pasteBusy = false;
        }
    }

    /// <summary>Yapıştırılacak görseli aktif monitör alanına sığdırır ve iki monitör arasına taşmasını önler.</summary>
    internal static SKRect ComputePastedImageRect(int imgW, int imgH, SKRect activeArea, SKPoint anchor)
    {
        float areaW = Math.Max(1f, activeArea.Width);
        float areaH = Math.Max(1f, activeArea.Height);
        float maxW = areaW * 0.65f;
        float maxH = areaH * 0.65f;
        float scale = Math.Min(1f, Math.Min(maxW / Math.Max(1, imgW), maxH / Math.Max(1, imgH)));
        float w = imgW * scale;
        float h = imgH * scale;

        float x = Math.Clamp(anchor.X - w / 2f, activeArea.Left, Math.Max(activeArea.Left, activeArea.Right - w));
        float y = Math.Clamp(anchor.Y - h / 2f, activeArea.Top, Math.Max(activeArea.Top, activeArea.Bottom - h));
        return new SKRect(x, y, x + w, y + h);
    }

    private SKRect GetActivePasteAreaScene()
    {
        if (_scene == null)
            return SKRect.Empty;

        var fullScene = new SKRect(0, 0, _scene.Width, _scene.Height);
        if (_mode == CaptureMode.Free || _canvas == null || _selDip.Width <= 0 || _selDip.Height <= 0)
            return fullScene;

        var monDip = GetUiMonitorDip();
        var interDip = WpfRect.Intersect(_selDip, monDip);
        if (interDip.IsEmpty || interDip.Width < 16 || interDip.Height < 16)
            return fullScene;

        var tl = _canvas.PointToScene(new WpfPoint(interDip.Left - _selDip.Left, interDip.Top - _selDip.Top));
        var br = _canvas.PointToScene(new WpfPoint(interDip.Right - _selDip.Left, interDip.Bottom - _selDip.Top));
        var clamped = SKRect.Intersect(fullScene, new SKRect(tl.X, tl.Y, br.X, br.Y));
        return clamped.Width >= 16 && clamped.Height >= 16 ? clamped : fullScene;
    }

    private void PasteSceneItems(IReadOnlyList<SceneItem> source)
    {
        if (_scene == null || source.Count == 0) return;

        var clones = source.Select(s => s.Clone()).ToList();
        var union = SceneClipboard.UnionBounds(clones);
        var area = GetActivePasteAreaScene();
        var anchor = GetPasteAnchorScenePoint(area);
        float targetLeft = Math.Clamp(anchor.X - union.Width / 2f, area.Left, Math.Max(area.Left, area.Right - union.Width));
        float targetTop = Math.Clamp(anchor.Y - union.Height / 2f, area.Top, Math.Max(area.Top, area.Bottom - union.Height));
        float dx = targetLeft - union.Left;
        float dy = targetTop - union.Top;
        foreach (var c in clones)
            c.Move(dx, dy);

        var actions = clones.Select(c => (IUndoableAction)new AddItemAction(c)).ToList();
        _scene.Apply(actions.Count == 1 ? actions[0] : new CompositeAction(actions));
        _canvas?.SetSelection(clones);
        ShowToast(clones.Count == 1
            ? "1 öğe yapıştırıldı (Ctrl+Z = geri al)"
            : $"{clones.Count} öğe yapıştırıldı (Ctrl+Z = geri al)");
    }

    /// <summary>
    /// Yapıştırma hedefi: fare aktif monitör içindeyse orası; değilse son bilinen aktif monitör
    /// noktası; o da yoksa aktif monitör merkezi (asla iki monitör arası değil).
    /// </summary>
    private SKPoint GetPasteAnchorScenePoint(SKRect activeArea)
    {
        if (_scene == null) return default;

        if (_canvas != null && _canvas.IsVisible && _canvas.ActualWidth > 0 && _canvas.ActualHeight > 0)
        {
            try
            {
                var pos = Mouse.GetPosition(_canvas);
                if (pos.X >= 0 && pos.Y >= 0 && pos.X <= _canvas.ActualWidth && pos.Y <= _canvas.ActualHeight)
                {
                    var p = _canvas.PointToScene(pos);
                    if (activeArea.Contains(p))
                    {
                        _lastScenePointer = p;
                        return p;
                    }
                }
            }
            catch { /* fare konumu alınamazsa fallback */ }
        }

        if (_lastScenePointer is { } last && activeArea.Contains(last))
            return last;

        return new SKPoint(activeArea.MidX, activeArea.MidY);
    }

    private void TrackCanvasPointer(object sender, MouseEventArgs e)
    {
        if (_canvas == null || _scene == null) return;
        try
        {
            var pos = e.GetPosition(_canvas);
            if (pos.X >= 0 && pos.Y >= 0 && pos.X <= _canvas.ActualWidth && pos.Y <= _canvas.ActualHeight)
                _lastScenePointer = _canvas.PointToScene(pos);
        }
        catch { }
    }

    /// <summary>Hedef dil koduna göre "Türkçeye çevriliyor…" metni.</summary>
    private static string FormatTranslatingMessage(string targetLangCode)
    {
        string code = (targetLangCode ?? "tr").Trim().ToLowerInvariant();
        return code switch
        {
            "tr" => "Türkçeye çevriliyor…",
            "en" => "İngilizceye çevriliyor…",
            "de" => "Almancaya çevriliyor…",
            "fr" => "Fransızcaya çevriliyor…",
            "es" => "İspanyolcaya çevriliyor…",
            "it" => "İtalyancaya çevriliyor…",
            "pt" => "Portekizceye çevriliyor…",
            "ru" => "Rusçaya çevriliyor…",
            "ar" => "Arapçaya çevriliyor…",
            "zh" or "zh-cn" or "zh-tw" => "Çinceye çevriliyor…",
            "ja" => "Japoncaya çevriliyor…",
            "ko" => "Koreceye çevriliyor…",
            "nl" => "Felemenkçeye çevriliyor…",
            "pl" => "Lehçeye çevriliyor…",
            "uk" => "Ukraynacaya çevriliyor…",
            "hi" => "Hintçeye çevriliyor…",
            _ => $"{code.ToUpperInvariant()} diline çevriliyor…",
        };
    }

    /// <summary>Spinner'lı kalıcı toast (çeviri sürerken). Sonraki ShowToast kapatır.</summary>
    private void ShowBusyToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();

        if (ToastSpinner != null)
            ToastSpinner.Visibility = Visibility.Visible;
        StartToastSpinner();

        ToastText.Text = message;
        ToastBanner.Visibility = Visibility.Visible;
        PositionToastBanner();
    }

    private void StartToastSpinner()
    {
        if (ToastSpinnerRotate == null) return;
        var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        ToastSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

    private void StopToastSpinner()
    {
        if (ToastSpinnerRotate == null) return;
        ToastSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        ToastSpinnerRotate.Angle = 0;
        if (ToastSpinner != null)
            ToastSpinner.Visibility = Visibility.Collapsed;
    }

    private void PositionToastBanner()
    {
        ApplyOverlayChromeScale();
        ToastBanner.UpdateLayout();
        var mon = GetUiMonitorDip();
        var sz = ChromeScale.LayoutSize(ToastBanner);
        double w = sz.Width, h = sz.Height;
        Canvas.SetLeft(ToastBanner, Math.Round(mon.Left + (mon.Width - w) / 2));
        Canvas.SetTop(ToastBanner, Math.Round(mon.Bottom - h - 28));
    }

    private async void ShowToast(string message, int ms = 1600)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;

        StopToastSpinner();
        ToastText.Text = message;
        ToastBanner.Visibility = Visibility.Visible;
        PositionToastBanner();

        try
        {
            await Task.Delay(ms, token);
            if (!token.IsCancellationRequested)
                ToastBanner.Visibility = Visibility.Collapsed;
        }
        catch (TaskCanceledException) { }
    }

    private static SKBitmap? BitmapSourceToSk(System.Windows.Media.Imaging.BitmapSource src)
    {
        try
        {
            // Pbgra32 → SKAlphaType.Premul: her çizim karesinde CPU alpha dönüşümünü önler.
            var conv = new System.Windows.Media.Imaging.FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Pbgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
            var buf = new byte[stride * h];
            conv.CopyPixels(buf, stride, 0);
            var sk = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            System.Runtime.InteropServices.Marshal.Copy(buf, 0, sk.GetPixels(), buf.Length);
            return sk;
        }
        catch { return null; }
    }

    // ===================== Metin düzenleme (in-place WYSIWYG) =====================
    private TextBox? _textBox;
    private TextItem? _editingItem;
    private string _editBeforeText = "";
    private bool _editCommitted;

    private void OnTextEditRequested(TextItem item) => BeginTextEdit(item, selectAll: true);

    private void BeginTextEdit(TextItem item, bool selectAll)
    {
        if (_scene == null) return;
        _textEditing = true;
        _editingItem = item;
        _editBeforeText = item.Text;
        _editCommitted = false;
        item.Measure();

        double scaleY = SceneViewScale().sy;
        // WYSIWYG: gerçek metni TextItem render eder (ribbon/gölge/renk). TextBox üstte saydam metinli,
        // yalnız caret+seçim görünür; yazdıkça item.Text güncellenir → kutu/ribbon büyür.
        var box = new TextBox
        {
            Text = ToTextBoxText(item.Text),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            MinWidth = 8,
            FontFamily = new System.Windows.Media.FontFamily(item.FontFamily),
            FontSize = Math.Max(8, item.FontSize * scaleY),
            FontWeight = item.Bold ? FontWeights.Bold : FontWeights.Normal,
            Background = System.Windows.Media.Brushes.Transparent,
            Foreground = System.Windows.Media.Brushes.Transparent,   // metin item'dan görünür
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            CaretBrush = System.Windows.Media.Brushes.White,
            SelectionBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(80, 0x2F, 0x6F, 0xED)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            TextAlignment = ToWpfTextAlignment(item.TextAlignment),
        };
        _textBox = box;
        if (_canvas != null)
            _canvas.ActiveEditItem = item;

        PlaceTextBox();
        System.Windows.Controls.Panel.SetZIndex(box, 1000);
        Root.Children.Add(box);

        // Canlı güncelleme: yazdıkça item metni → ribbon/punto WYSIWYG büyür; arka katman bozulmadan yalnızca metin yenilenir.
        box.TextChanged += (_, _) =>
        {
            if (_editingItem == null) return;
            _editingItem.Text = NormalizeEditorText(box.Text);
            _editingItem.Measure();
            _canvas?.RequestRepaint();
            PlaceTextBox();
            if (OptionBar.Visibility == Visibility.Visible)
                PositionOptionBarFast();
        };

        box.LostFocus += (_, _) => CommitTextEdit();
        box.PreviewKeyDown += (_, e) =>
        {
            // Enter = yeni satır; Ctrl+Enter = bitir. (Esc Window PreviewKeyDown'da.)
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            { e.Handled = true; CommitTextEdit(); }
        };

        box.Focus();
        if (selectAll)
            box.SelectAll();
        else
        {
            box.CaretIndex = box.Text.Length;
            box.SelectionLength = 0;
        }
    }

    /// <summary>TextBox'ı düzenlenen item'ın ekran konum/boyutuna hizalar (metin başına).</summary>
    private void PlaceTextBox()
    {
        if (_textBox == null || _editingItem == null) return;
        var size = _editingItem.Measure();
        var (sx, sy) = SceneViewScale();
        _textBox.Width = Math.Max(8, size.Width * sx + 4);
        _textBox.Height = Math.Max(16, size.Height * sy + 4);
        if (_canvas != null && _canvas.ActualWidth > 0)
        {
            var p = _canvas.ScenePointToWpf(_editingItem.Position);
            Canvas.SetLeft(_textBox, _selDip.X + p.X);
            Canvas.SetTop(_textBox, _selDip.Y + p.Y);
        }
        else
        {
            Canvas.SetLeft(_textBox, _selDip.X + _editingItem.Position.X * sx);
            Canvas.SetTop(_textBox, _selDip.Y + _editingItem.Position.Y * sy);
        }
    }

    private static string NormalizeEditorText(string text)
        => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string ToTextBoxText(string text)
        => NormalizeEditorText(text).Replace("\n", Environment.NewLine);

    private static System.Windows.TextAlignment ToWpfTextAlignment(TextAlignmentMode alignment) => alignment switch
    {
        TextAlignmentMode.Center => System.Windows.TextAlignment.Center,
        TextAlignmentMode.Right => System.Windows.TextAlignment.Right,
        _ => System.Windows.TextAlignment.Left,
    };

    private void CommitTextEdit()
    {
        if (_editCommitted || _editingItem == null || _scene == null) return;
        _editCommitted = true;
        var item = _editingItem;
        var box = _textBox;

        item.Text = NormalizeEditorText(box?.Text ?? item.Text);
        if (string.IsNullOrWhiteSpace(item.Text))
        {
            _scene.Apply(new RemoveItemAction(item));
        }
        else if (item.Text != _editBeforeText)
        {
            var after = (TextItem)item.Clone();
            var before = (TextItem)item.Clone();
            before.Text = _editBeforeText;
            _scene.Apply(new ModifyItemAction(item, before, after));
        }

        if (box != null) Root.Children.Remove(box);
        if (_canvas != null) _canvas.ActiveEditItem = null;
        _textBox = null;
        _editingItem = null;
        _textEditing = false;
        _scene.RaiseChanged();
        _canvas?.Focus();
    }

    // ===================== Aksiyonlar =====================
    private void DoClearScene()
    {
        if (_scene == null) return;
        ClearSceneContents(_scene);
        SyncFreeCanvasToOverlay();
        _canvas?.ClearSelection();
    }

    internal static void ClearSceneContents(Scene scene)
    {
        scene.Items.Clear();
        scene.ClearHistory();
        scene.ResetStepCounter();
        scene.RaiseChanged();
    }

    private BackgroundChoice? AskFreeExportChoice()
    {
        if (_mode != CaptureMode.Free) return BackgroundChoice.Opaque;
        var dlg = new BackgroundChoiceDialog { Owner = this };
        dlg.ShowDialog();
        return dlg.Result;
    }

    private SKBitmap RenderWithBackground(bool transparent)
    {
        var scene = _scene ?? throw new InvalidOperationException("Sahne hazır değil.");
        var savedBg = scene.BackgroundColor;
        try
        {
            if (transparent)
                scene.BackgroundColor = SkiaSharp.SKColors.Transparent;
            else if (savedBg.Alpha == 0)
                scene.BackgroundColor = CurrentFreeBackgroundColor();
            var bmp = SceneRenderer.RenderToBitmap(scene);
            if (_pendingExportCrop is { } crop && crop.Width >= 1 && crop.Height >= 1)
            {
                var cropped = SceneRenderer.CropBitmap(bmp, crop);
                bmp.Dispose();
                return cropped;
            }
            return bmp;
        }
        finally
        {
            scene.BackgroundColor = savedBg;
        }
    }

    private void EnterExportLock()
    {
        _exportBusy = true;
        Root.IsHitTestVisible = false;
    }

    private void ExitExportLock()
    {
        _exportBusy = false;
        _exportCloseAllowed = false;
        if (IsVisible)
            Root.IsHitTestVisible = true;
    }

    private void CloseForExport()
    {
        _exportCloseAllowed = true;
        if (IsVisible)
            Close();
    }

    private async Task<bool> CopyRendered(bool transparent)
    {
        if (_scene == null || _exportBusy) return false;
        EnterExportLock();
        try
        {
            using var bmp = RenderWithBackground(transparent);
            using var payload = await Task.Run(() => ImageExporter.PrepareClipboardPayload(bmp)).ConfigureAwait(true);
            if (!IsLoaded)
                return false;
            payload.Publish(new WindowInteropHelper(this).Handle);
            if (_mode == CaptureMode.Free) DoClearScene();
            CloseForExport();
            return true;
        }
        catch (Exception ex) { MessageBox.Show("Kopyalama başarısız: " + ex.Message); return false; }
        finally { ExitExportLock(); }
    }

    private async Task<bool> SaveRendered(bool transparent)
    {
        if (_scene == null || _exportBusy) return false;
        EnterExportLock();
        try
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"ScreenForge_{DateTime.Now:yyyyMMdd_HHmmss}",
                Filter = transparent ? "PNG|*.png" : "PNG|*.png|JPEG|*.jpg|WebP|*.webp",
                FilterIndex = transparent ? 1 : _settings.OutputFormat switch { ImageFormat.Jpeg => 2, ImageFormat.Webp => 3, _ => 1 },
                InitialDirectory = _settings.SaveDirectory,
            };
            if (dlg.ShowDialog() == true)
            {
                var fmt = transparent ? ImageFormat.Png
                    : dlg.FilterIndex switch { 2 => ImageFormat.Jpeg, 3 => ImageFormat.Webp, _ => ImageFormat.Png };
                string path = dlg.FileName;
                int quality = _settings.Quality;

                using var bmp = RenderWithBackground(transparent);
                await Task.Run(() =>
                {
                    using var data = ImageExporter.Encode(bmp, fmt, quality);
                    ImageExporter.SaveEncoded(data, path);
                }).ConfigureAwait(true);
                if (!IsLoaded)
                    return false;
                if (_mode == CaptureMode.Free) DoClearScene();
                CloseForExport();
                return true;
            }
            return false;
        }
        catch (Exception ex) { MessageBox.Show("Kaydetme başarısız: " + ex.Message); return false; }
        finally { ExitExportLock(); }
    }

    private async Task<bool> StartUploadRenderedAsync(bool transparent)
    {
        var uploadedScene = _scene;
        if (uploadedScene == null || _exportBusy) return false;
        int uploadedVersion = uploadedScene.ContentVersion;

        byte[] bytes;
        string mime;
        EnterExportLock();
        try
        {
            using var bmp = RenderWithBackground(transparent);
            var upload = await Task.Run(() => ImageExporter.EncodeForUpload(bmp, preserveTransparency: transparent)).ConfigureAwait(true);
            if (!IsLoaded)
                return false;
            bytes = upload.Bytes;
            mime = upload.MimeType;
            CloseForExport();
        }
        catch (Exception ex) { MessageBox.Show("Yükleme başarısız: " + ex.Message, "ScreenForge", MessageBoxButton.OK, MessageBoxImage.Warning); return false; }
        finally { ExitExportLock(); }

        bool uploaded = await UploadBytesAsync(bytes, mime);
        if (uploaded && _mode == CaptureMode.Free && uploadedScene.ContentVersion == uploadedVersion)
            ClearSceneContents(uploadedScene);
        return uploaded;
    }

    private async Task<bool> UploadBytesAsync(byte[] bytes, string mime)
    {
        var toast = new UploadToastWindow();
        toast.Show();
        try
        {
            IUploadProvider provider = new LitterboxUploadProvider();
            var result = await provider.UploadAsync(bytes, mime, toast.ReportProgress);
            toast.ShowResult(result.Url);
            if (_settings.AutoCopyLinkAfterUpload)
            {
                try { Clipboard.SetText(result.Url); toast.SetCopied(); }
                catch (Exception ex)
                {
                    MessageBox.Show("Görüntü yüklendi ancak bağlantı panoya kopyalanamadı: " + ex.Message,
                        "ScreenForge", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            if (_settings.AutoCloseUploadWindow) toast.AutoCloseSoon();
            return true;
        }
        catch (Exception ex)
        {
            toast.Close();
            MessageBox.Show("Yükleme başarısız: " + ex.Message, "ScreenForge", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private async void FinishPendingFreeExport()
    {
        var action = _pendingFreeExportAction;
        bool transparent = _pendingFreeExportTransparent;
        _pendingFreeExportAction = null;
        _pendingFreeExportTransparent = false;
        if (action == null)
        {
            _pendingExportCrop = null;
            RestoreAfterSceneCropUi();
            return;
        }

        bool finished = action.Value switch
        {
            PendingFreeExportAction.Copy => await CopyRendered(transparent),
            PendingFreeExportAction.Save => await SaveRendered(transparent),
            PendingFreeExportAction.Upload => await StartUploadRenderedAsync(transparent),
            _ => false,
        };
        _pendingExportCrop = null;

        if (!finished && IsVisible)
        {
            RestoreAfterSceneCropUi();
            _canvas?.Focus();
        }
    }

    private static bool IsCropChoice(BackgroundChoice choice)
        => choice is BackgroundChoice.CropOpaque or BackgroundChoice.CropTransparent;

    private static bool IsTransparentChoice(BackgroundChoice choice)
        => choice is BackgroundChoice.Transparent or BackgroundChoice.CropTransparent;

    private async void DoCopy()
    {
        if (_scene == null || _canvas?.IsSceneCropping == true || _exportBusy) return;
        var choice = AskFreeExportChoice();
        if (choice == null) return;
        if (IsCropChoice(choice.Value))
        {
            BeginSceneCropUi(PendingFreeExportAction.Copy, IsTransparentChoice(choice.Value));
            return;
        }
        await CopyRendered(IsTransparentChoice(choice.Value));
    }

    private async void DoSave()
    {
        if (_scene == null || _canvas?.IsSceneCropping == true || _exportBusy) return;
        var choice = AskFreeExportChoice();
        if (choice == null) return;
        if (IsCropChoice(choice.Value))
        {
            BeginSceneCropUi(PendingFreeExportAction.Save, IsTransparentChoice(choice.Value));
            return;
        }
        await SaveRendered(IsTransparentChoice(choice.Value));
    }

    private async void DoUpload()
    {
        if (_scene == null || _canvas?.IsSceneCropping == true || _exportBusy) return;
        var choice = AskFreeExportChoice();
        if (choice == null) return;
        if (IsCropChoice(choice.Value))
        {
            BeginSceneCropUi(PendingFreeExportAction.Upload, IsTransparentChoice(choice.Value));
            return;
        }
        await StartUploadRenderedAsync(IsTransparentChoice(choice.Value));
    }

    // ===================== Klavye =====================
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

        // Çeviri sonucu açıkken: Esc kapat, Ctrl+C çevrilmiş RESMİ panoya al
        if (_translateViewOpen)
        {
            if (e.Key == Key.Escape)
            {
                CloseTranslateView();
                e.Handled = true;
                return;
            }
            if (ctrl && e.Key == Key.C)
            {
                CopyTranslatedImageToClipboard();
                e.Handled = true;
                return;
            }
            e.Handled = true;
            return;
        }

        // Inline metin düzenleme açıkken: kısayolları TextBox'a bırak (Esc PreviewKeyDown'da ele alınır).
        if (_textEditing) return;

        if (_canvas?.IsSceneCropping == true) { e.Handled = true; return; }

        if (_phase != Phase.Edit) return;

        if (ctrl && e.Key == Key.Z) { if (shift) _scene?.Redo(); else _scene?.Undo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Y) { _scene?.Redo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.C)
        {
            // Serbest: seçili öğe → öğe kopyala. Seçim yok → sessiz no-op (export = toolbar Kopyala).
            // Diğer modlar: her zaman export kopyala.
            if (_mode == CaptureMode.Free)
            {
                if (_canvas is { Selection.Count: > 0 })
                    CopySelectedItems();
                else
                    ShowToast("Kopyalamak için öğe seçin · dışa aktar: Kopyala");
            }
            else
                DoCopy();
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.D)
        {
            if (_canvas is { Selection.Count: > 0 })
                DuplicateSelectedItems();
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.S) { DoSave(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.V) { TryPasteImage(); e.Handled = true; return; }
        if (e.Key is Key.Delete or Key.Back) { _canvas?.DeleteSelected(); e.Handled = true; return; }

        // Yön tuşlarıyla seçili öğeleri kaydır. Ctrl = 1px ince ayar, normal = 10px.
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down && _canvas?.SelectedItem != null)
        {
            float step = ctrl ? 1f : shift ? 30f : 10f;
            float dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0f;
            float dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0f;
            _canvas.NudgeSelection(dx, dy);
            e.Handled = true;
            return;
        }

        if (_canvas == null) return;
        EditorTool? t = e.Key switch
        {
            Key.V => EditorTool.Select, Key.R => EditorTool.Rectangle, Key.O => EditorTool.Ellipse,
            Key.A => EditorTool.Arrow, Key.L => EditorTool.Line, Key.P => EditorTool.Pen,
            Key.H => EditorTool.Highlight, Key.T => EditorTool.Text, Key.S => EditorTool.Step,
            Key.B => EditorTool.Blur, _ => null,
        };
        if (t.HasValue) { _canvas.Tool = t.Value; e.Handled = true; }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_exportBusy && !_exportCloseAllowed)
            e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _toastCts?.Cancel();
        _toastCts?.Dispose();
        _toastCts = null;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        _reverseSearch?.Dispose();
        _reverseSearch = null;
        _lensClient?.Dispose();
        _lensClient = null;
        ScreenImage.Source = null;
        DetachSceneEvents(_scene);
        _settings.Save();
        base.OnClosed(e);
    }

}
