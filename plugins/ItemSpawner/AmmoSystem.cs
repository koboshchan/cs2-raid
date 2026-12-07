using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Utils;

public sealed partial class ItemSpawner
{
    private const string AmmoWheelHudResource = "panorama/layout/custom_game/raid_ammo_wheel.vxml_c";
    private const string AmmoWheelRootId = "AmmoWheelRoot";
    private const float ReloadHoldOpenSeconds = 0.22f;

    private const string FallbackAmmoModel = "models/df_ammo/ammo_556x45_q4.vmdl";

    private sealed record AmmoCaliberDef(
        string Id,
        string DisplayName,
        int DefaultMagSize,
        int PriceLv3,
        int PriceLv4,
        int PriceLv5,
        string NameLv3,
        string NameLv4,
        string NameLv5,
        bool SingleStandardTier = false,
        int PriceLv6 = 36,
        string NameLv6 = "AP");

    // All 9 CS2 calibers mapped to authentic Delta Force Q3 Blue / Q4 Purple / Q5 Gold (+ Q6 Red .338 Lapua) ammo
    // Prices are per round in DF/100 SSG; per-mag price = weapon.MagSize * GetRoundPrice(tier)
    private static readonly AmmoCaliberDef[] AmmoCalibers =
    {
        new("9x19",   "9x19mm",       30,  4,  9, 18, "AP6.3",     "PBP",       "7N21"),
        new("45acp",  ".45 ACP",      30,  5, 10, 20, "FMJ",       "AP",        "Super"),
        new("57x28",  "5.7x28mm",     30,  5, 10, 20, "L191",      "SS193",     "SS190"),
        new("357_50", ".50 AE/.357",   7,  6, 12, 24, "JHP",       "FMJ",       "AP"),
        new("556x45", "5.56x45mm",    30,  5, 11, 22, "M855",      "M855A1",    "M995"),
        new("762x39", "7.62x39mm",    30,  6, 12, 24, "PS",        "BP",        "AP"),
        new("762x51", "7.62x51mm",    20,  8, 16, 32, "BPZ",       "M80",       "M62"),
        new("338mag", ".338 Lapua",    5, 36, 36, 36, "AP",        "AP",        "AP", SingleStandardTier: true, PriceLv6: 36, NameLv6: "Lapua AP"),
        new("12g",    "12 Gauge",      8,  4,  9, 18, "Flechette", "Slug AP-20","Slug APZ"),
    };

    private static readonly Dictionary<string, AmmoCaliberDef> CaliberById =
        AmmoCalibers.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

    private sealed class WeaponAmmoState
    {
        public required string CaliberId;
        public AmmoTier LoadedTier;
        public AmmoTier SelectedReserveTier;
        public int LastSyncedReserve;
        public int LastClip1;
    }

    private sealed class AmmoWheelSession
    {
        public required CCSPlayerController Player;
        public required uint PlayerRaw;
        public required uint WeaponRaw;
        public required string WeaponName;
        public required string CaliberId;
        public int MagSize;
        public float OpenedAt;
        public bool SawReloadDownAfterOpen;
    }

    private CCSCustomHudLayout? ammoWheelHud;
    private readonly Dictionary<int, AmmoWheelSession> ammoWheelSessions = new();
    private readonly Dictionary<int, HudDiffCache> ammoWheelCaches = new();
    private readonly Dictionary<int, Queue<Action>> ammoWheelRenderQueues = new();

    // Per weapon entity raw handle -> loaded tier, selected reserve tier & last synced reserve rounds
    private readonly Dictionary<uint, WeaponAmmoState> weaponAmmoStates = new();
    // Per player slot -> reload hold tracking
    private readonly Dictionary<int, float> reloadPressStartedAt = new();
    private readonly HashSet<int> reloadHoldTriggered = new();

    private void PrecacheAmmoModels(ResourceManifest manifest)
    {
        foreach (AmmoCaliberDef cal in AmmoCalibers)
        {
            if (cal.SingleStandardTier)
            {
                string m = GetAmmoModelPath(cal.Id, AmmoTier.Lv6);
                manifest.AddResource(m);
                registeredModels.Add(m);
            }
            else
            {
                foreach (AmmoTier t in new[] { AmmoTier.Lv3, AmmoTier.Lv4, AmmoTier.Lv5 })
                {
                    string m = GetAmmoModelPath(cal.Id, t);
                    manifest.AddResource(m);
                    registeredModels.Add(m);
                }
            }
        }
    }

    private static string GetAmmoAssetKey(string caliberId, AmmoTier tier)
    {
        if (CaliberById.TryGetValue(caliberId, out var cal) && cal.SingleStandardTier)
            return $"ammo_{cal.Id}_std";
        return tier switch
        {
            AmmoTier.Lv3 => $"ammo_{caliberId}_q3",
            AmmoTier.Lv4 => $"ammo_{caliberId}_q4",
            AmmoTier.Lv5 => $"ammo_{caliberId}_q5",
            _ => $"ammo_{caliberId}_q4",
        };
    }

    private static string GetAmmoModelPath(string caliberId, AmmoTier tier) =>
        $"models/df_ammo/{GetAmmoAssetKey(caliberId, tier)}.vmdl";

    private static string GetAmmoIconClass(string caliberId, AmmoTier tier) =>
        $"IC_{GetAmmoAssetKey(caliberId, tier)}";

    private static string GetAmmoItemId(string caliberId, AmmoTier tier) =>
        GetAmmoAssetKey(caliberId, tier);

    private static int GetAmmoRoundPrice(AmmoCaliberDef cal, AmmoTier tier)
    {
        if (cal.SingleStandardTier) return cal.PriceLv6;
        return tier switch
        {
            AmmoTier.Lv3 => cal.PriceLv3,
            AmmoTier.Lv4 => cal.PriceLv4,
            AmmoTier.Lv5 => cal.PriceLv5,
            _ => cal.PriceLv4,
        };
    }

    private static int GetAmmoMagPrice(ArmoryItemDef def, AmmoTier tier)
    {
        AmmoCaliberDef? cal = GetCaliberForDef(def);
        if (cal == null) return def.MagPrice;
        int magSize = Math.Max(1, def.MagSize);
        return magSize * GetAmmoRoundPrice(cal, cal.SingleStandardTier ? AmmoTier.Lv6 : tier);
    }

    private static string GetAmmoShortName(AmmoCaliberDef cal, AmmoTier tier)
    {
        if (cal.SingleStandardTier) return cal.NameLv6;
        return tier switch
        {
            AmmoTier.Lv3 => cal.NameLv3,
            AmmoTier.Lv4 => cal.NameLv4,
            AmmoTier.Lv5 => cal.NameLv5,
            _ => cal.NameLv4,
        };
    }

