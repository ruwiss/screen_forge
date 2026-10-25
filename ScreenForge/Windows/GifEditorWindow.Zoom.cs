using System.Windows;
using System.Windows.Input;
using ScreenForge.Editor;
using SkiaSharp;

namespace ScreenForge.Windows;

public sealed partial class GifEditorWindow
{
    private bool _canvasNavWired;
    private bool _canvasPanning;
    private Point _canvasPanStart;
    private double _canvasPanScrollX;
    private double _canvasPanScrollY;

    /// <summary>Orta tuşla kaydırma, ilk yerleşimde bir kez bağlanır. El aracı yok.</summary>
    private void EnsureCanvasNavigation()
    {
        if (_canvasNavWired)
            return;

        _canvasNavWired = true;
        CanvasScroll.PreviewMouseDown += OnCanvasMiddleDown;
        CanvasScroll.PreviewMouseMove += OnCanvasMiddleMove;
        CanvasScroll.PreviewMouseUp += OnCanvasMiddleUp;
        CanvasScroll.LostMouseCapture += (_, _) => EndCanvasPan();
    }

    /// <summary>
    /// Ctrl+tekerlek. İmlecin altındaki sahne noktası kaydırma ofsetiyle yerinde kalır.
    /// Ölçek tavanı ve tabanı ApplyZoom içindeki kelepçedir (0.1–4).
    /// </summary>
    private void ApplyZoomAtCursor(double zoom, Point anchorInScroll)
    {
        EnsureCanvasNavigation();

        double oldZoom = _zoom;
        if (!(oldZoom > 0))
        {
            ApplyZoom(zoom);
            return;
        }

        Point onSurface = CanvasScroll.TranslatePoint(anchorInScroll, CanvasSurface);
        if (double.IsNaN(onSurface.X) || double.IsNaN(onSurface.Y))
        {
            ApplyZoom(zoom);
            return;
        }

        // Görünüm = yüzey + ofset. Ofset kaydırma, ortalama ve kenar boşluğunu birlikte taşır.
        var oldOffset = new SKPoint(
            (float)(anchorInScroll.X - onSurface.X),
            (float)(anchorInScroll.Y - onSurface.Y));

        ApplyZoom(zoom);

        float newZoom = (float)_zoom;
        if (Math.Abs(newZoom - oldZoom) < 0.0001)
            return;

        var newOffset = CanvasViewTransform.OffsetForZoomAtPoint(
            anchorInScroll.X, anchorInScroll.Y, (float)oldZoom, oldOffset, newZoom);
        ScrollContentOriginTo(newOffset);
    }

    /// <summary>
    /// Yüzeyin sol üstünü kaydırıcıda verilen noktaya getirir.
    /// İkinci geçiş, kaydırma çubuğu görününce daralan görüntü alanını düzeltir.
    /// </summary>
    private void ScrollContentOriginTo(SKPoint offsetInScroll)
    {
        if (double.IsNaN(offsetInScroll.X) || double.IsNaN(offsetInScroll.Y))
            return;

        for (int pass = 0; pass < 2; pass++)
        {
            CanvasScroll.UpdateLayout();
            Point origin = CanvasSurface.TranslatePoint(new Point(0, 0), CanvasScroll);
            double dx = origin.X - offsetInScroll.X;
            double dy = origin.Y - offsetInScroll.Y;
            if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5)
                return;

            CanvasScroll.ScrollToHorizontalOffset(CanvasScroll.HorizontalOffset + dx);
            CanvasScroll.ScrollToVerticalOffset(CanvasScroll.VerticalOffset + dy);
        }
    }

    private void OnCanvasMiddleDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || _canvasPanning)
            return;

        _canvasPanning = true;
        _canvasPanStart = e.GetPosition(CanvasScroll);
        _canvasPanScrollX = CanvasScroll.HorizontalOffset;
        _canvasPanScrollY = CanvasScroll.VerticalOffset;
        CanvasScroll.Cursor = Cursors.SizeAll;
        CanvasScroll.ForceCursor = true;
        CanvasScroll.CaptureMouse();
        e.Handled = true;
    }

    private void OnCanvasMiddleMove(object sender, MouseEventArgs e)
    {
        if (!_canvasPanning)
            return;

        Point p = e.GetPosition(CanvasScroll);
        CanvasScroll.ScrollToHorizontalOffset(_canvasPanScrollX - (p.X - _canvasPanStart.X));
        CanvasScroll.ScrollToVerticalOffset(_canvasPanScrollY - (p.Y - _canvasPanStart.Y));
        e.Handled = true;
    }

    private void OnCanvasMiddleUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || !_canvasPanning)
            return;

        EndCanvasPan();
        e.Handled = true;
    }

    private void EndCanvasPan()
    {
        if (!_canvasPanning)
            return;

        _canvasPanning = false;
        CanvasScroll.ForceCursor = false;
        CanvasScroll.ClearValue(FrameworkElement.CursorProperty);
        if (Mouse.Captured == CanvasScroll)
            CanvasScroll.ReleaseMouseCapture();
    }
}
