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
    private const float ReloadHoldOpenSeconds = 0.25f;

    private const string PurpleAmmoModel = "models/df_items_all/m_d09293145e9223f8.vmdl";
    private const string GoldAmmoModel = "models/df_items_all/m_b1a54897b7f72e29.vmdl";
    private const string PurpleAmmoIcon = "IC_m_d09293145e9223f8";
    private const string GoldAmmoIcon = "IC_m_b1a54897b7f72e29";

    private sealed record AmmoCaliberDef(
        string Id,
        string DisplayName,
        int PricePerRound,
        int MaxStack,
        bool SingleStandardTier = false);

    private static readonly AmmoCaliberDef[] AmmoCalibers =
    {
        new("9x19",   "9x19mm",        9,  60),
        new("45acp",  ".45 ACP",      10,  60),
        new("57x28",  "5.7x28mm",      9,  60),
        new("357_50", ".357/.50 AE",  11,  60),
        new("556x45", "5.56x45mm",     9,  60),
        new("762x39", "7.62x39mm",    10,  60),
        new("762x51", "7.62x51mm",    14,  60),
        new("338mag", ".338 Lapua",   18,  30, SingleStandardTier: true),
        new("12g",    "12 Gauge",      8,  30),
    };

    private static readonly Dictionary<string, AmmoCaliberDef> CaliberById =
        AmmoCalibers.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

    private sealed class WeaponAmmoState
    {
        public required string CaliberId;
        public AmmoTier LoadedTier;
        public AmmoTier SelectedReserveTier;
        public int LastSyncedReserve;
    }

    private sealed class AmmoWheelSession
    {
        public required CCSPlayerController Player;
        public required uint PlayerRaw;
        public required uint WeaponRaw;
        public required string WeaponName;
        public required string CaliberId;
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

    private static string GetAmmoItemId(string caliberId, AmmoTier tier)
    {
        if (CaliberById.TryGetValue(caliberId, out var cal) && cal.SingleStandardTier)
            return $"ammo_{cal.Id}_std";
        return tier == AmmoTier.Purple ? $"ammo_{caliberId}_purple" : $"ammo_{caliberId}_gold";
    }

    private static ItemSelection BuildAmmoSpec(string caliberId, AmmoTier tier)
    {
        AmmoCaliberDef cal = CaliberById.TryGetValue(caliberId, out var found) ? found : AmmoCalibers[4];
        if (cal.SingleStandardTier)
        {
            return new ItemSelection(
                Id: GetAmmoItemId(cal.Id, AmmoTier.Standard),
                Name: $"{cal.DisplayName} Mag",
                DisplayName: $"{cal.DisplayName} (100%)",
                Model: GoldAmmoModel,
                Quality: 5,
                Section: "ammo",
                GridW: 1,
                GridH: 1,
                Value: cal.PricePerRound,
                WeightKg: 0.02f,
                CategoryTag: "AMMO",
                IconClass: GoldAmmoIcon);
        }

        bool isGold = tier == AmmoTier.Gold;
        string tierTag = isGold ? "Gold" : "Purple";
        return new ItemSelection(
            Id: GetAmmoItemId(cal.Id, tier),
            Name: $"{cal.DisplayName} {tierTag}",
            DisplayName: $"{cal.DisplayName} {tierTag}",
            Model: isGold ? GoldAmmoModel : PurpleAmmoModel,
            Quality: isGold ? 5 : 4,
            Section: "ammo",
            GridW: 1,
            GridH: 1,
            Value: cal.PricePerRound,
            WeightKg: 0.015f,
            CategoryTag: "AMMO",
            IconClass: isGold ? GoldAmmoIcon : PurpleAmmoIcon);
    }

    private static bool TryParseAmmoItemId(string id, out string caliberId, out AmmoTier tier)
    {
        caliberId = "";
        tier = AmmoTier.Gold;
        if (string.IsNullOrEmpty(id) || !id.StartsWith("ammo_", StringComparison.OrdinalIgnoreCase))
            return false;
        string rest = id.Substring(5);
        if (rest.EndsWith("_purple", StringComparison.OrdinalIgnoreCase))
        {
            caliberId = rest[..^7];
            tier = AmmoTier.Purple;
            return CaliberById.ContainsKey(caliberId);
        }
        if (rest.EndsWith("_gold", StringComparison.OrdinalIgnoreCase))
        {
            caliberId = rest[..^5];
            tier = AmmoTier.Gold;
            return CaliberById.ContainsKey(caliberId);
        }
        if (rest.EndsWith("_std", StringComparison.OrdinalIgnoreCase))
        {
            caliberId = rest[..^4];
            tier = AmmoTier.Standard;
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
        AmmoTier defaultTier = cal.SingleStandardTier ? AmmoTier.Standard : (initialTier ?? AmmoTier.Gold);
        if (!weaponAmmoStates.TryGetValue(raw, out WeaponAmmoState? st) || !string.Equals(st.CaliberId, cal.Id, StringComparison.OrdinalIgnoreCase))
        {
            st = new WeaponAmmoState
            {
                CaliberId = cal.Id,
                LoadedTier = defaultTier,
                SelectedReserveTier = defaultTier,
                LastSyncedReserve = Math.Max(0, w.ReserveAmmo[0]),
            };
            weaponAmmoStates[raw] = st;
        }
        else if (initialTier.HasValue)
        {
            AmmoTier applied = cal.SingleStandardTier ? AmmoTier.Standard : initialTier.Value;
            st.LoadedTier = applied;
            st.SelectedReserveTier = applied;
        }
        return st;
    }

    /// <summary>
    /// Syncs every carried firearm's CS2 ReserveAmmo[0] (in ROUNDS) directly to the player's
    /// carried ammo pool (Pockets + Tactical Belt + Backpack; Safe Box excluded) for its caliber.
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

            AmmoTier activeTier = cal.SingleStandardTier ? AmmoTier.Standard : st.SelectedReserveTier;
            int avail = inv.CountCarriedAmmo(GetAmmoItemId(cal.Id, activeTier));

            // If selected tier has 0 rounds left, seamlessly fall back to the other tier if available
            if (!cal.SingleStandardTier && avail <= 0)
            {
                AmmoTier altTier = activeTier == AmmoTier.Gold ? AmmoTier.Purple : AmmoTier.Gold;
                int altAvail = inv.CountCarriedAmmo(GetAmmoItemId(cal.Id, altTier));
                if (altAvail > 0)
                {
                    st.SelectedReserveTier = altTier;
                    activeTier = altTier;
                    avail = altAvail;
                }
            }

            int clamped = Math.Clamp(avail, 0, 999);
            if (w.ReserveAmmo[0] != clamped)
            {
                w.ReserveAmmo[0] = clamped;
                Utilities.SetStateChanged(w, "CBasePlayerWeapon", "m_pReserveAmmo");
            }
            st.LastSyncedReserve = clamped;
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

                int liveReserve = Math.Max(0, w.ReserveAmmo[0]);
                if (liveReserve < st.LastSyncedReserve)
                {
                    int consumed = st.LastSyncedReserve - liveReserve;
                    AmmoTier tierUsed = cal.SingleStandardTier ? AmmoTier.Standard : st.SelectedReserveTier;
                    int deducted = inv.TryConsumeAmmo(GetAmmoItemId(cal.Id, tierUsed), consumed);
                    st.LoadedTier = tierUsed;
                    anyChanged = true;
                    Log($"AMMO_RELOAD steam={player.SteamID} gun={def.Id} cal={cal.Id} tier={tierUsed} used={consumed} deducted={deducted}");
                }
                else if (liveReserve != st.LastSyncedReserve)
                {
                    // Enforce inventory authority (e.g., picked up a ground gun with default CS2 reserve)
                    anyChanged = true;
                }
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

    private float GetActiveBulletDamageMultiplier(CCSPlayerController attacker)
    {
        if (!attacker.IsValid || !attacker.PawnIsAlive) return 1.0f;
        CBasePlayerWeapon? active = attacker.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
        if (active == null || !active.IsValid) return 1.0f;

        ArmoryItemDef? def = ResolveArmoryWeaponDef(active);
        if (def == null) return 1.0f;

        // AWP (.338 Lapua) ALWAYS deals normal 100% CS2 AWP damage!
        if (string.Equals(def.Id, "awp", StringComparison.OrdinalIgnoreCase))
            return 1.0f;

        AmmoCaliberDef? cal = GetCaliberForDef(def);
        if (cal == null || cal.SingleStandardTier) return 1.0f;

        if (weaponAmmoStates.TryGetValue(active.EntityHandle.Raw, out WeaponAmmoState? st))
        {
            return st.LoadedTier switch
            {
                AmmoTier.Purple => 0.90f,
                AmmoTier.Gold => 1.10f,
                _ => 1.00f,
            };
        }
        return 1.0f;
    }

    // -------------------------------------------------------------------------
    // HOLD [R] CROSSHAIR RADIAL AMMO WHEEL (DESIGN A — NO BOTTOM BAR)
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
            AmmoWheelSession sess = new()
            {
                Player = player,
                PlayerRaw = player.EntityHandle.Raw,
                WeaponRaw = activeWeapon.EntityHandle.Raw,
                WeaponName = def.Name,
                CaliberId = cal.Id,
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
            : (cal.SingleStandardTier ? AmmoTier.Standard : AmmoTier.Gold);

        SetText("aw_caliber", $"{cal.DisplayName.ToUpperInvariant()}  //  {sess.WeaponName.ToUpperInvariant()}");

        if (cal.SingleStandardTier)
        {
            int awpCnt = inv.CountCarriedAmmo(GetAmmoItemId(cal.Id, AmmoTier.Standard));
            SetCls(AmmoWheelRootId, "AwpMode", true);
            SetCls(AmmoWheelRootId, "TierPurple", false);
            SetCls(AmmoWheelRootId, "TierGold", true);
            SetText("aw_a_cnt", awpCnt.ToString());
        }
        else
        {
            int pCnt = inv.CountCarriedAmmo(GetAmmoItemId(cal.Id, AmmoTier.Purple));
            int gCnt = inv.CountCarriedAmmo(GetAmmoItemId(cal.Id, AmmoTier.Gold));
            bool isPurple = loadedTier == AmmoTier.Purple;

            SetCls(AmmoWheelRootId, "AwpMode", false);
            SetCls(AmmoWheelRootId, "TierPurple", isPurple);
            SetCls(AmmoWheelRootId, "TierGold", !isPurple);
            SetCls("aw_purple", "Empty", pCnt <= 0);
            SetCls("aw_gold", "Empty", gCnt <= 0);

            SetText("aw_p_lbl", isPurple ? "PURPLE ●" : "PURPLE");
            SetText("aw_p_cnt", pCnt.ToString());
            SetText("aw_g_lbl", !isPurple ? "GOLD ●" : "GOLD");
            SetText("aw_g_cnt", gCnt.ToString());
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
            // Safety close if player died or switched away from firearm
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
            "aw_purple" => AmmoTier.Purple,
            "aw_gold" => AmmoTier.Gold,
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
        int targetAvail = inv.CountCarriedAmmo(targetAmmoId);
        string tierLabel = targetTier == AmmoTier.Gold ? "\x10GOLD (110% DMG)\x01" : "\x0EPURPLE (90% DMG)\x01";

        if (targetAvail <= 0)
        {
            player.PrintToChat($"\x02[Ammo]\x01 No {tierLabel} {cal.DisplayName} rounds in your inventory.");
            return;
        }

        if (st.LoadedTier == targetTier)
        {
            st.SelectedReserveTier = targetTier;
            SyncPlayerAmmo(player);
            player.PrintToChat($"\x04[Ammo]\x01 {def.Name} already loaded with {tierLabel}.");
            return;
        }

        // Return remaining bullets in the current magazine back into inventory of the OLD tier
        int oldClip = Math.Max(0, w.Clip1);
        if (oldClip > 0)
        {
            ItemSelection oldSpec = BuildAmmoSpec(cal.Id, st.LoadedTier);
            inv.TryAddAmmo(oldSpec, oldClip);
        }

        // Switch weapon to the new tier, load new mag cleanly & sync reserve rounds
        int maxClip = Math.Max(1, (w.VData != null && w.VData.MaxClip1 > 0) ? w.VData.MaxClip1 : Math.Max(1, def.MagSize));
        int toLoad = Math.Min(maxClip, targetAvail);
        inv.TryConsumeAmmo(targetAmmoId, toLoad);

        st.LoadedTier = targetTier;
        st.SelectedReserveTier = targetTier;

        // Empty clip briefly -> reload into target tier (set Clip1=0 if player wants reload anim, OR direct mag load?
        // Setting Clip1 = toLoad directly guarantees zero stuck-empty state AND instant tactile switch!)
        w.Clip1 = toLoad;
        Utilities.SetStateChanged(w, "CBasePlayerWeapon", "m_iClip1");
        SyncPlayerAmmo(player);

        player.PrintToChat($"\x04[Ammo]\x01 Loaded {def.Name} with {tierLabel} ({toLoad}/{maxClip}, {inv.CountCarriedAmmo(targetAmmoId)} reserve).");
        Log($"AMMO_SWITCH steam={player.SteamID} gun={def.Id} cal={cal.Id} -> {targetTier} loaded={toLoad} returnedOld={oldClip}");
    }

    // -------------------------------------------------------------------------
    // BACKPACK GUNS (STOW HELD GUN -> 6x9 BAG, EQUIP FROM BAG, DROP AS CS2 GUN)
    // -------------------------------------------------------------------------

    private static ItemSelection BuildStashedGunSpec(ArmoryItemDef def, int clip1, AmmoTier tier)
    {
        AmmoCaliberDef? cal = GetCaliberForDef(def);
        int loadedVal = cal != null ? Math.Max(0, clip1) * cal.PricePerRound : 0;
        string tierShort = cal == null ? "" : (cal.SingleStandardTier ? "100%" : (tier == AmmoTier.Gold ? "GOLD" : "PURP"));
        int q = def.Price >= 5000 ? 5 : def.Price >= 2500 ? 4 : def.Price >= 1000 ? 3 : 2;
        return new ItemSelection(
            Id: "gun_" + def.Id,
            Name: def.Name,
            DisplayName: clip1 > 0 && !string.IsNullOrEmpty(tierShort) ? $"{def.Name} ({clip1} {tierShort})" : def.Name,
            Model: GoldAmmoModel,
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
            : (GetCaliberForDef(def)?.SingleStandardTier == true ? AmmoTier.Standard : AmmoTier.Gold);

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

        // Check if player already holds max guns of this category (2 primaries or 1 pistol)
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
            // Drop the oldest/active gun in that category safely to the ground so swap always works cleanly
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

    private static (ItemSelection Spec, int Qty) RollRandomAmmoLoot(Random rng)
    {
        AmmoCaliberDef cal = AmmoCalibers[rng.Next(AmmoCalibers.Length)];
        AmmoTier tier = cal.SingleStandardTier
            ? AmmoTier.Standard
            : (rng.NextDouble() < 0.42 ? AmmoTier.Gold : AmmoTier.Purple);
        int qty = cal.MaxStack <= 30 ? rng.Next(8, 21) : rng.Next(20, 61);
        return (BuildAmmoSpec(cal.Id, tier), qty);
    }

    private void CmdGiveAmmo(CCSPlayerController? player, CommandInfo cmd)
    {
        if (player == null || !player.IsValid || player.IsBot || !player.PawnIsAlive)
        {
            cmd.ReplyToCommand("Alive human player required.");
            return;
        }
        string calArg = cmd.ArgCount >= 2 ? cmd.GetArg(1).Trim().ToLowerInvariant() : "556x45";
        if (!CaliberById.TryGetValue(calArg, out AmmoCaliberDef? cal))
        {
            // Also allow passing active weapon's caliber automatically via !ammo [purple|gold] [qty]
            CBasePlayerWeapon? active = player.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
            ArmoryItemDef? activeDef = active != null && active.IsValid ? ResolveArmoryWeaponDef(active) : null;
            cal = GetCaliberForDef(activeDef) ?? AmmoCalibers[4];
        }
        string tierArg = cmd.ArgCount >= 3 ? cmd.GetArg(2).Trim().ToLowerInvariant() : "gold";
        AmmoTier tier = cal.SingleStandardTier
            ? AmmoTier.Standard
            : (tierArg.StartsWith("p") ? AmmoTier.Purple : AmmoTier.Gold);
        int qty = (cmd.ArgCount >= 4 && int.TryParse(cmd.GetArg(3), out int parsed) && parsed > 0)
            ? Math.Min(parsed, 240)
            : cal.MaxStack;

        PlayerBlockInventory inv = GetInventory(player);
        int added = inv.TryAddAmmo(BuildAmmoSpec(cal.Id, tier), qty);
        SyncPlayerAmmo(player);
        player.PrintToChat($"\x04[Ammo]\x01 Added {added}x {cal.DisplayName} {(cal.SingleStandardTier ? "100%" : tier.ToString())} to inventory.");
    }
}
