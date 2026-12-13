using System;

namespace Soenneker.QrCodes.Reader.Internal;

internal static class QrReedSolomon
{
    private static readonly byte[] Exp = new byte[512];
    private static readonly int[] Log = new int[256];

    static QrReedSolomon()
    {
        int value = 1;
        for (int i = 0; i < 255; i++)
        {
            Exp[i] = (byte)value;
            Log[value] = i;
            value <<= 1;
            if (value >= 256) value ^= 0x11D;
        }
        for (int i = 255; i < Exp.Length; i++) Exp[i] = Exp[i - 255];
    }

    private static byte Multiply(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];
    private static byte Divide(byte a, byte b) => a == 0 ? (byte)0 : Exp[(Log[a] - Log[b] + 255) % 255];

    private static bool HasErrors(ReadOnlySpan<byte> block, Span<byte> syndromes)
    {
        bool errors = false;
        for (int i = 0; i < syndromes.Length; i++)
        {
            byte value = 0;
            foreach (byte b in block)
                value = (byte)((value == 0 ? 0 : Exp[Log[value] + i]) ^ b);
            syndromes[i] = value;
            errors |= value != 0;
        }
        return errors;
    }

    internal static int Correct(Span<byte> block, int count)
    {
        // QR Model 2 has at most 30 correction words per block.
        Span<byte> syndromes = stackalloc byte[count];
        if (!HasErrors(block, syndromes)) return 0;

        // Berlekamp–Massey: locator coefficients are stored in increasing degree order.
        Span<byte> locator = stackalloc byte[count + 1];
        Span<byte> previous = stackalloc byte[count + 1];
        Span<byte> saved = stackalloc byte[count + 1];
        locator.Clear();
        previous.Clear();
        locator[0] = previous[0] = 1;
        int degree = 0, shift = 1;
        byte lastDiscrepancy = 1;
        for (int n = 0; n < count; n++)
        {
            byte discrepancy = syndromes[n];
            for (int i = 1; i <= degree; i++) discrepancy ^= Multiply(locator[i], syndromes[n - i]);
            if (discrepancy == 0) { shift++; continue; }
            if (2 * degree <= n) locator.CopyTo(saved);
            byte factor = Divide(discrepancy, lastDiscrepancy);
            for (int i = 0; i + shift < locator.Length; i++) locator[i + shift] ^= Multiply(factor, previous[i]);
            if (2 * degree <= n)
            {
                degree = n + 1 - degree;
                saved.CopyTo(previous);
                lastDiscrepancy = discrepancy;
                shift = 1;
            }
            else shift++;
        }
        if (degree == 0 || degree * 2 > count) return -1;

        Span<int> positions = stackalloc int[degree];
        Span<byte> locations = stackalloc byte[degree];
        int found = 0;
        for (int position = 0; position < block.Length; position++)
        {
            int power = block.Length - 1 - position;
            byte inverse = Exp[(255 - power) % 255];
            byte value = locator[degree];
            for (int i = degree - 1; i >= 0; i--) value = (byte)(Multiply(value, inverse) ^ locator[i]);
            if (value != 0) continue;
            if (found == degree) return -1;
            positions[found] = position;
            locations[found++] = Exp[power];
        }
        if (found != degree) return -1;

        // Solve S_j = sum(error_i * location_i^j) over GF(256).
        int stride = degree + 1;
        Span<byte> equations = stackalloc byte[degree * stride];
        for (int col = 0; col < degree; col++)
        {
            byte power = 1;
            for (int row = 0; row < degree; row++)
            {
                equations[row * stride + col] = power;
                power = Multiply(power, locations[col]);
            }
        }
        for (int row = 0; row < degree; row++) equations[row * stride + degree] = syndromes[row];
        for (int col = 0; col < degree; col++)
        {
            int pivot = col;
            while (pivot < degree && equations[pivot * stride + col] == 0) pivot++;
            if (pivot == degree) return -1;
            for (int j = col; j <= degree; j++)
                (equations[col * stride + j], equations[pivot * stride + j]) = (equations[pivot * stride + j], equations[col * stride + j]);
            byte divisor = equations[col * stride + col];
            for (int j = col; j <= degree; j++) equations[col * stride + j] = Divide(equations[col * stride + j], divisor);
            for (int row = 0; row < degree; row++)
            {
                if (row == col) continue;
                byte factor = equations[row * stride + col];
                for (int j = col; j <= degree; j++) equations[row * stride + j] ^= Multiply(factor, equations[col * stride + j]);
            }
        }
        for (int i = 0; i < degree; i++) block[positions[i]] ^= equations[i * stride + degree];
        return HasErrors(block, syndromes) ? -1 : degree;
    }
}
