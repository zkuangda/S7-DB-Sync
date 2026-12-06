using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace S7DbSync.Drivers;

public sealed class SymbolicOnlineTag
{
    public int DbNumber { get; set; }
    public string Path { get; set; } = string.Empty;
    public string AccessSequence { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public int DatatypeId { get; set; }
    public int SoftdatatypeId { get; set; }
    public string ValueText { get; set; } = string.Empty;
    public string RawBase64 { get; set; } = string.Empty;
    public bool IsSupported { get; set; } = true;
    public string SkipReason { get; set; } = string.Empty;
}

public sealed class SymbolicDbReadResult
{
    public int DbNumber { get; set; }
    public string DbSymbolName { get; set; } = string.Empty;
    public bool IsOptimized { get; set; }
    public List<SymbolicOnlineTag> Tags { get; set; } = new();
}

public sealed class SymbolicWriteEntry
{
    public string Path { get; set; } = string.Empty;
    public string AccessSequence { get; set; } = string.Empty;
    public int DatatypeId { get; set; }
    public int SoftdatatypeId { get; set; }
    public string RawBase64 { get; set; } = string.Empty;
}

public sealed class SymbolicBatchWriteResult
{
    /// <summary>
    /// Non-zero when the entire batch failed at protocol/packet level (triggering binary split).
    /// </summary>
    public bool BatchRejected { get; set; }
    public ulong ReturnValue { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
    /// <summary>
    /// Per-item error codes aligned 1:1 with input entries (0 = success).
    /// </summary>
    public List<ulong> ItemErrors { get; set; } = new();
}

public interface IS7SymbolicClient : IDisposable
{
    string Ip { get; }
    string CpuInfo { get; }
    string CpuSerial { get; }
    bool IsTls { get; }
    int MaxTagsPerWrite { get; }

    Task<SymbolicDbReadResult> ReadDbAsync(int dbNumber, CancellationToken ct = default);
    Task<SymbolicBatchWriteResult> WriteBatchAsync(IReadOnlyList<SymbolicWriteEntry> entries, CancellationToken ct = default);
}

public interface IS7RawClient : IDisposable
{
    string Ip { get; }
    int MaxPduSize { get; }
    string ProtocolKey { get; }
    string CpuInfo { get; }

    Task<byte[]> ReadBytesAsync(int dbNumber, int startByteAdr, int count, CancellationToken ct = default);
    Task WriteBytesAsync(int dbNumber, int startByteAdr, byte[] data, CancellationToken ct = default);
}
