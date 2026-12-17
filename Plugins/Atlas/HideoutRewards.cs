namespace Atlas
{
    using GameHelper.Utils;
    using GameOffsets.Natives;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Drawing;
    using System.Globalization;
    using System.Linq;
    using System.Numerics;

    // Player-hideout rewards (0.5.5h). Another player's hideout shows on the atlas as a map node with
    // MapId "PlayerAtlasHideout"; the owner picked a reward from EndgamePlayerHideoutRewards.dat and a
    // mod set for the maps around it. Verified live (obsidian poe2/PlayerHideoutRewards.md):
    //   node +0x3B0  std::wstring  owner BattleTag ("Name#1234")
    //   node +0x3D0  row*          EndgamePlayerHideoutRewards row (row+0x08 i16 key, row+0x1E wchar* name)
    // The client only holds hideouts of the atlas region it has streamed in (they unload when you
    // scroll far away and come back with a different child index — everything here is keyed by grid).
    public sealed partial class Atlas
    {
        private const string PlayerHideoutMapId = "PlayerAtlasHideout";
        private const int HideoutOwnerOffset = 0x3D8;      // 1.0: 0x3B0 -> 0x3D8
        private const int HideoutRewardRowOffset = 0x3F8;  // 1.0: 0x3D0 -> 0x3F8 (row fields +0x08/+0x1E: live-check)
        private const int HideoutRewardKeyOffset = 0x08;
        private const int HideoutRewardNameOffset = 0x1E;

        private sealed class HideoutEntry
        {
            public StdTuple2D<int> Grid;
            public IntPtr Address;
            public string Owner;
            public string Reward;
            public int RewardKey;
            public int Hops = -1;          // maps away from the accessible frontier; -1 = unreachable/unknown
        }

        private readonly List<HideoutEntry> hideoutCache = new();
        private StdTuple2D<int>? hideoutSelected;   // grid of the hideout whose route is drawn
        private string hideoutFilter = string.Empty;

        private bool HideoutFeatureOn => Settings.ShowHideoutRewardsWindow || Settings.ShowHideoutRewardLabels;

        // Runs on the node-cache interval. Only the (few) hideout nodes are read; the BFS for the
        // "maps away" column is done only while the window is open.
        private void RefreshHideoutCache(IntPtr atlasPanelAddr)
        {
            hideoutCache.Clear();
            if (!this.HideoutFeatureOn)
                return;

            foreach (var nd in nodeCache)
            {
                if (!string.Equals(nd.InternalId, PlayerHideoutMapId, StringComparison.Ordinal))
                    continue;

                var entry = new HideoutEntry
                {
                    Grid = nd.GridPosition,
                    Address = nd.Address,
                    Owner = ReadGameWString(IntPtr.Add(nd.Address, HideoutOwnerOffset)),
                };

                var row = Read<IntPtr>(IntPtr.Add(nd.Address, HideoutRewardRowOffset));
                if (row != IntPtr.Zero)
                {
                    entry.RewardKey = Read<short>(IntPtr.Add(row, HideoutRewardKeyOffset));
                    var namePtr = Read<IntPtr>(IntPtr.Add(row, HideoutRewardNameOffset));
                    entry.Reward = namePtr == IntPtr.Zero ? string.Empty : ReadWideString(namePtr, 96);
                }

                if (string.IsNullOrWhiteSpace(entry.Reward))
                    entry.Reward = "?";
                hideoutCache.Add(entry);
            }

            if (hideoutCache.Count == 0 || !Settings.ShowHideoutRewardsWindow)
                return;

            var graph = GetConnectionGraph(atlasPanelAddr);
            var sources = new HashSet<StdTuple2D<int>>(GridEq);
            var blocked = new HashSet<StdTuple2D<int>>(GridEq);
            foreach (var nd in nodeCache)
            {
                if (nd.State == AtlasNodeState.AccessibleNow)
                    sources.Add(nd.GridPosition);
                else if (nd.State == AtlasNodeState.Failed)
                    blocked.Add(nd.GridPosition);
            }

            var cameFrom = MultiSourceBfs(graph, sources, blocked);
            foreach (var h in hideoutCache)
            {
                var path = PathFromAccessible(h.Grid, cameFrom, sources);
                h.Hops = path == null ? -1 : path.Count - 1;
            }
        }

        // Route to the selected hideout, appended to the frame's pending routes (same chevron style
        // as search/content routes). Needs the per-frame route data, so DrawUI forces wantRoute on.
        private void AddHideoutRoute(
            List<(List<StdTuple2D<int>> path, uint color, float thickness)> pendingRoutes,
            Dictionary<StdTuple2D<int>, StdTuple2D<int>> cameFrom,
            HashSet<StdTuple2D<int>> sources,
            ImDrawListPtr drawList,
            Vector2 playerLocation,
            float uiScale)
        {
            if (hideoutSelected is not { } target || cameFrom == null || sources == null)
                return;
            var path = PathFromAccessible(target, cameFrom, sources);
            if (path == null || path.Count < 2)
                return;
            var col = ImGuiHelper.Color(new Vector4(1f, 0.8f, 0.2f, 1f));
            float th = MathF.Max(1.5f, uiScale * Settings.PathLineThickness * 2f);
            pendingRoutes.Add((path, col, th));

            // The route only draws between on-screen nodes, so when the entry node (path[0]) is
            // off-screen nothing shows where to scroll. Same fix as the "Head of the King" planner:
            // a ray from the player to the entry node (its centre is valid off-screen too) plus a
            // ring on it. Near entries skip the ray -- the route itself is already in view.
            if (!TryGetNodeCenter(path[0], out var startC))
                return;
            drawList.ChannelsSetCurrent(ChannelLines);
            var disp = ImGui.GetIO().DisplaySize;
            float rayMinLen = 0.7f * MathF.Min(disp.X, disp.Y);
            bool offScreen = startC.X < 0 || startC.Y < 0 || startC.X > disp.X || startC.Y > disp.Y;
            float rayTh = MathF.Max(2f, 2.5f * uiScale);
            if (offScreen || Vector2.Distance(playerLocation, startC) >= rayMinLen)
                drawList.AddLine(playerLocation, startC, col, rayTh);
            drawList.AddCircle(startC, 16f * uiScale, col, 0, rayTh);
            drawList.AddCircle(startC, 20f * uiScale, col, 0, MathF.Max(1f, rayTh * 0.5f));
        }

        // Screen centre of the node at `grid`, read from the node cache (works for off-screen nodes,
        // unlike the frame's routeCenters, which keeps only nodes inside the panel).
        private bool TryGetNodeCenter(StdTuple2D<int> grid, out Vector2 center)
        {
            foreach (var nd in nodeCache)
            {
                if (!nd.GridPosition.Equals(grid))
                    continue;
                var ub = Read<UiElementBaseOffset>(nd.Address);
                var sc = ComputeScalePair(in ub);
                center = GetLeafTopLeft(in ub) + new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y) * 0.5f;
                return true;
            }
            center = default;
            return false;
        }

        // Reward label above every on-screen hideout node.
        private void DrawHideoutLabels(ImDrawListPtr drawList, in RectangleF panelRect, float uiScale)
        {
            if (!Settings.ShowHideoutRewardLabels || hideoutCache.Count == 0)
                return;

            drawList.ChannelsSetCurrent(ChannelLabels);
            foreach (var h in hideoutCache)
            {
                var ub = Read<UiElementBaseOffset>(h.Address);
                var sc = ComputeScalePair(in ub);
                var tl = GetLeafTopLeft(in ub);
                var sz = new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y);
                var center = tl + sz * 0.5f;
                if (!panelRect.Contains(center.X, center.Y))
                    continue;

                string text = "★ " + h.Reward;
                var ts = ImGui.CalcTextSize(text);
                var pos = new Vector2(center.X - ts.X * 0.5f, center.Y - sz.Y * 0.5f - ts.Y - 6f * uiScale);
                if (popupRects.Count > 0 && IsUnderPopup(new RectangleF(pos.X - 4, pos.Y - 2, ts.X + 8, ts.Y + 4)))
                    continue;
                bool sel = hideoutSelected is { } s && s.Equals(h.Grid);
                drawList.AddRectFilled(pos - new Vector2(4, 2), pos + ts + new Vector2(4, 2),
                    ImGuiHelper.Color(sel ? new Vector4(0.45f, 0.3f, 0f, 0.92f) : new Vector4(0.1f, 0.08f, 0.02f, 0.88f)), 3f);
                drawList.AddRect(pos - new Vector2(4, 2), pos + ts + new Vector2(4, 2),
                    ImGuiHelper.Color(new Vector4(1f, 0.8f, 0.2f, 1f)), 3f);
                drawList.AddText(pos, ImGuiHelper.Color(new Vector4(1f, 0.9f, 0.6f, 1f)), text);
            }
        }

        // The list window: one row per reward (count of hideouts offering it, nearest distance),
        // expandable to the individual hideouts; clicking a hideout draws a route to it.
        private void DrawHideoutWindow()
        {
            if (!Settings.ShowHideoutRewardsWindow)
                return;

            ImGui.SetNextWindowSize(new Vector2(420, 360), ImGuiCond.FirstUseEver);
            bool open = true;
            if (!ImGui.Begin(this.Loc.Title("atlas.hideout_title", "Hideout rewards", "AtlasHideoutRewards"), ref open))
            {
                ImGui.End();
                return;
            }

            if (!open)
                Settings.ShowHideoutRewardsWindow = false;

            ImGui.SetNextItemWidth(MathF.Max(120f, ImGui.GetContentRegionAvail().X - 90f));
            ImGui.InputTextWithHint("##hideoutFilter", this.L("atlas.hideout_filter", "filter reward / owner…"), ref hideoutFilter, 64);
            ImGui.SameLine();
            if (ImGui.Button(this.L("atlas.hideout_clear_route", "Clear route")))
                hideoutSelected = null;

            ImGui.TextDisabled(string.Format(CultureInfo.InvariantCulture,
                this.L("atlas.hideout_count", "{0} hideouts in the loaded atlas area"), hideoutCache.Count));

            var filtered = hideoutCache.Where(h => string.IsNullOrWhiteSpace(hideoutFilter)
                || h.Reward.Contains(hideoutFilter, StringComparison.OrdinalIgnoreCase)
                || (h.Owner?.Contains(hideoutFilter, StringComparison.OrdinalIgnoreCase) ?? false));

            var groups = filtered
                .GroupBy(h => h.Reward)
                .Select(g => new { Reward = g.Key, Items = g.OrderBy(HopsSortKey).ToList() })
                .OrderBy(g => HopsSortKey(g.Items[0]))
                .ThenBy(g => g.Reward, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (ImGui.BeginTable("##hideouts", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY))
            {
                ImGui.TableSetupColumn(this.L("atlas.hideout_col_reward", "Reward"), ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn(this.L("atlas.hideout_col_count", "Hideouts"), ImGuiTableColumnFlags.WidthFixed, 70f);
                ImGui.TableSetupColumn(this.L("atlas.hideout_col_away", "Maps away"), ImGuiTableColumnFlags.WidthFixed, 80f);
                ImGui.TableHeadersRow();

                foreach (var g in groups)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    bool expanded = ImGui.TreeNodeEx(g.Reward + "##" + g.Reward, ImGuiTreeNodeFlags.SpanFullWidth);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(g.Items.Count.ToString(CultureInfo.InvariantCulture));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(HopsText(g.Items[0]));

                    if (!expanded)
                        continue;

                    foreach (var h in g.Items)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        bool sel = hideoutSelected is { } s && s.Equals(h.Grid);
                        string label = string.Format(CultureInfo.InvariantCulture, "{0}  ({1},{2})##ho{1}_{2}",
                            string.IsNullOrEmpty(h.Owner) ? "?" : h.Owner, h.Grid.X, h.Grid.Y);
                        if (ImGui.Selectable(label, sel, ImGuiSelectableFlags.SpanAllColumns))
                            hideoutSelected = sel ? null : h.Grid;
                        ImGui.TableNextColumn();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(HopsText(h));
                    }

                    ImGui.TreePop();
                }

                ImGui.EndTable();
            }

            ImGui.End();
        }

        private static int HopsSortKey(HideoutEntry h) => h.Hops < 0 ? int.MaxValue : h.Hops;

        private static string HopsText(HideoutEntry h) =>
            h.Hops < 0 ? "—" : h.Hops.ToString(CultureInfo.InvariantCulture);
    }
}
