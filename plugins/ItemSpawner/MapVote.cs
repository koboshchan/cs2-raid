using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Timers;

public sealed partial class ItemSpawner
{
    private const int MapVoteDurationSec = 15;
    private const string DefaultMapVoteGroup = "mg_dfcs";
    private const string MapVoteHudResource = "panorama/layout/custom_game/raid_mapvote.vxml_c";
    private const string MapVoteRootId = "RaidMapVoteRoot";

    private sealed record RaidMapOption(string Key, string DisplayName, string MapName, int MapGroupIndex);

    private readonly List<RaidMapOption> mapVotePool = new();
    private readonly List<string> activeMapGroupList = new();
    private readonly Dictionary<ulong, int> mapPlayerVotes = new(); // steamId -> pool index

    private CCSCustomHudLayout? mapVoteHud;
    private readonly HashSet<int> mapVoteOpenSlots = new();
    private readonly Dictionary<int, HudDiffCache> mapVoteCaches = new();
    private readonly Dictionary<int, Queue<Action>> mapVoteRenderQueues = new();

    private bool mapVoteActive;
    private bool mapVoteWinnerLocked;
    private bool mapVoteChangelevelScheduled;
    private float mapVoteEndsAt;
    private int lastMapVoteAnnouncedSec = -1;
    private int lastMapVoteHudTimerSec = -1;
    private string mapVoteStatusText = "VOTE FOR THE NEXT OPERATION";
    private int mapVoteEpoch;

    // Canonical DFCS raid map rotation: Spaceport, Zero Dam, Tide Prison
    private static readonly (string Key, string DisplayName, string[] Candidates)[] CanonicalRaidMaps =
    {
        ("spaceport",  "Spaceport",   new[] { "kobosh_dfcs_spaceport_dev_0293d40", "kobosh_dfcs_spaceport", "df_spaceport_release30_0" }),
        ("dam",        "Zero Dam",    new[] { "kobosh_dfcs_zerodam" }),
        ("tideprison", "Tide Prison", new[] { "kobosh_dfcs_tideprison" }),
    };

    private static string GetMapTag(string key) => key switch
    {
        "spaceport" => "OCEAN LAUNCH FACILITY",
        "dam" => "HYDROELECTRIC VALLEY",
        "tideprison" => "OFFSHORE PENITENTIARY",
        _ => "HAZARD OPERATION",
    };

    private void InitializeMapVote()
    {
        AddCommand("css_mapvote", "Start the end-of-raid Panorama map vote (admin/dev test)", CmdMapVote);
        AddCommand("css_vote", "Cast a map vote: !vote <1|2|3>", CmdCastMapVote);
        AddCommand("css_1", "Vote for map #1 during map vote", (p, _) => CastMapVoteByIndex(p, 0));
        AddCommand("css_2", "Vote for map #2 during map vote", (p, _) => CastMapVoteByIndex(p, 1));
        AddCommand("css_3", "Vote for map #3 during map vote", (p, _) => CastMapVoteByIndex(p, 2));

        RefreshMapVotePool();
        Log($"MAPVOTE_INIT pool={string.Join(",", mapVotePool.Select(m => $"{m.Key}:{m.MapName}@{m.MapGroupIndex}"))}");
    }

    private void OnMapVoteMapStart()
    {
        mapVoteEpoch++;
        mapVoteActive = false;
        mapVoteWinnerLocked = false;
        mapVoteChangelevelScheduled = false;
        mapPlayerVotes.Clear();
        lastMapVoteAnnouncedSec = -1;
        lastMapVoteHudTimerSec = -1;
        mapVoteStatusText = "VOTE FOR THE NEXT OPERATION";
        CloseAllMapVoteUis(destroyHud: true);
        RefreshMapVotePool();

        string desiredGroup = (Environment.GetEnvironmentVariable("RAID_MAPVOTE_GROUP") ?? DefaultMapVoteGroup).Trim();
        if (!string.IsNullOrEmpty(desiredGroup) && activeMapGroupList.Count >= 2)
        {
            Server.ExecuteCommand($"mapgroup {desiredGroup}");
        }
        Log($"MAPVOTE_MAP_START map={Server.MapName} group={desiredGroup} pool=[{string.Join(",", mapVotePool.Select(m => $"{m.DisplayName}={m.MapName}({m.MapGroupIndex})"))}]");
    }

