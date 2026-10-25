using ScreenForge.Gif.Input;

namespace ScreenForge.Gif.Editing;

/// <summary>Tek bir karenin verisi: pikseller, gecikme ve girdi bilgisi.</summary>
/// <remarks>
/// Ham BGRA yalnızca ihtiyaç olunca açılır. Kayıt ve zaman çizelgesi
/// sıkıştırılmış kopyayı tutar; aksi hâlde 1080p'de kare başı ~8 MB LOH'da kalır.
/// </remarks>
public sealed class EditorFrame
{
    private readonly byte[] _packed;
    private readonly int _rawLength;
    private readonly object _decodeGate = new();
    private byte[]? _decoded;

    public EditorFrame(byte[] pixels, int delay, FrameInput? input = null)
        : this(FrameStore.Compress(pixels), pixels.Length, delay, input ?? new FrameInput(), pixels, identity: 0)
    {
    }

    private EditorFrame(byte[] packed, int rawLength, int delay, FrameInput input, byte[]? decoded, long identity)
    {
        _packed = packed;
        _rawLength = rawLength;
        Delay = delay;
        Input = input;
        _decoded = decoded;
        Identity = identity > 0 ? identity : Interlocked.Increment(ref _nextIdentity);
    }

    private static long _nextIdentity;

    /// <summary>
    /// Gecikme veya piksel kopyasında korunan kimlik.
    /// Aynı nesne iki kez çoğaltılırsa kimlik de paylaşılır.
    /// </summary>
    internal long Identity { get; }

    /// <summary>Sıkıştırılmış kareden üretir; ham pikseller açılmaz.</summary>
    public static EditorFrame FromPacked(byte[] packed, int rawLength, int delay, FrameInput input)
        => new(packed, rawLength, delay, input, decoded: null, identity: 0);

    /// <summary>BGRA piksel verisi. İlk erişiste açılır ve önbelleğe alınır.</summary>
    public byte[] Pixels
    {
        get
        {
            var ready = Volatile.Read(ref _decoded);
            if (ready != null)
                return ready;

            // Dışa aktarma arka planda açar; zaman çizelgesi aynı anda okuyabilir.
            lock (_decodeGate)
                return _decoded ??= FrameStore.Decompress(_packed, _rawLength);
        }
    }

    /// <summary>Karenin ekranda kalma süresi (ms).</summary>
    public int Delay { get; }

    /// <summary>Bu karede olan fare/klavye etkinliği.</summary>
    public FrameInput Input { get; }

    internal byte[] Packed => _packed;
    internal int RawLength => _rawLength;
    internal bool IsDecoded => _decoded != null;

    public EditorFrame WithDelay(int delay)
        => delay == Delay ? this : new EditorFrame(_packed, _rawLength, delay, Input, _decoded, Identity);

    public EditorFrame WithPixels(byte[] pixels)
        => new(FrameStore.Compress(pixels), pixels.Length, Delay, Input, decoded: null, Identity);

    public void ReleaseDecoded()
    {
        lock (_decodeGate)
            _decoded = null;
    }
}

/// <summary>Düzenlenebilir kare dizisinin değişmez anlık görüntüsü.</summary>
public sealed class EditorSnapshot
{
    public required IReadOnlyList<EditorFrame> Frames { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }

    public int FrameCount => Frames.Count;

    /// <summary>Toplam animasyon süresi.</summary>
    public TimeSpan TotalDuration => TimeSpan.FromMilliseconds(Frames.Sum(f => (long)f.Delay));

    /// <summary>Kare başına ortalama gecikme (ms).</summary>
    public double AverageDelay => Frames.Count == 0 ? 0 : Frames.Average(f => f.Delay);

    /// <summary>Karelerin kapladığı ham bellek.</summary>
    public long ByteSize => Frames.Sum(f => (long)f.RawLength);
}

/// <summary>
/// Düzenleme oturumunun durumu ve geri alma geçmişi.
/// </summary>
/// <remarks>
/// Anlık görüntüler kare <b>referanslarını</b> paylaşır; piksel dizileri kopyalanmaz.
/// Bu yüzden bir geri alma adımı yalnızca liste başına birkaç kilobayt tutar.
/// Kare pikselleri değişmez kabul edilir: bir kareyi düzenlemek yeni
/// <see cref="EditorFrame"/> üretir, var olanı değiştirmez.
/// </remarks>
public sealed class EditorDocument
{
    private readonly List<EditorSnapshot> _undo = new();
    private readonly List<EditorSnapshot> _redo = new();
    private readonly List<string> _undoLabels = new();
    private readonly List<string> _redoLabels = new();
    private readonly int _historyLimit;

