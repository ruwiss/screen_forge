using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using ScreenForge.Editor;
using ScreenForge.Gif.Editing;
using ScreenForge.Settings;
using SkiaSharp;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace ScreenForge.Windows;

public sealed partial class GifEditorWindow
{
    private const double ClipLaneHeight = 18;

    /// <summary>Şeritteki bir nesne satırı.</summary>
    private sealed class ClipRow : INotifyPropertyChanged
    {
        private bool _selected;

        public required SceneItem Item { get; init; }
        public required ObjectClip Clip { get; init; }

        public string Label => Clip.Name;

        /// <summary>Şerit çubuğunun rengi; nesneyi ayırt etmeye yarar.</summary>
        public Brush Swatch => new SolidColorBrush(Color.FromRgb(Clip.Color.Red, Clip.Color.Green, Clip.Color.Blue));

        public bool Visible
        {
            get => Clip.Visible;
            set
            {
                if (Clip.Visible == value) return;
                Clip.Visible = value;
                Raise(nameof(Visible));
            }
        }

        public bool Selected
        {
            get => _selected;
            set { _selected = value; Raise(nameof(Selected)); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private readonly ObservableCollection<ClipRow> _clipRows = new();
    private readonly ToolStyleMemory _toolStyle;

    private AnnotationTrack _track = null!;
    private InteractiveCanvas? _annotationCanvas;

    // GIF tuvali üzerindeki satır içi metin düzenleme durumu.
    private TextBox? _textBox;
    private TextItem? _editingTextItem;
    private string _textBeforeEdit = "";
    private bool _textEditCommitted;

    private bool IsTextEditing => _editingTextItem != null;

    // Klip sürükleme durumu
    private ClipRow? _dragRow;
    private readonly List<(ClipRow Row, int Start, int End)> _dragGroup = new();
    private int _dragGrabFrame;
    private bool _dragStartEdge;
    private bool _dragEndEdge;
    private int _dragOriginStart;
    private int _dragOriginEnd;

    private ScrollViewer? _timelineScroll;
    private bool _clipScrollSyncing;
    private double _timelineZoom = 1;

    private (ToggleButton Button, EditorTool Tool)[] ToolButtons => new[]
    {
        (ToolSelect, EditorTool.Select),
        (ToolRect, EditorTool.Rectangle),
        (ToolEllipse, EditorTool.Ellipse),
        (ToolArrow, EditorTool.Arrow),
        (ToolLine, EditorTool.Line),
        (ToolHighlight, EditorTool.Highlight),
        (ToolPen, EditorTool.Pen),
        (ToolText, EditorTool.Text),
        (ToolStep, EditorTool.Step),
    };

    private void WireAnnotations()
    {
        _track = new AnnotationTrack(new SKSize(_document.Width, _document.Height));

        foreach (var (button, tool) in ToolButtons)
        {
            var captured = tool;
            button.Click += (_, _) => SelectTool(captured);
        }

        ClipRows.ItemsSource = _clipRows;

        ClipCanvas.MouseLeftButtonDown += OnClipCanvasMouseDown;
        ClipCanvas.MouseMove += OnClipCanvasMouseMove;
        ClipCanvas.MouseLeftButtonUp += OnClipCanvasMouseUp;
        ClipCanvas.SizeChanged += (_, _) => RefreshClips();

        // Klip şeridi kare şeridiyle yatay olarak kilitli kaydırılır;
        // böylece bir klip her zaman kapsadığı karelerin altında durur.
        Timeline.Loaded += (_, _) => HookTimelineScroll();

        ClearFrameButton.Click += (_, _) => ClearCurrentFrame();
        ExtendClipButton.Click += (_, _) => ExtendSelectedClips();

        // Kare komutları başlangıçta boş kareye göre ayarlanır.
        UpdateClipToolbar();
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  ARAÇ SEÇİMİ
    // ═══════════════════════════════════════════════════════════════════════════

    private void SelectTool(EditorTool tool)
    {
        foreach (var (button, mapped) in ToolButtons)
            button.IsChecked = mapped == tool;

        EnsureAnnotationCanvas();

        if (_annotationCanvas != null)
        {
            _annotationCanvas.Tool = tool;
            _annotationCanvas.Focus();
        }

        SetStatus(tool switch
        {
            EditorTool.Select => "Seç — nesneyi sürükleyin, kenarlarından boyutlandırın",
            EditorTool.Text => "Metin — tıklayın · araç sticky kalır · V = seçim",
            _ => $"{ToolName(tool)} — sürükleyerek çizin · sticky · V = seçim",
        });
    }

    private static string ToolName(EditorTool tool) => tool switch
    {
        EditorTool.Rectangle => "Dikdörtgen",
        EditorTool.Ellipse => "Elips",
        EditorTool.Arrow => "Ok",
        EditorTool.Line => "Çizgi",
        EditorTool.Highlight => "Fosfor",
        EditorTool.Pen => "Kalem",
        EditorTool.Text => "Metin",
        EditorTool.Step => "Adım",
        EditorTool.Blur => "Bulanıklık",
        _ => "Seç",
    };

    private static string ItemLabel(SceneItem item) => item switch
    {
        RectItem => "Dikdörtgen",
        EllipseItem => "Elips",
        ArrowItem => "Ok",
        LineItem => "Çizgi",
        HighlightItem => "Vurgu",
        FreehandItem => "Çizim",
        TextItem text => string.IsNullOrWhiteSpace(text.Text) ? "Metin" : Shorten(text.Text),
        StepItem step => $"Adım {step.Number}",
        BlurItem => "Bulanıklık",
        ImageItem => "Görsel",
        _ => "Nesne",
    };

    private static string Shorten(string text) => text.Length <= 16 ? text : text[..14] + "…";

    // ═══════════════════════════════════════════════════════════════════════════
    //  TUVAL
    // ═══════════════════════════════════════════════════════════════════════════

    private void EnsureAnnotationCanvas()
    {
        if (_annotationCanvas != null)
            return;

        _annotationCanvas = new InteractiveCanvas(_track.Scene, _toolStyle)
        {
            // Tuval zaten kare boyutunda yerleştirildiği için ölçek uygulanmaz.
            Layout = LayoutMode.OneToOne,
            // Kare görüntüsü altta kalır; tuval yalnızca çizimleri gösterir.
            TransparentBackground = true,
        };

        _annotationCanvas.SelectionChanged += OnAnnotationSelectionChanged;
        _annotationCanvas.ItemMoved += OnAnnotationItemMoved;
        _annotationCanvas.TextEditRequested += BeginTextEdit;
        _annotationCanvas.ItemOffset = item =>
        {
            var clip = _track.ClipOf(item);
            return clip.Length > 1 ? clip.OffsetAt(CurrentFrame) : SKPoint.Empty;
        };
        _annotationCanvas.MoveUsesOffset = item => _track.ClipOf(item).Length > 1;
        _annotationCanvas.OffsetMoveCommitted += OnOffsetMoveCommitted;
        _annotationCanvas.OffsetMovesCompleted += CommitOffsetBatch;
        _track.Scene.Changed += OnAnnotationSceneChanged;

        // Yalnızca geçerli karede duran nesneler seçilebilir olmalı; aksi hâlde
        // o karede görünmeyen bir nesneye tıklanıp özellikleri açılıyor.
        _track.Scene.HitFilter = item => _track.ClipOf(item).CoversFrame(CurrentFrame);

        AnnotationHost.Content = _annotationCanvas;
    }

    /// <summary>
    /// Metni doğrudan GIF tuvali üzerinde düzenler. TextBox şeffaftır; görünür
    /// metin her değişimde TextItem tarafından çizilir, caret ise odakta kalır.
    /// </summary>
    private void BeginTextEdit(TextItem item)
    {
        if (_editingTextItem != null)
        {
            if (ReferenceEquals(_editingTextItem, item))
            {
                _textBox?.Focus();
                return;
            }

            CommitTextEdit();
        }

        _editingTextItem = item;
        _textBeforeEdit = item.Text;
        _textEditCommitted = false;
        item.Measure();

        var box = new TextBox
        {
            Text = ToTextBoxText(item.Text),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            MinWidth = 8,
            FontFamily = new System.Windows.Media.FontFamily(item.FontFamily),
            FontSize = Math.Max(8, item.FontSize * _zoom),
            FontWeight = item.Bold ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = item.Italic ? FontStyles.Italic : FontStyles.Normal,
            Background = Brushes.Transparent,
            Foreground = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            CaretBrush = Brushes.White,
            SelectionBrush = new SolidColorBrush(Color.FromArgb(80, 0x2F, 0x6F, 0xED)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            TextAlignment = ToWpfTextAlignment(item.TextAlignment),
        };
        _textBox = box;

        PlaceTextBox();
        System.Windows.Controls.Panel.SetZIndex(box, 1000);
        TextEditLayer.Children.Add(box);

        box.TextChanged += (_, _) =>
        {
            if (_editingTextItem == null)
                return;

            _editingTextItem.Text = NormalizeEditorText(box.Text);
            _editingTextItem.Measure();
            _track.Scene.RaiseChanged();
            PlaceTextBox();
        };
        box.LostFocus += (_, _) => CommitTextEdit();
        box.PreviewKeyDown += (_, e) =>
        {
            // Enter satır ekler; Ctrl+Enter düzenlemeyi bitirir.
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                e.Handled = true;
                CommitTextEdit();
            }
        };

        // The original click targets InteractiveCanvas. Defer focus until that
        // mouse route has completed so the canvas cannot reclaim it and trigger
        // LostFocus, which would otherwise discard the empty TextItem.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            if (ReferenceEquals(_textBox, box) && ReferenceEquals(_editingTextItem, item))
            {
                box.Focus();
                box.SelectAll();
            }
        }));
    }

