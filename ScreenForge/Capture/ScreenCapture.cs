using System.Drawing;
using System.Numerics;
using SkiaSharp;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace ScreenForge.Capture;

/// <summary>
/// Ham ekran yakalama. Tüm monitörleri kapsayan "sanal ekran"ı fiziksel piksellerde
/// BitBlt ile alır. Süreç PerMonitorV2 DPI farkında olduğundan Win32 metrikleri
/// fiziksel pikseldir.
/// </summary>
public static class ScreenCapture
{
    // ---- Win32 ----
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindowDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int x, int y, int w, int h, IntPtr hdcSrc, int x1, int y1, int rop);

    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();

    // BI_RGB, 32 bit. Renk tablosu yok, diğer BITMAPINFOHEADER alanları sıfır.
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public ushort Planes, BitCount;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO pci);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyHeight, int istepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);
    private const int DI_NORMAL = 0x0003;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int SRCCOPY = 0x00CC0020;
    private const int CURSOR_SHOWING = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT ptScreenPos; }
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO { public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }

    /// <summary>Sanal ekranın fiziksel piksel sınırları (tüm monitörler birleşik).</summary>
    public static Rectangle VirtualScreenBounds => new(
        GetSystemMetrics(SM_XVIRTUALSCREEN),
        GetSystemMetrics(SM_YVIRTUALSCREEN),
        GetSystemMetrics(SM_CXVIRTUALSCREEN),
        GetSystemMetrics(SM_CYVIRTUALSCREEN));

    // Aynı görüntü hem seçim arka planı hem de düzenleyicinin piksel kaynağı.
    public static BitmapSource CaptureVirtualScreen(Rectangle bounds, bool includeCursor)
    {
        int stride = checked(bounds.Width * 4);
        int bytes = checked(stride * bounds.Height);
        var info = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(), Width = bounds.Width,
            Height = -bounds.Height, // ilk satır üstte
            Planes = 1, BitCount = 32,
        };
        var desktop = GetDesktopWindow();
        var source = GetWindowDC(desktop);
        IntPtr dc = IntPtr.Zero, bitmap = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            if (source == IntPtr.Zero || (dc = CreateCompatibleDC(source)) == IntPtr.Zero)
                throw new InvalidOperationException("Ekran okunamadı.");
            bitmap = CreateDIBSection(source, ref info, 0, out var pixels, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || (previous = SelectObject(dc, bitmap)) == IntPtr.Zero)
                throw new InvalidOperationException("Ekran görüntüsü için bellek ayrılamadı.");
            if (!BitBlt(dc, 0, 0, bounds.Width, bounds.Height, source, bounds.X, bounds.Y, SRCCOPY))
                throw new InvalidOperationException("Ekran görüntüsü alınamadı.");
            if (includeCursor) DrawCursor(dc, bounds);
            GdiFlush();
            MakeOpaque(pixels, bytes / 4);
            var image = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32, null, pixels, bytes, stride);
            image.Freeze();
            return image;
        }
        finally
        {
            if (previous != IntPtr.Zero) SelectObject(dc, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (dc != IntPtr.Zero) DeleteDC(dc);
            if (source != IntPtr.Zero) ReleaseDC(desktop, source);
        }
    }

    // GDI'nin kullanılmayan dördüncü baytı monitöre ve imlece göre değişebilir.
    private static unsafe void MakeOpaque(IntPtr address, int count)
    {
        var pixels = new Span<uint>((void*)address, count);
        var blocks = MemoryMarshal.Cast<uint, Vector<uint>>(pixels);
        var alpha = new Vector<uint>(0xFF000000);
        for (int i = 0; i < blocks.Length; i++) blocks[i] |= alpha;
        for (int i = blocks.Length * Vector<uint>.Count; i < count; i++) pixels[i] |= 0xFF000000;
    }

    internal static bool TryGetCursorPosition(out int x, out int y)
    {
        x = y = 0;
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.flags != CURSOR_SHOWING)
            return false;
        x = ci.ptScreenPos.x;
        y = ci.ptScreenPos.y;
        return true;
    }

    internal static void DrawCursor(Graphics g, Rectangle bounds)
    {
        var hdc = g.GetHdc();
        try { DrawCursor(hdc, bounds); }
        finally { g.ReleaseHdc(hdc); }
    }

    private static void DrawCursor(IntPtr hdc, Rectangle bounds)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.flags != CURSOR_SHOWING) return;

        IntPtr hIcon = CopyIcon(ci.hCursor);
        if (hIcon == IntPtr.Zero) return;
        try
        {
            if (!GetIconInfo(hIcon, out var icon)) return;
            int x = ci.ptScreenPos.x - bounds.X - icon.xHotspot;
            int y = ci.ptScreenPos.y - bounds.Y - icon.yHotspot;
            if (icon.hbmColor != IntPtr.Zero) DeleteObject(icon.hbmColor);
            if (icon.hbmMask != IntPtr.Zero) DeleteObject(icon.hbmMask);

            DrawIconEx(hdc, x, y, hIcon, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
        }
        catch { /* imleç çizilemezse yut */ }
        finally { DestroyIcon(hIcon); }
    }

    /// <summary>Seçilen pikselleri ara bitmap oluşturmadan Skia tuvaline aktarır.</summary>
    public static SKBitmap Crop(BitmapSource source, Rectangle region)
    {
        region.Intersect(new Rectangle(0, 0, source.PixelWidth, source.PixelHeight));
        // Monitör sınırında yuvarlama boş bir kesişim üretebilir.
        if (region.Width <= 0 || region.Height <= 0)
            region = new Rectangle(0, 0, 1, 1);
        var result = new SKBitmap(region.Width, region.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        try
        {
            source.CopyPixels(new System.Windows.Int32Rect(region.X, region.Y, region.Width, region.Height),
                result.GetPixels(), result.ByteCount, result.RowBytes);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