    private void OnMapVoteMapEnd()
    {
        mapVoteEpoch++;
        mapVoteActive = false;
        mapVoteWinnerLocked = false;
        mapVoteChangelevelScheduled = false;
        mapPlayerVotes.Clear();
        CloseAllMapVoteUis(destroyHud: true);
    }

    private void RefreshMapVotePool()
    {
        mapVotePool.Clear();
        activeMapGroupList.Clear();

        string groupName = (Environment.GetEnvironmentVariable("RAID_MAPVOTE_GROUP") ?? DefaultMapVoteGroup).Trim();
        ParseMapGroupFromGamemodesServer(groupName, activeMapGroupList);

        HashSet<string> installedMaps = new(StringComparer.OrdinalIgnoreCase);
        foreach (string mapsDir in new[]
        {
            Path.Combine(Server.GameDirectory, "csgo", "maps"),
            "/home/steam/cs2/game/csgo/maps",
            "/debugtest/latest-20261104",
        })
        {
            try
            {
                if (!Directory.Exists(mapsDir)) continue;
                foreach (string f in Directory.EnumerateFiles(mapsDir, "*.vpk"))
                {
                    installedMaps.Add(Path.GetFileNameWithoutExtension(f));
                }
            }
            catch { }
        }

        string? envMaps = Environment.GetEnvironmentVariable("RAID_MAPVOTE_MAPS");
        if (!string.IsNullOrWhiteSpace(envMaps))
        {
            int idx = 0;
            foreach (string raw in envMaps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string disp = PrettyMapDisplayName(raw);
                int mgIdx = FindMapGroupIndex(raw);
                mapVotePool.Add(new RaidMapOption($"m{idx}", disp, raw, mgIdx));
                idx++;
            }
            return;
        }

        foreach (var (key, displayName, candidates) in CanonicalRaidMaps)
        {
            string? picked = null;
            int mgIdx = -1;

            foreach (string cand in candidates)
            {
                int found = FindMapGroupIndex(cand);
                if (found >= 0)
                {
                    picked = activeMapGroupList[found];
                    mgIdx = found;
                    break;
                }
            }

            if (picked == null)
            {
                foreach (string cand in candidates)
                {
                    if (installedMaps.Contains(cand) || string.Equals(Server.MapName, cand, StringComparison.OrdinalIgnoreCase))
                    {
                        picked = cand;
                        mgIdx = FindMapGroupIndex(cand);
                        break;
                    }
                }
            }

            if (picked != null)
            {
                mapVotePool.Add(new RaidMapOption(key, displayName, picked, mgIdx));
            }
        }
    }

