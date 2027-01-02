# More FPS — source (Visual Studio solution, 14 December 2026)

Cities: Skylines 1 mod that raises fps when the game is limited by the CPU's main thread (draw calls).
Former name: "Culling Intelligente". The binary is installed as
`%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\CullingIntelligente\CullingIntelligente.dll`
(old file name kept so the old copy is overwritten in place); the assembly is `MoreFPS`.
`installed_dll_md5.txt` is the MD5 of the binary in use on the author's PC: at the moment revision 36.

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
| `Source\Occlusion.cs` | `Occlusion`: occluder collection, worker jobs, object tests, building shape analysis and disk cache |
| `Source\ViewTest.cs` | [revision 30] faster view test: prepared camera planes and the transpiler on `CameraInfo.Intersect` |
| `Source\ShadowBase.cs` | [revision 29c] base of an object's shadow on the terrain (march along the light over a lower bound of the terrain), shared with `tests\ShadowBaseTest` |
| `Source\ModVersion.cs` | [revision 33] version number, title and author |
| `Source\OccCore.cs` | `OccCore` (software rasterizer, depth pyramid, tests) and `OccMesh` (voxel grid, visibility interior, box selection/growth/verification) |
| `Source\PoCull.cs` | Procedural Objects integration → assembly `MoreFPS.PO` |
| `Source\ImtCull.cs` | Intersection Marking Tool integration → assembly `MoreFPS.IMT` |
| `Source\Panel.cs` | `Panel`: in-game panel |
| `Source\Patch.cs` | `Patch`: Harmony patches (CitiesHarmony.API), priorities, check of other mods' patches, loading of the PO/IMT integrations |
| `stylecop.json`, `GlobalSuppressions.cs` | StyleCop settings, as in algernon's mods |

Everything is in English: names of files, classes, methods and variables, comments, texts shown in game and files the mod writes.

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
- Occlusion overlay (Ctrl+Shift+Alt+L since revision 34) coloured by the closest occluder: red terrain, blue buildings, yellow Procedural Objects.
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
- The panel saves a change made less than one second before it is closed (since revision 39 the panel writes only when it is closed).
- Removed code that nothing used any more (unused overloads, an array that was never read, leftover test fields).
- Terrain along roads: the finer rule of revision 26 is back (16 m sub-cells lowered only where a network that cuts the
  terrain really passes), now built on top of revision 25: the 64 m cells and the 256 m blocks use exactly the rule of
  revision 25, and every 16 m sub-cell is at least as high as with it (every occluder height is at least that of
  revision 25). The walls between sub-cells are all drawn, so the restored steps leave no gaps in the buffer. The first
  terrain pass after loading uses the rule of revision 25 (ready as fast as before); a second pass refines the cells
  with roads. While the map has a terrain-cutting segment whose box is wider than 320 m along x or z (only with
  mods: the game splits roads every 100 m) the finer rule is off; the statistics panel says so.

Revision 29 (21 December 2026): distant buildings drawn twice.
- Far away the game draws the buildings of a 384 m square as one merged block of LOD models. When another layer of the
  same square is still near (typically props visible from very far, e.g. with Prop Control's adaptive visibility or
  Ploppable Asphalt), the game walks every building of the square one by one to draw its props, and each building also
  draws its own LOD model again, on top of the same model already in the block. Measured in game: 1874 such second
  copies per frame in a wide view. Now, only inside that walk, a building whose layer is drawn by the block of its square
  in that frame and whose model the game put into the block (`CanUseGroupMesh`) does not draw its LOD model a second
  time; props, problem icons, buildings that are upgrading or collapsed, and the full model (if visible at that
  distance) go the game's way. Option "Do not draw a second time the distant buildings already in the merged block"
  (panel and ESC options, on by default, part of "Culling enabled" and of the A/B test); the statistics show how many
  LOD models per frame are not drawn a second time.
- Parked vehicles (revision 28c, added on top of revision 29): the game's own checks (created flag, render distance of
  500-700 m) run before the occlusion test, as for moving vehicles. Before, every parked vehicle of the 2 km frustum box
  was tested and counted as hidden, also the ones the game skips anyway (1182 at 4-7 km in one test): main-thread time
  and statistics saved, nothing drawn differently.
