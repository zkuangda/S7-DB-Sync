using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using S7CommPlusDriver;
using S7CommPlusDriver.ClientApi;

namespace S7DbSync.Drivers;

public sealed class S7SymbolicClient : IS7SymbolicClient
{
    private readonly S7CommPlusConnection _conn;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private bool _disposed;

    public string Ip { get; }
    public string ProtocolKey => IsTls ? "S7CommPlus" : "S7CommPlusLegacy";
    public string CpuInfo => FormatCpuInfo(_conn.CpuInfoString);
    public string CpuSerial => _conn.CpuSerialNumber;
    public bool IsTls => _conn.IsTlsActive;
    public int MaxTagsPerWrite => Math.Clamp(_conn.TagsPerWriteRequestMax, 1, 200);

    private static readonly HashSet<uint> SupportedSoftdatatypes = new()
    {
        Softdatatype.S7COMMP_SOFTDATATYPE_BOOL,
        Softdatatype.S7COMMP_SOFTDATATYPE_BBOOL,
        Softdatatype.S7COMMP_SOFTDATATYPE_BYTE,
        Softdatatype.S7COMMP_SOFTDATATYPE_CHAR,
        Softdatatype.S7COMMP_SOFTDATATYPE_WCHAR,
        Softdatatype.S7COMMP_SOFTDATATYPE_SINT,
        Softdatatype.S7COMMP_SOFTDATATYPE_USINT,
        Softdatatype.S7COMMP_SOFTDATATYPE_INT,
        Softdatatype.S7COMMP_SOFTDATATYPE_UINT,
        Softdatatype.S7COMMP_SOFTDATATYPE_DINT,
        Softdatatype.S7COMMP_SOFTDATATYPE_UDINT,
        Softdatatype.S7COMMP_SOFTDATATYPE_LINT,
        Softdatatype.S7COMMP_SOFTDATATYPE_ULINT,
        Softdatatype.S7COMMP_SOFTDATATYPE_WORD,
        Softdatatype.S7COMMP_SOFTDATATYPE_DWORD,
        Softdatatype.S7COMMP_SOFTDATATYPE_LWORD,
        Softdatatype.S7COMMP_SOFTDATATYPE_REAL,
        Softdatatype.S7COMMP_SOFTDATATYPE_LREAL,
        Softdatatype.S7COMMP_SOFTDATATYPE_TIME,
        Softdatatype.S7COMMP_SOFTDATATYPE_LTIME,
        Softdatatype.S7COMMP_SOFTDATATYPE_S5TIME,
        Softdatatype.S7COMMP_SOFTDATATYPE_DATE,
        Softdatatype.S7COMMP_SOFTDATATYPE_TIMEOFDAY,
        Softdatatype.S7COMMP_SOFTDATATYPE_LTOD,
        Softdatatype.S7COMMP_SOFTDATATYPE_DATEANDTIME,
        Softdatatype.S7COMMP_SOFTDATATYPE_LDT,
        Softdatatype.S7COMMP_SOFTDATATYPE_DTL,
        Softdatatype.S7COMMP_SOFTDATATYPE_STRING,
        Softdatatype.S7COMMP_SOFTDATATYPE_WSTRING
    };

    private S7SymbolicClient(string ip, S7CommPlusConnection conn)
    {
        Ip = ip;
        _conn = conn;
    }

