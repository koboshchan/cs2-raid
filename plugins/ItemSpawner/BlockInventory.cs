using System;
using System.Collections.Generic;
using System.Linq;

public enum GridContainerKind
{
    Pockets,
    ChestRig,
    SafeBox,
    Backpack,
}

public enum AmmoTier
{
    Lv3 = 3, // Q3 Blue
    Lv4 = 4, // Q4 Purple
    Lv5 = 5, // Q5 Gold
    Lv6 = 6, // Q6 Red (AWP .338 Lapua Mag AP)
}

public sealed class GridItemInstance
{
    public required int InstanceId { get; init; }
    public required ItemSelection Spec { get; init; }
    public GridContainerKind Container { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
    public int Quantity { get; set; } = 1;
    // Non-stacking magazine ammo: each 1x1 item is 1 magazine holding 1..MagCapacity rounds
    public int MagRounds { get; set; } = 0;
    public int MagCapacity { get; set; } = 0;
    // For stashed firearms in Backpack (6x9): preserves exact loaded bullets & tier
    public int StashedClip1 { get; set; } = -1;
    public AmmoTier StashedAmmoTier { get; set; } = AmmoTier.Lv4;

    public int EffectiveValue()
    {
        if (PlayerBlockInventory.IsAmmo(this) && MagCapacity > 0)
        {
            if (MagRounds <= 0) return 0;
            return Math.Max(1, (int)Math.Round(Spec.Value * (double)MagRounds / MagCapacity));
        }
        return Spec.Value * Math.Max(1, Quantity);
    }
}

public sealed class GridContainer
{
    public GridContainerKind Kind { get; }
    public string Prefix { get; }
    public string DisplayName { get; }
    public int Cols { get; }
    public int Rows { get; }
    public int MaxUiSlots { get; }
    public bool SingleCellOnly { get; }
    public List<GridItemInstance> Items { get; } = new();

    public GridContainer(
        GridContainerKind kind,
        string prefix,
        string displayName,
        int cols,
        int rows,
        int maxUiSlots,
        bool singleCellOnly = false)
    {
        Kind = kind;
        Prefix = prefix;
        DisplayName = displayName;
        Cols = cols;
        Rows = rows;
        MaxUiSlots = maxUiSlots;
        SingleCellOnly = singleCellOnly;
    }

    public int TotalCells => Cols * Rows;
    public int UsedCells => Items.Sum(i => i.W * i.H);
    public int TotalValue => Items.Sum(i => i.EffectiveValue());
    public float TotalWeight => Items.Sum(i => i.Spec.WeightKg * Math.Max(1, i.Quantity));

    public bool CanPlace(int x, int y, int w, int h, int ignoreInstanceId = -1)
    {
        if (SingleCellOnly && (w != 1 || h != 1)) return false;
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Cols || y + h > Rows) return false;
        if (ignoreInstanceId < 0 && Items.Count >= MaxUiSlots) return false;

        foreach (GridItemInstance other in Items)
        {
            if (other.InstanceId == ignoreInstanceId) continue;
            bool overlap = x < other.X + other.W && x + w > other.X &&
                           y < other.Y + other.H && y + h > other.Y;
            if (overlap) return false;
        }
        return true;
    }

    public bool TryFindSpot(int w, int h, out int outX, out int outY, out int outW, out int outH, int ignoreInstanceId = -1)
    {
        if (SingleCellOnly && (w != 1 || h != 1))
        {
            outX = outY = outW = outH = 0;
            return false;
        }

        (int cw, int ch)[] orientations = w == h ? new[] { (w, h) } : new[] { (w, h), (h, w) };
        foreach (var (tw, th) in orientations)
        {
            for (int y = 0; y <= Rows - th; y++)
            {
                for (int x = 0; x <= Cols - tw; x++)
                {
                    if (CanPlace(x, y, tw, th, ignoreInstanceId))
                    {
                        outX = x; outY = y; outW = tw; outH = th;
                        return true;
                    }
                }
            }
        }
        outX = outY = outW = outH = 0;
        return false;
    }
}

public sealed class PlayerBlockInventory
{
    public const string MediShotItemId = "14020000003";

