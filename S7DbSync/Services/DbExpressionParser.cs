using System;
using System.Collections.Generic;
using System.Linq;
using S7DbSync.Drivers;

namespace S7DbSync.Services;

public static class DbExpressionParser
{
    public const int MinDbNumber = 1;
    public const int MaxDbNumber = 65535;
    public const int MaxBatchDbCount = 500;

    /// <summary>
    /// Parses numeric DB expressions like "100", "100,101,105", "100-103", "DB100, DB102-DB104".
    /// Returns a sorted, deduplicated list of DB numbers.
    /// </summary>
    public static List<int> Parse(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new ArgumentException("请输入至少一个有效的 DB 块号（例如：100、100,101 或 100-103）。");
        }

        string normalized = expression
            .Replace('，', ',')
            .Replace('；', ',')
            .Replace(';', ',')
            .Replace('～', '-')
            .Replace('~', '-')
            .Trim();

        var tokens = normalized.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            throw new ArgumentException("DB 块号表达式不能为空。");
        }

        var result = new SortedSet<int>();

        foreach (string rawToken in tokens)
        {
            string token = rawToken.Trim();
            if (string.IsNullOrEmpty(token)) continue;

            if (token.Contains('-'))
            {
                var rangeParts = token.Split('-');
                if (rangeParts.Length != 2)
                {
                    throw new FormatException($"非法 DB 区间表达式：“{token}”，正确示例：100-103。");
                }

                int start = ParseSingleDbNumber(rangeParts[0]);
                int end = ParseSingleDbNumber(rangeParts[1]);
                if (start > end)
                {
                    throw new ArgumentException($"非法 DB 区间：“{token}”，起始块号 ({start}) 不能大于结束块号 ({end})。");
                }
                if ((end - start + 1) > MaxBatchDbCount)
                {
                    throw new ArgumentException($"单次区间过大（{start}-{end} 超过 {MaxBatchDbCount} 个 DB 块），请缩小范围。");
                }

                for (int n = start; n <= end; n++)
                {
                    result.Add(n);
                    if (result.Count > MaxBatchDbCount)
                    {
                        throw new ArgumentException($"单次批量操作的 DB 数量不能超过 {MaxBatchDbCount} 个。");
                    }
                }
            }
            else
            {
                int num = ParseSingleDbNumber(token);
                result.Add(num);
                if (result.Count > MaxBatchDbCount)
                {
                    throw new ArgumentException($"单次批量操作的 DB 数量不能超过 {MaxBatchDbCount} 个。");
                }
            }
        }

        if (result.Count == 0)
        {
            throw new ArgumentException("未解析到任何有效 DB 块号。");
        }

        return result.ToList();
    }

    public static bool TryParse(string expression, out List<int> dbNumbers, out string error)
    {
        try
        {
            dbNumbers = Parse(expression);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            dbNumbers = new List<int>();
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Parses mixed DB targets supporting numeric DBs/ranges ("100", "100-103", "DB100")
    /// AND symbolic DB names ("RecipeDB", "\"Data_block_1\"") when allowSymbolicNames is true
    /// (e.g., OPC UA or S7CommPlus symbolic mode).
    /// </summary>
    public static List<DbTarget> ParseTargets(string expression, bool allowSymbolicNames)
    {
        if (!allowSymbolicNames)
        {
            return Parse(expression).Select(DbTarget.FromNumber).ToList();
        }

        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new ArgumentException("请输入至少一个 DB 块号或 DB 符号名（例如：100、100-103、RecipeDB）。");
        }

        string normalized = expression
            .Replace('，', ',')
            .Replace('；', ',')
            .Replace(';', ',')
            .Trim();

        var tokens = normalized.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            throw new ArgumentException("DB 块号/符号名不能为空。");
        }

        var result = new List<DbTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawToken in tokens)
        {
            string token = rawToken.Trim();
            if (string.IsNullOrEmpty(token)) continue;

            // Check if this token is an explicit numeric range (e.g., 100-103 or DB100~DB103)
            string rangeNormalized = token.Replace('～', '-').Replace('~', '-');
            if (!token.StartsWith('"') && rangeNormalized.Contains('-'))
            {
                var parts = rangeNormalized.Split('-');
                if (parts.Length == 2 &&
                    TryParseSingleDbNumber(parts[0], out int start) &&
                    TryParseSingleDbNumber(parts[1], out int end))
                {
                    if (start > end)
                    {
                        throw new ArgumentException($"非法 DB 区间：“{token}”，起始块号 ({start}) 不能大于结束块号 ({end})。");
                    }
                    if ((end - start + 1) > MaxBatchDbCount)
                    {
                        throw new ArgumentException($"单次区间过大（{start}-{end} 超过 {MaxBatchDbCount} 个 DB 块），请缩小范围。");
                    }
                    for (int n = start; n <= end; n++)
                    {
                        var t = DbTarget.FromNumber(n);
                        if (seen.Add(t.Key))
                        {
                            result.Add(t);
                        }
                    }
                    continue;
                }
            }

            // Try single numeric DB first (unless quoted explicitly as a symbolic name)
            if (!token.StartsWith('"') && TryParseSingleDbNumber(token, out int singleNum))
            {
                var t = DbTarget.FromNumber(singleNum);
                if (seen.Add(t.Key))
                {
                    result.Add(t);
                }
                continue;
            }

            // Otherwise treat as symbolic DB name (strip optional surrounding quotes)
            string symName = token.Trim().Trim('"').Trim();
            if (string.IsNullOrWhiteSpace(symName))
            {
                continue;
            }
            var symTarget = DbTarget.FromSymbol(symName);
            if (seen.Add(symTarget.Key))
            {
                result.Add(symTarget);
            }
        }

        if (result.Count == 0)
        {
            throw new ArgumentException("未解析到任何有效 DB 块号或符号名。");
        }
        if (result.Count > MaxBatchDbCount)
        {
            throw new ArgumentException($"单次批量操作的 DB 数量不能超过 {MaxBatchDbCount} 个。");
        }

        return result;
    }

    public static bool TryParseTargets(string expression, bool allowSymbolicNames, out List<DbTarget> targets, out string error)
    {
        try
        {
            targets = ParseTargets(expression, allowSymbolicNames);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            targets = new List<DbTarget>();
            error = ex.Message;
            return false;
        }
    }

    private static bool TryParseSingleDbNumber(string raw, out int dbNumber)
    {
        string s = raw.Trim();
        if (s.StartsWith("DB", StringComparison.OrdinalIgnoreCase))
        {
            s = s.Substring(2).Trim();
        }
        return int.TryParse(s, out dbNumber) && dbNumber >= MinDbNumber && dbNumber <= MaxDbNumber;
    }

    private static int ParseSingleDbNumber(string raw)
    {
        if (!TryParseSingleDbNumber(raw, out int val))
        {
            throw new FormatException($"非法 DB 块号：“{raw.Trim()}”（有效范围：{MinDbNumber} ~ {MaxDbNumber}）。");
        }
        return val;
    }
}
