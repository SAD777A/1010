using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HMSync.Services;

// CN port: readable names for in-scene objects. Map-effect SGBs, their state names, bg layers and LVD areas only carry
// dev names (sgbg_n4g8_a1_gmc12, floor_def_a, n4gw_phs01_lig, LVD_boss3_room_m). They are translated token by token
// from object-names.zh.json; map codes (n4gw) are dropped, tokens with no known meaning stay as they are, and a name
// without a single known token is left raw. The UI keeps the raw name next to or under the translation.
public static class ObjectNames
{
    public sealed record SlotNames(string Title, string[] States, string Group);

    public const string OtherGroup = "其他";

    private sealed class Table
    {
        public Dictionary<string, string> States { get; set; } = [];
        public Dictionary<string, string> Objects { get; set; } = [];
        public Dictionary<string, string> Words { get; set; } = [];
        public Dictionary<string, string> Dirs { get; set; } = [];
        public List<Group> LayerGroups { get; set; } = [];
        public List<Group> SlotGroups { get; set; } = [];
    }

    // A filter group; BeforeType groups win over the instance types a layer holds.
    private sealed class Group
    {
        public string Name { get; set; } = "";
        public bool BeforeType { get; set; }
        public HashSet<string> Words { get; set; } = [];
    }

    [Flags]
    private enum Ctx { None = 0, StateName = 1, Dirs = 2, LeftRight = 4 }

    private static readonly Table T = Load();
    private static readonly Dictionary<string, string> Other = Merge(T.Words, T.Objects);

