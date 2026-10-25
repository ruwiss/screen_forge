using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenForge.Editor;
using ScreenForge.Gif;
using ScreenForge.Gif.Editing;
using ScreenForge.Settings;
using SkiaSharp;
using WpfImage = System.Windows.Controls.Image;

namespace ScreenForge.Windows;

/// <summary>
/// GIF kaydı bittikten sonra açılan düzenleyici.
/// Kare düzenleme, kaplama ayarları ve dışa aktarmayı tek pencerede toplar.
/// </summary>
public sealed partial class GifEditorWindow : Window
{
    /// <summary>Zaman çizelgesindeki tek bir kare kutusu.</summary>
    private sealed class TimelineItem : INotifyPropertyChanged
    {
        private ImageSource? _thumbnail;
        private int _number;
        private int _delay;

        public ImageSource? Thumbnail
        {
            get => _thumbnail;
            set { _thumbnail = value; Raise(nameof(Thumbnail)); }
        }

        public int Number
        {
            get => _number;
            set { _number = value; Raise(nameof(Number)); }
        }

        public int Delay
        {
            get => _delay;
            set { _delay = value; Raise(nameof(Delay)); Raise(nameof(DelayText)); }
        }

        public string DelayText => $"{_delay} ms";

        /// <summary>Kare çoğaltmayla üretildi mi; şeritte ayırt edilir.</summary>
        public bool IsDuplicate
        {
            get => _isDuplicate;
            set { _isDuplicate = value; Raise(nameof(IsDuplicate)); }
        }

        /// <summary>Kısmi aralık boyası. Şablon bağlamaz; kod kapsayıcıyı boyar.</summary>
        public bool IsInRange
        {
            get => _isInRange;
            set
            {
                if (_isInRange == value)
                    return;
                _isInRange = value;
                Raise(nameof(IsInRange));
            }
        }

        /// <summary>Oynatma kafasını seçimden ayırır; yalnızca oynarken yanar.</summary>
        public bool IsPlayhead
        {
            get => _isPlayhead;
            set
            {
                if (_isPlayhead == value)
                    return;
                _isPlayhead = value;
                Raise(nameof(IsPlayhead));
            }
        }

        private bool _isDuplicate;
        private bool _isPlayhead;
        private bool _isInRange;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private const int ThumbnailWidth = 76;
    private const double TimelineItemWidthBase = 78;
    private const double TimelineThumbHeightBase = 54;
    private const double TimelineStripExtra = 50;

    public static readonly DependencyProperty TimelineItemWidthProperty =
        DependencyProperty.Register(nameof(TimelineItemWidth), typeof(double), typeof(GifEditorWindow),
            new PropertyMetadata(TimelineItemWidthBase));

    public static readonly DependencyProperty TimelineThumbHeightProperty =
        DependencyProperty.Register(nameof(TimelineThumbHeight), typeof(double), typeof(GifEditorWindow),
            new PropertyMetadata(TimelineThumbHeightBase));

    public static readonly DependencyProperty TimelineStripHeightProperty =
        DependencyProperty.Register(nameof(TimelineStripHeight), typeof(double), typeof(GifEditorWindow),
            new PropertyMetadata(TimelineThumbHeightBase + TimelineStripExtra));

    public double TimelineItemWidth
    {
        get => (double)GetValue(TimelineItemWidthProperty);
        set => SetValue(TimelineItemWidthProperty, value);
    }

    public double TimelineThumbHeight
    {
        get => (double)GetValue(TimelineThumbHeightProperty);
        set => SetValue(TimelineThumbHeightProperty, value);
    }

    public double TimelineStripHeight
    {
        get => (double)GetValue(TimelineStripHeightProperty);
        set => SetValue(TimelineStripHeightProperty, value);
    }

    private readonly GifRecorder _recorder;
    private readonly AppSettings? _settings;
    private readonly EditorDocument _document;
    private readonly ThumbnailCache _thumbnails = new(ThumbnailWidth);
    private readonly ObservableCollection<TimelineItem> _timelineItems = new();

    /// <summary>Kare ve çizim düzenlemelerinin ortak sırası.</summary>
    private readonly EditHistory _history = new();

    // Kırpma aralığı (dahil)
    private int _rangeStart;
    private int _rangeEnd;

    // Oynatma
    private DispatcherTimer? _playTimer;
    private bool _playing;
    private int _playheadIndex;
    private int _playheadMark = -1;

    private readonly object _prefetchGate = new();
    private int _prefetchGeneration;
    private int _prefetchWorker;
    private int _readyIndex = -1;
    private byte[]? _readyPixels;
    private int _readyIndex2 = -1;
    private byte[]? _readyPixels2;

    private WriteableBitmap? _previewBitmap;
    private int _thumbGeneration;

    private TimeSpan _totalDuration;
    private double _averageDelay;
    private long _byteSize;

    // Dışa aktarma
    private bool _exporting;
    private CancellationTokenSource? _exportCts;

    private double _zoom = 1.0;
    private bool _suppressSelectionSync;
    private bool _fitOnNextLayout = true;

    /// <summary>Uzun süren bir işlem sürerken yeni düzenlemeleri engeller.</summary>
    private bool _busy;

    public GifEditorWindow(GifRecorder recorder, AppSettings? settings = null)
    {
        _recorder = recorder;
        _settings = settings;

        var recording = recorder.DetachPacked();
        var frames = new List<EditorFrame>(recording.Packed.Count);

        for (int i = 0; i < recording.Packed.Count; i++)
        {
            frames.Add(EditorFrame.FromPacked(
                recording.Packed[i],
                recording.FrameByteCount,
                i < recording.FrameDelays.Count ? recording.FrameDelays[i] : 100,
                i < recording.Inputs.Count ? recording.Inputs[i] : new Gif.Input.FrameInput()));
        }

        _document = new EditorDocument(frames, recorder.Width, recorder.Height);
        _rawBytesAtOpen = (long)frames.Count * recording.FrameByteCount;
        _rangeEnd = Math.Max(0, frames.Count - 1);

        // Çizim stilleri ekran alıntısı araçlarıyla ortak hatırlanır.
        _toolStyle = settings?.ToolStyles ?? new ToolStyleMemory();

        InitializeComponent();

        _document.Changed += OnDocumentChanged;
        BuildPanels();
        WireEvents();
        WireAnnotations();

        Timeline.ItemsSource = _timelineItems;
        RefreshDocumentStats();
        RebuildTimeline();

        if (_document.FrameCount > 0)
            SelectFrame(0);

        UpdateChrome();
    }

    private int SelectedIndex => Timeline.SelectedIndex < 0 ? 0 : Timeline.SelectedIndex;

    /// <summary>
    /// Önizlemede görünen kare. Oynatırken seçim sabit kalır, kafa ayrı yürür.
    /// </summary>
    private int CurrentFrame
    {
        get
        {
            int last = Math.Max(0, _document.FrameCount - 1);
            if (_playing)
                return Math.Clamp(_playheadIndex, 0, last);
            int sel = Timeline.SelectedIndex;
            return sel < 0 ? 0 : Math.Min(sel, last);
        }
    }

    /// <summary>Seçili kare indeksleri; seçim yoksa geçerli kare.</summary>
    private List<int> SelectedIndexes()
    {
        var indexes = Timeline.SelectedItems
            .Cast<TimelineItem>()
            .Select(item => _timelineItems.IndexOf(item))
            .Where(i => i >= 0)
            .OrderBy(i => i)
            .ToList();

        if (indexes.Count == 0 && _document.FrameCount > 0)
            indexes.Add(SelectedIndex);

        return indexes;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  OLAY BAĞLAMA
    // ═══════════════════════════════════════════════════════════════════════════

    private void WireEvents()
    {
        TitleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) ToggleMaximize();
            else DragMove();
        };

        MinimizeButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaximizeButton.Click += (_, _) => ToggleMaximize();
        CloseButton.Click += (_, _) => Close();

