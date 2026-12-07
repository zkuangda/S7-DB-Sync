using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using S7DbSync.Drivers;
using S7DbSync.Services;
using Xunit;

namespace S7DbSync.Tests;

public class DbLengthProbeAndRawSyncTests : IDisposable
{
    private readonly string _tempDir;
    private readonly BackupStorageService _storage;
    private readonly DbLengthProbeService _probe;
    private readonly RawByteSyncService _rawService;

    public DbLengthProbeAndRawSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "S7DbSyncRawTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _storage = new BackupStorageService(_tempDir);
        _probe = new DbLengthProbeService();
        _rawService = new RawByteSyncService(_storage, _probe);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class MockRawClient : IS7RawClient
    {
        public string Ip => "192.168.0.20";
        public int MaxPduSize { get; set; } = 240;
        public string ProtocolKey => "S7Legacy";
        public string CpuInfo => "S7300 (Rack 0, Slot 2)";

        public byte[] DbMemory { get; set; }
        public int ReadCalls { get; private set; }
        public int WriteCalls { get; private set; }
        public int MaxObservedWriteChunk { get; private set; }

        public MockRawClient(int dbSize)
        {
            DbMemory = new byte[dbSize];
            for (int i = 0; i < dbSize; i++) DbMemory[i] = (byte)(i & 0xFF);
        }

        public Task<byte[]> ReadBytesAsync(int dbNumber, int startByteAdr, int count, CancellationToken ct = default)
        {
            ReadCalls++;
            if (startByteAdr < 0 || count <= 0 || startByteAdr + count > DbMemory.Length)
            {
                throw new IOException("Address out of range");
            }
            byte[] slice = new byte[count];
            Buffer.BlockCopy(DbMemory, startByteAdr, slice, 0, count);
            return Task.FromResult(slice);
        }

        public Task WriteBytesAsync(int dbNumber, int startByteAdr, byte[] data, CancellationToken ct = default)
        {
            WriteCalls++;
            if (data.Length > MaxObservedWriteChunk) MaxObservedWriteChunk = data.Length;
            if (startByteAdr < 0 || startByteAdr + data.Length > DbMemory.Length)
            {
                throw new IOException("Address out of range");
            }
            Buffer.BlockCopy(data, 0, DbMemory, startByteAdr, data.Length);
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(257)]
    [InlineData(4096)]
    public async Task ProbeLength_FindsExactByteLengthAcrossBoundaries(int expectedLength)
    {
        var mock = new MockRawClient(expectedLength);
        int probed = await _probe.ProbeLengthAsync(mock, dbNumber: 10);

        Assert.Equal(expectedLength, probed);
        Assert.True(mock.ReadCalls <= 25, $"Expected logarithmic probes, got {mock.ReadCalls}");
    }

    [Fact]
    public async Task RawByteSync_BlocksWhenPlcDbShrank()
    {
        var mock = new MockRawClient(128);
        byte[] backupData = new byte[256];

        var diff = await _rawService.CompareWithOnlineAsync(mock, 10, backupData);
        Assert.True(diff.IsBlockedByShrink);
        Assert.Equal(128, diff.CurrentPlcLength);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _rawService.WriteWithReadbackAsync(mock, diff, userConfirmedHighRisk: true, dryRun: false));
        Assert.Equal(0, mock.WriteCalls);
    }

    [Fact]
    public async Task RawByteSync_RequiresConfirmationAndChunksSafelyUnderS7300Pdu()
    {
        var mock = new MockRawClient(600) { MaxPduSize = 240 };
        byte[] backupData = new byte[512];
        for (int i = 0; i < backupData.Length; i++) backupData[i] = (byte)((i * 7) & 0xFF);

        var diff = await _rawService.CompareWithOnlineAsync(mock, 10, backupData);
        Assert.False(diff.IsBlockedByShrink);
        Assert.True(diff.RequiresHighRiskConfirmation);

        // Must reject if high-risk confirmation not checked
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _rawService.WriteWithReadbackAsync(mock, diff, userConfirmedHighRisk: false, dryRun: false));

        // Dry-Run must send ZERO writes and still save _PreWrite.bin
        var dryRes = await _rawService.WriteWithReadbackAsync(mock, diff, userConfirmedHighRisk: true, dryRun: true);
        Assert.True(dryRes.DryRun);
        Assert.Equal(0, mock.WriteCalls);
        Assert.True(File.Exists(dryRes.PreWriteBackupPath));

        // Real write must split into <= 200 byte chunks (240 - 32 = 208, capped at 200) and verify 100% match
        var writeRes = await _rawService.WriteWithReadbackAsync(mock, diff, userConfirmedHighRisk: true, dryRun: false);
        Assert.True(writeRes.Success);
        Assert.Equal(512, writeRes.BytesWritten);
        Assert.Equal(512, writeRes.VerifiedMatchBytes);
        Assert.Equal(0, writeRes.RefreshedDiffBytes);
        Assert.True(mock.MaxObservedWriteChunk <= 200);
        Assert.Equal(3, mock.WriteCalls); // 200 + 200 + 112
    }

    [Fact]
    public void BigEndianDecoder_DecodesAllTypesAccurately()
    {
        // Big-endian IEEE-754 float 125.5f = 0x42, 0xFB, 0x00, 0x00
        byte[] bytes = { 0x42, 0xFB, 0x00, 0x00 };
        var dec = BigEndianDecoder.Decode(bytes, 0);

        Assert.Equal("0x42 (66)", dec.ByteHexDec);
        Assert.Equal("17147", dec.Int16Text);
        Assert.Equal("17147", dec.UInt16Text);
        Assert.Equal("1123745792", dec.DInt32Text);
        Assert.Equal("125.5", dec.RealText);
    }

    [Fact]
    public async Task ReadDbAsync_DoesNotWriteBackupFileToDisk()
    {
        var mock = new MockRawClient(64);
        var (meta, data) = await _rawService.ReadDbAsync(mock, dbNumber: 10, explicitByteLength: 64);

        Assert.False(Directory.Exists(_storage.BackupsDirectory));
        Assert.Equal(64, data.Length);
        Assert.NotEmpty(meta.Crc32);
    }
}
