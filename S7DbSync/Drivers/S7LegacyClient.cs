using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using S7.Net;
using Sharp7Client = Sharp7.S7Client;
using Sharp7Consts = Sharp7.S7Consts;

namespace S7DbSync.Drivers;

/// <summary>
/// Enhanced S7 Classic (0x32) raw-byte client powered by Sharp7:
/// - Supports S7-300/400 (Rack/Slot), S7-1200/1500 PUT/GET (R0/S1), CP cards, and S7-200 SMART (TSAP 0x0200/0x0201)
/// - Queries real CPU OrderCode / ModuleTypeName / SerialNumber for anti-cross-PLC fingerprinting
/// - Supports S7-300/400 CPU session password unlock (SetSessionPassword)
/// - Supports instant exact DB length lookup via GetAgBlockInfo (auto-falls back to binary probe on 1200/1500/200 SMART)
/// </summary>
public sealed class S7LegacyClient : IS7RawClient
{
    private readonly Sharp7Client _client;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly bool _is200Smart;
    private bool _disposed;

    public string Ip { get; }
    public int MaxPduSize => _client.PduSizeNegotiated > 0 ? _client.PduSizeNegotiated : 240;
    public string ProtocolKey { get; }
    public string CpuInfo { get; }
    public string CpuSerial { get; }

    private S7LegacyClient(
        string ip,
        Sharp7Client client,
        string protocolKey,
        string cpuInfo,
        string cpuSerial,
        bool is200Smart)
    {
        Ip = ip;
        _client = client;
        ProtocolKey = protocolKey;
        CpuInfo = cpuInfo;
        CpuSerial = cpuSerial;
        _is200Smart = is200Smart;
    }

