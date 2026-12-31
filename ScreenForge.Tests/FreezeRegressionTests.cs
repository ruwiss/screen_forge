using System.IO;
using System.Windows;
using ScreenForge.Editor;
using ScreenForge.Settings;
using ScreenForge.Translate;
using ScreenForge.Windows;
using SkiaSharp;

namespace ScreenForge.Tests;

[Collection("WPF")]
public sealed class FreezeRegressionTests
{
    [Fact]
    public void VisualTranslate_UserDataFolder_IsUnderLocalAppData()
    {
        string folder = GoogleTranslateVisualClient.GetUserDataFolder();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.StartsWith(localAppData, folder, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("ScreenForge", "WebView2Cache"), folder, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VisualTranslate_DisposeWithoutInit_IsSafeAndIdempotent()
    {
        var client = new GoogleTranslateVisualClient();
        await client.DisposeAsync();
        await client.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            client.WarmupAsync("tr", null, CancellationToken.None));
    }

    [Fact]
    public void Scene_DisposeBackground_ClearsAndIsIdempotent()
    {
        var scene = new Scene
        {
            Background = new SKBitmap(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul),
        };
        Assert.NotNull(scene.GetBackgroundImage());

        scene.DisposeBackground();
        Assert.Null(scene.Background);
        Assert.Null(scene.GetBackgroundImage());

        scene.DisposeBackground();
    }

    [Fact]
    public void WindowFocusHelper_TryBringToFront_DoesNotThrowOnWpfWindow()
    {
        WpfRunner.Run(() =>
        {
            var win = new QuickTranslateWindow(new AppSettings());
            Assert.True(win.Topmost);
            WindowFocusHelper.TryBringToFront(win, keepTopmost: true);
            win.Close();
        });
    }

    [Fact]
    public void ImageItem_CloneForSnapshot_SharesImmutableBitmapWithoutPixelCopy()
    {
        using var bmp = new SKBitmap(64, 48, SKColorType.Bgra8888, SKAlphaType.Premul);
        var orig = new ImageItem
        {
            Bitmap = bmp,
            Bounds = new SKRect(10, 20, 74, 68),
            CropRect = new SKRect(0, 0, 32, 24),
        };

        var snap = Assert.IsType<ImageItem>(orig.CloneForSnapshot());
        Assert.Same(orig.Bitmap, snap.Bitmap);
        Assert.Equal(orig.Bounds, snap.Bounds);
        Assert.Equal(orig.CropRect, snap.CropRect);
    }

    [Fact]
    public void EnsurePremulBgra_ConvertsUnpremulBitmapToPremul()
    {
        var unpremul = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using var normalized = ImageExporter.EnsurePremulBgra(unpremul);

        Assert.Equal(SKColorType.Bgra8888, normalized.ColorType);
        Assert.Equal(SKAlphaType.Premul, normalized.AlphaType);
        Assert.Equal(16, normalized.Width);
        Assert.Equal(16, normalized.Height);
    }

    [Fact]
    public void ComputePastedImageRect_KeepsLargeImageInsideActiveMonitor()
    {
        // İki monitörlü düzende sağdaki 1920x1080 aktif monitör (1920..3840).
        var activeMonitor = new SKRect(1920, 0, 3840, 1080);
        // İmleç iki monitör arasındaki sınıra yakın olsa bile resim aktif monitör içinde kalmalı.
        var rect = CaptureOverlayWindow.ComputePastedImageRect(
            imgW: 3840,
            imgH: 2160,
            activeArea: activeMonitor,
            anchor: new SKPoint(1930, 540));

        Assert.True(rect.Left >= activeMonitor.Left);
        Assert.True(rect.Right <= activeMonitor.Right);
        Assert.True(rect.Top >= activeMonitor.Top);
        Assert.True(rect.Bottom <= activeMonitor.Bottom);
        Assert.True(rect.Width <= activeMonitor.Width * 0.65f + 0.5f);
        Assert.True(rect.Height <= activeMonitor.Height * 0.65f + 0.5f);
    }

    [Fact]
    public void FreehandAndHighlight_IncrementalBoundsMatchFullRecalc()
    {
        var pen = new FreehandItem { StrokeWidth = 4f };
        pen.AddPoint(new SKPoint(10, 20));
        pen.AddPoint(new SKPoint(50, 80));
        pen.AddPoint(new SKPoint(5, 100));
        Assert.Equal(new SKRect(5, 20, 50, 100), pen.Bounds);

        var hl = new HighlightItem { StrokeWidth = 6f };
        hl.AddPoint(new SKPoint(100, 100));
        hl.AddPoint(new SKPoint(140, 120));
        hl.AddPoint(new SKPoint(90, 150));
        float pad = 12f;
        Assert.Equal(new SKRect(90 - pad, 100 - pad, 140 + pad, 150 + pad), hl.Bounds);
    }

    [Fact]
    public async Task SafeClipboard_RunWithTimeout_ReturnsDefaultWhenStaBlocked()
    {
        using var gate = new ManualResetEventSlim(false);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? result = await SafeClipboard.RunWithTimeoutAsync<string>(() =>
        {
            gate.Wait(TimeSpan.FromSeconds(5));
            return "late";
        }, TimeSpan.FromMilliseconds(80));
        sw.Stop();
        gate.Set();

        Assert.Null(result);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Timeout took too long: {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void ClampOutOfBoundsItems_PullsLargeMonitorItemIntoSmallerMonitor()
    {
        var scene = new Scene { CanvasSize = new SKSize(1920, 1080) };
        var item = new RectItem { Bounds = new SKRect(1500, 900, 1700, 1000) };
        scene.Items.Add(item);

        bool moved = CaptureOverlayWindow.ClampOutOfBoundsItems(scene, new SKSize(1280, 720));

        Assert.True(moved);
        Assert.True(item.Bounds.Right <= 1280);
        Assert.True(item.Bounds.Bottom <= 720);
        Assert.True(item.Bounds.Left >= 0);
        Assert.True(item.Bounds.Top >= 0);
    }

    [Fact]
    public void ClearSceneContents_ClearsItemsAndHistory()
    {
        var scene = new Scene { CanvasSize = new SKSize(1280, 720) };
        scene.Apply(new AddItemAction(new RectItem { Bounds = new SKRect(10, 10, 50, 50) }));
        Assert.Single(scene.Items);
        Assert.True(scene.CanUndo);

        CaptureOverlayWindow.ClearSceneContents(scene);

        Assert.Empty(scene.Items);
        Assert.False(scene.CanUndo);
    }

    [Fact]
    public void ResizeSceneCropRectMath_DoesNotThrowOnTinyEdgeRect()
    {
        // Sağ kenar 5 < minSize(8) olsa bile Math.Clamp hata fırlatmamalı.
        var tiny = new SKRect(0, 0, 5, 5);
        for (int handle = 0; handle < 8; handle++)
        {
            var resized = InteractiveCanvas.ResizeSceneCropRectMath(tiny, handle, new SKPoint(2, 2), 100, 100);
            Assert.True(resized.Left >= 0 && resized.Right <= 100);
            Assert.True(resized.Top >= 0 && resized.Bottom <= 100);
        }
    }

    [Fact]
    public void PlaceBarInMonitorWorkArea_KeepsBarInsideOffsetNegativeMonitor()
    {
        // Kullanıcının sol monitörü: X=-1920, Y=623, 1280x720. Üst kenardan kayıt başlatılınca
        // çubuk Y=579 (monitör dışı ölü boşluk) yerine çalışma alanı içine düşmeli.
        var work = new Rect(-1920, 623, 1280, 680);
        var region = new Rect(-1900, 625, 400, 200);

        var pos = RecordingOverlayWindow.PlaceBarInMonitorWorkArea(region, barW: 320, barH: 36, work);

        Assert.True(pos.X >= work.Left);
        Assert.True(pos.X + 320 <= work.Right);
        Assert.True(pos.Y >= work.Top);
        Assert.True(pos.Y + 36 <= work.Bottom);
    }
}
