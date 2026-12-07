using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using S7CommPlusDriver;
using S7DbSync.Drivers;
using S7DbSync.Models;
using S7DbSync.Services;
using Xunit;

namespace S7DbSync.Tests;

public class SymbolicSyncServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly BackupStorageService _storage;
    private readonly SymbolicSyncService _service;

    public SymbolicSyncServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "S7DbSyncSymTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _storage = new BackupStorageService(_tempDir);
        _service = new SymbolicSyncService(_storage);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string RawInt(short v)
    {
        using var ms = new MemoryStream();
        new ValueInt(v).Serialize(ms);
        return Convert.ToBase64String(ms.ToArray());
    }

    private static string RawReal(float v)
    {
        using var ms = new MemoryStream();
        new ValueReal(v).Serialize(ms);
        return Convert.ToBase64String(ms.ToArray());
    }

    private sealed class MockSymbolicClient : IS7SymbolicClient
    {
        public string Ip => "192.168.0.10";
        public string CpuInfo => "CPU 1515-2 PN";
        public string CpuSerial => "S C-TEST001";
        public bool IsTls => true;
        public int MaxTagsPerWrite => 100;

        public Dictionary<string, SymbolicOnlineTag> PlcState { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ReadOnlyPaths { get; } = new(StringComparer.Ordinal);
        public HashSet<string> DynamicRefreshPaths { get; } = new(StringComparer.Ordinal);
        public int WriteCallCount { get; private set; }
        public bool RejectEntirePacketWhenReadOnlyPresent { get; set; } = true;

        public Task<SymbolicDbReadResult> ReadDbAsync(int dbNumber, CancellationToken ct = default)
        {
            var result = new SymbolicDbReadResult
            {
                DbNumber = dbNumber,
                DbSymbolName = $"DB{dbNumber}",
                IsOptimized = true,
                Tags = PlcState.Values.Select(t => new SymbolicOnlineTag
                {
                    DbNumber = t.DbNumber,
                    Path = t.Path,
                    AccessSequence = t.AccessSequence,
                    TypeName = t.TypeName,
                    DatatypeId = t.DatatypeId,
                    SoftdatatypeId = t.SoftdatatypeId,
                    ValueText = t.ValueText,
                    RawBase64 = t.RawBase64,
                    IsSupported = t.IsSupported,
                    SkipReason = t.SkipReason
                }).ToList()
            };
            return Task.FromResult(result);
        }

        public Task<SymbolicBatchWriteResult> WriteBatchAsync(IReadOnlyList<SymbolicWriteEntry> entries, CancellationToken ct = default)
        {
            WriteCallCount++;
            bool containsReadOnly = entries.Any(e => ReadOnlyPaths.Contains(e.Path));

            if (containsReadOnly && RejectEntirePacketWhenReadOnlyPresent)
            {
                return Task.FromResult(new SymbolicBatchWriteResult
                {
                    BatchRejected = true,
                    ReturnValue = 0x8001,
                    ErrorMessage = "Packet rejected: protected/read-only member included",
                    ItemErrors = Enumerable.Repeat(0x8001UL, entries.Count).ToList()
                });
            }

            var errors = new List<ulong>(entries.Count);
            foreach (var e in entries)
            {
                if (ReadOnlyPaths.Contains(e.Path))
                {
                    errors.Add(0x8005);
                }
                else
                {
                    errors.Add(0);
                    if (PlcState.TryGetValue(e.Path, out var tag))
                    {
                        if (DynamicRefreshPaths.Contains(e.Path))
                        {
                            // Simulate PLC scan overwriting the value immediately after write
                            tag.RawBase64 = RawInt(9999);
                            tag.ValueText = "9999";
                        }
                        else
                        {
                            tag.RawBase64 = e.RawBase64;
                            var pv = S7SymbolicClient.DeserializePValue(e.RawBase64);
                            tag.ValueText = pv is ValueInt vi ? vi.GetValue().ToString() : pv.ToString() ?? "";
                        }
                    }
                }
            }

            return Task.FromResult(new SymbolicBatchWriteResult
            {
                BatchRejected = false,
                ReturnValue = errors.Any(x => x != 0) ? 0x8005UL : 0UL,
                ItemErrors = errors
            });
        }

        public void Dispose() { }
    }

    [Fact]
    public void ComputeDiff_ClassifiesAllStatusesAndNeverSelectsTypeMismatchOrDeleted()
    {
        var backup = new BackupSnapshot
        {
            DbNumber = 100,
            Items = new List<BackupItemRecord>
            {
                new() { Path = "DB100.Modified", TypeName = "Int", DatatypeId = Datatype.Int, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT, ValueText = "10", RawBase64 = RawInt(10) },
                new() { Path = "DB100.Unchanged", TypeName = "Int", DatatypeId = Datatype.Int, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT, ValueText = "20", RawBase64 = RawInt(20) },
                new() { Path = "DB100.Deleted", TypeName = "Int", DatatypeId = Datatype.Int, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT, ValueText = "30", RawBase64 = RawInt(30) },
                new() { Path = "DB100.TypeChanged", TypeName = "Int", DatatypeId = Datatype.Int, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT, ValueText = "40", RawBase64 = RawInt(40) }
            }
        };

        var online = new SymbolicDbReadResult
        {
            DbNumber = 100,
            Tags = new List<SymbolicOnlineTag>
            {
                new() { DbNumber = 100, Path = "DB100.Modified", AccessSequence = "8A0E0064.1", TypeName = "Int", DatatypeId = Datatype.Int, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT, ValueText = "0", RawBase64 = RawInt(0) },
                new() { DbNumber = 100, Path = "DB100.Unchanged", AccessSequence = "8A0E0064.2", TypeName = "Int", DatatypeId = Datatype.Int, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT, ValueText = "20", RawBase64 = RawInt(20) },
                new() { DbNumber = 100, Path = "DB100.TypeChanged", AccessSequence = "8A0E0064.3", TypeName = "Real", DatatypeId = Datatype.Real, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_REAL, ValueText = "40.0", RawBase64 = RawReal(40.0f) },
                new() { DbNumber = 100, Path = "DB100.NewVar", AccessSequence = "8A0E0064.4", TypeName = "Int", DatatypeId = Datatype.Int, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT, ValueText = "99", RawBase64 = RawInt(99) }
            }
        };

        var diff = _service.ComputeDiff(backup, online);

        var mod = diff.Single(x => x.Path == "DB100.Modified");
        Assert.Equal(DiffStatus.Modified, mod.Status);
        Assert.True(mod.Selected);

        var unch = diff.Single(x => x.Path == "DB100.Unchanged");
        Assert.Equal(DiffStatus.Unchanged, unch.Status);
        Assert.False(unch.Selected);

        var del = diff.Single(x => x.Path == "DB100.Deleted");
        Assert.Equal(DiffStatus.Deleted, del.Status);
        Assert.False(del.Selected);

        var mis = diff.Single(x => x.Path == "DB100.TypeChanged");
        Assert.Equal(DiffStatus.TypeMismatch, mis.Status);
        Assert.False(mis.Selected);

        var added = diff.Single(x => x.Path == "DB100.NewVar");
        Assert.Equal(DiffStatus.Added, added.Status);
        Assert.False(added.Selected);
    }

    [Fact]
    public async Task ExecuteRestore_DryRunMode_SendsZeroWritesAndStillSavesPreWriteBackup()
    {
        var mock = new MockSymbolicClient();
        var backup = new BackupSnapshot { DbNumber = 100 };

        for (int i = 1; i <= 5; i++)
        {
            string path = $"DB100.Param{i}";
            backup.Items.Add(new BackupItemRecord
            {
                Path = path,
                TypeName = "Int",
                DatatypeId = Datatype.Int,
                SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT,
                ValueText = (i * 10).ToString(),
                RawBase64 = RawInt((short)(i * 10))
            });
            mock.PlcState[path] = new SymbolicOnlineTag
            {
                DbNumber = 100,
                Path = path,
                AccessSequence = $"8A0E0064.{i:X}",
                TypeName = "Int",
                DatatypeId = Datatype.Int,
                SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT,
                ValueText = "0",
                RawBase64 = RawInt(0)
            };
        }

        var online = await mock.ReadDbAsync(100);
        var diff = _service.ComputeDiff(backup, online);

        var summary = await _service.ExecuteRestoreAsync(
            mock,
            new Dictionary<int, SymbolicDbReadResult> { [100] = online },
            diff,
            dryRun: true);

        Assert.Equal(0, mock.WriteCallCount);
        Assert.Equal(5, summary.DryRunPassedCount);
        Assert.Single(summary.PreWriteBackupPaths);
        Assert.True(File.Exists(summary.PreWriteBackupPaths[0]));
        Assert.All(diff, item => Assert.Equal(DiffStatus.DryRunPassed, item.Status));
    }

    [Fact]
    public async Task ExecuteRestore_BinarySplitFallback_IsolatesTwoReadOnlyVarsAndWrites100PercentOfValidVars()
    {
        var mock = new MockSymbolicClient { RejectEntirePacketWhenReadOnlyPresent = true };
        mock.ReadOnlyPaths.Add("DB100.Timer_1.ET");
        mock.ReadOnlyPaths.Add("DB100.Counter_2.CV");
        mock.DynamicRefreshPaths.Add("DB100.LiveCounter");

        var backup = new BackupSnapshot { DbNumber = 100 };

        // 20 tags total: 2 read-only mixed inside, 1 dynamically refreshed by PLC, 17 normal writable
        var names = new List<string>();
        for (int i = 1; i <= 17; i++) names.Add($"DB100.Setpoint_{i}");
        names.Insert(4, "DB100.Timer_1.ET");       // read-only #1
        names.Insert(12, "DB100.Counter_2.CV");    // read-only #2
        names.Add("DB100.LiveCounter");            // dynamically refreshed by PLC

        for (int i = 0; i < names.Count; i++)
        {
            short targetVal = (short)(100 + i);
            backup.Items.Add(new BackupItemRecord
            {
                Path = names[i],
                TypeName = "Int",
                DatatypeId = Datatype.Int,
                SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT,
                ValueText = targetVal.ToString(),
                RawBase64 = RawInt(targetVal)
            });
            mock.PlcState[names[i]] = new SymbolicOnlineTag
            {
                DbNumber = 100,
                Path = names[i],
                AccessSequence = $"8A0E0064.{i + 1:X}",
                TypeName = "Int",
                DatatypeId = Datatype.Int,
                SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT,
                ValueText = "0",
                RawBase64 = RawInt(0)
            };
        }

        var online = await mock.ReadDbAsync(100);
        var diff = _service.ComputeDiff(backup, online);

        var summary = await _service.ExecuteRestoreAsync(
            mock,
            new Dictionary<int, SymbolicDbReadResult> { [100] = online },
            diff,
            dryRun: false,
            maxBatchSize: 20);

        // Verify binary-split triggered and isolated ONLY the 2 read-only members
        Assert.True(summary.SplitRetryCount > 0);
        Assert.Equal(2, summary.ReadOnlySkippedCount);
        Assert.Equal(17, summary.WrittenVerifiedCount);
        Assert.Equal(1, summary.WrittenRefreshedCount);
        Assert.Equal(0, summary.FailedCount);

        Assert.Equal(DiffStatus.SkippedReadOnly, diff.Single(x => x.Path == "DB100.Timer_1.ET").Status);
        Assert.Equal(DiffStatus.SkippedReadOnly, diff.Single(x => x.Path == "DB100.Counter_2.CV").Status);
        Assert.Equal(DiffStatus.WrittenRefreshed, diff.Single(x => x.Path == "DB100.LiveCounter").Status);

        // Confirm all 17 normal setpoints were actually written into mock PLC state!
        for (int i = 1; i <= 17; i++)
        {
            string p = $"DB100.Setpoint_{i}";
            var item = diff.Single(x => x.Path == p);
            Assert.Equal(DiffStatus.WrittenVerified, item.Status);
            Assert.Equal(item.BackupRawBase64, mock.PlcState[p].RawBase64);
        }
    }

    [Fact]
    public async Task ReadTargetAsync_DoesNotWriteBackupFileToDisk_AndSupportsDirectWrite()
    {
        var mock = new MockSymbolicClient();
        mock.PlcState["DB100.Param1"] = new SymbolicOnlineTag
        {
            DbNumber = 100,
            Path = "DB100.Param1",
            AccessSequence = "8A0E0064.1",
            TypeName = "Int",
            DatatypeId = Datatype.Int,
            SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT,
            ValueText = "42",
            RawBase64 = RawInt(42)
        };

        var (snap, items) = await _service.ReadTargetAsync(mock, DbTarget.FromNumber(100));

        Assert.False(Directory.Exists(_storage.BackupsDirectory));
        Assert.NotEmpty(snap.Crc32);
        Assert.Single(items);
        Assert.Equal("已读取(未存档)", items[0].StatusDetail);

        // Simulate PLC value changing after download, then direct diff/write from in-memory snapshot without archiving
        mock.PlcState["DB100.Param1"].ValueText = "0";
        mock.PlcState["DB100.Param1"].RawBase64 = RawInt(0);

        var online = await mock.ReadDbAsync(100);
        var diff = _service.ComputeDiff(snap, online);
        var summary = await _service.ExecuteRestoreAsync(
            mock,
            new Dictionary<int, SymbolicDbReadResult> { [100] = online },
            diff,
            dryRun: false);

        Assert.Equal(1, summary.WrittenVerifiedCount);
        Assert.Equal("42", mock.PlcState["DB100.Param1"].ValueText);
    }
}
