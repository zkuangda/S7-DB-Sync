using System;
using System.Text;

namespace S7DbSync.Services;

/// <summary>
/// Zero-dependency IEEE 802.3 CRC-32 calculator for backup integrity verification.
/// </summary>
public static class Crc32Helper
{
    private static readonly uint[] Table = CreateTable();

    private static uint[] CreateTable()
    {
        const uint poly = 0xEDB88320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int j = 0; j < 8; j++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ poly : (crc >> 1);
            }
            table[i] = crc;
        }
        return table;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc = (crc >> 8) ^ Table[(crc ^ b) & 0xFF];
        }
        return ~crc;
    }

    public static string ComputeHex(ReadOnlySpan<byte> data) => Compute(data).ToString("X8");

    public static string ComputeHex(string utf8Text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(utf8Text ?? string.Empty);
        return ComputeHex(bytes);
    }
}
