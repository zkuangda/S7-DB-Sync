using System;
using System.Collections.Generic;
using System.Linq;

namespace S7DbSync.Models;

/// <summary>
/// Connection protocol mode selectable by the user.
/// Preserves integer values 0/1/2 for backward compatibility with existing settings.json and recent.json.
/// </summary>
public enum ProtocolMode
{
    /// <summary>5-tier automatic detection: S7CommPlus TLS -> S7CommPlus Legacy -> OPC UA -> S7 Legacy -> S7-200 SMART</summary>
    Auto = 0,

    /// <summary>Manual Tier 1: S7-1200/1500 newer firmware (TLS 1.3 / OMS+, no PUT/GET needed, optimized &amp; non-optimized DBs)</summary>
    Symbolic = 1,
    S7CommPlusTls = 1,

    /// <summary>Manual Tier 4 Custom: S7 Classic raw bytes with custom Rack/Slot or legacy fallback</summary>
    RawByte = 2,
    S7LegacyCustom = 2,

    /// <summary>Manual Tier 2: S7-1200/1500 older firmware (Non-TLS S7CommPlus, FW &lt;= V2.8 / V4.4, no PUT/GET needed)</summary>
    S7CommPlusLegacy = 3,

    /// <summary>Manual Tier 3: S7-1200/1500 OPC UA symbolic mode (TCP 4840, no PUT/GET needed, optimized &amp; non-optimized DBs)</summary>
    OpcUa = 4,

    /// <summary>Manual Tier 4a: S7-1200/1500 S7 Classic PUT/GET (Rack=0, Slot=1, non-optimized DB raw bytes)</summary>
    S7Legacy12001500 = 5,

    /// <summary>Manual Tier 4b: S7-300/400 S7 Classic (Rack=0, Slot=2, raw bytes + exact block info &amp; CPU serial)</summary>
    S7Legacy300400 = 6,

    /// <summary>Manual Tier 5: S7-200 SMART (TSAP 0x0200/0x0201, V-memory mapped to DB1)</summary>
    S7200Smart = 7
}

public sealed record ProtocolModeOption(
    ProtocolMode Mode,
    string DisplayName,
    string ShortHint,
    bool IsSymbolicOnly,
    bool SupportsSymbolicDbNames,
    short? DefaultRack = null,
    short? DefaultSlot = null);

public static class ProtocolModeCatalog
{
    public static readonly IReadOnlyList<ProtocolModeOption> All = new List<ProtocolModeOption>
    {
        new(
            ProtocolMode.Auto,
            "自动探测 (推荐)",
            "并行检测 102/4840 端口：S7+ TLS → S7+ 非TLS → OPC UA → 传统S7 → 200 SMART",
            IsSymbolicOnly: false,
            SupportsSymbolicDbNames: true),
        new(
            ProtocolMode.S7CommPlusTls,
            "1500/1200 新固件 · S7+ TLS (免PUT/GET)",
            "S7-1500(V2.9+) / 1200(V4.5+) / TIA V17+，优化/非优化DB通吃，非优化块可显偏移",
            IsSymbolicOnly: true,
            SupportsSymbolicDbNames: true),
        new(
            ProtocolMode.S7CommPlusLegacy,
            "1500/1200 老固件 · S7+ 非TLS (免PUT/GET)",
            "S7-1500(V1.5~V2.8) / 1200(V4.0~V4.4) / TIA V13~V16，优化/非优化DB通吃",
            IsSymbolicOnly: true,
            SupportsSymbolicDbNames: true),
        new(
            ProtocolMode.OpcUa,
            "1500/1200 · OPC UA (免PUT/GET)",
            "官方跨固件符号协议（默认端口 4840），优化/非优化DB通吃，支持浏览 DB 列表",
            IsSymbolicOnly: true,
            SupportsSymbolicDbNames: true),
        new(
            ProtocolMode.S7Legacy12001500,
            "1500/1200 传统 · PUT/GET (R0/S1)",
            "需在 PLC 开启 PUT/GET 权限，仅支持非优化 DB 原始字节",
            IsSymbolicOnly: false,
            SupportsSymbolicDbNames: false,
            DefaultRack: 0,
            DefaultSlot: 1),
        new(
            ProtocolMode.S7Legacy300400,
            "300/400 传统 · 原始字节 (R0/S2)",
            "Sharp7 引擎：精确获取 DB 长度、真实 CPU 型号/序列号与密码解锁",
            IsSymbolicOnly: false,
            SupportsSymbolicDbNames: false,
            DefaultRack: 0,
            DefaultSlot: 2),
        new(
            ProtocolMode.S7200Smart,
            "200 SMART · V区→DB1",
            "S7-200 SMART 专用 (TSAP 0200/0201)，V 区映射为 DB1",
            IsSymbolicOnly: false,
            SupportsSymbolicDbNames: false,
            DefaultRack: 0,
            DefaultSlot: 1),
        new(
            ProtocolMode.S7LegacyCustom,
            "自定义 Rack/Slot · 原始字节",
            "在「高级设置」填机架/槽号（留空则依次试 R0/S2 → R0/S1 → R0/S3 → 200 SMART）",
            IsSymbolicOnly: false,
            SupportsSymbolicDbNames: false)
    };