    public static readonly ItemSelection MediShotSpec = new(
        Id: MediShotItemId,
        Name: "Enhanced Injector",
        DisplayName: "Enhanced Injector",
        Model: "models/df_items_all/m_843b24a61a6c23ae.vmdl",
        Quality: 2,
        Section: "meds",
        GridW: 1,
        GridH: 1,
        Value: 55,
        WeightKg: 0.1f,
        CategoryTag: "MED",
        IconClass: "IC_m_843b24a61a6c23ae");

    private int nextInstanceId = 1;

    // Pockets: 4 independent 1x1 slots (only 1x1 items fit)
    public GridContainer Pockets { get; } = new(GridContainerKind.Pockets, "pkt", "POCKETS", 4, 1, 4, singleCellOnly: true);
    // Tactical Belt / Chest Rig: 4x2 (8 cells) — quick-use MediShots enabled
    public GridContainer ChestRig { get; } = new(GridContainerKind.ChestRig, "rig", "TACTICAL BELT", 4, 2, 8);
    // Safe Box: 2x2 (4 cells) — protected storage only
    public GridContainer SafeBox { get; } = new(GridContainerKind.SafeBox, "saf", "SAFE BOX", 2, 2, 4);
    // Field Backpack: 6x9 (54 cells, up to 36 items) — storage only
    public GridContainer Backpack { get; } = new(GridContainerKind.Backpack, "bag", "FIELD BACKPACK", 6, 9, 36);

    public IEnumerable<GridContainer> AllContainers
    {
        get
        {
            yield return Pockets;
            yield return ChestRig;
            yield return SafeBox;
            yield return Backpack;
        }
    }

    public GridContainer GetContainer(GridContainerKind kind) => kind switch
    {
        GridContainerKind.Pockets => Pockets,
        GridContainerKind.ChestRig => ChestRig,
        GridContainerKind.SafeBox => SafeBox,
        _ => Backpack,
    };

    public GridContainer? GetByPrefix(string prefix) => prefix switch
    {
        "pkt" => Pockets,
        "rig" => ChestRig,
        "saf" => SafeBox,
        "bag" => Backpack,
        _ => null,
    };

    public int TotalValue => AllContainers.Sum(c => c.TotalValue);
    public float TotalWeight => AllContainers.Sum(c => c.TotalWeight);
    public int UsedCells => AllContainers.Sum(c => c.UsedCells);
    public int TotalCells => AllContainers.Sum(c => c.TotalCells);

    public static bool IsMediShot(GridItemInstance item) =>
        IsMediShotId(item.Spec.Id);

    public static bool IsMediShotId(string? id) =>
        string.Equals(id, MediShotItemId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, "cs2_medishot", StringComparison.OrdinalIgnoreCase);

    public static bool IsAmmo(GridItemInstance item) => IsAmmoId(item.Spec.Id);

