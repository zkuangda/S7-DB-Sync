using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using S7.Net;
using S7CommPlusDriver;
using S7DbSync.Drivers;
using S7DbSync.Models;

namespace S7DbSync.Services;

public sealed class ConnectedPlcSession : IDisposable
{
    public ProbeResult Probe { get; init; } = new();
    public IS7SymbolicClient? SymbolicClient { get; init; }
    public IS7RawClient? RawClient { get; init; }

    public bool IsSymbolic => SymbolicClient != null;

    public void Dispose()
    {
        SymbolicClient?.Dispose();
        RawClient?.Dispose();
    }
}

/// <summary>
/// Smart connection probe with 2-second per-tier timeout and automatic 4-tier fallback:
/// Tier 1: S7CommPlus (TLS 1.3 / OMS+)
/// Tier 2: S7netplus (Rack=0, Slot=2 -> S7-300/400)
/// Tier 3: S7netplus (Rack=0, Slot=1 -> legacy firmware / PUT-GET S7-1200/1500)
/// Tier 4: S7netplus (Rack=0, Slot=3 fallback & S7-200 SMART TSAP 0x0200/0x0201)
/// Also honors manual protocol override and custom Rack/Slot from Advanced Settings.
/// </summary>
public sealed class ConnectionProbeService
{
    public async Task<ConnectedPlcSession> ConnectAsync(
        ConnectionConfig config,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.Ip))
        {
            throw new ArgumentException("请输入有效的 PLC IP 地址。");
        }

        string ip = config.Ip.Trim();
        int timeoutMs = config.ProbeTimeoutMs > 0 ? config.ProbeTimeoutMs : 2000;
        var steps = new List<string>();

        void Record(string msg)
        {
            steps.Add(msg);
            log?.Invoke(msg);
        }

        // Manual Symbolic mode
        if (config.Mode == ProtocolMode.Symbolic)
        {
            Record($"[手动符号模式] 尝试 S7CommPlus (TLS 1.3) 连接 {ip}:102 (超时 {timeoutMs}ms)...");
            var (symClient, errCode, errMsg) = await S7SymbolicClient.ConnectAsync(
                ip, config.Username, config.Password, timeoutMs, ct);
            if (symClient != null)
            {
                return BuildSymbolicSession(symClient, steps, Record);
            }

            Record($"[手动符号模式] 连接失败：{errMsg}");
            return BuildFailedSession(steps, errMsg);
        }

        // Manual RawByte mode
        if (config.Mode == ProtocolMode.RawByte)
        {
            if (config.Rack.HasValue && config.Slot.HasValue)
            {
                Record($"[手动原始字节模式] 尝试指定机架/槽号 Rack={config.Rack.Value}, Slot={config.Slot.Value} 连接 {ip}:102...");
                var (client, err) = await S7LegacyClient.ConnectAsync(
                    ip, CpuType.S7300, config.Rack.Value, config.Slot.Value, timeoutMs, false, ct);
                if (client != null)
                {
                    return BuildRawSession(client, ActiveProtocolKind.S7Legacy, config.Rack.Value, config.Slot.Value, steps, Record);
                }

                Record($"[手动原始字节模式] 连接失败：{err}");
                return BuildFailedSession(steps, err);
            }

            return await ProbeLegacyTiersAsync(ip, timeoutMs, steps, Record, ct);
        }

        // Auto mode: 4-tier ladder with 2s timeout per tier
        // If user explicitly specified Rack & Slot in Advanced Settings, try S7CommPlus first only if no Rack/Slot override;
        // if Rack/Slot override is explicitly set, try S7CommPlus (in case it's 1200/1500) then custom Rack/Slot directly.
        Record($"[自动探测 1/4] 尝试 S7CommPlus (TLS 1.3 / OMS+) 连接 {ip}:102 (超时 {timeoutMs}ms)...");
        var (autoSym, symErrCode, symErrMsg) = await S7SymbolicClient.ConnectAsync(
            ip, config.Username, config.Password, timeoutMs, ct);

        if (autoSym != null)
        {
            return BuildSymbolicSession(autoSym, steps, Record);
        }

        Record($"[自动探测 1/4] S7CommPlus 未就绪：{symErrMsg}");

        // If PLC explicitly rejected credentials over S7CommPlus, report immediately so user knows password is wrong
        if (symErrCode is S7Consts.errCliAccessDenied or S7Consts.errCliInvalidPassword)
        {
            return BuildFailedSession(steps, symErrMsg);
        }

        // If custom Rack/Slot provided in Advanced Settings, prioritize it before default tiers
        if (config.Rack.HasValue && config.Slot.HasValue)
        {
            Record($"[自动探测·自定义覆盖] 尝试 S7netplus (Rack={config.Rack.Value}, Slot={config.Slot.Value})...");
            var (customClient, customErr) = await S7LegacyClient.ConnectAsync(
                ip, CpuType.S7300, config.Rack.Value, config.Slot.Value, timeoutMs, false, ct);
            if (customClient != null)
            {
                return BuildRawSession(customClient, ActiveProtocolKind.S7Legacy, config.Rack.Value, config.Slot.Value, steps, Record);
            }
            Record($"[自动探测·自定义覆盖] 失败：{customErr}");
        }

        return await ProbeLegacyTiersAsync(ip, timeoutMs, steps, Record, ct);
    }

    private static async Task<ConnectedPlcSession> ProbeLegacyTiersAsync(
        string ip,
        int timeoutMs,
        List<string> steps,
        Action<string> record,
        CancellationToken ct)
    {
        // Tier 2: Rack=0, Slot=2 (S7-300/400)
        record($"[探测 2/4] 尝试 S7netplus 传统协议 (Rack=0, Slot=2, S7-300/400, 超时 {timeoutMs}ms)...");
        var (r0s2, err2) = await S7LegacyClient.ConnectAsync(ip, CpuType.S7300, 0, 2, timeoutMs, false, ct);
        if (r0s2 != null)
        {
            return BuildRawSession(r0s2, ActiveProtocolKind.S7Legacy, 0, 2, steps, record);
        }
        record($"[探测 2/4] 未匹配：{err2}");

        // Tier 3: Rack=0, Slot=1 (S7-1200/1500 legacy / PUT-GET)
        record($"[探测 3/4] 尝试 S7netplus 传统协议 (Rack=0, Slot=1, S7-1200/1500 老固件/PUT-GET, 超时 {timeoutMs}ms)...");
        var (r0s1, err3) = await S7LegacyClient.ConnectAsync(ip, CpuType.S71500, 0, 1, timeoutMs, false, ct);
        if (r0s1 != null)
        {
            return BuildRawSession(r0s1, ActiveProtocolKind.S7Legacy, 0, 1, steps, record);
        }
        record($"[探测 3/4] 未匹配：{err3}");

        // Tier 4a: Rack=0, Slot=3 (S7-400 / CP fallback)
        record($"[探测 4/4-A] 尝试 S7netplus 兜底 (Rack=0, Slot=3, 超时 {timeoutMs}ms)...");
        var (r0s3, err4a) = await S7LegacyClient.ConnectAsync(ip, CpuType.S7400, 0, 3, timeoutMs, false, ct);
        if (r0s3 != null)
        {
            return BuildRawSession(r0s3, ActiveProtocolKind.S7Legacy, 0, 3, steps, record);
        }
        record($"[探测 4/4-A] 未匹配：{err4a}");

        // Tier 4b: S7-200 SMART TSAP 0x0200 / 0x0201 (V区映射 DB1)
        record($"[探测 4/4-B] 尝试 S7-200 SMART (TSAP 0x0200/0x0201, V区映射 DB1, 超时 {timeoutMs}ms)...");
        var (smart, err4b) = await S7LegacyClient.ConnectAsync(ip, CpuType.S7200Smart, 0, 1, timeoutMs, true, ct);
        if (smart != null)
        {
            return BuildRawSession(smart, ActiveProtocolKind.S7200Smart, 0, 1, steps, record);
        }
        record($"[探测 4/4-B] 未匹配：{err4b}");

        return BuildFailedSession(
            steps,
            $"所有协议档位均无法连接 {ip}:102。请检查网络连通性、CPU 保护密码、PUT/GET 权限或在“高级设置”中手动指定 Rack/Slot。");
    }

    private static ConnectedPlcSession BuildSymbolicSession(
        S7SymbolicClient client,
        List<string> steps,
        Action<string> record)
    {
        var probe = new ProbeResult
        {
            Success = true,
            ActiveProtocol = ActiveProtocolKind.S7CommPlus,
            IsTls = client.IsTls,
            CpuInfo = client.CpuInfo,
            CpuSerial = client.CpuSerial,
            MaxPduSize = 960,
            ProbeSteps = steps
        };
        record($"连接成功：{probe.DisplayBadge}（单批写上限 {client.MaxTagsPerWrite} 变量）");
        return new ConnectedPlcSession
        {
            Probe = probe,
            SymbolicClient = client
        };
    }

    private static ConnectedPlcSession BuildRawSession(
        S7LegacyClient client,
        ActiveProtocolKind kind,
        short rack,
        short slot,
        List<string> steps,
        Action<string> record)
    {
        var probe = new ProbeResult
        {
            Success = true,
            ActiveProtocol = kind,
            IsTls = false,
            CpuInfo = client.CpuInfo,
            Rack = rack,
            Slot = slot,
            MaxPduSize = client.MaxPduSize,
            ProbeSteps = steps
        };
        record($"连接成功：{probe.DisplayBadge}（协商 PDU={client.MaxPduSize} 字节）");
        return new ConnectedPlcSession
        {
            Probe = probe,
            RawClient = client
        };
    }

    private static ConnectedPlcSession BuildFailedSession(List<string> steps, string errorMessage)
    {
        return new ConnectedPlcSession
        {
            Probe = new ProbeResult
            {
                Success = false,
                ActiveProtocol = ActiveProtocolKind.None,
                ErrorMessage = errorMessage,
                ProbeSteps = steps
            }
        };
    }
}
