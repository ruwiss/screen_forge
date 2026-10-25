namespace ScreenForge.Gif.Editing;

/// <summary>Geri alınabilir işlemin hangi sisteme ait olduğu.</summary>
public enum EditScope
{
    /// <summary>Kare düzenlemesi (sil, çoğalt, kırp, döndür).</summary>
    Frames,

    /// <summary>Çizim düzenlemesi (nesne ekle, taşı, sil).</summary>
    Annotation,
}

/// <summary>
/// Kare ve çizim düzenlemelerinin ortak sırası.
/// </summary>
/// <remarks>
/// Belge ve sahne kendi geri alma yığınlarını tutar; bu sınıf yalnızca
/// <b>hangisinin sırada olduğunu</b> bilir. Böylece kullanıcı Ctrl+Z'ye
/// bastığında en son yaptığı iş geri alınır — kare mi çizim mi olduğuna
/// bakılmaksızın.
/// </remarks>
public sealed class EditHistory
{
    private readonly List<EditScope> _undo = new();
    private readonly List<EditScope> _redo = new();
    private readonly int _limit;

    public EditHistory(int limit = 100) => _limit = Math.Max(1, limit);

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>Sırada geri alınacak işlemin türü; yoksa <see langword="null"/>.</summary>
    public EditScope? NextUndo => _undo.Count > 0 ? _undo[^1] : null;

    /// <summary>Sırada yinelenecek işlemin türü; yoksa <see langword="null"/>.</summary>
    public EditScope? NextRedo => _redo.Count > 0 ? _redo[^1] : null;

    public int CountOf(EditScope scope)
    {
        int count = 0;
        foreach (var item in _undo)
        {
            if (item == scope)
                count++;
        }

        return count;
    }

    /// <summary>Yeni bir işlem kaydeder. Tavan aşılırsa düşen en eski kaydı döndürür.</summary>
    public EditScope? Record(EditScope scope)
    {
        _undo.Add(scope);
        _redo.Clear();

        if (_undo.Count <= _limit)
            return null;

        var dropped = _undo[0];
        _undo.RemoveAt(0);
        return dropped;
    }

    /// <summary>Sıradan düşen belirli türdeki en eski kaydı siler.</summary>
    public bool RemoveOldest(EditScope scope)
    {
        int index = _undo.IndexOf(scope);
        if (index < 0)
            return false;

        _undo.RemoveAt(index);
        return true;
    }

    /// <summary>Sıradaki işlemi geri alma listesinden yineleme listesine taşır.</summary>
    public EditScope? PopUndo()
    {
        if (_undo.Count == 0)
            return null;

        var scope = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Add(scope);
        return scope;
    }

    /// <summary>Sıradaki işlemi yineleme listesinden geri alma listesine taşır.</summary>
    public EditScope? PopRedo()
    {
        if (_redo.Count == 0)
            return null;

        var scope = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add(scope);
        return scope;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }
}
