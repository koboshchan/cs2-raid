using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.UserMessages;
using CounterStrikeSharp.API.Modules.Utils;

public sealed partial class ItemSpawner
{
    private readonly record struct WaterZoneAabb(
        float MinX, float MinY, float MinZ,
        float MaxX, float MaxY, float MaxZ,
        float SurfaceZ);

    private sealed class PlayerSwimState
    {
        public bool Swimming;
        public bool InWater;
        public bool EyesSubmerged;
        public float LastInWaterAt;
        public float LastSurfaceVaultAt;
        public float CurrentSurfaceZ;
        public float SavedGravity = 1.0f;
        public bool GravityOverridden;
    }

    private const float WaterGridCellSize = 512f;
    private const float SwimMaxSpeed = 205f;
    private const float SwimAccel = 14.0f;
    private const float SwimDrag = 6.0f;
    private const float SwimUpSpeed = 195f;
    private const float SwimDiveSpeed = 170f;
    private const float SurfaceVaultZ = 315f;
    private const float LedgeMantleZ = 425f;
    private const float SwimDepthThreshold = 28f; // feet depth below surface to transition from wading to swimming
    private const float FloatEyeClearance = 30f;  // comfortable surface treading height so docks are easy to see & clear
    private const float PlayerEyeOffsetZ = 56f;   // eye height above feet for underwater overlay trigger

    private readonly List<WaterZoneAabb> waterZones = new();
    private readonly Dictionary<(int gx, int gy), List<int>> waterSpatialGrid = new();
    private readonly Dictionary<int, PlayerSwimState> swimStates = new();
    private float? globalWaterPlaneZ; // Optional map-wide sea plane (e.g., Tide Prison ocean via df_water_plane)

    private void InitializeWaterSwim()
    {
        AddCommand("css_waterinfo", "Inspect swimmable water zones and current player water state", CmdWaterInfo);
    }

    private void ClearWaterSwimState()
    {
        foreach (CCSPlayerController p in GetHumanPlayers())
        {
            RestorePlayerSwimGravity(p);
        }
        swimStates.Clear();
        waterZones.Clear();
        waterSpatialGrid.Clear();
        globalWaterPlaneZ = null;
    }

    private void OnWaterSwimPlayerDisconnect(int slot)
    {
        swimStates.Remove(slot);
    }

    private void OnWaterSwimPlayerDeath(CCSPlayerController? player)
    {
        if (player != null && player.IsValid)
        {
            RestorePlayerSwimGravity(player);
            swimStates.Remove(player.Slot);
        }
    }

    private void SendUnderwaterOverlay(CCSPlayerController player, bool submerged)
    {
        try
        {
            if (player == null || !player.IsValid || player.IsBot) return;
            // CUserMessageFade (UM_Fade = 106): duration (uint32), hold_time (uint32), flags (uint32), color (fixed32 RGBA)
            UserMessage? fade = UserMessage.FromId(106);
            if (fade == null) return;
            const uint packedTeal = 14u | (78u << 8) | (102u << 16) | (120u << 24);
            if (submerged)
            {
                // FFADE_OUT (0x02) | FFADE_STAYOUT (0x08) | FFADE_PURGE (0x10)
                fade.SetUInt("duration", 140u);
                fade.SetUInt("hold_time", 60000u);
                fade.SetUInt("flags", 0x0002u | 0x0008u | 0x0010u);
                fade.SetUInt("color", packedTeal);
            }
            else
            {
                // FFADE_IN (0x01) | FFADE_PURGE (0x10) -> smoothly clear underwater tint
                fade.SetUInt("duration", 110u);
                fade.SetUInt("hold_time", 0u);
                fade.SetUInt("flags", 0x0001u | 0x0010u);
                fade.SetUInt("color", packedTeal);
            }
            fade.Send(player);
        }
        catch { }
    }

