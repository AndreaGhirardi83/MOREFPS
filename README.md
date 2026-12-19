# More FPS — source (Visual Studio solution, 14 December 2026)

Cities: Skylines 1 mod that raises fps when the game is limited by the CPU's main thread (draw calls).
Former name: "Culling Intelligente". The binary is installed as
`%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\CullingIntelligente\CullingIntelligente.dll`
(old file name kept so the old copy is overwritten in place); the assembly is `MoreFPS`.
`installed_dll_md5.txt` is the MD5 of the binary built from exactly these sources.

## What it does
- **Size culling**: props, decals, IMT markings, trees, networks, shadows that are only a few pixels on screen
  (thresholds in 4K pixels, scaled to the real screen height and real camera FOV) are not drawn.
- **Occlusion culling**: worker threads rasterize a 512x288 depth buffer from simplified occluders
  (inner boxes of buildings from a voxel visibility analysis, terrain columns, large Procedural Objects,
  flat Ploppable Asphalt surfaces); the main thread tests objects against it in Harmony prefixes.
- Auto-pause when it would cost more than it saves; manual A/B test; statistics panel (UUI button).

## Files
| File | Content |
|---|---|
| `MoreFPS.sln` | Visual Studio solution (open this) |
| `Directory.Build.props` | shared settings: game and Workshop paths, compile against the game's own libraries |
| `Directory.Build.targets` | always optimized, no debug files (also in the Debug configuration) |
| `MoreFPS.Reference\` | step 1: core without integrations, only used to compile them (assembly `MoreFPS`, never installed) |
| `MoreFPS.PO\`, `MoreFPS.IMT\` | step 2: the two integration assemblies |
| `MoreFPS\` | step 3: the mod, with the two integrations embedded. Output `MoreFPS\bin\<Configuration>\MoreFPS.dll` |
| `Source\Culling.cs` | `Settings`, `Mod` (IUserMod, options page), `Loading` (LoadingExtensionBase), `Cull` (size culling), `MoreFpsBehaviour` (per-frame work, A/B, on-screen stats) |
| `Source\Occlusione.cs` | `Occlusion`: occluder collection, worker jobs, object tests, building shape analysis and disk cache |
| `Source\OccCore.cs` | `OccCore` (software rasterizer, depth pyramid, tests) and `OccMesh` (voxel grid, visibility interior, box selection/growth/verification) |
| `Source\PoCull.cs` | Procedural Objects integration → assembly `MoreFPS.PO` |
| `Source\ImtCull.cs` | Intersection Marking Tool integration → assembly `MoreFPS.IMT` |
| `Source\Pannello.cs` | `Panel`: in-game panel |
| `Source\Patch.cs` | `Patch`: Harmony patches (CitiesHarmony.API), priorities, check of other mods' patches, loading of the PO/IMT integrations |
| `stylecop.json`, `GlobalSuppressions.cs` | StyleCop settings, as in algernon's mods |

Comments are in English. Identifiers (class, method and variable names) are still in Italian, the author's language; all texts shown in game and all files the mod writes are in English.

## Build
Open `MoreFPS.sln` in Visual Studio 2022 or later and build the solution (Build > Build Solution).
Needs a .NET SDK (Visual Studio workload ".NET desktop development") and, the first time, internet access for the two
NuGet packages (as in algernon's mods, template github.com/algernon-A/EightyOne2): `CitiesHarmony.API` 2.2.0 (Harmony,
the standard way) and `StyleCop.Analyzers` 1.1.118 (style warnings only). `NuGet.Config` next to the solution names nuget.org as source,
so the restore works even where the user NuGet settings list no source. No .NET Framework targeting pack: `Directory.Build.props` sets `FrameworkPathOverride` to the game's `Cities_Data\Managed`, so the mod
is compiled against the **game's own** `mscorlib` 2.0 and libraries. Building against .NET 4 makes the game fail to load the mod.

Paths: default Steam folder `C:\Program Files (x86)\Steam`. If the game or the Workshop items are elsewhere, change
`SteamPath` (or `ManagedPath`, `PoPath`, `ImtPath`) in `Directory.Build.props`, or pass them on the command line.

Command line (any OS with the .NET SDK):
`dotnet build MoreFPS.sln -c Release -p:ManagedPath=<...\Cities_Data\Managed> -p:PoPath=<PO folder> -p:ImtPath=<IMT folder>`

Three steps, in this order (the solution handles it):
1. `MoreFPS.Reference`: core with no reference to PO or IMT;
2. `MoreFPS.PO` (PoCull.cs, references core + ProceduralObjects.dll) and `MoreFPS.IMT` (ImtCull.cs, references core + IntersectionMarkingTool.dll);
3. `MoreFPS`: core again, with the two integration assemblies embedded as resources. They are loaded with `Assembly.Load(byte[])`
   only when PO / IMT are present, so the mod never references a missing assembly.

Install (game closed), into `%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\CullingIntelligente\`:
`MoreFPS\bin\<Configuration>\MoreFPS.dll` copied as `CullingIntelligente.dll`, and `CitiesHarmony.API.dll` from the same folder.
Not `CitiesHarmony.Harmony.dll`: the Workshop mod "Harmony" (2040656402) provides Harmony at runtime.
`dotnet build ... -p:Deploy=true` does this copy after the build (off by default; only with the game closed).

Until 14 December 2026 the mod was built with Mono `mcs` (`tests\legacy_build_mcs.sh`); `installed_dll_md5.txt` is the MD5
of that build. The Visual Studio build has exactly the same types, fields, methods, references and embedded
resources (checked by reflection), but a different binary, so a different MD5.

Harmony (revision 25, 15 December 2026): referenced at compile time through the `CitiesHarmony.API` NuGet package, the
standard for CS1 mods. `Mod.OnEnabled` calls `HarmonyHelper.DoOnHarmonyReady` (asks to subscribe to the "Harmony" mod if it
is missing); patches are applied when a city is loaded, only if `HarmonyHelper.IsHarmonyInstalled`, and removed when it is
unloaded (`UnpatchAll` with this mod's id). The legacy `mcs` script does not handle the NuGet packages any more.

Revision 27 (17 December 2026):
- Occlusion overlay (Ctrl+Shift+V) coloured by the closest occluder: red terrain, blue buildings, yellow Procedural Objects.
  (A finer terrain rule along roads, revision 26, was tested in game and gave no measurable gain: not kept then; it
  comes back, made safe, in revision 28.)

Revision 28 (19 December 2026): full code review (several rounds, the last one finding nothing) and cleanup.
- Problem icons: a road segment or node with a problem icon is never skipped (the game draws the icon inside the same
  call); a building that was remembered hidden is checked again when it gets an icon (the icon state is read once).
- IMT trees along a road are counted as drawn content of the segment, so they no longer disappear with a "lanes only" road.
- Sun direction that cannot be computed: shadows are treated as unknown (conservative) instead of absent.
- An invalid (NaN) depth in the projected-box test means "visible".
- After occlusion is stopped and restarted, or a new city is loaded: a job started before is discarded, never read; the
  terrain-height, small-shadow terrain and network-node memories of the previous map are cleared; a building-shape
  analysis of the previous city can no longer publish its result (generation check and writes under the same lock).
- A/B test: the setting saved and restored is the one from before the test (also if the test is interrupted, the city
  is unloaded or the settings are reloaded); a change made during the test applies after it (the panel button reads
  "Culling after test: ON/off"); Ctrl+Shift+K is ignored during the test; the ON phases wait for the terrain occluder.
- The panel saves a change made less than one second before it is closed.
- Removed code that nothing used any more (unused overloads, an array that was never read, leftover test fields).
- Terrain along roads: the finer rule of revision 26 is back (16 m sub-cells lowered only where a network that cuts the
  terrain really passes), now built on top of revision 25: the 64 m cells and the 256 m blocks use exactly the rule of
  revision 25, and every 16 m sub-cell is at least as high as with it (every occluder height is at least that of
  revision 25). The walls between sub-cells are all drawn, so the restored steps leave no gaps in the buffer. The first
  terrain pass after loading uses the rule of revision 25 (ready as fast as before); a second pass refines the cells
  with roads. While the map has a terrain-cutting segment whose box is wider than 320 m along x or z (only with
  mods: the game splits roads every 100 m) the finer rule is off; the statistics panel says so.

## Data written by the mod
- Settings: `%LOCALAPPDATA%\Colossal Order\Cities_Skylines\MoreFPS.cfg`
- Data folder `%LOCALAPPDATA%\Colossal Order\Cities_Skylines\MoreFPS\`: `shape_cache.bin` (shape cache, version 3),
  `never_occluders.txt` (user list: buildings / PO that must never hide anything), and with Diagnostics on:
  `building_shapes.csv`, `excluded_buildings.csv`, `po_shapes.csv`, `debug_models\`; with Statistics on: `occlusion_log_v8.csv`.
- Game log (`output_log.txt`): lines starting with `[More FPS]`, including one status line per city load.

## tests/
Stand-alone test programs used during development (Mono, outside the game): type scans with and without PO/IMT,
loading of the integration assemblies from file and from bytes, per-method IL dump for comparing builds,
property test of the box selection (random shapes), full shape pipeline test (boxes never outside the solid),
coverage comparison of box criteria, shape cache compaction test, rasterizer edge test, unused-method finder.
They reference build-machine paths; adapt before use.

## License
MIT, see `LICENSE.txt`. Copyright (c) 2026 Andrea Ghirardi.