    private void PlaceTextBox()
    {
        if (_textBox == null || _editingTextItem == null)
            return;

        var size = _editingTextItem.Measure();
        _textBox.Width = Math.Max(8, size.Width * _zoom + 4);
        _textBox.Height = Math.Max(16, size.Height * _zoom + 4);
        Canvas.SetLeft(_textBox, _editingTextItem.Position.X * _zoom);
        Canvas.SetTop(_textBox, _editingTextItem.Position.Y * _zoom);
    }

    private static string NormalizeEditorText(string text)
        => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string ToTextBoxText(string text)
        => NormalizeEditorText(text).Replace("\n", Environment.NewLine);

    private static TextAlignment ToWpfTextAlignment(TextAlignmentMode alignment) => alignment switch
    {
        TextAlignmentMode.Center => TextAlignment.Center,
        TextAlignmentMode.Right => TextAlignment.Right,
        _ => TextAlignment.Left,
    };

    private void CommitTextEdit()
    {
        if (_textEditCommitted || _editingTextItem == null)
            return;

        _textEditCommitted = true;
        var item = _editingTextItem;
        var box = _textBox;
        item.Text = NormalizeEditorText(box?.Text ?? item.Text);

        if (string.IsNullOrWhiteSpace(item.Text))
        {
            _track.Scene.Apply(new RemoveItemAction(item));
        }
        else if (item.Text != _textBeforeEdit)
        {
            var after = (TextItem)item.Clone();
            var before = (TextItem)item.Clone();
            before.Text = _textBeforeEdit;
            _track.Scene.Apply(new ModifyItemAction(item, before, after));
        }

        if (box != null)
            TextEditLayer.Children.Remove(box);

        _textBox = null;
        _editingTextItem = null;
        _track.Scene.RaiseChanged();
        _annotationCanvas?.Focus();
    }

    private void OnAnnotationSceneChanged()
    {
        RegisterNewItems();
        RebuildClipRows();
        UpdatePreview();

        // Sahnenin kendi yığınına yazılan her işlem ortak sıraya da kaydedilir;
        // böylece Ctrl+Z kare ve çizim arasında doğru sırayla ilerler.
        if (!_suppressHistorySync)
            SyncAnnotationHistory();
    }

    /// <summary>Sahne yığınındaki yeni işlemleri ortak sıraya aktarır.</summary>
    private void SyncAnnotationHistory()
    {
        int depth = _track.Scene.UndoDepth;

        while (_history.CountOf(EditScope.Annotation) < depth)
        {
            var dropped = _history.Record(EditScope.Annotation);
            BalanceHistory(dropped);
        }

        while (_history.CountOf(EditScope.Annotation) > depth)
            _history.RemoveOldest(EditScope.Annotation);

        _annotationDepth = depth;
        UpdateChrome();
    }

    /// <summary>Ortak sıradan gelen çizim geri alma isteği.</summary>
    private void UndoAnnotation()
    {
        if (!_track.Scene.CanUndo)
            return;

        _suppressHistorySync = true;
        _track.Scene.Undo();
        _suppressHistorySync = false;

        _annotationDepth = _track.Scene.UndoDepth;
        RebuildClipRows();
        UpdatePreview();
    }

    /// <summary>Ortak sıradan gelen çizim yineleme isteği.</summary>
    private void RedoAnnotation()
    {
        if (!_track.Scene.CanRedo)
            return;

        _suppressHistorySync = true;
        _track.Scene.Redo();
        _suppressHistorySync = false;

        _annotationDepth = _track.Scene.UndoDepth;
        RebuildClipRows();
        UpdatePreview();
    }

    /// <summary>Ortak sıraya aktarılmış sahne işlemlerinin sayısı.</summary>
    private int _annotationDepth;

    private bool _suppressHistorySync;

