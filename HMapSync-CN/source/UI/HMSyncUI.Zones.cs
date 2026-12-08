using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Plugin.Services;
using HMSync.Services;
using HMSync.Sync;
using Lumina.Excel.Sheets;

namespace HMSync.UI;

// 地图页：地图目录、分组聚类、过场舞台和 8.0 抢先地图。
public partial class HMSyncUI
{
    // Tab 2: Zones - territory browser. Two-key classification (ContentType for duties, else TerritoryIntendedUse),
    // place-name folding (near-identical maps collapse into one expandable cluster), region/expansion section headers,
    // ★ favourites, search, and the name itself as the hot Load affordance. No per-row Load/reset buttons.
    private struct ZoneRow
    {
        public uint Id;
        public string Name;      // place name
        public string Region;    // PlaceNameRegion
        public uint Use;         // TerritoryIntendedUse
        public byte Ex;          // ExVersion (0..5)
        public string Category;  // resolved chip category
        public string CfcName;   // ContentFinderCondition name (carries "(Hard)"/"(Extreme)") or ""
        public List<string>? AllCfcNames;   // 所有指向本 TerritoryType 的副本名（含同图不同难度），用于按副本名搜索
        public int SortKey;      // CFC SortKey (Duty-Finder order) or 0
        public uint Cfc;         // ContentFinderCondition RowId or 0
    }

    private sealed class ZoneCluster
    {
        public string Key = "";                       // place name (the fold key)
        public ZoneRow Primary;                       // the canonical entry (Load target)
        public List<ZoneRow> Variants = new();        // all entries for this place name, id-sorted
        public string Category = "Other";
        public string Region = "";
        public byte Ex;
        public string TypeName = "";                   // humanised kind, for the Other tab's type sections
    }

    private List<ZoneCluster>? clusters;
    private string filter = "";
    private string activeCat = "All";
#pragma warning disable CS0414 // retained for map-editor re-enable; checkbox hidden v0.7.229
    private bool onlyNamed = true;                     // retained (checkbox hidden v0.7.229; re-enable with map editor)
#pragma warning restore CS0414
    private readonly HashSet<string> expandedClusters = new();

    // CN port: display names for the category keys (keys stay English - they drive classification logic).
    private static readonly Dictionary<string, string> CatLabels = new()
    {
        ["All"] = "全部", ["World"] = "野外", ["City"] = "城市", ["Inn"] = "旅馆", ["Housing"] = "房屋",
        ["Solo Instances"] = "单人剧情", ["Solo Duty"] = "单人任务", ["Dungeon"] = "迷宫挑战", ["Variant & Criterion"] = "多变/异闻迷宫",
        ["Trial"] = "讨伐歼灭战", ["Raid"] = "大型任务", ["Deep Dungeon"] = "深层迷宫", ["PvP"] = "PvP", ["Waiting Room"] = "等候室",
        ["Seasonal"] = "季节活动", ["Treasure Map"] = "藏宝图", ["Cosmic Exploration"] = "宇宙探索", ["Field Operations"] = "特殊场景探索",
        ["Gold Saucer"] = "金碟游乐场", ["Seaships"] = "船上场景", ["Cutscenes"] = "过场动画", ["Evercold"] = "8.0 抢先", ["Other"] = "其他", ["Orchestrion"] = "管弦乐琴",
        ["Cutscene themes"] = "过场主题", ["Mount themes"] = "坐骑主题", ["Event & misc"] = "活动与杂项",
    };
    private static string CatLabel(string key) => CatLabels.TryGetValue(key, out var v) ? v : key;

    // Cutscene stages carry an expansion code (Stage.Expansion); show the CN short name instead.
    private static int ExpOrd(string code) => code switch { "ARR" => 0, "HW" => 1, "SB" => 2, "ShB" => 3, "EW" => 4, "DT" => 5, "EC" => 6, _ => 9 };
    private static string ExpLabel(string code) { int i = ExpOrd(code); return i < ExShort.Length ? ExShort[i] : code; }

    private static readonly string[] Categories =
    {
        "All", "World", "City", "Inn", "Housing", "Solo Instances", "Solo Duty",
        "Dungeon", "Variant & Criterion", "Trial", "Raid", "Deep Dungeon", "PvP",
        "Waiting Room", "Seasonal", "Treasure Map", "Cosmic Exploration", "Field Operations", "Gold Saucer", "Seaships", "Cutscenes", "Evercold", "Other",
    };

    // v0.7.235: curated Seaships chip - ship-deck and voyage territories (thematic, RP-friendly, not something you'd
    // want to hunt for by ID). Ship cutscene stages (o1e1 Endless Ocean, s1e7 Limsa intro ship, o3e2 Seaship) are
    // appended in the Seaships view like the All-tab cutscene fold-in - a stage can live in BOTH its region group and
    // here, since the Seaships chip collects sailing venues regardless of their home region (NB-38).
    private static readonly HashSet<uint> SeashipTerritories = new() { 1142, 708, 680, 900, 1206 };
    private static readonly HashSet<string> SeashipCutsceneBgs = new()
    {
        "ffxiv/ocn_o1/evt/o1e1/level/o1e1",   // Endless Ocean (o1e1)
        "ffxiv/sea_s1/evt/s1e7/level/s1e7",   // Limsa Lominsa intro ship (s1e7)
        "ex2/03_ocn_o3/evt/o3e2/level/o3e2",  // Seaship (o3e2) - NB-38
    };
    // Cutscene stages (populated by the plugin from CutsceneStageService). OnLoadCutscene loads by index.
    public struct CutsceneEntry { public string Name; public string NameEn; public string Region; public string Quest; public string Code; public string Bg; public uint Id; public int Index; public bool Lab; public bool Dressed; public bool SetPiece; public bool EarlyAccess; }   // EarlyAccess: 8.0 抢先地图（需本地资产目录）   // b287 SetPiece: a scene built from bundles, listed in its own subsection   // b263 Lab (auto-ranked set) / b266 Dressed (has a cutscene dressing)
    public List<CutsceneEntry> CutsceneEntries = new();

    // b266: dressed entries indexed by territory, rebuilt whenever the plugin swaps in a new CutsceneEntries list.
    private List<CutsceneEntry>? dressingIndexSource;
    private Dictionary<uint, List<CutsceneEntry>> dressingIndex = new();
    private static readonly List<CutsceneEntry> NoDressings = new();
    private List<CutsceneEntry> DressingsFor(uint territoryId)
    {
        if (!ReferenceEquals(dressingIndexSource, CutsceneEntries))
        {
            dressingIndexSource = CutsceneEntries;
            dressingIndex = CutsceneEntries.Where(e => e.Dressed && e.Id != 0)
                .GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.OrderBy(e => e.Lab).ThenBy(e => e.Quest).ToList());
        }
        return dressingIndex.TryGetValue(territoryId, out var l) ? l : NoDressings;
    }

    // v0.7.232: build version in the window title so it's never a guess which build is running (e.g. the Dalamud
    // assembly-cache cases where the plugin list shows a version the running code doesn't match). Computed once.
    // NB-8/NB-9: the "· Testing b<N>" suffix is compiled in ONLY when HMS_TESTING is defined (see the testing
    // HMSync.csproj). Prod's csproj does NOT define it, so even though this source file is copied verbatim on
    // promotion, the suffix #if-compiles-out and the shipped build's stamp stays clean. Do NOT promote the
    // HMS_TESTING DefineConstants line.
#if HMS_TESTING
    // Internal build number baked by the testing csproj (AssemblyMetadata "InternalBuild"). Post-GA counter,
    // monotonic, never reset - a separate lineage from the pre-release S###/v0.7.### markers. Bumped by ONE in the
    // testing csproj each time a build is cut for testing/handoff (logged in WORKING-CHANGELOG). Declared BEFORE
    // WindowTitle: static field initializers run in textual order, and WindowTitle reads this.
    private static readonly string InternalBuild =
        System.Reflection.Assembly.GetExecutingAssembly()
            .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "InternalBuild")?.Value ?? "?";
#endif
    private static readonly string WindowTitle =
        "HMapSync-CN  v" +
