using System;
using System.Collections.Generic;

namespace ImmersingHomework.Helper;

/// <summary>
/// 科目名称的统一比较与清理规则。ClassIsland 与本地设置都需要按同一规则判断，
/// 避免大小写、首尾空白导致界面状态和实际提醒逻辑不一致。
/// </summary>
public static class SubjectNameHelper
{
    public static bool AreSame(string? left, string? right)
    {
        var leftName = left?.Trim();
        var rightName = right?.Trim();
        return !string.IsNullOrEmpty(leftName)
               && !string.IsNullOrEmpty(rightName)
               && string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 去除首尾空白、过滤空名称，并按忽略大小写去重，保留首次出现的写法。
    /// </summary>
    public static List<string> NormalizeNames(IEnumerable<string> names)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in names)
        {
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name) || !seen.Add(name))
                continue;

            result.Add(name);
        }

        return result;
    }
}
