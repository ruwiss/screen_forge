using System.Drawing;
using System.Windows;
using System.Windows.Controls.Primitives;
using ScreenForge.Editor;
using ScreenForge.Gif;
using ScreenForge.Gif.Editing;
using ScreenForge.Windows;
using SkiaSharp;

namespace ScreenForge.Tests;

public sealed class GifFrameEditTests
{
    [Theory]
    [InlineData(33, 30)]
    [InlineData(10, 10)]
    [InlineData(15, 20)]
    [InlineData(14, 10)]
    [InlineData(0, 10)]
    [InlineData(25, 30)]
    public void PlaybackDelay_MatchesGifCentiseconds(int ms, int expected)
        => Assert.Equal(expected, FrameOperations.PlaybackDelayMs(ms));

    [Fact]
    public void SplitDelay_KeepsEachPartAtLeastTen()
    {
        var (first, second) = FrameOperations.SplitDelay(25);
        Assert.Equal(12, first);
        Assert.Equal(13, second);

        var (lowA, lowB) = FrameOperations.SplitDelay(10);
        Assert.True(lowA >= 10 && lowB >= 10);
    }

    [Fact]
    public void SplitAt_DuplicatesFrameAndSplitsDelay()
    {
        var frames = Frames(3, delay: 40);
        var result = FrameOperations.SplitAt(frames, 1);

        Assert.Equal(4, result.Count);
        Assert.Equal(20, result[1].Delay);
        Assert.Equal(20, result[2].Delay);
        Assert.Equal(frames[0].Identity, result[0].Identity);
        Assert.Equal(frames[2].Identity, result[3].Identity);
    }

    [Fact]
    public void ClearFrame_MiddleSplitsAndKeepsTail()
    {
        var track = Track();
        var item = Rect();
        track.Scene.Items.Add(item);
        track.Register(item, 0, 10);
        track.ClipOf(item).SetOffsetAt(8, new SKPoint(4, 0));

        Assert.Equal(1, track.ClearFrame(4));
        Assert.Equal(2, track.Scene.Items.Count);
        Assert.Equal(0, track.ClipOf(item).StartFrame);
        Assert.Equal(3, track.ClipOf(item).EndFrame);
        Assert.False(track.ClipOf(item).CoversFrame(4));

        var tail = track.Scene.Items[1];
        Assert.Equal(5, track.ClipOf(tail).StartFrame);
        Assert.Equal(10, track.ClipOf(tail).EndFrame);
        Assert.False(track.ClipOf(tail).CoversFrame(4));
        Assert.Equal(new SKPoint(4, 0), track.ClipOf(tail).OffsetAt(8));
    }

    [Fact]
    public void Remap_DeleteSingleFrameRemovesClip()
    {
        var frames = Frames(5);
        var track = Track();
        var item = Rect();
        track.Scene.Items.Add(item);
        track.Register(item, 2, 2);

        var after = FrameOperations.Remove(frames, new[] { 2 }, DelayMergeMode.Discard);

        Assert.True(track.TryRemapByIdentity(frames, after));
        Assert.Empty(track.Scene.Items);
    }

    [Fact]
    public void Remap_DeleteMiddleSplitsTailOntoSurvivors()
    {
        var frames = Frames(6);
        var track = Track();
        var item = Rect();
        track.Scene.Items.Add(item);
        track.Register(item, 0, 5);

        var after = FrameOperations.Remove(frames, new[] { 2 }, DelayMergeMode.Discard);

        Assert.True(track.TryRemapByIdentity(frames, after));
        Assert.Equal(2, track.Scene.Items.Count);
        Assert.Equal(0, track.ClipOf(item).StartFrame);
        Assert.Equal(1, track.ClipOf(item).EndFrame);

        var tail = track.Scene.Items[1];
        Assert.Equal(2, track.ClipOf(tail).StartFrame);
        Assert.Equal(4, track.ClipOf(tail).EndFrame);
        Assert.False(track.ClipOf(item).CoversFrame(2));
    }