    /// <summary>
    /// Yeni çizilen nesneleri kaydeder.
    /// </summary>
    /// <remarks>
    /// Nesne yalnızca çizildiği karede görünür. Diğer karelere yaymak
    /// kullanıcının açık tercihidir; şeritten kenarı çekerek ya da
    /// "Tümüne uygula" ile yapılır.
    /// </remarks>
    private void RegisterNewItems()
    {
        foreach (var item in _track.Scene.Items)
        {
            if (_track.IsRegistered(item))
                continue;

            int end = SpreadNewDrawingsToEnd
                ? Math.Max(CurrentFrame, _document.FrameCount - 1)
                : CurrentFrame;
            _track.Register(item, CurrentFrame, end, ItemLabel(item));
        }
    }

    private void OnAnnotationSelectionChanged()
    {
        SyncRowSelection();
        UpdateClipToolbar();
        RefreshClips();
        RebuildObjectPanel();
    }

    /// <summary>
    /// Nesne taşındığında geçerli kareye konumunu yazar.
    /// </summary>
    /// <remarks>
    /// Nesne birden çok kareyi kapsıyorsa taşıma o kareye anahtar bırakır ve
    /// aradaki kareler yumuşak geçişe döner. Tek karelik nesnede anahtar
    /// gereksizdir; taşıma doğrudan geometriye yazılmıştır.
    /// </remarks>
    private void OnAnnotationItemMoved()
    {
        // Sürüklerken tam kare ve şerit yenilenmez. Bırakınca bir kez güncellenir.
    }

    /// <summary>Yeni çizim bu kareden sona yayılsın. Varsayılan kapalı: yalnız bu kare.</summary>
    internal bool SpreadNewDrawingsToEnd
    {
        get => _spreadNewDrawingsToEnd;
        set => _spreadNewDrawingsToEnd = value;
    }

    private bool _spreadNewDrawingsToEnd;

    /// <summary>Seçili nesneleri geçerli kareden son kareye uzatır.</summary>
    internal void SpreadSelectionFromHereToEnd()
    {
        var canvas = _annotationCanvas;
        if (canvas == null || canvas.Selection.Count == 0 || _document.FrameCount == 0)
            return;

        int frame = CurrentFrame;
        int last = _document.FrameCount - 1;
        foreach (var item in canvas.Selection)
        {
            var clip = _track.ClipOf(item);
            if (frame < clip.StartFrame)
                clip.StartFrame = frame;
            clip.EndFrame = Math.Max(clip.EndFrame, last);
        }

        RefreshClips();
        UpdateClipToolbar();
        UpdatePreview();
        ShowToast("Buradan sona yayıldı");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  ŞERİT
    // ═══════════════════════════════════════════════════════════════════════════

    private void RebuildClipRows()
    {
        _clipRows.Clear();

        foreach (var item in _track.Scene.Items)
        {
            _clipRows.Add(new ClipRow
            {
                Item = item,
                Clip = _track.ClipOf(item),
            });
        }

        ClipStrip.Visibility = _clipRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncRowSelection();
        UpdateClipToolbar();
        RefreshClips();
    }

    private void SyncRowSelection()
    {
        var selection = _annotationCanvas?.Selection;

        foreach (var row in _clipRows)
            row.Selected = selection?.Contains(row.Item) == true;
    }

    private void ClipRowSelect_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ClipRow row })
            return;

