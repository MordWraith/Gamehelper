namespace Atlas
{
    using GameHelper;
    using GameHelper.Localization;
    using GameHelper.Plugin;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.Utils;
    using GameOffsets.Natives;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Drawing;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Numerics;
    using System.Reflection;
    using System.Runtime.InteropServices;
    using System.Text;

    public sealed partial class Atlas : PCore<AtlasSettings>
    {
        private const uint SearchLineColor = 0xFFFFFFFF;   // white  — routes to search hits
        private const uint UniqueLineColor = 0xFFFF00FF;   // magenta — routes to unique maps
        private const uint LineageLineColor = 0xFF00E000;  // green  — routes to 'lineage' maps
        private const uint ArbiterLineColor = 0xFF0000FF;  // red    — routes to 'arbiter' maps
        private const uint CompletedNodeDotColor = 0xFF00FF00;
        private const uint DotOutlineColor = 0xFF000000;

        private const int ChannelGrid = 0;
        private const int ChannelLines = 1;
        private const int ChannelDots = 2;
        private const int ChannelLabels = 3;

        // Atlas connection (edge) list — a flat StdVector on the atlas-panel UiElement. Each entry
        // is {int unknown; grid Source; grid Target}; Source/Target are grid coords matched against
        // each node's grid (0.5.5: node+0x310, was 0x320 -- see the core reader for the proof).
        // NOTE: this plugin takes GridPosition from GameHelper's AtlasMapNode, so the core fix covers it.
        // 0.5.5: 0x5A8 -> 0x590 (the panel took a plain -0x18; see the core's ImportantUiElements for
        // the evidence, including why 0x578 is the ritual candidate table and not this).
        private const int AtlasConnectionsVectorOffset = 0x5F8; // patch 2026-12-17: 0x5F0 -> 0x5F8; // 1.0: 0x590 -> 0x5E8; 1.0 patch 2026-12-15: +0x8 (live: 1026 edges, stride 0x14)

        // fp of the "you are here" marker child (shares the node-list container fp, not the
        // map-node fp 0x542EF3). Used to locate the player's current atlas node by screen position.
        private const uint AtlasCurrentNodeFp = 0x502EF3;

        // fp of a MIST-shrouded map node (King in the Mists): the map-node fp 0x542EF3 with
        // bit 20 cleared. Data-block layout is identical to a regular node. Upstream's core atlas
        // reader keeps only 0x542EF3, silently dropping these from GameUi.AtlasMaps — so when the
        // cache is fed from the core list, AppendMistNodesMissedByCore() sweeps them back in.
        // (Kept plugin-side on purpose: no core edit to re-apply after an upstream sync.)
        private const uint AtlasMistNodeFp = 0x442EF3;

        // ── Uncharted Waters ships (sea chunk reveal buttons) ──────────────────────────────
        // A sea "ship" is NOT an atlas node: it's an EndgameRegionActionButton widget living in
        // the same children list as the map nodes (row 0=Breach, 1=Forest, 2=Ocean/ship,
        // 3=Tower). Using a logbook on a ship reveals the ship's whole 16x16 atlas chunk, and
        // the hidden nodes of that chunk are already materialized client-side with their map
        // assigned — so the reveal set is known in advance. Verified live 0.5.4BHF3 (2026-07);
        // see obsidian poe2/Atlas.md §"Sea / ships".
        // 0.5.5: all three moved -0x18 (the region button is a UiElement, and UiElementBase lost 0x18
        // this patch). With the stale values nothing matched the Ocean row check, shipCache stayed
        // empty, and both ship features silently did nothing -- no ship icons in fog and no reveal
        // lines on hover. Verified on live tower buttons (the same widget class, easier to find than a
        // ship): +0x308 holds an odd-aligned pointer shared by every tower (a packed dat row), +0x318
        // holds plausible atlas grid pairs like (-24,33) and (31,24), and +0x320 reads 3 -- which is
        // Tower's row in EndgameRegionActionButtons (0=Breach, 1=Forest, 2=Ocean, 3=Tower, unchanged
        // in the 0.5.5 dump). Map nodes still read 0 at both +0x320 and +0x308, so the discriminator
        // below keeps separating them.
        private const int RegionButtonRowPtrOffset = 0x310;   // 1.0: ptr → EndgameQuickActionButtons row (table renamed)
        private const int RegionButtonGridOffset = 0x320;     // 1.0     // int32 x, int32 y (button grid coords)
        private const int RegionButtonRowIndexOffset = 0x308; // 1.0: int32 row index (raw, stored first); Ocean row id UNVERIFIED in the new table
        private const int RegionButtonOceanRow = 2;
        // icons\UnchartedShip.png — the ship graphic drawn on fog ships. Game asset:
        // Art/2DArt/UIImages/InGame/MapQuickUseButton/QuickUseItemIconLogbook (the dat row's
        // QuickUseIcon — despite the name, the art is the framed ship).
        private const string FogShipIconName = "UnchartedShip";

        // ── Ritual atlas line (the line drawn to the Crux of Nothingness) ───────────────────
        // When a node is picked onto the line, the game sets flag bit 20 on the node widget and
        // attaches a text child at +0x3B8 whose label already holds the LOCALIZED Rite-mod lines
        // (rolled client-side, translated via stat_descriptions.csd). We just read that text.
        // See obsidian poe2/Ritual.md; Ghidra AtlasPanel_ritualLineToggleNode / FUN_140b18010.
        // The flag WORD moved 0x180 -> 0x168 on 0.5.5. This constant is only a bit MASK, so it is
        // unaffected; the three places that read the word raw use NodeFlagsOffset (see below).
        private const uint RitualLineFlagMask = 0x100000u;  // node widget +0x168 (was 0x180) bit 20 = "on the ritual line"
        private const int RitualModsChildOffset = 0x420; // 1.0: 0x3F8 -> 0x420.    // ptr → text child carrying the Rite-mod lines. 2026-11-07 patch: 0x3B8 -> 0x3F8 (AtlasPanel_ritualLineToggleNode clears node+0x3F8 on un-pick)
        // 0.5.5: 0x4C0 -> 0x490. The wstrings on a derived TEXT element moved -0x30 (UiElementBase lost
        // 0x18 and the text class another 0x18 of its own). Measured by reading content back, not shifted.
        private const int TextElementTextOffset = 0x490;    // std::wstring on a game text element (uitree guide)
        // Ritual-line state on the atlas panel (== the node-list container, verified live 0.5.4):
        // 0.5.5: all -0x18. The panel's shift is established by TWO independently identified vectors
        // (connections 0x5A8 -> 0x590 and the candidate table 0x590 -> 0x578), so carrying the rest of
        // the panel's fields by the same delta rests on measured evidence rather than a guess -- but
        // these four only populate in ritual line mode and have NOT been observed live yet.
        private const int PanelLineModeOffset = 0x687; // patch 2026-12-17: 0x67F -> 0x687;      // 1.0: +0x58; 2026-12-15: +0x8 (follows the measured panel shift, unverified)      // u8 bool: ritual line mode (page mode 6) active
        private const int PanelLineIdOffset = 0x690; // patch 2026-12-17: verified (toggleNode param+0x348);        // 1.0: 0x628 -> 0x680; 2026-12-15: +0x8 (unverified).        // u32 line id/seed word (TinyMT input word 0). 2026-11-07 patch: 0x624 -> 0x628 -- live value 0xB9206B28 == lineId in the 0.5.5 roll log
        private const int PanelPendingVecOffset = 0x698; // patch 2026-12-17: verified (ritualLineToggleNode param+0x34c); live = the valid-START set (purple waves) before the first pick;    // 1.0; 2026-12-15: +0x8 (unverified)    // std::vector<(i32,i32)> candidate grids
        private const int PanelCommittedVecOffset = 0x6B0; // patch 2026-12-17: verified (reachCheck +0x6b0/+0x6b8);  // 1.0; 2026-12-15: +0x8 (unverified)  // std::vector<(i32,i32)> committed line grids
        // Precomputed next-candidate table (AtlasPanel_ritualLineNextCandidates does a binary search
        // here): std::vector begin@+0x590 / end@+0x598, entry stride 0x44 = 17 int32:
        //   [0]=nodeX [1]=nodeY, then 5 candidates × (x,y,extra) = ints [2..16]. Sorted by x<<16|y.
        // The roll's candIdx = the clicked node's rank among these 5 (minus (0,0) / already-committed)
        // sorted lexicographically by (x,y). See obsidian poe2/Ritual.md.
        // 0.5.5: 0x590/0x598 -> 0x578/0x580. Identified by content: real entries in this vector sit
        // 17 int32 (0x44) apart, which is what distinguishes it from the edge vector now at 0x590.
        private const int PanelCandTableBeginOffset = 0x5E0; // patch 2026-12-17: 0x5D8 -> 0x5E0; // 1.0: 0x578 -> 0x5D0; 2026-12-15: +0x8 (live: 771 entries x 0x44)
        private const int PanelCandTableEndOffset = 0x5E8;   // patch 2026-12-17: 0x5E0 -> 0x5E8
        private const int CandTableEntryStride = 0x44;   // bytes; 17 int32
        private const int CandTableMaxCandidates = 5;
        // Node widget +0x300 → per-map dat-row ptr; row +0x7C = special-map category id
        // (0 normal, 1 unique, 3 hideout, 5/7/8/13 citadels & league bosses, 6 tower — audited
        // live over the whole atlas, re-tools/ritual/reachcheck_audit.py). The game's reach
        // check (ritualLineReachCheck 140b775f0) refuses ANY nonzero category, so this — not a
        // maps.json type/tag guess — is the authoritative "line can't pass here" discriminator.
        private const int NodeDatRowPtrOffset = 0x310; // 1.0: 0x2F0 -> 0x310.  // 2026-11-07: game reads *(node+0x2F0)+0x7C (EndgameMaps row, col9). 0x300 is now the WorldAreas row -> wrong category, which is why it "flagged ordinary maps"
        private const int DatRowSpecialCategoryOffset = 0x7C;

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct AtlasConnectionEdge
        {
            public int Unknown;
            public StdTuple2D<int> Source;
            public StdTuple2D<int> Target;
        }

        private string SettingPathname => Path.Join(DllDirectory, "config", "settings.txt");
        private string MapGroupsPathname => Path.Join(DllDirectory, "config", "mapgroups.json");
        private string MapRatingsPathname => Path.Join(DllDirectory, "config", "mapratings.json");
        private string RitualRollLogPathname => Path.Join(DllDirectory, "config", "ritual_roll_log.jsonl");
        private string NewGroupName = string.Empty;

        // ── UI-chrome localization (GameHelper PluginLocalization; Localization\<lang>.json next to the
        // dll). Lazy so it's ready even if a Draw* runs before OnEnable. English literal fallback at each
        // call site keeps the plugin working with no dictionaries present. This is the plugin's own UI
        // text; it is SEPARATE from Settings.Language, which selects the game map-name data language. ──
        private PluginLocalization loc;
        private PluginLocalization Loc => this.loc ??= new PluginLocalization(this.DllDirectory);
        private string L(string key, string fallback) => this.Loc.T(key, fallback);
        private string LF(string key, string fallback, params object[] args) => this.Loc.F(key, fallback, args);

        // ── Map-name (data) language. "auto" (default) tracks GameHelper's UI language; any other value
        // is an explicit maps.json "translates" token override. See the Settings language combo. ──
        private const string AutoLang = "auto";
        private static bool IsAutoLang(string s) =>
            string.IsNullOrWhiteSpace(s) || s.Equals(AutoLang, StringComparison.OrdinalIgnoreCase);

        // maps.json "translates" token for GameHelper's current UI language (used when Language == auto).
        // ChineseSimplified has no map translations → falls back to traditional chinese (then English via
        // ApplyContentLanguage). Thai map values are often English in the data; that's the data's choice.
        private static string UiLanguageMapToken() => OverlayLocalization.CurrentLanguage switch
        {
            OverlayLanguage.Russian => "russian",
            OverlayLanguage.French => "french",
            OverlayLanguage.German => "german",
            OverlayLanguage.SpanishSpain => "spanish",
            OverlayLanguage.Japanese => "japanese",
            OverlayLanguage.Korean => "korean",
            OverlayLanguage.PortugueseBrazil => "portuguese",
            OverlayLanguage.Thai => "thai",
            OverlayLanguage.ChineseTraditional => "traditional chinese",
            OverlayLanguage.ChineseSimplified => "traditional chinese",
            _ => "english",
        };

        // Effective map-name token: resolves "auto" to the UI-language token; else the explicit override.
        private string EffectiveLanguage => IsAutoLang(Settings?.Language) ? UiLanguageMapToken() : Settings.Language;

        // Last map-name token actually applied to the content overlays; lets DrawUI re-slice live when the
        // GH UI language changes while Language == auto. Set by ApplyContentLanguage.
        private static string appliedContentLang = null;
        // Free-text filters for the "Add content…" / "Add map…" (content-route) / map-group pickers
        // (one combo open at a time).
        private string ContentAddFilter = string.Empty;
        private string MapAddFilter = string.Empty;
        private string RatingFilter = string.Empty;
        private string MapGroupAddFilter = string.Empty;
        // Distinct map display names for the picker, as (canonical English name, localized name), sorted
        // by the localized name. Rebuilt when the UI language changes (MapPickCacheLang tracks it).
        private static readonly List<(string English, string Localized)> MapPickCache = new();
        private static string MapPickCacheLang = null;

        private static readonly Dictionary<string, ContentInfo> MapTags = [];
        private static readonly Dictionary<string, ContentInfo> MapPlain = [];
        private static readonly Dictionary<byte, BiomeInfo> Biomes = [];
        // Internal WorldArea MapId (e.g. "MapUniqueMerchant03_Beach") → map info (display name +
        // type/group/tags), loaded from json/maps.json (generated from WorldAreaNames.tsv).
        // Multiple internal ids can map to the same display name, so searching/grouping by the
        // display name highlights every variant at once; group/tags drive category highlights.
        private static readonly Dictionary<string, MapInfo> MapInfos = new(StringComparer.OrdinalIgnoreCase);
        // Languages available in maps.json "translates" (union across entries), for the settings dropdown.
        private static readonly List<string> AvailableLanguages = new();
        // Class-2 (badge) content id → display name, loaded from json/mapcontent.json (generated from
        // EndgameMapContent.tsv: id = row+100, plus special 1000=Corruption). Keyed by the low 16 bits
        // of badge+0x188. See docs/re-findings.md §2.10.3.
        private static readonly Dictionary<uint, string> BadgeContentNames = new();
        // Content display-name → icon basename (the AtlasIcon/PassiveArt asset, sans extension), from
        // mapcontent.json. Drives optional in-game-style icons; works for both badge- and token-named
        // content since both resolve to the same EndgameMapContent names.
        private static readonly Dictionary<string, string> NameToIcon = new(StringComparer.OrdinalIgnoreCase);
        // Content display-name → effect description (EndgameMapContent.Description, markup-stripped),
        // for the on-hover tooltip.
        private static readonly Dictionary<string, string> NameToDesc = new(StringComparer.OrdinalIgnoreCase);
        // Localized overlays for the plugin's selected language, keyed by the canonical ENGLISH name
        // (which stays the lookup key for icons/hit-tests). Rebuilt by ApplyContentLanguage() whenever
        // Settings.Language changes. Empty for English (falls through to the canonical name/desc).
        private static readonly Dictionary<string, string> NameToLocalizedName = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> NameToLocalizedDesc = new(StringComparer.OrdinalIgnoreCase);
        // English name → its raw localization table ({lang-token → {name,desc}}), parsed from
        // mapcontent.json once at load; ApplyContentLanguage() slices it for the active language.
        private static readonly Dictionary<string, Dictionary<string, LocalizedText>> ContentTranslations =
            new(StringComparer.OrdinalIgnoreCase);
        // Player-selectable content names for the Map Content route-group editor (real content only:
        // the DNT/hidden "[...]" placeholders are filtered out). Sorted; built in LoadMapContent.
        private static readonly List<string> ContentChoices = new();
        // Loaded icon textures, keyed by basename: (ImGui texture ptr, width, height). Zero ptr = the
        // icons\<basename>.png file is absent (negative-cached so we don't stat it every frame).
        private static readonly Dictionary<string, (IntPtr Ptr, int W, int H)> IconCache = new();

        // Expedition map-modifier catalog (json/expeditionmods.json, generated by
        // gen_expeditionmods.py from the Mods.dat Domain=6 / GenerationType=23 pool). Two views of
        // the same table: by the id a node carries, and by the stable internal stat name the
        // settings file stores. Stat ids drift every patch — the NAME is the durable key, which is
        // why route entries are saved as "stat:<internal name>" and only this json is regenerated.
        private static readonly Dictionary<uint, ExpeditionModEntry> ExpeditionModsById = new();
        private static readonly Dictionary<string, ExpeditionModEntry> ExpeditionModsByStat =
            new(StringComparer.OrdinalIgnoreCase);

        private sealed class ExpeditionModEntry
        {
            public string Stat { get; set; }   // internal stat name, e.g. "map_expedition_explosives_+%"
            public string Name { get; set; }   // short English label for the settings row
            public uint Id;                    // Stats.dat row + 1 — what the node's mod vector holds
        }

        private sealed class MapContentEntry
        {
            public string Name { get; set; }
            public string Icon { get; set; }
            public string Desc { get; set; }
            // lang-token (lowercase, e.g. "russian") → localized name/desc. Optional.
            public Dictionary<string, LocalizedText> Translates { get; set; }
        }

        private sealed class LocalizedText
        {
            public string Name { get; set; }
            public string Desc { get; set; }
        }

        public static IntPtr Handle { get; set; }
        private static int _handlePid;

        // ── Per-node static-data cache ──────────────────────────────────────
        // Reading + chasing pointers for all ~1700 atlas nodes every frame was the FPS killer
        // (tens of thousands of cross-process reads per frame). The slow-changing per-node data
        // (map id, biome, completed/accessible state, content badges) is cached and refreshed on
        // an interval instead; each frame we only read the node's UiElementBase for a live screen
        // position (so panning/zoom stay exact) and draw the nodes that are actually on-screen.
        private struct NodeData
        {
            public IntPtr Address;
            public int ChildIndex;          // index in the atlas-panel child list (the node number used for RE/debug)
            public string InternalId;       // internal WorldArea MapId, e.g. "MapUniqueMerchant03_Beach"
            public string MapName;          // display name for the selected language (falls back to English name / id)
            public bool Drawable;           // precomputed: MapName is non-empty and printable (avoids per-frame rune scan)
            public MapInfo MapInfo;         // maps.json classification (type/group/tags); null when unmapped
            public byte BiomeId;
            public AtlasNodeState State;
            public List<string> RawContents;
            public int ContentCount;        // number of content markers (node[0][0] children); reliable for all nodes
            public uint[] ContentTokens;    // stat ids of the node's mod vector (@ element+0x350); see re-findings §2.10
            public (uint Stat, int Value)[] ModStats;  // the same vector decoded: rolled map modifiers (GetNodeModStats)
            public uint[] BadgeContentIds;  // class-2 badge content ids (badge+0x188); see re-findings §2.10.3
            public string[] ContentNames;   // resolved + filtered + de-duped display names (precomputed in cache, not per-frame)
            public StdTuple2D<int> GridPosition;
            public int Rating;              // 0..10 from config/mapratings.json, keyed by MapInfo.Name (-1 = unrated)
            public bool RitualSpecial;      // game's ritual reach-check refuses this node (dat-row category != 0)
        }
        private readonly List<NodeData> nodeCache = new();
        // Uncharted Waters ships found in the atlas children list, with the button's grid coords
        // (== the grid of the chunk node the button snapped to) and the 16x16 chunk they chart
        // (grid >> 4). Refreshed with nodeCache; empty while both ship toggles are off.
        private readonly List<(IntPtr Address, int GridX, int GridY, int ChunkX, int ChunkY)> shipCache = new();
        // Fog-ship icons drawn THIS frame (chunk + screen rect), so the leyline hover can
        // hit-test them. Rebuilt every frame by DrawFogShips; cleared when the pass is off.
        private readonly List<((int X, int Y) Chunk, Vector2 Center, float Half)> fogShipIcons = new();
        // Addresses of "you are here" marker candidates (fp 0x502EF3), refreshed with nodeCache.
        private readonly List<IntPtr> markerCandidates = new();
        private int cacheFrameCounter = int.MaxValue;   // force refresh on first frame
        private int cachedAtlasCount = -1;
        private const int CacheRefreshFrames = 20;       // rebuild static data ~3×/sec at 60fps

        // Per-frame memo for GetFinalTopLeft's parent-chain reads: every atlas node shares the
        // same ancestors, so without this each node re-reads the whole chain. Cleared each frame.
        private static readonly Dictionary<IntPtr, UiElementBaseOffset> frameBaseCache = new();
        // Per-frame memo of each parent container's accumulated top-left. Atlas nodes share one parent
        // chain, so this is computed once per frame and every node's position becomes O(1) math off it
        // (instead of walking the whole ancestor chain per node). Cleared each frame.
        private static readonly Dictionary<IntPtr, Vector2> parentOffsetCache = new();


        public override void OnDisable()
        {
            UniversalFont.Restore();
            CloseAndResetHandle();
        }

        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(SettingPathname))
            {
                var content = File.ReadAllText(SettingPathname);
                var serializerSettings = new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace };
                Settings = JsonConvert.DeserializeObject<AtlasSettings>(content, serializerSettings);
            }

            LoadMapGroups();
            LoadBiomeMap();
            LoadContentMap();
            LoadMapContent();
            LoadExpeditionMods();
            LoadMaps();
            LoadMapRatings();
            EnsureBuiltInContentGroups();

            if (Settings.UniversalFont)
                UniversalFont.Apply(DllDirectory);
        }

        public override void SaveSettings()
        {
            var dir = Path.GetDirectoryName(SettingPathname);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var settingsData = JsonConvert.SerializeObject(Settings, Formatting.Indented);
            File.WriteAllText(SettingPathname, settingsData);

            SaveMapGroups();
            SaveMapRatings();
        }

        // MapGroups live in their own config/mapgroups.json (kept out of settings.txt via [JsonIgnore]).
        // Loads that file when present; otherwise migrates the MapGroups array from an older settings.txt
        // so customizations survive the split, falling back to the constructor defaults.
        private void LoadMapGroups()
        {
            if (Settings == null)
                return;

            if (File.Exists(MapGroupsPathname))
            {
                var groups = JsonConvert.DeserializeObject<List<MapGroupSettings>>(File.ReadAllText(MapGroupsPathname));
                if (groups != null)
                    Settings.MapGroups = groups;
                return;
            }

            if (File.Exists(SettingPathname))
            {
                try
                {
                    var root = JObject.Parse(File.ReadAllText(SettingPathname));
                    if (root.TryGetValue(nameof(AtlasSettings.MapGroups), out var token) && token.Type == JTokenType.Array)
                    {
                        var groups = token.ToObject<List<MapGroupSettings>>();
                        if (groups != null && groups.Count > 0)
                            Settings.MapGroups = groups;
                    }
                }
                catch (JsonException) { /* malformed legacy settings — keep constructor defaults */ }
            }

            SaveMapGroups();   // materialize the new file so subsequent loads use it directly
        }

        private void SaveMapGroups()
        {
            if (Settings?.MapGroups == null)
                return;

            var dir = Path.GetDirectoryName(MapGroupsPathname);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(MapGroupsPathname, JsonConvert.SerializeObject(Settings.MapGroups, Formatting.Indented));
        }

        // Map ratings live in config/mapratings.json (dict: canonical English map name → 0..10).
        // First run (no config file) seeds from the bundled json\mapratings.json defaults.
        private void LoadMapRatings()
        {
            if (Settings == null)
                return;

            Settings.MapRatings.Clear();
            try
            {
                var path = File.Exists(MapRatingsPathname)
                    ? MapRatingsPathname
                    : Path.Join(DllDirectory, "json", "mapratings.json");
                if (!File.Exists(path))
                    return;

                var ratings = JsonConvert.DeserializeObject<Dictionary<string, int>>(File.ReadAllText(path));
                if (ratings == null)
                    return;

                foreach (var kv in ratings)
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                        Settings.MapRatings[kv.Key] = Math.Clamp(kv.Value, 0, 10);
            }
            catch (JsonException) { /* malformed file — start with no ratings */ }
        }

        private void SaveMapRatings()
        {
            if (Settings?.MapRatings == null)
                return;

            var dir = Path.GetDirectoryName(MapRatingsPathname);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var ordered = new SortedDictionary<string, int>(Settings.MapRatings, StringComparer.OrdinalIgnoreCase);
            File.WriteAllText(MapRatingsPathname, JsonConvert.SerializeObject(ordered, Formatting.Indented));
        }

        public override void DrawUI()
        {
            long t0 = Stopwatch.GetTimestamp();
            try
            {
                this.DrawUIInner();
            }
            finally
            {
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                perfDrawAvgMs = perfDrawAvgMs <= 0 ? ms : perfDrawAvgMs * 0.95 + ms * 0.05;
            }
        }

        private void DrawUIInner()
        {
            long tStage = Stopwatch.GetTimestamp();
            var inventoryPanel = InventoryPanel();

            var isGameHelperForeground = Process.GetCurrentProcess().MainWindowHandle == GetForegroundWindow();
            if (!Core.Process.Foreground && !isGameHelperForeground)
                return;

            EnsureProcessHandle();

            // Auto map-name language: re-slice the content/name overlays live if the GH UI language
            // changed since the last apply (no-op in explicit-override mode once tokens match).
            if (!string.Equals(appliedContentLang, EffectiveLanguage, StringComparison.OrdinalIgnoreCase))
            {
                ApplyContentLanguage(EffectiveLanguage);
                InvalidateNodeCache();
            }

            var player = Core.States.InGameStateObject.CurrentAreaInstance.Player;
            if (!player.TryGetComponent<Render>(out var playerRender))
                return;

            var drawList = ImGui.GetBackgroundDrawList();

            drawList.ChannelsSplit(4);

            var atlasPanelAddr = GetAtlasPanelAddress();
            var atlasUi = atlasPanelAddr == IntPtr.Zero ? default : Read<UiElement>(atlasPanelAddr);
            if (!atlasUi.IsVisible)
                return;

            // A map's detail window (opened by clicking a node) sits over the atlas; labels drawn
            // on top of it are unreadable noise, so the overlay steps aside while one is open.
            bool mapWindowOpen = this.ScanAtlasPopups(in atlasUi);
            if (Settings.HideWhenMapWindowOpen && mapWindowOpen)
            {
                drawList.ChannelsMerge();
                return;
            }

            // Node positions/connections come from the live UI tree + the panel's edge list
            // (panel+0x5A8); the 0.4.x inline vectors at +0x510/+0x528 no longer apply.
            var atlasCount = atlasUi.Length;

            if (atlasCount <= 0 || atlasCount > 30000)
                return;

            // Reset the per-frame parent-read memo.
            frameBaseCache.Clear();
            parentOffsetCache.Clear();

            // Search terms + whether anything routes — computed up-front so we can skip the
            // (expensive) node-cache refresh AND the whole draw pass when nothing is shown.
            var searchQuery = NormalizeName(Settings.SearchQuery);
            bool doTextSearch = !string.IsNullOrWhiteSpace(searchQuery);
            // Content picked in "Find maps" (settings) narrows the hits like a search does.
            bool doFind = FindActive;
            bool doSearch = doTextSearch || doFind;
            List<string> searchList = [];
            if (doTextSearch)
            {
                searchList = searchQuery
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(NormalizeName)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
            }
            bool wantContentRoute = Settings.ContentGroups is { Count: > 0 }
                && Settings.ContentGroups.Any(g => g.DrawPaths && g.Contents.Any(c => c.DrawPath));

            // When every node state is hidden and nothing searches/routes to a node, no node is ever
            // drawn — so reading per-node data this frame would be wasted work. Skip the read + draw.
            bool allStatesHidden = Settings.HideCompletedMaps && Settings.HideNotAccessibleMaps && Settings.HideAvailableMaps;
            // Ritual line mode (page mode 6): gates the "Head of the King Rewards" planner window/overlay.
            bool ritualLineMode = Read<byte>(IntPtr.Add(atlasPanelAddr, PanelLineModeOffset)) != 0;
            bool wantPlanner = Settings.ShowRitualPlanner && ritualLineMode;
            // While drawing the ritual line the Hide toggles are ignored: they cull nodes BEFORE
            // the hover hit-test, so with all three on the pre-click hover start could never
            // register (its prediction-exemption only kicks in once a node is already predicted).
            bool ritualShowAll = ritualLineMode
                && (Settings.ShowRitualPrediction || wantPlanner);
            bool needNodeData = !allStatesHidden || doSearch || wantContentRoute
                || Settings.DrawLinesToUniqueMaps || Settings.PathToLineageMaps || Settings.PathToArbiterMaps
                || Settings.ShowAtlasGraph || Settings.ShowUnchartedLeylines || Settings.ShowShipsInFog
                || Settings.ShowRitualPrediction || Settings.LogRitualRolls
                || wantPlanner || this.HideoutFeatureOn
                // Settings page open: keep the cache fresh so "Find maps" can count content.
                || Environment.TickCount64 - settingsDrawnAt < 1000;
            if (!needNodeData)
            {
                // cacheFrameCounter is left past the threshold (not incremented) so a re-enable
                // triggers a fresh read on the very next frame instead of waiting an interval.
                drawList.ChannelsMerge();
                return;
            }

            // Rebuild the slow-changing per-node data only on an interval (or when the node count
            // changes / cache is empty).
            PerfMark("frame: a setup", tStage);
            if (++cacheFrameCounter >= CacheRefreshFrames || cachedAtlasCount != atlasCount || nodeCache.Count == 0)
            {
                long t0 = Stopwatch.GetTimestamp();
                this.RefreshNodeCache(atlasUi, atlasCount);
                long th = Stopwatch.GetTimestamp();
                this.RefreshHideoutCache(atlasPanelAddr);
                PerfMark("refresh: hideouts", th);
                cacheFrameCounter = 0;
                RecordRefreshTime(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            }
            nodesOnScreen.Clear();   // refilled by this frame's node pass; read by the next refresh
            tStage = Stopwatch.GetTimestamp();

            // RE ground-truth collector for the deterministic Rite-mod roll (see poe2/Ritual.md).
            // Snapshots the ritual line (lineId + committed/pending grids + each node's rolled mod
            // text) to config/ritual_roll_log.jsonl, deduped, so walking many maps builds a dataset.
            if (Settings.LogRitualRolls)
                this.LogRitualSnapshot(atlasPanelAddr);

            // Predict the next candidates' Rite mods (shown before you click them). Rebuilt each frame
            // it's on — cheap (candidate table is cached; the roll is a few dozen TinyMT draws).
            this.ritualPredictions = Settings.ShowRitualPrediction
                ? this.BuildRitualPredictions(atlasPanelAddr)
                : EmptyRitualPredictions;

            // "Head of the King Rewards" planner: enumerate the chains from the current start/frontier
            // (cached by line state, so idle frames cost only the state reads).
            if (wantPlanner)
                this.BuildPlannerChains(atlasPanelAddr);
            PerfMark("frame: b ritual", tStage);

            var panelTopLeft = GetFinalTopLeft(in atlasUi.UiElementBase);
            var panelScale = ComputeScalePair(in atlasUi.UiElementBase);
            var panelSize = new Vector2(
                atlasUi.UiElementBase.UnscaledSize.X * panelScale.X,
                atlasUi.UiElementBase.UnscaledSize.Y * panelScale.Y);
            var panelRect = new RectangleF(panelTopLeft.X, panelTopLeft.Y, panelSize.X, panelSize.Y);

            var boundsSearch = CalculateBounds(Settings.DrawSearchInRange);

            var playerLocation = Core.States.InGameStateObject.CurrentWorldInstance.WorldToScreen(playerRender.WorldPosition);

            float resScale = ComputeRelativeUiScale(in atlasUi.UiElementBase, Settings.BaseWidth, Settings.BaseHeight);
            float uiScale = Math.Clamp(Settings.ScaleMultiplier * resScale, 0.5f, 4.0f);

            // Cursor pos + which content marker it's over this frame (filled in the node pass below);
            // the tooltip is drawn after the FontScaleScope so its text stays at normal size.
            var mousePos = ImGui.GetMousePos();
            string hoverContentName = null;
            // Compact-label hover card: the node whose pill is under the cursor (+ its hop count / name).
            bool hoverCard = false;
            NodeData hoverCardNode = default;
            int hoverCardHops = -1;
            string hoverCardName = null;
            string hoverCardRoute = null;          // why a route leads to this map (entry · group)
            Vector4 hoverCardRouteColor = default;
            var hoverCardVia = HoverViaScratch;    // routes passing THROUGH the hovered map: target name + colour
            hoverCardVia.Clear();

            using (new FontScaleScope(uiScale))
            {
                if (!(Core.GHSettings.EnableControllerMode || Settings.ControllerMode))
                    if (inventoryPanel)
                        return;

                // ── Route planning (shortest hops over the revealed atlas edges) ──────────
                // Built once per frame when a routed target is wanted: the edge graph from
                // panel+0x5A8, screen centers for on-screen nodes, the impassable set (failed
                // maps), the accessible frontier, and one multi-source BFS from it. Each target's
                // route is reconstructed from that BFS tree (shortest hops from nearest entry).
                Dictionary<StdTuple2D<int>, Vector2> routeCenters = null;
                Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> routeGraph = null;
                HashSet<StdTuple2D<int>> routeBlocked = null;
                HashSet<StdTuple2D<int>> accessibleSet = null;        // nodes you can run from now
                Dictionary<StdTuple2D<int>, StdTuple2D<int>> accessibleCameFrom = null; // multi-source BFS tree
                bool routeReady = false;
                Vector2 routeAnchor = playerLocation;   // "you are here" marker (context dot only, not the route start)
                bool markerFound = false;

                bool wantRoute = Settings.RouteLinesThroughNodes &&
                    (doSearch || wantContentRoute || Settings.DrawLinesToUniqueMaps
                     || Settings.PathToLineageMaps || Settings.PathToArbiterMaps
                     || (Settings.ShowHideoutRewardsWindow && hideoutSelected.HasValue));
                long tRoute = Stopwatch.GetTimestamp();
                if (wantRoute)
                {
                    routeCenters = new Dictionary<StdTuple2D<int>, Vector2>(nodeCache.Count, GridEq);
                    routeBlocked = new HashSet<StdTuple2D<int>>(GridEq);
                    accessibleSet = new HashSet<StdTuple2D<int>>(GridEq);
                    foreach (var nd in nodeCache)
                    {
                        var ub = ReadBaseCached(nd.Address);
                        var sc = ComputeScalePair(in ub);
                        var tl = GetLeafTopLeft(in ub);
                        var sz = new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y);
                        var center = tl + sz * 0.5f;
                        if (panelRect.Contains(center.X, center.Y))
                            routeCenters[nd.GridPosition] = center;
                        if (nd.State == AtlasNodeState.Failed)
                            routeBlocked.Add(nd.GridPosition);
                        if (nd.State == AtlasNodeState.AccessibleNow)
                            accessibleSet.Add(nd.GridPosition);
                    }
                    routeGraph = GetConnectionGraph(atlasPanelAddr);

                    // Routes start from the accessible frontier (nodes you can run now), NOT from the
                    // player: one multi-source BFS from all accessible nodes gives, for every target,
                    // the shortest hop path back to its nearest accessible entry.
                    accessibleCameFrom = MultiSourceBfs(routeGraph, accessibleSet, routeBlocked);
                    routeReady = accessibleSet.Count > 0;

                    // Anchor at the "you are here" marker (it renders on the current map node):
                    // among visible candidates inside the panel, pick the one sitting closest to a
                    // map node. Fall back to the player's world projection if none is found.
                    float bestMarkerD = float.MaxValue;
                    foreach (var mAddr in markerCandidates)
                    {
                        var mb = Read<UiElementBaseOffset>(mAddr);
                        var msc = ComputeScalePair(in mb);
                        var mtl = GetFinalTopLeft(in mb);
                        var msz = new Vector2(mb.UnscaledSize.X * msc.X, mb.UnscaledSize.Y * msc.Y);
                        var mc = mtl + msz * 0.5f;
                        if (!panelRect.Contains(mc.X, mc.Y))
                            continue;

                        float dNode = float.MaxValue;
                        foreach (var c in routeCenters.Values)
                        {
                            float d = Vector2.DistanceSquared(mc, c);
                            if (d < dNode) dNode = d;
                        }
                        if (dNode < bestMarkerD)
                        {
                            bestMarkerD = dNode;
                            routeAnchor = mc;
                            markerFound = true;
                        }
                    }
                }

                PerfMark("frame: c route setup", tRoute);
                tStage = Stopwatch.GetTimestamp();

                // Off-screen labels/badges are culled (nothing to draw); a margin keeps
                // partially-visible labels alive. Lines below are drawn before this cull so
                // off-screen citadel/tower/search targets still get their line.
                var screenBounds = new RectangleF(0, 0, ImGui.GetIO().DisplaySize.X, ImGui.GetIO().DisplaySize.Y);
                screenBounds.Inflate(64f, 64f);
                // Coarse bound (generous margin) for an early skip on the node CENTER before the costly
                // CalcTextSize/label work; the precise screenBounds cull below still trims with the label rect.
                var coarseBounds = new RectangleF(0, 0, ImGui.GetIO().DisplaySize.X, ImGui.GetIO().DisplaySize.Y);
                coarseBounds.Inflate(256f, 256f);

                // Routes are COLLECTED here and drawn after the node pass (below), so each one can be
                // assigned a distinct chevron phase on every edge it shares with another route. Drawing
                // inline with a global phase let two routes whose phase slots collided stamp opaque
                // triangles on the same spots — the later colour (usually a white/cream content route)
                // then fully hid the earlier one (e.g. a red arbiter route) on their common segment.
                // ── Atlas connection graph: faint line along every edge between adjacent nodes ──
                // Drawn on ChannelGrid (the bottom layer) so labels/routes sit on top. Reuses the
                // routing edge-graph + centers when a route is also being computed this frame.
                long tD = Stopwatch.GetTimestamp();
                if (Settings.ShowAtlasGraph && !ritualShowAll)
                {
                    var gGraph = routeGraph ?? GetConnectionGraph(atlasPanelAddr);
                    var gCenters = routeCenters;
                    if (gCenters == null)
                    {
                        gCenters = new Dictionary<StdTuple2D<int>, Vector2>(nodeCache.Count, GridEq);
                        // Live positions are needed only near the screen. Every GraphFullScanFrames
                        // frames all nodes are read and the ones within one panel size of the view
                        // are remembered; frames in between read just those.
                        bool fullScan = ++graphScanFrame >= GraphFullScanFrames || graphNearNodes.Count == 0;
                        var near = panelRect;
                        near.Inflate(panelRect.Width, panelRect.Height);
                        if (fullScan)
                        {
                            graphScanFrame = 0;
                            graphNearNodes.Clear();
                        }
                        foreach (var nd in nodeCache)
                        {
                            if (!fullScan && !graphNearNodes.Contains(nd.Address))
                                continue;
                            var ub = ReadBaseCached(nd.Address);
                            var sc = ComputeScalePair(in ub);
                            var tl = GetLeafTopLeft(in ub);
                            var sz = new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y);
                            var center = tl + sz * 0.5f;
                            if (fullScan && near.Contains(center.X, center.Y))
                                graphNearNodes.Add(nd.Address);
                            if (panelRect.Contains(center.X, center.Y))
                                gCenters[nd.GridPosition] = center;
                        }
                    }

                    drawList.ChannelsSetCurrent(ChannelGrid);
                    uint gcol = ImGuiHelper.Color(Settings.AtlasGraphLineColor);
                    float gth = MathF.Max(0.5f, uiScale * Settings.AtlasGraphThickness);
                    foreach (var kv in gGraph)
                    {
                        if (!gCenters.TryGetValue(kv.Key, out var ca))
                            continue;
                        foreach (var b in kv.Value)
                        {
                            // AddEdge stores both directions; draw each undirected edge once.
                            if (!IsCanonicalEdge(kv.Key, b))
                                continue;
                            if (gCenters.TryGetValue(b, out var cb))
                                drawList.AddLine(ca, cb, gcol, gth);
                        }
                    }
                }

                // Uncharted Waters leylines (connection graph of the hovered ship's reveal set),
                // under labels/routes on the same bottom layer as the connection graph. Reuses
                // the routing edge-graph when one was built this frame.
                // Fog ships first: they record this frame's icon rects, which the leyline
                // hover below also hit-tests.
                PerfMark("frame: d1 atlas graph", tD);
                tD = Stopwatch.GetTimestamp();
                if (Settings.ShowShipsInFog && shipCache.Count > 0 && !ritualShowAll)
                    DrawFogShips(drawList, in panelRect, uiScale);
                else
                    fogShipIcons.Clear();
                PerfMark("frame: d2 fog ships", tD);
                tD = Stopwatch.GetTimestamp();

                if (Settings.ShowUnchartedLeylines && shipCache.Count > 0 && !ritualShowAll)
                {
                    DrawUnchartedLeylines(drawList, in panelRect, uiScale, mousePos,
                        routeGraph ?? GetConnectionGraph(atlasPanelAddr));
                }
                PerfMark("frame: d3 leylines", tD);

                var pendingRoutes = new List<(List<StdTuple2D<int>> path, uint color, float thickness)>();
                bool hideSeaWithoutMod = Settings.HideSeaMapsWithoutMod && ExpeditionModSelected();
                // Label of the search/Find pointer: the picked content (localized) and/or the typed query.
                string searchPointerLabel = !doSearch ? null
                    : string.Join(", ", Settings.FindBiomes.Select(LocalizedBiome)
                        .Concat(Settings.FindContents.Select(LocalizedName))
                        .Concat(doTextSearch ? new[] { Settings.SearchQuery.Trim() } : Array.Empty<string>()));
                int oceanBiomeId = OceanBiomeId();
                var routeTargetNames = RouteNamesScratch;   // target map name per node route (hover card "via")
                routeTargetNames.Clear();
                // Off-screen Target-farming targets collected during the node pass, drawn as edge
                // pointers after it (see DrawOffscreenPointers). Empty while the toggle is off.
                var offscreenPointers = new List<(Vector2 Target, int Hops, string Label, Vector4 Color)>();

                PerfMark("frame: d graph/ships/leylines", tStage);
                this.ritualHoverGrid = null;
                long tPass = Stopwatch.GetTimestamp();
                // Full position scan every PassFullScanFrames frames (and after a cache refresh, which
                // may bring new nodes): it remembers the nodes within one screen of the view; frames
                // in between read positions only for those (plus route targets / ritual candidates).
                bool passFullScan = ++passScanFrame >= PassFullScanFrames || passNearStamp != nodeCacheStamp;
                var passNear = coarseBounds;
                passNear.Inflate(coarseBounds.Width, coarseBounds.Height);
                if (passFullScan)
                {
                    passScanFrame = 0;
                    passNearStamp = nodeCacheStamp;
                    passNearNodes.Clear();
                }
                foreach (var nd in nodeCache)
                {
                    if (!nd.Drawable)
                        continue;
                    var mapName = nd.MapName;

                    bool searchHit = doSearch
                        && (!doTextSearch || NodeMatchesTerms(mapName, nd.ContentNames, searchList))
                        && MatchesFind(nd.ContentNames, nd.BiomeId);
                    if (doSearch && !searchHit)
                        continue;

                    bool completed = nd.State == AtlasNodeState.CompletedBase;
                    bool available = nd.State == AtlasNodeState.AccessibleNow;
                    bool notAccessible = nd.State != AtlasNodeState.AccessibleNow && nd.State != AtlasNodeState.CompletedBase;

                    // Route targets (position-independent): a reachable, not-yet-completed map that a
                    // "Draw Lines" checkbox points at. These override "Hide Not Accessible Maps" so the
                    // map you're routing to stays visible even when other inaccessible maps are hidden.
                    bool targetUnique = Settings.DrawLinesToUniqueMaps && !completed
                        && string.Equals(nd.MapInfo?.Type, "unique", StringComparison.OrdinalIgnoreCase);
                    bool targetLineage = Settings.PathToLineageMaps && !completed && (nd.MapInfo?.HasTag("lineage") ?? false);
                    bool targetArbiter = Settings.PathToArbiterMaps && !completed && (nd.MapInfo?.HasTag("arbiter") ?? false);
                    ContentRouteEntry contentEntry = null;
                    ContentGroupSettings contentGroup = null;
                    bool targetContent = !completed && MatchContentRoute(in nd, out contentEntry, out contentGroup);
                    bool routeTarget = targetUnique || targetLineage || targetArbiter || targetContent || doSearch;

                    // A predicted candidate keeps its label (candidates are usually fogged/not
                    // accessible, which the hide toggles would cull).
                    string ritualPredText = null;
                    bool ritualCand = Settings.ShowRitualPrediction
                        && this.ritualPredictions.TryGetValue(nd.GridPosition, out ritualPredText);

                    if (!ritualShowAll)
                    {
                        // Expedition mods focus: while any mod is selected, sea maps without one are noise.
                        if (hideSeaWithoutMod && nd.BiomeId == oceanBiomeId && !routeTarget && !ritualCand)
                            continue;
                        if (Settings.HideCompletedMaps && completed && !ritualCand)
                            continue;
                        if (Settings.HideNotAccessibleMaps && notAccessible && !routeTarget && !ritualCand)
                            continue;
                        if (Settings.HideAvailableMaps && available && !routeTarget && !ritualCand)
                            continue;
                    }

                    // Screen position read LIVE per frame (this atlas scrolls by moving the nodes' own
                    // RelativePosition, so a cached leaf would make labels step/jump every cache cycle).
                    // Read happens AFTER the cheap culls above (hidden/completed nodes never get here),
                    // and the ancestor walk in GetLeafTopLeft is O(1) via the per-frame parentOffsetCache.
                    // A node that is no route target and sits far off screen only gets culled below,
                    // so its position read is skipped except on the periodic full scan (see passNear).
                    if (!passFullScan && !routeTarget && !ritualCand && !passNearNodes.Contains(nd.Address))
                        continue;
                    var uiBase = ReadBaseCached(nd.Address);
                    var nodeScale = ComputeScalePair(in uiBase);
                    var nodeTopLeft = GetLeafTopLeft(in uiBase);
                    var nodeSize = new Vector2(uiBase.UnscaledSize.X * nodeScale.X,
                                               uiBase.UnscaledSize.Y * nodeScale.Y);
                    var nodeCenter = nodeTopLeft + nodeSize * 0.5f;
                    if (coarseBounds.Contains(nodeCenter.X, nodeCenter.Y))
                        nodesOnScreen.Add(nd.Address);
                    if (passFullScan && passNear.Contains(nodeCenter.X, nodeCenter.Y))
                        passNearNodes.Add(nd.Address);

                    // Hypothetical ritual-line start = the node under the cursor. Only nodes the
                    // line could actually start from: accessible (per RE: start needs the
                    // accessible state bits) and not a node the line can never include
                    // (unique / tower / hideout — completed is excluded by `available` already).
                    // Used next frame by BuildRitualPredictions while no node is committed yet.
                    if (Settings.ShowRitualPrediction && available
                        && !string.Equals(nd.MapInfo?.Type, "unique", StringComparison.OrdinalIgnoreCase)
                        && !(nd.MapInfo?.HasTag("tower") ?? false)
                        && !(nd.MapInfo?.HasTag("hideout") ?? false)
                        && mousePos.X >= nodeTopLeft.X && mousePos.X < nodeTopLeft.X + nodeSize.X
                        && mousePos.Y >= nodeTopLeft.Y && mousePos.Y < nodeTopLeft.Y + nodeSize.Y)
                        this.ritualHoverGrid = nd.GridPosition;

                    // Ritual focus: while the line is being drawn only rite-relevant labels draw —
                    // predicted candidates and the hovered start; every other node label/icon is
                    // noise here. The hover hit-test above already ran, so any accessible node
                    // still registers as the pre-click start while undrawn.
                    if (ritualShowAll && !ritualCand
                        && !(this.ritualHoverGrid is { } rhg && rhg.Equals(nd.GridPosition)))
                        continue;

                    // Coarse off-screen skip BEFORE CalcTextSize (the per-node hot cost). Route/search
                    // targets draw a line even when off-screen, so they're exempt and handled below.
                    if (!routeTarget && !coarseBounds.Contains(nodeCenter.X, nodeCenter.Y))
                        continue;

                    var textSize = ImGui.CalcTextSize(mapName);
                    Vector2 drawPosition = nodeCenter - textSize * 0.5f + Settings.AnchorNudge;

                    var padding = new Vector2(5, 2) * uiScale;
                    var bgPos = drawPosition - padding;
                    var bgSize = textSize + padding * 2;
                    var rectCenter = (bgPos + (bgPos + bgSize)) * 0.5f;
                    bool compactLabels = Settings.CompactLabels && !ritualShowAll;
                    int labelHops = -1;
                    uint labelRouteColor = 0;   // route line colour of a target (left-cap marker + border)

                    // Routes to search hits / unique / lineage / arbiter maps — drawn even when the
                    // target is off-screen, so this happens before the visibility cull.
                    bool shouldDrawSearch = Settings.DrawLinesSearchQuery && searchHit
                        && boundsSearch.Contains(new PointF(drawPosition.X, drawPosition.Y));
                    // Off-screen pointer state: pointerRoute = this node is the target of an enabled
                    // Target-farming entry (its pointer is drawn after the pass, see DrawOffscreenPointers).
                    bool pointerRoute = false;
                    int pointerHops = -1;
                    if (shouldDrawSearch || targetContent || targetUnique || targetLineage || targetArbiter)
                    {
                        // Content routes carry their own colour/thickness/hop-limit; search takes
                        // precedence over a content match on the same node.
                        bool contentRoute = targetContent && !shouldDrawSearch;
                        pointerRoute = contentRoute && Settings.ShowOffscreenContentPointer;
                        uint lineColor = shouldDrawSearch ? SearchLineColor
                            : contentRoute ? ImGuiHelper.Color(contentEntry.LineColor)
                            : targetUnique ? UniqueLineColor
                            : targetLineage ? LineageLineColor
                            : ArbiterLineColor;
                        // Every group uses one group-level line thickness for all its entries.
                        float contentThickness = contentRoute
                            ? (contentGroup?.LineThickness ?? Settings.PathLineThickness)
                            : Settings.PathLineThickness;
                        float thickness = MathF.Max(1f, uiScale * (contentRoute ? contentThickness : Settings.PathLineThickness));
                        int maxHops = contentRoute ? contentEntry.MaxHops : 0;
                        bool drewRoute = false;

                        // Shortest hop path from the nearest accessible node to this target
                        // (skipping failed maps). path[0] = the accessible entry you'd run first.
                        if (routeReady && accessibleCameFrom != null)
                        {
                            var path = PathFromAccessible(nd.GridPosition, accessibleCameFrom, accessibleSet);
                            // Hop-limit: suppress (but still mark handled, so no straight-line fallback)
                            // a content route longer than the entry's MaxHops (0 = unlimited).
                            if (path != null && path.Count > 0 && maxHops > 0 && path.Count - 1 > maxHops)
                            {
                                drewRoute = true;
                            }
                            else if (path != null && path.Count > 0)
                            {
                                pendingRoutes.Add((path, lineColor, thickness));
                                routeTargetNames.Add((path, mapName, lineColor));
                                int hops = path.Count - 1;
                                pointerHops = hops;   // the "[N]" the off-screen pointer shows

                                // Green dot on the accessible entry node (where you start running).
                                if (routeCenters.TryGetValue(path[0], out var startC))
                                {
                                    drawList.ChannelsSetCurrent(ChannelDots);
                                    float sr = MathF.Max(3f, thickness * 1.3f);
                                    drawList.AddCircleFilled(startC, sr, ImGuiHelper.Color(new Vector4(0.2f, 1f, 0.2f, 1f)));
                                    drawList.AddCircle(startC, sr, DotOutlineColor, 0, MathF.Max(1f, sr * 0.35f));
                                }

                                // Hop count to the LEFT of the map-name box, vertically centered on it,
                                // drawn as the route pill "N→" so the arrow points at the map ("N hops
                                // to get here").
                                // Compact labels carry the hop count INSIDE the label (left segment).
                                if (compactLabels)
                                {
                                    labelHops = hops;
                                    labelRouteColor = lineColor;
                                }
                                else
                                {
                                    drawList.ChannelsSetCurrent(ChannelLabels);
                                    string ht = hops.ToString(CultureInfo.InvariantCulture) + ">";
                                    float pillH = 18f * uiScale;
                                    var htSize = ImGui.CalcTextSize(ht);
                                    float pillW = MathF.Max(pillH, htSize.X + 8f * uiScale);
                                    float pillCenterX = bgPos.X - (4f * uiScale) - pillW * 0.5f;
                                    float pillTopY = rectCenter.Y - pillH * 0.5f;
                                    var hopBg = new Vector4(0.05f, 0.05f, 0.05f, 0.85f);
                                    var hopFg = new Vector4(1f, 0.9f, 0.2f, 1f); // bright yellow (route line itself carries the color)
                                    DrawPill(drawList, ht, pillCenterX, pillTopY, hopBg, hopFg, uiScale);
                                }

                                drewRoute = true;
                            }
                        }

                        // Straight-line fallback only when node-routing isn't active (toggle off /
                        // no accessible nodes) — never the player-anchored fan when routing is on.
                        if (!drewRoute && !routeReady)
                        {
                            var intersectionPoint = GetLineRectangleIntersection(playerLocation, rectCenter, bgPos, bgPos + bgSize);

                            drawList.ChannelsSetCurrent(ChannelLines);
                            drawList.AddLine(playerLocation, intersectionPoint, lineColor, thickness);
                            var endDot = OffsetPointOutsideRect(intersectionPoint, rectCenter, thickness * 0.6f);
                            drawList.ChannelsSetCurrent(ChannelDots);
                            drawList.AddCircleFilled(endDot, thickness, lineColor);
                            drawList.AddCircle(endDot, thickness, DotOutlineColor, 0, MathF.Max(1f, thickness * 0.35f));
                        }
                    }

                    // A pointer is only as good as the route behind it: pointerHops stays -1 when the
                    // route pass found no path at all (the map's region isn't connected to the
                    // accessible frontier — e.g. it sits across the fog) or when the entry's hop limit
                    // suppressed it. Both used to keep their marker, just without the "[N]", which is
                    // how markers ended up pointing at unreachable maps deep in the fog and at sea maps
                    // from the other side of the atlas while standing on land. No route → no pointer.
                    // Search / "Find maps" hits get a pointer too (white, labelled with the query), even
                    // beyond the search route range — that's exactly when the arrow is needed.
                    string pointerLabel = null;
                    Vector4 pointerColor = default;
                    if (pointerRoute)
                    {
                        pointerLabel = ContentEntryDisplayName(contentEntry);
                        pointerColor = contentEntry.LineColor;
                    }
                    else if (searchHit && !completed && Settings.ShowOffscreenContentPointer)
                    {
                        pointerRoute = true;
                        if (pointerHops < 0 && routeReady && accessibleCameFrom != null)
                            pointerHops = HopsFromAccessible(nd.GridPosition, accessibleCameFrom, accessibleSet);
                        pointerLabel = searchPointerLabel;
                        pointerColor = ImGui.ColorConvertU32ToFloat4(SearchLineColor);
                    }
                    pointerRoute &= pointerHops >= 0;

                    // Compact label: ONE rounded pill = [hops | name + content icons | rating].
                    // Measured here (after the route block, which supplies the hop count of route
                    // targets) so bgPos/bgSize cover the whole pill for the popup/screen culls below.
                    float hopsSegW = 0f, ratingSegW = 0f;
                    string hopsText = null, ratingText = null;
                    var inlineIcons = InlineIconScratch;
                    inlineIcons.Clear();
                    if (compactLabels)
                    {
                        float segPad = 5f * uiScale;
                        if (labelHops == 0 && labelRouteColor != 0)
                        {
                            // Target that is runnable right now: a dot in the route colour instead of "0▶".
                            hopsText = string.Empty;
                            hopsSegW = textSize.Y * 0.5f + segPad * 2f;
                        }
                        else if (labelHops > 0)
                        {
                            // The overlay font has no "→" glyph (renders "?"), so the arrow is a drawn triangle.
                            hopsText = labelHops.ToString(CultureInfo.InvariantCulture);
                            hopsSegW = ImGui.CalcTextSize(hopsText).X + textSize.Y * 0.45f + 2f * uiScale + segPad * 2f;
                        }

                        if (Settings.ShowMapRating && nd.Rating >= 0)
                        {
                            ratingText = nd.Rating.ToString(CultureInfo.InvariantCulture);
                            ratingSegW = MathF.Max(textSize.Y + 2f * padding.Y, ImGui.CalcTextSize(ratingText).X + segPad * 2f);
                        }

                        float iconsW = 0f;
                        float iconH = textSize.Y + 2f * uiScale;
                        if (Settings.ShowContentIcons && nd.ContentNames is { Length: > 0 })
                        {
                            foreach (var cn in nd.ContentNames)
                            {
                                if (NameToIcon.TryGetValue(cn, out var basename)
                                    && TryGetIcon(DllDirectory, basename, out var ip, out var iw, out var ih) && iw > 0 && ih > 0)
                                {
                                    float w = iconH * iw / ih;
                                    inlineIcons.Add((ip, w, cn));
                                    iconsW += w + 2f * uiScale;
                                }
                            }
                            if (inlineIcons.Count > 0)
                                iconsW += 2f * uiScale; // gap between the name and the first icon
                        }

                        float bodyW = padding.X + textSize.X + iconsW + padding.X;
                        float totalW = hopsSegW + bodyW + ratingSegW;
                        float h = MathF.Max(textSize.Y, iconH) + 2f * padding.Y;
                        var anchor = nodeCenter + Settings.AnchorNudge;
                        bgPos = new Vector2(anchor.X - totalW * 0.5f, anchor.Y - h * 0.5f);
                        bgSize = new Vector2(totalW, h);
                        rectCenter = bgPos + bgSize * 0.5f;
                        drawPosition = new Vector2(bgPos.X + hopsSegW + padding.X, rectCenter.Y - textSize.Y * 0.5f);
                    }

                    // Under the game's hover preview / map window: skip the label and its badge row
                    // (the row hangs below the label, hence the taller rect) so the game text stays readable.
                    if (popupRects.Count > 0
                        && IsUnderPopup(new RectangleF(bgPos.X, bgPos.Y, bgSize.X, bgSize.Y * 2.5f)))
                        continue;

                    if (!screenBounds.IntersectsWith(new RectangleF(bgPos.X, bgPos.Y, bgSize.X, bgSize.Y)))
                    {
                        // The map is off-screen: its label is culled, but an enabled Target-farming
                        // entry still gets a pointer pinned to the screen edge in its direction, so the
                        // target can be found by scrolling towards it instead of sweeping the atlas.
                        if (pointerRoute)
                            offscreenPointers.Add((nodeCenter, pointerHops, pointerLabel, pointerColor));
                        continue;
                    }

                    // Match group entries against the displayed name in the selected language: type the
                    // name in the language you've selected and it highlights.
                    var group = Settings.MapGroups.Find(g => g.Maps.Exists(
                        m => NormalizeName(m).Equals(mapName, StringComparison.OrdinalIgnoreCase)));

                    var backgroundColor = group?.BackgroundColor ?? Settings.DefaultBackgroundColor;
                    var fontColor = group?.FontColor ?? Settings.DefaultFontColor;
                    if (completed)
                        backgroundColor.W *= 0.4f;

                    drawList.ChannelsSetCurrent(ChannelLabels);
                    float rounding = compactLabels ? MathF.Min(bgSize.Y * 0.5f, 7f * uiScale) : 3f * uiScale;

                    if (Settings.ShowBiomeBorder && !ritualShowAll
                        && Biomes.TryGetValue(nd.BiomeId, out var biome) && biome.Show)
                    {
                        var biomeColor = biome.BdColor;
                        if (completed)
                            biomeColor.W *= 0.4f;

                        float bBorderTh = MathF.Max(1f, uiScale * Settings.BiomeBorderThickness);
                        var half = bBorderTh * 0.5f;
                        var outMin = bgPos - new Vector2(half, half);
                        var outMax = (bgPos + bgSize) + new Vector2(half, half);
                        var outRounding = MathF.Max(0f, rounding + half);

                        drawList.AddRect(outMin, outMax, ImGuiHelper.Color(biomeColor),
                            outRounding, ImDrawFlags.RoundCornersAll, bBorderTh);
                    }

                    // A route target is outlined in its route colour (over the biome border), so the map
                    // the line leads to stands out among its neighbours.
                    if (compactLabels && labelRouteColor != 0)
                    {
                        float th = MathF.Max(2f, 2.5f * uiScale);
                        var h2 = new Vector2(th * 0.5f, th * 0.5f);
                        drawList.AddRect(bgPos - h2, bgPos + bgSize + h2, labelRouteColor | 0xFF000000u,
                            rounding + th * 0.5f, ImDrawFlags.RoundCornersAll, th);
                    }

                    drawList.AddRectFilled(bgPos, bgPos + bgSize, ImGuiHelper.Color(backgroundColor), rounding);
                    drawList.AddText(drawPosition, ImGuiHelper.Color(fontColor), mapName);

                    if (compactLabels)
                    {
                        var bgMax = bgPos + bgSize;
                        // Left segment: hops to reach the map (yellow, darker backing).
                        if (hopsText != null)
                        {
                            var hBg = new Vector4(0f, 0f, 0f, completed ? 0.25f : 0.55f);
                            drawList.AddRectFilled(bgPos, new Vector2(bgPos.X + hopsSegW, bgMax.Y),
                                ImGuiHelper.Color(hBg), rounding, ImDrawFlags.RoundCornersLeft);
                            uint hopCol = ImGuiHelper.Color(new Vector4(1f, 0.9f, 0.2f, 1f));
                            uint markCol = labelRouteColor != 0 ? (labelRouteColor | 0xFF000000u) : hopCol;
                            if (hopsText.Length == 0)
                            {
                                drawList.AddCircleFilled(new Vector2(bgPos.X + hopsSegW * 0.5f, rectCenter.Y), textSize.Y * 0.25f, markCol);
                            }
                            else
                            {
                                var hts = ImGui.CalcTextSize(hopsText);
                                float triW = textSize.Y * 0.45f, triH = textSize.Y * 0.55f;
                                float hx = bgPos.X + (hopsSegW - (hts.X + 2f * uiScale + triW)) * 0.5f;
                                drawList.AddText(new Vector2(hx, rectCenter.Y - hts.Y * 0.5f), hopCol, hopsText);
                                float tx = hx + hts.X + 2f * uiScale;
                                // The arrow takes the route's colour, so the label says which target it is.
                                drawList.AddTriangleFilled(new Vector2(tx, rectCenter.Y - triH * 0.5f),
                                    new Vector2(tx + triW, rectCenter.Y), new Vector2(tx, rectCenter.Y + triH * 0.5f), markCol);
                            }
                        }

                        // Content icons right after the name, rounded, clickable for the tooltip.
                        float ix = drawPosition.X + textSize.X + 4f * uiScale;
                        foreach (var (ip, iw, key) in inlineIcons)
                        {
                            float ih = textSize.Y + 2f * uiScale;
                            float iy = rectCenter.Y - ih * 0.5f;
                            drawList.AddImageRounded(ip, new Vector2(ix, iy), new Vector2(ix + iw, iy + ih),
                                Vector2.Zero, Vector2.One, completed ? 0x66FFFFFFu : 0xFFFFFFFFu, MathF.Min(iw, ih) * 0.3f);
                            ix += iw + 2f * uiScale;
                        }

                        // Hovering anywhere on the pill opens the map card (name, status, biome, content).
                        if (mousePos.X >= bgPos.X && mousePos.X <= bgMax.X && mousePos.Y >= bgPos.Y && mousePos.Y <= bgMax.Y)
                        {
                            hoverCard = true;
                            hoverCardNode = nd;
                            // The label shows hops only for route targets; the card states them for any map.
                            hoverCardHops = labelHops >= 0 || !routeReady || accessibleCameFrom == null ? labelHops
                                : HopsFromAccessible(nd.GridPosition, accessibleCameFrom, accessibleSet);
                            hoverCardName = mapName;
                            hoverCardRoute = null;
                            if (shouldDrawSearch)
                            {
                                hoverCardRoute = this.L("atlas.card.route_search", "Search");
                                hoverCardRouteColor = ImGui.ColorConvertU32ToFloat4(SearchLineColor);
                            }
                            else if (targetContent && contentEntry != null)
                            {
                                var gName = contentGroup == null ? null
                                    : string.IsNullOrEmpty(contentGroup.Key) ? contentGroup.Name
                                    : this.L("atlas.group." + contentGroup.Key, contentGroup.Name);
                                hoverCardRoute = ContentEntryDisplayName(contentEntry)
                                    + (string.IsNullOrEmpty(gName) ? "" : "  ·  " + gName);
                                hoverCardRouteColor = contentEntry.LineColor;
                            }
                            else if (targetUnique)
                            {
                                hoverCardRoute = this.L("atlas.card.route_unique", "Unique map");
                                hoverCardRouteColor = ImGui.ColorConvertU32ToFloat4(UniqueLineColor);
                            }
                            else if (targetLineage)
                            {
                                hoverCardRoute = this.L("atlas.card.route_lineage", "Lineage gem map");
                                hoverCardRouteColor = ImGui.ColorConvertU32ToFloat4(LineageLineColor);
                            }
                            else if (targetArbiter)
                            {
                                hoverCardRoute = this.L("atlas.card.route_arbiter", "Arbiter map");
                                hoverCardRouteColor = ImGui.ColorConvertU32ToFloat4(ArbiterLineColor);
                            }
                        }

                        // Right segment: rating (green→red).
                        if (ratingText != null)
                        {
                            var rBg = RatingColor(nd.Rating);
                            if (completed)
                                rBg.W *= 0.4f;
                            var rMin = new Vector2(bgMax.X - ratingSegW, bgPos.Y);
                            drawList.AddRectFilled(rMin, bgMax, ImGuiHelper.Color(rBg), rounding, ImDrawFlags.RoundCornersRight);
                            var rts = ImGui.CalcTextSize(ratingText);
                            drawList.AddText(new Vector2(rMin.X + (ratingSegW - rts.X) * 0.5f, rectCenter.Y - rts.Y * 0.5f),
                                ImGuiHelper.Color(RatingTextColor(rBg)), ratingText);
                        }
                    }

                    // DEBUG/RE: node child-index badge, sitting to the LEFT of the name and vertically
                    // centered against it, so a node called out by number is easy to find on-screen.
                    if (Settings.ShowNodeIndex && !ritualShowAll)
                    {
                        string idxLabel = nd.ChildIndex.ToString(CultureInfo.InvariantCulture);
                        var idxSize = ImGui.CalcTextSize(idxLabel);
                        var ipad = new Vector2(4, 2) * uiScale;
                        var idxBoxSize = idxSize + ipad * 2;
                        var idxMin = new Vector2(bgPos.X - (3f * uiScale) - idxBoxSize.X,
                            rectCenter.Y - idxBoxSize.Y * 0.5f);
                        drawList.AddRectFilled(idxMin, idxMin + idxBoxSize,
                            ImGuiHelper.Color(new Vector4(0.12f, 0.12f, 0.18f, 0.9f)), rounding);
                        drawList.AddText(idxMin + ipad, ImGuiHelper.Color(new Vector4(0.55f, 0.85f, 1f, 1f)), idxLabel);
                    }

                    // Map rating (0 normal … 10 terrible) as a colored number pill to the RIGHT of
                    // the map name, vertically centered on the label box. Green→yellow→red gradient.
                    if (Settings.ShowMapRating && nd.Rating >= 0 && !ritualShowAll && !compactLabels)
                    {
                        string rl = nd.Rating.ToString(CultureInfo.InvariantCulture);
                        float pillH = 18f * uiScale;
                        var rlSize = ImGui.CalcTextSize(rl);
                        float pillW = MathF.Max(pillH, rlSize.X + 8f * uiScale);
                        var rBg = RatingColor(nd.Rating);
                        if (completed)
                            rBg.W *= 0.4f;
                        DrawPill(drawList, rl,
                            bgPos.X + bgSize.X + (4f * uiScale) + pillW * 0.5f,
                            rectCenter.Y - pillH * 0.5f,
                            rBg, RatingTextColor(rBg), uiScale);
                    }

                    // Predicted Rite mod of a next-candidate node, BELOW the map name — shown BEFORE
                    // it is committed (the game only reveals it on click). Green to set it apart from
                    // the game's own (blue) committed-node mods above.
                    if (ritualCand && !string.IsNullOrEmpty(ritualPredText))
                    {
                        var pmSize = ImGui.CalcTextSize(ritualPredText);
                        var pmPad = new Vector2(4, 2) * uiScale;
                        var pmPos = new Vector2(rectCenter.X - pmSize.X * 0.5f,
                            bgPos.Y + bgSize.Y + 3f * uiScale + pmPad.Y);
                        drawList.AddRectFilled(pmPos - pmPad, pmPos + pmSize + pmPad,
                            ImGuiHelper.Color(new Vector4(0.02f, 0.10f, 0.03f, 0.88f)), rounding);
                        drawList.AddText(pmPos, ImGuiHelper.Color(new Vector4(0.45f, 1f, 0.55f, 1f)), ritualPredText);
                    }

                    // Per-node content shown ABOVE the map name. Two disjoint sources merge into one
                    // name list: the token vector (element+0x350, class-1: atlas/tower content) and the
                    // badge ids (badge+0x188, class-2: boss/corruption/unique). Each name draws as its
                    // in-game icon when available, else as a text chip. See re-findings §2.10.3.
                    if ((Settings.ShowContentTokens || Settings.ShowContentIcons)
                        && !ritualShowAll && nd.ContentNames is { Length: > 0 })
                    {
                        // Suppress our (duplicate) icon where the game already renders the node's native
                        // icon (IsVisible bit 0x800 set), show it only where the game isn't (fog/off-screen).
                        // uiBase is read live this frame, so the bit is current — no pan lag.
                        bool nodeVisible = (uiBase.Flags & IsVisibleMask) != 0;

                        var hov = DrawContentRow(drawList, nd.ContentNames, DllDirectory, drawPosition, textSize, uiScale,
                            Settings.ShowContentIcons && !nodeVisible && !compactLabels, Settings.ShowContentTokens,
                            Settings.ContentIconSize * uiScale, mousePos, Settings.ContentIconOffset * uiScale);
                        if (hov != null)
                            hoverContentName = hov;
                    }

                    float labelCenterX = drawPosition.X + textSize.X * 0.5f;
                    float nextRowTopY = drawPosition.Y + textSize.Y + (4f * uiScale);
                    float rowGap = 4f * uiScale;

                    CategorizeContents(nd.RawContents, MapTags, MapPlain, out var flags, out var contents);

                    if (Settings.ShowMapBadges)
                        DrawSquares(drawList, flags, labelCenterX, ref nextRowTopY, rowGap, uiScale);

                    DrawSquares(drawList, contents, labelCenterX, ref nextRowTopY, rowGap, uiScale);

                    if (Settings.ShowContentCount && nd.ContentCount > 0)
                        DrawContentDots(drawList, nd.ContentCount, labelCenterX, ref nextRowTopY, rowGap, uiScale);
                }

                // Player-hideout rewards: route to the hideout picked in the window + reward labels.
                if (routeReady)
                    this.AddHideoutRoute(pendingRoutes, accessibleCameFrom, accessibleSet, drawList, playerLocation, uiScale);
                if (!ritualShowAll)
                    this.DrawHideoutLabels(drawList, in panelRect, uiScale);

                // Hover card: which routes pass THROUGH the hovered map (it is on the way, not the target).
                if (hoverCard)
                {
                    foreach (var (rp, tName, col) in routeTargetNames)
                    {
                        for (int k = 0; k < rp.Count - 1; k++)
                            if (rp[k].X == hoverCardNode.GridPosition.X && rp[k].Y == hoverCardNode.GridPosition.Y)
                            {
                                if (!hoverCardVia.Exists(v => v.name == tName))
                                    hoverCardVia.Add((tName, ImGui.ColorConvertU32ToFloat4(col)));
                                break;
                            }
                    }
                }

                PerfMark("frame: e node pass + labels", tPass);
                tStage = Stopwatch.GetTimestamp();

                // ── Deferred route drawing — interleave chevrons per shared edge ──────────
                // Build, per atlas edge, the ordered list of routes that traverse it; each route
                // then draws its chevrons at a distinct phase slot (local index / count) on that
                // edge, so every colour on a shared segment stays visible instead of being
                // overprinted by whichever route happened to draw last.
                if (pendingRoutes.Count > 0)
                {
                    var edgeRoutes = new Dictionary<(StdTuple2D<int>, StdTuple2D<int>), List<int>>();
                    for (int ri = 0; ri < pendingRoutes.Count; ri++)
                    {
                        var p = pendingRoutes[ri].path;
                        for (int i = 1; i < p.Count; i++)
                        {
                            if (!routeCenters.ContainsKey(p[i - 1]) || !routeCenters.ContainsKey(p[i]))
                                continue;
                            var key = EdgeKey(p[i - 1], p[i]);
                            if (!edgeRoutes.TryGetValue(key, out var list))
                                edgeRoutes[key] = list = new List<int>();
                            list.Add(ri);
                        }
                    }
                    for (int ri = 0; ri < pendingRoutes.Count; ri++)
                    {
                        var (p, col, th) = pendingRoutes[ri];
                        DrawNodePath(drawList, p, routeCenters, col, th, uiScale, Settings.RouteArrowSpacing, ri, edgeRoutes);
                    }
                }

                // Off-screen content pointers, after the routes so the pills sit on top of the lines
                // that run under them.
                if (offscreenPointers.Count > 0)
                {
                    drawList.ChannelsSetCurrent(ChannelLabels);
                    DrawOffscreenPointers(drawList, offscreenPointers, uiScale, Settings.OffscreenPointerRange, mousePos);
                }

                // Selected "Head of the King Rewards" chains: ray to each chain's start + highlighted
                // route with per-node reward labels.
                if (wantPlanner)
                    this.DrawPlannerOverlay(drawList, playerLocation, uiScale);

                // "You are here" marker dot (context only — not the route start).
                if (wantRoute && markerFound)
                {
                    drawList.ChannelsSetCurrent(ChannelDots);
                    float r = MathF.Max(3f, uiScale * 4f);
                    drawList.AddCircleFilled(routeAnchor, r, ImGuiHelper.Color(new Vector4(1f, 0.3f, 0.3f, 1f)));
                    drawList.AddCircle(routeAnchor, r, DotOutlineColor, 0, MathF.Max(1f, r * 0.35f));
                }

                drawList.ChannelsMerge();
                PerfMark("frame: f routes + overlays", tStage);
            }
            tStage = Stopwatch.GetTimestamp();

            // Tooltip for the content marker under the cursor — drawn after the FontScaleScope so the
            // text is normal-sized. ImGui tooltip windows render above the background draw list.
            if (hoverContentName != null)
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted(LocalizedName(hoverContentName));
                if (LocalizedDesc(hoverContentName) is { Length: > 0 } desc)
                {
                    ImGui.Separator();
                    ImGui.PushTextWrapPos(ImGui.GetFontSize() * 22f);
                    ImGui.TextUnformatted(desc);
                    ImGui.PopTextWrapPos();
                }
                ImGui.EndTooltip();
            }

            if (hoverCard && hoverContentName == null)
                this.DrawNodeHoverCard(in hoverCardNode, hoverCardName, hoverCardHops, hoverCardRoute, hoverCardRouteColor, hoverCardVia);

            // "Head of the King Rewards" planner window — after the FontScaleScope so its text stays
            // normal-sized regardless of the overlay label scale.
            if (wantPlanner)
                this.DrawPlannerWindow();

            this.DrawHideoutWindow();
            this.DrawFactionPanel();
            PerfMark("frame: g windows", tStage);
        }

        // Rebuild the per-node static-data cache (map id / biome / state / content names). This is
        // the expensive pass (pointer chains + wide-string reads per node), so it runs only on an
        // interval — not every frame. Positions are NOT cached here; they're read live each frame.
        //
        // Adaptive source (avoids the "double read" on upstream GameHelper): upstream's core already
        // reads the whole atlas every refresh into GameUi.AtlasMaps (its own Atlas plugin consumes
        // that). When that list is populated we reuse it — zero pointer-chasing here — so an upstream
        // user running this plugin pays the core read once instead of twice. On our fork the core path
        // is stripped (AtlasMaps absent/empty) and we read the nodes ourselves. Access is via
        // reflection so a single plugin binary loads on both builds (the AtlasMapNode type does not
        // exist on the fork, so a compile-time reference would break loading there).
        // The exact node-eligibility test the game's ritual reach check applies (see the
        // NodeDatRowPtrOffset comment): special-category maps (uniques, towers, hideouts,
        // citadels, league bosses, quest nodes…) can never carry the line. Reading it here
        // (2 reads/node, cache-refresh cadence, ritual toggles only) replaced the maps.json
        // tag heuristic, which missed citadels/bosses and let the planner draw routes whose
        // completion ran through them — routes the game then refused.
        private static bool IsRitualSpecialNode(IntPtr addr)
        {
            if (addr == IntPtr.Zero)
                return true;
            var row = Read<IntPtr>(IntPtr.Add(addr, NodeDatRowPtrOffset));
            return row == IntPtr.Zero
                || Read<int>(IntPtr.Add(row, DatRowSpecialCategoryOffset)) != 0;
        }

        // "Show Ritual mods (on hover)" (ShowRitualPrediction) also owns the committed-node blue
        // mod display (the old standalone Show-Ritual-mods toggle was folded into it); the planner
        // needs the same node data.
        private bool RitualFeaturesOn => Settings.ShowRitualPrediction || Settings.ShowRitualPlanner;

        private void RefreshNodeCache(UiElement atlasUi, int atlasCount)
        {
            // Incremental self-read first: one block read per node is cheaper than consuming the
            // core's GameUi.AtlasMaps (reflection over every node + the reads the core doesn't do —
            // measured 38 ms vs the core list on a 3.7k-node atlas). The core list is used only
            // with the incremental cache off (the previous behaviour).
            long t0 = Stopwatch.GetTimestamp();
            bool shipsScanned = false;
            if (Settings.IncrementalNodeCache)
                shipsScanned = this.RefreshNodeCacheIncremental(atlasUi, atlasCount);
            else if (this.TryRefreshNodeCacheFromCore(atlasCount))
            {
                this.AppendMistNodesMissedByCore(atlasUi, atlasCount);
                perfNodesTotal = nodeCache.Count;
                perfNodesReread = nodeCache.Count;
                nodeEntries.Clear();
            }
            else
                this.RefreshNodeCacheSelf(atlasUi, atlasCount);
            PerfMark("refresh: nodes", t0);
            t0 = Stopwatch.GetTimestamp();
            if (!shipsScanned)
                this.RefreshShipCache(atlasUi, atlasCount);
            PerfMark("refresh: ships", t0);
            nodeCacheStamp++;
        }

        // Merge in the mist-shrouded map nodes (fp 0x442EF3) that upstream core's fp filter drops
        // from AtlasMaps (see AtlasMistNodeFp). Self-read (RefreshNodeCacheSelf) loads every child
        // and doesn't need this. Costs one u32 read per child per cache refresh. De-duped by grid
        // so nothing breaks if a future upstream starts including them itself.
        private void AppendMistNodesMissedByCore(UiElement atlasUi, int atlasCount)
        {
            var seen = new HashSet<StdTuple2D<int>>(nodeCache.Count, GridEq);
            foreach (var nd in nodeCache)
                seen.Add(nd.GridPosition);

            for (int i = 0; i < atlasCount; i++)
            {
                var addr = atlasUi.GetChildAddress(i);
                if (addr == IntPtr.Zero)
                    continue;

                uint f = Read<uint>(IntPtr.Add(addr, NodeFlagsOffset));
                if ((f & ~IsVisibleMask) != (AtlasMistNodeFp & ~IsVisibleMask))
                    continue;

                var node = AtlasNode.Load(addr);
                if (node.GridPosition.X is < -0x8000 or > 0x8000
                    || node.GridPosition.Y is < -0x8000 or > 0x8000
                    || !seen.Add(node.GridPosition))
                    continue;

                var nodeUi = Read<UiElement>(addr);
                var internalId = NormalizeName(node.MapName);
                var mapInfo = GetMapInfo(internalId);
                var modStats = GetNodeModStats(addr);
                var contentTokens = ModStatIds(modStats);
                var badgeIds = GetBadgeContentIds(nodeUi);
                var mapName = ResolveLocalizedName(internalId, mapInfo, EffectiveLanguage);
                nodeCache.Add(new NodeData
                {
                    Address = addr,
                    ChildIndex = i,
                    InternalId = internalId,
                    MapName = mapName,
                    Drawable = !string.IsNullOrWhiteSpace(mapName) && IsPrintableUnicode(mapName),
                    MapInfo = mapInfo,
                    BiomeId = node.BiomeId,
                    State = node.State,
                    RawContents = GetContentName(nodeUi),
                    ContentCount = GetContentCount(nodeUi),
                    ContentTokens = contentTokens,
                    ModStats = modStats,
                    BadgeContentIds = badgeIds,
                    ContentNames = BuildContentNames(contentTokens, badgeIds, internalId, addr),
                    GridPosition = node.GridPosition,
                    Rating = GetMapRating(mapInfo),
                    RitualSpecial = this.RitualFeaturesOn && IsRitualSpecialNode(addr),
                });
            }
        }

        // Scan the atlas children for Uncharted Waters ship buttons. Runs on the node-cache
        // interval and only while the leyline overlay is on (one extra int read per child).
        // A chunk spawns up to 4 edge buttons; all chart the same chunk, so duplicates are
        // fine here — the draw pass keeps one per chunk.
        private void RefreshShipCache(UiElement atlasUi, int atlasCount)
        {
            shipCache.Clear();
            if (!Settings.ShowUnchartedLeylines && !Settings.ShowShipsInFog)
                return;

            for (int i = 0; i < atlasCount; i++)
            {
                var addr = atlasUi.GetChildAddress(i);
                if (addr == IntPtr.Zero)
                    continue;

                // Cheap discriminator first: map nodes keep zeros at the row-index slot, the other
                // button kinds (Breach 0 / Forest 1 / Tower 3) fail the exact Ocean row-index check.
                if (Read<int>(IntPtr.Add(addr, RegionButtonRowIndexOffset)) != RegionButtonOceanRow)
                    continue;
                if (Read<IntPtr>(IntPtr.Add(addr, RegionButtonRowPtrOffset)) == IntPtr.Zero)
                    continue;

                int bx = Read<int>(IntPtr.Add(addr, RegionButtonGridOffset));
                int by = Read<int>(IntPtr.Add(addr, RegionButtonGridOffset + 4));
                if (bx is < -0x80000 or > 0x80000 || by is < -0x80000 or > 0x80000)
                    continue;

                shipCache.Add((addr, bx, by, bx >> 4, by >> 4)); // arithmetic >> floors negatives too
            }
        }

        private void RefreshNodeCacheSelf(UiElement atlasUi, int atlasCount)
        {
            nodeCache.Clear();
            markerCandidates.Clear();
            for (int i = 0; i < atlasCount; i++)
            {
                var addr = atlasUi.GetChildAddress(i);
                if (addr == IntPtr.Zero)
                    continue;

                var nodeUi = Read<UiElement>(addr);

                // The "you are here" marker is a child sharing the node-list container's fp
                // (0x502EF3) rather than the map-node fp (0x542EF3); it has no grid/MapId, so we
                // can't key it by grid — we locate it by screen position (it renders on the
                // player's current map node). Collect visible candidates; the live frame picks one.
                uint f = nodeUi.Flags;
                if ((f & ~IsVisibleMask) == (AtlasCurrentNodeFp & ~IsVisibleMask) && (f & IsVisibleMask) != 0)
                {
                    markerCandidates.Add(addr);
                    // The marker is not a map node (garbage grid / no MapId). Keep it out of
                    // nodeCache so it never pollutes routeCenters and gets picked as the start.
                    continue;
                }

                nodeCache.Add(this.ReadNodeData(addr, i, nodeUi));
            }
            cachedAtlasCount = atlasCount;
            perfNodesTotal = nodeCache.Count;
            perfNodesReread = nodeCache.Count;
            nodeEntries.Clear();   // the incremental cache is stale once the full path ran
        }

        // Full read of one atlas node (every pointer chase): map id/info, state, biome, grid, the
        // rolled mod vector, UI badges, raw badge vector and the ritual category. ~30+ reads.
        private NodeData ReadNodeData(IntPtr addr, int childIndex, UiElement nodeUi)
        {
            var node = AtlasNode.Load(addr);
            var internalId = NormalizeName(node.MapName);
            var mapInfo = GetMapInfo(internalId);
            var modStats = GetNodeModStats(addr);
            var contentTokens = ModStatIds(modStats);
            var container = nodeUi.GetChild(0).GetChild(0);   // node[0][0] = content badges, walked once
            var badgeIds = GetBadgeContentIdsFrom(container);
            var mapName = ResolveLocalizedName(internalId, mapInfo, EffectiveLanguage);
            return new NodeData
            {
                Address = addr,
                ChildIndex = childIndex,
                InternalId = internalId,
                MapName = mapName,
                Drawable = !string.IsNullOrWhiteSpace(mapName) && IsPrintableUnicode(mapName),
                MapInfo = mapInfo,
                BiomeId = node.BiomeId,
                State = node.State,
                RawContents = GetContentNameFrom(container),
                ContentCount = Math.Max(0, container.Length),
                ContentTokens = contentTokens,
                ModStats = modStats,
                BadgeContentIds = badgeIds,
                ContentNames = BuildContentNames(contentTokens, badgeIds, internalId, addr),
                GridPosition = node.GridPosition,
                Rating = GetMapRating(mapInfo),
                RitualSpecial = this.RitualFeaturesOn && IsRitualSpecialNode(addr),
            };
        }

        // ── Incremental node cache ────────────────────────────────────────────────────────────
        // A full read costs ~30+ cross-process reads per node, and a big atlas has 3-4k nodes, so
        // rebuilding everything every CacheRefreshFrames frames is the main cost. Instead each node
        // is read with ONE block read of its own element (the per-node data block B sits inline at
        // node+0x60 — verified live: *(node+0x10)=node+0x28, *(node+0x28+0x20)=node+0x60), and a
        // signature of the fields that change when the node changes (flags incl. the fog/visible
        // bit, status/biome, map row, grid, mod vector, raw badge vector) decides whether the cached
        // NodeData is reused. Always re-read: nodes on screen last frame (their UI badge widgets
        // are built/culled with rendering, which the signature can't see), nodes whose layout isn't
        // the inline one, and a rotating 1/64 slice so anything missed heals within ~64 cycles.
        // Keyed by (element address, grid): child INDEX shifts when fog opens, the pair doesn't.
        private sealed class NodeCacheEntry
        {
            public NodeData Data;
            public ulong Sig;
            public int Seen;
        }

        private readonly Dictionary<(IntPtr, long), NodeCacheEntry> nodeEntries = new();
        private readonly HashSet<IntPtr> nodesOnScreen = new();
        private readonly HashSet<IntPtr> graphNearNodes = new();
        private readonly HashSet<IntPtr> passNearNodes = new();
        private int passScanFrame;
        private int passNearStamp = -1;
        private const int PassFullScanFrames = 15;
        private int graphScanFrame;
        private const int GraphFullScanFrames = 15;
        private readonly List<(IntPtr, long)> nodeEntriesStale = new();
        private IntPtr[] childPtrBuf = System.Array.Empty<IntPtr>();
        private readonly byte[] nodeBlock = new byte[NodeBlockEnd - NodeBlockStart];
        private int nodeCycle;
        private int roundRobinCursor;

        private const int NodeBlockStart = 0x10;
        private const int NodeBlockEnd = 0x3B0;          // covers up to the raw badge vector end (+0x3A8)
        private const int InlineAOffset = 0x10;          // *(node+0x10) == node+0x28 on the inline layout
        private const int InlineBPtrOffset = 0x48;       // *(A+0x20) == *(node+0x48) == node+0x60
        private const int InlineA = 0x28;
        private const int InlineB = 0x60;

        private ulong BlockU64(int nodeOffset) => BitConverter.ToUInt64(nodeBlock, nodeOffset - NodeBlockStart);
        private uint BlockU32(int nodeOffset) => BitConverter.ToUInt32(nodeBlock, nodeOffset - NodeBlockStart);
        private byte BlockU8(int nodeOffset) => nodeBlock[nodeOffset - NodeBlockStart];

        // Returns true when the ship buttons were collected in the same pass (shipCache filled).
        private bool RefreshNodeCacheIncremental(UiElement atlasUi, int atlasCount)
        {
            nodeCycle++;
            nodeCache.Clear();
            markerCandidates.Clear();
            shipCache.Clear();
            bool wantShips = Settings.ShowUnchartedLeylines || Settings.ShowShipsInFog;

            // All child pointers in one read instead of one read per child.
            if (childPtrBuf.Length != atlasCount)
                childPtrBuf = new IntPtr[atlasCount];
            var first = atlasUi.UiElementBase.ChildrensPtr.First;
            EnsureProcessHandle();
            if (first == IntPtr.Zero
                || !ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemoryArray(Handle, first, childPtrBuf))
            {
                this.RefreshNodeCacheSelf(atlasUi, atlasCount);
                return false;
            }

            int slice = Math.Max(32, atlasCount / 64);
            int rrStart = roundRobinCursor;
            int rrEnd = rrStart + slice;
            roundRobinCursor = rrEnd >= atlasCount ? 0 : rrEnd;

            int reread = 0;
            for (int i = 0; i < atlasCount; i++)
            {
                var addr = childPtrBuf[i];
                if (addr == IntPtr.Zero)
                    continue;
                if (!ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemoryArray(
                        Handle, IntPtr.Add(addr, NodeBlockStart), nodeBlock))
                    continue;

                // Uncharted Waters ship button: same test as RefreshShipCache, from the same block.
                // (The child still goes through the node path below, exactly as before.)
                if (wantShips
                    && (int)BlockU32(RegionButtonRowIndexOffset) == RegionButtonOceanRow
                    && BlockU64(RegionButtonRowPtrOffset) != 0)
                {
                    int bx = (int)BlockU32(RegionButtonGridOffset);
                    int by = (int)BlockU32(RegionButtonGridOffset + 4);
                    if (bx is >= -0x80000 and <= 0x80000 && by is >= -0x80000 and <= 0x80000)
                        shipCache.Add((addr, bx, by, bx >> 4, by >> 4));
                }

                // "You are here" marker: same test as the full path (see RefreshNodeCacheSelf).
                uint f = BlockU32(NodeFlagsOffset);
                if ((f & ~IsVisibleMask) == (AtlasCurrentNodeFp & ~IsVisibleMask) && (f & IsVisibleMask) != 0)
                {
                    markerCandidates.Add(addr);
                    continue;
                }

                long a = addr.ToInt64();
                bool inline = (long)BlockU64(InlineAOffset) == a + InlineA
                              && (long)BlockU64(InlineBPtrOffset) == a + InlineB;
                ulong gridRaw = BlockU64(AtlasNode.GridOffset);
                var key = (addr, (long)gridRaw);

                ulong sig = gridRaw;
                sig = sig * 31 + f;
                sig = sig * 31 + BlockU8(InlineB + AtlasNode.StatusByteOffset);
                sig = sig * 31 + BlockU8(InlineB + AtlasNode.BiomeIdOffset);
                sig = sig * 31 + BlockU64(InlineB + AtlasNode.MapRowPtrOffset);
                sig = sig * 31 + BlockU64(ContentVecBeginOffset);
                sig = sig * 31 + BlockU64(ContentVecEndOffset);
                sig = sig * 31 + BlockU64(BadgeVecBeginOffset);
                sig = sig * 31 + BlockU64(BadgeVecEndOffset);

                bool force = !inline || (i >= rrStart && i < rrEnd) || nodesOnScreen.Contains(addr);
                if (!force && nodeEntries.TryGetValue(key, out var hit) && hit.Sig == sig)
                {
                    hit.Data.ChildIndex = i;
                    hit.Seen = nodeCycle;
                    nodeCache.Add(hit.Data);
                    continue;
                }

                var nd = this.ReadNodeData(addr, i, Read<UiElement>(addr));
                reread++;
                if (!nodeEntries.TryGetValue(key, out var entry))
                    nodeEntries[key] = entry = new NodeCacheEntry();
                entry.Data = nd;
                entry.Sig = sig;
                entry.Seen = nodeCycle;
                nodeCache.Add(nd);
            }

            // Drop nodes that left the panel (fog re-layout frees/moves elements).
            nodeEntriesStale.Clear();
            foreach (var kv in nodeEntries)
                if (kv.Value.Seen != nodeCycle)
                    nodeEntriesStale.Add(kv.Key);
            foreach (var k in nodeEntriesStale)
                nodeEntries.Remove(k);

            cachedAtlasCount = atlasCount;
            perfNodesTotal = nodeCache.Count;
            perfNodesReread = reread;
            return true;
        }

        // Drop every cached node (settings that change what a node read produces call this).
        private void InvalidateNodeCache()
        {
            nodeCache.Clear();
            nodeEntries.Clear();
        }

        // ── Perf counters (shown in Settings → Advanced) ──────────────────────────────────────
        private double perfRefreshLastMs, perfRefreshAvgMs, perfRefreshMaxMs, perfDrawAvgMs;
        private int perfNodesTotal, perfNodesReread;
        private long perfMaxWindowStart;

        // ── Map detail window detection ──────────────────────────────────────────────────────
        // Clicking a node opens its window (name, biome, content, Traverse…). It is NOT a fixed
        // panel: the game creates it as a new child of the atlas screen root (GameUi[23] in 1.0 =
        // parent of the node panel's parent) and deletes it on close, and its index varies (a map
        // window landed at [21], a tower window at [20]). Verified live 2026-12-16 on a map
        // (Necropolis) and a tower (Mesa): visible, flags 0x542EF2, exactly 3 children (frame,
        // content, close button). The persistent same-width siblings (node hover previews) are
        // hidden and carry other flags. ~20 small reads per frame.
        private const uint MapWindowFp = 0x542EF2;
        private const int MapWindowChildCount = 3;
        private IntPtr[] atlasRootChildBuf = new IntPtr[32];

        // Screen rects of the game's atlas popups shown this frame (node hover preview and the
        // map window): node labels/badges that would land on them are not drawn. The hover
        // preview is a PERSISTENT root child that is only shown/hidden (live 2026-12-16: flags
        // 0x542EF3 while shown, 2 children, child[1] = 27 content rows); the map window matches too.
        // Discriminator = a visible root child whose child[1] holds >= PopupMinRows rows (the
        // small 0x542EF3 buttons there have 2).
        private readonly List<RectangleF> popupRects = new();
        private const int PopupMinRows = 16;

        // Fills popupRects; returns true when a map detail window is open.
        private bool ScanAtlasPopups(in UiElement atlasUi)
        {
            popupRects.Clear();
            bool mapWindow = false;
            if (!this.ReadAtlasRootChildren(in atlasUi))
                return false;
            foreach (var child in atlasRootChildBuf)
            {
                if (child == IntPtr.Zero)
                    continue;
                uint f = Read<uint>(IntPtr.Add(child, NodeFlagsOffset));
                if ((f & IsVisibleMask) == 0)
                    continue;
                var ub = Read<UiElementBaseOffset>(child);
                var el = new UiElement { UiElementBase = ub };
                int n = el.Length;
                bool isMapWindow = f == MapWindowFp && n == MapWindowChildCount;
                bool isPopup = isMapWindow
                    || (n is 2 or 3 && Read<UiElement>(el.GetChildAddress(1)).Length >= PopupMinRows);
                if (!isPopup)
                    continue;
                mapWindow |= isMapWindow;
                var sc = ComputeScalePair(in ub);
                var tl = GetFinalTopLeft(in ub);
                popupRects.Add(new RectangleF(tl.X, tl.Y, ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y));
            }
            return mapWindow;
        }

        private bool IsUnderPopup(in RectangleF r)
        {
            foreach (var p in popupRects)
                if (p.IntersectsWith(r))
                    return true;
            return false;
        }

        private bool ReadAtlasRootChildren(in UiElement atlasUi)
        {
            var nodeParent = atlasUi.UiElementBase.ParentPtr;          // GameUi[23][0]
            if (nodeParent == IntPtr.Zero)
                return false;
            var root = Read<UiElementBaseOffset>(Read<UiElementBaseOffset>(nodeParent).ParentPtr);  // GameUi[23]
            var vec = root.ChildrensPtr;
            long bytes = vec.Last.ToInt64() - vec.First.ToInt64();
            if (vec.First == IntPtr.Zero || bytes <= 0 || bytes % IntPtr.Size != 0)
                return false;
            int count = (int)(bytes / IntPtr.Size);
            if (count > 256)
                return false;
            if (atlasRootChildBuf.Length != count)
                atlasRootChildBuf = new IntPtr[count];
            EnsureProcessHandle();
            return ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemoryArray(Handle, vec.First, atlasRootChildBuf);
        }

        // Per-phase timings (EMA), listed under Performance in the settings.
        private readonly SortedDictionary<string, double> perfPhases = new(StringComparer.Ordinal);

        private void PerfMark(string phase, long startTimestamp)
        {
            double ms = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            perfPhases[phase] = perfPhases.TryGetValue(phase, out var avg) && avg > 0 ? avg * 0.9 + ms * 0.1 : ms;
        }

        private void RecordRefreshTime(double ms)
        {
            perfRefreshLastMs = ms;
            perfRefreshAvgMs = perfRefreshAvgMs <= 0 ? ms : perfRefreshAvgMs * 0.9 + ms * 0.1;
            long now = Environment.TickCount64;
            if (now - perfMaxWindowStart > 10_000)
            {
                perfMaxWindowStart = now;
                perfRefreshMaxMs = ms;
            }
            else if (ms > perfRefreshMaxMs)
                perfRefreshMaxMs = ms;
        }

        // ── Adaptive consumer of upstream core's GameUi.AtlasMaps (see RefreshNodeCache) ─────────
        private static bool coreAtlasProbed;
        private static bool coreNodePropsResolved;
        private static PropertyInfo coreAtlasMapsProp;     // GameUi.AtlasMaps
        private static PropertyInfo coreAtlasMarkersProp;  // GameUi.AtlasMarkers
        private static PropertyInfo nIndex, nAddress, nMapId, nGrid, nBiome, nState, nTokens, nBadgeIds, nBadgeCount;
        private static PropertyInfo markerAddress;

        // True only when upstream's core actually supplied nodes (then we skip our own read).
        // Property absent (our fork) or momentarily empty (atlas-open transition) → false → self-read.
        private bool TryRefreshNodeCacheFromCore(int atlasCount)
        {
            try
            {
                var gameUi = Core.States.InGameStateObject.GameUi;
                if (gameUi == null)
                    return false;

                if (!coreAtlasProbed)
                {
                    var t = gameUi.GetType();
                    coreAtlasMapsProp = t.GetProperty("AtlasMaps");
                    coreAtlasMarkersProp = t.GetProperty("AtlasMarkers");
                    coreAtlasProbed = true;
                }

                if (coreAtlasMapsProp == null)
                    return false; // fork build: no core atlas source → read the nodes ourselves

                if (coreAtlasMapsProp.GetValue(gameUi) is not IEnumerable maps)
                    return false;

                var newCache = new List<NodeData>(atlasCount);
                foreach (var map in maps)
                {
                    if (map == null)
                        continue;
                    if (!coreNodePropsResolved)
                        ResolveCoreNodeProps(map.GetType());

                    var internalId = NormalizeName((string)(nMapId.GetValue(map) ?? string.Empty));
                    var mapInfo = GetMapInfo(internalId);
                    var modStats = DecodeCoreModStats(ToUintArray(nTokens?.GetValue(map)));
                    var badgeIds = ToUintArray(nBadgeIds?.GetValue(map));
                    var mapName = ResolveLocalizedName(internalId, mapInfo, EffectiveLanguage);
                    var nodeAddr = (IntPtr)(nAddress.GetValue(map) ?? IntPtr.Zero);
                    newCache.Add(new NodeData
                    {
                        Address = nodeAddr,
                        ChildIndex = (int)(nIndex.GetValue(map) ?? 0),
                        InternalId = internalId,
                        MapName = mapName,
                        Drawable = !string.IsNullOrWhiteSpace(mapName) && IsPrintableUnicode(mapName),
                        MapInfo = mapInfo,
                        BiomeId = (byte)(nBiome.GetValue(map) ?? (byte)0),
                        State = ConvertCoreState(nState?.GetValue(map)),
                        RawContents = new List<string>(),
                        ContentCount = (int)(nBadgeCount?.GetValue(map) ?? 0),
                        ContentTokens = ModStatIds(modStats),
                        ModStats = modStats,
                        BadgeContentIds = badgeIds,
                        ContentNames = BuildContentNames(ModStatIds(modStats), badgeIds, internalId, nodeAddr),
                        GridPosition = (StdTuple2D<int>)(nGrid.GetValue(map) ?? default(StdTuple2D<int>)),
                        Rating = GetMapRating(mapInfo),
                        RitualSpecial = this.RitualFeaturesOn && IsRitualSpecialNode(nodeAddr),
                    });
                }

                if (newCache.Count == 0)
                    return false; // present but empty (transition) → self-read this cycle

                nodeCache.Clear();
                nodeCache.AddRange(newCache);
                this.CollectCoreMarkers(gameUi);
                cachedAtlasCount = atlasCount;
                return true;
            }
            catch
            {
                // Any reflection / shape mismatch → safe fallback to the self-read path.
                return false;
            }
        }

        private static void ResolveCoreNodeProps(Type t)
        {
            nIndex = t.GetProperty("Index");
            nAddress = t.GetProperty("Address");
            nMapId = t.GetProperty("MapId");
            nGrid = t.GetProperty("GridPosition");
            nBiome = t.GetProperty("BiomeId");
            nState = t.GetProperty("State");
            nTokens = t.GetProperty("ContentTokens");
            nBadgeIds = t.GetProperty("BadgeContentIds");
            nBadgeCount = t.GetProperty("BadgeCount");
            coreNodePropsResolved = nIndex != null && nAddress != null && nMapId != null
                && nGrid != null && nBiome != null;
        }

        private void CollectCoreMarkers(object gameUi)
        {
            markerCandidates.Clear();
            if (coreAtlasMarkersProp?.GetValue(gameUi) is not IEnumerable markers)
                return;
            foreach (var m in markers)
            {
                if (m == null)
                    continue;
                markerAddress ??= m.GetType().GetProperty("Address");
                if (markerAddress?.GetValue(m) is IntPtr addr && addr != IntPtr.Zero)
                    markerCandidates.Add(addr);
            }
        }

        private static uint[] ToUintArray(object listObj)
        {
            if (listObj is not IEnumerable e)
                return Array.Empty<uint>();
            var list = new List<uint>();
            foreach (var v in e)
                list.Add(Convert.ToUInt32(v));
            return list.ToArray();
        }

        private static AtlasNodeState ConvertCoreState(object stateObj) => stateObj?.ToString() switch
        {
            "CompletedBase" => AtlasNodeState.CompletedBase,
            "AccessibleNow" => AtlasNodeState.AccessibleNow,
            "Failed" => AtlasNodeState.Failed,
            _ => AtlasNodeState.None,
        };

        #region Routing helpers

        // Adjacency graph of the revealed atlas, built from the panel's connection (edge) list at
        // panel+0x5A8. Keyed by grid position; undirected. Source/Target are grid coords that match
        // each node's grid (node+0x320).
        // StdTuple2D<int> has no Equals/GetHashCode of its own, so the default comparer boxes on
        // every lookup. Grid-keyed collections use this one instead (same bitwise equality).
        private sealed class GridComparer : IEqualityComparer<StdTuple2D<int>>
        {
            public bool Equals(StdTuple2D<int> a, StdTuple2D<int> b) => a.X == b.X && a.Y == b.Y;
            public int GetHashCode(StdTuple2D<int> g) => unchecked((g.X * 397) ^ g.Y);
        }

        private static readonly GridComparer GridEq = new();

        // The edge graph only changes when the atlas does, so it is rebuilt once per node-cache
        // refresh (nodeCacheStamp) instead of every frame by each feature that needs it.
        private Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> connGraphCache;
        private int connGraphStamp = -1;
        private IntPtr connGraphPanel;

        private Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> GetConnectionGraph(IntPtr atlasPanelAddr)
        {
            if (connGraphCache == null || connGraphStamp != nodeCacheStamp || connGraphPanel != atlasPanelAddr)
            {
                connGraphCache = BuildConnectionGraph(atlasPanelAddr);
                connGraphStamp = nodeCacheStamp;
                connGraphPanel = atlasPanelAddr;
            }
            return connGraphCache;
        }

        private static Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> BuildConnectionGraph(IntPtr atlasPanelAddr)
        {
            var graph = new Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>>(GridEq);
            if (atlasPanelAddr == IntPtr.Zero)
                return graph;

            var vec = Read<StdVector>(atlasPanelAddr + AtlasConnectionsVectorOffset);
            if (!TryVectorCount<AtlasConnectionEdge>(vec, out int count))
                return graph;

            // One read for the whole edge list (thousands of edges on a big atlas) instead of one
            // cross-process read per edge.
            var edges = new AtlasConnectionEdge[count];
            EnsureProcessHandle();
            if (!ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemoryArray(Handle, vec.First, edges))
                return graph;

            for (int i = 0; i < count; i++)
            {
                var e = edges[i];
                if (e.Source.Equals(e.Target))
                    continue;
                AddEdge(graph, e.Source, e.Target);
                AddEdge(graph, e.Target, e.Source);
            }

            return graph;
        }

        private static void AddEdge(
            Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> graph,
            StdTuple2D<int> a,
            StdTuple2D<int> b)
        {
            if (!graph.TryGetValue(a, out var list))
            {
                list = new List<StdTuple2D<int>>(4);
                graph[a] = list;
            }

            foreach (var x in list)
                if (x.X == b.X && x.Y == b.Y)
                    return;
            list.Add(b);
        }

        // Keep only one direction of an undirected edge (a precedes b), so the connection graph
        // draws each line once instead of twice.
        private static bool IsCanonicalEdge(StdTuple2D<int> a, StdTuple2D<int> b)
            => a.X < b.X || (a.X == b.X && a.Y <= b.Y);

        // Multi-source BFS over the undirected graph seeded from every accessible (frontier) node,
        // skipping blocked (failed) nodes. Returns a cameFrom tree pointing back toward the nearest
        // source — reconstruct any target's path with PathFromAccessible. Sources have no cameFrom.
        private static Dictionary<StdTuple2D<int>, StdTuple2D<int>> MultiSourceBfs(
            Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> graph,
            HashSet<StdTuple2D<int>> sources,
            HashSet<StdTuple2D<int>> blocked)
        {
            var cameFrom = new Dictionary<StdTuple2D<int>, StdTuple2D<int>>(GridEq);
            var visited = new HashSet<StdTuple2D<int>>(GridEq);
            var queue = new Queue<StdTuple2D<int>>();

            foreach (var s in sources)
                if (graph.ContainsKey(s) && !blocked.Contains(s) && visited.Add(s))
                    queue.Enqueue(s);

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                foreach (var nb in graph[cur])
                {
                    if (blocked.Contains(nb) || !visited.Add(nb))
                        continue;
                    cameFrom[nb] = cur;
                    queue.Enqueue(nb);
                }
            }

            return cameFrom;
        }

        // Reconstruct the shortest path accessible-source → target from a MultiSourceBfs tree.
        // Returns source..target inclusive (target alone if it's already accessible), or null if
        // the target wasn't reached.
        // Map card shown while the cursor is over a compact label: name, reachability · biome,
        // rating, and the content on this map (icon + localized name). Drawn as an ImGui tooltip
        // (normal font size, above the overlay draw list), bordered in the biome colour.
        private static readonly List<(string name, Vector4 color)> HoverViaScratch = new();
        private static readonly List<(List<StdTuple2D<int>> path, string name, uint color)> RouteNamesScratch = new();

        private void DrawNodeHoverCard(in NodeData nd, string mapName, int hops, string route, Vector4 routeColor,
            List<(string name, Vector4 color)> via)
        {
            bool haveBiome = Biomes.TryGetValue(nd.BiomeId, out var biome);
            var accent = haveBiome ? biome.BdColor : new Vector4(0.6f, 0.6f, 0.6f, 1f);
            accent.W = 1f;

            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 8f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 2f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12f, 9f));
            ImGui.PushStyleColor(ImGuiCol.Border, accent);
            ImGui.PushStyleColor(ImGuiCol.PopupBg, new Vector4(0.07f, 0.08f, 0.09f, 0.96f));
            ImGui.BeginTooltip();

            ImGui.SetWindowFontScale(1.2f);
            ImGui.TextUnformatted(mapName);
            ImGui.SetWindowFontScale(1f);

            var grey = new Vector4(0.72f, 0.72f, 0.72f, 1f);
            string status = nd.State == AtlasNodeState.CompletedBase ? this.L("atlas.card.completed", "Completed")
                : nd.State == AtlasNodeState.AccessibleNow ? this.L("atlas.card.runnable", "Runnable now")
                : nd.State == AtlasNodeState.Failed ? this.L("atlas.card.failed", "Failed")
                : hops > 0 ? string.Format(CultureInfo.InvariantCulture, this.L("atlas.card.hops", "{0} hops away"), hops)
                : this.L("atlas.card.unreachable", "Not reachable yet");
            var statusColor = nd.State == AtlasNodeState.AccessibleNow ? new Vector4(0.45f, 1f, 0.5f, 1f) : grey;
            ImGui.TextColored(statusColor, status);
            if (haveBiome && !string.IsNullOrEmpty(biome.Label))
            {
                ImGui.SameLine(0f, 0f);
                ImGui.TextColored(grey, " · ");
                ImGui.SameLine(0f, 0f);
                ImGui.TextColored(accent, biome.Label);
            }
            if (Settings.ShowMapRating && nd.Rating >= 0)
            {
                var rc = RatingColor(nd.Rating);
                rc.W = 1f;
                ImGui.TextColored(grey, this.L("atlas.card.rating", "Rating") + ": ");
                ImGui.SameLine(0f, 0f);
                ImGui.TextColored(rc, nd.Rating.ToString(CultureInfo.InvariantCulture));
            }

            // Why the route leads here: the Target entry (and its group) that matched this map.
            if (route != null)
            {
                routeColor.W = 1f;
                ImGui.TextColored(grey, this.L("atlas.card.route", "Route") + ": ");
                ImGui.SameLine(0f, 0f);
                ImGui.TextColored(routeColor, route);
            }

            // On the way: routes to other targets that pass through this map.
            foreach (var (vName, vCol) in via)
            {
                var vc = vCol;
                vc.W = 1f;
                ImGui.TextColored(grey, this.L("atlas.card.route_via", "On the route to") + ": ");
                ImGui.SameLine(0f, 0f);
                ImGui.TextColored(vc, vName);
            }

            float lineH = ImGui.GetTextLineHeight();
            var dl = ImGui.GetWindowDrawList();
            var header = new Vector4(0.55f, 0.55f, 0.55f, 1f);

            // Content: real names only — unresolved tokens ("33B2", "#1234") are the map's rolled
            // modifiers, shown decoded in the section below.
            bool anyContent = false;
            if (nd.ContentNames is { Length: > 0 })
                foreach (var cn in nd.ContentNames)
                    if (IsPickableContent(cn)) { anyContent = true; break; }
            if (anyContent)
            {
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();
                ImGui.SetWindowFontScale(0.85f);
                ImGui.TextColored(header, this.L("atlas.card.on_this_map", "ON THIS MAP"));
                ImGui.SetWindowFontScale(1f);

                foreach (var cn in nd.ContentNames)
                {
                    if (!IsPickableContent(cn))
                        continue;
                    var p = ImGui.GetCursorScreenPos();
                    if (NameToIcon.TryGetValue(cn, out var basename)
                        && TryGetIcon(DllDirectory, basename, out var ip, out var iw, out var ih) && iw > 0 && ih > 0)
                    {
                        float w = lineH * iw / ih;
                        dl.AddImageRounded(ip, p, p + new Vector2(w, lineH), Vector2.Zero, Vector2.One,
                            0xFFFFFFFFu, MathF.Min(w, lineH) * 0.3f);
                        ImGui.Dummy(new Vector2(MathF.Max(w, lineH), lineH));
                    }
                    else
                    {
                        ImGui.Dummy(new Vector2(lineH, lineH));
                    }
                    ImGui.SameLine(0f, 6f);
                    if (RouteColorFor(null, cn) is { } rc2)
                        ImGui.TextColored(rc2, LocalizedName(cn));
                    else
                        ImGui.TextUnformatted(LocalizedName(cn));
                }
            }

            // Rolled map modifiers known to the catalog (Expedition pool). A modifier that an enabled
            // Target entry routes to is drawn in that entry's line colour with a dot — that's WHY the
            // route leads here; the rest are grey.
            if (nd.ModStats is { Length: > 0 })
            {
                bool headerDone = false;
                foreach (var (stat, value) in nd.ModStats)
                {
                    if (!ExpeditionModsById.TryGetValue(stat, out var mod))
                        continue;
                    if (!headerDone)
                    {
                        ImGui.Spacing();
                        ImGui.Separator();
                        ImGui.Spacing();
                        ImGui.SetWindowFontScale(0.85f);
                        ImGui.TextColored(header, this.L("atlas.card.map_mods", "MAP MODIFIERS"));
                        ImGui.SetWindowFontScale(1f);
                        headerDone = true;
                    }

                    string label = this.L("atlas.expmod." + mod.Stat, mod.Name);
                    string vs = value.ToString(CultureInfo.InvariantCulture);
                    label = label.Contains('X') ? ReplaceStandaloneX(label, vs) : label + " (" + vs + ")";

                    var p = ImGui.GetCursorScreenPos();
                    var col = RouteColorFor(StatMatchPrefix + mod.Stat, null);
                    if (col is { } c)
                        dl.AddCircleFilled(p + new Vector2(lineH * 0.5f, lineH * 0.5f), lineH * 0.28f, ImGuiHelper.Color(c));
                    ImGui.Dummy(new Vector2(lineH, lineH));
                    ImGui.SameLine(0f, 6f);
                    ImGui.TextColored(col ?? grey, label);
                }
            }

            ImGui.EndTooltip();
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(3);
        }

        // Line colour of the enabled Target entry (in a group with paths on) that routes to this
        // matcher ("stat:…") or content name; null when nothing enabled targets it.
        private Vector4? RouteColorFor(string match, string contentName)
        {
            foreach (var g in Settings.ContentGroups)
            {
                if (!g.DrawPaths)
                    continue;
                foreach (var e in g.Contents)
                {
                    if (!e.DrawPath)
                        continue;
                    if (match != null && string.Equals(e.Match, match, StringComparison.OrdinalIgnoreCase))
                        return e.LineColor;
                    if (contentName != null && string.IsNullOrEmpty(e.Match)
                        && string.Equals(e.ContentName, contentName, StringComparison.OrdinalIgnoreCase))
                        return e.LineColor;
                }
            }
            return null;
        }

        // "Remnants have X+ Slots" + 3 → "Remnants have 3+ Slots" (only a standalone X is replaced).
        private static string ReplaceStandaloneX(string s, string value)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] != 'X')
                    continue;
                bool leftOk = i == 0 || !char.IsLetter(s[i - 1]);
                bool rightOk = i == s.Length - 1 || !char.IsLetter(s[i + 1]);
                if (leftOk && rightOk)
                    return s[..i] + value + s[(i + 1)..];
            }
            return s + " (" + value + ")";
        }

        // Is any Expedition map modifier selected (group paths on + an enabled entry)?
        private bool ExpeditionModSelected()
        {
            foreach (var g in Settings.ContentGroups)
                if (string.Equals(g.Key, ExpeditionModsGroupKey, StringComparison.OrdinalIgnoreCase))
                    return g.DrawPaths && g.Contents.Exists(e => e.DrawPath);
            return false;
        }

        // The sea biome's id (biome.json label "Ocean"); -1 when absent.
        private static int OceanBiomeId()
        {
            foreach (var (id, b) in Biomes)
                if (string.Equals(b.Label, "Ocean", StringComparison.OrdinalIgnoreCase))
                    return id;
            return -1;
        }

        // Hop count of PathFromAccessible without building the list (per-label hot path).
        // 0 = the target is itself accessible, -1 = no route.
        private static int HopsFromAccessible(
            StdTuple2D<int> target,
            Dictionary<StdTuple2D<int>, StdTuple2D<int>> cameFrom,
            HashSet<StdTuple2D<int>> sources)
        {
            if (sources.Contains(target))
                return 0;
            if (!cameFrom.ContainsKey(target))
                return -1;
            int hops = 0;
            var cur = target;
            while (cameFrom.TryGetValue(cur, out var prev) && hops < 10000)
            {
                cur = prev;
                hops++;
            }
            return hops;
        }

        // Inline (in-label) content icons of the label being drawn: texture, width, English key.
        private static readonly List<(IntPtr ptr, float w, string key)> InlineIconScratch = new();

        private static List<StdTuple2D<int>> PathFromAccessible(
            StdTuple2D<int> target,
            Dictionary<StdTuple2D<int>, StdTuple2D<int>> cameFrom,
            HashSet<StdTuple2D<int>> sources)
        {
            if (sources.Contains(target))
                return new List<StdTuple2D<int>> { target };
            if (!cameFrom.ContainsKey(target))
                return null;

            var path = new List<StdTuple2D<int>> { target };
            var cur = target;
            while (cameFrom.TryGetValue(cur, out var prev))
            {
                cur = prev;
                path.Add(cur);
            }
            path.Reverse();
            return path;
        }

        // Draw a node path (accessible source → target) as a thin guide line plus evenly-spaced
        // directional chevrons (filled triangles) pointing toward the target. The chevrons make the
        // route direction obvious and — because routes sharing an edge interleave their chevrons by
        // distinct phase slots — keep ALL of them visible where they overlap (a solid line would just
        // blend, and equal-phase opaque triangles would overprint). Off-screen path nodes break the
        // path into visible segments. `edgeRoutes` maps each shared edge to the ordered list of route
        // indices traversing it; this route's slot on an edge picks its chevron phase there.
        private static void DrawNodePath(
            ImDrawListPtr drawList,
            List<StdTuple2D<int>> path,
            Dictionary<StdTuple2D<int>, Vector2> centers,
            uint color,
            float thickness,
            float uiScale,
            float spacingMul,
            int routeIndex,
            Dictionary<(StdTuple2D<int>, StdTuple2D<int>), List<int>> edgeRoutes)
        {
            float chevron = MathF.Max(7f * uiScale, thickness * 2.2f); // triangle length along the path
            float spacing = chevron * MathF.Max(1.5f, spacingMul);     // distance between chevrons
            float guide = MathF.Max(1f, thickness * 0.5f);             // faint connecting line under them

            drawList.ChannelsSetCurrent(ChannelLines);
            Vector2? prev = null;
            StdTuple2D<int> prevG = default;
            foreach (var g in path)
            {
                if (!centers.TryGetValue(g, out var c))
                {
                    prev = null;
                    continue;
                }

                if (prev.HasValue)
                {
                    drawList.AddLine(prev.Value, c, color, guide);

                    // This route's phase among all routes sharing this edge: chevrons sit at
                    // (local + 0.5)/count of the spacing, so colours interleave evenly and never
                    // land on identical spots. Carry is reset per segment (kept phase-correct).
                    float phaseFrac = 0.5f;
                    if (edgeRoutes != null && edgeRoutes.TryGetValue(EdgeKey(prevG, g), out var sharers) && sharers.Count > 0)
                    {
                        int local = sharers.IndexOf(routeIndex);
                        if (local < 0)
                            local = 0;
                        phaseFrac = (local + 0.5f) / sharers.Count;
                    }
                    float carry = spacing * phaseFrac;
                    DrawChevrons(drawList, prev.Value, c, color, chevron, spacing, ref carry);
                }
                prev = c;
                prevG = g;
            }

            drawList.ChannelsSetCurrent(ChannelDots);
            foreach (var g in path)
                if (centers.TryGetValue(g, out var c))
                    drawList.AddCircleFilled(c, MathF.Max(2f, thickness * 0.9f), color);
        }

        // Direction-independent key for an atlas edge, so a segment shared by two routes hashes to the
        // same bucket regardless of which way each route walks it.
        private static (StdTuple2D<int>, StdTuple2D<int>) EdgeKey(StdTuple2D<int> a, StdTuple2D<int> b)
        {
            bool aFirst = a.X < b.X || (a.X == b.X && a.Y <= b.Y);
            return aFirst ? (a, b) : (b, a);
        }

        // Lay filled arrowhead triangles along a→b at `spacing` intervals, each `size` long, pointing
        // toward b. `carry` holds the leftover distance into the next segment so chevron spacing stays
        // even across an entire multi-segment path.
        private static void DrawChevrons(ImDrawListPtr drawList, Vector2 a, Vector2 b, uint color,
            float size, float spacing, ref float carry)
        {
            var d = b - a;
            float len = d.Length();
            if (len < 1e-3f)
                return;

            var dir = d / len;
            var perp = new Vector2(-dir.Y, dir.X);
            float half = size * 0.5f;

            float t = carry;
            while (t < len)
            {
                var p = a + dir * t;
                var tip = p + dir * half;
                var baseMid = p - dir * half;
                drawList.AddTriangleFilled(tip, baseMid + perp * half, baseMid - perp * half, color);
                t += spacing;
            }
            carry = t - len;
        }