        UndoButton.Click += (_, _) => Undo();
        RedoButton.Click += (_, _) => Redo();

        DeleteButton.Click += (_, _) => DeleteSelected();
        DuplicateButton.Click += (_, _) => DuplicateSelected();

        ReverseButton.Click += (_, _) => Edit("Ters çevir", FrameOperations.Reverse);

        // Zaman çizelgesi bağlam menüsü — kare işlemleri kareye ait yerde.
        MenuDuplicate.Click += (_, _) => DuplicateSelected();
        MenuDelete.Click += (_, _) => DeleteSelected();
        MenuMoveLeft.Click += (_, _) => MoveSelection(left: true);
        MenuMoveRight.Click += (_, _) => MoveSelection(left: false);
        MenuDeleteBefore.Click += (_, _) => DeleteBefore();
        MenuDeleteAfter.Click += (_, _) => DeleteAfter();
        MenuMarkIn.Click += (_, _) => MarkRangeStart();
        MenuMarkOut.Click += (_, _) => MarkRangeEnd();

        RotateLeftButton.Click += async (_, _) => await RotateAsync(RotateDirection.Left90);
        RotateRightButton.Click += async (_, _) => await RotateAsync(RotateDirection.Right90);
        CropButton.Click += (_, _) => BeginCrop();
        CropApplyButton.Click += async (_, _) => await CropAndRefitAnnotationsAsync();
        CropCancelButton.Click += (_, _) => CancelCrop();

        ExportButton.Click += async (_, _) => await ExportAsync();

        FirstFrameButton.Click += (_, _) => { StopPlayback(); SelectFrame(0); };
        PrevFrameButton.Click += (_, _) => { StopPlayback(); StepFrame(-1); };
        PlayButton.Click += (_, _) => TogglePlayback();
        NextFrameButton.Click += (_, _) => { StopPlayback(); StepFrame(1); };
        LastFrameButton.Click += (_, _) => { StopPlayback(); SelectFrame(_document.FrameCount - 1); };

        MarkInButton.Click += (_, _) => MarkRangeStart();
        MarkOutButton.Click += (_, _) => MarkRangeEnd();
        RangeResetButton.Click += (_, _) => { ResetRange(); UpdateChrome(); };
        TrimButton.Click += (_, _) => TrimToRange();

        ZoomSlider.ValueChanged += (_, e) => ApplyZoom(e.NewValue / 100.0, fromSlider: true);
        ZoomFitButton.Click += (_, _) => ZoomToFit();

        Timeline.SelectionChanged += OnTimelineSelectionChanged;
        Timeline.MouseDoubleClick += OnTimelineDoubleClick;
        Timeline.PreviewMouseLeftButtonDown += OnTimelineDragArm;
        Timeline.PreviewMouseMove += OnTimelineDragMove;
        Timeline.AllowDrop = true;
        Timeline.DragOver += OnTimelineDragOver;
        Timeline.Drop += OnTimelineDrop;
        Timeline.PreviewMouseWheel += OnTimelineZoomWheel;
        ClipScroll.PreviewMouseWheel += OnTimelineZoomWheel;

        CanvasScroll.PreviewMouseWheel += OnCanvasWheel;
        CanvasScroll.SizeChanged += (_, _) => { if (_fitOnNextLayout) ZoomToFit(); };

        // İlk sığdırma yerleşim tamamlandıktan sonra yapılmalı; aksi hâlde
        // görüntü alanı henüz 0 olduğu için ölçek hesaplanamaz.
        // BeginInvoke(method, priority) params-args tuzağına düşmesin (TargetParameterCountException).
        Loaded += (_, _) => Dispatcher.BeginInvoke(() => ZoomToFit(), DispatcherPriority.Loaded);

        CropCanvas.MouseLeftButtonDown += OnCropMouseDown;
        CropCanvas.MouseMove += OnCropMouseMove;
        CropCanvas.MouseLeftButtonUp += OnCropMouseUp;

        PreviewKeyDown += OnWindowKeyDown;
        Closing += OnWindowClosing;
        Closed += (_, _) => ReleaseEditor();
    }

    private bool _released;
    private EditorFrame? _previewFrame;
    private readonly long _rawBytesAtOpen;