    private static ItemSelection BuildAmmoSpec(string caliberId, AmmoTier tier, int magSize = 0)
    {
        AmmoCaliberDef cal = CaliberById.TryGetValue(caliberId, out var found) ? found : AmmoCalibers[4];
        AmmoTier normTier = cal.SingleStandardTier ? AmmoTier.Lv6 : (tier is AmmoTier.Lv3 or AmmoTier.Lv4 or AmmoTier.Lv5 ? tier : AmmoTier.Lv4);
        int roundValue = Math.Max(1, GetAmmoRoundPrice(cal, normTier));
        string shortName = GetAmmoShortName(cal, normTier);
        string key = GetAmmoAssetKey(cal.Id, normTier);
        int quality = normTier switch
        {
            AmmoTier.Lv3 => 3,
            AmmoTier.Lv4 => 4,
            AmmoTier.Lv5 => 5,
            AmmoTier.Lv6 => 6,
            _ => 4,
        };

        return new ItemSelection(
            Id: key,
            Name: $"{cal.DisplayName} {shortName}",
            DisplayName: $"{cal.DisplayName} {shortName}",
            Model: $"models/df_ammo/{key}.vmdl",
            Quality: quality,
            Section: "ammo",
            GridW: 1,
            GridH: 1,
            Value: roundValue,
            WeightKg: 0.006f,
            CategoryTag: $"LV{quality}",
            IconClass: $"IC_{key}");
    }

    private static bool TryParseAmmoItemId(string id, out string caliberId, out AmmoTier tier)
    {
        caliberId = "";
        tier = AmmoTier.Lv4;
        if (string.IsNullOrEmpty(id) || !id.StartsWith("ammo_", StringComparison.OrdinalIgnoreCase))
            return false;
        string rest = id.Substring(5);
        if (rest.EndsWith("_q3", StringComparison.OrdinalIgnoreCase))
        {
            caliberId = rest[..^3];
            tier = AmmoTier.Lv3;
            return CaliberById.ContainsKey(caliberId);
        }
        if (rest.EndsWith("_q4", StringComparison.OrdinalIgnoreCase))
        {
            caliberId = rest[..^3];
            tier = AmmoTier.Lv4;
            return CaliberById.ContainsKey(caliberId);
        }
        if (rest.EndsWith("_q5", StringComparison.OrdinalIgnoreCase))
        {
            caliberId = rest[..^3];
            tier = AmmoTier.Lv5;
            return CaliberById.ContainsKey(caliberId);
        }
        if (rest.EndsWith("_std", StringComparison.OrdinalIgnoreCase))
        {
            caliberId = rest[..^4];
            tier = AmmoTier.Lv6;
            return CaliberById.ContainsKey(caliberId);
        }
        return false;
    }

    private static AmmoCaliberDef? GetCaliberForDef(ArmoryItemDef? def)
    {
        if (def == null || string.IsNullOrEmpty(def.CaliberId)) return null;
        return CaliberById.TryGetValue(def.CaliberId, out var cal) ? cal : null;
    }

    private WeaponAmmoState GetOrCreateWeaponAmmoState(CCSWeaponBase w, ArmoryItemDef def, AmmoTier? initialTier = null)
    {
        uint raw = w.EntityHandle.Raw;
        AmmoCaliberDef cal = GetCaliberForDef(def) ?? AmmoCalibers[4];
        AmmoTier defaultTier = cal.SingleStandardTier ? AmmoTier.Lv6 : (initialTier ?? AmmoTier.Lv4);
        if (!weaponAmmoStates.TryGetValue(raw, out WeaponAmmoState? st) || !string.Equals(st.CaliberId, cal.Id, StringComparison.OrdinalIgnoreCase))
        {
            st = new WeaponAmmoState
            {
                CaliberId = cal.Id,
                LoadedTier = defaultTier,
                SelectedReserveTier = defaultTier,
                LastSyncedReserve = Math.Max(0, w.ReserveAmmo[0]),
                LastClip1 = Math.Max(0, w.Clip1),
            };
            weaponAmmoStates[raw] = st;
        }
        else if (initialTier.HasValue)
        {
            AmmoTier applied = cal.SingleStandardTier ? AmmoTier.Lv6 : initialTier.Value;
            st.LoadedTier = applied;
            st.SelectedReserveTier = applied;
            st.LastClip1 = Math.Max(0, w.Clip1);
        }
        return st;
    }

    /// <summary>
    /// Syncs every carried firearm's CS2 ReserveAmmo[0] (in ROUNDS) directly to the player's
    /// carried non-stacking mag items (Pockets + Tactical Belt + Backpack; Safe Box excluded).
    /// </summary>
    private void SyncPlayerAmmo(CCSPlayerController player)
    {
        if (pluginUnloaded || player == null || !player.IsValid || !player.PawnIsAlive || player.IsBot || player.IsHLTV)
            return;
        CCSPlayerPawn? pawn = player.PlayerPawn.Value;
        CPlayer_WeaponServices? ws = pawn?.WeaponServices;
        if (pawn == null || !pawn.IsValid || ws == null) return;

        PlayerBlockInventory inv = GetInventory(player);
        foreach (CHandle<CBasePlayerWeapon> h in ws.MyWeapons)
        {
            if (!h.IsValid || h.Value == null || !h.Value.IsValid) continue;
            CBasePlayerWeapon bw = h.Value;
            ArmoryItemDef? def = ResolveArmoryWeaponDef(bw);
            if (def == null) continue;
            AmmoCaliberDef? cal = GetCaliberForDef(def);
            if (cal == null) continue;

            CCSWeaponBase w = bw.As<CCSWeaponBase>();
            EnsureWeaponPhysicalMagLimit(w);
            WeaponAmmoState st = GetOrCreateWeaponAmmoState(w, def);

            AmmoTier activeTier = cal.SingleStandardTier ? AmmoTier.Lv6 : st.LoadedTier;
            int avail = inv.CountCarriedAmmoRounds(GetAmmoItemId(cal.Id, activeTier));

            // NEVER mix ammo tiers inside the same magazine!
            // While Clip1 > 0, ReserveAmmo[0] ONLY reflects the exact currently loaded tier.
            // Only when the magazine is completely EMPTY (Clip1 == 0) and loaded tier has 0 reserve
            // do we allow auto-fallback to another carried tier (Lv5 -> Lv4 -> Lv3).
            if (!cal.SingleStandardTier)
            {
                if (avail > 0)
                {
                    st.SelectedReserveTier = activeTier;
                }
                else if (w.Clip1 <= 0)
                {
                    // Prefer already-selected reserve tier if it has ammo, else highest carried tier
                    int selAvail = inv.CountCarriedAmmoRounds(GetAmmoItemId(cal.Id, st.SelectedReserveTier));
                    if (selAvail > 0)
                    {
                        activeTier = st.SelectedReserveTier;
                        avail = selAvail;
                    }
                    else
                    {
                        foreach (AmmoTier cand in new[] { AmmoTier.Lv5, AmmoTier.Lv4, AmmoTier.Lv3 })
                        {
                            int altAvail = inv.CountCarriedAmmoRounds(GetAmmoItemId(cal.Id, cand));
                            if (altAvail > 0)
                            {
                                st.SelectedReserveTier = cand;
                                activeTier = cand;
                                avail = altAvail;
                                break;
                            }
                        }
                    }
                }
            }

            int maxClip = Math.Max(1, (w.VData != null && w.VData.MaxClip1 > 0) ? w.VData.MaxClip1 : Math.Max(1, def.MagSize));
            bool asClips = w.VData?.ReserveAmmoAsClips ?? false;
            int desiredReserve = asClips
                ? (avail <= 0 ? 0 : Math.Clamp((avail + maxClip - 1) / maxClip, 0, 999))
                : Math.Clamp(avail, 0, 999);

            if (w.ReserveAmmo[0] != desiredReserve)
            {
                w.ReserveAmmo[0] = desiredReserve;
                Utilities.SetStateChanged(w, "CBasePlayerWeapon", "m_pReserveAmmo");
            }
            st.LastSyncedReserve = desiredReserve;
            st.LastClip1 = Math.Max(0, w.Clip1);
        }
    }

