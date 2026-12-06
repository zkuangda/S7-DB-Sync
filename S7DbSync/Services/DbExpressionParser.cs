using System;
using System.Collections.Generic;
using System.Linq;

namespace S7DbSync.Services;

public static class DbExpressionParser
{
    public const int MinDbNumber = 1;
    public const int MaxDbNumber = 65535;
    public const int MaxBatchDbCount = 500;

    /// <summary>
    /// Parses DB expressions like "100", "100,101,105", "100-103", "DB100, DB102-DB104".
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

    private static int ParseSingleDbNumber(string raw)
    {
        string s = raw.Trim();
        if (s.StartsWith("DB", StringComparison.OrdinalIgnoreCase))
        {
            s = s.Substring(2).Trim();
        }

        if (!int.TryParse(s, out int val) || val < MinDbNumber || val > MaxDbNumber)
        {
            throw new FormatException($"非法 DB 块号：“{raw.Trim()}”（有效范围：{MinDbNumber} ~ {MaxDbNumber}）。");
        }

        return val;
    }
}
