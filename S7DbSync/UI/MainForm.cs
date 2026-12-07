using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using AntdUI;
using S7DbSync.Drivers;
using S7DbSync.Models;
using S7DbSync.Services;

namespace S7DbSync.UI;

public sealed class MainForm : Form
{
    // Services
    private readonly BackupStorageService _storage = new();
    private readonly ConnectionProbeService _probeService = new();
    private readonly DbLengthProbeService _lengthProbe = new();
    private readonly SymbolicSyncService _symbolicService;
    private readonly RawByteSyncService _rawService;

    // Runtime state
    private CancellationTokenSource? _activeCts;
    private bool _isBusy;
    private bool _isRawViewMode;
    private bool _symbolicDiffPrepared;
    private bool _suppressHistoryFill;
    private string _lastBackupDirectory = string.Empty;
    private List<RecentHistoryItem> _recentHistory = new();

    // Symbolic state (keyed by TargetKey: e.g. "DB100" or OPC UA symbolic DB name "RecipeDB")
    private readonly Dictionary<string, BackupSnapshot> _symbolicBackups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SymbolicDbReadResult> _lastOnlineSymbolicByTarget = new(StringComparer.OrdinalIgnoreCase);
    private List<SymbolicVariableItem> _allSymbolicItems = new();
    private List<SymbolicVariableItem> _filteredSymbolicItems = new();

    // Raw byte state
    private readonly Dictionary<int, (BackupSnapshot Meta, byte[] BackupData, byte[]? OnlineData, bool PostVerified, bool IsDryRun)> _rawDbStore = new();
    private int _currentRawDbNumber;
    private readonly List<HexGridRow> _allHexRows = new();
    private List<HexGridRow> _filteredHexRows = new();
    private int _selectedByteOffset;

    // Layout roots
    private TableLayoutPanel _rootLayout = null!;
    private TableLayoutPanel _topArea = null!;
    private TableLayoutPanel _advancedRow = null!;
    private System.Windows.Forms.Panel _gridSection = null!;
    private TableLayoutPanel _filterToolbar = null!;
    private TableLayoutPanel _advCheckBar = null!;
    private System.Windows.Forms.Panel _bottomSection = null!;
    private TableLayoutPanel _statusBar = null!;
    private System.Windows.Forms.Panel _logDrawer = null!;

    // Top controls
    private AntdUI.Select _cmbIp = null!;
    private AntdUI.Input _txtDbExpr = null!;
    private AntdUI.Select _cmbProtocol = null!;
    private AntdUI.Button _btnAdvanced = null!;
    private AntdUI.Button _btnTheme = null!;

    private AntdUI.Input _txtRack = null!;
    private AntdUI.Input _txtSlot = null!;
    private AntdUI.Input _txtUser = null!;
    private AntdUI.Input _txtPass = null!;
    private AntdUI.Input _txtByteLen = null!;
    private AntdUI.Input _txtOpcUaPort = null!;
    private AntdUI.Select _cmbOpcUaPolicy = null!;
    private System.Windows.Forms.Label _lblProtocolHint = null!;

    private AntdUI.Button _btnRead = null!;
    private AntdUI.Button _btnBrowseDbs = null!;
    private AntdUI.Button _btnCompareWrite = null!;
    private AntdUI.Button _btnSaveBackup = null!;
    private AntdUI.Button _btnLoadBackup = null!;
    private AntdUI.Button _btnCancel = null!;
    private AntdUI.Checkbox _chkDryRun = null!;

    // Filter & grid controls
    private AntdUI.Input _txtSearch = null!;
    private AntdUI.Select _cmbStatusFilter = null!;
    private AntdUI.Checkbox _chkAdvFilter = null!;
    private AntdUI.Select _cmbRawDbPicker = null!;
    private AntdUI.Button _btnClearTable = null!;
    private AntdUI.Button _btnSelectDiffOnly = null!;
    private AntdUI.Button _btnInvertVisible = null!;
    private AntdUI.Button _btnUncheckMatched = null!;

    private AntdUI.Table _symbolicTable = null!;
    private AntdUI.Table _hexTable = null!;
    private TableLayoutPanel _decoderBar = null!;
    private System.Windows.Forms.Label _lblDecoderOffset = null!;
    private System.Windows.Forms.Label _lblDecoderBool = null!;
    private System.Windows.Forms.Label _lblDecoderByte = null!;
    private System.Windows.Forms.Label _lblDecoderInt16 = null!;
    private System.Windows.Forms.Label _lblDecoderUInt16 = null!;
    private System.Windows.Forms.Label _lblDecoderDInt = null!;
    private System.Windows.Forms.Label _lblDecoderReal = null!;
    private AntdUI.Pagination _pagination = null!;

    // Bottom status & log controls
    private System.Windows.Forms.Label _lblProtocolBadge = null!;
    private System.Windows.Forms.Label _lblStats = null!;
    private AntdUI.Progress _progress = null!;
    private AntdUI.Button _btnToggleLog = null!;
    private TextBox _txtLog = null!;
    private AntdUI.Button _btnClearLog = null!;

    private int _currentPage = 1;
    private int _pageSize = 200;

    public MainForm()
    {
        _symbolicService = new SymbolicSyncService(_storage);
        _rawService = new RawByteSyncService(_storage, _lengthProbe);

        var savedSettings = _storage.LoadUserSettings();
        AntdUI.Config.IsDark = savedSettings.IsDarkTheme;

        InitializeLayout();
        LoadRecentHistoryIntoUi();
        ApplySavedSettingsToUi(savedSettings);
        ApplyTheme();
        UpdateActionStates();

        AppendLog($"S7-DB-Sync 已启动。本地备份目录：{_storage.BackupsDirectory}");
    }

    private void InitializeLayout()
    {
        SuspendLayout();

        Text = "S7-DB-Sync - 西门子 PLC DB 块无扰备份与恢复工具";
        ClientSize = new Size(1120, 700);
        MinimumSize = new Size(880, 540);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 9f);

        HandleCreated += (_, _) => Win32ThemeHelper.ApplyTitleBarTheme(this, AntdUI.Config.IsDark);
        Load += (_, _) => ClampToWorkingArea();

