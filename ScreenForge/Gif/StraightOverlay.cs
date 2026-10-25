using System.Runtime.InteropServices;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;
using DrawingSmoothing = System.Drawing.Drawing2D.SmoothingMode;
using DrawingTextHint = System.Drawing.Text.TextRenderingHint;

namespace ScreenForge.Gif;

/// <summary>
/// Kaplamayı düz (önceden çarpılmamış) renkle opak zemine birleştirir.
/// </summary>
/// <remarks>
/// GDI+ <c>Format32bppArgb</c> üstüne yarı saydam çizip alfayı 255 yapmak
/// rengi koyulaştırır: bayt uzayındaki karışım, WPF önizlemesinin sRGB
/// karışımından koyudur. Çizim önce saydam tampona alınır; zeminle sRGB
/// kaynağın-üzerinde birleşir, sonra alfa 255 yazılır.
/// Alfa 0 piksel olduğu gibi kalır (GIF'te "değişmedi").
/// </remarks>
internal static class StraightOverlay
{
    // sRGB → lineer. İndeks renk baytıdır.
    private static readonly float[] ToLinearLut = BuildLinearLut();

    /// <summary>
    /// Kareyi kopyalayıp <paramref name="draw"/> ile kaplamayı düz renk olarak işler.
    /// </summary>
    public static byte[] Draw(byte[] bgra, int width, int height, Action<DrawingGraphics> draw)
    {
        var output = new byte[bgra.Length];
        Buffer.BlockCopy(bgra, 0, output, 0, bgra.Length);

        int layerBytes = width * height * 4;
        var layer = new byte[layerBytes];

        var handle = GCHandle.Alloc(layer, GCHandleType.Pinned);
        try
        {
            using var bitmap = new DrawingBitmap(width, height, width * 4,
                DrawingPixelFormat.Format32bppArgb, handle.AddrOfPinnedObject());
            using var graphics = DrawingGraphics.FromImage(bitmap);

            // ClearType saydam tamponda rengi siyaha gömer; düz alfa için gri ton kenar.
            graphics.SmoothingMode = DrawingSmoothing.AntiAlias;
            graphics.TextRenderingHint = DrawingTextHint.AntiAliasGridFit;
            draw(graphics);
        }
        finally
        {
            handle.Free();
        }

        Composite(output, layer);
        return output;
    }

    /// <summary>
    /// Düz kaynak rengini opak zemine sRGB ile birleştirir.
    /// <paramref name="sourceAlpha"/> 0 ise zemin döner; 255 ise kaynak.
    /// </summary>
    internal static byte Mix(byte source, byte backdrop, byte sourceAlpha)
    {
        if (sourceAlpha == 0)
            return backdrop;
        if (sourceAlpha == 255)
            return source;

        float t = sourceAlpha / 255f;
        float linear = ToLinearLut[source] * t + ToLinearLut[backdrop] * (1f - t);
        return FromLinear(linear);
    }

    /// <summary>
    /// <paramref name="overlay"/> düz BGRA'dır. Alfa 0 piksel zemini değiştirmez.
    /// Kaplanan pikselin alfası 255 olur; renk sRGB birleşimidir.
    /// </summary>
    private static void Composite(byte[] destination, byte[] overlay)
    {
        int length = Math.Min(destination.Length, overlay.Length);

        for (int i = 0; i + 3 < length; i += 4)
        {
            byte sourceAlpha = overlay[i + 3];
            if (sourceAlpha == 0)
                continue;

            destination[i] = Mix(overlay[i], destination[i], sourceAlpha);
            destination[i + 1] = Mix(overlay[i + 1], destination[i + 1], sourceAlpha);
            destination[i + 2] = Mix(overlay[i + 2], destination[i + 2], sourceAlpha);
            destination[i + 3] = 255;
        }
    }

    private static float[] BuildLinearLut()
    {
        var table = new float[256];
        for (int i = 0; i < table.Length; i++)
        {
            float s = i / 255f;
            table[i] = s <= 0.04045f
                ? s / 12.92f
                : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }

        return table;
    }

    private static byte FromLinear(float linear)
    {
        if (linear <= 0f)
            return 0;
        if (linear >= 1f)
            return 255;

        float s = linear <= 0.0031308f
            ? linear * 12.92f
            : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;

        return (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
    }
}
