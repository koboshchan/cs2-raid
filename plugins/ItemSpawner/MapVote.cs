using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Timers;

public sealed partial class ItemSpawner
{
    private const int MapVoteDurationSec = 15;
    private const string DefaultMapVoteGroup = "mg_dfcs";

    private sealed record RaidMapOption(string Key, string DisplayName, string MapName, int MapGroupIndex);

    private readonly List<RaidMapOption> mapVotePool = new();
    private readonly List<string> activeMapGroupList = new();
    private readonly Dictionary<ulong, int> fallbackVotes = new(); // steamId -> pool index
    private readonly Dictionary<ulong, int> nativePlayerVotes = new(); // steamId -> pool index
    private bool nativeIntermissionTriggered;
    private bool nativeChangelevelScheduled;
    private bool fallbackVoteActive;
    private float fallbackVoteEndsAt;
    private int lastFallbackVoteAnnouncedSec = -1;
    private int mapVoteEpoch;

    // Canonical DFCS raid map rotation: Spaceport, Zero Dam, Tide Prison (auto-included once installed or configured!)
    private static readonly (string Key, string DisplayName, string[] Candidates)[] CanonicalRaidMaps =
    {
        ("spaceport",  "Spaceport",   new[] { "kobosh_dfcs_spaceport_dev_0293d40", "kobosh_dfcs_spaceport", "df_spaceport_release30_0" }),
        ("dam",        "Zero Dam",    new[] { "kobosh_dfcs_zerodam" }),
        ("tideprison", "Tide Prison", new[] { "kobosh_dfcs_tideprison" }),
    };

    private void InitializeMapVote()
    {
        RegisterEventHandler<EventCsIntermission>(OnNativeCsIntermission, HookMode.Pre);
        RegisterEventHandler<EventEndmatchMapvoteSelectingMap>(OnNativeMapVoteSelectingMap);
        AddCommandListener("endmatch_votenextmap", OnClientNativeVoteCommand, HookMode.Pre);

        AddCommand("css_mapvote", "Start or inspect the end-of-raid native map vote (admin/dev test)", CmdMapVote);
        AddCommand("css_vote", "Cast a map vote during fallback map vote: !vote <1|2|3>", CmdCastFallbackVote);
        AddCommand("css_1", "Vote for map #1 during map vote", (p, _) => CastFallbackVoteByIndex(p, 0));
        AddCommand("css_2", "Vote for map #2 during map vote", (p, _) => CastFallbackVoteByIndex(p, 1));
        AddCommand("css_3", "Vote for map #3 during map vote", (p, _) => CastFallbackVoteByIndex(p, 2));

        RefreshMapVotePool();
        Log($"MAPVOTE_INIT pool={string.Join(",", mapVotePool.Select(m => $"{m.Key}:{m.MapName}@{m.MapGroupIndex}"))}");
    }

    private void OnMapVoteMapStart()
    {
        mapVoteEpoch++;
        nativeIntermissionTriggered = false;
        nativeChangelevelScheduled = false;
        fallbackVoteActive = false;
        fallbackVotes.Clear();
        nativePlayerVotes.Clear();
        lastFallbackVoteAnnouncedSec = -1;
        RefreshMapVotePool();

        // Ensure CS2 active mapgroup is set to mg_dfcs when running local DFCS maps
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
        nativeIntermissionTriggered = false;
        nativeChangelevelScheduled = false;
        fallbackVoteActive = false;
        fallbackVotes.Clear();
        nativePlayerVotes.Clear();
    }