    public static bool IsAmmoId(string? id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("ammo_", StringComparison.OrdinalIgnoreCase);

    public static bool IsStashedGun(GridItemInstance item) => IsStashedGunId(item.Spec.Id);

    public static bool IsStashedGunId(string? id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith("gun_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Counts total carried rounds of a specific ammo item ID across Pockets + Tactical Belt + Backpack (NOT Safe Box).
    /// Each non-stacking 1x1 magazine item holds 1..MagCapacity rounds in MagRounds.
    /// </summary>
    public int CountCarriedAmmoRounds(string ammoItemId)
    {
        int total = 0;
        foreach (GridContainer c in new[] { Pockets, ChestRig, Backpack })
        {
            foreach (GridItemInstance it in c.Items)
            {
                if (string.Equals(it.Spec.Id, ammoItemId, StringComparison.OrdinalIgnoreCase))
                    total += Math.Max(0, it.MagRounds);
            }
        }
        return total;
    }

    /// <summary>
    /// Counts how many non-stacking 1x1 magazine items of a specific ammo ID are carried (Pockets + Belt + Backpack).
    /// </summary>
    public int CountCarriedAmmoMags(string ammoItemId)
    {
        int count = 0;
        foreach (GridContainer c in new[] { Pockets, ChestRig, Backpack })
        {
            foreach (GridItemInstance it in c.Items)
            {
                if (string.Equals(it.Spec.Id, ammoItemId, StringComparison.OrdinalIgnoreCase) && it.MagRounds > 0)
                    count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Adds ONE non-stacking 1x1 magazine item into Pockets -> Tactical Belt -> Backpack (NEVER stacks).
    /// </summary>
    public GridItemInstance? TryAddAmmoMag(ItemSelection ammoSpec, int rounds, int magCapacity)
    {
        if (rounds <= 0) return null;
        int cap = Math.Max(rounds, magCapacity);
        foreach (GridContainer c in new[] { Pockets, ChestRig, Backpack })
        {
            if (c.TryFindSpot(1, 1, out int x, out int y, out int w, out int h))
            {
                GridItemInstance inst = new()
                {
                    InstanceId = nextInstanceId++,
                    Spec = ammoSpec,
                    Container = c.Kind,
                    X = x,
                    Y = y,
                    W = w,
                    H = h,
                    Quantity = 1,
                    MagRounds = rounds,
                    MagCapacity = cap,
                };
                c.Items.Add(inst);
                return inst;
            }
        }
        return null;
    }

    /// <summary>
    /// Adds N non-stacking 1x1 full magazines (each occupies its own 1x1 cell). Returns mags placed.
    /// </summary>
    public int TryAddAmmoMags(ItemSelection ammoSpec, int magCount, int magSize)
    {
        if (magCount <= 0 || magSize <= 0) return 0;
        int placed = 0;
        for (int i = 0; i < magCount; i++)
        {
            if (TryAddAmmoMag(ammoSpec, magSize, magSize) != null)
                placed++;
            else
                break;
        }
        return placed;
    }

    /// <summary>
    /// Consumes rounds from carried non-stacking magazines (Backpack -> Belt -> Pockets, smallest partial mag first).
    /// Removes magazines cleanly once MagRounds hits 0.
    /// </summary>
    public int TryConsumeAmmoRounds(string ammoItemId, int rounds)
    {
        if (rounds <= 0) return 0;
        int remaining = rounds;
        foreach (GridContainer c in new[] { Backpack, ChestRig, Pockets })
        {
            while (remaining > 0)
            {
                GridItemInstance? target = null;
                foreach (GridItemInstance it in c.Items)
                {
                    if (!string.Equals(it.Spec.Id, ammoItemId, StringComparison.OrdinalIgnoreCase) || it.MagRounds <= 0)
                        continue;
                    if (target == null || it.MagRounds < target.MagRounds)
                        target = it;
                }
                if (target == null) break;

                int take = Math.Min(target.MagRounds, remaining);
                target.MagRounds -= take;
                remaining -= take;
                if (target.MagRounds <= 0)
                    c.Items.Remove(target);
            }
        }
        return rounds - remaining;
    }

    public GridItemInstance? TryAddStashedGun(ItemSelection gunSpec, int clip1, AmmoTier tier)
    {
        if (Backpack.TryFindSpot(gunSpec.GridW, gunSpec.GridH, out int x, out int y, out int w, out int h))
        {
            GridItemInstance inst = new()
            {
                InstanceId = nextInstanceId++,
                Spec = gunSpec,
                Container = GridContainerKind.Backpack,
                X = x,
                Y = y,
                W = w,
                H = h,
                Quantity = 1,
                StashedClip1 = clip1,
                StashedAmmoTier = tier,
            };
            Backpack.Items.Add(inst);
            return inst;
        }
        return null;
    }

    /// <summary>
    /// Counts MediShots in Pockets + Tactical Belt ONLY (Backpack &amp; Safe Box are storage-only).
    /// Syncs directly to CS2 native weapon_healthshot ([X] key).
    /// </summary>
    public int CountQuickUseMediShots()
    {
        int total = 0;
        foreach (GridItemInstance it in Pockets.Items)
            if (IsMediShot(it)) total += Math.Max(1, it.Quantity);
        foreach (GridItemInstance it in ChestRig.Items)
            if (IsMediShot(it)) total += Math.Max(1, it.Quantity);
        return total;
    }

    public bool TryConsumeQuickUseMediShot()
    {
        foreach (GridContainer c in new[] { Pockets, ChestRig })
        {
            for (int i = c.Items.Count - 1; i >= 0; i--)
            {
                GridItemInstance it = c.Items[i];
                if (!IsMediShot(it)) continue;
                if (it.Quantity > 1)
                {
                    it.Quantity--;
                }
                else
                {
                    c.Items.RemoveAt(i);
                }
                return true;
            }
        }
        return false;
    }

    public GridItemInstance? TryAddMediShot(out GridContainerKind placedIn)
    {
        foreach (GridContainer c in new[] { Pockets, ChestRig, Backpack })
        {
            if (c.TryFindSpot(1, 1, out int x, out int y, out int w, out int h))
            {
                GridItemInstance inst = new()
                {
                    InstanceId = nextInstanceId++,
                    Spec = MediShotSpec,
                    Container = c.Kind,
                    X = x,
                    Y = y,
                    W = w,
                    H = h,
                    Quantity = 1,
                };
                c.Items.Add(inst);
                placedIn = c.Kind;
                return inst;
            }
        }
        placedIn = GridContainerKind.Backpack;
        return null;
    }

    public GridItemInstance? FindByInstanceId(int id)
    {
        foreach (GridContainer c in AllContainers)
        {
            GridItemInstance? found = c.Items.FirstOrDefault(i => i.InstanceId == id);
            if (found != null) return found;
        }
        return null;
    }

    public GridItemInstance? TryAddAt(ItemSelection spec, GridContainerKind kind, int x, int y, int w, int h, int quantity = 1, int magRounds = 0, int magCapacity = 0)
    {
        if (kind == GridContainerKind.SafeBox && IsStashedGunId(spec.Id)) return null;
        GridContainer c = GetContainer(kind);
        if (!c.CanPlace(x, y, w, h)) return null;
        bool isAmmo = IsAmmoId(spec.Id);
        int rounds = isAmmo ? Math.Max(1, magRounds > 0 ? magRounds : quantity) : 0;
        int cap = isAmmo ? Math.Max(rounds, magCapacity > 0 ? magCapacity : rounds) : 0;
        GridItemInstance inst = new()
        {
            InstanceId = nextInstanceId++,
            Spec = spec,
            Container = c.Kind,
            X = x,
            Y = y,
            W = w,
            H = h,
            Quantity = isAmmo ? 1 : Math.Max(1, quantity),
            MagRounds = rounds,
            MagCapacity = cap,
        };
        c.Items.Add(inst);
        return inst;
    }

    public GridItemInstance? TryAddTo(ItemSelection spec, GridContainerKind kind)
    {
        GridContainer c = GetContainer(kind);
        if (c.TryFindSpot(spec.GridW, spec.GridH, out int x, out int y, out int w, out int h))
        {
            GridItemInstance inst = new()
            {
                InstanceId = nextInstanceId++,
                Spec = spec,
                Container = c.Kind,
                X = x,
                Y = y,
                W = w,
                H = h,
                Quantity = 1,
            };
            c.Items.Add(inst);
            return inst;
        }
        return null;
    }

    public GridItemInstance? TryAutoAdd(ItemSelection spec, int quantity = 1, int magRounds = 0, int magCapacity = 0)
    {
        int qty = Math.Max(1, quantity);
        if (IsAmmoId(spec.Id))
        {
            int rds = magRounds > 0 ? magRounds : qty;
            int cap = magCapacity > 0 ? magCapacity : rds;
            return TryAddAmmoMag(spec, rds, cap);
        }

        GridContainer[] order = IsStashedGunId(spec.Id)
            ? new[] { Backpack }
            : (spec.Quality >= 6 && spec.GridW == 1 && spec.GridH == 1)
                ? new[] { SafeBox, Pockets, ChestRig, Backpack }
                : new[] { Pockets, ChestRig, Backpack, SafeBox };

        foreach (GridContainer c in order)
        {
            if (c.TryFindSpot(spec.GridW, spec.GridH, out int x, out int y, out int w, out int h))
            {
                GridItemInstance inst = new()
                {
                    InstanceId = nextInstanceId++,
                    Spec = spec,
                    Container = c.Kind,
                    X = x,
                    Y = y,
                    W = w,
                    H = h,
                    Quantity = qty,
                };
                c.Items.Add(inst);
                return inst;
            }
        }
        return null;
    }

    public bool TryMove(GridItemInstance item, GridContainerKind targetKind, int x, int y, out string message)
    {
        if (targetKind == GridContainerKind.SafeBox && IsStashedGun(item))
        {
            message = "Weapons cannot be placed inside the 2x2 Safe Box.";
            return false;
        }
        GridContainer src = GetContainer(item.Container);
        GridContainer dst = GetContainer(targetKind);
        if (dst.SingleCellOnly && (item.W != 1 || item.H != 1))
        {
            message = $"Pockets hold 1x1 items only ({item.Spec.DisplayName} is {item.W}x{item.H}).";
            return false;
        }

        int ignore = src == dst ? item.InstanceId : -1;

        if (dst.CanPlace(x, y, item.W, item.H, ignore))
        {
            if (src != dst)
            {
                src.Items.Remove(item);
                dst.Items.Add(item);
                item.Container = targetKind;
            }
            item.X = x;
            item.Y = y;
            message = $"Moved {item.Spec.DisplayName} to {dst.DisplayName} [{x},{y}].";
            return true;
        }
        if (!dst.SingleCellOnly && item.W != item.H && dst.CanPlace(x, y, item.H, item.W, ignore))
        {
            if (src != dst)
            {
                src.Items.Remove(item);
                dst.Items.Add(item);
                item.Container = targetKind;
            }
            (item.W, item.H) = (item.H, item.W);
            item.X = x;
            item.Y = y;
            message = $"Moved & rotated {item.Spec.DisplayName} to {dst.DisplayName} [{x},{y}].";
            return true;
        }

        message = $"Cannot fit {item.Spec.DisplayName} ({item.W}x{item.H}) at {dst.DisplayName} [{x},{y}].";
        return false;
    }

    public bool TryRotate(GridItemInstance item, out string message)
    {
        if (item.W == item.H)
        {
            message = $"{item.Spec.DisplayName} is square ({item.W}x{item.H}).";
            return false;
        }
        GridContainer c = GetContainer(item.Container);
        int nw = item.H, nh = item.W;
        if (c.CanPlace(item.X, item.Y, nw, nh, item.InstanceId))
        {
            item.W = nw;
            item.H = nh;
            message = $"Rotated {item.Spec.DisplayName} to {nw}x{nh}.";
            return true;
        }
        for (int y = 0; y <= c.Rows - nh; y++)
        {
            for (int x = 0; x <= c.Cols - nw; x++)
            {
                if (c.CanPlace(x, y, nw, nh, item.InstanceId))
                {
                    item.X = x;
                    item.Y = y;
                    item.W = nw;
                    item.H = nh;
                    message = $"Rotated {item.Spec.DisplayName} to {nw}x{nh} at [{x},{y}].";
                    return true;
                }
            }
        }
        message = $"No space in {c.DisplayName} to rotate {item.Spec.DisplayName} to {nw}x{nh}.";
        return false;
    }

    public bool TryToggleSafeBox(GridItemInstance item, out string message)
    {
        if (IsStashedGun(item))
        {
            message = "Weapons cannot be placed inside the 2x2 Safe Box.";
            return false;
        }
        GridContainerKind target = item.Container == GridContainerKind.SafeBox
            ? GridContainerKind.Backpack
            : GridContainerKind.SafeBox;
        GridContainer dst = GetContainer(target);
        if (dst.TryFindSpot(item.W, item.H, out int x, out int y, out int w, out int h))
        {
            GetContainer(item.Container).Items.Remove(item);
            item.Container = target;
            item.X = x;
            item.Y = y;
            item.W = w;
            item.H = h;
            dst.Items.Add(item);
            message = $"Moved {item.Spec.DisplayName} to {dst.DisplayName}.";
            return true;
        }
        message = $"{dst.DisplayName} has no free {item.W}x{item.H} space.";
        return false;
    }

    public void AutoPack(GridContainerKind kind)
    {
        GridContainer c = GetContainer(kind);
        List<GridItemInstance> snapshot = c.Items
            .OrderByDescending(i => i.W * i.H)
            .ThenByDescending(i => i.Spec.Quality)
            .ThenByDescending(i => i.EffectiveValue())
            .ToList();
        c.Items.Clear();
        foreach (GridItemInstance item in snapshot)
        {
            if (c.TryFindSpot(item.W, item.H, out int x, out int y, out int w, out int h))
            {
                item.X = x; item.Y = y; item.W = w; item.H = h;
                c.Items.Add(item);
            }
            else
            {
                c.Items.Add(item);
            }
        }
    }

    public bool Remove(GridItemInstance item) => GetContainer(item.Container).Items.Remove(item);

    public void Clear()
    {
        Pockets.Items.Clear();
        ChestRig.Items.Clear();
        SafeBox.Items.Clear();
        Backpack.Items.Clear();
    }
}
