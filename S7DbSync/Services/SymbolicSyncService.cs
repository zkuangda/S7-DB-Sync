using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using S7DbSync.Drivers;
using S7DbSync.Models;

namespace S7DbSync.Services;

/// <summary>
/// Symbolic mode engine (S7-1200 / S7-1500 via S7CommPlus):
/// - Directed single-DB browse & snapshot creation
/// - Strict "exact symbol path + underlying datatype" diffing
/// - Dry-Run simulation (zero PLC write calls)
/// - PreWrite silent snapshot backup
/// - Recursive binary-split fallback write engine isolating read-only / IEC_TIMER / system fields
/// - Post-write read-back verification
/// </summary>
public sealed class SymbolicSyncService
{
    private readonly BackupStorageService _storage;

    public SymbolicSyncService(BackupStorageService storage)
    {
        _storage = storage;
    }

    public async Task<(BackupSnapshot Snapshot, List<SymbolicVariableItem> GridItems)> ReadTargetAsync(
        IS7SymbolicClient client,
        DbTarget target,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        log?.Invoke($"正在定向浏览并读取 {target.DisplayText} 符号变量（{client.ProtocolKey}）...");
        var readResult = await client.ReadTargetAsync(target, ct);

        var snapshot = BuildSnapshotFromOnline(client, readResult, backupTag: "ManualRead");
        snapshot.Crc32 = _storage.ComputeSymbolicCrc32(snapshot);
        string optLabel = readResult.IsOptimized ? "优化/符号块" : "非优化DB块(含偏移)";
        log?.Invoke($"{readResult.TargetKey}（{readResult.DbSymbolName}，{optLabel}）读取完成：{readResult.Tags.Count} 个变量（未存档，点「手动存档」可保存到自定义路径）");

        var gridItems = new List<SymbolicVariableItem>(readResult.Tags.Count);
        foreach (var t in readResult.Tags)
        {
            gridItems.Add(new SymbolicVariableItem
            {
                Selected = false,
                DbNumber = readResult.DbNumber,
                DbSymbolName = readResult.DbSymbolName,
                Path = t.Path,
                AccessSequence = t.AccessSequence,
                TypeName = t.TypeName,
                OffsetDisplay = t.OffsetDisplay,
                DatatypeId = t.DatatypeId,
                SoftdatatypeId = t.SoftdatatypeId,
                BackupValueText = t.ValueText,
                BackupRawBase64 = t.RawBase64,
                OnlineValueText = t.ValueText,
                OnlineRawBase64 = t.RawBase64,
                OnlineSoftdatatypeId = t.SoftdatatypeId,
                OnlineTypeName = t.TypeName,
                Status = t.IsSupported ? DiffStatus.Read : DiffStatus.Unsupported,
                StatusDetail = t.IsSupported ? "已读取(未存档)" : t.SkipReason
            });
        }

        return (snapshot, gridItems);
    }

    public async Task<(BackupSnapshot Snapshot, List<SymbolicVariableItem> GridItems, string BackupFilePath)> ReadAndBackupDbAsync(
        IS7SymbolicClient client,
        int dbNumber,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        return await ReadAndBackupTargetAsync(client, DbTarget.FromNumber(dbNumber), log, ct);
    }

    public async Task<(BackupSnapshot Snapshot, List<SymbolicVariableItem> GridItems, string BackupFilePath)> ReadAndBackupTargetAsync(
        IS7SymbolicClient client,
        DbTarget target,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var (snapshot, gridItems) = await ReadTargetAsync(client, target, log, ct);
        string savedPath = await _storage.SaveSymbolicBackupAsync(snapshot, isPreWrite: false, ct);
        foreach (var item in gridItems)
        {
            if (item.Status == DiffStatus.Read)
            {
                item.StatusDetail = "已存档";
            }
        }
        log?.Invoke($"{snapshot.TargetKey} 已落盘备份至 {savedPath} (CRC32={snapshot.Crc32})");
        return (snapshot, gridItems, savedPath);
    }