    private void PollAllPlayerAmmoUsage()
    {
        foreach (CCSPlayerController player in Utilities.GetPlayers())
        {
            if (player == null || !player.IsValid || player.IsBot || player.IsHLTV || !player.PawnIsAlive)
                continue;
            CCSPlayerPawn? pawn = player.PlayerPawn.Value;
            CPlayer_WeaponServices? ws = pawn?.WeaponServices;
            if (pawn == null || !pawn.IsValid || ws == null) continue;

            PlayerBlockInventory inv = GetInventory(player);
            bool anyChanged = false;

            foreach (CHandle<CBasePlayerWeapon> h in ws.MyWeapons)
            {
                if (!h.IsValid || h.Value == null || !h.Value.IsValid) continue;
                CBasePlayerWeapon bw = h.Value;
                ArmoryItemDef? def = ResolveArmoryWeaponDef(bw);
                if (def == null) continue;
                AmmoCaliberDef? cal = GetCaliberForDef(def);
                if (cal == null) continue;

                CCSWeaponBase w = bw.As<CCSWeaponBase>();
                EnsureWeaponPhysicalMagLimit(w);
                WeaponAmmoState st = GetOrCreateWeaponAmmoState(w, def);

                int maxClip = Math.Max(1, (w.VData != null && w.VData.MaxClip1 > 0) ? w.VData.MaxClip1 : Math.Max(1, def.MagSize));
                int liveReserve = Math.Max(0, w.ReserveAmmo[0]);
                int liveClip = Math.Max(0, w.Clip1);

                // Reload detected: clip increased OR reserve dropped!
                // Works accurately for BOTH asClips=true (CS2 deducts 1 clip & fills Clip1 to maxClip)
                // AND asClips=false (CS2 moves exact rounds from ReserveAmmo into Clip1).
                if (liveClip > st.LastClip1 || liveReserve < st.LastSyncedReserve)
                {
                    int gained = Math.Max(0, liveClip - st.LastClip1);
                    if (gained > 0)
                    {
                        AmmoTier tierUsed = cal.SingleStandardTier ? AmmoTier.Lv6 : st.SelectedReserveTier;
                        string ammoId = GetAmmoItemId(cal.Id, tierUsed);
                        int availBefore = inv.CountCarriedAmmoRounds(ammoId);
                        int actualLoaded = Math.Min(gained, availBefore);
                        int deducted = actualLoaded > 0 ? inv.TryConsumeAmmoRounds(ammoId, actualLoaded) : 0;

                        // If player had fewer bullets in inventory than needed to top off (e.g. 0 in gun + 29 in inv on 30-rd AK),
                        // clamp Clip1 to exact loaded count (29) so zero phantom rounds are ever created!
                        int exactClip = Math.Clamp(st.LastClip1 + deducted, 0, maxClip);
                        if (w.Clip1 != exactClip)
                        {
                            w.Clip1 = exactClip;
                            Utilities.SetStateChanged(w, "CBasePlayerWeapon", "m_iClip1");
                            liveClip = exactClip;
                        }

                        if (deducted > 0)
                            st.LoadedTier = tierUsed;
                        Log($"AMMO_RELOAD steam={player.SteamID} gun={def.Id} cal={cal.Id} tier={tierUsed} prevClip={st.LastClip1} needed={gained} avail={availBefore} deducted={deducted} newClip={liveClip} remInv={inv.CountCarriedAmmoRounds(ammoId)}");
                    }
                    anyChanged = true;
                }
                else if (liveReserve != st.LastSyncedReserve || (liveClip == 0 && st.LastClip1 > 0))
                {
                    // Enforce inventory authority AND unlock non-mixed fallback tier the instant Clip1 hits 0
                    anyChanged = true;
                }
                st.LastClip1 = liveClip;
            }

            if (anyChanged)
            {
                SyncPlayerAmmo(player);
                if (invHud != null && invHud.IsValid && invSessions.TryGetValue(player.Slot, out InventoryUiSession? s))
                    RenderInventoryUi(invHud, player, s);
                if (ammoWheelHud != null && ammoWheelHud.IsValid && ammoWheelSessions.TryGetValue(player.Slot, out AmmoWheelSession? wsess))
                    RenderAmmoWheelUi(ammoWheelHud, player, wsess);
            }
        }
    }

    /// <summary>
    /// Returns the Delta Force ammo penetration level (3, 4, 5, or 6 for AWP .338) currently loaded in attacker's active weapon.
    /// </summary>
    private int GetActiveBulletAmmoLevel(CCSPlayerController attacker)
    {
        if (!attacker.IsValid || !attacker.PawnIsAlive) return 4;
        CBasePlayerWeapon? active = attacker.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
        if (active == null || !active.IsValid) return 4;

        ArmoryItemDef? def = ResolveArmoryWeaponDef(active);
        if (def == null) return 4;

        if (string.Equals(def.Id, "awp", StringComparison.OrdinalIgnoreCase))
            return 6;

        AmmoCaliberDef? cal = GetCaliberForDef(def);
        if (cal != null && cal.SingleStandardTier) return 6;

        if (weaponAmmoStates.TryGetValue(active.EntityHandle.Raw, out WeaponAmmoState? st))
        {
            return (int)st.LoadedTier;
        }
        return 4;
    }

