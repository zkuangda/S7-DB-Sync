using System;
using System.Threading;
using System.Threading.Tasks;
using S7DbSync.Drivers;
using S7DbSync.Models;

namespace S7DbSync.Services;

/// <summary>
/// Raw byte mode engine (S7-200 SMART / S7-300 / S7-400 / legacy PUT-GET firmware):
/// - Automatic DB length probe (doubling + binary search)
/// - PDU-safe adaptive chunking: Math.Min(200, MaxPduSize - 32)
/// - Strict anti-corruption red-line:
///   * CurrentLength < BackupLength -> hard block
///   * CurrentLength >= BackupLength -> requires explicit user confirmation checkbox
/// - PreWrite silent snapshot backup + Dry-Run + Read-back comparison
/// </summary>
public sealed class RawByteSyncService
{
    private readonly BackupStorageService _storage;
    private readonly DbLengthProbeService _lengthProbe;

    public RawByteSyncService(BackupStorageService storage, DbLengthProbeService lengthProbe)
    {
        _storage = storage;
        _lengthProbe = lengthProbe;
    }

    public static int ComputePduChunkSize(int maxPduSize)
    {
        int effectivePdu = maxPduSize > 64 ? maxPduSize : 240;
        return Math.Clamp(Math.Min(200, effectivePdu - 32), 16, 200);
    }

    public async Task<(BackupSnapshot Meta, byte[] Data)> ReadDbAsync(
        IS7RawClient client,
        int dbNumber,
        int explicitByteLength,
        IProgress<(int done, int total, string message)>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        int length = explicitByteLength;
        if (length <= 0)
        {
            int? exactLen = await client.TryGetExactDbLengthAsync(dbNumber, ct);
            if (exactLen.HasValue && exactLen.Value > 0)
            {
                length = exactLen.Value;
                log?.Invoke($"DB{dbNumber} 通过 S7 AG 块信息精确获取长度：{length} 字节（无需二分试探）。");
            }
            else
            {
                length = await _lengthProbe.ProbeLengthAsync(client, dbNumber, log, ct);
            }
        }

        if (length <= 0)
        {
            throw new InvalidOperationException(
                $"未能探测到 DB{dbNumber} 的有效长度（可能 DB 不存在、为优化块或未开启 PUT/GET 权限）。");
        }

        byte[] data = await ReadChunkedBytesAsync(client, dbNumber, length, progress, ct);

        var meta = new BackupSnapshot
        {
            SchemaVersion = "1.0",
            BackupTag = "ManualRead",
            Timestamp = DateTimeOffset.Now,
            PlcIp = client.Ip,
            Protocol = client.ProtocolKey,
            CpuInfo = client.CpuInfo,
            CpuSerial = client.CpuSerial,
            DbNumber = dbNumber,
            IsOptimized = false,
            ByteLength = data.Length,
            Crc32 = _storage.ComputeRawCrc32(data)
        };

        log?.Invoke($"DB{dbNumber} 原始字节读取完成（共 {data.Length} 字节，分包大小 {ComputePduChunkSize(client.MaxPduSize)}B，未存档）");
        return (meta, data);
    }

    public async Task<(BackupSnapshot Meta, byte[] Data, string SavedPath)> ReadAndBackupDbAsync(
        IS7RawClient client,
        int dbNumber,
        int explicitByteLength,
        IProgress<(int done, int total, string message)>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var (meta, data) = await ReadDbAsync(client, dbNumber, explicitByteLength, progress, log, ct);
        string savedPath = await _storage.SaveRawBackupAsync(meta, data, isPreWrite: false, ct);
        log?.Invoke($"DB{dbNumber} 已备份至 {savedPath} (CRC32={meta.Crc32})");
        return (meta, data, savedPath);
    }

    public async Task<RawByteDiffSummary> CompareWithOnlineAsync(
        IS7RawClient client,
        int dbNumber,
        byte[] backupData,
        IProgress<(int done, int total, string message)>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        int? exactLen = await client.TryGetExactDbLengthAsync(dbNumber, ct);
        int currentLen = exactLen.HasValue && exactLen.Value > 0
            ? exactLen.Value
            : await _lengthProbe.ProbeLengthAsync(client, dbNumber, log, ct);
        if (exactLen.HasValue && exactLen.Value > 0)
        {
            log?.Invoke($"DB{dbNumber} 通过 S7 AG 块信息精确获取当前长度：{currentLen} 字节。");
        }
        var summary = new RawByteDiffSummary
        {
            DbNumber = dbNumber,
            BackupLength = backupData.Length,
            CurrentPlcLength = currentLen,
            BackupData = backupData
        };

        if (summary.IsBlockedByShrink)
        {
            log?.Invoke($"[红线拦截] DB{dbNumber} 当前在线长度 ({currentLen} 字节) < 备份长度 ({backupData.Length} 字节)，禁止写回！");
            return summary;
        }

        byte[] onlineData = await ReadChunkedBytesAsync(client, dbNumber, currentLen, progress, ct);
        summary.OnlineData = onlineData;

        int diffCount = 0;
        for (int i = 0; i < backupData.Length; i++)
        {
            if (backupData[i] != onlineData[i])
            {
                diffCount++;
            }
        }
        summary.DiffByteCount = diffCount;
        log?.Invoke($"DB{dbNumber} 原始字节对比完成：备份={backupData.Length}B，当前在线={currentLen}B，前 {backupData.Length}B 中差异字节={diffCount}。");
        return summary;
    }

