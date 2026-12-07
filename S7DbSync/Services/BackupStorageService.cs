using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using S7DbSync.Models;

namespace S7DbSync.Services;

public sealed class BackupStorageService
{
    public const int MaxRecentItems = 10;

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions CanonicalCrcJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public string AppBaseDirectory { get; }
    public string BackupsDirectory { get; }
    public string RecentFilePath { get; }
    public string SettingsFilePath { get; }

    public BackupStorageService(string? appBaseDirectory = null)
    {
        AppBaseDirectory = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory;
        BackupsDirectory = Path.Combine(AppBaseDirectory, "Backups");
        RecentFilePath = Path.Combine(AppBaseDirectory, "recent.json");
        SettingsFilePath = Path.Combine(AppBaseDirectory, "settings.json");
    }

    public string BuildDefaultSymbolicFileName(BackupSnapshot snapshot, bool isPreWrite = false)
    {
        var ts = snapshot.Timestamp == default ? DateTimeOffset.Now : snapshot.Timestamp;
        return BuildBackupFileName(snapshot.PlcIp, snapshot.DbNumber, snapshot.DbSymbolName, ts, isPreWrite, ".json");
    }

    public string BuildDefaultRawFileName(BackupSnapshot meta, bool isPreWrite = false)
    {
        var ts = meta.Timestamp == default ? DateTimeOffset.Now : meta.Timestamp;
        return BuildBackupFileName(meta.PlcIp, meta.DbNumber, meta.DbSymbolName, ts, isPreWrite, ".bin");
    }

    public string ComputeSymbolicCrc32(BackupSnapshot snapshot)
    {
        // Canonical payload includes core identity + typed item payloads so any tampering is detected
        var canonicalPayload = new
        {
            snapshot.SchemaVersion,
            snapshot.PlcIp,
            snapshot.Protocol,
            snapshot.DbNumber,
            snapshot.IsOptimized,
            snapshot.Items
        };
        string json = JsonSerializer.Serialize(canonicalPayload, CanonicalCrcJsonOptions);
        return Crc32Helper.ComputeHex(json);
    }

    public string ComputeRawCrc32(byte[] rawData) => Crc32Helper.ComputeHex(rawData);

    public Task<string> SaveSymbolicBackupAsync(BackupSnapshot snapshot, bool isPreWrite = false, CancellationToken ct = default)
        => SaveSymbolicBackupToDirectoryAsync(snapshot, BackupsDirectory, isPreWrite, ct);

    public Task<string> SaveSymbolicBackupToDirectoryAsync(BackupSnapshot snapshot, string directory, bool isPreWrite = false, CancellationToken ct = default)
    {
        if (snapshot.Timestamp == default)
        {
            snapshot.Timestamp = DateTimeOffset.Now;
        }
        string fileName = BuildBackupFileName(snapshot.PlcIp, snapshot.DbNumber, snapshot.DbSymbolName, snapshot.Timestamp, isPreWrite, ".json");
        string fullPath = Path.Combine(directory, fileName);
        return SaveSymbolicBackupToPathAsync(snapshot, fullPath, isPreWrite, ct);
    }

    public async Task<string> SaveSymbolicBackupToPathAsync(BackupSnapshot snapshot, string fullPath, bool isPreWrite = false, CancellationToken ct = default)
    {
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        snapshot.SchemaVersion = "1.0";
        snapshot.BackupTag = isPreWrite ? "PreWrite" : "ManualArchive";
        if (snapshot.Timestamp == default)
        {
            snapshot.Timestamp = DateTimeOffset.Now;
        }
        snapshot.Crc32 = ComputeSymbolicCrc32(snapshot);

        string json = JsonSerializer.Serialize(snapshot, WriteJsonOptions);
        await File.WriteAllTextAsync(fullPath, json, new UTF8Encoding(false), ct);
        return fullPath;
    }

    public Task<string> SaveRawBackupAsync(BackupSnapshot meta, byte[] rawData, bool isPreWrite = false, CancellationToken ct = default)
        => SaveRawBackupToDirectoryAsync(meta, rawData, BackupsDirectory, isPreWrite, ct);

