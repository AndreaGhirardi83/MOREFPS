// More FPS
// - Skips decals and props below a pixel threshold (decals: apparent height with orientation; props: apparent diameter)
// - Skips whole lanes of a road segment when even the largest prop would be below the threshold
// - Removes the shadow from props smaller than a threshold (they stay visible)
// - Hysteresis against flickering
// - Intersection Marking Tool markings and props (ImtCull.cs)
// - Exploratory measurement of occlusion culling (Occlusion.cs)
// Keys: Ctrl+Shift+K on/off, Ctrl+Shift+L statistics, Ctrl+Shift+J panel (all of them in Panel.cs)
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using ICities;
using UnityEngine;

namespace MoreFPS
{
    public static class Settings
    {
        public static bool Enabled = true;
        // [revision 28] during the A/B test Enabled is switched on and off: the value saved is the one from before the test
        public static bool TestAB, EnabledBeforeTest;
        public static bool CullingProp = true;
        public static float DecalThreshold = 6f;        // [revision 11] default values tuned on a 4K screen
        public static float PropThreshold = 5.75f;
        public static float ShadowThreshold = 6f;
        // [revision 7] all categories: shadow removed if it stays below these pixels on screen (0 = never)
        public static float SmallShadowThreshold = 4f;   // [revision 35] it was 7
        public static bool OrientedDecals = true;
        public static bool Hysteresis = true;
        public static bool SkipLanes = true;
        public static bool CullingImt = true;
        public static float ImtThreshold = 2f;   // [revision 37] these four: the values the author plays with
        // [revision 11] props that follow the terrain (grass, laid-out surfaces): minimum apparent height (0 = diameter rule)
        public static float GroundPropThreshold = 7f;
        public static float TreeThreshold = 5.5f;   // small and medium trees: minimum apparent diameter (0 = never)
        public static float NetworkThreshold = 2f;     // networks (roads, curbs, tracks, surfaces): minimum apparent cross-section
        public static bool RealOcclusion = true;
        public static float OccluderFootprint = 0.65f;
        public static float OccluderHeight = 0.65f;
        public static bool TerrainOccluder = true;
        public static bool AutoPause = true;   // occlusion paused where it does not pay off
        // [revision 9] large Procedural Objects as occluders; threshold = second-longest side of the model, in meters
        public static bool PoOccluders = true;
        public static float PoMinSize = 8f;
        public static bool Diagnostics = false;   // shape analysis files (csv, obj): off by default, can be turned on in the options
        public static bool ShadowOnly = true;
        // [revision 35] high from 8 logical processors up (it was medium): hides a little more, the work is on the worker threads;
        // low below that, where only 2 threads would share it and the game would wait for them
        public static int OcclusionResolution = Environment.ProcessorCount >= 8 ? 2 : 0;
        public static int OcclusionCores = 0; // 0 = automatic
        // props, decals, IMT, roads, intersections, buildings, citizens, vehicles, parked cars, small, medium, large trees, Procedural Objects
        public static bool[] OccCategory = { true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true };
        public static bool Statistics = false;
        public static bool ButtonMF = true;
        // [revision 29] distant buildings already in the merged block of their square: their LOD model is not drawn a second time
        public static bool SkipDoubles = true;
        // [revision 30] faster test of what is inside the view (ViewTest): same result as the game's
        public static bool FastViewTest = true;

        // mod data folder (logs, shape memory): outside Addons\Mods, so the game does not mistake it
        // for a local mod without files
        public static string DataFolder()
        {
            try { return Path.Combine(ColossalFramework.IO.DataLocation.localApplicationData, "MoreFPS"); }
            catch (Exception) { return "MoreFPS"; }
        }

        static string ConfigFile()
        {
            try { return Path.Combine(ColossalFramework.IO.DataLocation.localApplicationData, "MoreFPS.cfg"); }
            catch (Exception) { return "MoreFPS.cfg"; }
        }

        // [revision 39] allowed range of every number, the same for the file, the options page and the in-game panel
        public const float PIXEL_MIN = 0.25f, PIXEL_MAX = 16f;   // decals, props, IMT
        public const float SIZE_MAX = 16f;                       // ground props, trees, networks (from 0 = never)
        public const float PROP_SHADOW_MAX = 64f, SMALL_SHADOW_MAX = 32f;   // from 0 = never
        public const float FALLBACK_MIN = 0.5f, FALLBACK_MAX = 1f;
        public const float PO_SIZE_MIN = 4f, PO_SIZE_MAX = 40f;
        public const int RESOLUTION_MAX = 2, CORES_MAX = 16;     // from 0

        // values read from the file: what is not a finite number (or, for the switches, not 0 or 1) leaves the setting as it
        // is, a number outside its range is brought to the nearest limit; "corrected" lists those rows, for the log
        static string corrected = "";
        static void Correct(string row) { if (corrected.Length < 1000) corrected += (corrected != "" ? ", " : "") + (row.Length > 60 ? row.Substring(0, 60) + "..." : row); }

        static float ReadNumber(string k, string v, float current, float min, float max)
        {
            float r;
            if (!float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out r)
                || float.IsNaN(r) || float.IsInfinity(r)) { Correct(k + "=" + v); return current; }
            if (r < min || r > max) Correct(k + "=" + v);
            return Mathf.Clamp(r, min, max);
        }
        static int ReadInteger(string k, string v, int current, int max) { return Mathf.RoundToInt(ReadNumber(k, v, current, 0f, max)); }
        static bool ReadSwitch(string k, string v, bool current)
        {
            if (v != "0" && v != "1") { Correct(k + "=" + v); return current; }
            return v == "1";
        }

        // [revision 39] a change only marks the settings; the file is written when the options page or the in-game panel is closed
        // (or when the city or the mod is closed with one of them open), not at every step of a slider
        static bool changed;
        public static void MarkChanged() { changed = true; }
        public static void SaveIfChanged() { if (changed) Save(); }

        public static void Load()
        {
            try
            {
                string f = ConfigFile();
                if (!File.Exists(f)) return;
                string refused = Read(File.ReadAllLines(f));
                if (refused != "") Loading.Log("settings file, values corrected or rows ignored: " + refused, null);
            }
            catch (Exception ex) { Loading.LogOnce("settings, reading", ex); }
        }

        // rows "name=value": unknown names and unusable values are skipped, the others still count. Returns the rows corrected, "" if none
        public static string Read(string[] rows)
        {
            corrected = "";
            foreach (string row in rows)
            {
                try
                {
                    string[] kv = row.Split('=');
                    if (kv.Length != 2) { if (row.Trim() != "") Correct(row); continue; }
                    string k = kv[0].Trim(), v = kv[1].Trim();
                    switch (k)
                    {
                        case "Enabled": if (TestAB) EnabledBeforeTest = ReadSwitch(k, v, EnabledBeforeTest); else Enabled = ReadSwitch(k, v, Enabled); break;   // [revision 28] A/B test: phase state untouched
                        case "CullSmallProps": CullingProp = ReadSwitch(k, v, CullingProp); break;
                        case "DecalThreshold": DecalThreshold = ReadNumber(k, v, DecalThreshold, PIXEL_MIN, PIXEL_MAX); break;
                        case "PropThreshold": PropThreshold = ReadNumber(k, v, PropThreshold, PIXEL_MIN, PIXEL_MAX); break;
                        case "ShadowThreshold": ShadowThreshold = ReadNumber(k, v, ShadowThreshold, 0f, PROP_SHADOW_MAX); break;
                        case "SmallShadowThreshold": SmallShadowThreshold = ReadNumber(k, v, SmallShadowThreshold, 0f, SMALL_SHADOW_MAX); break;
                        case "DecalOrientation": OrientedDecals = ReadSwitch(k, v, OrientedDecals); break;
                        case "Hysteresis": Hysteresis = ReadSwitch(k, v, Hysteresis); break;
                        case "SkipDistantLanes": SkipLanes = ReadSwitch(k, v, SkipLanes); break;
                        case "CullImt": CullingImt = ReadSwitch(k, v, CullingImt); break;
                        case "ImtThreshold": ImtThreshold = ReadNumber(k, v, ImtThreshold, PIXEL_MIN, PIXEL_MAX); break;
                        case "GroundPropThreshold": GroundPropThreshold = ReadNumber(k, v, GroundPropThreshold, 0f, SIZE_MAX); break;
                        case "TreeThreshold": TreeThreshold = ReadNumber(k, v, TreeThreshold, 0f, SIZE_MAX); break;
                        case "NetworkThreshold": NetworkThreshold = ReadNumber(k, v, NetworkThreshold, 0f, SIZE_MAX); break;
                        case "OcclusionHides": RealOcclusion = ReadSwitch(k, v, RealOcclusion); break;
                        case "ShowMFButton": ButtonMF = ReadSwitch(k, v, ButtonMF); break;
                        case "FallbackFootprint": OccluderFootprint = ReadNumber(k, v, OccluderFootprint, FALLBACK_MIN, FALLBACK_MAX); break;
                        case "FallbackHeight": OccluderHeight = ReadNumber(k, v, OccluderHeight, FALLBACK_MIN, FALLBACK_MAX); break;
                        case "TerrainOccluder": TerrainOccluder = ReadSwitch(k, v, TerrainOccluder); break;
                        case "AutoPause": AutoPause = ReadSwitch(k, v, AutoPause); break;
                        case "PoOccluders": PoOccluders = ReadSwitch(k, v, PoOccluders); break;
                        case "PoOccluderMinSize": PoMinSize = ReadNumber(k, v, PoMinSize, PO_SIZE_MIN, PO_SIZE_MAX); break;
                        case "ShadowOnly": ShadowOnly = ReadSwitch(k, v, ShadowOnly); break;
                        case "Diagnostics": Diagnostics = ReadSwitch(k, v, Diagnostics); break;
                        case "OcclusionResolution": OcclusionResolution = ReadInteger(k, v, OcclusionResolution, RESOLUTION_MAX); break;
                        case "OcclusionCores": OcclusionCores = ReadInteger(k, v, OcclusionCores, CORES_MAX); break;
                        case "SkipDoubleBuildings": SkipDoubles = ReadSwitch(k, v, SkipDoubles); break;
                        case "FastViewTest": FastViewTest = ReadSwitch(k, v, FastViewTest); break;
                        default:
                            if (k.StartsWith("Occ_"))
                            {
                                int i = Array.IndexOf(Occlusion.KEYS, k.Substring(4));
                                if (i >= 0) OccCategory[i] = ReadSwitch(k, v, OccCategory[i]);
                            }
                            break;
                    }
                }
                catch (Exception ex) { Loading.LogOnce("settings, one row", ex); }
            }
            return corrected;
        }

        static string Categories()
        {
            string r = "";
            for (int i = 0; i < OccCategory.Length; i++) r += "Occ_" + Occlusion.KEYS[i] + "=" + (OccCategory[i] ? "1" : "0") + "\n";
            return r;
        }

