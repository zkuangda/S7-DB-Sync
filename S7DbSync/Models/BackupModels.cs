using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace S7DbSync.Models;

public sealed class BackupItemRecord
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("typeName")]
    public string TypeName { get; set; } = string.Empty;

    [JsonPropertyName("datatypeId")]
    public int DatatypeId { get; set; }

    [JsonPropertyName("softdatatypeId")]
    public int SoftdatatypeId { get; set; }

    [JsonPropertyName("offset")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OffsetDisplay { get; set; }

    [JsonPropertyName("valueText")]
    public string ValueText { get; set; } = string.Empty;

    [JsonPropertyName("rawBase64")]
    public string RawBase64 { get; set; } = string.Empty;
}

public sealed class BackupSnapshot
{
    [JsonPropertyName("schemaVersion")]
    public string SchemaVersion { get; set; } = "1.0";

    [JsonPropertyName("backupTag")]
    public string BackupTag { get; set; } = "ManualRead";

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;

    [JsonPropertyName("plcIp")]
    public string PlcIp { get; set; } = string.Empty;

    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "S7CommPlus";

    [JsonPropertyName("cpuInfo")]
    public string CpuInfo { get; set; } = string.Empty;

    [JsonPropertyName("cpuSerial")]
    public string CpuSerial { get; set; } = string.Empty;

    [JsonPropertyName("dbNumber")]
    public int DbNumber { get; set; }

    [JsonPropertyName("dbSymbolName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DbSymbolName { get; set; }

    [JsonPropertyName("isOptimized")]
    public bool IsOptimized { get; set; }

    [JsonPropertyName("byteLength")]
    public int ByteLength { get; set; }

    [JsonPropertyName("crc32")]
    public string Crc32 { get; set; } = string.Empty;

    [JsonPropertyName("items")]
    public List<BackupItemRecord> Items { get; set; } = new();

    [JsonIgnore]
    public string TargetKey => DbNumber > 0
        ? $"DB{DbNumber}"
        : (string.IsNullOrWhiteSpace(DbSymbolName) ? "DB0" : DbSymbolName.Trim());
}

public sealed class LoadedBackupResult
{
    public bool IsRawBinary { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public BackupSnapshot Snapshot { get; set; } = new();
    public byte[] RawBytes { get; set; } = Array.Empty<byte>();
}

public sealed class DeviceFingerprintMismatch
{
    public bool HasMismatch { get; set; }
    public string BackupIp { get; set; } = string.Empty;
    public string TargetIp { get; set; } = string.Empty;
    public string BackupCpuInfo { get; set; } = string.Empty;
    public string TargetCpuInfo { get; set; } = string.Empty;
    public string BackupCpuSerial { get; set; } = string.Empty;
    public string TargetCpuSerial { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}
