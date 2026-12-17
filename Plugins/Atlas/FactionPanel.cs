namespace Atlas
{
    using GameHelper;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Net.Http;
    using System.Numerics;
    using System.Threading.Tasks;

    // Faction standings of the castle league (three joinable factions; faction strength drives the
    // bonuses). Source: GGG's public endpoint web.poecdn.com/api/endgame-castles/<league>, which lists
    // every castle with its faction, owner, relative strength and commanders. Fetched in the background
    // (only while the atlas is open, at most every RefreshInterval) and shown as a small window.
    public sealed partial class Atlas
    {
        private static readonly HttpClient FactionHttp = CreateFactionHttp();

        private static HttpClient CreateFactionHttp()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36");
            return http;
        }
        private TimeSpan FactionRefreshInterval =>
            TimeSpan.FromMinutes(Math.Clamp((Settings.FactionRefreshMinutes + 2) / 5 * 5, 5, 60));
        private static readonly string[] FactionOrder = { "Ezomyte", "Maraketh", "Karui" };

        private sealed class FactionStat
        {
            public int Castles;
            public long Commanders;
            public double StrengthSum;
        }

        private readonly object factionLock = new();
        private Dictionary<string, FactionStat> factionStats;   // null until the first successful fetch
        private int factionTotalCastles;
        private DateTime? factionLastUpdate;
        private int factionBloodMoon, factionUnderAttack;
        private string factionError;
        private string factionLeagueFetched;
        private DateTime factionNextFetch = DateTime.MinValue;
        private bool factionFetching;
        private bool factionForceFetch;
        private bool factionDragging;
        private IntPtr factionXpBar;               // cached experience-bar element (default anchor)
        private DateTime factionXpNextResolve = DateTime.MinValue;
        private Vector2 factionLastAutoPos;
        private static readonly uint[] XpBarFingerprints = { 0x005026F1, 0x004426F3 };  // GameUi → strip → XP bar (LootTracker)

        // Settings tab "Factions".
        private void DrawFactionSettings()
        {
            ImGui.Checkbox(this.L("atlas.faction_show", "Show faction standings window"), ref Settings.ShowFactionPanel);
            Hint("atlas.faction_hint", "Castles per faction from GGG's endgame-castles API. Off = no requests at all; on = polled only while the atlas is open.");
            ImGui.BeginDisabled(!Settings.ShowFactionPanel);
            ImGui.SetNextItemWidth(260);
            if (ImGui.InputText(this.L("atlas.faction_league", "League"), ref Settings.FactionLeague, 64))
                factionForceFetch = true;
            ImGui.SetNextItemWidth(260);
            int mins = Math.Clamp(Settings.FactionRefreshMinutes / 5, 1, 12);
            if (ImGui.SliderInt(this.L("atlas.faction_refresh", "Refresh every"), ref mins, 1, 12,
                    (mins * 5).ToString(CultureInfo.InvariantCulture) + " " + this.L("atlas.faction_min", "min")))
                Settings.FactionRefreshMinutes = mins * 5;
            ImGui.Checkbox(this.L("atlas.faction_compact", "Compact layout"), ref Settings.FactionPanelCompact);
            if (ImGui.Button(this.L("atlas.faction_reset_pos", "Reset window position")))
                Settings.FactionPanelPos = null;
            Hint("atlas.faction_pos_hint", "By default the window sits at the right end of the experience bar, next to the army window. Drag it to pin it elsewhere.");
            ImGui.EndDisabled();
        }

        // Experience bar resolved by Flags fingerprint (same walk as LootTracker); cached + revalidated.
        private bool TryGetXpBarRect(out Vector2 pos, out Vector2 size)
        {
            pos = size = default;
            if (factionXpBar != IntPtr.Zero)
            {
                var f = Read<uint>(IntPtr.Add(factionXpBar, NodeFlagsOffset));
                if ((f & ~IsVisibleMask) != (XpBarFingerprints[^1] & ~IsVisibleMask))
                    factionXpBar = IntPtr.Zero;
            }
            if (factionXpBar == IntPtr.Zero)
            {
                if (DateTime.UtcNow < factionXpNextResolve)
                    return false;
                factionXpNextResolve = DateTime.UtcNow.AddSeconds(1);
                var gameUi = Core.States.InGameStateObject?.GameUi?.Address ?? IntPtr.Zero;
                if (gameUi == IntPtr.Zero)
                    return false;
                factionXpBar = WalkXpFingerprint(gameUi, 0);
                if (factionXpBar == IntPtr.Zero)
                    return false;
            }
            var ub = Read<UiElementBaseOffset>(factionXpBar);
            if ((ub.Flags & IsVisibleMask) == 0)
                return false;
            var sc = ComputeScalePair(in ub);
            size = new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y);
            pos = GetFinalTopLeft(in ub);
            return size.X > 50f && size.Y > 2f && !float.IsNaN(pos.X) && !float.IsNaN(pos.Y);
        }

        private IntPtr WalkXpFingerprint(IntPtr parent, int step)
        {
            if (step == XpBarFingerprints.Length)
                return parent;
            var el = Read<UiElement>(parent);
            int n = el.Length;
            if (n <= 0 || n > 4000)
                return IntPtr.Zero;
            uint target = XpBarFingerprints[step] & ~IsVisibleMask;
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < n; i++)
                {
                    var child = el.GetChildAddress(i);
                    if (child == IntPtr.Zero)
                        continue;
                    uint f = Read<uint>(IntPtr.Add(child, NodeFlagsOffset));
                    if ((f & ~IsVisibleMask) != target || (((f & IsVisibleMask) != 0) != (pass == 0)))
                        continue;
                    var deeper = WalkXpFingerprint(child, step + 1);
                    if (deeper != IntPtr.Zero)
                        return deeper;
                }
            return IntPtr.Zero;
        }

        private void RequestFactionData()
        {
            var league = (Settings.FactionLeague ?? string.Empty).Trim();
            if (league.Length == 0 || factionFetching)
                return;
            if (DateTime.UtcNow < factionNextFetch && league == factionLeagueFetched && !factionForceFetch)
                return;
            factionForceFetch = false;

            factionFetching = true;
            factionNextFetch = DateTime.UtcNow + FactionRefreshInterval;
            Task.Run(async () =>
            {
                try
                {
                    var url = "https://web.poecdn.com/api/endgame-castles/" + Uri.EscapeDataString(league);
                    var json = await FactionHttp.GetStringAsync(url).ConfigureAwait(false);
                    var root = JObject.Parse(json);
                    var stats = new Dictionary<string, FactionStat>(StringComparer.OrdinalIgnoreCase);
                    int total = 0, bloodMoon = 0, underAttack = 0;
                    if (root["data"] is JArray data)
                    {
                        foreach (var c in data)
                        {
                            var faction = (string)c["faction"];
                            if (string.IsNullOrEmpty(faction))
                                continue;
                            if (!stats.TryGetValue(faction, out var st))
                                stats[faction] = st = new FactionStat();
                            st.Castles++;
                            st.Commanders += (long?)c["commanders"] ?? 0;
                            st.StrengthSum += (double?)c["relative_strength"] ?? 0;
                            total++;
                            // Castle flags (empty so far): count the ones that look like the site's
                            // "Blood Moon" / "Under Attack" chips.
                            if (c["flags"] is JObject fl)
                                foreach (var kv in fl)
                                {
                                    if (kv.Value == null || kv.Value.Type == JTokenType.Null
                                        || (kv.Value.Type == JTokenType.Boolean && !(bool)kv.Value))
                                        continue;
                                    var k = kv.Key.ToLowerInvariant();
                                    if (k.Contains("blood") || k.Contains("moon")) bloodMoon++;
                                    else if (k.Contains("attack") || k.Contains("siege")) underAttack++;
                                }
                        }
                    }

                    lock (factionLock)
                    {
                        factionStats = stats;
                        factionTotalCastles = total;
                        var lu = root["meta"]?["last_update"];
                        factionLastUpdate = lu == null ? null
                            : lu.Type == JTokenType.Date ? lu.ToObject<DateTime>().ToUniversalTime()
                            : DateTime.TryParse((string)lu, CultureInfo.InvariantCulture,
                                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
                        factionBloodMoon = bloodMoon;
                        factionUnderAttack = underAttack;
                        factionError = null;
                        factionLeagueFetched = league;
                    }
                }
                catch (Exception ex)
                {
                    lock (factionLock)
                    {
                        factionError = ex.Message;
                        factionLeagueFetched = league;
                    }
                    factionNextFetch = DateTime.UtcNow + TimeSpan.FromMinutes(1);
                }
                finally
                {
                    factionFetching = false;
                }
            });
        }

        private static Vector4 FactionColor(string faction) => faction switch
        {
            "Ezomyte" => new Vector4(0.31f, 0.64f, 0.85f, 1f),   // blue
            "Maraketh" => new Vector4(0.89f, 0.62f, 0.24f, 1f),  // amber
            "Karui" => new Vector4(0.86f, 0.27f, 0.27f, 1f),     // red
            _ => new Vector4(0.8f, 0.8f, 0.8f, 1f),
        };

        private string FactionCastleName(string faction) => faction switch
        {
            "Ezomyte" => this.L("atlas.faction_castle_ezomyte", "River Keep"),
            "Maraketh" => this.L("atlas.faction_castle_maraketh", "Desert Rampart"),
            "Karui" => this.L("atlas.faction_castle_karui", "Island Stronghold"),
            _ => string.Empty,
        };

        // Faction standings strip (informational): three cards [banner · NAME / castle type · count / %],
        // a stacked share bar, and a footer with totals (castles, commanders, avg strength) + flag chips.
        private void DrawFactionPanel()
        {
            if (!Settings.ShowFactionPanel)
                return;
            RequestFactionData();

            Dictionary<string, FactionStat> stats;
            int total, bloodMoon, underAttack;
            DateTime? updated;
            string error;
            lock (factionLock)
            {
                stats = factionStats;
                total = factionTotalCastles;
                updated = factionLastUpdate;
                error = factionError;
                bloodMoon = factionBloodMoon;
                underAttack = factionUnderAttack;
            }

            var cBg = new Vector4(0.07f, 0.075f, 0.085f, 0.94f);
            var cCard = new Vector4(0.10f, 0.105f, 0.12f, 1f);
            var cLine = new Vector4(0.24f, 0.22f, 0.17f, 1f);
            var cDim = new Vector4(0.60f, 0.60f, 0.62f, 1f);

            // Position: the user's drag wins; otherwise pin the bottom-right corner just above the right
            // end of the experience bar (LootTracker's anchor), falling back to the viewport corner.
            if (Settings.FactionPanelPos is { } userPos)
            {
                ImGui.SetNextWindowPos(userPos, ImGuiCond.Always);
            }
            else
            {
                Vector2 anchor;
                if (TryGetXpBarRect(out var xpPos, out var xpSize))
                    anchor = new Vector2(xpPos.X + xpSize.X, xpPos.Y - 5f);
                else
                {
                    var vp = ImGui.GetMainViewport();
                    anchor = vp.Pos + vp.Size - new Vector2(8f, 60f);
                }
                ImGui.SetNextWindowPos(anchor, ImGuiCond.Always, new Vector2(1f, 1f));
            }
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 8f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12f, 10f));
            ImGui.PushStyleColor(ImGuiCol.WindowBg, cBg);
            ImGui.PushStyleColor(ImGuiCol.Border, cLine);
            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse
                | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings;
            bool visible = ImGui.Begin("##AtlasFactions", flags);
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(3);
            // A drag by the user pins the window where it was dropped (persisted in settings).
            // (Only a press that started on the window counts, so atlas panning across it doesn't.)
            if (ImGui.IsWindowHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                factionDragging = true;
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                factionDragging = false;
            if (factionDragging && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 2f))
                Settings.FactionPanelPos = ImGui.GetWindowPos() + ImGui.GetIO().MouseDelta;
            if (!visible)
            {
                ImGui.End();
                return;
            }

            if (stats == null)
            {
                ImGui.TextColored(cDim, error != null
                    ? this.L("atlas.faction_error", "Couldn't load castles") + ": " + error
                    : this.L("atlas.faction_loading", "Loading…"));
                ImGui.End();
                return;
            }

            if (Settings.FactionPanelCompact)
            {
                DrawFactionPanelCompact(stats, total, bloodMoon, underAttack, updated, cCard, cLine, cDim);
                ImGui.End();
                return;
            }

            var dl = ImGui.GetWindowDrawList();
            float fs = ImGui.GetFontSize();
            float cardW = fs * 15f, cardH = fs * 3.6f, gap = fs * 0.6f, icon = fs * 2.4f;
            float fullW = cardW * 3f + gap * 2f;
            var origin = ImGui.GetCursorScreenPos();

            // Cards.
            for (int i = 0; i < FactionOrder.Length; i++)
            {
                var f = FactionOrder[i];
                stats.TryGetValue(f, out var st);
                int castles = st?.Castles ?? 0;
                float share = total > 0 ? (float)castles / total : 0f;
                var col = FactionColor(f);
                var p0 = origin + new Vector2(i * (cardW + gap), 0f);
                var p1 = p0 + new Vector2(cardW, cardH);
                dl.AddRectFilled(p0, p1, ImGui.GetColorU32(cCard), 6f);
                dl.AddRect(p0, p1, ImGui.GetColorU32(cLine with { W = 0.6f }), 6f);

                float pad = fs * 0.6f;
                var ip0 = p0 + new Vector2(pad, (cardH - icon) * 0.5f);
                dl.AddRectFilled(ip0, ip0 + new Vector2(icon, icon), ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.35f)), 4f);
                dl.AddRect(ip0, ip0 + new Vector2(icon, icon), ImGui.GetColorU32(cLine), 4f);
                if (TryGetIcon(DllDirectory, "KnightBanner" + f, out var tex, out var iw, out var ih) && iw > 0 && ih > 0)
                {
                    float s2 = icon * 0.85f;
                    float w = iw >= ih ? s2 : s2 * iw / ih, h = iw >= ih ? s2 * ih / iw : s2;
                    var c = ip0 + new Vector2(icon, icon) * 0.5f;
                    dl.AddImage(tex, c - new Vector2(w, h) * 0.5f, c + new Vector2(w, h) * 0.5f);
                }

                float tx = ip0.X + icon + pad;
                float lineH = ImGui.GetTextLineHeight();
                float ty = p0.Y + (cardH - lineH * 2.1f) * 0.5f;
                dl.AddText(new Vector2(tx, ty), 0xFFFFFFFFu, f.ToUpperInvariant());
                dl.AddText(new Vector2(tx, ty + lineH * 1.1f), ImGui.GetColorU32(cDim), FactionCastleName(f));

                string cnt = castles.ToString(CultureInfo.InvariantCulture);
                string pct = (share * 100f).ToString("0.0", CultureInfo.InvariantCulture) + "%";
                var cs = ImGui.CalcTextSize(cnt) * 1.35f;
                dl.AddText(ImGui.GetFont(), fs * 1.35f, new Vector2(p1.X - pad - cs.X, ty - lineH * 0.15f),
                    ImGui.GetColorU32(col), cnt);
                var ps = ImGui.CalcTextSize(pct);
                dl.AddText(new Vector2(p1.X - pad - ps.X, ty + lineH * 1.1f), ImGui.GetColorU32(cDim), pct);
            }

            // Stacked share bar.
            float barY = origin.Y + cardH + fs * 0.8f, barH = fs * 0.45f;
            dl.AddRectFilled(new Vector2(origin.X, barY), new Vector2(origin.X + fullW, barY + barH),
                ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.06f)), barH * 0.5f);
            float bx = origin.X;
            for (int i = 0; i < FactionOrder.Length; i++)
            {
                stats.TryGetValue(FactionOrder[i], out var st);
                float w = total > 0 ? fullW * (st?.Castles ?? 0) / total : 0f;
                if (w <= 0f)
                    continue;
                var flagsR = i == 0 ? ImDrawFlags.RoundCornersLeft
                    : i == FactionOrder.Length - 1 ? ImDrawFlags.RoundCornersRight : ImDrawFlags.RoundCornersNone;
                dl.AddRectFilled(new Vector2(bx, barY), new Vector2(bx + w, barY + barH),
                    ImGui.GetColorU32(FactionColor(FactionOrder[i])), barH * 0.5f, flagsR);
                bx += w;
            }

            // Footer: totals on the left, flag chips on the right.
            long commanders = 0;
            double strength = 0;
            foreach (var st in stats.Values)
            {
                commanders += st.Commanders;
                strength += st.StrengthSum;
            }
            float footY = barY + barH + fs * 0.8f;
            float fx = origin.X;
            void Pair(string label, string value)
            {
                dl.AddText(new Vector2(fx, footY), ImGui.GetColorU32(cDim), label);
                fx += ImGui.CalcTextSize(label).X + fs * 0.3f;
                dl.AddText(new Vector2(fx, footY), 0xFFFFFFFFu, value);
                fx += ImGui.CalcTextSize(value).X + fs * 1.2f;
            }
            var nfi = new NumberFormatInfo { NumberGroupSeparator = " " };
            Pair(this.L("atlas.faction_castles", "Castles:"), total.ToString(CultureInfo.InvariantCulture));
            Pair(this.L("atlas.faction_commanders_total", "Commanders Deployed:"), commanders.ToString("#,0", nfi));
            Pair(this.L("atlas.faction_avg_strength", "Avg Strength:"),
                (total > 0 ? strength / total * 100.0 : 0.0).ToString("0", CultureInfo.InvariantCulture) + "%");
            if (updated is { } upd)
            {
                var ago = DateTime.UtcNow - upd;
                string agoText = ago.TotalMinutes < 1 ? "<1m"
                    : ago.TotalHours < 1 ? ((int)ago.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m"
                    : ((int)ago.TotalHours).ToString(CultureInfo.InvariantCulture) + "h";
                dl.AddText(new Vector2(fx, footY), ImGui.GetColorU32(cDim with { W = 0.7f }), "· " + agoText);
            }

            float chipX = origin.X + fullW;
            void Chip(string text, Vector4 dot)
            {
                var ts = ImGui.CalcTextSize(text);
                float cw = ts.X + fs * 1.6f, ch = ts.Y + fs * 0.3f;
                chipX -= cw;
                var c0 = new Vector2(chipX, footY - fs * 0.15f);
                dl.AddRectFilled(c0, c0 + new Vector2(cw, ch), ImGui.GetColorU32(cCard), ch * 0.5f);
                dl.AddRect(c0, c0 + new Vector2(cw, ch), ImGui.GetColorU32(cLine), ch * 0.5f);
                dl.AddCircleFilled(c0 + new Vector2(fs * 0.65f, ch * 0.5f), fs * 0.22f, ImGui.GetColorU32(dot));
                dl.AddText(c0 + new Vector2(fs * 1.1f, fs * 0.15f), ImGui.GetColorU32(new Vector4(0.85f, 0.85f, 0.85f, 1f)), text);
                chipX -= fs * 0.5f;
            }
            Chip(this.L("atlas.faction_under_attack", "Under Attack") + ": " + underAttack.ToString(CultureInfo.InvariantCulture),
                new Vector4(0.95f, 0.65f, 0.2f, 1f));
            Chip(this.L("atlas.faction_blood_moon", "Blood Moon") + ": " + bloodMoon.ToString(CultureInfo.InvariantCulture),
                new Vector4(0.85f, 0.25f, 0.3f, 1f));

            ImGui.Dummy(new Vector2(fullW, footY + fs * 1.2f - origin.Y));
            ImGui.End();
        }

        // Narrow variant (~army-panel height) to sit beside the game's army window: one row per
        // faction [banner NAME ··· count pct] over a thin share bar, then two short footer lines.
        private void DrawFactionPanelCompact(Dictionary<string, FactionStat> stats, int total, int bloodMoon,
            int underAttack, DateTime? updated, Vector4 cCard, Vector4 cLine, Vector4 cDim)
        {
            var dl = ImGui.GetWindowDrawList();
            float fs = ImGui.GetFontSize();
            float lineH = ImGui.GetTextLineHeight();
            float W = fs * 14f, icon = fs * 1.5f, rowH = fs * 2.2f, pad = fs * 0.45f;
            var o = ImGui.GetCursorScreenPos();
            var nfi = new NumberFormatInfo { NumberGroupSeparator = " " };

            float y = o.Y;
            for (int i = 0; i < FactionOrder.Length; i++)
            {
                var f = FactionOrder[i];
                stats.TryGetValue(f, out var st);
                int castles = st?.Castles ?? 0;
                float share = total > 0 ? (float)castles / total : 0f;
                var col = FactionColor(f);
                var p0 = new Vector2(o.X, y);
                var p1 = p0 + new Vector2(W, rowH);
                dl.AddRectFilled(p0, p1, ImGui.GetColorU32(cCard), 5f);

                // Share fill along the row's bottom edge.
                float bh = fs * 0.18f;
                dl.AddRectFilled(new Vector2(p0.X + 2f, p1.Y - bh - 2f), new Vector2(p0.X + 2f + (W - 4f) * share, p1.Y - 2f),
                    ImGui.GetColorU32(col with { W = 0.85f }), bh * 0.5f);

                var ic = new Vector2(p0.X + pad + icon * 0.5f, p0.Y + (rowH - bh) * 0.5f);
                if (TryGetIcon(DllDirectory, "KnightBanner" + f, out var tex, out var iw, out var ih) && iw > 0 && ih > 0)
                {
                    float w = iw >= ih ? icon : icon * iw / ih, h = iw >= ih ? icon * ih / iw : icon;
                    dl.AddImageRounded(tex, ic - new Vector2(w, h) * 0.5f, ic + new Vector2(w, h) * 0.5f,
                        Vector2.Zero, Vector2.One, 0xFFFFFFFFu, 3f);
                }
                float ty = ic.Y - lineH * 0.5f;
                dl.AddText(new Vector2(p0.X + pad * 2f + icon, ty), 0xFFFFFFFFu, f.ToUpperInvariant());

                string pct = (share * 100f).ToString("0.0", CultureInfo.InvariantCulture) + "%";
                var ps = ImGui.CalcTextSize(pct);
                float rx = p1.X - pad - ps.X;
                dl.AddText(new Vector2(rx, ty), ImGui.GetColorU32(cDim), pct);
                string cnt = castles.ToString(CultureInfo.InvariantCulture);
                float big = fs * 1.25f;
                var cs = ImGui.CalcTextSize(cnt) * 1.25f;
                dl.AddText(ImGui.GetFont(), big, new Vector2(rx - fs * 0.6f - cs.X, ic.Y - cs.Y * 0.5f), ImGui.GetColorU32(col), cnt);

                y += rowH + fs * 0.25f;
            }

            long commanders = 0;
            double strength = 0;
            foreach (var st in stats.Values)
            {
                commanders += st.Commanders;
                strength += st.StrengthSum;
            }

            float fx = o.X;
            float fy = y + fs * 0.15f;
            void Pair(string label, string value, Vector4 valueCol)
            {
                dl.AddText(new Vector2(fx, fy), ImGui.GetColorU32(cDim), label);
                fx += ImGui.CalcTextSize(label).X + fs * 0.25f;
                dl.AddText(new Vector2(fx, fy), ImGui.GetColorU32(valueCol), value);
                fx += ImGui.CalcTextSize(value).X + fs * 0.8f;
            }
            var white = new Vector4(1f, 1f, 1f, 1f);
            Pair(this.L("atlas.faction_castles", "Castles:"), total.ToString(CultureInfo.InvariantCulture), white);
            Pair(this.L("atlas.faction_cmd_short", "Cmd:"), commanders.ToString("#,0", nfi), white);
            Pair(this.L("atlas.faction_str_short", "Str:"),
                (total > 0 ? strength / total * 100.0 : 0.0).ToString("0", CultureInfo.InvariantCulture) + "%", white);

            fx = o.X;
            fy += lineH + fs * 0.2f;
            Pair(this.L("atlas.faction_blood_moon", "Blood Moon") + ":", bloodMoon.ToString(CultureInfo.InvariantCulture),
                new Vector4(0.9f, 0.35f, 0.38f, 1f));
            Pair(this.L("atlas.faction_under_attack", "Under Attack") + ":", underAttack.ToString(CultureInfo.InvariantCulture),
                new Vector4(0.95f, 0.65f, 0.2f, 1f));
            if (updated is { } upd)
            {
                var ago = DateTime.UtcNow - upd;
                string agoText = ago.TotalMinutes < 1 ? "<1m"
                    : ago.TotalHours < 1 ? ((int)ago.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m"
                    : ((int)ago.TotalHours).ToString(CultureInfo.InvariantCulture) + "h";
                var at = ImGui.CalcTextSize(agoText);
                dl.AddText(new Vector2(o.X + W - at.X, fy), ImGui.GetColorU32(cDim with { W = 0.7f }), agoText);
            }

            ImGui.Dummy(new Vector2(W, fy + lineH - o.Y));
        }
    }
}