    /// <summary>
    /// Computes strict symbolic diff matching by (exact Path + underlying datatype).
    /// - Deleted: in backup, missing online -> skipped
    /// - Added: missing in backup, present online -> skipped
    /// - TypeMismatch: same path, different datatype -> forcefully skipped (never coerce)
    /// - Modified: same path & datatype, different value -> selected by default
    /// - Unchanged: same path & datatype, identical value -> unchecked (diff-only skip)
    /// </summary>
    public List<SymbolicVariableItem> ComputeDiff(BackupSnapshot backup, SymbolicDbReadResult online)
    {
        var onlineMap = new Dictionary<string, SymbolicOnlineTag>(StringComparer.Ordinal);
        foreach (var tag in online.Tags)
        {
            onlineMap[tag.Path] = tag;
        }

        var result = new List<SymbolicVariableItem>(backup.Items.Count + online.Tags.Count);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);

        foreach (var bItem in backup.Items)
        {
            seenPaths.Add(bItem.Path);

            if (!onlineMap.TryGetValue(bItem.Path, out var oTag))
            {
                result.Add(new SymbolicVariableItem
                {
                    Selected = false,
                    DbNumber = backup.DbNumber,
                    DbSymbolName = backup.DbSymbolName ?? online.DbSymbolName,
                    Path = bItem.Path,
                    TypeName = bItem.TypeName,
                    OffsetDisplay = bItem.OffsetDisplay ?? string.Empty,
                    DatatypeId = bItem.DatatypeId,
                    SoftdatatypeId = bItem.SoftdatatypeId,
                    BackupValueText = bItem.ValueText,
                    BackupRawBase64 = bItem.RawBase64,
                    OnlineValueText = "—",
                    Status = DiffStatus.Deleted,
                    StatusDetail = "PLC无此变量，跳过"
                });
                continue;
            }

            string resolvedOffset = !string.IsNullOrWhiteSpace(oTag.OffsetDisplay)
                ? oTag.OffsetDisplay
                : (bItem.OffsetDisplay ?? string.Empty);

            if (!oTag.IsSupported)
            {
                result.Add(new SymbolicVariableItem
                {
                    Selected = false,
                    DbNumber = backup.DbNumber,
                    DbSymbolName = backup.DbSymbolName ?? online.DbSymbolName,
                    Path = bItem.Path,
                    AccessSequence = oTag.AccessSequence,
                    TypeName = bItem.TypeName,
                    OffsetDisplay = resolvedOffset,
                    DatatypeId = bItem.DatatypeId,
                    SoftdatatypeId = bItem.SoftdatatypeId,
                    BackupValueText = bItem.ValueText,
                    BackupRawBase64 = bItem.RawBase64,
                    OnlineValueText = oTag.ValueText,
                    OnlineSoftdatatypeId = oTag.SoftdatatypeId,
                    OnlineTypeName = oTag.TypeName,
                    Status = DiffStatus.Unsupported,
                    StatusDetail = oTag.SkipReason
                });
                continue;
            }

            bool typeMatched = IsSameUnderlyingType(bItem, oTag);
            if (!typeMatched)
            {
                result.Add(new SymbolicVariableItem
                {
                    Selected = false,
                    DbNumber = backup.DbNumber,
                    DbSymbolName = backup.DbSymbolName ?? online.DbSymbolName,
                    Path = bItem.Path,
                    AccessSequence = oTag.AccessSequence,
                    TypeName = $"{bItem.TypeName} → {oTag.TypeName}",
                    OffsetDisplay = resolvedOffset,
                    DatatypeId = bItem.DatatypeId,
                    SoftdatatypeId = bItem.SoftdatatypeId,
                    BackupValueText = bItem.ValueText,
                    BackupRawBase64 = bItem.RawBase64,
                    OnlineValueText = oTag.ValueText,
                    OnlineRawBase64 = oTag.RawBase64,
                    OnlineSoftdatatypeId = oTag.SoftdatatypeId,
                    OnlineTypeName = oTag.TypeName,
                    Status = DiffStatus.TypeMismatch,
                    StatusDetail = $"类型变更:{bItem.TypeName}→{oTag.TypeName}"
                });
                continue;
            }

            bool valuesEqual = AreValuesEqual(bItem.RawBase64, oTag.RawBase64, bItem.ValueText, oTag.ValueText);
            string offsetShiftNote = !string.IsNullOrWhiteSpace(bItem.OffsetDisplay) &&
                                     !string.IsNullOrWhiteSpace(oTag.OffsetDisplay) &&
                                     !string.Equals(bItem.OffsetDisplay, oTag.OffsetDisplay, StringComparison.Ordinal)
                ? $"({bItem.OffsetDisplay}→{oTag.OffsetDisplay})"
                : string.Empty;
            result.Add(new SymbolicVariableItem
            {
                Selected = !valuesEqual, // Default diff-only selection
                DbNumber = backup.DbNumber,
                DbSymbolName = backup.DbSymbolName ?? online.DbSymbolName,
                Path = bItem.Path,
                AccessSequence = oTag.AccessSequence,
                TypeName = bItem.TypeName,
                OffsetDisplay = resolvedOffset,
                DatatypeId = bItem.DatatypeId,
                SoftdatatypeId = bItem.SoftdatatypeId,
                BackupValueText = bItem.ValueText,
                BackupRawBase64 = bItem.RawBase64,
                OnlineValueText = oTag.ValueText,
                OnlineRawBase64 = oTag.RawBase64,
                OnlineSoftdatatypeId = oTag.SoftdatatypeId,
                OnlineTypeName = oTag.TypeName,
                Status = valuesEqual ? DiffStatus.Unchanged : DiffStatus.Modified,
                StatusDetail = valuesEqual
                    ? $"值一致，跳过{offsetShiftNote}"
                    : $"有差异，待写回{offsetShiftNote}"
            });
        }

