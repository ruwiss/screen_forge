namespace ScreenForge.Windows;

public sealed partial class GifEditorWindow
{
    // ObjectPanel bu alanı tutar; yeni çizimin aralığı aynı bayrağı izler.
    private void SetSpanNewAnnotationsToEnd(bool toEnd)
    {
        _spanNewAnnotationsToEnd = toEnd;
        _spreadNewDrawingsToEnd = toEnd;
    }
}