    public static async Task<(S7SymbolicClient? Client, int ErrorCode, string ErrorMessage)> ConnectAsync(
        string ip,
        string username,
        string password,
        int timeoutMs,
        CancellationToken ct = default,
        bool useTls = true)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var conn = new S7CommPlusConnection();
            int res = useTls
                ? conn.Connect(ip, password ?? string.Empty, username ?? string.Empty, timeoutMs)
                : conn.ConnectLegacy(ip, password ?? string.Empty, username ?? string.Empty, timeoutMs);
            if (res != 0)
            {
                try { conn.Disconnect(); } catch { }
                return ((S7SymbolicClient?)null, res, TranslateError(res, useTls));
            }
            return (new S7SymbolicClient(ip, conn), 0, string.Empty);
        }, ct);
    }

    public async Task<List<DbBlockDescriptor>> ListDatablocksAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                _conn.InvalidateDatablockCache();
                int res = _conn.GetDatablockCatalog(out var catalog);
                if (res != 0)
                {
                    throw new IOException($"无法浏览 PLC 数据块列表：{TranslateError(res, IsTls)}");
                }
                var list = new List<DbBlockDescriptor>(catalog.Count);
                foreach (var db in catalog)
                {
                    list.Add(new DbBlockDescriptor
                    {
                        DbNumber = (int)db.db_number,
                        SymbolName = db.db_name ?? $"DB{db.db_number}",
                        NodeId = $"0x{db.db_block_relid:X}",
                        SourceArea = IsTls ? "S7CommPlus (TLS)" : "S7CommPlus (非TLS)"
                    });
                }
                list.Sort((a, b) => a.DbNumber.CompareTo(b.DbNumber));
                return list;
            }, ct);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<SymbolicDbReadResult> ReadDbAsync(int dbNumber, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() => ReadDbInternal(dbNumber, null, ct), ct);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<SymbolicDbReadResult> ReadDbBySymbolAsync(string dbSymbolName, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() => ReadDbInternal(0, dbSymbolName, ct), ct);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private SymbolicDbReadResult ReadDbInternal(int dbNumber, string? dbSymbolName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Always refresh DB metadata on read so structural changes after TIA download are captured accurately
        _conn.InvalidateDatablockCache();

        S7CommPlusConnection.DatablockInfo dbInfo;
        List<VarInfo> varList;
        int res;
        if (dbNumber > 0)
        {
            res = _conn.BrowseSingleDatablock((uint)dbNumber, out dbInfo, out varList);
            if (res != 0 || dbInfo == null)
            {
                throw new IOException($"无法浏览 DB{dbNumber} 符号结构：{TranslateError(res, IsTls)}");
            }
        }
        else
        {
            res = _conn.BrowseSingleDatablockByName(dbSymbolName ?? string.Empty, out dbInfo, out varList);
            if (res != 0 || dbInfo == null)
            {
                throw new IOException($"无法按符号名定位 DB “{dbSymbolName}”：{TranslateError(res, IsTls)}");
            }
            dbNumber = (int)dbInfo.db_number;
        }

        bool isOptimized = DetectIsOptimized(varList);
        var result = new SymbolicDbReadResult
        {
            DbNumber = dbNumber,
            DbSymbolName = dbInfo.db_name ?? $"DB{dbNumber}",
            IsOptimized = isOptimized
        };

        var readableIndices = new List<int>();
        var addresses = new List<ItemAddress>();

        foreach (var v in varList)
        {
            ct.ThrowIfCancellationRequested();
            string normalizedPath = NormalizePath(dbNumber, v.Name);
            string typeName = GetFriendlyTypeName(v.Softdatatype);
            string offsetText = FormatOffsetDisplay(isOptimized, v);
            uint? nonOptByte = isOptimized ? null : v.NonOptAddress;
            byte? nonOptBit = isOptimized ? null : (byte)v.NonOptBitoffset;

            if (!IsSupportedSoftdatatype(v.Softdatatype))
            {
                result.Tags.Add(new SymbolicOnlineTag
                {
                    DbNumber = dbNumber,
                    DbSymbolName = result.DbSymbolName,
                    Path = normalizedPath,
                    AccessSequence = v.AccessSequence,
                    TypeName = typeName,
                    DatatypeId = 0,
                    SoftdatatypeId = (int)v.Softdatatype,
                    OffsetDisplay = offsetText,
                    NonOptByteOffset = nonOptByte,
                    NonOptBitOffset = nonOptBit,
                    ValueText = "<跳过>",
                    RawBase64 = string.Empty,
                    IsSupported = false,
                    SkipReason = $"硬件/指针/系统类型 ({typeName})，安全跳过"
                });
                continue;
            }

            int idx = result.Tags.Count;
            result.Tags.Add(new SymbolicOnlineTag
            {
                DbNumber = dbNumber,
                DbSymbolName = result.DbSymbolName,
                Path = normalizedPath,
                AccessSequence = v.AccessSequence,
                TypeName = typeName,
                DatatypeId = 0,
                SoftdatatypeId = (int)v.Softdatatype,
                OffsetDisplay = offsetText,
                NonOptByteOffset = nonOptByte,
                NonOptBitOffset = nonOptBit,
                IsSupported = true
            });
            readableIndices.Add(idx);
            addresses.Add(new ItemAddress(v.AccessSequence));
        }

        if (addresses.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            int readRes = _conn.ReadValues(addresses, out var values, out var errors);
            if (readRes != 0)
            {
                throw new IOException($"读取 DB{dbNumber} 变量值失败：{TranslateError(readRes, IsTls)}");
            }

            for (int i = 0; i < readableIndices.Count; i++)
            {
                var tag = result.Tags[readableIndices[i]];
                ulong err = i < errors.Count ? errors[i] : 0xffffffffffffffff;
                object? valObj = i < values.Count ? values[i] : null;

                if (err != 0 || valObj is not PValue pval)
                {
                    tag.IsSupported = false;
                    tag.ValueText = "<不可读>";
                    tag.SkipReason = err != 0
                        ? $"PLC 拒绝读取该成员 (错误码 0x{err:X})"
                        : "未返回有效值对象，安全跳过";
                    continue;
                }

                try
                {
                    using var ms = new MemoryStream();
                    pval.Serialize(ms);
                    byte[] raw = ms.ToArray();
                    tag.RawBase64 = Convert.ToBase64String(raw);
                    tag.DatatypeId = raw.Length >= 2 ? raw[1] : 0;
                    tag.ValueText = FormatPValueText(pval, (uint)tag.SoftdatatypeId, tag.Path, tag.AccessSequence);
                }
                catch (Exception ex)
                {
                    tag.IsSupported = false;
                    tag.ValueText = "<解析跳过>";
                    tag.SkipReason = $"序列化跳过：{ex.Message}";
                }
            }
        }

        return result;
    }

    public async Task<SymbolicBatchWriteResult> WriteBatchAsync(IReadOnlyList<SymbolicWriteEntry> entries, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() => WriteBatchInternal(entries, ct), ct);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private SymbolicBatchWriteResult WriteBatchInternal(IReadOnlyList<SymbolicWriteEntry> entries, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var addresses = new List<ItemAddress>(entries.Count);
        var pvalues = new List<PValue>(entries.Count);

        foreach (var e in entries)
        {
            addresses.Add(new ItemAddress(e.AccessSequence));
            pvalues.Add(DeserializePValue(e.RawBase64));
        }

        int res = _conn.WriteValuesSingleBatch(addresses, pvalues, out var errors, out ulong retVal);
        if (res != 0)
        {
            return new SymbolicBatchWriteResult
            {
                BatchRejected = true,
                ReturnValue = retVal,
                ErrorMessage = TranslateError(res),
                ItemErrors = errors
            };
        }

        // If PLC returned a non-zero global returnValue without pinpointing every failing item,
        // mark BatchRejected so the binary-split fallback isolates the offending tag(s).
        bool anyItemErr = false;
        foreach (var err in errors)
        {
            if (err != 0)
            {
                anyItemErr = true;
                break;
            }
        }

        return new SymbolicBatchWriteResult
        {
            BatchRejected = retVal != 0 && !anyItemErr,
            ReturnValue = retVal,
            ErrorMessage = retVal != 0 ? $"PLC 写入返回错误码 0x{retVal:X}" : string.Empty,
            ItemErrors = errors
        };
    }

    public static PValue DeserializePValue(string rawBase64)
    {
        byte[] bytes = Convert.FromBase64String(rawBase64);
        using var ms = new MemoryStream(bytes);
        var pval = PValue.Deserialize(ms);
        if (pval == null)
        {
            throw new InvalidDataException("无法反序列化强类型 PValue 数据。");
        }
        return pval;
    }

    public static bool IsSupportedSoftdatatype(uint softdatatype) => SupportedSoftdatatypes.Contains(softdatatype);

    public static string GetFriendlyTypeName(uint softdatatype)
    {
        if (softdatatype == Softdatatype.S7COMMP_SOFTDATATYPE_BBOOL)
            return "Bool";
        return Softdatatype.Types.TryGetValue(softdatatype, out var name) ? name : $"Type_{softdatatype}";
    }

    public static string NormalizePath(int dbNumber, string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return $"DB{dbNumber}";

        int dotIdx = rawName.IndexOf('.');
        if (dotIdx > 0)
        {
            return $"DB{dbNumber}{rawName.Substring(dotIdx)}";
        }
        return $"DB{dbNumber}.{rawName}";
    }

    private static bool DetectIsOptimized(List<VarInfo> vars)
    {
        foreach (var v in vars)
        {
            if (v.OptAddress != v.NonOptAddress || v.Softdatatype == Softdatatype.S7COMMP_SOFTDATATYPE_BBOOL)
            {
                return true;
            }
        }
        return false;
    }

    public static string FormatOffsetDisplay(bool isOptimized, VarInfo v)
    {
        if (isOptimized)
        {
            return "优化块";
        }
        return FormatNonOptOffset(v.Softdatatype, v.NonOptAddress, (uint)Math.Max(0, v.NonOptBitoffset));
    }

    public static string FormatNonOptOffset(uint softdatatype, uint byteOffset, uint bitOffset)
    {
        return softdatatype switch
        {
            Softdatatype.S7COMMP_SOFTDATATYPE_BOOL or Softdatatype.S7COMMP_SOFTDATATYPE_BBOOL =>
                $"DBX{byteOffset}.{bitOffset}",
            Softdatatype.S7COMMP_SOFTDATATYPE_BYTE or Softdatatype.S7COMMP_SOFTDATATYPE_CHAR
                or Softdatatype.S7COMMP_SOFTDATATYPE_SINT or Softdatatype.S7COMMP_SOFTDATATYPE_USINT =>
                $"DBB{byteOffset}",
            Softdatatype.S7COMMP_SOFTDATATYPE_INT or Softdatatype.S7COMMP_SOFTDATATYPE_UINT
                or Softdatatype.S7COMMP_SOFTDATATYPE_WORD or Softdatatype.S7COMMP_SOFTDATATYPE_DATE
                or Softdatatype.S7COMMP_SOFTDATATYPE_S5TIME or Softdatatype.S7COMMP_SOFTDATATYPE_WCHAR =>
                $"DBW{byteOffset}",
            Softdatatype.S7COMMP_SOFTDATATYPE_DINT or Softdatatype.S7COMMP_SOFTDATATYPE_UDINT
                or Softdatatype.S7COMMP_SOFTDATATYPE_DWORD or Softdatatype.S7COMMP_SOFTDATATYPE_REAL
                or Softdatatype.S7COMMP_SOFTDATATYPE_TIME or Softdatatype.S7COMMP_SOFTDATATYPE_TIMEOFDAY =>
                $"DBD{byteOffset}",
            _ => $"+{byteOffset}"
        };
    }

    private static string FormatPValueText(PValue pval, uint softdatatype, string path, string accessSeq)
    {
        try
        {
            var plcTag = PlcTags.TagFactory(path, new ItemAddress(accessSeq), softdatatype, Is1Dim: false);
            if (plcTag != null)
            {
                plcTag.ProcessReadResult(pval, 0);
                if (plcTag.Quality == PlcTagQC.TAG_QUALITY_GOOD)
                {
                    return FormatPlcTagValue(plcTag);
                }
            }
        }
        catch
        {
            // Fall through to direct PValue formatting
        }

        return pval switch
        {
            ValueBool b => b.GetValue() ? "TRUE" : "FALSE",
            ValueByte by => $"16#{by.GetValue():X2}",
            ValueUSInt u8 => u8.GetValue().ToString(CultureInfo.InvariantCulture),
            ValueSInt i8 => i8.GetValue().ToString(CultureInfo.InvariantCulture),
            ValueInt i16 => i16.GetValue().ToString(CultureInfo.InvariantCulture),
            ValueUInt u16 => u16.GetValue().ToString(CultureInfo.InvariantCulture),
            ValueWord w => $"16#{w.GetValue():X4}",
            ValueDInt i32 => i32.GetValue().ToString(CultureInfo.InvariantCulture),
            ValueUDInt u32 => u32.GetValue().ToString(CultureInfo.InvariantCulture),
            ValueDWord dw => $"16#{dw.GetValue():X8}",
            ValueLInt i64 => i64.GetValue().ToString(CultureInfo.InvariantCulture),
            ValueULInt u64 => u64.GetValue().ToString(CultureInfo.InvariantCulture),
            ValueLWord lw => $"16#{lw.GetValue():X16}",
            ValueReal f => f.GetValue().ToString("G9", CultureInfo.InvariantCulture),
            ValueLReal d => d.GetValue().ToString("G17", CultureInfo.InvariantCulture),
            ValueWString ws => ws.GetValue() ?? string.Empty,
            ValueUSIntArray arr when softdatatype == Softdatatype.S7COMMP_SOFTDATATYPE_STRING =>
                DecodeS7String(arr.GetValue()),
            ValueTimespan ts => $"{ts.GetValue()} ns",
            ValueTimestamp tm => tm.GetValue().ToString(CultureInfo.InvariantCulture),
            _ => pval.ToString() ?? string.Empty
        };
    }

    private static string FormatPlcTagValue(PlcTag tag) => tag switch
    {
        PlcTagBool t => t.Value ? "TRUE" : "FALSE",
        PlcTagByte t => $"16#{t.Value:X2} ({t.Value})",
        PlcTagChar t => $"'{t.Value}'",
        PlcTagWChar t => $"'{t.Value}'",
        PlcTagSInt t => t.Value.ToString(CultureInfo.InvariantCulture),
        PlcTagUSInt t => t.Value.ToString(CultureInfo.InvariantCulture),
        PlcTagInt t => t.Value.ToString(CultureInfo.InvariantCulture),
        PlcTagUInt t => t.Value.ToString(CultureInfo.InvariantCulture),
        PlcTagDInt t => t.Value.ToString(CultureInfo.InvariantCulture),
        PlcTagUDInt t => t.Value.ToString(CultureInfo.InvariantCulture),
        PlcTagLInt t => t.Value.ToString(CultureInfo.InvariantCulture),
        PlcTagULInt t => t.Value.ToString(CultureInfo.InvariantCulture),
        PlcTagWord t => $"16#{t.Value:X4}",
        PlcTagDWord t => $"16#{t.Value:X8}",
        PlcTagLWord t => $"16#{t.Value:X16}",
        PlcTagReal t => t.Value.ToString("G9", CultureInfo.InvariantCulture),
        PlcTagLReal t => t.Value.ToString("G17", CultureInfo.InvariantCulture),
        PlcTagTime t => $"T#{t.Value}ms",
        PlcTagLTime t => $"LT#{t.Value}ns",
        PlcTagDate t => t.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        PlcTagTimeOfDay t => t.Value.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture),
        PlcTagDTL t => t.Value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        PlcTagString t => t.Value ?? string.Empty,
        PlcTagWString t => t.Value ?? string.Empty,
        _ => tag.ToString() ?? string.Empty
    };

    private static string DecodeS7String(byte[]? raw)
    {
        if (raw == null || raw.Length < 2) return string.Empty;
        int len = Math.Min(raw[1], raw.Length - 2);
        return Encoding.Latin1.GetString(raw, 2, len);
    }

    private static string FormatCpuInfo(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "S7-1200/1500";
        // e.g., "1;6ES7 515-2AM02-0AB0;V2.9" -> "6ES7 515-2AM02-0AB0 (V2.9)"
        var parts = raw.Split(';');
        if (parts.Length >= 3)
        {
            return $"{parts[1].Trim()} ({parts[2].Trim()})";
        }
        return raw.Trim();
    }

    public static string TranslateError(int err, bool isTls = true) => err switch
    {
        0 => "OK",
        S7Consts.errTCPConnectionTimeout => "TCP 连接超时 (端口 102 无响应)",
        S7Consts.errTCPConnectionFailed => "TCP 连接失败 (请检查 IP、网段或防火墙)",
        S7Consts.errTCPDataReceive => "接收 PLC 数据超时或连接被重置",
        S7Consts.errIsoConnect => "ISO-on-TCP 握手被拒绝",
        S7Consts.errIsoInvalidPDU => isTls
            ? "收到无效的 S7CommPlus TLS 协议帧 (目标 PLC 可能为老固件，将尝试非TLS通道)"
            : "收到无效的 S7CommPlus 非TLS 协议帧 (目标设备可能不支持 S7CommPlus)",
        S7Consts.errOpenSSL => "TLS 1.3 安全握手失败",
        S7Consts.errCliAccessDenied or S7Consts.errCliInvalidPassword or S7Consts.errCliNeedPassword => isTls
            ? "PLC 访问权限被拒绝：请检查“高级设置”中的用户名或 CPU 访问密码"
            : "老固件 PLC 启用了访问保护密码：无TLS模式不支持旧加密登录，请改用 OPC UA 或升级固件至 V2.9+",
        S7Consts.errCliFirmwareNotSupported => "目标 PLC 固件版本不支持 S7CommPlus TLS 安全会话 (可切换非TLS老固件档或 OPC UA)",
        S7Consts.errCliDeviceNotSupported => "目标设备类型不支持 S7CommPlus 协议",
        S7Consts.errCliItemNotAvailable => "目标 DB 块不存在或仅位于装载存储器中",
        _ => $"{S7Client.ErrorText(err)} (0x{err:X})"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _conn.Disconnect(); } catch { }
        _ioLock.Dispose();
    }
}
