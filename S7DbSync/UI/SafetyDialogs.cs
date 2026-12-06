using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AntdUI;
using S7DbSync.Drivers;
using S7DbSync.Models;

namespace S7DbSync.UI;

internal static class Win32ThemeHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyTitleBarTheme(Form form, bool isDark)
    {
        try
        {
            if (form.IsHandleCreated)
            {
                int val = isDark ? 1 : 0;
                DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref val, sizeof(int));
            }
        }
        catch
        {
            // Ignore on older Windows versions
        }
    }
}

public static class SafetyDialogs
{
    public static bool ShowCrossPlcWarning(Form owner, DeviceFingerprintMismatch mismatch)
    {
        using var dlg = CreateBaseDialog(owner, "高危防串机拦截 — 目标 PLC 指纹不一致", 580, 360);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(14)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        var alert = new AntdUI.Alert
        {
            Dock = DockStyle.Fill,
            Icon = TType.Error,
            TextTitle = "检测到备份来源与当前连接的 PLC 不一致！",
            Text = "误将 A 设备参数写入 B 设备可能导致严重工艺事故，请仔细核对以下指纹："
        };

        var details = new System.Windows.Forms.Label
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(6, 10, 6, 6),
            ForeColor = AntdUI.Config.IsDark ? Color.FromArgb(255, 150, 150) : Color.FromArgb(185, 25, 25),
            Text =
                $"备份来源 IP：{OrDash(mismatch.BackupIp)}    →    当前目标 IP：{OrDash(mismatch.TargetIp)}\r\n" +
                $"备份 CPU：{OrDash(mismatch.BackupCpuInfo)}    →    当前 CPU：{OrDash(mismatch.TargetCpuInfo)}\r\n" +
                $"备份序列号：{OrDash(mismatch.BackupCpuSerial)}    →    当前序列号：{OrDash(mismatch.TargetCpuSerial)}\r\n\r\n" +
                $"差异详情：{mismatch.Reason}"
        };

        var chkConfirm = new AntdUI.Checkbox
        {
            Text = "我已核实目标设备无误，知晓跨设备写入风险并确认继续",
            Dock = DockStyle.Fill
        };

        var btnProceed = CreateDialogButton("确认继续", TTypeMini.Error, 110);
        btnProceed.Enabled = false;
        var btnCancel = CreateDialogButton("取消拦截", TTypeMini.Default, 110);

