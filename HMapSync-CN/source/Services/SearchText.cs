using System;
using System.Collections.Generic;
using System.Linq;

namespace HMSync.Services;

/// <summary>列表搜索：空格分隔的多个词要全部命中，顺序不限；副本地图附带玩家俗称。</summary>
public static class SearchText
{
    // 俗称前缀、起始层、层数、普通和零式首层的 TerritoryType、相邻两层的 ID 间隔（普通和零式交替编号时为 2）。0 = 没有。
    // 用地图 ID 而不用副本名，这样和客户端语言无关；国服和国际服编号相同。
    private static readonly (string Prefix, int First, int Count, uint Normal, uint Savage, uint Step)[] Raids =
    [
        ("T", 1, 5, 241, 0, 1), ("T", 6, 4, 355, 380, 1), ("T", 10, 4, 193, 0, 1),
        ("A", 1, 4, 442, 449, 1), ("A", 5, 4, 520, 529, 1), ("A", 9, 4, 580, 584, 1),
        ("O", 1, 4, 691, 695, 1), ("O", 5, 4, 748, 752, 1), ("O", 9, 4, 798, 802, 1),
        ("E", 1, 4, 849, 853, 1), ("E", 5, 4, 902, 906, 1), ("E", 9, 4, 942, 946, 1),
        ("P", 1, 4, 1002, 1003, 2), ("P", 5, 4, 1081, 1082, 2), ("P", 9, 4, 1147, 1148, 2),
        ("M", 1, 4, 1225, 1226, 2), ("M", 5, 4, 1256, 1257, 2), ("M", 9, 4, 1320, 1321, 2),
    ];

    private static readonly Dictionary<uint, string> Aliases = BuildAliases();

    public static string[] Terms(string filter)
        => filter.Split([' ', '\u3000'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>每个词都至少出现在一段文字里；没有词时返回 true。</summary>
    public static bool Matches(string[] terms, params string?[] texts)
        => terms.All(t => texts.Any(x => x != null && x.Contains(t, StringComparison.OrdinalIgnoreCase)));

    /// <summary>副本地图的俗称，例如 1154（零式万魔殿 荒天之狱4）→ P12S；没有时为空串。</summary>
    public static string DutyAlias(uint territory) => Aliases.GetValueOrDefault(territory, "");

    private static Dictionary<uint, string> BuildAliases()
    {
        var map = new Dictionary<uint, string>
        {
            [733] = "绝巴哈 UCOB",
            [777] = "绝神兵 UWU",
            [887] = "绝亚历山大 TEA",
            [968] = "绝龙诗 DSR",
            [1122] = "绝欧米茄 TOP",
            [1238] = "绝伊甸 FRU",
            [1363] = "绝妖星",
        };
        foreach (var (prefix, first, count, normal, savage, step) in Raids)
            for (uint i = 0; i < count; i++)
            {
                map.Add(normal + i * step, prefix + (first + i));
                if (savage != 0) map.Add(savage + i * step, prefix + (first + i) + "S");
            }
        return map;
    }
}