    private void RestorePlayerSwimGravity(CCSPlayerController player)
    {
        if (!swimStates.TryGetValue(player.Slot, out PlayerSwimState? st)) return;
        if (st.EyesSubmerged)
        {
            st.EyesSubmerged = false;
            SendUnderwaterOverlay(player, submerged: false);
        }
        if (st.GravityOverridden)
        {
            st.GravityOverridden = false;
            st.Swimming = false;
            st.InWater = false;
            try
            {
                CCSPlayerPawn? pawn = player.PlayerPawn.Value;
                if (pawn != null && pawn.IsValid)
                {
                    pawn.GravityScale = st.SavedGravity > 0.05f ? st.SavedGravity : 1.0f;
                    Utilities.SetStateChanged(pawn, "CBaseEntity", "m_flGravityScale");
                }
            }
            catch { }
        }
    }

    private void AddWaterZone(float minX, float minY, float minZ, float maxX, float maxY, float maxZ, float surfaceZ)
    {
        if (maxX <= minX + 1f || maxY <= minY + 1f) return;
        int idx = waterZones.Count;
        waterZones.Add(new WaterZoneAabb(minX, minY, minZ, maxX, maxY, maxZ, surfaceZ));
        int gx0 = (int)MathF.Floor(minX / WaterGridCellSize);
        int gx1 = (int)MathF.Floor(maxX / WaterGridCellSize);
        int gy0 = (int)MathF.Floor(minY / WaterGridCellSize);
        int gy1 = (int)MathF.Floor(maxY / WaterGridCellSize);
        // Clamp gigantic boxes so grid stays lean
        if ((gx1 - gx0 + 1L) * (gy1 - gy0 + 1L) > 4096)
        {
            globalWaterPlaneZ = globalWaterPlaneZ.HasValue ? MathF.Max(globalWaterPlaneZ.Value, surfaceZ) : surfaceZ;
            return;
        }
        for (int gx = gx0; gx <= gx1; gx++)
        {
            for (int gy = gy0; gy <= gy1; gy++)
            {
                (int, int) key = (gx, gy);
                if (!waterSpatialGrid.TryGetValue(key, out List<int>? list))
                {
                    list = new List<int>();
                    waterSpatialGrid[key] = list;
                }
                list.Add(idx);
            }
        }
    }