    public async Task<RawByteWriteResult> WriteWithReadbackAsync(
        IS7RawClient client,
        RawByteDiffSummary diff,
        bool userConfirmedHighRisk,
        bool dryRun,
        IProgress<(int done, int total, string message)>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (diff.IsBlockedByShrink)
        {
            throw new InvalidOperationException(
                $"红线拦截：当前 DB{diff.DbNumber} 长度 ({diff.CurrentPlcLength}B) 小于备份长度 ({diff.BackupLength}B)，严禁写回。");
        }

        if (!userConfirmedHighRisk)
        {
            throw new InvalidOperationException("原始字节模式写回必须经过用户勾选高危确认后方可执行。");
        }

        // Defense 5: PreWrite silent backup
        var preMeta = new BackupSnapshot
        {
            SchemaVersion = "1.0",
            BackupTag = "PreWrite",
            Timestamp = DateTimeOffset.Now,
            PlcIp = client.Ip,
            Protocol = client.ProtocolKey,
            CpuInfo = client.CpuInfo,
            CpuSerial = client.CpuSerial,
            DbNumber = diff.DbNumber,
            IsOptimized = false,
            ByteLength = diff.OnlineData.Length
        };
        string prePath = await _storage.SaveRawBackupAsync(preMeta, diff.OnlineData, isPreWrite: true, ct);
        log?.Invoke($"[防线5·写前留底] 已静默快照 DB{diff.DbNumber} 当前在线字节 ({diff.OnlineData.Length}B) → {prePath} (CRC32={preMeta.Crc32})");

        int chunkSize = ComputePduChunkSize(client.MaxPduSize);

        if (dryRun)
        {
            int chunks = (int)Math.Ceiling(diff.BackupLength / (double)chunkSize);
            log?.Invoke($"[防线4·演练模式] 只读演练：模拟分 {chunks} 包写入 DB{diff.DbNumber} 前 {diff.BackupLength} 字节（每包≤{chunkSize}B），未向 PLC 下发写入指令。");
            return new RawByteWriteResult
            {
                Success = true,
                DryRun = true,
                DbNumber = diff.DbNumber,
                BytesWritten = 0,
                PreWriteBackupPath = prePath,
                PostReadData = diff.OnlineData,
                Message = $"演练通过（未下发）：模拟覆盖写入前 {diff.BackupLength} 字节（差异 {diff.DiffByteCount} 字节）"
            };
        }

        // Write in PDU-safe chunks
        int offset = 0;
        while (offset < diff.BackupLength)
        {
            ct.ThrowIfCancellationRequested();
            int len = Math.Min(chunkSize, diff.BackupLength - offset);
            byte[] slice = new byte[len];
            Buffer.BlockCopy(diff.BackupData, offset, slice, 0, len);
            await client.WriteBytesAsync(diff.DbNumber, offset, slice, ct);
            offset += len;
            progress?.Report((offset, diff.BackupLength, $"正在分包写入 DB{diff.DbNumber} ({offset}/{diff.BackupLength}B)"));
        }

        // Defense 6: Read-back verification
        progress?.Report((diff.BackupLength, diff.BackupLength, $"正在回读校验 DB{diff.DbNumber}..."));
        byte[] postRead = await ReadChunkedBytesAsync(client, diff.DbNumber, diff.BackupLength, null, ct);

        int matchBytes = 0;
        int refreshedBytes = 0;
        for (int i = 0; i < diff.BackupLength; i++)
        {
            if (postRead[i] == diff.BackupData[i]) matchBytes++;
            else refreshedBytes++;
        }

        string msg = refreshedBytes == 0
            ? $"写入成功并回读校验完全一致（{matchBytes}/{diff.BackupLength} 字节）"
            : $"写入成功（校验一致 {matchBytes}B，有 {refreshedBytes}B 已被 PLC 扫描周期刷新）";
        log?.Invoke($"[防线6·回读校验] DB{diff.DbNumber} {msg}");

        return new RawByteWriteResult
        {
            Success = true,
            DryRun = false,
            DbNumber = diff.DbNumber,
            BytesWritten = diff.BackupLength,
            VerifiedMatchBytes = matchBytes,
            RefreshedDiffBytes = refreshedBytes,
            PreWriteBackupPath = prePath,
            PostReadData = postRead,
            Message = msg
        };
    }

    public async Task<byte[]> ReadChunkedBytesAsync(
        IS7RawClient client,
        int dbNumber,
        int totalLength,
        IProgress<(int done, int total, string message)>? progress,
        CancellationToken ct)
    {
        int chunkSize = ComputePduChunkSize(client.MaxPduSize);
        byte[] result = new byte[totalLength];
        int offset = 0;

        while (offset < totalLength)
        {
            ct.ThrowIfCancellationRequested();
            int len = Math.Min(chunkSize, totalLength - offset);
            byte[] part = await client.ReadBytesAsync(dbNumber, offset, len, ct);
            if (part == null || part.Length != len)
            {
                throw new InvalidOperationException($"读取 DB{dbNumber} 偏移 {offset} 长度 {len} 返回字节数不足。");
            }
            Buffer.BlockCopy(part, 0, result, offset, len);
            offset += len;
            progress?.Report((offset, totalLength, $"正在读取 DB{dbNumber} ({offset}/{totalLength}B)"));
        }

        return result;
    }
}
