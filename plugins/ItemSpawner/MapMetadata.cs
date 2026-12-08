using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;

public sealed partial class ItemSpawner
{
    private sealed record ExtractionPointDef(string Kind, string Name, float X, float Y, float Z, float Radius);

    private bool mapHasEmbeddedMetadata;
    private readonly List<SpawnPointDef> mapSpawns = new();
    private readonly List<ExtractionPointDef> mapExtractions = new();
    private readonly List<(int Idx, double X, double Y)> mapExtractPolyPts = new();
    private readonly List<LeverSpotDef> mapLevers = new();
    private readonly List<SpaceportContainerSpawnDef> mapContainerSpawns = new();
    private readonly List<LootPointDef> mapLootHoa = new();
    private readonly List<LootPointDef> mapLootRed = new();
    private readonly List<LootPointDef> mapLootSafe = new();
    private readonly List<LootPointDef> mapLootGen = new();

    // Per-player timed extraction state for direct extraction points (maps with df_extract_* and 0 levers, e.g. Zero Dam)
    private readonly Dictionary<ulong, (string ZoneName, float EndsAt)> directExtractTimers = new();
    private const float DirectExtractDurationSec = 10.0f;

    private void ClearMapMetadata()
    {
        mapHasEmbeddedMetadata = false;
        mapSpawns.Clear();
        mapExtractions.Clear();
        mapExtractPolyPts.Clear();
        mapLevers.Clear();
        mapContainerSpawns.Clear();
        mapLootHoa.Clear();
        mapLootRed.Clear();
        mapLootSafe.Clear();
        mapLootGen.Clear();
        directExtractTimers.Clear();
    }

    /// <summary>
    /// Scans lightweight invisible info_target entities baked into the current .vmap:
    ///   df_meta_map               -> marks map as self-describing
    ///   df_spawn_&lt;n&gt;              -> squad spawn point
    ///   df_extract_&lt;kind&gt;_&lt;n&gt;     -> extraction point (normal|pay|sluice|helipad|open)
    ///   df_lever_&lt;n&gt;              -> extraction lever point
    ///   df_cnt_&lt;container_id&gt;_&lt;n&gt; -> searchable container placement
    ///   df_loot_&lt;tier&gt;_&lt;n&gt;        -> loose loot spot (hoa|red|safe|gen)
    /// Works across ANY map without hardcoded C# arrays or external per-map JSON files!
    /// </summary>
    private void DiscoverMapMetadata()
    {
        ClearMapMetadata();
        try
        {
            var targets = Utilities.FindAllEntitiesByDesignerName<CInfoTarget>("info_target");
            int leverAutoId = 200;
            foreach (CInfoTarget ent in targets)
            {
                if (ent == null || !ent.IsValid) continue;
                string name = ent.Entity?.Name ?? "";
                if (string.IsNullOrEmpty(name) || !name.StartsWith("df_", StringComparison.OrdinalIgnoreCase))
                    continue;

                Vector? origin = ent.AbsOrigin;
                QAngle? angles = ent.AbsRotation;
                float x = origin?.X ?? 0f;
                float y = origin?.Y ?? 0f;
                float z = origin?.Z ?? 0f;
                float pitch = angles?.X ?? 0f;
                float yaw = angles?.Y ?? 0f;
                float roll = angles?.Z ?? 0f;

                if (name.Equals("df_meta_map", StringComparison.OrdinalIgnoreCase))
                {
                    mapHasEmbeddedMetadata = true;
                }
                else if (name.StartsWith("df_spawn_", StringComparison.OrdinalIgnoreCase))
                {
                    mapHasEmbeddedMetadata = true;
                    mapSpawns.Add(new SpawnPointDef(x, y, z, yaw));
                }
                else if (name.StartsWith("df_extract_poly_", StringComparison.OrdinalIgnoreCase))
                {
                    mapHasEmbeddedMetadata = true;
                    string idxStr = name.Substring("df_extract_poly_".Length);
                    if (int.TryParse(idxStr, out int pIdx))
                        mapExtractPolyPts.Add((pIdx, x, y));
                }
                else if (name.StartsWith("df_extract_", StringComparison.OrdinalIgnoreCase))
                {
                    mapHasEmbeddedMetadata = true;
                    string rest = name.Substring("df_extract_".Length);
                    int lastUs = rest.LastIndexOf('_');
                    string kind = lastUs > 0 ? rest.Substring(0, lastUs) : rest;
                    string label = kind.ToLowerInvariant() switch
                    {
                        "pay" => "Paid Extraction",
                        "sluice" => "Dam Sluice Extraction",
                        "helipad" => "Helipad Extraction",
                        _ => "Extraction Zone",
                    };
                    mapExtractions.Add(new ExtractionPointDef(kind, $"{label} #{mapExtractions.Count + 1}", x, y, z, 280f));
                }
                else if (name.StartsWith("df_lever_", StringComparison.OrdinalIgnoreCase))
                {
                    mapHasEmbeddedMetadata = true;
                    string lbl = name.Substring("df_lever_".Length).Replace('_', ' ');
                    mapLevers.Add(new LeverSpotDef(leverAutoId++, $"Lever {lbl}", x, y, z, yaw));
                }
                else if (name.StartsWith("df_cnt_", StringComparison.OrdinalIgnoreCase))
                {
                    mapHasEmbeddedMetadata = true;
                    string rest = name.Substring("df_cnt_".Length);
                    int lastUs = rest.LastIndexOf('_');
                    string cid = lastUs > 0 ? rest.Substring(0, lastUs) : rest;
                    if (!string.IsNullOrWhiteSpace(cid))
                    {
                        mapContainerSpawns.Add(new SpaceportContainerSpawnDef
                        {
                            Id = cid,
                            X = x,
                            Y = y,
                            Z = z,
                            Pitch = pitch,
                            Yaw = yaw,
                            Roll = roll,
                        });
                    }
                }
                else if (name.StartsWith("df_loot_", StringComparison.OrdinalIgnoreCase))
                {
                    mapHasEmbeddedMetadata = true;
                    string rest = name.Substring("df_loot_".Length);
                    int us = rest.IndexOf('_');
                    string tier = (us > 0 ? rest.Substring(0, us) : rest).ToLowerInvariant();
                    var pt = new LootPointDef(x, y, z, name);
                    switch (tier)
                    {
                        case "hoa": mapLootHoa.Add(pt); break;
                        case "red": mapLootRed.Add(pt); break;
                        case "safe": mapLootSafe.Add(pt); break;
                        default: mapLootGen.Add(pt); break;
                    }
                }
            }

            Log(
                $"MAP_METADATA map={Server.MapName} embedded={mapHasEmbeddedMetadata} " +
                $"spawns={mapSpawns.Count} extracts={mapExtractions.Count} levers={mapLevers.Count} " +
                $"containers={mapContainerSpawns.Count} loot=(hoa:{mapLootHoa.Count},red:{mapLootRed.Count},safe:{mapLootSafe.Count},gen:{mapLootGen.Count})"
            );
        }
        catch (Exception ex)
        {
            Log("MAP_METADATA ERR " + ex.Message);
        }
    }