    /// <summary>
    /// Converts all Spaceport lethal water trigger_hurt volumes into non-lethal swimmable water zones
    /// (while keeping indoor false-positive v26_water_restored_181 disabled and excluded),
    /// and also indexes any func_water / df_water_* volumes for Zero Dam & Tide Prison!
    /// </summary>
    private void RefreshSwimmableWaterZones()
    {
        waterZones.Clear();
        waterSpatialGrid.Clear();
        globalWaterPlaneZ = null;

        int hurtDisabled = 0;
        int hurtConverted = 0;
        int nativeWaterCount = 0;
        int markerWaterCount = 0;

        try
        {
            // 1. Convert water trigger_hurt brushes (Spaceport ocean/canals) -> non-lethal swimmable water!
            foreach (CBaseEntity ent in Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("trigger_hurt"))
            {
                if (!ent.IsValid) continue;
                string name = ent.Entity?.Name ?? "";
                bool isBrokenIndoor = name.EndsWith("v26_water_restored_181", StringComparison.OrdinalIgnoreCase);

                // Always disable trigger_hurt so Spaceport water NEVER kills players
                try { ent.AcceptInput("Disable"); } catch { }
                hurtDisabled++;

                if (isBrokenIndoor) continue;

                // Only convert actual water triggers (or deep outdoor ocean triggers at Z <= -150 on Spaceport)
                Vector? origin = ent.AbsOrigin;
                CCollisionProperty? col = ent.Collision;
                if (origin == null || col == null) continue;
                float minX = origin.X + col.Mins.X;
                float minY = origin.Y + col.Mins.Y;
                float minZ = origin.Z + col.Mins.Z;
                float maxX = origin.X + col.Maxs.X;
                float maxY = origin.Y + col.Maxs.Y;
                float maxZ = origin.Z + col.Maxs.Z;

                bool looksLikeWater = name.Contains("water", StringComparison.OrdinalIgnoreCase) || maxZ <= -120f;
                if (!looksLikeWater) continue;

                // Extend depth generously downward so deep plunges stay inside the swimmable volume
                AddWaterZone(minX, minY, MathF.Min(minZ, maxZ - 600f), maxX, maxY, maxZ + 8f, maxZ);
                hurtConverted++;
            }

            // 2. Also index any native CS2 func_water / trigger_water volumes (fixes CS2 bottom-stuck bug!)
            foreach (string cls in new[] { "func_water", "trigger_water" })
            {
                foreach (CBaseEntity ent in Utilities.FindAllEntitiesByDesignerName<CBaseEntity>(cls))
                {
                    if (!ent.IsValid) continue;
                    Vector? origin = ent.AbsOrigin;
                    CCollisionProperty? col = ent.Collision;
                    if (origin == null || col == null) continue;
                    float minX = origin.X + col.Mins.X;
                    float minY = origin.Y + col.Mins.Y;
                    float minZ = origin.Z + col.Mins.Z;
                    float maxX = origin.X + col.Maxs.X;
                    float maxY = origin.Y + col.Maxs.Y;
                    float maxZ = origin.Z + col.Maxs.Z;
                    AddWaterZone(minX, minY, minZ - 64f, maxX, maxY, maxZ + 8f, maxZ);
                    nativeWaterCount++;
                }
            }

            // 3. Also support embedded VMAP info_target water markers:
            //    - df_water_plane (Z = global sea level)
            //    - df_water_rect_<halfX>_<halfY>_<depth>_<id> (origin = (cx, cy, surfaceZ), exact 2D ocean/pool zone!)
            foreach (CBaseEntity ent in Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("info_target"))
            {
                if (!ent.IsValid) continue;
                string name = ent.Entity?.Name ?? "";
                if (ent.AbsOrigin == null) continue;
                if (string.Equals(name, "df_water_plane", StringComparison.OrdinalIgnoreCase))
                {
                    globalWaterPlaneZ = ent.AbsOrigin.Z;
                    markerWaterCount++;
                }
                else if (name.StartsWith("df_water_rect_", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = name.Split('_');
                    // df_water_rect_<hx>_<hy>_<depth>_<id>
                    if (parts.Length >= 6 &&
                        float.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float hx) &&
                        float.TryParse(parts[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float hy) &&
                        float.TryParse(parts[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float depth))
                    {
                        float cx = ent.AbsOrigin.X;
                        float cy = ent.AbsOrigin.Y;
                        float sz = ent.AbsOrigin.Z;
                        AddWaterZone(cx - hx, cy - hy, sz - depth, cx + hx, cy + hy, sz + 8f, sz);
                        markerWaterCount++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log($"WATER_SWIM_INIT_ERR {ex.Message}");
        }

        Log($"WATER_SWIM_READY map={Server.MapName} hurtDisabled={hurtDisabled} swimmableZones={hurtConverted} nativeWater={nativeWaterCount} planeMarkers={markerWaterCount} globalPlaneZ={(globalWaterPlaneZ.HasValue ? globalWaterPlaneZ.Value.ToString("0.0") : "none")}");
    }

    private bool TrySampleWaterSurface(Vector feetPos, CCSPlayerPawn pawn, out float surfaceZ)
    {
        surfaceZ = float.NegativeInfinity;
        bool found = false;

        // 1. Check indexed swimmable water AABB spatial grid
        int gx = (int)MathF.Floor(feetPos.X / WaterGridCellSize);
        int gy = (int)MathF.Floor(feetPos.Y / WaterGridCellSize);
        if (waterSpatialGrid.TryGetValue((gx, gy), out List<int>? bucket))
        {
            for (int i = 0; i < bucket.Count; i++)
            {
                WaterZoneAabb z = waterZones[bucket[i]];
                if (feetPos.X >= z.MinX && feetPos.X <= z.MaxX &&
                    feetPos.Y >= z.MinY && feetPos.Y <= z.MaxY &&
                    feetPos.Z >= z.MinZ && feetPos.Z <= z.MaxZ)
                {
                    if (!found || z.SurfaceZ > surfaceZ)
                    {
                        surfaceZ = z.SurfaceZ;
                        found = true;
                    }
                }
            }
        }

        // 2. Check map-wide ocean plane if defined (e.g. Tide Prison)
        if (globalWaterPlaneZ.HasValue && feetPos.Z <= globalWaterPlaneZ.Value + 8f)
        {
            if (!found || globalWaterPlaneZ.Value > surfaceZ)
            {
                surfaceZ = globalWaterPlaneZ.Value;
                found = true;
            }
        }

        // 3. Native CS2 WaterLevel fallback (fixes CS2 stuck-on-bottom bug in ANY func_water!)
        float wl = pawn.WaterLevel;
        if (!found && wl >= 0.25f)
        {
            // Estimate surface Z from player height (~72u) and WaterLevel fraction (0..1 or 0..3)
            float estDepth = wl <= 1.05f ? wl * 72f : MathF.Min(72f, wl * 24f);
            surfaceZ = feetPos.Z + MathF.Max(34f, estDepth);
            found = true;
        }

        return found;
    }

    private bool IsPlayerProtectedFromWaterFallDamage(CCSPlayerController player)
    {
        if (!swimStates.TryGetValue(player.Slot, out PlayerSwimState? st)) return false;
        return st.InWater || (Server.CurrentTime - st.LastInWaterAt) <= 0.75f;
    }

    /// <summary>
    /// 64 Hz custom 3D swimming physics: eliminates CS2's stuck-on-seabed water bug,
    /// allows full 3D swim (WASD + look pitch + Space up + Ctrl dive), surface treading,
    /// and clean Space-bar ledge vaulting out of the water!
    /// </summary>
    private void TickWaterSwim(float now)
    {
        if (waterZones.Count == 0 && !globalWaterPlaneZ.HasValue)
        {
            // Still check native WaterLevel on players only when needed; fast path if no human alive
        }

        const float dt = 1f / 64f;
        foreach (CCSPlayerController player in GetHumanPlayers())
        {
            if (!player.PawnIsAlive)
            {
                if (swimStates.ContainsKey(player.Slot))
                    RestorePlayerSwimGravity(player);
                continue;
            }

            CCSPlayerPawn? pawn = player.PlayerPawn.Value;
            if (pawn == null || !pawn.IsValid || pawn.AbsOrigin == null) continue;

            // Skip players riding a zipline / noclip / ladder
            if (pawn.MoveType == MoveType_t.MOVETYPE_NOCLIP || pawn.MoveType == MoveType_t.MOVETYPE_LADDER)
            {
                if (swimStates.ContainsKey(player.Slot))
                    RestorePlayerSwimGravity(player);
                continue;
            }

            Vector pos = pawn.AbsOrigin;
            if (!TrySampleWaterSurface(pos, pawn, out float surfaceZ))
            {
                if (swimStates.TryGetValue(player.Slot, out PlayerSwimState? oldSt) && (oldSt.Swimming || oldSt.GravityOverridden || oldSt.InWater))
                {
                    RestorePlayerSwimGravity(player);
                    oldSt.InWater = false;
                }
                continue;
            }

            if (!swimStates.TryGetValue(player.Slot, out PlayerSwimState? st))
            {
                st = new PlayerSwimState();
                swimStates[player.Slot] = st;
            }

            bool wasInWater = st.InWater;
            st.InWater = true;
            st.LastInWaterAt = now;
            st.CurrentSurfaceZ = surfaceZ;

            float depth = surfaceZ - pos.Z;
            bool eyesNowSubmerged = (pos.Z + PlayerEyeOffsetZ) < surfaceZ;
            if (eyesNowSubmerged != st.EyesSubmerged)
            {
                st.EyesSubmerged = eyesNowSubmerged;
                SendUnderwaterOverlay(player, eyesNowSubmerged);
            }
            Vector curVel = pawn.AbsVelocity ?? new Vector(0f, 0f, 0f);

            // Splashdown cushioning: entering water from a high jump/bridge smoothly absorbs fall speed!
            if (!wasInWater && curVel.Z < -260f)
            {
                curVel = new Vector(curVel.X * 0.7f, curVel.Y * 0.7f, curVel.Z * 0.30f);
                pawn.Teleport(null, null, curVel);
            }

            bool shouldSwim = depth >= SwimDepthThreshold || pawn.WaterLevel >= 0.45f;
            if (!shouldSwim)
            {
                // Shallow wading (<30u deep): restore normal walking gravity
                if (st.GravityOverridden)
                    RestorePlayerSwimGravity(player);
                st.Swimming = false;
                continue;
            }

            // Active 3D Swimming!
            if (!st.GravityOverridden)
            {
                st.SavedGravity = pawn.GravityScale > 0.05f ? pawn.GravityScale : 1.0f;
                pawn.GravityScale = 0.0f;
                Utilities.SetStateChanged(pawn, "CBaseEntity", "m_flGravityScale");
                st.GravityOverridden = true;
            }
            st.Swimming = true;

            PlayerButtons btns = player.Buttons;
            QAngle eye = pawn.EyeAngles;
            float pitchRad = eye.X * MathF.PI / 180f;
            float yawRad = eye.Y * MathF.PI / 180f;

            float cp = MathF.Cos(pitchRad);
            float sp = MathF.Sin(pitchRad);
            float cy = MathF.Cos(yawRad);
            float sy = MathF.Sin(yawRad);

            // 3D look forward vector (Source pitch +down, -up) and horizontal right vector
            float fwdX = cp * cy;
            float fwdY = cp * sy;
            float fwdZ = -sp;
            float rightX = sy;
            float rightY = -cy;

            float inFwd = ((btns & PlayerButtons.Forward) != 0 ? 1f : 0f) - ((btns & PlayerButtons.Back) != 0 ? 1f : 0f);
            float inRight = ((btns & PlayerButtons.Moveright) != 0 ? 1f : 0f) - ((btns & PlayerButtons.Moveleft) != 0 ? 1f : 0f);
            bool wantUp = (btns & PlayerButtons.Jump) != 0;
            bool wantDown = (btns & PlayerButtons.Duck) != 0;

            float wishX = fwdX * inFwd + rightX * inRight;
            float wishY = fwdY * inFwd + rightY * inRight;
            float wishZ = fwdZ * inFwd;

            float wishHorizLen = MathF.Sqrt(wishX * wishX + wishY * wishY);
            if (wishHorizLen > 1f)
            {
                wishX /= wishHorizLen;
                wishY /= wishHorizLen;
            }

            float targetVx = wishX * SwimMaxSpeed;
            float targetVy = wishY * SwimMaxSpeed;
            float targetVz = wishZ * SwimMaxSpeed;

            if (wantUp)
                targetVz = MathF.Max(targetVz, SwimUpSpeed);
            else if (wantDown)
                targetVz = MathF.Min(targetVz, -SwimDiveSpeed);

            // Natural surface buoyancy & ledge-vault hop when near water surface!
            bool atSurface = depth <= FloatEyeClearance + 20f;
            if (atSurface)
            {
                if (wantUp && (now - st.LastSurfaceVaultAt) >= 0.55f)
                {
                    // Open-water Space hop stays gentle (315 u/s); pushing W + Space against a dock/platform
                    // (blocked horizontal motion) triggers a crisp ledge-mantle boost (425 u/s) to clear the lip!
                    st.LastSurfaceVaultAt = now;
                    if (st.GravityOverridden)
                    {
                        pawn.GravityScale = st.SavedGravity;
                        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_flGravityScale");
                        st.GravityOverridden = false;
                    }
                    float curHorizSpeed = MathF.Sqrt(curVel.X * curVel.X + curVel.Y * curVel.Y);
                    bool isDockMantle = inFwd > 0f && curHorizSpeed < 120f;
                    float vaultZ = isDockMantle ? LedgeMantleZ : SurfaceVaultZ;
                    float fwdPush = isDockMantle ? 195f : 125f;
                    float horizFwdX = cy * MathF.Max(0f, inFwd) * fwdPush;
                    float horizFwdY = sy * MathF.Max(0f, inFwd) * fwdPush;
                    Vector vaultVel = isDockMantle
                        ? new Vector(horizFwdX, horizFwdY, vaultZ)
                        : new Vector(
                            MathF.Abs(targetVx) > 20f ? targetVx * 1.05f + horizFwdX * 0.25f : (curVel.X + horizFwdX),
                            MathF.Abs(targetVy) > 20f ? targetVy * 1.05f + horizFwdY * 0.25f : (curVel.Y + horizFwdY),
                            vaultZ);
                    pawn.Teleport(new Vector(pos.X, pos.Y, pos.Z + (isDockMantle ? 6f : 3f)), null, vaultVel);
                    continue;
                }
                else if (!wantDown && targetVz >= -25f)
                {
                    // Gently hold player floating at comfortable chest/neck level on the surface (never flying into air!)
                    float surfaceErr = (surfaceZ - FloatEyeClearance) - pos.Z;
                    targetVz = Math.Clamp(surfaceErr * 4.5f, -60f, 95f);
                }
            }

            // Smooth acceleration toward target swim velocity, or water drag when coasting
            bool hasInput = inFwd != 0f || inRight != 0f || wantUp || wantDown;
            float blend = Math.Clamp((hasInput ? SwimAccel : SwimDrag) * dt, 0.05f, 0.45f);
            float nvx = curVel.X + (targetVx - curVel.X) * blend;
            float nvy = curVel.Y + (targetVy - curVel.Y) * blend;
            float nvz = curVel.Z + (targetVz - curVel.Z) * Math.Clamp(SwimAccel * dt, 0.08f, 0.45f);

            // Prevent flying above surface unless jumping
            if (depth <= FloatEyeClearance - 4f && nvz > 0f && !wantUp)
                nvz = 0f;

            // CRITICAL FIX for CS2's stuck-on-seabed bug:
            // When player wants to swim up while touching the underwater floor (FL_ONGROUND),
            // nudge Z + 2.5u so CS2 clears ground-glue and lets them swim smoothly back to the surface!
            bool onGround = ((uint)pawn.Flags & 1u) != 0; // FL_ONGROUND == 1
            if (onGround && (wantUp || nvz > 18f))
            {
                pawn.Teleport(new Vector(pos.X, pos.Y, pos.Z + 2.5f), null, new Vector(nvx, nvy, MathF.Max(nvz, 110f)));
            }
            else
            {
                pawn.Teleport(null, null, new Vector(nvx, nvy, nvz));
            }
        }
    }

    private void CmdWaterInfo(CCSPlayerController? player, CommandInfo command)
    {
        string pInfo = "none";
        if (player != null && player.IsValid && player.PlayerPawn.Value?.AbsOrigin is { } pos)
        {
            bool inW = TrySampleWaterSurface(pos, player.PlayerPawn.Value, out float sz);
            swimStates.TryGetValue(player.Slot, out PlayerSwimState? st);
            pInfo = $"pos=({pos.X:0.#},{pos.Y:0.#},{pos.Z:0.#}) inWater={inW} surfaceZ={(inW ? sz.ToString("0.#") : "n/a")} swimming={st?.Swimming ?? false} grav={player.PlayerPawn.Value.GravityScale:0.##} wl={player.PlayerPawn.Value.WaterLevel:0.##}";
        }
        command.ReplyToCommand($"[WaterSwim] zones={waterZones.Count} gridCells={waterSpatialGrid.Count} globalPlaneZ={(globalWaterPlaneZ.HasValue ? globalWaterPlaneZ.Value.ToString("0.#") : "none")} | {pInfo}");
    }
}
