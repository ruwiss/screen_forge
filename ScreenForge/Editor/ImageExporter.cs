using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using SkiaSharp;
using ScreenForge.Settings;

namespace ScreenForge.Editor;

/// <summary>Sahneyi kodlar (PNG/JPEG/WebP), panoya kopyalar ve dosyaya kaydeder.</summary>
public static class ImageExporter
{
    // Litterbox geçici yükleme sınırı: 1 GB.
    public const long UploadMaxBytes = ScreenForge.Upload.LitterboxUploadProvider.MaxBytes;

    public static SKData Encode(SKBitmap bmp, ImageFormat format, int quality)
    {
        var (skFormat, q) = format switch
        {
            ImageFormat.Jpeg => (SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 1, 100)),
            ImageFormat.Webp => (SKEncodedImageFormat.Webp, Math.Clamp(quality, 1, 100)),
            _ => (SKEncodedImageFormat.Png, 100),
        };

        // JPEG saydamlığı desteklemez → beyaz zemine düzleştir.
        // Pixmap encode, SKImage.FromBitmap'in tam kare kopyasını atlar.
        if (skFormat == SKEncodedImageFormat.Jpeg)
        {
            using var flat = FlattenOnWhite(bmp);
            return flat.Encode(skFormat, q);
        }

        return bmp.Encode(skFormat, q);
    }

    /// <summary>UI iş parçacığına bağlı değil. JPEG beyaz zemine düzleşir.</summary>
    internal static byte[] EncodeToBytes(SKBitmap bmp, ImageFormat format, int quality)
    {
        using var data = Encode(bmp, format, quality)
            ?? throw new InvalidOperationException("Görüntü kodlanamadı.");
        return data.ToArray();
    }

    private static SKBitmap FlattenOnWhite(SKBitmap bmp)
    {
        var flat = new SKBitmap(bmp.Width, bmp.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        try
        {
            using var c = new SKCanvas(flat);
            c.Clear(SKColors.White);
            c.DrawBitmap(bmp, 0, 0);
            return flat;
        }
        catch
        {
            flat.Dispose();
            throw;
        }
    }

    public static string Extension(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => "jpg",
        ImageFormat.Webp => "webp",
        _ => "png",
    };

    public static string MimeType(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => "image/jpeg",
        ImageFormat.Webp => "image/webp",
        _ => "image/png",
    };

    public static (byte[] Bytes, string MimeType) EncodeForUpload(SKBitmap bmp, bool preserveTransparency = false)
    {
        using var pngData = Encode(bmp, ImageFormat.Png, 100);
        var pngBytes = pngData.ToArray();
        if (pngBytes.Length <= UploadMaxBytes)
            return (pngBytes, MimeType(ImageFormat.Png));

        if (preserveTransparency)
            throw new InvalidOperationException("Saydam PNG 1 GB sınırını aşıyor. Daha küçük alan seçin veya arkaplanlı yükleyin.");

        foreach (int quality in new[] { 92, 85, 78, 70, 62, 54 })
        {
            using var jpegData = Encode(bmp, ImageFormat.Jpeg, quality);
            var jpegBytes = jpegData.ToArray();
            if (jpegBytes.Length <= UploadMaxBytes)
                return (jpegBytes, MimeType(ImageFormat.Jpeg));
        }

        throw new InvalidOperationException("Yükleme için görüntü 1 GB sınırını aşıyor. Daha küçük alan seçin veya kırparak yükleyin.");
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint GlobalSize(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalFree(nint hMem);

    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint CF_DIBV5 = 17;
    private const int DibV5HeaderSize = 124;

    /// <summary>
    /// PNG encode + DIB unpremultiply. UI'dan bağımsız; <see cref="ClipboardPayload.Publish"/> STA/UI'da kalır.
    /// Formatlar: CF_DIBV5 (düz alfa), PNG, image/png.
    /// </summary>
    internal static ClipboardPayload PrepareClipboardPayload(SKBitmap bmp)
    {
        ArgumentNullException.ThrowIfNull(bmp);
        nint dib = 0, png = 0, imagePng = 0;
        try
        {
            dib = AllocDibV5(bmp);
            var pngBytes = EncodeToBytes(bmp, ImageFormat.Png, 100);
            png = AllocMoveable(pngBytes);
            imagePng = AllocMoveable(pngBytes);
            if (dib == 0 || png == 0 || imagePng == 0)
                throw new InvalidOperationException("Pano belleği ayrılamadı.");

            var payload = new ClipboardPayload(dib, png, imagePng);
            dib = png = imagePng = 0;
            return payload;
        }
        finally
        {
            FreeHandle(dib);
            FreeHandle(png);
            FreeHandle(imagePng);
        }
    }

    /// <summary>Win32 clipboard ile CF_DIBV5 (düz alfa) + PNG / image/png koyar.</summary>
    public static void CopyToClipboard(SKBitmap bmp)
    {
        using var payload = PrepareClipboardPayload(bmp);
        payload.Publish();
    }

    /// <summary>Hazır HGLOBAL'ler. Publish edilmezse Dispose serbest bırakır.</summary>
    internal sealed class ClipboardPayload : IDisposable
    {
        private nint _dib;
        private nint _png;
        private nint _imagePng;
        private bool _published;

        internal ClipboardPayload(nint dib, nint png, nint imagePng)
        {
            _dib = dib;
            _png = png;
            _imagePng = imagePng;
        }

        /// <summary>OpenClipboard / SetClipboardData. Yalnızca STA veya UI iş parçacığı.</summary>
        public void Publish(nint ownerHwnd = 0)
        {
            if (_published) return;
            if (!OpenClipboard(ownerHwnd))
                throw new InvalidOperationException("Pano açılamadı.");
            int written = 0;
            try
            {
                if (!EmptyClipboard())
                    throw new InvalidOperationException("Pano temizlenemedi.");
                if (Give(CF_DIBV5, ref _dib)) written++;
                uint pngFmt = RegisterClipboardFormatW("PNG");
                if (pngFmt != 0 && Give(pngFmt, ref _png)) written++;
                uint mimeFmt = RegisterClipboardFormatW("image/png");
                if (mimeFmt != 0 && Give(mimeFmt, ref _imagePng)) written++;
                if (written == 0)
                    throw new InvalidOperationException("Görüntü panoya yazılamadı.");
                _published = true;
            }
            finally
            {
                CloseClipboard();
            }
        }

        public void Dispose()
        {
            FreeHandle(_dib);
            FreeHandle(_png);
            FreeHandle(_imagePng);
            _dib = _png = _imagePng = 0;
        }

        private static bool Give(uint format, ref nint handle)
        {
            if (handle == nint.Zero || format == 0) return false;
            if (SetClipboardData(format, handle) == nint.Zero)
                return false;
            handle = nint.Zero;
            return true;
        }
    }

    /// <summary>
    /// Panodan ham PNG baytlarını kopyalar ve pano kilidini hemen bırakır (decode pano açıkken yapılmaz).
    /// </summary>
    private static byte[]? TryReadClipboardPngBytes()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (OpenClipboard(nint.Zero))
            {
                try
                {
                    foreach (string name in new[] { "PNG", "image/png" })
                    {
                        uint fmt = RegisterClipboardFormatW(name);
                        if (fmt == 0) continue;
                        var hMem = GetClipboardData(fmt);
                        if (hMem == nint.Zero) continue;
                        nuint size = GlobalSize(hMem);
                        if (size == 0 || size > 64 * 1024 * 1024) continue;
                        var ptr = GlobalLock(hMem);
                        if (ptr == nint.Zero) continue;
                        try
                        {
                            var bytes = new byte[(int)size];
                            Marshal.Copy(ptr, bytes, 0, bytes.Length);
                            return bytes;
                        }
                        finally
                        {
                            GlobalUnlock(hMem);
                        }
                    }
                    return null;
                }
                finally
                {
                    CloseClipboard();
                }
            }
            if (attempt < 2)
                Thread.Sleep(15);
        }
        return null;
    }

    /// <summary>
    /// Panodan görüntü okur; PNG (alfa) tercih edilir. Pano kilidi bırakıldıktan sonra çözülür.
    /// </summary>
    public static SKBitmap? TryGetClipboardBitmap()
    {
        var bytes = TryReadClipboardPngBytes();
        if (bytes == null)
            return null;
        var decoded = SKBitmap.Decode(bytes);
        return decoded != null ? EnsurePremulBgra(decoded) : null;
    }

    /// <summary>
    /// Panodan görüntüyü (PNG veya DIB/WPF BitmapSource) zaman aşımı sınırlı ayrı STA
    /// iş parçacığında okur ve çözer; UI iş parçacığını asla dondurmaz.
    /// </summary>
    public static Task<SKBitmap?> TryGetClipboardBitmapAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        return SafeClipboard.RunWithTimeoutAsync(() =>
        {
            var png = TryGetClipboardBitmap();
            if (png != null)
                return png;

            if (!System.Windows.Clipboard.ContainsImage())
                return null;
            var src = System.Windows.Clipboard.GetImage();
            return src != null ? BitmapSourceToPremulSk(src) : null;
        }, timeout, ct);
    }

    internal static SKBitmap? BitmapSourceToPremulSk(BitmapSource src)
    {
        try
        {
            var conv = new FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Pbgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
            if (w <= 0 || h <= 0) return null;
            var buf = new byte[stride * h];
            conv.CopyPixels(buf, stride, 0);
            var sk = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            Marshal.Copy(buf, 0, sk.GetPixels(), buf.Length);
            return sk;
        }
        catch { return null; }
    }

    /// <summary>
    /// Panodan çözülen Unpremul/farklı formatlı bitmap'i tuvalin yerel BGRA8888 Premul biçimine
    /// tek seferde çevirir; her çizim karesinde CPU alpha dönüşümünü önler.
    /// </summary>
    internal static SKBitmap EnsurePremulBgra(SKBitmap source)
    {
        if (source.ColorType == SKColorType.Bgra8888
            && (source.AlphaType == SKAlphaType.Premul || source.AlphaType == SKAlphaType.Opaque))
            return source;

        var info = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var converted = new SKBitmap(info);
        using (var canvas = new SKCanvas(converted))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(source, 0, 0);
        }
        source.Dispose();
        return converted;
    }

    internal static int DibV5ByteCount(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        long size = (long)DibV5HeaderSize + (long)width * height * 4L;
        if (size > int.MaxValue)
            throw new InvalidOperationException("Görüntü pano için çok büyük.");
        return (int)size;
    }

    /// <summary>BITMAPV5HEADER + bottom-up düz BGRA. UI'dan bağımsız.</summary>
    internal static void WriteDibV5(SKBitmap bmp, Span<byte> dest)
    {
        int w = bmp.Width, h = bmp.Height;
        int size = DibV5ByteCount(w, h);
        if (dest.Length < size)
            throw new ArgumentException("DIB tamponu kısa.", nameof(dest));

        int pixelSize = size - DibV5HeaderSize;
        var span = dest.Slice(0, size);
        span.Clear();
        using var writer = new MemoryStream(DibV5HeaderSize);
        using var bw = new BinaryWriter(writer);

        bw.Write(DibV5HeaderSize); // bV5Size
        bw.Write(w);                // bV5Width
        bw.Write(h);                // bV5Height (positive = bottom-up)
        bw.Write((short)1);         // bV5Planes
        bw.Write((short)32);        // bV5BitCount
        bw.Write(3);                // bV5Compression = BI_BITFIELDS
        bw.Write(pixelSize);        // bV5SizeImage
        bw.Write(0);                // bV5XPelsPerMeter
        bw.Write(0);                // bV5YPelsPerMeter
        bw.Write(0);                // bV5ClrUsed
        bw.Write(0);                // bV5ClrImportant
        bw.Write(0x00FF0000);       // bV5RedMask
        bw.Write(0x0000FF00);       // bV5GreenMask
        bw.Write(0x000000FF);       // bV5BlueMask
        bw.Write(unchecked((int)0xFF000000)); // bV5AlphaMask
        bw.Write(0x73524742);       // bV5CSType = "sRGB"
        bw.Write(new byte[36]);     // bV5Endpoints (CIEXYZTRIPLE)
        bw.Write(0);                // bV5GammaRed
        bw.Write(0);                // bV5GammaGreen
        bw.Write(0);               // bV5GammaBlue
        bw.Write(0);                // bV5Intent = LCS_GM_IMAGES
        bw.Write(0);                // bV5ProfileData
        bw.Write(0);               // bV5ProfileSize
        bw.Write(0);                // bV5Reserved

        writer.ToArray().CopyTo(span);

        // Pixel data — bottom-up + düz (unpremultiplied) alfa.
        // Premul DIBV5 birçok uygulamada şeffaf bölgeyi beyaz/siyah gösterir.
        CopyUnpremultipliedBgraBottomUp(bmp, span.Slice(DibV5HeaderSize));
    }

    private static unsafe nint AllocDibV5(SKBitmap bmp)
    {
        int size = DibV5ByteCount(bmp.Width, bmp.Height);
        var hMem = GlobalAlloc(GMEM_MOVEABLE, (nuint)size);
        if (hMem == nint.Zero) return 0;
        var ptr = GlobalLock(hMem);
        if (ptr == nint.Zero)
        {
            GlobalFree(hMem);
            return 0;
        }

        try
        {
            WriteDibV5(bmp, new Span<byte>((void*)ptr, size));
        }
        catch
        {
            GlobalUnlock(hMem);
            GlobalFree(hMem);
            throw;
        }

        GlobalUnlock(hMem);
        return hMem;
    }

    private static unsafe nint AllocMoveable(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return 0;
        var hMem = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes.Length);
        if (hMem == nint.Zero) return 0;
        var ptr = GlobalLock(hMem);
        if (ptr == nint.Zero)
        {
            GlobalFree(hMem);
            return 0;
        }

        try
        {
            bytes.CopyTo(new Span<byte>((void*)ptr, bytes.Length));
        }
        finally
        {
            GlobalUnlock(hMem);
        }

        return hMem;
    }

    private static void FreeHandle(nint handle)
    {
        if (handle != nint.Zero)
            GlobalFree(handle);
    }

    /// <summary>Premul BGRA → düz BGRA, satırlar alttan üste (DIB).</summary>
    internal static void CopyUnpremultipliedBgraBottomUp(SKBitmap bmp, Span<byte> dest)
    {
        int w = bmp.Width, h = bmp.Height;
        int stride = w * 4;
        var src = bmp.GetPixelSpan();
        var srcBytes = MemoryMarshal.AsBytes(src);
        for (int y = 0; y < h; y++)
        {
            var srcRow = srcBytes.Slice((h - 1 - y) * stride, stride);
            var dstRow = dest.Slice(y * stride, stride);
            UnpremultiplyBgraRow(srcRow, dstRow);
        }
    }

    internal static void UnpremultiplyBgraRow(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (int i = 0; i < src.Length; i += 4)
        {
            byte b = src[i], g = src[i + 1], r = src[i + 2], a = src[i + 3];
            if (a is 0 or 255)
            {
                dst[i] = b;
                dst[i + 1] = g;
                dst[i + 2] = r;
                dst[i + 3] = a;
                continue;
            }

            dst[i] = (byte)Math.Min(255, (b * 255 + a / 2) / a);
            dst[i + 1] = (byte)Math.Min(255, (g * 255 + a / 2) / a);
            dst[i + 2] = (byte)Math.Min(255, (r * 255 + a / 2) / a);
            dst[i + 3] = a;
        }
    }

    /// <summary>Dosyaya kaydeder, tam yolu döner.</summary>
    public static string SaveToFile(SKBitmap bmp, string directory, ImageFormat format, int quality)
    {
        Directory.CreateDirectory(directory);
        string name = $"ScreenForge_{DateTime.Now:yyyyMMdd_HHmmss}.{Extension(format)}";
        string path = Path.Combine(directory, name);
        using var data = Encode(bmp, format, quality);
        SaveEncoded(data, path);
        return path;
    }

    internal static void SaveEncoded(SKData data, string path)
    {
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    /// <summary>Sahneyi kodlanmış byte dizisine çevirir (yükleme için).</summary>
    public static byte[] EncodeScene(Scene scene, ImageFormat format, int quality)
    {
        using var bmp = SceneRenderer.RenderToBitmap(scene);
        using var data = Encode(bmp, format, quality);
        return data.ToArray();
    }
}
