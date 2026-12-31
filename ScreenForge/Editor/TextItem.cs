using System.Collections.Concurrent;
using SkiaSharp;
using ScreenForge.Settings;

namespace ScreenForge.Editor;

/// <summary>
/// Modern, düzenlenebilir metin öğesi. Lightshot'un düz metninden farklı olarak:
/// gölge, kontur (stroke) ve paddingli yuvarlatılmış şerit arka planı destekler.
/// Yazıldıktan sonra tekrar seçilip taşınabilir/düzenlenebilir.
/// </summary>
public sealed class TextItem : SceneItem
{
    public string Text { get; set; } = "";
    public string FontFamily { get; set; } = "Segoe UI";
    public float FontSize { get; set; } = 28f;
    public bool Bold { get; set; } = true;
    public bool Italic { get; set; }

    public bool Shadow { get; set; } = true;
    public int ShadowLevel { get; set; } = 1;   // 0=Hafif, 1=Normal, 2=Güçlü
    public bool StrokeText { get; set; }
    public SKColor StrokeTextColor { get; set; } = SKColors.Black;

    public bool Ribbon { get; set; } = true;
    public SKColor RibbonColor { get; set; } = new(0x1F, 0x24, 0x30, 0xCC);
    public float RibbonPadding { get; set; } = 8f;
    public float RibbonPaddingV { get; set; } = 4f;
    public float RibbonRadius { get; set; } = 8f;
    public TextAlignmentMode TextAlignment { get; set; } = TextAlignmentMode.Left;

    public override bool IsTextEditable => true;

    /// <summary>Sol-üst köşe (metin bu noktadan başlar). Bounds buradan hesaplanır.</summary>
    public SKPoint Position { get; set; }

    public override void Move(float dx, float dy)
    {
        Position = new SKPoint(Position.X + dx, Position.Y + dy);
        // Bounds bir sonraki Measure/Render'da güncellenir.
        base.Move(dx, dy);
    }

    private DrawCache? _draw;

    private static string[] SplitLines(string text)
    {
        var normalized = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        return normalized.Length == 0 ? new[] { "" } : normalized.Split('\n');
    }

    private bool DrawCacheMatches(DrawCache c) =>
        c.Family == (FontFamily ?? "")
        && c.SizeBits == BitConverter.SingleToInt32Bits(FontSize)
        && c.Bold == Bold
        && c.Italic == Italic
        && c.Text == (Text ?? "")
        && c.Fill == StrokeColor
        && c.OpacityBits == BitConverter.SingleToInt32Bits(Opacity)
        && c.Shadow == Shadow
        && c.ShadowLevel == ShadowLevel
        && c.StrokeText == StrokeText
        && c.StrokeTextColor == StrokeTextColor
        && c.Ribbon == Ribbon
        && c.RibbonColor == RibbonColor;

    private DrawCache EnsureDrawCache()
    {
        if (_draw != null && DrawCacheMatches(_draw))
            return _draw;
        _draw?.Dispose();
        _draw = DrawCache.Create(this);
        return _draw;
    }

    private void ApplyMeasuredBounds(DrawCache cache)
    {
        float padH = Ribbon ? RibbonPadding : 0;
        float padV = Ribbon ? RibbonPaddingV : 0;
        Bounds = new SKRect(
            Position.X - padH, Position.Y - padV,
            Position.X + cache.TextSize.Width + padH, Position.Y + cache.TextSize.Height + padV);
    }

    /// <summary>Metni ölçer ve Bounds'u günceller (Render öncesi de çağrılır).</summary>
    public SKSize Measure()
    {
        var cache = EnsureDrawCache();
        ApplyMeasuredBounds(cache);
        return cache.TextSize;
    }

