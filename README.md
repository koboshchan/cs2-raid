# DFCS (`koboshchan/dfcs`)

Counter-Strike 2 **Delta Force: Hazard Operations** extraction game mode — CounterStrikeSharp server plugins, tactical grid inventory, true DF ballistics, animated loot containers, operator abilities, and SSG wallet integration, built to run on Spaceport ([koboshchan/dfcs-map](https://github.com/koboshchan/dfcs-map)).

> [!NOTE]
> **Branches:** Active development (`ItemSpawner 1.8.1`) lives on `dev`; the live VAC-secured public server build (`ItemSpawner 1.6.1`) is tracked on `prod-1.6`; `main` holds the container build baseline and documentation.

## What Makes DFCS Different

Instead of thin chat-menu wrappers over stock CS2 rules, DFCS implements the core extraction-shooter loop natively inside Source 2 and Panorama:

- **Full Raid Lifecycle (`plugins/ItemSpawner/RaidLoop.cs`)** — Spectator squad lobby (`Solo` / `Duo` with friendly-fire blocking & teammate highlights), operator selection, pre-deploy Armory prep, 5-second deploy freeze, 35-minute active raid clock (starting only after deploy freeze), dynamic intact/broken bridge roll, 4 physical extraction levers (pull any 2 to open the 5-minute Central Square Helipad extraction), and post-raid map reset without disconnecting players.
- **True Delta Force Ballistics & Ammo System (`AmmoSystem.cs`, `RaidLoop.cs`)** — 200 base HP, Lv4/Lv5/Lv6 armor tiers (100/125/150 DUR), hitgroup-aware penetration (`Ammo < Armor` = 0% HP + armor shred, `Ammo == Armor` = 55% HP, `Ammo > Armor` = 100% HP), 9 calibers with 60/20 stacking, strict no-mixing reloads, stowed-gun `UNLOAD AMMO`, and a Hold-`[R]` 3-tier radial ammo wheel showing exact round counts.
- **Tactical Grid Inventory & Container Search (`BlockInventory.cs`, `ContainerSystem.cs`)** — Pockets (`4x1`), Tactical Belt (`4x2`), Safe Box (`2x2`), and Backpack (`6x9`) with click-to-move, rotation, 20-tick split-stack slider, dead-operator corpse looting, line-of-sight wall checks (`Trace.TraceShape`), and 47 animated container types (300 Spaceport spawns) backed by Delta Force's `TagFilterMain`/`TagFilterSub` loot categories.
- **4-Tab Armory & SSG Wallet (`ArmoryUi.cs`, `SsgWallet.cs`)** — `RIFLES & SNIPERS`, `SMGs & HEAVY`, `PISTOLS`, and `AMMO & MEDS` tabs with mixed-level ammo purchasing, `Enhanced Injector`, Lv4/Lv5/Lv6 `ARMOUR`, scrollable `SUPPLY CART`, and live `ssg200x` OAuth wallet debits/extraction credits (plus `RAID_LOCAL_SSG_MODE=1` for local dev testing).
- **Delta Force Operators (`plugins/DeltaOps/`)** — Four playable operators (`D-Wolf`, `Stinger`, `Luna`, `Vyron`) with SOL cooldowns, middle-mouse ability triggers, and bonemerge scanner highlights.

## Repository Layout

| Path | Purpose |
| --- | --- |
| `plugins/ItemSpawner/` | Core extraction mode plugin (`ItemSpawnerPlugin.cs`, `RaidLoop.cs`, `ArmoryUi.cs`, `BlockInventory.cs`, `AmmoSystem.cs`, `ContainerSystem.cs`, `BridgeState.cs`, `SsgWallet.cs`, `ItemCatalog.cs`) and static Spaceport specs (`containers_spec.json`, `bridge_states.json`, `item-vmdl-manifest.json`). |
| `plugins/DeltaOps/` | Operator ability plugin (`DeltaOpsPlugin.cs`, `DeltaOpsConfig.cs`, `config.example.json`). |
| `plugins/RaidPlugin/` | Pure C# extraction rules model and unit tests (`tests/RaidState.Tests.csproj`). |
| `backend/` | TypeScript SSG bridge service and unit tests. |
| `config/` | Weapon/item price tables (`prices.json`) and baseline raid configuration (`raid.json`). |
| `docs/` | SSG App API contract (`docs/ssg-app-api.md`) and server file architecture (`docs/server-files.md`). |
| `Dockerfile` / `docker-compose.yml` | Multi-stage reproducible plugin builds, backend container, and CS2 server image definition. |

## Quick Start

### Build `ItemSpawner` Locally (.NET 10)

Point `CSS_API_DIR` at your CounterStrikeSharp `api` directory containing `CounterStrikeSharp.API.dll`:

```powershell
dotnet build plugins/ItemSpawner/ItemSpawner.csproj -c Release `
  -p:CSS_API_DIR="<path-to-counterstrikesharp>/api"
```

### Reproducible Docker Artifact Builds (Linux AMD64)

```bash
# Build DeltaOps plugin artifact
docker build --platform=linux/amd64 --target deltaops-artifacts --output type=local,dest=/tmp/dfcs-deltaops .

# Build RaidPlugin artifact + run all 19 rules checks
docker build --platform=linux/amd64 --target raid-artifacts --output type=local,dest=/tmp/dfcs-raidplugin .

# Build & test the TypeScript backend
docker build --target backend -t dfcs-backend:local .
```

### Player Commands

| Command | Action |
| --- | --- |
| `!lobby` / `!team` / `!ready` | Open Spectator Squad Lobby, form Solo/Duo squads, or toggle Ready |
| `!buy` / `!armory` | Open the 4-tab Armory (available during pre-deploy Prep or dev testing) |
| `!inv` / `B` | Open Tactical Grid Inventory (stack, split, rotate, unload stowed guns) |
| `[E]` on container / corpse | Open Container Search UI (requires unobstructed line of sight) |
| Hold `[R]` | Open 3-tier radial ammo selector for the equipped weapon |
| `!link` / `!balance` | Link or refresh your `ssg200x` wallet |

> [!IMPORTANT]
> **Environment & Secrets:** Copy `.env.example` to `.env` for Docker deployments and keep `SERVER_PASSWORD`, `RCON_PASSWORD`, `BRIDGE_TOKEN`, GSLT, and SSG OAuth credentials out of Git. Set `RAID_LOCAL_SSG_MODE=1` on local `-insecure` dev servers to use an offline `$50,000` test wallet.

## Companion Repository

- **[koboshchan/dfcs-map](https://github.com/koboshchan/dfcs-map)** — Spaceport Source 2 map sources, Panorama XML/CSS UI files, container/loot JSON specs, and the `PackReplace` VPK packaging pipeline.
