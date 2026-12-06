using System;
using System.Buffers.Binary;
using System.Globalization;

namespace S7DbSync.Services;

public sealed class BigEndianDecodeResult
{
    public int Offset { get; init; }
    public string Bits { get; init; } = "—";
    public string ByteHexDec { get; init; } = "—";
    public string Int16Text { get; init; } = "—";
    public string UInt16Text { get; init; } = "—";
    public string DInt32Text { get; init; } = "—";
    public string RealText { get; init; } = "—";
}

/// <summary>
/// Siemens S7 Big-Endian real-time multi-type decoder for the Hex Data Grid bottom bar.
/// </summary>
public static class BigEndianDecoder
{
    public static BigEndianDecodeResult Decode(byte[] data, int offset)
    {
        if (data == null || offset < 0 || offset >= data.Length)
        {
            return new BigEndianDecodeResult { Offset = Math.Max(0, offset) };
        }

        byte b = data[offset];
        char[] bits = new char[8];
        for (int i = 0; i < 8; i++)
        {
            // Display Bool[7..0] or Bool[0..7]: show explicit bit index 0..7
            bits[i] = ((b >> i) & 1) == 1 ? '1' : '0';
        }
        string bitStr = $"[0..7]={bits[0]}{bits[1]}{bits[2]}{bits[3]} {bits[4]}{bits[5]}{bits[6]}{bits[7]}";

        string int16Text = "—";
        string uint16Text = "—";
        if (offset + 2 <= data.Length)
        {
            ReadOnlySpan<byte> s2 = data.AsSpan(offset, 2);
            int16Text = BinaryPrimitives.ReadInt16BigEndian(s2).ToString(CultureInfo.InvariantCulture);
            uint16Text = BinaryPrimitives.ReadUInt16BigEndian(s2).ToString(CultureInfo.InvariantCulture);
        }

        string dint32Text = "—";
        string realText = "—";
        if (offset + 4 <= data.Length)
        {
            ReadOnlySpan<byte> s4 = data.AsSpan(offset, 4);
            dint32Text = BinaryPrimitives.ReadInt32BigEndian(s4).ToString(CultureInfo.InvariantCulture);
            float f = BinaryPrimitives.ReadSingleBigEndian(s4);
            realText = float.IsFinite(f) ? f.ToString("G7", CultureInfo.InvariantCulture) : f.ToString(CultureInfo.InvariantCulture);
        }

        return new BigEndianDecodeResult
        {
            Offset = offset,
            Bits = bitStr,
            ByteHexDec = $"0x{b:X2} ({b})",
            Int16Text = int16Text,
            UInt16Text = uint16Text,
            DInt32Text = dint32Text,
            RealText = realText
        };
    }
}
