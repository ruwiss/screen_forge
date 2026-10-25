using System.Drawing;
using ScreenForge.Record;

namespace ScreenForge.Subtitle;

internal sealed class SubtitleGrabber : IDisposable
{
    private IFrameSource? _source;
    private Rectangle _region;
    private byte[] _buffer = [];
    private int _timeouts;
    private int _faults;
    private bool _forceGdi;

    public byte[]? Grab(Rectangle region)
    {
        if (region.Width < 2 || region.Height < 2)
            return null;

        if (_source == null || _region != region)
        {
            if (_region != region)
            {
                _timeouts = 0;
                _faults = 0;
            }

            Recreate(region);
        }

        if (_source == null)
            return null;

        if (_source.TryCopyBgra(_buffer, out _))
        {
            _timeouts = 0;
            _faults = 0;
            return _buffer;
        }

        bool timedOut = _source is DxgiFrameSource dxgi && dxgi.LastAcquireTimedOut;
        if (!NoteMiss(timedOut, _source is DxgiFrameSource, ref _timeouts, ref _faults, ref _forceGdi))
            return null;

        Recreate(region);
        if (_source != null && _source.TryCopyBgra(_buffer, out _))
        {
            _timeouts = 0;
            _faults = 0;
            return _buffer;
        }

        return null;
    }

    // Timeout yeni kare yok: GDI kilitlemez. Gerçek DXGI hatası üçüncüde GDI'de kalır.
    internal static bool NoteMiss(bool timedOut, bool dxgiSource, ref int timeouts, ref int faults, ref bool forceGdi)
    {
        if (timedOut)
        {
            faults = 0;
            if (++timeouts >= 3)
                timeouts = 0;
            return false;
        }

        timeouts = 0;
        if (++faults < 3)
            return false;

        faults = 0;
        if (dxgiSource)
            forceGdi = true;
        return true;
    }

    private void Recreate(Rectangle region)
    {
        _source?.Dispose();
        _source = null;
        _region = region;
        _buffer = new byte[region.Width * region.Height * 4];
        if (!_forceGdi)
        {
            var dxgi = DxgiFrameSource.TryCreate(region);
            if (dxgi != null)
            {
                dxgi.AcquireTimeoutMs = 0;
                _source = dxgi;
            }
        }

        _source ??= new GdiFrameSource(region);
    }

    public void Dispose()
    {
        _source?.Dispose();
        _source = null;
    }
}
