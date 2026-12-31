using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ScreenForge.Windows;

/// <summary>
/// Pencereyi başka bir uygulamanın iş parçacığına bağlanmadan (AttachThreadInput yok)
/// güvenli şekilde öne getirir. Yanıt vermeyen bir pencere yüzünden UI donmasını önler.
/// </summary>
internal static class WindowFocusHelper
{
    private const uint SwpNomove = 0x0002;
    private const uint SwpNosize = 0x0001;
    private const uint SwpShowwindow = 0x0040;
    private const int SwRestore = 9;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNoTopmost = new(-2);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    /// <summary>
    /// Pencereyi öne getirip odaklar. Hiçbir yabancı pencere iş parçacığına bağlanmaz.
    /// </summary>
    public static void TryBringToFront(Window window, bool keepTopmost = false)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                if (IsIconic(hwnd))
                    ShowWindow(hwnd, SwRestore);

                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);

                if (GetForegroundWindow() != hwnd)
                {
                    bool wasTopmost = window.Topmost;
                    SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNomove | SwpNosize | SwpShowwindow);
                    SetForegroundWindow(hwnd);
                    if (!keepTopmost && !wasTopmost)
                        SetWindowPos(hwnd, HwndNoTopmost, 0, 0, 0, 0, SwpNomove | SwpNosize | SwpShowwindow);
                }
            }

            window.Activate();
            window.Focus();
        }
        catch
        {
            try { window.Activate(); } catch { }
        }
    }
}
