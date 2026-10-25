using System.Runtime.CompilerServices;
using ScreenForge.Editor;
using SkiaSharp;

namespace ScreenForge.Gif.Editing;

/// <summary>
/// GIF üzerine çizilen nesnelerin katmanı.
/// </summary>
/// <remarks>
/// Katman tek bir <see cref="Editor.Scene"/> tutar; her nesnenin hangi
/// karelerde görüneceği ve konumu <b>kendine aittir</b>. Arka plan atanmaz;
/// kare pikselleri ayrı tutulur ve kompozit sırasında birleştirilir.
/// </remarks>
public sealed class AnnotationTrack
{
    // Nesne kimliği yerine referans anahtarı: nesne atıldığında klibi de
    // otomatik toplanır, elle temizlik gerekmez.
    private readonly ConditionalWeakTable<SceneItem, ObjectClip> _clips = new();

    // Tür başına sayaç: "Dikdörtgen 1", "Dikdörtgen 2"… Silinen adlar geri
    // kullanılmaz ki aynı ad iki kez görünmesin.
    private readonly Dictionary<string, int> _nameCounters = new();

    private int _colorIndex;

    public AnnotationTrack(SKSize canvasSize)
    {
        Scene = new Scene { CanvasSize = canvasSize };
    }

    /// <summary>Bu katmana ait çizim öğeleri.</summary>
    public Scene Scene { get; }

    public bool IsEmpty => Scene.Items.Count == 0;

    /// <summary>Nesnenin klibini döndürür; yoksa oluşturur.</summary>
    public ObjectClip ClipOf(SceneItem item)
    {
        if (_clips.TryGetValue(item, out var clip))
            return clip;

        // Kayıtsız nesne: tüm kareleri kapsayan varsayılan.
        clip = new ObjectClip(0, int.MaxValue - 1);
        _clips.Add(item, clip);
        return clip;
    }

    /// <summary>Klibi doğrudan atar (kopyalama için).</summary>
    public void SetClip(SceneItem item, ObjectClip clip)
    {
        _clips.Remove(item);
        _clips.Add(item, clip);
    }

    /// <summary>Nesne daha önce kaydedilmiş mi.</summary>
    public bool IsRegistered(SceneItem item) => _clips.TryGetValue(item, out _);

    /// <summary>Yeni eklenen nesneye kare aralığı verir.</summary>
    public ObjectClip Register(SceneItem item, int startFrame, int endFrame)
    {
        var clip = ClipOf(item);
        clip.StartFrame = Math.Max(0, Math.Min(startFrame, endFrame));
        clip.EndFrame = Math.Max(clip.StartFrame, endFrame);
        return clip;
    }

    /// <summary>
    /// Yeni nesneye sıralı ad ve kendine özgü renk atar.
    /// </summary>
    public ObjectClip Register(SceneItem item, int startFrame, int endFrame, string baseName)
    {
        var clip = Register(item, startFrame, endFrame);

        _nameCounters.TryGetValue(baseName, out int used);
        _nameCounters[baseName] = used + 1;

        clip.Name = ObjectPalette.NameFor(baseName, used + 1);
        clip.Color = ObjectPalette.ColorFor(_colorIndex++);
        return clip;
    }

    /// <summary>Kopyalanan nesneye yeni ad verir, rengi korur.</summary>
    public ObjectClip RegisterCopy(SceneItem item, ObjectClip source, string baseName)
    {
        var clip = source.Clone();

        _nameCounters.TryGetValue(baseName, out int used);
        _nameCounters[baseName] = used + 1;
        clip.Name = ObjectPalette.NameFor(baseName, used + 1);

        SetClip(item, clip);
        return clip;
    }

    /// <summary>Verilen karede çizilecek nesneleri z-sırasıyla toplar.</summary>
    public List<SceneItem> ItemsAt(int frame)
    {
        var visible = new List<SceneItem>();

        foreach (var item in Scene.Items)
        {
            if (ClipOf(item).CoversFrame(frame))
                visible.Add(item);
        }

        return visible;
    }