        public static void Save()
        {
            try
            {
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                File.WriteAllText(ConfigFile(),
                    "Enabled=" + ((TestAB ? EnabledBeforeTest : Enabled) ? "1" : "0") + "\n" +
                    "CullSmallProps=" + (CullingProp ? "1" : "0") + "\n" +
                    "DecalThreshold=" + DecalThreshold.ToString(ci) + "\n" +
                    "PropThreshold=" + PropThreshold.ToString(ci) + "\n" +
                    "ShadowThreshold=" + ShadowThreshold.ToString(ci) + "\n" +
                    "SmallShadowThreshold=" + SmallShadowThreshold.ToString(ci) + "\n" +
                    "DecalOrientation=" + (OrientedDecals ? "1" : "0") + "\n" +
                    "Hysteresis=" + (Hysteresis ? "1" : "0") + "\n" +
                    "SkipDistantLanes=" + (SkipLanes ? "1" : "0") + "\n" +
                    "CullImt=" + (CullingImt ? "1" : "0") + "\n" +
                    "ImtThreshold=" + ImtThreshold.ToString(ci) + "\n" +
                    "GroundPropThreshold=" + GroundPropThreshold.ToString(ci) + "\n" +
                    "TreeThreshold=" + TreeThreshold.ToString(ci) + "\n" +
                    "NetworkThreshold=" + NetworkThreshold.ToString(ci) + "\n" +
                    "OcclusionHides=" + (RealOcclusion ? "1" : "0") + "\n" +
                    "ShowMFButton=" + (ButtonMF ? "1" : "0") + "\n" +
                    "FallbackFootprint=" + OccluderFootprint.ToString(ci) + "\n" +
                    "FallbackHeight=" + OccluderHeight.ToString(ci) + "\n" +
                    "TerrainOccluder=" + (TerrainOccluder ? "1" : "0") + "\n" +
                    "AutoPause=" + (AutoPause ? "1" : "0") + "\n" +
                    "PoOccluders=" + (PoOccluders ? "1" : "0") + "\n" +
                    "PoOccluderMinSize=" + PoMinSize.ToString(ci) + "\n" +
                    "Diagnostics=" + (Diagnostics ? "1" : "0") + "\n" +
                    "ShadowOnly=" + (ShadowOnly ? "1" : "0") + "\n" +
                    "OcclusionResolution=" + OcclusionResolution + "\n" +
                    "OcclusionCores=" + OcclusionCores + "\n" +
                    "SkipDoubleBuildings=" + (SkipDoubles ? "1" : "0") + "\n" +
                    "FastViewTest=" + (FastViewTest ? "1" : "0") + "\n" + Categories());
                changed = false;   // only once written: after an error it is tried again at the next close
            }
            catch (Exception ex) { Loading.LogOnce("settings, writing", ex); }
        }
    }

    public class Mod : IUserMod
    {
        public string Name { get { return "More FPS"; } }
        public string Description { get { return "Size culling and multi-core occlusion culling for props, decals, networks, trees, vehicles and buildings. Ctrl+Shift+J panel, K on/off, L statistics."; } }

        // [revision 23] every entry point from the game is protected: an error goes to the game log (output_log.txt) with the
        // mod name, instead of interrupting mod loading or the options page
        public void OnEnabled()
        {
            try { Settings.Load(); } catch (Exception e) { Loading.Log("settings not loaded", e); }
            // [revision 25] standard CitiesHarmony.API flow: if the Workshop mod "Harmony" is missing the player is asked to
            // subscribe to it, and the start in an already loaded city waits until Harmony is ready
            try { CitiesHarmony.API.HarmonyHelper.DoOnHarmonyReady(ActivateIfCityLoaded); }
            catch (Exception e) { Loading.Log("Harmony check failed", e); }
        }

        // enabled with a city already loaded: start now (otherwise Loading.OnLevelLoaded starts the mod)
        static void ActivateIfCityLoaded()
        {
            try { if (LoadingManager.exists && LoadingManager.instance.m_loadingComplete) Loading.Activate(); }
            catch (Exception e) { Loading.Log("start failed", e); }
        }

        public void OnDisabled()
        {
            try { Loading.Deactivate(); } catch (Exception e) { Loading.Log("stop failed", e); }
        }

        static string Fmt(float v) { return v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture); }

        // slider with the value written in the label (short labels so they do not overlap)
        static void Slider(UIHelperBase g, string text, float min, float max, float step, float value, Action<float> apply)
        {
            ColossalFramework.UI.UILabel label = null;
            object o = g.AddSlider(text + ": " + Fmt(value), min, max, step, value, v =>
            {
                apply(v);
                Settings.MarkChanged();
                if (label != null) label.text = text + ": " + Fmt(v);
            });
            try
            {
                ColossalFramework.UI.UISlider sl = o as ColossalFramework.UI.UISlider;
                if (sl != null && sl.parent != null)
                {
                    label = sl.parent.Find<ColossalFramework.UI.UILabel>("Label");
                    if (label != null) { label.autoHeight = false; label.height = 20f; label.wordWrap = false; }
                }
            }
            catch (Exception) { }
        }

        static void Checkbox(UIHelperBase g, string text, bool value, Action<bool> apply)
        {
            g.AddCheckbox(text, value, v => { apply(v); Settings.MarkChanged(); });
        }

        public void OnSettingsUI(UIHelperBase helper)
        {
            try { OptionsUI(helper); }
            catch (Exception e) { Loading.Log("options page failed", e); }
        }

        // [revision 39] the page becomes invisible when the options window is closed (or another page is chosen): only then the
        // file is written. The game builds a new page every time, so the event is never registered twice on the same one.
        static void SaveWhenClosed(UIHelperBase helper)
        {
            UIHelper h = helper as UIHelper;
            ColossalFramework.UI.UIComponent page = h != null ? h.self as ColossalFramework.UI.UIComponent : null;
            if (page != null) page.eventVisibilityChanged += (c, visible) => { if (!visible) Settings.SaveIfChanged(); };
            else Loading.Log("options page not recognized: its changes are saved when the city or the game is closed", null);
        }

        void OptionsUI(UIHelperBase helper)
        {
            SaveWhenClosed(helper);
            UIHelperBase g = helper.AddGroup("General  (in game: panel with Ctrl+Shift+J or the MF button)");
            Checkbox(g, "Culling enabled", Settings.TestAB ? Settings.EnabledBeforeTest : Settings.Enabled, v => { if (Settings.TestAB) Settings.EnabledBeforeTest = v; else Settings.Enabled = v; });   // [revision 28] during the A/B test: the value restored at the end
            Checkbox(g, "Hysteresis (prevents popping)", Settings.Hysteresis, v => Settings.Hysteresis = v);

            UIHelperBase note = helper.AddGroup("Pixel values below are 4K pixels, scaled to your resolution automatically");
            note.AddSpace(1);
            UIHelperBase d = helper.AddGroup("Decals (apparent height in pixels at 4K)");
            Slider(d, "Decal threshold", Settings.PIXEL_MIN, Settings.PIXEL_MAX, 0.25f, Settings.DecalThreshold, v => Settings.DecalThreshold = v);
            Checkbox(d, "Take orientation into account", Settings.OrientedDecals, v => Settings.OrientedDecals = v);

            UIHelperBase p = helper.AddGroup("Props (apparent diameter in pixels at 4K)");
            Checkbox(p, "Cull small props", Settings.CullingProp, v => Settings.CullingProp = v);
            Slider(p, "Prop threshold", Settings.PIXEL_MIN, Settings.PIXEL_MAX, 0.25f, Settings.PropThreshold, v => Settings.PropThreshold = v);
            Slider(p, "Ground-following props (grass, surfaces): minimum apparent height (0 = use the prop threshold)", 0f, Settings.SIZE_MAX, 0.25f, Settings.GroundPropThreshold, v => Settings.GroundPropThreshold = v);
            Slider(p, "Remove prop shadow when the prop is below (0 = never)", 0f, Settings.PROP_SHADOW_MAX, 1f, Settings.ShadowThreshold, v => Settings.ShadowThreshold = v);
            Checkbox(p, "Skip whole distant lanes", Settings.SkipLanes, v => Settings.SkipLanes = v);

            UIHelperBase i = helper.AddGroup("Intersection Marking Tool (lines, crosswalks)");
            Checkbox(i, "Cull small IMT markings", Settings.CullingImt, v => Settings.CullingImt = v);
            Slider(i, "IMT marking threshold", Settings.PIXEL_MIN, Settings.PIXEL_MAX, 0.25f, Settings.ImtThreshold, v => Settings.ImtThreshold = v);

            UIHelperBase pr = helper.AddGroup("Objects too small on screen (pixels at 4K, 0 = never)");
            Slider(pr, "Small and medium trees (under 15 m): minimum size", 0f, Settings.SIZE_MAX, 0.25f, Settings.TreeThreshold, v => Settings.TreeThreshold = v);
            Slider(pr, "Networks (roads, curbs, tracks, surfaces): minimum cross-section", 0f, Settings.SIZE_MAX, 0.25f, Settings.NetworkThreshold, v => Settings.NetworkThreshold = v);

            UIHelperBase om = helper.AddGroup("Shadows (apparent size of the shadow in pixels, from sun direction and object height)");
            Slider(om, "Remove shadows smaller than (all objects, 0 = never)", 0f, Settings.SMALL_SHADOW_MAX, 0.5f, Settings.SmallShadowThreshold, v => Settings.SmallShadowThreshold = v);

            UIHelperBase ed = helper.AddGroup("Buildings");
            Checkbox(ed, "Do not draw a second time the distant buildings already in the merged block of their square", Settings.SkipDoubles, v => Settings.SkipDoubles = v);
            Checkbox(ed, "Faster test of what is inside the view (same result)", Settings.FastViewTest, v => Settings.FastViewTest = v);   // [revision 30]

            UIHelperBase o = helper.AddGroup("Occlusion culling - Ctrl+Shift+Alt+U measure, Ctrl+Shift+Alt+J real");
            Checkbox(o, "Really hide objects covered by buildings", Settings.RealOcclusion, v => Settings.RealOcclusion = v);
            Slider(o, "Unreadable models only - fallback occluder: footprint %", Settings.FALLBACK_MIN * 100f, Settings.FALLBACK_MAX * 100f, 5f, Settings.OccluderFootprint * 100f, v => Settings.OccluderFootprint = v / 100f);
            Slider(o, "Unreadable models only - fallback occluder: height %", Settings.FALLBACK_MIN * 100f, Settings.FALLBACK_MAX * 100f, 5f, Settings.OccluderHeight * 100f, v => Settings.OccluderHeight = v / 100f);
            Checkbox(o, "Use terrain (hills) as occluder too", Settings.TerrainOccluder, v => Settings.TerrainOccluder = v);
            Checkbox(o, "Pause occlusion automatically where it does not pay off", Settings.AutoPause, v => Settings.AutoPause = v);
            Checkbox(o, "Large Procedural Objects hide what is behind them (occluders, like buildings)", Settings.PoOccluders, v => Settings.PoOccluders = v);
            Slider(o, "Procedural Objects as occluders: minimum size in metres (second longest side of the object)", Settings.PO_SIZE_MIN, Settings.PO_SIZE_MAX, 1f, Settings.PoMinSize, v => Settings.PoMinSize = v);
            Checkbox(o, "Hidden buildings and trees with visible shadow: draw shadow only", Settings.ShadowOnly, v => Settings.ShadowOnly = v);
            Slider(o, "Buffer resolution (0 low 256x144, 1 medium 384x216, 2 high 512x288)", 0f, Settings.RESOLUTION_MAX, 1f, Settings.OcclusionResolution, v => Settings.OcclusionResolution = (int)v);
            Slider(o, "Occlusion cores (0 = automatic, here " + Occlusion.AutomaticCores() + "; applies after restart)", 0f, Settings.CORES_MAX, 1f, Settings.OcclusionCores, v => Settings.OcclusionCores = (int)v);
            for (int k = 0; k < Occlusion.CATEGORY_COUNT; k++)
            {
                int idx = k;
                Checkbox(o, "Category: " + Occlusion.NAMES[idx], Settings.OccCategory[idx], v => Settings.OccCategory[idx] = v);
            }
        }
    }

    public class Loading : LoadingExtensionBase
    {
        static GameObject go;

        // [revision 23] line in the game log: whoever tests the mod (or helps with it) immediately sees what happened
        public static void Log(string what, Exception e)
        {
            try { Debug.Log("[More FPS] " + what + (e != null ? ": " + e : "")); } catch (Exception) { }
        }

        // [revision 33] errors after which the mod goes on by itself: they were silent. The first one of every place goes to the
        // game log, the others do not (some places run thousands of times per frame). Any thread.
        static readonly HashSet<string> alreadyWritten = new HashSet<string>();
        public static void LogOnce(string place, Exception e)
        {
            lock (alreadyWritten) if (!alreadyWritten.Add(place)) return;
            Log("error, the mod goes on (written once per city): " + place, e);
        }

        // [revision 23] in the editors (maps, assets, themes, scenarios) the mod does not start: it is made for gameplay
        static bool InEditor()
        {
            try
            {
                if (!ToolManager.exists || ToolManager.instance.m_properties == null) return false;
                return (ToolManager.instance.m_properties.m_mode & ItemClass.Availability.Game) == 0;
            }
            // [revision 39] not known: as in the editors
            catch (Exception e) { Log("game mode not recognized", e); return true; }
        }

        public static void Activate()
        {
            if (go != null) return;
            if (InEditor()) { Log("not started: editor mode", null); return; }
            lock (alreadyWritten) alreadyWritten.Clear();
            go = new GameObject("MoreFPS");
            go.AddComponent<MoreFpsBehaviour>();
            Occlusion.ClearShapes();
            Occlusion.ClearAreas();
            Patch.Apply();
            Panel.RegisterUui();
            // real occlusion on (default): starts by itself on loading, no keys needed
            if (Settings.RealOcclusion && !Occlusion.Active) { try { Occlusion.Activate(); } catch (Exception e) { Log("occlusion not started", e); } }
            Log("version " + ModVersion.Number + " started. Harmony: " + Patch.HarmonyUsed + ", hooks: " + Patch.HookedCount
                + (Patch.NotHooked.Length > 0 ? ", NOT hooked: " + Patch.NotHooked : "")
                + (Patch.ErrorText.Length > 0 ? ", error: " + Patch.ErrorText : "")
                + ". " + (Patch.PoState.Length > 0 ? Patch.PoState : "PO: -") + ". " + (Patch.ImtState.Length > 0 ? Patch.ImtState : "IMT: -")
                + (Patch.ViewTestState.Length > 0 ? ". " + Patch.ViewTestState : "")
                + (Occlusion.AreasState.Length > 0 ? ". " + Occlusion.AreasState : "")
                + ". Occlusion: " + (Occlusion.Active ? "on" : "off"), null);
        }

        public static void Deactivate()
        {
            Settings.SaveIfChanged();   // [revision 39] city or mod closed with the panel still open
            Patch.Remove();
            Occlusion.Deactivate();
            Occlusion.PoCityEnd();   // [revision 10] no Procedural Objects kept in memory after the city is closed
            Panel.DestroyPanel();
            if (go != null) { UnityEngine.Object.Destroy(go); go = null; }
        }

        public override void OnLevelLoaded(LoadMode mode)
        {
            try { Activate(); } catch (Exception e) { Log("start failed", e); }
        }

        public override void OnLevelUnloading()
        {
            try { Deactivate(); } catch (Exception e) { Log("stop failed", e); }
        }
    }

    public static class Cull
    {
        static int frameCache = -1;
        static RenderManager.CameraInfo camCache;
        public static Vector3 camPos;
        public static float focal = 1000f;
        // [revision 11] all pixel thresholds are "pixels of a 4K screen" (2160 rows): the focal length is computed on
        // 2160 rows whatever the resolution, so on a lower screen the real threshold shrinks proportionally
        // (1440p: x0.67, 1080p: x0.5) and the same visual angle disappears. screenScale = real rows / 2160 (text only)
        public const float REFERENCE_ROWS = 2160f;
        public static float screenScale = 1f;
        public static bool NoShadow;

        public static int decalsEvaluated, decalsCulled, propsEvaluated, propsCulled, imtEvaluated, imtCulled, shadowsRemoved, lanesEvaluated, lanesSkipped;
        // size culling suspended in this frame (automatic pause: occlusion paused and almost nothing skipped)
        public static bool Suspended;
        public static int LastEvaluated, LastCulled;
        // time of the "size" check (1 in 16 measured): average cost of one evaluation, for the timed pause
        public static long SampleTime; public static int SampleCount;
        static int countC;
        static long BeginCullTiming() { return (++countC & 15) == 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0; }
        static void EndCullTiming(long t0) { if (t0 == 0) return; SampleTime += System.Diagnostics.Stopwatch.GetTimestamp() - t0; SampleCount++; }

        // ---------------------------------------------------------------- hysteresis
        // [revision 13] TABLE INSTEAD OF THE DICTIONARY. Every object skipped by size (decals, props, IMT
        // markings: 20-25 thousand per frame in a large city) wrote "skipped in this frame" into a
        // Dictionary<ulong, int>: on Mono 2 every write goes through virtual calls for hash and key
        // comparison, a division and four tables (outside every measurement in the log: it is not in tests_ms). Now an
        // open-addressing table: 16-byte entry (64-bit integer key + frame), up to 16 slots in a
        // row starting from the key hash (4 cache lines), no calls.
        // SAME MEANING AS BEFORE: a key "is present" if it was written in the last 2 frames (the dictionary
        // also kept older entries, but they did not count: the read asked "last >= f - 2"); expired
        // entries are free slots, so no periodic cleanup. The key is compared in full: no
        // false match. The table stays small (starts at 1 MB) to fit in the processor cache and doubles
        // by itself, copying the live entries, when the writes of one frame exceed 45% of the slots or when
        // 16 slots in a row are all live: up to 2 million slots no entry is ever lost. Beyond that (never seen: almost
        // a million objects skipped per frame) the first slot is overwritten and that object loses its hysteresis, i.e.
        // inside the band it becomes VISIBLE again (never the opposite). Main thread only, like the dictionary.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct HysteresisEntry { public ulong key; public int frame; public int reserve; }
        const int HYSTERESIS_PROBES = 16, HYSTERESIS_BIT_MIN = 16, HYSTERESIS_BIT_MAX = 21;
        static int hysteresisBits = HYSTERESIS_BIT_MIN, hysteresisShift = 64 - HYSTERESIS_BIT_MIN;
        static HysteresisEntry[] hysteresis = NewHysteresis(HYSTERESIS_BIT_MIN);
        static int hysteresisWrites;   // writes in the current frame (approx. = live entries)

        static HysteresisEntry[] NewHysteresis(int bit)
        {
            HysteresisEntry[] t = new HysteresisEntry[(1 << bit) + HYSTERESIS_PROBES];
            for (int i = 0; i < t.Length; i++) t[i].frame = int.MinValue;   // never written
            return t;
        }

        // doubles the table, copying the entries live in frame f (the others no longer count)
        static void GrowHysteresis(int f)
        {
            HysteresisEntry[] v = hysteresis;
            int bit = hysteresisBits + 1;
            HysteresisEntry[] t = NewHysteresis(bit);
            int shiftBy = 64 - bit;
            for (int j = 0; j < v.Length; j++)
            {
                if (v[j].frame < f - 2) continue;
                int i0 = (int)((v[j].key * 0x9E3779B97F4A7C15UL) >> shiftBy), k = i0;
                while (k < i0 + HYSTERESIS_PROBES - 1 && t[k].frame != int.MinValue) k++;
                t[k].key = v[j].key; t[k].frame = v[j].frame;
            }
            hysteresis = t; hysteresisBits = bit; hysteresisShift = shiftBy;
        }

        // writes "skipped in frame f" (what a dictionary "key -> last frame skipped" would hold)
        static void WriteHysteresis(ulong key, int f)
        {
            HysteresisEntry[] t = hysteresis;
            int i0 = (int)((key * 0x9E3779B97F4A7C15UL) >> hysteresisShift);
            hysteresisWrites++;
            if (t[i0].key == key) { t[i0].frame = f; return; }   // normal case: it was already there from the previous frame
            int freeSlot = t[i0].frame < f - 2 ? i0 : -1;
            for (int i = i0 + 1; i < i0 + HYSTERESIS_PROBES; i++)
            {
                if (t[i].key == key) { t[i].frame = f; return; }
                if (freeSlot < 0 && t[i].frame < f - 2) freeSlot = i;
            }
            if (freeSlot < 0)
            {
                // 16 slots in a row all live: table too full, it is doubled and retried
                if (hysteresisBits < HYSTERESIS_BIT_MAX) { GrowHysteresis(f); hysteresisWrites--; WriteHysteresis(key, f); return; }
                freeSlot = i0;   // at the limit: the first one loses its hysteresis (becomes visible again inside the band)
            }
            t[freeSlot].key = key; t[freeSlot].frame = f;
        }

        // true if the key was skipped in the last 2 frames; in that case the entry is renewed
        // (one search instead of a dictionary read followed by a write)
        static bool RenewHysteresis(ulong key, int f)
        {
            HysteresisEntry[] t = hysteresis;
            int i0 = (int)((key * 0x9E3779B97F4A7C15UL) >> hysteresisShift);
            for (int i = i0; i < i0 + HYSTERESIS_PROBES; i++)
                if (t[i].key == key)
                {
                    if (t[i].frame < f - 2) return false;
                    t[i].frame = f; hysteresisWrites++;
                    return true;
                }
            return false;
        }

        // [revision 13] separate coordinates (no copy of the Vector3 at every call) and limits written by hand: the
        // same numbers as Mathf.Clamp (which is "if below the minimum, the minimum; otherwise if above the maximum, the maximum")
        static ulong MakeKey(float px, float py, float pz, int prefab)
        {
            int ix = (int)((px + 20000f) * 4f), iz = (int)((pz + 20000f) * 4f), iy = (int)((py + 2000f) * 4f);
            if (ix < 0) ix = 0; else if (ix > 262143) ix = 262143;
            if (iz < 0) iz = 0; else if (iz > 262143) iz = 262143;
            if (iy < 0) iy = 0; else if (iy > 16383) iy = 16383;
            return (ulong)(uint)ix | ((ulong)(uint)iz << 18) | ((ulong)(uint)iy << 36) | ((ulong)(uint)(prefab & 0x3FFF) << 50);
        }

        // true = visible. Hysteresis "band": between threshold and threshold*1.25 it stays as it was
        static bool Decide(float px, float py, float pz, int prefab, float pixel, float threshold)
        {
            // most common case: well above the threshold -> visible, without computing the key or touching the table
            if (pixel >= threshold * 1.25f) return true;
            if (!Settings.Hysteresis) return pixel >= threshold;
            ulong key = MakeKey(px, py, pz, prefab);
            int f = frameCache;
            if (pixel < threshold)
            {
                WriteHysteresis(key, f);
                return false;
            }
            return !RenewHysteresis(key, f);
        }

        public static void Prepare(RenderManager.CameraInfo ci)
        {
            int f = Occlusion.RenderFrame();
            // [revision 13] reference comparison written by hand (no call); cleaning the dictionary is no longer
            // needed (hysteresis table: expired entries are free slots)
            if (f == frameCache && (object)ci == (object)camCache) return;
            if (f != frameCache)
            {
                // hysteresis table: kept below 45% live slots (short probes, small table), see GrowHysteresis
                if (hysteresisWrites > (9 << hysteresisBits) / 20 && hysteresisBits < HYSTERESIS_BIT_MAX) GrowHysteresis(frameCache);
                hysteresisWrites = 0;
            }
            frameCache = f;
            camCache = ci;
            camPos = ci.m_position;
            Camera c = ci.m_camera;
            if (c != null)
            {
                float fov = c.fieldOfView * Mathf.Deg2Rad;
                float height = c.pixelHeight > 0 ? c.pixelHeight : Screen.height;
                screenScale = height / REFERENCE_ROWS;
                focal = (REFERENCE_ROWS * 0.5f) / Mathf.Tan(fov * 0.5f);
            }
        }

        // ---------------------------------------------------------------- evaluation of a prop or decal
        // returns true if it must be drawn; sets noShadow if it is small enough to remove its shadow
        public static bool EvaluateProp(RenderManager.CameraInfo ci, PropInfo info, Vector3 position, float scale, float angle, bool fromImt, out bool noShadow)
        {
            noShadow = false;
            // [revision 5] "(object)info == null": reference comparison, not Unity's (4-5 calls every time)
            // [revision 17] "markers" (invisible in gameplay) were always left to the game; but those with an effect
            // (the game's "Smoke Marker" and similar: smoke, steam, lights) are the very source of the effect, and before
            // they were never hidden, not even behind a building. Now they go through occlusion with the effects margin
            // (40 m for particles); size culling leaves them alone anyway (they have effects)
            if (!Settings.Enabled || ci == null || (object)info == null || (info.m_isMarker && !info.m_hasEffects)) return true;
            // size culling in automatic pause: only the "size" part is skipped; occlusion (which has its own
            // independent pause) still applies
            bool suspended = Suspended;
            // [revision 3] also with occlusion paused in this frame (or metro view / second camera):
            // nothing is left to do, exit before any other computation
            if (suspended && (!Occlusion.Active || Occlusion.IsOff())) return true;
            PropInfoGen gen = info.m_generatedInfo;
            if ((object)gen == null) return true;
            if (!suspended) Prepare(ci);
            // [revision 5] model sizes and center as separate numbers: the same calculations as before without the
            // Unity Vector3 operations (a call with a copy of the struct for every product, sum or length)
            float sx = gen.m_size.x * scale, sy = gen.m_size.y * scale, sz = gen.m_size.z * scale;      // size
            float gx = gen.m_center.x * scale, gy = gen.m_center.y * scale, gz = gen.m_center.z * scale; // model center
            float px = position.x, py = position.y, pz = position.z;

            if (info.m_isDecal)
            {
                if (!suspended)
                {
                    long tc = BeginCullTiming();
                    if (fromImt) imtEvaluated++; else decalsEvaluated++;
                    float h = camPos.y - py;
                    bool visible = true;
                    // [revision 32] at or above the camera the size formula does not hold: only the size part is skipped (before,
                    // occlusion too, and a decal on a high road was drawn even behind a building)
                    if (!(h < 0.5f))
                    {
                        float dx = px - camPos.x, dz = pz - camPos.z;
                        float dh2 = dx * dx + dz * dz;
                        float d2 = dh2 + h * h;
                        float side = sx > sz ? sx : sz;
                        float s = side;
                        if (Settings.OrientedDecals && !fromImt && !FreeRotation && dh2 > 1f)
                        {
                            float inv = 1f / Mathf.Sqrt(dh2);
                            float ux = dx * inv, uz = dz * inv;
                            // [revision 13] sine and cosine from the Occlusion.SinCos table (exactly the same values
                            // as Mathf.Sin / Mathf.Cos): they were two trigonometric functions for EVERY decal, at every frame
                            float sa, ca;
                            Occlusion.SinCos(angle, out sa, out ca);
                            // rotation AngleAxis(angle, down): local z axis -> (-sin, cos), local x axis -> (cos, sin)
                            float radial = Mathf.Abs(sz * (-sa * ux + ca * uz)) + Mathf.Abs(sx * (ca * ux + sa * uz));
                            s = Mathf.Max(radial, 0.25f * side);
                        }
                        float pixel = s * h / d2 * focal;
                        visible = Decide(px, py, pz, info.m_prefabDataIndex, pixel, Settings.DecalThreshold);
                    }
                    EndCullTiming(tc);
                    if (!visible) { if (fromImt) imtCulled++; else decalsCulled++; return false; }
                }
                // decals that follow the terrain: on a slope they spread over heights different from that of the anchor point:
                // [revision 11] volume from the lowest to the highest terrain under the footprint (Occlusion.HideConforming)
                if (Occlusion.Active && info.m_requireHeightMap)
                {
                    float rc = Mathf.Sqrt(sx * sx + sz * sz) * 0.5f + Mathf.Sqrt(gx * gx + gz * gz);
                    if (Occlusion.HideConforming(fromImt ? Occlusion.CAT_IMT : Occlusion.CAT_DECAL, px, py, pz, rc, gy - Mathf.Max(sy * 0.5f, 0.5f), gy + Mathf.Max(sy * 0.5f, 0.5f), false)) return false;
                }
                else if (Occlusion.Active)
                {
                    if (fromImt || FreeRotation)
                    {
                        // IMT (or full rotation) can also tilt the object: conservative cube around the anchor point
                        if (Occlusion.HideSphere(fromImt ? Occlusion.CAT_IMT : Occlusion.CAT_DECAL, position, Mathf.Sqrt(gx * gx + gy * gy + gz * gz) + Mathf.Sqrt(sx * sx + sy * sy + sz * sz) * 0.5f, false, 0f)) return false;
                    }
                    else
                    {
                        // decal: oriented box of the model (minimum thickness 1 m: the decal is projected onto the terrain)
                        float hx = sx * 0.5f, hy = Mathf.Max(sy * 0.5f, 0.5f), hz = sz * 0.5f;
                        if (Occlusion.HideBox(Occlusion.CAT_DECAL, px, py, pz, angle, gx - hx, gy - hy, gz - hz, gx + hx, gy + hy, gz + hz, false, 0.1f)) return false;
                    }
                }
                return true;
            }

            float diameter = Mathf.Sqrt(sx * sx + sy * sy + sz * sz);
            float pix = float.MaxValue;
            // [revision 12] apparent diameter (sphere rule), kept aside for the shadow rule below
            float spherePixels = float.MaxValue;
            if (!suspended)
            {
                long tc = BeginCullTiming();
                propsEvaluated++;
                // real center of the model (it can also be shifted horizontally from the anchor point).
                // [revision 3] the horizontal offset is rotated (sine and cosine) only if it weighs more than 2% of the
                // distance: for almost all props nothing changes and two trigonometric functions per prop are saved
                float cxl = gx, czl = gz;
                float cx = px, cy = py + gy, cz = pz;
                float ddx = cx - camPos.x, ddy = cy - camPos.y, ddz = cz - camPos.z;
                float dist = Mathf.Sqrt(ddx * ddx + ddy * ddy + ddz * ddz);
                if ((cxl * cxl + czl * czl) * 2500f > dist * dist)
                {
                    float sa0, ca0;
                    Occlusion.SinCos(angle, out sa0, out ca0);   // [revision 13] from the table (same values)
                    cx += cxl * ca0 - czl * sa0; cz += cxl * sa0 + czl * ca0;
                    ddx = cx - camPos.x; ddz = cz - camPos.z;
                    dist = Mathf.Sqrt(ddx * ddx + ddy * ddy + ddz * ddz);
                }
                if (dist < 1f) { EndCullTiming(tc); return true; }
                pix = diameter / dist * focal;
                spherePixels = pix;
                float propThresholdNow = Settings.PropThreshold;
                // [revision 11] PROPS THAT FOLLOW THE TERRAIN (grass, laid-out surfaces; not those floating on water):
                // they are low and flat, and from far away with a high camera they are seen edge-on: the diameter sphere
                // overestimates them. As for decals, the apparent HEIGHT is measured, but exactly and conservatively: the volume goes
                // from the lowest to the highest terrain under the footprint (real terrain nodes, with memory) plus the height
                // of the model; footprint = circle of radius r around the center (or its extent along the view
                // direction, if "orientation" is on, as for decals). Vertical angle between the far edge at the top
                // (tangent h / (D + r)) and the near edge at the bottom (tangent (h + V) / (D - r)): tangent of the
                // difference = (t2 - t1) / (1 + t1 t2), which is >= the angle itself (conservative, no trigonometric functions).
                // [revision 12] the calculation is done only when it can change the decision (same result as before, less work):
                // - not with "Cull small props" off or for props with effects: there the decision is not used (before, the calculation
                //   was done anyway, and its result only ended up in the shadow rule: see spherePixels further down);
                // - not if the apparent diameter is already below the LOWER of the two thresholds: whichever of the two rules
                //   is chosen below (height < grass threshold, or diameter < prop threshold) the prop disappears anyway,
                //   and Decide does exactly the same things. These are the farthest props, i.e. most of them: no terrain
                //   reading, square roots, sine and cosine for them.
                if (Settings.GroundPropThreshold > 0f && info.m_requireHeightMap && !info.m_requireWaterMap
                    && Settings.CullingProp && !info.m_hasEffects
                    && pix >= (Settings.GroundPropThreshold < Settings.PropThreshold ? Settings.GroundPropThreshold : Settings.PropThreshold)
                    // [revision 12b] only for LOW and SHORT models: the same "Fence" shader is also used by fences,
                    // low walls, hedges and railings, which count for their length (a line 50 px long and 4 high stays well
                    // visible). Model at most 1.5 m high, and apparent diameter below 6 times the grass threshold
                    // (with 6 px: below 36 px wide). Large surfaces seen edge-on keep the diameter rule.
                    && Mathf.Abs(sy) <= 1.5f && pix < 6f * Settings.GroundPropThreshold)
                {
                    float rr = Mathf.Sqrt(sx * sx + sz * sz) * 0.5f;
                    float off = Mathf.Sqrt(gx * gx + gz * gz);
                    float tmn, tmx;
                    if (Occlusion.TerrainFootprint(px, pz, rr + off, out tmn, out tmx))
                    {
                        float hy = Mathf.Abs(sy) * 0.5f;
                        float peak = Mathf.Max(tmx + Mathf.Max(gy + hy, 0f), py + gy + hy);
                        float bottom = Mathf.Min(tmn + Mathf.Min(gy - hy, 0f), py + gy - hy);
                        float hc = camPos.y - peak;
                        float exh = px - camPos.x, ezh = pz - camPos.z;
                        float D = Mathf.Sqrt(exh * exh + ezh * ezh);
                        float rv = rr;
                        if (Settings.OrientedDecals && !FreeRotation && D > 1f)
                        {
                            float inv = 1f / D, ux = exh * inv, uz = ezh * inv;
                            float sa1, ca1;
                            Occlusion.SinCos(angle, out sa1, out ca1);   // [revision 13] from the table (same values)
                            // same convention as decals: local z axis -> (-sin, cos), local x axis -> (cos, sin)
                            rv = 0.5f * (Mathf.Abs(sz * (-sa1 * ux + ca1 * uz)) + Mathf.Abs(sx * (ca1 * ux + sa1 * uz)));
                        }
                        rv += off;
                        if (hc > 0.5f && D - rv > 1f)
                        {
                            float t1 = hc / (D + rv), t2 = (hc + (peak - bottom)) / (D - rv);
                            float pf = (t2 - t1) / (1f + t1 * t2) * focal;
                            if (pf < pix) { pix = pf; propThresholdNow = Settings.GroundPropThreshold; }
                        }
                    }
                }
                bool keep = !Settings.CullingProp || info.m_hasEffects || Decide(px, py, pz, info.m_prefabDataIndex, pix, propThresholdNow);
                EndCullTiming(tc);
                if (!keep) { propsCulled++; return false; }
            }
            // props that follow the terrain (grass and surfaces laid on the slope): the model bends to the terrain heights.
            // [revision 11] volume from the lowest to the highest terrain under the footprint (Occlusion.HideConforming)
            // [revision 11c] floating props ("Floating" shader: m_requireWaterMap, which the game also marks as
            // m_requireHeightMap) follow the WATER surface vertex by vertex, not the terrain: they stay without
            // occlusion, as before revision 11
            if (Occlusion.Active && info.m_requireHeightMap)
            {
                if (!info.m_requireWaterMap)
                {
                    float rc = Mathf.Sqrt(sx * sx + sz * sz) * 0.5f + Mathf.Sqrt(gx * gx + gz * gz) + Occlusion.EffectsMargin(info);
                    if (Occlusion.HideConforming(Occlusion.CAT_PROP, px, py, pz, rc, gy - Mathf.Abs(sy) * 0.5f, gy + Mathf.Abs(sy) * 0.5f, true)) return false;
                }
            }
            else if (Occlusion.Active)
            {
                float me = Occlusion.EffectsMargin(info);
                if (fromImt || FreeRotation)
                {
                    // IMT (or an overload with full rotation) can rotate and tilt in 3D (and the angle does not arrive here): cube around the anchor point
                    // that contains the model in any rotation (shifted model center + half diagonal)
                    float radiusImt = Mathf.Sqrt(gx * gx + gy * gy + gz * gz) + diameter * 0.5f;
                    if (Occlusion.HideSphere(Occlusion.CAT_PROP, position, radiusImt, true, me)) return false;
                }
                else
                {
                    // oriented box of the model (game props rotate only around the vertical)
                    float hx = sx * 0.5f, hy = sy * 0.5f, hz = sz * 0.5f;
                    if (Occlusion.HideBox(Occlusion.CAT_PROP, px, py, pz, angle, gx - hx, gy - hy, gz - hz, gx + hx, gy + hy, gz + hz, true, me + 0.1f)) return false;
                }
            }
            // [revision 12] the shadow is removed based on the apparent DIAMETER, as the option says and as before
            // revision 11: with the height rule, "pix" for props that follow the terrain became the apparent height,
            // and with a shadow threshold higher than the grass one a long fence lost its shadow much earlier
            // (even with "Cull small props" off)
            if (!suspended && Settings.ShadowThreshold > 0f && spherePixels < Settings.ShadowThreshold) { noShadow = true; shadowsRemoved++; }
            return true;
        }

        // IMT markings (DecalData): same formula as decals, longest side
        public static bool EvaluateImtDecal(RenderManager.CameraInfo ci, Vector3 position, Vector4 size)
        {
            if (!Settings.Enabled || !Settings.CullingImt || ci == null) return true;
            if (!Suspended)   // in automatic pause only the "size" part is skipped: occlusion stays
            {
                Prepare(ci);
                imtEvaluated++;
                float h = camPos.y - position.y;
                if (!(h < 0.5f))   // [revision 32] at or above the camera: as for decals, only the size part is skipped
                {
                    float dx = position.x - camPos.x, dz = position.z - camPos.z;
                    float d2 = dx * dx + dz * dz + h * h;
                    // [revision 13] absolute values and maximum written by hand (same numbers, five fewer calls per stripe)
                    float s1 = size.x < 0f ? -size.x : size.x, s2 = size.y < 0f ? -size.y : size.y, s3 = size.z < 0f ? -size.z : size.z;
                    float s23 = s2 > s3 ? s2 : s3;
                    float s = s1 > s23 ? s1 : s23;
                    if (s <= 0f) return true;
                    float pixel = s * h / d2 * focal;
                    bool visible = Decide(position.x, position.y, position.z, 0x3FFF, pixel, Settings.ImtThreshold);
                    if (!visible) { imtCulled++; return false; }
                }
            }
            // unknown rotation: the cube must contain the diagonal (with only the longest side a square
            // rotated by 45 degrees stuck out at the corners)
            float diag = new Vector3(size.x, size.y, size.z).magnitude;
            if (Occlusion.Active && Occlusion.HideSphere(Occlusion.CAT_IMT, position, diag * 0.5f, false, 0f)) return false;
            return true;
        }

        // [revision 39] __state of the hooks that change a state for the duration of the draw: 0 = the prefix did not run (another
        // mod threw or skipped the method before it), so there is nothing to give back; otherwise bit 0 set + the values from before.
        // The finalizers put those values back instead of counting down: running twice, or without the prefix, does no harm.

        // Prefix on the "final" overloads of PropInstance.RenderInstance
        public static bool Prefix(RenderManager.CameraInfo cameraInfo, PropInfo info, Vector3 position, float scale, float angle, out int __state)
        {
            __state = Occlusion.Children << 1 | 1;
            return Begin(cameraInfo, info, position, scale, angle);
        }

        public static void Finalizer(int __state) { if (__state != 0) End(__state >> 1); }

        // end of a prop (also of those of Intersection Marking Tool): children = value of Occlusion.Children before it
        public static void End(int children) { NoShadow = false; Occlusion.childShadowTicket = 0; Occlusion.Children = children; }

        // true = the prop is drawn. The body is inside the try, not in a method of its own: this runs for every prop
        static bool Begin(RenderManager.CameraInfo cameraInfo, PropInfo info, Vector3 position, float scale, float angle)
        {
            Occlusion.Children++;
            try
            {
                // [revision 13] ScaleSeen returns immediately (doing nothing) when scale / scaleMax * 1.2 does not exceed the
                // factor already recorded, which never goes below 1.25: with scale <= scaleMax (and scaleMax > 0.01) that
                // ratio is at most 1.2. This is the case for almost all props: no call and no division for them.
                if ((object)info != null && Occlusion.Active)
                {
                    float sm = info.m_maxScale;
                    if (!(sm > 0.01f && scale <= sm)) Occlusion.ScaleSeen(false, scale, sm);
                }
                bool shadow;
                bool visible = EvaluateProp(cameraInfo, info, position, scale, angle, false, out shadow);
                NoShadow = visible && shadow;
                // [revision 7] shadow not already removed by the prop rule: ticket for the general rule
                if (Occlusion.SmallShadowsActive)
                {
                    Occlusion.childShadowTicket = 0;
                    // decals cast no shadow (shader without a shadow pass): no calculation for them
                    if (visible && !shadow && (object)info != null && !info.m_isDecal) Occlusion.PropShadow(info, position, scale, FreeRotation, false);
                }
                return visible;
            }
            // an error in our own checks: the game draws the prop, with its shadow (the finalizer gives the state back)
            catch (Exception ex) { Loading.LogOnce("props", ex); NoShadow = false; Occlusion.childShadowTicket = 0; return true; }
        }

        // overload with full rotation or matrix (parade floats, props carried by vehicles): the object can be
        // tilted and "angle" does not tell the truth about the orientation -> volume that contains it in any rotation
        public static bool FreeRotation;

        // The 9- and 10-parameter overloads (the most used: scattered props, props of buildings and of lanes without a height
        // map) do not draw: they build the rotation AngleAxis(angle, down) and call the 11-parameter one with the
        // Quaternion. Before, only the 11-parameter one was hooked, which does not know that the rotation is only around the vertical:
        // all those props were treated as rotatable in 3D (larger sphere for occlusion, decals without
        // orientation). Now they are evaluated at the 9/10 entry with the real angle; inside, the 11-parameter one redoes nothing.
        static bool insideExternal;

        public static bool PrefixExternal(RenderManager.CameraInfo cameraInfo, PropInfo info, Vector3 position, float scale, float angle, out int __state)
        {
            __state = Occlusion.Children << 2 | (insideExternal ? 2 : 0) | 1;
            insideExternal = true;
            return Begin(cameraInfo, info, position, scale, angle);
        }

        public static void FinalizerExternal(int __state)
        {
            if (__state == 0) return;
            insideExternal = (__state & 2) != 0;
            End(__state >> 2);
        }
        // every frame (camera hook), as a second safety
        public static void ClearExternal() { insideExternal = false; }

        public static bool PrefixFree(RenderManager.CameraInfo cameraInfo, PropInfo info, Vector3 position, float scale, float angle, out int __state)
        {
            // called by a 9/10 overload already evaluated: nothing to redo, nothing to give back
            if (insideExternal) { __state = 0; return true; }
            __state = Occlusion.Children << 1 | 1;   // same form as in Prefix: same finalizer
            FreeRotation = true;
            try { return Begin(cameraInfo, info, position, scale, angle); }
            finally { FreeRotation = false; }
        }

        // Prefix on Graphics.DrawMesh(..., bool castShadows, bool receiveShadows, bool useLightProbes)
        public static bool PrefixDrawMesh(Mesh mesh, ref Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties, ref bool castShadows, bool receiveShadows)
        {
            // covered road (and its shadow too): its draw is skipped, but not that of props and trees
            if (Occlusion.LanesOnlyActive && Occlusion.Children == 0) return false;
            if (Occlusion.ShadowOnlyActive)
            {
                // [revision 7] covered object of which only the shadow would be drawn: if the shadow is below the threshold, nothing
                if (castShadows && !((Occlusion.childShadowTicket | Occlusion.objectShadowTicket) != 0 && Occlusion.IsShadowToRemove(matrix.m03, matrix.m13, matrix.m23)))
                    Graphics.DrawMesh(mesh, matrix, material, layer, camera, submeshIndex, properties, UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly, receiveShadows, null);
                return false;
            }
            if (NoShadow) castShadows = false;
            // [revision 7] small shadows of all categories: the calculation is done here, at the first draw of the object
            else if (castShadows && (Occlusion.childShadowTicket | Occlusion.objectShadowTicket) != 0 && Occlusion.IsShadowToRemove(matrix.m03, matrix.m13, matrix.m23)) castShadows = false;
            return true;
        }

        // The NEAR model of segments and intersections does not go through the overload with the matrix but through the one with position and
        // rotation (NetSegment.RenderSegments -> Graphics.DrawMesh(Mesh, Vector3, Quaternion, ...)): without this hook
        // "lanes only" never skipped the nearby road.
        // [revision 7] Procedural Objects models also go through here (drawn in Update, outside the hooks):
        // their ticket only applies to the same mesh in the same position.
        public static bool PrefixDrawMeshPos(Mesh mesh, ref Vector3 position, ref Quaternion rotation, ref bool castShadows)
        {
            if (Occlusion.LanesOnlyActive && Occlusion.Children == 0) return false;
            if (castShadows)
            {
                if ((object)Occlusion.poMesh != null && (object)mesh == (object)Occlusion.poMesh)
                {
                    if (Occlusion.PoShadow(ref position, ref rotation)) castShadows = false;
                }
                else if ((Occlusion.childShadowTicket | Occlusion.objectShadowTicket) != 0 && Occlusion.IsShadowToRemove(position.x, position.y, position.z)) castShadows = false;
            }
            return true;
        }

        // LOD models are not drawn immediately: the game collects them by type and draws them in groups (RenderLod) when the
        // group is full, i.e. INSIDE the draw of the object that fills it. If that object is "shadow only" or "lanes
        // only", the whole group (made of OTHER, visible objects) would be drawn as shadow only or skipped.
        // During RenderLod the two states are suspended: the group is drawn normally, as in the game.
        public static void PrefixLod(out int __state)
        {
            // [revision 7] also the small-shadow tickets: the group is made of other objects
            __state = 4 | (Occlusion.ShadowOnlyActive ? 1 : 0) | (Occlusion.LanesOnlyActive ? 2 : 0) | (Occlusion.objectShadowTicket << 8) | (Occlusion.childShadowTicket << 16);
            Occlusion.ShadowOnlyActive = false;
            Occlusion.LanesOnlyActive = false;
            Occlusion.objectShadowTicket = 0; Occlusion.childShadowTicket = 0;
        }

        public static void FinalizerLod(int __state)
        {
            if (__state == 0) return;
            Occlusion.ShadowOnlyActive = (__state & 1) != 0;
            Occlusion.LanesOnlyActive = (__state & 2) != 0;
            Occlusion.objectShadowTicket = (__state >> 8) & 255; Occlusion.childShadowTicket = (__state >> 16) & 255;
        }

        // ---------------------------------------------------------------- lanes
        class NetworkState
        {
            public float maxDiameter, maxDecal;
            public bool effects, empty;
            public bool conforming;   // [revision 12] has props that follow the terrain (apparent height rule)
            public NetInfo network;    // [revision 32] the network it belongs to
        }

        static Dictionary<NetInfo, NetworkState> networkStates = new Dictionary<NetInfo, NetworkState>();
        // [revision 32] the same objects by prefab index: no dictionary lookup for every segment at every frame
        static NetworkState[] statesIdx = new NetworkState[65536];
        static int[] segFrame = new int[65536];
        static bool[] segSkip = new bool[65536];
        static bool[] segBefore = new bool[65536];

        static void Consider(NetworkState st, PropInfo p)
        {
            if (p == null || p.m_generatedInfo == null || p.m_isMarker) return;
            if (p.m_hasEffects) st.effects = true;
            if (p.m_requireHeightMap && !p.m_requireWaterMap) st.conforming = true;   // [revision 12]
            float sc = p.m_maxScale > 0f ? p.m_maxScale : 1f;
            Vector3 s = p.m_generatedInfo.m_size * sc;
            if (p.m_isDecal) st.maxDecal = Mathf.Max(st.maxDecal, Mathf.Max(s.x, s.z));
            else st.maxDiameter = Mathf.Max(st.maxDiameter, s.magnitude);
            st.empty = false;
        }

        static NetworkState State(NetInfo info, int idx)
        {
            NetworkState st = statesIdx[idx];
            if (st != null && (object)st.network == (object)info) return st;
            st = State(info);
            statesIdx[idx] = st;
            return st;
        }

        static NetworkState State(NetInfo info)
        {
            NetworkState st;
            if (networkStates.TryGetValue(info, out st)) return st;
            st = new NetworkState { empty = true, network = info };
            try
            {
                if (info.m_lanes != null)
                    foreach (NetInfo.Lane lane in info.m_lanes)
                    {
                        if (lane == null || lane.m_laneProps == null || lane.m_laneProps.m_props == null) continue;
                        foreach (NetLaneProps.Prop pr in lane.m_laneProps.m_props)
                        {
                            if (pr == null) continue;
                            PropInfo p = pr.m_finalProp != null ? pr.m_finalProp : pr.m_prop;
                            Consider(st, p);
                            if (p != null && p.m_variations != null)
                                foreach (PropInfo.Variation v in p.m_variations) Consider(st, v.m_finalProp != null ? v.m_finalProp : v.m_prop);
                            TreeInfo t = pr.m_finalTree != null ? pr.m_finalTree : pr.m_tree;
                            if (t != null && t.m_generatedInfo != null)
                            {
                                float sc = t.m_maxScale > 0f ? t.m_maxScale : 1f;
                                st.maxDiameter = Mathf.Max(st.maxDiameter, (t.m_generatedInfo.m_size * sc).magnitude);
                                st.empty = false;
                            }
                        }
                    }
            }
            catch (Exception ex) { Loading.LogOnce("lane data of a network", ex); st.effects = true; } // when in doubt never skip
            networkStates[info] = st;
            return st;
        }

        public static float SqrDistance(Bounds b, Vector3 p)
        {
            // [revision 32] Bounds.min / max written by hand (see Occlusion.TrueBox)
            Vector3 c = b.center, e = b.extents;
            float x0 = (float)(c.x - e.x), y0 = (float)(c.y - e.y), z0 = (float)(c.z - e.z);
            float x1 = (float)(c.x + e.x), y1 = (float)(c.y + e.y), z1 = (float)(c.z + e.z);
            float dx = p.x < x0 ? x0 - p.x : (p.x > x1 ? p.x - x1 : 0f);
            float dy = p.y < y0 ? y0 - p.y : (p.y > y1 ? p.y - y1 : 0f);
            float dz = p.z < z0 ? z0 - p.z : (p.z > z1 ? p.z - z1 : 0f);
            return dx * dx + dy * dy + dz * dz;
        }

        static bool IsSegmentToSkip(RenderManager.CameraInfo ci, ushort id)
        {
            Prepare(ci);
            if (segFrame[id] == frameCache) return segSkip[id];
            segFrame[id] = frameCache;
            bool skip = false;
            Bounds b = default(Bounds);
            try
            {
                NetSegment[] buf = NetManager.instance.m_segments.m_buffer;
                NetInfo info = buf[id].Info;
                b = buf[id].m_bounds;
                if (info != null)
                {
                    NetworkState st = State(info, buf[id].m_infoIndex);
                    bool night = SimulationManager.instance.m_isNightTime;
                    if (!st.empty && !(st.effects && night))
                    {
                        float d2 = SqrDistance(b, camPos);
                        if (d2 > 1f)
                        {
                            float d = Mathf.Sqrt(d2);
                            float factor = segBefore[id] && Settings.Hysteresis ? 1.25f : 1f;
                            bool ok = true;
                            if (st.maxDiameter > 0f)
                            {
                                if (!Settings.CullingProp) ok = false;
                                else
                                {
                                    // [revision 12] lanes with props that follow the terrain (fences): with the grass threshold
                                    // LOWER than the prop threshold, EvaluateProp keeps them until the apparent height
                                    // drops below the grass threshold; the whole lane is skipped only
                                    // when the diameter is below the lower of the two (there they disappear anyway)
                                    float sg = Settings.PropThreshold;
                                    if (st.conforming && Settings.GroundPropThreshold > 0f && Settings.GroundPropThreshold < sg) sg = Settings.GroundPropThreshold;
                                    ok = st.maxDiameter / d * focal < sg * factor;
                                }
                            }
                            if (ok && st.maxDecal > 0f)
                            {
                                float h = camPos.y - b.min.y;
                                ok = h >= 0.5f && st.maxDecal * h / d2 * focal < Settings.DecalThreshold * factor;
                            }
                            skip = ok;
                        }
                    }
                }
            }
            catch (Exception ex) { Loading.LogOnce("lanes of a road", ex); skip = false; }
            segSkip[id] = skip;
            segBefore[id] = skip;
            return skip;
        }

        public static bool PrefixLane(RenderManager.CameraInfo cameraInfo, ushort segmentID)
        {
            if (!Settings.Enabled || Suspended || !Settings.SkipLanes || cameraInfo == null) return true;
            lanesEvaluated++;
            if (IsSegmentToSkip(cameraInfo, segmentID)) { lanesSkipped++; return false; }
            return true;
        }

        public static void ClearCache()
        {
            networkStates.Clear();
            Array.Clear(statesIdx, 0, statesIdx.Length);
            // [revision 13] empties the hysteresis table
            hysteresisBits = HYSTERESIS_BIT_MIN; hysteresisShift = 64 - HYSTERESIS_BIT_MIN; hysteresis = NewHysteresis(HYSTERESIS_BIT_MIN); hysteresisWrites = 0;
        }
    }

    public class MoreFpsBehaviour : MonoBehaviour
    {
        string message = "";
        float messageUntil;
        float windowStart;
        int windowFrames;
        long decalsEvaluatedSum, decalsCulledSum, propsEvaluatedSum, propsCulledSum, imtEvaluatedSum, imtCulledSum, shadowsRemovedSum, lanesEvaluatedSum, lanesSkippedSum, smallTreesSum, treesEvaluatedSum, smallNetworksSum, networksEvaluatedSum, farNetworksRemovedSum, farNetworksEvaluatedSum, doubleBuildingsSum;
        string statText = "";
        string statFile;

        // automatic A/B test: OFF, ON, OFF, ON (3 s of settling + 8 s of measurement each)
        int abPhase = -1;
        float abStart;
        int abFrames;
        float[] abFps = new float[4];
        float abPoReadySince = -1f;
        int abTerrainFrame = -1;   // [revision 28] frame at which the terrain occluder was last seen ready

        void StartAB()
        {
            if (abPhase >= 0) return;
            Settings.EnabledBeforeTest = Settings.Enabled; Settings.TestAB = true;   // [revision 28] value restored at the end of the test
            Settings.Enabled = false;
            abPhase = 0; abFrames = 0; abStart = Time.realtimeSinceStartup;
        }

        void AdvanceAB()
        {
            if (abPhase < 0) return;
            float now = Time.realtimeSinceStartup;
            float elapsed = now - abStart;
            bool measuring = abPhase % 2 == 1;
            if (measuring) abFrames++;
            float duration = measuring ? 8f : 3f;
            string phaseName = (abPhase / 2) % 2 == 0 ? "OFF" : "ON";
            // [revision 11] in the ON phases the settling also waits for the Procedural Objects occluders to be all
            // back (after an OFF phase they are re-verified from scratch, ~10 s with a couple of thousand large POs): otherwise the
            // ON measurement started without them and the gain came out lower than the real one. At most 30 s.
            // [revision 12b] plus 1 s after the wait has reached zero: new occluders enter the buffer with a
            // little delay (rebuild every 30 frames at most, plus the buffer latency)
            // [revision 17] it also waits for the already verified occluders to actually enter the list used by the threads
            // (with more than 256 large POs the list is rebuilt at most every 30 frames: at 10 fps that is 3 s) and then 1 s
            // for the buffer latency. The 10:02 test had measured the first ON phase with the PO occluders still at zero
            bool poReady = Occlusion.PoWaiting == 0 && !Occlusion.PoNewPending;
            if (!poReady) abPoReadySince = -1f; else if (abPoReadySince < 0f) abPoReadySince = now;
            bool terrainReady = Occlusion.TerrainReady;   // [revision 28] each OFF->ON switch rebuilds the terrain occluder
            // [revision 28] and ~96 frames more once it is ready: with a still camera an object seen visible is tested again
            // only after 47-93 frames (2 + (slot & 3) + up to 12 by distance, plus 45-76), so the first frames with the full
            // terrain still draw what it now covers
            if (!terrainReady) abTerrainFrame = -1; else if (abTerrainFrame < 0) abTerrainFrame = Time.frameCount;
            bool terrainSettled = terrainReady && Time.frameCount - abTerrainFrame >= 96;
            bool waitPo = !measuring && phaseName == "ON" && elapsed < 30f && (!poReady || !terrainSettled || now - abPoReadySince < 1.5f);
            message = string.Format("A/B test running: phase {0}/4 culling {1} {2} - do not move the camera", abPhase / 2 + 1, phaseName,
                measuring ? "(measuring)" : waitPo ? (!terrainSettled ? "(settling, waiting for the terrain occluder)" : "(settling, waiting for Procedural Objects occluders: " + Occlusion.PoWaiting + ")") : "(settling)");
            messageUntil = now + 1f;
            if (elapsed < duration || waitPo) return;
            if (measuring) abFps[abPhase / 2] = abFrames / elapsed;
            abPhase++;
            abFrames = 0;
            abStart = now;
            if (abPhase >= 8)
            {
                float off = (abFps[0] + abFps[2]) * 0.5f, on = (abFps[1] + abFps[3]) * 0.5f;
                float gain = off > 0 ? (on / off - 1f) * 100f : 0f;
                string r = string.Format("A/B test: OFF {0:0.0} fps ({1:0} ms)  ON {2:0.0} fps ({3:0} ms)  gain {4:+0;-0}%   [OFF {5:0.0}/{6:0.0}  ON {7:0.0}/{8:0.0}]",
                    off, off > 0 ? 1000f / off : 0, on, on > 0 ? 1000f / on : 0, gain, abFps[0], abFps[2], abFps[1], abFps[3]);
                if (Settings.RealOcclusion && Occlusion.Active) r += "   real occlusion on: " + ActiveCategories();
                ShowMessage(r, 60f);
                LogAB(off, on, gain);
                // [revision 15] the only saving really MEASURED: it stays in the statistics until the next test
                if (off > 0f && on > 0f)
                    LastAB = string.Format("Last A/B test ({0:HH:mm}, camera still, whole mod): {1:0.0} -> {2:0.0} fps ({3:+0;-0}%), frame {4:0} -> {5:0} ms: saves {6:0} ms per frame",
                        DateTime.Now, off, on, gain, 1000f / off, 1000f / on, 1000f / off - 1000f / on);
                Settings.Enabled = Settings.EnabledBeforeTest;   // [revision 28] includes a change made during the test
                Settings.TestAB = false;
                abPhase = -1;
                return;
            }
            Settings.Enabled = (abPhase / 2) % 2 == 1;
        }

        public static string LastAB = "";

        static string ActiveCategories()
        {
            System.Collections.Generic.List<string> l = new System.Collections.Generic.List<string>();
            for (int i = 0; i < Occlusion.CATEGORY_COUNT; i++) if (Settings.OccCategory[i]) l.Add(Occlusion.KEYS[i]);
            return string.Join(" ", l.ToArray());
        }

        void LogAB(float off, float on, float gain)
        {
            try
            {
                string folder = Settings.DataFolder();
                Directory.CreateDirectory(folder);
                string f = Path.Combine(folder, "ab_tests.csv");
                if (!File.Exists(f))
                    File.AppendAllText(f, "time;fps_off;fps_on;gain_pct;off1;on1;off2;on2;decal_threshold;prop_threshold;shadow_threshold;imt_threshold;lanes;imt;occlusion_active;occlusion_real;hiding_categories;fallback_footprint;fallback_height;cam_x;cam_y;cam_z\n");
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                Vector3 c = Cull.camPos;
                string[] v = { DateTime.Now.ToString("HH:mm:ss"), off.ToString("0.00", ci), on.ToString("0.00", ci), gain.ToString("0.0", ci),
                    abFps[0].ToString("0.00", ci), abFps[1].ToString("0.00", ci), abFps[2].ToString("0.00", ci), abFps[3].ToString("0.00", ci),
                    Settings.DecalThreshold.ToString(ci), Settings.PropThreshold.ToString(ci), Settings.ShadowThreshold.ToString(ci), Settings.ImtThreshold.ToString(ci),
                    Settings.SkipLanes ? "1" : "0", Settings.CullingImt ? "1" : "0", Occlusion.Active ? "1" : "0", Settings.RealOcclusion ? "1" : "0", ActiveCategories(),
                    Settings.OccluderFootprint.ToString(ci), Settings.OccluderHeight.ToString(ci),
                    c.x.ToString("0", ci), c.y.ToString("0", ci), c.z.ToString("0", ci) };
                File.AppendAllText(f, string.Join(";", v) + "\n");
            }
            catch (Exception ex) { Loading.LogOnce("A/B file", ex); }
        }

        string State()
        {
            if (Patch.ErrorText.Length > 0) return "ERROR " + Patch.ErrorText;
            return Patch.HookedCount + " methods | " + Patch.ImtState + " | " + Patch.PoState + " | " + Patch.ShadowsState + " | " + Patch.LanesState + " | " + Patch.ViewTestState;
        }

        void Start()
        {
            ShowMessage("More FPS " + ModVersion.Number + ": " + State() + (Panel.UuiPresent ? " | MF button in Unified UI" : " | MF button on screen") + " | Ctrl+Shift+J panel", 30f);
            windowStart = Time.realtimeSinceStartup;
        }

        void ShowMessage(string s, float seconds) { message = s; messageUntil = Time.realtimeSinceStartup + seconds; }

        // progress of the building shape analysis: always visible (even without statistics) when there is a
        // large job in progress (first start or after an update), with an estimate of the remaining time
        bool shapesInProgress;
        int shapesStart, shapesDoneBefore;
        float shapesRate;
        float modStart = -1f;

        void ShapeProgress(float now)
        {
            if (!Occlusion.Active) return;
            if (modStart < 0f) modStart = now;
            int doneShapes, queue, fromDiskCount;
            Occlusion.CountShapes(out doneShapes, out queue, out fromDiskCount);
            if (!shapesInProgress)
            {
                // shown only for substantial jobs: a single newly placed building does not deserve a notice
                if (queue < 20) { shapesDoneBefore = doneShapes; return; }
                shapesInProgress = true; shapesStart = doneShapes; shapesRate = 0f;
            }
            float step = Mathf.Max(0, doneShapes - shapesDoneBefore);
            shapesRate = shapesRate <= 0f ? step : shapesRate * 0.9f + step * 0.1f;
            shapesDoneBefore = doneShapes;
            if (queue > 0)
            {
                int total = doneShapes - shapesStart + queue;
                int doneHere = doneShapes - shapesStart;
                string estimate = shapesRate > 0.05f ? string.Format(", about {0} left", FormatDuration(queue / shapesRate)) : "";
                // the startup message stays visible for the first seconds
                if (now - modStart > 6f || now > messageUntil)
                    ShowMessage(string.Format("More FPS: analysing building shapes for occlusion, {0} / {1} ({2:0}%){3}. Runs in the background on spare cores; buildings not analysed yet don't hide anything. Results are saved to disk: next loads take seconds.",
                        doneHere, total, 100f * doneHere / Mathf.Max(1, total), estimate), 2f);
            }
            else
            {
                shapesInProgress = false;
                ShowMessage(string.Format("More FPS: building shapes ready ({0} models, {1} loaded from disk). Occlusion is now fully active.", doneShapes, fromDiskCount), 8f);
            }
        }

        static string FormatDuration(float s)
        {
            if (s < 60f) return string.Format("{0:0} s", Mathf.Max(1f, s));
            return string.Format("{0:0} min", Mathf.Ceil(s / 60f));
        }

        void Update()
        {
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            // [revision 34] only J, K, L and U: the letters that, pressed with Ctrl+Shift, reach none of the mods of a large playset
            // (251 dlls read). Ctrl+Shift for the keys of every day, Ctrl+Shift+Alt for the technical ones. Before: M was also "add money" of
            // Game Anarchy, V and B were Intersection Marking Tool's
            bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt) || Input.GetKey(KeyCode.AltGr);
            bool mainKeys = ctrl && shift && !alt, advancedKeys = ctrl && shift && alt;
            if (mainKeys && Input.GetKeyDown(KeyCode.K) && abPhase < 0)   // [revision 28] not during the A/B test
            {
                Settings.Enabled = !Settings.Enabled;
                Settings.MarkChanged();
                if (!Panel.IsOpen) Settings.SaveIfChanged();   // with the panel open: written when it is closed
                ShowMessage("Culling " + (Settings.Enabled ? "ON" : "OFF") + " | " + State(), 6f);
            }
            if (mainKeys && Input.GetKeyDown(KeyCode.L)) Settings.Statistics = !Settings.Statistics;
            if (advancedKeys && Input.GetKeyDown(KeyCode.L))
            {
                Occlusion.Overlay = !Occlusion.Overlay;
                ShowMessage("Occlusion buffer over the game view: " + (Occlusion.Overlay ? "ON (red = terrain, blue = buildings, yellow = Procedural Objects)" : "off"), 4f);
            }
            if (Occlusion.Overlay) Occlusion.RefreshPreviews();
            if (advancedKeys && Input.GetKeyDown(KeyCode.K)) StartAB();
            if (mainKeys && Input.GetKeyDown(KeyCode.J)) Panel.Toggle();
            AdvanceAB();
            Panel.Refresh();
            // with no panel open, no OnGUI layout pass (it costs every frame)
            useGUILayout = Panel.IsOpen;
            Panel.LayoutActive = useGUILayout;
            if (advancedKeys && Input.GetKeyDown(KeyCode.U))
            {
                if (Occlusion.Active) Occlusion.Deactivate(); else Occlusion.Activate();
                ShowMessage("Occlusion: " + (Occlusion.Active ? (Settings.RealOcclusion ? "ON in REAL mode" : "measuring only (hides nothing)") : "off"), 5f);
            }
            if (advancedKeys && Input.GetKeyDown(KeyCode.J))
            {
                Settings.RealOcclusion = !Settings.RealOcclusion;
                Settings.MarkChanged();
                if (!Panel.IsOpen) Settings.SaveIfChanged();   // with the panel open: written when it is closed
                if (Settings.RealOcclusion && !Occlusion.Active) Occlusion.Activate();
                ShowMessage("REAL occlusion culling: " + (Settings.RealOcclusion ? "ON (hides covered objects)" : "off (measuring only)"), 5f);
            }

            Occlusion.UpdateMainThread();

            // counts of the frame just drawn, for the automatic pause of size culling
            Cull.LastEvaluated = Cull.decalsEvaluated + Cull.propsEvaluated + Cull.imtEvaluated + Cull.lanesEvaluated + Occlusion.TreesEvaluated + Occlusion.NetworksEvaluated;
            Cull.LastCulled = Cull.decalsCulled + Cull.propsCulled + Cull.imtCulled + Cull.lanesSkipped + Occlusion.SmallTreesCulled + Occlusion.SmallNetworksCulled
                + Cull.shadowsRemoved;   // removed shadows are also saved work: the pause would lose them
            decalsEvaluatedSum += Cull.decalsEvaluated; decalsCulledSum += Cull.decalsCulled; propsEvaluatedSum += Cull.propsEvaluated; propsCulledSum += Cull.propsCulled;
            imtEvaluatedSum += Cull.imtEvaluated; imtCulledSum += Cull.imtCulled; shadowsRemovedSum += Cull.shadowsRemoved; lanesEvaluatedSum += Cull.lanesEvaluated; lanesSkippedSum += Cull.lanesSkipped;
            smallTreesSum += Occlusion.SmallTreesCulled; treesEvaluatedSum += Occlusion.TreesEvaluated; smallNetworksSum += Occlusion.SmallNetworksCulled; networksEvaluatedSum += Occlusion.NetworksEvaluated;
            farNetworksRemovedSum += Occlusion.FarNetworksRemoved; farNetworksEvaluatedSum += Occlusion.FarNetworksEvaluated;
            doubleBuildingsSum += DoubleBuildings.Skipped; DoubleBuildings.Skipped = 0;   // [revision 29]
            Occlusion.SmallTreesCulled = Occlusion.TreesEvaluated = Occlusion.SmallNetworksCulled = Occlusion.NetworksEvaluated = 0;
            Occlusion.FarNetworksRemoved = Occlusion.FarNetworksEvaluated = 0;
            Cull.decalsEvaluated = Cull.decalsCulled = Cull.propsEvaluated = Cull.propsCulled = 0;
            Cull.imtEvaluated = Cull.imtCulled = Cull.shadowsRemoved = Cull.lanesEvaluated = Cull.lanesSkipped = 0;
            windowFrames++;
            float now = Time.realtimeSinceStartup;
            if (now - windowStart >= 1f)
            {
                float n = Mathf.Max(1, windowFrames);
                float fps = windowFrames / (now - windowStart);
                // [revision 15] text on several lines, one item per line (before it was a single very long line)
                statText = string.Format("SIZE CULLING  {0}   -   {1:0.0} fps\n" +
                    "Culled per frame (culled / checked):\n" +
                    "   decals  {2:0} / {3:0}\n   props  {4:0} / {5:0}\n   IMT markings  {6:0} / {7:0}\n" +
                    "   small and medium trees  {11:0} / {12:0}\n   small networks  {13:0} / {14:0}\n   far network meshes  {15:0} / {16:0}\n" +
                    "   whole distant lanes skipped  {9:0} / {10:0}\n   prop shadows removed  {8:0}",
                    Settings.Enabled ? (Occlusion.CullPaused ? "ON but PAUSED here (" + Occlusion.CullPauseReason() + ", one check per second)" : "ON") : "OFF", fps, decalsCulledSum / n, decalsEvaluatedSum / n, propsCulledSum / n, propsEvaluatedSum / n, imtCulledSum / n, imtEvaluatedSum / n, shadowsRemovedSum / n, lanesSkippedSum / n, lanesEvaluatedSum / n, smallTreesSum / n, treesEvaluatedSum / n, smallNetworksSum / n, networksEvaluatedSum / n, farNetworksRemovedSum / n, farNetworksEvaluatedSum / n);
                // [revision 29] distant buildings already in their merged block: LOD models not drawn a second time
                statText += string.Format("\n   distant building models already in their block, not redrawn  {0:0}", doubleBuildingsSum / n) + (DoubleBuildings.State != "" ? "  (" + DoubleBuildings.State + ")" : "");
                statText += Occlusion.ShadowsText(n);   // [revision 7] small shadows removed, by category
                smallTreesSum = treesEvaluatedSum = smallNetworksSum = networksEvaluatedSum = farNetworksRemovedSum = farNetworksEvaluatedSum = doubleBuildingsSum = 0;
                if (Settings.Statistics) Log(fps, n);
                Occlusion.CloseSecond(n, Settings.Statistics);   // occlusion_log only with statistics (it kept growing)
                Occlusion.ShadowsSecond();
                ShapeProgress(now);
                decalsEvaluatedSum = decalsCulledSum = propsEvaluatedSum = propsCulledSum = imtEvaluatedSum = imtCulledSum = shadowsRemovedSum = lanesEvaluatedSum = lanesSkippedSum = 0; windowFrames = 0; windowStart = now;
            }
        }

        void Log(float fps, float n)
        {
            try
            {
                if (statFile == null)
                {
                    string folder = Settings.DataFolder();
                    Directory.CreateDirectory(folder);
                    statFile = Path.Combine(folder, "stats_log.csv");
                    if (!File.Exists(statFile))
                        File.AppendAllText(statFile, "time;culling;fps;decals_culled;decals_checked;props_culled;props_checked;imt_culled;imt_checked;shadows_removed;lanes_skipped;lanes_checked;decal_threshold;prop_threshold;shadow_threshold;cam_x;cam_y;cam_z\n");
                }
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                Vector3 c = Cull.camPos;
                string[] v = {
                    DateTime.Now.ToString("HH:mm:ss"), Settings.Enabled ? "ON" : "OFF", fps.ToString("0.0", ci),
                    (decalsCulledSum / n).ToString("0", ci), (decalsEvaluatedSum / n).ToString("0", ci), (propsCulledSum / n).ToString("0", ci), (propsEvaluatedSum / n).ToString("0", ci),
                    (imtCulledSum / n).ToString("0", ci), (imtEvaluatedSum / n).ToString("0", ci), (shadowsRemovedSum / n).ToString("0", ci), (lanesSkippedSum / n).ToString("0", ci), (lanesEvaluatedSum / n).ToString("0", ci),
                    Settings.DecalThreshold.ToString(ci), Settings.PropThreshold.ToString(ci), Settings.ShadowThreshold.ToString(ci),
                    c.x.ToString("0", ci), c.y.ToString("0", ci), c.z.ToString("0", ci) };
                File.AppendAllText(statFile, string.Join(";", v) + "\n");
            }
            catch (Exception ex) { Loading.LogOnce("statistics file", ex); }
        }

        static GUIStyle style;
        static Texture2D background;

        static GUIStyle GetStyle()
        {
            if (style != null) return style;
            background = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            background.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.8f));
            background.Apply();
            style = new GUIStyle(GUI.skin.label);
            style.normal.background = background;
            style.normal.textColor = new Color(1f, 0.92f, 0.3f);
            style.wordWrap = true;
            style.fontSize = Mathf.Clamp(Mathf.RoundToInt(Screen.height / 120f), 11, 18);   // [revision 15] proportional to the screen
            style.padding = new RectOffset(11, 11, 6, 6);
            return style;
        }

        static float DrawLine(string text, float y)
        {
            GUIStyle st = GetStyle();
            float widthPx = Mathf.Min(1800f, Screen.width - 40f);
            float height = st.CalcHeight(new GUIContent(text), widthPx);
            GUI.Label(new Rect(20, y, widthPx, height), text, st);
            return y + height + 6f;
        }

        void OnGUI()
        {
            float y = 126f;
            GUI.color = Color.white;
            if (Occlusion.Active && Occlusion.Overlay && Occlusion.PreviewOverlay != null)
                GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), Occlusion.PreviewOverlay, ScaleMode.StretchToFill, true);
            if (Time.realtimeSinceStartup < messageUntil) y = DrawLine(message, y);
            // [revision 17] on-screen statistics: size culling on the left with occlusion below it; on the right
            // the buffer preview, twice as large as before (up to about 1100 px wide in 4K). The panel
            // area is left free, if it is open. Statistics mode only
            if (Settings.Statistics)
            {
                GUIStyle st = GetStyle();
                float freeRight = Screen.width - (Panel.IsOpen ? Panel.WindowWidth + 40f : 20f);
                float textWidth = Mathf.Min(1000f, (Screen.width - 60f) * 0.36f);
                float heightA = st.CalcHeight(new GUIContent(statText), textWidth);
                GUI.Label(new Rect(20, y, textWidth, heightA), statText, st);
                if (Occlusion.Active)
                {
                    if (Occlusion.OverlayText.Length > 0)
                    {
                        float heightB = st.CalcHeight(new GUIContent(Occlusion.OverlayText), textWidth);
                        GUI.Label(new Rect(20, y + heightA + 8f, textWidth, heightB), Occlusion.OverlayText, st);
                    }
                    Texture2D t = Occlusion.Preview;
                    if (t != null)
                    {
                        float xI = 20 + textWidth + 20;
                        float iconWidth = Mathf.Min(Screen.width * 0.29f, freeRight - xI);
                        if (iconWidth > 100f) { float k = iconWidth / t.width; GUI.DrawTexture(new Rect(xI, y, t.width * k, t.height * k), t); }
                    }
                }
            }
            Panel.Draw(StartAB, abPhase >= 0);
        }

        void OnDestroy() { if (abPhase >= 0) { Settings.Enabled = Settings.EnabledBeforeTest; Settings.TestAB = false; abPhase = -1; } Occlusion.Deactivate(); }   // [revision 28] interrupted A/B test: restore the setting
    }

    // [revision 29] distant buildings drawn twice.
    // Far away the game draws the buildings of a 384 m square as one merged block (their LOD models). If another
    // layer of the same square is still "near" (for example the props layer, kept near by a prop that is visible from
    // very far), BuildingManager.EndRenderingImpl walks all the buildings of the square one by one with the near
    // layers plus the layers drawn by the block: each building then draws its props (needed) and also its own LOD
    // model, which the block already contains (the same model in the same place: a second copy).
    // Here, only inside that walk, a building whose layer is drawn by the block of its square (rendered, not near) and
    // whose model the game put into the block (CanUseGroupMesh) does not draw its LOD model again; everything else
    // (props, problem icons, the full model if a mod makes it visible at that distance) goes the game's way.
    public static class DoubleBuildings
    {
        public static int Skipped;          // LOD models not drawn in the frame (statistics)
        public static bool Ready;          // all the game methods were found and hooked
        public static string State = "";    // "" = ok; otherwise why it is off (statistics)
        static bool inManager;             // inside BuildingManager.EndRenderingImpl
        static bool skipLod;               // the building being drawn: its LOD model is already in the block
        static Vector3 blockMin, blockMax;  // box of the block (from the lots): culling and occlusion of the block use it

        public static void PrefixManager() { inManager = true; skipLod = false; }
        // finalizers (also when the game method throws): no flag stays set after the walk
        public static void FinalizerManager() { inManager = false; skipLod = false; }

        // Building.RenderInstance(CameraInfo, ushort, int): decides for this building (the game calls it only from the walk)
        public static void PrefixBuilding(ref Building __instance, ushort buildingID, int layerMask, out bool __state)
        {
            __state = skipLod;
            skipLod = false;
            if (!inManager || !Ready || !Settings.Enabled || !Settings.SkipDoubles) return;
            try
            {
                BuildingInfo info = __instance.Info;
                if ((object)info == null) return;
                int layerIndex = info.m_prefabDataLayer;
                if (layerIndex < 0 || layerIndex > 31) return;
                int bit = 1 << layerIndex;
                if ((layerMask & bit) == 0) return;
                // only the walk of the squares with a near layer (it adds the near layers to the mask): the second walk, of
                // the buildings the game never puts into the block, passes the mask without them
                RenderGroup[] groups = RenderManager.instance.m_groups;
                // upgrading (two models drawn while the new one grows) or collapsed (scaled ruins): the game's way
                if ((__instance.m_flags & (Building.Flags.Collapsed | Building.Flags.Upgrading)) != 0) return;
                // square of the building: the same calculation as BuildingManager (building grid of 64 m cells, 6 x 6 per square)
                Vector3 pos = __instance.m_position;
                int cx = Mathf.Clamp((int)(pos.x / 64f + 135f), 0, 269);
                int cz = Mathf.Clamp((int)(pos.z / 64f + 135f), 0, 269);
                int gi = (cz * 45 / 270) * 45 + cx * 45 / 270;
                if (groups == null || gi < 0 || gi >= groups.Length) return;
                RenderGroup g = groups[gi];
                if (g == null) return;
                // the building layer of the square is drawn as a block in this frame (rendered and not near)
                if ((g.m_layersRendered & bit) == 0 || (g.m_instanceMask & bit) != 0) return;
                if ((layerMask & g.m_instanceMask) == 0) return;
                RenderGroup.MeshLayer ml = g.GetLayer(layerIndex);
                if (ml == null || ml.m_mesh == null) return;
                // block waiting to be rebuilt (a building just changed): it may not contain this building yet
                if (ml.m_dataDirty || ml.m_meshDirty) return;
                // the game puts the model into the block only for these buildings (the others are drawn one by one)
                if (!info.m_buildingAI.CanUseGroupMesh(buildingID, ref __instance)) return;
                blockMin = ml.m_bounds.min; blockMax = ml.m_bounds.max;
                skipLod = true;
            }
            catch (Exception ex) { Loading.LogOnce("buildings already in a block", ex); skipLod = false; }
        }

        public static void FinalizerBuilding(bool __state) { skipLod = __state; }

        // BuildingAI.RenderMesh, main model: skipped only when the game would draw the LOD model (the full model,
        // if near enough for it, is still drawn)
        public static bool PrefixModel(RenderManager.CameraInfo cameraInfo, BuildingInfo info, ref RenderManager.Instance instance)
        {
            if (!skipLod) return true;
            try
            {
                if ((object)info == null || cameraInfo == null || cameraInfo.CheckRenderDistance(instance.m_position, info.m_minLodDistance)) return true;
                if (!IsInsideBlock(instance.m_dataMatrix1, info.m_generatedInfo)) return true;
            }
            catch (Exception ex) { Loading.LogOnce("building model already in a block", ex); return true; }
            Skipped++;
            return false;
        }

        // The block is culled (by Unity at the screen edges, by the occlusion of this mod) with the box of the building lots.
        // A model that sticks out of that box (assets larger than their lot, on the edge of the square) is drawn
        // the game's way: drawn alone it is tested with its own size, so the part outside the box stays visible.
        // Model box (top corners, world position) inside the block box, with the same 2 m margin of the block occlusion.
        static bool IsInsideBlock(Matrix4x4 m, BuildingInfoGen gi)
        {
            if (gi == null) return false;
            Vector3 a = gi.m_min, b = gi.m_max;
            const float M = 2f;
            for (int i = 0; i < 4; i++)
            {
                Vector3 p = m.MultiplyPoint3x4(new Vector3((i & 1) == 0 ? a.x : b.x, b.y, (i & 2) == 0 ? a.z : b.z));
                if (!(p.x >= blockMin.x - M && p.x <= blockMax.x + M && p.z >= blockMin.z - M && p.z <= blockMax.z + M && p.y <= blockMax.y + M)) return false;
            }
            return true;
        }

        // BuildingAI.RenderMesh, sub-models (in the block as well)
        public static bool PrefixSubmodel(RenderManager.CameraInfo cameraInfo, BuildingInfoBase subInfo, Matrix4x4 matrix, ref RenderManager.Instance instance)
        {
            if (!skipLod) return true;
            try
            {
                if ((object)subInfo == null || cameraInfo == null || cameraInfo.CheckRenderDistance(instance.m_position, subInfo.m_minLodDistance)) return true;
                if (!IsInsideBlock(instance.m_dataMatrix1 * matrix, subInfo.m_generatedInfo)) return true;
            }
            catch (Exception ex) { Loading.LogOnce("building part already in a block", ex); return true; }
            Skipped++;
            return false;
        }
    }
}
