using System;
using System.Collections.Generic;

namespace S7DbSync.Models;

public enum ProtocolMode
{
    Auto = 0,
    Symbolic = 1,
    RawByte = 2
}

public enum ActiveProtocolKind
{
    None = 0,
    S7CommPlus = 1,
    S7Legacy = 2,
    S7200Smart = 3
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
    public int MaxPduSize { get; set; } = 240;
    public string ErrorMessage { get; set; } = string.Empty;
    public List<string> ProbeSteps { get; set; } = new();

    public string ProtocolKey => ActiveProtocol switch
    {
        ActiveProtocolKind.S7CommPlus => "S7CommPlus",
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
    public bool DryRunEnabled { get; set; } = false;
    public bool IsDarkTheme { get; set; } = true;
    public bool AdvancedExpanded { get; set; } = false;
}