    // -------------------------------------------------------------------------
    // HOLD [R] 3-SEGMENT CROSSHAIR RADIAL AMMO WHEEL (DESIGN A — NO BOTTOM BAR)
    // -------------------------------------------------------------------------

    private CCSCustomHudLayout EnsureAmmoWheelHud(out bool newlyCreated)
    {
        if (ammoWheelHud != null && ammoWheelHud.IsValid)
        {
            newlyCreated = false;
            return ammoWheelHud;
        }
        CCSCustomHudLayout hud = Utilities.CreateEntityByName<CCSCustomHudLayout>("custom_hud_layout")
            ?? throw new InvalidOperationException("Unable to create raid_ammo_wheel custom_hud_layout");
        hud.StrLayout = AmmoWheelHudResource;
        hud.Observable = false;
        hud.DispatchSpawn();
        ammoWheelHud = hud;
        ammoWheelCaches.Clear();
        newlyCreated = true;
        return hud;
    }

    private HudDiffCache GetAmmoWheelCache(int slot)
    {
        if (!ammoWheelCaches.TryGetValue(slot, out HudDiffCache? cache))
            cache = ammoWheelCaches[slot] = new HudDiffCache();
        return cache;
    }

    private void OpenAmmoWheel(CCSPlayerController player, CCSWeaponBase activeWeapon, ArmoryItemDef def, AmmoCaliberDef cal)
    {
        if (pluginUnloaded || !player.IsValid || !player.PawnIsAlive) return;
        try
        {
            CCSCustomHudLayout hud = EnsureAmmoWheelHud(out _);
            int magSize = Math.Max(1, (activeWeapon.VData != null && activeWeapon.VData.MaxClip1 > 0) ? activeWeapon.VData.MaxClip1 : Math.Max(1, def.MagSize));
            AmmoWheelSession sess = new()
            {
                Player = player,
                PlayerRaw = player.EntityHandle.Raw,
                WeaponRaw = activeWeapon.EntityHandle.Raw,
                WeaponName = def.Name,
                CaliberId = cal.Id,
                MagSize = magSize,
                OpenedAt = Server.CurrentTime,
                SawReloadDownAfterOpen = false,
            };
            ammoWheelSessions[player.Slot] = sess;

            NativeAPI.SetHasClassForPlayer(hud.Handle, player.Handle, AmmoWheelRootId, "show", true);
            NativeAPI.SetInputCaptureEnabled(hud.Handle, player.Handle, true);
            RenderAmmoWheelUi(hud, player, sess);
            Log($"AMMO_WHEEL_OPEN steam={player.SteamID} gun={def.Id} cal={cal.Id}");
        }
        catch (Exception ex)
        {
            Log("AMMO_WHEEL_OPEN_ERR " + ex.Message);
        }
    }

    private void CloseAmmoWheel(CCSPlayerController player)
    {
        if (!player.IsValid) return;
        ammoWheelSessions.Remove(player.Slot);
        ammoWheelRenderQueues.Remove(player.Slot);
        if (ammoWheelHud != null && ammoWheelHud.IsValid)
        {
            try { NativeAPI.SetInputCaptureEnabled(ammoWheelHud.Handle, player.Handle, false); } catch { }
            try { NativeAPI.SetHasClassForPlayer(ammoWheelHud.Handle, player.Handle, AmmoWheelRootId, "show", false); } catch { }
        }
    }

    private void CloseAmmoWheelForSlot(int slot)
    {
        if (ammoWheelSessions.TryGetValue(slot, out AmmoWheelSession? s))
        {
            ammoWheelSessions.Remove(slot);
            ammoWheelRenderQueues.Remove(slot);
            if (s.Player.IsValid && ammoWheelHud != null && ammoWheelHud.IsValid)
            {
                try { NativeAPI.SetInputCaptureEnabled(ammoWheelHud.Handle, s.Player.Handle, false); } catch { }
                try { NativeAPI.SetHasClassForPlayer(ammoWheelHud.Handle, s.Player.Handle, AmmoWheelRootId, "show", false); } catch { }
            }
        }
    }

    private void CloseAllAmmoWheels(bool destroyHud)
    {
        foreach (int slot in ammoWheelSessions.Keys.ToArray()) CloseAmmoWheelForSlot(slot);
        ammoWheelSessions.Clear();
        ammoWheelRenderQueues.Clear();
        reloadPressStartedAt.Clear();
        reloadHoldTriggered.Clear();
        if (destroyHud && ammoWheelHud != null)
        {
            try { ammoWheelHud.Remove(); } catch { }
            ammoWheelHud = null;
            ammoWheelCaches.Clear();
        }
    }

    private void DrainAmmoWheelRenderQueues()
    {
        if (ammoWheelRenderQueues.Count == 0) return;
        foreach (int slot in ammoWheelRenderQueues.Keys.ToArray())
        {
            if (!ammoWheelRenderQueues.TryGetValue(slot, out Queue<Action>? q) || q.Count == 0)
            {
                ammoWheelRenderQueues.Remove(slot);
                continue;
            }
            int sent = 0;
            while (sent < 24 && q.Count > 0)
            {
                Action act = q.Dequeue();
                try { act(); } catch { }
                sent++;
            }
            if (q.Count == 0) ammoWheelRenderQueues.Remove(slot);
        }
    }