    public Task<string> SaveRawBackupToDirectoryAsync(BackupSnapshot meta, byte[] rawData, string directory, bool isPreWrite = false, CancellationToken ct = default)
    {
        if (meta.Timestamp == default)
        {
            meta.Timestamp = DateTimeOffset.Now;
        }
        string binName = BuildBackupFileName(meta.PlcIp, meta.DbNumber, meta.DbSymbolName, meta.Timestamp, isPreWrite, ".bin");
        string binPath = Path.Combine(directory, binName);
        return SaveRawBackupToPathAsync(meta, rawData, binPath, isPreWrite, ct);
    }

    public async Task<string> SaveRawBackupToPathAsync(BackupSnapshot meta, byte[] rawData, string binPath, bool isPreWrite = false, CancellationToken ct = default)
    {
        string? dir = Path.GetDirectoryName(binPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        meta.SchemaVersion = "1.0";
        meta.BackupTag = isPreWrite ? "PreWrite" : "ManualArchive";
        if (meta.Timestamp == default)
        {
            meta.Timestamp = DateTimeOffset.Now;
        }
        meta.ByteLength = rawData.Length;
        meta.Crc32 = ComputeRawCrc32(rawData);
        meta.Items = new List<BackupItemRecord>();

        string metaPath = Path.ChangeExtension(binPath, ".meta.json");

        await File.WriteAllBytesAsync(binPath, rawData, ct);
        string metaJson = JsonSerializer.Serialize(meta, WriteJsonOptions);
        await File.WriteAllTextAsync(metaPath, metaJson, new UTF8Encoding(false), ct);
        return binPath;
    }

    public async Task<LoadedBackupResult> LoadBackupAsync(string filePath, CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("指定的备份文件不存在。", filePath);
        }

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".bin")
        {
            return await LoadRawBackupAsync(filePath, ct);
        }

        if (filePath.EndsWith(".meta.json", StringComparison.OrdinalIgnoreCase))
        {
            string binPath = filePath.Substring(0, filePath.Length - ".meta.json".Length) + ".bin";
            if (!File.Exists(binPath))
            {
                throw new FileNotFoundException("未找到与 .meta.json 配套的 .bin 二进制数据文件。", binPath);
            }
            return await LoadRawBackupAsync(binPath, ct);
        }

