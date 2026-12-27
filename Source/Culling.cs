// More FPS
// - Skips decals and props below a pixel threshold (decals: apparent height with orientation; props: apparent diameter)
// - Skips whole lanes of a road segment when even the largest prop would be below the threshold
// - Removes the shadow from props smaller than a threshold (they stay visible)
// - Hysteresis against flickering
// - Intersection Marking Tool markings and props (ImtCull.cs)
// - Exploratory measurement of occlusion culling (Occlusion.cs)
// Keys: Ctrl+Shift+K on/off, Ctrl+Shift+L statistics, Ctrl+Shift+J panel (all of them in Pannello.cs)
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
        public static bool Attivo = true;
        // [revision 28] during the A/B test Attivo is switched on and off: the value saved is the one from before the test
        public static bool ProvaAB, AttivoPrimaProva;
        public static bool CullingProp = true;
        public static float SogliaDecal = 6f;        // [revision 11] default values tuned on a 4K screen
        public static float SogliaProp = 5.75f;
        public static float SogliaOmbra = 6f;
        // [revision 7] all categories: shadow removed if it stays below these pixels on screen (0 = never)
        public static float SogliaOmbraTutti = 4f;   // [revision 35] it was 7
        public static bool DecalOrientate = true;
        public static bool Isteresi = true;
        public static bool SaltaCorsie = true;
        public static bool CullingImt = true;
        public static float SogliaImt = 2f;   // [revision 37] these four: the values the author plays with
        // [revision 11] props that follow the terrain (grass, laid-out surfaces): minimum apparent height (0 = diameter rule)
        public static float SogliaErba = 7f;
        public static float SogliaAlberi = 5.5f;   // small and medium trees: minimum apparent diameter (0 = never)
        public static float SogliaReti = 2f;     // networks (roads, curbs, tracks, surfaces): minimum apparent cross-section
        public static bool OcclusioneReale = true;
        public static float OstacoliPianta = 0.65f;
        public static float OstacoliAltezza = 0.65f;
        public static bool TerrenoOstacolo = true;
        public static bool PausaAutomatica = true;   // occlusion paused where it does not pay off
        // [revision 9] large Procedural Objects as occluders; threshold = second-longest side of the model, in meters
        public static bool OstacoliPo = true;
        public static float PoMinSize = 8f;
        public static bool Diagnostica = false;   // shape analysis files (csv, obj): off by default, can be turned on in the options
        public static bool SoloOmbra = true;
        // [revision 35] high from 8 logical processors up (it was medium): hides a little more, the work is on the worker threads;
        // low below that, where only 2 threads would share it and the game would wait for them
        public static int RisoluzioneOcclusione = Environment.ProcessorCount >= 8 ? 2 : 0;
        public static int CoreOcclusione = 0; // 0 = automatic
        // props, decals, IMT, roads, intersections, buildings, citizens, vehicles, parked cars, small, medium, large trees, Procedural Objects
        public static bool[] OccCategoria = { true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true };
        public static bool Statistiche = false;
        public static bool PulsanteMF = true;
        // [revision 29] distant buildings already in the merged block of their square: their LOD model is not drawn a second time
        public static bool SaltaDoppi = true;
        // [revision 30] faster test of what is inside the view (Inquadratura): same result as the game's
        public static bool InquadraturaVeloce = true;

        // mod data folder (logs, shape memory): outside Addons\Mods, so the game does not mistake it
        // for a local mod without files
        public static string CartellaDati()
        {
            try { return Path.Combine(ColossalFramework.IO.DataLocation.localApplicationData, "MoreFPS"); }
            catch (Exception) { return "MoreFPS"; }
        }

        static string File_()
        {
            try { return Path.Combine(ColossalFramework.IO.DataLocation.localApplicationData, "MoreFPS.cfg"); }
            catch (Exception) { return "MoreFPS.cfg"; }
        }

        static float F(string v) { return float.Parse(v, System.Globalization.CultureInfo.InvariantCulture); }

        public static void Carica()
        {
            try
            {
                string f = File_();
                if (!File.Exists(f)) return;
                foreach (string riga in File.ReadAllLines(f))
                try
                {
                    string[] kv = riga.Split('=');
                    if (kv.Length != 2) continue;
                    string k = kv[0].Trim(), v = kv[1].Trim();
                    switch (k)
                    {
                        case "Enabled": if (ProvaAB) AttivoPrimaProva = v == "1"; else Attivo = v == "1"; break;   // [revision 28] A/B test: phase state untouched
                        case "CullSmallProps": CullingProp = v == "1"; break;
                        case "DecalThreshold": SogliaDecal = F(v); break;
                        case "PropThreshold": SogliaProp = F(v); break;
                        case "ShadowThreshold": SogliaOmbra = F(v); break;
                        case "SmallShadowThreshold": SogliaOmbraTutti = F(v); break;
                        case "DecalOrientation": DecalOrientate = v == "1"; break;
                        case "Hysteresis": Isteresi = v == "1"; break;
                        case "SkipDistantLanes": SaltaCorsie = v == "1"; break;
                        case "CullImt": CullingImt = v == "1"; break;
                        case "ImtThreshold": SogliaImt = F(v); break;
                        case "GroundPropThreshold": SogliaErba = F(v); break;
                        case "TreeThreshold": SogliaAlberi = F(v); break;
                        case "NetworkThreshold": SogliaReti = F(v); break;
                        case "OcclusionHides": OcclusioneReale = v == "1"; break;
                        case "ShowMFButton": PulsanteMF = v == "1"; break;
                        case "FallbackFootprint": OstacoliPianta = F(v); break;
                        case "FallbackHeight": OstacoliAltezza = F(v); break;
                        case "TerrainOccluder": TerrenoOstacolo = v == "1"; break;
                        case "AutoPause": PausaAutomatica = v == "1"; break;
                        case "PoOccluders": OstacoliPo = v == "1"; break;
                        case "PoOccluderMinSize": PoMinSize = Mathf.Clamp(F(v), 4f, 40f); break;
                        case "ShadowOnly": SoloOmbra = v == "1"; break;
                        case "Diagnostics": Diagnostica = v == "1"; break;
                        case "OcclusionResolution": RisoluzioneOcclusione = (int)F(v); break;
                        case "OcclusionCores": CoreOcclusione = (int)F(v); break;
                        case "SkipDoubleBuildings": SaltaDoppi = v == "1"; break;
                        case "FastViewTest": InquadraturaVeloce = v == "1"; break;
                        default:
                            if (k.StartsWith("Occ_"))
                            {
                                int i = Array.IndexOf(Occlusion.CHIAVI, k.Substring(4));
                                if (i >= 0) OccCategoria[i] = v == "1";
                            }
                            break;
                    }
                }
                catch (Exception) { }
            }
            catch (Exception ex) { Loading.Una("settings, reading", ex); }
        }

        static string Categorie()
        {
            string r = "";
            for (int i = 0; i < OccCategoria.Length; i++) r += "Occ_" + Occlusion.CHIAVI[i] + "=" + (OccCategoria[i] ? "1" : "0") + "\n";
            return r;
        }

        public static void Salva()
        {
            try
            {
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                File.WriteAllText(File_(),
                    "Enabled=" + ((ProvaAB ? AttivoPrimaProva : Attivo) ? "1" : "0") + "\n" +
                    "CullSmallProps=" + (CullingProp ? "1" : "0") + "\n" +
                    "DecalThreshold=" + SogliaDecal.ToString(ci) + "\n" +
                    "PropThreshold=" + SogliaProp.ToString(ci) + "\n" +
                    "ShadowThreshold=" + SogliaOmbra.ToString(ci) + "\n" +
                    "SmallShadowThreshold=" + SogliaOmbraTutti.ToString(ci) + "\n" +
                    "DecalOrientation=" + (DecalOrientate ? "1" : "0") + "\n" +
                    "Hysteresis=" + (Isteresi ? "1" : "0") + "\n" +
                    "SkipDistantLanes=" + (SaltaCorsie ? "1" : "0") + "\n" +
                    "CullImt=" + (CullingImt ? "1" : "0") + "\n" +
                    "ImtThreshold=" + SogliaImt.ToString(ci) + "\n" +
                    "GroundPropThreshold=" + SogliaErba.ToString(ci) + "\n" +
                    "TreeThreshold=" + SogliaAlberi.ToString(ci) + "\n" +
                    "NetworkThreshold=" + SogliaReti.ToString(ci) + "\n" +
                    "OcclusionHides=" + (OcclusioneReale ? "1" : "0") + "\n" +
                    "ShowMFButton=" + (PulsanteMF ? "1" : "0") + "\n" +
                    "FallbackFootprint=" + OstacoliPianta.ToString(ci) + "\n" +
                    "FallbackHeight=" + OstacoliAltezza.ToString(ci) + "\n" +
                    "TerrainOccluder=" + (TerrenoOstacolo ? "1" : "0") + "\n" +
                    "AutoPause=" + (PausaAutomatica ? "1" : "0") + "\n" +
                    "PoOccluders=" + (OstacoliPo ? "1" : "0") + "\n" +
                    "PoOccluderMinSize=" + PoMinSize.ToString(ci) + "\n" +
                    "Diagnostics=" + (Diagnostica ? "1" : "0") + "\n" +
                    "ShadowOnly=" + (SoloOmbra ? "1" : "0") + "\n" +
                    "OcclusionResolution=" + RisoluzioneOcclusione + "\n" +
                    "OcclusionCores=" + CoreOcclusione + "\n" +
                    "SkipDoubleBuildings=" + (SaltaDoppi ? "1" : "0") + "\n" +
                    "FastViewTest=" + (InquadraturaVeloce ? "1" : "0") + "\n" + Categorie());
            }
            catch (Exception ex) { Loading.Una("settings, writing", ex); }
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
            try { Settings.Carica(); } catch (Exception e) { Loading.Registra("settings not loaded", e); }
            // [revision 25] standard CitiesHarmony.API flow: if the Workshop mod "Harmony" is missing the player is asked to
            // subscribe to it, and the start in an already loaded city waits until Harmony is ready
            try { CitiesHarmony.API.HarmonyHelper.DoOnHarmonyReady(AvviaSeCittaCaricata); }
            catch (Exception e) { Loading.Registra("Harmony check failed", e); }
        }

        // enabled with a city already loaded: start now (otherwise Loading.OnLevelLoaded starts the mod)
        static void AvviaSeCittaCaricata()
        {
            try { if (LoadingManager.exists && LoadingManager.instance.m_loadingComplete) Loading.Avvia(); }
            catch (Exception e) { Loading.Registra("start failed", e); }
        }

        public void OnDisabled()
        {
            try { Loading.Ferma(); } catch (Exception e) { Loading.Registra("stop failed", e); }
        }

        static string Fmt(float v) { return v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture); }

        // slider with the value written in the label (short labels so they do not overlap)
        static void Cursore(UIHelperBase g, string testo, float min, float max, float passo, float valore, Action<float> imposta)
        {
            ColossalFramework.UI.UILabel etichetta = null;
            object o = g.AddSlider(testo + ": " + Fmt(valore), min, max, passo, valore, v =>
            {
                imposta(v);
                Settings.Salva();
                if (etichetta != null) etichetta.text = testo + ": " + Fmt(v);
            });
            try
            {
                ColossalFramework.UI.UISlider sl = o as ColossalFramework.UI.UISlider;
                if (sl != null && sl.parent != null)
                {
                    etichetta = sl.parent.Find<ColossalFramework.UI.UILabel>("Label");
                    if (etichetta != null) { etichetta.autoHeight = false; etichetta.height = 20f; etichetta.wordWrap = false; }
                }
            }
            catch (Exception) { }
        }

        static void Casella(UIHelperBase g, string testo, bool valore, Action<bool> imposta)
        {
            g.AddCheckbox(testo, valore, v => { imposta(v); Settings.Salva(); });
        }

        public void OnSettingsUI(UIHelperBase helper)
        {
            try { OpzioniUI(helper); }
            catch (Exception e) { Loading.Registra("options page failed", e); }
        }

        void OpzioniUI(UIHelperBase helper)
        {
            Settings.Carica();
            UIHelperBase g = helper.AddGroup("General  (in game: panel with Ctrl+Shift+J or the MF button)");
            Casella(g, "Culling enabled", Settings.ProvaAB ? Settings.AttivoPrimaProva : Settings.Attivo, v => { if (Settings.ProvaAB) Settings.AttivoPrimaProva = v; else Settings.Attivo = v; });   // [revision 28] during the A/B test: the value restored at the end
            Casella(g, "Hysteresis (prevents popping)", Settings.Isteresi, v => Settings.Isteresi = v);

            UIHelperBase nota = helper.AddGroup("Pixel values below are 4K pixels, scaled to your resolution automatically");
            nota.AddSpace(1);
            UIHelperBase d = helper.AddGroup("Decals (apparent height in pixels at 4K)");
            Cursore(d, "Decal threshold", 0.25f, 16f, 0.25f, Settings.SogliaDecal, v => Settings.SogliaDecal = v);
            Casella(d, "Take orientation into account", Settings.DecalOrientate, v => Settings.DecalOrientate = v);

            UIHelperBase p = helper.AddGroup("Props (apparent diameter in pixels at 4K)");
            Casella(p, "Cull small props", Settings.CullingProp, v => Settings.CullingProp = v);
            Cursore(p, "Prop threshold", 0.25f, 16f, 0.25f, Settings.SogliaProp, v => Settings.SogliaProp = v);
            Cursore(p, "Ground-following props (grass, surfaces): minimum apparent height (0 = use the prop threshold)", 0f, 16f, 0.25f, Settings.SogliaErba, v => Settings.SogliaErba = v);
            Cursore(p, "Remove prop shadow when the prop is below (0 = never)", 0f, 64f, 1f, Settings.SogliaOmbra, v => Settings.SogliaOmbra = v);
            Casella(p, "Skip whole distant lanes", Settings.SaltaCorsie, v => Settings.SaltaCorsie = v);

            UIHelperBase i = helper.AddGroup("Intersection Marking Tool (lines, crosswalks)");
            Casella(i, "Cull small IMT markings", Settings.CullingImt, v => Settings.CullingImt = v);
            Cursore(i, "IMT marking threshold", 0.25f, 16f, 0.25f, Settings.SogliaImt, v => Settings.SogliaImt = v);

            UIHelperBase pr = helper.AddGroup("Objects too small on screen (pixels at 4K, 0 = never)");
            Cursore(pr, "Small and medium trees (under 15 m): minimum size", 0f, 16f, 0.25f, Settings.SogliaAlberi, v => Settings.SogliaAlberi = v);
            Cursore(pr, "Networks (roads, curbs, tracks, surfaces): minimum cross-section", 0f, 16f, 0.25f, Settings.SogliaReti, v => Settings.SogliaReti = v);

            UIHelperBase om = helper.AddGroup("Shadows (apparent size of the shadow in pixels, from sun direction and object height)");
            Cursore(om, "Remove shadows smaller than (all objects, 0 = never)", 0f, 32f, 0.5f, Settings.SogliaOmbraTutti, v => Settings.SogliaOmbraTutti = v);

            UIHelperBase ed = helper.AddGroup("Buildings");
            Casella(ed, "Do not draw a second time the distant buildings already in the merged block of their square", Settings.SaltaDoppi, v => Settings.SaltaDoppi = v);
            Casella(ed, "Faster test of what is inside the view (same result)", Settings.InquadraturaVeloce, v => Settings.InquadraturaVeloce = v);   // [revision 30]

            UIHelperBase o = helper.AddGroup("Occlusion culling - Ctrl+Shift+Alt+U measure, Ctrl+Shift+Alt+J real");
            Casella(o, "Really hide objects covered by buildings", Settings.OcclusioneReale, v => Settings.OcclusioneReale = v);
            Cursore(o, "Unreadable models only - fallback occluder: footprint %", 50f, 100f, 5f, Settings.OstacoliPianta * 100f, v => Settings.OstacoliPianta = v / 100f);
            Cursore(o, "Unreadable models only - fallback occluder: height %", 50f, 100f, 5f, Settings.OstacoliAltezza * 100f, v => Settings.OstacoliAltezza = v / 100f);
            Casella(o, "Use terrain (hills) as occluder too", Settings.TerrenoOstacolo, v => Settings.TerrenoOstacolo = v);
            Casella(o, "Pause occlusion automatically where it does not pay off", Settings.PausaAutomatica, v => Settings.PausaAutomatica = v);
            Casella(o, "Large Procedural Objects hide what is behind them (occluders, like buildings)", Settings.OstacoliPo, v => Settings.OstacoliPo = v);
            Cursore(o, "Procedural Objects as occluders: minimum size in metres (second longest side of the object)", 4f, 40f, 1f, Settings.PoMinSize, v => Settings.PoMinSize = v);
            Casella(o, "Hidden buildings and trees with visible shadow: draw shadow only", Settings.SoloOmbra, v => Settings.SoloOmbra = v);
            Cursore(o, "Buffer resolution (0 low 256x144, 1 medium 384x216, 2 high 512x288)", 0f, 2f, 1f, Settings.RisoluzioneOcclusione, v => Settings.RisoluzioneOcclusione = (int)v);
            Cursore(o, "Occlusion cores (0 = automatic, here " + Occlusion.CoreAutomatici() + "; applies after restart)", 0f, 16f, 1f, Settings.CoreOcclusione, v => Settings.CoreOcclusione = (int)v);
            for (int k = 0; k < Occlusion.NCAT; k++)
            {
                int idx = k;
                Casella(o, "Category: " + Occlusion.NOMI[idx], Settings.OccCategoria[idx], v => Settings.OccCategoria[idx] = v);
            }
        }
    }

    public class Loading : LoadingExtensionBase
    {
        static GameObject go;

        // [revision 23] line in the game log: whoever tests the mod (or helps with it) immediately sees what happened
        public static void Registra(string cosa, Exception e)
        {
            try { Debug.Log("[More FPS] " + cosa + (e != null ? ": " + e : "")); } catch (Exception) { }
        }

        // [revision 33] errors after which the mod goes on by itself: they were silent. The first one of every place goes to the
        // game log, the others do not (some places run thousands of times per frame). Any thread.
        static readonly HashSet<string> giaScritti = new HashSet<string>();
        public static void Una(string dove, Exception e)
        {
            lock (giaScritti) if (!giaScritti.Add(dove)) return;
            Registra("error, the mod goes on (written once per city): " + dove, e);
        }

        // [revision 23] in the editors (maps, assets, themes, scenarios) the mod does not start: it is made for gameplay
        static bool InEditor()
        {
            try
            {
                if (!ToolManager.exists || ToolManager.instance.m_properties == null) return false;
                return (ToolManager.instance.m_properties.m_mode & ItemClass.Availability.Game) == 0;
            }
            catch (Exception) { return false; }
        }

        public static void Avvia()
        {
            if (go != null) return;
            if (InEditor()) { Registra("not started: editor mode", null); return; }
            lock (giaScritti) giaScritti.Clear();
            go = new GameObject("MoreFPS");
            go.AddComponent<MoreFpsBehaviour>();
            Occlusion.AzzeraForme();
            Occlusion.AzzeraAree();
            Patch.Applica();
            Panel.RegistraUui();
            // real occlusion on (default): starts by itself on loading, no keys needed
            if (Settings.OcclusioneReale && !Occlusion.Attiva) { try { Occlusion.Avvia(); } catch (Exception e) { Registra("occlusion not started", e); } }
            Registra("version " + Versione.Numero + " started. Harmony: " + Patch.HarmonyUsato + ", hooks: " + Patch.Agganciati
                + (Patch.NonAgganciati.Length > 0 ? ", NOT hooked: " + Patch.NonAgganciati : "")
                + (Patch.Errore.Length > 0 ? ", error: " + Patch.Errore : "")
                + ". " + (Patch.StatoPo.Length > 0 ? Patch.StatoPo : "PO: -") + ". " + (Patch.StatoImt.Length > 0 ? Patch.StatoImt : "IMT: -")
                + (Patch.StatoInquadratura.Length > 0 ? ". " + Patch.StatoInquadratura : "")
                + ". Occlusion: " + (Occlusion.Attiva ? "on" : "off"), null);
        }

        public static void Ferma()
        {
            Patch.Rimuovi();
            Occlusion.Ferma();
            Occlusion.PoFineCitta();   // [revision 10] no Procedural Objects kept in memory after the city is closed
            Panel.Distruggi();
            if (go != null) { UnityEngine.Object.Destroy(go); go = null; }
        }

        public override void OnLevelLoaded(LoadMode mode)
        {
            try { Avvia(); } catch (Exception e) { Registra("start failed", e); }
        }

        public override void OnLevelUnloading()
        {
            try { Ferma(); } catch (Exception e) { Registra("stop failed", e); }
        }
    }

    public static class Cull
    {
        static int frameCache = -1;
        static RenderManager.CameraInfo camCache;
        public static Vector3 camPos;
        public static float focale = 1000f;
        // [revision 11] all pixel thresholds are "pixels of a 4K screen" (2160 rows): the focal length is computed on
        // 2160 rows whatever the resolution, so on a lower screen the real threshold shrinks proportionally
        // (1440p: x0.67, 1080p: x0.5) and the same visual angle disappears. scalaSchermo = real rows / 2160 (text only)
        public const float RIGHE_RIFERIMENTO = 2160f;
        public static float scalaSchermo = 1f;
        public static bool SenzaOmbra;

        public static int decalValutate, decalScartate, propValutati, propScartati, imtValutate, imtScartate, ombreTolte, corsieValutate, corsieSaltate;
        // size culling suspended in this frame (automatic pause: occlusion paused and almost nothing skipped)
        public static bool Sospeso;
        public static int UltimiValutati, UltimiScartati;
        // time of the "size" check (1 in 16 measured): average cost of one evaluation, for the timed pause
        public static long TempoCampioni; public static int NumCampioni;
        static int contaC;
        static long InizioC() { return (++contaC & 15) == 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0; }
        static void FineC(long t0) { if (t0 == 0) return; TempoCampioni += System.Diagnostics.Stopwatch.GetTimestamp() - t0; NumCampioni++; }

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
        struct HysteresisEntry { public ulong chiave; public int frame; public int riserva; }
        const int IST_PROVE = 16, IST_BIT_MIN = 16, IST_BIT_MAX = 21;
        static int istBit = IST_BIT_MIN, istSposta = 64 - IST_BIT_MIN;
        static HysteresisEntry[] ist = NuovaIst(IST_BIT_MIN);
        static int istScritture;   // writes in the current frame (approx. = live entries)

        static HysteresisEntry[] NuovaIst(int bit)
        {
            HysteresisEntry[] t = new HysteresisEntry[(1 << bit) + IST_PROVE];
            for (int i = 0; i < t.Length; i++) t[i].frame = int.MinValue;   // never written
            return t;
        }

        // doubles the table, copying the entries live in frame f (the others no longer count)
        static void IstCresci(int f)
        {
            HysteresisEntry[] v = ist;
            int bit = istBit + 1;
            HysteresisEntry[] t = NuovaIst(bit);
            int sposta = 64 - bit;
            for (int j = 0; j < v.Length; j++)
            {
                if (v[j].frame < f - 2) continue;
                int i0 = (int)((v[j].chiave * 0x9E3779B97F4A7C15UL) >> sposta), k = i0;
                while (k < i0 + IST_PROVE - 1 && t[k].frame != int.MinValue) k++;
                t[k].chiave = v[j].chiave; t[k].frame = v[j].frame;
            }
            ist = t; istBit = bit; istSposta = sposta;
        }

        // writes "skipped in frame f" (like scartatiDi[key] = f)
        static void IstScrivi(ulong chiave, int f)
        {
            HysteresisEntry[] t = ist;
            int i0 = (int)((chiave * 0x9E3779B97F4A7C15UL) >> istSposta);
            istScritture++;
            if (t[i0].chiave == chiave) { t[i0].frame = f; return; }   // normal case: it was already there from the previous frame
            int libero = t[i0].frame < f - 2 ? i0 : -1;
            for (int i = i0 + 1; i < i0 + IST_PROVE; i++)
            {
                if (t[i].chiave == chiave) { t[i].frame = f; return; }
                if (libero < 0 && t[i].frame < f - 2) libero = i;
            }
            if (libero < 0)
            {
                // 16 slots in a row all live: table too full, it is doubled and retried
                if (istBit < IST_BIT_MAX) { IstCresci(f); istScritture--; IstScrivi(chiave, f); return; }
                libero = i0;   // at the limit: the first one loses its hysteresis (becomes visible again inside the band)
            }
            t[libero].chiave = chiave; t[libero].frame = f;
        }

        // true if the key was skipped in the last 2 frames; in that case the entry is renewed
        // (like TryGetValue + "last >= f - 2" + scartatiDi[key] = f)
        static bool IstRinnova(ulong chiave, int f)
        {
            HysteresisEntry[] t = ist;
            int i0 = (int)((chiave * 0x9E3779B97F4A7C15UL) >> istSposta);
            for (int i = i0; i < i0 + IST_PROVE; i++)
                if (t[i].chiave == chiave)
                {
                    if (t[i].frame < f - 2) return false;
                    t[i].frame = f; istScritture++;
                    return true;
                }
            return false;
        }

        // [revision 13] separate coordinates (no copy of the Vector3 at every call) and limits written by hand: the
        // same numbers as Mathf.Clamp (which is "if below the minimum, the minimum; otherwise if above the maximum, the maximum")
        static ulong Chiave(float px, float py, float pz, int prefab)
        {
            int ix = (int)((px + 20000f) * 4f), iz = (int)((pz + 20000f) * 4f), iy = (int)((py + 2000f) * 4f);
            if (ix < 0) ix = 0; else if (ix > 262143) ix = 262143;
            if (iz < 0) iz = 0; else if (iz > 262143) iz = 262143;
            if (iy < 0) iy = 0; else if (iy > 16383) iy = 16383;
            return (ulong)(uint)ix | ((ulong)(uint)iz << 18) | ((ulong)(uint)iy << 36) | ((ulong)(uint)(prefab & 0x3FFF) << 50);
        }

        // true = visible. Hysteresis "band": between threshold and threshold*1.25 it stays as it was
        static bool Decidi(float px, float py, float pz, int prefab, float pixel, float soglia)
        {
            // most common case: well above the threshold -> visible, without computing the key or touching the table
            if (pixel >= soglia * 1.25f) return true;
            if (!Settings.Isteresi) return pixel >= soglia;
            ulong chiave = Chiave(px, py, pz, prefab);
            int f = frameCache;
            if (pixel < soglia)
            {
                IstScrivi(chiave, f);
                return false;
            }
            return !IstRinnova(chiave, f);
        }

        public static void Prepara(RenderManager.CameraInfo ci)
        {
            int f = Occlusion.FotogrammaRender();
            // [revision 13] reference comparison written by hand (no call); cleaning the dictionary is no longer
            // needed (hysteresis table: expired entries are free slots)
            if (f == frameCache && (object)ci == (object)camCache) return;
            if (f != frameCache)
            {
                // hysteresis table: kept below 45% live slots (short probes, small table), see IstCresci
                if (istScritture > (9 << istBit) / 20 && istBit < IST_BIT_MAX) IstCresci(frameCache);
                istScritture = 0;
            }
            frameCache = f;
            camCache = ci;
            camPos = ci.m_position;
            Camera c = ci.m_camera;
            if (c != null)
            {
                float fov = c.fieldOfView * Mathf.Deg2Rad;
                float alt = c.pixelHeight > 0 ? c.pixelHeight : Screen.height;
                scalaSchermo = alt / RIGHE_RIFERIMENTO;
                focale = (RIGHE_RIFERIMENTO * 0.5f) / Mathf.Tan(fov * 0.5f);
            }
        }

        // ---------------------------------------------------------------- evaluation of a prop or decal
        // returns true if it must be drawn; sets senzaOmbra if it is small enough to remove its shadow
        public static bool ValutaProp(RenderManager.CameraInfo ci, PropInfo info, Vector3 position, float scale, float angle, bool daImt, out bool senzaOmbra)
        {
            senzaOmbra = false;
            // [revision 5] "(object)info == null": reference comparison, not Unity's (4-5 calls every time)
            // [revision 17] "markers" (invisible in gameplay) were always left to the game; but those with an effect
            // (the game's "Smoke Marker" and similar: smoke, steam, lights) are the very source of the effect, and before
            // they were never hidden, not even behind a building. Now they go through occlusion with the effects margin
            // (40 m for particles); size culling leaves them alone anyway (they have effects)
            if (!Settings.Attivo || ci == null || (object)info == null || (info.m_isMarker && !info.m_hasEffects)) return true;
            // size culling in automatic pause: only the "size" part is skipped; occlusion (which has its own
            // independent pause) still applies
            bool sosp = Sospeso;
            // [revision 3] also with occlusion paused in this frame (or metro view / second camera):
            // nothing is left to do, exit before any other computation
            if (sosp && (!Occlusion.Attiva || Occlusion.Spento())) return true;
            PropInfoGen gen = info.m_generatedInfo;
            if ((object)gen == null) return true;
            if (!sosp) Prepara(ci);
            // [revision 5] model sizes and center as separate numbers: the same calculations as before without the
            // Unity Vector3 operations (a call with a copy of the struct for every product, sum or length)
            float sx = gen.m_size.x * scale, sy = gen.m_size.y * scale, sz = gen.m_size.z * scale;      // size
            float gx = gen.m_center.x * scale, gy = gen.m_center.y * scale, gz = gen.m_center.z * scale; // model center
            float px = position.x, py = position.y, pz = position.z;

            if (info.m_isDecal)
            {
                if (!sosp)
                {
                    long tc = InizioC();
                    if (daImt) imtValutate++; else decalValutate++;
                    float h = camPos.y - py;
                    bool vis = true;
                    // [revision 32] at or above the camera the size formula does not hold: only the size part is skipped (before,
                    // occlusion too, and a decal on a high road was drawn even behind a building)
                    if (!(h < 0.5f))
                    {
                        float dx = px - camPos.x, dz = pz - camPos.z;
                        float dh2 = dx * dx + dz * dz;
                        float d2 = dh2 + h * h;
                        float lato = sx > sz ? sx : sz;
                        float s = lato;
                        if (Settings.DecalOrientate && !daImt && !RotazioneLibera && dh2 > 1f)
                        {
                            float inv = 1f / Mathf.Sqrt(dh2);
                            float ux = dx * inv, uz = dz * inv;
                            // [revision 13] sine and cosine from the Occlusion.SenCos table (exactly the same values
                            // as Mathf.Sin / Mathf.Cos): they were two trigonometric functions for EVERY decal, at every frame
                            float sa, ca;
                            Occlusion.SenCos(angle, out sa, out ca);
                            // rotation AngleAxis(angle, down): local z axis -> (-sin, cos), local x axis -> (cos, sin)
                            float radiale = Mathf.Abs(sz * (-sa * ux + ca * uz)) + Mathf.Abs(sx * (ca * ux + sa * uz));
                            s = Mathf.Max(radiale, 0.25f * lato);
                        }
                        float pixel = s * h / d2 * focale;
                        vis = Decidi(px, py, pz, info.m_prefabDataIndex, pixel, Settings.SogliaDecal);
                    }
                    FineC(tc);
                    if (!vis) { if (daImt) imtScartate++; else decalScartate++; return false; }
                }
                // decals that follow the terrain: on a slope they spread over heights different from that of the anchor point:
                // [revision 11] volume from the lowest to the highest terrain under the footprint (Occlusion.NascondiConforme)
                if (Occlusion.Attiva && info.m_requireHeightMap)
                {
                    float rc = Mathf.Sqrt(sx * sx + sz * sz) * 0.5f + Mathf.Sqrt(gx * gx + gz * gz);
                    if (Occlusion.NascondiConforme(daImt ? Occlusion.CAT_IMT : Occlusion.CAT_DECAL, px, py, pz, rc, gy - Mathf.Max(sy * 0.5f, 0.5f), gy + Mathf.Max(sy * 0.5f, 0.5f), false)) return false;
                }
                else if (Occlusion.Attiva)
                {
                    if (daImt || RotazioneLibera)
                    {
                        // IMT (or full rotation) can also tilt the object: conservative cube around the anchor point
                        if (Occlusion.NascondiSfera(daImt ? Occlusion.CAT_IMT : Occlusion.CAT_DECAL, position, Mathf.Sqrt(gx * gx + gy * gy + gz * gz) + Mathf.Sqrt(sx * sx + sy * sy + sz * sz) * 0.5f, false, 0f)) return false;
                    }
                    else
                    {
                        // decal: oriented box of the model (minimum thickness 1 m: the decal is projected onto the terrain)
                        float hx = sx * 0.5f, hy = Mathf.Max(sy * 0.5f, 0.5f), hz = sz * 0.5f;
                        if (Occlusion.NascondiScatola(Occlusion.CAT_DECAL, px, py, pz, angle, gx - hx, gy - hy, gz - hz, gx + hx, gy + hy, gz + hz, false, 0.1f)) return false;
                    }
                }
                return true;
            }

            float diametro = Mathf.Sqrt(sx * sx + sy * sy + sz * sz);
            float pix = float.MaxValue;
            // [revision 12] apparent diameter (sphere rule), kept aside for the shadow rule below
            float pixSfera = float.MaxValue;
            if (!sosp)
            {
                long tc = InizioC();
                propValutati++;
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
                    Occlusion.SenCos(angle, out sa0, out ca0);   // [revision 13] from the table (same values)
                    cx += cxl * ca0 - czl * sa0; cz += cxl * sa0 + czl * ca0;
                    ddx = cx - camPos.x; ddz = cz - camPos.z;
                    dist = Mathf.Sqrt(ddx * ddx + ddy * ddy + ddz * ddz);
                }
                if (dist < 1f) { FineC(tc); return true; }
                pix = diametro / dist * focale;
                pixSfera = pix;
                float sogliaP = Settings.SogliaProp;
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
                //   was done anyway, and its result only ended up in the shadow rule: see pixSfera further down);
                // - not if the apparent diameter is already below the LOWER of the two thresholds: whichever of the two rules
                //   is chosen below (height < grass threshold, or diameter < prop threshold) the prop disappears anyway,
                //   and Decidi does exactly the same things. These are the farthest props, i.e. most of them: no terrain
                //   reading, square roots, sine and cosine for them.
                if (Settings.SogliaErba > 0f && info.m_requireHeightMap && !info.m_requireWaterMap
                    && Settings.CullingProp && !info.m_hasEffects
                    && pix >= (Settings.SogliaErba < Settings.SogliaProp ? Settings.SogliaErba : Settings.SogliaProp)
                    // [revision 12b] only for LOW and SHORT models: the same "Fence" shader is also used by fences,
                    // low walls, hedges and railings, which count for their length (a line 50 px long and 4 high stays well
                    // visible). Model at most 1.5 m high, and apparent diameter below 6 times the grass threshold
                    // (with 6 px: below 36 px wide). Large surfaces seen edge-on keep the diameter rule.
                    && Mathf.Abs(sy) <= 1.5f && pix < 6f * Settings.SogliaErba)
                {
                    float rr = Mathf.Sqrt(sx * sx + sz * sz) * 0.5f;
                    float off = Mathf.Sqrt(gx * gx + gz * gz);
                    float tmn, tmx;
                    if (Occlusion.TerrenoImpronta(px, pz, rr + off, out tmn, out tmx))
                    {
                        float hy = Mathf.Abs(sy) * 0.5f;
                        float cima = Mathf.Max(tmx + Mathf.Max(gy + hy, 0f), py + gy + hy);
                        float fondo = Mathf.Min(tmn + Mathf.Min(gy - hy, 0f), py + gy - hy);
                        float hc = camPos.y - cima;
                        float exh = px - camPos.x, ezh = pz - camPos.z;
                        float D = Mathf.Sqrt(exh * exh + ezh * ezh);
                        float rv = rr;
                        if (Settings.DecalOrientate && !RotazioneLibera && D > 1f)
                        {
                            float inv = 1f / D, ux = exh * inv, uz = ezh * inv;
                            float sa1, ca1;
                            Occlusion.SenCos(angle, out sa1, out ca1);   // [revision 13] from the table (same values)
                            // same convention as decals: local z axis -> (-sin, cos), local x axis -> (cos, sin)
                            rv = 0.5f * (Mathf.Abs(sz * (-sa1 * ux + ca1 * uz)) + Mathf.Abs(sx * (ca1 * ux + sa1 * uz)));
                        }
                        rv += off;
                        if (hc > 0.5f && D - rv > 1f)
                        {
                            float t1 = hc / (D + rv), t2 = (hc + (cima - fondo)) / (D - rv);
                            float pf = (t2 - t1) / (1f + t1 * t2) * focale;
                            if (pf < pix) { pix = pf; sogliaP = Settings.SogliaErba; }
                        }
                    }
                }
                bool tieni = !Settings.CullingProp || info.m_hasEffects || Decidi(px, py, pz, info.m_prefabDataIndex, pix, sogliaP);
                FineC(tc);
                if (!tieni) { propScartati++; return false; }
            }
            // props that follow the terrain (grass and surfaces laid on the slope): the model bends to the terrain heights.
            // [revision 11] volume from the lowest to the highest terrain under the footprint (Occlusion.NascondiConforme)
            // [revision 11c] floating props ("Floating" shader: m_requireWaterMap, which the game also marks as
            // m_requireHeightMap) follow the WATER surface vertex by vertex, not the terrain: they stay without
            // occlusion, as before revision 11
            if (Occlusion.Attiva && info.m_requireHeightMap)
            {
                if (!info.m_requireWaterMap)
                {
                    float rc = Mathf.Sqrt(sx * sx + sz * sz) * 0.5f + Mathf.Sqrt(gx * gx + gz * gz) + Occlusion.MargineEffetti(info);
                    if (Occlusion.NascondiConforme(Occlusion.CAT_PROP, px, py, pz, rc, gy - Mathf.Abs(sy) * 0.5f, gy + Mathf.Abs(sy) * 0.5f, true)) return false;
                }
            }
            else if (Occlusion.Attiva)
            {
                float me = Occlusion.MargineEffetti(info);
                if (daImt || RotazioneLibera)
                {
                    // IMT (or an overload with full rotation) can rotate and tilt in 3D (and the angle does not arrive here): cube around the anchor point
                    // that contains the model in any rotation (shifted model center + half diagonal)
                    float rImt = Mathf.Sqrt(gx * gx + gy * gy + gz * gz) + diametro * 0.5f;
                    if (Occlusion.NascondiSfera(Occlusion.CAT_PROP, position, rImt, true, me)) return false;
                }
                else
                {
                    // oriented box of the model (game props rotate only around the vertical)
                    float hx = sx * 0.5f, hy = sy * 0.5f, hz = sz * 0.5f;
                    if (Occlusion.NascondiScatola(Occlusion.CAT_PROP, px, py, pz, angle, gx - hx, gy - hy, gz - hz, gx + hx, gy + hy, gz + hz, true, me + 0.1f)) return false;
                }
            }
            // [revision 12] the shadow is removed based on the apparent DIAMETER, as the option says and as before
            // revision 11: with the height rule, "pix" for props that follow the terrain became the apparent height,
            // and with a shadow threshold higher than the grass one a long fence lost its shadow much earlier
            // (even with "Cull small props" off)
            if (!sosp && Settings.SogliaOmbra > 0f && pixSfera < Settings.SogliaOmbra) { senzaOmbra = true; ombreTolte++; }
            return true;
        }

        // IMT markings (DecalData): same formula as decals, longest side
        public static bool ValutaDecalImt(RenderManager.CameraInfo ci, Vector3 position, Vector4 size)
        {
            if (!Settings.Attivo || !Settings.CullingImt || ci == null) return true;
            if (!Sospeso)   // in automatic pause only the "size" part is skipped: occlusion stays
            {
                Prepara(ci);
                imtValutate++;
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
                    float pixel = s * h / d2 * focale;
                    bool vis = Decidi(position.x, position.y, position.z, 0x3FFF, pixel, Settings.SogliaImt);
                    if (!vis) { imtScartate++; return false; }
                }
            }
            // unknown rotation: the cube must contain the diagonal (with only the longest side a square
            // rotated by 45 degrees stuck out at the corners)
            float diag = new Vector3(size.x, size.y, size.z).magnitude;
            if (Occlusion.Attiva && Occlusion.NascondiSfera(Occlusion.CAT_IMT, position, diag * 0.5f, false, 0f)) return false;
            return true;
        }

        // Prefix on the "final" overloads of PropInstance.RenderInstance
        public static bool Prefix(RenderManager.CameraInfo cameraInfo, PropInfo info, Vector3 position, float scale, float angle)
        {
            Occlusion.Figli++;
            // [revision 13] VistaScala returns immediately (doing nothing) when scale / scaleMax * 1.2 does not exceed the
            // factor already recorded, which never goes below 1.25: with scale <= scaleMax (and scaleMax > 0.01) that
            // ratio is at most 1.2. This is the case for almost all props: no call and no division for them.
            if ((object)info != null && Occlusion.Attiva)
            {
                float sm = info.m_maxScale;
                if (!(sm > 0.01f && scale <= sm)) Occlusion.VistaScala(false, scale, sm);
            }
            bool ombra;
            bool vis = ValutaProp(cameraInfo, info, position, scale, angle, false, out ombra);
            SenzaOmbra = vis && ombra;
            // [revision 7] shadow not already removed by the prop rule: ticket for the general rule
            if (Occlusion.OmbreAttive)
            {
                Occlusion.ombFig = 0;
                // decals cast no shadow (shader without a shadow pass): no calculation for them
                if (vis && !ombra && (object)info != null && !info.m_isDecal) Occlusion.OmbraProp(info, position, scale, RotazioneLibera, false);
            }
            return vis;
        }

        // overload with full rotation or matrix (parade floats, props carried by vehicles): the object can be
        // tilted and "angle" does not tell the truth about the orientation -> volume that contains it in any rotation
        public static bool RotazioneLibera;

        // The 9- and 10-parameter overloads (the most used: scattered props, props of buildings and of lanes without a height
        // map) do not draw: they build the rotation AngleAxis(angle, down) and call the 11-parameter one with the
        // Quaternion. Before, only the 11-parameter one was hooked, which does not know that the rotation is only around the vertical:
        // all those props were treated as rotatable in 3D (larger sphere for occlusion, decals without
        // orientation). Now they are evaluated at the 9/10 entry with the real angle; inside, the 11-parameter one redoes nothing.
        static int dentroEsterno;

        public static bool PrefixEsterno(RenderManager.CameraInfo cameraInfo, PropInfo info, Vector3 position, float scale, float angle)
        {
            bool r = Prefix(cameraInfo, info, position, scale, angle);
            dentroEsterno++;
            return r;
        }

        public static void PostfixEsterno() { if (dentroEsterno > 0) dentroEsterno--; Postfix(); }
        // every frame (camera hook): if a game draw call failed, the postfix did not run
        public static void AzzeraEsterno() { dentroEsterno = 0; }

        public static bool PrefixLibero(RenderManager.CameraInfo cameraInfo, PropInfo info, Vector3 position, float scale, float angle, out bool __state)
        {
            // called by a 9/10 overload already evaluated: nothing to redo
            if (dentroEsterno > 0) { __state = false; return true; }
            __state = true;
            RotazioneLibera = true;
            try { return Prefix(cameraInfo, info, position, scale, angle); }
            finally { RotazioneLibera = false; }
        }

        public static void PostfixLibero(bool __state) { if (__state) Postfix(); }

        public static void Postfix() { SenzaOmbra = false; Occlusion.ombFig = 0; if (Occlusion.Figli > 0) Occlusion.Figli--; }

        // Prefix on Graphics.DrawMesh(..., bool castShadows, bool receiveShadows, bool useLightProbes)
        public static bool PrefixDrawMesh(Mesh mesh, ref Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties, ref bool castShadows, bool receiveShadows)
        {
            // covered road (and its shadow too): its draw is skipped, but not that of props and trees
            if (Occlusion.SoloCorsieAttiva && Occlusion.Figli == 0) return false;
            if (Occlusion.SoloOmbraAttiva)
            {
                // [revision 7] covered object of which only the shadow would be drawn: if the shadow is below the threshold, nothing
                if (castShadows && !((Occlusion.ombFig | Occlusion.ombOgg) != 0 && Occlusion.OmbraDaTogliere(matrix.m03, matrix.m13, matrix.m23)))
                    Graphics.DrawMesh(mesh, matrix, material, layer, camera, submeshIndex, properties, UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly, receiveShadows, null);
                return false;
            }
            if (SenzaOmbra) castShadows = false;
            // [revision 7] small shadows of all categories: the calculation is done here, at the first draw of the object
            else if (castShadows && (Occlusion.ombFig | Occlusion.ombOgg) != 0 && Occlusion.OmbraDaTogliere(matrix.m03, matrix.m13, matrix.m23)) castShadows = false;
            return true;
        }

        // The NEAR model of segments and intersections does not go through the overload with the matrix but through the one with position and
        // rotation (NetSegment.RenderSegments -> Graphics.DrawMesh(Mesh, Vector3, Quaternion, ...)): without this hook
        // "lanes only" never skipped the nearby road.
        // [revision 7] Procedural Objects models also go through here (drawn in Update, outside the hooks):
        // their ticket only applies to the same mesh in the same position.
        public static bool PrefixDrawMeshPos(Mesh mesh, ref Vector3 position, ref Quaternion rotation, ref bool castShadows)
        {
            if (Occlusion.SoloCorsieAttiva && Occlusion.Figli == 0) return false;
            if (castShadows)
            {
                if ((object)Occlusion.poMesh != null && (object)mesh == (object)Occlusion.poMesh)
                {
                    if (Occlusion.OmbraPo(ref position, ref rotation)) castShadows = false;
                }
                else if ((Occlusion.ombFig | Occlusion.ombOgg) != 0 && Occlusion.OmbraDaTogliere(position.x, position.y, position.z)) castShadows = false;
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
            __state = (Occlusion.SoloOmbraAttiva ? 1 : 0) | (Occlusion.SoloCorsieAttiva ? 2 : 0) | (Occlusion.ombOgg << 8) | (Occlusion.ombFig << 16);
            Occlusion.SoloOmbraAttiva = false;
            Occlusion.SoloCorsieAttiva = false;
            Occlusion.ombOgg = 0; Occlusion.ombFig = 0;
        }

        public static void PostfixLod(int __state)
        {
            Occlusion.SoloOmbraAttiva = (__state & 1) != 0;
            Occlusion.SoloCorsieAttiva = (__state & 2) != 0;
            Occlusion.ombOgg = (__state >> 8) & 255; Occlusion.ombFig = (__state >> 16) & 255;
        }

        // ---------------------------------------------------------------- lanes
        class NetworkState
        {
            public float maxDiametro, maxDecal;
            public bool effetti, vuota;
            public bool conforme;   // [revision 12] has props that follow the terrain (apparent height rule)
            public NetInfo rete;    // [revision 32] the network it belongs to
        }

        static Dictionary<NetInfo, NetworkState> statiRete = new Dictionary<NetInfo, NetworkState>();
        // [revision 32] the same objects by prefab index: no dictionary lookup for every segment at every frame
        static NetworkState[] statiIdx = new NetworkState[65536];
        static int[] segFrame = new int[65536];
        static bool[] segSalta = new bool[65536];
        static bool[] segPrima = new bool[65536];

        static void Considera(NetworkState st, PropInfo p)
        {
            if (p == null || p.m_generatedInfo == null || p.m_isMarker) return;
            if (p.m_hasEffects) st.effetti = true;
            if (p.m_requireHeightMap && !p.m_requireWaterMap) st.conforme = true;   // [revision 12]
            float sc = p.m_maxScale > 0f ? p.m_maxScale : 1f;
            Vector3 s = p.m_generatedInfo.m_size * sc;
            if (p.m_isDecal) st.maxDecal = Mathf.Max(st.maxDecal, Mathf.Max(s.x, s.z));
            else st.maxDiametro = Mathf.Max(st.maxDiametro, s.magnitude);
            st.vuota = false;
        }

        static NetworkState Stato(NetInfo info, int idx)
        {
            NetworkState st = statiIdx[idx];
            if (st != null && (object)st.rete == (object)info) return st;
            st = Stato(info);
            statiIdx[idx] = st;
            return st;
        }

        static NetworkState Stato(NetInfo info)
        {
            NetworkState st;
            if (statiRete.TryGetValue(info, out st)) return st;
            st = new NetworkState { vuota = true, rete = info };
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
                            Considera(st, p);
                            if (p != null && p.m_variations != null)
                                foreach (PropInfo.Variation v in p.m_variations) Considera(st, v.m_finalProp != null ? v.m_finalProp : v.m_prop);
                            TreeInfo t = pr.m_finalTree != null ? pr.m_finalTree : pr.m_tree;
                            if (t != null && t.m_generatedInfo != null)
                            {
                                float sc = t.m_maxScale > 0f ? t.m_maxScale : 1f;
                                st.maxDiametro = Mathf.Max(st.maxDiametro, (t.m_generatedInfo.m_size * sc).magnitude);
                                st.vuota = false;
                            }
                        }
                    }
            }
            catch (Exception ex) { Loading.Una("lane data of a network", ex); st.effetti = true; } // when in doubt never skip
            statiRete[info] = st;
            return st;
        }

        public static float SqrDistanza(Bounds b, Vector3 p)
        {
            // [revision 32] Bounds.min / max written by hand (see Occlusion.ScatolaVera)
            Vector3 c = b.center, e = b.extents;
            float x0 = (float)(c.x - e.x), y0 = (float)(c.y - e.y), z0 = (float)(c.z - e.z);
            float x1 = (float)(c.x + e.x), y1 = (float)(c.y + e.y), z1 = (float)(c.z + e.z);
            float dx = p.x < x0 ? x0 - p.x : (p.x > x1 ? p.x - x1 : 0f);
            float dy = p.y < y0 ? y0 - p.y : (p.y > y1 ? p.y - y1 : 0f);
            float dz = p.z < z0 ? z0 - p.z : (p.z > z1 ? p.z - z1 : 0f);
            return dx * dx + dy * dy + dz * dz;
        }

        static bool SegmentoDaSaltare(RenderManager.CameraInfo ci, ushort id)
        {
            Prepara(ci);
            if (segFrame[id] == frameCache) return segSalta[id];
            segFrame[id] = frameCache;
            bool salta = false;
            Bounds b = default(Bounds);
            try
            {
                NetSegment[] buf = NetManager.instance.m_segments.m_buffer;
                NetInfo info = buf[id].Info;
                b = buf[id].m_bounds;
                if (info != null)
                {
                    NetworkState st = Stato(info, buf[id].m_infoIndex);
                    bool notte = SimulationManager.instance.m_isNightTime;
                    if (!st.vuota && !(st.effetti && notte))
                    {
                        float d2 = SqrDistanza(b, camPos);
                        if (d2 > 1f)
                        {
                            float d = Mathf.Sqrt(d2);
                            float fattore = segPrima[id] && Settings.Isteresi ? 1.25f : 1f;
                            bool ok = true;
                            if (st.maxDiametro > 0f)
                            {
                                if (!Settings.CullingProp) ok = false;
                                else
                                {
                                    // [revision 12] lanes with props that follow the terrain (fences): with the grass threshold
                                    // LOWER than the prop threshold, ValutaProp keeps them until the apparent height
                                    // drops below the grass threshold; the whole lane is skipped only
                                    // when the diameter is below the lower of the two (there they disappear anyway)
                                    float sg = Settings.SogliaProp;
                                    if (st.conforme && Settings.SogliaErba > 0f && Settings.SogliaErba < sg) sg = Settings.SogliaErba;
                                    ok = st.maxDiametro / d * focale < sg * fattore;
                                }
                            }
                            if (ok && st.maxDecal > 0f)
                            {
                                float h = camPos.y - b.min.y;
                                ok = h >= 0.5f && st.maxDecal * h / d2 * focale < Settings.SogliaDecal * fattore;
                            }
                            salta = ok;
                        }
                    }
                }
            }
            catch (Exception ex) { Loading.Una("lanes of a road", ex); salta = false; }
            segSalta[id] = salta;
            segPrima[id] = salta;
            return salta;
        }

        public static bool PrefixCorsia(RenderManager.CameraInfo cameraInfo, ushort segmentID)
        {
            if (!Settings.Attivo || Sospeso || !Settings.SaltaCorsie || cameraInfo == null) return true;
            corsieValutate++;
            if (SegmentoDaSaltare(cameraInfo, segmentID)) { corsieSaltate++; return false; }
            return true;
        }

        public static void AzzeraCache()
        {
            statiRete.Clear();
            Array.Clear(statiIdx, 0, statiIdx.Length);
            // [revision 13] (was scartatiDi.Clear())
            istBit = IST_BIT_MIN; istSposta = 64 - IST_BIT_MIN; ist = NuovaIst(IST_BIT_MIN); istScritture = 0;
        }
    }

    public class MoreFpsBehaviour : MonoBehaviour
    {
        string messaggio = "";
        float messaggioFino;
        float inizioFinestra;
        int fotFinestra;
        long dv, ds, pv, ps, iv, isc, om, cv, cs, ap, av, rp, rv, lp, lv, ed;
        string testoStat = "";
        string fileStat;

        // automatic A/B test: OFF, ON, OFF, ON (3 s of settling + 8 s of measurement each)
        int abFase = -1;
        float abInizio;
        int abFot;
        float[] abFps = new float[4];
        float abPoZero = -1f;
        int abTerrFrame = -1;   // [revision 28] frame at which the terrain occluder was last seen ready

        void AvviaAB()
        {
            if (abFase >= 0) return;
            Settings.AttivoPrimaProva = Settings.Attivo; Settings.ProvaAB = true;   // [revision 28] value restored at the end of the test
            Settings.Attivo = false;
            abFase = 0; abFot = 0; abInizio = Time.realtimeSinceStartup;
        }

        void AvanzaAB()
        {
            if (abFase < 0) return;
            float ora = Time.realtimeSinceStartup;
            float trascorso = ora - abInizio;
            bool misura = abFase % 2 == 1;
            if (misura) abFot++;
            float durata = misura ? 8f : 3f;
            string stato = (abFase / 2) % 2 == 0 ? "OFF" : "ON";
            // [revision 11] in the ON phases the settling also waits for the Procedural Objects occluders to be all
            // back (after an OFF phase they are re-verified from scratch, ~10 s with a couple of thousand large POs): otherwise the
            // ON measurement started without them and the gain came out lower than the real one. At most 30 s.
            // [revision 12b] plus 1 s after the wait has reached zero: new occluders enter the buffer with a
            // little delay (rebuild every 30 frames at most, plus the buffer latency)
            // [revision 17] it also waits for the already verified occluders to actually enter the list used by the threads
            // (with more than 256 large POs the list is rebuilt at most every 30 frames: at 10 fps that is 3 s) and then 1 s
            // for the buffer latency. The 10:02 test had measured the first ON phase with the PO occluders still at zero
            bool poPronti = Occlusion.PoInAttesa == 0 && !Occlusion.PoNuoviPendenti;
            if (!poPronti) abPoZero = -1f; else if (abPoZero < 0f) abPoZero = ora;
            bool terrPronto = Occlusion.TerrenoPronto;   // [revision 28] each OFF->ON switch rebuilds the terrain occluder
            // [revision 28] and ~96 frames more once it is ready: with a still camera an object seen visible is tested again
            // only after 47-93 frames (2 + (slot & 3) + up to 12 by distance, plus 45-76), so the first frames with the full
            // terrain still draw what it now covers
            if (!terrPronto) abTerrFrame = -1; else if (abTerrFrame < 0) abTerrFrame = Time.frameCount;
            bool terrAssestato = terrPronto && Time.frameCount - abTerrFrame >= 96;
            bool attesaPo = !misura && stato == "ON" && trascorso < 30f && (!poPronti || !terrAssestato || ora - abPoZero < 1.5f);
            messaggio = string.Format("A/B test running: phase {0}/4 culling {1} {2} - do not move the camera", abFase / 2 + 1, stato,
                misura ? "(measuring)" : attesaPo ? (!terrAssestato ? "(settling, waiting for the terrain occluder)" : "(settling, waiting for Procedural Objects occluders: " + Occlusion.PoInAttesa + ")") : "(settling)");
            messaggioFino = ora + 1f;
            if (trascorso < durata || attesaPo) return;
            if (misura) abFps[abFase / 2] = abFot / trascorso;
            abFase++;
            abFot = 0;
            abInizio = ora;
            if (abFase >= 8)
            {
                float off = (abFps[0] + abFps[2]) * 0.5f, on = (abFps[1] + abFps[3]) * 0.5f;
                float guad = off > 0 ? (on / off - 1f) * 100f : 0f;
                string r = string.Format("A/B test: OFF {0:0.0} fps ({1:0} ms)  ON {2:0.0} fps ({3:0} ms)  gain {4:+0;-0}%   [OFF {5:0.0}/{6:0.0}  ON {7:0.0}/{8:0.0}]",
                    off, off > 0 ? 1000f / off : 0, on, on > 0 ? 1000f / on : 0, guad, abFps[0], abFps[2], abFps[1], abFps[3]);
                if (Settings.OcclusioneReale && Occlusion.Attiva) r += "   real occlusion on: " + CategorieAttive();
                Mostra(r, 60f);
                RegistraAB(off, on, guad);
                // [revision 15] the only saving really MEASURED: it stays in the statistics until the next test
                if (off > 0f && on > 0f)
                    UltimoAB = string.Format("Last A/B test ({0:HH:mm}, camera still, whole mod): {1:0.0} -> {2:0.0} fps ({3:+0;-0}%), frame {4:0} -> {5:0} ms: saves {6:0} ms per frame",
                        DateTime.Now, off, on, guad, 1000f / off, 1000f / on, 1000f / off - 1000f / on);
                Settings.Attivo = Settings.AttivoPrimaProva;   // [revision 28] includes a change made during the test
                Settings.ProvaAB = false;
                abFase = -1;
                return;
            }
            Settings.Attivo = (abFase / 2) % 2 == 1;
        }

        public static string UltimoAB = "";

        static string CategorieAttive()
        {
            System.Collections.Generic.List<string> l = new System.Collections.Generic.List<string>();
            for (int i = 0; i < Occlusion.NCAT; i++) if (Settings.OccCategoria[i]) l.Add(Occlusion.CHIAVI[i]);
            return string.Join(" ", l.ToArray());
        }

        void RegistraAB(float off, float on, float guad)
        {
            try
            {
                string cartella = Settings.CartellaDati();
                Directory.CreateDirectory(cartella);
                string f = Path.Combine(cartella, "ab_tests.csv");
                if (!File.Exists(f))
                    File.AppendAllText(f, "time;fps_off;fps_on;gain_pct;off1;on1;off2;on2;decal_threshold;prop_threshold;shadow_threshold;imt_threshold;lanes;imt;occlusion_active;occlusion_real;hiding_categories;fallback_footprint;fallback_height;cam_x;cam_y;cam_z\n");
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                Vector3 c = Cull.camPos;
                string[] v = { DateTime.Now.ToString("HH:mm:ss"), off.ToString("0.00", ci), on.ToString("0.00", ci), guad.ToString("0.0", ci),
                    abFps[0].ToString("0.00", ci), abFps[1].ToString("0.00", ci), abFps[2].ToString("0.00", ci), abFps[3].ToString("0.00", ci),
                    Settings.SogliaDecal.ToString(ci), Settings.SogliaProp.ToString(ci), Settings.SogliaOmbra.ToString(ci), Settings.SogliaImt.ToString(ci),
                    Settings.SaltaCorsie ? "1" : "0", Settings.CullingImt ? "1" : "0", Occlusion.Attiva ? "1" : "0", Settings.OcclusioneReale ? "1" : "0", CategorieAttive(),
                    Settings.OstacoliPianta.ToString(ci), Settings.OstacoliAltezza.ToString(ci),
                    c.x.ToString("0", ci), c.y.ToString("0", ci), c.z.ToString("0", ci) };
                File.AppendAllText(f, string.Join(";", v) + "\n");
            }
            catch (Exception ex) { Loading.Una("A/B file", ex); }
        }

        string Stato()
        {
            if (Patch.Errore.Length > 0) return "ERROR " + Patch.Errore;
            return Patch.Agganciati + " methods | " + Patch.StatoImt + " | " + Patch.StatoPo + " | " + Patch.StatoOmbre + " | " + Patch.StatoCorsie + " | " + Patch.StatoInquadratura;
        }

        void Start()
        {
            Mostra("More FPS " + Versione.Numero + ": " + Stato() + (Panel.UuiPresente ? " | MF button in Unified UI" : " | MF button on screen") + " | Ctrl+Shift+J panel", 30f);
            inizioFinestra = Time.realtimeSinceStartup;
        }

        void Mostra(string s, float secondi) { messaggio = s; messaggioFino = Time.realtimeSinceStartup + secondi; }

        // progress of the building shape analysis: always visible (even without statistics) when there is a
        // large job in progress (first start or after an update), with an estimate of the remaining time
        bool formeInCorso;
        int formeInizio, formeFattiPrima;
        float velocitaForme;
        float avvioMod = -1f;

        void AvanzamentoForme(float ora)
        {
            if (!Occlusion.Attiva) return;
            if (avvioMod < 0f) avvioMod = ora;
            int fatti, coda, memoria;
            Occlusion.ContaForme(out fatti, out coda, out memoria);
            if (!formeInCorso)
            {
                // shown only for substantial jobs: a single newly placed building does not deserve a notice
                if (coda < 20) { formeFattiPrima = fatti; return; }
                formeInCorso = true; formeInizio = fatti; velocitaForme = 0f;
            }
            float passo = Mathf.Max(0, fatti - formeFattiPrima);
            velocitaForme = velocitaForme <= 0f ? passo : velocitaForme * 0.9f + passo * 0.1f;
            formeFattiPrima = fatti;
            if (coda > 0)
            {
                int tot = fatti - formeInizio + coda;
                int fattiQui = fatti - formeInizio;
                string stima = velocitaForme > 0.05f ? string.Format(", about {0} left", Durata(coda / velocitaForme)) : "";
                // the startup message stays visible for the first seconds
                if (ora - avvioMod > 6f || ora > messaggioFino)
                    Mostra(string.Format("More FPS: analysing building shapes for occlusion, {0} / {1} ({2:0}%){3}. Runs in the background on spare cores; buildings not analysed yet don't hide anything. Results are saved to disk: next loads take seconds.",
                        fattiQui, tot, 100f * fattiQui / Mathf.Max(1, tot), stima), 2f);
            }
            else
            {
                formeInCorso = false;
                Mostra(string.Format("More FPS: building shapes ready ({0} models, {1} loaded from disk). Occlusion is now fully active.", fatti, memoria), 8f);
            }
        }

        static string Durata(float s)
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
            bool normali = ctrl && shift && !alt, tecnici = ctrl && shift && alt;
            if (normali && Input.GetKeyDown(KeyCode.K) && abFase < 0)   // [revision 28] not during the A/B test
            {
                Settings.Attivo = !Settings.Attivo;
                Settings.Salva();
                Mostra("Culling " + (Settings.Attivo ? "ON" : "OFF") + " | " + Stato(), 6f);
            }
            if (normali && Input.GetKeyDown(KeyCode.L)) Settings.Statistiche = !Settings.Statistiche;
            if (tecnici && Input.GetKeyDown(KeyCode.L))
            {
                Occlusion.Sovrapposizione = !Occlusion.Sovrapposizione;
                Mostra("Occlusion buffer over the game view: " + (Occlusion.Sovrapposizione ? "ON (red = terrain, blue = buildings, yellow = Procedural Objects)" : "off"), 4f);
            }
            if (Occlusion.Sovrapposizione) Occlusion.AggiornaAnteprime();
            if (tecnici && Input.GetKeyDown(KeyCode.K)) AvviaAB();
            if (normali && Input.GetKeyDown(KeyCode.J)) Panel.Commuta();
            AvanzaAB();
            Panel.Aggiorna();
            // with no panel open, no OnGUI layout pass (it costs every frame)
            useGUILayout = Panel.Aperto;
            Panel.LayoutAttivo = useGUILayout;
            if (tecnici && Input.GetKeyDown(KeyCode.U))
            {
                if (Occlusion.Attiva) Occlusion.Ferma(); else Occlusion.Avvia();
                Mostra("Occlusion: " + (Occlusion.Attiva ? (Settings.OcclusioneReale ? "ON in REAL mode" : "measuring only (hides nothing)") : "off"), 5f);
            }
            if (tecnici && Input.GetKeyDown(KeyCode.J))
            {
                Settings.OcclusioneReale = !Settings.OcclusioneReale;
                Settings.Salva();
                if (Settings.OcclusioneReale && !Occlusion.Attiva) Occlusion.Avvia();
                Mostra("REAL occlusion culling: " + (Settings.OcclusioneReale ? "ON (hides covered objects)" : "off (measuring only)"), 5f);
            }

            Occlusion.AggiornaThreadPrincipale();

            // counts of the frame just drawn, for the automatic pause of size culling
            Cull.UltimiValutati = Cull.decalValutate + Cull.propValutati + Cull.imtValutate + Cull.corsieValutate + Occlusion.AlberiValutati + Occlusion.RetiValutate;
            Cull.UltimiScartati = Cull.decalScartate + Cull.propScartati + Cull.imtScartate + Cull.corsieSaltate + Occlusion.AlberiPiccoli + Occlusion.RetiPiccole
                + Cull.ombreTolte;   // removed shadows are also saved work: the pause would lose them
            dv += Cull.decalValutate; ds += Cull.decalScartate; pv += Cull.propValutati; ps += Cull.propScartati;
            iv += Cull.imtValutate; isc += Cull.imtScartate; om += Cull.ombreTolte; cv += Cull.corsieValutate; cs += Cull.corsieSaltate;
            ap += Occlusion.AlberiPiccoli; av += Occlusion.AlberiValutati; rp += Occlusion.RetiPiccole; rv += Occlusion.RetiValutate;
            lp += Occlusion.RetiLontaneTolte; lv += Occlusion.RetiLontaneValutate;
            ed += Doppi.Saltati; Doppi.Saltati = 0;   // [revision 29]
            Occlusion.AlberiPiccoli = Occlusion.AlberiValutati = Occlusion.RetiPiccole = Occlusion.RetiValutate = 0;
            Occlusion.RetiLontaneTolte = Occlusion.RetiLontaneValutate = 0;
            Cull.decalValutate = Cull.decalScartate = Cull.propValutati = Cull.propScartati = 0;
            Cull.imtValutate = Cull.imtScartate = Cull.ombreTolte = Cull.corsieValutate = Cull.corsieSaltate = 0;
            fotFinestra++;
            float ora = Time.realtimeSinceStartup;
            if (ora - inizioFinestra >= 1f)
            {
                float n = Mathf.Max(1, fotFinestra);
                float fps = fotFinestra / (ora - inizioFinestra);
                // [revision 15] text on several lines, one item per line (before it was a single very long line)
                testoStat = string.Format("SIZE CULLING  {0}   -   {1:0.0} fps\n" +
                    "Culled per frame (culled / checked):\n" +
                    "   decals  {2:0} / {3:0}\n   props  {4:0} / {5:0}\n   IMT markings  {6:0} / {7:0}\n" +
                    "   small and medium trees  {11:0} / {12:0}\n   small networks  {13:0} / {14:0}\n   far network meshes  {15:0} / {16:0}\n" +
                    "   whole distant lanes skipped  {9:0} / {10:0}\n   prop shadows removed  {8:0}",
                    Settings.Attivo ? (Occlusion.CullInPausa ? "ON but PAUSED here (" + Occlusion.MotivoPausaCull() + ", one check per second)" : "ON") : "OFF", fps, ds / n, dv / n, ps / n, pv / n, isc / n, iv / n, om / n, cs / n, cv / n, ap / n, av / n, rp / n, rv / n, lp / n, lv / n);
                // [revision 29] distant buildings already in their merged block: LOD models not drawn a second time
                testoStat += string.Format("\n   distant building models already in their block, not redrawn  {0:0}", ed / n) + (Doppi.Stato != "" ? "  (" + Doppi.Stato + ")" : "");
                testoStat += Occlusion.OmbreTesto(n);   // [revision 7] small shadows removed, by category
                ap = av = rp = rv = lp = lv = ed = 0;
                if (Settings.Statistiche) Registra(fps, n);
                Occlusion.ChiudiSecondo(n, Settings.Statistiche);   // occlusion_log only with statistics (it kept growing)
                Occlusion.SecondoOmbre();
                AvanzamentoForme(ora);
                dv = ds = pv = ps = iv = isc = om = cv = cs = 0; fotFinestra = 0; inizioFinestra = ora;
            }
        }

        void Registra(float fps, float n)
        {
            try
            {
                if (fileStat == null)
                {
                    string cartella = Settings.CartellaDati();
                    Directory.CreateDirectory(cartella);
                    fileStat = Path.Combine(cartella, "stats_log.csv");
                    if (!File.Exists(fileStat))
                        File.AppendAllText(fileStat, "time;culling;fps;decals_culled;decals_checked;props_culled;props_checked;imt_culled;imt_checked;shadows_removed;lanes_skipped;lanes_checked;decal_threshold;prop_threshold;shadow_threshold;cam_x;cam_y;cam_z\n");
                }
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                Vector3 c = Cull.camPos;
                string[] v = {
                    DateTime.Now.ToString("HH:mm:ss"), Settings.Attivo ? "ON" : "OFF", fps.ToString("0.0", ci),
                    (ds / n).ToString("0", ci), (dv / n).ToString("0", ci), (ps / n).ToString("0", ci), (pv / n).ToString("0", ci),
                    (isc / n).ToString("0", ci), (iv / n).ToString("0", ci), (om / n).ToString("0", ci), (cs / n).ToString("0", ci), (cv / n).ToString("0", ci),
                    Settings.SogliaDecal.ToString(ci), Settings.SogliaProp.ToString(ci), Settings.SogliaOmbra.ToString(ci),
                    c.x.ToString("0", ci), c.y.ToString("0", ci), c.z.ToString("0", ci) };
                File.AppendAllText(fileStat, string.Join(";", v) + "\n");
            }
            catch (Exception ex) { Loading.Una("statistics file", ex); }
        }

        static GUIStyle stile;
        static Texture2D sfondo;

        static GUIStyle Stile()
        {
            if (stile != null) return stile;
            sfondo = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            sfondo.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.8f));
            sfondo.Apply();
            stile = new GUIStyle(GUI.skin.label);
            stile.normal.background = sfondo;
            stile.normal.textColor = new Color(1f, 0.92f, 0.3f);
            stile.wordWrap = true;
            stile.fontSize = Mathf.Clamp(Mathf.RoundToInt(Screen.height / 120f), 11, 18);   // [revision 15] proportional to the screen
            stile.padding = new RectOffset(11, 11, 6, 6);
            return stile;
        }

        static float Riga(string testo, float y)
        {
            GUIStyle st = Stile();
            float larg = Mathf.Min(1800f, Screen.width - 40f);
            float alt = st.CalcHeight(new GUIContent(testo), larg);
            GUI.Label(new Rect(20, y, larg, alt), testo, st);
            return y + alt + 6f;
        }

        void OnGUI()
        {
            float y = 126f;
            GUI.color = Color.white;
            if (Occlusion.Attiva && Occlusion.Sovrapposizione && Occlusion.AnteprimaSopra != null)
                GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), Occlusion.AnteprimaSopra, ScaleMode.StretchToFill, true);
            if (Time.realtimeSinceStartup < messaggioFino) y = Riga(messaggio, y);
            // [revision 17] on-screen statistics: size culling on the left with occlusion below it; on the right
            // the buffer preview, twice as large as before (up to about 1100 px wide in 4K). The panel
            // area is left free, if it is open. Statistics mode only
            if (Settings.Statistiche)
            {
                GUIStyle st = Stile();
                float destraLibera = Screen.width - (Panel.Aperto ? Panel.LarghezzaFinestra + 40f : 20f);
                float largT = Mathf.Min(1000f, (Screen.width - 60f) * 0.36f);
                float altA = st.CalcHeight(new GUIContent(testoStat), largT);
                GUI.Label(new Rect(20, y, largT, altA), testoStat, st);
                if (Occlusion.Attiva)
                {
                    if (Occlusion.Testo.Length > 0)
                    {
                        float altB = st.CalcHeight(new GUIContent(Occlusion.Testo), largT);
                        GUI.Label(new Rect(20, y + altA + 8f, largT, altB), Occlusion.Testo, st);
                    }
                    Texture2D t = Occlusion.Anteprima;
                    if (t != null)
                    {
                        float xI = 20 + largT + 20;
                        float largI = Mathf.Min(Screen.width * 0.29f, destraLibera - xI);
                        if (largI > 100f) { float k = largI / t.width; GUI.DrawTexture(new Rect(xI, y, t.width * k, t.height * k), t); }
                    }
                }
            }
            Panel.Disegna(AvviaAB, abFase >= 0);
        }

        void OnDestroy() { if (abFase >= 0) { Settings.Attivo = Settings.AttivoPrimaProva; Settings.ProvaAB = false; abFase = -1; } Occlusion.Ferma(); }   // [revision 28] interrupted A/B test: restore the setting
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
    public static class Doppi
    {
        public static int Saltati;          // LOD models not drawn in the frame (statistics)
        public static bool Pronto;          // all the game methods were found and hooked
        public static string Stato = "";    // "" = ok; otherwise why it is off (statistics)
        static bool nelGestore;             // inside BuildingManager.EndRenderingImpl
        static bool saltaLod;               // the building being drawn: its LOD model is already in the block
        static Vector3 bloccoMin, bloccoMax;  // box of the block (from the lots): culling and occlusion of the block use it

        public static void PrefixGestore() { nelGestore = true; saltaLod = false; }
        // finalizers (also when the game method throws): no flag stays set after the walk
        public static void FinaleGestore() { nelGestore = false; saltaLod = false; }

        // Building.RenderInstance(CameraInfo, ushort, int): decides for this building (the game calls it only from the walk)
        public static void PrefixEdificio(ref Building __instance, ushort buildingID, int layerMask, out bool __state)
        {
            __state = saltaLod;
            saltaLod = false;
            if (!nelGestore || !Pronto || !Settings.Attivo || !Settings.SaltaDoppi) return;
            try
            {
                BuildingInfo info = __instance.Info;
                if ((object)info == null) return;
                int strato = info.m_prefabDataLayer;
                if (strato < 0 || strato > 31) return;
                int bit = 1 << strato;
                if ((layerMask & bit) == 0) return;
                // only the walk of the squares with a near layer (it adds the near layers to the mask): the second walk, of
                // the buildings the game never puts into the block, passes the mask without them
                RenderGroup[] gruppi = RenderManager.instance.m_groups;
                // upgrading (two models drawn while the new one grows) or collapsed (scaled ruins): the game's way
                if ((__instance.m_flags & (Building.Flags.Collapsed | Building.Flags.Upgrading)) != 0) return;
                // square of the building: the same calculation as BuildingManager (building grid of 64 m cells, 6 x 6 per square)
                Vector3 pos = __instance.m_position;
                int cx = Mathf.Clamp((int)(pos.x / 64f + 135f), 0, 269);
                int cz = Mathf.Clamp((int)(pos.z / 64f + 135f), 0, 269);
                int gi = (cz * 45 / 270) * 45 + cx * 45 / 270;
                if (gruppi == null || gi < 0 || gi >= gruppi.Length) return;
                RenderGroup g = gruppi[gi];
                if (g == null) return;
                // the building layer of the square is drawn as a block in this frame (rendered and not near)
                if ((g.m_layersRendered & bit) == 0 || (g.m_instanceMask & bit) != 0) return;
                if ((layerMask & g.m_instanceMask) == 0) return;
                RenderGroup.MeshLayer ml = g.GetLayer(strato);
                if (ml == null || ml.m_mesh == null) return;
                // block waiting to be rebuilt (a building just changed): it may not contain this building yet
                if (ml.m_dataDirty || ml.m_meshDirty) return;
                // the game puts the model into the block only for these buildings (the others are drawn one by one)
                if (!info.m_buildingAI.CanUseGroupMesh(buildingID, ref __instance)) return;
                bloccoMin = ml.m_bounds.min; bloccoMax = ml.m_bounds.max;
                saltaLod = true;
            }
            catch (Exception ex) { Loading.Una("buildings already in a block", ex); saltaLod = false; }
        }

        public static void FinaleEdificio(bool __state) { saltaLod = __state; }

        // BuildingAI.RenderMesh, main model: skipped only when the game would draw the LOD model (the full model,
        // if near enough for it, is still drawn)
        public static bool PrefixModello(RenderManager.CameraInfo cameraInfo, BuildingInfo info, ref RenderManager.Instance instance)
        {
            if (!saltaLod) return true;
            try
            {
                if ((object)info == null || cameraInfo == null || cameraInfo.CheckRenderDistance(instance.m_position, info.m_minLodDistance)) return true;
                if (!DentroBlocco(instance.m_dataMatrix1, info.m_generatedInfo)) return true;
            }
            catch (Exception ex) { Loading.Una("building model already in a block", ex); return true; }
            Saltati++;
            return false;
        }

        // The block is culled (by Unity at the screen edges, by the occlusion of this mod) with the box of the building lots.
        // A model that sticks out of that box (assets larger than their lot, on the edge of the square) is drawn
        // the game's way: drawn alone it is tested with its own size, so the part outside the box stays visible.
        // Model box (top corners, world position) inside the block box, with the same 2 m margin of the block occlusion.
        static bool DentroBlocco(Matrix4x4 m, BuildingInfoGen gi)
        {
            if (gi == null) return false;
            Vector3 a = gi.m_min, b = gi.m_max;
            const float M = 2f;
            for (int i = 0; i < 4; i++)
            {
                Vector3 p = m.MultiplyPoint3x4(new Vector3((i & 1) == 0 ? a.x : b.x, b.y, (i & 2) == 0 ? a.z : b.z));
                if (!(p.x >= bloccoMin.x - M && p.x <= bloccoMax.x + M && p.z >= bloccoMin.z - M && p.z <= bloccoMax.z + M && p.y <= bloccoMax.y + M)) return false;
            }
            return true;
        }

        // BuildingAI.RenderMesh, sub-models (in the block as well)
        public static bool PrefixSottomodello(RenderManager.CameraInfo cameraInfo, BuildingInfoBase subInfo, Matrix4x4 matrix, ref RenderManager.Instance instance)
        {
            if (!saltaLod) return true;
            try
            {
                if ((object)subInfo == null || cameraInfo == null || cameraInfo.CheckRenderDistance(instance.m_position, subInfo.m_minLodDistance)) return true;
                if (!DentroBlocco(instance.m_dataMatrix1 * matrix, subInfo.m_generatedInfo)) return true;
            }
            catch (Exception ex) { Loading.Una("building part already in a block", ex); return true; }
            Saltati++;
            return false;
        }
    }
}