    [Fact]
    public void Remap_DeletingSpreadStartDoesNotJumpBackward()
    {
        var frames = Frames(6);
        var track = Track();
        var item = Rect();
        track.Scene.Items.Add(item);
        track.Register(item, 2, 4);

        var after = FrameOperations.Remove(frames, new[] { 2 }, DelayMergeMode.Discard);

        Assert.True(track.TryRemapByIdentity(frames, after));
        Assert.Single(track.Scene.Items);
        Assert.Equal(2, track.ClipOf(item).StartFrame);
        Assert.Equal(3, track.ClipOf(item).EndFrame);
    }

    [Fact]
    public void Remap_DelayMergeKeepsClipOnSameIdentity()
    {
        var pixels = new byte[16];
        var frames = new List<EditorFrame>
        {
            new(pixels, 100),
            new(pixels, 100),
            new(pixels, 50),
        };
        var track = Track();
        var item = Rect();
        track.Scene.Items.Add(item);
        track.Register(item, 0, 0);

        var after = FrameOperations.Remove(frames, new[] { 1 }, DelayMergeMode.AddToPrevious);

        Assert.Equal(frames[0].Identity, after[0].Identity);
        Assert.Equal(200, after[0].Delay);
        Assert.True(track.TryRemapByIdentity(frames, after));
        Assert.Single(track.Scene.Items);
        Assert.Equal(0, track.ClipOf(item).StartFrame);
        Assert.Equal(0, track.ClipOf(item).EndFrame);
    }

    [Fact]
    public void Remap_MoveAndReverseFollowFrameIdentity()
    {
        var frames = Frames(6);
        var track = Track();
        var single = Rect();
        var spread = Rect(20, 20, 30, 30);
        track.Scene.Items.Add(single);
        track.Scene.Items.Add(spread);
        track.Register(single, 2, 2);
        track.Register(spread, 1, 3);

        var moved = FrameOperations.MoveLeft(frames, new[] { 2 });
        Assert.True(track.TryRemapByIdentity(frames, moved));
        Assert.Equal(1, track.ClipOf(single).StartFrame);

        var reversed = FrameOperations.Reverse(frames);
        var again = Track();
        var item = Rect();
        again.Scene.Items.Add(item);
        again.Register(item, 1, 3);
        Assert.True(again.TryRemapByIdentity(frames, reversed));
        Assert.Equal(2, again.ClipOf(item).StartFrame);
        Assert.Equal(4, again.ClipOf(item).EndFrame);
    }

    [Fact]
    public void Remap_DuplicateIsNotAnIdentityMap()
    {
        var frames = Frames(3);
        var after = FrameOperations.Duplicate(frames, new[] { 1 });
        Assert.False(Track().TryRemapByIdentity(frames, after));
    }

    [Fact]
    public void MoveTo_SingleFrameClipFollowsTheFrame()
    {
        var frames = Frames(4);
        var track = Track();
        var item = Rect();
        track.Scene.Items.Add(item);
        track.Register(item, 0, 0);

        var after = FrameOperations.MoveTo(frames, 0, 2);

        Assert.True(track.TryRemapByIdentity(frames, after));
        Assert.Equal(2, track.ClipOf(item).StartFrame);
        Assert.Equal(2, track.ClipOf(item).EndFrame);
    }

    [Fact]
    public void ApplyGeometry_CropShiftsBoundsAndCanvas()
    {
        var track = Track();
        var item = Rect(10, 20, 30, 40);
        track.Scene.Items.Add(item);
        track.Register(item, 0, 2);

        track.ApplyGeometry(point => new SKPoint(point.X - 8, point.Y - 6), 0, 1, new SKSize(20, 20));

        Assert.Equal(new SKRect(2, 14, 22, 34), item.Bounds);
        Assert.Equal(20, track.Scene.Width);
        Assert.Equal(20, track.Scene.Height);
    }

    [Fact]
    public void EditHistory_DropsOldestScope()
    {
        var history = new EditHistory(limit: 2);
        Assert.Null(history.Record(EditScope.Frames));
        Assert.Null(history.Record(EditScope.Annotation));
        Assert.Equal(EditScope.Frames, history.Record(EditScope.Frames));
        Assert.Equal(1, history.CountOf(EditScope.Frames));
        Assert.Equal(1, history.CountOf(EditScope.Annotation));
    }