        // Root 3-row responsive grid: Top (AutoSize) | Center Grid (Fill 100%) | Bottom Status+Log (AutoSize)
        _rootLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(10, 8, 10, 8)
        };
        _rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // =====================================================================
        // 1. TOP CONNECTION & ACTION AREA (TableLayoutPanel - zero overflow/clip)
        // =====================================================================
        _topArea = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            Margin = new Padding(0, 0, 0, 6)
        };
        _topArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _topArea.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        _topArea.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _topArea.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

        // Row 1: PLC IP | DB号 | 协议模式 | 高级设置 | 主题切换
        var row1 = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 8,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 4)
        };
        row1.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));        // 0: label IP
        row1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));     // 1: IP input
        row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));        // 2: label DB
        row1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));     // 3: DB input
        row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));        // 4: label proto
        row1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));     // 5: proto select
        row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));   // 6: Advanced btn
        row1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 82));    // 7: Theme btn

        _cmbIp = CreateSelect(isDropdownOnly: false, placeholder: "PLC IP 或 opc.tcp://...");
        _cmbIp.Text = "192.168.0.1";
        _cmbIp.SelectedIndexChanged += OnRecentIpSelected;

        _txtDbExpr = CreateInput("100 / 100-103 / DB符号名");
        _txtDbExpr.Text = "100";

        _cmbProtocol = CreateSelect(isDropdownOnly: true);
        _cmbProtocol.MaxCount = ProtocolModeCatalog.All.Count + 2;
        _cmbProtocol.ListAutoWidth = true;
        foreach (var opt in ProtocolModeCatalog.All)
        {
            _cmbProtocol.Items.Add(opt.DisplayName);
        }
        _cmbProtocol.SelectedIndex = 0;
        _cmbProtocol.SelectedIndexChanged += (_, _) => OnProtocolSelectionChanged();

        _btnAdvanced = CreateButton("高级设置 ▾", TTypeMini.Default);
        _btnAdvanced.Click += (_, _) => ToggleAdvancedPanel();

        _btnTheme = CreateButton("浅色主题", TTypeMini.Default);
        _btnTheme.Margin = new Padding(6, 1, 0, 1);
        _btnTheme.Click += (_, _) => ToggleTheme();

        row1.Controls.Add(MakeFieldLabel("PLC IP"), 0, 0);
        row1.Controls.Add(_cmbIp, 1, 0);
        row1.Controls.Add(MakeFieldLabel("DB/符号"), 2, 0);
        row1.Controls.Add(_txtDbExpr, 3, 0);
        row1.Controls.Add(MakeFieldLabel("协议"), 4, 0);
        row1.Controls.Add(_cmbProtocol, 5, 0);
        row1.Controls.Add(_btnAdvanced, 6, 0);
        row1.Controls.Add(_btnTheme, 7, 0);

        // Collapsible Row 1b: Advanced Settings (2 clean rows: Classic/Auth + OPC UA/Protocol Hint)
        _advancedRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 74,
            Visible = false,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(4, 3, 4, 3),
            Margin = new Padding(0, 2, 0, 4)
        };
        _advancedRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _advancedRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        _advancedRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));

        var advRow1 = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 10,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 2)
        };
        advRow1.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        advRow1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));     // Rack lbl
        advRow1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 66)); // Rack
        advRow1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));     // Slot lbl
        advRow1.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 66)); // Slot
        advRow1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));     // User lbl
        advRow1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36));  // User
        advRow1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));     // Pass lbl
        advRow1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36));  // Pass
        advRow1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));     // ByteLen lbl
        advRow1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));  // ByteLen

        _txtRack = CreateInput("自动");
        _txtSlot = CreateInput("自动");
        _txtUser = CreateInput("用户名 (S7CommPlus/OPC UA)");
        _txtPass = CreateInput("密码 (S7/300/400/OPC UA)");
        _txtPass.UseSystemPasswordChar = true;
        _txtByteLen = CreateInput("0 = 自动探测");
        _txtByteLen.Text = "0";
        _txtByteLen.Margin = new Padding(0, 1, 0, 1);

        advRow1.Controls.Add(MakeFieldLabel("Rack"), 0, 0);
        advRow1.Controls.Add(_txtRack, 1, 0);
        advRow1.Controls.Add(MakeFieldLabel("Slot"), 2, 0);
        advRow1.Controls.Add(_txtSlot, 3, 0);
        advRow1.Controls.Add(MakeFieldLabel("用户名"), 4, 0);
        advRow1.Controls.Add(_txtUser, 5, 0);
        advRow1.Controls.Add(MakeFieldLabel("密码"), 6, 0);
        advRow1.Controls.Add(_txtPass, 7, 0);
        advRow1.Controls.Add(MakeFieldLabel("字节数(原始)"), 8, 0);
        advRow1.Controls.Add(_txtByteLen, 9, 0);

        var advRow2 = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 5,
            RowCount = 1,
            Margin = new Padding(0, 2, 0, 0)
        };
        advRow2.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        advRow2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));      // OPC UA Port lbl
        advRow2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80));  // OPC UA Port
        advRow2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));      // OPC UA Policy lbl
        advRow2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 146)); // OPC UA Policy
        advRow2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));  // Protocol hint

        _txtOpcUaPort = CreateInput("4840");
        _txtOpcUaPort.Text = "4840";

        _cmbOpcUaPolicy = CreateSelect(isDropdownOnly: true);
        _cmbOpcUaPolicy.Items.Add("自动协商 (Auto)");
        _cmbOpcUaPolicy.Items.Add("无加密 (None)");
        _cmbOpcUaPolicy.Items.Add("签名加密 (Secure)");
        _cmbOpcUaPolicy.SelectedIndex = 0;

        _lblProtocolHint = new System.Windows.Forms.Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Padding = new Padding(6, 0, 0, 0),
            Text = ProtocolModeCatalog.All[0].ShortHint
        };

        advRow2.Controls.Add(MakeFieldLabel("OPC UA端口"), 0, 0);
        advRow2.Controls.Add(_txtOpcUaPort, 1, 0);
        advRow2.Controls.Add(MakeFieldLabel("安全策略"), 2, 0);
        advRow2.Controls.Add(_cmbOpcUaPolicy, 3, 0);
        advRow2.Controls.Add(_lblProtocolHint, 4, 0);

        _advancedRow.Controls.Add(advRow1, 0, 0);
        _advancedRow.Controls.Add(advRow2, 0, 1);

        // Row 2: Main Action Buttons + Dry-Run Checkbox on Right
        var row2 = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 8,
            RowCount = 1,
            Margin = new Padding(0, 2, 0, 0)
        };
        row2.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        row2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 108)); // Read
        row2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));  // Browse DBs
        row2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 174)); // Compare & Write
        row2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));  // Manual Save Backup
        row2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112)); // Load backup
        row2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 82));  // Cancel
        row2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));  // Spacer
        row2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));      // Dry-Run checkbox

        _btnRead = CreateButton("① 一键读取", TTypeMini.Primary);
        _btnRead.Click += async (_, _) => await RunReadWorkflowAsync();

        _btnBrowseDbs = CreateButton("浏览 DB", TTypeMini.Default);
        _btnBrowseDbs.Click += async (_, _) => await RunBrowseDbsWorkflowAsync();

        _btnCompareWrite = CreateButton("② 对比在线值并写回", TTypeMini.Default);
        _btnCompareWrite.Enabled = false;
        _btnCompareWrite.Click += async (_, _) => await RunCompareAndWriteWorkflowAsync();

        _btnSaveBackup = CreateButton("手动存档", TTypeMini.Default);
        _btnSaveBackup.Enabled = false;
        _btnSaveBackup.Click += async (_, _) => await SaveCurrentBackupAsync();

        _btnLoadBackup = CreateButton("加载本地备份", TTypeMini.Default);
        _btnLoadBackup.Click += async (_, _) => await LoadLocalBackupAsync();

        _btnCancel = CreateButton("取消操作", TTypeMini.Default);
        _btnCancel.Enabled = false;
        _btnCancel.Click += (_, _) => CancelCurrentOperation();

        _chkDryRun = new AntdUI.Checkbox
        {
            Text = "演练模式 (只读不写)",
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(8, 2, 0, 2)
        };
        _chkDryRun.CheckedChanged += (_, _) => UpdateDryRunVisuals();

        row2.Controls.Add(_btnRead, 0, 0);
        row2.Controls.Add(_btnBrowseDbs, 1, 0);
        row2.Controls.Add(_btnCompareWrite, 2, 0);
        row2.Controls.Add(_btnSaveBackup, 3, 0);
        row2.Controls.Add(_btnLoadBackup, 4, 0);
        row2.Controls.Add(_btnCancel, 5, 0);
        row2.Controls.Add(new System.Windows.Forms.Panel { Dock = DockStyle.Fill }, 6, 0);
        row2.Controls.Add(_chkDryRun, 7, 0);

        _topArea.Controls.Add(row1, 0, 0);
        _topArea.Controls.Add(_advancedRow, 0, 1);
        _topArea.Controls.Add(row2, 0, 2);

        // =====================================================================
        // 2. MIDDLE DATA GRID WORKSPACE (Toolbar + Table + Decoder + Pagination)
        // =====================================================================
        _gridSection = new System.Windows.Forms.Panel
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0)
        };

        var gridLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Margin = new Padding(0)
        };
        gridLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        gridLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));  // 0: Search & Status Filter
        gridLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // 1: Optional Advanced Check Buttons
        gridLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));  // 2: Main Table
        gridLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // 3: Optional Big-Endian Decoder Bar
        gridLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));  // 4: Pagination

        // Row 0: Filter toolbar
        _filterToolbar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 7,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 4)
        };
        _filterToolbar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _filterToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));  // Search
        _filterToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));     // Status lbl
        _filterToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));// Status dropdown
        _filterToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));     // Adv filter checkbox
        _filterToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));  // Spacer
        _filterToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));     // Raw DB picker
        _filterToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88)); // Clear table btn

        _txtSearch = CreateInput("搜索变量路径、类型、非优化偏移 (DBD16 / DBX0.0) 或 Hex 偏移 (+0010)...");
        _txtSearch.AllowClear = true;
        _txtSearch.TextChanged += (_, _) =>
        {
            _currentPage = 1;
            RefreshActiveGrid();
        };

        _cmbStatusFilter = CreateSelect(isDropdownOnly: true);
        _cmbStatusFilter.Items.Add("全部状态");
        _cmbStatusFilter.Items.Add("仅有差异");
        _cmbStatusFilter.Items.Add("已写入 / 演练");
        _cmbStatusFilter.Items.Add("已跳过 / 一致");
        _cmbStatusFilter.Items.Add("失败 / 类型不匹配");
        _cmbStatusFilter.SelectedIndex = 0;
        _cmbStatusFilter.SelectedIndexChanged += (_, _) =>
        {
            _currentPage = 1;
            RefreshActiveGrid();
        };

        _chkAdvFilter = new AntdUI.Checkbox
        {
            Text = "启用高级勾选过滤",
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(10, 2, 6, 2)
        };
        _chkAdvFilter.CheckedChanged += (_, e) => _advCheckBar.Visible = e.Value && !_isRawViewMode;

        _cmbRawDbPicker = CreateSelect(isDropdownOnly: true);
        _cmbRawDbPicker.Width = 110;
        _cmbRawDbPicker.Visible = false;
        _cmbRawDbPicker.Margin = new Padding(6, 1, 6, 1);
        _cmbRawDbPicker.SelectedIndexChanged += (_, _) => OnRawDbPickerChanged();

        _btnClearTable = CreateButton("清空表格", TTypeMini.Default);
        _btnClearTable.Enabled = false;
        _btnClearTable.Margin = new Padding(6, 1, 0, 1);
        _btnClearTable.Click += (_, _) => ClearTableData();

        _filterToolbar.Controls.Add(_txtSearch, 0, 0);
        _filterToolbar.Controls.Add(MakeFieldLabel("状态"), 1, 0);
        _filterToolbar.Controls.Add(_cmbStatusFilter, 2, 0);
        _filterToolbar.Controls.Add(_chkAdvFilter, 3, 0);
        _filterToolbar.Controls.Add(new System.Windows.Forms.Panel { Dock = DockStyle.Fill }, 4, 0);
        _filterToolbar.Controls.Add(_cmbRawDbPicker, 5, 0);
        _filterToolbar.Controls.Add(_btnClearTable, 6, 0);

        // Row 1: Collapsible Advanced Checkbox Actions Bar
        _advCheckBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 34,
            Visible = false,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 4)
        };
        _advCheckBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _advCheckBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        _advCheckBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
        _advCheckBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 152));
        _advCheckBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _btnSelectDiffOnly = CreateButton("仅选差异项", TTypeMini.Default);
        _btnSelectDiffOnly.Click += (_, _) => SelectDiffOnly();

        _btnInvertVisible = CreateButton("反选筛选结果", TTypeMini.Default);
        _btnInvertVisible.Click += (_, _) => InvertFilteredSelection();

        _btnUncheckMatched = CreateButton("批量取消匹配项勾选", TTypeMini.Default);
        _btnUncheckMatched.Click += (_, _) => UncheckFilteredItems();

        _advCheckBar.Controls.Add(_btnSelectDiffOnly, 0, 0);
        _advCheckBar.Controls.Add(_btnInvertVisible, 1, 0);
        _advCheckBar.Controls.Add(_btnUncheckMatched, 2, 0);
        _advCheckBar.Controls.Add(new System.Windows.Forms.Panel { Dock = DockStyle.Fill }, 3, 0);

        // Row 2: Main Data Grid Host (holds Symbolic Table & Hex Table)
        var tableHost = new System.Windows.Forms.Panel
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0)
        };

        _symbolicTable = new AntdUI.Table
        {
            Dock = DockStyle.Fill,
            Bordered = true,
            EmptyHeader = true,
            AutoSizeColumnsMode = ColumnsMode.Fill,
            EmptyText = "点击「① 一键读取」连接 PLC 或「加载本地备份」载入历史快照",
            RowHeight = 32,
            RowHeightHeader = 34
        };
        _symbolicTable.Columns.Add(new ColumnCheck("Selected") { Width = "40" });
        _symbolicTable.Columns.Add(new Column("DbTag", "DB", ColumnAlign.Center) { Width = "68" });
        _symbolicTable.Columns.Add(new Column("Path", "变量路径", ColumnAlign.Left) { MinWidth = "180" });
        _symbolicTable.Columns.Add(new Column("TypeName", "类型", ColumnAlign.Center) { Width = "76" });
        _symbolicTable.Columns.Add(new Column("OffsetDisplay", "偏移/模式", ColumnAlign.Center) { Width = "80" });
        _symbolicTable.Columns.Add(new Column("BackupValueText", "快照值", ColumnAlign.Left) { Width = "108" });
        _symbolicTable.Columns.Add(new Column("OnlineValueText", "在线值", ColumnAlign.Left) { Width = "108" });
        _symbolicTable.Columns.Add(new Column("StatusTag", "状态", ColumnAlign.Center) { Width = "116" });
        _symbolicTable.Columns.Add(new Column("StatusDetail", "详细说明", ColumnAlign.Left) { MinWidth = "150", Ellipsis = true });
        _symbolicTable.CheckedChanged += (_, _) => UpdateStatsSummary();
        _symbolicTable.SetRowStyle += OnSymbolicTableSetRowStyle;

        _hexTable = new AntdUI.Table
        {
            Dock = DockStyle.Fill,
            Bordered = true,
            EmptyHeader = true,
            AutoSizeColumnsMode = ColumnsMode.Fill,
            Visible = false,
            EmptyText = "无原始字节数据",
            RowHeight = 28,
            RowHeightHeader = 32,
            Font = new Font("Consolas", 9f)
        };
        _hexTable.Columns.Add(new Column("OffsetHex", "偏移", ColumnAlign.Center) { Width = "68" });
        for (int i = 0; i < 16; i++)
        {
            string h = i.ToString("X2");
            _hexTable.Columns.Add(new Column($"B{h}", h, ColumnAlign.Center) { Width = "38" });
        }
        _hexTable.Columns.Add(new Column("Ascii", "ASCII", ColumnAlign.Left) { Width = "136" });
        _hexTable.Columns.Add(new Column("RowStatus", "状态", ColumnAlign.Center) { Width = "100" });
        _hexTable.CellClick += OnHexTableCellClick;
        _hexTable.SetRowStyle += OnHexTableSetRowStyle;

        tableHost.Controls.Add(_symbolicTable);
        tableHost.Controls.Add(_hexTable);

        // Row 3: Big-Endian Real-Time Decoder Bar (Raw Mode only)
        _decoderBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 32,
            Visible = false,
            ColumnCount = 7,
            RowCount = 1,
            Padding = new Padding(6, 4, 6, 4),
            Margin = new Padding(0, 4, 0, 0)
        };
        _decoderBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (int i = 0; i < 7; i++)
        {
            _decoderBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 7f));
        }

        _lblDecoderOffset = MakeDecoderLabel("偏移: +0000");
        _lblDecoderBool = MakeDecoderLabel("Bool[0..7]: —");
        _lblDecoderByte = MakeDecoderLabel("Byte: —");
        _lblDecoderInt16 = MakeDecoderLabel("Int16: —");
        _lblDecoderUInt16 = MakeDecoderLabel("UInt16: —");
        _lblDecoderDInt = MakeDecoderLabel("DInt32: —");
        _lblDecoderReal = MakeDecoderLabel("Real: —");

        _decoderBar.Controls.Add(_lblDecoderOffset, 0, 0);
        _decoderBar.Controls.Add(_lblDecoderBool, 1, 0);
        _decoderBar.Controls.Add(_lblDecoderByte, 2, 0);
        _decoderBar.Controls.Add(_lblDecoderInt16, 3, 0);
        _decoderBar.Controls.Add(_lblDecoderUInt16, 4, 0);
        _decoderBar.Controls.Add(_lblDecoderDInt, 5, 0);
        _decoderBar.Controls.Add(_lblDecoderReal, 6, 0);

        // Row 4: Pagination bar
        var pageRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 4, 0, 0)
        };
        pageRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        pageRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pageRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _pagination = new AntdUI.Pagination
        {
            Width = 300,
            Height = 32,
            Current = 1,
            PageSize = _pageSize,
            Total = 0,
            ShowSizeChanger = true,
            PageSizeOptions = new[] { 100, 200, 500, 1000 },
            Margin = new Padding(0)
        };
        _pagination.ValueChanged += (_, e) =>
        {
            _currentPage = Math.Max(1, e.Current);
            _pageSize = Math.Max(50, e.PageSize);
            BindCurrentPage();
        };

        pageRow.Controls.Add(new System.Windows.Forms.Panel { Dock = DockStyle.Fill }, 0, 0);
        pageRow.Controls.Add(_pagination, 1, 0);

        gridLayout.Controls.Add(_filterToolbar, 0, 0);
        gridLayout.Controls.Add(_advCheckBar, 0, 1);
        gridLayout.Controls.Add(tableHost, 0, 2);
        gridLayout.Controls.Add(_decoderBar, 0, 3);
        gridLayout.Controls.Add(pageRow, 0, 4);
        _gridSection.Controls.Add(gridLayout);

        // =====================================================================
        // 3. BOTTOM STATUS BAR & COLLAPSIBLE LOG DRAWER
        // =====================================================================
        _bottomSection = new System.Windows.Forms.Panel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 6, 0, 0)
        };

        var bottomStack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0)
        };
        bottomStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottomStack.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        bottomStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _statusBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0)
        };
        _statusBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));      // Protocol badge
        _statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));   // Stats summary
        _statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));  // Progress
        _statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78));   // Log toggle

        _lblProtocolBadge = new System.Windows.Forms.Label
        {
            Text = "未连接",
            AutoSize = true,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(6, 0, 10, 0),
            Margin = new Padding(0)
        };

        _lblStats = new System.Windows.Forms.Label
        {
            Text = "就绪 · 等待读取 PLC 或加载本地备份",
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Padding = new Padding(6, 0, 8, 0),
            Margin = new Padding(0)
        };

        _progress = new AntdUI.Progress
        {
            Dock = DockStyle.Fill,
            Value = 0f,
            State = TType.None,
            Margin = new Padding(4, 7, 8, 7)
        };

        _btnToggleLog = CreateButton("日志 ▴", TTypeMini.Default);
        _btnToggleLog.Margin = new Padding(0, 2, 0, 2);
        _btnToggleLog.Click += (_, _) => ToggleLogDrawer();

        _statusBar.Controls.Add(_lblProtocolBadge, 0, 0);
        _statusBar.Controls.Add(_lblStats, 1, 0);
        _statusBar.Controls.Add(_progress, 2, 0);
        _statusBar.Controls.Add(_btnToggleLog, 3, 0);

        _logDrawer = new System.Windows.Forms.Panel
        {
            Dock = DockStyle.Top,
            Height = 148,
            Visible = false,
            Padding = new Padding(0, 6, 0, 0),
            Margin = new Padding(0)
        };

        var logHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 28,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0)
        };
        logHeader.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));

        var lblLogTitle = new System.Windows.Forms.Label
        {
            Text = "通讯与校验日志",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        _btnClearLog = CreateButton("清空", TTypeMini.Default);
        _btnClearLog.Margin = new Padding(0, 1, 0, 1);
        _btnClearLog.Click += (_, _) => _txtLog.Clear();

        logHeader.Controls.Add(lblLogTitle, 0, 0);
        logHeader.Controls.Add(_btnClearLog, 1, 0);

        _txtLog = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 9f)
        };

        _logDrawer.Controls.Add(_txtLog);
        _logDrawer.Controls.Add(logHeader);

        bottomStack.Controls.Add(_statusBar, 0, 0);
        bottomStack.Controls.Add(_logDrawer, 0, 1);
        _bottomSection.Controls.Add(bottomStack);

        _rootLayout.Controls.Add(_topArea, 0, 0);
        _rootLayout.Controls.Add(_gridSection, 0, 1);
        _rootLayout.Controls.Add(_bottomSection, 0, 2);
        Controls.Add(_rootLayout);

        // Critical: register 96-DPI design baseline BEFORE ResumeLayout so WinForms scales all controls accurately on 125%/150%/175%/200% DPI
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(false);
        PerformLayout();
    }

    private void ClampToWorkingArea()
    {
        var work = Screen.FromControl(this).WorkingArea;
        if (Width > work.Width - 20 || Height > work.Height - 20)
        {
            Width = Math.Min(Width, Math.Max(MinimumSize.Width, work.Width - 40));
            Height = Math.Min(Height, Math.Max(MinimumSize.Height, work.Height - 40));
            CenterToScreen();
        }
    }

    private static AntdUI.Button CreateButton(string text, TTypeMini type) => new()
    {
        Text = text,
        Type = type,
        Dock = DockStyle.Fill,
        WaveSize = 0,
        Radius = 4,
        Margin = new Padding(0, 1, 6, 1)
    };

    private static AntdUI.Input CreateInput(string placeholder) => new()
    {
        PlaceholderText = placeholder,
        Dock = DockStyle.Fill,
        WaveSize = 0,
        Radius = 4,
        Margin = new Padding(0, 1, 8, 1)
    };

    private static AntdUI.Select CreateSelect(bool isDropdownOnly, string placeholder = "") => new()
    {
        List = isDropdownOnly,
        MaxCount = 10,
        ListAutoWidth = true,
        PlaceholderText = placeholder,
        Dock = DockStyle.Fill,
        WaveSize = 0,
        Radius = 4,
        Margin = new Padding(0, 1, 8, 1)
    };

    private static System.Windows.Forms.Label MakeFieldLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft,
        Margin = new Padding(0, 0, 6, 0)
    };

    private static System.Windows.Forms.Label MakeDecoderLabel(string text) => new()
    {
        Text = text,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft,
        AutoEllipsis = true,
        Font = new Font("Consolas", 8.8f),
        Margin = new Padding(0)
    };

    private void ToggleAdvancedPanel()
    {
        _advancedRow.Visible = !_advancedRow.Visible;
        _btnAdvanced.Text = _advancedRow.Visible ? "高级设置 ▴" : "高级设置 ▾";
    }

    private void ToggleLogDrawer()
    {
        _logDrawer.Visible = !_logDrawer.Visible;
        _btnToggleLog.Text = _logDrawer.Visible ? "日志 ▾" : "日志 ▴";
    }

    private void ToggleTheme()
    {
        AntdUI.Config.IsDark = !AntdUI.Config.IsDark;
        ApplyTheme();
        PersistCurrentSettings(includeRecentHistory: false);
    }

    private void ApplyTheme()
    {
        bool dark = AntdUI.Config.IsDark;
        _btnTheme.Text = dark ? "浅色主题" : "深色主题";
        Win32ThemeHelper.ApplyTitleBarTheme(this, dark);

        Color bgWindow = AntdUI.Style.Get(Colour.BgBase);
        Color bgSubtle = AntdUI.Style.Get(Colour.BgContainer);
        Color textPrimary = AntdUI.Style.Get(Colour.Text);
        Color textSecondary = AntdUI.Style.Get(Colour.TextSecondary);

        BackColor = bgWindow;
        ForeColor = textPrimary;

        _rootLayout.BackColor = bgWindow;
        _topArea.BackColor = bgWindow;
        _advancedRow.BackColor = bgSubtle;
        _gridSection.BackColor = bgWindow;
        _bottomSection.BackColor = bgWindow;
        _statusBar.BackColor = bgSubtle;
        _logDrawer.BackColor = bgWindow;
        _decoderBar.BackColor = bgSubtle;

        _lblStats.ForeColor = textSecondary;
        _lblProtocolHint.ForeColor = textSecondary;
        _txtLog.BackColor = bgSubtle;
        _txtLog.ForeColor = textPrimary;

        foreach (Control c in _decoderBar.Controls)
        {
            c.ForeColor = textPrimary;
        }

        RefreshProtocolBadgeColor(null);
        Invalidate(true);
    }

    private void RefreshProtocolBadgeColor(ProbeResult? probe)
    {
        bool dark = AntdUI.Config.IsDark;
        if (probe == null)
        {
            _lblProtocolBadge.ForeColor = AntdUI.Style.Get(Colour.TextSecondary);
            return;
        }

        if (!probe.Success)
        {
            _lblProtocolBadge.ForeColor = dark ? Color.FromArgb(255, 120, 117) : Color.FromArgb(207, 19, 34);
        }
        else if (probe.ActiveProtocol is ActiveProtocolKind.S7CommPlus or ActiveProtocolKind.S7CommPlusLegacy)
        {
            _lblProtocolBadge.ForeColor = dark ? Color.FromArgb(115, 209, 61) : Color.FromArgb(56, 158, 13);
        }
        else if (probe.ActiveProtocol == ActiveProtocolKind.OpcUa)
        {
            _lblProtocolBadge.ForeColor = dark ? Color.FromArgb(92, 219, 211) : Color.FromArgb(8, 151, 156);
        }
        else
        {
            _lblProtocolBadge.ForeColor = dark ? Color.FromArgb(105, 177, 255) : Color.FromArgb(22, 119, 255);
        }
    }

    private void UpdateDryRunVisuals()
    {
        bool dryRun = _chkDryRun.Checked;
        if (dryRun)
        {
            _btnCompareWrite.Text = _symbolicDiffPrepared ? "② 执行只读演练 (不写PLC)" : "② 对比并演练 (只读不写)";
            _btnCompareWrite.Type = TTypeMini.Warn;
        }
        else
        {
            _btnCompareWrite.Text = _symbolicDiffPrepared ? "② 确认写回已勾选变量" : "② 对比在线值并写回";
            _btnCompareWrite.Type = _btnCompareWrite.Enabled ? TTypeMini.Primary : TTypeMini.Default;
        }
    }

    private void LoadRecentHistoryIntoUi()
    {
        _suppressHistoryFill = true;
        try
        {
            string currentIp = _cmbIp.Text ?? string.Empty;
            _recentHistory = _storage.LoadRecentHistory();
            _cmbIp.Items.Clear();
            foreach (var item in _recentHistory)
            {
                _cmbIp.Items.Add(item.Ip);
            }
            if (!string.IsNullOrWhiteSpace(currentIp))
            {
                _cmbIp.Text = currentIp;
            }
        }
        finally
        {
            _suppressHistoryFill = false;
        }
    }

    private void ApplySavedSettingsToUi(UserSettings s)
    {
        _suppressHistoryFill = true;
        try
        {
            _cmbIp.Text = string.IsNullOrWhiteSpace(s.LastIp) ? "192.168.0.1" : s.LastIp;
            _txtDbExpr.Text = string.IsNullOrWhiteSpace(s.LastDbExpression) ? "100" : s.LastDbExpression;
            _cmbProtocol.SelectedIndex = ProtocolModeCatalog.IndexOf(s.LastMode);
            _txtRack.Text = s.LastRack?.ToString() ?? string.Empty;
            _txtSlot.Text = s.LastSlot?.ToString() ?? string.Empty;
            _txtUser.Text = s.LastUsername ?? string.Empty;
            _txtByteLen.Text = Math.Max(0, s.LastRawByteLength).ToString();
            _txtOpcUaPort.Text = (s.LastOpcUaPort > 0 ? s.LastOpcUaPort : 4840).ToString();
            _cmbOpcUaPolicy.SelectedIndex = OpcUaPolicyToIndex(s.LastOpcUaSecurityPolicy);
            _chkDryRun.Checked = s.DryRunEnabled;
            _advancedRow.Visible = s.AdvancedExpanded;
            _btnAdvanced.Text = _advancedRow.Visible ? "高级设置 ▴" : "高级设置 ▾";
            _lastBackupDirectory = s.LastBackupDirectory ?? string.Empty;
            OnProtocolSelectionChanged();
        }
        finally
        {
            _suppressHistoryFill = false;
        }
    }

    private void PersistCurrentSettings(bool includeRecentHistory)
    {
        var cfg = BuildConnectionConfig();
        var settings = new UserSettings
        {
            LastIp = cfg.Ip,
            LastDbExpression = cfg.DbExpression,
            LastMode = cfg.Mode,
            LastRack = cfg.Rack,
            LastSlot = cfg.Slot,
            LastUsername = cfg.Username,
            LastRawByteLength = cfg.RawByteLength,
            LastOpcUaPort = cfg.OpcUaPort,
            LastOpcUaSecurityPolicy = cfg.OpcUaSecurityPolicy,
            DryRunEnabled = _chkDryRun.Checked,
            IsDarkTheme = AntdUI.Config.IsDark,
            AdvancedExpanded = _advancedRow.Visible,
            LastBackupDirectory = _lastBackupDirectory
        };
        _storage.SaveUserSettings(settings);

        if (includeRecentHistory && !string.IsNullOrWhiteSpace(cfg.Ip))
        {
            _storage.SaveRecentHistory(cfg);
            LoadRecentHistoryIntoUi();
            _cmbIp.Text = cfg.Ip;
        }
    }

    private void OnRecentIpSelected(object? sender, IntEventArgs e)
    {
        if (_suppressHistoryFill) return;
        if (e.Value >= 0 && e.Value < _recentHistory.Count)
        {
            var rec = _recentHistory[e.Value];
            _txtDbExpr.Text = rec.DbExpression;
            _cmbProtocol.SelectedIndex = ProtocolModeCatalog.IndexOf(rec.Mode);
            _txtRack.Text = rec.Rack?.ToString() ?? string.Empty;
            _txtSlot.Text = rec.Slot?.ToString() ?? string.Empty;
            _txtUser.Text = rec.Username ?? string.Empty;
            _txtByteLen.Text = Math.Max(0, rec.RawByteLength).ToString();
            _txtOpcUaPort.Text = (rec.OpcUaPort > 0 ? rec.OpcUaPort : 4840).ToString();
            _cmbOpcUaPolicy.SelectedIndex = OpcUaPolicyToIndex(rec.OpcUaSecurityPolicy);
            OnProtocolSelectionChanged();
        }
    }

    private void OnProtocolSelectionChanged()
    {
        var opt = ProtocolModeCatalog.GetByIndex(_cmbProtocol.SelectedIndex);
        _lblProtocolHint.Text = opt.ShortHint;
        _txtDbExpr.PlaceholderText = opt.Mode == ProtocolMode.OpcUa
            ? "DB符号名 (如 RecipeDB) / 100 / 点「浏览DB」"
            : opt.SupportsSymbolicDbNames
                ? "100 / 100-103 / DB符号名"
                : "100 / 100,101 / 100-103";

        if (!_isBusy && _allSymbolicItems.Count == 0 && _rawDbStore.Count == 0)
        {
            _lblStats.Text = $"当前挡位：{opt.ShortHint}";
        }
    }

    private static int OpcUaPolicyToIndex(string? policy) => (policy ?? "Auto").Trim().ToLowerInvariant() switch
    {
        "none" => 1,
        "signandencrypt" or "secure" => 2,
        _ => 0
    };

    private static string IndexToOpcUaPolicy(int idx) => idx switch
    {
        1 => "None",
        2 => "SignAndEncrypt",
        _ => "Auto"
    };

    private ConnectionConfig BuildConnectionConfig()
    {
        short? rack = short.TryParse(_txtRack.Text?.Trim(), out short r) ? r : null;
        short? slot = short.TryParse(_txtSlot.Text?.Trim(), out short s) ? s : null;
        int byteLen = int.TryParse(_txtByteLen.Text?.Trim(), out int bl) && bl >= 0 ? bl : 0;
        int opcUaPort = int.TryParse(_txtOpcUaPort.Text?.Trim(), out int port) && port is > 0 and <= 65535 ? port : 4840;
        var mode = ProtocolModeCatalog.GetByIndex(_cmbProtocol.SelectedIndex).Mode;

        return new ConnectionConfig
        {
            Ip = _cmbIp.Text?.Trim() ?? string.Empty,
            DbExpression = _txtDbExpr.Text?.Trim() ?? string.Empty,
            Mode = mode,
            Rack = rack,
            Slot = slot,
            Username = _txtUser.Text?.Trim() ?? string.Empty,
            Password = _txtPass.Text ?? string.Empty,
            RawByteLength = byteLen,
            OpcUaPort = opcUaPort,
            OpcUaSecurityPolicy = IndexToOpcUaPolicy(_cmbOpcUaPolicy.SelectedIndex),
            ProbeTimeoutMs = 2000,
            OperationTimeoutMs = 5000
        };
    }

    // =========================================================================
    // Workflow 0: Browse PLC DB Catalog (S7CommPlus TLS/Legacy & OPC UA)
    // =========================================================================
    private async Task RunBrowseDbsWorkflowAsync()
    {
        var cfg = BuildConnectionConfig();
        if (string.IsNullOrWhiteSpace(cfg.Ip))
        {
            AntdUI.Message.warn(this, "请先输入 PLC IP 地址（或 opc.tcp:// 地址）");
            return;
        }

        PersistCurrentSettings(includeRecentHistory: true);
        BeginBusy($"正在连接 {cfg.Ip} 浏览 PLC 数据块列表...");
        try
        {
            var ct = _activeCts!.Token;
            using var session = await _probeService.ConnectAsync(cfg, AppendLog, ct);
            if (!session.Probe.Success)
            {
                UpdateProtocolBadge(session.Probe);
                AntdUI.Message.error(this, session.Probe.ErrorMessage);
                return;
            }

            UpdateProtocolBadge(session.Probe);
            if (!session.IsSymbolic)
            {
                AntdUI.Message.info(this, "传统原始字节模式（PUT/GET / 300 / 400 / 200 SMART）不支持在线浏览符号列表，请直接输入 DB 号（如 100 或 100-103）。");
                return;
            }

            SetProgress(0.5f, "正在读取 PLC 可访问数据块目录...");
            var catalog = await session.SymbolicClient!.ListDatablocksAsync(ct);
            SetProgress(1f, $"已发现 {catalog.Count} 个可访问数据块");
            AppendLog($"[{session.Probe.ProtocolKey}] 浏览到 {catalog.Count} 个数据块。");

            if (catalog.Count == 0)
            {
                AntdUI.Message.warn(this, "未发现可访问的数据块（若为 OPC UA 模式，请检查 TIA Portal 中 DB 属性是否已勾选「可从 OPC UA 访问」）。");
                return;
            }

            var picked = SafetyDialogs.ShowDbCatalogPicker(this, session.Probe.DisplayBadge, catalog);
            if (picked != null && picked.Count > 0)
            {
                _txtDbExpr.Text = string.Join(",", picked.Select(d => d.ExpressionToken));
                AppendLog($"已选定数据块：{_txtDbExpr.Text}");
                AntdUI.Message.success(this, $"已填入 {picked.Count} 个数据块，点击「① 一键读取」即可备份。");
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog("用户已取消浏览 DB 操作。");
            AntdUI.Message.info(this, "操作已取消");
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 浏览 DB 列表失败：{ex.Message}");
            AntdUI.Message.error(this, $"浏览失败：{ex.Message}");
        }
        finally
        {
            EndBusy();
        }
    }

    // =========================================================================
    // Workflow 1: One-Click Read & Auto Backup
    // =========================================================================
    private async Task RunReadWorkflowAsync()
    {
        var cfg = BuildConnectionConfig();
        if (string.IsNullOrWhiteSpace(cfg.Ip))
        {
            AntdUI.Message.warn(this, "请先输入 PLC IP 地址（或 opc.tcp:// 地址）");
            return;
        }
        bool allowSym = ProtocolModeCatalog.GetOption(cfg.Mode).SupportsSymbolicDbNames;
        if (!DbExpressionParser.TryParseTargets(cfg.DbExpression, allowSym, out var dbTargets, out string parseErr))
        {
            AntdUI.Message.error(this, parseErr);
            return;
        }

        PersistCurrentSettings(includeRecentHistory: true);
        BeginBusy($"正在探测并连接 {cfg.Ip}...");
        try
        {
            var ct = _activeCts!.Token;
            using var session = await _probeService.ConnectAsync(cfg, AppendLog, ct);
            if (!session.Probe.Success)
            {
                UpdateProtocolBadge(session.Probe);
                AntdUI.Message.error(this, session.Probe.ErrorMessage);
                return;
            }

            UpdateProtocolBadge(session.Probe);
            _storage.SaveRecentHistory(cfg);
            LoadRecentHistoryIntoUi();
            _cmbIp.Text = cfg.Ip;

            _symbolicDiffPrepared = false;
            var progress = new Progress<(int done, int total, string msg)>(p =>
            {
                float ratio = p.total > 0 ? Math.Clamp(p.done / (float)p.total, 0f, 1f) : 0f;
                SetProgress(ratio, p.msg);
            });

            if (session.IsSymbolic)
            {
                SwitchViewMode(rawMode: false);
                _symbolicBackups.Clear();
                _lastOnlineSymbolicByTarget.Clear();
                _allSymbolicItems.Clear();

                for (int i = 0; i < dbTargets.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var target = dbTargets[i];
                    SetProgress(i / (float)dbTargets.Count, $"正在读取 {target.DisplayText} ({i + 1}/{dbTargets.Count})...");

                    var (snap, items) = await _symbolicService.ReadTargetAsync(session.SymbolicClient!, target, AppendLog, ct);
                    _symbolicBackups[snap.TargetKey] = snap;
                    _allSymbolicItems.AddRange(items);
                }

                SetProgress(1f, $"读取完成，共 {_allSymbolicItems.Count} 个变量（未存档，可直接写回或点手动存档）");
                _currentPage = 1;
                RefreshActiveGrid();
                AntdUI.Message.success(this, $"读取完成：共 {dbTargets.Count} 个 DB，{_allSymbolicItems.Count} 个变量（未存档）");
            }
            else
            {
                if (dbTargets.Any(t => !t.IsNumeric))
                {
                    AntdUI.Message.error(this, "当前已通过传统原始字节协议连接，只支持数字 DB 号（例如 100 或 100-103），不支持符号 DB 名。");
                    return;
                }

                var dbNumbers = dbTargets.Select(t => t.DbNumber!.Value).ToList();
                SwitchViewMode(rawMode: true);
                _rawDbStore.Clear();

                for (int i = 0; i < dbNumbers.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    int db = dbNumbers[i];
                    var (meta, data) = await _rawService.ReadDbAsync(
                        session.RawClient!, db, cfg.RawByteLength, progress, AppendLog, ct);
                    _rawDbStore[db] = (meta, data, null, false, false);
                }

                PopulateRawDbPicker(dbNumbers);
                SetProgress(1f, $"原始字节读取完成（共 {dbNumbers.Count} 个 DB，未存档）");
                AntdUI.Message.success(this, $"原始字节读取完成：共 {dbNumbers.Count} 个 DB（未存档）");
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog("用户已取消读取操作。");
            AntdUI.Message.info(this, "操作已取消");
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 读取失败：{ex.Message}");
            AntdUI.Message.error(this, $"读取失败：{ex.Message}");
        }
        finally
        {
            EndBusy();
        }
    }

    private string ResolveInitialBackupDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_lastBackupDirectory) && Directory.Exists(_lastBackupDirectory))
            return _lastBackupDirectory;
        if (Directory.Exists(_storage.BackupsDirectory))
            return _storage.BackupsDirectory;
        return AppContext.BaseDirectory;
    }

    // =========================================================================
    // Workflow 1b: Manual Archive to Custom Path (.json or .bin)
    // =========================================================================
    private async Task SaveCurrentBackupAsync()
    {
        if (!_isRawViewMode && _symbolicBackups.Count == 0)
        {
            AntdUI.Message.warn(this, "当前表格没有可存档的符号数据，请先读取 PLC。");
            return;
        }
        if (_isRawViewMode && _rawDbStore.Count == 0)
        {
            AntdUI.Message.warn(this, "当前表格没有可存档的原始字节数据，请先读取 PLC。");
            return;
        }

        string initialDir = ResolveInitialBackupDirectory();

        try
        {
            if (!_isRawViewMode)
            {
                if (_symbolicBackups.Count == 1)
                {
                    var snap = _symbolicBackups.Values.First();
                    using var sfd = new SaveFileDialog
                    {
                        Title = "手动存档（自定义保存路径）",
                        InitialDirectory = initialDir,
                        FileName = _storage.BuildDefaultSymbolicFileName(snap),
                        Filter = "S7 符号备份 (*.json)|*.json|所有文件 (*.*)|*.*",
                        DefaultExt = "json",
                        OverwritePrompt = true
                    };
                    if (sfd.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(sfd.FileName))
                        return;

                    string savedPath = await _storage.SaveSymbolicBackupToPathAsync(snap, sfd.FileName, isPreWrite: false);
                    _lastBackupDirectory = Path.GetDirectoryName(savedPath) ?? _lastBackupDirectory;
                    PersistCurrentSettings(includeRecentHistory: false);

                    foreach (var item in _allSymbolicItems)
                    {
                        if (item.Status == DiffStatus.Read)
                        {
                            item.StatusDetail = "已存档";
                        }
                    }
                    BindCurrentPage();
                    AppendLog($"[手动存档] {snap.TargetKey} 已保存至 {savedPath} (CRC32={snap.Crc32})");
                    AntdUI.Message.success(this, $"已存档：{Path.GetFileName(savedPath)}");
                }
                else
                {
                    using var fbd = new System.Windows.Forms.FolderBrowserDialog
                    {
                        Description = $"选择存档目录（将保存全部 {_symbolicBackups.Count} 个 DB 符号备份）",
                        UseDescriptionForTitle = true,
                        InitialDirectory = initialDir
                    };
                    if (fbd.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(fbd.SelectedPath))
                        return;

                    int savedCount = 0;
                    foreach (var kv in _symbolicBackups.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        string savedPath = await _storage.SaveSymbolicBackupToDirectoryAsync(kv.Value, fbd.SelectedPath, isPreWrite: false);
                        AppendLog($"[手动存档] {kv.Key} 已保存至 {savedPath} (CRC32={kv.Value.Crc32})");
                        savedCount++;
                    }
                    _lastBackupDirectory = fbd.SelectedPath;
                    PersistCurrentSettings(includeRecentHistory: false);

                    foreach (var item in _allSymbolicItems)
                    {
                        if (item.Status == DiffStatus.Read)
                        {
                            item.StatusDetail = "已存档";
                        }
                    }
                    BindCurrentPage();
                    AntdUI.Message.success(this, $"已存档 {savedCount} 个 DB 至 {fbd.SelectedPath}");
                }
            }
            else
            {
                if (_rawDbStore.Count == 1)
                {
                    var entry = _rawDbStore.Values.First();
                    using var sfd = new SaveFileDialog
                    {
                        Title = "手动存档（自定义保存路径）",
                        InitialDirectory = initialDir,
                        FileName = _storage.BuildDefaultRawFileName(entry.Meta),
                        Filter = "S7 原始字节备份 (*.bin)|*.bin|所有文件 (*.*)|*.*",
                        DefaultExt = "bin",
                        OverwritePrompt = true
                    };
                    if (sfd.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(sfd.FileName))
                        return;

                    string savedPath = await _storage.SaveRawBackupToPathAsync(entry.Meta, entry.BackupData, sfd.FileName, isPreWrite: false);
                    _lastBackupDirectory = Path.GetDirectoryName(savedPath) ?? _lastBackupDirectory;
                    PersistCurrentSettings(includeRecentHistory: false);

                    AppendLog($"[手动存档] DB{entry.Meta.DbNumber} 已保存至 {savedPath} (含 .meta.json，CRC32={entry.Meta.Crc32})");
                    AntdUI.Message.success(this, $"已存档：{Path.GetFileName(savedPath)}");
                }
                else
                {
                    using var fbd = new System.Windows.Forms.FolderBrowserDialog
                    {
                        Description = $"选择存档目录（将保存全部 {_rawDbStore.Count} 个 DB 原始字节备份）",
                        UseDescriptionForTitle = true,
                        InitialDirectory = initialDir
                    };
                    if (fbd.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(fbd.SelectedPath))
                        return;

                    int savedCount = 0;
                    foreach (var kv in _rawDbStore.OrderBy(k => k.Key))
                    {
                        string savedPath = await _storage.SaveRawBackupToDirectoryAsync(kv.Value.Meta, kv.Value.BackupData, fbd.SelectedPath, isPreWrite: false);
                        AppendLog($"[手动存档] DB{kv.Key} 已保存至 {savedPath} (CRC32={kv.Value.Meta.Crc32})");
                        savedCount++;
                    }
                    _lastBackupDirectory = fbd.SelectedPath;
                    PersistCurrentSettings(includeRecentHistory: false);
                    AntdUI.Message.success(this, $"已存档 {savedCount} 个 DB 至 {fbd.SelectedPath}");
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 手动存档失败：{ex.Message}");
            AntdUI.Message.error(this, $"存档失败：{ex.Message}");
        }
    }

    private void ClearTableData()
    {
        if (_isBusy) return;

        _symbolicBackups.Clear();
        _lastOnlineSymbolicByTarget.Clear();
        _allSymbolicItems.Clear();
        _filteredSymbolicItems.Clear();
        _symbolicDiffPrepared = false;

        _rawDbStore.Clear();
        _currentRawDbNumber = 0;
        _allHexRows.Clear();
        _filteredHexRows.Clear();
        _selectedByteOffset = 0;
        _cmbRawDbPicker.Items.Clear();
        _cmbRawDbPicker.Visible = false;

        _lblDecoderOffset.Text = "偏移: +0000";
        _lblDecoderBool.Text = "Bool[0..7]: —";
        _lblDecoderByte.Text = "Byte: —";
        _lblDecoderInt16.Text = "Int16: —";
        _lblDecoderUInt16.Text = "UInt16: —";
        _lblDecoderDInt.Text = "DInt32: —";
        _lblDecoderReal.Text = "Real: —";

        _currentPage = 1;
        _pagination.Total = 0;
        _pagination.Current = 1;
        _progress.Value = 0f;

        _symbolicTable.DataSource = null;
        _hexTable.DataSource = null;

        UpdateActionStates();
        UpdateStatsSummary();
        AppendLog("已清空当前表格数据。");
        AntdUI.Message.info(this, "表格已清空");
    }

    // =========================================================================
    // Workflow 2: Load Local Backup (.json or .bin)
    // =========================================================================
    private async Task LoadLocalBackupAsync()
    {
        using var ofd = new OpenFileDialog
        {
            Title = "选择本地备份文件（支持多选同类型 DB 备份）",
            InitialDirectory = ResolveInitialBackupDirectory(),
            Filter = "S7 备份文件 (*.json;*.bin)|*.json;*.bin|符号备份 (*.json)|*.json|原始字节备份 (*.bin)|*.bin",
            Multiselect = true
        };

        if (ofd.ShowDialog(this) != DialogResult.OK || ofd.FileNames.Length == 0)
            return;

        string? pickedDir = Path.GetDirectoryName(ofd.FileNames[0]);
        if (!string.IsNullOrWhiteSpace(pickedDir))
        {
            _lastBackupDirectory = pickedDir;
            PersistCurrentSettings(includeRecentHistory: false);
        }

        BeginBusy("正在校验并加载本地备份...");
        try
        {
            var ct = _activeCts!.Token;
            var loadedList = new List<LoadedBackupResult>();
            foreach (string file in ofd.FileNames)
            {
                var loaded = await _storage.LoadBackupAsync(file, ct);
                loadedList.Add(loaded);
                AppendLog($"[防线2·CRC校验通过] 已加载备份：{Path.GetFileName(file)} | IP={loaded.Snapshot.PlcIp} | DB{loaded.Snapshot.DbNumber} | CRC32={loaded.Snapshot.Crc32}");
            }

            bool hasRaw = loadedList.Any(x => x.IsRawBinary);
            bool hasSym = loadedList.Any(x => !x.IsRawBinary);
            if (hasRaw && hasSym)
            {
                AntdUI.Message.warn(this, "不能同时混选符号备份 (.json) 与原始字节备份 (.bin)，请分开加载。");
                return;
            }

            _symbolicDiffPrepared = false;
            var first = loadedList[0].Snapshot;
            if (string.IsNullOrWhiteSpace(_cmbIp.Text) && !string.IsNullOrWhiteSpace(first.PlcIp))
            {
                _cmbIp.Text = first.PlcIp;
            }
            _txtDbExpr.Text = string.Join(",", loadedList
                .Select(x => x.Snapshot.DbNumber > 0 ? x.Snapshot.DbNumber.ToString() : x.Snapshot.TargetKey)
                .Distinct(StringComparer.OrdinalIgnoreCase));

            if (hasSym)
            {
                SwitchViewMode(rawMode: false);
                _symbolicBackups.Clear();
                _lastOnlineSymbolicByTarget.Clear();
                _allSymbolicItems.Clear();

                foreach (var loaded in loadedList)
                {
                    var snap = loaded.Snapshot;
                    _symbolicBackups[snap.TargetKey] = snap;
                    foreach (var item in snap.Items)
                    {
                        _allSymbolicItems.Add(new SymbolicVariableItem
                        {
                            Selected = false,
                            DbNumber = snap.DbNumber,
                            DbSymbolName = snap.DbSymbolName ?? string.Empty,
                            Path = item.Path,
                            TypeName = item.TypeName,
                            OffsetDisplay = item.OffsetDisplay ?? string.Empty,
                            DatatypeId = item.DatatypeId,
                            SoftdatatypeId = item.SoftdatatypeId,
                            BackupValueText = item.ValueText,
                            BackupRawBase64 = item.RawBase64,
                            OnlineValueText = "（待在线对比）",
                            Status = DiffStatus.Read,
                            StatusDetail = "本地备份，待对比"
                        });
                    }
                }
                _currentPage = 1;
                RefreshActiveGrid();
                AntdUI.Message.success(this, $"备份校验通过：已加载 {_symbolicBackups.Count} 个 DB，{_allSymbolicItems.Count} 个变量");
            }
            else
            {
                SwitchViewMode(rawMode: true);
                _rawDbStore.Clear();
                var dbs = new List<int>();
                foreach (var loaded in loadedList)
                {
                    int db = loaded.Snapshot.DbNumber;
                    dbs.Add(db);
                    _rawDbStore[db] = (loaded.Snapshot, loaded.RawBytes, null, false, false);
                }
                PopulateRawDbPicker(dbs.Distinct().OrderBy(x => x).ToList());
                AntdUI.Message.success(this, $"原始字节备份 CRC32 校验通过：已加载 {dbs.Count} 个 DB");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[防线2·加载拦截] {ex.Message}");
            AntdUI.Message.error(this, ex.Message);
        }
        finally
        {
            EndBusy();
        }
    }

    // =========================================================================
    // Workflow 3: Online Compare + Anti-Cross-PLC + Dry-Run + PreWrite + Write + Readback
    // =========================================================================
    private async Task RunCompareAndWriteWorkflowAsync()
    {
        var cfg = BuildConnectionConfig();
        if (string.IsNullOrWhiteSpace(cfg.Ip))
        {
            AntdUI.Message.warn(this, "请先输入目标 PLC IP 地址");
            return;
        }

        if (!_isRawViewMode && _symbolicBackups.Count == 0)
        {
            AntdUI.Message.warn(this, "当前没有可用的符号备份数据，请先读取或加载备份。");
            return;
        }
        if (_isRawViewMode && _rawDbStore.Count == 0)
        {
            AntdUI.Message.warn(this, "当前没有可用的原始字节备份数据，请先读取或加载备份。");
            return;
        }

        bool dryRun = _chkDryRun.Checked;
        PersistCurrentSettings(includeRecentHistory: true);
        BeginBusy(dryRun ? "演练模式：正在连接目标 PLC 并进行在线对比..." : "正在连接目标 PLC 并拉取在线值进行对比...");

        try
        {
            var ct = _activeCts!.Token;
            using var session = await _probeService.ConnectAsync(cfg, AppendLog, ct);
            if (!session.Probe.Success)
            {
                UpdateProtocolBadge(session.Probe);
                AntdUI.Message.error(this, session.Probe.ErrorMessage);
                return;
            }

            UpdateProtocolBadge(session.Probe);

            var progress = new Progress<(int done, int total, string msg)>(p =>
            {
                float ratio = p.total > 0 ? Math.Clamp(p.done / (float)p.total, 0f, 1f) : 0f;
                SetProgress(ratio, p.msg);
            });

            if (!_isRawViewMode)
            {
                if (!session.IsSymbolic)
                {
                    AntdUI.Message.error(this, "当前备份为符号模式，但目标 PLC 仅通过传统原始字节协议连上，无法按符号路径恢复！");
                    return;
                }

                var firstSnap = _symbolicBackups.Values.First();
                if (!SymbolicSyncService.AreBackupAndClientCompatible(firstSnap.Protocol, session.SymbolicClient!.ProtocolKey))
                {
                    AntdUI.Message.error(this,
                        $"备份协议 ({firstSnap.Protocol}) 与当前连接协议 ({session.SymbolicClient.ProtocolKey}) 载荷格式不兼容，请在协议下拉框切换回对应模式后再写回！");
                    return;
                }

                var mismatch = _storage.CheckDeviceFingerprint(
                    firstSnap, cfg.Ip, session.SymbolicClient.CpuInfo, session.SymbolicClient.CpuSerial);
                if (mismatch.HasMismatch)
                {
                    AppendLog($"[防线2·防串机拦截] {mismatch.Reason}");
                    if (!SafetyDialogs.ShowCrossPlcWarning(this, mismatch))
                    {
                        AppendLog("[防线2·防串机拦截] 用户已取消跨设备写入操作。");
                        return;
                    }
                    AppendLog("[防线2·防串机放行] 用户已勾选二次确认，继续执行。");
                }

                if (!_symbolicDiffPrepared)
                {
                    _lastOnlineSymbolicByTarget.Clear();
                    var diffAll = new List<SymbolicVariableItem>();
                    var orderedKeys = _symbolicBackups.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

                    for (int i = 0; i < orderedKeys.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        string key = orderedKeys[i];
                        var snap = _symbolicBackups[key];
                        DbTarget target = snap.DbNumber > 0
                            ? DbTarget.FromNumber(snap.DbNumber)
                            : DbTarget.FromSymbol(snap.DbSymbolName ?? key);

                        SetProgress(i / (float)orderedKeys.Count, $"正在拉取 {key} 在线结构与数值...");
                        var online = await session.SymbolicClient.ReadTargetAsync(target, ct);
                        _lastOnlineSymbolicByTarget[key] = online;
                        diffAll.AddRange(_symbolicService.ComputeDiff(snap, online));
                    }

                    _allSymbolicItems = diffAll;
                    _symbolicDiffPrepared = true;
                    _currentPage = 1;
                    RefreshActiveGrid();
                    UpdateDryRunVisuals();

                    int selCount = _allSymbolicItems.Count(x => x.Selected && DiffStatusHelper.IsWritableCandidate(x.Status));
                    int unchanged = _allSymbolicItems.Count(x => x.Status == DiffStatus.Unchanged);
                    int deleted = _allSymbolicItems.Count(x => x.Status == DiffStatus.Deleted);
                    int typeMis = _allSymbolicItems.Count(x => x.Status == DiffStatus.TypeMismatch);
                    int added = _allSymbolicItems.Count(x => x.Status == DiffStatus.Added);

                    AppendLog($"[防线3·在线Diff] 对比完成：待写回差异={selCount}，值一致跳过={unchanged}，已删除={deleted}，类型不匹配={typeMis}，新增={added}。");

                    if (selCount == 0)
                    {
                        SetProgress(1f, "所有有效变量值已与备份完全一致，无需写回");
                        AntdUI.Message.info(this, "对比完成：所有同名同类型变量与备份值一致，无需写回。");
                        return;
                    }

                    bool executeNow = SafetyDialogs.ShowSymbolicWriteConfirm(
                        this, session.Probe.DisplayBadge, selCount, unchanged, deleted, typeMis, added, dryRun);

                    if (!executeNow)
                    {
                        SetProgress(0f, "请在表格中调整待写项，完成后再次点击「② 确认写回已勾选变量」");
                        AppendLog("用户选择返回表格调整勾选范围。");
                        return;
                    }
                }
                else
                {
                    _lastOnlineSymbolicByTarget.Clear();
                    foreach (var kv in _symbolicBackups.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        ct.ThrowIfCancellationRequested();
                        var snap = kv.Value;
                        DbTarget target = snap.DbNumber > 0
                            ? DbTarget.FromNumber(snap.DbNumber)
                            : DbTarget.FromSymbol(snap.DbSymbolName ?? kv.Key);
                        _lastOnlineSymbolicByTarget[kv.Key] = await session.SymbolicClient.ReadTargetAsync(target, ct);
                    }
                }

                var summary = await _symbolicService.ExecuteRestoreByTargetAsync(
                    session.SymbolicClient,
                    _lastOnlineSymbolicByTarget,
                    _allSymbolicItems,
                    dryRun,
                    maxBatchSize: 150,
                    progress: progress,
                    log: AppendLog,
                    ct: ct);

                _symbolicDiffPrepared = false;
                UpdateDryRunVisuals();
                RefreshActiveGrid();
                SetProgress(1f, dryRun ? "演练完成（未下发写入）" : "写回与回读校验完成");

                if (dryRun)
                {
                    AntdUI.Message.info(this, $"演练完成：共模拟 {summary.DryRunPassedCount} 项通过（未向 PLC 写入任何数据）");
                }
                else
                {
                    AntdUI.Message.success(this,
                        $"恢复完成：校验一致 {summary.WrittenVerifiedCount}，被PLC刷新 {summary.WrittenRefreshedCount}，只读跳过 {summary.ReadOnlySkippedCount}");
                }
            }
            else
            {
                if (session.IsSymbolic)
                {
                    AntdUI.Message.warn(this, "当前为原始字节备份 (.bin)，请将协议切换为「原始字节模式」后再执行写回。");
                    return;
                }

                var firstMeta = _rawDbStore.Values.First().Meta;
                var mismatch = _storage.CheckDeviceFingerprint(
                    firstMeta, cfg.Ip, session.RawClient!.CpuInfo, session.RawClient.CpuSerial);
                if (mismatch.HasMismatch)
                {
                    AppendLog($"[防线2·防串机拦截] {mismatch.Reason}");
                    if (!SafetyDialogs.ShowCrossPlcWarning(this, mismatch))
                    {
                        AppendLog("[防线2·防串机拦截] 用户已取消跨设备原始字节写入。");
                        return;
                    }
                }

                var orderedDbs = _rawDbStore.Keys.OrderBy(k => k).ToList();
                foreach (int db in orderedDbs)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = _rawDbStore[db];
                    var diff = await _rawService.CompareWithOnlineAsync(session.RawClient, db, entry.BackupData, progress, AppendLog, ct);

                    if (diff.IsBlockedByShrink)
                    {
                        SafetyDialogs.ShowRawByteShrinkBlocked(this, diff);
                        return;
                    }

                    _rawDbStore[db] = (entry.Meta, entry.BackupData, diff.OnlineData, false, false);
                    _currentRawDbNumber = db;
                    RebuildHexRowsAndBind();

                    if (!SafetyDialogs.ShowRawByteHighRiskConfirm(this, diff, dryRun))
                    {
                        AppendLog($"用户取消了 DB{db} 的原始字节写回。");
                        return;
                    }

                    var writeRes = await _rawService.WriteWithReadbackAsync(
                        session.RawClient, diff, userConfirmedHighRisk: true, dryRun: dryRun, progress: progress, log: AppendLog, ct: ct);

                    _rawDbStore[db] = (entry.Meta, entry.BackupData, writeRes.PostReadData, !dryRun, dryRun);
                    RebuildHexRowsAndBind();
                }

                SetProgress(1f, dryRun ? "原始字节演练完成（未下发）" : "原始字节写回与回读校验完成");
                AntdUI.Message.success(this, dryRun ? "原始字节演练完成（未写入 PLC）" : "原始字节写回并回读校验完成！");
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog("用户已取消对比/写回操作。");
            AntdUI.Message.info(this, "操作已取消");
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 对比/写回失败：{ex.Message}");
            AntdUI.Message.error(this, $"操作失败：{ex.Message}");
        }
        finally
        {
            EndBusy();
        }
    }

    // =========================================================================
    // Grid Rendering, Pagination, Filtering & Hex Big-Endian Live Decoder
    // =========================================================================
    private void SwitchViewMode(bool rawMode)
    {
        _isRawViewMode = rawMode;
        _symbolicTable.Visible = !rawMode;
        _hexTable.Visible = rawMode;
        _decoderBar.Visible = rawMode;
        _cmbRawDbPicker.Visible = rawMode && _rawDbStore.Count > 1;
        _advCheckBar.Visible = !rawMode && _chkAdvFilter.Checked;
    }

    private void PopulateRawDbPicker(List<int> dbNumbers)
    {
        _cmbRawDbPicker.Items.Clear();
        foreach (int db in dbNumbers)
        {
            _cmbRawDbPicker.Items.Add($"DB{db}");
        }
        _cmbRawDbPicker.Visible = dbNumbers.Count > 1;
        if (dbNumbers.Count > 0)
        {
            _currentRawDbNumber = dbNumbers[0];
            _cmbRawDbPicker.SelectedIndex = 0;
            RebuildHexRowsAndBind();
        }
    }

    private void OnRawDbPickerChanged()
    {
        if (_cmbRawDbPicker.Text != null && _cmbRawDbPicker.Text.StartsWith("DB") &&
            int.TryParse(_cmbRawDbPicker.Text.Substring(2), out int db) &&
            _rawDbStore.ContainsKey(db))
        {
            _currentRawDbNumber = db;
            _currentPage = 1;
            RebuildHexRowsAndBind();
        }
    }

    private void RebuildHexRowsAndBind()
    {
        _allHexRows.Clear();
        if (_rawDbStore.TryGetValue(_currentRawDbNumber, out var entry))
        {
            for (int off = 0; off < entry.BackupData.Length; off += 16)
            {
                _allHexRows.Add(HexGridRow.Build(off, entry.BackupData, entry.OnlineData, entry.PostVerified, entry.IsDryRun));
            }
            UpdateDecoderBar(entry.BackupData, Math.Min(_selectedByteOffset, Math.Max(0, entry.BackupData.Length - 1)));
        }
        RefreshActiveGrid();
    }

    private void RefreshActiveGrid()
    {
        string keyword = _txtSearch.Text?.Trim() ?? string.Empty;
        int filterIdx = _cmbStatusFilter.SelectedIndex;

        if (!_isRawViewMode)
        {
            IEnumerable<SymbolicVariableItem> query = _allSymbolicItems;

            if (!string.IsNullOrEmpty(keyword))
            {
                query = query.Where(x =>
                    x.Path.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    x.TypeName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    x.OffsetDisplay.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    x.TargetKey.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            }

            query = filterIdx switch
            {
                1 => query.Where(x => x.Status == DiffStatus.Modified),
                2 => query.Where(x => x.Status is DiffStatus.WrittenVerified or DiffStatus.WrittenRefreshed or DiffStatus.DryRunPassed),
                3 => query.Where(x => x.Status is DiffStatus.Unchanged or DiffStatus.Deleted or DiffStatus.Added or DiffStatus.Unsupported or DiffStatus.SkippedUnchecked or DiffStatus.SkippedReadOnly),
                4 => query.Where(x => x.Status is DiffStatus.TypeMismatch or DiffStatus.WriteFailed),
                _ => query
            };

            _filteredSymbolicItems = query.ToList();
            _pagination.Total = _filteredSymbolicItems.Count;
        }
        else
        {
            IEnumerable<HexGridRow> query = _allHexRows;
            if (!string.IsNullOrEmpty(keyword))
            {
                string kw = keyword.TrimStart('+');
                query = query.Where(r =>
                    r.OffsetHex.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    r.Ascii.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            }
            if (filterIdx == 1)
            {
                query = query.Where(r => r.HasDiff);
            }
            _filteredHexRows = query.ToList();
            _pagination.Total = _filteredHexRows.Count;
        }

        int totalPages = Math.Max(1, (int)Math.Ceiling(_pagination.Total / (double)_pageSize));
        if (_currentPage > totalPages) _currentPage = totalPages;
        _pagination.Current = _currentPage;

        BindCurrentPage();
        UpdateStatsSummary();
    }

    private void BindCurrentPage()
    {
        int skip = (_currentPage - 1) * _pageSize;
        if (!_isRawViewMode)
        {
            var pageRows = _filteredSymbolicItems
                .Skip(skip)
                .Take(_pageSize)
                .Select(x => new SymbolicGridRow(x))
                .ToList();
            _symbolicTable.DataSource = pageRows;
        }
        else
        {
            var pageRows = _filteredHexRows
                .Skip(skip)
                .Take(_pageSize)
                .ToList();
            _hexTable.DataSource = pageRows;
        }
    }

    private Table.CellStyleInfo? OnSymbolicTableSetRowStyle(object sender, TableSetRowStyleEventArgs e)
    {
        if (e.Record is not SymbolicGridRow row) return null;
        bool dark = AntdUI.Config.IsDark;

        return row.Source.Status switch
        {
            DiffStatus.Modified => new Table.CellStyleInfo
            {
                BackColor = dark ? Color.FromArgb(52, 42, 20) : Color.FromArgb(255, 251, 235)
            },
            DiffStatus.TypeMismatch or DiffStatus.WriteFailed => new Table.CellStyleInfo
            {
                BackColor = dark ? Color.FromArgb(58, 24, 26) : Color.FromArgb(255, 241, 240)
            },
            DiffStatus.WrittenVerified => new Table.CellStyleInfo
            {
                BackColor = dark ? Color.FromArgb(22, 46, 28) : Color.FromArgb(246, 255, 237)
            },
            _ => null
        };
    }

    private Table.CellStyleInfo? OnHexTableSetRowStyle(object sender, TableSetRowStyleEventArgs e)
    {
        if (e.Record is HexGridRow row && row.HasDiff)
        {
            bool dark = AntdUI.Config.IsDark;
            return new Table.CellStyleInfo
            {
                BackColor = dark ? Color.FromArgb(52, 42, 20) : Color.FromArgb(255, 249, 230)
            };
        }
        return null;
    }

    private void OnHexTableCellClick(object sender, TableClickEventArgs e)
    {
        if (e.Record is not HexGridRow row) return;
        if (!_rawDbStore.TryGetValue(_currentRawDbNumber, out var entry)) return;

        int byteCol = e.ColumnIndex - 1;
        if (byteCol < 0 || byteCol > 15) byteCol = 0;

        int offset = row.BaseOffset + byteCol;
        if (offset >= entry.BackupData.Length) offset = Math.Max(0, entry.BackupData.Length - 1);
        _selectedByteOffset = offset;
        UpdateDecoderBar(entry.BackupData, offset);
    }

    private void UpdateDecoderBar(byte[] data, int offset)
    {
        var dec = BigEndianDecoder.Decode(data, offset);
        _lblDecoderOffset.Text = $"DB{_currentRawDbNumber}.DBB{dec.Offset} (+{dec.Offset:X4})";
        _lblDecoderBool.Text = $"Bool{dec.Bits}";
        _lblDecoderByte.Text = $"Byte: {dec.ByteHexDec}";
        _lblDecoderInt16.Text = $"Int16: {dec.Int16Text}";
        _lblDecoderUInt16.Text = $"UInt16: {dec.UInt16Text}";
        _lblDecoderDInt.Text = $"DInt32: {dec.DInt32Text}";
        _lblDecoderReal.Text = $"Real: {dec.RealText}";
    }

    private void SelectDiffOnly()
    {
        foreach (var item in _allSymbolicItems)
        {
            item.Selected = item.Status == DiffStatus.Modified;
        }
        BindCurrentPage();
        UpdateStatsSummary();
        AppendLog("已执行快捷勾选：仅勾选存在值差异的有效变量。");
    }

    private void InvertFilteredSelection()
    {
        foreach (var item in _filteredSymbolicItems)
        {
            if (DiffStatusHelper.IsWritableCandidate(item.Status))
            {
                item.Selected = !item.Selected;
            }
        }
        BindCurrentPage();
        UpdateStatsSummary();
        AppendLog($"已对当前筛选结果（{_filteredSymbolicItems.Count} 项）执行反选。");
    }

    private void UncheckFilteredItems()
    {
        int count = 0;
        foreach (var item in _filteredSymbolicItems)
        {
            if (item.Selected)
            {
                item.Selected = false;
                count++;
            }
        }
        BindCurrentPage();
        UpdateStatsSummary();
        AppendLog($"已按当前筛选条件批量取消勾选 {count} 个变量。");
    }

    private void BeginBusy(string statusText)
    {
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        _isBusy = true;
        _lblStats.Text = statusText;
        _progress.Value = 0.05f;
        _progress.State = TType.Info;
        _progress.Loading = true;
        UpdateActionStates();
    }

    private void EndBusy()
    {
        _isBusy = false;
        _progress.Loading = false;
        _progress.State = TType.None;
        UpdateActionStates();
        UpdateStatsSummary();
    }

    private void CancelCurrentOperation()
    {
        if (_activeCts != null && !_activeCts.IsCancellationRequested)
        {
            _activeCts.Cancel();
            AppendLog("正在请求取消当前异步操作...");
        }
    }

    private void UpdateActionStates()
    {
        _btnRead.Enabled = !_isBusy;
        _btnRead.Loading = _isBusy;
        _btnBrowseDbs.Enabled = !_isBusy;
        _btnLoadBackup.Enabled = !_isBusy;
        _btnCancel.Enabled = _isBusy;
        bool hasData = _isRawViewMode ? _rawDbStore.Count > 0 : _symbolicBackups.Count > 0;
        _btnCompareWrite.Enabled = !_isBusy && hasData;
        _btnSaveBackup.Enabled = !_isBusy && hasData;
        _btnClearTable.Enabled = !_isBusy && hasData;
        UpdateDryRunVisuals();
    }

    private void UpdateProtocolBadge(ProbeResult probe)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => UpdateProtocolBadge(probe));
            return;
        }
        _lblProtocolBadge.Text = probe.Success ? probe.DisplayBadge : "连接失败";
        RefreshProtocolBadgeColor(probe);
    }

    private void UpdateStatsSummary()
    {
        if (_isBusy) return;
        if (!_isRawViewMode)
        {
            if (_allSymbolicItems.Count == 0)
            {
                _lblStats.Text = "就绪 · 等待读取 PLC 或加载本地备份";
                return;
            }
            int diff = _allSymbolicItems.Count(x => x.Status == DiffStatus.Modified);
            int selected = _allSymbolicItems.Count(x => x.Selected);
            int verified = _allSymbolicItems.Count(x => x.Status == DiffStatus.WrittenVerified);
            _lblStats.Text = $"共 {_allSymbolicItems.Count:N0} 变量（筛选 {_filteredSymbolicItems.Count:N0}） · 差异 {diff} · 已勾选 {selected}" +
                             (verified > 0 ? $" · 回读一致 {verified}" : string.Empty);
        }
        else if (_rawDbStore.TryGetValue(_currentRawDbNumber, out var entry))
        {
            int diffRows = _allHexRows.Count(r => r.HasDiff);
            _lblStats.Text = $"DB{_currentRawDbNumber} · 备份 {entry.BackupData.Length:N0} 字节 · 共 {_allHexRows.Count} 行" +
                             (entry.OnlineData != null ? $" · 在线 {entry.OnlineData.Length:N0} 字节 · 差异行 {diffRows}" : string.Empty);
        }
        else
        {
            _lblStats.Text = "就绪 · 等待读取 PLC 或加载本地备份";
        }
    }

    private void SetProgress(float ratio, string statusText)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => SetProgress(ratio, statusText));
            return;
        }
        _progress.Value = Math.Clamp(ratio, 0f, 1f);
        _lblStats.Text = statusText;
    }

    private void AppendLog(string message)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLog(message));
            return;
        }
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}";
        _txtLog.AppendText(line);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        PersistCurrentSettings(includeRecentHistory: true);
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        base.OnFormClosing(e);
    }
}