    private void RenderAmmoWheelUi(CCSCustomHudLayout hud, CCSPlayerController player, AmmoWheelSession sess)
    {
        HudDiffCache cache = GetAmmoWheelCache(player.Slot);
        Queue<Action> queue = new();
        ammoWheelRenderQueues[player.Slot] = queue;

        nint hudHandle = hud.Handle;
        nint playerHandle = player.Handle;
        uint hudRaw = hud.EntityHandle.Raw;
        uint playerRaw = player.EntityHandle.Raw;

        void SetText(string k, string v)
        {
            if (cache.LastTexts.TryGetValue(k, out string? prev) && string.Equals(prev, v, StringComparison.Ordinal))
                return;
            string ck = k, cv = v;
            queue.Enqueue(() =>
            {
                if (ammoWheelHud != null && ammoWheelHud.IsValid && ammoWheelHud.EntityHandle.Raw == hudRaw &&
                    player.IsValid && player.EntityHandle.Raw == playerRaw)
                {
                    NativeAPI.SetDialogVariableStringForPlayer(hudHandle, playerHandle, AmmoWheelRootId, ck, cv);
                    cache.LastTexts[ck] = cv;
                }
            });
        }
        void SetCls(string panel, string cls, bool val)
        {
            var key = (panel, cls);
            if (cache.LastClasses.TryGetValue(key, out bool prev) && prev == val) return;
            string cp = panel, cc = cls;
            bool cv = val;
            queue.Enqueue(() =>
            {
                if (ammoWheelHud != null && ammoWheelHud.IsValid && ammoWheelHud.EntityHandle.Raw == hudRaw &&
                    player.IsValid && player.EntityHandle.Raw == playerRaw)
                {
                    NativeAPI.SetHasClassForPlayer(hudHandle, playerHandle, cp, cc, cv);
                    cache.LastClasses[(cp, cc)] = cv;
                }
            });
        }

        AmmoCaliberDef cal = CaliberById.TryGetValue(sess.CaliberId, out var c) ? c : AmmoCalibers[4];
        PlayerBlockInventory inv = GetInventory(player);
        AmmoTier loadedTier = weaponAmmoStates.TryGetValue(sess.WeaponRaw, out var st)
            ? st.LoadedTier
            : (cal.SingleStandardTier ? AmmoTier.Lv6 : AmmoTier.Lv4);

        SetText("aw_caliber", $"{cal.DisplayName.ToUpperInvariant()}  //  {sess.WeaponName.ToUpperInvariant()}");
        int magSize = Math.Max(1, sess.MagSize > 0 ? sess.MagSize : cal.DefaultMagSize);

        static string FormatMagsLeft(int rounds, int mSize)
        {
            if (rounds <= 0) return "0";
            int mags = (rounds + mSize - 1) / mSize; // ceiling: 40/30 -> 2M, 30/30 -> 1M, 29/30 -> 1M
            return $"{mags}M";
        }

        if (cal.SingleStandardTier)
        {
            int awpRds = inv.CountCarriedAmmoRounds(GetAmmoItemId(cal.Id, AmmoTier.Lv6));
            SetCls(AmmoWheelRootId, "AwpMode", true);
            SetCls(AmmoWheelRootId, "TierLv3", false);
            SetCls(AmmoWheelRootId, "TierLv4", false);
            SetCls(AmmoWheelRootId, "TierLv5", true);
            SetText("aw_a_cnt", FormatMagsLeft(awpRds, magSize));
        }
        else
        {
            int r3 = inv.CountCarriedAmmoRounds(GetAmmoItemId(cal.Id, AmmoTier.Lv3));
            int r4 = inv.CountCarriedAmmoRounds(GetAmmoItemId(cal.Id, AmmoTier.Lv4));
            int r5 = inv.CountCarriedAmmoRounds(GetAmmoItemId(cal.Id, AmmoTier.Lv5));

            SetCls(AmmoWheelRootId, "AwpMode", false);
            SetCls(AmmoWheelRootId, "TierLv3", loadedTier == AmmoTier.Lv3);
            SetCls(AmmoWheelRootId, "TierLv4", loadedTier == AmmoTier.Lv4);
            SetCls(AmmoWheelRootId, "TierLv5", loadedTier == AmmoTier.Lv5);
            SetCls(AmmoWheelRootId, "EmptyLv3", r3 <= 0);
            SetCls(AmmoWheelRootId, "EmptyLv4", r4 <= 0);
            SetCls(AmmoWheelRootId, "EmptyLv5", r5 <= 0);

            SetText("aw_3_lbl", (loadedTier == AmmoTier.Lv3 ? "> " : "") + $"{cal.NameLv3} ({r3})");
            SetText("aw_3_cnt", FormatMagsLeft(r3, magSize));
            SetText("aw_4_lbl", (loadedTier == AmmoTier.Lv4 ? "> " : "") + $"{cal.NameLv4} ({r4})");
            SetText("aw_4_cnt", FormatMagsLeft(r4, magSize));
            SetText("aw_5_lbl", (loadedTier == AmmoTier.Lv5 ? "> " : "") + $"{cal.NameLv5} ({r5})");
            SetText("aw_5_cnt", FormatMagsLeft(r5, magSize));
        }
    }

    private void TickAmmoWheelHoldReload(CCSPlayerController player, CCSPlayerPawn pawn, float now)
    {
        int slot = player.Slot;
        bool rDown = (player.Buttons & PlayerButtons.Reload) != 0;

        if (ammoWheelSessions.TryGetValue(slot, out AmmoWheelSession? openSess))
        {
            if (rDown && (now - openSess.OpenedAt) > 0.05f)
            {
                openSess.SawReloadDownAfterOpen = true;
            }
            else if (!rDown && openSess.SawReloadDownAfterOpen)
            {
                CloseAmmoWheel(player);
                return;
            }
            CBasePlayerWeapon? cur = pawn.WeaponServices?.ActiveWeapon.Value;
            if (cur == null || !cur.IsValid || cur.EntityHandle.Raw != openSess.WeaponRaw)
            {
                CloseAmmoWheel(player);
            }
            return;
        }

        // Do not open wheel while any full-screen HUD is open
        if (invSessions.ContainsKey(slot) || shopSessions.ContainsKey(slot) ||
            containerSessions.ContainsKey(slot) || lobbyOpenSlots.Contains(slot))
        {
            reloadPressStartedAt.Remove(slot);
            reloadHoldTriggered.Remove(slot);
            return;
        }

        if (rDown)
        {
            if (!reloadPressStartedAt.TryGetValue(slot, out float started))
            {
                reloadPressStartedAt[slot] = now;
                reloadHoldTriggered.Remove(slot);
            }
            else if (!reloadHoldTriggered.Contains(slot) && (now - started) >= ReloadHoldOpenSeconds)
            {
                CBasePlayerWeapon? active = pawn.WeaponServices?.ActiveWeapon.Value;
                if (active != null && active.IsValid)
                {
                    ArmoryItemDef? def = ResolveArmoryWeaponDef(active);
                    AmmoCaliberDef? cal = GetCaliberForDef(def);
                    if (def != null && cal != null)
                    {
                        reloadHoldTriggered.Add(slot);
                        OpenAmmoWheel(player, active.As<CCSWeaponBase>(), def, cal);
                    }
                }
            }
        }
        else
        {
            reloadPressStartedAt.Remove(slot);
            reloadHoldTriggered.Remove(slot);
        }
    }

