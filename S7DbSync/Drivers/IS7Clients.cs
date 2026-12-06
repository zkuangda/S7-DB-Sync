using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace S7DbSync.Drivers;

public sealed class DbTarget
{
    public int? DbNumber { get; init; }
    public string? SymbolName { get; init; }

    public bool IsNumeric => DbNumber.HasValue && DbNumber.Value > 0;
    public string Key => IsNumeric ? $"DB{DbNumber!.Value}" : (SymbolName?.Trim() ?? string.Empty);
    public string DisplayText => Key;

    public static DbTarget FromNumber(int dbNumber) => new() { DbNumber = dbNumber };
    public static DbTarget FromSymbol(string symbolName) => new() { SymbolName = symbolName.Trim() };
}

public sealed class DbBlockDescriptor
{
    public int DbNumber { get; set; }
    public string SymbolName { get; set; } = string.Empty;
    public string NodeId { get; set; } = string.Empty;
    public string SourceArea { get; set; } = string.Empty;

    public string DisplayLabel
    {
        get
        {
            if (DbNumber > 0)
            {
                if (string.IsNullOrWhiteSpace(SymbolName) ||
                    string.Equals(SymbolName, $"DB{DbNumber}", StringComparison.OrdinalIgnoreCase))
                {
                    return $"DB{DbNumber}";
                }
                return $"DB{DbNumber} ({SymbolName})";
            }
            return SymbolName;
        }
    }

    public string ExpressionToken => DbNumber > 0 ? DbNumber.ToString() : SymbolName;
}

public sealed class SymbolicOnlineTag
{
    public int DbNumber { get; set; }
    public string DbSymbolName { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string AccessSequence { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public int DatatypeId { get; set; }
    public int SoftdatatypeId { get; set; }
    public string OffsetDisplay { get; set; } = string.Empty;
    public uint? NonOptByteOffset { get; set; }
    public byte? NonOptBitOffset { get; set; }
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

    public string TargetKey => DbNumber > 0
        ? $"DB{DbNumber}"
        : (string.IsNullOrWhiteSpace(DbSymbolName) ? "DB0" : DbSymbolName);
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
    string ProtocolKey => "S7CommPlus";
    string CpuInfo { get; }
    string CpuSerial { get; }
    bool IsTls { get; }
    int MaxTagsPerWrite { get; }

    Task<SymbolicDbReadResult> ReadDbAsync(int dbNumber, CancellationToken ct = default);

    Task<SymbolicDbReadResult> ReadDbBySymbolAsync(string dbSymbolName, CancellationToken ct = default) =>
        throw new NotSupportedException("当前符号协议驱动不支持按符号名直接读取 DB。");

    Task<SymbolicDbReadResult> ReadTargetAsync(DbTarget target, CancellationToken ct = default) =>
        target.IsNumeric
            ? ReadDbAsync(target.DbNumber!.Value, ct)
            : ReadDbBySymbolAsync(target.SymbolName ?? string.Empty, ct);

    Task<List<DbBlockDescriptor>> ListDatablocksAsync(CancellationToken ct = default) =>
        Task.FromResult(new List<DbBlockDescriptor>());

    Task<SymbolicBatchWriteResult> WriteBatchAsync(IReadOnlyList<SymbolicWriteEntry> entries, CancellationToken ct = default);
}

public interface IS7RawClient : IDisposable
{
    string Ip { get; }
    int MaxPduSize { get; }
    string ProtocolKey { get; }
    string CpuInfo { get; }
    string CpuSerial => string.Empty;

    Task<int?> TryGetExactDbLengthAsync(int dbNumber, CancellationToken ct = default) =>
        Task.FromResult<int?>(null);

    Task<byte[]> ReadBytesAsync(int dbNumber, int startByteAdr, int count, CancellationToken ct = default);
    Task WriteBytesAsync(int dbNumber, int startByteAdr, byte[] data, CancellationToken ct = default);
}
