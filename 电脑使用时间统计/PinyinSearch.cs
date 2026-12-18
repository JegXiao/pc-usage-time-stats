using TinyPinyin;

namespace ComputerUsageStats;

/// <summary>应用名搜索：支持汉字直接匹配与拼音（全拼/首字母）匹配。</summary>
public static class PinyinSearch
{
    private static readonly Dictionary<string, string> _full = new();
    private static readonly Dictionary<string, string> _initials = new();

    /// <summary>全拼，如「微信」→ weixin。</summary>
    public static string Full(string text)
    {
        if (_full.TryGetValue(text, out var cached)) return cached;

        string value;
        try
        {
            value = PinyinHelper.GetPinyin(text, string.Empty).ToLowerInvariant();
        }
        catch
        {
            value = text.ToLowerInvariant();
        }

        _full[text] = value;
        return value;
    }

    /// <summary>首字母，如「微信」→ wx。</summary>
    public static string Initials(string text)
    {
        if (_initials.TryGetValue(text, out var cached)) return cached;

        string value;
        try
        {
            // 用空格分隔的全拼，取每个音节首字母
            var spaced = PinyinHelper.GetPinyin(text, " ");
            var sb = new System.Text.StringBuilder();
            foreach (var token in spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                sb.Append(char.ToLowerInvariant(token[0]));
            value = sb.ToString();
        }
        catch
        {
            value = string.Empty;
        }

        _initials[text] = value;
        return value;
    }

    /// <summary>
    /// 匹配应用名：汉字子串 / 全拼子串 / 首字母子串，任一命中即为真。
    /// 空查询匹配全部。
    /// </summary>
    public static bool Matches(string name, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;

        var q = query.Trim().ToLowerInvariant();
        if (name.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;

        return Full(name).Contains(q, StringComparison.Ordinal)
            || Initials(name).Contains(q, StringComparison.Ordinal);
    }
}