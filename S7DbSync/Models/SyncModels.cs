using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace S7DbSync.Models;

public enum DiffStatus
{
    Read,
    Modified,
    Unchanged,
    Added,
    Deleted,
    TypeMismatch,
    Unsupported,
    DryRunPassed,
    WrittenVerified,
    WrittenRefreshed,
    SkippedUnchecked,
    SkippedReadOnly,
    WriteFailed
}

public static class DiffStatusHelper
{
    public static string GetDisplayText(DiffStatus status) => status switch
    {
        DiffStatus.Read => "已读取",
        DiffStatus.Modified => "值有差异(待写回)",
        DiffStatus.Unchanged => "值一致(自动跳过)",
        DiffStatus.Added => "新增变量",
        DiffStatus.Deleted => "已删除(跳过)",
        DiffStatus.TypeMismatch => "类型不匹配(强制跳过)",
        DiffStatus.Unsupported => "不支持类型(已跳过)",
        DiffStatus.DryRunPassed => "演练通过(未下发)",
        DiffStatus.WrittenVerified => "已写入并校验一致",
        DiffStatus.WrittenRefreshed => "已写入(已被PLC扫描刷新)",
        DiffStatus.SkippedUnchecked => "已取消勾选",
        DiffStatus.SkippedReadOnly => "已跳过(只读/PLC拒绝)",
        DiffStatus.WriteFailed => "写入失败",
        _ => status.ToString()
    };

    public static bool IsWritableCandidate(DiffStatus status) =>
        status is DiffStatus.Modified or DiffStatus.Unchanged or DiffStatus.Read;
}

public sealed class SymbolicVariableItem
{
    public bool Selected { get; set; }
    public int DbNumber { get; set; }
    public string DbSymbolName { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    [JsonIgnore]
    public string AccessSequence { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public string OffsetDisplay { get; set; } = string.Empty;
    public int DatatypeId { get; set; }
    public int SoftdatatypeId { get; set; }
    public string BackupValueText { get; set; } = string.Empty;
    public string BackupRawBase64 { get; set; } = string.Empty;
    public string OnlineValueText { get; set; } = string.Empty;
    public string OnlineRawBase64 { get; set; } = string.Empty;
    public int? OnlineSoftdatatypeId { get; set; }
    public string? OnlineTypeName { get; set; }
    public DiffStatus Status { get; set; } = DiffStatus.Read;
    public string StatusDetail { get; set; } = string.Empty;

    [JsonIgnore]
    public string TargetKey => DbNumber > 0
        ? $"DB{DbNumber}"
        : (string.IsNullOrWhiteSpace(DbSymbolName) ? "DB0" : DbSymbolName.Trim());
}

public sealed class SymbolicSyncSummary
{
    public int TotalCount { get; set; }
    public int DiffCount { get; set; }
    public int WrittenVerifiedCount { get; set; }
    public int WrittenRefreshedCount { get; set; }
    public int DryRunPassedCount { get; set; }
    public int SkippedCount { get; set; }
    public int ReadOnlySkippedCount { get; set; }
    public int FailedCount { get; set; }
    public int SplitRetryCount { get; set; }
    public List<string> PreWriteBackupPaths { get; set; } = new();
    public List<string> Logs { get; set; } = new();
}

public sealed class RawByteDiffSummary
{
    public int DbNumber { get; set; }
    public int BackupLength { get; set; }
    public int CurrentPlcLength { get; set; }
    public int DiffByteCount { get; set; }
    public bool IsBlockedByShrink => CurrentPlcLength < BackupLength;
    public bool RequiresHighRiskConfirmation => CurrentPlcLength >= BackupLength;
    public byte[] BackupData { get; set; } = Array.Empty<byte>();
    public byte[] OnlineData { get; set; } = Array.Empty<byte>();
}

public sealed class RawByteWriteResult
{
    public bool Success { get; set; }
    public bool DryRun { get; set; }
    public int DbNumber { get; set; }
    public int BytesWritten { get; set; }
    public int VerifiedMatchBytes { get; set; }
    public int RefreshedDiffBytes { get; set; }
    public string PreWriteBackupPath { get; set; } = string.Empty;
    public byte[] PostReadData { get; set; } = Array.Empty<byte>();
    public string Message { get; set; } = string.Empty;
}