    public static async Task<(S7LegacyClient? Client, string ErrorMessage)> ConnectAsync(
        string ip,
        CpuType cpuType,
        short rack,
        short slot,
        int timeoutMs,
        bool is200SmartTsap = false,
        CancellationToken ct = default,
        string? password = null)
    {
        int effectiveTimeout = Math.Max(timeoutMs, 1000);
        string protoKey = is200SmartTsap ? "S7200Smart" : "S7Legacy";
        string fallbackLabel = is200SmartTsap
            ? "S7-200 SMART (V区→DB1)"
            : $"{cpuType} (Rack {rack}, Slot {slot})";

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var client = new Sharp7Client();
            try
            {
                client.ConnTimeout = effectiveTimeout;
                client.RecvTimeout = effectiveTimeout;
                client.SendTimeout = effectiveTimeout;

                int connRes;
                if (is200SmartTsap)
                {
                    // S7-200 SMART TSAP 0x0200 / 0x0201 (V-memory maps to DB1)
                    client.SetConnectionParams(ip, 0x0200, 0x0201);
                    connRes = client.Connect();
                }
                else
                {
                    connRes = client.ConnectTo(ip, rack, slot);
                }

                if (connRes != 0 || !client.Connected)
                {
                    try { client.Disconnect(); } catch { }
                    return ((S7LegacyClient?)null, TranslateSharp7Error(client, connRes));
                }

                // Optional S7-300/400 session password unlock (ignored gracefully on 200 SMART / 1200 / 1500)
                if (!is200SmartTsap && !string.IsNullOrEmpty(password))
                {
                    int pwRes = client.SetSessionPassword(password);
                    if (pwRes != 0)
                    {
                        // Only fail hard when PLC explicitly reports wrong password on S7-300/400
                        string pwText = client.ErrorText(pwRes) ?? string.Empty;
                        if (pwText.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                            pwText.Contains("authorization", StringComparison.OrdinalIgnoreCase))
                        {
                            try { client.Disconnect(); } catch { }
                            return ((S7LegacyClient?)null, $"S7 传统协议 CPU 密码验证失败：{pwText} (0x{pwRes:X})");
                        }
                    }
                }

                // Query real CPU identity & serial number for anti-cross-PLC fingerprinting
                string cpuInfo = fallbackLabel;
                string cpuSerial = string.Empty;
                if (!is200SmartTsap)
                {
                    var orderCode = new Sharp7Client.S7OrderCode();
                    var cpuDetails = new Sharp7Client.S7CpuInfo();
                    string orderStr = string.Empty;
                    string moduleStr = string.Empty;

                    if (client.GetOrderCode(ref orderCode) == 0 && !string.IsNullOrWhiteSpace(orderCode.Code))
                    {
                        orderStr = orderCode.Code.Trim().TrimEnd('\0');
                    }

                    if (client.GetCpuInfo(ref cpuDetails) == 0)
                    {
                        moduleStr = (cpuDetails.ModuleTypeName ?? string.Empty).Trim().TrimEnd('\0');
                        cpuSerial = (cpuDetails.SerialNumber ?? string.Empty).Trim().TrimEnd('\0');
                    }

                    if (!string.IsNullOrWhiteSpace(moduleStr) && !string.IsNullOrWhiteSpace(orderStr))
                    {
                        cpuInfo = $"{moduleStr} ({orderStr})";
                    }
                    else if (!string.IsNullOrWhiteSpace(orderStr))
                    {
                        cpuInfo = orderStr;
                    }
                    else if (!string.IsNullOrWhiteSpace(moduleStr))
                    {
                        cpuInfo = moduleStr;
                    }
                }

                // Restore normal operation timeouts after fast connect probe
                client.RecvTimeout = Math.Max(effectiveTimeout, 5000);
                client.SendTimeout = Math.Max(effectiveTimeout, 5000);

                return (new S7LegacyClient(ip, client, protoKey, cpuInfo, cpuSerial, is200SmartTsap), string.Empty);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                try { client.Disconnect(); } catch { }
                return ((S7LegacyClient?)null, $"S7 传统协议连接异常：{ex.Message}");
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Queries exact DB byte size from the PLC via S7 AG Block Info (works natively on S7-300/400).
    /// Returns null if unsupported (e.g. S7-1200/1500 PUT/GET or S7-200 SMART), allowing binary-search fallback.
    /// </summary>
    public async Task<int?> TryGetExactDbLengthAsync(int dbNumber, CancellationToken ct = default)
    {
        if (_is200Smart || dbNumber <= 0)
        {
            return null;
        }

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run<int?>(() =>
            {
                ct.ThrowIfCancellationRequested();
                var info = new Sharp7Client.S7BlockInfo();
                int res = _client.GetAgBlockInfo(Sharp7Client.Block_DB, dbNumber, ref info);
                if (res == 0 && info.MC7Size > 0)
                {
                    return info.MC7Size;
                }
                return null;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<byte[]> ReadBytesAsync(int dbNumber, int startByteAdr, int count, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                byte[] buffer = new byte[count];
                int res = _client.DBRead(dbNumber, startByteAdr, count, buffer);
                if (res != 0)
                {
                    throw new IOException(TranslateSharp7Error(_client, res));
                }
                return buffer;
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task WriteBytesAsync(int dbNumber, int startByteAdr, byte[] data, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                int res = _client.DBWrite(dbNumber, startByteAdr, data.Length, data);
                if (res != 0)
                {
                    throw new IOException(TranslateSharp7Error(_client, res));
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public static string TranslateSharp7Error(Sharp7Client client, int err)
    {
        string raw = client.ErrorText(err) ?? $"Error 0x{err:X}";
        if (err == Sharp7Consts.errTCPConnectionTimeout || raw.Contains("timed out", StringComparison.OrdinalIgnoreCase))
        {
            return $"TCP 连接/响应超时 (端口 102)：{raw}";
        }
        if (err == Sharp7Consts.errTCPConnectionFailed)
        {
            return $"TCP 连接失败（请检查 IP、网段或防火墙）：{raw}";
        }
        if (raw.Contains("protection", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("authorization", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("not allowed", StringComparison.OrdinalIgnoreCase))
        {
            return $"PLC 拒绝访问（可能未开启 PUT/GET 权限或启用了 CPU 写保护密码）：{raw}";
        }
        if (raw.Contains("address out of range", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("item not available", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Object does not exist", StringComparison.OrdinalIgnoreCase))
        {
            return $"目标 DB 块不存在、为优化块（传统协议不可访问）或字节偏移越界：{raw}";
        }
        return $"S7 传统协议错误 (0x{err:X})：{raw}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_client.Connected)
            {
                _client.Disconnect();
            }
        }
        catch
        {
        }
        _ioLock.Dispose();
    }
}
