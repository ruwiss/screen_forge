using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ShapePath = System.Windows.Shapes.Path;
using ScreenForge.Settings;
using ScreenForge.Translate;

namespace ScreenForge.Windows;

/// <summary>Üst çubuk açılmadan bitmiş bir metin çevirisi.</summary>
public readonly record struct QuickTranslatePrepared(string Text, string SourceLang, string TargetLang);

public partial class QuickTranslateWindow : Window
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private readonly AppSettings _settings;
    private readonly DispatcherTimer _debounce;
    private readonly DispatcherTimer _copyReset;
    private CancellationTokenSource? _cts;
    private int _requestId;
    private string _lastCopied = "";
    private bool _closing;
    private bool _holdInput;

    /// <summary>Pencere gerçekten odağı alana kadar dışarı-tık kapatması beklemede kalır.</summary>
    private bool _canAutoClose;

    public QuickTranslateWindow(AppSettings settings, string? seedText = null, QuickTranslatePrepared? prepared = null)
    {
        _settings = settings;
        InitializeComponent();

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _ = TranslateNowAsync();
        };

        _copyReset = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _copyReset.Tick += (_, _) =>
        {
            _copyReset.Stop();
            ShowCopyGlyph(copied: false);
        };

        // Metin _debounce kurulduktan sonra yazılmalı; TextChanged zamanlayıcıya dokunuyor.
        if (prepared != null && !string.IsNullOrWhiteSpace(seedText))
        {
            SetInputWithoutTranslate(seedText);
            ShowPrepared(prepared.Value);
        }
        else if (!string.IsNullOrWhiteSpace(seedText))
            TxtInput.Text = seedText;

        Loaded += (_, _) =>
        {
            DarkTitleBar.Apply(this);
            PlaceOnCursorMonitor();
            ForceForeground();
            TxtInput.Focus();
            TxtInput.CaretIndex = TxtInput.Text.Length;
        };
        Activated += (_, _) => Dispatcher.BeginInvoke(
            () => _canAutoClose = true, DispatcherPriority.ApplicationIdle);
        Deactivated += OnDeactivated;
        Closing += (_, _) => _closing = true;
        Closed += (_, _) =>
        {
            _debounce.Stop();
            _copyReset.Stop();
            _cts?.Cancel();
        };
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (_closing || !_canAutoClose || !IsVisible)
            return;
        Close();
    }

    /// <summary>
    /// Başka bir uygulama önplandayken açıldığımızda odağı güvenle alır.
    /// </summary>
    /// <remarks>
    /// Windows önplan kilidi yüzünden düz <c>Activate()</c> sessizce başarısız olur;
    /// pencere arkada kalır ve kullanıcıya hiç açılmamış gibi görünür.
    /// </remarks>
    private void ForceForeground()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            uint foreignThread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
            uint ownThread = GetCurrentThreadId();
            bool attached = foreignThread != 0 && foreignThread != ownThread
                && AttachThreadInput(ownThread, foreignThread, true);

            Activate();
            SetForegroundWindow(hwnd);

            if (attached)
                AttachThreadInput(ownThread, foreignThread, false);
        }
        catch
        {
            Activate();
        }
    }

    public void FocusExisting()
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        ForceForeground();
        TxtInput.Focus();
        TxtInput.SelectAll();
    }

    /// <summary>Kısayolla yakalanan seçili metni kutuya yazar ve çeviriyi başlatır.</summary>
    public void UseIncomingText(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            TxtInput.Text = text;
            TxtInput.CaretIndex = TxtInput.Text.Length;
        }

        FocusExisting();
    }

    /// <summary>Çevirisi bitmiş metni kutuya ve sonuca yazar; yeniden istek atmaz.</summary>
    internal void ShowIncomingTranslation(string? text, QuickTranslatePrepared prepared)
    {
        if (!string.IsNullOrWhiteSpace(text))
            SetInputWithoutTranslate(text);
        ShowPrepared(prepared);
        FocusExisting();
    }

    /// <summary>Ana dil / çift dil kuralıyla çevirir. Pencere gerekmez.</summary>
    internal static async Task<QuickTranslatePrepared?> PrepareAsync(
        AppSettings settings, string text, CancellationToken cancellationToken = default)
    {
        text = text.Trim();
        if (text.Length == 0)
            return null;

        string native = string.IsNullOrWhiteSpace(settings.TranslateNativeLanguage)
            ? "en" : settings.TranslateNativeLanguage.Trim();
        string pair = string.IsNullOrWhiteSpace(settings.TranslatePairLanguage)
            ? TranslateLanguageDefaults.DefaultPair(native)
            : settings.TranslatePairLanguage.Trim();

        var client = new GoogleTextTranslateClient();
        var first = await client.TranslateAsync(text, native, cancellationToken).ConfigureAwait(false);
        if (first == null || cancellationToken.IsCancellationRequested)
            return null;

        TranslateResult shown = first.Value;
        string shownTarget = native;
        if (TranslateLanguageRouter.ShouldTranslateToPair(native, first.Value.SourceLang, text, first.Value.Text)
            && !string.Equals(pair, native, StringComparison.OrdinalIgnoreCase))
        {
            var second = await client.TranslateAsync(text, pair, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
                return null;
            if (second != null)
            {
                shown = second.Value;
                shownTarget = pair;
            }
        }

        return new QuickTranslatePrepared(shown.Text, shown.SourceLang, shownTarget);
    }

    private void PlaceOnCursorMonitor()
    {
        var screen = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Control.MousePosition);
        var dpi = VisualTreeHelper.GetDpi(this);
        double left = screen.WorkingArea.Left / dpi.DpiScaleX;
        double top = screen.WorkingArea.Top / dpi.DpiScaleY;
        double width = screen.WorkingArea.Width / dpi.DpiScaleX;
        double height = screen.WorkingArea.Height / dpi.DpiScaleY;
        MaxHeight = Math.Max(140, height * 0.85);
        ResultScroll.MaxHeight = Math.Max(72, height * 0.5);
        Left = left + (width - ActualWidth) / 2;
        Top = top;
    }

    private void OnOutsideClick(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
            Close();
    }

    private void OnChromeMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is TextBox)
            return;
        DragMove();
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.C && Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control
            && TxtResult.IsKeyboardFocusWithin)
        {
            CopyResult();
            e.Handled = true;
        }
    }

    private void OnInputTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        TxtPlaceholder.Visibility = string.IsNullOrWhiteSpace(TxtInput.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_holdInput)
            return;

        _debounce?.Stop();
        _cts?.Cancel();
        ShowCopyGlyph(copied: false);

        if (string.IsNullOrWhiteSpace(TxtInput.Text))
        {
            ResultHost.Visibility = Visibility.Collapsed;
            TxtResult.Text = "";
            TxtStatus.Text = "";
            return;
        }

        _debounce?.Start();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e) => CopyResult();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void CopyResult()
    {
        string text = TxtResult.Text;
        if (string.IsNullOrEmpty(text))
            return;
        try
        {
            Clipboard.SetText(text);
            _lastCopied = text;
            TxtStatus.Text = "";
            ShowCopyGlyph(copied: true);
            _copyReset.Stop();
            _copyReset.Start();
        }
        catch
        {
            TxtStatus.Text = "Kopyalanamadı";
        }
    }

    private void SetInputWithoutTranslate(string text)
    {
        _debounce.Stop();
        _cts?.Cancel();
        _requestId++;
        _holdInput = true;
        try
        {
            TxtInput.Text = text;
            TxtInput.CaretIndex = TxtInput.Text.Length;
        }
        finally
        {
            _holdInput = false;
        }
    }

    private void ShowPrepared(QuickTranslatePrepared prepared)
    {
        bool knownSrc = !string.IsNullOrWhiteSpace(prepared.SourceLang);
        LangBadge.Visibility = knownSrc ? Visibility.Visible : Visibility.Collapsed;
        if (knownSrc)
            TxtLangs.Text = $"{prepared.SourceLang} → {prepared.TargetLang}";
        TxtResult.Text = prepared.Text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
        TxtStatus.Text = "";
        ResultHost.Visibility = Visibility.Visible;
        ShowCopyGlyph(copied: prepared.Text == _lastCopied);
        BtnCopy.IsEnabled = true;
    }

    /// <summary>Kopyalama geri bildirimi metin yerine ikonla verilir.</summary>
    private void ShowCopyGlyph(bool copied)
    {
        if (BtnCopy?.Content is not ShapePath glyph)
            return;

        if (TryFindResource(copied ? "IconCheck" : "IconCopy") is Geometry data)
            glyph.Data = data;

        glyph.Stroke = copied && TryFindResource("AccentBrush") is Brush accent
            ? accent
            : new SolidColorBrush(Color.FromRgb(0xE8, 0xEC, 0xF2));
        BtnCopy.ToolTip = copied ? "Kopyalandı" : "Çeviriyi kopyala";
    }

    private async Task TranslateNowAsync()
    {
        string text = TxtInput.Text.Trim();
        if (text.Length == 0)
            return;

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        int id = ++_requestId;

        LangBadge.Visibility = Visibility.Collapsed;
        ResultHost.Visibility = Visibility.Visible;
        TxtStatus.Text = "Çevriliyor…";
        BtnCopy.IsEnabled = false;
        try
        {
            var prepared = await PrepareAsync(_settings, text, ct).ConfigureAwait(true);
            if (id != _requestId || ct.IsCancellationRequested || !IsVisible)
                return;

            if (prepared == null)
            {
                TxtResult.Text = "";
                TxtStatus.Text = "Çeviri başarısız";
                return;
            }

            ShowPrepared(prepared.Value);
        }
        catch (OperationCanceledException)
        {
            // Yeni yazım / kapanış.
        }
        catch
        {
            if (id != _requestId)
                return;
            TxtResult.Text = "";
            TxtStatus.Text = "Çeviri başarısız";
            BtnCopy.IsEnabled = false;
        }
    }
}
