using System;
using System.Buffers;
using System.Threading;

namespace Soenneker.QrCodes.Reader.Internal;

internal sealed class GrayImage(int width, int height) : IDisposable
{
    private byte[]? _pixels = ArrayPool<byte>.Shared.Rent(width * height);
    internal int Width => width;
    internal int Height => height;
    internal Span<byte> Pixels => _pixels.AsSpan(0, width * height);

    public void Dispose()
    {
        byte[]? pixels = Interlocked.Exchange(ref _pixels, null);
        if (pixels != null) ArrayPool<byte>.Shared.Return(pixels, clearArray: true);
    }
}