    /// <summary>Herhangi bir karede çizilecek nesne var mı.</summary>
    public bool HasVisibleItems()
    {
        foreach (var item in Scene.Items)
        {
            if (ClipOf(item).Visible)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Verilen karedeki nesneleri temizler.
    /// </summary>
    /// <remarks>
    /// Tek karelik nesne silinir. Uçtaki kare aralığı kısaltır. Ortadaki kare
    /// delik açar: kuyruk ayrı bir klibe bölünür, silinmez.
    /// </remarks>
    public int ClearFrame(int frame)
    {
        var doomed = new List<SceneItem>();
        var tails = new List<(SceneItem Clone, ObjectClip Clip)>();
        int changed = 0;

        foreach (var item in ItemsAt(frame).ToList())
        {
            var clip = ClipOf(item);
            changed++;

            if (clip.StartFrame == frame && clip.EndFrame == frame)
            {
                doomed.Add(item);
                continue;
            }

            if (frame <= clip.StartFrame)
            {
                clip.StartFrame = frame + 1;
                clip.RemoveKeyAt(frame);
                continue;
            }

            if (frame >= clip.EndFrame)
            {
                clip.EndFrame = frame - 1;
                clip.RemoveKeyAt(frame);
                continue;
            }

            int oldEnd = clip.EndFrame;
            var tailKeys = clip.Keys.Where(key => key.Frame > frame).ToList();
            clip.EndFrame = frame - 1;
            clip.RemoveKeyAt(frame);
            foreach (var key in tailKeys)
                clip.RemoveKeyAt(key.Frame);

            var tail = new ObjectClip(frame + 1, oldEnd)
            {
                Visible = clip.Visible,
                Name = clip.Name,
                Color = clip.Color,
            };
            foreach (var key in tailKeys)
                tail.SetOffsetAt(key.Frame, key.Offset);

            tails.Add((item.Clone(), tail));
        }

        foreach (var item in doomed)
            Scene.Items.Remove(item);

        foreach (var (clone, clip) in tails)
        {
            Scene.Items.Add(clone);
            SetClip(clone, clip);
        }

        return changed;
    }

    /// <summary>
    /// Kare listesinin yeni sırasına klipleri kimlikle oturtur.
    /// Çoğaltma (aynı kimlik artmışsa) <see langword="false"/> döner; çağıran kendi kaydırmasını uygular.
    /// </summary>
    public bool TryRemapByIdentity(IReadOnlyList<EditorFrame> before, IReadOnlyList<EditorFrame> after)
    {
        if (before.Count == 0)
            return true;

        var oldOf = new Dictionary<long, List<int>>();
        for (int i = 0; i < before.Count; i++)
        {
            if (!oldOf.TryGetValue(before[i].Identity, out var list))
            {
                list = new List<int>();
                oldOf[before[i].Identity] = list;
            }

            list.Add(i);
        }

        var newOf = new Dictionary<long, List<int>>();
        for (int i = 0; i < after.Count; i++)
        {
            if (!newOf.TryGetValue(after[i].Identity, out var list))
            {
                list = new List<int>();
                newOf[after[i].Identity] = list;
            }

            list.Add(i);
        }

        foreach (var (id, neu) in newOf)
        {
            int oldCount = oldOf.TryGetValue(id, out var old) ? old.Count : 0;
            if (neu.Count > oldCount)
                return false;
        }

        var map = new int[before.Count];
        Array.Fill(map, -1);
        bool removed = false;
        bool moved = false;

        foreach (var (id, oldIndexes) in oldOf)
        {
            newOf.TryGetValue(id, out var newIndexes);
            int keep = newIndexes?.Count ?? 0;
            for (int k = 0; k < oldIndexes.Count; k++)
            {
                int at = oldIndexes[k];
                if (k < keep)
                {
                    map[at] = newIndexes![k];
                    if (map[at] != at)
                        moved = true;
                }
                else
                {
                    map[at] = -1;
                    removed = true;
                }
            }
        }

        if (!removed && !moved)
            return true;

        if (removed)
            ApplyRemoval(map);
        else
            ApplyPermutation(map);

        Clamp(Math.Max(1, after.Count));
        return true;
    }

    /// <summary>
    /// Nesne konumlarını kırpma, döndürme veya ölçekle birlikte taşır.
    /// Ofset anahtarları vektör olarak aynı dönüşümden geçer.
    /// </summary>
    public void ApplyGeometry(Func<SKPoint, SKPoint> mapPoint, float rotationDelta, float scale, SKSize canvasSize)
    {
        foreach (var item in Scene.Items)
            MapItem(item, mapPoint, rotationDelta, scale);

        foreach (var item in Scene.Items)
        {
            var clip = ClipOf(item);
            if (clip.Keys.Count == 0)
                continue;

            var keys = clip.Keys.ToList();
            clip.ClearKeys();
            foreach (var key in keys)
            {
                var origin = mapPoint(SKPoint.Empty);
                var dest = mapPoint(key.Offset);
                clip.SetOffsetAt(key.Frame, new SKPoint(dest.X - origin.X, dest.Y - origin.Y));
            }
        }

        Scene.CanvasSize = canvasSize;
    }

    private static void MapItem(SceneItem item, Func<SKPoint, SKPoint> mapPoint, float rotationDelta, float scale)
    {
        switch (item)
        {
            case ArrowItem arrow:
                arrow.Start = mapPoint(arrow.Start);
                arrow.End = mapPoint(arrow.End);
                if (arrow.BendPoint is SKPoint bend)
                    arrow.BendPoint = mapPoint(bend);
                arrow.SyncBounds();
                if (Math.Abs(scale - 1f) > 0.001f)
                    arrow.StrokeWidth = Math.Max(0.5f, arrow.StrokeWidth * scale);
                break;

            case LineItem line:
                line.Start = mapPoint(line.Start);
                line.End = mapPoint(line.End);
                line.SyncBounds();
                if (Math.Abs(scale - 1f) > 0.001f)
                    line.StrokeWidth = Math.Max(0.5f, line.StrokeWidth * scale);
                break;

            case FreehandItem pen:
                pen.ReplacePoints(pen.Points.Select(mapPoint));
                if (Math.Abs(scale - 1f) > 0.001f)
                    pen.StrokeWidth = Math.Max(0.5f, pen.StrokeWidth * scale);
                break;

            case TextItem text:
                text.Position = mapPoint(text.Position);
                if (Math.Abs(rotationDelta) > 0.01f)
                    text.Rotation = NormalizeRotation(text.Rotation + rotationDelta);
                if (Math.Abs(scale - 1f) > 0.001f)
                    text.FontSize = Math.Max(6f, text.FontSize * scale);
                text.Measure();
                break;

            case StepItem step:
                step.Position = mapPoint(step.Position);
                if (Math.Abs(scale - 1f) > 0.001f)
                    step.Diameter = Math.Max(8f, step.Diameter * scale);
                step.SyncBounds();
                break;

            default:
                var bounds = item.Bounds;
                var center = mapPoint(new SKPoint(bounds.MidX, bounds.MidY));
                float width = bounds.Width;
                float height = bounds.Height;
                if (Math.Abs(scale - 1f) > 0.001f)
                {
                    width *= scale;
                    height *= scale;
                    item.StrokeWidth = Math.Max(0.5f, item.StrokeWidth * scale);
                }

                if (Math.Abs(Math.Abs(rotationDelta) - 90f) < 0.01f || Math.Abs(Math.Abs(rotationDelta) - 270f) < 0.01f)
                    (width, height) = (height, width);

                item.Bounds = new SKRect(center.X - width / 2f, center.Y - height / 2f, center.X + width / 2f, center.Y + height / 2f);
                if (Math.Abs(rotationDelta) > 0.01f)
                    item.Rotation = NormalizeRotation(item.Rotation + rotationDelta);
                break;
        }
    }

    private static float NormalizeRotation(float degrees)
    {
        degrees %= 360f;
        if (degrees < 0)
            degrees += 360f;
        return degrees;
    }

    private void ApplyRemoval(int[] map)
    {
        var doomed = new List<SceneItem>();
        var tails = new List<(SceneItem Clone, ObjectClip Clip)>();

        foreach (var item in Scene.Items.ToList())
        {
            var clip = ClipOf(item);
            var runs = SurvivingRuns(clip.StartFrame, clip.EndFrame, map);
            if (runs.Count == 0)
            {
                doomed.Add(item);
                continue;
            }

            var keys = clip.Keys.ToList();
            clip.ClearKeys();
            WriteRun(clip, runs[0], keys, map);

            for (int r = 1; r < runs.Count; r++)
            {
                var tail = new ObjectClip(runs[r].Start, runs[r].End)
                {
                    Visible = clip.Visible,
                    Name = clip.Name,
                    Color = clip.Color,
                };
                WriteRun(tail, runs[r], keys, map);
                tails.Add((item.Clone(), tail));
            }
        }

        foreach (var item in doomed)
            Scene.Items.Remove(item);

        foreach (var (clone, clip) in tails)
        {
            Scene.Items.Add(clone);
            SetClip(clone, clip);
        }
    }

    private void ApplyPermutation(int[] map)
    {
        foreach (var item in Scene.Items)
        {
            var clip = ClipOf(item);
            int start = Math.Clamp(clip.StartFrame, 0, map.Length - 1);
            int end = Math.Clamp(clip.EndFrame, 0, map.Length - 1);
            int ns = map[start];
            int ne = map[end];
            if (ns < 0 || ne < 0)
                continue;

            int newStart = Math.Min(ns, ne);
            int newEnd = Math.Max(ns, ne);
            var keys = clip.Keys.ToList();
            clip.ClearKeys();
            clip.StartFrame = newStart;
            clip.EndFrame = newEnd;

            foreach (var key in keys)
            {
                if (key.Frame < 0 || key.Frame >= map.Length)
                    continue;
                int ni = map[key.Frame];
                if (ni >= newStart && ni <= newEnd)
                    clip.SetOffsetAt(ni, key.Offset);
            }
        }
    }

    private static List<(int Start, int End)> SurvivingRuns(int start, int end, int[] map)
    {
        var runs = new List<(int Start, int End)>();
        if (map.Length == 0)
            return runs;

        start = Math.Clamp(start, 0, map.Length - 1);
        end = Math.Clamp(end, 0, map.Length - 1);
        if (end < start)
            (start, end) = (end, start);

        int runStart = -1;
        int runEnd = -1;
        for (int i = start; i <= end; i++)
        {
            int neu = map[i];
            if (neu < 0)
            {
                if (runStart >= 0)
                {
                    runs.Add((runStart, runEnd));
                    runStart = -1;
                }

                continue;
            }

            if (runStart < 0)
            {
                runStart = neu;
                runEnd = neu;
            }
            else
            {
                runEnd = neu;
            }
        }

        if (runStart >= 0)
            runs.Add((runStart, runEnd));

        return runs;
    }

    private static void WriteRun(ObjectClip clip, (int Start, int End) run, List<(int Frame, SKPoint Offset)> keys, int[] map)
    {
        clip.StartFrame = run.Start;
        clip.EndFrame = run.End;
        foreach (var key in keys)
        {
            if (key.Frame < 0 || key.Frame >= map.Length)
                continue;
            int neu = map[key.Frame];
            if (neu >= run.Start && neu <= run.End)
                clip.SetOffsetAt(neu, key.Offset);
        }
    }

    public void Clamp(int frameCount)
    {
        foreach (var item in Scene.Items)
            ClipOf(item).Clamp(frameCount);
    }

    public void ShiftForFrameChange(int at, int delta)
    {
        foreach (var item in Scene.Items)
            ClipOf(item).ShiftForFrameChange(at, delta);
    }
}