    [Fact]
    public void Scene_UndoCeilingMatchesDocument()
    {
        var scene = new Scene();
        for (int i = 0; i < Scene.UndoLimit + 1; i++)
            scene.Apply(new AddItemAction(new RectItem { Bounds = new SKRect(0, 0, 1, 1) }));

        Assert.Equal(100, Scene.UndoLimit);
        Assert.Equal(Scene.UndoLimit, scene.UndoDepth);
        Assert.Equal(EditorDocument.UndoLimit, Scene.UndoLimit);
    }

    [Fact]
    public void Document_DropsFrameSnapshotBeyondCeiling()
    {
        var doc = new EditorDocument(Frames(1), 2, 2);
        for (int i = 0; i < EditorDocument.UndoLimit + 1; i++)
            doc.Apply("adım", Frames(1));

        Assert.Equal(EditorDocument.UndoLimit, doc.UndoCount);
        Assert.False(doc.Undo() == false);
        Assert.Equal(EditorDocument.UndoLimit - 1, doc.UndoCount);
    }

    private static AnnotationTrack Track() => new(new SKSize(64, 64));

    private static RectItem Rect(float left = 0, float top = 0, float right = 10, float bottom = 10)
        => new() { Bounds = new SKRect(left, top, right, bottom) };

    private static List<EditorFrame> Frames(int count, int delay = 40)
    {
        var list = new List<EditorFrame>(count);
        for (int i = 0; i < count; i++)
        {
            var pixels = new byte[2 * 2 * 4];
            pixels[0] = (byte)(i + 1);
            list.Add(new EditorFrame(pixels, delay));
        }

        return list;
    }
}

[Collection("WPF")]
public sealed class GifFrameEditWindowTests
{
    [Fact]
    public void Undo_RestoresDeletedFrameAndSplitClip()
    {
        WpfRunner.Run(() =>
        {
            using var recorder = MakeRecorder(6);
            var window = new GifEditorWindow(recorder);
            var timeline = Find<System.Windows.Controls.ListBox>(window, "Timeline");

            var item = new RectItem { Bounds = new SKRect(0, 0, 12, 12) };
            var track = GetTrack(window);
            track.Scene.Items.Add(item);
            track.Scene.RaiseChanged();
            track.Register(item, 0, 5);

            timeline.SelectedIndex = 2;
            Find<System.Windows.Controls.Button>(window, "DeleteButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal(5, timeline.Items.Count);
            Assert.Equal(2, track.Scene.Items.Count);

            Find<System.Windows.Controls.Button>(window, "UndoButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal(6, timeline.Items.Count);
            Assert.Single(track.Scene.Items);
            Assert.Equal(0, track.ClipOf(track.Scene.Items[0]).StartFrame);
            Assert.Equal(5, track.ClipOf(track.Scene.Items[0]).EndFrame);
            window.Close();
        });
    }

    [Fact]
    public void MoveLeft_OnFirstFrame_DoesNotRecordHistory()
    {
        WpfRunner.Run(() =>
        {
            using var recorder = MakeRecorder(4);
            var window = new GifEditorWindow(recorder);
            var timeline = Find<System.Windows.Controls.ListBox>(window, "Timeline");
            timeline.SelectedIndex = 0;

            Find<System.Windows.Controls.MenuItem>(window, "MenuMoveLeft").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));

            Assert.False(Find<System.Windows.Controls.Button>(window, "UndoButton").IsEnabled);
            Assert.Equal(4, timeline.Items.Count);
            window.Close();
        });
    }

    private static AnnotationTrack GetTrack(Window window)
        => (AnnotationTrack)window.GetType()
            .GetField("_track", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(window)!;

    private static T Find<T>(Window window, string name) where T : FrameworkElement
    {
        var element = window.FindName(name) as T;
        Assert.NotNull(element);
        return element!;
    }

    private static GifRecorder MakeRecorder(int frameCount)
    {
        var recorder = new GifRecorder(new Rectangle(0, 0, 8, 8));
        for (int i = 0; i < frameCount; i++)
        {
            var pixels = new byte[8 * 8 * 4];
            pixels[0] = (byte)(20 + i);
            recorder.TryStoreFrame(pixels, 100);
        }

        return recorder;
    }
}