    public override void Render(SKCanvas canvas)
    {
        var cache = EnsureDrawCache();
        ApplyMeasuredBounds(cache);
        canvas.Save();
        ApplyRotation(canvas);

        if (Ribbon && Text.Length > 0 && cache.RibbonPaint != null)
            canvas.DrawRoundRect(Bounds, RibbonRadius, RibbonRadius, cache.RibbonPaint);

        float baselineY = Position.Y - cache.Ascent;
        for (int i = 0; i < cache.Lines.Length; i++)
        {
            float y = baselineY + i * cache.LineHeight;
            float lineX = AlignedLineX(cache, i);
            DrawLine(canvas, cache.Lines[i], lineX, y, cache);
        }

        canvas.Restore();
    }

    private float AlignedLineX(DrawCache cache, int index)
    {
        if (TextAlignment == TextAlignmentMode.Left) return Position.X;
        float lineWidth = cache.Widths[index];
        float maxWidth = cache.TextSize.Width;
        return TextAlignment == TextAlignmentMode.Center
            ? Position.X + (maxWidth - lineWidth) / 2f
            : Position.X + maxWidth - lineWidth;
    }

    private static void DrawLine(SKCanvas canvas, string text, float x, float y, DrawCache cache)
    {
        if (text.Length == 0) return;

        if (cache.ShadowPaint != null)
            canvas.DrawText(text, x, y, SKTextAlign.Left, cache.Font, cache.ShadowPaint);

        if (cache.StrokePaint != null)
            canvas.DrawText(text, x, y, SKTextAlign.Left, cache.Font, cache.StrokePaint);

        canvas.DrawText(text, x, y, SKTextAlign.Left, cache.Font, cache.FillPaint);
    }

    public override bool HitTest(SKPoint p)
    {
        Measure();
        return base.HitTest(p);
    }

    public override bool IntersectsHitAabb(SKPoint p)
    {
        Measure();
        return base.IntersectsHitAabb(p);
    }

    /// <summary>Typeface, font, gölge filtresi ve boyalar. Anahtar: aile, punto, kalınlık, italik, metin, renk, opaklık.</summary>
    private sealed class DrawCache : IDisposable
    {
        private static readonly ConcurrentDictionary<(string Family, bool Bold, bool Italic), SKTypeface> TypefaceCache = new();

        private static SKTypeface GetOrCreateTypeface(string? family, bool bold, bool italic)
        {
            string keyFamily = family ?? "";
            return TypefaceCache.GetOrAdd((keyFamily, bold, italic), static key =>
            {
                var style = new SKFontStyle(
                    key.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal,
                    SKFontStyleWidth.Normal,
                    key.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
                return SKTypeface.FromFamilyName(key.Family, style) ?? SKTypeface.Default;
            });
        }

        public SKTypeface Typeface = null!;
        public SKFont Font = null!;
        public SKPaint? ShadowPaint;
        public SKPaint FillPaint = null!;
        public SKPaint? StrokePaint;
        public SKPaint? RibbonPaint;
        public string[] Lines = Array.Empty<string>();
        public float[] Widths = Array.Empty<float>();
        public float LineHeight;
        public float Ascent;
        public SKSize TextSize;

        public string Family = "";
        public int SizeBits;
        public bool Bold;
        public bool Italic;
        public string Text = "";
        public SKColor Fill;
        public int OpacityBits;
        public bool Shadow;
        public int ShadowLevel;
        public bool StrokeText;
        public SKColor StrokeTextColor;
        public bool Ribbon;
        public SKColor RibbonColor;

        public static DrawCache Create(TextItem item)
        {
            var typeface = GetOrCreateTypeface(item.FontFamily, item.Bold, item.Italic);
            var font = new SKFont(typeface, item.FontSize);

            var lines = SplitLines(item.Text);
            var widths = new float[lines.Length];
            float maxW = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                float w = font.MeasureText(lines[i].Length == 0 ? " " : lines[i]);
                widths[i] = w;
                if (w > maxW) maxW = w;
            }

            byte alpha = item.AlphaByte;
            var fill = new SKPaint { Style = SKPaintStyle.Fill, Color = item.StrokeColor.WithAlpha(alpha), IsAntialias = true };

            SKPaint? shadow = null;
            if (item.Shadow)
            {
                float dy, blur;
                byte shadowAlpha;
                switch (item.ShadowLevel)
                {
                    case 0: dy = 1; blur = 2; shadowAlpha = (byte)(100 * item.Opacity); break;
                    case 2: dy = 3; blur = 6; shadowAlpha = (byte)(220 * item.Opacity); break;
                    default: dy = 2; blur = 3; shadowAlpha = (byte)(160 * item.Opacity); break;
                }
                var ink = new SKColor(0, 0, 0, shadowAlpha);
                shadow = new SKPaint { Color = ink, IsAntialias = true };
                shadow.ImageFilter = SKImageFilter.CreateDropShadow(0, dy, blur, blur, ink);
            }

            SKPaint? stroke = null;
            if (item.StrokeText)
            {
                stroke = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = item.StrokeTextColor.WithAlpha(alpha),
                    StrokeWidth = Math.Max(2f, item.FontSize / 12f),
                    IsAntialias = true,
                    StrokeJoin = SKStrokeJoin.Round,
                };
            }