    private bool TryHandleAmmoWheelClick(CCSPlayerController player, CCSCustomHudLayout layout, string id)
    {
        if (ammoWheelHud == null || !ammoWheelHud.IsValid || !layout.IsValid || layout.EntityHandle.Raw != ammoWheelHud.EntityHandle.Raw)
            return false;
        if (!player.IsValid) return true;

        if (!ammoWheelSessions.TryGetValue(player.Slot, out AmmoWheelSession? sess))
        {
            CloseAmmoWheel(player);
            return true;
        }

        if (id == "aw_awp")
        {
            CloseAmmoWheel(player);
            return true;
        }

        AmmoTier? targetTier = id switch
        {
            "aw_lv3" => AmmoTier.Lv3,
            "aw_lv4" => AmmoTier.Lv4,
            "aw_lv5" => AmmoTier.Lv5,
            _ => null,
        };
        if (!targetTier.HasValue)
        {
            CloseAmmoWheel(player);
            return true;
        }

        SwitchActiveWeaponAmmoTier(player, sess, targetTier.Value);
        CloseAmmoWheel(player);
        return true;
    }

    private static string FormatTierChatTag(AmmoCaliberDef cal, AmmoTier tier)
    {
        string nm = GetAmmoShortName(cal, tier);
        return tier switch
        {
            AmmoTier.Lv3 => $"\x0BLV3 {nm} (BLUE)\x01",
            AmmoTier.Lv4 => $"\x0ELV4 {nm} (PURPLE)\x01",
            AmmoTier.Lv5 => $"\x10LV5 {nm} (GOLD)\x01",
            AmmoTier.Lv6 => $"\x02LV6 {nm} (RED)\x01",
            _ => nm,
        };
    }

    private void SwitchActiveWeaponAmmoTier(CCSPlayerController player, AmmoWheelSession sess, AmmoTier targetTier)
    {
        if (!player.IsValid || !player.PawnIsAlive) return;
        CBasePlayerWeapon? bw = player.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
        if (bw == null || !bw.IsValid || bw.EntityHandle.Raw != sess.WeaponRaw) return;

        ArmoryItemDef? def = ResolveArmoryWeaponDef(bw);
        AmmoCaliberDef? cal = GetCaliberForDef(def);
        if (def == null || cal == null || cal.SingleStandardTier) return;

        CCSWeaponBase w = bw.As<CCSWeaponBase>();
        PlayerBlockInventory inv = GetInventory(player);
        WeaponAmmoState st = GetOrCreateWeaponAmmoState(w, def);

        string targetAmmoId = GetAmmoItemId(cal.Id, targetTier);
        int targetAvail = inv.CountCarriedAmmoRounds(targetAmmoId);
        string tierLabel = FormatTierChatTag(cal, targetTier);

        if (targetAvail <= 0)
        {
            player.PrintToChat($"\x02[Ammo]\x01 No {tierLabel} {cal.DisplayName} magazines in your inventory.");
            return;
        }

        if (st.LoadedTier == targetTier)
        {
            st.SelectedReserveTier = targetTier;
            SyncPlayerAmmo(player);
            player.PrintToChat($"\x04[Ammo]\x01 {def.Name} already loaded with {tierLabel}.");
            return;
        }

        int maxClip = Math.Max(1, (w.VData != null && w.VData.MaxClip1 > 0) ? w.VData.MaxClip1 : Math.Max(1, def.MagSize));

        // Return remaining bullets in the current magazine back into inventory stacks of the old tier (up to 60/20)
        int oldClip = Math.Max(0, w.Clip1);
        if (oldClip > 0)
        {
            ItemSelection oldSpec = BuildAmmoSpec(cal.Id, st.LoadedTier);
            inv.TryAddAmmoRounds(oldSpec, oldClip);
        }

        // Load up to 1 full magazine of the target tier
        int toLoad = Math.Min(maxClip, targetAvail);
        inv.TryConsumeAmmoRounds(targetAmmoId, toLoad);

        st.LoadedTier = targetTier;
        st.SelectedReserveTier = targetTier;

        w.Clip1 = toLoad;
        st.LastClip1 = toLoad;
        Utilities.SetStateChanged(w, "CBasePlayerWeapon", "m_iClip1");
        SyncPlayerAmmo(player);

        int remRds = inv.CountCarriedAmmoRounds(targetAmmoId);
        int remMags = remRds <= 0 ? 0 : (remRds + maxClip - 1) / maxClip;
        player.PrintToChat($"\x04[Ammo]\x01 Loaded {def.Name} with {tierLabel} ({toLoad}/{maxClip} rds, {remRds} reserve / {remMags} mag{(remMags == 1 ? "" : "s")}).");
        Log($"AMMO_SWITCH steam={player.SteamID} gun={def.Id} cal={cal.Id} -> {targetTier} loaded={toLoad} returnedOld={oldClip}");
    }

    // -------------------------------------------------------------------------
    // BACKPACK GUNS (STOW HELD GUN -> 6x9 BAG, EQUIP FROM BAG, DROP AS CS2 GUN)
    // -------------------------------------------------------------------------

    private static ItemSelection BuildStashedGunSpec(ArmoryItemDef def, int clip1, AmmoTier tier)
    {
        AmmoCaliberDef? cal = GetCaliberForDef(def);
        int loadedVal = cal != null ? Math.Max(0, clip1) * GetAmmoRoundPrice(cal, tier) : 0;
        string tierShort = cal == null ? "" : $"LV{(int)tier}";
        int q = def.Price >= 5000 ? 5 : def.Price >= 2500 ? 4 : def.Price >= 1000 ? 3 : 2;
        return new ItemSelection(
            Id: "gun_" + def.Id,
            Name: def.Name,
            DisplayName: clip1 > 0 && !string.IsNullOrEmpty(tierShort) ? $"{def.Name} ({clip1} {tierShort})" : def.Name,
            Model: FallbackAmmoModel,
            Quality: q,
            Section: "weapons",
            GridW: def.GridW,
            GridH: def.GridH,
            Value: def.Price + loadedVal,
            WeightKg: def.Category == "pistol" ? 1.1f : (def.GridW >= 6 ? 5.2f : 3.4f),
            CategoryTag: def.Category == "pistol" ? "PISTOL" : "WEAPON",
            IconClass: "IC_w_" + def.Id);
    }

    private static ArmoryItemDef? ResolveArmoryDefFromStashedGun(GridItemInstance item)
    {
        if (!PlayerBlockInventory.IsStashedGun(item)) return null;
        string wid = item.Spec.Id.Substring(4);
        return ArmoryById.TryGetValue(wid, out var def) ? def : null;
    }