    private static readonly Regex CamelCase = new("([a-z])([A-Z])", RegexOptions.Compiled);
    private static readonly Regex Separators = new(@"[_\s.]+", RegexOptions.Compiled);
    private static readonly Regex MapCode = new(@"^[a-z]\d[a-z0-9]{2}$", RegexOptions.Compiled);       // n4gw, f1c5, z3fa
    private static readonly Regex WordNumber = new(@"^([a-z]{2,}?)(\d+)$", RegexOptions.Compiled);     // wall01, phs03
    private static readonly Regex NumberRange = new(@"^[a-z]?\d+-\d+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PhaseTag = new(@"^p\d{1,2}(-\d{1,2})?$", RegexOptions.Compiled);     // p4-5 (FRU)
    private static readonly Regex ShortCode = new(@"^([a-z]\d*|[a-z]{1,2}\d+(-\d+)?)$", RegexOptions.Compiled);
    private static readonly Regex AnimTail = new(@"^a\d?$", RegexOptions.Compiled);                   // floor_on_a, _a2
    private static readonly Regex GroupToken = new(@"^([a-z]{2,}?)\d+[a-z]?$", RegexOptions.Compiled);          // phs01, lig02b
    private static readonly Regex Digits = new(@"^\d+$", RegexOptions.Compiled);
    private static readonly string[] Compass = ["n", "s", "e", "w"];

    private static Table Load()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var res = Array.Find(asm.GetManifestResourceNames(), n => n.EndsWith("object-names.zh.json", StringComparison.OrdinalIgnoreCase));
            if (res != null)
            {
                using var stream = asm.GetManifestResourceStream(res)!;
                using var reader = new StreamReader(stream);
                var table = JsonSerializer.Deserialize<Table>(reader.ReadToEnd(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (table != null) return table;
            }
        }
        catch (JsonException) { }   // names are cosmetic: fall back to the raw names
        return new Table();
    }

    private static Dictionary<string, string> Merge(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        var m = new Dictionary<string, string>(a);
        foreach (var kv in b) m[kv.Key] = kv.Value;
        return m;
    }

    /// <summary>bg layer name, e.g. n4gw_phs01_lig02 → 阶段 1 灯光 2.</summary>
    public static string Layer(string name) => Translate(name, Ctx.None) ?? name;

    /// <summary>LVD area layer name, e.g. LVD_boss3_gimmick_04 → Boss 3 机关 4; null when nothing is known.</summary>
    public static string? Area(string name)
        => Translate(name.StartsWith("LVD_", StringComparison.OrdinalIgnoreCase) ? name[4..] : name, Ctx.None);

    /// <summary>Filter-group names in display order; anything unlisted sorts last.</summary>
    public static IReadOnlyList<string> LayerGroupOrder { get; } = [.. T.LayerGroups.Select(g => g.Name), OtherGroup];
    public static IReadOnlyList<string> SlotGroupOrder { get; } = [.. T.SlotGroups.Select(g => g.Name), "特效", OtherGroup];

    /// <summary>
    /// Filter group of a bg layer. typeGroup is the group its instance types point to (a layer made of lights), or null.
    /// phaseTags: treat p1 / p4-5 as phases; off for field and town maps, where p1 is a block of the map.
    /// </summary>
    public static string LayerGroup(string name, bool festival, bool phaseTags, string? typeGroup)
    {
        if (festival) return "季节活动";
        var words = GroupWords(name);
        if (FindGroup(T.LayerGroups.Where(g => g.BeforeType), words) is { } first) return first;
        if (phaseTags && Split(name).Any(t => PhaseTag.IsMatch(t.ToLowerInvariant()))) return "阶段";
        return typeGroup ?? FindGroup(T.LayerGroups.Where(g => !g.BeforeType), words) ?? OtherGroup;
    }

    private static List<string> GroupWords(string name)
    {
        var words = new List<string>();
        foreach (var t in Split(name).SelectMany(t => t.ToLowerInvariant().Split('-', StringSplitOptions.RemoveEmptyEntries)))
        {
            if (MapCode.IsMatch(t)) continue;
            var m = GroupToken.Match(t);
            words.Add(m.Success ? m.Groups[1].Value : t);
        }
        return words;
    }

    private static string? FindGroup(IEnumerable<Group> groups, List<string> words)
        => groups.FirstOrDefault(g => words.Any(g.Words.Contains))?.Name;

    /// <summary>
    /// A slot is named after the object its state names talk about most (floor_on / floor_off → 地板); that word is then
    /// left out of each state's label (地板 — 开 instead of 地板 — 地板 开). Falls back to the SGB file name.
    /// </summary>
    public static SlotNames ForSlot(MapEffectSlotInfo s)
    {
        var counts = new Dictionary<string, int>();
        var seen = new HashSet<string>();
        foreach (var (_, name) in s.States)
        {
            if (string.IsNullOrEmpty(name)) continue;
            foreach (var t in Split(name))
            {
                var low = t.ToLowerInvariant();
                seen.Add(low);
                var m = WordNumber.Match(low);
                if (T.Objects.ContainsKey(m.Success ? m.Groups[1].Value : low)) counts[low] = counts.GetValueOrDefault(low) + 1;
            }
        }
        // Single letters are only compass points / sides when the slot uses a set of them (path_n_s, line_l_on/line_r_on).
        var ctx = Ctx.StateName;
        if (Compass.Count(seen.Contains) >= 3) ctx |= Ctx.Dirs;
        if (seen.Contains("l") && seen.Contains("r")) ctx |= Ctx.LeftRight;

        string? title = null, group = null;
        HashSet<string>? drop = null;
        if (counts.Count > 0)
        {
            var best = counts.MaxBy(kv => kv.Value).Key;
            drop = [best];
            title = Word(best, Ctx.None, out _);
            group = FindGroup(T.SlotGroups, GroupWords(best));
        }
        bool vfx = s.SgbName.StartsWith("sgvf", StringComparison.OrdinalIgnoreCase);
        if (title == null && !string.IsNullOrEmpty(s.SgbPath))
            foreach (var t in Split(s.SgbName).Skip(1))
            {
                var w = Word(t, Ctx.None, out var known);
                if (known) { title = w; break; }
            }
        if (title == null) title = string.IsNullOrEmpty(s.SgbPath) ? s.SgbName : vfx ? "特效" : "物体";
        else if (vfx && title != "特效") title += "（特效）";

        var states = new string[s.States.Length];
        for (int i = 0; i < states.Length; i++)
        {
            var n = s.States[i].Name;
            states[i] = string.IsNullOrEmpty(n) ? "（无名）" : Translate(n, ctx, drop) ?? Translate(n, ctx) ?? n;
        }
        group ??= FindGroup(T.SlotGroups, GroupWords(s.SgbName)) ?? (vfx ? "特效" : OtherGroup);
        return new SlotNames(title, states, group);
    }

    private static string[] Split(string name)
        => Separators.Split(CamelCase.Replace(name, "$1_$2")).Where(t => t.Length > 0).ToArray();

    private static string? Translate(string name, Ctx ctx, HashSet<string>? drop = null)
    {
        var toks = Split(name).ToList();
        string anim = "";
        if ((ctx & Ctx.StateName) != 0 && toks.Count > 1 && AnimTail.IsMatch(toks[^1]))
        {
            anim = toks[^1].Length > 1 ? "（动画 " + toks[^1][1..] + "）" : "（动画）";
            toks.RemoveAt(toks.Count - 1);
        }
        if ((ctx & Ctx.StateName) == 0 && toks.Count(t => T.Dirs.ContainsKey(t.ToLowerInvariant())) >= 2) ctx |= Ctx.Dirs;

        var parts = new List<string>();
        bool any = false;
        foreach (var t in toks)
        {
            if (drop != null && drop.Contains(t.ToLowerInvariant())) continue;
            string[] subs = NumberRange.IsMatch(t) ? [t] : t.Split('-', StringSplitOptions.RemoveEmptyEntries);
            foreach (var sub in subs)
            {
                var txt = Word(sub, ctx, out var known);
                if (txt == null || (parts.Count > 0 && parts[^1] == txt)) continue;
                parts.Add(txt);
                any |= known;
            }
        }
        return any ? string.Join(" ", parts) + anim : null;
    }

    // One token → display text; null for a map code (dropped). `known` is false when the token is kept as it is.
    private static string? Word(string tok, Ctx ctx, out bool known)
    {
        known = false;
        var low = tok.ToLowerInvariant();
        if (MapCode.IsMatch(low)) return null;
        if ((ctx & Ctx.Dirs) != 0 && T.Dirs.TryGetValue(low, out var dir)) { known = true; return dir; }
        if (low is "l" or "r" && (ctx & Ctx.LeftRight) == 0) return tok.ToUpperInvariant();

        bool stateFirst = (ctx & Ctx.StateName) != 0;
        var zh = Lookup(low, stateFirst);
        if (zh == null)
        {
            var m = WordNumber.Match(low);
            if (m.Success && (zh = Lookup(m.Groups[1].Value, stateFirst)) != null) zh += " " + Number(m.Groups[2].Value);
        }
        if (zh == null && low.Length > 4 && low[^1] == 's') zh = Lookup(low[..^1], stateFirst);   // lights, pillars
        if (zh != null) { known = true; return zh; }
        if (PhaseTag.IsMatch(low)) { known = true; return tok.ToUpperInvariant(); }
        if (Digits.IsMatch(low)) return Number(low);
        return ShortCode.IsMatch(low) ? tok.ToUpperInvariant() : tok;
    }

    private static string? Lookup(string low, bool stateFirst)
        => stateFirst
            ? T.States.GetValueOrDefault(low) ?? Other.GetValueOrDefault(low)
            : Other.GetValueOrDefault(low) ?? T.States.GetValueOrDefault(low);

    private static string Number(string digits)
    {
        var s = digits.TrimStart('0');
        return s.Length == 0 ? "0" : s;
    }
}