            SKPaint? ribbon = null;
            if (item.Ribbon)
            {
                ribbon = new SKPaint
                {
                    Style = SKPaintStyle.Fill,
                    Color = item.RibbonColor.WithAlpha((byte)(item.RibbonColor.Alpha * item.Opacity)),
                    IsAntialias = true,
                };
            }

            return new DrawCache
            {
                Typeface = typeface,
                Font = font,
                ShadowPaint = shadow,
                FillPaint = fill,
                StrokePaint = stroke,
                RibbonPaint = ribbon,
                Lines = lines,
                Widths = widths,
                LineHeight = font.Spacing,
                Ascent = font.Metrics.Ascent,
                TextSize = new SKSize(maxW, font.Spacing * lines.Length),
                Family = item.FontFamily ?? "",
                SizeBits = BitConverter.SingleToInt32Bits(item.FontSize),
                Bold = item.Bold,
                Italic = item.Italic,
                Text = item.Text ?? "",
                Fill = item.StrokeColor,
                OpacityBits = BitConverter.SingleToInt32Bits(item.Opacity),
                Shadow = item.Shadow,
                ShadowLevel = item.ShadowLevel,
                StrokeText = item.StrokeText,
                StrokeTextColor = item.StrokeTextColor,
                Ribbon = item.Ribbon,
                RibbonColor = item.RibbonColor,
            };
        }

        public void Dispose()
        {
            ShadowPaint?.Dispose();
            FillPaint?.Dispose();
            StrokePaint?.Dispose();
            RibbonPaint?.Dispose();
            Font?.Dispose();
        }
    }

    public override SceneItem Clone()
    {
        var c = new TextItem
        {
            Text = Text, FontFamily = FontFamily, FontSize = FontSize, Bold = Bold, Italic = Italic,
            Shadow = Shadow, ShadowLevel = ShadowLevel, StrokeText = StrokeText, StrokeTextColor = StrokeTextColor,
            Ribbon = Ribbon, RibbonColor = RibbonColor, RibbonPadding = RibbonPadding, RibbonPaddingV = RibbonPaddingV, RibbonRadius = RibbonRadius,
            Position = Position, TextAlignment = TextAlignment,
        };
        CopyBaseTo(c);
        return c;
    }

    public override void RestoreFrom(SceneItem other)
    {
        base.RestoreFrom(other);
        if (other is TextItem t)
        {
            Text = t.Text; FontFamily = t.FontFamily; FontSize = t.FontSize; Bold = t.Bold; Italic = t.Italic;
            Shadow = t.Shadow; ShadowLevel = t.ShadowLevel; StrokeText = t.StrokeText; StrokeTextColor = t.StrokeTextColor;
            Ribbon = t.Ribbon; RibbonColor = t.RibbonColor; RibbonPadding = t.RibbonPadding; RibbonPaddingV = t.RibbonPaddingV; RibbonRadius = t.RibbonRadius;
            Position = t.Position; TextAlignment = t.TextAlignment;
        }
    }
}
