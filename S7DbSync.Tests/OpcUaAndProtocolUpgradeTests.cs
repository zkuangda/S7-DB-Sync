using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using S7CommPlusDriver;
using S7DbSync.Drivers;
using S7DbSync.Models;
using S7DbSync.Services;
using Xunit;

namespace S7DbSync.Tests;

public class OpcUaAndProtocolUpgradeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly BackupStorageService _storage;
    private readonly SymbolicSyncService _symbolicService;

    public OpcUaAndProtocolUpgradeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "S7DbSyncUpgradeTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _storage = new BackupStorageService(_tempDir);
        _symbolicService = new SymbolicSyncService(_storage);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ProtocolModeCatalog_PreservesBackwardCompatibleEnumValuesAndAllManualTiers()
    {
        Assert.Equal(0, (int)ProtocolMode.Auto);
        Assert.Equal(1, (int)ProtocolMode.Symbolic);
        Assert.Equal(1, (int)ProtocolMode.S7CommPlusTls);
        Assert.Equal(2, (int)ProtocolMode.RawByte);
        Assert.Equal(2, (int)ProtocolMode.S7LegacyCustom);

        Assert.Equal(8, ProtocolModeCatalog.All.Count);
        Assert.Contains(ProtocolModeCatalog.All, o => o.Mode == ProtocolMode.S7CommPlusTls);
        Assert.Contains(ProtocolModeCatalog.All, o => o.Mode == ProtocolMode.S7CommPlusLegacy);
        Assert.Contains(ProtocolModeCatalog.All, o => o.Mode == ProtocolMode.OpcUa);
        Assert.Contains(ProtocolModeCatalog.All, o => o.Mode == ProtocolMode.S7Legacy12001500);
        Assert.Contains(ProtocolModeCatalog.All, o => o.Mode == ProtocolMode.S7Legacy300400);
        Assert.Contains(ProtocolModeCatalog.All, o => o.Mode == ProtocolMode.S7200Smart);
        Assert.All(ProtocolModeCatalog.All, o => Assert.False(string.IsNullOrWhiteSpace(o.ShortHint)));
    }

    [Fact]
    public void DbExpressionParser_ParseTargets_SupportsNumericRangesAndSymbolicNames()
    {
        var mixed = DbExpressionParser.ParseTargets("100, RecipeDB, \"Data_block_1\", 102-103", allowSymbolicNames: true);
        Assert.Equal(5, mixed.Count);
        Assert.True(mixed[0].IsNumeric);
        Assert.Equal(100, mixed[0].DbNumber);
        Assert.False(mixed[1].IsNumeric);
        Assert.Equal("RecipeDB", mixed[1].SymbolName);
        Assert.Equal("Data_block_1", mixed[2].SymbolName);
        Assert.Equal(102, mixed[3].DbNumber);
        Assert.Equal(103, mixed[4].DbNumber);

        // When symbolic names are disallowed (raw byte mode), symbolic names must fail clearly
        Assert.False(DbExpressionParser.TryParseTargets("RecipeDB", allowSymbolicNames: false, out _, out string err));
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Fact]
    public void S7SymbolicClient_FormatNonOptOffset_FormatsSiemensStyleOffsets()
    {
        Assert.Equal("DBX0.3", S7SymbolicClient.FormatNonOptOffset(Softdatatype.S7COMMP_SOFTDATATYPE_BOOL, 0, 3));
        Assert.Equal("DBB1", S7SymbolicClient.FormatNonOptOffset(Softdatatype.S7COMMP_SOFTDATATYPE_BYTE, 1, 0));
        Assert.Equal("DBW2", S7SymbolicClient.FormatNonOptOffset(Softdatatype.S7COMMP_SOFTDATATYPE_INT, 2, 0));
        Assert.Equal("DBD4", S7SymbolicClient.FormatNonOptOffset(Softdatatype.S7COMMP_SOFTDATATYPE_REAL, 4, 0));
        Assert.Equal("+12", S7SymbolicClient.FormatNonOptOffset(Softdatatype.S7COMMP_SOFTDATATYPE_LREAL, 12, 0));
    }

    [Theory]
    [InlineData("192.168.0.10", 4840, "opc.tcp://192.168.0.10:4840", "192.168.0.10", 4840)]
    [InlineData("192.168.0.10:4841", 4840, "opc.tcp://192.168.0.10:4841", "192.168.0.10", 4841)]
    [InlineData("opc.tcp://10.0.0.5:4850/PLC", 4840, "opc.tcp://10.0.0.5:4850/PLC", "10.0.0.5", 4850)]
    public void S7OpcUaClient_NormalizeEndpointUrl_HandlesIpPortAndFullUrl(
        string input, int defaultPort, string expectedUrl, string expectedHost, int expectedPort)
    {
        string url = S7OpcUaClient.NormalizeEndpointUrl(input, defaultPort, out string host, out int port);
        Assert.Equal(expectedUrl, url);
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    [Fact]
    public void OpcUaValueCodec_RoundTripsAllSupportedPrimitivesAndArraysLosslessly()
    {
        var utcTime = new DateTime(2026, 12, 6, 14, 30, 45, 123, DateTimeKind.Utc);
        var samples = new object[]
        {
            true,
            (sbyte)-12,
            (byte)0xA5,
            (short)-3200,
            (ushort)65000,
            -123456789,
            987654321U,
            -9876543210123L,
            12345678901234UL,
            125.375f,
            3.141592653589793d,
            "西门子_Recipe_01",
            utcTime,
            new byte[] { 0x01, 0x02, 0xFE, 0xFF },
            new short[] { 10, -20, 30 },
            new float[] { 1.25f, 2.5f, -3.75f },
            new bool[] { true, false, true },
            new string[] { "A", "B", "中文" }
        };

        foreach (object sample in samples)
        {
            bool ok = OpcUaValueCodec.TryEncode(
                new Variant(sample),
                out int softId,
                out int dtId,
                out string typeName,
                out string valueText,
                out string rawBase64,
                out string skipReason);

            Assert.True(ok, $"Failed to encode {sample.GetType().Name}: {skipReason}");
            Assert.True(softId > 0);
            Assert.True(dtId > 0);
            Assert.False(string.IsNullOrWhiteSpace(typeName));
            Assert.False(string.IsNullOrWhiteSpace(valueText));

            object decoded = OpcUaValueCodec.DecodeToClrValue(rawBase64);
            Assert.Equal(sample, decoded);
        }

        // Unsupported complex value must be safely skipped
        Assert.False(OpcUaValueCodec.TryEncode(
            new Variant(new NodeId(100, 3)),
            out _, out _, out _, out _, out _, out string reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    private sealed class MockOpcUaClient : IS7SymbolicClient
    {
        public string Ip => "192.168.1.100";
        public string ProtocolKey => "OpcUa";
        public string CpuInfo => "6ES7 515-2AM02-0AB0 (V3.0)";
        public string CpuSerial => "S C-OPCUA999";
        public bool IsTls => true;
        public int MaxTagsPerWrite => 100;

        public Dictionary<string, SymbolicOnlineTag> Tags { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ReadOnlyPaths { get; } = new(StringComparer.Ordinal);

        public Task<SymbolicDbReadResult> ReadDbAsync(int dbNumber, CancellationToken ct = default) =>
            ReadDbBySymbolAsync($"DB{dbNumber}", ct);

        public Task<SymbolicDbReadResult> ReadDbBySymbolAsync(string dbSymbolName, CancellationToken ct = default)
        {
            return Task.FromResult(new SymbolicDbReadResult
            {
                DbNumber = 0,
                DbSymbolName = dbSymbolName,
                IsOptimized = true,
                Tags = Tags.Values.Select(t => new SymbolicOnlineTag
                {
                    DbNumber = 0,
                    DbSymbolName = dbSymbolName,
                    Path = t.Path,
                    AccessSequence = t.AccessSequence,
                    TypeName = t.TypeName,
                    DatatypeId = t.DatatypeId,
                    SoftdatatypeId = t.SoftdatatypeId,
                    OffsetDisplay = "OPC UA",
                    ValueText = t.ValueText,
                    RawBase64 = t.RawBase64,
                    IsSupported = t.IsSupported,
                    SkipReason = t.SkipReason
                }).ToList()
            });
        }

        public Task<SymbolicBatchWriteResult> WriteBatchAsync(IReadOnlyList<SymbolicWriteEntry> entries, CancellationToken ct = default)
        {
            var errors = new List<ulong>(entries.Count);
            foreach (var e in entries)
            {
                if (ReadOnlyPaths.Contains(e.Path))
                {
                    errors.Add(StatusCodes.BadNotWritable);
                }
                else
                {
                    errors.Add(0);
                    object decoded = OpcUaValueCodec.DecodeToClrValue(e.RawBase64);
                    OpcUaValueCodec.TryEncode(new Variant(decoded), out _, out _, out _, out string vt, out string b64, out _);
                    Tags[e.Path].ValueText = vt;
                    Tags[e.Path].RawBase64 = b64;
                }
            }
            return Task.FromResult(new SymbolicBatchWriteResult
            {
                BatchRejected = false,
                ReturnValue = errors.Any(x => x != 0) ? StatusCodes.BadNotWritable : 0UL,
                ItemErrors = errors
            });
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task OpcUaSymbolicEndToEnd_BackupSaveLoadDiffAndRestoreBySymbolName()
    {
        var mock = new MockOpcUaClient();
        mock.ReadOnlyPaths.Add("RecipeDB.StatusWord");

        void SetTag(string path, string nodeId, object val)
        {
            OpcUaValueCodec.TryEncode(new Variant(val), out int softId, out int dtId, out string tn, out string vt, out string b64, out _);
            mock.Tags[path] = new SymbolicOnlineTag
            {
                DbNumber = 0,
                DbSymbolName = "RecipeDB",
                Path = path,
                AccessSequence = nodeId,
                TypeName = tn,
                DatatypeId = dtId,
                SoftdatatypeId = softId,
                OffsetDisplay = "OPC UA",
                ValueText = vt,
                RawBase64 = b64,
                IsSupported = true
            };
        }

        SetTag("RecipeDB.TempSetpoint", "ns=3;s=\"RecipeDB\".\"TempSetpoint\"", 185.5f);
        SetTag("RecipeDB.BatchCount", "ns=3;s=\"RecipeDB\".\"BatchCount\"", (short)42);
        SetTag("RecipeDB.StatusWord", "ns=3;s=\"RecipeDB\".\"StatusWord\"", (ushort)1);

        // 1. Read & Auto Backup by symbolic DB name (DbNumber = 0)
        var (snap, _, savedPath) = await _symbolicService.ReadAndBackupTargetAsync(mock, DbTarget.FromSymbol("RecipeDB"));
        Assert.Equal("OpcUa", snap.Protocol);
        Assert.Equal("RecipeDB", snap.DbSymbolName);
        Assert.Contains("RecipeDB", Path.GetFileName(savedPath));

        // 2. Reload from disk (CRC32 verification must pass even when DbNumber == 0)
        var loaded = await _storage.LoadBackupAsync(savedPath);
        Assert.False(loaded.IsRawBinary);
        Assert.Equal("RecipeDB", loaded.Snapshot.DbSymbolName);

        // 3. Simulate TIA download wiping values to 0
        SetTag("RecipeDB.TempSetpoint", "ns=3;s=\"RecipeDB\".\"TempSetpoint\"", 0.0f);
        SetTag("RecipeDB.BatchCount", "ns=3;s=\"RecipeDB\".\"BatchCount\"", (short)0);
        SetTag("RecipeDB.StatusWord", "ns=3;s=\"RecipeDB\".\"StatusWord\"", (ushort)9);

        // 4. Online diff + restore + read-back verification
        var online = await mock.ReadDbBySymbolAsync("RecipeDB");
        var diff = _symbolicService.ComputeDiff(loaded.Snapshot, online);
        Assert.Equal(3, diff.Count(x => x.Status == DiffStatus.Modified));

        var summary = await _symbolicService.ExecuteRestoreByTargetAsync(
            mock,
            new Dictionary<string, SymbolicDbReadResult>(StringComparer.OrdinalIgnoreCase) { ["RecipeDB"] = online },
            diff,
            dryRun: false);

        Assert.Equal(2, summary.WrittenVerifiedCount);
        Assert.Equal(1, summary.ReadOnlySkippedCount);
        Assert.Equal("185.5", mock.Tags["RecipeDB.TempSetpoint"].ValueText);
        Assert.Equal("42", mock.Tags["RecipeDB.BatchCount"].ValueText);

        // Cross-protocol compatibility check
        Assert.True(SymbolicSyncService.AreBackupAndClientCompatible("S7CommPlus", "S7CommPlusLegacy"));
        Assert.True(SymbolicSyncService.AreBackupAndClientCompatible("OpcUa", "OpcUa"));
        Assert.False(SymbolicSyncService.AreBackupAndClientCompatible("OpcUa", "S7CommPlus"));
    }

    [Fact]
    public void ComputeDiff_NonOptimizedDbOffsetShift_ReportsOffsetMoveAndSelectsForRestore()
    {
        using var ms1 = new MemoryStream();
        new ValueInt(55).Serialize(ms1);
        string raw55 = Convert.ToBase64String(ms1.ToArray());

        using var ms0 = new MemoryStream();
        new ValueInt(0).Serialize(ms0);
        string raw0 = Convert.ToBase64String(ms0.ToArray());

        var backup = new BackupSnapshot
        {
            DbNumber = 100,
            IsOptimized = false,
            Items = new List<BackupItemRecord>
            {
                new()
                {
                    Path = "DB100.SpeedRef",
                    TypeName = "Int",
                    DatatypeId = Datatype.Int,
                    SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT,
                    OffsetDisplay = "DBW10",
                    ValueText = "55",
                    RawBase64 = raw55
                }
            }
        };

        var online = new SymbolicDbReadResult
        {
            DbNumber = 100,
            IsOptimized = false,
            Tags = new List<SymbolicOnlineTag>
            {
                new()
                {
                    DbNumber = 100,
                    Path = "DB100.SpeedRef",
                    AccessSequence = "8A0E0064.2",
                    TypeName = "Int",
                    DatatypeId = Datatype.Int,
                    SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT,
                    OffsetDisplay = "DBW14", // Shifted by 4 bytes after inserting a DInt before it!
                    ValueText = "0",
                    RawBase64 = raw0,
                    IsSupported = true
                }
            }
        };

        var diff = _symbolicService.ComputeDiff(backup, online);
        var item = Assert.Single(diff);
        Assert.Equal(DiffStatus.Modified, item.Status);
        Assert.True(item.Selected);
        Assert.Equal("DBW14", item.OffsetDisplay);
        Assert.Contains("DBW10", item.StatusDetail);
        Assert.Contains("DBW14", item.StatusDetail);
    }

    private sealed class MockSharp7RawClient : IS7RawClient
    {
        public string Ip => "192.168.0.30";
        public int MaxPduSize => 240;
        public string ProtocolKey => "S7Legacy";
        public string CpuInfo => "CPU 315-2 PN/DP (6ES7 315-2EH14-0AB0)";
        public string CpuSerial => "S C-D3U12345";
        public int ReadCalls { get; private set; }
        public byte[] Memory { get; } = new byte[128];

        public Task<int?> TryGetExactDbLengthAsync(int dbNumber, CancellationToken ct = default) =>
            Task.FromResult<int?>(Memory.Length);

        public Task<byte[]> ReadBytesAsync(int dbNumber, int startByteAdr, int count, CancellationToken ct = default)
        {
            ReadCalls++;
            byte[] buf = new byte[count];
            Buffer.BlockCopy(Memory, startByteAdr, buf, 0, count);
            return Task.FromResult(buf);
        }

        public Task WriteBytesAsync(int dbNumber, int startByteAdr, byte[] data, CancellationToken ct = default)
        {
            Buffer.BlockCopy(data, 0, Memory, startByteAdr, data.Length);
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task RawByteSync_UsesExactBlockLengthAndPreservesCpuSerialFromSharp7()
    {
        var mock = new MockSharp7RawClient();
        var rawService = new RawByteSyncService(_storage, new DbLengthProbeService());

        var (meta, data, _) = await rawService.ReadAndBackupDbAsync(mock, dbNumber: 20, explicitByteLength: 0);
        Assert.Equal(128, data.Length);
        Assert.Equal(1, mock.ReadCalls); // Single chunk read, ZERO binary-search length probes!
        Assert.Equal("S C-D3U12345", meta.CpuSerial);
    }
}