    private EditorSnapshot _current;

    /// <summary>Belge değiştiğinde tetiklenir (düzenleme, geri alma veya yineleme).</summary>
    public event Action? Changed;

    public const int UndoLimit = 100;

    public EditorDocument(IReadOnlyList<EditorFrame> frames, int width, int height, int historyLimit = UndoLimit)
    {
        _historyLimit = Math.Max(1, historyLimit);
        _current = new EditorSnapshot { Frames = frames, Width = width, Height = height };
    }

    public EditorSnapshot Current => _current;
    public IReadOnlyList<EditorFrame> Frames => _current.Frames;
    public int FrameCount => _current.Frames.Count;
    public int Width => _current.Width;
    public int Height => _current.Height;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;

    /// <summary>Tavan aşılınca en eski kare anlığını düşürür. Olay üretmez.</summary>
    public bool DropOldestUndo()
    {
        if (_undo.Count == 0)
            return false;

        _undo.RemoveAt(0);
        _undoLabels.RemoveAt(0);
        return true;
    }

    /// <summary>Geri alınacak işlemin adı; yoksa <see langword="null"/>.</summary>
    public string? UndoLabel => _undoLabels.Count > 0 ? _undoLabels[^1] : null;

    /// <summary>Yinelenecek işlemin adı; yoksa <see langword="null"/>.</summary>
    public string? RedoLabel => _redoLabels.Count > 0 ? _redoLabels[^1] : null;

    /// <summary>
    /// Yeni kare listesini uygular ve önceki durumu geri alma yığınına iter.
    /// Liste özdeşse hiçbir şey yapılmaz.
    /// </summary>
    public void Apply(string label, IReadOnlyList<EditorFrame> frames)
        => Apply(label, frames, _current.Width, _current.Height);

    /// <summary>Kare boyutunu da değiştiren düzenlemeler için (kırpma, döndürme, ölçekleme).</summary>
    public void Apply(string label, IReadOnlyList<EditorFrame> frames, int width, int height)
    {
        if (ReferenceEquals(frames, _current.Frames) && width == _current.Width && height == _current.Height)
            return;

        PushUndo(label);
        _current = new EditorSnapshot { Frames = frames, Width = width, Height = height };
        _redo.Clear();
        _redoLabels.Clear();
        Changed?.Invoke();
    }

    private void PushUndo(string label)
    {
        ReleaseDecoded(_current);
        _undo.Add(_current);
        _undoLabels.Add(label);

        // En eski adımı at — geçmiş sınırsız büyümesin.
        if (_undo.Count <= _historyLimit)
            return;

        _undo.RemoveAt(0);
        _undoLabels.RemoveAt(0);
    }

    public bool Undo()
    {
        if (_undo.Count == 0)
            return false;

        ReleaseDecoded(_current);
        _redo.Add(_current);
        _redoLabels.Add(_undoLabels[^1]);

        _current = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _undoLabels.RemoveAt(_undoLabels.Count - 1);

        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0)
            return false;

        ReleaseDecoded(_current);
        _undo.Add(_current);
        _undoLabels.Add(_redoLabels[^1]);

        _current = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _redoLabels.RemoveAt(_redoLabels.Count - 1);

        Changed?.Invoke();
        return true;
    }

    public void ClearHistory()
    {
        _undo.Clear();
        _redo.Clear();
        _undoLabels.Clear();
        _redoLabels.Clear();
    }

    /// <summary>Açılmış kare tamponlarını bırakır; sıkıştırılmış veri kalır.</summary>
    public void ReleaseDecoded()
    {
        ReleaseDecoded(_current);
        foreach (var snap in _undo) ReleaseDecoded(snap);
        foreach (var snap in _redo) ReleaseDecoded(snap);
    }

    /// <summary>Belgeyi ve geçmişi tamamen boşaltır.</summary>
    public void Release()
    {
        Changed = null;
        ClearHistory();
        ReleaseDecoded(_current);
        _current = new EditorSnapshot { Frames = Array.Empty<EditorFrame>(), Width = 0, Height = 0 };
    }

    private static void ReleaseDecoded(EditorSnapshot snap)
    {
        foreach (var frame in snap.Frames)
            frame.ReleaseDecoded();
    }

    /// <summary>Seçili kareye kadarki kümülatif süre.</summary>
    public TimeSpan TimeUpTo(int index)
    {
        long total = 0;
        for (int i = 0; i <= index && i < _current.Frames.Count; i++)
            total += _current.Frames[i].Delay;

        return TimeSpan.FromMilliseconds(total);
    }
}