    private bool TryStowHeldGun(CCSPlayerController player, PlayerBlockInventory inv, out string message)
    {
        message = "Hold a firearm first to stow it in your Field Backpack.";
        if (!player.IsValid || !player.PawnIsAlive) return false;
        CCSPlayerPawn? pawn = player.PlayerPawn.Value;
        CPlayer_WeaponServices? ws = pawn?.WeaponServices;
        CCSPlayer_ItemServices? itemSvc = pawn?.ItemServices?.As<CCSPlayer_ItemServices>();
        CBasePlayerWeapon? active = ws?.ActiveWeapon.Value;
        if (pawn == null || ws == null || active == null || !active.IsValid) return false;

        ArmoryItemDef? def = ResolveArmoryWeaponDef(active);
        if (def == null)
        {
            message = "Only firearms (rifles, SMGs, shotguns, snipers, pistols) can be stowed.";
            return false;
        }

        int clip1 = Math.Max(0, active.Clip1);
        AmmoTier loadedTier = weaponAmmoStates.TryGetValue(active.EntityHandle.Raw, out var st)
            ? st.LoadedTier
            : (GetCaliberForDef(def)?.SingleStandardTier == true ? AmmoTier.Lv6 : AmmoTier.Lv4);

        ItemSelection gunSpec = BuildStashedGunSpec(def, clip1, loadedTier);
        GridItemInstance? placed = inv.TryAddStashedGun(gunSpec, clip1, loadedTier);
        if (placed == null)
        {
            message = $"Not enough {def.GridW}x{def.GridH} space in Field Backpack for {def.Name}.";
            return false;
        }

        weaponAmmoStates.Remove(active.EntityHandle.Raw);
        try
        {
            itemSvc?.DropActivePlayerWeapon(active);
            if (active.IsValid) active.Remove();
        }
        catch { }

        SyncPlayerAmmo(player);
        message = $"Stowed {def.Name} ({placed.W}x{placed.H}, {clip1} rds loaded) into Field Backpack.";
        Log($"GUN_STOW steam={player.SteamID} gun={def.Id} size={placed.W}x{placed.H} clip={clip1} tier={loadedTier}");
        return true;
    }

    private bool TryEquipStashedGun(CCSPlayerController player, PlayerBlockInventory inv, GridItemInstance item, out string message)
    {
        message = "Select a stashed weapon in your backpack first.";
        if (!player.IsValid || !player.PawnIsAlive) return false;
        ArmoryItemDef? def = ResolveArmoryDefFromStashedGun(item);
        if (def == null) return false;

        CCSPlayerPawn? pawn = player.PlayerPawn.Value;
        CPlayer_WeaponServices? ws = pawn?.WeaponServices;
        CCSPlayer_ItemServices? itemSvc = pawn?.ItemServices?.As<CCSPlayer_ItemServices>();
        if (pawn == null || ws == null) return false;

        List<CBasePlayerWeapon> sameCat = new();
        foreach (CHandle<CBasePlayerWeapon> h in ws.MyWeapons)
        {
            if (!h.IsValid || h.Value == null || !h.Value.IsValid) continue;
            ArmoryItemDef? existing = ResolveArmoryWeaponDef(h.Value);
            if (existing != null && string.Equals(existing.Category, def.Category, StringComparison.OrdinalIgnoreCase))
                sameCat.Add(h.Value);
        }

        int maxSlots = def.Category == "pistol" ? 1 : 2;
        if (sameCat.Count >= maxSlots)
        {
            CBasePlayerWeapon toDrop = sameCat[0];
            try { itemSvc?.DropActivePlayerWeapon(toDrop); } catch { }
        }

        int savedClip = item.StashedClip1;
        AmmoTier savedTier = item.StashedAmmoTier;
        inv.Remove(item);

        try
        {
            player.GiveNamedItem(def.DesignerName);
            void RestoreLoadedState()
            {
                if (!player.IsValid || !player.PawnIsAlive) return;
                CPlayer_WeaponServices? curWs = player.PlayerPawn.Value?.WeaponServices;
                if (curWs == null) return;
                CCSWeaponBase? best = null;
                foreach (CHandle<CBasePlayerWeapon> h in curWs.MyWeapons)
                {
                    if (!h.IsValid || h.Value == null || !h.Value.IsValid) continue;
                    if (string.Equals(h.Value.DesignerName, def.DesignerName, StringComparison.OrdinalIgnoreCase))
                    {
                        CCSWeaponBase cand = h.Value.As<CCSWeaponBase>();
                        if (best == null || cand.Index > best.Index) best = cand;
                    }
                }
                if (best != null)
                {
                    GetOrCreateWeaponAmmoState(best, def, savedTier);
                    if (savedClip >= 0)
                    {
                        int maxClip = Math.Max(1, (best.VData != null && best.VData.MaxClip1 > 0) ? best.VData.MaxClip1 : def.MagSize);
                        best.Clip1 = Math.Clamp(savedClip, 0, maxClip);
                        Utilities.SetStateChanged(best, "CBasePlayerWeapon", "m_iClip1");
                        GetOrCreateWeaponAmmoState(best, def, savedTier).LastClip1 = best.Clip1;
                    }
                }
                SyncPlayerAmmo(player);
            }
            Server.NextFrame(RestoreLoadedState);
            AddTimer(0.12f, RestoreLoadedState);
        }
        catch (Exception ex)
        {
            message = "Failed to equip gun: " + ex.Message;
            return false;
        }

        message = $"Equipped {def.Name} from Field Backpack.";
        Log($"GUN_EQUIP steam={player.SteamID} gun={def.Id} clip={savedClip} tier={savedTier}");
        return true;
    }

