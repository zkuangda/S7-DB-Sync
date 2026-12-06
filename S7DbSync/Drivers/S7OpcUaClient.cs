using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using OpcApplicationConfiguration = Opc.Ua.ApplicationConfiguration;

namespace S7DbSync.Drivers;

/// <summary>
/// Lossless strong-typed codec for OPC UA scalar and 1D-array values stored inside BackupItemRecord.RawBase64.
/// Ensures strict type matching during symbolic diffing and exact CLR type restoration on write-back.
/// </summary>
public static class OpcUaValueCodec
{
    public const int ArraySoftdatatypeBase = 1000;

    private sealed class PayloadEnvelope
    {
        public string Fmt { get; set; } = "OPCUA_V1";
        public int BuiltInType { get; set; }
        public bool IsArray { get; set; }
        public string? ScalarText { get; set; }
        public List<string>? ArrayItems { get; set; }
        public string? BytesBase64 { get; set; }
    }

    public static bool TryEncode(
        Variant variant,
        out int softdatatypeId,
        out int datatypeId,
        out string typeName,
        out string valueText,
        out string rawBase64,
        out string skipReason)
    {
        softdatatypeId = 0;
        datatypeId = 0;
        typeName = "Unknown";
        valueText = string.Empty;
        rawBase64 = string.Empty;
        skipReason = string.Empty;

        object? val = variant.Value;
        if (val == null)
        {
            skipReason = "OPC UA 节点值为空 (Null)，安全跳过";
            return false;
        }

        BuiltInType bt = variant.TypeInfo?.BuiltInType ?? InferBuiltInType(val);
        int valueRank = variant.TypeInfo?.ValueRank ?? (val is Array && val is not byte[] ? 1 : -1);

        // ByteString is represented as byte[] in OPC UA .NET stack
        if (bt == BuiltInType.ByteString && val is byte[] bs)
        {
            softdatatypeId = 2; // Byte
            datatypeId = (int)BuiltInType.ByteString;
            typeName = $"Byte[{bs.Length}]";
            valueText = FormatByteString(bs);
            var env = new PayloadEnvelope
            {
                BuiltInType = (int)BuiltInType.ByteString,
                IsArray = false,
                BytesBase64 = Convert.ToBase64String(bs)
            };
            rawBase64 = SerializeEnvelope(env);
            return true;
        }

        if (!IsSupportedPrimitive(bt))
        {
            typeName = bt.ToString();
            skipReason = $"OPC UA 复合/系统类型 ({bt})，安全跳过";
            return false;
        }

        if (valueRank == ValueRanks.Scalar || (val is not Array))
        {
            softdatatypeId = MapBuiltInToSoftdatatype(bt);
            datatypeId = (int)bt;
            typeName = GetFriendlyTypeName(bt);
            string canonical = FormatCanonicalScalar(bt, val);
            valueText = FormatDisplayScalar(bt, val);
            var env = new PayloadEnvelope
            {
                BuiltInType = (int)bt,
                IsArray = false,
                ScalarText = canonical
            };
            rawBase64 = SerializeEnvelope(env);
            return true;
        }

        if (valueRank == ValueRanks.OneDimension && val is Array arr && arr.Rank == 1)
        {
            softdatatypeId = ArraySoftdatatypeBase + (int)bt;
            datatypeId = (int)bt;
            typeName = $"{GetFriendlyTypeName(bt)}[{arr.Length}]";
            var items = new List<string>(arr.Length);
            var dispItems = new List<string>(Math.Min(arr.Length, 8));
            for (int i = 0; i < arr.Length; i++)
            {
                object? elem = arr.GetValue(i);
                items.Add(FormatCanonicalScalar(bt, elem));
                if (i < 8)
                {
                    dispItems.Add(FormatDisplayScalar(bt, elem));
                }
            }
            valueText = arr.Length <= 8
                ? $"[{string.Join(", ", dispItems)}]"
                : $"[{string.Join(", ", dispItems)}, ... ({arr.Length}项)]";
            var env = new PayloadEnvelope
            {
                BuiltInType = (int)bt,
                IsArray = true,
                ArrayItems = items
            };
            rawBase64 = SerializeEnvelope(env);
            return true;
        }

        typeName = $"{GetFriendlyTypeName(bt)}[多维]";
        skipReason = $"暂不支持多维数组 ({typeName})，安全跳过";
        return false;
    }

    public static object DecodeToClrValue(string rawBase64)
    {
        byte[] jsonBytes = Convert.FromBase64String(rawBase64);
        var env = JsonSerializer.Deserialize<PayloadEnvelope>(jsonBytes)
            ?? throw new InvalidDataException("无法反序列化 OPC UA 强类型载荷。");

        if (!string.Equals(env.Fmt, "OPCUA_V1", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"不支持的 OPC UA 载荷格式：{env.Fmt}");
        }

        var bt = (BuiltInType)env.BuiltInType;
        if (bt == BuiltInType.ByteString)
        {
            return Convert.FromBase64String(env.BytesBase64 ?? string.Empty);
        }

        if (!env.IsArray)
        {
            return ParseCanonicalScalar(bt, env.ScalarText ?? string.Empty);
        }

