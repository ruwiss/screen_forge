using ScreenForge.Record;

namespace ScreenForge.Tests;

public sealed class DxgiFrameSourceTests
{
    [Theory]
    [InlineData(0L, true)]
    [InlineData(1L, false)]
    [InlineData(-1L, false)]
    [InlineData(long.MaxValue, false)]
    public void PointerOnlyFrame_SkipsReadbackOnlyWhenPresentTimeIsZero(long lastPresentTime, bool skipReadback)
    {
        Assert.Equal(skipReadback, DxgiFrameSource.IsPointerOnlyFrame(lastPresentTime));
    }
}