#if HMS_TESTING
        (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?")
        + "  · Testing b" + InternalBuild
#else
        // Full 4-part version (HMS's patch number is the 4th component, e.g. 1.0.0.4): ToString(), not ToString(3),
        // or the prod header freezes at "1.0.0" across every patch.
        (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?")
#endif
        ;
    public Action<int>? OnLoadCutscene;

    // Territory -> quest/duty name (from the cutscene-territory-index join). Replaces the generic "Quest battle"/
    // "Solo duty" variant tag with the actual quest for searchability.
    private static readonly Dictionary<uint, string> QuestNames = new() { [128]="The Gridanian Envoy", [129]="My First Daggers", [130]="The Gridanian Envoy", [131]="In Thal's Name", [132]="Close to Home", [133]="Spear of the Fearless", [134]="Just Deserts", [137]="Peasants by Day, Ninjas by Night", [138]="Slave to the Code", [140]="Operation Archon", [141]="Way Down in the Hole", [145]="Keeping the Flame Alive", [146]="The Wrath of Qarn", [148]="Spirithold Broken", [152]="You Have Selected Regicide", [153]="Her Last Vow", [154]="Sweet Dreams Are Made of Peace", [155]="The Path of the Righteous", [156]="Magiteknical Difficulties", [176]="A Reoccurring Bug", [180]="Quake Me Up Before You O'Ghomoro", [181]="Coming to Limsa Lominsa", [198]="A Mizzenmast Repast", [204]="To Guard a Guardian", [205]="Renewing the Covenant", [210]="Duty, Honor, Country", [212]="All Good Things", [225]="Spirithold Broken", [226]="To Guard a Guardian", [227]="Leia's Legacy", [228]="Violators Will Be Shot", [229]="To Catch a Poacher", [230]="Homecoming", [231]="The One That Got Away", [232]="Nouveau Riche", [233]="Chasing Shadows", [234]="Trial by Water", [235]="In Nature's Embrace", [236]="The One That Got Away", [237]="A Dangerous Proposition", [238]="Lance of Destiny", [239]="Proof of Might", [240]="Proof of Might", [248]="Way Down in the Hole", [249]="Victory in Peril", [250]="Curious Gorge Meets His Match", [251]="Return of the Holyfist", [252]="Lurkers in the Grotto", [253]="Ul'dah's Most Wanted", [254]="That Old Familiar Feeling", [255]="The Face of Thal", [256]="On Holy Ground", [257]="The Rematch", [258]="The Spirit Is Willing", [259]="Keeping the Spirit Alive", [260]="Star-crossed Rivals", [261]="Return of the Holyfist", [262]="Axe in the Stone", [263]="The Mountain That Strides", [264]="Bleeder of the Pack", [265]="Bringing Down the Mountain", [266]="The Threat of Superiority", [267]="The Threat of Perplexity", [268]="The Hidden Chapter", [269]="Facing Your Demons", [270]="Underneath the Sultantree", [271]="Duty, Honor, Country", [272]="Just Deserts", [273]="Oh Captain, My Captain", [274]="Into a Copper Hell", [275]="Lord of the Inferno", [277]="The Company You Keep (Twin Adder)", [278]="The Company You Keep (Immortal Flames)", [279]="The Company You Keep (Maelstrom)", [280]="Feint and Strike", [285]="Tactical Planning", [286]="Over the Rails", [287]="Pincer Maneuver", [288]="Sinking Doesmaga", [289]="Trial by Wind", [290]="Lance of Destiny", [291]="Like Mother, Like Daughter", [301]="In the Eyes of Gods and Men", [302]="The Heretic among Us", [303]="Brotherly Love", [304]="Notorious Biggs", [305]="Escape from Castrum Centri", [306]="Big Trouble in Little Ala Mhigo", [307]="The Lominsan Way", [308]="Fool Me Twice", [309]="Every Little Thing She Does Is Magitek", [310]="Pride and Duty (Will Take You from the Mountain)", [311]="How to Quit You", [312]="Parley in the Sagolii", [313]="Keeping the Oath", [314]="Brother from Another Mother", [315]="Five Easy Pieces", [316]="Into the Dragon's Maw", [317]="The Voidgate Breathes Gloomy", [318]="Always Bet on Black", [319]="Seer Folly", [320]="Heart of the Forest", [321]="Doing It the Bard Way", [322]="Requiem for the Fallen", [323]="Austerities of Flame", [324]="Austerities of Earth", [325]="Austerities of Wind", [326]="Primal Burdens", [327]="Forgotten but Not Gone", [328]="The Consequences of Anger", [329]="The Beast Within", [330]="History Repeating", [331]="Lady of the Vortex", [335]="Escape from Castrum Centri", [339]="Where the Heart Is (Mist)", [340]="Where the Heart Is (The Lavender Beds)", [341]="Where the Heart Is (The Goblet)", [351]="An Uninvited Ascian", [379]="Guardian of Eorzea", [392]="The Ties That Bind", [393]="The Ties That Bind", [395]="The Wyrm's Roar", [397]="Over the Wall", [398]="Where the Chocobos Roam", [399]="A Great New Nation", [400]="Mourn in Passing", [401]="Onwards and Upwards", [402]="The First Flight of the Excelsior", [403]="Return of the Bull", [404]="Stray into the Shadows", [405]="Stifled Screams", [406]="Slave to the Code", [407]="Grinners in the Mist", [408]="Sweet Sorrows", [409]="Cloying Victory", [410]="The Reason Roaille", [411]="My First Mudra", [412]="Once Upon a Time in Doma", [413]="Ninja Bathin'", [414]="The Crow Knows", [415]="Master and Student", [418]="Coming to Ishgard", [419]="A Knight's Calling", [427]="Divine Reckoning", [428]="The Sins of Antiquity", [433]="To Siege or Not to Siege", [439]="Landing a Stable Job", [453]="And My Axe", [454]="Forward, the Royal Marines", [455]="A Series of Unfortunate Events", [456]="Divine Intervention", [457]="Sounding Out the Amphitheatre", [458]="Fire and Blood", [459]="Close Encounters of the VIth Kind", [460]="Keeping the Flame Alive", [461]="Familiar Faces", [462]="Lord of the Hive", [463]="In the Eye of the Beholder", [464]="Hands of Healing", [465]="The Defiant Ones", [466]="Quarantine", [467]="Destruction in the Name of Justice", [468]="Duty and the Beast", [469]="A Journey of Purification", [470]="Sworn Upon a Lance", [471]="Blood on the Sands", [472]="A Joye-ful Reunion", [473]="Fortune Favors the Bole", [474]="Slings and Arrows", [475]="Spearheading Initiatives", [476]="The Hands of Fate", [477]="Dragoon's Fate", [478]="A Great New Nation", [479]="At the End of Our Hope", [480]="Ewer Right", [481]="Feather in the Cap", [482]="When Gnaths Cry", [483]="Against the Shadow", [484]="Ninja Assassin", [485]="An Illuminati Incident", [486]="Master of Marksmanship", [487]="Securing the Locks", [488]="The Power of a Tourney", [489]="Rise of the Machinists", [490]="In Her Defense", [491]="Appetite for Destruction", [492]="The Ballad of Oblivion", [493]="This Little Sword of Mine", [494]="Heroic Reprise", [495]="Declaration of Blood", [496]="Kindred Spirits", [497]="Absolution", [498]="Big Sollerets to Fill", [499]="Ishgardian Justice", [500]="Our Answer", [501]="The Flame in the Abyss", [502]="I Could Have Tranced All Night", [503]="A Flare for the Dramatic", [504]="A World Away", [505]="The Pulsing Heart", [507]="Heavensward", [513]="As Goes Light, So Goes Darkness", [533]="A Spectacle for the Ages", [553]="One Step Behind", [560]="The Fate of Stars", [567]="The Weeping City", [569]="An End to the Song", [588]="Judgment Day", [592]="One Life for One World", [611]="Think of the Children", [612]="A Beacon for Bad Things", [613]="Once More, to the Ruby Sea", [614]="A Silence in Three Parts", [620]="A Familiar Face Forgotten", [621]="Upon the Great Loch's Shore", [622]="In the Footsteps of Bardam the Brave", [628]="Come Rain or Shrine", [633]="Fly Free, My Pretty", [634]="His Forgotten Home", [635]="Lyse Takes the Lead", [636]="Fly Free, My Pretty", [639]="By the Grace of Lord Lolorito", [640]="A Beacon for Bad Things", [641]="I Dream of Shirogane", [647]="Choices and Paths", [648]="The Power to Protect", [657]=" A Test of Courage", [658]="Return to the Rift", [659]="In Crimson It Began", [664]="Come Rain or Shrine", [665]="It's Probably a Trap", [666]="Master Musosai", [667]="Foxfire", [668]="The Crimson Duelist", [669]="Shades of Shatotto", [670]="Best Served with Cold Steel", [671]="Rhalgr's Beacon", [672]="Stained in Scarlet", [673]="One Golem to Rule Them All", [675]="A Vermilion Vendetta", [676]="Nightkin", [678]="What She Always Wanted", [680]="Not without Incident", [681]="A Glimpse of Madness", [682]="The World Turned Upside Down", [683]="The Lady of Bliss", [684]="The Resonant", [685]="The Time between the Seconds", [686]="The Key to Victory", [687]="The Measure of His Reach", [688]="Naadam", [690]="The Hunt for Omega", [699]="Release the Hounds", [700]="The Mongrel and the Knight", [701]="An Egi-stential Crisis", [702]="An Art for the Living", [703]="One Autumn's Secret", [704]="Sweet Dreams Are Made of Peace", [705]="In Thal's Name", [706]="Raising the Sword", [707]="With Heart and Steel", [708]="Blood on the Deck", [709]="The Face of True Evil", [710]="Matsuba Mayhem", [711]="The Battle on Bekko", [713]="Dark as the Night Sky", [714]="Dragon Sound", [715]="The Orphans and the Broken Blade", [716]="Our Compromise", [717]="Curious Gorge Meets His Match", [718]="The Heart of the Problem", [721]="In Loving Memory", [722]="Our Unsung Heroes", [723]="When Clans Collide", [724]="The Hunt for Omega", [726]="A Game of Life and Death", [727]="Stormblood", [735]="A City Fallen", [736]="Dramatis Personae", [737]="Return of the Bull", [738]="Echoes of an Echo", [744]="Storm on the Horizon", [756]="Return to the Rift", [757]="Hope on the Waves", [759]="The Primary Agreement", [760]=" Schism between Sisters", [764]="An Auspicious Encounter", [769]="Emissary of the Dawn", [781]="Tortoise in Time", [786]="The Primary Agreement", [787]="Desire", [797]="The Will of the Moon", [807]="In the Beginning, There Was Chaos", [808]="In the End, There Is Omega", [809]="The Sinister Soirée", [812]="In the End, There Is Omega", [813]="The Syrcus Trench", [814]="The Soul of Temperance", [815]="In Search of Alisaie", [816]="The Hardened Heart", [817]="The Lost and the Found", [818]="To Storm-tossed Seas", [819]="The Syrcus Trench", [820]="City of Final Pleasures", [829]="Parley on the Front Lines", [830]="A Requiem for Heroes", [833]="Messenger of the Winds", [834]="Messenger of the Winds", [839]="In the Dark of Night", [842]="The Syrcus Trench", [844]="Travelers of Norvrandt", [857]="Deploy the Core", [859]="Legend of the Not-so-hidden Temple", [860]="Full Steam Ahead", [861]="The Oracle of Light", [862]="When It Rains", [863]="A Feast of Lies", [864]="A-Digging We Will Go", [865]="Hired Gunblades", [866]="Steel against Steel", [867]="Gamboling for Gil", [868]="Save the Last Dance for Me", [869]="To Have Loved and Lost", [870]="The Soul of Temperance", [871]="Courage Born of Fear", [872]="A Tearful Reunion", [873]="The Hardened Heart", [874]="The Lost and the Found", [875]="The Hunter's Legacy", [876]="Nyelbert's Lament", [877]="The Syrcus Trench", [878]="In the Middle of Nowhere", [880]="Extinguishing the Last Light", [881]="Shadowbringers", [886]="Towards the Firmament", [889]=" Manic Pixie Dream Realm", [890]=" Manic Pixie Dream Realm", [891]=" Sustenance for the Soul", [892]=" As the Heart Bids", [893]="Vows of Virtue, Deeds of Cruelty", [894]=" As the Heart Bids", [895]="On the Threshold", [911]="The Bozja Incident", [914]="A Sleep Disturbed", [915]="Path to the Past", [918]="Beneath the Surface", [919]="Sleep Now in Sapphire", [920]="Time to Focus", [921]="Pretty in Peaches", [925]="Sleep Now in Sapphire", [926]="Sleep Now in Sapphire", [928]="Brave New World", [931]="Hope's Confluence", [932]="Faded Memories", [954]="The Great Ship Vylbrand", [955]="Fit for a Queen", [956]="A Labyrinthine Descent", [957]="For Thavnair Bound", [958]="A Frosty Reception", [959]="A Trip to the Moon", [960]="Unto the Heavens", [961]="Hope Upon a Flower", [962]="The Next Ship to Sail", [963]="Skies Aflame", [964]="Fit for a Queen", [967]="Blood of Emerald", [971]="The Killer Instinct", [977]="Death Unto Dawn", [979]="Ascending to Empyreum", [987]="Skies Aflame", [991]="Duty in the Sky with Diamond", [1001]="Our Aching Souls", [1010]="A Frosty Reception", [1011]="In from the Cold", [1012]="As the Heavens Burn", [1013]="Endwalker", [1014]="Worthy of His Back", [1015]="A Path Unveiled", [1016]="To Calmer Seas", [1017]="Laid to Rest", [1018]="Ever March Heavensward", [1019]="The Gift of Mercy", [1020]="The Harvest Begins", [1021]="The Killing Art", [1022]="Sage's Focus", [1023]="Life Ephemeral, Path Eternal", [1024]="Gateway of the Gods", [1025]="Where Familiars Dare", [1026]="Endwalker", [1027]="You're Not Alone", [1028]="The Martyr", [1029]="Endwalker", [1030]="Her Children, One and All", [1031]="Hope Upon a Flower", [1049]="Operation Archon", [1051]="Forlorn Glory", [1052]="The Ultimate Weapon", [1053]="The Ultimate Weapon", [1056]="Alzadaal's Legacy", [1057]="Restricted Reading", [1061]="A Mission in Mor Dhona", [1068]="The Steps of Faith", [1073]=" Signs of the Past", [1077]="The Wind Rises", [1078]="A World with Light and Life", [1079]="Eater of Souls", [1089]="In Search of Azdaja", [1091]="Where Everything Begins", [1092]="The Wind Rises", [1093]="One Final Wish", [1094]="Be Our Guest", [1115]="Generational Bonding", [1119]="King of the Mountain", [1120]="An Unforeseen Bargain", [1125]="Desires Untold", [1158]="Pandæmonium Awakens", [1159]="Abyssal Dark", [1161]="Going Haam", [1162]="Back to Action", [1166]="The Path Infernal", [1170]="And the Land Would Tremble", [1171]="On the Cloud", [1177]="The Game Is Afoot", [1181]="Down in the Dark", [1182]="The Heart of the Myth", [1183]="Gentlemen at Heart", [1184]="Down in the Dark", [1185]="A New World to Explore", [1186]="Solution Nine", [1187]="To Urqopacha", [1188]="To Kozama'uka", [1189]="The Leap to Yak T'el", [1190]="The Long Road to Xak Tural", [1191]="All Aboard", [1192]="Through the Gate of Gold", [1197]="Just Crowning Around", [1206]="A New World to Explore", [1210]="A Father First", [1211]="Taking a Stand", [1212]="The Feat of the Brotherhood", [1213]="The Protector and the Destroyer", [1214]="Dreams of a New Day", [1215]="An Antidote for Anarchy", [1216]="A Hunter True", [1217]="The Mightiest Shield", [1218]="Heroes and Pretenders", [1219]="All Aboard", [1220]="The Resilient Son", [1221]="Dawntrail", [1222]="Through the Gate of Gold", [1223]="Twisted Vengeance", [1224]="A New Challenger Appears", [1233]="Mind over Manor", [1234]="Somewhere Only She Knows", [1235]="Fangs of the Viper", [1236]="Vengeance of the Viper", [1237]="A Cosmic Homecoming", [1244]="The Warmth of Family", [1246]="Bar the Passage", [1253]="Spreading the Warmth and Cheer", [1254]="In Search of the Past", [1255]="Picking Up the Torch", [1264]="An Otherworldly Encounter", [1265]="The Hollow Promise", [1268]="A Glimmer of the Past", [1269]="One Last Hurrah", [1274]="Descent to the Foundation", [1275]="Descent to the Foundation", [1276]="Twisted Vengeance", [1277]="One Last Hurrah", [1291]="Go Forth, Brave Explorers", [1299]="Preservation Their Purpose", [1301]="The White Wanderer", [1305]="Frights of Fancy", [1310]="Mission of Gravity", [1312]="A Terminal Invitation", [1319]="The Forests of Paradise", [1328]="Where We Call Home", [1332]="Beyond the Mountains", [1334]="Through the Thunder", [1337]="A Spellbinding Read", [1338]="Where We Call Home", [1369]="守護天節と面妖なかくれんぼ", [1373]="A Grave Presentiment" };
    // Residential districts sit under City by IntendedUse (Town), but belong in Housing.
    // CN port: resolved from TerritoryType PlaceName at build time instead of English literals, so the names match the
    // client language. Mist 339, The Lavender Beds 340, The Goblet 341, Shirogane 641, Empyreum 979.
    private static readonly uint[] HousingDistrictTerritories = { 339, 340, 341, 641, 979 };
    private static readonly HashSet<string> HousingDistricts = new();
    // 下标 6 = 8.0 抢先（Evercold，Stage.Expansion "EC"）：只有抢先过场舞台会用到，地图簇的 Ex 不会到 6。
    private static readonly string[] ExShort = { "重生", "苍穹", "红莲", "暗影", "晓月", "金曦", "8.0" };
    private static readonly string[] ExLong =
        { "重生之境", "苍穹之禁城", "红莲之狂潮", "暗影之逆焰", "晓月之终焉", "金曦之遗辉", "8.0 抢先体验" };

    private enum GroupKind { None, Region, Expansion, Type }
    private static GroupKind GroupKindFor(string cat) => cat switch
    {
        "World" or "City" or "Housing" or "Solo Instances" or "Solo Duty" or "All" => GroupKind.Region,
        "Dungeon" or "Variant & Criterion" or "Trial" or "Raid" => GroupKind.Expansion,
        "Other" => GroupKind.Type,   // Other sub-groups by its distinct kinds (Barracks, Hall of the Novice, …)
        _ => GroupKind.None,         // Inn, Deep Dungeon, PvP, Waiting Room, Seasonal, Treasure Map, Cosmic, Gold Saucer → flat
    };

    // Two-key: a duty ContentType (the Duty-Finder classifier) wins; otherwise TerritoryIntendedUse. Merges Raid1/2/
    // Alliance/Chaotic → Raid, Variant/Criterion → one, Gold-Saucer content (GATEs etc.) → Gold Saucer, exploratory
    // zones → Field Operations, and (as requested) Mordion Gaol → Housing.
    // CN port: keyed by ContentType RowId instead of its (localised) Name, so the classifier works on non-English
    // clients. 2 Dungeons, 4 Trials, 5 Raids, 28 Ultimate Raids, 37 Chaotic Alliance Raid, 21 Deep Dungeons, 6 PvP,
    // 30 V&C Dungeon Finder, 19 Gold Saucer.
    private static string CategoryFor(uint use, uint contentType) => contentType switch
    {
        2 => "Dungeon",
        4 => "Trial",
        5 or 28 or 37 => "Raid",
        21 => "Deep Dungeon",
        6 => "PvP",
        30 => "Variant & Criterion",
        19 => "Gold Saucer",
        _ => use switch
        {
            0 => "City",
            1 => "World",
            2 => "Inn",
            13 or 14 => "Housing",
            5 => "Housing",                        // Mordion Gaol (as requested)
            15 or 54 => "Solo Instances",
            29 => "Solo Duty",
            3 => "Dungeon",
            4 or 57 or 58 => "Variant & Criterion",
            7 or 10 => "Trial",
            8 or 16 or 17 or 36 => "Raid",
            31 => "Deep Dungeon",
            12 => "Waiting Room",
            32 or 34 or 40 or 63 => "Seasonal",
            33 => "Treasure Map",
            60 => "Cosmic Exploration",
            18 or 28 or 37 or 39 => "PvP",
            20 or 23 or 25 or 44 => "Gold Saucer",                     // Chocobo Racing, Gold Saucer, LoV, Leap of Faith
            26 or 38 or 41 or 47 or 48 or 61 => "Field Operations",    // Exploratory/Diadem, Eureka, Bozja/Zadnor, Occult
            52 or 53 => "Raid",                                        // Delubrum Reginae (Normal/Savage) - a 48-man duty
            _ => "Other",
        },
    };

    // Humanised kind name, for grouping the Other tab by its distinct types.
    private static string UseName(uint use) => use switch
    {
        6 => "初始区域",
        22 => "婚礼",
        27 => "新人训练所",
        30 => "军队兵营",
        35 or 50 or 51 => "九宫幻卡",
        45 => "假面狂欢",
        46 => "出海垂钓",
        52 or 53 => "女王古殿",
        59 => "假日游乐园",
        _ => "杂项",
    };

    // v0.7.229: Cosmic Exploration, Field Operations, and Gold Saucer are their own chips again (previously folded into
    // Other). Gold Saucer carries a lot of adventuring maps; the other two are RP-relevant field zones. Empty set =
    // nothing folds into Other, so the classifier's categories surface directly. Consolidate() is now a pass-through
    // but kept so the call sites don't churn and re-folding later is a one-line change.
    private static readonly HashSet<string> ConsolidatedIntoOther = new();
    private static string Consolidate(string cat) => ConsolidatedIntoOther.Contains(cat) ? "Other" : cat;

    // The canonical entry for a cluster: an Overworld/Town entry, else a base duty (CFC name without a tier suffix),
    // else the lowest id. So Hullbreaker → the dungeon, The Navel → normal, Central Shroud → the overworld.
    /// <summary>
    /// v0.7.361: resolve a free-text zone name to a territory ID for "/hms load &lt;name&gt;".
    /// Reuses the map picker's cluster list (territories folded by place name) and its PickPrimary heuristic, so a
    /// name that has several territory rows (Kugane = the city plus 4 quest copies) resolves to the canonical one
    /// rather than an arbitrary duplicate.
    ///
    /// Ranking, best first:
    ///   1. exact name match (case-insensitive)      "kugane castle" → Kugane Castle
    ///   2. whole-word prefix match                   "kugane"        → Kugane  (beats "Kugane Castle"/"Kugane Ohashi")
    ///   3. substring match                           "ohashi"        → Kugane Ohashi
    /// Within a tier: prefer a City/overworld category, then the shorter name (the plain place beats the compound
    /// one), then the lower territory ID. Returns false with a null name when nothing matches.
    /// </summary>
    public bool ResolveZoneByName(string query, out uint territoryId, out string resolvedName, out int otherMatches)
    {
        territoryId = 0; resolvedName = ""; otherMatches = 0;
        if (string.IsNullOrWhiteSpace(query)) return false;
        if (clusters == null) BuildClusters();
        if (clusters == null || clusters.Count == 0) return false;

        var q = query.Trim().ToLowerInvariant();

        // tier: 0 = exact, 1 = prefix, 2 = substring; lower is better
        (ZoneCluster c, int tier)? best = null;
        int matchCount = 0;
        foreach (var c in clusters)
        {
            var key = c.Key.ToLowerInvariant();
            int tier;
            if (key == q) tier = 0;
            else if (key.StartsWith(q, StringComparison.Ordinal)) tier = 1;
            else if (key.Contains(q, StringComparison.Ordinal)) tier = 2;
            else continue;

            matchCount++;
            if (best == null || Better(c, tier, best.Value.c, best.Value.tier)) best = (c, tier);
        }
        if (best == null) return false;

        territoryId = best.Value.c.Primary.Id;
        resolvedName = best.Value.c.Key;
        otherMatches = matchCount - 1;
        return true;
    }

    // Is (ca,ta) a better resolution than (cb,tb)? Tier first, then city-ness, then shorter name, then lower id.
    private static bool Better(ZoneCluster ca, int ta, ZoneCluster cb, int tb)
    {
        if (ta != tb) return ta < tb;
        bool cityA = IsMainish(ca), cityB = IsMainish(cb);
        if (cityA != cityB) return cityA;
        if (ca.Key.Length != cb.Key.Length) return ca.Key.Length < cb.Key.Length;
        return ca.Primary.Id < cb.Primary.Id;
    }

    // "Main" places a user most likely means: cities and overworld field zones (TerritoryIntendedUse 0/1 is what
    // PickPrimary already treats as canonical), plus anything the picker categorised as a City.
    private static bool IsMainish(ZoneCluster c)
        => c.Category == "City" || c.Primary.Use == 0 || c.Primary.Use == 1;

    private static ZoneRow PickPrimary(List<ZoneRow> lst)
    {
        foreach (var r in lst) if (r.Use == 0 || r.Use == 1) return r;
        foreach (var r in lst) if (r.CfcName.Length > 0 && !r.CfcName.Contains('(')) return r;
        return lst[0];
    }

    private void BuildClusters()
    {
        clusters = new List<ZoneCluster>();
        try
        {
            var sheet = dataManager.GetExcelSheet<TerritoryType>();
            if (sheet == null) { log.Warning("[HMSync] [MAPS] TerritoryType sheet null"); return; }

            string PlaceNameOf(uint id, string fallback)
                => sheet.GetRowOrDefault(id)?.PlaceName.ValueNullable?.Name.ToString() is { Length: > 0 } n ? n : fallback;
            HousingDistricts.Clear();
            foreach (var id in HousingDistrictTerritories) HousingDistricts.Add(PlaceNameOf(id, ""));
            var empyreumName = PlaceNameOf(979, "Empyreum");
            var limsaUpperName = PlaceNameOf(128, "Limsa Lominsa Upper Decks");

            // 预扫描 ContentFinderCondition：一个地图 ID 可能被多个难度/副本共享（普通/极/零式/幻巧等），
            // 把所有关联的副本名都建索引，避免按副本名搜索漏项。
            var cfcNamesByTerritory = new Dictionary<uint, List<string>>();
            var cfcSheet = dataManager.GetExcelSheet<ContentFinderCondition>();
            if (cfcSheet != null)
            {
                foreach (var cfcRow in cfcSheet)
                {
                    uint tid = cfcRow.TerritoryType.RowId;
                    if (tid == 0) continue;
                    var cn = cfcRow.Name.ToString();
                    if (string.IsNullOrWhiteSpace(cn)) continue;
                    if (!cfcNamesByTerritory.TryGetValue(tid, out var list))
                        cfcNamesByTerritory[tid] = list = new List<string>();
                    if (!list.Contains(cn)) list.Add(cn);
                }
            }

            var byName = new Dictionary<string, List<ZoneRow>>();
            foreach (var row in sheet)
            {
                if (row.RowId == 0) continue;
                var name = row.PlaceName.ValueNullable?.Name.ToString() ?? "";
                if (string.IsNullOrEmpty(name)) continue;   // fold key is the place name; unnamed are skipped
                var region = row.PlaceNameRegion.ValueNullable?.Name.ToString() ?? "";
                var use = row.TerritoryIntendedUse.RowId;
                var ex = (byte)row.ExVersion.RowId;
                string cfcName = ""; uint ctype = 0; int sort = 0;
                var cfc = row.ContentFinderCondition.ValueNullable;
                if (cfc.HasValue)
                {
                    cfcName = cfc.Value.Name.ToString();
                    ctype = cfc.Value.ContentType.RowId;
                    sort = cfc.Value.SortKey;
                }
                cfcNamesByTerritory.TryGetValue(row.RowId, out var allCfcs);
                if (string.IsNullOrEmpty(cfcName) && allCfcs != null && allCfcs.Count > 0) cfcName = allCfcs[0];
                var zr = new ZoneRow
                {
                    Id = row.RowId, Name = name, Region = region, Use = use, Ex = ex,
                    Category = CategoryFor(use, ctype), CfcName = cfcName, AllCfcNames = allCfcs, SortKey = sort,
                    Cfc = row.ContentFinderCondition.RowId,
                };
                if (zr.Id == 886) { zr.Name = empyreumName; zr.Category = "Housing"; }   // Firmament folds under Empyreum
                if (zr.Id == 181) { zr.Name = limsaUpperName; zr.Category = "City"; }   // Limsa opening folds under the city
                if (SeashipTerritories.Contains(zr.Id)) zr.Category = "Seaships";       // v0.7.235: curated thematic chip - ship decks/voyages, great for RP
                if (HousingDistricts.Contains(zr.Name)) zr.Category = "Housing";                    // residential districts → Housing
                if (!byName.TryGetValue(zr.Name, out var lst)) { lst = new List<ZoneRow>(); byName[zr.Name] = lst; }
                lst.Add(zr);
            }
            foreach (var kv in byName)
            {
                kv.Value.Sort((a, b) => a.Id.CompareTo(b.Id));
                // CN port: deep-dungeon floor sets go by duty row, which runs in floor order. TerritoryType ids do not
                // (Heaven-on-High 31-40 is 782, after 41-50 at 773). Rows without a duty go last.
                if (kv.Value.Exists(r => r.Category == "Deep Dungeon"))
                    kv.Value.Sort((a, b) => a.Cfc == 0 != (b.Cfc == 0) ? (a.Cfc == 0 ? 1 : -1)
                                          : a.Cfc != b.Cfc ? a.Cfc.CompareTo(b.Cfc) : a.Id.CompareTo(b.Id));
                var primary = PickPrimary(kv.Value);
                clusters.Add(new ZoneCluster
                {
                    Key = kv.Key, Primary = primary, Variants = kv.Value,
                    Category = Consolidate(primary.Category), Region = primary.Region, Ex = primary.Ex,
                    TypeName = ConsolidatedIntoOther.Contains(primary.Category) ? primary.Category : UseName(primary.Use),
                });
            }
            log.Information("[HMSync] [MAPS] " + clusters.Count + " clusters from named territories");
        }
        catch (Exception ex)
        {
            log.Error("[HMSync] [MAPS] cluster build failed: " + ex.Message);
        }
    }

    private void DrawZonesTab()
    {
        var tabFlags = ImGuiTabItemFlags.None;
        if (focusZonesTab) { tabFlags = ImGuiTabItemFlags.SetSelected; focusZonesTab = false; }
        if (!ImGui.BeginTabItem("地图", tabFlags)) return;
        // 收藏夹分段自带「+ 收藏当前」，状态条上的同名按钮就不重复显示。
        BeginTabBody("##zonesbody", showStripFav: !mapsShowFavorites);
        int seg = SegmentedBar("maps", new[] { "地图目录", "★ 收藏夹 (" + config.PhotoBookmarks.Count + ")" }, mapsShowFavorites ? 1 : 0);
        if (seg >= 0) mapsShowFavorites = seg == 1;
        ImGui.Spacing();
        if (mapsShowFavorites) DrawFavoritesBody();
        else DrawMapInventory(0f);
        EndTabBody();
        ImGui.EndTabItem();
    }

    // 分类分两层：常用的一行 chip 直接点，其余收进「更多 ▼」弹窗；选中的是低频分类时，「更多」按钮换成它的名字并高亮。
    private static readonly string[] PrimaryCategories =
        { "All", "World", "City", "Housing", "Dungeon", "Trial", "Raid", "Cutscenes", "Evercold" };

    private void DrawCategoryChips()
    {
        var acc = Accent();
        var style = ImGui.GetStyle();
        float avail0 = ImGui.GetContentRegionAvail().X, x = 0f; const float gap = 6f;
        bool Chip(string label, string id, bool on, float? width = null)
        {
            float w = width ?? ImGui.CalcTextSize(label).X + style.FramePadding.X * 2f + 4f;
            if (x > 0f) { if (x + gap + w > avail0) x = 0f; else { ImGui.SameLine(0f, gap); x += gap; } }
            ImGui.PushStyleColor(ImGuiCol.Button, on ? Darken(acc, 0.5f) : ChipRest());
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ChipHover());
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, ChipHover());
            ImGui.PushStyleColor(ImGuiCol.Text, on ? Lighten(acc, 1.05f) : ChipText());
            bool clicked = ImGui.Button(label + "##" + id, new Vector2(w, 0f));
            ImGui.PopStyleColor(4);
            x += w;
            return clicked;
        }
        for (int i = 0; i < PrimaryCategories.Length; i++)
            if (Chip(CatLabel(PrimaryCategories[i]), "cat" + i, activeCat == PrimaryCategories[i])) activeCat = PrimaryCategories[i];

        bool moreActive = Array.IndexOf(PrimaryCategories, activeCat) < 0;
        if (Chip((moreActive ? CatLabel(activeCat) : "更多") + " ▼", "catmore", moreActive))
            ImGui.OpenPopup("##morecats");
        if (ImGui.BeginPopup("##morecats"))
        {
            var more = Categories.Where(c => Array.IndexOf(PrimaryCategories, c) < 0).ToArray();
            float cellW = more.Max(c => ImGui.CalcTextSize(CatLabel(c)).X) + style.FramePadding.X * 2f + 8f;
            for (int i = 0; i < more.Length; i++)
            {
                if (i % 3 != 0) ImGui.SameLine(0f, gap);
                bool on = activeCat == more[i];
                PushChipColors(on, false);
                if (ImGui.Button(CatLabel(more[i]) + "##morecat" + i, new Vector2(cellW, 0f)))
                {
                    activeCat = more[i];
                    ImGui.CloseCurrentPopup();
                }
                ImGui.PopStyleColor(4);
            }
            ImGui.EndPopup();
        }
    }

    // The tier/instance tag shown on a variant sub-row (the parent already carries location).
    private static string VariantTag(ZoneRow v)
    {
        if (v.Id == 886) return "天穹街";   // The Firmament - festival face of the Empyreum housing district
        if (v.CfcName.Length > 0 && v.CfcName.IndexOf('(') >= 0)
        {
            int tp = v.CfcName.IndexOf('(');
            return v.CfcName.Substring(tp).Trim('(', ')', ' ');
        }
        if (v.CfcName.Length > 0)
        {
            int p = v.CfcName.IndexOf('(');
            if (p >= 0) return v.CfcName.Substring(p).Trim('(', ')', ' ');
            // CN port: CN duty names carry no "(...)" tier suffix, so show the full duty name - otherwise same-place
            // variants (e.g. 诗想空间: 968 DSR vs 1166) were indistinguishable "副本" rows.
            return v.CfcName + " · " + v.Id;
        }
        if (QuestNames.TryGetValue(v.Id, out var questName)) return SceneNames.Quest(questName) + " · " + v.Id;
        return v.Use switch
        {
            0 => "城镇",
            1 => "野外",
            6 => "初始区域",
            9 => "任务战",
            15 or 54 => "单人剧情",
            29 => "单人任务",
            4 => "多变迷宫",
            57 or 58 => "异闻迷宫",
            _ => "副本",
        };
    }

    private string InfoText(ZoneCluster c)
    {
        if (activeCat == "All") return CatLabel(c.Category);                          // mixed view → the kind
        if (c.Category == "Deep Dungeon") return c.Variants.Count + " 组楼层";
        if (GroupKindFor(c.Category) == GroupKind.Expansion)
            return string.IsNullOrEmpty(c.Region) ? "" : c.Region;         // content grouped by exp → location
        return c.Ex < ExShort.Length ? ExShort[c.Ex] : "";                 // places/flat → expansion
    }

    private void DrawMapInventory(float tableHeight)
    {
        if (clusters == null) BuildClusters();

        // Search + Clear.
        ImGui.SetNextItemWidth(-70f);
        ImGui.InputTextWithHint("##mapfilter", "按地图名、副本名、地区、任务或 ID 筛选…", ref filter, 128);
        ImGui.SameLine();
        bool hasFilter = !string.IsNullOrEmpty(filter);
        if (!hasFilter) ImGui.BeginDisabled();
        if (ImGui.Button("清空##mapfilter", new Vector2(-1, 0f))) filter = "";
        if (!hasFilter) ImGui.EndDisabled();
        // v0.7.229: "Named maps only" checkbox hidden. The named/unnamed split is a hand-maintained list, so the toggle
        // was inert (onlyNamed is read nowhere) - and unchecking would only surface black, mesh-less, unlit void maps
        // that are useless to browse. Users can still `hms load <id>` an unnamed zone manually. Re-enable this (and add
        // custom chip naming) once the map editor lands and empty maps become usable skeletons for custom builds.
        // ImGui.Checkbox("只显示有名称的地图", ref onlyNamed);
        ImGui.Spacing();

        // Category pill row (single-select): primary chips + a "More ▼" popup for the rest.
        DrawCategoryChips();
        ImGui.Spacing();

        if (activeCat == "Cutscenes") { DrawCutscenes(tableHeight); return; }
        if (activeCat == "Evercold") { DrawEvercoldTab(tableHeight); return; }

        static bool RowMatchesDuty(ZoneRow v, string q)
        {
            if (v.CfcName.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
            if (v.AllCfcNames != null)
                foreach (var cn in v.AllCfcNames)
                    if (cn.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        static string? FirstMatchedDuty(ZoneRow v, string q)
        {
            if (v.CfcName.Contains(q, StringComparison.OrdinalIgnoreCase)) return v.CfcName;
            if (v.AllCfcNames != null)
                foreach (var cn in v.AllCfcNames)
                    if (cn.Contains(q, StringComparison.OrdinalIgnoreCase)) return cn;
            return null;
        }

        // Filter clusters.
        var f = filter.Trim();
        IEnumerable<ZoneCluster> shownE = clusters!;
        if (activeCat != "All") shownE = shownE.Where(c => c.Category == activeCat);
        if (f.Length > 0)
        {
            if (uint.TryParse(f, out var fid))
                shownE = shownE.Where(c => c.Variants.Any(v => v.Id == fid) || c.Key.Contains(f, StringComparison.OrdinalIgnoreCase));
            else
                shownE = shownE.Where(c => c.Key.Contains(f, StringComparison.OrdinalIgnoreCase)
                                        || c.Region.Contains(f, StringComparison.OrdinalIgnoreCase)
                                        || c.Variants.Any(v => RowMatchesDuty(v, f))
                                        || c.Variants.Any(v => QuestNames.TryGetValue(v.Id, out var q) && (q.Contains(f, StringComparison.OrdinalIgnoreCase) || SceneNames.Quest(q).Contains(f, StringComparison.OrdinalIgnoreCase)))
                                        || c.Variants.Any(v => DressingsFor(v.Id).Any(e => (e.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || e.NameEn.Contains(f, StringComparison.OrdinalIgnoreCase))
                                                                                     || (e.Quest ?? "").Contains(f, StringComparison.OrdinalIgnoreCase))));   // b266
        }
        var list = shownE.ToList();

        var fav = config.FavouriteZones;
        var bmKeys = MapBookmarkKeys();   // 拍照收藏夹里已有的场景（「+收藏」列显示“已收藏”）
        float bmColW = ImGui.CalcTextSize("已收藏").X + ImGui.GetStyle().FramePadding.X * 2f + 4f;
        var acc2 = Accent();
        var gk = GroupKindFor(activeCat);

        // The table's right edge (for spanning section labels across columns, Excel-style).
        float rowRightEdge;
        { var tl0 = ImGui.GetCursorScreenPos(); rowRightEdge = tl0.X + ImGui.GetContentRegionAvail().X - 12f; }

        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable
                    | ImGuiTableFlags.Sortable | ImGuiTableFlags.PadOuterX;
        if (ImGui.BeginTable("##zonetbl", 5, flags, new Vector2(0f, tableHeight)))
        {
            SuspendWrap();   // v0.7.432
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("\u2605##star", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort | ImGuiTableColumnFlags.NoResize, 22f);
            ImGui.TableSetupColumn("ID", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.DefaultSort, 52f);
            ImGui.TableSetupColumn("地区 / 地图名", ImGuiTableColumnFlags.WidthStretch, 3f);
            ImGui.TableSetupColumn("信息", ImGuiTableColumnFlags.WidthFixed, 132f);
            ImGui.TableSetupColumn("收藏##bmcol", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort | ImGuiTableColumnFlags.NoResize, bmColW);
            ImGui.TableHeadersRow();

            int sortCol = 1; bool sortAsc = true;
            unsafe
            {
                var sp = ImGui.TableGetSortSpecs();
                var raw = sp.Handle;
                if (raw != null && raw->SpecsCount > 0 && raw->Specs != null)
                {
                    sortCol = raw->Specs->ColumnIndex;
                    sortAsc = raw->Specs->SortDirection != ImGuiSortDirection.Descending;
                }
            }
            System.Func<ZoneCluster, object> skey = sortCol switch
            {
                2 => c => c.Key,
                3 => c => c.Category,
                _ => c => c.Primary.Id,
            };
            IEnumerable<ZoneCluster> Sort(IEnumerable<ZoneCluster> src) => sortAsc ? src.OrderBy(skey) : src.OrderByDescending(skey);

            void DrawStar(uint id)
            {
                bool s = fav.Contains(id);
                ImGui.AlignTextToFramePadding();
                ImGui.PushStyleColor(ImGuiCol.Text, s ? acc2 : DimGlyph());
                if (ImGui.Selectable((s ? "\u2605" : "\u2606") + "##star" + id, false, ImGuiSelectableFlags.None, new Vector2(16f, 0f)))
                { if (s) fav.Remove(id); else fav.Add(id); config.Save(); }
                ImGui.PopStyleColor();
            }


            // Outline pill for the name; a fixed toggle slot before EVERY pill keeps all pill left-edges aligned
            // (the disclosure triangle sits in that slot for clusters; the slot is just empty space otherwise -
            // no placeholder glyph, which would only add noise). depth 1 = a nested variant row.
            void DrawNamePill(string label, uint id, bool multi, bool open, string cluKey, int depth, int csIndex = -1)
            {
                ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(9f, 2f));
                float slot = ImGui.GetFrameHeight();
                if (depth > 0) { ImGui.Dummy(new Vector2(slot + 16f, 1f)); ImGui.SameLine(0f, 4f); }
                if (multi)
                {
                    ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0f, 0f, 0f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ChipHover());
                    ImGui.PushStyleColor(ImGuiCol.ButtonActive, ChipHover());
                    ImGui.PushStyleColor(ImGuiCol.Text, ChipText());
                    if (ImGui.ArrowButton("##exp" + id, open ? ImGuiDir.Down : ImGuiDir.Right))
                    { if (open) expandedClusters.Remove(cluKey); else expandedClusters.Add(cluKey); }
                    ImGui.PopStyleColor(4);
                    ImGui.SameLine(0f, 4f);
                }
                else if (depth == 0) { ImGui.Dummy(new Vector2(slot, 1f)); ImGui.SameLine(0f, 4f); }

                var acc = acc2;
                ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0f, 0f, 0f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Darken(acc, 0.55f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, Darken(acc, 0.42f));
                ImGui.PushStyleColor(ImGuiCol.Text, Lighten(acc, 1.05f));
                ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(acc.X, acc.Y, acc.Z, 0.30f));
                if (csIndex >= 0) { if (ImGui.Button(label + "##dress" + csIndex)) OnLoadCutscene?.Invoke(csIndex); }   // b266: a dressing row
                else if (ImGui.Button(label + "##load" + id)) OnQuickLoad?.Invoke(id);
                ImGui.PopStyleColor(5);
                ImGui.PopStyleVar();
                if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                ImGui.PopStyleVar();
            }
            void InfoCell(string text, string? tooltip = null)
            {
                ImGui.TableSetColumnIndex(3);
                if (!string.IsNullOrEmpty(text))
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextDisabled(text);
                    if (!string.IsNullOrEmpty(tooltip) && ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
                }
            }

            // b266: cutscene dressings on a territory, listed under it like its TT variants. Curated rows keep their name
            // ("Valnain") with the quest as info; auto-ranked rows are named by quest (their name is just the place).
            void DressingRows(uint tt)
            {
                foreach (var e in DressingsFor(tt)) DressingRow(e);   // b288: set-piece scenes list with the rest (no extra nesting)

                void DressingRow(CutsceneEntry e)
                {
                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0); DrawCutsceneStar(e.Bg, acc2);
                    ImGui.TableSetColumnIndex(1); ImGui.AlignTextToFramePadding(); ImGui.TextDisabled(tt.ToString());
                    // b273: map edits (not cutscenes) show their own name and say what they are
                    bool mapEdit = e.Quest == HMSync.Features.CutsceneDressing.MapEdits.Quest;   // SceneNames.Quest passes this marker through untranslated
                    string label = !mapEdit && e.Lab && !string.IsNullOrEmpty(e.Quest) ? e.Quest : e.Name;
                    ImGui.TableSetColumnIndex(2); DrawNamePill("\u2726 " + label, tt, false, false, "", 1, e.Index);
                    InfoCell(mapEdit ? "地图编辑" : e.Lab || string.IsNullOrEmpty(e.Quest) ? "过场动画" : e.Quest);
                    DrawMapBookmarkCell(4, tt, e.Bg, label, bmKeys);
                }
            }

            void ClusterRows(ZoneCluster c)
            {
                bool hasDressings = c.Variants.Any(v => DressingsFor(v.Id).Count > 0);
                bool multi = c.Variants.Count > 1 || hasDressings;
                // 搜索命中了子副本/子变体（而父地名本身不含搜索词）时自动展开，方便一眼点到目标副本。
                bool autoOpen = multi && f.Length > 0 && !c.Key.Contains(f, StringComparison.OrdinalIgnoreCase)
                    && (c.Variants.Any(v => v.Id != c.Primary.Id && RowMatchesDuty(v, f))
                        || c.Variants.Any(v => DressingsFor(v.Id).Any(e => e.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || e.NameEn.Contains(f, StringComparison.OrdinalIgnoreCase) || (e.Quest ?? "").Contains(f, StringComparison.OrdinalIgnoreCase))));
                bool open = multi && (expandedClusters.Contains(c.Key) || autoOpen);
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0); DrawStar(c.Primary.Id);
                ImGui.TableSetColumnIndex(1); ImGui.AlignTextToFramePadding(); ImGui.TextDisabled(c.Primary.Id.ToString());
                // 若主行对应副本名且和地名不同，优先在括号或信息列清晰呈现，搜副本名时也能一眼认出。
                string? matchedPrimaryDuty = f.Length > 0 ? FirstMatchedDuty(c.Primary, f) : null;
                string parentLabel = !multi && !string.IsNullOrEmpty(c.Primary.CfcName) && c.Primary.CfcName != c.Key
                    ? c.Key + " · " + c.Primary.CfcName
                    : c.Key;
                ImGui.TableSetColumnIndex(2); DrawNamePill(parentLabel, c.Primary.Id, multi, open, c.Key, 0);
                string? dutyTip = c.Primary.AllCfcNames is { Count: > 0 } ? "关联副本：\n" + string.Join("\n", c.Primary.AllCfcNames) : null;
                string parentInfo = matchedPrimaryDuty != null && !parentLabel.Contains(matchedPrimaryDuty, StringComparison.OrdinalIgnoreCase)
                    ? matchedPrimaryDuty
                    : InfoText(c);
                InfoCell(parentInfo, dutyTip);
                DrawMapBookmarkCell(4, c.Primary.Id, null, !string.IsNullOrEmpty(c.Primary.CfcName) ? c.Primary.CfcName : c.Key, bmKeys);
                if (open)
                {
                    DressingRows(c.Primary.Id);   // b266: the primary's dressings first
                    foreach (var v in c.Variants)
                    {
                        if (v.Id == c.Primary.Id) continue;   // primary is the parent row - don't list it twice
                        ImGui.TableNextRow();
                        ImGui.TableSetColumnIndex(0); DrawStar(v.Id);
                        ImGui.TableSetColumnIndex(1); ImGui.AlignTextToFramePadding(); ImGui.TextDisabled(v.Id.ToString());
                        ImGui.TableSetColumnIndex(2); DrawNamePill(v.Name, v.Id, false, false, c.Key, 1);
                        string? vTip = v.AllCfcNames is { Count: > 0 } ? "关联副本：\n" + string.Join("\n", v.AllCfcNames) : null;
                        string? vMatched = f.Length > 0 ? FirstMatchedDuty(v, f) : null;
                        InfoCell(vMatched ?? VariantTag(v), vTip);
                        DrawMapBookmarkCell(4, v.Id, null, !string.IsNullOrEmpty(v.CfcName) ? v.CfcName : v.Name, bmKeys);
                        DressingRows(v.Id);
                    }
                }
            }
            void SectionRow(string label, bool pinned)
            {
                ImGui.TableNextRow();
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0,
                    ImGui.GetColorU32(SectionRowBg(pinned)));
                ImGui.TableSetColumnIndex(0);
                var p = ImGui.GetCursorScreenPos();
                float lh = ImGui.GetTextLineHeight();
                ImGui.Dummy(new Vector2(1f, lh));
                var dl = ImGui.GetWindowDrawList();
                var cmin = dl.GetClipRectMin();
                var cmax = dl.GetClipRectMax();
                dl.PushClipRect(new Vector2(cmin.X, cmin.Y), new Vector2(rowRightEdge, cmax.Y), false);
                dl.AddText(new Vector2(p.X + 5f, p.Y), ImGui.GetColorU32(ChipText()), label);
                dl.PopClipRect();
            }

            // One cutscene row (star + code + accent name-pill + info), rendered inside this zone table. Shared by the
            // "All" Pinned section and the Cutscene-locations/Seaships fold-in so a cutscene row looks identical to a
            // zone row wherever it appears.
            void CutsceneRow(CutsceneEntry c)
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0); DrawCutsceneStar(c.Bg, acc2);
                ImGui.TableSetColumnIndex(1); ImGui.AlignTextToFramePadding(); ImGui.TextDisabled(c.Code ?? "");
                ImGui.TableSetColumnIndex(2);
                var accCs = acc2;
                ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(9f, 2f));
                // Indent the pill by the fold-arrow slot a single zone row reserves (DrawNamePill's depth==0 spacer),
                // so cutscene names line up under the zone name pills instead of sitting flush against the id column.
                float csSlot = ImGui.GetFrameHeight();
                ImGui.Dummy(new Vector2(csSlot, 1f)); ImGui.SameLine(0f, 4f);
                ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0f, 0f, 0f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Darken(accCs, 0.55f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, Darken(accCs, 0.42f));
                ImGui.PushStyleColor(ImGuiCol.Text, Lighten(accCs, 1.05f));
                ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(accCs.X, accCs.Y, accCs.Z, 0.30f));
                if (ImGui.Button(c.Name + "##allcs" + c.Index)) OnLoadCutscene?.Invoke(c.Index);
                ImGui.PopStyleColor(5);
                ImGui.PopStyleVar(2);
                if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                InfoCell(string.IsNullOrEmpty(c.Quest) ? ExpLabel(c.Region) : (ExpLabel(c.Region) + " · " + c.Quest));
                DrawMapBookmarkCell(4, c.Id, c.Bg, c.Name, bmKeys);
            }

            // Favourited cutscenes pin into "All" exactly like favourited zones (they already pin in the Cutscenes tab).
            // Respect the search box, same as zone favourites (which are derived from the already-filtered `list`).
            List<CutsceneEntry> favCutscenes = new();
            if (activeCat == "All" && CutsceneEntries.Count > 0)
            {
                favCutscenes = CutsceneEntries.Where(c => !string.IsNullOrEmpty(c.Bg) && config.FavouriteCutsceneBgs.Contains(c.Bg)).ToList();
                if (f.Length > 0)
                    favCutscenes = favCutscenes.Where(c => (c.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || c.NameEn.Contains(f, StringComparison.OrdinalIgnoreCase))
                        || c.Region.Contains(f, StringComparison.OrdinalIgnoreCase)
                        || (c.Quest ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)
                        || (c.Code ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            var favClusters = list.Where(c => fav.Contains(c.Primary.Id)).ToList();
            if (favClusters.Count > 0 || favCutscenes.Count > 0)
            {
                SectionRow("置顶", true);
                foreach (var c in Sort(favClusters)) ClusterRows(c);
                foreach (var c in favCutscenes.OrderBy(c => c.Name)) CutsceneRow(c);
            }
            var rest = list.Where(c => !fav.Contains(c.Primary.Id)).ToList();

            static bool UnknownRegion(string r) => string.IsNullOrEmpty(r) || r == "???";

            if (gk == GroupKind.None)
                foreach (var c in Sort(rest)) ClusterRows(c);
            else if (gk == GroupKind.Region)
            {
                var groups = rest.GroupBy(c => UnknownRegion(c.Region) ? "\u2014" : c.Region).ToList();
                groups.Sort((a, b) =>
                {
                    bool au = a.Key == "\u2014", bu = b.Key == "\u2014";
                    if (au != bu) return au ? 1 : -1;
                    return a.Min(c => c.Primary.Id).CompareTo(b.Min(c => c.Primary.Id));
                });
                foreach (var g in groups) { SectionRow(g.Key, false); foreach (var c in Sort(g)) ClusterRows(c); }
            }
            else if (gk == GroupKind.Expansion)
            {
                foreach (var g in rest.GroupBy(c => (int)c.Ex).OrderBy(g => g.Key))
                {
                    SectionRow(g.Key >= 0 && g.Key < ExLong.Length ? ExLong[g.Key] : "\u2014", false);
                    foreach (var c in Sort(g)) ClusterRows(c);
                }
            }
            else   // Type - Other, grouped by its distinct kinds (Barracks, Hall of the Novice, Triple Triad, …)
            {
                foreach (var g in rest.GroupBy(c => string.IsNullOrEmpty(c.TypeName) ? "杂项" : c.TypeName)
                                      .OrderBy(g => g.Key == "\u6742\u9879" ? "\uFFFF" : g.Key))
                {
                    SectionRow(g.Key, false);
                    foreach (var c in Sort(g)) ClusterRows(c);
                }
            }

            // v0.7.232b/235: cutscene stages are places too. In "All" WITH a filter, surface matches by search; in the
            // curated "Seaships" chip, surface the two ship cutscene stages always. Render as rows INSIDE this
            // scrollable table (drawing after EndTable() would land them off-screen - the table fills the window).
            bool csShown = false;
            List<CutsceneEntry> csMatches = new();
            if (activeCat == "All" && f.Length > 0 && CutsceneEntries.Count > 0)
            {
                csMatches = CutsceneEntries.Where(c =>
                    (c.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || c.NameEn.Contains(f, StringComparison.OrdinalIgnoreCase))
                    || c.Region.Contains(f, StringComparison.OrdinalIgnoreCase)
                    || (c.Quest ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)
                    || (c.Code ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)
                    || (c.EarlyAccess && c.Bg.Contains(f, StringComparison.OrdinalIgnoreCase))).ToList();   // 8.0 地图也能按舞台路径搜
            }
            else if (activeCat == "Seaships" && CutsceneEntries.Count > 0)
            {
                csMatches = CutsceneEntries.Where(c => SeashipCutsceneBgs.Contains(c.Bg)).ToList();
                if (f.Length > 0)   // respect the search box within the Seaships chip too
                    csMatches = csMatches.Where(c => (c.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || c.NameEn.Contains(f, StringComparison.OrdinalIgnoreCase))
                        || (c.Code ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            // Drop any cutscene already shown in the "All" Pinned section above (no double-listing, mirrors how favourited
            // zones appear only under Pinned and not again in the body).
            if (favCutscenes.Count > 0)
            {
                var pinnedBgs = new HashSet<string>(favCutscenes.Select(c => c.Bg));
                csMatches = csMatches.Where(c => !pinnedBgs.Contains(c.Bg)).ToList();
            }
            if (csMatches.Count > 0)
            {
                csShown = true;
                SectionRow(activeCat == "Seaships" ? "船只过场" : "过场地点", false);
                foreach (var c in csMatches) CutsceneRow(c);
            }

            if (list.Count == 0 && !csShown && favCutscenes.Count == 0) { ImGui.TableNextRow(); ImGui.TableSetColumnIndex(2); ImGui.TextDisabled("没有匹配的地图。"); }
            ResumeWrap();
            ImGui.EndTable();
        }
    }

    // Cutscene twin of DrawZones' DrawStar - same glyph/colour/hit-slot, but keyed by bg path (FavouriteCutsceneBgs)
    // since cutscenes share a donor territory id and can't live in FavouriteZones. Shared by both cutscene surfaces
    // (the All/Seaships fold-in rows and the dedicated Cutscenes tab) so a cutscene's star looks identical to a zone's.
    private void DrawCutsceneStar(string bg, Vector4 acc)
    {
        bool s = !string.IsNullOrEmpty(bg) && config.FavouriteCutsceneBgs.Contains(bg);
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, s ? acc : DimGlyph());
        if (ImGui.Selectable((s ? "\u2605" : "\u2606") + "##csstar" + bg, false, ImGuiSelectableFlags.None, new Vector2(16f, 0f)))
            config.ToggleFavouriteCutscene(bg);
        ImGui.PopStyleColor();
    }

    // Cutscene-stage list (own render path): star + region sections, name-as-load pill, quest inline as helper.
    // Favourited stages pin to a "Pinned" section on top, mirroring the zone chip.
    private void DrawCutscenes(float tableHeight)
    {
        if (CutsceneEntries.Count == 0) { ImGui.TextDisabled("过场场景不可用。"); return; }
        var f = filter.Trim();
        // b266: the Cutscenes chip lists stages WITHOUT a territory of their own (bg-swap stages, dressed or not). A dressing
        // on a real territory lives in the zone tree under that territory, next to its TT variants (DressingsFor).
        IEnumerable<CutsceneEntry> shown = CutsceneEntries.Where(e => e.Id == 0);
        if (f.Length > 0)
            shown = shown.Where(e => (e.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || e.NameEn.Contains(f, StringComparison.OrdinalIgnoreCase))
                                  || (e.Code ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)
                                  || (e.Quest ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)
                                  || (e.Region ?? "").Contains(f, StringComparison.OrdinalIgnoreCase));
        var list = shown.ToList();
        var acc2 = Accent();
        var favCs = config.FavouriteCutsceneBgs;
        var bmKeys = MapBookmarkKeys();
        float bmColW = ImGui.CalcTextSize("已收藏").X + ImGui.GetStyle().FramePadding.X * 2f + 4f;

        // The table's right edge (for spanning section labels across columns), matching DrawZones' SectionRow.
        float rowRightEdge;
        { var tl0 = ImGui.GetCursorScreenPos(); rowRightEdge = tl0.X + ImGui.GetContentRegionAvail().X - 12f; }

        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable | ImGuiTableFlags.PadOuterX;
        if (ImGui.BeginTable("##csstbl", 5, flags, new Vector2(0f, tableHeight)))
        {
            SuspendWrap();   // v0.7.432
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("\u2605##csstarcol", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, 22f);
            ImGui.TableSetupColumn("ID", ImGuiTableColumnFlags.WidthFixed, 48f);
            ImGui.TableSetupColumn("地区 / 场景", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("任务", ImGuiTableColumnFlags.WidthFixed, 210f);
            ImGui.TableSetupColumn("收藏##csbmcol", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, bmColW);
            ImGui.TableHeadersRow();

            void NamePill(string label, int idx, bool indented = false)
            {
                var acc = acc2;
                ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(9f, 2f));
                // Match the zone tab's single-row indent (fold-arrow slot) so the cutscene tab reads consistently.
                // b267: skipped when the caller already drew the fold arrow or a child indent.
                float slot = ImGui.GetFrameHeight();
                if (!indented) { ImGui.Dummy(new Vector2(slot, 1f)); ImGui.SameLine(0f, 4f); }
                ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0f, 0f, 0f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Darken(acc, 0.55f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, Darken(acc, 0.42f));
                ImGui.PushStyleColor(ImGuiCol.Text, Lighten(acc, 1.05f));
                ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(acc.X, acc.Y, acc.Z, 0.30f));
                if (ImGui.Button(label + "##cs" + idx)) OnLoadCutscene?.Invoke(idx);
                ImGui.PopStyleColor(5);
                ImGui.PopStyleVar(2);
                if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }

            void SectionRow(string label, bool pinned)
            {
                ImGui.TableNextRow();
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0,
                    ImGui.GetColorU32(SectionRowBg(pinned)));
                ImGui.TableSetColumnIndex(0);
                var p = ImGui.GetCursorScreenPos();
                float lh = ImGui.GetTextLineHeight();
                ImGui.Dummy(new Vector2(1f, lh));
                var dl = ImGui.GetWindowDrawList();
                var cmin = dl.GetClipRectMin();
                var cmax = dl.GetClipRectMax();
                dl.PushClipRect(new Vector2(cmin.X, cmin.Y), new Vector2(rowRightEdge, cmax.Y), false);
                dl.AddText(new Vector2(p.X + 5f, p.Y), ImGui.GetColorU32(ChipText()), label);
                dl.PopClipRect();
            }

            void EntryRow(CutsceneEntry e, int depth = 0, bool hasChildren = false, string groupKey = "")
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0); DrawCutsceneStar(e.Bg, acc2);
                ImGui.TableSetColumnIndex(1);
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled(e.Id != 0 ? e.Id.ToString() : (string.IsNullOrEmpty(e.Code) ? "\u2014" : e.Code));
                ImGui.TableSetColumnIndex(2);
                // b267: a stage with variants gets the zone tree's fold arrow; its variants indent beneath it.
                if (hasChildren)
                {
                    bool open = expandedClusters.Contains(groupKey);
                    ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0f, 0f, 0f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ChipHover());
                    ImGui.PushStyleColor(ImGuiCol.ButtonActive, ChipHover());
                    ImGui.PushStyleColor(ImGuiCol.Text, ChipText());
                    if (ImGui.ArrowButton("##csexp" + e.Index, open ? ImGuiDir.Down : ImGuiDir.Right))
                    { if (open) expandedClusters.Remove(groupKey); else expandedClusters.Add(groupKey); }
                    ImGui.PopStyleColor(4);
                    ImGui.SameLine(0f, 4f);
                }
                else if (depth > 0) { ImGui.Dummy(new Vector2(ImGui.GetFrameHeight() + 16f, 1f)); ImGui.SameLine(0f, 4f); }
                string label = depth > 0 ? "\u2726 " + (e.Lab && !string.IsNullOrEmpty(e.Quest) ? e.Quest : e.Name) : e.Name;
                NamePill(label, e.Index, indented: hasChildren || depth > 0);
                ImGui.TableSetColumnIndex(3);
                if (!string.IsNullOrEmpty(e.Quest)) { ImGui.AlignTextToFramePadding(); ImGui.TextDisabled(depth > 0 && e.Lab ? "过场动画" : e.Quest); }
                DrawMapBookmarkCell(4, e.Id, e.Bg, e.Name, bmKeys);
            }

            // b267: entries sharing a stage bg (Bg before '#') form one group: the undressed stage (or the first) is the
            // parent row, the dressed/lab variants fold under it, exactly like a territory and its TT variants.
            static string BaseBg(CutsceneEntry e) { var i = e.Bg.IndexOf('#'); return i < 0 ? e.Bg : e.Bg[..i]; }
            void GroupRows(IEnumerable<CutsceneEntry> entries)
            {
                foreach (var grp in entries.GroupBy(BaseBg).OrderBy(gr => gr.Min(en => en.Name)))
                {
                    var members = grp.OrderBy(en => en.Dressed).ThenBy(en => en.Lab).ThenBy(en => en.Name).ToList();
                    if (members.Count == 1) { EntryRow(members[0]); continue; }
                    string gk = "cs:" + grp.Key;
                    EntryRow(members[0], 0, true, gk);
                    if (expandedClusters.Contains(gk))
                        foreach (var m in members.Skip(1)) EntryRow(m, 1);
                }
            }

            // Pinned favourites first (across all regions), mirroring the zone chip's "Pinned" section.
            var pinned = list.Where(e => !string.IsNullOrEmpty(e.Bg) && favCs.Contains(e.Bg)).ToList();
            if (pinned.Count > 0)
            {
                SectionRow("置顶", true);
                foreach (var e in pinned.OrderBy(en => en.Name)) EntryRow(e);   // pinned rows stay flat (each was starred on its own)
            }
            var rest = list.Where(e => string.IsNullOrEmpty(e.Bg) || !favCs.Contains(e.Bg)).ToList();

            foreach (var g in rest.GroupBy(e => string.IsNullOrEmpty(e.Region) ? "\u2014" : e.Region).OrderBy(gr => ExpOrd(gr.Key)))
            {
                SectionRow(ExpLabel(g.Key), false);
                GroupRows(g);   // b267: same-stage entries fold under one parent
            }
            if (list.Count == 0) { ImGui.TableNextRow(); ImGui.TableSetColumnIndex(2); ImGui.TextDisabled("没有匹配的过场场景。"); }
            ResumeWrap();
            ImGui.EndTable();
        }
    }

    // 「地图」页「8.0 抢先」分类：上方内置挂载器状态卡片（索引情况、资源目录、扫描、开关），
    // 下方列出 EarlyAccessEx6.Zones 的 4 张图。进入按钮走 OnLoadCutscene，插件侧仍会做一次就绪检查兜底。
    private void DrawEvercoldTab(float tableHeight)
    {
        var loader = Ex6Redirect;
        var acc = Accent();
        var okCol = new Vector4(0.42f, 0.82f, 0.50f, 1f);
        var warnCol = new Vector4(0.96f, 0.72f, 0.30f, 1f);
        var errCol = new Vector4(0.95f, 0.38f, 0.38f, 1f);
        var ic = System.Globalization.CultureInfo.InvariantCulture;
        int total = EarlyAccessEx6.Zones.Length;
        bool force = config.AllowUnmountedEx6Load;

        // 与按钮同高的实心圆点；占位用 Dummy，后续 SameLine 的文字需 AlignTextToFramePadding 对齐。
        void StatusDot(Vector4 col)
        {
            float h = ImGui.GetFrameHeight();
            var p = ImGui.GetCursorScreenPos();
            ImGui.Dummy(new Vector2(h * 0.6f, h));
            ImGui.GetWindowDrawList().AddCircleFilled(new Vector2(p.X + h * 0.3f, p.Y + h * 0.5f), h * 0.2f, ImGui.GetColorU32(col));
        }

        if (!ex6AutoRescanned)
        {
            ex6AutoRescanned = true;
            if (loader is { HooksReady: true, IsScanning: false, Ex6FileCount: 0 }) ReloadEx6Assets?.Invoke();
        }

        BeginPanel("8.0 抢先体验 · 内置挂载器");
        bool scanning = loader?.IsScanning ?? false;
        int readyCount = loader?.CountReadyStages() ?? 0;
        bool ready = loader is { HooksReady: true, Ex6FileCount: > 0 };
        string status = scanning ? "正在扫描 8.0 资产目录…"
            : ready ? "已索引 " + loader!.Ex6FileCount + " 个 ex6 文件 / " + loader.BgCommonFileCount + " 个公共资源（"
                      + loader.NewBgCommonFileCount + " 个为 8.0 新增）· "
                      + readyCount + "/" + total + " 张 8.0 地图就绪 · 已重定向 " + loader.RedirectHitCount + " 次"
            : "未就绪：请指定 8.0 资源目录，或把资产包放进 Penumbra 的 Mod 目录后点「自动探测」";
        var statusCol = !scanning && ready && readyCount > 0 ? okCol : warnCol;
        StatusDot(statusCol);
        ImGui.SameLine(0f, 4f);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(statusCol, status);
        if (ready && ImGui.IsItemHovered()) ImGui.SetTooltip("资产目录：\n" + loader!.ResolvedRoot);

        if (loader is { HooksReady: false }) ImGui.TextColored(errCol, loader.HooksError);
        if (loader is { SkippedLongPathCount: > 0 })
            ImGui.TextColored(warnCol, loader.SkippedLongPathCount + " 个文件路径过长（超过 255 字符）已跳过，建议把资产放到短路径，如 D:\\FF14Assets。");

        ex6PathEdit ??= config.Ex6AssetsPath;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("8.0 资源目录");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(MathF.Max(120f, ImGui.GetContentRegionAvail().X - PanelPad));
        ImGui.InputTextWithHint("##ex6path", "留空 = 自动探测 Penumbra 目录", ref ex6PathEdit, 512);

        if (ImGui.Button("应用并扫描##ex6apply"))
        {
            ex6PathEdit = ex6PathEdit.Trim().Trim('"');
            config.Ex6AssetsPath = ex6PathEdit;
            config.Save();
            ReloadEx6Assets?.Invoke();
        }
        ImGui.SameLine();
        if (ImGui.Button("自动探测##ex6auto"))
        {
            AutoDetectEx6Assets?.Invoke();
            ex6PathEdit = config.Ex6AssetsPath;
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("清空指定目录，改在 Penumbra 的 Mod 目录下查找。");
        ImGui.SameLine();
        if (ImGui.Button("刷新##ex6refresh")) ReloadEx6Assets?.Invoke();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("按已保存的设置重新扫描。");

        // 8.0 BGM：资产包不带曲子时从 Benchmark 安装目录读取，不必重新下载资产包。
        ex6BenchEdit ??= config.Ex6BenchmarkPath;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Benchmark 目录");
        ImGui.SameLine();
        float benchApplyW = ImGui.CalcTextSize("应用").X + ImGui.GetStyle().FramePadding.X * 2f;
        ImGui.SetNextItemWidth(MathF.Max(120f, ImGui.GetContentRegionAvail().X - benchApplyW - ImGui.GetStyle().ItemSpacing.X - PanelPad));
        ImGui.InputTextWithHint("##ex6bench", "留空 = 自动查找 8.0 Benchmark（读取 8.0 BGM 用）", ref ex6BenchEdit, 512);
        ImGui.SameLine();
        if (ImGui.Button("应用##ex6benchapply"))
        {
            ex6BenchEdit = ex6BenchEdit.Trim().Trim('"');
            config.Ex6BenchmarkPath = ex6BenchEdit;
            config.Save();
            ReloadEx6Assets?.Invoke();
        }
        if (loader is { HooksReady: true, IsScanning: false })
        {
            int musicTotal = EarlyAccessEx6.Tracks.Length, music = loader.MusicFileCount;
            string musicText = music == 0
                ? (string.IsNullOrWhiteSpace(config.Ex6BenchmarkPath)
                    ? "8.0 BGM：未自动找到 Benchmark，请填入它的安装目录后点「应用」。"
                    : "8.0 BGM：未在该目录找到 Benchmark（需包含 game\\sqpack\\ex6），详见日志。")
                : "8.0 BGM：" + music + "/" + musicTotal + " 首"
                  + (loader.MusicFromBenchmarkCount > 0 ? "（" + loader.MusicFromBenchmarkCount + " 首读自 Benchmark）" : "")
                  + "，在 8.0 地图内用音乐浏览器「8.0 抢先」分类选曲试听。";
            ImGui.TextColored(music == musicTotal ? okCol : warnCol, musicText);
            if (loader.BenchmarkSqpack != null && ImGui.IsItemHovered()) ImGui.SetTooltip("Benchmark：\n" + loader.BenchmarkSqpack);
            if (loader.MusicFromBenchmarkCount > 0)
            {
                float gain = config.Ex6MusicGain;
                ImGui.SetNextItemWidth(200f);
                ImGui.SliderFloat("8.0 BGM 音量倍数##ex6musicgain", ref gain, 0.5f, 4f, "×%.1f");
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    config.Ex6MusicGain = MathF.Round(gain, 1);
                    config.Save();
                    ReloadEx6Assets?.Invoke();
                }
                else if (ImGui.IsItemActive()) config.Ex6MusicGain = gain;
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("乘在曲子自带的混音音量上，只影响从 Benchmark 读出的曲子。\n"
                        + "已在播放的曲子不会立即变化：换一首再换回来，或重进 8.0 地图后生效。");
            }
        }

        bool bgCommon = config.Ex6RedirectBgCommon;
        if (ImGui.Checkbox("8.0 地图内也替换客户端已有的公共资源（bgcommon）##ex6bgcommon", ref bgCommon))
        {
            config.Ex6RedirectBgCommon = bgCommon;
            config.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("8.0 新增的公共资源（环境、部件等，客户端里没有）在 8.0 地图内总是挂载，缺了会崩溃。\n"
                + "此项只决定是否用资源包里的版本替换客户端已有的同名文件。离开 8.0 地图即停止，其他地图不受影响。");
        if (ImGui.Checkbox("跳过检测强制加载（调试）##ex6force", ref force)) { config.AllowUnmountedEx6Load = force; config.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("资源未就绪时仍尝试加载，可能进入黑屏虚空，仅用于排错。");

        ImGui.TextDisabled("已由 HMapSync-CN 内置直接读取 .lvb/.lgb/.sgb 及全部 ex6 资产，无需在 Penumbra 中启用该 Mod"
            + "（可在 Penumbra 中取消勾选以避免弹出 .sgb/.lgb/.lvb 警告）。");
        ImGui.TextDisabled("进图首帧会自动开启浮空地板并套用 8.0 原生天气，也可继续使用 7.x 天气预设。回城请点停止或 /hms stop。");
        EndPanel();

        var f = filter.Trim();
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.PadOuterX;
        // 顶部状态卡片高度不固定，这里按剩余高度排表，避免沿用旧 tableHeight 导致底部溢出。
        float availTableH = MathF.Max(140f, ImGui.GetContentRegionAvail().Y);
        if (!ImGui.BeginTable("##ex6tbl", 5, flags, new Vector2(0f, availTableH))) return;
        SuspendWrap();
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("##ex6dot", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, ImGui.GetFrameHeight() * 0.6f);
        ImGui.TableSetupColumn("★##ex6star", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, 22f);
        ImGui.TableSetupColumn("地图", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("默认落点", ImGuiTableColumnFlags.WidthFixed, 150f);
        float goW = ImGui.CalcTextSize("进入").X + ImGui.GetStyle().FramePadding.X * 2f + 12f;
        ImGui.TableSetupColumn("##ex6go", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, goW);
        ImGui.TableHeadersRow();

        int shownRows = 0;
        for (int zi = 0; zi < EarlyAccessEx6.Zones.Length; zi++)
        {
            var z = EarlyAccessEx6.Zones[zi];
            if (f.Length > 0
                && !z.DisplayNameZh.Contains(f, StringComparison.OrdinalIgnoreCase)
                && !z.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
                && !z.Bg.Contains(f, StringComparison.OrdinalIgnoreCase)
                && !z.AreaSummary.Contains(f, StringComparison.OrdinalIgnoreCase))
                continue;
            shownRows++;

            int csIndex = -1;
            foreach (var e in CutsceneEntries)
                if (e.EarlyAccess && e.Bg == z.Bg) { csIndex = e.Index; break; }
            string? diskLvb = null;
            bool mounted = loader != null && loader.IsStageReady(z.Bg, out diskLvb);

            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            StatusDot(mounted ? okCol : DimGlyph());
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(mounted ? "已就绪：" + diskLvb : "未就绪：资产目录里没有 " + EarlyAccessEx6.RequiredLvbGamePath(z.Bg));

            ImGui.TableSetColumnIndex(1);
            DrawCutsceneStar(z.Bg, acc);

            ImGui.TableSetColumnIndex(2);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(z.DisplayNameZh);
            ImGui.TextDisabled(z.AreaSummary);

            ImGui.TableSetColumnIndex(3);
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(string.Format(ic, "({0:0.#}, {1:0.#}, {2:0.#})", z.SpawnX, z.SpawnY, z.SpawnZ));

            ImGui.TableSetColumnIndex(4);
            bool canLoad = csIndex >= 0 && (mounted || force);
            if (PrimaryButton("进入##ex6go" + zi, new Vector2(-1f, 0f), canLoad)) OnLoadCutscene?.Invoke(csIndex);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                if (csIndex < 0) ImGui.SetTooltip("场景列表尚未就绪。");
                else if (!mounted && !force) ImGui.SetTooltip("请先指定含该地图的 8.0 资源目录，再点「刷新」。");
                else if (!mounted) ImGui.SetTooltip("资源未就绪，按「强制加载」尝试进入，可能黑屏。");
                else ImGui.SetTooltip("进入 " + z.DisplayNameZh + "（未在会话中时先开单人会话）。");
            }
        }
        if (shownRows == 0) { ImGui.TableNextRow(); ImGui.TableSetColumnIndex(2); ImGui.TextDisabled("没有匹配的 8.0 地图。"); }
        ResumeWrap();
        ImGui.EndTable();
    }

    // S326: class-level section header (the `Section` used elsewhere is a local function scoped to DrawSessionTab).
    private static void SectionHeader(string label)
    {
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextDisabled(label);
    }
}