- Walking citizens (revision 28c): the same fix. The game's Character flag and its render distance (at most 800 m at the
  default level of detail) are checked before the occlusion test, with 10 m of margin for the smoothed position.
- Shadows on embankments and steep slopes (revision 29c): an object outside the screen or behind something is hidden only
  if its shadow is hidden too, but the shadow was followed only down to the bottom of the object (for Procedural Objects
  and large props: the terrain under them minus a 15% slope). On a river bank, an embankment or a steep slope the real
  shadow keeps going down and lands lower and farther away: trees just outside the screen were hidden and their shadow,
  visible in the image, disappeared. Now every object tested with its shadow (trees, buildings, props, Procedural
  Objects, networks, vehicles, citizens, terrain patches, 64 m cells, 384 m areas, distant blocks) marches along the
  light over a lower bound of the terrain (the terrain occluder cells, 16/64/256 m, or a reserve grid computed on
  request when the occluder is off or a cell is excluded) and takes as the base of its shadow the lowest height any
  ray from the box can land on (proof in `Source/ShadowBase.cs`, random-terrain test in `tests/ShadowBaseTest`). The
  result of each box is kept until the light or the terrain changes. Near drops slightly fewer objects are hidden, but
  shadows no longer disappear. No new setting. The quick cylinder test, run for every object tested with its shadow,
  first tries a wide base kept per 64 m cell (the lowest terrain bound within 320 m, valid for objects up to 64 m wide
  with a shadow shorter than 250 m, independent of the light): one array read; only if that does not hide the object
  the exact base is looked up.