        SelectClipRow(row, toggle: (Keyboard.Modifiers & ModifierKeys.Control) != 0);
    }

    /// <summary>Şerit satırını veya çubuğunu seçer; Ctrl basılıysa seçime ekler/çıkarır.</summary>
    private void SelectClipRow(ClipRow row, bool toggle)
    {
        EnsureAnnotationCanvas();
        if (_annotationCanvas == null)
            return;

        if (toggle)
            _annotationCanvas.ToggleSelection(row.Item);
        else
            _annotationCanvas.SetSelection(row.Item);
    }

    /// <summary>
    /// Nesne kliplerini kare şeridiyle hizalı olarak çizer.
    /// </summary>
    /// <remarks>
    /// Klip tuvali kare şeridiyle aynı yatay ölçeği ve kaydırma konumunu
    /// paylaşır; böylece bir klibin hangi karelere denk geldiği doğrudan
    /// yukarıdaki küçük resimlerden okunur.
    /// </remarks>
    private void RefreshClips()
    {
        ClipCanvas.Children.Clear();
        _barLookup.Clear();

        int count = _document.FrameCount;
        if (count == 0 || _clipRows.Count == 0)
            return;

        double perFrame = FrameSlotWidth;
        ClipCanvas.Width = count * perFrame;
        ClipCanvas.Height = Math.Max(ClipLaneHeight, _clipRows.Count * ClipLaneHeight);

        // Geçerli kare vurgusu — yukarıdaki seçili küçük resimle hizalı.
        var playhead = new WpfRectangle
        {
            Width = perFrame,
            Height = ClipCanvas.Height,
            Fill = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)),
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(playhead, CurrentFrame * perFrame);
        ClipCanvas.Children.Add(playhead);

        for (int i = 0; i < _clipRows.Count; i++)
        {
            var row = _clipRows[i];
            row.Clip.Clamp(count);

            double top = i * ClipLaneHeight;
            double left = row.Clip.StartFrame * perFrame;
            double width = Math.Max(perFrame * 0.6, row.Clip.Length * perFrame);

            var color = row.Clip.Color;
            var fill = row.Visible
                ? Color.FromArgb((byte)(row.Selected ? 255 : 150), color.Red, color.Green, color.Blue)
                : Color.FromArgb(45, 0x9A, 0xA4, 0xB8);

            var bar = new Border
            {
                Width = width,
                Height = ClipLaneHeight - (row.Selected ? 3 : 5),
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(fill),
                BorderBrush = row.Selected
                    ? new SolidColorBrush(Colors.White)
                    : Brushes.Transparent,
                BorderThickness = new Thickness(row.Selected ? 2 : 0),
                Cursor = Cursors.SizeAll,
                Tag = row,
                SnapsToDevicePixels = true,
                Effect = row.Selected
                    ? new DropShadowEffect
                    {
                        Color = Colors.White,
                        BlurRadius = 8,
                        ShadowDepth = 0,
                        Opacity = 0.85,
                    }
                    : null,
                ToolTip = row.Clip.Length == 1
                    ? $"{row.Label} · yalnızca kare {row.Clip.StartFrame + 1}\nKenarından çekerek uzatın"
                    : $"{row.Label} · kare {row.Clip.StartFrame + 1}–{row.Clip.EndFrame + 1} ({row.Clip.Length} kare)\n" +
                      "Ortadan sürükle: kaydır · kenarlardan: uzat/kısalt",
            };

            Canvas.SetLeft(bar, left);
            Canvas.SetTop(bar, top + 2.5);
            ClipCanvas.Children.Add(bar);
            _barLookup.Add(bar);

            // Kenar tutamakları: hem imleci değiştirir hem çekilebilir olduğunu
            // gösterir. Hit-test açık olmalı, aksi hâlde imleç hover'da dönmez.
            double grip = Math.Min(9, width / 3);
            double barHeight = bar.Height;

            foreach (bool leading in new[] { true, false })
            {
                var handle = new Border
                {
                    Width = grip,
                    Height = barHeight,
                    Cursor = Cursors.SizeWE,
                    Tag = row,
                    Background = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
                    CornerRadius = leading
                        ? new CornerRadius(2, 0, 0, 2)
                        : new CornerRadius(0, 2, 2, 0),
                    ToolTip = leading ? "Başlangıcı çek" : "Bitişi çek",
                };

                Canvas.SetLeft(handle, leading ? left : left + width - grip);
                Canvas.SetTop(handle, top + 2.5);
                ClipCanvas.Children.Add(handle);
            }

            // Konum anahtarları: nesnenin durak noktaları
            foreach (var key in row.Clip.Keys)
            {
                var marker = new WpfRectangle
                {
                    Width = 6,
                    Height = 6,
                    Fill = key.Frame == CurrentFrame ? Brushes.White : new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)),
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new RotateTransform(45),
                    IsHitTestVisible = false,
                    ToolTip = $"Konum · kare {key.Frame + 1}",
                };

                Canvas.SetLeft(marker, key.Frame * perFrame + perFrame / 2 - 3);
                Canvas.SetTop(marker, top + ClipLaneHeight / 2 - 3);
                ClipCanvas.Children.Add(marker);
            }
        }
    }

    /// <summary>
    /// Kare şeridindeki bir kutunun genişliği; klipler buna hizalanır.
    /// </summary>
    /// <remarks>
    /// Değer sabit varsayılmaz, gerçek kapsayıcıdan ölçülür. Kenar boşlukları
    /// ya da şablon değişince hizalama kendiliğinden doğru kalır.
    /// </remarks>
    private double FrameSlotWidth
    {
        get
        {
            if (_frameSlotWidth > 0)
                return _frameSlotWidth;

            if (Timeline.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement first)
            {
                double measured = first.ActualWidth + first.Margin.Left + first.Margin.Right;
                if (measured > 1)
                {
                    _frameSlotWidth = measured;
                    return measured;
                }
            }

            // Şablon henüz oluşmadıysa geçici tahmin.
            return 90;
        }
    }

    private double _frameSlotWidth;

    /// <summary>Ctrl + tekerlek ile kare şeridini yakınlaştırır; klip çubukları aynı ölçeği izler.</summary>
    private void OnTimelineZoomWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
            return;

        e.Handled = true;

        double next = Math.Clamp(_timelineZoom * (e.Delta > 0 ? 1.12 : 1 / 1.12), 0.45, 2.4);
        if (Math.Abs(next - _timelineZoom) < 0.001)
            return;

        var scroll = _timelineScroll ?? FindScrollViewer(Timeline);
        double oldSlot = FrameSlotWidth;
        if (oldSlot < 1)
            oldSlot = TimelineItemWidth + 12;

        double viewport = scroll?.ViewportWidth ?? 0;
        double anchor = (scroll?.HorizontalOffset ?? 0) + viewport / 2;
        double anchorFrame = anchor / oldSlot;

        ApplyTimelineZoom(next);

        Dispatcher.BeginInvoke(() =>
        {
            Timeline.UpdateLayout();
            _frameSlotWidth = 0;
            double newSlot = FrameSlotWidth;
            if (scroll != null && newSlot > 1)
            {
                double target = anchorFrame * newSlot - viewport / 2;
                scroll.ScrollToHorizontalOffset(Math.Max(0, target));
                ClipScroll.ScrollToHorizontalOffset(scroll.HorizontalOffset);
            }

            RefreshClips();
        }, DispatcherPriority.Loaded);
    }

    private void ApplyTimelineZoom(double zoom)
    {
        _timelineZoom = zoom;
        TimelineItemWidth = TimelineItemWidthBase * zoom;
        TimelineThumbHeight = TimelineThumbHeightBase * zoom;
        TimelineStripHeight = TimelineThumbHeight + TimelineStripExtra;
        _frameSlotWidth = 0;
    }

    /// <summary>Kare şeridinin yatay kaydırmasını klip şeridine bağlar.</summary>
    private void HookTimelineScroll()
    {
        var source = FindScrollViewer(Timeline);
        if (source == null)
            return;

        _timelineScroll = source;

        source.ScrollChanged += (_, e) =>
        {
            if (_clipScrollSyncing)
                return;

            if (Math.Abs(e.HorizontalChange) > 0.01 || Math.Abs(e.HorizontalOffset - ClipScroll.HorizontalOffset) > 0.5)
            {
                _clipScrollSyncing = true;
                ClipScroll.ScrollToHorizontalOffset(e.HorizontalOffset);
                _clipScrollSyncing = false;
            }

            if (Math.Abs(e.HorizontalChange) > 0.01)
                PaintTimelineRange();
        };

        ClipScroll.ScrollChanged += (_, e) =>
        {
            if (_clipScrollSyncing || Math.Abs(e.HorizontalChange) <= 0.01)
                return;

            _clipScrollSyncing = true;
            source.ScrollToHorizontalOffset(e.HorizontalOffset);
            _clipScrollSyncing = false;
        };
    }

    /// <summary>
    /// Oynatma kafasını görünür alanda tutar. Ortaya kilitlemez; kenara yaklaşınca kaydırır.
    /// </summary>
    private void KeepPlayheadVisible(int index)
    {
        if (index < 0 || index >= _timelineItems.Count)
            return;

        var source = _timelineScroll ?? FindScrollViewer(Timeline);
        if (source == null || source.ViewportWidth <= 1)
        {
            Timeline.ScrollIntoView(_timelineItems[index]);
            return;
        }

        _timelineScroll = source;

        double slot = FrameSlotWidth;
        double left = index * slot;
        double right = left + slot;
        double pad = slot * 1.25;
        double viewLeft = source.HorizontalOffset;
        double viewRight = viewLeft + source.ViewportWidth;
        double max = Math.Max(0, source.ExtentWidth - source.ViewportWidth);
        double target = viewLeft;

        if (left < viewLeft + pad)
            target = Math.Max(0, left - pad);
        else if (right > viewRight - pad)
            target = Math.Min(max, right + pad - source.ViewportWidth);
        else
            return;

        if (Math.Abs(source.HorizontalOffset - target) < 0.5)
            return;

        source.BeginAnimation(TimelineScrollOffsetProperty, null);
        source.ScrollToHorizontalOffset(target);
    }

    private void RefreshPlayheadMarks()
    {
        int next = _document.FrameCount == 0 ? -1 : CurrentFrame;
        if (next == _playheadMark)
            return;

        if (_playheadMark >= 0 && _playheadMark < _timelineItems.Count)
            _timelineItems[_playheadMark].IsPlayhead = false;

        _playheadMark = next;

        if (next >= 0 && next < _timelineItems.Count)
            _timelineItems[next].IsPlayhead = true;
    }

    /// <summary>Oynatma kaydırmasını durdurur; mevcut konumda bırakır.</summary>
    private void StopPlayheadFollow()
    {
        if (_timelineScroll == null)
            return;

        double current = _timelineScroll.HorizontalOffset;
        _timelineScroll.BeginAnimation(TimelineScrollOffsetProperty, null);
        _timelineScroll.ScrollToHorizontalOffset(current);
    }

    private static readonly DependencyProperty TimelineScrollOffsetProperty =
        DependencyProperty.RegisterAttached(
            "TimelineScrollOffset",
            typeof(double),
            typeof(GifEditorWindow),
            new PropertyMetadata(0d, (d, e) =>
            {
                if (d is ScrollViewer viewer)
                    viewer.ScrollToHorizontalOffset((double)e.NewValue);
            }));

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer)
            return viewer;

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found != null)
                return found;
        }

        return null;
    }

    // ─── Şerit etkileşimi ─────────────────────────────────────────────────────

    private void OnClipCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        var position = e.GetPosition(ClipCanvas);
        int frame = FrameAt(position.X);
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        var hit = FindClipBar(position);
        if (hit == null)
        {
            if (!ctrl)
                _annotationCanvas?.ClearSelection();

            SelectFrame(frame);
            return;
        }

        var (row, bar) = hit.Value;

        EnsureAnnotationCanvas();
        bool alreadySelected = _annotationCanvas?.Selection.Contains(row.Item) == true;

        if (ctrl)
        {
            if (!alreadySelected)
                SelectClipRow(row, toggle: true);
        }
        else
        {
            _annotationCanvas?.SetSelection(row.Item);
        }

        SelectFrame(frame);

        double left = Canvas.GetLeft(bar);
        double grip = Math.Min(10, bar.Width / 3);

        _dragRow = row;
        _dragStartEdge = position.X - left < grip;
        _dragEndEdge = left + bar.Width - position.X < grip;
        _dragGrabFrame = frame;
        _dragOriginStart = row.Clip.StartFrame;
        _dragOriginEnd = row.Clip.EndFrame;
        CaptureDragGroup(row);

        ClipCanvas.CaptureMouse();
        e.Handled = true;
    }

    /// <summary>Sürüklenecek çubukları ve başlangıç aralıklarını toplar.</summary>
    private void CaptureDragGroup(ClipRow grabbed)
    {
        _dragGroup.Clear();

        var selection = _annotationCanvas?.Selection;
        foreach (var row in _clipRows)
        {
            if (selection?.Contains(row.Item) == true || ReferenceEquals(row, grabbed))
                _dragGroup.Add((row, row.Clip.StartFrame, row.Clip.EndFrame));
        }

        if (_dragGroup.Count == 0)
            _dragGroup.Add((grabbed, grabbed.Clip.StartFrame, grabbed.Clip.EndFrame));
    }

    private void OnClipCanvasMouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(ClipCanvas);

        if (_dragRow == null)
        {
            var hover = FindClipBar(position);
            ClipCanvas.Cursor = hover == null ? Cursors.Arrow
                : IsNearEdge(position, hover.Value.Bar) ? Cursors.SizeWE : Cursors.SizeAll;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        // Sürükleme boyunca imleç kilitli kalsın; kenar mı taşıma mı belli olsun.
        ClipCanvas.Cursor = _dragStartEdge || _dragEndEdge ? Cursors.SizeWE : Cursors.SizeAll;

        ApplyDragAt(position);
        UpdateDragAutoScroll(e.GetPosition(ClipScroll));
    }

    /// <summary>Sürüklemeyi verilen tuval konumuna göre uygular.</summary>
    private void ApplyDragAt(Point canvasPoint)
    {
        int last = Math.Max(0, _document.FrameCount - 1);
        int frame = Math.Clamp(FrameAt(canvasPoint.X), 0, last);
        ApplyClipDrag(frame, last);

        RefreshClips();
        UpdateClipToolbar();
        UpdatePreview();
    }

    // Sürüklerken kenara yaklaşınca şerit kendiliğinden kayar.
    private DispatcherTimer? _dragScrollTimer;
    private double _dragScrollStep;

    /// <summary>
    /// Çubuk görünür alanın kenarına götürülünce şeridi yumuşakça kaydırır.
    /// </summary>
    /// <remarks>
    /// Fare kenarda durduğunda da kaydırma sürer; böylece ekrana sığmayan
    /// karelere kadar uzatmak tek hamlede yapılır, önce kaydırıp sonra
    /// yeniden tutmak gerekmez.
    /// </remarks>
    private void UpdateDragAutoScroll(Point viewportPoint)
    {
        const double zone = 56;
        const double maxStep = 24;

        double width = ClipScroll.ViewportWidth;
        double step = 0;

        if (width > zone * 2)
        {
            if (viewportPoint.X < zone)
                step = -maxStep * EdgeRamp((zone - viewportPoint.X) / zone);
            else if (viewportPoint.X > width - zone)
                step = maxStep * EdgeRamp((viewportPoint.X - (width - zone)) / zone);
        }

        _dragScrollStep = step;

        if (step == 0)
        {
            StopDragAutoScroll();
            return;
        }

        if (_dragScrollTimer != null)
            return;

        _dragScrollTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _dragScrollTimer.Tick += (_, _) => StepDragAutoScroll();
        _dragScrollTimer.Start();
    }

    /// <summary>Kenara ne kadar girildiyse o kadar hızlanır; girişte yumuşak başlar.</summary>
    private static double EdgeRamp(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return 0.15 + 0.85 * t * t;
    }

    private void StepDragAutoScroll()
    {
        if (_dragRow == null || Mouse.LeftButton != MouseButtonState.Pressed)
        {
            StopDragAutoScroll();
            return;
        }

        double max = Math.Max(0, ClipScroll.ExtentWidth - ClipScroll.ViewportWidth);
        double target = Math.Clamp(ClipScroll.HorizontalOffset + _dragScrollStep, 0, max);
        if (Math.Abs(target - ClipScroll.HorizontalOffset) < 0.01)
            return;

        ClipScroll.ScrollToHorizontalOffset(target);
        ClipScroll.UpdateLayout();

        // İmleç sabit dursa bile içerik kaydığı için altındaki kare değişir.
        ApplyDragAt(Mouse.GetPosition(ClipCanvas));
    }

    private void StopDragAutoScroll()
    {
        _dragScrollTimer?.Stop();
        _dragScrollTimer = null;
        _dragScrollStep = 0;
    }

    /// <summary>Seçili çubukları aynı kenar veya kaydırma hareketiyle günceller.</summary>
    private void ApplyClipDrag(int frame, int last)
    {
        if (_dragStartEdge)
        {
            int delta = Math.Min(frame, _dragOriginEnd) - _dragOriginStart;

            foreach (var (row, start, end) in _dragGroup)
                row.Clip.StartFrame = Math.Clamp(start + delta, 0, end);
        }
        else if (_dragEndEdge)
        {
            int delta = Math.Max(frame, _dragOriginStart) - _dragOriginEnd;

            foreach (var (row, start, end) in _dragGroup)
                row.Clip.EndFrame = Math.Clamp(end + delta, start, last);
        }
        else
        {
            // Grup olarak kaydır; göreli konumlar korunur.
            int delta = frame - _dragGrabFrame;
            int minStart = _dragGroup.Min(g => g.Start);
            int maxEnd = _dragGroup.Max(g => g.End);
            delta = Math.Clamp(delta, -minStart, last - maxEnd);

            foreach (var (row, start, end) in _dragGroup)
            {
                row.Clip.StartFrame = start + delta;
                row.Clip.EndFrame = end + delta;
            }
        }
    }

    private void OnClipCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        StopDragAutoScroll();

        if (_dragRow == null)
            return;

        _dragRow = null;
        _dragGroup.Clear();
        ClipCanvas.Cursor = Cursors.Arrow;
        ClipCanvas.ReleaseMouseCapture();
    }

    /// <summary>
    /// Verilen konumdaki klip çubuğunu bulur.
    /// </summary>
    /// <remarks>
    /// Yalnızca ana çubuk döndürülür; kenar tutamakları çubuğun üzerinde
    /// durduğu için ayrıca aranmaz. Tutamak sayesinde imleç doğru dönerken
    /// isabet hesabı tek yerden yapılır.
    /// </remarks>
    private (ClipRow Row, Border Bar)? FindClipBar(Point position)
    {
        foreach (var child in ClipCanvas.Children)
        {
            // Tutamaklar da ClipRow etiketli; yalnızca gerçek çubukları al.
            if (child is not Border { Tag: ClipRow row } bar || !ReferenceEquals(bar.Tag, row) || bar.Width < 6)
                continue;

            if (!_barLookup.Contains(bar))
                continue;

            double left = Canvas.GetLeft(bar);
            double top = Canvas.GetTop(bar);

            if (position.X >= left && position.X <= left + bar.Width &&
                position.Y >= top && position.Y <= top + bar.Height)
            {
                return (row, bar);
            }
        }

        return null;
    }

    /// <summary>Gerçek klip çubukları; kenar tutamaklarından ayırmaya yarar.</summary>
    private readonly HashSet<Border> _barLookup = new();

    private static bool IsNearEdge(Point position, Border bar)
    {
        double left = Canvas.GetLeft(bar);
        double grip = Math.Min(9, bar.Width / 3);
        return position.X - left < grip || left + bar.Width - position.X < grip;
    }

    private int FrameAt(double x)
    {
        int count = _document.FrameCount;
        return count == 0 ? 0 : Math.Clamp((int)(x / FrameSlotWidth), 0, count - 1);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  KARE KOMUTLARI
    // ═══════════════════════════════════════════════════════════════════════════

    private void UpdateClipToolbar()
    {
        int count = _track.ItemsAt(CurrentFrame).Count;
        int selected = _annotationCanvas?.Selection.Count ?? 0;

        ClearFrameButton.IsEnabled = selected > 0 || count > 0;
        ExtendClipButton.IsEnabled = selected > 0;

        ClearFrameButton.ToolTip = selected > 0
            ? "Seçili nesneleri tüm karelerden kaldır"
            : "Bu karedeki nesneleri kaldır";
    }

    /// <summary>Satırdaki çöp kutusu yalnızca o nesneyi siler.</summary>
    private void ClipRowDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: ClipRow row })
            return;

        EnsureAnnotationCanvas();
        _annotationCanvas?.SetSelection(row.Item);
        TryDeleteAnnotationSelection();
    }

    /// <summary>
    /// Seçili nesneleri tüm karelerden siler; seçim yoksa yalnızca geçerli kareyi temizler.
    /// </summary>
    private void ClearCurrentFrame()
    {
        if (_annotationCanvas is { Selection.Count: > 0 })
        {
            TryDeleteAnnotationSelection();
            return;
        }

        int frame = CurrentFrame;
        if (_playing)
        {
            StopPlayback();
            SelectFrame(frame);
        }
        else
        {
            frame = SelectedIndex;
        }

        var before = CaptureClipMemento();
        int changed = _track.ClearFrame(frame);
        if (changed == 0)
        {
            ShowToast("Bu karede nesne yok");
            return;
        }

        CommitClipOnlyEdit("Bu kareden kaldır", before, toast: false);
        ShowToast($"Kare {frame + 1}: {changed} nesne bu kareden kaldırıldı");
    }

    /// <summary>Seçili çubukları GIF'in başından sonuna kadar uzatır.</summary>
    private void ExtendSelectedClips()
    {
        var canvas = _annotationCanvas;
        if (canvas == null || canvas.Selection.Count == 0)
            return;

        foreach (var item in canvas.Selection)
            _track.ClipOf(item).ExtendToAll(_document.FrameCount);

        RefreshClips();
        UpdateClipToolbar();
        UpdatePreview();

        ShowToast(canvas.Selection.Count == 1
            ? "Çubuk tüm GIF'e yayıldı"
            : $"{canvas.Selection.Count} çubuk tüm GIF'e yayıldı");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  PANO
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Kopyalanan nesneler ve klipleri.</summary>
    private readonly List<(SceneItem Item, ObjectClip Clip)> _clipboard = new();

    /// <summary>Seçili nesneleri panoya alır.</summary>
    private bool TryCopyAnnotationSelection()
    {
        if (_annotationCanvas is not { } canvas || canvas.Selection.Count == 0)
            return false;

        _clipboard.Clear();

        foreach (var item in SceneClipboard.OrderBySceneZ(_track.Scene, canvas.Selection))
            _clipboard.Add((item.Clone(), _track.ClipOf(item).Clone()));

        ShowToast(_clipboard.Count == 1 ? "Nesne kopyalandı" : $"{_clipboard.Count} nesne kopyalandı");
        return true;
    }

    /// <summary>
    /// Panodaki nesneleri geçerli kareye yapıştırır.
    /// </summary>
    /// <remarks>
    /// Klip uzunluğu korunur ama geçerli kareye taşınır; böylece aynı çizimi
    /// başka bir bölüme kolayca uygulanır.
    /// </remarks>
    private bool TryPasteAnnotation()
    {
        if (_clipboard.Count > 0)
            return PasteAnnotationClipboard();

        return TryPasteClipboardImage();
    }

    private bool PasteAnnotationClipboard()
    {
        if (_clipboard.Count == 0 || _annotationCanvas is not { } canvas)
            return false;

        int last = Math.Max(0, _document.FrameCount - 1);
        var pasted = new List<SceneItem>();

        foreach (var (source, clip) in _clipboard)
        {
            var copy = source.Clone();
            _track.Scene.Items.Add(copy);

            var newClip = _track.RegisterCopy(copy, clip, ItemLabel(copy));

            // Klibi geçerli kareye taşı, uzunluğu koru.
            int length = clip.Length - 1;
            newClip.StartFrame = Math.Clamp(SelectedIndex, 0, Math.Max(0, last - length));
            newClip.EndFrame = Math.Min(last, newClip.StartFrame + length);

            pasted.Add(copy);
        }

        canvas.SetSelection(pasted);
        RebuildClipRows();
        UpdatePreview();
        ShowToast(pasted.Count == 1 ? "Nesne yapıştırıldı" : $"{pasted.Count} nesne yapıştırıldı");
        return true;
    }

    /// <summary>Sistem panosundaki görüntüyü geçerli kareye sığdırır. Belge boyutu değişmez.</summary>
    private bool TryPasteClipboardImage()
    {
        SKBitmap? bitmap = null;
        try
        {
            bitmap = ImageExporter.TryGetClipboardBitmap();
            if (bitmap == null && Clipboard.ContainsImage())
            {
                var source = Clipboard.GetImage();
                if (source != null)
                    bitmap = BitmapSourceToSk(source);
            }
        }
        catch
        {
            return false;
        }

        if (bitmap == null)
            return false;

        EnsureAnnotationCanvas();
        float sceneW = Math.Max(1, _track.Scene.Width);
        float sceneH = Math.Max(1, _track.Scene.Height);
        float maxW = sceneW * 0.6f;
        float maxH = sceneH * 0.6f;
        float scale = Math.Min(1f, Math.Min(maxW / Math.Max(1, bitmap.Width), maxH / Math.Max(1, bitmap.Height)));
        float width = bitmap.Width * scale;
        float height = bitmap.Height * scale;
        var topLeft = SceneClipboard.ClampTopLeft(
            (sceneW - width) / 2f, (sceneH - height) / 2f, width, height, sceneW, sceneH);
        var item = new ImageItem
        {
            Bitmap = bitmap,
            Bounds = new SKRect(topLeft.X, topLeft.Y, topLeft.X + width, topLeft.Y + height),
        };
        _track.Scene.Apply(new AddItemAction(item));
        _annotationCanvas?.SetSelection(item);
        ShowToast("Görsel yapıştırıldı");
        return true;
    }

    private static SKBitmap? BitmapSourceToSk(BitmapSource source)
    {
        try
        {
            var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int width = converted.PixelWidth;
            int height = converted.PixelHeight;
            int stride = width * 4;
            var buffer = new byte[stride * height];
            converted.CopyPixels(buffer, stride, 0);
            var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            System.Runtime.InteropServices.Marshal.Copy(buffer, 0, bitmap.GetPixels(), buffer.Length);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  NESNE KOMUTLARI
    // ═══════════════════════════════════════════════════════════════════════════

    private bool TryDeleteAnnotationSelection()
    {
        if (_annotationCanvas is not { } canvas || canvas.Selection.Count == 0)
            return false;

        int count = canvas.Selection.Count;
        canvas.DeleteSelected();
        RebuildClipRows();
        UpdatePreview();
        ShowToast(count == 1 ? "Nesne silindi" : $"{count} nesne silindi");
        return true;
    }

    private bool TryDuplicateAnnotationSelection()
    {
        if (_annotationCanvas is not { } canvas || canvas.Selection.Count == 0)
            return false;

        var copies = new List<SceneItem>();

        foreach (var item in SceneClipboard.OrderBySceneZ(_track.Scene, canvas.Selection))
        {
            var copy = item.Clone();
            copy.Move(SceneClipboard.DuplicateOffset, SceneClipboard.DuplicateOffset);

            // Klip de kopyalanır; kopya aynı karelerde görünür, adı yenilenir.
            _track.Scene.Items.Add(copy);
            _track.RegisterCopy(copy, _track.ClipOf(item), ItemLabel(copy));
            copies.Add(copy);
        }

        canvas.SetSelection(copies);
        RebuildClipRows();
        UpdatePreview();
        ShowToast(copies.Count == 1 ? "Nesne çoğaltıldı" : $"{copies.Count} nesne çoğaltıldı");
        return true;
    }

    /// <summary>Çizim nesnesi seçiliyken ilgili tuşları nesneye yönlendirir.</summary>
    private bool HandleAnnotationKey(Key key, bool ctrl, bool shift)
    {
        if (key == Key.V && ctrl)
        {
            EnsureAnnotationCanvas();
            TryPasteAnnotation();
            return true;
        }

        var canvas = _annotationCanvas;
        if (canvas == null || canvas.Selection.Count == 0)
            return false;

        switch (key)
        {
            case Key.Delete or Key.Back:
                return TryDeleteAnnotationSelection();

            case Key.C when ctrl:
                return TryCopyAnnotationSelection();

            case Key.X when ctrl:
                // Kes: kopyala, sonra sil.
                TryCopyAnnotationSelection();
                return TryDeleteAnnotationSelection();

            case Key.D when ctrl:
                return TryDuplicateAnnotationSelection();

            case Key.Escape:
                // Sticky araç: soft-select varsa temizle; yoksa Select'e dön.
                if (canvas.Selection.Count > 0)
                    canvas.ClearSelection();
                else if (canvas.Tool != EditorTool.Select)
                    SelectTool(EditorTool.Select);
                else
                    canvas.ClearSelection();
                return true;

            case Key.Left or Key.Right or Key.Up or Key.Down when !ctrl:
            {
                float step = shift ? 10 : 1;
                float dx = key == Key.Left ? -step : key == Key.Right ? step : 0;
                float dy = key == Key.Up ? -step : key == Key.Down ? step : 0;

                if (TryNudgeAsOffset(dx, dy))
                    return true;

                canvas.NudgeSelection(dx, dy);
                return true;
            }
        }

        return false;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  KOMPOZİT
    // ═══════════════════════════════════════════════════════════════════════════

    private void ShiftTracks(int at, int delta)
    {
        if (delta == 0)
            return;

        _track.ShiftForFrameChange(at, delta);
        _track.Clamp(_document.FrameCount);
        RefreshClips();
    }

    /// <summary>
    /// Çoğaltılan her kare için ekleme, kaynağın hemen sonrasında uygulanır.
    /// Böylece kaynak karedeki anahtar yerinde kalır; yalnızca ekleme
    /// noktasının sağındaki anahtarlar yeni konumlarına kayar.
    /// </summary>
    private void ShiftTracksForDuplicatedFrames(IReadOnlyList<int> sourceFrames)
    {
        int inserted = 0;

        foreach (int source in sourceFrames.Distinct().OrderBy(frame => frame))
        {
            int insertionPoint = source + inserted + 1;
            _track.ShiftForFrameChange(insertionPoint, 1);
            inserted++;
        }

        if (inserted == 0)
            return;

        _track.Clamp(_document.FrameCount);
        RefreshClips();
    }

    /// <summary>
    /// Kare çoğaltıldığında o karedeki çizimleri de kopyaya taşır.
    /// </summary>
    /// <remarks>
    /// Kaydırma tek başına yetmez: çoğaltılan kare kaynağın çizimlerini
    /// göstermelidir. Kaynağı tek kare kaplayan nesneler kopyaya genişletilir,
    /// zaten aralığı kapsayanlara dokunulmaz.
    /// </remarks>
    private void ExtendClipsForDuplicatedFrames(IReadOnlyList<int> sourceFrames)
    {
        if (sourceFrames.Count == 0)
            return;

        int last = Math.Max(0, _document.FrameCount - 1);

        // Kareler artan sırada çoğaltıldığı için her kopya kaynağın hemen ardındadır.
        for (int i = 0; i < sourceFrames.Count; i++)
        {
            int source = sourceFrames[i] + i;
            int copy = Math.Min(last, source + 1);

            foreach (var item in _track.Scene.Items)
            {
                var clip = _track.ClipOf(item);

                // Kaynak kareyi kapsıyor ama kopyayı kapsamıyorsa uzat.
                if (clip.CoversFrame(source) && !clip.CoversFrame(copy))
                    clip.EndFrame = Math.Max(clip.EndFrame, copy);
            }
        }

        _track.Clamp(_document.FrameCount);
        RefreshClips();
        UpdateClipToolbar();
    }

    private void LayoutAnnotationCanvas(double width, double height)
    {
        if (_annotationCanvas == null)
            return;

        _annotationCanvas.Width = width;
        _annotationCanvas.Height = height;
    }

    /// <summary>
    /// Önizleme için kareyi hazırlar.
    /// </summary>
    /// <remarks>
    /// Seçili nesneler <see cref="InteractiveCanvas"/> üzerinde canlı çizildiği
    /// için kompozite dahil edilmez; aksi hâlde çift görünürler.
    /// </remarks>
    private byte[] ComposePreviewPixels(byte[] pixels, int frameIndex)
    {
        // Çizim tuvali geçerli karedeki tüm nesneleri zaten canlı gösteriyor;
        // kompozit yalnızca dışa aktarım içindir. Burada tekrar çizmek
        // nesneleri üst üste bindirir.
        return pixels;
    }

    /// <summary>
    /// Çizim tuvalini geçerli kareye göre yeniler.
    /// </summary>
    /// <remarks>
    /// Görünmeyen nesneler <see cref="Scene.HitFilter"/> ile zaten çizilmez.
    /// Seçim korunur ki şeritte çoklu uzatma/kısaltma kare değişince bozulmasın.
    /// </remarks>
    private void UpdateAnnotationVisibility()
    {
        _annotationCanvas?.InvalidateVisual();
    }

    private readonly List<ClipMemento> _clipUndo = new();
    private readonly List<ClipMemento> _clipRedo = new();
    private ClipMemento? _offsetBatch;

    private void OnOffsetMoveCommitted(SceneItem item, SKPoint delta)
    {
        _offsetBatch ??= CaptureClipMemento();
        var clip = _track.ClipOf(item);
        var current = clip.OffsetAt(CurrentFrame);
        clip.SetOffsetAt(CurrentFrame, new SKPoint(current.X + delta.X, current.Y + delta.Y));
    }

    private void CommitOffsetBatch()
    {
        if (_offsetBatch == null)
            return;

        var before = _offsetBatch;
        _offsetBatch = null;
        CommitClipOnlyEdit("Konum", before, toast: false);
    }

    private bool TryNudgeAsOffset(float dx, float dy)
    {
        var canvas = _annotationCanvas;
        if (canvas == null || canvas.Selection.Count == 0)
            return false;

        if (canvas.Selection.Any(item => _track.ClipOf(item).Length <= 1))
            return false;

        var before = CaptureClipMemento();
        foreach (var item in canvas.Selection)
        {
            var clip = _track.ClipOf(item);
            var current = clip.OffsetAt(CurrentFrame);
            clip.SetOffsetAt(CurrentFrame, new SKPoint(current.X + dx, current.Y + dy));
        }

        CommitClipOnlyEdit("Konum", before, toast: false);
        _annotationCanvas?.InvalidateVisual();
        return true;
    }

    private sealed class ClipMemento
    {
        public required List<ClipEntry> Entries { get; init; }

        public bool Contains(SceneItem item)
            => Entries.Exists(entry => ReferenceEquals(entry.Item, item));
    }

    private sealed class ClipEntry
    {
        public required SceneItem Item { get; init; }
        public required ObjectClip Clip { get; init; }
        public required SceneItem Geometry { get; init; }
    }

    private ClipMemento CaptureClipMemento()
    {
        var entries = new List<ClipEntry>(_track.Scene.Items.Count);
        foreach (var item in _track.Scene.Items)
        {
            entries.Add(new ClipEntry
            {
                Item = item,
                Clip = _track.ClipOf(item).Clone(),
                Geometry = item.Clone(),
            });
        }

        return new ClipMemento { Entries = entries };
    }

    private void RestoreClipMemento(ClipMemento memento)
    {
        _suppressHistorySync = true;
        try
        {
            var scene = _track.Scene;
            scene.Items.Clear();
            foreach (var entry in memento.Entries)
            {
                entry.Item.RestoreFrom(entry.Geometry);
                scene.Items.Add(entry.Item);
                _track.SetClip(entry.Item, entry.Clip.Clone());
            }

            scene.CanvasSize = new SKSize(_document.Width, _document.Height);
            scene.RaiseChanged();
        }
        finally
        {
            _suppressHistorySync = false;
        }

        RebuildClipRows();
    }

    private void RemapClips(IReadOnlyList<EditorFrame> before, IReadOnlyList<EditorFrame> after)
    {
        if (!_track.TryRemapByIdentity(before, after))
            return;

        _track.Scene.CanvasSize = new SKSize(_document.Width, _document.Height);
        _suppressHistorySync = true;
        try
        {
            _track.Scene.RaiseChanged();
        }
        finally
        {
            _suppressHistorySync = false;
        }

        RefreshClips();
    }

}
