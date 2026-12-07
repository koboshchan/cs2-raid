using System.Drawing;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;
using CssTimer = CounterStrikeSharp.API.Modules.Timers.Timer;

namespace DeltaOps;

public sealed class DeltaOpsPlugin : BasePlugin, IPluginConfig<DeltaOpsConfig>
{
    private const float UnitsPerMeter = 39.3701f;

    private enum OperatorId
    {
        DWolf = 1,
        Stinger = 2,
        Luna = 3,
        Vyron = 4
    }

    private sealed record OperatorDefinition(
        OperatorId Id,
        string Name,
        string Role,
        string AbilityName,
        string AbilityDescription,
        string PassiveDescription,
        float BaseSpeed = 1.0f);

    private sealed class PlayerState
    {
        public OperatorId? Operator { get; set; }
        public long AbilityCooldownUntilMs { get; set; }
        public long LastAbilityTriggerMs { get; set; }

        // D-Wolf Exoskeleton active window
        public bool DWolfActive { get; set; }
        public long DWolfActiveUntilMs { get; set; }

        // Stinger Permanent Zeus (0..100%, 20% per use, recharges +20% every 30s)
        public int StingerZeusCharge { get; set; } = 100;
        public long StingerZeusNextRechargeMs { get; set; }
        public long StingerZeusCooldownUntilMs { get; set; }

        // Tactical grenade / smoke refresh timers (epoch ms of next +1 grant)
        public long NextHeRefreshMs { get; set; }
        public long NextSmokeRefreshMs { get; set; }

        // Edge-detection for Stinger Zeus attack/attack2
        public bool PrevAttackHeld { get; set; }
        public bool PrevAttack2Held { get; set; }
    }

    private readonly List<OperatorDefinition> _operators =
    [
        new(
            OperatorId.DWolf,
            "D-Wolf",
            "Assault",
            "Motorized Exoskeleton",
            "+35% speed for 20s; kills during active duration restore +50 HP and extend duration by +5s. Carries 2 HE + 2 Smokes that recharge.",
            "Kills during Exoskeleton restore +50 HP and add +5s duration."),
        new(
            OperatorId.Stinger,
            "Stinger",
            "Support",
            "Hive-Tech Smoke Screen",
            "Deploys an 8-segment smoke wall along your aim line. Carries 1 recharging Smoke and a permanent non-droppable Hive-Tech Zeus.",
            "Hive-Tech Zeus (20% per use, recharges every 30s): Right-click heals self +60 HP, left-click heals teammate +60 HP or deals 45% HP ignoring armor to enemies."),
        new(
            OperatorId.Luna,
            "Luna",
            "Recon",
            "Detection Arrow",
            "Highlights all enemies within a 46m horizontal cylinder for 5s. Carries 2 recharging HE grenades.",
            "Any damage dealt to an enemy highlights them for 2.5s."),
        new(
            OperatorId.Vyron,
            "Vyron",
            "Assault",
            "Dynamic Propulsion",
            "High-speed forward jet dash. Carries 2 recharging HE grenades.",
            "Takes only 20% fall damage and gains +6% permanent movement speed.",
            BaseSpeed: 1.06f)
    ];

    private sealed class ActiveGlowEntry
    {
        public required ulong TargetSteamId;
        public required CDynamicProp Relay;
        public required CDynamicProp Glow;
        public required HashSet<ulong> ViewerSteamIds;
    }

    private readonly Dictionary<string, PlayerState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CssTimer> _outlineTimers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActiveGlowEntry> _activeGlows = new(StringComparer.Ordinal);
    private CssTimer? _maintenanceTimer;

    // Verified Linux CS2 server signature for CSmokeGrenadeProjectile::Create(origin, angles, velocity, angImpulse, owner, itemDefIndex=45, teamNum)
    private const string SmokeCreateLinuxSig = "55 4C 89 C1 48 89 E5 41 57 41 56";
    private MemoryFunctionWithReturn<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int, int, IntPtr>? _smokeCreateFunc;
    private bool _smokeCreateInitAttempted;

    public DeltaOpsConfig Config { get; set; } = new();

    private const string OperatorHudResource = "panorama/layout/custom_game/raid_operator_select.vxml_c";
    private const string OperatorRootId = "OpSelRoot";
    private CCSCustomHudLayout? _opHud;
    private readonly Dictionary<int, int> _opUiSelected = new(); // slot -> 1..4
    private readonly HashSet<int> _opLockedSlots = new();

    public override string ModuleName => "Delta Ops";
    public override string ModuleVersion => "2.2.6-bonemerge-highlights";

    private static readonly PluginCapability<Action<int, int>> CapOpenOpUi = new("deltaops:open_ui");
    private static readonly PluginCapability<Action<int>> CapCloseOpUi = new("deltaops:close_ui");
    private static readonly PluginCapability<Action<int, int>> CapSetOpCountdown = new("deltaops:set_countdown");
    private static readonly PluginCapability<Func<ulong, bool>> CapHasConfirmed = new("deltaops:has_confirmed");
    private static readonly PluginCapability<Action> CapResetConfirmed = new("deltaops:reset_confirmed");
    private static readonly PluginCapability<Action<int>> CapApplyOrDefault = new("deltaops:apply_or_default");
    private static readonly PluginCapability<Func<ulong, ulong, bool>> CapRaidIsTeammate = new("raid:is_teammate");
    private readonly HashSet<ulong> _confirmedThisRaid = new();
    public override string ModuleAuthor => "Local server";
    public override string ModuleDescription =>
        "Delta Force 4-operator abilities (D-Wolf, Stinger, Luna, Vyron) using official SOL cooldowns, Middle-Mouse trigger, silent chat, no startup alert.";

    public void OnConfigParsed(DeltaOpsConfig config)
    {
        config.DWolfCooldownSeconds = Math.Clamp(config.DWolfCooldownSeconds, 1f, 300f);
        config.DWolfDurationSeconds = Math.Clamp(config.DWolfDurationSeconds, 1f, 60f);
        config.DWolfKillExtendSeconds = Math.Clamp(config.DWolfKillExtendSeconds, 0f, 30f);
        config.DWolfKillHeal = Math.Clamp(config.DWolfKillHeal, 0, 200);
        config.DWolfSpeedMultiplier = Math.Clamp(config.DWolfSpeedMultiplier, 1.0f, 2.0f);
        config.DWolfHeMax = Math.Clamp(config.DWolfHeMax, 0, 4);
        config.DWolfHeRefreshSeconds = Math.Clamp(config.DWolfHeRefreshSeconds, 5f, 300f);
        config.DWolfSmokeMax = Math.Clamp(config.DWolfSmokeMax, 0, 4);
        config.DWolfSmokeRefreshSeconds = Math.Clamp(config.DWolfSmokeRefreshSeconds, 5f, 300f);

        config.StingerSmokeLineCooldownSeconds = Math.Clamp(config.StingerSmokeLineCooldownSeconds, 1f, 300f);
        config.StingerLongSmokeClouds = Math.Clamp(config.StingerLongSmokeClouds, 1, 12);
        config.StingerLongSmokeSpacing = Math.Clamp(config.StingerLongSmokeSpacing, 80f, 320f);
        config.StingerLongSmokeStartDistance = Math.Clamp(config.StingerLongSmokeStartDistance, 0f, 400f);
        config.StingerLongSmokeRange = Math.Clamp(config.StingerLongSmokeRange, 300f, 2400f);
        config.StingerHealAmount = Math.Clamp(config.StingerHealAmount, 1, 200);
        config.StingerEnemyDamagePercent = Math.Clamp(config.StingerEnemyDamagePercent, 0.05f, 0.95f);
        config.StingerZeusCostPercent = Math.Clamp(config.StingerZeusCostPercent, 5, 100);
        config.StingerZeusRechargeSecondsPerUse = Math.Clamp(config.StingerZeusRechargeSecondsPerUse, 1f, 180f);
        config.StingerZeusRange = Math.Clamp(config.StingerZeusRange, 150f, 3000f);
        config.StingerSmokeMax = Math.Clamp(config.StingerSmokeMax, 0, 4);
        config.StingerSmokeRefreshSeconds = Math.Clamp(config.StingerSmokeRefreshSeconds, 5f, 300f);

        config.LunaCooldownSeconds = Math.Clamp(config.LunaCooldownSeconds, 1f, 300f);
        config.LunaCylinderRadiusMeters = Math.Clamp(config.LunaCylinderRadiusMeters, 5f, 200f);
        config.LunaAbilityHighlightSeconds = Math.Clamp(config.LunaAbilityHighlightSeconds, 0.5f, 30f);
        config.LunaPassiveHighlightSeconds = Math.Clamp(config.LunaPassiveHighlightSeconds, 0.5f, 15f);
        config.LunaHeMax = Math.Clamp(config.LunaHeMax, 0, 4);
        config.LunaHeRefreshSeconds = Math.Clamp(config.LunaHeRefreshSeconds, 5f, 300f);

        config.VyronCooldownSeconds = Math.Clamp(config.VyronCooldownSeconds, 1f, 300f);
        config.VyronDashHorizontal = Math.Clamp(config.VyronDashHorizontal, 200f, 1600f);
        config.VyronDashVertical = Math.Clamp(config.VyronDashVertical, 0f, 800f);
        config.VyronBaseSpeed = Math.Clamp(config.VyronBaseSpeed, 1.0f, 1.5f);
        config.VyronFallDamageMultiplier = Math.Clamp(config.VyronFallDamageMultiplier, 0.0f, 1.0f);
        config.VyronHeMax = Math.Clamp(config.VyronHeMax, 0, 4);
        config.VyronHeRefreshSeconds = Math.Clamp(config.VyronHeRefreshSeconds, 5f, 300f);

        Config = config;
    }