        chkConfirm.CheckedChanged += (_, e) => btnProceed.Enabled = e.Value;
        btnProceed.Click += (_, _) => { dlg.DialogResult = DialogResult.OK; dlg.Close(); };
        btnCancel.Click += (_, _) => { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); };

        root.Controls.Add(alert, 0, 0);
        root.Controls.Add(details, 0, 1);
        root.Controls.Add(chkConfirm, 0, 2);
        root.Controls.Add(CreateButtonRow(btnProceed, btnCancel), 0, 3);

        FinishBaseDialog(dlg, root);
        return dlg.ShowDialog(owner) == DialogResult.OK;
    }

    public static void ShowRawByteShrinkBlocked(Form owner, RawByteDiffSummary diff)
    {
        using var dlg = CreateBaseDialog(owner, "红线拦截 — 禁止原始字节写回", 540, 290);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(14)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 80));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        var alert = new AntdUI.Alert
        {
            Dock = DockStyle.Fill,
            Icon = TType.Error,
            TextTitle = $"DB{diff.DbNumber} 当前长度小于备份长度，已强制拦截写回！",
            Text = "为防止字节越界或误写错误 DB 块，原始字节模式严禁向缩容后的 DB 写回数据。"
        };

        var info = new System.Windows.Forms.Label
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(6, 10, 6, 6),
            ForeColor = AntdUI.Config.IsDark ? Color.FromArgb(255, 150, 150) : Color.FromArgb(185, 25, 25),
            Text =
                $"备份文件长度：{diff.BackupLength} 字节\r\n" +
                $"PLC 当前长度：{diff.CurrentPlcLength} 字节（缺少 {diff.BackupLength - diff.CurrentPlcLength} 字节）\r\n\r\n" +
                $"建议：请核对 DB 块号是否正确，或恢复 DB 长度后再重试。"
        };

        var btnClose = CreateDialogButton("关闭（已拦截）", TTypeMini.Error, 140);
        btnClose.Click += (_, _) => dlg.Close();

        root.Controls.Add(alert, 0, 0);
        root.Controls.Add(info, 0, 1);
        root.Controls.Add(CreateButtonRow(btnClose), 0, 2);

        FinishBaseDialog(dlg, root);
        dlg.ShowDialog(owner);
    }

    public static bool ShowRawByteHighRiskConfirm(Form owner, RawByteDiffSummary diff, bool dryRun)
    {
        using var dlg = CreateBaseDialog(owner, dryRun ? "原始字节演练确认 (只读不写)" : "原始字节模式 — 高危写回确认", 580, 360);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(14)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 80));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        string lengthDesc = diff.CurrentPlcLength > diff.BackupLength
            ? $"DB{diff.DbNumber} 已从 {diff.BackupLength} 字节扩容至 {diff.CurrentPlcLength} 字节，将覆盖写入前 {diff.BackupLength} 字节。"
            : $"DB{diff.DbNumber} 长度未变（均为 {diff.BackupLength} 字节），将覆盖写入全部 {diff.BackupLength} 字节。";

        var alert = new AntdUI.Alert
        {
            Dock = DockStyle.Fill,
            Icon = dryRun ? TType.Info : TType.Warn,
            TextTitle = dryRun ? "演练模式：将模拟原始字节写回校验（不发送真实写入报文）" : "原始字节模式无符号表，按绝对字节偏移覆盖写入！",
            Text = lengthDesc
        };

        var info = new System.Windows.Forms.Label
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(6, 10, 6, 6),
            ForeColor = AntdUI.Style.Get(Colour.Text),
            Text =
                $"备份字节长度：{diff.BackupLength} 字节    |    PLC 当前长度：{diff.CurrentPlcLength} 字节\r\n" +
                $"差异字节数：{diff.DiffByteCount} 字节\r\n" +
                $"写前留底：执行前自动静默保存当前 PLC 在线数据 (_PreWrite.bin)\r\n\r\n" +
                $"警告：若在 DB 块中间插入/删除过变量，绝对偏移已错位，强行写回会导致数据写乱！"
        };

        var chkOffsetSafe = new AntdUI.Checkbox
        {
            Text = "原有变量偏移未变（仅末尾追加或结构未变）",
            Dock = DockStyle.Fill
        };

        var btnWrite = CreateDialogButton(dryRun ? "执行演练 (不写PLC)" : "确认覆盖写回", dryRun ? TTypeMini.Primary : TTypeMini.Warn, 156);
        btnWrite.Enabled = false;
        var btnCancel = CreateDialogButton("取消", TTypeMini.Default, 96);

        chkOffsetSafe.CheckedChanged += (_, e) => btnWrite.Enabled = e.Value;
        btnWrite.Click += (_, _) => { dlg.DialogResult = DialogResult.OK; dlg.Close(); };
        btnCancel.Click += (_, _) => { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); };

        root.Controls.Add(alert, 0, 0);
        root.Controls.Add(info, 0, 1);
        root.Controls.Add(chkOffsetSafe, 0, 2);
        root.Controls.Add(CreateButtonRow(btnWrite, btnCancel), 0, 3);

        FinishBaseDialog(dlg, root);
        return dlg.ShowDialog(owner) == DialogResult.OK;
    }

    public static bool ShowSymbolicWriteConfirm(
        Form owner,
        string targetBadge,
        int selectedWriteCount,
        int unchangedCount,
        int deletedCount,
        int typeMismatchCount,
        int addedCount,
        bool dryRun)
    {
        using var dlg = CreateBaseDialog(owner, dryRun ? "在线对比完成 — 演练确认" : "在线对比完成 — 符号写回确认", 560, 340);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(14)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        var alert = new AntdUI.Alert
        {
            Dock = DockStyle.Fill,
            Icon = dryRun ? TType.Info : TType.Success,
            TextTitle = dryRun ? "演练模式 (只读不写) 已开启" : "已完成在线值比对，严格按「路径 + 底层类型」精准匹配",
            Text = dryRun
                ? "仅保存 _PreWrite 快照并模拟分批写入，绝不向 PLC 下发真实写入报文。"
                : "正式写回前自动静默保存当前在线数据 (_PreWrite.json)，写回后自动回读校验。"
        };

        var info = new System.Windows.Forms.Label
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(6, 10, 6, 6),
            ForeColor = AntdUI.Style.Get(Colour.Text),
            Text =
                $"目标设备：{targetBadge}\r\n" +
                $"已勾选待写回变量：{selectedWriteCount} 个\r\n" +
                $"值一致(自动差量跳过)：{unchangedCount} 个\r\n" +
                $"已删除/改名(跳过)：{deletedCount} 个    |    类型不匹配(强制跳过)：{typeMismatchCount} 个\r\n" +
                $"新增变量(保留在线值)：{addedCount} 个\r\n\r\n" +
                $"提示：如需剔除计时器/HMI 位，可点击「返回表格调整勾选」。"
        };

        var btnGo = CreateDialogButton(
            dryRun ? $"执行只读演练 ({selectedWriteCount}项)" : $"立即写回 ({selectedWriteCount}项)",
            dryRun ? TTypeMini.Warn : TTypeMini.Primary,
            172);
        btnGo.Enabled = selectedWriteCount > 0;
        var btnAdjust = CreateDialogButton("返回表格调整勾选", TTypeMini.Default, 148);

        btnGo.Click += (_, _) => { dlg.DialogResult = DialogResult.OK; dlg.Close(); };
        btnAdjust.Click += (_, _) => { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); };

        root.Controls.Add(alert, 0, 0);
        root.Controls.Add(info, 0, 1);
        root.Controls.Add(CreateButtonRow(btnGo, btnAdjust), 0, 2);

        FinishBaseDialog(dlg, root);
        return dlg.ShowDialog(owner) == DialogResult.OK;
    }

    public static List<DbBlockDescriptor>? ShowDbCatalogPicker(
        Form owner,
        string targetBadge,
        IReadOnlyList<DbBlockDescriptor> catalog)
    {
        using var dlg = CreateBaseDialog(owner, $"浏览 PLC 数据块列表 — {targetBadge}", 620, 480);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(12)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        var txtFilter = new AntdUI.Input
        {
            Dock = DockStyle.Fill,
            PlaceholderText = "按 DB 号、符号名或来源区域筛选...",
            AllowClear = true,
            Radius = 4,
            WaveSize = 0
        };

        var lblHint = new System.Windows.Forms.Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = AntdUI.Style.Get(Colour.TextSecondary),
            Text = $"共发现 {catalog.Count} 个可访问数据块（勾选一个或多个后点击「选定填入」）"
        };

        var listBox = new CheckedListBox
        {
            Dock = DockStyle.Fill,
            CheckOnClick = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = AntdUI.Style.Get(Colour.BgBase),
            ForeColor = AntdUI.Style.Get(Colour.Text),
            Font = new Font("Consolas", 9.2f),
            IntegralHeight = false
        };

        var selectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<DbBlockDescriptor> visibleItems = new();

        void RebuildList()
        {
            string kw = txtFilter.Text?.Trim() ?? string.Empty;
            visibleItems = catalog
                .Where(d => string.IsNullOrEmpty(kw) ||
                            d.DisplayLabel.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                            d.SymbolName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                            d.SourceArea.Contains(kw, StringComparison.OrdinalIgnoreCase))
                .ToList();

            listBox.BeginUpdate();
            listBox.Items.Clear();
            foreach (var d in visibleItems)
            {
                string key = string.IsNullOrEmpty(d.NodeId) ? d.DisplayLabel : d.NodeId;
                string line = string.IsNullOrWhiteSpace(d.SourceArea)
                    ? d.DisplayLabel
                    : $"{d.DisplayLabel}    [{d.SourceArea}]";
                listBox.Items.Add(line, selectedKeys.Contains(key));
            }
            listBox.EndUpdate();
        }

        listBox.ItemCheck += (_, e) =>
        {
            if (e.Index >= 0 && e.Index < visibleItems.Count)
            {
                var d = visibleItems[e.Index];
                string key = string.IsNullOrEmpty(d.NodeId) ? d.DisplayLabel : d.NodeId;
                if (e.NewValue == CheckState.Checked) selectedKeys.Add(key);
                else selectedKeys.Remove(key);
            }
        };

        txtFilter.TextChanged += (_, _) => RebuildList();
        RebuildList();

        var btnSelectAll = CreateDialogButton("全选当前", TTypeMini.Default, 92);
        var btnClearAll = CreateDialogButton("清空", TTypeMini.Default, 68);
        var btnOk = CreateDialogButton("选定填入", TTypeMini.Primary, 108);
        var btnCancel = CreateDialogButton("取消", TTypeMini.Default, 80);

        btnSelectAll.Click += (_, _) =>
        {
            for (int i = 0; i < listBox.Items.Count; i++) listBox.SetItemChecked(i, true);
        };
        btnClearAll.Click += (_, _) =>
        {
            selectedKeys.Clear();
            for (int i = 0; i < listBox.Items.Count; i++) listBox.SetItemChecked(i, false);
        };
        btnOk.Click += (_, _) => { dlg.DialogResult = DialogResult.OK; dlg.Close(); };
        btnCancel.Click += (_, _) => { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); };

        root.Controls.Add(txtFilter, 0, 0);
        root.Controls.Add(lblHint, 0, 1);
        root.Controls.Add(listBox, 0, 2);
        root.Controls.Add(CreateButtonRow(btnSelectAll, btnClearAll, btnOk, btnCancel), 0, 3);

        FinishBaseDialog(dlg, root);
        if (dlg.ShowDialog(owner) != DialogResult.OK)
        {
            return null;
        }

        return catalog
            .Where(d => selectedKeys.Contains(string.IsNullOrEmpty(d.NodeId) ? d.DisplayLabel : d.NodeId))
            .ToList();
    }

    private static Form CreateBaseDialog(Form owner, string title, int width, int height)
    {
        var dlg = new Form
        {
            Text = title,
            ClientSize = new Size(width, height),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            Font = new Font("Microsoft YaHei UI", 9f),
            BackColor = AntdUI.Style.Get(Colour.BgContainer),
            ForeColor = AntdUI.Style.Get(Colour.Text)
        };
        dlg.SuspendLayout();
        dlg.HandleCreated += (_, _) => Win32ThemeHelper.ApplyTitleBarTheme(dlg, AntdUI.Config.IsDark);
        return dlg;
    }

    private static void FinishBaseDialog(Form dlg, Control root)
    {
        dlg.Controls.Add(root);
        dlg.AutoScaleDimensions = new SizeF(96F, 96F);
        dlg.AutoScaleMode = AutoScaleMode.Dpi;
        dlg.ResumeLayout(false);
        dlg.PerformLayout();
    }

    private static AntdUI.Button CreateDialogButton(string text, TTypeMini type, int width) => new()
    {
        Text = text,
        Type = type,
        Width = width,
        Height = 32,
        WaveSize = 0,
        Radius = 4,
        Margin = new Padding(8, 4, 0, 4)
    };

    private static TableLayoutPanel CreateButtonRow(params Control[] buttons)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = buttons.Length + 1,
            RowCount = 1,
            Margin = new Padding(0)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (int i = 0; i < buttons.Length; i++)
        {
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.Controls.Add(buttons[i], i + 1, 0);
        }
        return row;
    }

    private static string OrDash(string? s) => string.IsNullOrWhiteSpace(s) ? "—" : s;
}