#endregion

        // ── Uncharted Waters leylines: the connection graph of the HOVERED ship's reveal ────
        // Every uncharted sea chunk carries ship buttons, so lighting all of them at once melts
        // into one giant mesh over the whole fog (adjacent uncharted chunks touch). Instead the
        // overlay follows the game's own UX: hover a ship (its tooltip opens) → highlight the
        // nodes of THAT ship's 16x16 chunk — exactly what a logbook used there reveals (their
        // map identities are already assigned client-side). Drawn as the atlas connection edges
        // between those nodes — same edges as "Show node connections" (panel+0x5A8 graph), just
        // thicker — plus a dot per node so chunk nodes without an in-chunk edge still show up.
        // Positions are read live (the atlas scrolls by moving the widgets).
        private void DrawUnchartedLeylines(ImDrawListPtr drawList, in RectangleF panelRect, float uiScale,
            Vector2 mousePos, Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> graph)
        {
            // The ship under the cursor picks the highlighted chunk (4 edge buttons share one
            // chunk, so whichever is hovered yields the same reveal set).
            (int X, int Y) chunk = default;
            bool hovered = false;
            foreach (var (addr, _, _, cx, cy) in shipCache)
            {
                var ub = ReadBaseCached(addr);
                // A culled button's own position is stale — only game-rendered ships are
                // hit-testable here. Fog ships are covered by the fogShipIcons pass below.
                if ((ub.Flags & IsVisibleMask) == 0)
                    continue;
                var sc = ComputeScalePair(in ub);
                var tl = GetLeafTopLeft(in ub);
                var sz = new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y);
                if (mousePos.X >= tl.X && mousePos.X <= tl.X + sz.X
                    && mousePos.Y >= tl.Y && mousePos.Y <= tl.Y + sz.Y)
                {
                    chunk = (cx, cy);
                    hovered = true;
                    break;
                }
            }

            // Our fog-ship icons (drawn this frame by DrawFogShips) hit-test by their rect.
            if (!hovered)
            {
                foreach (var (iconChunk, center, half) in fogShipIcons)
                {
                    if (mousePos.X >= center.X - half && mousePos.X <= center.X + half
                        && mousePos.Y >= center.Y - half && mousePos.Y <= center.Y + half)
                    {
                        chunk = iconChunk;
                        hovered = true;
                        break;
                    }
                }
            }
            if (!hovered)
                return;

            // Live screen centers of the hovered chunk's nodes.
            var centers = new Dictionary<StdTuple2D<int>, Vector2>(GridEq);
            foreach (var nd in nodeCache)
            {
                if ((nd.GridPosition.X >> 4, nd.GridPosition.Y >> 4) != chunk)
                    continue;
                var ub = ReadBaseCached(nd.Address);
                var sc = ComputeScalePair(in ub);
                var tl = GetLeafTopLeft(in ub);
                var center = tl + new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y) * 0.5f;
                if (panelRect.Contains(center.X, center.Y))
                    centers[nd.GridPosition] = center;
            }
            if (centers.Count == 0)
                return;

            drawList.ChannelsSetCurrent(ChannelGrid);
            uint col = ImGuiHelper.Color(Settings.UnchartedLeylineColor);
            float th = MathF.Max(1f, uiScale * Settings.UnchartedLeylineThickness);
            foreach (var kv in centers)
            {
                drawList.AddCircleFilled(kv.Value, MathF.Max(2f, th * 0.9f), col);
                if (!graph.TryGetValue(kv.Key, out var neighbors))
                    continue;
                foreach (var nb in neighbors)
                {
                    // AddEdge stores both directions; draw each undirected edge once. Both ends
                    // are in `centers` = the hovered chunk only — no bleed into neighbours.
                    if (!IsCanonicalEdge(kv.Key, nb))
                        continue;
                    if (centers.TryGetValue(nb, out var cb))
                        drawList.AddLine(kv.Value, cb, col, th);
                }
            }
        }

        // ── Fog ships: mark uncharted-water spots the game isn't rendering yet ──────────────
        // Ship buttons exist for every streamed uncharted chunk, but the game only renders the
        // ones near explored water; the rest sit with IsVisible clear AND a stale position (a
        // culled button's own coordinates can't be trusted — that's why the icon is anchored
        // differently). Anchor: a button's grid coords equal the grid of the chunk node it
        // snapped to (createRegionActionButton min-dist snap), and fog NODES do keep live
        // positions — so the icon is drawn at that node's center. One icon per chunk; chunks
        // that already show a game-rendered ship are skipped. Icon = icons\UnchartedShip.png
        // (the game's QuickUseItemIconLogbook asset); fallback ring marker when absent.
        // Also records this frame's icon rects (fogShipIcons) for the leyline hover.
        private void DrawFogShips(ImDrawListPtr drawList, in RectangleF panelRect, float uiScale)
        {
            fogShipIcons.Clear();

            // Split chunks into "game already shows a ship" vs "wanted": for the latter keep
            // one button grid per chunk — the icon anchor.
            var chunkVisible = new HashSet<(int X, int Y)>();
            var wanted = new Dictionary<(int X, int Y), StdTuple2D<int>>();
            foreach (var (addr, gx, gy, cx, cy) in shipCache)
            {
                if ((Read<uint>(IntPtr.Add(addr, NodeFlagsOffset)) & IsVisibleMask) != 0)
                    chunkVisible.Add((cx, cy));
                else if (!wanted.ContainsKey((cx, cy)))
                    wanted[(cx, cy)] = new StdTuple2D<int> { X = gx, Y = gy };
            }
            foreach (var key in chunkVisible)
                wanted.Remove(key);
            if (wanted.Count == 0)
                return;

            // Resolve each anchor grid to its node and read the node's LIVE screen center.
            var iconPos = new Dictionary<(int X, int Y), Vector2>();
            foreach (var nd in nodeCache)
            {
                var chunk = (nd.GridPosition.X >> 4, nd.GridPosition.Y >> 4);
                if (!wanted.TryGetValue(chunk, out var anchor) || iconPos.ContainsKey(chunk))
                    continue;
                if (nd.GridPosition.X != anchor.X || nd.GridPosition.Y != anchor.Y)
                    continue;
                var ub = ReadBaseCached(nd.Address);
                var sc = ComputeScalePair(in ub);
                var tl = GetLeafTopLeft(in ub);
                var center = tl + new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y) * 0.5f;
                if (panelRect.Contains(center.X, center.Y))
                    iconPos[chunk] = center;
            }
            if (iconPos.Count == 0)
                return;

            drawList.ChannelsSetCurrent(ChannelLabels);
            float h = MathF.Max(8f, Settings.ShipIconSize * uiScale);
            bool haveIcon = TryGetIcon(DllDirectory, FogShipIconName, out var ptr, out var iw, out var ih)
                && ptr != IntPtr.Zero && iw > 0 && ih > 0;
            foreach (var kv in iconPos)
            {
                var c = kv.Value;
                if (haveIcon)
                {
                    float w = h * iw / ih;
                    drawList.AddImage(ptr, c - new Vector2(w, h) * 0.5f, c + new Vector2(w, h) * 0.5f);
                }
                else
                {
                    // fallback marker until icons\UnchartedShip.png is provided
                    float r = h * 0.35f;
                    drawList.AddCircleFilled(c, r, ImGuiHelper.Color(new Vector4(0.04f, 0.08f, 0.12f, 0.9f)));
                    drawList.AddCircle(c, r, ImGuiHelper.Color(Settings.UnchartedLeylineColor), 0, MathF.Max(1.5f, r * 0.25f));
                }
                fogShipIcons.Add((kv.Key, c, h * 0.5f));
            }
        }

        private void LoadBiomeMap()
        {
            var path = Path.Join(DllDirectory, "json", "biome.json");
            if (!File.Exists(path))
                return;

            var json = File.ReadAllText(path);
            var contents = JsonConvert.DeserializeObject<Dictionary<string, BiomeInfo>>(json);

            Biomes.Clear();

            if (contents is null)
                return;

            foreach (var content in contents)
            {
                if (byte.TryParse(content.Key, out var id))
                    Biomes[id] = content.Value;
            }

            ApplyBiomeOverrides();
        }

        private void LoadContentMap()
        {
            var path = Path.Join(DllDirectory, "json", "content.json");
            if (!File.Exists(path))
                return;

            var json = File.ReadAllText(path);
            var contents = JsonConvert.DeserializeObject<Dictionary<string, ContentInfo>>(json);

            MapTags.Clear();
            MapPlain.Clear();

            if (contents is null)
                return;

            foreach (var content in contents)
            {
                if (content.Key.All(char.IsLetter))
                    MapTags[content.Key] = content.Value;
                else
                    MapPlain[content.Key] = content.Value;
            }

            ApplyContentOverrides();
        }

        // Load the class-2 badge content id → name table (json/mapcontent.json). Keys are the badge
        // content id (low 16 bits of badge+0x188); generated from EndgameMapContent.tsv. See §2.10.3.
        private void LoadMapContent()
        {
            BadgeContentNames.Clear();
            NameToIcon.Clear();
            NameToDesc.Clear();
            ContentTranslations.Clear();
            IconCache.Clear();
            var path = Path.Join(DllDirectory, "json", "mapcontent.json");
            if (!File.Exists(path))
                return;

            var contents = JsonConvert.DeserializeObject<Dictionary<string, MapContentEntry>>(File.ReadAllText(path));
            if (contents is null)
                return;

            foreach (var kv in contents)
            {
                var name = kv.Value?.Name;
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                if (uint.TryParse(kv.Key, out var id))
                    BadgeContentNames[id] = name;
                if (!string.IsNullOrWhiteSpace(kv.Value.Icon))
                    NameToIcon[name] = kv.Value.Icon;
                if (!string.IsNullOrWhiteSpace(kv.Value.Desc))
                    NameToDesc[name] = kv.Value.Desc;
                if (kv.Value.Translates is { Count: > 0 })
                    ContentTranslations[name] = kv.Value.Translates;
            }

            SeedSpecialBadges();

            // Selectable content list for the route-group editor: real content names only (skip the
            // "[DNT] ..." placeholders and any "(...)"-wrapped non-content markers), de-duped + sorted.
            ContentChoices.Clear();
            var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Badge-backed names, plus the "pseudo:" entries (no badge id; derived per map class —
            // e.g. Deadly/Pinnacle Map Boss) so they can be picked for a route group too.
            var pseudoNames = contents.Where(kv => kv.Key.StartsWith("pseudo:", StringComparison.Ordinal))
                                      .Select(kv => kv.Value?.Name);
            foreach (var n in BadgeContentNames.Values.Concat(pseudoNames))
            {
                if (string.IsNullOrWhiteSpace(n) || n[0] == '[' || n[0] == '(' || n[0] == '#')
                    continue;
                if (distinct.Add(n))
                    ContentChoices.Add(n);
            }
            ContentChoices.Sort(StringComparer.OrdinalIgnoreCase);

            ApplyContentLanguage(EffectiveLanguage);
        }

        // Load the Expedition map-modifier catalog (json/expeditionmods.json): { "<statId>": { stat,
        // name } }. Missing/unreadable file = the "Expedition mods" group simply matches nothing
        // (its entries stay listed, so the user's colours/hops survive a bad regen).
        private void LoadExpeditionMods()
        {
            ExpeditionModsById.Clear();
            ExpeditionModsByStat.Clear();
            var path = Path.Join(DllDirectory, "json", "expeditionmods.json");
            if (!File.Exists(path))
                return;

            var entries = JsonConvert.DeserializeObject<Dictionary<string, ExpeditionModEntry>>(File.ReadAllText(path));
            if (entries is null)
                return;

            foreach (var kv in entries)
            {
                var e = kv.Value;
                if (e is null || string.IsNullOrWhiteSpace(e.Stat) || !uint.TryParse(kv.Key, out var id))
                    continue;
                e.Id = id;
                if (string.IsNullOrWhiteSpace(e.Name))
                    e.Name = e.Stat;
                ExpeditionModsById[id] = e;
                ExpeditionModsByStat[e.Stat] = e;
            }
        }

        // Special map-state contents that have a VisualIdentity icon but NO EndgameMapContent row, so
        // they are absent from mapcontent.json (which is generated row+100). Their badge+0x188 low16 is
        // a Stats.dat row id (NOT row+100) and DRIFTS by ±1 across game patches — so every observed id
        // is mapped. See docs/re-findings-atlas.md §2.10.6.
        //   Grand Mirror = DeliriumGigaMirror, badge id = stat `map_delirium_has_giga_mirror`
        //   (24918 in the 2026-06-10 dump, 24919 live). The durable fix is to resolve that stat name to
        //   its current row id at dump time and emit it into mapcontent.json; this runtime seed makes it
        //   resolve on the current client without a json rebuild. Icon = icons/AtlasIconContentGigaMirror.png
        //   (deployed by the csproj icon-copy step); falls back to a text chip if the PNG is missing.
        private static void SeedSpecialBadges()
        {
            const string grandMirror = "Grand Mirror";
            // 1.0: map_delirium_has_giga_mirror = Stats row 24713 -> key 24714.
            foreach (var id in new uint[] { 24713u, 24714u })
                BadgeContentNames[id] = grandMirror;
            NameToIcon[grandMirror] = "AtlasIconContentGigaMirror";
            NameToDesc[grandMirror] = "Contains a reflection of the Map Boss. When the bosses are " +
                "defeated Delirium fog spreads to nearby Maps.";
        }

        // The built-in (locked) content group. Its entries route by MAP classification (maps.json
        // tag/type) rather than by node content — in-game these feel like content (Arbiter bosses,
        // Citadels, Lineage maps). The list is fixed; only per-entry colour/thickness/hops/draw and
        // the group master toggle are user-editable. Citadels carry the 'arbiter' tag in the data.
        private const string BuiltInGroupKey = "maptargets";
        // Second locked group: route to maps that ROLLED a given Expedition modifier. Entries are
        // matched by "stat:<internal stat name>" against the node's own mod vector (GetNodeModStats),
        // so this only ever lights up maps whose modifier the client already knows — on the sea that
        // means a charted chunk (a fogged node carries no mod data at all).
        private const string ExpeditionModsGroupName = "Expedition mods";
        private const string ExpeditionModsGroupKey = "expeditionmods";
        // Preset palette (the user's hex values): #3357E6 / #FCFCFC / #FDD400 / #FD0000 / #FD7300.
        // Declared BEFORE the preset array: static field initializers run in declaration order, so a
        // palette defined after it would still be default(Vector4) — i.e. transparent black — when
        // the array captures it, with no compiler warning.
        private static readonly Vector4 ModBlue = new(0.2f, 0.34117647f, 0.9019608f, 1f);
        private static readonly Vector4 ModWhite = new(0.9882353f, 0.9882353f, 0.9882353f, 1f);
        private static readonly Vector4 ModYellow = new(0.99215686f, 0.83137256f, 0f, 1f);
        private static readonly Vector4 ModRed = new(0.99215686f, 0f, 0f, 1f);
        private static readonly Vector4 ModOrange = new(0.99215686f, 0.4509804f, 0f, 1f);

        // The preset, in the order it is listed in the UI. Stats come from json/expeditionmods.json
        // (Mods.dat Domain=6 / GenerationType=23 — what an atlas map can roll); a stat missing from
        // that json is still listed but matches nothing.
        //
        // This is a CURATED subset of that pool, not all of it: the quantity-ish rolls (relics,
        // artifacts, verisium, vendor currency, the four chest-marker counts, both monster-marker
        // counts) were dropped at the user's request — they roll often and aren't worth sailing to,
        // so listing them only made the group long. json/expeditionmods.json still carries them, so
        // re-adding one is a single line here.
        //
        // Colours and the on/off defaults below are the user's own tuned setup: the remnant rolls
        // (the ones worth crossing the map for) are ON in yellow/red/orange, and the explosive-
        // placement trio plus the two monster rolls are listed but OFF in blue/white — they matter
        // once you are already there, not for choosing where to sail. Only a fresh install sees
        // these; an existing group keeps whatever the user set (entries reconcile by Match key).
        private static readonly (string Stat, Vector4 Color, bool On, int Hops)[] BuiltInExpeditionMods =
        {
            ("map_expedition_explosives_+%",                     ModBlue,   false, 25),
            ("map_expedition_explosion_radius_+%",               ModBlue,   false, 25),
            ("map_expedition_maximum_placement_distance_+%",     ModBlue,   false, 25),
            ("map_expedition_twinned_elites",                    ModWhite,  false, 25),
            ("map_expedition_saga_contains_boss",                ModYellow, false, 25),
            ("map_logbook_expedition_remnants_+",                ModYellow, true,  25),
            ("map_expedition2_remnants_have_at_least_x_slots",   ModRed,    true,  25),
            ("map_logbook_has_at_least_1_expedition2_remnant_with_at_least_x_slots", ModRed, true, 25),
            ("map_logbook_has_at_least_1_expedition2_remnant_with_a_power_rune",     ModOrange, true, 25),
            ("map_expedition2_remnant_generation_has_x_lucky_rolls", ModYellow, true, 25),
        };
        // Built-in targets, each matched by a full matcher key: "id:<MapId>" (exact internal id) or
        // "name:<DisplayName>" (every id-variant sharing that display name). Display names are resolved
        // live to the selected UI language (ContentEntryDisplayName). `On`/`Hops` are the default
        // per-entry DrawPath / MaxHops when the group is first created (no config yet).
        private static readonly Vector4 TargetGold = new(1.00f, 0.94509804f, 0.39215687f, 1f);
        private static readonly Vector4 TargetGreen = new(0.019607844f, 0.5568628f, 0.23137255f, 1f);
        private static readonly Vector4 TargetOrange = new(1.00f, 0.60f, 0.20f, 1f);

        // Built-in target groups, each matched by a full matcher key: "id:<MapId>" (exact internal id)
        // or "name:<DisplayName>". Display names resolve live to the UI language
        // (ContentEntryDisplayName). `On`/`Hops` are the per-entry defaults for a fresh group.
        // These used to be ONE "Map Targets" group (key "maptargets"); EnsureBuiltInContentGroups
        // splits an old config into these groups, carrying each entry's colour/toggle/hops over.
        private static readonly (string Match, Vector4 Color, bool On, int Hops)[] CitadelTargets =
        {
            ("id:MapUberBoss_StoneCitadel",     TargetGold, true, 25),
            ("id:MapUberBoss_IronCitadel",      TargetGold, true, 25),
            ("id:MapUberBoss_CopperCitadel",    TargetGold, true, 25),
            ("id:MapMothersoul_Male",           TargetGold, true, 25),   // The Patriarch Halls
            ("id:MapMothersoul_Female",         TargetGold, true, 25),   // The Matriarch Halls
        };

        private static readonly (string Match, Vector4 Color, bool On, int Hops)[] UniqueTargets =
        {
            ("id:MapUniqueUntaintedParadise",   TargetOrange, false, 25),
            ("id:MapUniqueCastaway",            TargetOrange, false, 25),
            ("id:MapUniqueVault",               TargetOrange, false, 25),  // Vaults of Kamasa
            ("id:MapUniqueWildwood",            TargetOrange, false, 25),  // The Viridian Wildwood
            ("id:MapUniqueSelenite",            TargetOrange, false, 25),  // The Silent Cave
            ("id:MapUniqueMegalith",            TargetOrange, false, 25),  // The Ezomyte Megaliths
            ("id:MapUniqueLake",                TargetOrange, false, 25),  // The Fractured Lake
            ("id:MapUniqueReactor_01",          TargetOrange, false, 25),  // Western Gateway
            ("id:MapUniqueReactor_02",          TargetOrange, false, 25),  // Ancient Gateway
            ("id:MapUniqueReactor_03",          TargetOrange, false, 25),  // Eastern Gateway
            ("id:MapUniqueReactor_04",          TargetOrange, false, 25),  // Site of the Chosen
            // Merchant maps: several id-variants share one display name → match by name.
            ("name:Merchant's Campsite",        TargetOrange, false, 25),  // Merchant01/02 variants
            ("id:MapUniqueMerchant01_Oasis",    TargetOrange, false, 25),  // Jado's Campsite
            ("name:Moment of Zen",              TargetOrange, false, 25),  // Merchant03 variants
            ("id:MapUniqueMerchant05",          TargetOrange, false, 25),  // Guidance on the Peaks
            ("id:MapUniqueMerchant06",          TargetOrange, false, 25),  // Hushed Sanctuary
        };

        private static readonly (string Match, Vector4 Color, bool On, int Hops)[] LineageTargets =
        {
            ("id:MapDerelictMansion",           TargetGreen, true, 25),
            ("id:MapCavernCity",                TargetGreen, true, 25),  // Sacred Reservoir
            ("id:MapVaalVault",                 TargetGreen, true, 25),  // Sealed Vault
            ("id:MapUberBoss_JadeCitadel",      TargetGreen, true, 25),  // The Jade Isles
        };

        private static readonly (string Match, Vector4 Color, bool On, int Hops)[] ExpeditionMapTargets =
        {
            ("id:ExpeditionSubArea_MedvedBoss", new Vector4(1.00f, 0.97236055f, 0.8525896f, 1f), false, 25),  // Sprawling Jungle
            ("id:ExpeditionSubArea_VoranaBoss", new Vector4(1.00f, 0.9738546f, 0.8605578f, 1f), false, 25),   // Mournful Cliffside
            ("id:ExpeditionSubArea_OlrothBoss", new Vector4(0.98804784f, 0.9651673f, 0.86601806f, 1f), false, 25),  // Obscure Island
            ("id:ExpeditionSubArea_UhtredBoss", new Vector4(0.9760956f, 0.94182533f, 0.7933208f, 1f), false, 25),   // Secluded Temple
            ("id:ExpeditionLogBook_Heath",      new Vector4(1.00f, 0.0f, 0.0f, 1f), false, 25),                // Moor of Fallen Skies
        };

        // Ritual atlas line targets: the Crux at the end of the line and the King in the Mists' arena.
        private static readonly (string Match, Vector4 Color, bool On, int Hops)[] RitualTargets =
        {
            ("id:RitualLeagueBoss",             TargetOrange, true, 25),   // Crux of Nothingness
            ("id:MapUberBoss_Ritual",           TargetOrange, false, 25),  // Caer Tarth (King in the Mists)
        };

        private const string CitadelGroupKey = "citadels";
        private const string RitualGroupKey = "ritualmaps";
        private const string UniqueGroupKey = "uniquemaps";
        private const string LineageGroupKey = "lineage";
        private const string ExpeditionMapsGroupKey = "expeditionmaps";

        // Make sure both locked built-in groups exist and their content lists match the fixed presets,
        // preserving any per-entry style the user has customised (matched by the Match key). Neither
        // group's entries can be added or removed in the UI — only toggled/recoloured/re-hopped, and
        // the group's line thickness adjusted.
        private void EnsureBuiltInContentGroups()
        {
            if (Settings?.ContentGroups == null)
                return;

            // Old single "Map Targets" group (keyed, or the unkeyed locked group of an even older
            // config): its entries seed the split groups below, then it is removed.
            var legacy = Settings.ContentGroups.Find(g => string.Equals(g.Key, BuiltInGroupKey, StringComparison.OrdinalIgnoreCase))
                         ?? Settings.ContentGroups.Find(g => g.Locked && string.IsNullOrEmpty(g.Key));

            // Expedition mods seed the group master OFF: its routes are a deliberate "I am farming
            // this today" choice. The off-screen markers ride on the same master switch.
            EnsureLockedGroup(ExpeditionModsGroupKey, ExpeditionModsGroupName, 1.5f,
                System.Array.ConvertAll(BuiltInExpeditionMods, e => ("stat:" + e.Stat, e.Color, e.On, e.Hops)),
                seedDrawPaths: false, legacy: null);
            EnsureLockedGroup(ExpeditionMapsGroupKey, "Expedition maps", 1.5f, ExpeditionMapTargets, seedDrawPaths: true, legacy);
            EnsureLockedGroup(CitadelGroupKey, "Citadels & Halls", 1.5f, CitadelTargets, seedDrawPaths: true, legacy);
            EnsureLockedGroup(UniqueGroupKey, "Unique maps", 1.5f, UniqueTargets, seedDrawPaths: true, legacy);
            EnsureLockedGroup(LineageGroupKey, "Lineage gems", 1.5f, LineageTargets, seedDrawPaths: true, legacy);
            // New group (never part of Map Targets): master OFF so an update draws no new routes unasked.
            EnsureLockedGroup(RitualGroupKey, "Ritual maps", 1.5f, RitualTargets, seedDrawPaths: false, legacy: null);

            if (legacy != null)
                Settings.ContentGroups.Remove(legacy);

            // Locked groups first, in preset order; user groups keep their relative order below them.
            int Rank(ContentGroupSettings g) => g.Key switch
            {
                ExpeditionModsGroupKey => 0,
                ExpeditionMapsGroupKey => 1,
                CitadelGroupKey => 2,
                UniqueGroupKey => 3,
                LineageGroupKey => 4,
                RitualGroupKey => 5,
                _ => 6,
            };
            var ordered = new List<ContentGroupSettings>(Settings.ContentGroups);
            ordered.Sort((a, b) => Rank(a).CompareTo(Rank(b)));
            Settings.ContentGroups.Clear();
            Settings.ContentGroups.AddRange(ordered);
        }

        // Reconcile one locked group against its preset. Entries are matched by their Match key, so a
        // user's colour/hops/toggle survive a preset reorder, a rename, or a json regen; entries that
        // left the preset are dropped and new ones appear with the preset default.
        private void EnsureLockedGroup(string key, string name, float thickness,
            (string Match, Vector4 Color, bool On, int Hops)[] preset, bool seedDrawPaths, ContentGroupSettings legacy)
        {
            var grp = Settings.ContentGroups.Find(g => string.Equals(g.Key, key, StringComparison.OrdinalIgnoreCase));

            bool freshGroup = grp == null;
            if (freshGroup)
            {
                grp = new ContentGroupSettings { Name = name, LineThickness = legacy?.LineThickness ?? thickness };
                Settings.ContentGroups.Insert(0, grp);
            }

            grp.Locked = true;
            grp.Key = key;
            grp.Name = name;

            var reconciled = new List<ContentRouteEntry>(preset.Length);
            bool anyMatched = false;
            foreach (var (match, color, on, hops) in preset)
            {
                // Fallback label = the matcher value (after "id:" / "name:" / "stat:"); the UI resolves
                // the localized display name from it via ContentEntryDisplayName.
                int sep = match.IndexOf(':');
                var label = sep >= 0 ? match[(sep + 1)..] : match;
                var existing = grp.Contents?.Find(c => string.Equals(c.Match, match, StringComparison.OrdinalIgnoreCase))
                               ?? legacy?.Contents?.Find(c => string.Equals(c.Match, match, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.ContentName = label;  // fallback label; UI shows the resolved name
                    reconciled.Add(existing);
                    anyMatched = true;
                }
                else
                {
                    reconciled.Add(new ContentRouteEntry { ContentName = label, Match = match, LineColor = color, DrawPath = on, MaxHops = hops });
                }
            }
            grp.Contents = reconciled;

            // Fresh group, or migration from an older preset (no entry matched the new keys): apply the
            // preset's seed for the group master. An up-to-date group keeps the user's choice.
            if (freshGroup && legacy != null && anyMatched)
                grp.DrawPaths = legacy.DrawPaths;   // split from the old Map Targets group: keep its master switch
            else if (freshGroup || !anyMatched)
                grp.DrawPaths = seedDrawPaths;
        }

        // Matcher prefix for a rolled map modifier: "stat:<internal stat name>" (see BuiltInExpeditionMods).
        private const string StatMatchPrefix = "stat:";

        // Does this node carry the modifier named by `stat`? The node stores modifiers by stat id, and
        // ids drift every patch, so the stable internal NAME is resolved through the catalog first —
        // an unknown name (json missing or regenerated without it) matches nothing rather than
        // matching whatever id happens to sit there now.
        private static bool MatchModStat(string stat, in NodeData nd)
        {
            if (string.IsNullOrEmpty(stat)
                || nd.ModStats is not { Length: > 0 }
                || !ExpeditionModsByStat.TryGetValue(stat, out var entry))
                return false;

            foreach (var (id, _) in nd.ModStats)
            {
                if (id == entry.Id)
                    return true;
            }
            return false;
        }

        // Evaluate a built-in map matcher against a node: "id:<MapId>" (exact internal id),
        // "tag:<tag>" or "type:<type>" (maps.json classification).
        private static bool MatchMapTarget(string match, string internalId, MapInfo info)
        {
            if (string.IsNullOrEmpty(match))
                return false;
            int c = match.IndexOf(':');
            if (c < 0)
                return false;
            var kind = match[..c];
            var val = match[(c + 1)..];
            return kind switch
            {
                "id" => string.Equals(internalId, val, StringComparison.OrdinalIgnoreCase),
                // Match by canonical English display name → catches every internal id-variant sharing it.
                "name" => info != null && string.Equals(info.Name, val, StringComparison.OrdinalIgnoreCase),
                "tag" => info != null && info.HasTag(val),
                "type" => info != null && string.Equals(info.Type, val, StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
        }

        // Trim a string to maxLen characters, appending an ellipsis when it was longer.
        private static string Truncate(string s, int maxLen)
            => string.IsNullOrEmpty(s) || s.Length <= maxLen ? s : s[..maxLen].TrimEnd() + "…";

        // Display label for a route entry in the active UI language: built-in (map) entries resolve the
        // localized map name from maps.json; content entries use the localized content name.
        private string ContentEntryDisplayName(ContentRouteEntry e)
        {
            if (!string.IsNullOrEmpty(e.Match) && e.Match.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            {
                var id = e.Match[3..];
                return ResolveLocalizedName(id, GetMapInfo(id), EffectiveLanguage);
            }
            if (!string.IsNullOrEmpty(e.Match) && e.Match.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
                return ResolveLocalizedMapName(e.Match[5..], EffectiveLanguage);
            if (!string.IsNullOrEmpty(e.Match) && e.Match.StartsWith(StatMatchPrefix, StringComparison.OrdinalIgnoreCase))
            {
                // Map-modifier entry: the plugin's own UI dictionary first (translatable), then the
                // catalog's English label, then the raw stat name so a missing json still reads.
                var stat = e.Match[StatMatchPrefix.Length..];
                var fallback = ExpeditionModsByStat.TryGetValue(stat, out var mod) ? mod.Name : stat;
                return this.L("atlas.expmod." + stat, fallback);
            }
            return LocalizedName(e.ContentName);
        }

        // Localized display for a canonical English map name (resolved via any id-variant carrying it).
        private static string ResolveLocalizedMapName(string englishName, string lang)
        {
            if (string.IsNullOrWhiteSpace(englishName))
                return englishName;
            foreach (var info in MapInfos.Values)
                if (string.Equals(info.Name, englishName, StringComparison.OrdinalIgnoreCase))
                    return ResolveLocalizedName(null, info, lang);
            return englishName;
        }

        // Build/refresh the deduped, language-sorted map list backing the "Add map…" picker.
        private void EnsureMapPickCache()
        {
            var lang = EffectiveLanguage ?? string.Empty;
            if (MapPickCacheLang == lang && MapPickCache.Count > 0)
                return;

            MapPickCache.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var info in MapInfos.Values)
            {
                if (info == null || string.IsNullOrWhiteSpace(info.Name) || !seen.Add(info.Name))
                    continue;
                MapPickCache.Add((info.Name, ResolveLocalizedName(null, info, lang)));
            }
            MapPickCache.Sort((a, b) => string.Compare(a.Localized, b.Localized, StringComparison.InvariantCultureIgnoreCase));
            MapPickCacheLang = lang;
        }

        // Rebuild the active-language overlays (NameToLocalizedName/Desc) from ContentTranslations for
        // the language token in Settings.Language. English (or any missing token) leaves the maps empty,
        // so display falls back to the canonical English name/desc. Called on load and on language change.
        private static void ApplyContentLanguage(string lang)
        {
            appliedContentLang = lang;
            NameToLocalizedName.Clear();
            NameToLocalizedDesc.Clear();
            if (string.IsNullOrWhiteSpace(lang) || lang.Equals("english", StringComparison.OrdinalIgnoreCase))
                return;

            foreach (var kv in ContentTranslations)
            {
                if (!kv.Value.TryGetValue(lang, out var loc) || loc is null)
                    continue;
                if (!string.IsNullOrWhiteSpace(loc.Name))
                    NameToLocalizedName[kv.Key] = loc.Name;
                if (!string.IsNullOrWhiteSpace(loc.Desc))
                    NameToLocalizedDesc[kv.Key] = loc.Desc;
            }
        }

        // Display name/desc for a canonical English content name in the active language (English fallback).
        // Text search also matches CONTENT: a term hits a map when it is in the map's name or in the
        // (localized or English) name / description of any content on it. Per-content results are
        // memoized per query string, so the node pass costs a dictionary lookup per content.
        private static readonly Dictionary<string, bool> contentTermMemo = new();
        private static string contentTermMemoKey;
        private static List<string> contentTermMemoList;

        private static bool ContentMatchesTerms(string content, List<string> terms)
        {
            // Join only when the list instance changes (one per frame / per settings draw).
            if (!ReferenceEquals(terms, contentTermMemoList))
            {
                contentTermMemoList = terms;
                var key = string.Join('\u0001', terms);
                if (key != contentTermMemoKey)
                {
                    contentTermMemo.Clear();
                    contentTermMemoKey = key;
                }
            }
            if (contentTermMemo.TryGetValue(content, out var hit))
                return hit;
            hit = false;
            if (IsSearchableContent(content))
            {
                var name = LocalizedName(content);
                var desc = LocalizedDesc(content);
                foreach (var t in terms)
                    if (content.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || (name?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (desc?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        hit = true;
                        break;
                    }
            }
            contentTermMemo[content] = hit;
            return hit;
        }

        private static bool IsSearchableContent(string n) =>
            !string.IsNullOrWhiteSpace(n) && n[0] != '[' && n[0] != '#' && n[0] != '(';

        private static bool NodeMatchesTerms(string mapName, string[] contentNames, List<string> terms)
        {
            foreach (var t in terms)
                if (mapName.Contains(t, StringComparison.OrdinalIgnoreCase))
                    return true;
            if (contentNames is { Length: > 0 })
                foreach (var c in contentNames)
                    if (ContentMatchesTerms(c, terms))
                        return true;
            return false;
        }

        private static string LocalizedName(string englishName)
            => NameToLocalizedName.TryGetValue(englishName, out var n) ? n : englishName;

        private static string LocalizedDesc(string englishName)
            => NameToLocalizedDesc.TryGetValue(englishName, out var d) ? d
               : (NameToDesc.TryGetValue(englishName, out var en) ? en : null);

        // Lazily load (and cache) the icon texture for a content basename from icons\<basename>.png.
        // Returns false when the file is absent (negative-cached) so the caller falls back to text.
        private static bool TryGetIcon(string dllDir, string basename, out IntPtr ptr, out int w, out int h)
        {
            ptr = IntPtr.Zero; w = 0; h = 0;
            if (string.IsNullOrEmpty(basename))
                return false;

            if (IconCache.TryGetValue(basename, out var cached))
            {
                ptr = cached.Ptr; w = cached.W; h = cached.H;
                return ptr != IntPtr.Zero;
            }

            var file = Path.Join(dllDir, "icons", basename + ".png");
            if (!File.Exists(file))
            {
                IconCache[basename] = (IntPtr.Zero, 0, 0);
                return false;
            }

            try
            {
                Core.Overlay.AddOrGetImagePointer(file, false, out var p, out var iw, out var ih);
                IconCache[basename] = (p, (int)iw, (int)ih);
                ptr = p; w = (int)iw; h = (int)ih;
                return p != IntPtr.Zero;
            }
            catch
            {
                IconCache[basename] = (IntPtr.Zero, 0, 0);
                return false;
            }
        }

        private void LoadMaps()
        {
            var path = Path.Join(DllDirectory, "json", "maps.json");
            MapInfos.Clear();
            MapInfoAliases.Clear();
            if (!File.Exists(path))
                return;

            var json = File.ReadAllText(path);
            var contents = JsonConvert.DeserializeObject<Dictionary<string, MapInfo>>(json);
            if (contents is null)
                return;

            foreach (var kv in contents)
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    MapInfos[kv.Key] = kv.Value;

            // Collect the language set for the dropdown (union of every entry's "translates" keys).
            var langs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var info in MapInfos.Values)
                if (info.Translates != null)
                    foreach (var lang in info.Translates.Keys)
                        langs.Add(lang);
            langs.Add("english"); // always selectable even if maps.json lacks translations
            AvailableLanguages.Clear();
            AvailableLanguages.AddRange(langs);
        }

        // Look up the maps.json entry for an internal MapId (null when unmapped).
        // GH core's English name (game data) is authoritative: ids missing from maps.json (patch-added
        // variants that reuse an existing map's Name) and ids the game has renamed borrow the maps.json
        // entry that has the game's Name, so translations and classification still apply. (1.0c hf2:
        // MapMausoleum/MapMezzanine were placeholders named "Steaming Springs"/"Decay"; now real maps
        // with their own maps.json entries.)
        private static MapInfo GetMapInfo(string internalId)
        {
            if (string.IsNullOrWhiteSpace(internalId))
                return null;
            if (MapInfoAliases.TryGetValue(internalId, out var info))
                return info;

            MapInfos.TryGetValue(internalId, out var own);
            var hasGameName = GameHelper.Utils.WorldAreaNames.TryGetDisplayName(internalId, out var english) &&
                              !string.IsNullOrWhiteSpace(english);
            if (own != null && (!hasGameName || string.Equals(own.Name, english, StringComparison.OrdinalIgnoreCase)))
            {
                MapInfoAliases[internalId] = own;
                return own;
            }

            info = null;
            if (hasGameName)
            {
                foreach (var candidate in MapInfos.Values)
                    if (candidate != null && string.Equals(candidate.Name, english, StringComparison.OrdinalIgnoreCase))
                    {
                        info = candidate;
                        break;
                    }

                // No sibling in maps.json: still show the English name rather than the raw id,
                // keeping the stale entry's classification (its translations name the old map).
                info ??= new MapInfo { Name = english, Type = own?.Type, Group = own?.Group, Tags = own?.Tags ?? new() };
            }

            MapInfoAliases[internalId] = info;
            return info;
        }

        private static readonly Dictionary<string, MapInfo> MapInfoAliases = new(StringComparer.OrdinalIgnoreCase);

        // Localized display name for the selected language: translates[lang] → English name → internal id.
        private static string ResolveLocalizedName(string internalId, MapInfo info, string lang)
        {
            if (info != null)
            {
                if (info.Translates != null && !string.IsNullOrWhiteSpace(lang)
                    && info.Translates.TryGetValue(lang, out var t) && !string.IsNullOrWhiteSpace(t))
                    return NormalizeName(t);
                if (!string.IsNullOrWhiteSpace(info.Name))
                    return NormalizeName(info.Name);
            }
            return internalId;
        }

        private static Vector2 ComputeScalePair(in UiElementBaseOffset uiBase)
        {
            var io = ImGui.GetIO();
            float baseW = (float)UiElementBaseFuncs.BaseResolution.X;
            float baseH = (float)UiElementBaseFuncs.BaseResolution.Y;
            float sx = io.DisplaySize.X / MathF.Max(1f, baseW);
            float sy = io.DisplaySize.Y / MathF.Max(1f, baseH);

            Vector2 pair;
            switch (uiBase.ScaleIndex)
            {
                case 0:
                    pair = new Vector2(sx, sx);
                    break;
                case 1:
                    pair = new Vector2(sy, sy);
                    break;
                case 2:
                    float s = MathF.Min(sx, sy);
                    pair = new Vector2(s, s);
                    break;
                default:
                    pair = new Vector2(sx, sy);
                    break;
            }

            return pair * MathF.Max(0.0001f, uiBase.LocalScaleMultiplier);
        }

        private static float ComputeUniformScale(in UiElementBaseOffset uiBase, float dispW, float dispH)
        {
            float baseW = (float)UiElementBaseFuncs.BaseResolution.X;
            float baseH = (float)UiElementBaseFuncs.BaseResolution.Y;
            float sx = dispW / MathF.Max(1f, baseW);
            float sy = dispH / MathF.Max(1f, baseH);

            float s = uiBase.ScaleIndex switch
            {
                0 => sx,
                1 => sy,
                2 => MathF.Min(sx, sy),
                _ => MathF.Min(sx, sy),
            };

            return s * MathF.Max(0.0001f, uiBase.LocalScaleMultiplier);
        }

        private static float ComputeRelativeUiScale(in UiElementBaseOffset uiBase, float refW, float refH)
        {
            var io = ImGui.GetIO();
            float cur = ComputeUniformScale(in uiBase, io.DisplaySize.X, io.DisplaySize.Y);
            float pref = ComputeUniformScale(in uiBase, refW, refH);

            return pref > 0 ? cur / pref : 1f;
        }

        private static Vector2 GetFinalTopLeft(in UiElementBaseOffset leaf)
        {
            Vector2 pos = Vector2.Zero;
            UiElementBaseOffset cur = leaf;
            int guard = 0;
            IntPtr last = IntPtr.Zero;
            while (true)
            {
                var scale = ComputeScalePair(in cur);
                pos += new Vector2(cur.RelativePosition.X * scale.X,
                    cur.RelativePosition.Y * scale.Y);

                if (UiElementBaseFuncs.ShouldModifyPos(cur.Flags))
                {
                    pos += new Vector2(cur.PositionModifier.X * scale.X,
                        cur.PositionModifier.Y * scale.Y);
                }

                if (cur.ParentPtr == IntPtr.Zero || cur.ParentPtr == last || ++guard > 64)
                    break;

                last = cur.Self;
                cur = ReadBaseCached(cur.ParentPtr);
            }

            return pos;
        }

        // O(1) screen top-left for a leaf whose ancestor chain is shared with other leaves: the parent
        // container's accumulated offset is computed once per frame (parentOffsetCache) and reused, so
        // we don't walk the whole chain for every node. Equivalent to GetFinalTopLeft(in leaf).
        private static Vector2 GetLeafTopLeft(in UiElementBaseOffset leaf)
        {
            Vector2 parentOffset;
            if (leaf.ParentPtr == IntPtr.Zero)
            {
                parentOffset = Vector2.Zero;
            }
            else if (!parentOffsetCache.TryGetValue(leaf.ParentPtr, out parentOffset))
            {
                var parent = ReadBaseCached(leaf.ParentPtr);
                parentOffset = GetFinalTopLeft(in parent);
                parentOffsetCache[leaf.ParentPtr] = parentOffset;
            }

            var scale = ComputeScalePair(in leaf);
            var pos = parentOffset + new Vector2(leaf.RelativePosition.X * scale.X, leaf.RelativePosition.Y * scale.Y);
            if (UiElementBaseFuncs.ShouldModifyPos(leaf.Flags))
                pos += new Vector2(leaf.PositionModifier.X * scale.X, leaf.PositionModifier.Y * scale.Y);
            return pos;
        }

        // Per-frame-cached UiElementBase read — atlas nodes share their ancestor chain, so the
        // parent walk in GetFinalTopLeft reads each ancestor at most once per frame.
        private static UiElementBaseOffset ReadBaseCached(IntPtr addr)
        {
            if (frameBaseCache.TryGetValue(addr, out var cached))
                return cached;
            var v = Read<UiElementBaseOffset>(addr);
            frameBaseCache[addr] = v;
            return v;
        }

        private static void DrawSquares(ImDrawListPtr drawList, List<ContentInfo> infos, float centerX,
            ref float nextRowTopY, float rowGap, float uiScale)
        {
            if (infos.Count == 0)
                return;

            const float fixedHeightBase = 18f;
            const float paddingBase = 6f;
            float fixedHeight = fixedHeightBase * uiScale;
            float padding = paddingBase * uiScale;

            var widths = new List<float>(infos.Count);
            float totalW = 0f;

            foreach (var info in infos)
            {
                var abbrev = string.IsNullOrWhiteSpace(info.Abbrev) ? info.Label[..1] : info.Abbrev;
                var textSize = ImGui.CalcTextSize(abbrev);
                float w = MathF.Max(fixedHeight, textSize.X + padding);
                widths.Add(w);
                totalW += w;
            }

            var basePos = new Vector2(centerX - totalW * 0.5f, nextRowTopY);

            for (int i = 0; i < infos.Count; i++)
            {
                var info = infos[i];
                string abbrev;
                if (string.IsNullOrWhiteSpace(info.Abbrev))
                    abbrev = !string.IsNullOrEmpty(info.Label) ? info.Label.Substring(0, 1) : "?";
                else
                    abbrev = info.Abbrev;
                var boxSize = new Vector2(widths[i], fixedHeight);
                var squareMin = basePos;
                var squareMax = squareMin + boxSize;

                drawList.AddRectFilled(squareMin, squareMax, ImGuiHelper.Color(info.BgColor));

                var textSize = ImGui.CalcTextSize(abbrev);
                var textPos = squareMin + (boxSize - textSize) * 0.5f;
                drawList.AddText(textPos, ImGuiHelper.Color(info.FtColor), abbrev);

                basePos.X += boxSize.X;
            }

            nextRowTopY += fixedHeight + rowGap;
        }

        // Draw a centered rounded pill with a label. centerX/topY = top-center anchor.
        // Returns the pill height (so callers can advance their layout cursor).
        // Rating for a map by its canonical English display name; -1 when unrated.
        private int GetMapRating(MapInfo info) =>
            info?.Name != null && Settings.MapRatings.TryGetValue(info.Name, out var r) ? r : -1;

        // Rating pill background: green (0 = normal) → yellow (5) → red (10 = terrible).
        private static Vector4 RatingColor(int rating)
        {
            float t = Math.Clamp(rating / 10f, 0f, 1f);
            var green = new Vector4(0.10f, 0.72f, 0.15f, 0.92f);
            var yellow = new Vector4(0.95f, 0.80f, 0.05f, 0.92f);
            var red = new Vector4(0.85f, 0.08f, 0.08f, 0.92f);
            return t < 0.5f ? Vector4.Lerp(green, yellow, t * 2f) : Vector4.Lerp(yellow, red, (t - 0.5f) * 2f);
        }

        // Black text on light (yellow-ish) pills, white on dark green/red ones.
        private static Vector4 RatingTextColor(Vector4 bg) =>
            0.299f * bg.X + 0.587f * bg.Y + 0.114f * bg.Z > 0.55f
                ? new Vector4(0f, 0f, 0f, 1f)
                : new Vector4(1f, 1f, 1f, 1f);

        private static float DrawPill(ImDrawListPtr drawList, string label, float centerX, float topY,
            Vector4 bg, Vector4 fg, float uiScale)
        {
            const float fixedHeightBase = 18f;
            const float paddingBase = 8f;
            float fixedHeight = fixedHeightBase * uiScale;
            float padding = paddingBase * uiScale;

            var textSize = ImGui.CalcTextSize(label);
            float w = MathF.Max(fixedHeight, textSize.X + padding);
            var boxSize = new Vector2(w, fixedHeight);

            var min = new Vector2(centerX - w * 0.5f, topY);
            drawList.AddRectFilled(min, min + boxSize, ImGuiHelper.Color(bg), 3f * uiScale);
            var textPos = min + (boxSize - textSize) * 0.5f;
            drawList.AddText(textPos, ImGuiHelper.Color(fg), label);

            return fixedHeight;
        }

        // Draw N pips (small filled dots) = number of content markers on the node, one per content
        // item. Reliable for every node incl. off-screen; the exact content TYPE isn't persisted by
        // the client (rolled from a per-node seed) so only the count is shown. See re-findings §2.7.
        private static void DrawContentDots(ImDrawListPtr drawList, int count, float centerX,
            ref float nextRowTopY, float rowGap, float uiScale)
        {
            if (count <= 0)
                return;

            float radius = 3.5f * uiScale;
            float gap = 4f * uiScale;
            float step = radius * 2f + gap;
            float totalW = count * (radius * 2f) + MathF.Max(0, count - 1) * gap;

            float cy = nextRowTopY + radius;
            float startX = centerX - totalW * 0.5f + radius;

            var fill = ImGuiHelper.Color(new Vector4(1f, 0.78f, 0.27f, 1f));   // amber
            var outline = ImGuiHelper.Color(new Vector4(0f, 0f, 0f, 0.85f));

            for (int i = 0; i < count; i++)
            {
                var c = new Vector2(startX + i * step, cy);
                drawList.AddCircleFilled(c, radius, fill);
                drawList.AddCircle(c, radius, outline, 0, MathF.Max(1f, radius * 0.4f));
            }

            nextRowTopY += radius * 2f + rowGap;
        }

        // Draw a centered row of content markers ABOVE the map name. Each name renders as its in-game
        // icon (icons\<basename>.png, drawn at iconH px) when showIcons is on and the texture exists;
        // otherwise as a text chip when showNames is on (so content without an icon still appears).
        // Mixed rows are fine; the row height is the tallest item and shorter items are centered.
        // Reused across calls (single-threaded render) so the per-node draw path allocates nothing.
        // display = text actually drawn (localized for chips); key = canonical English name for the
        // icon lookup / hover-tooltip key (kept English so both stay language-independent).
        private static readonly List<(bool isIcon, IntPtr ptr, float w, float h, string display, string key)> RowScratch = new();
        private static string DrawContentRow(ImDrawListPtr drawList, IReadOnlyList<string> names, string dllDir,
            Vector2 drawPosition, Vector2 textSize, float uiScale, bool showIcons, bool showNames, float iconH,
            Vector2 mousePos, Vector2 iconOffset)
        {
            var items = RowScratch;
            items.Clear();

            float sumW = 0f, maxH = 0f;
            foreach (var n in names)
            {
                if (showIcons && NameToIcon.TryGetValue(n, out var basename)
                    && TryGetIcon(dllDir, basename, out var p, out var iw, out var ih) && iw > 0 && ih > 0)
                {
                    float w = iconH * iw / ih;
                    items.Add((true, p, w, iconH, null, n));
                    sumW += w; if (iconH > maxH) maxH = iconH;
                }
                else if (showNames)
                {
                    var display = LocalizedName(n);
                    var ts = ImGui.CalcTextSize(display);
                    items.Add((false, IntPtr.Zero, ts.X, ts.Y, display, n));
                    sumW += ts.X; if (ts.Y > maxH) maxH = ts.Y;
                }
            }

            if (items.Count == 0)
                return null;

            float gap = 4f * uiScale;
            float totalW = sumW + gap * (items.Count - 1);
            float rowH = maxH;
            float startX = drawPosition.X + textSize.X * 0.5f - totalW * 0.5f;
            float topY = drawPosition.Y - rowH - 2f * uiScale;

            var pad = new Vector2(3, 1) * uiScale;
            drawList.AddRectFilled(new Vector2(startX, topY) - pad, new Vector2(startX + totalW, topY + rowH) + pad,
                ImGuiHelper.Color(new Vector4(0f, 0f, 0f, 0.8f)), 3f * uiScale);

            float x = startX;
            string hovered = null;
            var textColor = ImGuiHelper.Color(new Vector4(0.3f, 0.95f, 1f, 1f));
            foreach (var it in items)
            {
                float y = topY + (rowH - it.h) * 0.5f;
                // Icons can be nudged by the user (ContentIconOffset); text chips stay put.
                float ix = it.isIcon ? x + iconOffset.X : x;
                float iy = it.isIcon ? y + iconOffset.Y : y;
                if (it.isIcon)
                    drawList.AddImageRounded(it.ptr, new Vector2(ix, iy), new Vector2(ix + it.w, iy + it.h),
                        Vector2.Zero, Vector2.One, 0xFFFFFFFFu, MathF.Min(it.w, it.h) * 0.3f);
                else
                    drawList.AddText(new Vector2(ix, iy), textColor, it.display);

                // Hit-test the cursor against this marker's rect (the overlay tracks the atlas-screen
                // cursor); the hovered (English) key drives the tooltip drawn after the node pass.
                if (mousePos.X >= ix && mousePos.X <= ix + it.w && mousePos.Y >= iy && mousePos.Y <= iy + it.h)
                    hovered = it.key;

                x += it.w + gap;
            }

            return hovered;
        }

        private readonly struct FontScaleScope : IDisposable
        {
            private readonly ImFontPtr _font;
            private readonly float _prevScale;
            public FontScaleScope(float scale)
            {
                _font = ImGui.GetFont();
                _prevScale = _font.Scale;
                _font.Scale = _prevScale * scale;
                ImGui.PushFont(_font);
            }
            public void Dispose()
            {
                // Order MIRRORS the ctor and must not be swapped: PopFont() re-binds the previous
                // font through SetCurrentFont, which recomputes its size from font->Scale. Popping
                // while the scale is still multiplied bakes OUR scale into the restored context, so
                // everything drawn afterwards -- GameHelper's own windows included -- came out
                // resized. Restore the shared font's scale first, then pop.
                _font.Scale = _prevScale;
                ImGui.PopFont();
            }
        }

        // Shared background for both halves of a pointer (edge pill and under-name chip), so the pill
        // the user followed to the edge is visibly the same pill once it lands on the map.
        private static readonly Vector4 OffscreenPointerBackground = new(0.05f, 0.05f, 0.05f, 0.85f);

        // Off-screen Target-farming compass (Luffy-style): for each enabled entry, the NEAREST of its
        // off-screen maps gets a line from the screen centre toward it, clipped at the screen edge and
        // capped with an arrowhead in the entry's colour. Hovering the arrowhead names it
        // ("[hops] target"). On-screen targets need no pointer — their route is already drawn.
        private static void DrawOffscreenPointers(ImDrawListPtr drawList,
            List<(Vector2 Target, int Hops, string Label, Vector4 Color)> markers, float uiScale, float range,
            Vector2 mousePos)
        {
            var display = ImGui.GetIO().DisplaySize;
            if (display.X < 1f || display.Y < 1f)
                return;

            var center = display * 0.5f;
            float halfW = MathF.Max(1f, display.X * 0.5f);
            float halfH = MathF.Max(1f, display.Y * 0.5f);

            // One pointer per entry: the target nearest the screen centre, within `range` screens
            // (hops can't gate this — they're counted from the scattered accessible frontier).
            var nearest = new Dictionary<string, (Vector2 Target, int Hops, string Label, Vector4 Color, float D)>();
            foreach (var m in markers)
            {
                float dx = (m.Target.X - center.X) / halfW;
                float dy = (m.Target.Y - center.Y) / halfH;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                if (range > 0f && d > range)
                    continue;
                if (!nearest.TryGetValue(m.Label, out var cur) || d < cur.D)
                    nearest[m.Label] = (m.Target, m.Hops, m.Label, m.Color, d);
            }
            if (nearest.Count == 0)
                return;

            float margin = 22f * uiScale;
            var min = new Vector2(margin, margin);
            var max = new Vector2(MathF.Max(margin + 1f, display.X - margin), MathF.Max(margin + 1f, display.Y - margin));
            uint dark = ImGuiHelper.Color(new Vector4(0.06f, 0.07f, 0.08f, 0.8f));
            uint light = ImGuiHelper.Color(new Vector4(0.945f, 0.945f, 0.93f, 0.9f));
            string hoverLabel = null;
            Vector2 hoverAt = default;
            Vector4 hoverColor = default;

            foreach (var m in nearest.Values)
            {
                var dir = m.Target - center;
                float len = dir.Length();
                if (len < 1f)
                    continue;
                dir /= len;
                var tip = GetLineRectangleIntersection(m.Target, center, min, max);
                var start = center + dir * 9f * uiScale;
                if (Vector2.Dot(tip - start, dir) <= 0f)
                    continue;

                var col = m.Color;
                col.W = 1f;
                uint c = ImGuiHelper.Color(col);
                var perp = new Vector2(-dir.Y, dir.X);
                var baseP = tip - dir * 14f * uiScale;

                // Shaft: dark outline under a thin light line, ending at the arrowhead's base.
                drawList.AddLine(start, baseP, dark, 5f * uiScale);
                drawList.AddLine(start, baseP, light, 2.2f * uiScale);

                // Arrowhead in the entry's colour with a dark rim.
                var p1 = baseP + perp * 6f * uiScale;
                var p2 = baseP - perp * 6f * uiScale;
                drawList.AddTriangleFilled(tip, p1, p2, c);
                drawList.AddTriangle(tip, p1, p2, dark, 1.5f * uiScale);

                if (Vector2.Distance(mousePos, (tip + baseP) * 0.5f) <= 14f * uiScale)
                {
                    hoverLabel = m.Hops >= 0
                        ? "[" + m.Hops.ToString(CultureInfo.InvariantCulture) + "] " + m.Label
                        : m.Label;
                    hoverAt = baseP - dir * 16f * uiScale;
                    hoverColor = col;
                }
            }

            // Centre hub where the pointers start.
            drawList.AddCircleFilled(center, 4.5f * uiScale, light);
            drawList.AddCircle(center, 4.5f * uiScale, dark, 0, 1.5f * uiScale);

            if (hoverLabel != null)
            {
                float pillH = 18f * uiScale;
                float w = MathF.Max(pillH, ImGui.CalcTextSize(hoverLabel).X + 8f * uiScale);
                float cx = Math.Clamp(hoverAt.X, w * 0.5f + 2f, MathF.Max(w * 0.5f + 2f, display.X - w * 0.5f - 2f));
                float top = Math.Clamp(hoverAt.Y - pillH * 0.5f, 2f, MathF.Max(2f, display.Y - pillH - 2f));
                DrawPill(drawList, hoverLabel, cx, top, OffscreenPointerBackground, hoverColor, uiScale);
            }
        }

        private static Vector2 GetLineRectangleIntersection(Vector2 lineStart, Vector2 rectCenter, Vector2 rectMin, Vector2 rectMax)
        {
            if (lineStart.X >= rectMin.X && lineStart.X <= rectMax.X &&
                lineStart.Y >= rectMin.Y && lineStart.Y <= rectMax.Y)
                return lineStart;

            Vector2 direction = rectCenter - lineStart;

            float dirX = direction.X == 0 ? 1e-6f : direction.X;
            float dirY = direction.Y == 0 ? 1e-6f : direction.Y;

            float tMinX = (rectMin.X - lineStart.X) / dirX;
            float tMaxX = (rectMax.X - lineStart.X) / dirX;
            float tMinY = (rectMin.Y - lineStart.Y) / dirY;
            float tMaxY = (rectMax.Y - lineStart.Y) / dirY;

            if (tMinX > tMaxX)
                (tMaxX, tMinX) = (tMinX, tMaxX);

            if (tMinY > tMaxY)
                (tMaxY, tMinY) = (tMinY, tMaxY);

            float tEnter = Math.Max(tMinX, tMinY);
            float tExit = Math.Min(tMaxX, tMaxY);

            if (tEnter > tExit || tEnter < 0)
                return rectCenter;

            float t = Math.Min(tEnter, 1.0f);

            return lineStart + direction * t;
        }

        private static Vector2 OffsetPointOutsideRect(Vector2 borderPoint, Vector2 rectCenter, float distance)
        {
            var dir = borderPoint - rectCenter;
            float lenSq = dir.X * dir.X + dir.Y * dir.Y;
            if (lenSq< 1e-6f)
                return borderPoint;
            dir /= MathF.Sqrt(lenSq);

            return borderPoint + dir* distance;
        }

        private void MoveMapGroup(int index, int direction)
        {
            if (index < 0 || index >= Settings.MapGroups.Count)
                return;

            int to = index + direction;
            if (to < 0 || to >= Settings.MapGroups.Count)
                return;

            var item = Settings.MapGroups[index];
            Settings.MapGroups.RemoveAt(index);
            Settings.MapGroups.Insert(to, item);
        }

        private void DeleteMapGroup(int index)
        {
            if (index < 0 || index >= Settings.MapGroups.Count)
                return;

            Settings.MapGroups.RemoveAt(index);
        }

        private static void ColorSwatch(string label, ref Vector4 color)
        {
            if (ImGui.ColorButton(label, color))
                ImGui.OpenPopup(label);

            if (ImGui.BeginPopup(label))
            {
                ImGui.ColorPicker4(label, ref color);
                ImGui.EndPopup();
            }
        }

        private static bool TriangleButton(string id, float buttonSize, Vector4 color, bool isUp)
        {
            var pressed = ImGui.Button(id, new Vector2(buttonSize, buttonSize));
            var drawList = ImGui.GetWindowDrawList();
            var pos = ImGui.GetItemRectMin();
            var triSize = buttonSize * 0.5f;
            var center = new Vector2(pos.X + buttonSize * 0.5f, pos.Y + buttonSize * 0.5f);

            Vector2 p1, p2, p3;
            if (isUp)
            {
                p1 = new Vector2(center.X, center.Y - triSize * 0.5f);
                p2 = new Vector2(center.X - triSize * 0.5f, center.Y + triSize * 0.5f);
                p3 = new Vector2(center.X + triSize * 0.5f, center.Y + triSize * 0.5f);
            }
            else
            {
                p1 = new Vector2(center.X - triSize * 0.5f, center.Y - triSize * 0.5f);
                p2 = new Vector2(center.X + triSize * 0.5f, center.Y - triSize * 0.5f);
                p3 = new Vector2(center.X, center.Y + triSize * 0.5f);
            }

            drawList.AddTriangleFilled(p1, p2, p3, ImGuiHelper.Color(color));

            return pressed;
        }

        private static void EnsureProcessHandle()
        {
            int pid = (int)Core.Process.Pid;
            if (Handle == IntPtr.Zero)
            {
                Handle = ProcessMemoryUtilities.Managed.NativeWrapper.OpenProcess(
                               ProcessMemoryUtilities.Native.ProcessAccessFlags.Read, pid);
                _handlePid = pid;

                return;
            }

            if (_handlePid != pid)
            {
                CloseAndResetHandle();
                Handle = ProcessMemoryUtilities.Managed.NativeWrapper.OpenProcess(
                               ProcessMemoryUtilities.Native.ProcessAccessFlags.Read, pid);
                _handlePid = pid;
            }
        }

        private static void CloseAndResetHandle()
        {
            if (Handle != IntPtr.Zero)
            {
                CloseHandle(Handle);
                Handle = IntPtr.Zero;
            }
            _handlePid = 0;
        }

        public static T Read<T>(IntPtr address) where T : unmanaged
        {
            if (address == IntPtr.Zero)
                return default;

            EnsureProcessHandle();
            T result = default;
            ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemory(Handle, address, ref result);

            return result;
        }

        private static bool TryVectorCount<T>(in StdVector vector, out int count)
            where T : unmanaged
        {
            count = 0;
            if (vector.First == IntPtr.Zero || vector.Last == IntPtr.Zero)
                return false;

            long bytes = vector.Last.ToInt64() - vector.First.ToInt64();
            if (bytes <= 0)
                return false;

            int stride = Marshal.SizeOf<T>();
            if (stride <= 0 || (bytes % stride) != 0)
                return false;

            long c = bytes / stride;
            if (c <= 0 || c > 100000)
                return false;

            count = (int)c;

            return true;
        }

        private static T ReadVectorAt<T>(in StdVector vector, int index)
            where T : unmanaged
        {
            int stride = Marshal.SizeOf<T>();
            var addr = IntPtr.Add(vector.First, index * stride);

            return Read<T>(addr);
        }

        // MSVC std::wstring (SSO): length @ +0x10, capacity @ +0x18; chars inline @ +0x00 while
        // capacity < 8, otherwise +0x00 is the heap buffer pointer. Same layout the game uses for
        // UI label text (see docs/uitree-guide.md).
        private static string ReadGameWString(IntPtr address)
        {
            if (address == IntPtr.Zero)
                return string.Empty;

            long len = Read<long>(IntPtr.Add(address, 0x10));
            long cap = Read<long>(IntPtr.Add(address, 0x18));
            if (len <= 0 || len > 2048 || cap < len)
                return string.Empty;

            var src = cap >= 8 ? Read<IntPtr>(address) : address;
            return src == IntPtr.Zero ? string.Empty : ReadWideString(src, (int)len);
        }

        // Session-dedup of ritual snapshots already written (signature → skip re-append).
        private readonly HashSet<string> ritualLogSeen = new();
        private bool ritualLogHeaderDone;

        // grid -> predicted first Rite mod for the current line's next candidates (see BuildRitualPredictions).
        private static readonly Dictionary<StdTuple2D<int>, string> EmptyRitualPredictions = new();
        private Dictionary<StdTuple2D<int>, string> ritualPredictions = EmptyRitualPredictions;
        // Node under the cursor (accessible/completed only) — the hypothetical START for the
        // pre-click ritual chain while no node is committed yet. One-frame lag by design:
        // predictions build before the node pass hit-tests the cursor.
        private StdTuple2D<int>? ritualHoverGrid;

        // Reads the committed line grids (panel+0x660) as (x,y) int pairs.
        private static List<StdTuple2D<int>> ReadGridVector(IntPtr vecAddr)
        {
            var result = new List<StdTuple2D<int>>();
            var vec = Read<StdVector>(vecAddr);
            if (vec.First == IntPtr.Zero || vec.Last == IntPtr.Zero)
                return result;
            long bytes = vec.Last.ToInt64() - vec.First.ToInt64();
            if (bytes <= 0 || bytes % 8 != 0 || bytes > 8 * 64)
                return result;
            int n = (int)(bytes / 8);
            for (int i = 0; i < n; i++)
                result.Add(Read<StdTuple2D<int>>(IntPtr.Add(vec.First, i * 8)));
            return result;
        }

        // Read the panel's precomputed next-candidate table (panel+0x590) into a map
        // node(x,y) -> its raw candidate list (up to 5, (0,0) sentinels dropped). The table is what
        // AtlasPanel_ritualLineNextCandidates looks up; the roll's candIdx is a node's rank among the
        // frontier's candidates. We read the whole span in one cross-process read and parse locally.
        // Cache: the neighbour table is static per atlas instance, so re-read only when its backing
        // vector changes (atlas reload). Keyed by the (begin, end) pointer pair — begin alone can
        // collide when the allocator reuses the base address for a different atlas's table.
        private static IntPtr candTableCacheBegin = IntPtr.Zero;
        private static IntPtr candTableCacheEnd = IntPtr.Zero;
        // Span already re-read once because a frontier lookup missed (see below) — a legit
        // dead-end frontier must not force a full re-read every frame.
        private static IntPtr candTableHealedBegin = IntPtr.Zero;
        private static IntPtr candTableHealedEnd = IntPtr.Zero;
        private static Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> candTableCache;

        private static Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> ReadCandidateTable(
            IntPtr panel, StdTuple2D<int>? frontier = null)
        {
            var map = new Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>>(GridEq);
            if (panel == IntPtr.Zero)
                return map;
            var begin = Read<IntPtr>(IntPtr.Add(panel, PanelCandTableBeginOffset));
            var end = Read<IntPtr>(IntPtr.Add(panel, PanelCandTableEndOffset));
            if (begin == IntPtr.Zero || end == IntPtr.Zero)
                return map;
            if (begin == candTableCacheBegin && end == candTableCacheEnd && candTableCache != null)
            {
                // Self-heal a stale cache: the line's frontier node always belongs to its own
                // atlas's table, so a miss means the cache was filled from another atlas instance
                // (pointer reuse) or from a not-yet-populated load frame. Drop it and re-read —
                // at most once per table span.
                bool healedThisSpan = begin == candTableHealedBegin && end == candTableHealedEnd;
                if (frontier == null || healedThisSpan || candTableCache.ContainsKey(frontier.Value))
                    return candTableCache;
                candTableCache = null;
                candTableHealedBegin = begin;
                candTableHealedEnd = end;
            }
            long bytes = end.ToInt64() - begin.ToInt64();
            // The live table is ~4k nodes; allow up to 64k entries. Must be a whole number of entries.
            if (bytes <= 0 || bytes % CandTableEntryStride != 0 || bytes > CandTableEntryStride * 65536L)
                return map;
            int n = (int)(bytes / CandTableEntryStride);

            EnsureProcessHandle();
            byte[] buf = new byte[bytes];
            if (!ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemoryArray(Handle, begin, buf))
                return map;

            bool anyCands = false;
            for (int e = 0; e < n; e++)
            {
                int o = e * CandTableEntryStride;
                int nx = BitConverter.ToInt32(buf, o + 0);
                int ny = BitConverter.ToInt32(buf, o + 4);
                var cands = new List<StdTuple2D<int>>(CandTableMaxCandidates);
                for (int c = 0; c < CandTableMaxCandidates; c++)
                {
                    int co = o + 8 + c * 12;      // ints [2..], 3 per candidate (x,y,extra)
                    int cx = BitConverter.ToInt32(buf, co + 0);
                    int cy = BitConverter.ToInt32(buf, co + 4);
                    if (cx == 0 && cy == 0)
                        continue;                 // empty slot sentinel
                    cands.Add(new StdTuple2D<int> { X = cx, Y = cy });
                }
                if (cands.Count > 0)
                    anyCands = true;
                map[new StdTuple2D<int> { X = nx, Y = ny }] = cands;
            }
            // On an atlas-load frame the vector can exist while its entries are still zero-filled —
            // every slot parses as the (0,0) sentinel. Never cache that: the begin/end pointers
            // won't change afterwards, so the garbage would stick until a GH restart.
            if (anyCands)
            {
                candTableCacheBegin = begin;
                candTableCacheEnd = end;
                candTableCache = map;
            }
            return map;
        }

        // ── Ritual Rite-mod PREDICTION (reversed client-side roll). See obsidian poe2/Ritual.md ──
        // The game rolls each line node's Rite mods CLIENT-SIDE and deterministically. We reproduce
        // the roll so a candidate's mods can be shown BEFORE it is committed. Validated exact for the
        // first mod (single-mod nodes 6/6).

        // TinyMT32 exactly as the game uses it (mat1/mat2/tmat below). init_by_array over 4 u32 seed
        // words + an 8-step jump; then a tempered draw. Bit-exact vs TinyMT_seedAndJump (14156b620),
        // next32 (1404e16d0) and randBelow (1404e17a0). NOTE the state transition is the binary's form
        // (x>>1 / s3<<1), which differs from reference TinyMT (x<<1 / y>>1).
        private static class TinyMt32
        {
            private const uint MAT1 = 0x8f7011eeu, MAT2 = 0xfc78ff1fu, TMAT = 0x3793fdffu;

            // seed+jump; returns the 4-word state [s0,s1,s2,s3] (the binary's counter is unused here).
            public static uint[] Seed(uint w0, uint w1, uint w2, uint w3)
            {
                uint[] s = { 0x40336052u, 0xCFA3723Cu, 0x3CAC5F71u, 0x3793FDFFu }; // post-pre-step consts
                uint[] w = { w0, w1, w2, w3 };
                int r = 1;
                for (int i = 0; i < 4; i++)              // absorb 4 words (ini_func1)
                {
                    int a = (r + 1) & 3, b = r & 3, c = (r + 3) & 3;
                    uint x = s[a] ^ s[c] ^ s[b];
                    uint h = ((x >> 27) ^ x) * 0x19660Du;
                    s[a] += h;
                    uint h2 = h + w[i] + (uint)r;
                    s[(r + 2) & 3] += h2;
                    s[b] = h2;
                    r = a;
                }
                for (int k = 0; k < 3; k++)              // 3 mix rounds (ini_func1, no input)
                {
                    int a = (r + 1) & 3, b = r & 3, c = (r + 3) & 3;
                    uint x = s[a] ^ s[c] ^ s[b];
                    uint h = ((x >> 27) ^ x) * 0x19660Du;
                    uint h2 = h + (uint)r;
                    s[a] += h;
                    s[(r + 2) & 3] += h2;
                    s[b] = h2;
                    r = a;
                }
                for (int k = 0; k < 4; k++)              // 4 finalization blocks (ini_func2)
                {
                    int a = (r + 1) & 3, b = r & 3, c = (r + 3) & 3;
                    uint x = s[c] + s[a] + s[b];
                    x = ((x >> 27) ^ x) * 0x5D588B65u;
                    uint y = x - (uint)r;
                    s[a] ^= x;
                    s[(r + 2) & 3] ^= y;
                    s[b] = y;
                    r = a;
                }
                for (int k = 0; k < 8; k++) NextState(s); // jump
                return s;
            }

            private static void NextState(uint[] s)
            {
                uint x = (s[0] & 0x7fffffffu) ^ s[1] ^ s[2];
                uint t = s[3] ^ (s[3] << 1);
                x = (x >> 1) ^ x ^ t;
                uint mag = (x & 1) != 0 ? 0xffffffffu : 0u;
                uint oldS1 = s[1], oldS2 = s[2];
                s[0] = oldS1;
                s[1] = (mag & MAT1) ^ oldS2;
                s[2] = (mag & MAT2) ^ (x << 10) ^ t;
                s[3] = x;
            }

            // one tempered 32-bit output; advances the state (== next32 inner body).
            public static uint Draw(uint[] s)
            {
                uint oldS1 = s[1], oldS2 = s[2];
                uint x = (s[0] & 0x7fffffffu) ^ s[1] ^ s[2];
                uint t = s[3] ^ (s[3] << 1);
                x = (x >> 1) ^ x ^ t;
                uint mag = (x & 1) != 0 ? 0xffffffffu : 0u;
                uint newS2 = (mag & MAT2) ^ (x << 10) ^ t;
                s[0] = oldS1;
                s[1] = (mag & MAT1) ^ oldS2;
                s[2] = newS2;
                s[3] = x;
                uint v = (newS2 >> 8) + oldS1;
                uint magt = (v & 1) != 0 ? 0xffffffffu : 0u;
                return (magt & TMAT) ^ v ^ x;
            }

            // unbiased r in [0,n) with the binary's rejection (bits=32, mask=0xffffffff).
            public static uint RandBelow(uint[] s, uint n)
            {
                if (n <= 1) return 0;
                const uint M = 0xffffffffu;
                while (true)
                {
                    uint r = Draw(s);
                    if (M / n <= r / n && M % n != n - 1) continue;
                    return r % n;
                }
            }
        }

        private sealed class RitualRow
        {
            public int Row { get; set; }
            public int W { get; set; }       // weighting
            public int Cond { get; set; }    // ConditionStat FK (0 = none); binary id = Cond-1
            public int Stat { get; set; }    // granted Stat1 FK — 2nd-pick dup exclusion (0 = none)
            public string Text { get; set; }
        }
        private sealed class RitualPoolFile { public List<RitualRow> Rows { get; set; } }
        private static List<RitualRow> ritualPool;

        private void EnsureRitualPool()
        {
            if (ritualPool != null) return;
            try
            {
                var path = Path.Join(DllDirectory, "json", "ritualmods.json");
                ritualPool = File.Exists(path)
                    ? (JsonConvert.DeserializeObject<RitualPoolFile>(File.ReadAllText(path))?.Rows ?? new())
                    : new();
            }
            catch { ritualPool = new(); }
        }

        // Read the panel's active atlas stats (id -> value, value!=0 only). Chain from
        // ritualLineToggleNode: panel+X -> +0x1b0 -> +0x3a20 -> vector [+0x408 begin, +0x410 end],
        // stride 0x28 (10 int32): stat id @ +0x00, value @ +0x08. Gates the reservoir pool and gives
        // the line length (5 + map_ritual_rite_additional_maps, runtime stat id 0x670d).
        //
        // The first hop is a field of the panel, which is a UiElement, so 0.5.5's -0x18 of everything
        // after UiElementBase.ParentPtr applies: 0x320 -> 0x308. It was a raw literal and got missed
        // when the named panel offsets were shifted. Both are probed and the read self-validates
        // (a wrong base yields either null or a span that is not a whole number of 0x28 entries),
        // so this keeps working whichever base is live.
        // patch 2026-12-17: ritualLineToggleNode reads it at panel+0x310 (wchar* +0x188).
        private static readonly int[] RitualStatsBaseOffsets = { 0x310, 0x308, 0x320 };

        private static Dictionary<int, int> ReadRitualStats(IntPtr panel)
        {
            foreach (var baseOffset in RitualStatsBaseOffsets)
            {
                var got = ReadRitualStatsAt(panel, baseOffset);
                if (got.Count > 0) return got;
            }
            return new Dictionary<int, int>();
        }

        private static Dictionary<int, int> ReadRitualStatsAt(IntPtr panel, int baseOffset)
        {
            var stats = new Dictionary<int, int>();
            var o1 = Read<IntPtr>(IntPtr.Add(panel, baseOffset));
            if (o1 == IntPtr.Zero) return stats;
            var o2 = Read<IntPtr>(IntPtr.Add(o1, 0x1b0));
            if (o2 == IntPtr.Zero) return stats;
            var holder = Read<IntPtr>(IntPtr.Add(o2, 0x3ca8));   // 1.0: 0x3aa0 -> 0x3ca8;   // 2026-11-07 patch: 0x3a20 -> 0x3aa0 (ritualLineToggleNode)
            if (holder == IntPtr.Zero) return stats;
            var begin = Read<IntPtr>(IntPtr.Add(holder, 0x418)); // 1.0: 0x408 -> 0x418
            var end = Read<IntPtr>(IntPtr.Add(holder, 0x420)); // 1.0: 0x410 -> 0x420
            if (begin == IntPtr.Zero || end == IntPtr.Zero) return stats;
            long bytes = end.ToInt64() - begin.ToInt64();
            if (bytes <= 0 || bytes % 0x28 != 0 || bytes > 0x28 * 8192L) return stats;
            int n = (int)(bytes / 0x28);
            EnsureProcessHandle();
            byte[] buf = new byte[bytes];
            if (!ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemoryArray(Handle, begin, buf))
                return stats;
            for (int e = 0; e < n; e++)
            {
                int id = BitConverter.ToInt32(buf, e * 0x28 + 0);
                int val = BitConverter.ToInt32(buf, e * 0x28 + 8);
                if (val != 0) stats[id] = val;
            }
            return stats;
        }

        // Whether a line node ALSO gets a second Rite mod: rand(100) < chance stat 0x670E
        // (map_ritual_rite_additional_modifier_chance_%, Stats.dat row 26381 in 0.5.5; was 0x670c),
        // on a separate deterministic stream seeded [lineId, committedCount, candIdx, salt] — the
        // salt appears ONLY in this coin flip, never in the mod-pick seed.
        private const int StatSecondModChance = 0x6686; // 1.0 (was 0x670e)
        private const uint SecondModCoinSalt = 0x91DA3AD9;
        private const string TwoModFilterOption = "[2 mods]";  // pseudo-entry in the reward dropdown

        private static bool PredictSecondModFlip(uint lineId, uint committedCount, uint candIdx, int chance)
        {
            if (chance <= 0)
                return false;
            if (chance >= 100)
                return true;
            var s = TinyMt32.Seed(lineId, committedCount, candIdx, SecondModCoinSalt);
            return TinyMt32.RandBelow(s, 100) < (uint)chance;
        }

        // One reservoir pass (seed modCount = 0 first mod / 1 second). The 2nd pass SKIPS —
        // no weight added, no draw — every row whose granted Stat the 1st pick already granted
        // (binary dup check FUN_14064cdc0 on the out-vector; currency trios share one stat so a
        // currency 1st mod blocks its whole trio). Validated 6/6 on logged two-mod nodes.
        private static RitualRow PredictModPass(uint lineId, uint committedCount, uint candIdx,
            uint modCount, List<RitualRow> pool, int grantedStat)
        {
            var s = TinyMt32.Seed(lineId, committedCount, candIdx, modCount);
            long total = 0; RitualRow sel = null;
            foreach (var row in pool)
            {
                if (grantedStat != 0 && row.Stat == grantedStat)
                    continue;
                total += row.W;
                if (TinyMt32.RandBelow(s, (uint)total) < (uint)row.W)
                    sel = row;
            }
            return sel;
        }

        // Game's AtlasPanel_ritualLineReachCheck (140b775f0), ported: a node may join the line
        // only if FROM it the line can still be extended to its full length through eligible
        // nodes (not committed / not already on the path / not blocked). The game refuses the
        // click otherwise — so dead-end branches must never be offered or rolled. `need` =
        // picks still required AFTER taking the node; first success short-circuits.
        private static bool RitualCanComplete(
            Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> candTable,
            HashSet<StdTuple2D<int>> blocked,
            StdTuple2D<int> node,
            HashSet<StdTuple2D<int>> visited,
            int need)
        {
            if (need <= 0)
                return true;
            if (!candTable.TryGetValue(node, out var raw))
                return false;
            foreach (var c in raw)
            {
                if (blocked.Contains(c) || visited.Contains(c))
                    continue;
                visited.Add(c);
                bool ok = RitualCanComplete(candTable, blocked, c, visited, need - 1);
                visited.Remove(c);
                if (ok)
                    return true;
            }

            return false;
        }

        // Both Rite mods for a candidate: first pick, then the deterministic coin flip, then the
        // second pick with the stat-dup exclusion. Second is null on single-mod nodes.
        private static (string First, string Second) PredictMods(uint lineId, uint committedCount,
            uint candIdx, List<RitualRow> pool, int secondChance)
        {
            var first = PredictModPass(lineId, committedCount, candIdx, 0, pool, 0);
            if (first == null)
                return (null, null);
            if (!PredictSecondModFlip(lineId, committedCount, candIdx, secondChance))
                return (first.Text, null);
            var second = PredictModPass(lineId, committedCount, candIdx, 1, pool, first.Stat);
            return (first.Text, second?.Text);
        }

        // ── "Select N maps" pick counter ─────────────────────────────────────────────────
        // While drawing the ritual line the game shows a header with how many maps can still
        // be picked (the first pick — the start node — consumes one). Authoritative live value,
        // so it overrides the computed 5 + additional-maps stat when readable.
        // GameUi → [22] → [2] → [0], leaf fp 0x502EE1, wstring at TextElementTextOffset (0.5.4: +0x4C0).
        private static readonly int[] RitualPickCounterPath = { 22, 2, 0 };
        private const uint RitualPickCounterFp = 0x502EE1;

        // Reads the counter as the first integer in the label text (locale-independent).
        // False when the element is absent/hidden/moved (index path or fp drifted) or the
        // number is implausible — callers fall back to the stat-derived line length.
        private static bool TryReadRitualPickCounter(out int remaining)
        {
            remaining = 0;
            var addr = Core.States.InGameStateObject.GameUi.Address;
            if (addr == IntPtr.Zero)
                return false;
            foreach (var idx in RitualPickCounterPath)
            {
                addr = Read<UiElement>(addr).GetChildAddress(idx);
                if (addr == IntPtr.Zero)
                    return false;
            }

            var leaf = Read<UiElement>(addr);
            if ((leaf.Flags & ~IsVisibleMask) != (RitualPickCounterFp & ~IsVisibleMask)
                || (leaf.Flags & IsVisibleMask) == 0)
                return false;

            var text = ReadGameWString(IntPtr.Add(addr, TextElementTextOffset));
            if (string.IsNullOrEmpty(text))
                return false;
            int n = 0;
            bool seen = false;
            foreach (var ch in text)
            {
                if (ch >= '0' && ch <= '9') { n = (n * 10) + (ch - '0'); seen = true; }
                else if (seen) break;
            }

            if (!seen || n <= 0 || n > 30)
                return false;
            remaining = n;
            return true;
        }

        // Line-length atlas stat. Runtime stat id = Stats.dat row + 1 (confirmed live in 0.5.5:
        // token 0x65D1 == row 26064 map_is_rite_of_the_nameless). 0.5.5 moved
        // map_ritual_rite_additional_maps from row 26378 to 26380, so 0x670b -> 0x670d; the old id
        // now names arbiter_of_divinity_player_divinity.
        private const int StatAdditionalMaps = 0x6685; // 1.0 (was 0x670d)
        private const int RitualBaseLineLength = 5;   // AtlasPanel_ritualLineToggleNode: stat + 5
        private const int RitualMaxLookaheadDepth = 16;
        private const int RitualMaxPredictNodes = 4000;

        // Cache: predictions only change when the line state (id + committed set) changes.
        private string ritualPredSig;
        private Dictionary<StdTuple2D<int>, string> ritualPredCache = EmptyRitualPredictions;

        // Predict the Rite mods for EVERY node the ritual line can still reach from its current
        // frontier, up to the line's max length.
        // Each node's mod is rolled for the path that reaches it (committedCount = base + depth;
        // candIdx = its rank among the frontier's candidates minus the committed path). Returns
        // grid -> predicted first-mod text. Cached per line-state.
        private Dictionary<StdTuple2D<int>, string> BuildRitualPredictions(IntPtr panel)
        {
            if (panel == IntPtr.Zero) return EmptyRitualPredictions;
            EnsureRitualPool();
            if (ritualPool == null || ritualPool.Count == 0) return EmptyRitualPredictions;

            // Hover preview ONLY, and only BEFORE the first node is picked: once the line has a
            // start (committed, or clicked-but-unconfirmed pending), the planner window owns the
            // route display and the always-on green chain would just be noise on the atlas.
            var committed = ReadGridVector(IntPtr.Add(panel, PanelCommittedVecOffset));
            int committedReal = committed.Count;   // before a hypothetical start is inserted
            if (committed.Count > 0)
                return EmptyRitualPredictions;
            // Pre-click chain. The first click adds no randomness: lineId and the candidate
            // table exist before the line starts, and the start node itself is never rolled
            // (ritualLineToggleNode's empty-committed branch just adds it to pending). So the
            // whole chain from a hypothetical (hovered) start is already determined. Only while
            // the game is actually in ritual line mode.
            if (Read<byte>(IntPtr.Add(panel, PanelLineModeOffset)) == 0)
                return EmptyRitualPredictions;
            // patch 2026-12-17: panel+0x698 holds the game's set of valid line STARTS (the nodes
            // drawn with the purple waves; 53 live with nothing clicked) — a hovered node outside
            // it can't start the line, so it gets no prediction.
            var starts = ReadGridVector(IntPtr.Add(panel, PanelPendingVecOffset));
            if (this.ritualHoverGrid is { } start
                && (starts.Count == 0 || starts.Exists(g => g.X == start.X && g.Y == start.Y)))
                committed.Add(start);
            else
                return EmptyRitualPredictions;

            uint lineId = Read<uint>(IntPtr.Add(panel, PanelLineIdOffset));

            // Signature — reuse the cached chain unless the line changed.
            var sb = new StringBuilder();
            sb.Append(lineId);
            foreach (var g in committed) sb.Append(';').Append(g.X).Append(',').Append(g.Y);
            var sig = sb.ToString();
            if (sig == ritualPredSig && ritualPredCache != null)
                return ritualPredCache;

            var result = new Dictionary<StdTuple2D<int>, string>(GridEq);
            var candTable = ReadCandidateTable(panel, committed[committed.Count - 1]);
            var stats = ReadRitualStats(panel);

            var pool = new List<RitualRow>(ritualPool.Count);
            foreach (var row in ritualPool)
            {
                if (row.W <= 0) continue;
                // ConditionStat is a Stats.dat ROW; the panel's table is keyed by runtime id = row + 1.
                if (row.Cond == 0 || stats.ContainsKey(row.Cond + 1))
                    pool.Add(row);
            }

            int addlMaps = stats.TryGetValue(StatAdditionalMaps, out var am) ? am
                         : stats.TryGetValue(StatAdditionalMaps + 1, out var am2) ? am2 : 0;
            int lineLen = RitualBaseLineLength + Math.Max(0, addlMaps);
            int secondChance = stats.TryGetValue(StatSecondModChance, out var sc) ? sc
                             : stats.TryGetValue(StatSecondModChance + 1, out var sc2) ? sc2 : 0;
            // The in-game "Select N maps" header is the authoritative remaining-picks count
            // (assumed to decrement as nodes commit — the roll log records it for verification);
            // when readable it overrides the stat-derived length.
            if (TryReadRitualPickCounter(out var picksLeft))
                lineLen = committedReal + picksLeft;
            int maxDepth = Math.Min(RitualMaxLookaheadDepth, Math.Max(0, lineLen - committed.Count));

            // Nodes the line can never be drawn onto — the game's own reach-check rule:
            // completed (widget state ∉ {0,1}) or special-category map (RitualSpecial: the
            // dat-row field the game tests; uniques/towers/hideouts/citadels/bosses). The
            // maps.json tags stay as a fallback for a cache built before the toggle came on.
            // Blocked nodes KEEP their slot in the candidate rank space — the validated candIdx
            // model ranks the raw table minus committed only — but they get no predicted label
            // and the chain is not extended through them.
            var blocked = new HashSet<StdTuple2D<int>>(GridEq);
            foreach (var nd in nodeCache)
            {
                if (nd.State == AtlasNodeState.CompletedBase
                    || nd.RitualSpecial
                    || string.Equals(nd.MapInfo?.Type, "unique", StringComparison.OrdinalIgnoreCase)
                    || (nd.MapInfo?.HasTag("tower") ?? false)
                    || (nd.MapInfo?.HasTag("hideout") ?? false))
                    blocked.Add(nd.GridPosition);
            }

            if (pool.Count > 0 && maxDepth > 0)
            {
                var frontier = committed[committed.Count - 1];
                var visited = new HashSet<StdTuple2D<int>>(committed, GridEq);   // never revisit committed
                int budget = RitualMaxPredictNodes;
                // BFS by depth so each node is reached via its shallowest (most direct) path, giving
                // the committedCount/candIdx of that path. Recomputed live as the line is drawn, so the
                // chosen path stays exact; branches are a guide.
                var queue = new Queue<(StdTuple2D<int> node, HashSet<StdTuple2D<int>> cset, int depth)>();
                queue.Enqueue((frontier, new HashSet<StdTuple2D<int>>(committed, GridEq), 0));
                while (queue.Count > 0 && budget > 0)
                {
                    var (node, cset, depth) = queue.Dequeue();
                    if (depth >= maxDepth) continue;
                    if (!candTable.TryGetValue(node, out var raw) || raw.Count == 0) continue;
                    var cands = raw.Where(c => !cset.Contains(c))
                                   .OrderBy(c => c.X).ThenBy(c => c.Y).ToList();
                    uint cc = (uint)cset.Count;   // = committed.Count + depth
                    for (int i = 0; i < cands.Count; i++)
                    {
                        if (budget <= 0) break;
                        var cand = cands[i];
                        if (visited.Contains(cand)) continue;   // reached already via a shallower path
                        if (blocked.Contains(cand)) { visited.Add(cand); continue; }  // holds rank i, can't join
                        // Game reach check (ritualLineReachCheck 140b775f0): a node is clickable
                        // only if the line can still be COMPLETED through it — a dead-end branch
                        // is refused by the game and must not be labeled (its roll never happens).
                        var reachSet = new HashSet<StdTuple2D<int>>(cset, GridEq) { cand };
                        if (!RitualCanComplete(candTable, blocked, cand, reachSet, maxDepth - depth - 1))
                            continue;
                        visited.Add(cand);
                        var (first, second) = PredictMods(lineId, cc, (uint)i, pool, secondChance);
                        if (!string.IsNullOrEmpty(first))
                        {
                            result[cand] = second == null ? first : first + "\n" + second;
                            budget--;
                        }
                        var childSet = new HashSet<StdTuple2D<int>>(cset, GridEq) { cand };
                        queue.Enqueue((cand, childSet, depth + 1));
                    }
                }
            }

            ritualPredSig = sig;
            ritualPredCache = result;
            return result;
        }

        // ── "Head of the King Rewards" planner (ritual line mode, page mode 6) ────────────────────────
        // Enumerates every chain the ritual line can take from EVERY eligible start node at once
        // (or only from the committed frontier while a line is being drawn), with each node's
        // predicted first Rite mod (exact, same roll as BuildRitualPredictions but per-path).
        // Shown as a window with a persisted multi-select reward filter (a chain matches when ANY
        // selected reward is in it); a ticked chain draws a ray from the player to its start plus
        // the highlighted route with reward labels — that's how you find WHERE the rewards you
        // filtered for are. See obsidian poe2/Ritual.md.
        private sealed class PlannerChain
        {
            public string Key;                    // stable id: root-onward grids joined
            public List<StdTuple2D<int>> Nodes;   // root (start/frontier) + picked nodes
            public List<string> ShortMods;        // 1st mod per picked node (aligned with Nodes[i+1])
            public List<string> ShortMods2;       // 2nd mod per picked node (null = single-mod)
            public string PathLine;               // "Bastille  >  Headland  >  …"
            public string ModsLine;               // "+25% Tribute   -   Exalted Orbs x2 + Omen: … "
            public int Weight;                    // sum of user reward weights over the chain's mods
        }

        private readonly List<PlannerChain> plannerChains = new();
        private string plannerSig;
        private int plannerStartCount;                 // eligible start nodes in the last rebuild
        private bool plannerLineActive;                // committed non-empty: root = the line's frontier
        private readonly Dictionary<string, int> plannerSelected = new();  // chain key -> palette slot
        private int plannerEnumerated;                 // paths found (incl. beyond the caps)
        private bool plannerCapped;
        private static List<string> plannerRewardOptions;  // distinct ShortModLabel values of the pool
        // Reward-weight edits bump the version; the planner re-weighs + re-sorts its cached
        // chains when the versions diverge (so edits apply live without a full re-enumeration).
        private int plannerWeightsVersion;
        private int plannerChainsWeightsVersion = -1;

        private static readonly Vector4[] PlannerPalette =
        {
            new(1f, 0.85f, 0.2f, 1f),   // yellow
            new(1f, 0.5f, 0.15f, 1f),   // orange
            new(1f, 0.3f, 0.3f, 1f),    // red
            new(0.3f, 0.85f, 1f, 1f),   // cyan
            new(0.45f, 1f, 0.45f, 1f),  // green
            new(0.9f, 0.45f, 1f, 1f),   // violet
        };
        private const int PlannerMaxPaths = 8192;  // global enumeration cap, fair-shared across starts
        private const int PlannerMaxRows = 200;    // rows drawn per frame (matches beyond it still counted)

        // Compact reward label for chain rows / route pills ("4 Exalted Orbs" → "Exalted Orbs x4").
        // Pattern-based over the known RitualAtlasLineMods texts; unknown texts pass through.
        private static readonly Dictionary<string, string> shortModCache = new();

        private static string ShortModLabel(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            if (shortModCache.TryGetValue(text, out var cached))
                return cached;

            string r;
            var m = System.Text.RegularExpressions.Regex.Match(text, @"^(\d+) (.+?Orbs?.*)$");
            if (m.Success)
                r = $"{m.Groups[2].Value} x{m.Groups[1].Value}";
            else if (text.StartsWith("Omen of ", StringComparison.OrdinalIgnoreCase))
                r = "Omen: " + text["Omen of ".Length..];
            else if (text.StartsWith("Contains a very rare Unique", StringComparison.OrdinalIgnoreCase))
                r = "Very Rare Unique";
            else if (text.StartsWith("Contains ", StringComparison.OrdinalIgnoreCase))
                r = text["Contains ".Length..];
            else if (text.Contains("additional pack", StringComparison.OrdinalIgnoreCase))
                r = "+Monster Packs";
            else if (text.Contains("no Cost the first time", StringComparison.OrdinalIgnoreCase))
                r = "+Free Reroll";
            else if (text.Contains("additional Favour reroll", StringComparison.OrdinalIgnoreCase))
                r = "+1 Reroll";
            else if (text.Contains("reduced Tribute", StringComparison.OrdinalIgnoreCase))
                r = "-Reroll Cost";
            else if (text.Contains("increased Tribute", StringComparison.OrdinalIgnoreCase))
                r = "+25% Tribute";
            else if (text.Contains("increased number of Favours", StringComparison.OrdinalIgnoreCase))
                r = "+Favours";
            else
                r = text;
            shortModCache[text] = r;
            return r;
        }

        private string GridDisplayName(StdTuple2D<int> g)
        {
            foreach (var nd in nodeCache)
                if (nd.GridPosition.Equals(g))
                    return nd.Drawable ? nd.MapName : $"({g.X},{g.Y})";
            return $"({g.X},{g.Y})";
        }

        // Every distinct reward the pool can roll, as the short labels the rows display —
        // the option list for the filter dropdown. Built once (the json pool is static).
        private void EnsureRewardOptions()
        {
            if (plannerRewardOptions != null)
                return;
            EnsureRitualPool();
            var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in ritualPool)
                if (row.W > 0 && !string.IsNullOrEmpty(row.Text))
                    set.Add(ShortModLabel(row.Text));
            plannerRewardOptions = set.ToList();
            // Pseudo-entry: match chains containing a two-mod node (both mods are predicted).
            plannerRewardOptions.Insert(0, TwoModFilterOption);
        }

        // Settings-window table of per-reward weights (shown while the planner toggle is on).
        // The planner sorts its route list by the summed weight of each chain's mods, highest
        // first, so weighted rewards float the best routes to the top. 0 (the default) keeps a
        // reward neutral; negatives push routes down. Stored sparsely (only nonzero).
        private void DrawRewardWeightsTable()
        {
            EnsureRewardOptions();
            ImGui.Indent();
            ImGui.TextUnformatted(this.L("atlas.ritual_weights", "Reward weights"));
            ImGuiHelper.ToolTip(this.L("atlas.ritual_weights_hint",
                "Planner routes are sorted by the sum of these weights over the route's predicted " +
                "rewards, highest first. 0 = neutral; negative pushes a route down the list."));
            if (ImGui.BeginChild("##ritualWeights", new Vector2(0, 240), ImGuiChildFlags.Borders))
            {
                if (ImGui.BeginTable("##ritualWeightsTable", 2,
                    ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
                {
                    ImGui.TableSetupColumn(this.L("atlas.weights_reward_col", "Reward"), ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn(this.L("atlas.weights_weight_col", "Weight"), ImGuiTableColumnFlags.WidthFixed, 220f);
                    ImGui.TableHeadersRow();
                    foreach (var opt in plannerRewardOptions)
                    {
                        if (opt == TwoModFilterOption)
                            continue;   // filter pseudo-entry, not a rollable reward
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(opt);
                        ImGui.TableNextColumn();
                        int w = Settings.RitualRewardWeights.TryGetValue(opt, out var cur) ? cur : 0;
                        ImGui.SetNextItemWidth(-1);
                        if (ImGui.InputInt($"##rw_{opt}", ref w))
                        {
                            if (w == 0)
                                Settings.RitualRewardWeights.Remove(opt);
                            else
                                Settings.RitualRewardWeights[opt] = w;
                            plannerWeightsVersion++;
                        }
                    }

                    ImGui.EndTable();
                }
            }

            ImGui.EndChild();
            ImGui.Unindent();
        }

        // Chain weight = sum of the user's reward weights over every predicted mod on the chain
        // (both mods of a two-mod node count). Recomputed + re-sorted only when the weights or
        // the chain set change; ordering is weight DESC, then the path text for stability.
        private void SortPlannerChains()
        {
            var weights = Settings.RitualRewardWeights;
            foreach (var c in plannerChains)
            {
                int w = 0;
                for (int k = 0; k < c.ShortMods.Count; k++)
                {
                    if (weights.TryGetValue(c.ShortMods[k], out var w1))
                        w += w1;
                    if (c.ShortMods2[k] != null && weights.TryGetValue(c.ShortMods2[k], out var w2))
                        w += w2;
                }

                c.Weight = w;
            }

            plannerChains.Sort((a, b) => a.Weight != b.Weight
                ? b.Weight.CompareTo(a.Weight)
                : string.Compare(a.PathLine, b.PathLine, StringComparison.OrdinalIgnoreCase));
            plannerChainsWeightsVersion = plannerWeightsVersion;
        }

        // Enumerate all chains from every root. Cached by (lineId, depth, committed, roots);
        // rebuilt when the committed line or the eligible-start set changes.
        private void BuildPlannerChains(IntPtr panel)
        {
            if (panel == IntPtr.Zero)
                return;
            EnsureRitualPool();
            if (ritualPool == null || ritualPool.Count == 0)
                return;

            // Roots: while a line is being drawn its committed frontier is the only root; before
            // the first pick EVERY node the line could start from (accessible, not blocked) is a
            // root, so the window lists the whole atlas worth of options at once — no hover
            // needed, the selected row's ray shows where that start is.
            var committed = ReadGridVector(IntPtr.Add(panel, PanelCommittedVecOffset));
            int committedReal = committed.Count;
            plannerLineActive = committedReal > 0;

            // Ineligible nodes (same game-rule set as BuildRitualPredictions — completed state
            // or special-category dat row): they keep their candIdx rank but can't join the
            // line — nor start it. Also grid → display name.
            var blocked = new HashSet<StdTuple2D<int>>(GridEq);
            var gridName = new Dictionary<StdTuple2D<int>, string>(nodeCache.Count, GridEq);
            var roots = new List<StdTuple2D<int>>();
            foreach (var nd in nodeCache)
            {
                gridName[nd.GridPosition] = nd.Drawable ? nd.MapName : "???";
                if (nd.State == AtlasNodeState.CompletedBase
                    || nd.RitualSpecial
                    || string.Equals(nd.MapInfo?.Type, "unique", StringComparison.OrdinalIgnoreCase)
                    || (nd.MapInfo?.HasTag("tower") ?? false)
                    || (nd.MapInfo?.HasTag("hideout") ?? false))
                    blocked.Add(nd.GridPosition);
                else if (!plannerLineActive && nd.State == AtlasNodeState.AccessibleNow)
                    roots.Add(nd.GridPosition);
            }

            if (plannerLineActive)
                roots.Add(committed[^1]);
            else
            {
                // Before the first pick the game itself lists the valid starts (panel+0x698, the
                // purple-wave nodes): use exactly those, not every accessible node.
                var starts = ReadGridVector(IntPtr.Add(panel, PanelPendingVecOffset));
                if (starts.Count > 0)
                {
                    var startSet = new HashSet<StdTuple2D<int>>(starts, GridEq);
                    roots.RemoveAll(g => !startSet.Contains(g));
                }
            }
            roots.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            plannerStartCount = roots.Count;
            if (roots.Count == 0)
            {
                plannerChains.Clear();
                plannerSig = null;
                return;
            }

            int prefixCount = plannerLineActive ? committedReal : 1;
            uint lineId = Read<uint>(IntPtr.Add(panel, PanelLineIdOffset));

            var stats = ReadRitualStats(panel);
            int addl = stats.TryGetValue(StatAdditionalMaps, out var am) ? am
                     : stats.TryGetValue(StatAdditionalMaps + 1, out var am2) ? am2 : 0;
            int lineLen = RitualBaseLineLength + Math.Max(0, addl);
            if (TryReadRitualPickCounter(out var picksLeft))
                lineLen = committedReal + picksLeft;
            int maxDepth = Math.Max(0, lineLen - prefixCount);
            int secondChance = stats.TryGetValue(StatSecondModChance, out var sc) ? sc
                             : stats.TryGetValue(StatSecondModChance + 1, out var sc2) ? sc2 : 0;

            var sigSb = new StringBuilder();
            sigSb.Append(lineId).Append('#').Append(maxDepth);
            foreach (var g in committed)
                sigSb.Append(';').Append(g.X).Append(',').Append(g.Y);
            foreach (var g in roots)
                sigSb.Append('|').Append(g.X).Append(',').Append(g.Y);
            var sig = sigSb.ToString();
            if (sig == plannerSig)
                return;
            plannerSig = sig;
            plannerChains.Clear();
            plannerEnumerated = 0;
            plannerCapped = false;

            var candTable = ReadCandidateTable(panel,
                plannerLineActive ? committed[^1] : (StdTuple2D<int>?)null);

            var pool = new List<RitualRow>(ritualPool.Count);
            foreach (var row in ritualPool)
            {
                if (row.W <= 0) continue;
                // ConditionStat is a Stats.dat ROW; the panel's table is keyed by runtime id = row + 1.
                if (row.Cond == 0 || stats.ContainsKey(row.Cond + 1))
                    pool.Add(row);
            }

            if (pool.Count == 0 || maxDepth <= 0)
            {
                PrunePlannerSelection();
                return;
            }

            // Every start shares the same lineId + pool, and a roll depends only on
            // (committedCount, candIdx) — memoized, the whole enumeration rolls ≤ ~40 times.
            var rollMemo = new Dictionary<(uint cc, uint ci), (string First, string Second)>();
            (string First, string Second) Roll(uint cc, uint ci)
            {
                if (!rollMemo.TryGetValue((cc, ci), out var t))
                    rollMemo[(cc, ci)] = t = PredictMods(lineId, cc, ci, pool, secondChance);
                return t;
            }

            // Fair share of the global cap per start, so a branchy early start can't starve
            // the rest of the atlas out of the list.
            int perStart = Math.Max(32, PlannerMaxPaths / roots.Count);
            int startEmitted = 0;

            var path = new List<StdTuple2D<int>>(prefixCount + maxDepth);
            var mods = new List<(string First, string Second)>();
            var visited = new HashSet<StdTuple2D<int>>(GridEq);

            void Emit()
            {
                // Game reach check (ritualLineReachCheck 140b775f0): a node is clickable only if
                // the line can still be completed through it — so a branch that dead-ends short
                // of full length can never be walked in-game and must not be listed.
                if (mods.Count < maxDepth)
                    return;
                plannerEnumerated++;
                if (plannerChains.Count >= PlannerMaxPaths || startEmitted >= perStart)
                {
                    plannerCapped = true;
                    return;
                }

                startEmitted++;

                var nodes = path.GetRange(prefixCount - 1, path.Count - prefixCount + 1);
                var keySb = new StringBuilder();
                var nameSb = new StringBuilder();
                foreach (var g in nodes)
                {
                    keySb.Append(g.X).Append(',').Append(g.Y).Append('|');
                    if (nameSb.Length > 0) nameSb.Append("  >  ");
                    nameSb.Append(gridName.TryGetValue(g, out var nm) ? nm : "???");
                }

                var shorts = new List<string>(mods.Count);
                var shorts2 = new List<string>(mods.Count);
                var modSb = new StringBuilder();
                for (int k = 0; k < mods.Count; k++)
                {
                    var s = ShortModLabel(mods[k].First);
                    var s2 = mods[k].Second == null ? null : ShortModLabel(mods[k].Second);
                    shorts.Add(s);
                    shorts2.Add(s2);
                    if (modSb.Length > 0) modSb.Append("   -   ");
                    modSb.Append(s);
                    if (s2 != null) modSb.Append(" + ").Append(s2);
                }

                plannerChains.Add(new PlannerChain
                {
                    Key = keySb.ToString(),
                    Nodes = nodes,
                    ShortMods = shorts,
                    ShortMods2 = shorts2,
                    PathLine = nameSb.ToString(),
                    ModsLine = modSb.ToString(),
                });
            }

            void Dfs(StdTuple2D<int> node, int depth)
            {
                if (depth >= maxDepth || plannerChains.Count >= PlannerMaxPaths
                    || startEmitted >= perStart)
                {
                    Emit();
                    return;
                }

                if (!candTable.TryGetValue(node, out var raw) || raw.Count == 0)
                {
                    Emit();
                    return;
                }

                var cands = raw.Where(c => !visited.Contains(c))
                               .OrderBy(c => c.X).ThenBy(c => c.Y).ToList();
                uint cc = (uint)(prefixCount + depth);
                bool any = false;
                for (int i = 0; i < cands.Count && plannerChains.Count < PlannerMaxPaths
                    && startEmitted < perStart; i++)
                {
                    var cand = cands[i];
                    if (blocked.Contains(cand))
                        continue;                 // holds rank i, but can't join the line
                    var roll = Roll(cc, (uint)i);
                    if (string.IsNullOrEmpty(roll.First))
                        continue;
                    any = true;
                    path.Add(cand);
                    mods.Add(roll);
                    visited.Add(cand);
                    Dfs(cand, depth + 1);
                    visited.Remove(cand);
                    mods.RemoveAt(mods.Count - 1);
                    path.RemoveAt(path.Count - 1);
                }

                if (!any)
                    Emit();
            }

            foreach (var root in roots)
            {
                path.Clear();
                mods.Clear();
                visited.Clear();
                if (plannerLineActive)
                {
                    path.AddRange(committed);
                    visited.UnionWith(committed);
                }
                else
                {
                    path.Add(root);
                    visited.Add(root);
                }

                startEmitted = 0;
                Dfs(root, 0);
                if (plannerChains.Count >= PlannerMaxPaths)
                    break;
            }

            this.SortPlannerChains();
            PrunePlannerSelection();
        }

        // Re-home selections whose chain key vanished. When the line advances ALONG a selected
        // route, the re-enumeration roots at the new frontier so the same remaining route gets a
        // shorter key (the old key minus its walked prefix) — carry the palette slot onto that
        // suffix chain instead of dropping it, so the highlight survives drawing the line.
        // Selections with no suffix heir (different start / route broken) are dropped.
        private void PrunePlannerSelection()
        {
            if (plannerSelected.Count == 0)
                return;
            var alive = new HashSet<string>(plannerChains.Count);
            foreach (var c in plannerChains)
                alive.Add(c.Key);
            var dead = plannerSelected.Keys.Where(k => !alive.Contains(k)).ToList();
            foreach (var k in dead)
            {
                var slot = plannerSelected[k];
                plannerSelected.Remove(k);

                string heir = null;
                foreach (var c in plannerChains)
                {
                    // Suffix match on whole "x,y|" tokens (guard against "12,3|" vs "2,3|").
                    if (c.Key.Length >= k.Length || !k.EndsWith(c.Key, StringComparison.Ordinal))
                        continue;
                    if (k[k.Length - c.Key.Length - 1] != '|')
                        continue;
                    if (plannerSelected.ContainsKey(c.Key))
                        continue;
                    if (heir == null || c.Key.Length > heir.Length)
                        heir = c.Key;
                }

                if (heir != null)
                    plannerSelected[heir] = slot;
            }
        }

        private int NextPaletteSlot()
        {
            var used = new HashSet<int>(plannerSelected.Values);
            for (int s = 0; ; s++)
                if (!used.Contains(s))
                    return s;
        }

        // Map overlay for the selected chains: a ray from the player marker to the chain's start,
        // the route polyline, and a reward pill at every picked node.
        private void DrawPlannerOverlay(ImDrawListPtr drawList, Vector2 playerLocation, float uiScale)
        {
            if (plannerSelected.Count == 0 || plannerChains.Count == 0)
                return;

            var needed = new HashSet<StdTuple2D<int>>(GridEq);
            foreach (var c in plannerChains)
                if (plannerSelected.ContainsKey(c.Key))
                    foreach (var g in c.Nodes)
                        needed.Add(g);
            if (needed.Count == 0)
                return;

            var centers = new Dictionary<StdTuple2D<int>, Vector2>(needed.Count, GridEq);
            foreach (var nd in nodeCache)
            {
                if (!needed.Contains(nd.GridPosition))
                    continue;
                var ub = ReadBaseCached(nd.Address);
                var sc = ComputeScalePair(in ub);
                var tl = GetLeafTopLeft(in ub);
                centers[nd.GridPosition] = tl + new Vector2(
                    ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y) * 0.5f;
            }

            drawList.ChannelsSetCurrent(ChannelLines);
            float th = MathF.Max(2f, 2.5f * uiScale);
            // The ray is a "where to go" pointer for far-off starts; once the start is near
            // (< 70% of the screen away — the route lines themselves are already in view)
            // it is just clutter, so only long rays draw.
            var disp = ImGui.GetIO().DisplaySize;
            float rayMinLen = 0.7f * MathF.Min(disp.X, disp.Y);
            foreach (var c in plannerChains)
            {
                if (!plannerSelected.TryGetValue(c.Key, out var slot))
                    continue;
                var col = ImGuiHelper.Color(PlannerPalette[slot % PlannerPalette.Length]);
                if (!centers.TryGetValue(c.Nodes[0], out var startC))
                    continue;
                if (Vector2.Distance(playerLocation, startC) >= rayMinLen)
                    drawList.AddLine(playerLocation, startC, col, th);   // ray to the chain's start

                // Ring on the start node — otherwise the route polyline has no readable direction.
                drawList.AddCircle(startC, 16f * uiScale, col, 0, th);
                drawList.AddCircle(startC, 20f * uiScale, col, 0, MathF.Max(1f, th * 0.5f));
                var prev = startC;
                for (int i = 1; i < c.Nodes.Count; i++)
                {
                    if (!centers.TryGetValue(c.Nodes[i], out var pc))
                        continue;
                    drawList.AddLine(prev, pc, col, th);
                    prev = pc;
                }
            }

            drawList.ChannelsSetCurrent(ChannelLabels);
            var pillBg = ImGuiHelper.Color(new Vector4(0.05f, 0.05f, 0.05f, 0.92f));
            foreach (var c in plannerChains)
            {
                if (!plannerSelected.TryGetValue(c.Key, out var slot))
                    continue;
                var colV = PlannerPalette[slot % PlannerPalette.Length];
                var col = ImGuiHelper.Color(colV);
                for (int i = 1; i < c.Nodes.Count; i++)
                {
                    if (!centers.TryGetValue(c.Nodes[i], out var pc))
                        continue;
                    var label = c.ShortMods2[i - 1] == null
                        ? c.ShortMods[i - 1]
                        : c.ShortMods[i - 1] + " + " + c.ShortMods2[i - 1];
                    var ts = ImGui.CalcTextSize(label);
                    var pad = new Vector2(4, 2) * uiScale;
                    var pos = new Vector2(pc.X - ts.X * 0.5f, pc.Y - ts.Y - 12f * uiScale);
                    drawList.AddRectFilled(pos - pad, pos + ts + pad, pillBg, 3f * uiScale);
                    drawList.AddRect(pos - pad, pos + ts + pad, col, 3f * uiScale);
                    drawList.AddText(pos, col, label);
                }
            }
        }

        // The planner window itself (normal-sized font — drawn outside the overlay FontScaleScope;
        // its own text scale is the user-set RitualPlannerFontScale).
        private void DrawPlannerWindow()
        {
            using var _ = new FontScaleScope(Math.Clamp(Settings.RitualPlannerFontScale, 0.5f, 3.0f));

            ImGui.SetNextWindowSize(new Vector2(760, 500), ImGuiCond.FirstUseEver);
            bool open = true;
            if (!ImGui.Begin(this.Loc.Title("atlas.planner_title", "Head of the king Rewards", "AtlasRitualPlanner"), ref open))
            {
                ImGui.End();
                return;
            }

            if (!open)
                Settings.ShowRitualPlanner = false;   // X closes until re-enabled in settings

            // Persisted reward filter: a multi-select dropdown over every reward the pool can
            // roll; a chain matches when ANY selected reward is in it. Stored as '|'-joined
            // short labels so it survives restarts.
            EnsureRewardOptions();
            if (plannerChainsWeightsVersion != plannerWeightsVersion)
                this.SortPlannerChains();   // weights edited in settings — re-rank the cached chains
            var selected = new HashSet<string>(
                (Settings.RitualRewardFilter ?? string.Empty)
                    .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
            string preview = selected.Count == 0
                ? this.L("atlas.planner_filter_hint", "filter by desired rewards (any match shows the path)…")
                : string.Join(", ", plannerRewardOptions.Where(selected.Contains));
            ImGui.SetNextItemWidth(MathF.Max(120f, ImGui.GetContentRegionAvail().X - 70f));
            bool filterChanged = false;
            if (ImGui.BeginCombo("##plannerFilter", preview, ImGuiComboFlags.HeightLargest))
            {
                foreach (var opt in plannerRewardOptions)
                {
                    bool on = selected.Contains(opt);
                    if (ImGui.Checkbox(opt, ref on))
                    {
                        if (on) selected.Add(opt);
                        else selected.Remove(opt);
                        filterChanged = true;
                    }
                }

                ImGui.EndCombo();
            }

            ImGui.SameLine();
            if (ImGui.Button(this.L("atlas.planner_clear", "Clear")) && selected.Count > 0)
            {
                selected.Clear();
                filterChanged = true;
            }

            if (filterChanged)
                Settings.RitualRewardFilter = string.Join("|", plannerRewardOptions.Where(selected.Contains));

            // Root summary: the drawn line's frontier, or how many possible starts are listed.
            if (plannerLineActive && plannerChains.Count > 0)
                ImGui.TextUnformatted($"{this.L("atlas.planner_start", "Start:")} {GridDisplayName(plannerChains[0].Nodes[0])}");
            else
                ImGui.TextDisabled($"{this.L("atlas.planner_starts", "Possible starts:")} {plannerStartCount}");

            // Filter + count, then rows.
            var visible = new List<PlannerChain>(Math.Min(plannerChains.Count, PlannerMaxRows));
            int matchTotal = 0;
            foreach (var c in plannerChains)
            {
                // Ticked chains always stay listed — a route being walked must not drop out when
                // the reward that matched the filter was on an already-committed node.
                bool isSelected = plannerSelected.ContainsKey(c.Key);
                if (!isSelected && selected.Count > 0)
                {
                    bool wantTwo = selected.Contains(TwoModFilterOption);
                    bool ok = false;
                    for (int k = 0; k < c.ShortMods.Count && !ok; k++)
                        ok = selected.Contains(c.ShortMods[k])
                            || (c.ShortMods2[k] != null
                                && (wantTwo || selected.Contains(c.ShortMods2[k])));

                    if (!ok)
                        continue;
                }

                matchTotal++;
                if (visible.Count < PlannerMaxRows)
                    visible.Add(c);
                else if (isSelected)
                    visible.Add(c);   // never row-cap a ticked chain out of sight
            }

            var counts = $"{this.L("atlas.planner_shown", "Shown:")} {visible.Count}"
                + (matchTotal > visible.Count ? $" ({this.L("atlas.planner_of", "of")} {matchTotal})" : string.Empty)
                + $"  |  {this.L("atlas.planner_chains", "chains:")} {plannerChains.Count}"
                + (plannerCapped ? $" ({this.L("atlas.planner_capped", "capped")})" : string.Empty);
            ImGui.TextDisabled(counts);
            ImGui.Separator();

            ImGui.BeginChild("##plannerRows");
            var modColor = new Vector4(0.45f, 0.75f, 1f, 1f);
            for (int i = 0; i < visible.Count; i++)
            {
                var c = visible[i];
                bool sel = plannerSelected.ContainsKey(c.Key);
                if (ImGui.Checkbox($"##plannerSel{i}", ref sel))
                {
                    if (sel)
                        plannerSelected[c.Key] = NextPaletteSlot();
                    else
                        plannerSelected.Remove(c.Key);
                }

                ImGui.SameLine();
                if (plannerSelected.TryGetValue(c.Key, out var slot))
                {
                    ImGui.ColorButton($"##plannerCol{i}", PlannerPalette[slot % PlannerPalette.Length],
                        ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop, new Vector2(14, 14));
                    ImGui.SameLine();
                }

                ImGui.BeginGroup();
                ImGui.TextUnformatted(c.PathLine);
                if (c.Weight != 0)
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled($"[{c.Weight:+0;-0}]");
                }

                ImGui.TextColored(modColor, c.ModsLine);
                ImGui.EndGroup();
                ImGui.Separator();
            }

            ImGui.EndChild();
            ImGui.End();
        }

        // RE ground-truth collector: snapshot the ritual atlas line to config/ritual_roll_log.jsonl.
        // One JSON line per distinct (lineId + committed grids + each line-node's rolled mod text)
        // state. Committed nodes carry posIdx = their index; the pending set are the next candidates
        // (posIdx = committed count). Only runs while a line exists, so idle frames cost one read.
        private void LogRitualSnapshot(IntPtr panel)
        {
            if (panel == IntPtr.Zero)
                return;

            var committed = ReadGridVector(IntPtr.Add(panel, PanelCommittedVecOffset));
            var pending = ReadGridVector(IntPtr.Add(panel, PanelPendingVecOffset));
            if (committed.Count == 0 && pending.Count == 0)
                return; // no active line — nothing to log

            uint lineId = Read<uint>(IntPtr.Add(panel, PanelLineIdOffset));

            // Precomputed next-candidate table: node(x,y) -> its raw ≤5 candidates. Lets the offline
            // solver reconstruct the exact candIdx (rank among a frontier's candidates), which the
            // clicked-only pending set can't (an unclicked candidate still shifts every rank).
            var candTable = ReadCandidateTable(panel,
                committed.Count > 0 ? committed[committed.Count - 1] : (StdTuple2D<int>?)null);
            List<int[]> CandsOf(StdTuple2D<int> g) =>
                candTable.TryGetValue(g, out var cs)
                    ? cs.Select(c => new[] { c.X, c.Y }).ToList()
                    : new List<int[]>();

            // grid → node address (from the already-built cache).
            var gridToAddr = new Dictionary<StdTuple2D<int>, IntPtr>(nodeCache.Count, GridEq);
            foreach (var nd in nodeCache)
                gridToAddr[nd.GridPosition] = nd.Address;

            var entries = new List<object>();
            void Collect(List<StdTuple2D<int>> grids, string vecName, int basePos)
            {
                for (int i = 0; i < grids.Count; i++)
                {
                    var g = grids[i];
                    string text = null;
                    if (gridToAddr.TryGetValue(g, out var addr) && addr != IntPtr.Zero)
                    {
                        var child = Read<IntPtr>(IntPtr.Add(addr, RitualModsChildOffset));
                        if (child != IntPtr.Zero)
                            text = ReadGameWString(IntPtr.Add(child, TextElementTextOffset));
                    }
                    entries.Add(new
                    {
                        vec = vecName,
                        idx = i,
                        posIdx = basePos + i,
                        x = g.X,
                        y = g.Y,
                        text = string.IsNullOrWhiteSpace(text) ? null : text,
                        cands = CandsOf(g),
                    });
                }
            }

            Collect(committed, "committed", 0);
            Collect(pending, "pending", committed.Count);

            // Only snapshots where at least one node has rolled text are useful ground truth.
            if (!entries.Any(e => ((dynamic)e).text != null))
                return;

            // The frontier ritualLineToggleNode enumerates from = the LAST committed node; its raw
            // candidate set is what the next clicked node is ranked within.
            var frontierCands = committed.Count > 0 ? CandsOf(committed[committed.Count - 1])
                                                    : new List<int[]>();

            // "Select N maps" header — logged to verify it really decrements per committed pick
            // (the prediction depth override assumes it does).
            int? pickCounter = TryReadRitualPickCounter(out var pc) ? pc : null;

            var snapshot = new
            {
                lineId,
                committedCount = committed.Count,
                pendingCount = pending.Count,
                pickCounter,
                frontierCands,
                entries,
            };

            // Signature = lineId + every (posIdx,x,y,text): dedup identical states across frames.
            var sig = new StringBuilder();
            sig.Append(lineId).Append('|').Append(committed.Count).Append('|').Append(pickCounter ?? -1);
            foreach (dynamic e in entries)
                sig.Append(';').Append(e.posIdx).Append(',').Append(e.x).Append(',').Append(e.y)
                   .Append('=').Append((string)e.text ?? "");
            if (!ritualLogSeen.Add(sig.ToString()))
                return;

            try
            {
                var dir = Path.GetDirectoryName(RitualRollLogPathname);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                if (!ritualLogHeaderDone && !File.Exists(RitualRollLogPathname))
                    File.AppendAllText(RitualRollLogPathname,
                        "// Ritual Rite-mod roll ground-truth. One JSON snapshot per line state.\n");
                ritualLogHeaderDone = true;
                File.AppendAllText(RitualRollLogPathname,
                    JsonConvert.SerializeObject(snapshot) + "\n");
            }
            catch { /* logging must never break the overlay */ }
        }

        public static string ReadWideString(nint address, int stringLength)
        {
            if (address == IntPtr.Zero || stringLength <= 0)
                return string.Empty;

            EnsureProcessHandle();
            byte[] result = new byte[stringLength * 2];
            ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemoryArray(Handle, address, result);

            return Encoding.Unicode.GetString(result).Split('\0')[0];
        }

        static bool IsPrintableUnicode(string str)
        {
            if (string.IsNullOrEmpty(str))
                return false;

            if (str.All(ch => ch == '?' || char.IsWhiteSpace(ch)))
                return false;

            foreach (var rune in str.EnumerateRunes())
            {
                if (rune.Value == 0xFFFD)
                    return false;

                var cat = Rune.GetUnicodeCategory(rune);
                switch (cat)
                {
                    case UnicodeCategory.Control:
                    case UnicodeCategory.Format:
                    case UnicodeCategory.Surrogate:
                    case UnicodeCategory.PrivateUse:
                    case UnicodeCategory.OtherNotAssigned:
                        return false;
                }
            }

            return true;
        }

        private static string NormalizeName(string s) =>
            string.IsNullOrWhiteSpace(s)
                ? s
                : CollapseWhitespace(s.Replace('\u00A0', ' ').Trim());

        private static string CollapseWhitespace(string s)
        {
            if (string.IsNullOrEmpty(s))
                return s;

            var sb = new StringBuilder(s.Length);
            bool prevSpace = false;
            foreach (var ch in s)
            {
                bool isSpace = char.IsWhiteSpace(ch);
                if (isSpace)
                {
                    if (!prevSpace) sb.Append(' ');
                }
                else
                {
                    sb.Append(ch);
                }
                prevSpace = isSpace;
            }

            return sb.ToString();
        }

        // Flags-fingerprint walk from GameUi to the atlas node-lists container — replaces the
        // fragile fixed-index walk (GetChild(25, 0, 6)) that broke between PoE2 patches. Path
        // verified live 2026-06 for build 0.5.x:
        //
        //   GameUi (fp 0x502EF0, ~123 children)
        //     └─ child fp 0x562EF5 — atlas panel container (~5 sibling matches, only the
        //                            IsVisible one continues the chain when atlas is open)
        //          └─ child fp 0x502EF1 — sub-container / gate (IsVisible toggles with panel)
        //               └─ child fp 0x502EF3 — node lists (direct parent of ~470 atlas nodes,
        //                                       each with fp 0x542EF3)
        //
        // Multiple siblings can match at each step (esp. step 0 has 5 candidates), so we
        // backtrack: try every matching child and recurse, keep the branch whose continuation
        // reaches a leaf with ≥ 1 atlas-node-fp child. Prefers visible candidates first so the
        // gate naturally picks the open instance.
        private const uint AtlasPanelFp = 0x00562EF5;
        private const uint AtlasGateFp = 0x00502EF1;
        private const uint AtlasNodeListFp = 0x00502EF3;
        // Controller layout only: a mid-container fp sitting between GameUi and the panel (it's also
        // the atlas map-node fp). Verified live for PoE2 0.5.x.
        private const uint AtlasMapNodeFp = 0x00542EF3;
        private const uint IsVisibleMask = 0x800u;

        // 0.5.5: the UiElement flag word moved 0x180 -> 0x168 (UiElementBase's tail lost 0x18).
        // Most of this plugin reads Flags through GameHelper's UiElementBaseOffset and so was
        // carried by the core fix, but three places read the word RAW off a child address to avoid
        // materialising a whole UiElement -- and those kept reading 0x180. That is what blanked the
        // overlay: HasAtlasNodeChild below is the TERMINAL check of the fingerprint walk, so with a
        // stale flag word no candidate container ever looked like a node list, GetAtlasPanelAddress
        // returned Zero, and DrawUI bailed at `!atlasUi.IsVisible` before reading a single node.
        // Nothing logged an error and the core's own node data was perfect the whole time.
        private const int NodeFlagsOffset = 0x168;

        // KB/Mouse: the panel is a DIRECT child of GameUi → Panel→Gate→NodeList (3 hops).
        // Controller: GameHelper auto-detects controller mode (InGameState.UiRootStructPtr == 0) and
        // swaps GameUi.Address to the gamepad UI manager (fp 0x502EF0); under it the SAME
        // Panel→Gate→NodeList triplet sits 3 levels deeper, reached by Gate→MapNode→Gate→Panel→
        // Gate→NodeList (6 hops, verified live 0.5.x). The fp tail is identical, so BOTH chains return
        // the same node-list container (fp 0x502EF3) the rest of the plugin treats as the panel address.
        private static readonly uint[] KbMouseChain = { AtlasPanelFp, AtlasGateFp, AtlasNodeListFp };
        private const int KbMouseGateStep = 1;            // the Gate, one level below the panel
        private static readonly uint[] ControllerChain =
            { AtlasGateFp, AtlasMapNodeFp, AtlasGateFp, AtlasPanelFp, AtlasGateFp, AtlasNodeListFp };
        private const int ControllerGateStep = 4;         // the Gate, one level below the panel

        private IntPtr GetAtlasPanelAddress()
        {
            var gameUi = Core.States.InGameStateObject.GameUi.Address;
            if (gameUi == IntPtr.Zero)
                return IntPtr.Zero;

            // Resolve via the active input layout first, then auto-fall back to the other so the panel
            // is found regardless. GH already auto-detects controller mode; the manual toggle force-ons
            // it as a safety override.
            bool controller = Core.GHSettings.EnableControllerMode || Settings.ControllerMode;
            var (primary, primaryGate, secondary, secondaryGate) = controller
                ? (ControllerChain, ControllerGateStep, KbMouseChain, KbMouseGateStep)
                : (KbMouseChain, KbMouseGateStep, ControllerChain, ControllerGateStep);

            var addr = WalkFp(gameUi, primary, primaryGate, 0);
            return addr != IntPtr.Zero ? addr : WalkFp(gameUi, secondary, secondaryGate, 0);
        }

        private UiElement GetAtlasPanelUi()
        {
            var addr = GetAtlasPanelAddress();
            return addr == IntPtr.Zero ? default : Read<UiElement>(addr);
        }

        private static IntPtr WalkFp(IntPtr parentAddr, uint[] fps, int gateStep, int step)
        {
            // Terminal step: the fp triplet Panel→Gate→NodeList is NOT unique to the endgame
            // atlas — the campaign world-map screen has a same-shaped visible branch whose leaf
            // holds a few non-node children, and reading atlas state (e.g. the ritual line-mode
            // byte at +0x637) off that stranger container yields garbage (planner window popping
            // up on an act map). A real atlas node list is recognized by its children.
            if (step == fps.Length)
                return HasAtlasNodeChild(parentAddr) ? parentAddr : IntPtr.Zero;

            var parent = Read<UiElement>(parentAddr);
            int n = parent.Length;
            if (n <= 0 || n > 5000)
                return IntPtr.Zero;

            uint target = fps[step] & ~IsVisibleMask;

            // Visible matches first, then non-visible — backtracking finds whichever branch
            // has a full continuation.
            for (int pass = 0; pass < 2; pass++)
            {
                bool wantVisible = pass == 0;
                for (int i = 0; i < n; i++)
                {
                    var childAddr = parent.GetChildAddress(i);
                    if (childAddr == IntPtr.Zero)
                        continue;
                    var child = Read<UiElement>(childAddr);
                    uint f = child.Flags;
                    if ((f & ~IsVisibleMask) != target)
                        continue;
                    bool visible = (f & IsVisibleMask) != 0;
                    if (visible != wantVisible)
                        continue;
                    if (step == gateStep && !visible)
                        continue;

                    var deeper = WalkFp(childAddr, fps, gateStep, step + 1);
                    if (deeper != IntPtr.Zero)
                        return deeper;
                }
            }
            return IntPtr.Zero;
        }

        // True when the container holds at least one atlas map node (fp 0x542EF3) or mist node
        // (fp 0x442EF3) among its first children — the leaf check that tells the real endgame
        // atlas node list apart from same-fp-shaped containers on other world-map pages. The
        // real list is ~470+ nodes, so scanning a small prefix is enough (and a loading-frame
        // list with no nodes yet is correctly rejected until it fills).
        private static bool HasAtlasNodeChild(IntPtr containerAddr)
        {
            var container = Read<UiElement>(containerAddr);
            // 0.5.5h: the list can open with 1000+ non-node widgets (fp 0x5026F0) before the first
            // map node, so scan the whole list; the loop still returns on the first node found.
            int n = Math.Min(container.Length, 30000);
            for (int i = 0; i < n; i++)
            {
                var childAddr = container.GetChildAddress(i);
                if (childAddr == IntPtr.Zero)
                    continue;
                uint f = Read<uint>(IntPtr.Add(childAddr, NodeFlagsOffset)) & ~IsVisibleMask;
                if (f == (AtlasMapNodeFp & ~IsVisibleMask) || f == (AtlasMistNodeFp & ~IsVisibleMask))
                    return true;
            }

            return false;
        }

        private static bool InventoryPanel()
        {
            var uiElement = Read<UiElement>(Core.States.InGameStateObject.GameUi.Address);
            var invetoryPanel = uiElement.GetChild(33);

            return invetoryPanel.IsVisible;
        }

        private static void CategorizeContents(IEnumerable<string> raws,
            Dictionary<string, ContentInfo> tagMap,
            Dictionary<string, ContentInfo> plainMap,
            out List<ContentInfo> flags,
            out List<ContentInfo> contents)
        {
            flags = [];
            contents = [];
            foreach (var raw in raws)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var info = MatchContent(NormalizeName(raw), tagMap, plainMap);
                if (info is null || !info.Show)
                    continue;

                if (info.IsFlag) flags.Add(info);
                else contents.Add(info);
            }
        }

        public static List<string> GetContentName(UiElement nodeUi)
            => GetContentNameFrom(nodeUi.GetChild(0).GetChild(0));

        // Same, from an already-resolved node[0][0] container.
        public static List<string> GetContentNameFrom(UiElement nodeUi)
        {
            const int ContentOffset = 0x290;
            var result = new List<string>();

            var len = nodeUi.Length;
            if (len <= 0)
                return result;

            for (int i = 0; i < len; i++)
            {
                var childAddr = nodeUi.GetChildAddress(i);
                var contentPtr = Read<IntPtr>(childAddr + ContentOffset);
                if (contentPtr == IntPtr.Zero)
                    continue;

                var contentName = ReadWideString(contentPtr, 64);
                if (string.IsNullOrWhiteSpace(contentName))
                    continue;

                result.Add(contentName);
            }

            return result;
        }

        // Number of content markers on a node = children of the content container node[0][0]
        // (each child is one badge: Essence/Breach/Ritual/Boss…). Reliable for ALL nodes incl.
        // off-screen/hidden ones — the badge element always exists even when its icon sub-widgets
        // aren't built. The exact content TYPE is NOT persisted (rolled from a per-node seed), so
        // only the count is surfaced here. See docs/re-findings.md §2.7.
        public static int GetContentCount(UiElement nodeUi)
        {
            nodeUi = nodeUi.GetChild(0);   // node[0]
            nodeUi = nodeUi.GetChild(0);   // node[0][0] = content container
            var len = nodeUi.Length;
            return len > 0 ? len : 0;
        }

        // Per-node content token → content name. A token is a u32 = (weight<<6)<<16 | LOW16-id, where
        // the LOW16 id = (Stats.dat row of the content's atlas display-stat) + 1 — the stable
        // per-content identifier. We KEY ON LOW16 (weight-independent): the same content shows up with
        // different weights (×1=0x0040_, ×2=0x0080_, ×3=0x00C0_, …) but always the same low16, so the
        // old full-u32 + per-weight-variant scheme was brittle and broke every patch.
        //
        // GENERATED from game data (2026-07-11, build 0.5.4BHF3), rule verified in Ghidra
        // (AtlasMapNodeWidget_ctor 140b143b0 → FUN_1423af640 = Stats-row+1):
        //   • EndgameMapContent.Stats[0] + 1 → Name  (covers boss, essence, azmeri, strongbox, mods…)
        //   • the 5 atlas mechanics OVERRIDE with their dedicated map_atlas_node_has_* display stat
        //     (delirium/abyss/ritual/incursion→"Vaal Beacons"/breach)
        //   • map_spawn_atlas_point_doodad_after_boss_kill → "(atlas skill point)" (suppressed marker)
        // Cross-checked on 8 nodes for the 0.5.4 build: boss 0x4C59, Delirium 0x6871, Abyss 0x6872,
        // Ritual 0x6873, Vaal Beacons 0x6874, Breach 0x6875, Notable Location 0x3A5E, skill-point
        // 0x65F7. ALL OF THOSE ARE STALE as of 0.5.5 — the table below is the regenerated one.
        //
        // The id is `Stats row + 1`, so every insertion into Stats shifts everything after it. 0.5.5
        // added 106 rows in several places, so the shift GROWS along the table: +1 by the boss, +2 by
        // the atlas-content block. Verified directly in the 0.5.5 Stats dump:
        //     row 19545 map_contains_powerful_map_boss   -> 0x4C5A  (was 0x4C59)
        //     row 26738 map_atlas_node_has_delirium      -> 0x6873  (0x6873 used to be Ritual)
        //     row 26740 map_atlas_node_has_ritual        -> 0x6875  (0x6875 used to be Breach)
        // and live on a node the player confirmed as Ritual, whose only token is 0x65D1 = row 26064
        // map_is_rite_of_the_nameless.
        //
        // DO NOT verify this table against GameHelper core's AtlasMapNode / AtlasMapNodeContent id
        // tables: those are a SEPARATE hardcoded copy carrying the 0.5.4 ids, so the effect
        // descriptions they hand out (and everything downstream of them, including McpBridge's
        // `effects` field) name 0.5.4 content for a 0.5.5 id. Reading them as ground truth is what
        // made this table look wrong when it is right; the client's own Stats rows are the source.
        //
        // REGENERATE PER PATCH (ids are Stats rows, which drift — e.g. Vaal Beacons 0x686D→0x6874 since
        // the previous build): re-dump EndgameMapContent.tsv + Stats.tsv and remap Stats[0]+1.
        // Caveat: a few shared building-block stats (e.g. the Azmeri base 0x0A8C) collapse to a single
        // name under low16 keying — a minor, rare mislabel. Unknown ids fall through to low16 hex.
        private static readonly Dictionary<uint, string> ContentTokenNames = new()
        {
            // 1.0: regenerated by gen_contenttokens.py from the 1.0 game_dat dump.
            [0x04CC] = "Affluent Armies",
            [0x0545] = "Wisdom's Teachings",
            [0x087E] = "Fleeing Exile",
            [0x08E0] = "Risen Sanguar",
            [0x094D] = "Monstrous Treasure",
            [0x094E] = "Power of Faith",
            [0x0A73] = "Spirit Migration",
            [0x1204] = "Scattered Essences",
            [0x1238] = "Behemoth's Bounty",
            [0x123F] = "Corrupted Mirage",
            [0x127B] = "Fragment of Immortality",
            [0x14F1] = "Ancient Trove",
            [0x1534] = "Headhunters",
            [0x1819] = "Abyss",
            [0x1BF0] = "Vaal Beacons",
            [0x202F] = "Echoes of Power",
            [0x2594] = "Advanced Tutelage",
            [0x2CA4] = "Delirium",
            [0x308B] = "Twice-Locked Boxes",
            [0x3127] = "Arcane Hordes",
            [0x3169] = "Surprising Alliances",
            [0x3284] = "Ritual",
            [0x3324] = "Expedition",
            [0x37A5] = "Azmeri Champion",
            [0x396A] = "Notable Location",
            [0x39FE] = "Extra Technique",
            [0x3CD7] = "Crystalised Twinning",
            [0x4B3A] = "Powerful Map Boss",
            [0x4D6E] = "Energized Ley Lines",
            [0x5368] = "Mirage of Riches",
            [0x5391] = "Battle Buddies",
            [0x54B9] = "Immured Fury",
            [0x5837] = "Overrun by the Abyssal",
            [0x5D1E] = "Breach",
            [0x5D1F] = "Irradiated",
            [0x5D4D] = "Scattered Stones",
            [0x5E54] = "Expert Armies",
            [0x5FE9] = "Breach Hive",
            [0x603D] = "Azmeri Energisation",
            [0x6067] = "Tight Pockets",
            [0x608A] = "Grand Mirror",
            [0x60FE] = "Twinned Terrors",
            [0x6140] = "Rites of the Rogues",
            [0x616C] = "Stolen Power",
            [0x6172] = "Large Congregation",
            [0x6195] = "Nature Shrines",
            [0x6256] = "Hunting Grounds",
            [0x62A3] = "Power Struggle",
            [0x62A6] = "Indomitable Essence",
            [0x62AB] = "Azmeri Bloodline",
            [0x62B9] = "Exceptional Find",
            [0x6445] = "Essence Trove",
            [0x6446] = "Spirit Guide",
            [0x6468] = "Water Influence",
            [0x6469] = "Mountain Influence",
            [0x646A] = "Grass Influence",
            [0x646B] = "Forest Influence",
            [0x646C] = "Swamp Influence",
            [0x646D] = "Desert Influence",
            [0x64A9] = "Persistent Devotion",
            [0x656F] = "(atlas skill point)",
            [0x66DF] = "Trialmaster's Trainee",
            [0x66E0] = "Sekhema's Student",
            [0x66E1] = "Gigantic Uprising",
            [0x66E2] = "Glimmering Mutation",
            [0x67D3] = "Sacred Spirit",
            [0x67F4] = "Delirium",
            [0x67F5] = "Abyss",
            [0x67F6] = "Ritual",
            [0x67F7] = "Vaal Beacons",
            [0x67F8] = "Breach",
            [0x6C73] = "Viridian Wildwood",
            [0x6C82] = "Abyssal Fissure",
            [0x7487] = "Karui Militia",
            [0x7488] = "Ezomyte Militia",
            [0x7489] = "Maraketh Militia",
            [0x748A] = "Karui Scouts",
            [0x748B] = "Ezomyte Scouts",
            [0x748C] = "Maraketh Scouts",
            [0x7497] = "Bloodbound Scouts",
            [0x74EC] = "Romira's Devoted",
            [0x74EF] = "War Supplies",
            [0x7514] = "Bloodbound Rogues",
            [0x7515] = "Bloodbound Feeder",
            [0x7533] = "Lattices of Blood",
            [0x7534] = "Blood Soaked Stones",
            [0x7535] = "Sanguine Stashes",
            [0x7537] = "Sovereignty of the Bloodbound",
            [0x75A6] = "Domain of Brambles",
            [0x75A7] = "Domain of Vermin",
            [0x75A8] = "Domain of the Chimera",
            [0x75A9] = "Domain of Hyenas",
            [0x75AA] = "Domain of Great Apes",
            [0x75AB] = "Domain of Plague",
            [0x75AC] = "Domain of Arachnoids",
            [0x75AD] = "Domain of Brine",
        };

        // Resolve a content token to its display name via its LOW16 id (see ContentTokenNames). Unknown
        // ids return the low16 hex so they stay visible for labeling / future mapping.
        public static string ResolveContentToken(uint token)
        {
            if (ContentTokenNames.TryGetValue(token & 0xFFFFu, out var name))
                return name;
            return (token & 0xFFFFu).ToString("X4");
        }

        // Read the per-node content tokens: the StdVector<u32> living directly on the atlas-node
        // UiElement at element+0x350 (begin) / +0x358 (end). Stable per content type (two
        // PowerfulMapBoss nodes give the identical vector). NOTE: populated only for VISIBLE
        // (rendered) nodes — culled/hidden nodes carry no tokens. See docs/re-findings.md §2.10.
        private const int ContentVecBeginOffset = 0x388;  // 1.0: 0x360 -> 0x388 (vtable at 0x380);  // 2026-11-07 patch: +0x10, verified live
        private const int ContentVecEndOffset = 0x390;
        private const int MaxContentTokens = 32;   // sanity cap (content lists are tiny)
        public static uint[] GetContentTokens(IntPtr nodeAddr)
        {
            if (nodeAddr == IntPtr.Zero)
                return System.Array.Empty<uint>();

            var begin = Read<IntPtr>(IntPtr.Add(nodeAddr, ContentVecBeginOffset));
            var end = Read<IntPtr>(IntPtr.Add(nodeAddr, ContentVecEndOffset));
            if (begin == IntPtr.Zero || end.ToInt64() <= begin.ToInt64())
                return System.Array.Empty<uint>();

            long bytes = end.ToInt64() - begin.ToInt64();
            int count = (int)(bytes / sizeof(uint));
            if (count <= 0 || count > MaxContentTokens)
                return System.Array.Empty<uint>();

            var tokens = new uint[count];
            EnsureProcessHandle();
            if (!ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemoryArray(Handle, begin, tokens))
                return System.Array.Empty<uint>();
            return tokens;
        }

        // ── Node map modifiers ───────────────────────────────────────────────────────────────────
        // The +0x350 vector is NOT a pool of content ids: it is std::vector<{u32 StatId; u32 Value}>
        // (stride 8) — the node's rolled MAP MODIFIERS, the same layout as the active zone's mod
        // vector (AreaInstance+0x150) and with the same off-by-one, `StatId = Stats.dat row + 1`.
        // A content marker is just a pair whose Value is 1 ("Area contains Expedition"); a pair with
        // Value != 1 is a numeric modifier and Value is the number the game's tooltip prints.
        // Verified live 0.5.5b: node 1214 ExpeditionLogBook_Tropical → (13473, 44) =
        // map_expedition_explosives_+% = "+44% increased number of Expedition explosives".
        // See obsidian poe2/Atlas.md §"Спец-модификаторы карт на нодах".
        //
        // Reading them as a flat u32 array (what this plugin used to do) makes every second word —
        // the VALUE — look like a content id, and throws the magnitude away.
        public static (uint Stat, int Value)[] GetNodeModStats(IntPtr nodeAddr)
            => DecodeModPairs(GetContentTokens(nodeAddr));

        private static readonly (uint Stat, int Value)[] NoModStats = System.Array.Empty<(uint, int)>();

        // Raw vector words (self-read path) → {StatId, Value} pairs. An odd word count means a torn
        // read, so the whole list is dropped rather than shifted by one.
        public static (uint Stat, int Value)[] DecodeModPairs(uint[] raw)
        {
            if (raw is not { Length: > 1 } || (raw.Length & 1) != 0)
                return NoModStats;

            var mods = new (uint, int)[raw.Length / 2];
            for (int i = 0; i < mods.Length; i++)
                mods[i] = (raw[i * 2] & 0xFFFFu, (int)raw[i * 2 + 1]);
            return mods;
        }

        // GameHelper's core reader hands out the same pairs already re-packed into its legacy
        // "token" shape, `(Value * 64) << 16 | StatId` (ImportantUiElements.ReadAtlasContentTokens) —
        // one word per modifier instead of two. Undo that when the node came from the core path.
        public static (uint Stat, int Value)[] DecodeCoreModStats(uint[] tokens)
        {
            if (tokens is not { Length: > 0 })
                return NoModStats;

            // Packed entries always carry a non-zero high word (Value >= 1 → Value*64 >= 64). An
            // all-zero high word means this core hands out the RAW pairs instead, so read them as
            // pairs rather than silently reporting every modifier as value 0.
            bool packed = false;
            foreach (var t in tokens)
            {
                if ((t >> 16) != 0)
                {
                    packed = true;
                    break;
                }
            }

            if (!packed)
                return DecodeModPairs(tokens);

            var mods = new (uint, int)[tokens.Length];
            for (int i = 0; i < tokens.Length; i++)
                mods[i] = (tokens[i] & 0xFFFFu, (int)((tokens[i] >> 16) / 64u));
            return mods;
        }

        // Stat ids alone, for the content-name resolution path (it only ever looks at the id).
        private static uint[] ModStatIds((uint Stat, int Value)[] mods)
        {
            if (mods is not { Length: > 0 })
                return System.Array.Empty<uint>();

            var ids = new uint[mods.Length];
            for (int i = 0; i < mods.Length; i++)
                ids[i] = mods[i].Stat;
            return ids;
        }

        // Read the class-2 (badge) content ids of a node: u32 at badge+0x188 for each badge child
        // under node[0][0] (the same container GetContentCount counts). The high word is a constant
        // 0x0002 category; the content type is the low 16 bits. Disjoint from the token vector
        // (a node carries EITHER tokens OR badges, never both). See docs/re-findings.md §2.10.3.
        private const int BadgeContentIdOffset = 0x188;
        private const int MaxBadges = 16;   // sanity cap (content lists are tiny)
        public static uint[] GetBadgeContentIds(UiElement nodeUi)
            => GetBadgeContentIdsFrom(nodeUi.GetChild(0).GetChild(0));   // node[0][0] = content container

        // Same, from an already-resolved node[0][0] container.
        public static uint[] GetBadgeContentIdsFrom(UiElement nodeUi)
        {
            var len = nodeUi.Length;
            if (len <= 0 || len > MaxBadges)
                return System.Array.Empty<uint>();

            var ids = new uint[len];
            for (int i = 0; i < len; i++)
            {
                var childAddr = nodeUi.GetChildAddress(i);
                if (childAddr == IntPtr.Zero)
                    continue;
                ids[i] = Read<uint>(IntPtr.Add(childAddr, BadgeContentIdOffset));
            }
            return ids;
        }

        // Raw class-2 badge content, read straight from the node widget's badge byte-vector at
        // widget+0x368 (begin) / +0x370 (end) — a sorted std::vector<u8> of EndgameMapContent row
        // indices (row+100 = mapcontent.json id; row 0 → id 100 = Powerful Map Boss). The game fills
        // this from the server chunk cell-state (boss flag widget+0x32f&0x10, cell-keyed list pkt+0x400)
        // in AtlasMapNodeWidget_ctor, so it SURVIVES on FOG / off-screen / sea nodes — unlike the UI
        // badge widgets that GetBadgeContentIds walks (node[0][0]), which the game culls when the node
        // isn't rendered. Reading it directly recovers boss/cell-state content the plugin otherwise
        // misses. Verified live (0.5.4): fog node 896 = [0] and visible boss node 367 = [0], both
        // Powerful Map Boss. Note: token-vector content (+0x350: Breach/Ritual/Vaal Beacons/…) is NOT
        // here and is genuinely not sent for fog cells. See obsidian poe2/Atlas.md "Two content stores"
        // + Ghidra AtlasMapNodeWidget_ctor 140b143b0 / AtlasNode_badgeVec_insert 140b345a0.
        private const int BadgeVecBeginOffset = 0x3A0;  // 1.0: 0x378 -> 0x3A0;  // 2026-11-07 patch: +0x10, verified live
        private const int BadgeVecEndOffset = 0x3A8;
        private const int BadgeRowToContentId = 100;   // EndgameMapContent row → mapcontent.json id
        public static uint[] GetRawBadgeContentIds(IntPtr nodeAddr)
        {
            if (nodeAddr == IntPtr.Zero)
                return System.Array.Empty<uint>();

            var begin = Read<IntPtr>(IntPtr.Add(nodeAddr, BadgeVecBeginOffset));
            var end = Read<IntPtr>(IntPtr.Add(nodeAddr, BadgeVecEndOffset));
            if (begin == IntPtr.Zero || end.ToInt64() <= begin.ToInt64())
                return System.Array.Empty<uint>();

            long count = end.ToInt64() - begin.ToInt64();   // 1 byte per badge
            if (count <= 0 || count > MaxBadges)
                return System.Array.Empty<uint>();

            var raw = new byte[count];
            EnsureProcessHandle();
            if (!ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemoryArray(Handle, begin, raw))
                return System.Array.Empty<uint>();
            var ids = new uint[count];
            for (int i = 0; i < count; i++)
                ids[i] = (uint)(raw[i] + BadgeRowToContentId);
            return ids;
        }

        // Resolve a node's tokens + badge ids into the final, de-duped display-name list. Run ONCE per
        // cache refresh (not per frame) so the per-frame draw path stays allocation-free. Non-content
        // markers (names wrapped in parentheses, e.g. atlas skill point) are filtered out here.
        private static readonly string[] NoContentNames = System.Array.Empty<string>();
        private static string[] BuildContentNames(uint[] tokens, uint[] badges, string internalId, IntPtr nodeAddr)
        {
            // Claimable HIDEOUT nodes are not content-bearing maps, but the game hangs a UI badge on them
            // (node[0][0], content id low16 == 1001) that mapcontent.json maps to "Grand Expedition" — so
            // every hideout wrongly drew the Expedition icon (verified: contentTokens/rawBadge368/mapId-
            // derived all empty; only the 1001 badge). Hideouts never carry map content → skip entirely.
            if (GetMapInfo(internalId)?.HasTag("hideout") == true)
                return NoContentNames;

            var seen = new List<string>(4);
            void Add(string s)
            {
                if (string.IsNullOrEmpty(s) || s[0] == '(')
                    return;
                if (!seen.Contains(s))
                    seen.Add(s);
            }

            if (tokens is { Length: > 0 })
                foreach (var t in tokens) Add(ResolveContentToken(t));
            if (badges is { Length: > 0 })
                foreach (var b in badges) Add(ResolveBadgeContent(b));

            // Raw badge byte-vector (widget+0x368): the server-cell-state content (boss, cell-keyed)
            // that survives on fog/off-screen/sea nodes, where the UI badge widgets feeding `badges`
            // above are culled. Merged here; the Add() dedup collapses the overlap on visible nodes.
            foreach (var b in GetRawBadgeContentIds(nodeAddr)) Add(ResolveBadgeContent(b));

            // Map-type-inherent content fallback, derived from the persistent MapId (NOT the per-node
            // content widgets/vectors). The game culls a distant node's content badges AND its inline
            // content vectors, so far/fogged nodes — notably the whole sea cluster when the player is on
            // land — carry NO content client-side (see docs/re-findings-atlas.md §2.10.8b/c). Content that
            // is intrinsic to the MAP TYPE can still be recovered from the MapId, which IS persistent for
            // every node incl. fog. Matched by id prefix (exact — avoids spillover to the broader
            // "expedition"/"boss" maps.json tag sets which also cover doodads/other bosses):
            //   ExpeditionLogBook_* → Grand Expedition,   ExpeditionSubArea_* → Powerful Map Boss.
            // Drawn only on non-visible nodes (the icon draw is gated on !nodeVisible), so this never
            // duplicates the game's native icons on visible nodes.
            AddMapIdDerivedContent(internalId, Add);

            // The node carries the same "Powerful Map Boss" content on every boss map, but the game
            // labels it by map class: EndgameMaps flags citadels/halls/lineage/expedition bosses as
            // "Deadly Map Boss" and pinnacle arenas (Crux, King in the Mists, ...) as pinnacle.
            // maps.json carries those flags as the "deadlyboss" / "pinnacle" tags.
            int boss = seen.IndexOf(PowerfulMapBoss);
            if (boss >= 0)
            {
                var info = GetMapInfo(internalId);
                var renamed = info?.HasTag("pinnacle") == true ? PinnacleMapBoss
                            : info?.HasTag("deadlyboss") == true ? DeadlyMapBoss
                            : null;
                if (renamed != null)
                {
                    if (seen.Contains(renamed))
                        seen.RemoveAt(boss);
                    else
                        seen[boss] = renamed;
                }
            }

            return seen.Count == 0 ? NoContentNames : seen.ToArray();
        }

        private const string PowerfulMapBoss = "Powerful Map Boss";
        private const string DeadlyMapBoss = "Deadly Map Boss";       // mapcontent.json key "pseudo:DeadlyMapBoss" (no badge id)
        private const string PinnacleMapBoss = "Pinnacle Map Boss";   // mapcontent.json key "pseudo:PinnacleMapBoss" (no badge id)

        // Content names that are determined by the map TYPE (MapId), shown for fogged/distant nodes
        // whose per-node content data the client has culled. Names must match mapcontent.json entries so
        // DrawContentRow can resolve their icons (Grand Expedition → AtlasIconContentExpedition,
        // Powerful Map Boss → AtlasIconContentMapBoss).
        private static void AddMapIdDerivedContent(string internalId, Action<string> add)
        {
            if (string.IsNullOrEmpty(internalId))
                return;
            if (internalId.StartsWith("ExpeditionSubArea", StringComparison.OrdinalIgnoreCase))
                add("Powerful Map Boss");
            else if (internalId.StartsWith("ExpeditionLogBook", StringComparison.OrdinalIgnoreCase))
                add("Grand Expedition");
        }

        // Resolve a badge content id to its name. The low 16 bits are either an EndgameMapContent
        // row+100 (100-165, from mapcontent.json) or a Stats.dat row id for special map-state content
        // that has no table row (e.g. Grand Mirror = stat map_delirium_has_giga_mirror, seeded in
        // SeedSpecialBadges). Unknown ids fall through to "#<id>" so they stay VISIBLE for labeling
        // instead of being silently dropped — this is how new/unmapped specials get noticed. ""only for 0.
        // NOTE: an earlier `key > 1000` cutoff silently discarded every stat-id special (Grand Mirror
        // came through as 24919); removed. See docs/re-findings-atlas.md §2.10.6.
        public static string ResolveBadgeContent(uint id)
        {
            uint key = id & 0xFFFFu;
            if (key == 0)
                return string.Empty;
            if (BadgeContentNames.TryGetValue(key, out var name))
                return name;
            return "#" + key.ToString(CultureInfo.InvariantCulture);
        }

        // Find the route entry that should draw a line to a node carrying one of `contentNames`.
        // Scans content groups in order (group master toggle + per-entry toggle both required) and
        // returns the first match. Returns false when no enabled entry matches this node's content.
        private bool MatchContentRoute(in NodeData nd, out ContentRouteEntry match, out ContentGroupSettings matchGroup)
        {
            match = null;
            matchGroup = null;
            if (Settings?.ContentGroups is not { Count: > 0 })
                return false;

            var contentNames = nd.ContentNames;
            foreach (var grp in Settings.ContentGroups)
            {
                if (!grp.DrawPaths || grp.Contents is not { Count: > 0 })
                    continue;
                foreach (var entry in grp.Contents)
                {
                    if (!entry.DrawPath)
                        continue;

                    // Built-in entries match by map id/classification or by a rolled map modifier;
                    // user entries by node content.
                    if (!string.IsNullOrEmpty(entry.Match))
                    {
                        if (entry.Match.StartsWith(StatMatchPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            if (MatchModStat(entry.Match[StatMatchPrefix.Length..], in nd))
                            {
                                match = entry;
                                matchGroup = grp;
                                return true;
                            }
                            continue;
                        }

                        if (MatchMapTarget(entry.Match, nd.InternalId, nd.MapInfo))
                        {
                            match = entry;
                            matchGroup = grp;
                            return true;
                        }
                        continue;
                    }

                    if (string.IsNullOrEmpty(entry.ContentName) || contentNames is not { Length: > 0 })
                        continue;
                    foreach (var cn in contentNames)
                    {
                        if (string.Equals(cn, entry.ContentName, StringComparison.OrdinalIgnoreCase))
                        {
                            match = entry;
                            matchGroup = grp;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static ContentInfo MatchContent(string contentName,
            Dictionary<string, ContentInfo> tagMap,
            Dictionary<string, ContentInfo> plainMap)
        {
            if (string.IsNullOrWhiteSpace(contentName))
                return null;

            var normalized = contentName.Replace("\u00A0", " ").Trim();

            int lb = normalized.IndexOf('[');
            int rb = lb >= 0 ? normalized.IndexOf(']', lb + 1) : -1;
            if (lb >= 0 && rb > lb + 1)
            {
                var inside = normalized.Substring(lb + 1, rb - lb - 1);
                var pipe = inside.IndexOf('|');
                var tag = (pipe >= 0 ? inside[..pipe] : inside).Trim();

                if (tagMap.TryGetValue(tag, out var tagInfo))
                    return tagInfo;

                if (plainMap.TryGetValue(tag, out var tagAsPlain))
                    return tagAsPlain;
            }

            foreach (var map in plainMap)
            {
                if (normalized.Contains(map.Key, StringComparison.OrdinalIgnoreCase))
                    return map.Value;
            }

            foreach (var tag in tagMap)
            {
                if (normalized.Contains(tag.Key, StringComparison.OrdinalIgnoreCase))
                    return tag.Value;
            }

            return null;
        }

        private void ApplyBiomeOverrides()
        {
            foreach (var entry in Settings.BiomeOverrides)
            {
                if (Biomes.TryGetValue(entry.Key, out var info))
                {
                    var ov = entry.Value;
                    if (ov.BorderColor.HasValue)
                        info.BorderColor = [ov.BorderColor.Value.X, ov.BorderColor.Value.Y, ov.BorderColor.Value.Z, ov.BorderColor.Value.W];

                    if (ov.Show.HasValue)
                        info.Show = ov.Show.Value;
                }
            }
        }

        private void ApplyContentOverrides()
        {
            foreach (var entry in Settings.ContentOverrides)
            {
                if (MapTags.TryGetValue(entry.Key, out var info) ||
                    MapPlain.TryGetValue(entry.Key, out info))
                {
                    var ov = entry.Value;
                    if (ov.BackgroundColor.HasValue)
                        info.BackgroundColor = [ov.BackgroundColor.Value.X, ov.BackgroundColor.Value.Y, ov.BackgroundColor.Value.Z, ov.BackgroundColor.Value.W];

                    if (ov.FontColor.HasValue)
                        info.FontColor = [ov.FontColor.Value.X, ov.FontColor.Value.Y, ov.FontColor.Value.Z, ov.FontColor.Value.W];

                    if (ov.Show.HasValue)
                        info.Show = ov.Show.Value;

                    if (!string.IsNullOrEmpty(ov.Abbrev))
                        info.Abbrev = ov.Abbrev;
                }
            }
        }

        private static bool ColorsEqual(Vector4 a, Vector4 b, float eps = 0.001f)
        {
            return Math.Abs(a.X - b.X) < eps &&
                   Math.Abs(a.Y - b.Y) < eps &&
                   Math.Abs(a.Z - b.Z) < eps &&
                   Math.Abs(a.W - b.W) < eps;
        }

        private static RectangleF CalculateBounds(float range)
        {
            var baseBoundsTowers = new RectangleF(0, 0, ImGui.GetIO().DisplaySize.X, ImGui.GetIO().DisplaySize.Y);

            return RectangleF.Inflate(baseBoundsTowers, baseBoundsTowers.Width * (range - 1.0f), baseBoundsTowers.Height * (range - 1.0f));
        }

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
