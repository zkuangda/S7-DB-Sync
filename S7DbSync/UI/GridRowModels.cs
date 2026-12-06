using System;
using System.Text;
using AntdUI;
using S7DbSync.Models;

namespace S7DbSync.UI;

/// <summary>
/// Row projection bound to AntdUI.Table in Symbolic mode.
/// Holds a direct reference to the backing SymbolicVariableItem so checkbox toggles stay synchronized across pages.
/// </summary>
public sealed class SymbolicGridRow
{
    public SymbolicVariableItem Source { get; }

    public SymbolicGridRow(SymbolicVariableItem source)
    {
        Source = source;
    }

    public bool Selected
    {
        get => Source.Selected;
        set
        {
            if (DiffStatusHelper.IsWritableCandidate(Source.Status))
            {
                Source.Selected = value;
            }
            else
            {
                Source.Selected = false;
            }
        }
    }

    public string DbTag => Source.TargetKey;
    public string Path => Source.Path;
    public string TypeName => Source.TypeName;
    public string OffsetDisplay => string.IsNullOrWhiteSpace(Source.OffsetDisplay) ? "—" : Source.OffsetDisplay;
    public string BackupValueText => Source.BackupValueText;
    public string OnlineValueText => Source.OnlineValueText;
    public CellTag StatusTag => CreateStatusTag(Source.Status);
    public string StatusDetail => Source.StatusDetail;

    public static CellTag CreateStatusTag(DiffStatus status)
    {
        string text = DiffStatusHelper.GetDisplayText(status);
        var type = status switch
        {
            DiffStatus.WrittenVerified => TTypeMini.Success,
            DiffStatus.WrittenRefreshed => TTypeMini.Primary,
            DiffStatus.Modified => TTypeMini.Warn,
            DiffStatus.DryRunPassed => TTypeMini.Info,
            DiffStatus.TypeMismatch or DiffStatus.WriteFailed => TTypeMini.Error,
            DiffStatus.SkippedReadOnly or DiffStatus.Deleted => TTypeMini.Warn,
            DiffStatus.Read or DiffStatus.Added => TTypeMini.Primary,
            _ => TTypeMini.Default
        };
        return new CellTag(text, type);
    }
}

/// <summary>
/// 16-byte row projection bound to AntdUI.Table in Raw Byte (Hex) mode.
/// </summary>
public sealed class HexGridRow
{
    public int BaseOffset { get; }
    public int RowByteCount { get; }
    public bool HasDiff { get; }

    public string OffsetHex => $"+{BaseOffset:X4}";
    public string B00 { get; init; } = "";
    public string B01 { get; init; } = "";
    public string B02 { get; init; } = "";
    public string B03 { get; init; } = "";
    public string B04 { get; init; } = "";
    public string B05 { get; init; } = "";
    public string B06 { get; init; } = "";
    public string B07 { get; init; } = "";
    public string B08 { get; init; } = "";
    public string B09 { get; init; } = "";
    public string B0A { get; init; } = "";
    public string B0B { get; init; } = "";
    public string B0C { get; init; } = "";
    public string B0D { get; init; } = "";
    public string B0E { get; init; } = "";
    public string B0F { get; init; } = "";
    public string Ascii { get; init; } = "";
    public CellTag RowStatus { get; init; }
    public bool[] DiffMask { get; } = new bool[16];

    private HexGridRow(int baseOffset, int rowByteCount, bool hasDiff, bool[] diffMask, CellTag rowStatus)
    {
        BaseOffset = baseOffset;
        RowByteCount = rowByteCount;
        HasDiff = hasDiff;
        DiffMask = diffMask;
        RowStatus = rowStatus;
    }

    public static HexGridRow Build(int baseOffset, byte[] backupData, byte[]? onlineData, bool isPostWriteVerified, bool isDryRun)
    {
        int count = Math.Min(16, Math.Max(0, backupData.Length - baseOffset));
        string[] cells = new string[16];
        bool[] diffMask = new bool[16];
        var ascii = new StringBuilder(16);
        int diffBytes = 0;

        for (int i = 0; i < 16; i++)
        {
            if (i < count)
            {
                byte bv = backupData[baseOffset + i];
                bool diff = onlineData != null && (baseOffset + i) < onlineData.Length && onlineData[baseOffset + i] != bv;
                diffMask[i] = diff;
                if (diff)
                {
                    diffBytes++;
                    cells[i] = $"{bv:X2}*";
                }
                else
                {
                    cells[i] = $"{bv:X2}";
                }
                ascii.Append(bv is >= 32 and <= 126 ? (char)bv : '.');
            }
            else
            {
                cells[i] = "";
                ascii.Append(' ');
            }
        }

        CellTag statusTag;
        if (isDryRun)
        {
            statusTag = diffBytes > 0
                ? new CellTag($"演练({diffBytes}B异)", TTypeMini.Info)
                : new CellTag("演练一致", TTypeMini.Default);
        }
        else if (isPostWriteVerified)
        {
            statusTag = diffBytes == 0
                ? new CellTag("回读一致", TTypeMini.Success)
                : new CellTag($"刷新({diffBytes}B)", TTypeMini.Primary);
        }
        else if (onlineData != null)
        {
            statusTag = diffBytes > 0
                ? new CellTag($"差异({diffBytes}B)", TTypeMini.Warn)
                : new CellTag("一致", TTypeMini.Default);
        }
        else
        {
            statusTag = new CellTag("已读取", TTypeMini.Primary);
        }

        return new HexGridRow(baseOffset, count, diffBytes > 0, diffMask, statusTag)
        {
            B00 = cells[0], B01 = cells[1], B02 = cells[2], B03 = cells[3],
            B04 = cells[4], B05 = cells[5], B06 = cells[6], B07 = cells[7],
            B08 = cells[8], B09 = cells[9], B0A = cells[10], B0B = cells[11],
            B0C = cells[12], B0D = cells[13], B0E = cells[14], B0F = cells[15],
            Ascii = ascii.ToString()
        };
    }
}
