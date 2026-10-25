using System.Buffers;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenForge.Gif.Editing;

/// <summary>
/// Kare küçük resimlerini kare kimliğine göre önbelleğe alır.
/// </summary>
/// <remarks>
/// Küçük resim, karenin tam boy kopyası tutulmadan üretilir. Aksi hâlde
/// 1080p zaman çizelgesi kare başı bir BitmapSource daha (~8 MB) tutardı.
/// <para>
/// <see cref="ConditionalWeakTable{TKey,TValue}"/> kullanıldığı için bir kare
/// artık kullanılmadığında küçük resmi de otomatik toplanır.
/// </para>
/// </remarks>
internal sealed class ThumbnailCache
{
    private readonly ConditionalWeakTable<EditorFrame, ImageSource> _cache = new();
    private readonly int _targetWidth;

    private int _width;
    private int _height;

    private ImageSource? _placeholder;

    public ThumbnailCache(int targetWidth = 76) => _targetWidth = Math.Max(8, targetWidth);

    /// <summary>Şerit dolmadan gösterilen ortak yer tutucu.</summary>
    public ImageSource Placeholder => _placeholder ??= CreatePlaceholder();

    /// <summary>
    /// Kare boyutu değiştiğinde önbellek geçersizdir; eski küçük resimler
    /// yeni en-boy oranını yansıtmaz.
    /// </summary>
    public void SetFrameSize(int width, int height)
    {
        if (_width == width && _height == height)
            return;

        _width = width;
        _height = height;
        _cache.Clear();
    }

    public bool TryGet(EditorFrame frame, out ImageSource? source)
        => _cache.TryGetValue(frame, out source);

    /// <summary>Verilen karenin küçük resmini döndürür; yoksa üretir.</summary>
    public ImageSource Get(EditorFrame frame)
    {
        if (_cache.TryGetValue(frame, out var cached))
            return cached;

        if (!TryScale(frame, _width, _height, out var bgra, out int dstW, out int dstH))
            return Placeholder;

        return Store(frame, bgra, dstW, dstH);
    }

    /// <summary>
    /// Küçük resmi UI dışında üretir. <see cref="EditorFrame.Pixels"/> önbelleğini doldurmaz.
    /// </summary>
    public bool TryScale(EditorFrame frame, int width, int height, out byte[] bgra, out int dstW, out int dstH)
    {
        bgra = Array.Empty<byte>();
        dstW = 0;
        dstH = 0;

        if (width <= 0 || height <= 0)
            return false;

        double scale = Math.Min(1.0, _targetWidth / (double)width);
        dstW = Math.Max(1, (int)Math.Round(width * scale));
        dstH = Math.Max(1, (int)Math.Round(height * scale));

        int raw = frame.RawLength;
        var rented = ArrayPool<byte>.Shared.Rent(raw);
        try
        {
            FrameStore.Decompress(frame.Packed, rented.AsSpan(0, raw));
            bgra = Downscale(rented, width, height, dstW, dstH);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Ölçeklenmiş BGRA'yı dondurulmuş kaynağa çevirip önbelleğe alır.</summary>
    public ImageSource Store(EditorFrame frame, byte[] bgra, int dstW, int dstH)
    {
        if (_cache.TryGetValue(frame, out var cached))
            return cached;

        var source = BitmapSource.Create(dstW, dstH, 96, 96, PixelFormats.Bgra32, null, bgra, dstW * 4);
        source.Freeze();

        if (!_cache.TryAdd(frame, source) && _cache.TryGetValue(frame, out var existing))
            return existing;

        return source;
    }

    public void Clear() => _cache.Clear();

    private static byte[] Downscale(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        for (int y = 0; y < dstH; y++)
        {
            int srcY = y * srcH / dstH;
            int srcRow = srcY * srcW;
            int dstRow = y * dstW;
            for (int x = 0; x < dstW; x++)
            {
                int si = (srcRow + x * srcW / dstW) * 4;
                int di = (dstRow + x) * 4;
                dst[di] = src[si];
                dst[di + 1] = src[si + 1];
                dst[di + 2] = src[si + 2];
                dst[di + 3] = src[si + 3];
            }
        }

        return dst;
    }

    private static ImageSource CreatePlaceholder()
    {
        var empty = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        empty.Freeze();
        return empty;
    }
}
