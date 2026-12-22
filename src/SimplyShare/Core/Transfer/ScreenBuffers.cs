namespace SimplyShare.Core.Transfer;

// The receive loop has a single writer. The newest image is borrowed until
// the next image has been delivered. The renderer takes its own upload lease.
internal sealed class ScreenBuffers
{
    private byte[]? _front, _back;

    internal byte[] Next(int count, bool patch = false)
    {
        if (_back == null || _back.Length < count || (!patch && _back.Length != count))
            _back = GC.AllocateUninitializedArray<byte>(count);
        (_front, _back) = (_back, _front);
        return _front;
    }

    internal void Clear()
    {
        if (_front != null) Array.Clear(_front);
        if (_back != null) Array.Clear(_back);
        _front = _back = null;
    }
}