    private int FindMapGroupIndex(string mapName)
    {
        for (int i = 0; i < activeMapGroupList.Count; i++)
        {
            string entry = activeMapGroupList[i];
            if (string.Equals(entry, mapName, StringComparison.OrdinalIgnoreCase) ||
                entry.EndsWith("/" + mapName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static string PrettyMapDisplayName(string mapName)
    {
        string lo = mapName.ToLowerInvariant();
        if (lo.Contains("spaceport")) return "Spaceport";
        if (lo.Contains("zerodam") || lo.Contains("dam")) return "Zero Dam";
        if (lo.Contains("tideprison") || lo.Contains("prison") || lo.Contains("jail")) return "Tide Prison";
        return mapName;
    }

    private static void ParseMapGroupFromGamemodesServer(string groupName, List<string> outMaps)
    {
        string[] candidatePaths =
        {
            Path.Combine(Server.GameDirectory, "csgo", "gamemodes_server.txt"),
            "/home/steam/cs2/game/csgo/gamemodes_server.txt",
        };
        string? txt = null;
        foreach (string p in candidatePaths)
        {
            try
            {
                if (File.Exists(p))
                {
                    txt = File.ReadAllText(p);
                    break;
                }
            }
            catch { }
        }
        if (string.IsNullOrEmpty(txt)) return;

        Match gm = Regex.Match(txt, $"\"{Regex.Escape(groupName)}\"\\s*\\{{", RegexOptions.IgnoreCase);
        if (!gm.Success) return;
        int mapsKey = txt.IndexOf("\"maps\"", gm.Index, StringComparison.OrdinalIgnoreCase);
        if (mapsKey < 0) return;
        int braceOpen = txt.IndexOf('{', mapsKey);
        if (braceOpen < 0) return;
        int braceClose = txt.IndexOf('}', braceOpen + 1);
        if (braceClose < 0) return;

        string body = txt.Substring(braceOpen + 1, braceClose - braceOpen - 1);
        foreach (Match m in Regex.Matches(body, "\"([^\"]+)\"\\s*\"[^\"]*\""))
        {
            string map = m.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(map) && !outMaps.Contains(map, StringComparer.OrdinalIgnoreCase))
            {
                outMaps.Add(map);
            }
        }
    }

    // -------------------------------------------------------------------------
    // CUSTOM PANORAMA MAP VOTE HUD (raid_mapvote.vxml_c)
    // Works on 100% of vanilla clients with real map artwork & friendly names!
    // -------------------------------------------------------------------------

    private CCSCustomHudLayout EnsureMapVoteHud(out bool newlyCreated)
    {
        if (mapVoteHud != null && mapVoteHud.IsValid)
        {
            newlyCreated = false;
            return mapVoteHud;
        }
        CCSCustomHudLayout hud = Utilities.CreateEntityByName<CCSCustomHudLayout>("custom_hud_layout")
            ?? throw new InvalidOperationException("Unable to create raid_mapvote custom_hud_layout");
        hud.StrLayout = MapVoteHudResource;
        hud.Observable = false;
        hud.DispatchSpawn();
        mapVoteHud = hud;
        mapVoteOpenSlots.Clear();
        mapVoteCaches.Clear();
        mapVoteRenderQueues.Clear();
        newlyCreated = true;
        return hud;
    }

    private HudDiffCache GetMapVoteCache(int slot)
    {
        if (!mapVoteCaches.TryGetValue(slot, out HudDiffCache? c))
        {
            c = mapVoteCaches[slot] = new HudDiffCache();
        }
        return c;
    }

    private void OpenMapVoteUi(CCSPlayerController player)
    {
        if (!player.IsValid || player.IsBot || player.IsHLTV) return;
        try
        {
            CCSCustomHudLayout hud = EnsureMapVoteHud(out bool fresh);
            mapVoteOpenSlots.Add(player.Slot);
            mapVoteCaches.Remove(player.Slot);
            mapVoteRenderQueues.Remove(player.Slot);

            uint pRaw = player.EntityHandle.Raw;
            uint hRaw = hud.EntityHandle.Raw;
            void ShowNow()
            {
                if (!player.IsValid || player.EntityHandle.Raw != pRaw || !mapVoteOpenSlots.Contains(player.Slot)) return;
                if (mapVoteHud == null || !mapVoteHud.IsValid || mapVoteHud.EntityHandle.Raw != hRaw) return;
                NativeAPI.SetHasClassForPlayer(mapVoteHud.Handle, player.Handle, MapVoteRootId, "Open", true);
                NativeAPI.SetInputCaptureEnabled(mapVoteHud.Handle, player.Handle, true);
                RenderMapVoteForPlayer(player);
            }
            if (fresh) AddTimer(0.15f, ShowNow);
            else ShowNow();
        }
        catch (Exception ex)
        {
            Log("MAPVOTE_OPEN_ERR " + ex.Message);
        }
    }

    private void CloseMapVoteForSlot(int slot)
    {
        mapVoteOpenSlots.Remove(slot);
        mapVoteRenderQueues.Remove(slot);
        mapVoteCaches.Remove(slot);
        CCSPlayerController? p = Utilities.GetPlayerFromSlot(slot);
        if (p != null && p.IsValid && mapVoteHud != null && mapVoteHud.IsValid)
        {
            try { NativeAPI.SetInputCaptureEnabled(mapVoteHud.Handle, p.Handle, false); } catch { }
            try { NativeAPI.SetHasClassForPlayer(mapVoteHud.Handle, p.Handle, MapVoteRootId, "Open", false); } catch { }
        }
    }

    private void CloseAllMapVoteUis(bool destroyHud)
    {
        foreach (int s in mapVoteOpenSlots.ToArray()) CloseMapVoteForSlot(s);
        mapVoteOpenSlots.Clear();
        mapVoteRenderQueues.Clear();
        mapVoteCaches.Clear();
        if (destroyHud && mapVoteHud != null)
        {
            try { if (mapVoteHud.IsValid) mapVoteHud.Remove(); } catch { }
            mapVoteHud = null;
        }
    }

    private void RefreshAllOpenMapVoteUis()
    {
        if (mapVoteHud == null || !mapVoteHud.IsValid) return;
        foreach (int slot in mapVoteOpenSlots.ToArray())
        {
            CCSPlayerController? p = Utilities.GetPlayerFromSlot(slot);
            if (p != null && p.IsValid) RenderMapVoteForPlayer(p);
        }
    }

    private void DrainMapVoteRenderQueues()
    {
        foreach (int slot in mapVoteRenderQueues.Keys.ToArray())
        {
            if (!mapVoteRenderQueues.TryGetValue(slot, out Queue<Action>? q) || q.Count == 0)
            {
                mapVoteRenderQueues.Remove(slot);
                continue;
            }
            int sent = 0;
            while (sent < MaxInvCallsPerTick && q.Count > 0)
            {
                Action act = q.Dequeue();
                try { act(); } catch { }
                sent++;
            }
            if (q.Count == 0) mapVoteRenderQueues.Remove(slot);
        }
    }

    private void RenderMapVoteForPlayer(CCSPlayerController viewer)
    {
        if (mapVoteHud == null || !mapVoteHud.IsValid || !viewer.IsValid) return;
        HudDiffCache cache = GetMapVoteCache(viewer.Slot);
        if (!mapVoteRenderQueues.TryGetValue(viewer.Slot, out Queue<Action>? queue))
            queue = mapVoteRenderQueues[viewer.Slot] = new Queue<Action>();

        nint hudH = mapVoteHud.Handle;
        nint plH = viewer.Handle;
        uint hudRaw = mapVoteHud.EntityHandle.Raw;
        uint plRaw = viewer.EntityHandle.Raw;

        void SetText(string k, string v)
        {
            if (cache.LastTexts.TryGetValue(k, out string? prev) && string.Equals(prev, v, StringComparison.Ordinal)) return;
            cache.LastTexts[k] = v;
            string ck = k, cv = v;
            queue.Enqueue(() =>
            {
                if (mapVoteHud != null && mapVoteHud.IsValid && mapVoteHud.EntityHandle.Raw == hudRaw &&
                    viewer.IsValid && viewer.EntityHandle.Raw == plRaw)
                    NativeAPI.SetDialogVariableStringForPlayer(hudH, plH, MapVoteRootId, ck, cv);
            });
        }

        void SetCls(string panel, string cls, bool val)
        {
            var key = (panel, cls);
            if (cache.LastClasses.TryGetValue(key, out bool prev)) { if (prev == val) return; }
            else if (!val) { cache.LastClasses[key] = false; return; }
            cache.LastClasses[key] = val;
            string cp = panel, cc = cls;
            bool cv = val;
            queue.Enqueue(() =>
            {
                if (mapVoteHud != null && mapVoteHud.IsValid && mapVoteHud.EntityHandle.Raw == hudRaw &&
                    viewer.IsValid && viewer.EntityHandle.Raw == plRaw)
                    NativeAPI.SetHasClassForPlayer(hudH, plH, cp, cc, cv);
            });
        }

        int rem = mapVoteWinnerLocked ? 0 : Math.Max(0, (int)Math.Ceiling(mapVoteEndsAt - Server.CurrentTime));
        SetText("mv_subtitle", mapVoteStatusText);
        SetText("mv_timer", mapVoteWinnerLocked ? "LOCKED" : $"{rem}s");
        SetText("mv_footer", "Click a map card above or type !1 / !2 / !3 in chat to vote.");

        int myVote = mapPlayerVotes.TryGetValue(viewer.SteamID, out int mv) ? mv : -1;
        int leaderIdx = -1;
        int leaderVotes = 0;
        for (int i = 0; i < mapVotePool.Count; i++)
        {
            int c = mapPlayerVotes.Values.Count(v => v == i);
            if (c > leaderVotes)
            {
                leaderVotes = c;
                leaderIdx = i;
            }
        }

        for (int i = 0; i < 3; i++)
        {
            string cardId = $"mv_card_{i}";
            if (i < mapVotePool.Count)
            {
                RaidMapOption opt = mapVotePool[i];
                int tally = mapPlayerVotes.Values.Count(v => v == i);
                bool isCur = string.Equals(opt.MapName, Server.MapName, StringComparison.OrdinalIgnoreCase);

                SetCls(cardId, "Show", true);
                SetCls(cardId, "MapSpaceport", opt.Key == "spaceport");
                SetCls(cardId, "MapZeroDam", opt.Key == "dam");
                SetCls(cardId, "MapTidePrison", opt.Key == "tideprison");
                SetCls(cardId, "IsCurrent", isCur);
                SetCls(cardId, "Selected", myVote == i);
                SetCls(cardId, "Leader", leaderIdx == i && leaderVotes > 0);
                SetText($"mv_name_{i}", opt.DisplayName.ToUpperInvariant());
                SetText($"mv_tag_{i}", GetMapTag(opt.Key));
                SetText($"mv_votes_{i}", $"{tally} VOTE{(tally == 1 ? "" : "S")}");
            }
            else
            {
                SetCls(cardId, "Show", false);
            }
        }
    }

    private bool HandleMapVoteHudClick(CCSPlayerController player, CCSCustomHudLayout layout, string id)
    {
        if (mapVoteHud == null || !mapVoteHud.IsValid || layout.EntityHandle.Raw != mapVoteHud.EntityHandle.Raw)
            return false;

        if (!mapVoteActive || mapVoteWinnerLocked)
            return true;

        if (id is "mv_card_0" or "mv_card_1" or "mv_card_2")
        {
            int idx = id[^1] - '0';
            CastMapVoteByIndex(player, idx);
        }
        return true;
    }

    private void BeginEndMatchMapVote()
    {
        RefreshMapVotePool();
        if (mapVotePool.Count < 2)
        {
            Log($"MAPVOTE_SKIP_SINGLE_MAP pool={mapVotePool.Count} -> ReturnToLobbyPhase");
            ReturnToLobbyPhase();
            return;
        }

        DestroyAllTeammateGlows();
        ResetWorldState();
        DestroyActiveLevers();
        ClearWorldContainers();
        containerSpawnInProgress = false;
        CloseAllContainerUis(destroyHud: true);
        CloseAllInventoryUis(destroyHud: true);
        CloseAllArmoryUis(destroyHud: true);
        CloseAllLobbyUis(destroyHud: true);
        CloseAllExtractHuds(destroyHud: true);
        foreach (CCSPlayerController p in GetHumanPlayers())
        {
            TryCallDeltaOpsCloseUi(p.Slot);
            GetInventory(p).Clear();
        }

        raidPhase = RaidPhase.MapVote;
        mapVoteEpoch++;
        int epoch = mapVoteEpoch;
        mapVoteActive = true;
        mapVoteWinnerLocked = false;
        mapVoteChangelevelScheduled = false;
        mapPlayerVotes.Clear();
        mapVoteEndsAt = Server.CurrentTime + MapVoteDurationSec;
        lastMapVoteAnnouncedSec = -1;
        lastMapVoteHudTimerSec = MapVoteDurationSec;
        mapVoteStatusText = "VOTE FOR THE NEXT OPERATION";

        string mapLabels = string.Join(" / ", mapVotePool.Select(m => m.DisplayName));
        Server.PrintToChatAll("\x04==========================================");
        Server.PrintToChatAll($"\x04[DFCS Map Vote]\x01 Raid finished! Vote for next map ({mapLabels}) — \x10{MapVoteDurationSec}s\x01!");
        for (int i = 0; i < mapVotePool.Count; i++)
        {
            RaidMapOption opt = mapVotePool[i];
            string cur = string.Equals(opt.MapName, Server.MapName, StringComparison.OrdinalIgnoreCase) ? " \x08(current)\x01" : "";
            Server.PrintToChatAll($"  \x04!{i + 1}\x01  {opt.DisplayName}{cur}");
        }
        Server.PrintToChatAll("\x04==========================================");
        Log($"MAPVOTE_PANORAMA_START epoch={epoch} maps=[{string.Join(",", mapVotePool.Select(m => m.MapName))}]");

        foreach (CCSPlayerController p in GetHumanPlayers())
        {
            OpenMapVoteUi(p);
        }
    }

    private void TickMapVotePhase(float now)
    {
        if (!mapVoteActive || mapVoteWinnerLocked) return;

        int rem = Math.Max(0, (int)Math.Ceiling(mapVoteEndsAt - now));
        if (rem != lastMapVoteHudTimerSec)
        {
            lastMapVoteHudTimerSec = rem;
            RefreshAllOpenMapVoteUis();
        }
        if (rem != lastMapVoteAnnouncedSec && (rem == 10 || rem == 5 || (rem <= 3 && rem > 0)))
        {
            lastMapVoteAnnouncedSec = rem;
            Server.PrintToChatAll($"\x04[Map Vote]\x01 Voting ends in \x10{rem}s\x01...");
        }

        if (now >= mapVoteEndsAt)
        {
            FinalizePanoramaMapVote("timer_expired");
        }
    }

    private void CastMapVoteByIndex(CCSPlayerController? player, int optionIndex)
    {
        if (player == null || !player.IsValid || player.IsBot) return;
        if (raidPhase != RaidPhase.MapVote || !mapVoteActive || mapVoteWinnerLocked)
        {
            player.PrintToChat("\x08[Map Vote]\x01 No map vote is currently active.");
            return;
        }
        if (optionIndex < 0 || optionIndex >= mapVotePool.Count)
        {
            player.PrintToChat($"\x02[Map Vote]\x01 Invalid choice. Pick 1..{mapVotePool.Count}.");
            return;
        }

        mapPlayerVotes[player.SteamID] = optionIndex;
        RaidMapOption opt = mapVotePool[optionIndex];
        int tally = mapPlayerVotes.Values.Count(v => v == optionIndex);
        Server.PrintToChatAll($"\x04[DFCS Map Vote]\x01 {player.PlayerName} voted for \x10{opt.DisplayName}\x01 ({tally} vote{(tally == 1 ? "" : "s")}).");
        Log($"MAPVOTE_VOTE steam={player.SteamID} name={player.PlayerName} idx={optionIndex} map={opt.MapName} tally={tally}");
        RefreshAllOpenMapVoteUis();

        List<CCSPlayerController> humans = GetHumanPlayers();
        if (humans.Count > 0 && humans.All(h => mapPlayerVotes.ContainsKey(h.SteamID)) && !mapVoteChangelevelScheduled)
        {
            int epoch = mapVoteEpoch;
            AddTimer(2.0f, () =>
            {
                if (mapVoteEpoch != epoch || raidPhase != RaidPhase.MapVote || !mapVoteActive || mapVoteWinnerLocked) return;
                FinalizePanoramaMapVote("all_humans_voted");
            });
        }
    }

    private void FinalizePanoramaMapVote(string reason)
    {
        if (!mapVoteActive || mapVoteWinnerLocked || mapVotePool.Count == 0) return;
        mapVoteWinnerLocked = true;
        mapVoteChangelevelScheduled = true;

        int bestIdx = 0;
        int bestVotes = -1;
        for (int i = 0; i < mapVotePool.Count; i++)
        {
            int count = mapPlayerVotes.Values.Count(v => v == i);
            if (count > bestVotes)
            {
                bestVotes = count;
                bestIdx = i;
            }
        }
        if (bestVotes <= 0)
        {
            int curIdx = mapVotePool.FindIndex(m => string.Equals(m.MapName, Server.MapName, StringComparison.OrdinalIgnoreCase));
            bestIdx = curIdx >= 0 ? (curIdx + 1) % mapVotePool.Count : 0;
            bestVotes = 0;
        }

        RaidMapOption winner = mapVotePool[bestIdx];
        mapVoteStatusText = $"DEPLOYING TO {winner.DisplayName.ToUpperInvariant()}...";
        RefreshAllOpenMapVoteUis();

        Server.PrintToChatAll($"\x04[DFCS Map Vote Winner]\x01 Next map: \x10{winner.DisplayName}\x01 ({bestVotes} vote{(bestVotes == 1 ? "" : "s")})! Loading...");
        Log($"MAPVOTE_WINNER reason={reason} map={winner.MapName} display={winner.DisplayName} votes={bestVotes}");

        int epoch = mapVoteEpoch;
        AddTimer(2.2f, () =>
        {
            if (mapVoteEpoch != epoch) return;
            mapVoteActive = false;
            CloseAllMapVoteUis(destroyHud: true);
            if (string.Equals(winner.MapName, Server.MapName, StringComparison.OrdinalIgnoreCase))
            {
                ReturnToLobbyPhase();
            }
            else if (winner.MapName.StartsWith("workshop/", StringComparison.OrdinalIgnoreCase))
            {
                Server.ExecuteCommand($"ds_workshop_changelevel {winner.MapName}");
            }
            else
            {
                Server.ExecuteCommand($"changelevel {winner.MapName}");
            }
        });
    }

    private void CmdMapVote(CCSPlayerController? player, CommandInfo command)
    {
        bool isConsole = player == null;
        bool devMode = string.Equals(Environment.GetEnvironmentVariable("RAID_LOCAL_SSG_MODE"), "1", StringComparison.Ordinal) ||
                       string.Equals(Environment.GetEnvironmentVariable("RAID_TEST_SERVER"), "1", StringComparison.Ordinal);
        if (!isConsole && !devMode)
        {
            command.ReplyToCommand("[DFCS Map Vote] Map vote runs automatically at the end of every raid once all operators die or extract.");
            return;
        }
        command.ReplyToCommand($"[DFCS Map Vote] Triggering Panorama map vote now (pool={string.Join(", ", mapVotePool.Select(m => m.MapName))})...");
        BeginEndMatchMapVote();
    }

    private void CmdCastMapVote(CCSPlayerController? player, CommandInfo command)
    {
        if (player == null || !player.IsValid) return;
        if (command.ArgCount < 2 || !int.TryParse(command.GetArg(1), out int choice))
        {
            player.PrintToChat($"[Map Vote] Usage: !vote <1..{mapVotePool.Count}> (or !1 / !2 / !3)");
            return;
        }
        CastMapVoteByIndex(player, choice - 1);
    }
}
