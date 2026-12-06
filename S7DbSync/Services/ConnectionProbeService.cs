using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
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
/// Smart connection probe with 5-tier automatic fallback AND explicit 1-to-1 manual tier overrides:
/// Tier 1: S7CommPlus TLS 1.3 (S7-1200 V4.5+ / S7-1500 V2.9+ / TIA V17+, no PUT/GET)
/// Tier 2: S7CommPlus Non-TLS Legacy (S7-1200 V4.0~V4.4 / S7-1500 V1.5~V2.8 / TIA V13~V16, no PUT/GET)
/// Tier 3: OPC UA Symbolic (TCP 4840, official S7-1200/1500 symbolic access, no PUT/GET)
/// Tier 4: S7 Classic via Sharp7 (R0/S2 S7-300/400 -> R0/S1 S7-1200/1500 PUT/GET -> R0/S3 CP/400)
/// Tier 5: S7-200 SMART (TSAP 0x0200/0x0201, V-memory -> DB1)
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
            throw new ArgumentException("请输入有效的 PLC IP 地址（或 opc.tcp:// 地址）。");
        }

        string ip = config.Ip.Trim();
        int timeoutMs = config.ProbeTimeoutMs > 0 ? config.ProbeTimeoutMs : 2000;
        int opcUaPort = config.OpcUaPort > 0 ? config.OpcUaPort : 4840;
        string opcUaPolicy = string.IsNullOrWhiteSpace(config.OpcUaSecurityPolicy) ? "Auto" : config.OpcUaSecurityPolicy;
        var steps = new List<string>();

        void Record(string msg)
        {
            steps.Add(msg);
            log?.Invoke(msg);
        }

        // If user directly pasted an opc.tcp:// URL in Auto mode, route directly to OPC UA
        if (config.Mode == ProtocolMode.Auto && ip.StartsWith("opc.tcp://", StringComparison.OrdinalIgnoreCase))
        {
            return await ConnectOpcUaManualAsync(ip, opcUaPort, config, timeoutMs, opcUaPolicy, steps, Record, ct);
        }

        // =====================================================================
        // Explicit Manual Protocol Modes (zero unwanted fallback)
        // =====================================================================
        switch (config.Mode)
        {
            case ProtocolMode.S7CommPlusTls:
            {
                Record($"[手动档·S7CommPlus TLS] 尝试连接 {ip}:102 (TLS 1.3 · 免PUT/GET · 超时 {timeoutMs}ms)...");
                var (symClient, _, errMsg) = await S7SymbolicClient.ConnectAsync(
                    ip, config.Username, config.Password, timeoutMs, ct, useTls: true);
                if (symClient != null)
                {
                    return BuildSymbolicSession(symClient, ActiveProtocolKind.S7CommPlus, steps, Record);
                }
                Record($"[手动档·S7CommPlus TLS] 连接失败：{errMsg}");
                return BuildFailedSession(steps, errMsg);
            }

            case ProtocolMode.S7CommPlusLegacy:
            {
                Record($"[手动档·S7CommPlus 非TLS] 尝试连接老固件 {ip}:102 (非TLS · 免PUT/GET · 超时 {timeoutMs}ms)...");
                var (legacySym, _, errMsg) = await S7SymbolicClient.ConnectAsync(
                    ip, config.Username, config.Password, timeoutMs, ct, useTls: false);
                if (legacySym != null)
                {
                    return BuildSymbolicSession(legacySym, ActiveProtocolKind.S7CommPlusLegacy, steps, Record);
                }
                Record($"[手动档·S7CommPlus 非TLS] 连接失败：{errMsg}");
                return BuildFailedSession(steps, errMsg);
            }

            case ProtocolMode.OpcUa:
            {
                return await ConnectOpcUaManualAsync(ip, opcUaPort, config, timeoutMs, opcUaPolicy, steps, Record, ct);
            }

            case ProtocolMode.S7Legacy12001500:
            {
                short rack = config.Rack ?? 0;
                short slot = config.Slot ?? 1;
                Record($"[手动档·1500/1200 PUT/GET] 尝试连接 {ip}:102 (Rack={rack}, Slot={slot}, 原始字节)...");
                var (client, err) = await S7LegacyClient.ConnectAsync(
                    ip, CpuType.S71500, rack, slot, timeoutMs, is200SmartTsap: false, ct, config.Password);
                if (client != null)
                {
                    return BuildRawSession(client, ActiveProtocolKind.S7Legacy, rack, slot, steps, Record);
                }
                Record($"[手动档·1500/1200 PUT/GET] 连接失败：{err}");
                return BuildFailedSession(steps, err);
            }

            case ProtocolMode.S7Legacy300400:
            {
                short rack = config.Rack ?? 0;
                short slot = config.Slot ?? 2;
                Record($"[手动档·S7-300/400] 尝试连接 {ip}:102 (Rack={rack}, Slot={slot}, Sharp7 原始字节)...");
                var (client, err) = await S7LegacyClient.ConnectAsync(
                    ip, CpuType.S7300, rack, slot, timeoutMs, is200SmartTsap: false, ct, config.Password);
                if (client != null)
                {
                    return BuildRawSession(client, ActiveProtocolKind.S7Legacy, rack, slot, steps, Record);
                }
                Record($"[手动档·S7-300/400] 连接失败：{err}");
                return BuildFailedSession(steps, err);
            }

            case ProtocolMode.S7200Smart:
            {
                Record($"[手动档·S7-200 SMART] 尝试连接 {ip}:102 (TSAP 0x0200/0x0201, V区映射DB1)...");
                var (client, err) = await S7LegacyClient.ConnectAsync(
                    ip, CpuType.S7200Smart, 0, 1, timeoutMs, is200SmartTsap: true, ct);
                if (client != null)
                {
                    return BuildRawSession(client, ActiveProtocolKind.S7200Smart, 0, 1, steps, Record);
                }
                Record($"[手动档·S7-200 SMART] 连接失败：{err}");
                return BuildFailedSession(steps, err);
            }

            case ProtocolMode.S7LegacyCustom:
            {
                if (config.Rack.HasValue && config.Slot.HasValue)
                {
                    Record($"[手动档·自定义 Rack/Slot] 尝试连接 {ip}:102 (Rack={config.Rack.Value}, Slot={config.Slot.Value})...");
                    var (client, err) = await S7LegacyClient.ConnectAsync(
                        ip, CpuType.S7300, config.Rack.Value, config.Slot.Value, timeoutMs, false, ct, config.Password);
                    if (client != null)
                    {
                        return BuildRawSession(client, ActiveProtocolKind.S7Legacy, config.Rack.Value, config.Slot.Value, steps, Record);
                    }
                    Record($"[手动档·自定义 Rack/Slot] 连接失败：{err}");
                    return BuildFailedSession(steps, err);
                }
                return await ProbeLegacyTiersAsync(ip, config.Password, timeoutMs, steps, Record, ct);
            }
        }

        // =====================================================================
        // Auto Mode: Parallel Port Pre-Check + Smart 5-Tier Detection Ladder
        // =====================================================================
        int preCheckMs = Math.Min(timeoutMs, 1500);
        Record($"[自动探测] 并行检测端口 {ip}:102 (S7/S7+) 与 {ip}:{opcUaPort} (OPC UA)...");

        var p102Task = ProbeTcpPortAsync(ip, 102, preCheckMs, ct);
        var pOpcTask = ProbeTcpPortAsync(ip, opcUaPort, preCheckMs, ct);
        await Task.WhenAll(p102Task, pOpcTask);

        bool port102Open = p102Task.Result;
        bool portOpcOpen = pOpcTask.Result;
        Record($"[自动探测] 端口状态：102={(port102Open ? "开放" : "不可达")}，{opcUaPort}={(portOpcOpen ? "开放" : "不可达")}");

        if (!port102Open && !portOpcOpen)
        {
            return BuildFailedSession(
                steps,
                $"目标设备 {ip} 的端口 102 (S7/S7+) 与 {opcUaPort} (OPC UA) 均不可达，请检查网线、IP 地址、子网或防火墙。");
        }

        string? s7PlusAuthError = null;
        bool hasSymbolicDbNames = !string.IsNullOrWhiteSpace(config.DbExpression) &&
                                  DbExpressionParser.TryParseTargets(config.DbExpression, allowSymbolicNames: true, out var parsedTargets, out _) &&
                                  parsedTargets.Any(t => !t.IsNumeric);

        if (port102Open)
        {
            // Tier 1/5: S7CommPlus TLS 1.3 (modern S7-1200/1500, no PUT/GET, optimized & non-optimized DBs)
            Record($"[自动探测 1/5] 尝试 S7+ TLS 1.3 (1500/1200 新固件 · 免PUT/GET) {ip}:102...");
            var (tlsSym, tlsErrCode, tlsErrMsg) = await S7SymbolicClient.ConnectAsync(
                ip, config.Username, config.Password, timeoutMs, ct, useTls: true);
            if (tlsSym != null)
            {
                return BuildSymbolicSession(tlsSym, ActiveProtocolKind.S7CommPlus, steps, Record);
            }
            Record($"[自动探测 1/5] S7+ TLS 未就绪：{tlsErrMsg}");

            if (tlsErrCode is S7Consts.errCliAccessDenied or S7Consts.errCliInvalidPassword)
            {
                s7PlusAuthError = tlsErrMsg;
                // Only skip legacy non-TLS if TLS itself already authenticated the PLC as modern firmware;
                // still allow OPC UA fallback below if port 4840 is open!
            }
            else
            {
                // Tier 2/5: S7CommPlus Non-TLS Legacy (older S7-1200 V4.0~4.4 / S7-1500 V1.5~2.8, no PUT/GET)
                Record($"[自动探测 2/5] 尝试 S7+ 非TLS (1500/1200 老固件 · 免PUT/GET) {ip}:102...");
                var (legacySymClient, legacySymCode, legacySymErr) = await S7SymbolicClient.ConnectAsync(
                    ip, config.Username, config.Password, timeoutMs, ct, useTls: false);
                if (legacySymClient != null)
                {
                    return BuildSymbolicSession(legacySymClient, ActiveProtocolKind.S7CommPlusLegacy, steps, Record);
                }
                Record($"[自动探测 2/5] S7+ 非TLS 未就绪：{legacySymErr}");
                if (legacySymCode is S7Consts.errCliAccessDenied or S7Consts.errCliNeedPassword)
                {
                    s7PlusAuthError = legacySymErr;
                }
            }
        }

        // Tier 3/5: OPC UA Symbolic (only attempted when OPC UA port is actually open -> zero wasted wait!)
        if (portOpcOpen)
        {
            Record($"[自动探测 3/5] 尝试 OPC UA 符号接口 {ip}:{opcUaPort} (策略={opcUaPolicy} · 免PUT/GET)...");
            var (opcClient, opcErr) = await S7OpcUaClient.ConnectAsync(
                ip, opcUaPort, config.Username, config.Password, opcUaPolicy, Math.Max(timeoutMs, 3000), ct);
            if (opcClient != null)
            {
                return BuildOpcUaSession(opcClient, steps, Record);
            }
            Record($"[自动探测 3/5] OPC UA 未就绪：{opcErr}");

            if (!port102Open)
            {
                return BuildFailedSession(steps, opcErr);
            }
        }

        // If S7+ explicitly reported wrong CPU password and OPC UA did not succeed, stop here with clear auth hint
        // instead of falling into a misleading PUT/GET legacy error on an S7-1200/1500.
        if (!string.IsNullOrWhiteSpace(s7PlusAuthError))
        {
            return BuildFailedSession(steps, s7PlusAuthError);
        }

        // If user entered symbolic DB names (e.g., RecipeDB), raw-byte legacy protocols cannot handle them.
        if (hasSymbolicDbNames)
        {
            return BuildFailedSession(
                steps,
                $"目标表达式包含符号 DB 名（{config.DbExpression}），但 S7CommPlus 与 OPC UA 均未连接成功，传统原始字节协议仅支持数字 DB 号。");
        }

        // If custom Rack/Slot explicitly provided in Advanced Settings, prioritize it before default legacy tiers
        if (config.Rack.HasValue && config.Slot.HasValue)
        {
            Record($"[自动探测·自定义覆盖] 尝试 S7 传统协议 (Rack={config.Rack.Value}, Slot={config.Slot.Value})...");
            var (customClient, customErr) = await S7LegacyClient.ConnectAsync(
                ip, CpuType.S7300, config.Rack.Value, config.Slot.Value, timeoutMs, false, ct, config.Password);
            if (customClient != null)
            {
                return BuildRawSession(customClient, ActiveProtocolKind.S7Legacy, config.Rack.Value, config.Slot.Value, steps, Record);
            }
            Record($"[自动探测·自定义覆盖] 失败：{customErr}");
        }

        // Tiers 4 & 5: S7 Classic (300/400, 1200/1500 PUT-GET, 400/CP) + S7-200 SMART
        return await ProbeLegacyTiersAsync(ip, config.Password, timeoutMs, steps, Record, ct);
    }

    private static async Task<bool> ProbeTcpPortAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Math.Max(timeoutMs, 500));
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<ConnectedPlcSession> ConnectOpcUaManualAsync(
        string ip,
        int opcUaPort,
        ConnectionConfig config,
        int timeoutMs,
        string opcUaPolicy,
        List<string> steps,
        Action<string> record,
        CancellationToken ct)
    {
        record($"[手动档·OPC UA] 尝试连接 {ip} (端口 {opcUaPort}, 策略={opcUaPolicy}, 免PUT/GET)...");
        var (opcClient, errMsg) = await S7OpcUaClient.ConnectAsync(
            ip, opcUaPort, config.Username, config.Password, opcUaPolicy, Math.Max(timeoutMs, 3000), ct);
        if (opcClient != null)
        {
            return BuildOpcUaSession(opcClient, steps, record);
        }
        record($"[手动档·OPC UA] 连接失败：{errMsg}");
        return BuildFailedSession(steps, errMsg);
    }

    private static async Task<ConnectedPlcSession> ProbeLegacyTiersAsync(
        string ip,
        string? password,
        int timeoutMs,
        List<string> steps,
        Action<string> record,
        CancellationToken ct)
    {
        // Tier 4a: Rack=0, Slot=2 (S7-300/400)
        record($"[探测 4/5-A] 尝试 S7 传统协议 (Rack=0, Slot=2, S7-300/400, 超时 {timeoutMs}ms)...");
        var (r0s2, err2) = await S7LegacyClient.ConnectAsync(ip, CpuType.S7300, 0, 2, timeoutMs, false, ct, password);
        if (r0s2 != null)
        {
            return BuildRawSession(r0s2, ActiveProtocolKind.S7Legacy, 0, 2, steps, record);
        }
        record($"[探测 4/5-A] 未匹配：{err2}");

        // Tier 4b: Rack=0, Slot=1 (S7-1200/1500 PUT/GET)
        record($"[探测 4/5-B] 尝试 S7 传统协议 (Rack=0, Slot=1, S7-1200/1500 PUT/GET, 超时 {timeoutMs}ms)...");
        var (r0s1, err3) = await S7LegacyClient.ConnectAsync(ip, CpuType.S71500, 0, 1, timeoutMs, false, ct, password);
        if (r0s1 != null)
        {
            return BuildRawSession(r0s1, ActiveProtocolKind.S7Legacy, 0, 1, steps, record);
        }
        record($"[探测 4/5-B] 未匹配：{err3}");

        // Tier 4c: Rack=0, Slot=3 (S7-400 / CP fallback)
        record($"[探测 4/5-C] 尝试 S7 传统兜底 (Rack=0, Slot=3, S7-400/CP卡, 超时 {timeoutMs}ms)...");
        var (r0s3, err4a) = await S7LegacyClient.ConnectAsync(ip, CpuType.S7400, 0, 3, timeoutMs, false, ct, password);
        if (r0s3 != null)
        {
            return BuildRawSession(r0s3, ActiveProtocolKind.S7Legacy, 0, 3, steps, record);
        }
        record($"[探测 4/5-C] 未匹配：{err4a}");

        // Tier 5: S7-200 SMART TSAP 0x0200 / 0x0201 (V区映射 DB1)
        record($"[探测 5/5] 尝试 S7-200 SMART (TSAP 0x0200/0x0201, V区映射 DB1, 超时 {timeoutMs}ms)...");
        var (smart, err4b) = await S7LegacyClient.ConnectAsync(ip, CpuType.S7200Smart, 0, 1, timeoutMs, true, ct);
        if (smart != null)
        {
            return BuildRawSession(smart, ActiveProtocolKind.S7200Smart, 0, 1, steps, record);
        }
        record($"[探测 5/5] 未匹配：{err4b}");

        return BuildFailedSession(
            steps,
            $"5 档协议均无法连接 {ip}。请检查：① 网络与端口 102 / 4840 连通性；② 高级设置中的用户名/CPU密码；③ 是否可在协议下拉框直接手动选择目标挡位（如 OPC UA 或 S7CommPlus 非TLS）。");
    }

    private static ConnectedPlcSession BuildSymbolicSession(
        S7SymbolicClient client,
        ActiveProtocolKind kind,
        List<string> steps,
        Action<string> record)
    {
        var probe = new ProbeResult
        {
            Success = true,
            ActiveProtocol = kind,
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

    private static ConnectedPlcSession BuildOpcUaSession(
        S7OpcUaClient client,
        List<string> steps,
        Action<string> record)
    {
        var probe = new ProbeResult
        {
            Success = true,
            ActiveProtocol = ActiveProtocolKind.OpcUa,
            IsTls = client.IsTls,
            CpuInfo = client.CpuInfo,
            CpuSerial = client.CpuSerial,
            OpcUaPort = client.Port,
            OpcUaSecurityInfo = client.SecuritySummary,
            MaxPduSize = 65536,
            ProbeSteps = steps
        };
        record($"连接成功：{probe.DisplayBadge}（端点 {client.EndpointUrl}，单批写上限 {client.MaxTagsPerWrite} 节点）");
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
            CpuSerial = client.CpuSerial,
            Rack = rack,
            Slot = slot,
            MaxPduSize = client.MaxPduSize,
            ProbeSteps = steps
        };
        string serialHint = string.IsNullOrWhiteSpace(client.CpuSerial) ? string.Empty : $"，序列号={client.CpuSerial}";
        record($"连接成功：{probe.DisplayBadge}（协商 PDU={client.MaxPduSize} 字节{serialHint}）");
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