    private SpawnPointDef[] GetActiveSpawns()
    {
        if (mapSpawns.Count > 0) return mapSpawns.ToArray();
        return SpaceportSpawns;
    }

    private (double X, double Y)[] GetActiveExtractionPoly()
    {
        if (mapExtractPolyPts.Count >= 3)
            return mapExtractPolyPts.OrderBy(p => p.Idx).Select(p => (p.X, p.Y)).ToArray();
        return ExtractionPoly;
    }

    private LeverSpotDef[] GetActiveLevers()
    {
        if (mapLevers.Count > 0) return mapLevers.ToArray();
        // If a map embeds its own extraction metadata with 0 levers, use direct extraction zones instead of Spaceport levers!
        if (mapHasEmbeddedMetadata && mapExtractions.Count > 0) return Array.Empty<LeverSpotDef>();
        return SpaceportLevers;
    }

    private bool HasDirectExtractionZones() =>
        mapExtractions.Count > 0 && GetActiveLevers().Length == 0;

    private ExtractionPointDef? FindContainingDirectExtraction(Vector pos)
    {
        foreach (var ex in mapExtractions)
        {
            float dx = pos.X - ex.X;
            float dy = pos.Y - ex.Y;
            float dz = MathF.Abs(pos.Z - ex.Z);
            if (dx * dx + dy * dy <= ex.Radius * ex.Radius && dz <= 220f)
                return ex;
        }
        return null;
    }

    private void TickDirectExtractions(float now)
    {
        if (raidPhase != RaidPhase.Active || !HasDirectExtractionZones()) return;

        foreach (CCSPlayerController p in GetHumanPlayers())
        {
            if (!p.PawnIsAlive || p.PlayerPawn.Value?.AbsOrigin is not { } pos)
            {
                directExtractTimers.Remove(p.SteamID);
                continue;
            }
            if (!raidPlayers.TryGetValue(p.SteamID, out RaidParticipant? rp) || !rp.Alive || rp.Extracted)
            {
                directExtractTimers.Remove(p.SteamID);
                continue;
            }

            ExtractionPointDef? zone = FindContainingDirectExtraction(pos);
            if (zone == null)
            {
                if (directExtractTimers.Remove(p.SteamID))
                {
                    p.PrintToCenter("EXTRACTION CANCELLED — LEFT ZONE");
                }
                continue;
            }

            if (!directExtractTimers.TryGetValue(p.SteamID, out var timer))
            {
                float endsAt = now + DirectExtractDurationSec;
                directExtractTimers[p.SteamID] = (zone.Name, endsAt);
                p.PrintToChat($"\x04[EXTRACTION]\x01 Entered \x10{zone.Name}\x01 — hold inside for \x04{(int)DirectExtractDurationSec}s\x01 to extract!");
                p.PrintToCenter($"EXTRACTING ({zone.Name}) — {(int)DirectExtractDurationSec}s");
            }
            else
            {
                int rem = Math.Max(0, (int)MathF.Ceiling(timer.EndsAt - now));
                if (rem <= 0)
                {
                    directExtractTimers.Remove(p.SteamID);
                    ExtractPlayerNow(p, rp);
                }
                else
                {
                    p.PrintToCenter($"EXTRACTING ({timer.ZoneName}) — {rem}s");
                }
            }
        }
    }

    private List<SpaceportContainerSpawnDef> GetActiveContainerSpawns()
    {
        if (mapContainerSpawns.Count > 0) return mapContainerSpawns;
        return IsZeroDamMap() ? zeroDamContainerSpawns : spaceportContainerSpawns;
    }

    private (List<LootPointDef> Hoa, List<LootPointDef> Red, List<LootPointDef> Safe, List<LootPointDef> Gen) GetActiveLootPoints()
    {
        if (mapLootHoa.Count + mapLootRed.Count + mapLootSafe.Count + mapLootGen.Count > 0)
            return (mapLootHoa, mapLootRed, mapLootSafe, mapLootGen);
        return (lootHoaPoints, lootRedPoints, lootSafePoints, lootGeneralPoints);
    }
}