Revision 30 (23 December 2026): faster "inside the view" test.
- The game asks `RenderManager.CameraInfo.Intersect` for every tree, prop, building, road, intersection, vehicle and
  block it examines; each call copies the six camera planes by value several times. The planes are now prepared once
  per camera update (shadow offset included) and the two `Intersect` methods answer at their start
  (`Source\ViewTest.cs`, a transpiler that keeps the game's code whole after it). The answer is the game's: near a
  border, within the rounding margin, or with values that are not normal numbers, the original code runs. Camera data
  changed by another mod after the game are noticed before each manager draws and prepared again. Option "Faster test of
  what is inside the view (same result)" (panel and ESC options, on by default); status in the load line ("view test").

Revision 31 (24 December 2026): two checks made cheaper, same picture.
- Large distant blocks (about 2 km, 5 x 5 squares): their bounds were found again at every frame by walking the layer
  lists of the 25 squares. They are now remembered until the game rebuilds one of those squares (a prefix on
  `RenderGroup.UpdateMesh`, the only place where the game writes them); without that hook they are walked as before.
- Visible roads: the segment was measured again at every frame before looking at the "seen a moment ago" memory; the
  memory is now looked at first. Both answers draw the road whole, so the order does not change the result.

Revision 32 (24 December 2026): final touches.
- The "too small" rule of roads and intersections and the lane skip, done for every segment at every frame, are about twice as
  fast: the same operations on single numbers instead of calls to Unity's `Bounds` and `Vector3`, and the lane data of a network
  found by index instead of in a dictionary. Same answers to the last bit (`tests/NetworkSizeCompare`).
- Decals and IMT markings at or above the height of the camera skipped occlusion together with the size rule (whose formula
  does not hold there): now only the size rule is skipped, so on a high road they too are hidden behind a building.
- Ten leftovers of earlier revisions removed (fields and parameters nothing read, a loop that never ran). No other change.

Revision 33 (25 December 2026): corrections for other PCs. What is hidden and how does not change.
- `never_occluders.txt` was ignored in the first city loaded after the start of the game: it was read before the data folder was known.
- Keys: V and B with Ctrl+Shift were also default shortcuts of Intersection Marking Tool (keys changed again in revision 34).
- Version number (0.33), title and author in the dll, in the game log and in the title of the panel. The assembly version stays
  0.0.0.0: the two integrations are compiled against it.
- Errors after which the mod goes on by itself are written to the game log, once per place and per city; before they were silent.
  The start line names the methods that could not be hooked.
- The keys of a separate, unpublished mod removed from the panel.

Revision 34 (26 December 2026): keys only.
- The shortcuts of the mods of a large playset (251 dlls) were read: only J, K, L and U, pressed with Ctrl+Shift, reach none of
  them. Ctrl+Shift+M, the panel, was also "add money" of Game Anarchy; H, X and Y also reached mods that look at Ctrl without
  looking at Shift. The keys now use those four letters only.

Revision 35 (26 December 2026): two default values, the ones the author plays with. A saved `MoreFPS.cfg` keeps its own.
- Occlusion precision starts at high (512x288) instead of medium (384x216) on PCs with 8 or more logical processors; low below that,
  as before.
- Small shadows of all objects are removed below 4 pixels (at 4K) instead of 7.

Revision 36 (26 December 2026): position of buildings grown in zones, problem icons.
- A building grown in a zone on a lot deeper than its model is drawn by the game 4-12 m away from its position
  (`Building.CalculateMeshPosition`). Occluder boxes, tested boxes, cell and area rectangles and the small-shadow test now
  use the point where the game draws it. For every other building the numbers are the same as before.
- Problem icons no longer force the game to draw a covered building, or a covered or very small road segment or node: only
  the icon is drawn (by the game's own method, at the same point), and only if the icon itself is not covered. This replaces the icon rules of revision 28.
- Intersections where different networks meet: the game draws the node models of every arm's own network, while box, size
  rule and small-shadow height used only the network of the node. Now they include all the arms, so taller pieces (cable
  poles, barriers) no longer stick out of the tested box (`tests/network_box_containment.cs`). The box can only grow. The shadow test of a node looks at the arms too.
- Buildings under construction, levelling up, collapsed or on fire are always left to the game. While levelling up the game
  draws the new, possibly taller model too, and flames and smoke rise above the roofs in front; the tested box knew only the
  current model. The rectangles of cells and areas include the new model, the scaffold and the smoke.

Revision 37 (27 December 2026): four more default thresholds, the ones the author plays with (pixels at 4K). A saved
`MoreFPS.cfg` keeps its own. No other change.
- IMT markings 2 (it was 1.5), grass and ground props 7 (6), small and medium trees 5.5 (6.5), networks 2 (5): roads and
  tracks disappear much farther away.

Translation (1 January 2027): all the names (files, classes, methods, fields, parameters, local variables, tests), until then in
Italian, and the remaining comments are now in clear English. Nothing else changed, so the version number stays 0.37: the
compiled mod was compared with the one built from the previous commit, method by method, and every instruction is the same; only the
names differ (also the ones the mod looks up by name to install its Harmony patches).
- Two old names are kept on purpose: the installed folder and file `CullingIntelligente`, and the Harmony id
  `andrea.cullingintelligente`. Another mod of the author, "Fix Prestazioni" (not published), recognises this mod by them.

Revision 39 (2 January 2027): changes after algernon's first look at the code. What is hidden and how does not change.
(Number 38 was a test that was never published.)
- Settings file: every value is checked when it is read. Not a number, infinite or badly written: the setting keeps its value; outside
  the range of its slider: brought to the nearest limit. File, options page and panel share the same limits. The corrected rows are
  listed in the game log.
- The settings are written when the options page or the in-game panel is closed (or the city or the mod, with one of them open),
  once and only if something changed; no longer at every step of a slider. Ctrl+Shift+K and Ctrl+Shift+Alt+J, used with the panel closed, write at once.
- Every Harmony prefix that changes a state while the game draws gives it back in a finalizer, no longer in a postfix, so also when
  the game method or a patch of another mod throws. The finalizers put back the values from before instead of counting down, and leave
  them alone if the prefix did not run. One exception on purpose: the prefix that switches the quick view test off while the camera
  changes; its postfix switches it on again, and after an error it stays off, which is the safe state.
- An error inside the mod's own checks never stops or changes a draw: the prefixes of props, trees and IMT objects let the game draw,
  and where an error used to count as "all fine" (ground below the camera or below an area, model of a building, game mode) it now
  counts as the safe answer. Each is written once in the game log.
- Whole areas are allowed only after positive proof that no other mod changes how the squares are drawn: all the methods found, all
  the patch lists read to the end, this mod's own patch seen in them. An error used to count as "no other mod"; now it keeps them off.
  `RenderManager.LateUpdate` is now checked also with FPS Booster, which renames it (until now it was silently skipped there). If the areas are off, the start line in the game log says why.
- The same check, for transpilers, now guards the quick view test (the two `CameraInfo.Intersect` methods), before hooking and every 10 seconds.
- Harmony priorities: Harmony's default everywhere, except `Priority.First` for the prefixes of props, trees and LOD groups and for the
  prefixes around the managers and the camera update, and `Priority.Last` for the two postfixes of the camera update. The reasons are in
  `Patch.cs`. Before: 10000, 20000 and their negatives on almost every patch.
- The mod's own `AssemblyResolve` handler is gone: the game already has one that finds the loaded assemblies by name. Procedural Objects
  and Intersection Marking Tool are looked for among the enabled mods of the game (`PluginManager`), no longer among all the assemblies
  in memory, and are hooked only if the integration is tied to that same copy of them.

## Keys
| Keys | What they do |
|---|---|
| Ctrl+Shift+J | open / close the panel (also the MF button) |
| Ctrl+Shift+K | culling on / off |
| Ctrl+Shift+L | statistics |
| Ctrl+Shift+Alt+J | occlusion: really hide / measure only |
| Ctrl+Shift+Alt+K | A/B test |
| Ctrl+Shift+Alt+L | occlusion view (also opens the window of Lighting Rebalance, if that mod is active) |
| Ctrl+Shift+Alt+U | occlusion measuring on / off |

## Saved games
The mod adds nothing to saved games and never changes the data the game saves. The only fields of the game it writes are
`RenderGroup.m_layersRendered` and `RenderGroup.m_instanceMask`, which only say what was drawn in the last frame. It can be removed at any
time: a city saved with it opens without it.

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
`ShadowBaseTest\` (revision 29c, `dotnet run -c Release`): the shadow base of `Source/ShadowBase.cs` on random terrains
(embankments, walls, slopes up to 80 degrees, double steps, sunken roads, ditch + wall), rays traced from random boxes;
also the wide base of the quick cylinder test and the 2 m grid rounding. `ShadowBaseBench\` (`dotnet run -c Release`, .NET 8 or `-f net35`): time of 28,000 shadow
base lookups, before and after the wide base.
`ViewTestHarmony\` (revision 30, `dotnet run -c Release`, x64, needs the game's Managed folder and the Harmony mod):
Harmony builds the game's two `CameraInfo.Intersect` methods with the mod's transpiler (reverse patch: redirecting
game methods outside Unity's Mono crashes the process) and 8 million answers on random cameras and objects are
compared with the unpatched game method.
`LargeBlockBoundsTest\` (revision 31, Mono, `large_block_bounds_test.exe <path of MoreFPS.dll>`): remembered bounds of the large blocks
against a full walk over a random life of the squares; with `break` the rebuilds are not signalled and it must fail.
`NetworkSizeCompare\` (revision 32, Mono, `network_size_compare.exe <path of MoreFPS.dll> <output file>`): size rules, lane skip and
network boxes on a random city, every answer written bit by bit; run it on two builds and compare the files.
`HookCleanupTest\` (revision 39): reading of the settings; the hooks installed on the real game methods (bodies replaced), to see that every
state changed by a prefix is given back when the method ends, throws, is skipped by another mod, or when a prefix or a finalizer of another
mod throws; detection of other mods' patches; the two integrations loaded as in the game; an error inside the mod's own checks. Not covered: the
two `Graphics.DrawMesh`, which need the Unity engine. It can run in a desktop Mono or, without starting the game, in the game's own
Mono runtime (`RunInGameMono.cs` in the same folder).
They reference build-machine paths; adapt before use.

## License
MIT, see `LICENSE.txt`. Copyright (c) 2026 Andrea Ghirardi.
