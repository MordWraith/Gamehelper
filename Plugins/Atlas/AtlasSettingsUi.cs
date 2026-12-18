namespace Atlas
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Numerics;
    using GameHelper.Utils;
    using ImGuiNET;

    // Settings page, laid out like LootTracker: sections ordered by how often they are used, each
    // option with a short grey hint under it (the long explanation stays in the hover tooltip), and
    // options that depend on a toggle greyed out instead of hidden.
    //
    //   Find maps (tabs) — search field, then: Maps content (content counts, click to filter),
    //                      Expedition (map + mod targets, sea overlays), Citadels & Halls,
    //                      Unique maps, Lineage gems, Ritual, Player Hideouts, My groups
    //   Map labels       — which maps, language/font, size/position, ratings
    //   Content icons
    //   Routes and lines — routes, off-screen pointer, connections, biome borders
    //   Map styles       — map group editor
    //   Advanced         — controller layout, debug
    public sealed partial class Atlas
    {
        // ── Find maps: content counts + click-to-filter ─────────────────────────
        // Content sections for the picker. Hand-curated (the game data has no "league / boss / loot"
        // split); prefix rules catch whole families; anything unknown lands in "Other".
        private static readonly string[] LeagueContent =
        {
            "Abyss", "Abyssal Depths", "Abyssal Fissure", "Overrun by the Abyssal", "Breach", "Breach Hive",
            "Corruption", "Delirium", "Simulacrum", "Grand Mirror", "Expedition", "Grand Expedition",
            "Ritual", "Irradiated", "Vaal Beacons",
        };

        private static readonly string[] BossContent =
        {
            "Powerful Map Boss", "Deadly Map Boss", "Pinnacle Map Boss", "Great Beast", "Arcane Hordes", "Surprising Alliances", "Chaotic Cacophony",
            "Echoes of Power", "Twinned Terrors", "Fragment of Immortality", "Stolen Power", "Headhunters",
            "Hunting Grounds", "Azmeri Bloodline", "Swarming Spirits", "Gigantic Uprising", "Power Struggle",
            "Rites of the Rogues", "Immured Fury", "Fleeing Exile", "Affluent Armies", "Expert Armies",
            "Large Congregation", "Wild Azmeri Spirits", "Risen Sanguar", "Poaching Rogues", "Romira's Devoted",
            "Azmeri Champion",
        };

        private static readonly string[] LootContent =
        {
            "Ancient Trove", "Essence Trove", "Exceptional Find", "Found Strongboxes", "Glimmering Mutation",
            "Monstrous Treasure", "Mirage of Riches", "Sanguine Stashes", "Behemoth's Bounty", "Twice-Locked Boxes",
            "Tight Pockets", "Scattered Essences", "Indomitable Essence", "War Supplies",
        };

        private static readonly string[] FactionPrefixes = { "Ezomyte ", "Karui ", "Maraketh ", "Bloodbound ", "Sovereignty " };

        private enum FindSection { League, Bosses, Loot, Factions, Precursor, Other }

        private static readonly FindSection[] FindSectionOrder =
            { FindSection.League, FindSection.Bosses, FindSection.Loot, FindSection.Factions, FindSection.Precursor, FindSection.Other };

        // Curated sections list their known entries even when absent ("none", greyed) — like the
        // reference overlay; the open-ended sections only list what this atlas actually has.
        private static readonly Dictionary<FindSection, string[]> FindCurated = new()
        {
            [FindSection.League] = LeagueContent,
            [FindSection.Bosses] = BossContent,
            [FindSection.Loot] = LootContent,
        };

        private static FindSection SectionOf(string content)
        {
            if (Array.IndexOf(LeagueContent, content) >= 0) return FindSection.League;
            if (Array.IndexOf(BossContent, content) >= 0 || content.StartsWith("Domain of ", StringComparison.Ordinal))
                return FindSection.Bosses;
            if (Array.IndexOf(LootContent, content) >= 0) return FindSection.Loot;
            foreach (var p in FactionPrefixes)
                if (content.StartsWith(p, StringComparison.Ordinal))
                    return FindSection.Factions;
            if (content.StartsWith("Precursor", StringComparison.Ordinal)) return FindSection.Precursor;
            return FindSection.Other;
        }

        // Bumped on every node-cache rebuild; the settings page recounts only when it changes.
        private int nodeCacheStamp;

        // Set while the settings page is drawn, so DrawUI keeps the node cache fresh for the counts
        // even when every map label is hidden and nothing is searched.
        private long settingsDrawnAt;

        private readonly Dictionary<string, int> findCounts = new(StringComparer.Ordinal);
        private int findCountsStamp = -1;
        private int findOpenMaps;          // not-completed map nodes the counts are taken over
        private int findFoundMaps;         // nodes matching the current search + content selection
        private string findFoundKey = null;

        private readonly Dictionary<byte, int> findBiomeCounts = new();

        private bool FindActive => Settings.FindContents is { Count: > 0 } || Settings.FindBiomes is { Count: > 0 };

        // A node matches the selection when it is of one of the selected biomes (if any) and carries
        // EVERY selected content (chips narrow).
        private bool MatchesFind(string[] contentNames, byte biomeId)
        {
            if (Settings.FindBiomes is { Count: > 0 } && !Settings.FindBiomes.Contains(biomeId))
                return false;
            if (Settings.FindContents is not { Count: > 0 })
                return true;
            if (contentNames is not { Length: > 0 })
                return false;
            foreach (var want in Settings.FindContents)
                if (Array.IndexOf(contentNames, want) < 0)
                    return false;
            return true;
        }

        // Real content names only: the node data also yields placeholders the picker must not list —
        // "[DNT] …" rows, "#<id>" unresolved badge ids and bare hex tokens ("67DE") with no catalog name.
        private static bool IsPickableContent(string n)
        {
            if (string.IsNullOrWhiteSpace(n) || n[0] == '[' || n[0] == '#' || n[0] == '(')
                return false;
            if (n.Length <= 8 && n.All(Uri.IsHexDigit))
                return false;
            return true;
        }

        private void RefreshFindCounts()
        {
            var searchKey = $"{nodeCacheStamp}|{Settings.SearchQuery}|{string.Join('|', Settings.FindContents)}|{string.Join(',', Settings.FindBiomes)}";
            if (findCountsStamp != nodeCacheStamp)
            {
                findCounts.Clear();
                findBiomeCounts.Clear();
                findOpenMaps = 0;
                foreach (var nd in nodeCache)
                {
                    if (nd.State == AtlasNodeState.CompletedBase || !nd.Drawable)
                        continue;
                    findOpenMaps++;
                    findBiomeCounts[nd.BiomeId] = findBiomeCounts.TryGetValue(nd.BiomeId, out var bc) ? bc + 1 : 1;
                    if (nd.ContentNames is not { Length: > 0 } names)
                        continue;
                    foreach (var n in names)
                        if (IsPickableContent(n))
                            findCounts[n] = findCounts.TryGetValue(n, out var c) ? c + 1 : 1;
                }
                findCountsStamp = nodeCacheStamp;
            }

            if (findFoundKey == searchKey)
                return;

            var terms = SearchTerms();
            findFoundMaps = 0;
            foreach (var nd in nodeCache)
            {
                if (nd.State == AtlasNodeState.CompletedBase || !nd.Drawable)
                    continue;
                if (terms.Count > 0 && !NodeMatchesTerms(nd.MapName, nd.ContentNames, terms))
                    continue;
                if (!MatchesFind(nd.ContentNames, nd.BiomeId))
                    continue;
                findFoundMaps++;
            }
            findFoundKey = searchKey;
        }

        private List<string> SearchTerms()
        {
            var q = NormalizeName(Settings.SearchQuery);
            if (string.IsNullOrWhiteSpace(q))
                return new List<string>();
            return q.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(NormalizeName)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
        }

        private void ToggleFindContent(string content)
        {
            if (!Settings.FindContents.Remove(content))
                Settings.FindContents.Add(content);
        }

        private void ToggleFindBiome(byte biomeId)
        {
            if (!Settings.FindBiomes.Remove(biomeId))
                Settings.FindBiomes.Add(biomeId);
        }

        // Biome name in the UI language (biome.json labels are English; "atlas.biome.<label>" keys).
        private string LocalizedBiome(byte biomeId)
        {
            if (!Biomes.TryGetValue(biomeId, out var biome) || string.IsNullOrWhiteSpace(biome.Label))
                return this.LF("atlas.biome.unknown", "Biome {0}", biomeId);
            var key = "atlas.biome." + biome.Label.Trim().ToLowerInvariant().Replace(' ', '_');
            return this.L(key, biome.Label);
        }

        // "Biomes" block of the Maps content tab: one entry per biome (colour square = its border
        // colour), count of not-completed maps; ticking narrows the map hits to the ticked biomes.
        private void DrawFindBiomes()
        {
            if (Biomes.Count == 0)
                return;

            var ids = Biomes.Keys.ToList();
            ids.Sort((a, b) =>
            {
                findBiomeCounts.TryGetValue(a, out var ca);
                findBiomeCounts.TryGetValue(b, out var cb);
                int byCount = cb.CompareTo(ca);
                return byCount != 0 ? byCount : string.Compare(LocalizedBiome(a), LocalizedBiome(b), StringComparison.CurrentCultureIgnoreCase);
            });
            int present = ids.Count(id => findBiomeCounts.ContainsKey(id));

            ImGui.Spacing();
            ImGui.SeparatorText($"{this.L("atlas.biomes", "Biomes")}   {this.LF("atlas.find.of", "{0} of {1} on this Atlas", present, ids.Count)}");
            Hint("atlas.find.biomes_hint", "Tick biomes to show only their maps (several = maps of any of them); combines with the content picked below.");

            if (!ImGui.BeginTable("##find_biomes", 3, ImGuiTableFlags.SizingStretchSame))
                return;

            float sq = ImGui.GetFontSize() * 0.75f;
            foreach (var id in ids)
            {
                ImGui.TableNextColumn();
                findBiomeCounts.TryGetValue(id, out var count);
                bool selected = Settings.FindBiomes.Contains(id);
                bool absent = count == 0 && !selected;
                ImGui.PushID($"biome{id}");

                bool check = selected;
                if (ImGui.Checkbox("##sel", ref check))
                    ToggleFindBiome(id);
                ImGui.SameLine();

                // Colour square in the biome's border colour.
                var p = ImGui.GetCursorScreenPos();
                float y = p.Y + (ImGui.GetFrameHeight() - sq) * 0.5f;
                var color = Biomes[id].BdColor;
                color.W = absent ? 0.4f : 1f;
                ImGui.GetWindowDrawList().AddRectFilled(new Vector2(p.X, y), new Vector2(p.X + sq, y + sq), ImGuiHelper.Color(color), 2f);
                ImGui.Dummy(new Vector2(sq, ImGui.GetFrameHeight()));
                ImGui.SameLine(0f, 4f);

                string countText = count > 0 ? count.ToString() : this.L("atlas.find.none", "none");
                float countW = ImGui.CalcTextSize(countText).X;
                float nameW = MathF.Max(20f, ImGui.GetContentRegionAvail().X - countW - ImGui.GetStyle().ItemSpacing.X);
                if (absent)
                    ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
                ImGui.AlignTextToFramePadding();
                if (ImGui.Selectable($"{LocalizedBiome(id)}##name", selected, ImGuiSelectableFlags.None, new Vector2(nameW, 0f)))
                    ToggleFindBiome(id);
                if (absent)
                    ImGui.PopStyleColor();
                ImGui.SameLine();
                if (count > 0)
                    ImGui.TextColored(new Vector4(0.5f, 0.9f, 0.5f, 1f), countText);
                else
                    ImGui.TextDisabled(countText);

                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        private string FindSectionTitle(FindSection s) => s switch
        {
            FindSection.League => this.L("atlas.find.league", "League content"),
            FindSection.Bosses => this.L("atlas.find.bosses", "Bosses and monsters"),
            FindSection.Loot => this.L("atlas.find.loot", "Loot"),
            FindSection.Factions => this.L("atlas.find.factions", "Factions"),
            FindSection.Precursor => this.L("atlas.find.precursor", "Precursor"),
            _ => this.L("atlas.find.other", "Other"),
        };

        // Small inline content icon at text height; false when the content has no icon file.
        private bool DrawContentIconInline(string content, float height)
        {
            if (!NameToIcon.TryGetValue(content, out var basename)
                || !TryGetIcon(DllDirectory, basename, out var ptr, out var w, out var h) || ptr == IntPtr.Zero)
                return false;
            ImGui.Image(ptr, new Vector2(height * w / Math.Max(1, h), height));
            return true;
        }

        private void DrawSearchField()
        {
            ImGui.SetNextItemWidth(-ImGui.CalcTextSize(this.L("atlas.clear", "Clear")).X - ImGui.GetStyle().FramePadding.X * 2 - ImGui.GetStyle().ItemSpacing.X);
            ImGui.InputTextWithHint("##SearchMap",
                this.L("atlas.search_map_hint", "Map name or content (name / description); several terms with a comma ','"),
                ref Settings.SearchQuery, 256);
            ImGui.SameLine();
            if (ImGui.Button(this.L("atlas.clear", "Clear")))
            {
                Settings.SearchQuery = string.Empty;
                Settings.FindContents.Clear();
                Settings.FindBiomes.Clear();
            }
            // Search routing is always on (the old "Draw Lines to Search in range" toggle is hidden).
            Settings.DrawLinesSearchQuery = true;
        }

        private void DrawFindMaps()
        {
            RefreshFindCounts();

            // Selected content as removable chips + the match count.
            float iconH = ImGui.GetFontSize();
            if (FindActive)
            {
                bool firstChip = true;
                for (int i = 0; i < Settings.FindBiomes.Count; i++)
                {
                    var b = Settings.FindBiomes[i];
                    if (!firstChip) ImGui.SameLine();
                    firstChip = false;
                    if (ImGui.SmallButton($"{LocalizedBiome(b)}  x##biomechip{b}"))
                    {
                        Settings.FindBiomes.RemoveAt(i);
                        break;
                    }
                }
                for (int i = 0; i < Settings.FindContents.Count; i++)
                {
                    var c = Settings.FindContents[i];
                    if (!firstChip) ImGui.SameLine();
                    firstChip = false;
                    if (DrawContentIconInline(c, iconH)) ImGui.SameLine(0f, 3f);
                    if (ImGui.SmallButton($"{LocalizedName(c)}  x##chip{c}"))
                    {
                        Settings.FindContents.RemoveAt(i);
                        break;
                    }
                }
            }

            if (nodeCache.Count == 0)
            {
                Hint("atlas.find.open_atlas", "Open the Atlas to count the content on it.");
                return;
            }

            bool filtering = FindActive || !string.IsNullOrWhiteSpace(Settings.SearchQuery);
            ImGui.TextColored(filtering ? new Vector4(0.5f, 0.9f, 0.5f, 1f) : new Vector4(0.75f, 0.75f, 0.75f, 1f),
                filtering
                    ? this.LF("atlas.find.found", "{0} maps found", findFoundMaps)
                    : this.LF("atlas.find.open_maps", "{0} maps not completed on this Atlas", findOpenMaps));
            Hint("atlas.find.hint",
                "Click a content type to show only the maps that have it (several = maps with all of them); click again to remove it. Counts skip completed maps.");

            DrawFindBiomes();

            var findTerms = SearchTerms();
            foreach (var section in FindSectionOrder)
                DrawFindSection(section, iconH, findTerms);
        }

        private void DrawFindSection(FindSection section, float iconH, List<string> terms)
        {
            var entries = new List<string>();
            if (FindCurated.TryGetValue(section, out var curated))
                foreach (var c in curated)
                    if (BadgeContentNames.ContainsValue(c) || findCounts.ContainsKey(c))
                        entries.Add(c);
            foreach (var c in findCounts.Keys)
                if (SectionOf(c) == section && !entries.Contains(c))
                    entries.Add(c);
            if (entries.Count == 0)
                return;

            int present = entries.Count(e => findCounts.ContainsKey(e));
            if (present == 0 && section != FindSection.League)
                return;

            // Present first, by count; absent (greyed "none") at the end.
            entries.Sort((a, b) =>
            {
                findCounts.TryGetValue(a, out var ca);
                findCounts.TryGetValue(b, out var cb);
                int byCount = cb.CompareTo(ca);
                return byCount != 0 ? byCount : string.Compare(LocalizedName(a), LocalizedName(b), StringComparison.CurrentCultureIgnoreCase);
            });

            ImGui.Spacing();
            ImGui.SeparatorText($"{FindSectionTitle(section)}   {this.LF("atlas.find.of", "{0} of {1} on this Atlas", present, entries.Count)}");

            if (!ImGui.BeginTable($"##find_{section}", 3, ImGuiTableFlags.SizingStretchSame))
                return;

            foreach (var c in entries)
            {
                ImGui.TableNextColumn();
                findCounts.TryGetValue(c, out var count);
                bool selected = Settings.FindContents.Contains(c);
                ImGui.PushID(c);
                // Absent content stays selectable (greyed): picking it ahead of time makes its maps
                // show up as soon as they appear on the Atlas.
                bool absent = count == 0 && !selected;

                bool check = selected;
                if (ImGui.Checkbox("##sel", ref check))
                    ToggleFindContent(c);
                ImGui.SameLine();
                if (DrawContentIconInline(c, iconH)) ImGui.SameLine(0f, 4f);

                // Name as a selectable so the whole label is clickable; count right-aligned in the cell.
                string countText = count > 0 ? count.ToString() : this.L("atlas.find.none", "none");
                float countW = ImGui.CalcTextSize(countText).X;
                float nameW = MathF.Max(20f, ImGui.GetContentRegionAvail().X - countW - ImGui.GetStyle().ItemSpacing.X);
                string name = LocalizedName(c);
                // Content whose name/description matches the search text is highlighted (gold).
                bool termHit = terms.Count > 0 && ContentMatchesTerms(c, terms);
                if (termHit)
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1f, 0.82f, 0.25f, absent ? 0.55f : 1f));
                else if (absent)
                    ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
                if (ImGui.Selectable($"{name}##name", selected || termHit, ImGuiSelectableFlags.None, new Vector2(nameW, 0f)))
                    ToggleFindContent(c);
                if (termHit || absent)
                    ImGui.PopStyleColor();
                if (LocalizedDesc(c) is { Length: > 0 } d)
                    ImGuiHelper.ToolTip(d);
                ImGui.SameLine();
                if (count > 0)
                    ImGui.TextColored(new Vector4(0.5f, 0.9f, 0.5f, 1f), countText);
                else
                    ImGui.TextDisabled(countText);

                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        // ── Target groups (route to maps/content) ───────────────────────────────
        // Built-in groups shown on their own tab, one block per group (no tree node).
        private void DrawLockedGroups(params string[] keys)
        {
            Hint("atlas.targets_hint", "Draws a route from your nearest runnable map to every map below that is ticked. The color square sets the line color; the number is the max hops (0 = any distance).");
            foreach (var key in keys)
            {
                int gi = Settings.ContentGroups.FindIndex(g => string.Equals(g.Key, key, StringComparison.OrdinalIgnoreCase));
                if (gi < 0)
                    continue;
                var grp = Settings.ContentGroups[gi];
                ImGui.Spacing();
                ImGui.SeparatorText(this.L("atlas.group." + key, grp.Name));
                DrawContentGroupBody(grp, gi);
            }
        }

        // User-made groups: add form + each group as a collapsible block.
        private void DrawUserContentGroups()
        {
            Hint("atlas.my_groups_hint", "Your own route targets: pick content types or maps; the nearest map carrying each gets a route.");
            ImGui.SetNextItemWidth(220);
            ImGui.InputTextWithHint("##ContentGroupName", this.L("atlas.hint_group_name", "group name"), ref Settings.ContentGroupNameInput, 256);
            ImGui.SameLine();
            if (ImGui.Button(this.L("atlas.add_content_group", "Add content group")))
            {
                Settings.ContentGroups.Add(new ContentGroupSettings
                {
                    Name = string.IsNullOrWhiteSpace(Settings.ContentGroupNameInput) ? "Content Group" : Settings.ContentGroupNameInput,
                });
                Settings.ContentGroupNameInput = string.Empty;
            }

            for (int gi = 0; gi < Settings.ContentGroups.Count; gi++)
            {
                var grp = Settings.ContentGroups[gi];
                if (grp.Locked)
                    continue;
                if (!ImGui.TreeNodeEx($"{grp.Name}##ContentGroup{gi}", ImGuiTreeNodeFlags.DefaultOpen))
                    continue;
                bool deleted = !DrawContentGroupBody(grp, gi);
                ImGui.TreePop();
                if (deleted)
                    break;
            }
        }

        // Group master toggle + line thickness (+ delete/add for user groups) and one row per entry.
        // Returns false when the group was deleted this frame.
        private bool DrawContentGroupBody(ContentGroupSettings grp, int gi)
        {
            bool drawPaths = grp.DrawPaths;
            if (ImGui.Checkbox($"{this.L("atlas.draw_paths", "Draw paths")}##CG{gi}", ref drawPaths))
                grp.DrawPaths = drawPaths;
            ImGuiHelper.ToolTip(this.L("atlas.draw_paths_hint", "Master switch for this group: when off, no route is drawn for any of its content, " +
                "but each entry keeps its own 'route' checkbox unchanged."));

            ImGui.SameLine();
            ImGui.SetNextItemWidth(160);
            float gth = grp.LineThickness;
            if (ImGui.SliderFloat($"{this.L("atlas.line_thickness", "Line thickness")}##CGth{gi}", ref gth, 1f, 8f, "%.1f"))
                grp.LineThickness = gth;

            if (!grp.Locked)
            {
                ImGui.SameLine();
                if (ImGui.Button($"{this.L("atlas.delete_group_lc", "Delete group")}##CG{gi}"))
                {
                    Settings.ContentGroups.RemoveAt(gi);
                    return false;
                }
                DrawAddToGroupCombos(grp, gi);
            }

            ImGui.BeginDisabled(!grp.DrawPaths);
            for (int ci = 0; ci < grp.Contents.Count; ci++)
            {
                if (!DrawContentEntryRow(grp, gi, ci))
                    break;
            }
            ImGui.EndDisabled();
            return true;
        }

        private void DrawAddToGroupCombos(ContentGroupSettings grp, int gi)
        {
            // Add-content combo (only content types not already in this group). Filter box narrows by
            // content name OR description (in the selected UI language).
            ImGui.SetNextItemWidth(220);
            if (ImGui.BeginCombo($"##AddContent{gi}", this.L("atlas.add_content", "Add content…")))
            {
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint($"##ContentFilter{gi}", this.L("atlas.hint_filter", "filter…"), ref ContentAddFilter, 64);
                var cfilter = ContentAddFilter;
                foreach (var choice in ContentChoices)
                {
                    if (grp.Contents.Exists(c => string.Equals(c.ContentName, choice, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var name = LocalizedName(choice);
                    var desc = LocalizedDesc(choice);
                    if (!string.IsNullOrEmpty(cfilter)
                        && name.IndexOf(cfilter, StringComparison.OrdinalIgnoreCase) < 0
                        && (desc is null || desc.IndexOf(cfilter, StringComparison.OrdinalIgnoreCase) < 0)
                        && choice.IndexOf(cfilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    var label = name;
                    if (desc is { Length: > 0 } cd)
                        label += " — " + Truncate(cd, 60);
                    if (ImGui.Selectable($"{label}##{choice}"))
                    {
                        grp.Contents.Add(new ContentRouteEntry { ContentName = choice });
                        ContentAddFilter = string.Empty;
                    }
                }
                ImGui.EndCombo();
            }

            // Add-map combo: route by map name (matches every internal id-variant of that name).
            ImGui.SameLine();
            ImGui.SetNextItemWidth(220);
            if (ImGui.BeginCombo($"##AddMap{gi}", this.L("atlas.add_map", "Add map…")))
            {
                EnsureMapPickCache();
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint($"##MapFilter{gi}", this.L("atlas.hint_filter", "filter…"), ref MapAddFilter, 64);
                var filter = MapAddFilter;
                foreach (var (english, localized) in MapPickCache)
                {
                    if (!string.IsNullOrEmpty(filter)
                        && localized.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0
                        && english.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    var match = "name:" + english;
                    if (grp.Contents.Exists(c => string.Equals(c.Match, match, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (ImGui.Selectable($"{localized}##map{english}"))
                    {
                        grp.Contents.Add(new ContentRouteEntry { Match = match });
                        MapAddFilter = string.Empty;
                    }
                }
                ImGui.EndCombo();
            }
        }

        // One aligned row: [route on/off] [route colour] [max hops] [icon] name [X]. Returns false when
        // the entry was removed (caller stops iterating this frame).
        private bool DrawContentEntryRow(ContentGroupSettings grp, int gi, int ci)
        {
            var entry = grp.Contents[ci];
            ImGui.PushID($"CG{gi}_C{ci}");

            bool draw = entry.DrawPath;
            if (ImGui.Checkbox("##route", ref draw))
                entry.DrawPath = draw;
            ImGuiHelper.ToolTip(this.L("atlas.route_entry_hint", "Draw a route to the nearest node carrying this content."));

            ImGui.SameLine();
            var col = entry.LineColor;
            ColorSwatch("##color", ref col);
            entry.LineColor = col;

            ImGui.SameLine();
            ImGui.SetNextItemWidth(60);
            int hops = entry.MaxHops;
            if (ImGui.DragInt("##hops", ref hops, 0.1f, 0, 1000))
                entry.MaxHops = Math.Max(0, hops);
            ImGuiHelper.ToolTip(this.L("atlas.max_hops_hint", "Max hops to route through (0 = unlimited). A longer route is suppressed."));

            ImGui.SameLine();
            if (DrawContentIconInline(entry.ContentName, ImGui.GetFontSize()))
                ImGui.SameLine();
            ImGui.TextUnformatted(ContentEntryDisplayName(entry));
            if (entry.Match is { Length: > 0 } m && m.StartsWith(StatMatchPrefix, StringComparison.OrdinalIgnoreCase))
            {
                // Map-modifier entry: the internal stat it matches, plus the caveat that a map only
                // exposes its modifiers once the client knows them.
                ImGuiHelper.ToolTip(m[StatMatchPrefix.Length..] + "\n\n"
                    + this.L("atlas.expmod_entry_hint",
                        "Routes to the nearest map that ROLLED this Expedition modifier. "
                        + "A map's modifiers are only known once its chunk is revealed — "
                        + "maps still under fog carry no modifier data at all."));
            }
            else if (LocalizedDesc(entry.ContentName) is { Length: > 0 } d)
            {
                ImGuiHelper.ToolTip(d);
            }

            if (!grp.Locked)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("X"))
                {
                    grp.Contents.RemoveAt(ci);
                    ImGui.PopID();
                    return false;
                }
            }

            ImGui.PopID();
            return true;
        }

        // Wrapped grey hint line under an option (LootTracker style).
        private void Hint(string key, string fallback)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
            ImGui.TextUnformatted(this.L(key, fallback));
            ImGui.PopStyleColor();
            ImGui.PopTextWrapPos();
        }

        // ── Settings page ───────────────────────────────────────────────────────
        public override void DrawSettings()
        {
            settingsDrawnAt = Environment.TickCount64;

            ImGui.SeparatorText(this.L("atlas.find_maps", "Find maps"));
            DrawSearchField();
            if (ImGui.BeginTabBar("##atlas_find_tabs"))
            {
                if (ImGui.BeginTabItem(this.Loc.Title("atlas.tab.content", "Maps content", "atlas_tab_content")))
                {
                    DrawFindMaps();
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(this.Loc.Title("atlas.tab.expedition", "Expedition", "atlas_tab_expedition")))
                {
                    DrawLockedGroups(ExpeditionMapsGroupKey, ExpeditionModsGroupKey);
                    ImGui.Checkbox(this.L("atlas.hide_sea_without_mod", "Hide sea maps without a selected mod"), ref Settings.HideSeaMapsWithoutMod);
                    Hint("atlas.hide_sea_without_mod_hint", "While any Expedition mod above is ticked, Ocean maps that don't carry one get no label.");
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(this.Loc.Title("atlas.tab.citadels", "Citadels & Halls", "atlas_tab_citadels")))
                {
                    DrawLockedGroups(CitadelGroupKey);
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(this.Loc.Title("atlas.tab.unique", "Unique maps", "atlas_tab_unique")))
                {
                    DrawLockedGroups(UniqueGroupKey);
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(this.Loc.Title("atlas.tab.lineage", "Lineage gems", "atlas_tab_lineage")))
                {
                    DrawLockedGroups(LineageGroupKey);
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(this.Loc.Title("atlas.tab.ritual", "Ritual", "atlas_tab_ritual")))
                {
                    DrawLockedGroups(RitualGroupKey);
                    ImGui.SeparatorText(this.L("atlas.ritual_line", "Ritual line"));
                    DrawRitualSettings();
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(this.Loc.Title("atlas.tab.hideouts", "Player Hideouts", "atlas_tab_hideouts")))
                {
                    DrawHideoutSettings();
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(this.Loc.Title("atlas.tab.my_groups", "My groups", "atlas_tab_my_groups")))
                {
                    DrawUserContentGroups();
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(this.Loc.Title("atlas.tab.factions", "Factions", "atlas_tab_factions")))
                {
                    DrawFactionSettings();
                    ImGui.EndTabItem();
                }
                ImGui.EndTabBar();
            }
            ImGui.Spacing();

            if (ImGui.CollapsingHeader(this.Loc.Title("atlas.map_labels", "Map labels", "atlas_map_labels")))
                DrawMapLabelSettings();

            if (ImGui.CollapsingHeader(this.Loc.Title("atlas.content_icons", "Content icons", "atlas_content_icons")))
                DrawContentIconSettings();

            if (ImGui.CollapsingHeader(this.Loc.Title("atlas.routes_lines", "Routes and lines", "atlas_routes_lines")))
                DrawRouteSettings();

            if (ImGui.CollapsingHeader(this.Loc.Title("atlas.map_styles", "Map styles", "atlas_map_styles")))
                DrawMapStylesSettings();

            if (ImGui.CollapsingHeader(this.Loc.Title("atlas.advanced", "Advanced", "atlas_advanced")))
                DrawAdvancedSettings();
        }

        private void DrawMapLabelSettings()
        {
            ImGui.SeparatorText(this.L("atlas.which_maps", "Which maps get a label"));
            ImGui.Checkbox(this.L("atlas.hide_completed", "Hide completed maps"), ref Settings.HideCompletedMaps);
            ImGui.Checkbox(this.L("atlas.hide_not_accessible", "Hide maps you can't run yet"), ref Settings.HideNotAccessibleMaps);
            ImGui.Checkbox(this.L("atlas.hide_available", "Hide maps you can run now"), ref Settings.HideAvailableMaps);
            ImGuiHelper.ToolTip(this.L("atlas.hide_available_hint", "Hide maps that are accessible/runnable right now. Route/search targets stay visible."));
            Hint("atlas.which_maps_hint", "Search hits and route targets always keep their label.");
            ImGui.Checkbox(this.L("atlas.hide_map_window", "Hide the overlay while a map window is open"), ref Settings.HideWhenMapWindowOpen);
            Hint("atlas.hide_map_window_hint", "The window that opens when you click a map (Traverse) stays readable.");


            ImGui.Spacing();
            ImGui.SeparatorText(this.L("atlas.label_style", "Label style"));
            ImGui.Checkbox(this.L("atlas.compact_labels", "Compact labels (hops, icons and rating inside the label)"), ref Settings.CompactLabels);

            ImGui.Spacing();
            ImGui.SeparatorText(this.L("atlas.map_name_language", "Map name language"));
            DrawLanguageCombo();
            Hint("atlas.language_short", "Auto follows GameHelper's language; pick one to match your game client.");
            if (ImGui.Checkbox(this.L("atlas.universal_font", "Universal font (render map names in any language)"), ref Settings.UniversalFont))
            {
                if (Settings.UniversalFont)
                    UniversalFont.Apply(DllDirectory);
                else
                    UniversalFont.Restore();
            }
            ImGuiHelper.ToolTip(this.L("atlas.universal_font_hint", "Loads the plugin's bundled DejaVuSans + GNU Unifont into the overlay so " +
                "any-language map names render without configuring a font in GameHelper. Affects the whole overlay; " +
                "turning it off restores GameHelper's configured font."));
            Hint("atlas.universal_font_short", "Bundled font so names in any language render. Affects the whole overlay.");

            ImGui.Spacing();
            ImGui.SeparatorText(this.L("atlas.size_position", "Size and position"));
            ImGui.SetNextItemWidth(220);
            ImGui.SliderFloat(this.L("atlas.scale_multiplier", "Scale"), ref Settings.ScaleMultiplier, 0.5f, 3.0f, "%.2f");
            var nudge = Settings.AnchorNudge;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderFloat2(this.L("atlas.layout_nudge", "Label offset (px)"), ref nudge, -60f, 60f, "%.0f"))
                Settings.AnchorNudge = nudge;
            Hint("atlas.layout_nudge_hint", "Moves every map label relative to its node (X, Y).");

            ImGui.Spacing();
            ImGui.SeparatorText(this.L("atlas.maps_rating", "Map rating"));
            ImGui.Checkbox(this.L("atlas.map_rating_show", "Show map rating"), ref Settings.ShowMapRating);
            ImGuiHelper.ToolTip(this.L("atlas.map_rating_show_hint",
                "Draws each rated map's rating (0 = normal … 10 = terrible) as a colored pill " +
                "to the right of the map name: green → yellow → red."));
            Hint("atlas.map_rating_short", "A colored number next to the map name: 0 = fine … 10 = terrible.");
            ImGui.BeginDisabled(!Settings.ShowMapRating);
            if (ImGui.TreeNode(this.Loc.Title("atlas.edit_ratings", "Edit ratings", "atlas_edit_ratings")))
            {
                DrawRatingsTable();
                ImGui.TreePop();
            }
            ImGui.EndDisabled();
        }

        private void DrawLanguageCombo()
        {
            bool isAuto = IsAutoLang(Settings.Language);
            string autoLabel = this.L("atlas.lang_auto", "Auto (follow UI language)");
            string preview = isAuto ? $"{autoLabel} — {UiLanguageMapToken()}" : Settings.Language;
            ImGui.SetNextItemWidth(260);
            if (ImGui.BeginCombo(this.L("atlas.language", "Language"), preview))
            {
                if (ImGui.Selectable(autoLabel, isAuto) && !isAuto)
                {
                    Settings.Language = AutoLang;
                    ApplyContentLanguage(EffectiveLanguage);
                    InvalidateNodeCache();
                }
                if (isAuto)
                    ImGui.SetItemDefaultFocus();
                foreach (var lang in AvailableLanguages)
                {
                    bool selected = !isAuto && string.Equals(lang, Settings.Language, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable(lang, selected) && !selected)
                    {
                        Settings.Language = lang;
                        ApplyContentLanguage(lang);   // re-slice content name/desc overlays for the new language
                        InvalidateNodeCache();            // rebuild next frame so labels re-localize live
                    }
                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }
                ImGui.EndCombo();
            }
            ImGuiHelper.ToolTip(this.L("atlas.language_hint", "Display language for map-node names (from maps.json 'translates'). " +
                "Auto follows GameHelper's UI language; pick a specific language to match your game client instead. " +
                "Changing it re-labels nodes immediately. Map Group names are matched in the selected language."));
        }

        // Per-map rating table (0 = normal … 10 = terrible). Keyed by canonical English name
        // (config/mapratings.json), listed in the UI language, so ratings work on any client language.
        private void DrawRatingsTable()
        {
            ImGui.SetNextItemWidth(220);
            ImGui.InputTextWithHint("##RatingFilter", this.L("atlas.hint_filter", "filter…"), ref RatingFilter, 64);

            EnsureMapPickCache();
            if (!ImGui.BeginTable("##MapRatings", 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersOuter | ImGuiTableFlags.ScrollY,
                new Vector2(0, 320)))
                return;

            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn(this.L("atlas.rating_map_col", "Map"), ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn(this.L("atlas.rating_col", "Rating"), ImGuiTableColumnFlags.WidthFixed, 170f);
            ImGui.TableSetupColumn("##clear", ImGuiTableColumnFlags.WidthFixed, 26f);
            ImGui.TableHeadersRow();

            var rfilter = RatingFilter;
            foreach (var (english, localized) in MapPickCache)
            {
                if (!string.IsNullOrEmpty(rfilter)
                    && localized.IndexOf(rfilter, StringComparison.OrdinalIgnoreCase) < 0
                    && english.IndexOf(rfilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                ImGui.PushID(english);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(localized);

                ImGui.TableNextColumn();
                bool rated = Settings.MapRatings.TryGetValue(english, out int rating);
                if (rated)
                {
                    ImGui.ColorButton("##sw", RatingColor(rating),
                        ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoPicker | ImGuiColorEditFlags.NoDragDrop,
                        new Vector2(ImGui.GetFrameHeight(), ImGui.GetFrameHeight()));
                    ImGui.SameLine();
                }
                int v = rated ? rating : 0;
                ImGui.SetNextItemWidth(-1);
                // Unrated rows show "—" until first touched; any edit stores a rating.
                if (ImGui.SliderInt("##rating", ref v, 0, 10, rated ? "%d" : "—"))
                    Settings.MapRatings[english] = v;
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    SaveMapRatings();
                    InvalidateNodeCache();   // node ratings are baked into the cached node data
                }

                ImGui.TableNextColumn();
                if (rated && ImGui.SmallButton("X"))
                {
                    Settings.MapRatings.Remove(english);
                    SaveMapRatings();
                    InvalidateNodeCache();
                }
                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        private void DrawContentIconSettings()
        {
            ImGui.Checkbox(this.L("atlas.show_content_icons", "Show content icons"), ref Settings.ShowContentIcons);
            ImGuiHelper.ToolTip(this.L("atlas.show_content_icons_hint", "Draws each content as its in-game icon (from Plugins\\Atlas\\icons\\<name>.png) above the map " +
                "name. Content without an icon file falls back to its text name. Icons are suppressed on visible nodes " +
                "(the game already draws them there) and shown only on hidden ones."));
            Hint("atlas.content_icons_short", "Icons above maps whose content the game hides (fog, far away). Visible nodes keep the game's own icons.");

            ImGui.BeginDisabled(!Settings.ShowContentIcons);
            ImGui.SetNextItemWidth(220);
            ImGui.SliderFloat(this.L("atlas.content_icon_size", "Icon size"), ref Settings.ContentIconSize, 16f, 64f, "%.0f px");
            var iconOffset = Settings.ContentIconOffset;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderFloat2(this.L("atlas.content_icon_offset", "Icon offset (X, Y)"), ref iconOffset, -64f, 64f, "%.0f"))
                Settings.ContentIconOffset = iconOffset;
            ImGui.EndDisabled();
        }

        private void DrawRouteSettings()
        {
            ImGui.SeparatorText(this.L("atlas.routes", "Routes"));
            ImGui.Checkbox(this.L("atlas.shortest_path", "Route through the atlas connections"), ref Settings.RouteLinesThroughNodes);
            ImGuiHelper.ToolTip(this.L("atlas.shortest_path_hint", "Route lines follow the shortest hop-path through the revealed atlas edges " +
                "(from the nearest accessible node). When off, a straight line is drawn instead."));
            Hint("atlas.shortest_path_short", "Shortest path from your nearest runnable map. Off = a straight line.");
            ImGui.SetNextItemWidth(220);
            ImGui.SliderFloat(this.L("atlas.path_thickness", "Route thickness"), ref Settings.PathLineThickness, 1.0f, 8.0f, "%.1f");
            ImGui.SetNextItemWidth(220);
            ImGui.SliderFloat(this.L("atlas.arrow_spacing", "Arrow spacing"), ref Settings.RouteArrowSpacing, 6.0f, 18.0f, "%.0f");
            ImGuiHelper.ToolTip(this.L("atlas.arrow_spacing_hint", "Gap between the direction arrows drawn along a route (higher = more spread out)."));
            ImGui.SetNextItemWidth(220);
            ImGui.SliderFloat(this.L("atlas.search_route_range", "Search route range"), ref Settings.DrawSearchInRange, 1.0f, 10.0f, "%.1f");
            Hint("atlas.search_route_range_hint", "How far (in screens) a search hit may be and still get a route line.");

            bool pointer = Settings.ShowOffscreenContentPointer;
            if (ImGui.Checkbox(this.L("atlas.offscreen_pointer", "Off-screen content pointer"), ref pointer))
                Settings.ShowOffscreenContentPointer = pointer;
            ImGuiHelper.ToolTip(this.L("atlas.offscreen_pointer_hint",
                "For each enabled entry below, its nearest off-screen map gets a line from the screen centre " +
                "with an arrow at the screen edge in the entry's colour. Hover the arrow to see the target and hops.\n\n" +
                "A pointer needs a real route: a map with no path from your accessible maps, or one farther " +
                "than the entry's hop limit, gets none. Needs \"Route lines through nodes\"."));
            Hint("atlas.offscreen_pointer_short", "A marker at the screen edge pointing to a route target that is off-screen.");
            ImGui.BeginDisabled(!Settings.ShowOffscreenContentPointer);
            ImGui.SetNextItemWidth(220);
            float pointerRange = Settings.OffscreenPointerRange;
            if (ImGui.SliderFloat(this.L("atlas.offscreen_range", "Off-screen range (screens)"), ref pointerRange, 0f, 10f, "%.1f"))
                Settings.OffscreenPointerRange = MathF.Max(0f, pointerRange);
            ImGuiHelper.ToolTip(this.L("atlas.offscreen_range_hint",
                "How far outside the view a pointer may reach, in screens (0 = no limit). The hop count " +
                "can't do this job: hops are counted from your accessible maps, which are scattered over " +
                "the whole atlas, so a map on the far side of the world reads as 0-3 hops just like the " +
                "one next door — its pointer would send you scrolling forever."));
            ImGui.EndDisabled();

            ImGui.Spacing();
            ImGui.SeparatorText(this.L("atlas.connections", "Connections"));
            ImGui.Checkbox(this.L("atlas.show_connections", "Show node connections"), ref Settings.ShowAtlasGraph);
            ImGuiHelper.ToolTip(this.L("atlas.show_connections_hint", "Draw the atlas connection graph — a faint line along every edge between adjacent map nodes, beneath the labels and routes."));
            ImGui.BeginDisabled(!Settings.ShowAtlasGraph);
            ColorSwatch("##AtlasGraphColor", ref Settings.AtlasGraphLineColor);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(184);
            ImGui.SliderFloat(this.L("atlas.connection_thickness", "Connection thickness"), ref Settings.AtlasGraphThickness, 0.5f, 5.0f, "%.1f");
            ImGui.EndDisabled();

            ImGui.Spacing();
            ImGui.SeparatorText(this.L("atlas.biomes", "Biomes"));
            ImGui.Checkbox(this.L("atlas.show_biome_border", "Show biome border"), ref Settings.ShowBiomeBorder);
            Hint("atlas.biome_border_short", "Colored frame around each map label by its biome.");
            ImGui.BeginDisabled(!Settings.ShowBiomeBorder);
            ImGui.SetNextItemWidth(220);
            ImGui.SliderFloat(this.L("atlas.biome_border_thickness", "Border thickness"), ref Settings.BiomeBorderThickness, 1.0f, 6.0f, "%.1f");
            if (ImGui.TreeNode(this.Loc.Title("atlas.biome_settings", "Biome colors", "atlas_biome")))
            {
                DrawBiomeTable();
                ImGui.TreePop();
            }
            ImGui.EndDisabled();
        }

        private void DrawBiomeTable()
        {
            if (!ImGui.BeginTable("split", 3))
                return;
            foreach (var biome in Biomes)
            {
                ImGui.TableNextColumn();
                var id = biome.Key;
                var info = biome.Value;

                if (!Settings.BiomeOverrides.TryGetValue(id, out var ov))
                {
                    ov = new ContentOverride();
                    Settings.BiomeOverrides[id] = ov;
                }

                bool show = ov.Show ?? info.Show;
                if (ImGui.Checkbox($"##Show##{id}", ref show))
                {
                    ov.Show = show;
                    ApplyBiomeOverrides();
                }

                var border = ov.BorderColor ?? info.BdColor;
                ImGui.SameLine();
                ColorSwatch($"{this.L("atlas.border_color", "Border Color")}##Biome{id}", ref border);
                if (!ColorsEqual(border, ov.BorderColor ?? info.BdColor))
                {
                    ov.BorderColor = border;
                    ApplyBiomeOverrides();
                }

                var label = string.IsNullOrWhiteSpace(info.Label) ? $"Biome {id}" : info.Label;
                ImGui.SameLine();
                ImGui.Text(label);
            }
            ImGui.EndTable();
        }

        // Ritual atlas line (to the Crux of Nothingness): mod prediction + "Head of the king" planner.
        private void DrawRitualSettings()
        {
            if (ImGui.Checkbox(this.L("atlas.ritual_predict", "Show Ritual mods (on hover)"), ref Settings.ShowRitualPrediction))
                InvalidateNodeCache(); // the mod-text read is gated on this toggle
            ImGuiHelper.ToolTip(this.L("atlas.ritual_predict_hint",
                "Shows the Rite mods of the Ritual atlas line (the line drawn to the Crux of " +
                "Nothingness): the game's own mods on committed line nodes (blue), plus the exact " +
                "predicted mods (green) every still-reachable node WILL roll — the whole look-ahead " +
                "chain into the fog, before you click, including which nodes get a second mod. Before " +
                "the first node is placed, hover any accessible map in line mode to preview the whole " +
                "chain that start would give. Predicted labels are in English."));
            Hint("atlas.ritual_predict_short", "In line mode: the Rite mods each node of the line will roll, before you click.");

            ImGui.Checkbox(this.L("atlas.ritual_planner", "Head of the king planner window"), ref Settings.ShowRitualPlanner);
            ImGuiHelper.ToolTip(this.L("atlas.ritual_planner_hint",
                "Opens a window while the atlas is in line-drawing mode listing every path the line " +
                "could take from every possible start map, with the predicted reward chain for each. " +
                "Pick desired rewards in the filter dropdown (a path shows if ANY of them is in its " +
                "chain); tick a path to highlight its route on the atlas and draw a ray to its first " +
                "map. Closing the window with X also clears this checkbox."));
            Hint("atlas.ritual_planner_short", "In line mode: every possible path with its predicted rewards, sorted by the weights below.");
            ImGui.BeginDisabled(!Settings.ShowRitualPlanner);
            ImGui.SetNextItemWidth(220);
            ImGui.SliderFloat(this.L("atlas.ritual_planner_font", "Planner font size"), ref Settings.RitualPlannerFontScale, 0.5f, 3.0f, "%.2fx");
            if (ImGui.TreeNode(this.Loc.Title("atlas.ritual_weights", "Reward weights", "atlas_ritual_weights")))
            {
                this.DrawRewardWeightsTable();
                ImGui.TreePop();
            }
            ImGui.EndDisabled();
            // The "Log Ritual rolls (RE)" debug toggle stays hidden; LogRitualRolls works when set in config/settings.txt.

        }

        private void DrawHideoutSettings()
        {
            ImGui.Checkbox(this.L("atlas.show_hideout_window", "Show hideout rewards window"), ref Settings.ShowHideoutRewardsWindow);
            ImGuiHelper.ToolTip(this.L("atlas.show_hideout_window_hint", "Lists other players' hideouts on the loaded atlas area grouped by reward, with distance in maps. Click a hideout to draw a route to it. Only hideouts the client has streamed in are known."));
            Hint("atlas.show_hideout_window_short", "Other players' hideouts grouped by reward; click one to route to it.");
            ImGui.Checkbox(this.L("atlas.show_hideout_labels", "Show reward labels on hideouts"), ref Settings.ShowHideoutRewardLabels);
        }

        private void DrawMapStylesSettings()
        {
            Hint("atlas.map_styles_hint", "Color the labels of chosen maps. Groups higher in the list win when a map is in several.");
            ImGui.SetNextItemWidth(220);
            ImGui.InputTextWithHint("##MapGroupName", this.L("atlas.hint_group_name", "group name"), ref Settings.GroupNameInput, 256);
            ImGui.SameLine();
            if (ImGui.Button(this.L("atlas.add_map_group", "Add new map group")))
            {
                Settings.MapGroups.Add(new MapGroupSettings(Settings.GroupNameInput, Settings.DefaultBackgroundColor, Settings.DefaultFontColor));
                Settings.GroupNameInput = string.Empty;
            }

            for (int i = 0; i < Settings.MapGroups.Count; i++)
            {
                var mapGroup = Settings.MapGroups[i];
                if (!ImGui.TreeNode($"{mapGroup.Name}##MapGroup{i}"))
                    continue;

                float buttonSize = ImGui.GetFrameHeight();
                if (TriangleButton($"##Up{i}", buttonSize, new Vector4(1, 1, 1, 1), true))
                    MoveMapGroup(i, -1);
                ImGui.SameLine();
                if (TriangleButton($"##Down{i}", buttonSize, new Vector4(1, 1, 1, 1), false))
                    MoveMapGroup(i, 1);
                ImGui.SameLine();
                if (ImGui.Button($"{this.L("atlas.rename_group", "Rename Group")}##{i}"))
                {
                    NewGroupName = mapGroup.Name;
                    ImGui.OpenPopup($"RenamePopup##{i}");
                }
                ImGui.SameLine();
                if (ImGui.Button($"{this.L("atlas.delete_group", "Delete Group")}##{i}"))
                    DeleteMapGroup(i);
                ImGui.SameLine();
                ColorSwatch($"##MapGroupBackgroundColor{i}", ref mapGroup.BackgroundColor);
                ImGui.SameLine();
                ImGui.Text(this.L("atlas.background_color", "Background Color"));
                ImGui.SameLine();
                ColorSwatch($"##MapGroupFontColor{i}", ref mapGroup.FontColor);
                ImGui.SameLine();
                ImGui.Text(this.L("atlas.font_color", "Font Color"));

                for (int j = 0; j < mapGroup.Maps.Count; j++)
                {
                    var mapName = mapGroup.Maps[j];
                    if (ImGui.InputTextWithHint($"##MapName{i}-{j}", this.L("atlas.hint_map_name", "map name"), ref mapName, 256))
                        mapGroup.Maps[j] = mapName;

                    ImGui.SameLine();
                    if (ImGui.Button($"{this.L("atlas.delete", "Delete")}##MapNameDelete{i}-{j}"))
                    {
                        mapGroup.Maps.RemoveAt(j);
                        break;
                    }
                }

                if (ImGui.Button($"{this.L("atlas.add_new_map", "Add new map")}##AddNewMap{i}"))
                    mapGroup.Maps.Add(string.Empty);

                // Pick a map from a filtered list instead of typing it. Stores the localized name (map
                // styles match by the displayed name in the selected language); the filter narrows by
                // localized or English name. Skips maps already in the group.
                ImGui.SameLine();
                ImGui.SetNextItemWidth(220);
                if (ImGui.BeginCombo($"##MapGroupAdd{i}", this.L("atlas.add_from_list", "Add from list…")))
                {
                    EnsureMapPickCache();
                    ImGui.SetNextItemWidth(-1);
                    ImGui.InputTextWithHint($"##MapGroupFilter{i}", this.L("atlas.hint_filter", "filter…"), ref MapGroupAddFilter, 64);
                    var gfilter = MapGroupAddFilter;
                    foreach (var (english, localized) in MapPickCache)
                    {
                        if (!string.IsNullOrEmpty(gfilter)
                            && localized.IndexOf(gfilter, StringComparison.OrdinalIgnoreCase) < 0
                            && english.IndexOf(gfilter, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (mapGroup.Maps.Exists(m => NormalizeName(m).Equals(localized, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        if (ImGui.Selectable($"{localized}##mg{english}"))
                        {
                            mapGroup.Maps.Add(localized);
                            MapGroupAddFilter = string.Empty;
                        }
                    }
                    ImGui.EndCombo();
                }

                if (ImGui.BeginPopupModal($"RenamePopup##{i}", ImGuiWindowFlags.AlwaysAutoResize))
                {
                    ImGui.InputText(this.L("atlas.new_name", "New Name"), ref NewGroupName, 256);
                    if (ImGui.Button(this.L("atlas.ok", "OK")))
                    {
                        mapGroup.Name = NewGroupName;
                        ImGui.CloseCurrentPopup();
                    }
                    ImGui.SameLine();
                    if (ImGui.Button(this.L("atlas.cancel", "Cancel")))
                        ImGui.CloseCurrentPopup();
                    ImGui.EndPopup();
                }
                ImGui.TreePop();
            }
        }

        private void DrawAdvancedSettings()
        {
            ImGui.SeparatorText(this.L("atlas.input", "Input"));
            if (ImGui.Checkbox(this.L("atlas.controller_mode", "Controller Mode"), ref Settings.ControllerMode))
                InvalidateNodeCache(); // re-resolve the panel on the other layout next frame
            ImGuiHelper.ToolTip(this.L("atlas.controller_mode_hint", "GameHelper auto-detects controller mode, so you normally don't need this. " +
                "Tick it only to FORCE the controller Atlas layout if auto-detect ever fails. Either way the " +
                "plugin falls back to the other layout when the selected one isn't found. In controller mode " +
                "the overlay also stays visible while the inventory is open."));
            Hint("atlas.controller_mode_short", "Only if auto-detection of the controller layout fails.");

            ImGui.Spacing();
            ImGui.SeparatorText(this.L("atlas.performance", "Performance"));
            if (ImGui.Checkbox(this.L("atlas.incremental_cache", "Incremental node cache"), ref Settings.IncrementalNodeCache))
                InvalidateNodeCache();
            ImGuiHelper.ToolTip(this.L("atlas.incremental_cache_hint",
                "Re-read only the atlas nodes that changed (fog opened, state or content changed), the " +
                "nodes on screen, and a small rotating slice; reuse the rest. Turn off to re-read every " +
                "node on each refresh (the old behaviour) — e.g. to compare the timings below."));
            Hint("atlas.incremental_cache_short", "Re-read only changed and on-screen nodes. Off = re-read all (old behaviour).");
            ImGui.TextDisabled(this.LF("atlas.perf_refresh",
                "Node refresh: {0:0.00} ms (avg {1:0.00}, max {2:0.00} / 10 s), every {3} frames",
                perfRefreshLastMs, perfRefreshAvgMs, perfRefreshMaxMs, CacheRefreshFrames));
            ImGui.TextDisabled(this.LF("atlas.perf_nodes", "Nodes: {0}, re-read last refresh: {1}",
                perfNodesTotal, perfNodesReread));
            ImGui.TextDisabled(this.LF("atlas.perf_draw", "Overlay frame (DrawUI): {0:0.00} ms avg",
                perfDrawAvgMs));
            foreach (var kv in perfPhases)
                ImGui.TextDisabled($"    {kv.Key}: {kv.Value:0.00} ms");

            ImGui.Spacing();
            ImGui.SeparatorText(this.L("atlas.debug", "Debug"));
            ImGui.Checkbox(this.L("atlas.show_node_index", "Show Node Index (debug/RE)"), ref Settings.ShowNodeIndex);
            ImGuiHelper.ToolTip(this.L("atlas.show_node_index_hint", "DEBUG: draws each node's child-index (its number in the atlas-panel child list) as a badge " +
                "to the left of the map name, so a node referenced by number is easy to locate on-screen."));
        }
    }
}