        // Append newly added variables present online but absent in backup
        foreach (var oTag in online.Tags)
        {
            if (seenPaths.Contains(oTag.Path)) continue;
            result.Add(new SymbolicVariableItem
            {
                Selected = false,
                DbNumber = online.DbNumber,
                DbSymbolName = online.DbSymbolName,
                Path = oTag.Path,
                AccessSequence = oTag.AccessSequence,
                TypeName = oTag.TypeName,
                OffsetDisplay = oTag.OffsetDisplay,
                DatatypeId = oTag.DatatypeId,
                SoftdatatypeId = oTag.SoftdatatypeId,
                BackupValueText = "—",
                OnlineValueText = oTag.ValueText,
                OnlineRawBase64 = oTag.RawBase64,
                OnlineSoftdatatypeId = oTag.SoftdatatypeId,
                OnlineTypeName = oTag.TypeName,
                Status = oTag.IsSupported ? DiffStatus.Added : DiffStatus.Unsupported,
                StatusDetail = oTag.IsSupported ? "PLC新增，保留现值" : oTag.SkipReason
            });
        }

        return result;
    }

    public Task<SymbolicSyncSummary> ExecuteRestoreAsync(
        IS7SymbolicClient client,
        IReadOnlyDictionary<int, SymbolicDbReadResult> currentOnlineByDb,
        List<SymbolicVariableItem> items,
        bool dryRun,
        int maxBatchSize = 150,
        IProgress<(int done, int total, string message)>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var keyed = currentOnlineByDb.ToDictionary(
            kv => kv.Value.TargetKey,
            kv => kv.Value,
            StringComparer.OrdinalIgnoreCase);
        return ExecuteRestoreByTargetAsync(client, keyed, items, dryRun, maxBatchSize, progress, log, ct);
    }

    public async Task<SymbolicSyncSummary> ExecuteRestoreByTargetAsync(
        IS7SymbolicClient client,
        IReadOnlyDictionary<string, SymbolicDbReadResult> currentOnlineByTarget,
        List<SymbolicVariableItem> items,
        bool dryRun,
        int maxBatchSize = 150,
        IProgress<(int done, int total, string message)>? progress = null,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var summary = new SymbolicSyncSummary { TotalCount = items.Count };

        void Log(string msg)
        {
            summary.Logs.Add(msg);
            log?.Invoke(msg);
        }

        // Defense 5: Always take a silent _PreWrite snapshot of current online DB state BEFORE any write (including Dry-Run)
        foreach (var kv in currentOnlineByTarget.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var preSnap = BuildSnapshotFromOnline(client, kv.Value, backupTag: "PreWrite");
            string prePath = await _storage.SaveSymbolicBackupAsync(preSnap, isPreWrite: true, ct);
            summary.PreWriteBackupPaths.Add(prePath);
            Log($"[防线5·写前留底] 已静默快照 {kv.Key} 当前在线值 → {prePath} (CRC32={preSnap.Crc32})");
        }

        // Partition selected writable items vs skipped items
        var toWrite = new List<SymbolicVariableItem>();
        foreach (var item in items)
        {
            if (item.Status is DiffStatus.Modified)
            {
                summary.DiffCount++;
            }

            if (item.Selected && DiffStatusHelper.IsWritableCandidate(item.Status))
            {
                if (string.IsNullOrWhiteSpace(item.AccessSequence) || string.IsNullOrWhiteSpace(item.BackupRawBase64))
                {
                    item.Status = DiffStatus.SkippedReadOnly;
                    item.StatusDetail = "缺少载荷，跳过";
                    summary.ReadOnlySkippedCount++;
                    continue;
                }
                toWrite.Add(item);
            }
            else if (item.Status == DiffStatus.Modified && !item.Selected)
            {
                item.Status = DiffStatus.SkippedUnchecked;
                item.StatusDetail = "未勾选，跳过";
                summary.SkippedCount++;
            }
            else
            {
                summary.SkippedCount++;
            }
        }

        if (toWrite.Count == 0)
        {
            Log("没有勾选需要写回的差异变量，操作结束。");
            return summary;
        }

        int effectiveBatchSize = Math.Clamp(Math.Min(maxBatchSize, client.MaxTagsPerWrite), 1, 200);
        int processed = 0;

        // Dry-Run Mode (Defense 4): full batching simulation, ZERO write calls sent to PLC
        if (dryRun)
        {
            Log($"[防线4·演练模式] 只读演练开启：模拟分批下发 {toWrite.Count} 个变量（单批上限 {effectiveBatchSize}），绝不向 PLC 发送写入报文。");
            for (int offset = 0; offset < toWrite.Count; offset += effectiveBatchSize)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(effectiveBatchSize, toWrite.Count - offset);
                var batch = toWrite.GetRange(offset, count);
                Log($"[演练分包] 模拟批次 #{(offset / effectiveBatchSize) + 1}：{count} 个变量（{batch[0].Path} ... {batch[^1].Path}）→ 演练通过");
                foreach (var item in batch)
                {
                    item.Status = DiffStatus.DryRunPassed;
                    item.StatusDetail = "演练通过(未下发)";
                    summary.DryRunPassedCount++;
                }
                processed += count;
                progress?.Report((processed, toWrite.Count, $"演练模拟中 ({processed}/{toWrite.Count})"));
            }
            return summary;
        }

        // Real Write Mode with Recursive Binary-Split Fallback Engine (Section 2.5)
        var writtenItems = new List<SymbolicVariableItem>();
        Log($"开始写回 {toWrite.Count} 个已勾选变量（单批上限 {effectiveBatchSize}，支持二分拆包降级容错）...");

        for (int offset = 0; offset < toWrite.Count; offset += effectiveBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(effectiveBatchSize, toWrite.Count - offset);
            var chunk = toWrite.GetRange(offset, count);
            await WriteChunkWithBinarySplitAsync(client, chunk, writtenItems, summary, Log, ct);
            processed += count;
            progress?.Report((processed, toWrite.Count, $"正在写回 ({processed}/{toWrite.Count})"));
        }

        // Defense 6: Read-back verification per touched DB (numeric or symbolic)
        var touchedTargets = writtenItems
            .GroupBy(x => x.TargetKey, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var group in touchedTargets)
        {
            ct.ThrowIfCancellationRequested();
            var sample = group.First();
            DbTarget readTarget = sample.DbNumber > 0
                ? DbTarget.FromNumber(sample.DbNumber)
                : DbTarget.FromSymbol(sample.DbSymbolName);

            progress?.Report((toWrite.Count, toWrite.Count, $"正在回读校验 {group.Key}..."));
            Log($"[防线6·回读校验] 正在重新读取 {group.Key} 验证写入结果...");

            var postRead = await client.ReadTargetAsync(readTarget, ct);
            var postMap = postRead.Tags.ToDictionary(t => t.Path, StringComparer.Ordinal);

            foreach (var item in group)
            {
                if (postMap.TryGetValue(item.Path, out var postTag))
                {
                    item.OnlineValueText = postTag.ValueText;
                    item.OnlineRawBase64 = postTag.RawBase64;
                    bool matched = AreValuesEqual(item.BackupRawBase64, postTag.RawBase64, item.BackupValueText, postTag.ValueText);
                    if (matched)
                    {
                        item.Status = DiffStatus.WrittenVerified;
                        item.StatusDetail = "写入并回读一致";
                        summary.WrittenVerifiedCount++;
                    }
                    else
                    {
                        item.Status = DiffStatus.WrittenRefreshed;
                        item.StatusDetail = $"已写，现值:{postTag.ValueText}";
                        summary.WrittenRefreshedCount++;
                    }
                }
                else
                {
                    item.Status = DiffStatus.WrittenRefreshed;
                    item.StatusDetail = "已写，回读未定位";
                    summary.WrittenRefreshedCount++;
                }
            }
        }

        Log($"写回与回读校验汇总：校验一致={summary.WrittenVerifiedCount}，被PLC刷新={summary.WrittenRefreshedCount}，只读/拒绝跳过={summary.ReadOnlySkippedCount}，失败={summary.FailedCount}，二分拆包重试={summary.SplitRetryCount} 次。");
        return summary;
    }

    private async Task WriteChunkWithBinarySplitAsync(
        IS7SymbolicClient client,
        List<SymbolicVariableItem> chunk,
        List<SymbolicVariableItem> succeededOut,
        SymbolicSyncSummary summary,
        Action<string> log,
        CancellationToken ct)
    {
        if (chunk.Count == 0) return;
        ct.ThrowIfCancellationRequested();

        var entries = chunk.Select(item => new SymbolicWriteEntry
        {
            Path = item.Path,
            AccessSequence = item.AccessSequence,
            DatatypeId = item.DatatypeId,
            SoftdatatypeId = item.SoftdatatypeId,
            RawBase64 = item.BackupRawBase64
        }).ToList();

        SymbolicBatchWriteResult result;
        try
        {
            result = await client.WriteBatchAsync(entries, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = new SymbolicBatchWriteResult
            {
                BatchRejected = true,
                ErrorMessage = ex.Message
            };
        }

        // Evaluate item-level errors
        bool hasItemErrors = result.ItemErrors != null && result.ItemErrors.Count == chunk.Count && result.ItemErrors.Any(e => e != 0);
        bool allItemsErrored = result.ItemErrors != null && result.ItemErrors.Count == chunk.Count && result.ItemErrors.All(e => e != 0);

        // Case 1: Clean batch success
        if (!result.BatchRejected && !hasItemErrors && result.ReturnValue == 0)
        {
            succeededOut.AddRange(chunk);
            return;
        }

        // Case 2: Single item isolated and failed -> mark as ReadOnly/PLC rejected without aborting other tags
        if (chunk.Count == 1)
        {
            var single = chunk[0];
            ulong errCode = (result.ItemErrors != null && result.ItemErrors.Count == 1 && result.ItemErrors[0] != 0)
                ? result.ItemErrors[0]
                : result.ReturnValue;
            single.Status = DiffStatus.SkippedReadOnly;
            single.StatusDetail = $"PLC拒绝(0x{errCode:X})";
            summary.ReadOnlySkippedCount++;
            string fullReason = !string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? $"{result.ErrorMessage} (0x{errCode:X})"
                : $"错误码 0x{errCode:X}";
            log($"[二分隔离] 已跳过只读/拒绝变量：{single.Path} → {fullReason}");
            return;
        }

        // Case 3: Whole batch rejected or all items poisoned -> binary split recursively (N -> N/2 + N/2)
        if (result.BatchRejected || allItemsErrored || (!hasItemErrors && result.ReturnValue != 0))
        {
            int mid = chunk.Count / 2;
            var left = chunk.GetRange(0, mid);
            var right = chunk.GetRange(mid, chunk.Count - mid);
            summary.SplitRetryCount++;
            log($"[二分拆包] 批次 ({chunk.Count} 项) 遭遇整包拒绝（{result.ErrorMessage}），自动拆分为 {left.Count} + {right.Count} 递归重试...");
            await WriteChunkWithBinarySplitAsync(client, left, succeededOut, summary, log, ct);
            await WriteChunkWithBinarySplitAsync(client, right, succeededOut, summary, log, ct);
            return;
        }

        // Case 4: Partial per-item errors reported by PLC in a single response
        for (int i = 0; i < chunk.Count; i++)
        {
            ulong itemErr = result.ItemErrors![i];
            if (itemErr == 0)
            {
                succeededOut.Add(chunk[i]);
            }
            else
            {
                chunk[i].Status = DiffStatus.SkippedReadOnly;
                chunk[i].StatusDetail = $"只读/拒绝(0x{itemErr:X})";
                summary.ReadOnlySkippedCount++;
                log($"[单项隔离] 已跳过只读/拒绝变量：{chunk[i].Path} (错误码 0x{itemErr:X})");
            }
        }
    }

    public static bool AreBackupAndClientCompatible(string backupProtocol, string clientProtocol)
    {
        bool backupIsOpcUa = string.Equals(backupProtocol, "OpcUa", StringComparison.OrdinalIgnoreCase);
        bool clientIsOpcUa = string.Equals(clientProtocol, "OpcUa", StringComparison.OrdinalIgnoreCase);
        return backupIsOpcUa == clientIsOpcUa;
    }

    public static BackupSnapshot BuildSnapshotFromOnline(IS7SymbolicClient client, SymbolicDbReadResult online, string backupTag)
    {
        var snap = new BackupSnapshot
        {
            SchemaVersion = "1.0",
            BackupTag = backupTag,
            Timestamp = DateTimeOffset.Now,
            PlcIp = client.Ip,
            Protocol = client.ProtocolKey,
            CpuInfo = client.CpuInfo,
            CpuSerial = client.CpuSerial,
            DbNumber = online.DbNumber,
            DbSymbolName = string.IsNullOrWhiteSpace(online.DbSymbolName) ? null : online.DbSymbolName,
            IsOptimized = online.IsOptimized,
            ByteLength = 0,
            Items = new List<BackupItemRecord>()
        };

        foreach (var tag in online.Tags)
        {
            if (!tag.IsSupported) continue;
            snap.Items.Add(new BackupItemRecord
            {
                Path = tag.Path,
                TypeName = tag.TypeName,
                DatatypeId = tag.DatatypeId,
                SoftdatatypeId = tag.SoftdatatypeId,
                OffsetDisplay = string.IsNullOrWhiteSpace(tag.OffsetDisplay) ? null : tag.OffsetDisplay,
                ValueText = tag.ValueText,
                RawBase64 = tag.RawBase64
            });
        }

        return snap;
    }

    private static bool IsSameUnderlyingType(BackupItemRecord backup, SymbolicOnlineTag online)
    {
        // Normalize BOOL (1) and BBOOL (40) only if both are Bool; otherwise require exact SoftdatatypeId AND DatatypeId match
        bool backupIsBool = backup.SoftdatatypeId is 1 or 40;
        bool onlineIsBool = online.SoftdatatypeId is 1 or 40;
        if (backupIsBool && onlineIsBool)
        {
            return true;
        }

        if (backup.SoftdatatypeId != online.SoftdatatypeId)
        {
            return false;
        }

        if (backup.DatatypeId > 0 && online.DatatypeId > 0 && backup.DatatypeId != online.DatatypeId)
        {
            return false;
        }

        return true;
    }

    private static bool AreValuesEqual(string? rawA, string? rawB, string? textA, string? textB)
    {
        if (!string.IsNullOrEmpty(rawA) && !string.IsNullOrEmpty(rawB))
        {
            return string.Equals(rawA, rawB, StringComparison.Ordinal);
        }
        return string.Equals(textA ?? string.Empty, textB ?? string.Empty, StringComparison.Ordinal);
    }
}
