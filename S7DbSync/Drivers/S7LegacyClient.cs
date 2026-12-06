using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using S7.Net;
using S7.Net.Protocol;

namespace S7DbSync.Drivers;

public sealed class S7LegacyClient : IS7RawClient
{
    private readonly Plc _plc;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private bool _disposed;

    public string Ip { get; }
    public int MaxPduSize => _plc.MaxPDUSize > 0 ? _plc.MaxPDUSize : 240;
    public string ProtocolKey { get; }
    public string CpuInfo { get; }

    private S7LegacyClient(string ip, Plc plc, string protocolKey, string cpuInfo)
    {
        Ip = ip;
        _plc = plc;
        ProtocolKey = protocolKey;
        CpuInfo = cpuInfo;
    }

    public static async Task<(S7LegacyClient? Client, string ErrorMessage)> ConnectAsync(
        string ip,
        CpuType cpuType,
        short rack,
        short slot,
        int timeoutMs,
        bool is200SmartTsap = false,
        CancellationToken ct = default)
    {
        Plc plc;
        string protoKey;
        string cpuLabel;

        if (is200SmartTsap)
        {
            // S7-200 SMART TSAP 0x0200 / 0x0201 (V-memory maps to DB1)
            var tsap = new TsapPair(new Tsap(0x02, 0x00), new Tsap(0x02, 0x01));
            plc = new Plc(ip, 102, tsap);
            protoKey = "S7200Smart";
            cpuLabel = "S7-200 SMART (V区→DB1)";
        }
        else
        {
            plc = new Plc(cpuType, ip, rack, slot);
            protoKey = "S7Legacy";
            cpuLabel = $"{cpuType} (Rack {rack}, Slot {slot})";
        }

        plc.ReadTimeout = timeoutMs;
        plc.WriteTimeout = timeoutMs;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            await plc.OpenAsync(timeoutCts.Token);
            if (!plc.IsConnected)
            {
                try { plc.Close(); } catch { }
                return (null, "连接未建立");
            }
            return (new S7LegacyClient(ip, plc, protoKey, cpuLabel), string.Empty);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { plc.Close(); } catch { }
            return (null, $"连接超时 ({timeoutMs}ms)");
        }
        catch (Exception ex)
        {
            try { plc.Close(); } catch { }
            return (null, TranslateLegacyException(ex));
        }
    }

    public async Task<byte[]> ReadBytesAsync(int dbNumber, int startByteAdr, int count, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            return await _plc.ReadBytesAsync(DataType.DataBlock, dbNumber, startByteAdr, count, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException(TranslateLegacyException(ex), ex);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task WriteBytesAsync(int dbNumber, int startByteAdr, byte[] data, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            await _plc.WriteBytesAsync(DataType.DataBlock, dbNumber, startByteAdr, data, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException(TranslateLegacyException(ex), ex);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public static string TranslateLegacyException(Exception ex)
    {
        string msg = ex.Message ?? string.Empty;
        if (ex is PlcException pex)
        {
            if (msg.Contains("protection", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("authorized", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("0x8104", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("0xD241", StringComparison.OrdinalIgnoreCase))
            {
                return $"PLC 拒绝访问（可能启用了写保护密码或未开启 PUT/GET 通讯权限）：{msg}";
            }

            if (msg.Contains("address out of range", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("item not available", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("0x05", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("0x0A", StringComparison.OrdinalIgnoreCase))
            {
                return $"目标 DB 块不存在、为优化块（传统协议不可访问）或字节偏移越界：{msg}";
            }

            return pex.ErrorCode switch
            {
                ErrorCode.ConnectionError => $"传统 S7 连接失败（请检查 IP、Rack/Slot 及 PLC 是否开启 PUT/GET）：{msg}",
                ErrorCode.IPAddressNotAvailable => $"无法到达目标 IP 地址：{msg}",
                ErrorCode.ReadData => $"读取 DB 数据失败（请检查 DB 是否存在、非优化块以及 PUT/GET 权限）：{msg}",
                ErrorCode.WriteData => $"写入 DB 数据被拒绝（请检查 PLC 是否设置了写保护密码或未开启 PUT/GET）：{msg}",
                _ => $"S7 传统协议错误 ({pex.ErrorCode})：{msg}"
            };
        }

        return $"S7 传统协议通讯异常：{msg}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_plc.IsConnected)
            {
                _plc.Close();
            }
        }
        catch
        {
        }
        _ioLock.Dispose();
    }
}