    private bool TryUnloadStashedGun(CCSPlayerController player, PlayerBlockInventory inv, GridItemInstance item, out string message)
    {
        message = "Select a stowed weapon in your backpack first.";
        if (!player.IsValid || !PlayerBlockInventory.IsStashedGun(item)) return false;
        ArmoryItemDef? def = ResolveArmoryDefFromStashedGun(item);
        AmmoCaliberDef? cal = GetCaliberForDef(def);
        if (def == null || cal == null)
        {
            message = "This weapon cannot be unloaded.";
            return false;
        }
        if (item.StashedClip1 <= 0)
        {
            message = $"{def.Name} is already empty (0 rds).";
            return false;
        }

        AmmoTier tier = cal.SingleStandardTier ? AmmoTier.Lv6 : item.StashedAmmoTier;
        ItemSelection ammoSpec = BuildAmmoSpec(cal.Id, tier);
        int toUnload = item.StashedClip1;
        int placed = inv.TryAddAmmoRounds(ammoSpec, toUnload);
        if (placed <= 0)
        {
            message = $"Inventory full — no 1x1 space for {ammoSpec.DisplayName}.";
            return false;
        }

        item.StashedClip1 = Math.Max(0, item.StashedClip1 - placed);
        item.Spec = BuildStashedGunSpec(def, item.StashedClip1, tier);
        SyncPlayerAmmo(player);

        message = item.StashedClip1 == 0
            ? $"Unloaded {placed}x {ammoSpec.DisplayName} from {def.Name}."
            : $"Unloaded {placed}x {ammoSpec.DisplayName} ({item.StashedClip1} rds left in {def.Name}).";
        Log($"GUN_UNLOAD steam={player.SteamID} gun={def.Id} cal={cal.Id} tier={tier} unloaded={placed} remClip={item.StashedClip1}");
        return true;
    }

    private bool TryDropStashedGunToWorld(CCSPlayerController player, PlayerBlockInventory inv, GridItemInstance item, out string message)
    {
        message = "Cannot drop weapon.";
        ArmoryItemDef? def = ResolveArmoryDefFromStashedGun(item);
        if (def == null || !player.IsValid || !player.PawnIsAlive) return false;
        CCSPlayerPawn? pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid || pawn.AbsOrigin == null) return false;

        try
        {
            CBasePlayerWeapon? ent = Utilities.CreateEntityByName<CBasePlayerWeapon>(def.DesignerName);
            if (ent == null || !ent.IsValid) return false;
            QAngle eye = pawn.EyeAngles;
            double pitch = eye.X * Math.PI / 180.0;
            double yaw = eye.Y * Math.PI / 180.0;
            float fx = (float)(Math.Cos(pitch) * Math.Cos(yaw));
            float fy = (float)(Math.Cos(pitch) * Math.Sin(yaw));
            float fz = (float)(-Math.Sin(pitch));
            Vector pos = new(pawn.AbsOrigin.X + fx * 42f, pawn.AbsOrigin.Y + fy * 42f, pawn.AbsOrigin.Z + 42f);
            Vector vel = new(fx * 150f, fy * 150f, Math.Max(40f, fz * 90f + 50f));
            ent.DispatchSpawn();
            ent.Teleport(pos, new QAngle(0, eye.Y, 0), vel);
            if (item.StashedClip1 >= 0)
            {
                ent.Clip1 = item.StashedClip1;
                Utilities.SetStateChanged(ent, "CBasePlayerWeapon", "m_iClip1");
            }
            GetOrCreateWeaponAmmoState(ent.As<CCSWeaponBase>(), def, item.StashedAmmoTier);
            inv.Remove(item);
            message = $"Dropped {def.Name} onto the ground.";
            return true;
        }
        catch (Exception ex)
        {
            message = "Drop failed: " + ex.Message;
            return false;
        }
    }

    private static (ItemSelection Spec, int MagRounds, int MagCap) RollRandomAmmoLoot(Random rng)
    {
        AmmoCaliberDef cal = AmmoCalibers[rng.Next(AmmoCalibers.Length)];
        AmmoTier tier;
        if (cal.SingleStandardTier)
        {
            tier = AmmoTier.Lv6;
        }
        else
        {
            double roll = rng.NextDouble();
            tier = roll < 0.45 ? AmmoTier.Lv3 : (roll < 0.82 ? AmmoTier.Lv4 : AmmoTier.Lv5);
        }
        ItemSelection spec = BuildAmmoSpec(cal.Id, tier);
        int maxStack = PlayerBlockInventory.GetAmmoMaxStack(spec.Id);
        int rds = cal.SingleStandardTier ? rng.Next(5, 16) : rng.Next(15, 46);
        return (spec, Math.Min(rds, maxStack), maxStack);
    }

    private void CmdGiveAmmo(CCSPlayerController? player, CommandInfo cmd)
    {
        if (player == null || !player.IsValid || player.IsBot || !player.PawnIsAlive)
        {
            cmd.ReplyToCommand("Alive human player required.");
            return;
        }
        CBasePlayerWeapon? active = player.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
        ArmoryItemDef? activeDef = active != null && active.IsValid ? ResolveArmoryWeaponDef(active) : null;

        AmmoCaliberDef cal = GetCaliberForDef(activeDef) ?? AmmoCalibers[4];
        int magSize = activeDef?.MagSize > 0 ? activeDef.MagSize : cal.DefaultMagSize;
        AmmoTier tier = cal.SingleStandardTier ? AmmoTier.Lv6 : AmmoTier.Lv4;
        int mags = 2;

        // Supports both `!ammo 5 2` (active gun caliber, Lv5, 2 mags) and `!ammo 556x45 5 2`
        int argIdx = 1;
        if (cmd.ArgCount >= 2 && CaliberById.TryGetValue(cmd.GetArg(1).Trim(), out AmmoCaliberDef? explicitCal))
        {
            cal = explicitCal;
            magSize = (activeDef != null && string.Equals(activeDef.CaliberId, cal.Id, StringComparison.OrdinalIgnoreCase))
                ? activeDef.MagSize : cal.DefaultMagSize;
            argIdx = 2;
        }
        if (cmd.ArgCount > argIdx && !cal.SingleStandardTier)
        {
            string tArg = cmd.GetArg(argIdx).Trim().ToLowerInvariant();
            tier = tArg switch
            {
                "3" or "lv3" or "blue" or "b" => AmmoTier.Lv3,
                "4" or "lv4" or "purple" or "p" => AmmoTier.Lv4,
                "5" or "lv5" or "gold" or "g" => AmmoTier.Lv5,
                _ => AmmoTier.Lv4,
            };
            argIdx++;
        }
        if (cmd.ArgCount > argIdx && int.TryParse(cmd.GetArg(argIdx), out int parsedMags) && parsedMags > 0)
        {
            mags = Math.Clamp(parsedMags, 1, 8);
        }

        PlayerBlockInventory inv = GetInventory(player);
        int totalRds = mags * magSize;
        int placed = inv.TryAddAmmoRounds(BuildAmmoSpec(cal.Id, tier), totalRds);
        SyncPlayerAmmo(player);
        player.PrintToChat($"\x04[Ammo]\x01 Added {placed}x {FormatTierChatTag(cal, tier)} {cal.DisplayName} rounds (stack max {PlayerBlockInventory.GetAmmoMaxStack(GetAmmoItemId(cal.Id, tier))}).");
    }
}