    private void ReleaseEditor()
    {
        if (_released)
            return;
        _released = true;

        StopPlayback();
        _exportCts?.Cancel();
        _exportCts?.Dispose();
        _exportCts = null;
        _playTimer?.Stop();
        _playTimer = null;
        CancelPrefetch();
        _thumbGeneration++;

        _document.Changed -= OnDocumentChanged;
        _previewFrame?.ReleaseDecoded();
        _previewFrame = null;

        _previewBitmap = null;
        PreviewImage.Source = null;
        foreach (var item in _timelineItems)
            item.Thumbnail = null;
        _timelineItems.Clear();
        Timeline.ItemsSource = null;
        _thumbnails.Clear();
        _duplicatedFrames.Clear();
        _history.Clear();

        if (_annotationCanvas != null)
        {
            _annotationCanvas.Detach();
            AnnotationHost.Content = null;
            _annotationCanvas = null;
        }

        ClipRows.ItemsSource = null;
        _clipRows.Clear();

        _document.Release();
        _recorder.Dispose();
        if (_rawBytesAtOpen >= 1_000_000)
            MemoryUtil.Collect();
    }

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_exporting)
            e.Cancel = true;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  DÜZENLEME
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Belgeye bir dönüşüm uygular ve geri alma adımı kaydeder.</summary>
    /// <param name="changesFrameCount">
    /// İşlem kare sayısını değiştirmeyi amaçlıyorsa <see langword="true"/>.
    /// Sonuç değişmezse kullanıcıya "değişiklik yok" bildirilir.
    /// </param>
    private void Edit(string label, Func<IReadOnlyList<EditorFrame>, List<EditorFrame>> transform,
        bool changesFrameCount = false, Action<int>? trackShift = null, Action? after = null)
    {
        if (_document.FrameCount == 0)
            return;

        StopPlayback();

        int anchor = SelectedIndex;
        var before = _document.Frames.ToList();
        var result = transform(before);

        if (result.Count == 0)
        {
            SetStatus("İşlem en az bir kare bırakmalı");
            return;
        }

        if (SameSequence(before, result))
        {
            if (changesFrameCount)
                ShowToast($"{label} · değişiklik yok");
            return;
        }

        int beforeCount = before.Count;
        var memento = CaptureClipMemento();
        if (!PushFrameHistory(label, result, _document.Width, _document.Height, memento))
            return;

        int delta = _document.FrameCount - beforeCount;

        // Çoğaltma aynı kare kimliğini iki kez üretir; kendi kaydırmasını kullanır.
        // Silme, taşıma ve ters çevirme kimlik eşlemesiyle gider.
        if (trackShift != null)
        {
            if (delta != 0)
                trackShift(delta);
        }
        else
        {
            RemapClips(before, result);
        }

        ShowToast(delta switch
        {
            > 0 => $"{label} · +{delta} kare",
            < 0 => $"{label} · {-delta} kare silindi",
            _ when changesFrameCount => $"{label} · değişiklik yok",
            _ => label,
        });

        if (after != null)
            after();
        else
            SelectFrame(Math.Min(anchor, _document.FrameCount - 1));
    }

    private static bool SameSequence(IReadOnlyList<EditorFrame> before, IReadOnlyList<EditorFrame> after)
    {
        if (before.Count != after.Count)
            return false;

        for (int i = 0; i < before.Count; i++)
        {
            if (!ReferenceEquals(before[i], after[i]))
                return false;
        }

        return true;
    }

    private bool PushFrameHistory(string label, List<EditorFrame> frames, int width, int height, ClipMemento before)
    {
        int undoBefore = _document.UndoCount;
        _document.Apply(label, frames, width, height);
        if (_document.UndoCount == undoBefore)
            return false;

        _clipUndo.Add(before);
        _clipRedo.Clear();
        while (_clipUndo.Count > _document.UndoCount)
            _clipUndo.RemoveAt(0);

        BalanceHistory(_history.Record(EditScope.Frames));
        return true;
    }

    private void CommitClipOnlyEdit(string label, ClipMemento before, bool toast)
    {
        if (!PushFrameHistory(label, _document.Frames.ToList(), _document.Width, _document.Height, before))
            return;

        if (toast)
            ShowToast(label);
        UpdateChrome();
    }

    /// <summary>Ortak sıra bir kaydı düşürünce belge veya sahne yığınından da düşürür.</summary>
    private void BalanceHistory(EditScope? dropped)
    {
        if (dropped == EditScope.Annotation && _track != null)
        {
            _suppressHistorySync = true;
            try
            {
                while (_track.Scene.UndoDepth > _history.CountOf(EditScope.Annotation))
                    _track.Scene.DropOldestUndo();
            }
            finally
            {
                _suppressHistorySync = false;
            }

            _annotationDepth = _track.Scene.UndoDepth;
        }
        else if (dropped == EditScope.Frames)
        {
            while (_document.UndoCount > _history.CountOf(EditScope.Frames))
            {
                _document.DropOldestUndo();
                if (_clipUndo.Count > 0)
                    _clipUndo.RemoveAt(0);
            }
        }
    }

    /// <summary>
    /// Her kareyi yeniden çizen ağır dönüşümleri arka planda çalıştırır.
    /// </summary>
    /// <remarks>
    /// Döndürme, aynalama ve kırpma her pikseli dolaşır. 1920×1080 ve 60 karede
    /// bu yüz milyonlarca piksel demektir; arayüz iş parçacığında yapılırsa
    /// program yanıt vermez.
    /// </remarks>
    private async Task EditPixelsAsync(string label,
        Func<IReadOnlyList<EditorFrame>, List<EditorFrame>> transform, int width, int height,
        Action? adjustAnnotations = null)
    {
        if (_document.FrameCount == 0 || _busy)
            return;

        StopPlayback();
        int anchor = SelectedIndex;

        var frames = _document.Frames.ToList();
        var memento = CaptureClipMemento();
        int oldWidth = _document.Width;
        int oldHeight = _document.Height;
        BeginBusy($"{label}…");

        try
        {
            var result = await Task.Run(() => transform(frames)).ConfigureAwait(false);

            await Dispatcher.InvokeAsync(() =>
            {
                if (SameSequence(frames, result) && width == oldWidth && height == oldHeight)
                    return;

                if (!PushFrameHistory(label, result, width, height, memento))
                    return;

                adjustAnnotations?.Invoke();
                if (adjustAnnotations == null)
                    _track.Scene.CanvasSize = new SKSize(width, height);

                _annotationCanvas?.InvalidateVisual();
                SetStatus($"{label} · {width}×{height}");
                SelectFrame(Math.Min(anchor, _document.FrameCount - 1));
            });
        }
        finally
        {
            await Dispatcher.InvokeAsync(EndBusy);
        }
    }

    /// <summary>Uzun süren işlem boyunca girdiyi kilitler ve durum gösterir.</summary>
    private void BeginBusy(string status)
    {
        _busy = true;
        Toolbar.IsEnabled = false;
        SidePanel.IsEnabled = false;
        Timeline.IsEnabled = false;
        Cursor = Cursors.Wait;
        BusyBar.Visibility = Visibility.Visible;
        SetStatus(status);
    }

    private void EndBusy()
    {
        _busy = false;
        Toolbar.IsEnabled = true;
        SidePanel.IsEnabled = true;
        Timeline.IsEnabled = true;
        Cursor = Cursors.Arrow;
        BusyBar.Visibility = Visibility.Collapsed;
        UpdateChrome();
    }

    /// <summary>
    /// En son yapılan işlemi geri alır — kare mi çizim mi olduğuna bakmaksızın.
    /// Belge veya sahne gerçekten dönemediyse bildirim yok.
    /// </summary>
    private void Undo()
    {
        StopPlayback();

        switch (_history.NextUndo)
        {
            case EditScope.Frames:
                if (!UndoFrames())
                    return;
                break;

            case EditScope.Annotation:
                if (_track == null || !_track.Scene.CanUndo)
                    return;
                _history.PopUndo();
                UndoAnnotation();
                ShowToast("Geri alındı: çizim");
                break;

            default:
                return;
        }

        UpdateChrome();
    }

    private bool UndoFrames()
    {
        if (!_document.CanUndo)
            return false;

        string label = _document.UndoLabel ?? "Kare düzenlemesi";
        ClipMemento? previous = null;
        if (_clipUndo.Count > 0)
        {
            _clipRedo.Add(CaptureClipMemento());
            previous = _clipUndo[^1];
            _clipUndo.RemoveAt(_clipUndo.Count - 1);
        }

        if (!_document.Undo())
        {
            if (previous != null)
            {
                _clipUndo.Add(previous);
                _clipRedo.RemoveAt(_clipRedo.Count - 1);
            }

            return false;
        }

        if (previous != null)
            RestoreClipMemento(previous);

        _history.PopUndo();
        ShowToast($"Geri alındı: {label}");
        return true;
    }

    private void Redo()
    {
        StopPlayback();

        switch (_history.NextRedo)
        {
            case EditScope.Frames:
                if (!RedoFrames())
                    return;
                break;

            case EditScope.Annotation:
                if (_track == null || !_track.Scene.CanRedo)
                    return;
                _history.PopRedo();
                RedoAnnotation();
                ShowToast("Yinelendi: çizim");
                break;

            default:
                return;
        }

        UpdateChrome();
    }

    private bool RedoFrames()
    {
        if (!_document.CanRedo)
            return false;

        string label = _document.RedoLabel ?? "kare düzenlemesi";
        ClipMemento? next = null;
        if (_clipRedo.Count > 0)
        {
            _clipUndo.Add(CaptureClipMemento());
            next = _clipRedo[^1];
            _clipRedo.RemoveAt(_clipRedo.Count - 1);
        }

        if (!_document.Redo())
        {
            if (next != null)
            {
                _clipRedo.Add(next);
                _clipUndo.RemoveAt(_clipUndo.Count - 1);
            }

            return false;
        }

        if (next != null)
            RestoreClipMemento(next);

        _history.PopRedo();
        ShowToast($"Yinelendi: {label}");
        return true;
    }

    private void DeleteSelected()
    {
        if (_playing && (_annotationCanvas?.Selection.Count ?? 0) == 0)
        {
            DeleteVisibleFrame();
            return;
        }

        if (TryDeleteAnnotationSelection())
            return;

        DeleteFrames(SelectedIndexes());
    }

    /// <summary>Oynatmayı durdurur ve ekranda görünen kareyi siler.</summary>
    private void DeleteVisibleFrame()
    {
        if (_document.FrameCount == 0)
            return;

        int index = Math.Clamp(_playheadIndex, 0, _document.FrameCount - 1);
        StopPlayback();
        SelectFrame(index);
        DeleteFrames(new[] { index });
    }

    private void DeleteFrames(IReadOnlyList<int> indexes)
    {
        var selection = indexes
            .Where(i => i >= 0 && i < _document.FrameCount)
            .Distinct()
            .OrderBy(i => i)
            .ToList();

        if (selection.Count == 0)
            return;

        if (selection.Count >= _document.FrameCount)
        {
            SetStatus("Tüm kareler silinemez");
            return;
        }

        int before = _document.FrameCount;
        var keep = NeighborsAfterRemoval(selection, before);
        Edit($"{selection.Count} kare sil", f => FrameOperations.Remove(f, selection, CurrentDelayMode()),
            after: () =>
            {
                if (keep.Count > 0)
                    SelectFrames(keep);
                else
                    SelectFrame(0);
            });
    }

    /// <summary>Silinen her ardışık bloktan sağ komşu, yoksa sol komşu seçili kalır.</summary>
    private static List<int> NeighborsAfterRemoval(IReadOnlyList<int> removed, int count)
    {
        var gone = new HashSet<int>(removed);
        var runs = new List<(int Start, int End)>();
        int? runStart = null;
        int prev = -2;

        foreach (int index in gone.OrderBy(i => i))
        {
            if (runStart == null || index != prev + 1)
            {
                if (runStart != null)
                    runs.Add((runStart.Value, prev));
                runStart = index;
            }

            prev = index;
        }

        if (runStart != null)
            runs.Add((runStart.Value, prev));

        var selected = new List<int>();
        foreach (var (start, end) in runs)
        {
            int chosen = -1;
            if (end + 1 < count && !gone.Contains(end + 1))
                chosen = end + 1;
            else if (start - 1 >= 0 && !gone.Contains(start - 1))
                chosen = start - 1;

            if (chosen < 0)
                continue;

            int neu = chosen - gone.Count(i => i < chosen);
            if (!selected.Contains(neu))
                selected.Add(neu);
        }

        return selected;
    }

    /// <summary>Bağlama göre çoğaltır: çizim nesnesi seçiliyse nesneyi, değilse kareyi.</summary>
    private void DuplicateSelected()
    {
        if (TryDuplicateAnnotationSelection())
            return;

        var sources = SelectedIndexes();
        Edit("Çoğalt", f => FrameOperations.Duplicate(f, sources),
            trackShift: _ => ShiftTracksForDuplicatedFrames(sources));

        // Çoğaltılan kareler kaynağın çizimlerini de göstermeli.
        ExtendClipsForDuplicatedFrames(sources);
        MarkFramesDuplicated(sources);
        ShowToast(sources.Count == 1 ? "Kare çoğaltıldı" : $"{sources.Count} kare çoğaltıldı");
    }

    private void DeleteBefore()
    {
        if (_document.FrameCount == 0)
            return;

        int index = SelectedIndexes().Min();
        Edit("Öncekileri sil", f => FrameOperations.RemoveBefore(f, index, CurrentDelayMode()),
            after: () => SelectFrame(0));
    }

    private void DeleteAfter()
    {
        if (_document.FrameCount == 0)
            return;

        int index = SelectedIndexes().Max();
        Edit("Sonrakileri sil", f => FrameOperations.RemoveAfter(f, index, CurrentDelayMode()),
            after: () => SelectFrame(Math.Min(index, Math.Max(0, _document.FrameCount - 1))));
    }

    internal void MergeSelectedFrames()
    {
        var indexes = SelectedIndexes().Distinct().OrderBy(i => i).ToList();
        bool contiguous = indexes.Count >= 2;
        for (int i = 1; contiguous && i < indexes.Count; i++)
            contiguous = indexes[i] == indexes[0] + i;

        if (!contiguous)
        {
            ShowToast("Birleştirmek için ardışık kareler seçin");
            return;
        }

        int first = indexes[0];
        long sum = 0;
        foreach (int index in indexes)
        {
            if (index >= 0 && index < _document.FrameCount)
                sum += _document.Frames[index].Delay;
        }

        int delay = (int)Math.Min(sum, 65535L * 10);
        var remove = indexes.Skip(1).ToList();
        Edit("Kareleri birleştir", frames =>
        {
            var timed = FrameOperations.SetDelay(frames, new[] { first }, delay);
            return FrameOperations.Remove(timed, remove, DelayMergeMode.Discard);
        }, after: () => SelectFrame(Math.Min(first, Math.Max(0, _document.FrameCount - 1))));
    }

    internal void SplitCurrentFrame()
    {
        if (_document.FrameCount == 0)
            return;

        if (_playing)
        {
            int play = Math.Clamp(_playheadIndex, 0, _document.FrameCount - 1);
            StopPlayback();
            SelectFrame(play);
        }

        int index = SelectedIndex;
        var sources = new[] { index };
        Edit("Kareyi böl", frames => FrameOperations.SplitAt(frames, index),
            trackShift: _ => ShiftTracksForDuplicatedFrames(sources),
            after: () =>
            {
                ExtendClipsForDuplicatedFrames(sources);
                MarkFramesDuplicated(sources);
                SelectFrame(index);
            });
    }

    private void MarkRangeStart()
    {
        _rangeStart = Math.Min(SelectedIndex, _rangeEnd);
        UpdateChrome();
    }

    private void MarkRangeEnd()
    {
        _rangeEnd = Math.Max(SelectedIndex, _rangeStart);
        UpdateChrome();
    }

    private void MoveSelection(bool left)
    {
        var selection = SelectedIndexes();
        Edit(left ? "Sola taşı" : "Sağa taşı",
            f => left ? FrameOperations.MoveLeft(f, selection) : FrameOperations.MoveRight(f, selection),
            after: () =>
            {
                var moved = selection
                    .Select(i => Math.Clamp(left ? i - 1 : i + 1, 0, _document.FrameCount - 1))
                    .Distinct()
                    .ToList();
                SelectFrames(moved);
            });
    }

    private async Task RotateAsync(RotateDirection direction)
    {
        int sw = _document.Width, sh = _document.Height;
        var (w, h) = ImageOperations.SizeAfterRotate(sw, sh, direction);

        await EditPixelsAsync(direction == RotateDirection.Left90 ? "Sola döndür" : "Sağa döndür",
            f => ImageOperations.Rotate(f, sw, sh, direction), w, h,
            () => ApplyRotateToAnnotations(direction, sw, sh, w, h));
    }

    private void ApplyRotateToAnnotations(RotateDirection direction, int oldWidth, int oldHeight, int newWidth, int newHeight)
    {
        SKPoint Map(SKPoint point) => direction switch
        {
            RotateDirection.Right90 => new SKPoint(oldHeight - point.Y, point.X),
            RotateDirection.Left90 => new SKPoint(point.Y, oldWidth - point.X),
            _ => new SKPoint(oldWidth - point.X, oldHeight - point.Y),
        };

        float delta = direction switch
        {
            RotateDirection.Right90 => 90f,
            RotateDirection.Left90 => -90f,
            _ => 180f,
        };

        _track.ApplyGeometry(Map, delta, 1f, new SKSize(newWidth, newHeight));
    }

    private async Task CropAndRefitAnnotationsAsync()
    {
        var rect = CurrentCropRect();
        if (rect is not { Width: >= 2, Height: >= 2 })
        {
            SetStatus("Önce sürükleyerek bir alan seçin");
            return;
        }

        int sourceWidth = _document.Width;
        int sourceHeight = _document.Height;
        var area = rect.Value;
        CancelCrop();

        await EditPixelsAsync("Kırp",
            frames => ImageOperations.Crop(frames, sourceWidth, sourceHeight, area),
            area.Width, area.Height,
            () => _track.ApplyGeometry(
                point => new SKPoint(point.X - area.X, point.Y - area.Y),
                0f, 1f, new SKSize(area.Width, area.Height)));

        SetExportSize(area.Width, area.Height);
        ZoomToFit();
    }

    private void TrimToRange()
    {
        ClampRange();

        if (_rangeStart == 0 && _rangeEnd == _document.FrameCount - 1)
        {
            SetStatus("Aralık tüm kareleri kapsıyor");
            return;
        }

        int start = _rangeStart, end = _rangeEnd;
        Edit("Aralığa kırp", f => FrameOperations.Trim(f, start, end));
        ResetRange();
        SelectFrame(0);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  BELGE DEĞİŞİMİ
    // ═══════════════════════════════════════════════════════════════════════════

    private void OnDocumentChanged()
    {
        CancelPrefetch();
        ClampRange();
        if (_track != null)
            _track.Scene.CanvasSize = new SKSize(_document.Width, _document.Height);
        RefreshDocumentStats();
        RebuildTimeline();
        UpdateChrome();
        UpdatePreview();
    }

    /// <summary>Süre ve bayt toplamı belge değişmeden aynı kalır.</summary>
    private void RefreshDocumentStats()
    {
        var snapshot = _document.Current;
        _totalDuration = snapshot.TotalDuration;
        _averageDelay = snapshot.AverageDelay;
        _byteSize = snapshot.ByteSize;
    }

    /// <summary>
    /// Zaman çizelgesini belgeyle eşitler.
    /// </summary>
    /// <remarks>
    /// Küçük resimler piksel dizisine göre önbelleklendiği için sıralama
    /// işlemleri (ters çevirme, taşıma, silme, çoğaltma) yeniden çizim
    /// gerektirmez; yalnızca kutuların içeriği güncellenir.
    /// </remarks>
    private void RebuildTimeline()
    {
        var frames = _document.Frames;
        _thumbnails.SetFrameSize(_document.Width, _document.Height);

        // Kutu sayısını eşitle. Koleksiyon gözlemlenebilir olduğu için
        // Items.Refresh() gerekmez; tam yenileme tüm kapsayıcıları atardı.
        while (_timelineItems.Count > frames.Count)
            _timelineItems.RemoveAt(_timelineItems.Count - 1);

        while (_timelineItems.Count < frames.Count)
            _timelineItems.Add(new TimelineItem());

        int generation = ++_thumbGeneration;
        var pending = new List<(int Index, EditorFrame Frame)>();

        for (int i = 0; i < frames.Count; i++)
        {
            var item = _timelineItems[i];
            item.Number = i + 1;
            item.Delay = frames[i].Delay;
            item.IsDuplicate = _duplicatedFrames.Contains(frames[i]);

            if (_thumbnails.TryGet(frames[i], out var ready) && ready != null)
                item.Thumbnail = ready;
            else
            {
                item.Thumbnail = _thumbnails.Placeholder;
                pending.Add((i, frames[i]));
            }
        }

        RefreshPlayheadMarks();
        Dispatcher.BeginInvoke(PaintTimelineRange, DispatcherPriority.Background);

        if (pending.Count > 0)
            ScheduleThumbnails(pending, generation, _document.Width, _document.Height);
    }

    /// <summary>
    /// Küçük resimleri arka planda, görünür olanlardan başlayarak üretir.
    /// UI iş parçacığı tam kare açmaz.
    /// </summary>
    private void ScheduleThumbnails(List<(int Index, EditorFrame Frame)> pending, int generation, int width, int height)
    {
        int firstVisible = 0;
        var scroll = _timelineScroll ?? FindScrollViewer(Timeline);
        double slot = FrameSlotWidth;
        if (slot <= 1)
            slot = TimelineItemWidth + 4;

        if (scroll != null && slot > 1 && scroll.ViewportWidth > 1)
            firstVisible = Math.Max(0, (int)(scroll.HorizontalOffset / slot));

        pending.Sort((a, b) => Math.Abs(a.Index - firstVisible).CompareTo(Math.Abs(b.Index - firstVisible)));

        Task.Run(() =>
        {
            foreach (var job in pending)
            {
                if (generation != Volatile.Read(ref _thumbGeneration) || _released)
                    return;

                if (!_thumbnails.TryScale(job.Frame, width, height, out var bgra, out int dstW, out int dstH))
                    continue;

                var captured = job;
                var pixels = bgra;
                int tw = dstW;
                int th = dstH;

                try
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (generation != _thumbGeneration || _released)
                            return;
                        if (captured.Index < 0 || captured.Index >= _timelineItems.Count || captured.Index >= _document.FrameCount)
                            return;
                        if (!ReferenceEquals(_document.Frames[captured.Index], captured.Frame))
                            return;

                        _timelineItems[captured.Index].Thumbnail = _thumbnails.Store(captured.Frame, pixels, tw, th);
                    }, DispatcherPriority.Background);
                }
                catch (InvalidOperationException)
                {
                    return;
                }
            }
        });
    }

    private void UpdatePreview()
    {
        if (_document.FrameCount == 0)
        {
            _previewBitmap = null;
            PreviewImage.Source = null;
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }

        EmptyHint.Visibility = Visibility.Collapsed;

        int index = Math.Clamp(CurrentFrame, 0, _document.FrameCount - 1);
        var frame = _document.Frames[index];

        if (_playing)
        {
            BlitPlaybackFrame(index);
            return;
        }

        // Etkin katman tuvalde canlı düzenlendiği için burada yalnızca
        // diğer katmanlar karenin üzerine işlenir; aksi hâlde çizim iki kez görünür.
        if (!ReferenceEquals(_previewFrame, frame))
        {
            _previewFrame?.ReleaseDecoded();
            _previewFrame = frame;
        }

        Blit(ComposePreviewPixels(frame.Pixels, index));
        ApplyZoom(_zoom);
        DrawPreviewOverlay(frame);
        RefreshClips();
        UpdateAnnotationVisibility();
    }

    /// <summary>Önizleme bitmap'ini yeniden kullanır; her karede yeni kaynak açmaz.</summary>
    private void Blit(byte[] pixels)
    {
        int w = _document.Width;
        int h = _document.Height;
        int stride = w * 4;
        if (w <= 0 || h <= 0 || pixels.Length < stride * h)
            return;

        if (_previewBitmap == null || _previewBitmap.PixelWidth != w || _previewBitmap.PixelHeight != h)
        {
            _previewBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            PreviewImage.Source = _previewBitmap;
        }

        _previewBitmap.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  SEÇİM
    // ═══════════════════════════════════════════════════════════════════════════

    private void SelectFrame(int index)
    {
        if (_document.FrameCount == 0)
            return;

        index = Math.Clamp(index, 0, _document.FrameCount - 1);

        _suppressSelectionSync = true;
        Timeline.SelectedIndex = index;
        _suppressSelectionSync = false;

        _playheadIndex = index;
        RefreshPlayheadMarks();
        Timeline.ScrollIntoView(_timelineItems[index]);

        UpdatePreview();
        UpdateChrome();
    }

    private void SelectFrames(IReadOnlyList<int> indexes)
    {
        if (indexes.Count == 0)
            return;

        _suppressSelectionSync = true;
        Timeline.SelectedItems.Clear();

        foreach (int i in indexes.Where(i => i >= 0 && i < _timelineItems.Count))
            Timeline.SelectedItems.Add(_timelineItems[i]);

        _suppressSelectionSync = false;

        _playheadIndex = Math.Clamp(indexes[0], 0, _timelineItems.Count - 1);
        RefreshPlayheadMarks();
        Timeline.ScrollIntoView(_timelineItems[_playheadIndex]);
        UpdatePreview();
        UpdateChrome();
    }

    private void StepFrame(int delta) => SelectFrame(SelectedIndex + delta);

    /// <summary>
    /// Çoğaltmayla üretilen kareleri işaretler.
    /// </summary>
    /// <remarks>
    /// Kopya kareler kaynağıyla birebir aynı göründüğü için şeritte
    /// ayırt edilmeleri gerekir; aksi hâlde hangisinin eklendiği anlaşılmaz.
    /// </remarks>
    private void MarkFramesDuplicated(IReadOnlyList<int> sourceFrames)
    {
        for (int i = 0; i < sourceFrames.Count; i++)
        {
            // Kopya, kaynağın hemen ardındadır; önceki eklemeler indisi kaydırır.
            int copy = sourceFrames[i] + i + 1;

            if (copy >= 0 && copy < _timelineItems.Count)
                _duplicatedFrames.Add(_document.Frames[copy]);
        }

        RefreshDuplicateMarks();
    }

    /// <summary>Çoğaltma sonucu üretilen kareler.</summary>
    private readonly HashSet<EditorFrame> _duplicatedFrames = new(ReferenceEqualityComparer.Instance);

    private void RefreshDuplicateMarks()
    {
        var frames = _document.Frames;

        for (int i = 0; i < _timelineItems.Count && i < frames.Count; i++)
            _timelineItems[i].IsDuplicate = _duplicatedFrames.Contains(frames[i]);
    }

    // ─── Kare üzerindeki eylem düğmeleri ──────────────────────────────────────

    private void FrameDuplicate_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        int index = IndexOfChip(sender);
        if (index < 0)
            return;

        var sources = new[] { index };
        Edit("Kare çoğalt", f => FrameOperations.Duplicate(f, sources),
            trackShift: _ => ShiftTracksForDuplicatedFrames(sources));
        ExtendClipsForDuplicatedFrames(sources);
        MarkFramesDuplicated(sources);
        SelectFrame(index + 1);
    }

    private void FrameDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        int index = IndexOfChip(sender);
        if (index < 0 || _document.FrameCount <= 1)
            return;

        if (_playing)
            StopPlayback();

        DeleteFrames(new[] { index });
    }

    /// <summary>Kare üzerindeki düğmenin ait olduğu kare sırasını bulur.</summary>
    private int IndexOfChip(object sender)
        => sender is FrameworkElement { Tag: TimelineItem item } ? _timelineItems.IndexOf(item) : -1;

    private void OnTimelineSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionSync)
            return;

        if (_playing)
            StopPlayback();

        _playheadIndex = SelectedIndex;
        RefreshPlayheadMarks();
        UpdatePreview();
        UpdateChrome();
    }

    // ─── Aralık ───────────────────────────────────────────────────────────────

    private void ResetRange()
    {
        _rangeStart = 0;
        _rangeEnd = Math.Max(0, _document.FrameCount - 1);
    }

    private void ClampRange()
    {
        int last = Math.Max(0, _document.FrameCount - 1);
        _rangeEnd = Math.Clamp(_rangeEnd, 0, last);
        _rangeStart = Math.Clamp(_rangeStart, 0, _rangeEnd);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  OYNATMA
    // ═══════════════════════════════════════════════════════════════════════════

    private void TogglePlayback()
    {
        if (_playing) StopPlayback();
        else StartPlayback();
    }

    private void StartPlayback()
    {
        if (_document.FrameCount < 2)
            return;

        _playing = true;
        ClampRange();
        _playheadIndex = Math.Clamp(SelectedIndex, _rangeStart, _rangeEnd);
        RefreshPlayheadMarks();
        _previewFrame?.ReleaseDecoded();
        _previewFrame = null;
        SchedulePrefetch(_playheadIndex);
        PlayIcon.Data = (Geometry)FindResource("IconPause");
        PlayIcon.Fill = Brushes.Transparent;

        _playTimer ??= new DispatcherTimer(DispatcherPriority.Render);
        if (_playTimer.Tag == null)
        {
            _playTimer.Tag = true;
            _playTimer.Tick += (_, _) => AdvancePlayback();
        }

        _playTimer.Interval = TimeSpan.FromMilliseconds(CurrentDelay(CurrentFrame));
        _playTimer.Start();
    }

    private void AdvancePlayback()
    {
        if (!_playing || _document.FrameCount == 0)
        {
            StopPlayback();
            return;
        }

        if (_playheadIndex < _rangeStart)
            _playheadIndex = _rangeStart - 1;

        int next = _playheadIndex + 1;

        // Aralık işaretlenmişse yalnızca o bölümü oynat.
        if (next < _rangeStart)
            next = _rangeStart;

        if (next > _rangeEnd || next >= _document.FrameCount)
        {
            if (LoopCheck.IsChecked != true)
            {
                StopPlayback();
                return;
            }

            next = _rangeStart;
        }

        _playheadIndex = next;
        RefreshPlayheadMarks();
        KeepPlayheadVisible(next);
        BlitPlaybackFrame(next);
        UpdatePlaybackChrome();
        SchedulePrefetch(next);
        _playTimer!.Interval = TimeSpan.FromMilliseconds(CurrentDelay(next));
    }

    /// <summary>
    /// Oynatma karesini basar. Piksel hazırsa UI yalnızca yazar; değilse açma
    /// iş parçacığı havuzunda kalır.
    /// </summary>
    private void BlitPlaybackFrame(int index)
    {
        if (index < 0 || index >= _document.FrameCount)
            return;

        byte[]? pixels = TakePrefetch(index);
        if (pixels == null)
        {
            var frame = _document.Frames[index];
            var packed = frame.Packed;
            int length = frame.RawLength;
            pixels = Task.Run(() => FrameStore.Decompress(packed, length)).GetAwaiter().GetResult();
        }

        Blit(pixels);
        DrawPreviewOverlay(_document.Frames[index]);
        UpdateAnnotationVisibility();
    }

    private bool TryNextPlaybackIndex(int index, out int next)
    {
        next = index + 1;
        if (next > _rangeEnd || next >= _document.FrameCount)
        {
            if (LoopCheck.IsChecked != true)
                return false;
            next = _rangeStart;
        }

        return next >= 0 && next < _document.FrameCount;
    }

    private void SchedulePrefetch(int shownIndex)
    {
        if (!_playing || _released)
            return;

        if (!TryNextPlaybackIndex(shownIndex, out int first))
            return;

        bool secondOk = TryNextPlaybackIndex(first, out int second);
        if (HasPrefetch(first) && (!secondOk || second == first || HasPrefetch(second)))
            return;

        // Tek açma işi: her tik yeni bir tam kare yığını başlatmasın.
        if (Interlocked.CompareExchange(ref _prefetchWorker, 1, 0) != 0)
            return;

        int generation = Volatile.Read(ref _prefetchGeneration);
        var frames = _document.Frames;
        var packedA = frames[first].Packed;
        int lenA = frames[first].RawLength;
        byte[]? packedB = null;
        int lenB = 0;
        if (secondOk && second != first)
        {
            packedB = frames[second].Packed;
            lenB = frames[second].RawLength;
        }

        Task.Run(() =>
        {
            try
            {
                if (generation != Volatile.Read(ref _prefetchGeneration))
                    return;

                var pixelsA = FrameStore.Decompress(packedA, lenA);
                byte[]? pixelsB = null;
                if (packedB != null)
                {
                    if (generation != Volatile.Read(ref _prefetchGeneration))
                        return;
                    pixelsB = FrameStore.Decompress(packedB, lenB);
                }

                if (generation != Volatile.Read(ref _prefetchGeneration))
                    return;

                lock (_prefetchGate)
                {
                    if (generation != _prefetchGeneration)
                        return;

                    _readyIndex = first;
                    _readyPixels = pixelsA;
                    if (pixelsB != null)
                    {
                        _readyIndex2 = second;
                        _readyPixels2 = pixelsB;
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _prefetchWorker, 0);
            }
        });
    }

    private bool HasPrefetch(int index)
    {
        lock (_prefetchGate)
            return (_readyIndex == index && _readyPixels != null) || (_readyIndex2 == index && _readyPixels2 != null);
    }

    private byte[]? TakePrefetch(int index)
    {
        lock (_prefetchGate)
        {
            if (_readyIndex == index && _readyPixels != null)
            {
                var pixels = _readyPixels;
                _readyPixels = null;
                _readyIndex = -1;
                return pixels;
            }

            if (_readyIndex2 == index && _readyPixels2 != null)
            {
                var pixels = _readyPixels2;
                _readyPixels2 = null;
                _readyIndex2 = -1;
                return pixels;
            }
        }

        return null;
    }

    private void CancelPrefetch()
    {
        Interlocked.Increment(ref _prefetchGeneration);
        lock (_prefetchGate)
        {
            _readyIndex = -1;
            _readyPixels = null;
            _readyIndex2 = -1;
            _readyPixels2 = null;
        }
    }

    private void StopPlayback()
    {
        if (!_playing)
            return;

        _playing = false;
        _playTimer?.Stop();
        CancelPrefetch();
        StopPlayheadFollow();
        PlayIcon.Data = (Geometry)FindResource("IconPlay");
        PlayIcon.Fill = (Brush)FindResource("AccentBrush");
        RefreshPlayheadMarks();
        UpdatePreview();
        UpdateChrome();
    }

    private int CurrentDelay(int index)
        => index >= 0 && index < _document.FrameCount
            ? FrameOperations.PlaybackDelayMs(_document.Frames[index].Delay)
            : 100;

    // ═══════════════════════════════════════════════════════════════════════════
    //  YAKINLAŞTIRMA
    // ═══════════════════════════════════════════════════════════════════════════

    private void ApplyZoom(double zoom, bool fromSlider = false)
    {
        EnsureCanvasNavigation();
        _zoom = Math.Clamp(zoom, 0.1, 4.0);

        if (!fromSlider && Math.Abs(ZoomSlider.Value - _zoom * 100) > 0.5)
        {
            ZoomSlider.ValueChanged -= OnZoomSliderChanged;
            ZoomSlider.Value = _zoom * 100;
            ZoomSlider.ValueChanged += OnZoomSliderChanged;
        }

        double width = _document.Width * _zoom;
        double height = _document.Height * _zoom;

        // Görüntü, kaplama ve kırpma tuvali aynı boyutta olmalı; kırpma
        // koordinatları bu eşitliğe dayanır.
        PreviewImage.Width = width;
        PreviewImage.Height = height;
        CanvasSurface.Width = width;
        CanvasSurface.Height = height;
        LayoutAnnotationCanvas(width, height);

        // Satır içi metin düzenlenirken yakınlaştırma değişirse caret katmanı
        // de canlı çizilen TextItem ile aynı ölçekte kalmalı.
        if (_textBox != null && _editingTextItem != null)
        {
            _textBox.FontSize = Math.Max(8, _editingTextItem.FontSize * _zoom);
            PlaceTextBox();
        }

        ZoomLabel.Text = $"%{_zoom * 100:0}";

        if (fromSlider)
            _fitOnNextLayout = false;
    }

    private void OnZoomSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        => ApplyZoom(e.NewValue / 100.0, fromSlider: true);

    private void ZoomToFit()
    {
        if (_document.Width <= 0 || _document.Height <= 0)
            return;

        // Kenar boşluğu + kenarlık payı düşülür ki görüntü kırpılmadan otursun.
        double available = CanvasScroll.ViewportWidth - 44;
        double availableHeight = CanvasScroll.ViewportHeight - 44;

        if (available <= 0 || availableHeight <= 0)
            return;

        // Büyütme yok; küçük kayıtlar gerçek boyutunda kalsın.
        double fit = Math.Min(1.0, Math.Min(available / _document.Width, availableHeight / _document.Height));
        ApplyZoom(fit);
        _fitOnNextLayout = true;
    }

    private void OnCanvasWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0)
            return;

        e.Handled = true;
        ApplyZoomAtCursor(_zoom * (e.Delta > 0 ? 1.1 : 1 / 1.1), e.GetPosition(CanvasScroll));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  DURUM ÇUBUĞU
    // ═══════════════════════════════════════════════════════════════════════════

    private void SetStatus(string text) => StatusLabel.Text = text;

    /// <summary>
    /// Kısa süreli bildirim gösterir.
    /// </summary>
    /// <remarks>
    /// Kısayolla yapılan işlemler durum çubuğunda gözden kaçtığı için tuvalin
    /// üzerinde de doğrulanır.
    /// </remarks>
    private void ShowToast(string text)
    {
        SetStatus(text);
        ToastText.Text = text;

        // Süren solma animasyonu temizlenmeli. Aksi hâlde animasyon değeri
        // Opacity'yi ele geçirir ve sonraki atamalar hiçbir etki yapmaz —
        // ilk bildirimden sonrakiler görünmez olur.
        Toast.BeginAnimation(OpacityProperty, null);
        Toast.Opacity = 1;
        Toast.Visibility = Visibility.Visible;

        _toastTimer ??= CreateToastTimer();
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private DispatcherTimer CreateToastTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };

        timer.Tick += (_, _) =>
        {
            timer.Stop();

            var fade = new DoubleAnimation
            {
                To = 0,
                Duration = TimeSpan.FromMilliseconds(300),
                FillBehavior = FillBehavior.Stop,
            };

            // Animasyon bitince görünürlüğü kapat; sonraki gösterim temiz başlasın.
            fade.Completed += (_, _) =>
            {
                Toast.BeginAnimation(OpacityProperty, null);
                Toast.Opacity = 0;
                Toast.Visibility = Visibility.Collapsed;
            };

            Toast.BeginAnimation(OpacityProperty, fade);
        };

        return timer;
    }

    private DispatcherTimer? _toastTimer;

    private void UpdateChrome()
    {
        int count = _document.FrameCount;

        TitleSummary.Text = $"{_document.Width}×{_document.Height}  ·  {_totalDuration.TotalSeconds:0.0} sn";

        UndoButton.IsEnabled = _history.CanUndo;
        RedoButton.IsEnabled = _history.CanRedo;
        UndoButton.ToolTip = _history.NextUndo == EditScope.Annotation
            ? "Geri al: çizim (Ctrl+Z)"
            : _history.CanUndo ? $"Geri al: {_document.UndoLabel} (Ctrl+Z)" : "Geri al (Ctrl+Z)";
        RedoButton.ToolTip = _history.CanRedo ? "Yinele (Ctrl+Y)" : "Yinele (Ctrl+Y)";

        bool hasFrames = count > 0;
        DeleteButton.IsEnabled = hasFrames && count > 1;
        DuplicateButton.IsEnabled = hasFrames;
        ReverseButton.IsEnabled = count > 1;
        ExportButton.IsEnabled = hasFrames && !_exporting;

        ClampRange();

        // Aralık tüm kareleri kapsıyorsa göstermenin anlamı yok.
        bool partialRange = count > 0 && (_rangeStart > 0 || _rangeEnd < count - 1);
        RangeLabel.Text = partialRange ? $"{_rangeStart + 1}–{_rangeEnd + 1}" : "";
        TrimButton.Visibility = partialRange ? Visibility.Visible : Visibility.Collapsed;
        RangeResetButton.Visibility = partialRange ? Visibility.Visible : Visibility.Collapsed;

        FrameCountLabel.Text = count switch
        {
            0 => "—",
            1 => "1 kare",
            _ => $"{count} kare",
        };

        StatsLabel.Text = count == 0 ? "" : $"{CurrentFrame + 1} / {count}";
        StatsLabel.ToolTip = count == 0
            ? null
            : $"Toplam {_totalDuration.TotalSeconds:0.0} sn · ortalama {_averageDelay:0} ms · " +
              $"bellek {_byteSize / (1024.0 * 1024.0):0.0} MB";

        UpdateEstimate();
        UpdatePanelState();
        UpdateShortDelayHint();
        PaintTimelineRange();
    }

    private const string BrowserDelayWarning = "Tarayıcı bu kareyi yaklaşık 100 ms gösterebilir";

    private void UpdateShortDelayHint()
    {
        if (_exporting || _busy || _document.FrameCount == 0 || Toast.Visibility == Visibility.Visible)
            return;

        int delay = _document.Frames[Math.Clamp(CurrentFrame, 0, _document.FrameCount - 1)].Delay;
        if (delay <= 10)
            StatusLabel.Text = BrowserDelayWarning;
        else if (StatusLabel.Text == BrowserDelayWarning)
            StatusLabel.Text = "";
    }

    /// <summary>Oynatma tikinde yalnızca kare numarasını yazar; toplamlar önbellektedir.</summary>
    private void UpdatePlaybackChrome()
    {
        int count = _document.FrameCount;
        StatsLabel.Text = count == 0 ? "" : $"{CurrentFrame + 1} / {count}";
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  KLAVYE
    // ═══════════════════════════════════════════════════════════════════════════

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (_exporting)
        {
            if (e.Key == Key.Escape) CancelExport();
            e.Handled = true;
            return;
        }

        bool ctrl = (Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0;
        bool alt = (Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Alt) != 0;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Satır içi düzenleme açıkken pencere kısayolları TextBox'ın odağını
        // veya metnini ele geçirmemeli. Esc mevcut metni onaylayıp kapatır.
        if (IsTextEditing)
        {
            if (key == Key.Escape)
            {
                CommitTextEdit();
                e.Handled = true;
            }

            return;
        }

        // Metin kutusundayken kısayollar araya girmesin.
        if (Keyboard.FocusedElement is TextBox)
            return;

        // Bir çizim nesnesi seçiliyken Sil/oklar/geri al nesneye uygulanmalı,
        // kareye değil. Aksi hâlde kullanıcı nesneyi silmek isterken kare siliniyor.
        if (HandleAnnotationKey(key, ctrl, shift))
        {
            e.Handled = true;
            return;
        }

        switch (key)
        {
            case Key.Escape when _cropping: CancelCrop(); break;
            case Key.Escape: Close(); break;

            case Key.Z when ctrl: Undo(); break;
            case Key.Y when ctrl: Redo(); break;
            case Key.S when ctrl: _ = ExportAsync(); break;
            case Key.D when ctrl: DuplicateSelected(); break;
            case Key.A when ctrl: Timeline.SelectAll(); break;

            case Key.X when ctrl && shift: BeginCrop(); break;
            case Key.D0 when ctrl: ZoomToFit(); break;

            case Key.Delete: DeleteSelected(); break;
            case Key.Space: TogglePlayback(); break;

            case Key.Left when ctrl && alt: MoveSelection(left: true); break;
            case Key.Right when ctrl && alt: MoveSelection(left: false); break;

            case Key.Left when alt: DeleteBefore(); break;
            case Key.Right when alt: DeleteAfter(); break;

            case Key.Left: StopPlayback(); StepFrame(ctrl ? -10 : -1); break;
            case Key.Right: StopPlayback(); StepFrame(ctrl ? 10 : 1); break;
            case Key.Home: StopPlayback(); SelectFrame(0); break;
            case Key.End: StopPlayback(); SelectFrame(_document.FrameCount - 1); break;

            case Key.I: MarkRangeStart(); break;
            case Key.O: MarkRangeEnd(); break;

            // Çizim araçları
            case Key.V: SelectTool(EditorTool.Select); break;
            case Key.L: SelectTool(EditorTool.Line); break;
            case Key.H: SelectTool(EditorTool.Highlight); break;
            case Key.R: SelectTool(EditorTool.Rectangle); break;
            case Key.E: SelectTool(EditorTool.Ellipse); break;
            case Key.A: SelectTool(EditorTool.Arrow); break;
            case Key.P: SelectTool(EditorTool.Pen); break;
            case Key.T: SelectTool(EditorTool.Text); break;
            case Key.S: SelectTool(EditorTool.Step); break;

            default: return;
        }

        e.Handled = true;
    }

    private void OnTimelineDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is TextBlock block && block.Text.EndsWith(" ms", StringComparison.Ordinal))
        {
            e.Handled = true;
            BeginDelayEdit();
            return;
        }

        StopPlayback();
    }

    private Popup? _delayPopup;
    private TextBox? _delayEditor;

    private void BeginDelayEdit()
    {
        if (_document.FrameCount == 0)
            return;

        StopPlayback();
        _delayEditor ??= BuildDelayEditor();
        int delay = _document.Frames[Math.Clamp(SelectedIndex, 0, _document.FrameCount - 1)].Delay;
        _delayEditor.Text = delay.ToString();

        _delayPopup ??= new Popup
        {
            PlacementTarget = Timeline,
            Placement = PlacementMode.Mouse,
            StaysOpen = true,
            AllowsTransparency = true,
            Child = _delayEditor,
        };

        _delayPopup.IsOpen = true;
        _delayEditor.Focus();
        _delayEditor.SelectAll();
    }

    private TextBox BuildDelayEditor()
    {
        var box = new TextBox
        {
            MinWidth = 72,
            Padding = new Thickness(6, 3, 6, 3),
            FontSize = 12,
        };

        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitDelayEdit();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseDelayEdit();
            }
        };

        return box;
    }

    private void CommitDelayEdit()
    {
        if (_delayEditor == null || !int.TryParse(_delayEditor.Text.Trim(), out int ms))
        {
            CloseDelayEdit();
            return;
        }

        var targets = SelectedIndexes();
        CloseDelayEdit();
        Edit($"{ms} ms", frames => FrameOperations.SetDelay(frames, targets, ms));
    }

    private void CloseDelayEdit()
    {
        if (_delayPopup != null)
            _delayPopup.IsOpen = false;
    }

    private Point _stripDragStart;
    private TimelineItem? _stripDragItem;
    private bool _stripDragArmed;

    private void OnTimelineDragArm(object sender, MouseButtonEventArgs e)
    {
        _stripDragArmed = false;
        _stripDragItem = null;
        if (e.ClickCount > 1 || IsInsideButton(e.OriginalSource as DependencyObject))
            return;

        if ((e.OriginalSource as FrameworkElement)?.DataContext is not TimelineItem item)
            return;

        _stripDragItem = item;
        _stripDragStart = e.GetPosition(Timeline);
        _stripDragArmed = true;
    }

    private void OnTimelineDragMove(object sender, MouseEventArgs e)
    {
        if (!_stripDragArmed || _stripDragItem == null || e.LeftButton != MouseButtonState.Pressed)
            return;

        var pos = e.GetPosition(Timeline);
        if (Math.Abs(pos.X - _stripDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _stripDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _stripDragArmed = false;
        try
        {
            System.Windows.DragDrop.DoDragDrop(Timeline, new System.Windows.DataObject("ScreenForge.FrameDrag", _stripDragItem.Number), System.Windows.DragDropEffects.Move);
        }
        catch (InvalidOperationException)
        {
            _stripDragItem = null;
        }
    }

    private void OnTimelineDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("ScreenForge.FrameDrag")
            ? System.Windows.DragDropEffects.Move
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void OnTimelineDrop(object sender, DragEventArgs e)
    {
        if (_stripDragItem == null || !e.Data.GetDataPresent("ScreenForge.FrameDrag"))
            return;

        int from = _timelineItems.IndexOf(_stripDragItem);
        int to = FrameIndexAt(e.GetPosition(Timeline));
        _stripDragItem = null;
        e.Handled = true;
        if (from < 0 || to < 0 || from == to)
            return;

        Edit("Kareyi taşı", frames => FrameOperations.MoveTo(frames, from, to),
            after: () => SelectFrame(to));
    }

    private int FrameIndexAt(Point point)
    {
        if (_timelineItems.Count == 0)
            return -1;

        var scroll = _timelineScroll ?? FindScrollViewer(Timeline);
        double slot = FrameSlotWidth;
        if (slot < 1)
            slot = TimelineItemWidth + 4;

        double x = point.X + (scroll?.HorizontalOffset ?? 0);
        return Math.Clamp((int)(x / slot), 0, _timelineItems.Count - 1);
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is Button)
                return true;
            source = VisualTreeHelper.GetParent(source);
        }

        return false;
    }

    private Brush? _rangeBrush;

    private void PaintTimelineRange()
    {
        if (_released || _timelineItems.Count == 0)
            return;

        int count = _timelineItems.Count;
        bool partial = _rangeStart > 0 || _rangeEnd < count - 1;
        _rangeBrush ??= new SolidColorBrush(Color.FromArgb(96, 0x2F, 0x6F, 0xED));

        for (int i = 0; i < count; i++)
        {
            bool inside = partial && i >= _rangeStart && i <= _rangeEnd;
            _timelineItems[i].IsInRange = inside;
            if (Timeline.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem container)
                continue;

            if (FindChipGrid(container) is Grid grid)
                grid.Background = inside ? _rangeBrush : Brushes.Transparent;
        }
    }

    private static Grid? FindChipGrid(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Grid grid)
                return grid;
            var nested = FindChipGrid(child);
            if (nested != null)
                return nested;
        }

        return null;
    }
}
