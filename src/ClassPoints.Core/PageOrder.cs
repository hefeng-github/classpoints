namespace ClassPoints.Core;

/// <summary>
/// 侧栏页面顺序（只存本机 settings.nav_order，不同步、不进 schema）。
/// 规则：已保存的序号按保存顺序排；没出现在保存串里的页面（新版加的页、
/// 后来才打开的座位页）排在末尾；非法、重复、不在默认集合里的序号忽略。
/// 旧版客户端不读这个键，照样按它的固定顺序显示。
/// </summary>
public static class PageOrder
{
    public static List<int> Apply(IEnumerable<int> defaultIndices, string? rawOrder)
    {
        var defaults = defaultIndices.Distinct().ToList();
        if (string.IsNullOrWhiteSpace(rawOrder)) return defaults;

        var rank = new Dictionary<int, int>();
        var pos = 0;
        foreach (var part in rawOrder.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var id)) continue;
            if (!defaults.Contains(id) || rank.ContainsKey(id)) continue;
            rank[id] = pos++;
        }

        return defaults
            .OrderBy(id => rank.TryGetValue(id, out var p) ? p : int.MaxValue)
            .ToList();
    }

    public static string Serialize(IEnumerable<int> ordered) => string.Join(",", ordered.Distinct());

    /// <summary>保存串里是否显式包含某页（用来区分「默认收在杂项」与「用户手动放回侧栏」）。</summary>
    public static bool HasExplicit(string? rawOrder, int id) =>
        !string.IsNullOrWhiteSpace(rawOrder) &&
        rawOrder.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(p => int.TryParse(p, out var v) && v == id);
}
