using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using S7CommPlusDriver;
using S7DbSync.Drivers;
using S7DbSync.Models;
using S7DbSync.Services;
using Xunit;

namespace S7DbSync.Tests;

public class BackupStorageServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly BackupStorageService _storage;

    public BackupStorageServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "S7DbSyncTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _storage = new BackupStorageService(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string SerializePValueToBase64(PValue val)
    {
        using var ms = new MemoryStream();
        val.Serialize(ms);
        return Convert.ToBase64String(ms.ToArray());
    }

    [Fact]
    public async Task SaveAndLoadSymbolicBackup_RoundTripConsistentAndPValueRestorable()
    {
        string realRaw = SerializePValueToBase64(new ValueReal(125.5f));
        string intRaw = SerializePValueToBase64(new ValueInt(-42));
        string boolRaw = SerializePValueToBase64(new ValueBool(true));

        var snap = new BackupSnapshot
        {
            PlcIp = "192.168.0.10",
            Protocol = "S7CommPlus",
            CpuInfo = "CPU 1515-2 PN",
            CpuSerial = "S C-12345678",
            DbNumber = 100,
            IsOptimized = true,
            Items = new List<BackupItemRecord>
            {
                new() { Path = "DB100.Batch.Hopper[0].Setpoint", TypeName = "Real", DatatypeId = Datatype.Real, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_REAL, ValueText = "125.5", RawBase64 = realRaw },
                new() { Path = "DB100.Mode", TypeName = "Int", DatatypeId = Datatype.Int, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_INT, ValueText = "-42", RawBase64 = intRaw },
                new() { Path = "DB100.Enable", TypeName = "Bool", DatatypeId = Datatype.Bool, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_BOOL, ValueText = "TRUE", RawBase64 = boolRaw }
            }
        };

        string path = await _storage.SaveSymbolicBackupAsync(snap, isPreWrite: false);
        Assert.True(File.Exists(path));
        Assert.Contains("192.168.0.10_DB100_", Path.GetFileName(path));

        var loaded = await _storage.LoadBackupAsync(path);
        Assert.False(loaded.IsRawBinary);
        Assert.Equal("1.0", loaded.Snapshot.SchemaVersion);
        Assert.Equal("192.168.0.10", loaded.Snapshot.PlcIp);
        Assert.Equal("CPU 1515-2 PN", loaded.Snapshot.CpuInfo);
        Assert.Equal("S C-12345678", loaded.Snapshot.CpuSerial);
        Assert.Equal(3, loaded.Snapshot.Items.Count);
        Assert.Equal(snap.Crc32, loaded.Snapshot.Crc32);

        // Verify strong-typed PValue round-trip deserialization
        var restoredReal = Assert.IsType<ValueReal>(S7SymbolicClient.DeserializePValue(loaded.Snapshot.Items[0].RawBase64));
        Assert.Equal(125.5f, restoredReal.GetValue());
        var restoredInt = Assert.IsType<ValueInt>(S7SymbolicClient.DeserializePValue(loaded.Snapshot.Items[1].RawBase64));
        Assert.Equal(-42, restoredInt.GetValue());
        var restoredBool = Assert.IsType<ValueBool>(S7SymbolicClient.DeserializePValue(loaded.Snapshot.Items[2].RawBase64));
        Assert.True(restoredBool.GetValue());
    }

    [Fact]
    public async Task LoadSymbolicBackup_TamperedFile_ThrowsCrc32Mismatch()
    {
        var snap = new BackupSnapshot
        {
            PlcIp = "192.168.0.10",
            DbNumber = 100,
            Items = new List<BackupItemRecord>
            {
                new() { Path = "DB100.Temp", TypeName = "Real", DatatypeId = Datatype.Real, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_REAL, ValueText = "50.0", RawBase64 = SerializePValueToBase64(new ValueReal(50.0f)) }
            }
        };

        string path = await _storage.SaveSymbolicBackupAsync(snap);
        string text = await File.ReadAllTextAsync(path);
        // Tamper valueText without updating CRC32
        await File.WriteAllTextAsync(path, text.Replace("50.0", "99.9"));

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => _storage.LoadBackupAsync(path));
        Assert.Contains("CRC32", ex.Message);
    }

    [Fact]
    public async Task SaveAndLoadRawBackup_RoundTripAndTamperDetection()
    {
        byte[] data = new byte[] { 0x01, 0x02, 0x42, 0xFA, 0x00, 0x00, 0xFF };
        var meta = new BackupSnapshot
        {
            PlcIp = "192.168.1.50",
            Protocol = "S7Legacy",
            CpuInfo = "S7300 (Rack 0, Slot 2)",
            DbNumber = 10
        };

        string binPath = await _storage.SaveRawBackupAsync(meta, data, isPreWrite: true);
        Assert.Contains("_PreWrite.bin", binPath);

        var loaded = await _storage.LoadBackupAsync(binPath);
        Assert.True(loaded.IsRawBinary);
        Assert.Equal(data, loaded.RawBytes);
        Assert.Equal(meta.Crc32, loaded.Snapshot.Crc32);

        // Flip 1 byte in .bin -> CRC32 must catch it
        data[3] ^= 0xFF;
        await File.WriteAllBytesAsync(binPath, data);
        await Assert.ThrowsAsync<InvalidDataException>(() => _storage.LoadBackupAsync(binPath));
    }

    [Fact]
    public void CheckDeviceFingerprint_DetectsIpAndCpuMismatch()
    {
        var snap = new BackupSnapshot
        {
            PlcIp = "192.168.0.10",
            CpuInfo = "CPU 1515-2 PN",
            CpuSerial = "S C-AAA111"
        };

        var match = _storage.CheckDeviceFingerprint(snap, "192.168.0.10", "CPU 1515-2 PN", "S C-AAA111");
        Assert.False(match.HasMismatch);

        var ipDiff = _storage.CheckDeviceFingerprint(snap, "192.168.0.99", "CPU 1515-2 PN", "S C-AAA111");
        Assert.True(ipDiff.HasMismatch);
        Assert.Contains("IP 不一致", ipDiff.Reason);

        var cpuDiff = _storage.CheckDeviceFingerprint(snap, "192.168.0.10", "CPU 1214C", "S C-BBB222");
        Assert.True(cpuDiff.HasMismatch);
        Assert.Contains("CPU 型号不一致", cpuDiff.Reason);
        Assert.Contains("序列号不一致", cpuDiff.Reason);
    }

    [Fact]
    public void RecentHistory_CapsAt10ItemsAndDeduplicates()
    {
        for (int i = 1; i <= 12; i++)
        {
            _storage.SaveRecentHistory(new ConnectionConfig { Ip = $"192.168.0.{i}", DbExpression = $"{100 + i}" });
        }
        _storage.SaveRecentHistory(new ConnectionConfig { Ip = "192.168.0.5", DbExpression = "200" });

        var list = _storage.LoadRecentHistory();
        Assert.Equal(BackupStorageService.MaxRecentItems, list.Count);
        Assert.Equal("192.168.0.5", list[0].Ip);
        Assert.Equal("200", list[0].DbExpression);
    }

    [Fact]
    public void UserSettings_SaveAndLoad_PreservesAllParameters()
    {
        var saved = new UserSettings
        {
            LastIp = "10.20.30.40",
            LastDbExpression = "100-105",
            LastMode = ProtocolMode.Symbolic,
            LastRack = 0,
            LastSlot = 2,
            LastUsername = "plc_admin",
            LastRawByteLength = 512,
            DryRunEnabled = true,
            IsDarkTheme = false,
            AdvancedExpanded = true,
            LastBackupDirectory = @"D:\CustomBackups\Line1"
        };

        _storage.SaveUserSettings(saved);
        var loaded = _storage.LoadUserSettings();

        Assert.Equal("10.20.30.40", loaded.LastIp);
        Assert.Equal("100-105", loaded.LastDbExpression);
        Assert.Equal(ProtocolMode.Symbolic, loaded.LastMode);
        Assert.Equal((short)0, loaded.LastRack);
        Assert.Equal((short)2, loaded.LastSlot);
        Assert.Equal("plc_admin", loaded.LastUsername);
        Assert.Equal(512, loaded.LastRawByteLength);
        Assert.True(loaded.DryRunEnabled);
        Assert.False(loaded.IsDarkTheme);
        Assert.True(loaded.AdvancedExpanded);
        Assert.Equal(@"D:\CustomBackups\Line1", loaded.LastBackupDirectory);
    }

    [Fact]
    public async Task SaveSymbolicAndRawBackupToCustomPath_RoundTripLoadSucceeds()
    {
        string customDir = Path.Combine(_tempDir, "CustomArchive", "Nested");
        string symPath = Path.Combine(customDir, "my_recipe_snapshot.json");
        var snap = new BackupSnapshot
        {
            PlcIp = "192.168.0.10",
            Protocol = "S7CommPlus",
            DbNumber = 100,
            Items = new List<BackupItemRecord>
            {
                new() { Path = "DB100.Setpoint", TypeName = "Real", DatatypeId = Datatype.Real, SoftdatatypeId = (int)Softdatatype.S7COMMP_SOFTDATATYPE_REAL, ValueText = "88.5", RawBase64 = SerializePValueToBase64(new ValueReal(88.5f)) }
            }
        };

        string savedSym = await _storage.SaveSymbolicBackupToPathAsync(snap, symPath);
        Assert.Equal(symPath, savedSym);
        Assert.True(File.Exists(symPath));
        Assert.False(Directory.Exists(_storage.BackupsDirectory));

        var loadedSym = await _storage.LoadBackupAsync(symPath);
        Assert.False(loadedSym.IsRawBinary);
        Assert.Single(loadedSym.Snapshot.Items);
        Assert.Equal("88.5", loadedSym.Snapshot.Items[0].ValueText);

        string rawPath = Path.Combine(customDir, "db10_custom.bin");
        byte[] rawBytes = { 0x10, 0x20, 0x30, 0x40 };
        var meta = new BackupSnapshot { PlcIp = "192.168.0.20", Protocol = "S7Legacy", DbNumber = 10 };

        string savedRaw = await _storage.SaveRawBackupToPathAsync(meta, rawBytes, rawPath);
        Assert.Equal(rawPath, savedRaw);
        Assert.True(File.Exists(rawPath));
        Assert.True(File.Exists(Path.ChangeExtension(rawPath, ".meta.json")));

        var loadedRaw = await _storage.LoadBackupAsync(rawPath);
        Assert.True(loadedRaw.IsRawBinary);
        Assert.Equal(rawBytes, loadedRaw.RawBytes);
    }
}