    public static int IndexOf(ProtocolMode mode)
    {
        for (int i = 0; i < All.Count; i++)
        {
            if (All[i].Mode == mode) return i;
        }
        return 0;
    }

    public static ProtocolModeOption GetOption(ProtocolMode mode) =>
        All.FirstOrDefault(x => x.Mode == mode) ?? All[0];

    public static ProtocolModeOption GetByIndex(int index) =>
        index >= 0 && index < All.Count ? All[index] : All[0];
}

public enum ActiveProtocolKind
{
    None = 0,
    S7CommPlus = 1,
    S7Legacy = 2,
    S7200Smart = 3,
    S7CommPlusLegacy = 4,
    OpcUa = 5
}

public sealed class ConnectionConfig
{
    public string Ip { get; set; } = string.Empty;
    public string DbExpression { get; set; } = "100";
    public ProtocolMode Mode { get; set; } = ProtocolMode.Auto;
    public short? Rack { get; set; }
    public short? Slot { get; set; }
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public int RawByteLength { get; set; } = 0; // 0 = auto probe
    public int OpcUaPort { get; set; } = 4840;
    public string OpcUaSecurityPolicy { get; set; } = "Auto"; // Auto / None / SignAndEncrypt
    public int ProbeTimeoutMs { get; set; } = 2000;
    public int OperationTimeoutMs { get; set; } = 5000;
}

public sealed class ProbeResult
{
    public bool Success { get; set; }
    public ActiveProtocolKind ActiveProtocol { get; set; } = ActiveProtocolKind.None;
    public bool IsTls { get; set; }
    public string CpuInfo { get; set; } = string.Empty;
    public string CpuSerial { get; set; } = string.Empty;
    public short Rack { get; set; }
    public short Slot { get; set; }
    public int OpcUaPort { get; set; } = 4840;
    public string OpcUaSecurityInfo { get; set; } = string.Empty;
    public int MaxPduSize { get; set; } = 240;
    public string ErrorMessage { get; set; } = string.Empty;
    public List<string> ProbeSteps { get; set; } = new();

    public string ProtocolKey => ActiveProtocol switch
    {
        ActiveProtocolKind.S7CommPlus => "S7CommPlus",
        ActiveProtocolKind.S7CommPlusLegacy => "S7CommPlusLegacy",
        ActiveProtocolKind.OpcUa => "OpcUa",
        ActiveProtocolKind.S7200Smart => "S7200Smart",
        ActiveProtocolKind.S7Legacy => "S7Legacy",
        _ => "Unknown"
    };

    public string DisplayBadge
    {
        get
        {
            var proto = ActiveProtocol switch
            {
                ActiveProtocolKind.S7CommPlus => IsTls ? "S7CommPlus (TLS 1.3)" : "S7CommPlus",
                ActiveProtocolKind.S7CommPlusLegacy => "S7CommPlus (非TLS·老固件)",
                ActiveProtocolKind.OpcUa => string.IsNullOrWhiteSpace(OpcUaSecurityInfo)
                    ? $"OPC UA (:{OpcUaPort})"
                    : $"OPC UA (:{OpcUaPort}, {OpcUaSecurityInfo})",
                ActiveProtocolKind.S7200Smart => "S7-200 SMART (TSAP 0200/0201)",
                ActiveProtocolKind.S7Legacy => $"S7 Legacy (R{Rack}/S{Slot})",
                _ => "未连接"
            };
            return string.IsNullOrWhiteSpace(CpuInfo) ? proto : $"{proto} · {CpuInfo}";
        }
    }
}

public sealed class RecentHistoryItem
{
    public string Ip { get; set; } = string.Empty;
    public string DbExpression { get; set; } = "100";
    public ProtocolMode Mode { get; set; } = ProtocolMode.Auto;
    public short? Rack { get; set; }
    public short? Slot { get; set; }
    public string Username { get; set; } = string.Empty;
    public int RawByteLength { get; set; } = 0;
    public int OpcUaPort { get; set; } = 4840;
    public string OpcUaSecurityPolicy { get; set; } = "Auto";
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.Now;
}

public sealed class UserSettings
{
    public string LastIp { get; set; } = "192.168.0.1";
    public string LastDbExpression { get; set; } = "100";
    public ProtocolMode LastMode { get; set; } = ProtocolMode.Auto;
    public short? LastRack { get; set; }
    public short? LastSlot { get; set; }
    public string LastUsername { get; set; } = string.Empty;
    public int LastRawByteLength { get; set; } = 0;
    public int LastOpcUaPort { get; set; } = 4840;
    public string LastOpcUaSecurityPolicy { get; set; } = "Auto";
    public bool DryRunEnabled { get; set; } = false;
    public bool IsDarkTheme { get; set; } = true;
    public bool AdvancedExpanded { get; set; } = false;
    public string LastBackupDirectory { get; set; } = string.Empty;
}