    private void RefreshMapVotePool()
    {
        mapVotePool.Clear();
        activeMapGroupList.Clear();

        string groupName = (Environment.GetEnvironmentVariable("RAID_MAPVOTE_GROUP") ?? DefaultMapVoteGroup).Trim();
        ParseMapGroupFromGamemodesServer(groupName, activeMapGroupList);

        // Discover installed .vpk maps in game/csgo/maps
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

        // 1. Explicit env override RAID_MAPVOTE_MAPS="kobosh_dfcs_spaceport,kobosh_dfcs_zerodam,kobosh_dfcs_jail"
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

        // 2. Canonical DFCS maps (Spaceport, Zero Dam, Jail) — auto-match against mapgroup and/or installed maps!
        foreach (var (key, displayName, candidates) in CanonicalRaidMaps)
        {
            string? picked = null;
            int mgIdx = -1;

            // Prefer candidate that is present in gamemodes_server.txt mapgroup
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

            // Otherwise pick candidate that exists as an installed .vpk (or is the current map)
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

        // Locate "<groupName>" { ... "maps" { "mapA" "" "mapB" "" } }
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

    /// <summary>
    /// Called at the end of RaidEnd summary once everyone has died or extracted.
    /// Triggers CS2's native End-of-Match Map Vote (exact Kandru/cs2-native-mapvote mechanism),
    /// with a clean chat-vote fallback if the server wasn't configured with a multi-map mapgroup.
    /// </summary>
    private void BeginEndMatchMapVote()
    {
        RefreshMapVotePool();
        if (mapVotePool.Count < 2)
        {
            Log($"MAPVOTE_SKIP_SINGLE_MAP pool={mapVotePool.Count} -> ReturnToLobbyPhase");
            ReturnToLobbyPhase();
            return;
        }

        // Clean up active raid world objects & custom HUDs before entering intermission / map vote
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
        nativeIntermissionTriggered = false;
        nativeChangelevelScheduled = false;
        fallbackVoteActive = false;
        fallbackVotes.Clear();
        nativePlayerVotes.Clear();

        string mapLabels = string.Join(" / ", mapVotePool.Select(m => m.DisplayName));
        Server.PrintToChatAll($"\x04[DFCS Map Vote]\x01 Raid finished! Starting native map vote ({mapLabels}) for \x10{MapVoteDurationSec}s\x01!");
        Log($"MAPVOTE_START epoch={epoch} maps=[{string.Join(",", mapVotePool.Select(m => $"{m.MapName}@{m.MapGroupIndex}"))}]");

        bool hasNativeMapGroup = mapVotePool.All(m => m.MapGroupIndex >= 0);
        if (hasNativeMapGroup)
        {
            // Configure CS2 native end-of-match map vote ConVars (matching Kandru/cs2-native-mapvote)
            string desiredGroup = (Environment.GetEnvironmentVariable("RAID_MAPVOTE_GROUP") ?? DefaultMapVoteGroup).Trim();
            Server.ExecuteCommand(
                $"mapgroup {desiredGroup}; " +
                $"mp_endmatch_votenextmap 1; " +
                $"mp_endmatch_votenextmap_keepcurrent 1; " +
                $"mp_endmatch_votenextleveltime {MapVoteDurationSec}; " +
                $"mp_match_end_changelevel 1; " +
                $"mp_match_end_restart 0; " +
                $"mp_halftime 0; " +
                $"mp_ignore_round_win_conditions 0; " +
                $"mp_round_restart_delay 1; " +
                $"mp_timelimit 0.01; " +
                $"mp_maxrounds 1;");

            // Terminate the active round so CS2 transitions directly into cs_intermission -> native map vote UI!
            AddTimer(0.25f, () =>
            {
                if (mapVoteEpoch != epoch || raidPhase != RaidPhase.MapVote) return;
                try
                {
                    CCSGameRulesProxy? proxy = Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault();
                    if (proxy != null && proxy.IsValid && proxy.GameRules != null)
                    {
                        proxy.GameRules.TotalRoundsPlayed = Math.Max(1, proxy.GameRules.TotalRoundsPlayed);
                        proxy.GameRules.TerminateRound(0.5f, RoundEndReason.CTsWin);
                        Log($"MAPVOTE_TERMINATE_ROUND epoch={epoch} totalRounds={proxy.GameRules.TotalRoundsPlayed}");
                    }
                }
                catch (Exception ex)
                {
                    Log($"MAPVOTE_TERMINATE_ERR {ex.Message}");
                }
            });

            // Watchdog: if CS2 cs_intermission did not fire within 3.5s, fall back seamlessly to chat map vote!
            AddTimer(3.5f, () =>
            {
                if (mapVoteEpoch != epoch || raidPhase != RaidPhase.MapVote || nativeIntermissionTriggered) return;
                Log($"MAPVOTE_INTERMISSION_TIMEOUT epoch={epoch} -> opening fallback chat vote");
                StartFallbackChatMapVote(epoch);
            });
        }
        else
        {
            StartFallbackChatMapVote(epoch);
        }
    }

    /// <summary>
    /// Exact Kandru/cs2-native-mapvote EventCsIntermission (HookMode.Pre) handler:
    /// populates CCSGameRules.EndMatchMapGroupVoteOptions with our DFCS rotation maps (Spaceport, Zero Dam, Jail).
    /// </summary>
    private HookResult OnNativeCsIntermission(EventCsIntermission @event, GameEventInfo info)
    {
        if (raidPhase != RaidPhase.MapVote) return HookResult.Continue;
        nativeIntermissionTriggered = true;
        UpdateNativeEndMatchVoting();
        return HookResult.Continue;
    }

    private void UpdateNativeEndMatchVoting()
    {
        if (mapVotePool.Count == 0) RefreshMapVotePool();
        List<int> validIndices = mapVotePool
            .Where(m => m.MapGroupIndex >= 0)
            .Select(m => m.MapGroupIndex)
            .Distinct()
            .ToList();
        if (validIndices.Count == 0)
        {
            Log("MAPVOTE_INTERMISSION_NO_GROUP_INDICES");
            return;
        }

        CCSGameRulesProxy? proxy = Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault();
        if (proxy == null || !proxy.IsValid || proxy.GameRules == null)
        {
            Log("MAPVOTE_INTERMISSION_NO_GAMERULES");
            return;
        }

        int slotIdx = 0;
        foreach (ref int option in proxy.GameRules.EndMatchMapGroupVoteOptions)
        {
            option = slotIdx < validIndices.Count ? validIndices[slotIdx] : -1;
            slotIdx++;
        }
        int typeIdx = 0;
        foreach (ref int vt in proxy.GameRules.EndMatchMapGroupVoteTypes)
        {
            vt = typeIdx < validIndices.Count ? 0 : -1;
            typeIdx++;
        }
        try { Utilities.SetStateChanged(proxy, "CCSGameRulesProxy", "m_pGameRules"); } catch { }

        Log($"MAPVOTE_INTERMISSION_NATIVE applied=[{string.Join(",", validIndices)}] pool=[{string.Join(",", mapVotePool.Select(m => m.MapName))}]");

        // Safety timer: CS2 shows ~10s end-of-match scoreboard BEFORE the 15s map vote UI (~25s total).
        // Give 40s so EventEndmatchMapvoteSelectingMap always resolves first!
        int epoch = mapVoteEpoch;
        AddTimer(MapVoteDurationSec + 25.0f, () =>
        {
            if (mapVoteEpoch != epoch || raidPhase != RaidPhase.MapVote || nativeChangelevelScheduled) return;
            ResolveAndExecuteNativeVoteWinner("safety_timer");
        });
    }

    private HookResult OnClientNativeVoteCommand(CCSPlayerController? player, CommandInfo info)
    {
        if (player == null || !player.IsValid || player.IsBot) return HookResult.Continue;
        if (raidPhase != RaidPhase.MapVote) return HookResult.Continue;
        if (info.ArgCount < 2 || !int.TryParse(info.GetArg(1), out int rawIdx)) return HookResult.Continue;

        // CS2 sends endmatch_votenextmap <slotIndex> (0..N-1 in EndMatchMapGroupVoteOptions)
        int poolIdx = rawIdx;
        if (poolIdx < 0 || poolIdx >= mapVotePool.Count)
        {
            poolIdx = mapVotePool.FindIndex(m => m.MapGroupIndex == rawIdx);
        }
        if (poolIdx >= 0 && poolIdx < mapVotePool.Count)
        {
            nativePlayerVotes[player.SteamID] = poolIdx;
            RaidMapOption opt = mapVotePool[poolIdx];
            int tally = nativePlayerVotes.Values.Count(v => v == poolIdx);
            Server.PrintToChatAll($"\x04[DFCS Map Vote]\x01 {player.PlayerName} voted for \x10{opt.DisplayName}\x01 ({tally} vote{(tally == 1 ? "" : "s")}).");
            Log($"MAPVOTE_CLIENT_VOTE steam={player.SteamID} name={player.PlayerName} raw={rawIdx} poolIdx={poolIdx} map={opt.MapName}");

            // If all connected human players have now voted, lock in after a brief 2.5s beat so everyone sees the tally!
            List<CCSPlayerController> humans = GetHumanPlayers();
            if (humans.Count > 0 && humans.All(h => nativePlayerVotes.ContainsKey(h.SteamID)) && !nativeChangelevelScheduled)
            {
                int epoch = mapVoteEpoch;
                AddTimer(2.5f, () =>
                {
                    if (mapVoteEpoch != epoch || raidPhase != RaidPhase.MapVote || nativeChangelevelScheduled) return;
                    ResolveAndExecuteNativeVoteWinner("all_humans_voted");
                });
            }
        }
        return HookResult.Continue;
    }

    private HookResult OnNativeMapVoteSelectingMap(EventEndmatchMapvoteSelectingMap @event, GameEventInfo info)
    {
        Log($"MAPVOTE_NATIVE_SELECTING count={@event.Count} slot1={@event.Slot1} slot2={@event.Slot2} slot3={@event.Slot3} recordedVotes={nativePlayerVotes.Count}");
        if (raidPhase == RaidPhase.MapVote && !nativeChangelevelScheduled)
        {
            ResolveAndExecuteNativeVoteWinner("selecting_event", @event.Slot1);
        }
        return HookResult.Continue;
    }

    private void ResolveAndExecuteNativeVoteWinner(string reason, int nativeSlotFallback = -1)
    {
        if (nativeChangelevelScheduled || mapVotePool.Count == 0) return;
        nativeChangelevelScheduled = true;

        // Also harvest native EndMatchNextMapVote from any connected player who clicked without firing listener
        foreach (CCSPlayerController p in GetHumanPlayers())
        {
            if (nativePlayerVotes.ContainsKey(p.SteamID)) continue;
            try
            {
                int v = p.EndMatchNextMapVote;
                if (v >= 0 && v < mapVotePool.Count)
                {
                    nativePlayerVotes[p.SteamID] = v;
                    Log($"MAPVOTE_HARVEST_PROP steam={p.SteamID} vote={v} map={mapVotePool[v].MapName}");
                }
            }
            catch { }
        }

        int bestIdx = -1;
        int bestVotes = 0;
        for (int i = 0; i < mapVotePool.Count; i++)
        {
            int count = nativePlayerVotes.Values.Count(v => v == i);
            if (count > bestVotes)
            {
                bestVotes = count;
                bestIdx = i;
            }
        }

        // If nobody voted via listener/prop, respect CS2's native Slot1 if valid; otherwise rotate to next map!
        if (bestIdx < 0)
        {
            if (nativeSlotFallback >= 0 && nativeSlotFallback < mapVotePool.Count)
            {
                bestIdx = nativeSlotFallback;
            }
            else
            {
                int curIdx = mapVotePool.FindIndex(m => string.Equals(m.MapName, Server.MapName, StringComparison.OrdinalIgnoreCase));
                bestIdx = curIdx >= 0 ? (curIdx + 1) % mapVotePool.Count : 0;
            }
        }

        RaidMapOption winner = mapVotePool[bestIdx];
        Log($"MAPVOTE_NATIVE_WINNER reason={reason} map={winner.MapName} display={winner.DisplayName} votes={bestVotes} totalVotes={nativePlayerVotes.Count}");
        Server.PrintToChatAll($"\x04[DFCS Map Vote]\x01 Next map: \x10{winner.DisplayName}\x01 ({bestVotes} vote{(bestVotes == 1 ? "" : "s")})! Loading...");

        // Update CS2 GameRules winner & nextlevel so engine agrees with our explicit changelevel!
        try
        {
            CCSGameRulesProxy? proxy = Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault();
            if (proxy != null && proxy.IsValid && proxy.GameRules != null)
            {
                proxy.GameRules.EndMatchMapVoteWinner = bestIdx;
                Utilities.SetStateChanged(proxy, "CCSGameRulesProxy", "m_pGameRules");
            }
        }
        catch { }

        Server.ExecuteCommand($"nextlevel {winner.MapName}; mp_match_end_changelevel 0; mp_match_end_restart 0;");

        int epoch = mapVoteEpoch;
        AddTimer(1.8f, () =>
        {
            if (mapVoteEpoch != epoch) return;
            if (winner.MapName.StartsWith("workshop/", StringComparison.OrdinalIgnoreCase))
            {
                Server.ExecuteCommand($"ds_workshop_changelevel {winner.MapName}");
            }
            else
            {
                Server.ExecuteCommand($"changelevel {winner.MapName}");
            }
        });
    }

    // -------------------------------------------------------------------------
    // FALLBACK CHAT MAP VOTE (if server launched without gamemodes_server.txt / collection)
    // -------------------------------------------------------------------------

    private void StartFallbackChatMapVote(int epoch)
    {
        if (mapVoteEpoch != epoch || raidPhase != RaidPhase.MapVote) return;
        fallbackVoteActive = true;
        fallbackVotes.Clear();
        fallbackVoteEndsAt = Server.CurrentTime + MapVoteDurationSec;
        lastFallbackVoteAnnouncedSec = -1;

        Server.PrintToChatAll("\x04==========================================");
        Server.PrintToChatAll($"\x10[NEXT MAP VOTE — {MapVoteDurationSec}s]\x01 Type in chat to vote:");
        for (int i = 0; i < mapVotePool.Count; i++)
        {
            RaidMapOption opt = mapVotePool[i];
            string cur = string.Equals(opt.MapName, Server.MapName, StringComparison.OrdinalIgnoreCase) ? " \x08(current)\x01" : "";
            Server.PrintToChatAll($"  \x04!{i + 1}\x01  {opt.DisplayName}{cur}");
        }
        Server.PrintToChatAll("\x04==========================================");
        Log($"MAPVOTE_FALLBACK_START epoch={epoch} options={mapVotePool.Count}");
    }

    private void TickMapVotePhase(float now)
    {
        if (!fallbackVoteActive) return;

        int rem = Math.Max(0, (int)Math.Ceiling(fallbackVoteEndsAt - now));
        if (rem != lastFallbackVoteAnnouncedSec && (rem == 10 || rem == 5 || (rem <= 3 && rem > 0)))
        {
            lastFallbackVoteAnnouncedSec = rem;
            Server.PrintToChatAll($"\x04[Map Vote]\x01 Voting ends in \x10{rem}s\x01...");
        }

        List<CCSPlayerController> humans = GetHumanPlayers();
        bool allVoted = humans.Count > 0 && humans.All(h => fallbackVotes.ContainsKey(h.SteamID));
        if (allVoted || now >= fallbackVoteEndsAt)
        {
            FinalizeFallbackChatMapVote();
        }
    }

    private void CastFallbackVoteByIndex(CCSPlayerController? player, int optionIndex)
    {
        if (player == null || !player.IsValid || player.IsBot) return;
        if (raidPhase != RaidPhase.MapVote || !fallbackVoteActive)
        {
            player.PrintToChat("\x08[Map Vote]\x01 No map vote is currently active.");
            return;
        }
        if (optionIndex < 0 || optionIndex >= mapVotePool.Count)
        {
            player.PrintToChat($"\x02[Map Vote]\x01 Invalid choice. Pick 1..{mapVotePool.Count}.");
            return;
        }

        fallbackVotes[player.SteamID] = optionIndex;
        RaidMapOption opt = mapVotePool[optionIndex];
        int tally = fallbackVotes.Values.Count(v => v == optionIndex);
        Server.PrintToChatAll($"\x04[Map Vote]\x01 {player.PlayerName} voted for \x10{opt.DisplayName}\x01 ({tally} vote{(tally == 1 ? "" : "s")}).");
    }

    private void FinalizeFallbackChatMapVote()
    {
        if (!fallbackVoteActive) return;
        fallbackVoteActive = false;

        int bestIdx = 0;
        int bestVotes = -1;
        for (int i = 0; i < mapVotePool.Count; i++)
        {
            int count = fallbackVotes.Values.Count(v => v == i);
            if (count > bestVotes)
            {
                bestVotes = count;
                bestIdx = i;
            }
        }
        // If 0 votes cast, rotate to the next map in the pool!
        if (bestVotes <= 0)
        {
            int curIdx = mapVotePool.FindIndex(m => string.Equals(m.MapName, Server.MapName, StringComparison.OrdinalIgnoreCase));
            bestIdx = curIdx >= 0 ? (curIdx + 1) % mapVotePool.Count : 0;
        }

        RaidMapOption winner = mapVotePool[bestIdx];
        Server.PrintToChatAll($"\x04[Map Vote Winner]\x01 Next map: \x10{winner.DisplayName}\x01 ({Math.Max(0, bestVotes)} votes)! Loading in 3s...");
        Log($"MAPVOTE_FALLBACK_WINNER map={winner.MapName} display={winner.DisplayName} votes={bestVotes}");

        int epoch = mapVoteEpoch;
        AddTimer(3.0f, () =>
        {
            if (mapVoteEpoch != epoch) return;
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
        command.ReplyToCommand($"[DFCS Map Vote] Triggering end-of-raid native map vote now (pool={string.Join(", ", mapVotePool.Select(m => m.MapName))})...");
        BeginEndMatchMapVote();
    }

    private void CmdCastFallbackVote(CCSPlayerController? player, CommandInfo command)
    {
        if (player == null || !player.IsValid) return;
        if (command.ArgCount < 2 || !int.TryParse(command.GetArg(1), out int choice))
        {
            player.PrintToChat($"[Map Vote] Usage: !vote <1..{mapVotePool.Count}> (or !1 / !2 / !3)");
            return;
        }
        CastFallbackVoteByIndex(player, choice - 1);
    }
}