    public override void Load(bool hotReload)
    {
        RegisterEventHandler<EventPlayerSpawn>(OnPlayerSpawn);
        RegisterEventHandler<EventRoundStart>(OnRoundStart);
        RegisterEventHandler<EventRoundEnd>(OnRoundEnd);
        RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
        RegisterEventHandler<EventPlayerHurt>(OnPlayerHurt);
        RegisterEventHandler<EventGrenadeThrown>(OnGrenadeThrown);
        RegisterEventHandler<EventGameEnd>(OnMatchEnded);
        RegisterEventHandler<EventCsWinPanelMatch>(OnMatchEnded);
        RegisterEventHandler<EventCsMatchEndRestart>(OnMatchEnded);

        RegisterListener<Listeners.OnServerPrecacheResources>(manifest =>
        {
            try { manifest.AddResource("panorama/layout/custom_game/raid_operator_select.vxml"); } catch { }
        });
        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        RegisterListener<Listeners.OnMapEnd>(OnMapEnd);
        RegisterListener<Listeners.OnClientDisconnect>(OnClientDisconnect);
        RegisterListener<Listeners.OnTick>(OnTick);
        RegisterListener<Listeners.CheckTransmit>(OnDeltaOpsCheckTransmit);
        RegisterListener<Listeners.OnCustomHudClicked>(OnOperatorHudClicked);
        RegisterListener<Listeners.OnEntityTakeDamagePre>(OnDeltaOpsTakeDamagePre);

        AddCommandListener("cancelselect", (player, _) =>
        {
            if (player != null && player.IsValid && _opUiSelected.ContainsKey(player.Slot))
            {
                if (_opLockedSlots.Contains(player.Slot))
                {
                    return HookResult.Continue;
                }
                CloseOperatorUi(player, force: true);
                return HookResult.Handled;
            }
            return HookResult.Continue;
        });

        // Single active ability per operator -> Middle Mouse (player_ping) trigger!
        AddCommandListener("player_ping", OnPingAbilityCommand, HookMode.Pre);
        // Prevent Stinger from dropping/throwing their permanent Hive-Tech Zeus
        AddCommandListener("drop", OnDropCommand, HookMode.Pre);

        ApplyGrenadeLimitCvars();

        Capabilities.RegisterPluginCapability(CapOpenOpUi, () => (slot, seconds) =>
        {
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p != null && IsHumanController(p)) OpenOperatorUi(p, seconds, locked: true);
        });
        Capabilities.RegisterPluginCapability(CapCloseOpUi, () => slot => CloseOperatorUiForSlot(slot, force: true));
        Capabilities.RegisterPluginCapability(CapSetOpCountdown, () => (slot, seconds) =>
        {
            if (_opHud == null || !_opHud.IsValid || !_opUiSelected.ContainsKey(slot)) return;
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p != null && p.IsValid)
            {
                try { NativeAPI.SetDialogVariableStringForPlayer(_opHud.Handle, p.Handle, OperatorRootId, "op_cd", Math.Max(0, seconds).ToString()); } catch { }
            }
        });
        Capabilities.RegisterPluginCapability(CapHasConfirmed, () => steamId => _confirmedThisRaid.Contains(steamId));
        Capabilities.RegisterPluginCapability(CapResetConfirmed, () => () => _confirmedThisRaid.Clear());
        Capabilities.RegisterPluginCapability(CapApplyOrDefault, () => slot =>
        {
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p == null || !IsHumanController(p)) return;
            CloseOperatorUi(p, force: true);
            var st = GetOrCreateState(GetPlayerKey(p));
            if (!st.Operator.HasValue)
            {
                st.Operator = OperatorId.DWolf;
            }
            _confirmedThisRaid.Add(p.SteamID);
            if (p.PawnIsAlive)
            {
                ResetPlayerTimersForSpawn(st);
                ApplyOperatorLoadoutAndPassive(p, st, st.Operator.Value);
            }
        });

        _maintenanceTimer?.Kill();
        _maintenanceTimer = AddTimer(0.25f, OnMaintenanceTick, TimerFlags.REPEAT);

        Logger.LogInformation(
            "DeltaOps v{Version} loaded (4 operators: D-Wolf, Stinger, Luna, Vyron; official DF SOL cooldowns).",
            ModuleVersion);
    }

    public override void Unload(bool hotReload)
    {
        _maintenanceTimer?.Kill();
        _maintenanceTimer = null;
        CloseAllOperatorUis(destroyHud: true);
        ResetAllPlayersAndState();
    }

    private static void ApplyGrenadeLimitCvars()
    {
        // Allow 2 HE / 2 Smokes per player (D-Wolf 2 HE + 2 Smoke, Luna 2 HE, Vyron 2 HE, Stinger 1 Smoke)
        Server.ExecuteCommand("ammo_grenade_limit_default 2; ammo_grenade_limit_total 6;");
    }

    // ==================== LIFECYCLE & EVENTS ====================

    private void OnMapStart(string mapName)
    {
        CloseAllOperatorUis(destroyHud: true);
        ResetAllPlayersAndState();
        ApplyGrenadeLimitCvars();

        Capabilities.RegisterPluginCapability(CapOpenOpUi, () => (slot, seconds) =>
        {
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p != null && IsHumanController(p)) OpenOperatorUi(p, seconds, locked: true);
        });
        Capabilities.RegisterPluginCapability(CapCloseOpUi, () => slot => CloseOperatorUiForSlot(slot, force: true));
        Capabilities.RegisterPluginCapability(CapSetOpCountdown, () => (slot, seconds) =>
        {
            if (_opHud == null || !_opHud.IsValid || !_opUiSelected.ContainsKey(slot)) return;
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p != null && p.IsValid)
            {
                try { NativeAPI.SetDialogVariableStringForPlayer(_opHud.Handle, p.Handle, OperatorRootId, "op_cd", Math.Max(0, seconds).ToString()); } catch { }
            }
        });
        Capabilities.RegisterPluginCapability(CapHasConfirmed, () => steamId => _confirmedThisRaid.Contains(steamId));
        Capabilities.RegisterPluginCapability(CapResetConfirmed, () => () => _confirmedThisRaid.Clear());
        Capabilities.RegisterPluginCapability(CapApplyOrDefault, () => slot =>
        {
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p == null || !IsHumanController(p)) return;
            CloseOperatorUi(p, force: true);
            var st = GetOrCreateState(GetPlayerKey(p));
            if (!st.Operator.HasValue)
            {
                st.Operator = OperatorId.DWolf;
            }
            _confirmedThisRaid.Add(p.SteamID);
            if (p.PawnIsAlive)
            {
                ResetPlayerTimersForSpawn(st);
                ApplyOperatorLoadoutAndPassive(p, st, st.Operator.Value);
            }
        });
        AddTimer(1.5f, () =>
        {
            try
            {
                var h = EnsureOperatorHud();
                Logger.LogInformation("DeltaOps OP_PRESPAWN idx={Idx} map={Map}", h.Index, Server.MapName);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("DeltaOps OP_PRESPAWN ERR: {Msg}", ex.Message);
            }
        });
    }

    private void OnMapEnd()
    {
        CloseAllOperatorUis(destroyHud: true);
        ResetAllPlayersAndState();
    }

    private void OnClientDisconnect(int slot)
    {
        CloseOperatorUiForSlot(slot, force: true);
        var player = Utilities.GetPlayerFromSlot(slot);
        if (player == null || !IsHumanController(player)) return;
        ClearOutline(GetPlayerKey(player));
    }

    private HookResult OnMatchEnded(EventGameEnd @event, GameEventInfo info)
    {
        ResetAllPlayersAndState();
        return HookResult.Continue;
    }

    private HookResult OnMatchEnded(EventCsWinPanelMatch @event, GameEventInfo info)
    {
        ResetAllPlayersAndState();
        return HookResult.Continue;
    }

    private HookResult OnMatchEnded(EventCsMatchEndRestart @event, GameEventInfo info)
    {
        ResetAllPlayersAndState();
        return HookResult.Continue;
    }

    private HookResult OnRoundStart(EventRoundStart @event, GameEventInfo info)
    {
        ApplyGrenadeLimitCvars();

        Capabilities.RegisterPluginCapability(CapOpenOpUi, () => (slot, seconds) =>
        {
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p != null && IsHumanController(p)) OpenOperatorUi(p, seconds, locked: true);
        });
        Capabilities.RegisterPluginCapability(CapCloseOpUi, () => slot => CloseOperatorUiForSlot(slot, force: true));
        Capabilities.RegisterPluginCapability(CapSetOpCountdown, () => (slot, seconds) =>
        {
            if (_opHud == null || !_opHud.IsValid || !_opUiSelected.ContainsKey(slot)) return;
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p != null && p.IsValid)
            {
                try { NativeAPI.SetDialogVariableStringForPlayer(_opHud.Handle, p.Handle, OperatorRootId, "op_cd", Math.Max(0, seconds).ToString()); } catch { }
            }
        });
        Capabilities.RegisterPluginCapability(CapHasConfirmed, () => steamId => _confirmedThisRaid.Contains(steamId));
        Capabilities.RegisterPluginCapability(CapResetConfirmed, () => () => _confirmedThisRaid.Clear());
        Capabilities.RegisterPluginCapability(CapApplyOrDefault, () => slot =>
        {
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p == null || !IsHumanController(p)) return;
            CloseOperatorUi(p, force: true);
            var st = GetOrCreateState(GetPlayerKey(p));
            if (!st.Operator.HasValue)
            {
                st.Operator = OperatorId.DWolf;
            }
            _confirmedThisRaid.Add(p.SteamID);
            if (p.PawnIsAlive)
            {
                ResetPlayerTimersForSpawn(st);
                ApplyOperatorLoadoutAndPassive(p, st, st.Operator.Value);
            }
        });
        ClearAllOutlines();

        foreach (var player in Utilities.GetPlayers().ToList())
        {
            if (!IsHumanInMatch(player)) continue;
            var state = GetOrCreateState(GetPlayerKey(player));
            ResetPlayerTimersForSpawn(state);
            if (state.Operator.HasValue)
            {
                ApplyOperatorLoadoutAndPassive(player, state, state.Operator.Value);
            }
        }

        return HookResult.Continue;
    }

    private HookResult OnRoundEnd(EventRoundEnd @event, GameEventInfo info)
    {
        ClearAllOutlines();
        return HookResult.Continue;
    }

    private HookResult OnPlayerSpawn(EventPlayerSpawn @event, GameEventInfo info)
    {
        var player = @event.Userid;
        if (player == null || !IsHumanController(player)) return HookResult.Continue;

        var key = GetPlayerKey(player);
        Server.NextFrame(() =>
        {
            var current = FindPlayerByKey(key);
            if (current == null || !current.PawnIsAlive) return;

            var state = GetOrCreateState(key);
            // No startup operator selection popup — GUI handles operator selection!
            if (state.Operator.HasValue)
            {
                ResetPlayerTimersForSpawn(state);
                ApplyOperatorLoadoutAndPassive(current, state, state.Operator.Value);
            }
        });

        return HookResult.Continue;
    }

    private HookResult OnPlayerDeath(EventPlayerDeath @event, GameEventInfo info)
    {
        var victim = @event.Userid;
        var attacker = @event.Attacker;

        if (IsCombatController(victim))
        {
            var vKey = GetPlayerKey(victim!);
            ClearOutline(vKey);
            if (_states.TryGetValue(vKey, out var vState))
            {
                vState.DWolfActive = false;
                vState.DWolfActiveUntilMs = 0;
            }
        }

        // D-Wolf: kill during active 20s Exoskeleton -> +50 HP and +5s duration!
        if (IsHumanController(attacker) && IsCombatController(victim) && IsEnemy(attacker!, victim!))
        {
            var aState = GetExistingState(attacker!);
            if (aState?.Operator == OperatorId.DWolf && aState.DWolfActive)
            {
                var now = Environment.TickCount64;
                if (now < aState.DWolfActiveUntilMs)
                {
                    var healed = HealPlayer(attacker!, Config.DWolfKillHeal);
                    aState.DWolfActiveUntilMs += (long)(Config.DWolfKillExtendSeconds * 1000f);
                    var rem = Math.Max(0, (int)Math.Ceiling((aState.DWolfActiveUntilMs - now) / 1000.0));
                    attacker!.PrintToCenter($"Exoskeleton Kill: +{healed} HP | +{Config.DWolfKillExtendSeconds:0.#}s ({rem}s left)");
                }
            }
        }

        return HookResult.Continue;
    }

    private HookResult OnDeltaOpsTakeDamagePre(CEntityInstance victimEnt, CTakeDamageInfo dmgInfo)
    {
        try
        {
            if (!victimEnt.IsValid || !string.Equals(victimEnt.DesignerName, "player", StringComparison.Ordinal))
                return HookResult.Continue;

            // Vyron passive: ONLY reduce true fall damage (DMG_FALL) — NEVER water trigger_hurt, self-grenades, or lethal map triggers!
            if ((dmgInfo.BitsDamageType & DamageTypes_t.DMG_FALL) == 0)
                return HookResult.Continue;

            if (dmgInfo.Damage >= 9000f)
                return HookResult.Continue;

            var inflictor = dmgInfo.Inflictor.Value;
            if (inflictor != null && inflictor.IsValid &&
                string.Equals(inflictor.DesignerName, "trigger_hurt", StringComparison.OrdinalIgnoreCase))
            {
                return HookResult.Continue;
            }

            var atkEnt = dmgInfo.Attacker.Value;
            if (atkEnt != null && atkEnt.IsValid &&
                string.Equals(atkEnt.DesignerName, "trigger_hurt", StringComparison.OrdinalIgnoreCase))
            {
                return HookResult.Continue;
            }

            var pawn = victimEnt.As<CCSPlayerPawn>();
            var victim = pawn?.OriginalController.Value;
            if (victim == null || !IsHumanController(victim))
                return HookResult.Continue;

            var vState = GetExistingState(victim);
            if (vState?.Operator == OperatorId.Vyron)
            {
                dmgInfo.Damage *= Config.VyronFallDamageMultiplier;
            }
        }
        catch { }
        return HookResult.Continue;
    }

    private HookResult OnPlayerHurt(EventPlayerHurt @event, GameEventInfo info)
    {
        var attacker = @event.Attacker;
        var victim = @event.Userid;

        if (victim == null || !IsCombatController(victim) || @event.DmgHealth <= 0)
        {
            return HookResult.Continue;
        }

        // Luna passive: any damage dealt to an enemy highlights them for 2.5s!
        if (attacker != null && IsHumanController(attacker) && IsEnemy(attacker, victim))
        {
            var aState = GetExistingState(attacker);
            if (aState?.Operator == OperatorId.Luna)
            {
                ShowOutline(victim, Config.LunaPassiveHighlightSeconds, attacker);
            }
        }

        return HookResult.Continue;
    }

    // ==================== PER-TICK & MAINTENANCE ====================

    private void OnTick()
    {
        var now = Environment.TickCount64;
        foreach (var player in Utilities.GetPlayers())
        {
            if (!IsHumanInMatch(player) || !player.PawnIsAlive) continue;
            var state = GetExistingState(player);
            if (state?.Operator == null) continue;

            var pawn = player.PlayerPawn.Value;
            if (pawn == null || !pawn.IsValid) continue;

            // Keep D-Wolf active speed boost locked at 1.35x and Vyron passive at 1.06x
            if (state.Operator == OperatorId.DWolf && state.DWolfActive)
            {
                if (now >= state.DWolfActiveUntilMs)
                {
                    state.DWolfActive = false;
                    state.DWolfActiveUntilMs = 0;
                    SetPlayerSpeed(pawn, 1.0f);
                }
                else if (MathF.Abs(pawn.VelocityModifier - Config.DWolfSpeedMultiplier) > 0.01f)
                {
                    SetPlayerSpeed(pawn, Config.DWolfSpeedMultiplier);
                }
            }
            else if (state.Operator == OperatorId.Vyron)
            {
                if (MathF.Abs(pawn.VelocityModifier - Config.VyronBaseSpeed) > 0.01f)
                {
                    SetPlayerSpeed(pawn, Config.VyronBaseSpeed);
                }
            }
            else if (state.Operator == OperatorId.Stinger)
            {
                TickStingerZeus(player, pawn, state, now);
            }
        }
    }

    private void TickStingerZeus(CCSPlayerController player, CCSPlayerPawn pawn, PlayerState state, long now)
    {
        var activeWeapon = pawn.WeaponServices?.ActiveWeapon.Value;
        var holdingZeus = activeWeapon != null && activeWeapon.IsValid &&
                          string.Equals(activeWeapon.DesignerName, "weapon_taser", StringComparison.OrdinalIgnoreCase);

        var buttons = player.Buttons;
        var attackHeld = (buttons & PlayerButtons.Attack) != 0;
        var attack2Held = (buttons & PlayerButtons.Attack2) != 0;

        if (holdingZeus && activeWeapon != null)
        {
            // Suppress native CS2 1-shot Zeus fire so our custom Hive-Tech Pistol logic handles left/right click cleanly!
            activeWeapon.NextPrimaryAttackTick = Server.TickCount + 64;
            activeWeapon.NextSecondaryAttackTick = Server.TickCount + 64;

            var attackPressed = attackHeld && !state.PrevAttackHeld;
            var attack2Pressed = attack2Held && !state.PrevAttack2Held;

            if (attack2Pressed && now >= state.StingerZeusCooldownUntilMs)
            {
                UseStingerZeusSelfHeal(player, state, now);
            }
            else if (attackPressed && now >= state.StingerZeusCooldownUntilMs)
            {
                UseStingerZeusShot(player, pawn, state, now);
            }
        }

        state.PrevAttackHeld = attackHeld;
        state.PrevAttack2Held = attack2Held;
    }

    private void OnMaintenanceTick()
    {
        var now = Environment.TickCount64;
        foreach (var player in Utilities.GetPlayers().ToList())
        {
            if (!IsHumanInMatch(player) || !player.PawnIsAlive) continue;
            var state = GetExistingState(player);
            if (state?.Operator == null) continue;

            var op = state.Operator.Value;

            // 1. Stinger: keep permanent Zeus in inventory & recharge +20% every 30s
            if (op == OperatorId.Stinger)
            {
                if (!HasWeapon(player, "weapon_taser"))
                {
                    player.GiveNamedItem("weapon_taser");
                }

                if (state.StingerZeusCharge < 100)
                {
                    if (state.StingerZeusNextRechargeMs == 0)
                    {
                        state.StingerZeusNextRechargeMs = now + (long)(Config.StingerZeusRechargeSecondsPerUse * 1000f);
                    }
                    else if (now >= state.StingerZeusNextRechargeMs)
                    {
                        state.StingerZeusCharge = Math.Min(100, state.StingerZeusCharge + Config.StingerZeusCostPercent);
                        state.StingerZeusNextRechargeMs = state.StingerZeusCharge < 100
                            ? now + (long)(Config.StingerZeusRechargeSecondsPerUse * 1000f)
                            : 0;
                    }
                }
                else
                {
                    state.StingerZeusNextRechargeMs = 0;
                }
            }

            // 2. Refreshing HE grenades & Smoke grenades per operator (official DF SOL refresh times)
            var (heMax, heRefresh) = op switch
            {
                OperatorId.DWolf => (Config.DWolfHeMax, Config.DWolfHeRefreshSeconds),
                OperatorId.Luna => (Config.LunaHeMax, Config.LunaHeRefreshSeconds),
                OperatorId.Vyron => (Config.VyronHeMax, Config.VyronHeRefreshSeconds),
                _ => (0, 0f)
            };

            if (heMax > 0)
            {
                var heCount = GetGrenadeCount(player, "weapon_hegrenade");
                if (heCount < heMax)
                {
                    if (state.NextHeRefreshMs == 0)
                    {
                        state.NextHeRefreshMs = now + (long)(heRefresh * 1000f);
                    }
                    else if (now >= state.NextHeRefreshMs)
                    {
                        GiveGrenade(player, "weapon_hegrenade");
                        var after = Math.Max(heCount + 1, GetGrenadeCount(player, "weapon_hegrenade"));
                        state.NextHeRefreshMs = after < heMax ? now + (long)(heRefresh * 1000f) : 0;
                    }
                }
                else
                {
                    state.NextHeRefreshMs = 0;
                }
            }

            var (smokeMax, smokeRefresh) = op switch
            {
                OperatorId.DWolf => (Config.DWolfSmokeMax, Config.DWolfSmokeRefreshSeconds),
                OperatorId.Stinger => (Config.StingerSmokeMax, Config.StingerSmokeRefreshSeconds),
                _ => (0, 0f)
            };

            if (smokeMax > 0)
            {
                var smokeCount = GetGrenadeCount(player, "weapon_smokegrenade");
                if (smokeCount < smokeMax)
                {
                    if (state.NextSmokeRefreshMs == 0)
                    {
                        state.NextSmokeRefreshMs = now + (long)(smokeRefresh * 1000f);
                    }
                    else if (now >= state.NextSmokeRefreshMs)
                    {
                        GiveGrenade(player, "weapon_smokegrenade");
                        var after = Math.Max(smokeCount + 1, GetGrenadeCount(player, "weapon_smokegrenade"));
                        state.NextSmokeRefreshMs = after < smokeMax ? now + (long)(smokeRefresh * 1000f) : 0;
                    }
                }
                else
                {
                    state.NextSmokeRefreshMs = 0;
                }
            }
        }
    }

    // ==================== COMMAND LISTENERS & CONSOLE COMMANDS ====================

    private HookResult OnDropCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player == null || !IsHumanController(player) || !player.PawnIsAlive)
        {
            return HookResult.Continue;
        }

        var state = GetExistingState(player);
        if (state?.Operator != OperatorId.Stinger)
        {
            return HookResult.Continue;
        }

        var active = player.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
        if (active != null && active.IsValid &&
            string.Equals(active.DesignerName, "weapon_taser", StringComparison.OrdinalIgnoreCase))
        {
            // Permanent non-droppable Hive-Tech Zeus
            return HookResult.Handled;
        }

        return HookResult.Continue;
    }

    private HookResult OnPingAbilityCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player == null || !IsHumanController(player) || !player.PawnIsAlive)
        {
            return HookResult.Continue;
        }

        var state = GetExistingState(player);
        if (state?.Operator == null)
        {
            return HookResult.Continue;
        }

        var now = Environment.TickCount64;
        if (now - state.LastAbilityTriggerMs < 350)
        {
            return HookResult.Handled;
        }

        state.LastAbilityTriggerMs = now;
        TryActivateAbility(player, state);
        return HookResult.Handled;
    }

    [ConsoleCommand("css_ability", "Use operator ability")]
    [ConsoleCommand("css_skill", "Use operator ability")]
    [ConsoleCommand("css_v", "Use operator ability")]
    public void OnAbilityCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player == null || !IsHumanController(player) || !player.PawnIsAlive)
        {
            return;
        }

        var state = GetExistingState(player);
        if (state?.Operator == null)
        {
            return;
        }

        TryActivateAbility(player, state);
    }

    [ConsoleCommand("css_op", "Open Operator Select UI or quick-pick (1=D-Wolf, 2=Stinger, 3=Luna, 4=Vyron)")]
    [ConsoleCommand("css_ops", "Open Operator Select UI")]
    [ConsoleCommand("css_switch", "Open Operator Select UI or quick-pick (1-4)")]
    [ConsoleCommand("css_switchop", "Open Operator Select UI or quick-pick (1-4)")]
    public void OnSelectOperatorCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player == null || !IsHumanController(player))
        {
            return;
        }

        if (command.ArgCount < 2)
        {
            if (_opUiSelected.ContainsKey(player.Slot))
            {
                if (_opLockedSlots.Contains(player.Slot))
                {
                    OpenOperatorUi(player, 25, locked: true);
                    return;
                }
                CloseOperatorUi(player, force: true);
            }
            else
            {
                OpenOperatorUi(player);
            }
            return;
        }

        var arg = command.GetArg(1).Trim();
        var def = ResolveOperator(arg);
        if (def == null)
        {
            return;
        }

        if (!_opLockedSlots.Contains(player.Slot))
            CloseOperatorUi(player, force: true);
        SelectOperator(player, def);
        if (_opLockedSlots.Contains(player.Slot) && _opHud != null && _opHud.IsValid)
        {
            _opUiSelected[player.Slot] = (int)def.Id;
            RenderOperatorUi(_opHud, player, (int)def.Id, confirmedLocked: true);
        }
    }

    private CCSCustomHudLayout EnsureOperatorHud()
    {
        if (_opHud != null && _opHud.IsValid) return _opHud;
        var hud = Utilities.CreateEntityByName<CCSCustomHudLayout>("custom_hud_layout")
            ?? throw new InvalidOperationException("Unable to create raid_operator_select custom_hud_layout");
        hud.StrLayout = OperatorHudResource;
        hud.Observable = false;
        hud.DispatchSpawn();
        _opHud = hud;
        return hud;
    }

    private void OpenOperatorUi(CCSPlayerController player, int countdownSeconds = 30, bool locked = false)
    {
        try
        {
            var hud = EnsureOperatorHud();
            var state = GetOrCreateState(GetPlayerKey(player));
            int cur = state.Operator.HasValue ? (int)state.Operator.Value : 1;
            _opUiSelected[player.Slot] = cur;
            if (locked) _opLockedSlots.Add(player.Slot);
            NativeAPI.SetHasClassForPlayer(hud.Handle, player.Handle, OperatorRootId, "show", true);
            NativeAPI.SetInputCaptureEnabled(hud.Handle, player.Handle, true);
            RenderOperatorUi(hud, player, cur, countdownSeconds, confirmedLocked: locked && _confirmedThisRaid.Contains(player.SteamID));
        }
        catch (Exception ex)
        {
            Logger.LogWarning("OP_UI_OPEN ERR: {Msg}", ex.Message);
        }
    }

    private void RenderOperatorUi(CCSCustomHudLayout hud, CCSPlayerController player, int selectedId, int countdownSeconds = 30, bool confirmedLocked = false)
    {
        var def = _operators.FirstOrDefault(o => (int)o.Id == selectedId) ?? _operators[0];
        for (int i = 1; i <= 4; i++)
        {
            NativeAPI.SetHasClassForPlayer(hud.Handle, player.Handle, OperatorRootId, "Sel" + i, i == selectedId);
        }
        if (countdownSeconds >= 0)
            NativeAPI.SetDialogVariableStringForPlayer(hud.Handle, player.Handle, OperatorRootId, "op_cd", Math.Max(0, countdownSeconds).ToString());
        NativeAPI.SetDialogVariableStringForPlayer(hud.Handle, player.Handle, OperatorRootId, "op_player", player.PlayerName);
        NativeAPI.SetDialogVariableStringForPlayer(hud.Handle, player.Handle, OperatorRootId, "op_sub",
            confirmedLocked ? $"{def.Name}  •  LOCKED IN — WAITING FOR PLAYERS..." : $"{def.Name}  •  {def.Role}");
    }

    private void CloseOperatorUi(CCSPlayerController player, bool force = false)
    {
        if (!player.IsValid) return;
        if (!force && _opLockedSlots.Contains(player.Slot)) return;
        _opLockedSlots.Remove(player.Slot);
        _opUiSelected.Remove(player.Slot);
        if (_opHud != null && _opHud.IsValid)
        {
            try { NativeAPI.SetInputCaptureEnabled(_opHud.Handle, player.Handle, false); } catch { }
            try { NativeAPI.SetHasClassForPlayer(_opHud.Handle, player.Handle, OperatorRootId, "show", false); } catch { }
        }
    }

    private void CloseOperatorUiForSlot(int slot, bool force = false)
    {
        if (!force && _opLockedSlots.Contains(slot)) return;
        _opLockedSlots.Remove(slot);
        if (!_opUiSelected.Remove(slot)) return;
        var player = Utilities.GetPlayerFromSlot(slot);
        if (player != null && player.IsValid && _opHud != null && _opHud.IsValid)
        {
            try { NativeAPI.SetInputCaptureEnabled(_opHud.Handle, player.Handle, false); } catch { }
            try { NativeAPI.SetHasClassForPlayer(_opHud.Handle, player.Handle, OperatorRootId, "show", false); } catch { }
        }
    }

    private void CloseAllOperatorUis(bool destroyHud)
    {
        foreach (int slot in _opUiSelected.Keys.ToArray()) CloseOperatorUiForSlot(slot, force: true);
        _opUiSelected.Clear();
        _opLockedSlots.Clear();
        if (destroyHud && _opHud != null)
        {
            try { _opHud.Remove(); } catch { }
            _opHud = null;
        }
    }

    private void OnOperatorHudClicked(CCSPlayerController player, CCSCustomHudLayout layout, string id)
    {
        if (_opHud == null || !_opHud.IsValid || !layout.IsValid || layout.EntityHandle.Raw != _opHud.EntityHandle.Raw)
            return;
        if (!player.IsValid || !_opUiSelected.TryGetValue(player.Slot, out int current))
            return;

        if (id is "op_1" or "op_2" or "op_3" or "op_4")
        {
            int chosen = id[3] - '0';
            _opUiSelected[player.Slot] = chosen;
            RenderOperatorUi(_opHud, player, chosen, countdownSeconds: -1, confirmedLocked: false);
            return;
        }

        if (id == "op_confirm")
        {
            var def = _operators.FirstOrDefault(o => (int)o.Id == current) ?? _operators[0];
            SelectOperator(player, def);
            if (_opLockedSlots.Contains(player.Slot))
            {
                RenderOperatorUi(_opHud, player, current, countdownSeconds: -1, confirmedLocked: true);
            }
            else
            {
                CloseOperatorUi(player, force: true);
            }
        }
    }

    [ConsoleCommand("css_ops_assign", "Server console: css_ops_assign <slot> <1-4|name>")]
    public void OnServerAssignOperatorCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player != null) return;
        if (command.ArgCount < 3 || !int.TryParse(command.GetArg(1), out var slot) || slot < 0)
        {
            command.ReplyToCommand("Usage: css_ops_assign <slot> <1=D-Wolf | 2=Stinger | 3=Luna | 4=Vyron>");
            return;
        }

        var def = ResolveOperator(command.GetArg(2).Trim());
        if (def == null)
        {
            command.ReplyToCommand("Invalid operator. Use 1-4 or dwolf / stinger / luna / vyron.");
            return;
        }

        var target = Utilities.GetPlayerFromSlot(slot);
        if (target == null || !IsHumanController(target))
        {
            command.ReplyToCommand($"No human player in slot {slot}.");
            return;
        }

        SelectOperator(target, def);
        command.ReplyToCommand($"Assigned slot {slot} ({target.PlayerName}) to {def.Name}.");
    }

    [ConsoleCommand("css_ops_use", "Server console: css_ops_use <slot>")]
    public void OnServerUseAbilityCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player != null) return;
        if (command.ArgCount < 2 || !int.TryParse(command.GetArg(1), out var slot) || slot < 0)
        {
            command.ReplyToCommand("Usage: css_ops_use <slot>");
            return;
        }

        var target = Utilities.GetPlayerFromSlot(slot);
        if (target == null || !IsHumanController(target) || !target.PawnIsAlive)
        {
            command.ReplyToCommand($"No alive human player in slot {slot}.");
            return;
        }

        var state = GetExistingState(target);
        if (state?.Operator == null)
        {
            command.ReplyToCommand($"Player in slot {slot} has no operator assigned.");
            return;
        }

        var ok = TryActivateAbility(target, state);
        command.ReplyToCommand(ok
            ? $"Activated {GetOperator(state.Operator.Value).AbilityName} for {target.PlayerName}."
            : $"Ability on cooldown or failed for {target.PlayerName}.");
    }

    [ConsoleCommand("css_ops_reset", "Server console: clear all operator states")]
    public void OnServerResetCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player != null) return;
        ResetAllPlayersAndState();
        command.ReplyToCommand("[DeltaOps] Cleared all operator states.");
    }

    [ConsoleCommand("css_ops_status", "Server console: list operator states and cooldowns")]
    public void OnServerStatusCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player != null) return;
        var now = Environment.TickCount64;
        var lines = new List<string>
        {
            $"DeltaOps {ModuleVersion} | Operators: 1=D-Wolf(90s), 2=Stinger(60s), 3=Luna(50s), 4=Vyron(20s)"
        };
        foreach (var p in Utilities.GetPlayers())
        {
            if (!IsHumanController(p)) continue;
            var st = GetExistingState(p);
            var opName = st?.Operator is { } id ? GetOperator(id).Name : "None";
            var cd = st != null ? Math.Max(0, (int)Math.Ceiling((st.AbilityCooldownUntilMs - now) / 1000.0)) : 0;
            var extra = st?.Operator == OperatorId.Stinger ? $" zeus={st.StingerZeusCharge}%" : "";
            lines.Add($"  slot={p.Slot} name={p.PlayerName} op={opName} cd={cd}s{extra}");
        }
        command.ReplyToCommand(string.Join("\n", lines));
    }

    // ==================== OPERATOR ASSIGNMENT & LOADOUT ====================

    private OperatorDefinition? ResolveOperator(string arg)
    {
        if (int.TryParse(arg, out var idx) && idx >= 1 && idx <= _operators.Count)
        {
            return _operators[idx - 1];
        }

        var low = arg.ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "");
        return low switch
        {
            "dwolf" or "redwolf" or "wolf" => GetOperator(OperatorId.DWolf),
            "stinger" or "medic" => GetOperator(OperatorId.Stinger),
            "luna" => GetOperator(OperatorId.Luna),
            "vyron" => GetOperator(OperatorId.Vyron),
            _ => null
        };
    }

    private void SelectOperator(CCSPlayerController player, OperatorDefinition def)
    {
        var key = GetPlayerKey(player);
        var state = GetOrCreateState(key);

        // Reset previous operator state cleanly
        state.DWolfActive = false;
        state.DWolfActiveUntilMs = 0;
        state.Operator = def.Id;
        _confirmedThisRaid.Add(player.SteamID);
        ResetPlayerTimersForSpawn(state);

        if (player.PawnIsAlive)
        {
            ApplyOperatorLoadoutAndPassive(player, state, def.Id);
        }

        player.PrintToCenter($"Operator: {def.Name} ({def.Role}) | Ability: {def.AbilityName} [Middle Mouse]");
        Logger.LogInformation("Player '{Player}' selected operator {Operator}.", player.PlayerName, def.Name);
    }

    private static void ResetPlayerTimersForSpawn(PlayerState state)
    {
        state.AbilityCooldownUntilMs = 0;
        state.DWolfActive = false;
        state.DWolfActiveUntilMs = 0;
        state.StingerZeusCharge = 100;
        state.StingerZeusNextRechargeMs = 0;
        state.StingerZeusCooldownUntilMs = 0;
        state.NextHeRefreshMs = 0;
        state.NextSmokeRefreshMs = 0;
        state.PrevAttackHeld = false;
        state.PrevAttack2Held = false;
    }

    private void ApplyOperatorLoadoutAndPassive(CCSPlayerController player, PlayerState state, OperatorId op)
    {
        var pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid) return;

        var def = GetOperator(op);
        SetPlayerSpeed(pawn, def.BaseSpeed);

        switch (op)
        {
            case OperatorId.DWolf:
                EnsureGrenadeCount(player, "weapon_hegrenade", Config.DWolfHeMax);
                EnsureGrenadeCount(player, "weapon_smokegrenade", Config.DWolfSmokeMax);
                break;

            case OperatorId.Stinger:
                if (!HasWeapon(player, "weapon_taser"))
                {
                    player.GiveNamedItem("weapon_taser");
                }
                EnsureGrenadeCount(player, "weapon_smokegrenade", Config.StingerSmokeMax);
                break;

            case OperatorId.Luna:
                EnsureGrenadeCount(player, "weapon_hegrenade", Config.LunaHeMax);
                break;

            case OperatorId.Vyron:
                EnsureGrenadeCount(player, "weapon_hegrenade", Config.VyronHeMax);
                break;
        }
    }

    // ==================== ABILITIES ====================

    private bool TryActivateAbility(CCSPlayerController player, PlayerState state)
    {
        if (state.Operator == null || !player.PawnIsAlive) return false;

        var now = Environment.TickCount64;
        var remSec = (int)Math.Ceiling((state.AbilityCooldownUntilMs - now) / 1000.0);
        if (remSec > 0)
        {
            player.PrintToCenter($"{GetOperator(state.Operator.Value).AbilityName}: {remSec}s cooldown");
            return false;
        }

        var op = state.Operator.Value;
        float cdSeconds;
        bool activated;

        switch (op)
        {
            case OperatorId.DWolf:
                activated = ActivateDWolfExoskeleton(player, state, now);
                cdSeconds = Config.DWolfCooldownSeconds;
                break;

            case OperatorId.Stinger:
                activated = ActivateStingerSmokeLine(player);
                cdSeconds = Config.StingerSmokeLineCooldownSeconds;
                break;

            case OperatorId.Luna:
                activated = ActivateLunaDetectionCylinder(player);
                cdSeconds = Config.LunaCooldownSeconds;
                break;

            case OperatorId.Vyron:
                activated = ActivateVyronDash(player);
                cdSeconds = Config.VyronCooldownSeconds;
                break;

            default:
                return false;
        }

        if (!activated) return false;

        state.AbilityCooldownUntilMs = now + (long)(cdSeconds * 1000f);
        Logger.LogInformation("Player '{Player}' activated {Operator} ability (CD {Cd}s).",
            player.PlayerName, GetOperator(op).Name, cdSeconds);
        return true;
    }

    // 1. D-Wolf: Motorized Exoskeleton (+35% speed for 20s, +50 HP & +5s on kill during active 20s)
    private bool ActivateDWolfExoskeleton(CCSPlayerController player, PlayerState state, long now)
    {
        var pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid) return false;

        state.DWolfActive = true;
        state.DWolfActiveUntilMs = now + (long)(Config.DWolfDurationSeconds * 1000f);
        SetPlayerSpeed(pawn, Config.DWolfSpeedMultiplier);
        player.PrintToCenter($"Motorized Exoskeleton Active: +35% Speed ({Config.DWolfDurationSeconds:0}s)");
        return true;
    }

    // 2. Stinger: Hive-Tech Smoke Screen (line of 5 smoke clouds)
    private bool ActivateStingerSmokeLine(CCSPlayerController player)
    {
        var spawned = SpawnLongSmoke(player);
        if (spawned <= 0) return false;
        player.PrintToCenter($"Hive-Tech Smoke Deployed ({spawned} clouds)");
        return true;
    }

    // Stinger Permanent Zeus: Right-click = Self Heal +60 HP (costs 20% charge)
    private void UseStingerZeusSelfHeal(CCSPlayerController player, PlayerState state, long now)
    {
        if (state.StingerZeusCharge < Config.StingerZeusCostPercent)
        {
            var nextSec = state.StingerZeusNextRechargeMs > now
                ? (int)Math.Ceiling((state.StingerZeusNextRechargeMs - now) / 1000.0)
                : 0;
            player.PrintToCenter($"Hive-Tech Pistol: Low Charge ({state.StingerZeusCharge}% | +20% in {nextSec}s)");
            state.StingerZeusCooldownUntilMs = now + 500;
            return;
        }

        var healed = HealPlayer(player, Config.StingerHealAmount);
        ConsumeStingerCharge(state, now);
        state.StingerZeusCooldownUntilMs = now + 700;
        player.PrintToCenter($"Self Heal: +{healed} HP | Charge: {state.StingerZeusCharge}%");
    }

    // Stinger Permanent Zeus: Left-click = Shoot Teammate (+60 HP) OR Enemy (-45% HP ignoring armor), costs 20% charge
    private void UseStingerZeusShot(CCSPlayerController player, CCSPlayerPawn pawn, PlayerState state, long now)
    {
        if (state.StingerZeusCharge < Config.StingerZeusCostPercent)
        {
            var nextSec = state.StingerZeusNextRechargeMs > now
                ? (int)Math.Ceiling((state.StingerZeusNextRechargeMs - now) / 1000.0)
                : 0;
            player.PrintToCenter($"Hive-Tech Pistol: Low Charge ({state.StingerZeusCharge}% | +20% in {nextSec}s)");
            state.StingerZeusCooldownUntilMs = now + 500;
            return;
        }

        var origin = pawn.AbsOrigin;
        if (origin == null) return;

        var eyePos = new Vector(origin.X, origin.Y, origin.Z + 62f);
        var forward = new Vector();
        NativeAPI.AngleVectors(pawn.EyeAngles.Handle, forward.Handle, IntPtr.Zero, IntPtr.Zero);

        // Find world obstruction distance along aim ray
        var maxDist = Config.StingerZeusRange;
        var worldTrace = Trace.TraceShape(eyePos, pawn.EyeAngles, pawn);
        if (worldTrace.DidHit())
        {
            maxDist = Math.Min(maxDist, worldTrace.Fraction * 8192f + 24f);
        }

        CCSPlayerController? bestTarget = null;
        float bestDist = maxDist;
        Vector? bestHitPos = null;

        foreach (var candidate in Utilities.GetPlayers())
        {
            if (!IsCombatController(candidate) || !candidate.PawnIsAlive || candidate.Handle == player.Handle)
                continue;

            var cPawn = candidate.PlayerPawn.Value;
            var cOrig = cPawn?.AbsOrigin;
            if (cPawn == null || !cPawn.IsValid || cOrig == null) continue;

            // Check chest center (~42 units above feet)
            var targetCenter = new Vector(cOrig.X, cOrig.Y, cOrig.Z + 42f);
            var dx = targetCenter.X - eyePos.X;
            var dy = targetCenter.Y - eyePos.Y;
            var dz = targetCenter.Z - eyePos.Z;
            var along = dx * forward.X + dy * forward.Y + dz * forward.Z;
            if (along <= 0f || along > bestDist) continue;

            var perpX = dx - forward.X * along;
            var perpY = dy - forward.Y * along;
            var perpZ = dz - forward.Z * along;
            var perpDist = MathF.Sqrt(perpX * perpX + perpY * perpY + perpZ * perpZ);

            // Forgiving chest/body capsule radius (32 units)
            if (perpDist <= 34f)
            {
                bestDist = along;
                bestTarget = candidate;
                bestHitPos = targetCenter;
            }
        }

        ConsumeStingerCharge(state, now);
        state.StingerZeusCooldownUntilMs = now + 700;

        var endPos = bestHitPos ?? new Vector(
            eyePos.X + forward.X * Math.Min(maxDist, 600f),
            eyePos.Y + forward.Y * Math.Min(maxDist, 600f),
            eyePos.Z + forward.Z * Math.Min(maxDist, 600f));

        if (bestTarget == null)
        {
            SpawnBeam(eyePos, endPos, Color.FromArgb(255, 80, 220, 255));
            player.PrintToCenter($"Hive-Tech Pistol: Missed | Charge: {state.StingerZeusCharge}%");
            return;
        }

        if (!IsEnemy(player, bestTarget))
        {
            // Teammate -> Heal +60 HP!
            var healed = HealPlayer(bestTarget, Config.StingerHealAmount);
            SpawnBeam(eyePos, endPos, Color.FromArgb(255, 60, 255, 140));
            player.PrintToCenter($"Healed {bestTarget.PlayerName} +{healed} HP | Charge: {state.StingerZeusCharge}%");
            bestTarget.PrintToCenter($"Stinger Stim: +{healed} HP");
        }
        else
        {
            // Opponent -> 45% of their current HP regardless of armor!
            var targetPawn = bestTarget.PlayerPawn.Value;
            if (targetPawn != null && targetPawn.IsValid)
            {
                var dmg = Math.Max(1, (int)Math.Round(targetPawn.Health * Config.StingerEnemyDamagePercent));
                DealArmorIgnoringDamage(player, bestTarget, dmg);
                SpawnBeam(eyePos, endPos, Color.FromArgb(255, 255, 70, 90));
                player.PrintToCenter($"Hit {bestTarget.PlayerName}: -{dmg} HP (45%) | Charge: {state.StingerZeusCharge}%");
                bestTarget.PrintToCenter($"Stinger Dart: -{dmg} HP");
            }
        }
    }

    private void ConsumeStingerCharge(PlayerState state, long now)
    {
        state.StingerZeusCharge = Math.Max(0, state.StingerZeusCharge - Config.StingerZeusCostPercent);
        if (state.StingerZeusNextRechargeMs == 0)
        {
            state.StingerZeusNextRechargeMs = now + (long)(Config.StingerZeusRechargeSecondsPerUse * 1000f);
        }
    }

    // 3. Luna: Detection Arrow (46m horizontal cylinder highlight for 5s)
    private bool ActivateLunaDetectionCylinder(CCSPlayerController player)
    {
        var origin = player.PlayerPawn.Value?.AbsOrigin;
        if (origin == null) return false;

        var radiusUnits = Config.LunaCylinderRadiusMeters * UnitsPerMeter;
        var marked = 0;

        foreach (var enemy in GetEnemies(player))
        {
            var eOrig = enemy.PlayerPawn.Value?.AbsOrigin;
            if (eOrig == null) continue;

            // True 46m horizontal cylinder (XY distance only, all elevations included)
            var dx = eOrig.X - origin.X;
            var dy = eOrig.Y - origin.Y;
            var horizDist = MathF.Sqrt(dx * dx + dy * dy);
            if (horizDist <= radiusUnits)
            {
                ShowOutline(enemy, Config.LunaAbilityHighlightSeconds, player);
                marked++;
            }
        }

        player.PrintToCenter($"Detection Scan ({Config.LunaCylinderRadiusMeters:0}m): {marked} hostiles highlighted ({Config.LunaAbilityHighlightSeconds:0.#}s)");
        return true;
    }

    // 4. Vyron: Dynamic Propulsion (high-speed forward jet dash)
    private bool ActivateVyronDash(CCSPlayerController player)
    {
        var pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid) return false;

        var forward = new Vector();
        NativeAPI.AngleVectors(pawn.EyeAngles.Handle, forward.Handle, IntPtr.Zero, IntPtr.Zero);
        pawn.AbsVelocity.X = forward.X * Config.VyronDashHorizontal;
        pawn.AbsVelocity.Y = forward.Y * Config.VyronDashHorizontal;
        pawn.AbsVelocity.Z = Math.Max(pawn.AbsVelocity.Z, Config.VyronDashVertical);
        player.PrintToCenter("Dynamic Propulsion");
        return true;
    }

    // ==================== SMOKE LINE, BEAM, DAMAGE, GLOW, HELPERS ====================

    private int SpawnLongSmoke(CCSPlayerController player)
    {
        var pawn = player.PlayerPawn.Value;
        var origin = pawn?.AbsOrigin;
        if (pawn == null || !pawn.IsValid || origin == null) return 0;

        // Horizontal aim direction (yaw only) so looking slightly down/up still deploys a full 5-cloud wall ahead
        var horizAngles = new QAngle(0f, pawn.EyeAngles.Y, 0f);
        var forward = new Vector();
        NativeAPI.AngleVectors(horizAngles.Handle, forward.Handle, IntPtr.Zero, IntPtr.Zero);

        var traceStart = new Vector(origin.X, origin.Y, origin.Z + 48f);
        var forwardTrace = Trace.TraceShape(traceStart, horizAngles, pawn);
        var maxDistance = Config.StingerLongSmokeRange;
        if (forwardTrace.DidHit())
        {
            maxDistance = Math.Min(maxDistance, Math.Max(48f, forwardTrace.Fraction * 8192f - 28f));
        }

        int teamNum = player.TeamNum is 2 or 3 ? player.TeamNum : 3;
        var points = new List<Vector>(Config.StingerLongSmokeClouds);
        for (var i = 0; i < Config.StingerLongSmokeClouds; i++)
        {
            var distance = Config.StingerLongSmokeStartDistance + i * Config.StingerLongSmokeSpacing;
            if (distance > maxDistance)
            {
                if (i == 0 && maxDistance >= 48f)
                {
                    distance = maxDistance;
                }
                else
                {
                    break;
                }
            }

            var pathPoint = new Vector(
                origin.X + forward.X * distance,
                origin.Y + forward.Y * distance,
                origin.Z);
            var downStart = new Vector(pathPoint.X, pathPoint.Y, pathPoint.Z + 96f);
            var downEnd = new Vector(pathPoint.X, pathPoint.Y, pathPoint.Z - 512f);
            var floorTrace = Trace.TraceEndShape(downStart, downEnd, pawn);
            var detonationPoint = floorTrace.DidHit()
                ? new Vector(floorTrace.HitPoint.X, floorTrace.HitPoint.Y, floorTrace.HitPoint.Z + 14f)
                : new Vector(pathPoint.X, pathPoint.Y, pathPoint.Z + 14f);

            points.Add(detonationPoint);
        }

        if (points.Count == 0) return 0;

        var pawnHandleRaw = pawn.EntityHandle.Raw;
        for (var i = 0; i < points.Count; i++)
        {
            var pt = points[i];
            float delay = i * 0.12f;
            if (delay <= 0.001f)
            {
                SpawnNativeSmokeAt(pawn, pt, teamNum);
            }
            else
            {
                AddTimer(delay, () =>
                {
                    var p = Utilities.GetEntityFromIndex<CCSPlayerPawn>((int)(pawnHandleRaw & 0x3FFF));
                    if (p != null && p.IsValid)
                    {
                        SpawnNativeSmokeAt(p, pt, teamNum);
                    }
                }, TimerFlags.STOP_ON_MAPCHANGE);
            }
        }

        return points.Count;
    }

    private MemoryFunctionWithReturn<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int, int, IntPtr>? GetSmokeCreateFunc()
    {
        if (!_smokeCreateInitAttempted)
        {
            _smokeCreateInitAttempted = true;
            try
            {
                _smokeCreateFunc = new MemoryFunctionWithReturn<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int, int, IntPtr>(SmokeCreateLinuxSig);
                Logger.LogInformation("[DeltaOps] Resolved CSmokeGrenadeProjectile::Create native function.");
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[DeltaOps] Failed to resolve CSmokeGrenadeProjectile::Create: {Msg}", ex.Message);
                _smokeCreateFunc = null;
            }
        }
        return _smokeCreateFunc;
    }

    private bool SpawnNativeSmokeAt(CCSPlayerPawn pawn, Vector position, int teamNum)
    {
        var fn = GetSmokeCreateFunc();
        if (fn != null)
        {
            try
            {
                var angles = new QAngle(0f, 0f, 0f);
                var velocity = new Vector(0f, 0f, -12f);
                var angImpulse = new Vector(0f, 0f, 0f);
                var ptr = fn.Invoke(position.Handle, angles.Handle, velocity.Handle, angImpulse.Handle, pawn.Handle, 45, teamNum);
                if (ptr != IntPtr.Zero)
                {
                    var proj = new CSmokeGrenadeProjectile(ptr);
                    if (proj.IsValid)
                    {
                        // Small downward settle triggers native CS2 volumetric smoke detonation immediately on floor touch
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[DeltaOps] CSmokeGrenadeProjectile::Create invoke failed: {Msg}", ex.Message);
            }
        }
        return false;
    }

    private void SpawnBeam(Vector start, Vector end, Color color)
    {
        var beam = Utilities.CreateEntityByName<CBeam>("beam");
        if (beam == null || !beam.IsValid) return;

        beam.Render = color;
        beam.Width = 2.0f;
        beam.Teleport(start, new QAngle(0, 0, 0), new Vector(0, 0, 0));
        beam.EndPos.X = end.X;
        beam.EndPos.Y = end.Y;
        beam.EndPos.Z = end.Z;
        beam.DispatchSpawn();

        AddTimer(0.22f, () =>
        {
            if (beam != null && beam.IsValid)
            {
                beam.Remove();
            }
        }, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private static void DealArmorIgnoringDamage(CCSPlayerController attacker, CCSPlayerController victim, int damage)
    {
        var attackerPawn = attacker.PlayerPawn.Value;
        var victimPawn = victim.PlayerPawn.Value;
        if (attackerPawn == null || victimPawn == null || !attackerPawn.IsValid || !victimPawn.IsValid || damage <= 0)
            return;

        // Exact armor-bypassing health reduction: apply directly to HP (triggers kill cleanly if <= 0)
        var newHp = victimPawn.Health - damage;
        if (newHp <= 0)
        {
            // Use point_hurt for proper killfeed attribution to attacker, then enforce kill if still alive
            var hurt = Utilities.CreateEntityByName<CPointHurt>("point_hurt");
            if (hurt != null && hurt.IsValid)
            {
                try
                {
                    hurt.Damage = Math.Max(damage * 2, 200);
                    hurt.BitsDamageType = DamageTypes_t.DMG_ENERGYBEAM;
                    hurt.Radius = 64f;
                    hurt.Teleport(victimPawn.AbsOrigin ?? new Vector(0, 0, 0), null, null);
                    hurt.DispatchSpawn();
                    var prev = victimPawn.Entity?.Name ?? string.Empty;
                    var tag = $"deltaops_dart_{victim.Slot}_{Server.TickCount}";
                    if (victimPawn.Entity != null) victimPawn.Entity.Name = tag;
                    hurt.StrTarget = tag;
                    hurt.AcceptInput("Hurt", attackerPawn, hurt);
                    if (victimPawn.Entity != null) victimPawn.Entity.Name = prev;
                }
                catch { }
                finally
                {
                    if (hurt.IsValid) hurt.Remove();
                }
            }

            if (victimPawn.IsValid && victimPawn.Health > 0)
            {
                victimPawn.Health = 0;
                Utilities.SetStateChanged(victimPawn, "CBaseEntity", "m_iHealth");
                victimPawn.CommitSuicide(false, true);
            }
        }
        else
        {
            victimPawn.Health = newHp;
            Utilities.SetStateChanged(victimPawn, "CBaseEntity", "m_iHealth");
        }
    }

    private static int HealPlayer(CCSPlayerController player, int amount)
    {
        var pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid || !player.PawnIsAlive || amount <= 0) return 0;

        var maxHp = Math.Max(100, pawn.MaxHealth);
        var before = pawn.Health;
        pawn.Health = Math.Min(maxHp, before + amount);
        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_iHealth");
        return Math.Max(0, pawn.Health - before);
    }

    private static void SetPlayerSpeed(CCSPlayerPawn pawn, float mult)
    {
        pawn.VelocityModifier = mult;
        Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_flVelocityModifier");
    }

    private static bool HasWeapon(CCSPlayerController player, string designerName)
    {
        var weapons = player.PlayerPawn.Value?.WeaponServices?.MyWeapons;
        if (weapons == null) return false;
        foreach (var h in weapons)
        {
            if (h.Value is { IsValid: true } w &&
                string.Equals(w.DesignerName, designerName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private HookResult OnGrenadeThrown(EventGrenadeThrown @event, GameEventInfo info)
    {
        var player = @event.Userid;
        if (player == null || !IsHumanInMatch(player) || !player.PawnIsAlive)
            return HookResult.Continue;

        var state = GetExistingState(player);
        if (state?.Operator == null)
            return HookResult.Continue;

        var op = state.Operator.Value;
        var wpn = (@event.Weapon ?? "").Trim().ToLowerInvariant();
        var now = Environment.TickCount64;

        if (wpn == "hegrenade" || wpn == "weapon_hegrenade")
        {
            var (heMax, heRefresh) = op switch
            {
                OperatorId.DWolf => (Config.DWolfHeMax, Config.DWolfHeRefreshSeconds),
                OperatorId.Luna => (Config.LunaHeMax, Config.LunaHeRefreshSeconds),
                OperatorId.Vyron => (Config.VyronHeMax, Config.VyronHeRefreshSeconds),
                _ => (0, 0f)
            };
            // Start recharge countdown ONLY if not already ticking (preserves chain for 2nd throw!)
            if (heMax > 0 && state.NextHeRefreshMs == 0)
            {
                state.NextHeRefreshMs = now + (long)(heRefresh * 1000f);
            }
        }
        else if (wpn == "smokegrenade" || wpn == "weapon_smokegrenade")
        {
            var (smokeMax, smokeRefresh) = op switch
            {
                OperatorId.DWolf => (Config.DWolfSmokeMax, Config.DWolfSmokeRefreshSeconds),
                OperatorId.Stinger => (Config.StingerSmokeMax, Config.StingerSmokeRefreshSeconds),
                _ => (0, 0f)
            };
            if (smokeMax > 0 && state.NextSmokeRefreshMs == 0)
            {
                state.NextSmokeRefreshMs = now + (long)(smokeRefresh * 1000f);
            }
        }

        return HookResult.Continue;
    }

    private static int GetGrenadeCount(CCSPlayerController player, string designerName)
    {
        var ws = player.PlayerPawn.Value?.WeaponServices;
        if (ws == null) return 0;

        CCSWeaponBase? found = null;
        foreach (var h in ws.MyWeapons)
        {
            if (h.Value is { IsValid: true } w &&
                string.Equals(w.DesignerName, designerName, StringComparison.OrdinalIgnoreCase))
            {
                found = w.As<CCSWeaponBase>();
                break;
            }
        }

        if (found == null) return 0;

        // Read exact CS2 engine ammo index dynamically from weapon VData (never hardcoded!)
        int ammoType = (int)(found.VData?.PrimaryAmmoType ?? -1);
        int byAmmo = (ammoType >= 0 && ammoType < ws.Ammo.Length) ? ws.Ammo[ammoType] : 0;
        return Math.Max(1, byAmmo);
    }

    private static void GiveGrenade(CCSPlayerController player, string designerName)
    {
        player.GiveNamedItem(designerName);
    }

    private static void EnsureGrenadeCount(CCSPlayerController player, string designerName, int targetCount)
    {
        if (targetCount <= 0) return;
        var current = GetGrenadeCount(player, designerName);
        for (var i = current; i < targetCount; i++)
        {
            GiveGrenade(player, designerName);
        }
    }

    private void OnDeltaOpsCheckTransmit(CCheckTransmitInfoList infoList)
    {
        if (_activeGlows.Count == 0) return;

        foreach ((CCheckTransmitInfo info, CCSPlayerController? viewer) in infoList)
        {
            ulong viewerSid = (viewer != null && viewer.IsValid && !viewer.IsBot && !viewer.IsHLTV) ? viewer.SteamID : 0;
            foreach (var entry in _activeGlows.Values)
            {
                bool canSee = viewerSid != 0 &&
                              viewerSid != entry.TargetSteamId &&
                              entry.ViewerSteamIds.Contains(viewerSid);
                if (canSee)
                {
                    if (entry.Relay.IsValid) info.TransmitEntities.Add((int)entry.Relay.Index);
                    if (entry.Glow.IsValid) info.TransmitEntities.Add((int)entry.Glow.Index);
                }
                else
                {
                    if (entry.Glow.IsValid) info.TransmitEntities.Remove((int)entry.Glow.Index);
                    if (entry.Relay.IsValid) info.TransmitEntities.Remove((int)entry.Relay.Index);
                }
            }
        }
    }

    private HashSet<ulong> CollectScannerViewers(CCSPlayerController? scanner, ulong targetSteamId)
    {
        var viewers = new HashSet<ulong>();
        if (scanner == null || !scanner.IsValid || scanner.SteamID == 0) return viewers;

        if (scanner.SteamID != targetSteamId)
            viewers.Add(scanner.SteamID);

        try
        {
            var isMate = CapRaidIsTeammate.Get();
            if (isMate != null)
            {
                foreach (var p in Utilities.GetPlayers())
                {
                    if (!IsHumanController(p) || p.SteamID == 0 || p.SteamID == targetSteamId) continue;
                    if (isMate(scanner.SteamID, p.SteamID))
                        viewers.Add(p.SteamID);
                }
            }
        }
        catch { }

        return viewers;
    }

    private void ShowOutline(CCSPlayerController player, float duration, CCSPlayerController? scanner = null)
    {
        if (!IsCombatController(player)) return;
        var pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid) return;

        var key = GetPlayerKey(player);
        var viewers = CollectScannerViewers(scanner, player.SteamID);
        if (viewers.Count == 0) return;

        if (_activeGlows.TryGetValue(key, out var existing) && existing.Relay.IsValid && existing.Glow.IsValid)
        {
            foreach (var v in viewers) existing.ViewerSteamIds.Add(v);
            if (_outlineTimers.Remove(key, out var oldTimer)) oldTimer.Kill();
            _outlineTimers[key] = AddTimer(duration, () => ClearOutline(key), TimerFlags.STOP_ON_MAPCHANGE);
            return;
        }

        ClearOutline(key);

        try
        {
            string modelName = pawn.CBodyComponent?.SceneNode?.GetSkeletonInstance()?.ModelState.ModelName ?? "";
            if (string.IsNullOrWhiteSpace(modelName))
                modelName = "characters/models/ctm_sas/ctm_sas.vmdl";

            var modelRelay = Utilities.CreateEntityByName<CDynamicProp>("prop_dynamic");
            var modelGlow = Utilities.CreateEntityByName<CDynamicProp>("prop_dynamic");
            if (modelRelay == null || !modelRelay.IsValid || modelGlow == null || !modelGlow.IsValid)
            {
                try { if (modelRelay != null && modelRelay.IsValid) modelRelay.Remove(); } catch { }
                try { if (modelGlow != null && modelGlow.IsValid) modelGlow.Remove(); } catch { }
                return;
            }

            modelRelay.Spawnflags = 256u;
            modelRelay.RenderMode = RenderMode_t.kRenderNone;
            modelRelay.SetModel(modelName);
            modelRelay.DispatchSpawn();
            modelRelay.AcceptInput("FollowEntity", pawn, modelRelay, "!activator");

            modelGlow.Spawnflags = 256u;
            modelGlow.Render = Color.FromArgb(1, 255, 255, 255);
            modelGlow.SetModel(modelName);
            modelGlow.DispatchSpawn();
            modelGlow.AcceptInput("FollowEntity", modelRelay, modelGlow, "!activator");

            modelGlow.Glow.GlowColorOverride = Color.FromArgb(255, 255, 45, 45);
            modelGlow.Glow.GlowRange = 5000;
            modelGlow.Glow.GlowRangeMin = 0;
            modelGlow.Glow.GlowTeam = -1;
            modelGlow.Glow.GlowType = 3;
            modelGlow.Glow.Glowing = true;
            Utilities.SetStateChanged(modelGlow, "CBaseModelEntity", "m_Glow");

            _activeGlows[key] = new ActiveGlowEntry
            {
                TargetSteamId = player.SteamID,
                Relay = modelRelay,
                Glow = modelGlow,
                ViewerSteamIds = viewers,
            };
            _outlineTimers[key] = AddTimer(duration, () => ClearOutline(key), TimerFlags.STOP_ON_MAPCHANGE);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("ShowOutline bonemerge error: {Message}", ex.Message);
        }
    }

    private void ClearOutline(string key)
    {
        if (_outlineTimers.Remove(key, out var timer))
        {
            timer.Kill();
        }

        if (_activeGlows.Remove(key, out var entry))
        {
            try { if (entry.Glow.IsValid) entry.Glow.Remove(); } catch { }
            try { if (entry.Relay.IsValid) entry.Relay.Remove(); } catch { }
        }
    }

    private void ClearAllOutlines()
    {
        var keys = _outlineTimers.Keys.Concat(_activeGlows.Keys).Distinct(StringComparer.Ordinal).ToList();
        foreach (var key in keys)
        {
            ClearOutline(key);
        }
    }

    private void ResetAllPlayersAndState()
    {
        ClearAllOutlines();
        foreach (var player in Utilities.GetPlayers().ToList())
        {
            if (!IsHumanController(player)) continue;
            var pawn = player.PlayerPawn.Value;
            if (pawn != null && pawn.IsValid)
            {
                SetPlayerSpeed(pawn, 1.0f);
            }
        }
        _states.Clear();
    }

    private PlayerState GetOrCreateState(string key)
    {
        if (!_states.TryGetValue(key, out var state))
        {
            state = new PlayerState();
            _states[key] = state;
        }
        return state;
    }

    private PlayerState? GetExistingState(CCSPlayerController player)
    {
        return IsHumanController(player) ? _states.GetValueOrDefault(GetPlayerKey(player)) : null;
    }

    private OperatorDefinition GetOperator(OperatorId id)
    {
        return _operators.First(d => d.Id == id);
    }

    private static bool IsEnemy(CCSPlayerController attacker, CCSPlayerController target)
    {
        if (attacker.Handle == target.Handle) return false;
        try
        {
            var isMate = CapRaidIsTeammate.Get();
            if (isMate != null && attacker.SteamID != 0 && target.SteamID != 0 && isMate(attacker.SteamID, target.SteamID))
                return false;
        }
        catch { }
#pragma warning disable CS0618
        var ffa = ConVar.Find("mp_teammates_are_enemies")?.GetPrimitiveValue<bool>() ?? false;
#pragma warning restore CS0618
        if (ffa) return target.TeamNum is 2 or 3;
        return attacker.TeamNum != target.TeamNum && target.TeamNum is 2 or 3;
    }

    private IEnumerable<CCSPlayerController> GetEnemies(CCSPlayerController player)
    {
        return Utilities.GetPlayers().Where(c =>
            IsCombatController(c) &&
            c.PawnIsAlive &&
            IsEnemy(player, c));
    }

    private CCSPlayerController? FindPlayerByKey(string key)
    {
        return Utilities.GetPlayers().FirstOrDefault(p => IsCombatController(p) && GetPlayerKey(p) == key);
    }

    private static string GetPlayerKey(CCSPlayerController player)
    {
        var steamId = player.AuthorizedSteamID;
        if (steamId != null && steamId.IsValid())
        {
            return $"steam:{steamId.SteamId64}";
        }
        return $"slot:{player.Slot}:{player.UserId?.ToString() ?? "unknown"}";
    }

    private static bool IsHumanController(CCSPlayerController? player) =>
        player != null && player.IsValid && !player.IsBot;

    private static bool IsCombatController(CCSPlayerController? player) =>
        player != null && player.IsValid && player.TeamNum is 2 or 3;

    private static bool IsHumanInMatch(CCSPlayerController? player) =>
        IsHumanController(player) && player!.TeamNum is 2 or 3;
}