        return await LoadSymbolicBackupAsync(filePath, ct);
    }

    private async Task<LoadedBackupResult> LoadSymbolicBackupAsync(string jsonPath, CancellationToken ct)
    {
        string json = await File.ReadAllTextAsync(jsonPath, Encoding.UTF8, ct);
        var snapshot = JsonSerializer.Deserialize<BackupSnapshot>(json, ReadJsonOptions)
            ?? throw new InvalidDataException("备份 JSON 文件解析失败或为空。");

        if (string.IsNullOrWhiteSpace(snapshot.SchemaVersion))
        {
            throw new InvalidDataException("备份文件缺少 schemaVersion 字段，不是有效的 S7-DB-Sync 备份文件。");
        }

        if (snapshot.DbNumber <= 0 && string.IsNullOrWhiteSpace(snapshot.DbSymbolName))
        {
            throw new InvalidDataException("备份文件中的 dbNumber 与 dbSymbolName 均无效。");
        }

        string expectedCrc = ComputeSymbolicCrc32(snapshot);
        if (!string.Equals(expectedCrc, snapshot.Crc32, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"备份文件 CRC32 校验失败（可能已被篡改或损坏）！期望: {snapshot.Crc32}，实际计算: {expectedCrc}");
        }

        // Verify strong type codes and base64 payload integrity for every item
        foreach (var item in snapshot.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Path))
            {
                throw new InvalidDataException("备份中存在路径为空的变量项。");
            }
            if (item.SoftdatatypeId <= 0)
            {
                throw new InvalidDataException($"变量 {item.Path} 缺少有效的 softdatatypeId 类型码。");
            }
            if (!string.IsNullOrEmpty(item.RawBase64))
            {
                try
                {
                    _ = Convert.FromBase64String(item.RawBase64);
                }
                catch (FormatException)
                {
                    throw new InvalidDataException($"变量 {item.Path} 的 rawBase64 载荷损坏。");
                }
            }
        }

        return new LoadedBackupResult
        {
            IsRawBinary = false,
            FilePath = jsonPath,
            Snapshot = snapshot
        };
    }

    private async Task<LoadedBackupResult> LoadRawBackupAsync(string binPath, CancellationToken ct)
    {
        byte[] rawBytes = await File.ReadAllBytesAsync(binPath, ct);
        string metaPath = Path.ChangeExtension(binPath, ".meta.json");
        if (!File.Exists(metaPath))
        {
            throw new InvalidDataException($"缺少配套元数据文件：{Path.GetFileName(metaPath)}，无法校验 CRC32 与目标 DB 指纹。");
        }

        string metaJson = await File.ReadAllTextAsync(metaPath, Encoding.UTF8, ct);
        var meta = JsonSerializer.Deserialize<BackupSnapshot>(metaJson, ReadJsonOptions)
            ?? throw new InvalidDataException("原始字节元数据 .meta.json 解析失败。");

        string expectedCrc = ComputeRawCrc32(rawBytes);
        if (!string.Equals(expectedCrc, meta.Crc32, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"二进制备份 CRC32 校验失败（文件可能已损坏或被修改）！期望: {meta.Crc32}，实际: {expectedCrc}");
        }

        if (meta.ByteLength > 0 && meta.ByteLength != rawBytes.Length)
        {
            throw new InvalidDataException($"二进制长度与元数据不符：元数据={meta.ByteLength} 字节，实际={rawBytes.Length} 字节。");
        }

        meta.ByteLength = rawBytes.Length;
        return new LoadedBackupResult
        {
            IsRawBinary = true,
            FilePath = binPath,
            Snapshot = meta,
            RawBytes = rawBytes
        };
    }

    public DeviceFingerprintMismatch CheckDeviceFingerprint(
        BackupSnapshot backup,
        string targetIp,
        string targetCpuInfo,
        string targetCpuSerial)
    {
        var reasons = new List<string>();

        if (!string.IsNullOrWhiteSpace(backup.PlcIp) &&
            !string.IsNullOrWhiteSpace(targetIp) &&
            !string.Equals(backup.PlcIp.Trim(), targetIp.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add($"IP 不一致（备份: {backup.PlcIp} ≠ 目标: {targetIp}）");
        }

        if (!string.IsNullOrWhiteSpace(backup.CpuInfo) &&
            !string.IsNullOrWhiteSpace(targetCpuInfo) &&
            !string.Equals(backup.CpuInfo.Trim(), targetCpuInfo.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add($"CPU 型号不一致（备份: {backup.CpuInfo} ≠ 目标: {targetCpuInfo}）");
        }

        if (!string.IsNullOrWhiteSpace(backup.CpuSerial) &&
            !string.IsNullOrWhiteSpace(targetCpuSerial) &&
            !string.Equals(backup.CpuSerial.Trim(), targetCpuSerial.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add($"CPU 序列号不一致（备份: {backup.CpuSerial} ≠ 目标: {targetCpuSerial}）");
        }

        return new DeviceFingerprintMismatch
        {
            HasMismatch = reasons.Count > 0,
            BackupIp = backup.PlcIp,
            TargetIp = targetIp,
            BackupCpuInfo = backup.CpuInfo,
            TargetCpuInfo = targetCpuInfo,
            BackupCpuSerial = backup.CpuSerial,
            TargetCpuSerial = targetCpuSerial,
            Reason = string.Join("；", reasons)
        };
    }

    public List<RecentHistoryItem> LoadRecentHistory()
    {
        try
        {
            if (!File.Exists(RecentFilePath))
                return new List<RecentHistoryItem>();

            string json = File.ReadAllText(RecentFilePath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<RecentHistoryItem>>(json, ReadJsonOptions);
            return list ?? new List<RecentHistoryItem>();
        }
        catch
        {
            return new List<RecentHistoryItem>();
        }
    }

    public void SaveRecentHistory(ConnectionConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Ip)) return;

        var list = LoadRecentHistory();
        list.RemoveAll(x => string.Equals(x.Ip, config.Ip.Trim(), StringComparison.OrdinalIgnoreCase));
        list.Insert(0, new RecentHistoryItem
        {
            Ip = config.Ip.Trim(),
            DbExpression = config.DbExpression?.Trim() ?? "100",
            Mode = config.Mode,
            Rack = config.Rack,
            Slot = config.Slot,
            Username = config.Username?.Trim() ?? string.Empty,
            RawByteLength = Math.Max(0, config.RawByteLength),
            OpcUaPort = config.OpcUaPort > 0 ? config.OpcUaPort : 4840,
            OpcUaSecurityPolicy = string.IsNullOrWhiteSpace(config.OpcUaSecurityPolicy) ? "Auto" : config.OpcUaSecurityPolicy,
            LastUsedAt = DateTimeOffset.Now
        });

        if (list.Count > MaxRecentItems)
        {
            list = list.Take(MaxRecentItems).ToList();
        }

        try
        {
            string json = JsonSerializer.Serialize(list, WriteJsonOptions);
            File.WriteAllText(RecentFilePath, json, new UTF8Encoding(false));
        }
        catch
        {
            // Do not crash app if recent.json cannot be written
        }
    }

    public UserSettings LoadUserSettings()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
                var settings = JsonSerializer.Deserialize<UserSettings>(json, ReadJsonOptions);
                if (settings != null)
                {
                    return settings;
                }
            }
        }
        catch
        {
            // Fallback to defaults or recent history if corrupted
        }

        var recent = LoadRecentHistory();
        if (recent.Count > 0)
        {
            var latest = recent[0];
            return new UserSettings
            {
                LastIp = latest.Ip,
                LastDbExpression = string.IsNullOrWhiteSpace(latest.DbExpression) ? "100" : latest.DbExpression,
                LastMode = latest.Mode,
                LastRack = latest.Rack,
                LastSlot = latest.Slot,
                LastUsername = latest.Username,
                LastRawByteLength = latest.RawByteLength,
                LastOpcUaPort = latest.OpcUaPort > 0 ? latest.OpcUaPort : 4840,
                LastOpcUaSecurityPolicy = string.IsNullOrWhiteSpace(latest.OpcUaSecurityPolicy) ? "Auto" : latest.OpcUaSecurityPolicy
            };
        }

        return new UserSettings();
    }

    public void SaveUserSettings(UserSettings settings)
    {
        try
        {
            string json = JsonSerializer.Serialize(settings, WriteJsonOptions);
            File.WriteAllText(SettingsFilePath, json, new UTF8Encoding(false));
        }
        catch
        {
            // Do not crash app if settings.json cannot be written
        }
    }

    private static string BuildBackupFileName(string plcIp, int dbNumber, string? dbSymbolName, DateTimeOffset ts, bool isPreWrite, string ext)
    {
        string safeIp = string.IsNullOrWhiteSpace(plcIp)
            ? "unknown"
            : plcIp.Trim().Replace(':', '_').Replace('/', '_').Replace('\\', '_');
        string dbPart = dbNumber > 0
            ? $"DB{dbNumber}"
            : SanitizeFileNameSegment(string.IsNullOrWhiteSpace(dbSymbolName) ? "DB0" : dbSymbolName);
        string suffix = isPreWrite ? "_PreWrite" : string.Empty;
        return $"{safeIp}_{dbPart}_{ts:yyyyMMdd_HHmmss}{suffix}{ext}";
    }

    private static string SanitizeFileNameSegment(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c);
        }
        return sb.Length > 0 ? sb.ToString() : "DB";
    }
}
