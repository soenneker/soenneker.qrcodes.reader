using System;

namespace Soenneker.QrCodes.Reader.Internal;

internal ref struct QrBitReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _bit;
    internal int Remaining => _data.Length * 8 - _bit;

    internal int Read(int count)
    {
        if (count > Remaining) throw new FormatException();
        int value = 0;
        while (count > 0)
        {
            int available = 8 - (_bit & 7);
            int take = Math.Min(available, count);
            int chunk = _data[_bit / 8] >> (available - take);
            value = (value << take) | (chunk & ((1 << take) - 1));
            _bit += take;
            count -= take;
        }
        return value;
    }

    internal void ReadBytes(Span<byte> destination)
    {
        if ((_bit & 7) == 0)
        {
            _data.Slice(_bit / 8, destination.Length).CopyTo(destination);
            _bit += destination.Length * 8;
            return;
        }
        foreach (ref byte b in destination)
            b = (byte)Read(8);
    }
}