        var list = env.ArrayItems ?? new List<string>();
        return bt switch
        {
            BuiltInType.Boolean => list.Select(s => (bool)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.SByte => list.Select(s => (sbyte)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.Byte => list.Select(s => (byte)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.Int16 => list.Select(s => (short)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.UInt16 => list.Select(s => (ushort)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.Int32 => list.Select(s => (int)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.UInt32 => list.Select(s => (uint)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.Int64 => list.Select(s => (long)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.UInt64 => list.Select(s => (ulong)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.Float => list.Select(s => (float)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.Double => list.Select(s => (double)ParseCanonicalScalar(bt, s)).ToArray(),
            BuiltInType.String => list.ToArray(),
            BuiltInType.DateTime => list.Select(s => (DateTime)ParseCanonicalScalar(bt, s)).ToArray(),
            _ => throw new NotSupportedException($"不支持解码 OPC UA 数组类型：{bt}")
        };
    }

    public static bool IsSupportedPrimitive(BuiltInType bt) => bt is
        BuiltInType.Boolean or
        BuiltInType.SByte or
        BuiltInType.Byte or
        BuiltInType.Int16 or
        BuiltInType.UInt16 or
        BuiltInType.Int32 or
        BuiltInType.UInt32 or
        BuiltInType.Int64 or
        BuiltInType.UInt64 or
        BuiltInType.Float or
        BuiltInType.Double or
        BuiltInType.String or
        BuiltInType.DateTime;

    public static int MapBuiltInToSoftdatatype(BuiltInType bt) => bt switch
    {
        BuiltInType.Boolean => 1,   // BOOL
        BuiltInType.SByte => 5,     // SINT
        BuiltInType.Byte => 6,      // USINT / BYTE
        BuiltInType.Int16 => 7,     // INT
        BuiltInType.UInt16 => 8,    // UINT / WORD
        BuiltInType.Int32 => 9,     // DINT
        BuiltInType.UInt32 => 10,   // UDINT / DWORD
        BuiltInType.Int64 => 11,    // LINT
        BuiltInType.UInt64 => 12,   // ULINT / LWORD
        BuiltInType.Float => 13,    // REAL
        BuiltInType.Double => 14,   // LREAL
        BuiltInType.String => 19,   // STRING / WSTRING
        BuiltInType.DateTime => 26, // DTL / DateTime
        _ => 900 + (int)bt
    };

    public static string GetFriendlyTypeName(BuiltInType bt) => bt switch
    {
        BuiltInType.Boolean => "Bool",
        BuiltInType.SByte => "SInt",
        BuiltInType.Byte => "Byte/USInt",
        BuiltInType.Int16 => "Int",
        BuiltInType.UInt16 => "UInt/Word",
        BuiltInType.Int32 => "DInt",
        BuiltInType.UInt32 => "UDInt/DWord",
        BuiltInType.Int64 => "LInt",
        BuiltInType.UInt64 => "ULInt/LWord",
        BuiltInType.Float => "Real",
        BuiltInType.Double => "LReal",
        BuiltInType.String => "String",
        BuiltInType.DateTime => "DateTime/DTL",
        BuiltInType.ByteString => "ByteString",
        _ => bt.ToString()
    };

    private static BuiltInType InferBuiltInType(object val) => val switch
    {
        bool or bool[] => BuiltInType.Boolean,
        sbyte or sbyte[] => BuiltInType.SByte,
        byte => BuiltInType.Byte,
        byte[] => BuiltInType.ByteString,
        short or short[] => BuiltInType.Int16,
        ushort or ushort[] => BuiltInType.UInt16,
        int or int[] => BuiltInType.Int32,
        uint or uint[] => BuiltInType.UInt32,
        long or long[] => BuiltInType.Int64,
        ulong or ulong[] => BuiltInType.UInt64,
        float or float[] => BuiltInType.Float,
        double or double[] => BuiltInType.Double,
        string or string[] => BuiltInType.String,
        DateTime or DateTime[] => BuiltInType.DateTime,
        _ => BuiltInType.Null
    };

    private static string FormatCanonicalScalar(BuiltInType bt, object? val) => bt switch
    {
        BuiltInType.Boolean => Convert.ToBoolean(val, CultureInfo.InvariantCulture) ? "1" : "0",
        BuiltInType.SByte => Convert.ToSByte(val, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        BuiltInType.Byte => Convert.ToByte(val, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        BuiltInType.Int16 => Convert.ToInt16(val, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        BuiltInType.UInt16 => Convert.ToUInt16(val, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        BuiltInType.Int32 => Convert.ToInt32(val, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        BuiltInType.UInt32 => Convert.ToUInt32(val, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        BuiltInType.Int64 => Convert.ToInt64(val, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        BuiltInType.UInt64 => Convert.ToUInt64(val, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        BuiltInType.Float => BitConverter.SingleToInt32Bits(Convert.ToSingle(val, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture),
        BuiltInType.Double => BitConverter.DoubleToInt64Bits(Convert.ToDouble(val, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture),
        BuiltInType.String => Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty,
        BuiltInType.DateTime => ((DateTime)(val ?? DateTime.MinValue)).ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static object ParseCanonicalScalar(BuiltInType bt, string s) => bt switch
    {
        BuiltInType.Boolean => s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase),
        BuiltInType.SByte => sbyte.Parse(s, CultureInfo.InvariantCulture),
        BuiltInType.Byte => byte.Parse(s, CultureInfo.InvariantCulture),
        BuiltInType.Int16 => short.Parse(s, CultureInfo.InvariantCulture),
        BuiltInType.UInt16 => ushort.Parse(s, CultureInfo.InvariantCulture),
        BuiltInType.Int32 => int.Parse(s, CultureInfo.InvariantCulture),
        BuiltInType.UInt32 => uint.Parse(s, CultureInfo.InvariantCulture),
        BuiltInType.Int64 => long.Parse(s, CultureInfo.InvariantCulture),
        BuiltInType.UInt64 => ulong.Parse(s, CultureInfo.InvariantCulture),
        BuiltInType.Float => BitConverter.Int32BitsToSingle(int.Parse(s, CultureInfo.InvariantCulture)),
        BuiltInType.Double => BitConverter.Int64BitsToDouble(long.Parse(s, CultureInfo.InvariantCulture)),
        BuiltInType.String => s,
        BuiltInType.DateTime => new DateTime(long.Parse(s, CultureInfo.InvariantCulture), DateTimeKind.Utc),
        _ => s
    };

    private static string FormatDisplayScalar(BuiltInType bt, object? val) => bt switch
    {
        BuiltInType.Boolean => Convert.ToBoolean(val, CultureInfo.InvariantCulture) ? "TRUE" : "FALSE",
        BuiltInType.Byte => $"16#{Convert.ToByte(val, CultureInfo.InvariantCulture):X2} ({Convert.ToByte(val, CultureInfo.InvariantCulture)})",
        BuiltInType.Float => Convert.ToSingle(val, CultureInfo.InvariantCulture).ToString("G9", CultureInfo.InvariantCulture),
        BuiltInType.Double => Convert.ToDouble(val, CultureInfo.InvariantCulture).ToString("G17", CultureInfo.InvariantCulture),
        BuiltInType.DateTime => ((DateTime)(val ?? DateTime.MinValue)).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        _ => Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static string FormatByteString(byte[] bs)
    {
        if (bs.Length == 0) return "[]";
        int preview = Math.Min(bs.Length, 12);
        string hex = string.Join(" ", bs.Take(preview).Select(b => b.ToString("X2")));
        return bs.Length <= preview ? $"[{hex}]" : $"[{hex} ... ({bs.Length}B)]";
    }

    private static string SerializeEnvelope(PayloadEnvelope env)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(env);
        return Convert.ToBase64String(utf8);
    }
}

/// <summary>
/// Official Siemens S7-1200 / S7-1500 OPC UA Symbolic Client:
/// - Does NOT require PUT/GET enabled; supports both Optimized and Non-Optimized DBs across firmware versions
/// - Automatic security policy negotiation (None / Basic256Sha256 SignAndEncrypt) + Anonymous / Username-Password auth
/// - Auto-discovers Siemens DataBlocksGlobal, DataBlocksInstance, and User-Defined Server Interfaces
/// - Supports reading by DB symbolic name ("RecipeDB"), DB number ("DB100"), or direct NodeId
/// - Participates in full 6-defense pipeline (CRC32, device fingerprint, diff, dry-run, PreWrite, binary-split write, read-back)
/// </summary>
public sealed class S7OpcUaClient : IS7SymbolicClient
{
    private const int MaxBrowseDepth = 16;
    private const int ReadChunkSize = 100;
    private const int WriteChunkLimit = 100;

    private static readonly Regex DbNumberRegex = new(@"^DB_?(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> IgnoredRootFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Server", "Aliases", "Locations", "NetworkSet", "DeviceTopology"
    };

    private readonly Session _session;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private List<DbBlockDescriptor>? _cachedCatalog;
    private bool _disposed;

    public string Ip { get; }
    public int Port { get; }
    public string EndpointUrl { get; }
    public string SecuritySummary { get; }
    public string ProtocolKey => "OpcUa";
    public string CpuInfo { get; private set; }
    public string CpuSerial { get; private set; }
    public bool IsTls => !string.Equals(SecuritySummary, "None", StringComparison.OrdinalIgnoreCase);
    public int MaxTagsPerWrite => WriteChunkLimit;

    private S7OpcUaClient(
        string ip,
        int port,
        string endpointUrl,
        string securitySummary,
        Session session,
        string cpuInfo,
        string cpuSerial)
    {
        Ip = ip;
        Port = port;
        EndpointUrl = endpointUrl;
        SecuritySummary = securitySummary;
        _session = session;
        CpuInfo = cpuInfo;
        CpuSerial = cpuSerial;
    }

    public static string NormalizeEndpointUrl(string ipOrUrl, int port, out string host, out int resolvedPort)
    {
        string trimmed = (ipOrUrl ?? string.Empty).Trim();
        resolvedPort = port > 0 ? port : 4840;

        if (trimmed.StartsWith("opc.tcp://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            {
                host = uri.Host;
                resolvedPort = uri.Port > 0 ? uri.Port : resolvedPort;
                return trimmed;
            }
        }

        // Allow "192.168.0.1:4840"
        int colonIdx = trimmed.LastIndexOf(':');
        if (colonIdx > 0 && int.TryParse(trimmed[(colonIdx + 1)..], out int inlinePort) && inlinePort is > 0 and <= 65535)
        {
            host = trimmed[..colonIdx];
            resolvedPort = inlinePort;
        }
        else
        {
            host = trimmed;
        }

        return $"opc.tcp://{host}:{resolvedPort}";
    }

    public static async Task<(S7OpcUaClient? Client, string ErrorMessage)> ConnectAsync(
        string ipOrUrl,
        int port,
        string username,
        string password,
        string securityPolicy,
        int timeoutMs,
        CancellationToken ct = default)
    {
        string endpointUrl = NormalizeEndpointUrl(ipOrUrl, port, out string host, out int resolvedPort);
        int effectiveTimeout = Math.Max(timeoutMs, 1500);

        // Fast TCP reachability check so Auto Probe does not stall when port 4840 is closed
        try
        {
            using var tcp = new TcpClient();
            using var tcpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tcpCts.CancelAfter(Math.Min(effectiveTimeout, 2000));
            await tcp.ConnectAsync(host, resolvedPort, tcpCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, $"OPC UA 端口 {host}:{resolvedPort} TCP 连接超时 ({Math.Min(effectiveTimeout, 2000)}ms)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, $"OPC UA 端口 {host}:{resolvedPort} 不可达：{ex.Message}");
        }

        try
        {
            var appConfig = await BuildApplicationConfigurationAsync(effectiveTimeout).ConfigureAwait(false);

            string policy = (securityPolicy ?? "Auto").Trim();
            bool hasCreds = !string.IsNullOrWhiteSpace(username);

            EndpointDescription selectedEndpoint = SelectBestEndpoint(appConfig, endpointUrl, policy, hasCreds, effectiveTimeout);
            var endpointConfig = EndpointConfiguration.Create(appConfig);
            var configuredEndpoint = new ConfiguredEndpoint(null, selectedEndpoint, endpointConfig);

            IUserIdentity identity = hasCreds
                ? new UserIdentity(username.Trim(), password ?? string.Empty)
                : new UserIdentity(new AnonymousIdentityToken());

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(Math.Max(effectiveTimeout * 2, 6000));

            Session session = await Session.Create(
                appConfig,
                configuredEndpoint,
                updateBeforeConnect: false,
                checkDomain: false,
                sessionName: "S7-DB-Sync",
                sessionTimeout: 60000,
                identity: identity,
                preferredLocales: null,
                ct: connectCts.Token).ConfigureAwait(false);

            string secMode = selectedEndpoint.SecurityMode == MessageSecurityMode.None
                ? "None"
                : $"{ShortPolicyName(selectedEndpoint.SecurityPolicyUri)}/{selectedEndpoint.SecurityMode}";

            var (cpuInfo, cpuSerial) = await ReadPlcIdentityAsync(session, connectCts.Token).ConfigureAwait(false);

            return (new S7OpcUaClient(host, resolvedPort, endpointUrl, secMode, session, cpuInfo, cpuSerial), string.Empty);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, $"OPC UA 会话握手超时 ({endpointUrl})");
        }
        catch (ServiceResultException srex)
        {
            return (null, TranslateOpcUaException(srex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, $"OPC UA 连接失败 ({endpointUrl})：{ex.Message}");
        }
    }

    private static async Task<OpcApplicationConfiguration> BuildApplicationConfigurationAsync(int timeoutMs)
    {
        string certRoot = Path.Combine(AppContext.BaseDirectory, "OpcUaCerts");
        Directory.CreateDirectory(certRoot);

        var config = new OpcApplicationConfiguration
        {
            ApplicationName = "S7-DB-Sync",
            ApplicationUri = Utils.Format("urn:{0}:S7DbSync:OpcUaClient", Environment.MachineName),
            ProductUri = "urn:S7DbSync:OpcUaClient",
            ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(certRoot, "own"),
                    SubjectName = "CN=S7-DB-Sync, O=S7DbSync"
                },
                TrustedIssuerCertificates = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(certRoot, "issuers")
                },
                TrustedPeerCertificates = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(certRoot, "trusted")
                },
                RejectedCertificateStore = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(certRoot, "rejected")
                },
                AutoAcceptUntrustedCertificates = true,
                AddAppCertToTrustedStore = true,
                RejectSHA1SignedCertificates = false,
                MinimumCertificateKeySize = 1024
            },
            TransportConfigurations = new TransportConfigurationCollection(),
            TransportQuotas = new TransportQuotas
            {
                OperationTimeout = Math.Max(timeoutMs * 3, 15000),
                MaxStringLength = 1048576,
                MaxByteStringLength = 4194304,
                MaxArrayLength = 65535,
                MaxMessageSize = 8388608
            },
            ClientConfiguration = new ClientConfiguration
            {
                DefaultSessionTimeout = 60000,
                MinSubscriptionLifetime = 10000
            },
            DisableHiResClock = false
        };

        await config.Validate(ApplicationType.Client).ConfigureAwait(false);
        config.CertificateValidator.CertificateValidation += (_, e) =>
        {
            // Local OT PLC servers typically use self-signed TIA Portal certificates
            e.Accept = true;
        };

        var appInstance = new ApplicationInstance
        {
            ApplicationName = config.ApplicationName,
            ApplicationType = ApplicationType.Client,
            ApplicationConfiguration = config
        };

        try
        {
            await appInstance.CheckApplicationInstanceCertificate(
                silent: true,
                minimumKeySize: 2048).ConfigureAwait(false);
        }
        catch
        {
            // Continue even if certificate generation fails (SecurityPolicy.None still works)
        }

        return config;
    }

    private static EndpointDescription SelectBestEndpoint(
        OpcApplicationConfiguration appConfig,
        string endpointUrl,
        string policyPref,
        bool hasCredentials,
        int discoveryTimeoutMs)
    {
        if (string.Equals(policyPref, "None", StringComparison.OrdinalIgnoreCase))
        {
            return CoreClientUtils.SelectEndpoint(appConfig, endpointUrl, useSecurity: false, discoveryTimeoutMs);
        }

        if (string.Equals(policyPref, "SignAndEncrypt", StringComparison.OrdinalIgnoreCase))
        {
            return CoreClientUtils.SelectEndpoint(appConfig, endpointUrl, useSecurity: true, discoveryTimeoutMs);
        }

        // Auto mode: prefer encrypted channel when username/password provided, else prefer None first
        bool firstTrySecurity = hasCredentials;
        try
        {
            return CoreClientUtils.SelectEndpoint(appConfig, endpointUrl, useSecurity: firstTrySecurity, discoveryTimeoutMs);
        }
        catch
        {
            return CoreClientUtils.SelectEndpoint(appConfig, endpointUrl, useSecurity: !firstTrySecurity, discoveryTimeoutMs);
        }
    }

    private static async Task<(string CpuInfo, string CpuSerial)> ReadPlcIdentityAsync(Session session, CancellationToken ct)
    {
        string cpuInfo = "OPC UA PLC";
        string cpuSerial = string.Empty;

        try
        {
            var nodesToRead = new ReadValueIdCollection
            {
                new() { NodeId = VariableIds.Server_ServerStatus_BuildInfo, AttributeId = Attributes.Value }
            };
            var response = await session.ReadAsync(
                null, 0, TimestampsToReturn.Neither, nodesToRead, ct).ConfigureAwait(false);

            if (response.Results.Count > 0 && StatusCode.IsGood(response.Results[0].StatusCode) &&
                response.Results[0].Value is ExtensionObject eo && eo.Body is BuildInfo bi)
            {
                string prod = bi.ProductName ?? string.Empty;
                string ver = bi.SoftwareVersion ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(prod))
                {
                    cpuInfo = string.IsNullOrWhiteSpace(ver) ? prod.Trim() : $"{prod.Trim()} ({ver.Trim()})";
                }
            }
        }
        catch
        {
            // Non-fatal
        }

        // Try reading Siemens CPU DeviceSet / PLC attributes (OrderNumber / SerialNumber / FirmwareRevision)
        try
        {
            var rootRefs = BrowseChildren(session, ObjectIds.ObjectsFolder, NodeClass.Object);
            foreach (var r in rootRefs)
            {
                string bname = r.BrowseName?.Name ?? string.Empty;
                if (IgnoredRootFolders.Contains(bname)) continue;

                var nid = ExpandedNodeId.ToNodeId(r.NodeId, session.NamespaceUris);
                if (nid == null) continue;

                var props = BrowseChildren(session, nid, NodeClass.Variable);
                string? orderNo = null;
                string? fw = null;
                foreach (var p in props)
                {
                    string pname = p.BrowseName?.Name ?? string.Empty;
                    var pnid = ExpandedNodeId.ToNodeId(p.NodeId, session.NamespaceUris);
                    if (pnid == null) continue;

                    if (pname.Contains("SerialNumber", StringComparison.OrdinalIgnoreCase))
                    {
                        var dv = await session.ReadValueAsync(pnid, ct).ConfigureAwait(false);
                        if (dv?.Value != null) cpuSerial = dv.Value.ToString()?.Trim() ?? string.Empty;
                    }
                    else if (pname.Contains("OrderNumber", StringComparison.OrdinalIgnoreCase) ||
                             pname.Equals("Model", StringComparison.OrdinalIgnoreCase))
                    {
                        var dv = await session.ReadValueAsync(pnid, ct).ConfigureAwait(false);
                        if (dv?.Value != null) orderNo = dv.Value.ToString()?.Trim();
                    }
                    else if (pname.Contains("FirmwareRevision", StringComparison.OrdinalIgnoreCase))
                    {
                        var dv = await session.ReadValueAsync(pnid, ct).ConfigureAwait(false);
                        if (dv?.Value != null) fw = dv.Value.ToString()?.Trim();
                    }
                }

                if (!string.IsNullOrWhiteSpace(orderNo))
                {
                    cpuInfo = string.IsNullOrWhiteSpace(fw) ? orderNo : $"{orderNo} ({fw})";
                }
                if (!string.IsNullOrWhiteSpace(cpuSerial)) break;
            }
        }
        catch
        {
            // Non-fatal
        }

        return (cpuInfo, cpuSerial);
    }

    public async Task<List<DbBlockDescriptor>> ListDatablocksAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => DiscoverDatablocksInternal(forceRefresh: true, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private List<DbBlockDescriptor> DiscoverDatablocksInternal(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && _cachedCatalog != null)
        {
            return _cachedCatalog;
        }

        var result = new List<DbBlockDescriptor>();
        var seenNodeIds = new HashSet<string>(StringComparer.Ordinal);

        void AddDescriptor(ReferenceDescription rd, string area)
        {
            var nid = ExpandedNodeId.ToNodeId(rd.NodeId, _session.NamespaceUris);
            if (nid == null) return;
            string nidStr = nid.ToString();
            if (!seenNodeIds.Add(nidStr)) return;

            string sym = (rd.DisplayName?.Text ?? rd.BrowseName?.Name ?? nidStr).Trim().Trim('"');
            int dbNum = 0;
            var m = DbNumberRegex.Match(sym);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int parsed))
            {
                dbNum = parsed;
            }

            result.Add(new DbBlockDescriptor
            {
                DbNumber = dbNum,
                SymbolName = sym,
                NodeId = nidStr,
                SourceArea = area
            });
        }

        // 1. Browse ObjectsFolder for PLC root(s), DataBlocksGlobal, DataBlocksInstance, and ServerInterfaces
        var topObjects = BrowseChildren(_session, ObjectIds.ObjectsFolder, NodeClass.Object | NodeClass.Variable);
        foreach (var top in topObjects)
        {
            ct.ThrowIfCancellationRequested();
            string topName = top.BrowseName?.Name ?? top.DisplayName?.Text ?? string.Empty;
            if (IgnoredRootFolders.Contains(topName)) continue;

            var topNid = ExpandedNodeId.ToNodeId(top.NodeId, _session.NamespaceUris);
            if (topNid == null) continue;

            if (string.Equals(topName, "DataBlocksGlobal", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(topName, "DataBlocksInstance", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var dbRef in BrowseChildren(_session, topNid, NodeClass.Object | NodeClass.Variable))
                {
                    AddDescriptor(dbRef, topName);
                }
                continue;
            }

            // Look inside PLC_1 / DeviceSet / ServerInterfaces
            var level2 = BrowseChildren(_session, topNid, NodeClass.Object | NodeClass.Variable);
            bool foundStandardFolder = false;
            foreach (var child in level2)
            {
                ct.ThrowIfCancellationRequested();
                string childName = child.BrowseName?.Name ?? child.DisplayName?.Text ?? string.Empty;
                var childNid = ExpandedNodeId.ToNodeId(child.NodeId, _session.NamespaceUris);
                if (childNid == null) continue;

                if (string.Equals(childName, "DataBlocksGlobal", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(childName, "DataBlocksInstance", StringComparison.OrdinalIgnoreCase))
                {
                    foundStandardFolder = true;
                    foreach (var dbRef in BrowseChildren(_session, childNid, NodeClass.Object | NodeClass.Variable))
                    {
                        AddDescriptor(dbRef, childName);
                    }
                }
                else if (string.Equals(topName, "ServerInterfaces", StringComparison.OrdinalIgnoreCase))
                {
                    foundStandardFolder = true;
                    AddDescriptor(child, "ServerInterfaces");
                }
                else if (string.Equals(topName, "DeviceSet", StringComparison.OrdinalIgnoreCase))
                {
                    // Check one deeper level inside DeviceSet/<PLC>
                    var level3 = BrowseChildren(_session, childNid, NodeClass.Object);
                    foreach (var g in level3)
                    {
                        string gName = g.BrowseName?.Name ?? string.Empty;
                        var gNid = ExpandedNodeId.ToNodeId(g.NodeId, _session.NamespaceUris);
                        if (gNid != null &&
                            (string.Equals(gName, "DataBlocksGlobal", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(gName, "DataBlocksInstance", StringComparison.OrdinalIgnoreCase)))
                        {
                            foundStandardFolder = true;
                            foreach (var dbRef in BrowseChildren(_session, gNid, NodeClass.Object | NodeClass.Variable))
                            {
                                AddDescriptor(dbRef, gName);
                            }
                        }
                    }
                }
            }

            // User-defined Server Interface directly under ObjectsFolder (e.g. ns=4;i=...)
            if (!foundStandardFolder && topNid.NamespaceIndex >= 2 &&
                !string.Equals(topName, "DeviceSet", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(topName, "ServerInterfaces", StringComparison.OrdinalIgnoreCase))
            {
                bool hasVars = level2.Any(c => c.NodeClass == NodeClass.Variable || c.NodeClass == NodeClass.Object);
                if (hasVars)
                {
                    AddDescriptor(top, $"自定义接口(ns={topNid.NamespaceIndex})");
                }
            }
        }

        result.Sort((a, b) =>
        {
            int areaCmp = string.Compare(a.SourceArea, b.SourceArea, StringComparison.OrdinalIgnoreCase);
            return areaCmp != 0 ? areaCmp : string.Compare(a.SymbolName, b.SymbolName, StringComparison.OrdinalIgnoreCase);
        });

        _cachedCatalog = result;
        return result;
    }

    public async Task<SymbolicDbReadResult> ReadDbAsync(int dbNumber, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadTargetInternalAsync(dbNumber, $"DB{dbNumber}", ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<SymbolicDbReadResult> ReadDbBySymbolAsync(string dbSymbolName, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string clean = (dbSymbolName ?? string.Empty).Trim().Trim('"');
            int parsedNum = 0;
            var m = DbNumberRegex.Match(clean);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int n))
            {
                parsedNum = n;
            }
            return await ReadTargetInternalAsync(parsedNum, clean, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<SymbolicDbReadResult> ReadTargetInternalAsync(int dbNumber, string queryName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Allow direct OPC UA NodeId input (e.g., ns=3;s="RecipeDB")
        NodeId? rootNodeId = null;
        string resolvedSymbol = queryName;
        int resolvedDbNum = dbNumber;

        if (queryName.StartsWith("ns=", StringComparison.OrdinalIgnoreCase) ||
            queryName.StartsWith("s=", StringComparison.OrdinalIgnoreCase) ||
            queryName.StartsWith("i=", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                rootNodeId = NodeId.Parse(queryName);
                resolvedSymbol = queryName;
            }
            catch
            {
                rootNodeId = null;
            }
        }

        if (rootNodeId == null)
        {
            var catalog = await Task.Run(() => DiscoverDatablocksInternal(forceRefresh: true, ct), ct).ConfigureAwait(false);
            var matched = FindMatchingDescriptor(catalog, dbNumber, queryName);
            if (matched == null)
            {
                string availableHint = catalog.Count > 0
                    ? $"PLC 通过 OPC UA 暴露的数据块有：{string.Join(", ", catalog.Take(12).Select(d => d.SymbolName))}" +
                      (catalog.Count > 12 ? $" ... (共 {catalog.Count} 个)" : string.Empty)
                    : "PLC 的 OPC UA 空间中未发现任何已勾选「可从 OPC UA 访问」的数据块";
                throw new IOException(
                    $"OPC UA 未找到目标数据块 “{queryName}”。提示：西门子 OPC UA 按 DB 符号名寻址（而非仅 DB 号），请在 DB 栏输入符号名或点击「浏览DB」选择。{availableHint}");
            }

            rootNodeId = NodeId.Parse(matched.NodeId);
            resolvedSymbol = matched.SymbolName;
            if (matched.DbNumber > 0) resolvedDbNum = matched.DbNumber;
        }

        string pathPrefix = resolvedDbNum > 0 ? $"DB{resolvedDbNum}" : resolvedSymbol;

        var leafNodes = new List<(string Path, NodeId NodeId)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        await Task.Run(() => CollectLeafVariables(rootNodeId, pathPrefix, 0, visited, leafNodes, ct), ct).ConfigureAwait(false);

        var result = new SymbolicDbReadResult
        {
            DbNumber = resolvedDbNum,
            DbSymbolName = resolvedSymbol,
            IsOptimized = true // OPC UA accesses by symbol regardless of DB optimization setting
        };

        if (leafNodes.Count == 0)
        {
            return result;
        }

        // Batch read values in chunks
        for (int offset = 0; offset < leafNodes.Count; offset += ReadChunkSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(ReadChunkSize, leafNodes.Count - offset);
            var readIds = new ReadValueIdCollection(count);
            for (int i = 0; i < count; i++)
            {
                readIds.Add(new ReadValueId
                {
                    NodeId = leafNodes[offset + i].NodeId,
                    AttributeId = Attributes.Value
                });
            }

            var readResp = await _session.ReadAsync(
                null, 0, TimestampsToReturn.Neither, readIds, ct).ConfigureAwait(false);

            for (int i = 0; i < count; i++)
            {
                var (path, nid) = leafNodes[offset + i];
                DataValue? dv = i < readResp.Results.Count ? readResp.Results[i] : null;

                if (dv == null || !StatusCode.IsGood(dv.StatusCode))
                {
                    string codeText = dv != null ? StatusCodes.GetBrowseName(dv.StatusCode.Code) ?? $"0x{dv.StatusCode.Code:X8}" : "Null";
                    result.Tags.Add(new SymbolicOnlineTag
                    {
                        DbNumber = resolvedDbNum,
                        DbSymbolName = resolvedSymbol,
                        Path = path,
                        AccessSequence = nid.ToString(),
                        TypeName = "Unknown",
                        OffsetDisplay = "OPC UA",
                        ValueText = "<不可读>",
                        IsSupported = false,
                        SkipReason = $"OPC UA 拒绝读取 ({codeText})"
                    });
                    continue;
                }

                if (OpcUaValueCodec.TryEncode(
                    dv.WrappedValue,
                    out int softId,
                    out int dtId,
                    out string typeName,
                    out string valueText,
                    out string rawBase64,
                    out string skipReason))
                {
                    result.Tags.Add(new SymbolicOnlineTag
                    {
                        DbNumber = resolvedDbNum,
                        DbSymbolName = resolvedSymbol,
                        Path = path,
                        AccessSequence = nid.ToString(),
                        TypeName = typeName,
                        DatatypeId = dtId,
                        SoftdatatypeId = softId,
                        OffsetDisplay = "OPC UA",
                        ValueText = valueText,
                        RawBase64 = rawBase64,
                        IsSupported = true
                    });
                }
                else
                {
                    result.Tags.Add(new SymbolicOnlineTag
                    {
                        DbNumber = resolvedDbNum,
                        DbSymbolName = resolvedSymbol,
                        Path = path,
                        AccessSequence = nid.ToString(),
                        TypeName = typeName,
                        OffsetDisplay = "OPC UA",
                        ValueText = "<跳过>",
                        IsSupported = false,
                        SkipReason = skipReason
                    });
                }
            }
        }

        return result;
    }

    private static DbBlockDescriptor? FindMatchingDescriptor(List<DbBlockDescriptor> catalog, int dbNumber, string queryName)
    {
        string clean = (queryName ?? string.Empty).Trim().Trim('"');

        // 1. Exact symbol name match (case-insensitive)
        var exact = catalog.FirstOrDefault(d => string.Equals(d.SymbolName, clean, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;

        // 2. Match by DB number if parsed
        if (dbNumber > 0)
        {
            var byNum = catalog.FirstOrDefault(d => d.DbNumber == dbNumber);
            if (byNum != null) return byNum;

            string alt1 = $"Data_block_{dbNumber}";
            var byAlt = catalog.FirstOrDefault(d =>
                string.Equals(d.SymbolName, alt1, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.SymbolName, $"DB_{dbNumber}", StringComparison.OrdinalIgnoreCase));
            if (byAlt != null) return byAlt;
        }

        return null;
    }

    private void CollectLeafVariables(
        NodeId parentNodeId,
        string currentPath,
        int depth,
        HashSet<string> visited,
        List<(string Path, NodeId NodeId)> leaves,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > MaxBrowseDepth) return;
        if (!visited.Add(parentNodeId.ToString())) return;

        var children = BrowseChildren(_session, parentNodeId, NodeClass.Object | NodeClass.Variable);
        foreach (var child in children)
        {
            ct.ThrowIfCancellationRequested();
            var childNid = ExpandedNodeId.ToNodeId(child.NodeId, _session.NamespaceUris);
            if (childNid == null) continue;

            string seg = (child.DisplayName?.Text ?? child.BrowseName?.Name ?? string.Empty).Trim().Trim('"');
            if (string.IsNullOrEmpty(seg)) continue;

            // Skip Siemens OPC UA meta/icon/type properties
            if (seg.Equals("Icon", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("NodeVersion", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string childPath = seg.StartsWith("[", StringComparison.Ordinal)
                ? $"{currentPath}{seg}"
                : $"{currentPath}.{seg}";

            if (child.NodeClass == NodeClass.Object)
            {
                CollectLeafVariables(childNid, childPath, depth + 1, visited, leaves, ct);
            }
            else if (child.NodeClass == NodeClass.Variable)
            {
                // In Siemens OPC UA, Structs/UDTs are Variable nodes that ALSO have Variable children
                var subChildren = BrowseChildren(_session, childNid, NodeClass.Variable | NodeClass.Object)
                    .Where(sc => !string.Equals(sc.BrowseName?.Name, "Icon", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (subChildren.Count > 0 && depth < MaxBrowseDepth)
                {
                    CollectLeafVariables(childNid, childPath, depth + 1, visited, leaves, ct);
                }
                else
                {
                    leaves.Add((childPath, childNid));
                }
            }
        }
    }

    private static List<ReferenceDescription> BrowseChildren(Session session, NodeId nodeId, NodeClass nodeClassMask)
    {
        var results = new List<ReferenceDescription>();
        try
        {
            var browser = new Browser(session)
            {
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                NodeClassMask = (int)nodeClassMask,
                ContinueUntilDone = true
            };
            var refs = browser.Browse(nodeId);
            if (refs != null)
            {
                results.AddRange(refs);
            }
        }
        catch
        {
            // Return whatever was collected
        }
        return results;
    }

    public async Task<SymbolicBatchWriteResult> WriteBatchAsync(IReadOnlyList<SymbolicWriteEntry> entries, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var writeValues = new WriteValueCollection(entries.Count);
            foreach (var entry in entries)
            {
                object clrValue = OpcUaValueCodec.DecodeToClrValue(entry.RawBase64);
                writeValues.Add(new WriteValue
                {
                    NodeId = NodeId.Parse(entry.AccessSequence),
                    AttributeId = Attributes.Value,
                    Value = new DataValue(new Variant(clrValue))
                });
            }

            var writeResp = await _session.WriteAsync(null, writeValues, ct).ConfigureAwait(false);
            var itemErrors = new List<ulong>(entries.Count);
            ulong firstNonZero = 0;

            for (int i = 0; i < entries.Count; i++)
            {
                if (i < writeResp.Results.Count)
                {
                    var sc = writeResp.Results[i];
                    if (StatusCode.IsGood(sc))
                    {
                        itemErrors.Add(0);
                    }
                    else
                    {
                        ulong code = sc.Code;
                        itemErrors.Add(code);
                        if (firstNonZero == 0) firstNonZero = code;
                    }
                }
                else
                {
                    itemErrors.Add(StatusCodes.BadUnexpectedError);
                    if (firstNonZero == 0) firstNonZero = StatusCodes.BadUnexpectedError;
                }
            }

            return new SymbolicBatchWriteResult
            {
                BatchRejected = false,
                ReturnValue = firstNonZero,
                ErrorMessage = firstNonZero != 0 ? $"OPC UA 部分节点拒绝写入 (0x{firstNonZero:X8})" : string.Empty,
                ItemErrors = itemErrors
            };
        }
        catch (ServiceResultException srex)
        {
            return new SymbolicBatchWriteResult
            {
                BatchRejected = true,
                ReturnValue = srex.StatusCode,
                ErrorMessage = TranslateOpcUaException(srex),
                ItemErrors = Enumerable.Repeat((ulong)srex.StatusCode, entries.Count).ToList()
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new SymbolicBatchWriteResult
            {
                BatchRejected = true,
                ReturnValue = StatusCodes.BadUnexpectedError,
                ErrorMessage = ex.Message,
                ItemErrors = Enumerable.Repeat((ulong)StatusCodes.BadUnexpectedError, entries.Count).ToList()
            };
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static string ShortPolicyName(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return "None";
        int hash = uri.LastIndexOf('#');
        return hash >= 0 && hash < uri.Length - 1 ? uri[(hash + 1)..] : uri;
    }

    public static string TranslateOpcUaException(ServiceResultException ex)
    {
        uint code = ex.StatusCode;
        if (code == StatusCodes.BadUserAccessDenied || code == StatusCodes.BadIdentityTokenRejected)
        {
            return "OPC UA 身份认证被拒绝：请检查“高级设置”中的用户名与密码，或确认 PLC 已允许匿名/对应用户登录。";
        }
        if (code == StatusCodes.BadSecurityChecksFailed || code == StatusCodes.BadCertificateUntrusted)
        {
            return "OPC UA 证书/安全策略校验未通过：请在 PLC 信任列表接受本工具证书，或在高级设置中切换安全策略。";
        }
        if (code == StatusCodes.BadNotWritable)
        {
            return "OPC UA 目标变量为只读属性（请检查 TIA Portal 中是否勾选了「从 OPC UA 可写」）。";
        }
        if (code == StatusCodes.BadTypeMismatch)
        {
            return "OPC UA 数据类型不匹配，拒绝写入。";
        }
        return $"OPC UA 通讯错误 (0x{code:X8})：{ex.Message}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_session.Connected)
            {
                _session.Close();
            }
            _session.Dispose();
        }
        catch
        {
        }
        _ioLock.Dispose();
    }
}
