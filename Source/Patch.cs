// Harmony patches of the mod: which game methods are changed, with which priority, and the check of the
// changes made by other mods to the same methods (whole areas). [revision 25] moved here from Culling.cs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using CitiesHarmony.API;
using HarmonyLib;
using UnityEngine;

namespace MoreFPS
{
    public static class Patch
    {
        // [revision 15] Harmony identifier: the old one stays as long as Fix Prestazioni uses it to recognize this
        // mod (it refers to it by name); before publication it changes to "morefps" together with the Fix Prestazioni update
        const string ID = "andrea.cullingintelligente";
        // [revision 25] true once the Harmony instance exists (it stays, as before: reused by the next city)
        static bool harmonyCreato;
        public static int Agganciati;
        public static string Errore = "";
        public static string StatoImt = "";
        public static string StatoOmbre = "";
        public static string StatoCorsie = "";
        public static string StatoInquadratura = "";   // [revision 30]

        // [revision 33] methods of the game (or of PO and IMT) that could not be hooked, for the start line in the game log:
        // before, only a lower number of hooks told that a part of the mod was missing
        public static string NonAgganciati = "";
        static void NonAgganciato(string metodo, Exception e)
        {
            NonAgganciati += (NonAgganciati.Length > 0 ? ", " : "") + metodo + (e != null ? " (" + e.GetType().Name + ": " + Msg(e) + ")" : " (not found)");
        }

        public static string HarmonyUsato = "not found";

        // [revision 25] Harmony is referenced directly (CitiesHarmony.API + CitiesHarmony.Harmony from NuGet, the
        // standard for CS1 mods). Every method that uses Harmony types runs only after HarmonyHelper.IsHarmonyInstalled
        // (see Applica): without the "Harmony" mod the game can still load this dll and the log says what is missing.
        // The priorities stay the old numbers (10000/20000 and 0) until publication, when they change together with
        // Fix Prestazioni and the Harmony identifier.
        public static HarmonyMethod HM(MethodInfo m, int priorita)
        {
            if (m == null) return null;
            HarmonyMethod hm = new HarmonyMethod(m);
            hm.priority = priorita;
            return hm;
        }

        // prefix + finalizer
        public static void AgganciaConFinale(MethodBase originale, HarmonyMethod pre, HarmonyMethod fin)
        {
            Istanza.Valore.Patch(originale, prefix: pre, finalizer: fin);
            Agganciati++;
        }

        public static void Aggancia(MethodBase originale, HarmonyMethod pre, HarmonyMethod post)
        {
            Istanza.Valore.Patch(originale, prefix: pre, postfix: post);
            Agganciati++;
        }

        // [revision 25] the Harmony instance lives in its own class: a field of type Harmony in Patch would make
        // the whole class unusable (type not loadable) when the "Harmony" mod is missing, also for the panel that only
        // reads the status texts
        static class Istanza
        {
            public static Harmony Valore;
        }

        static bool areeAgganciate;

        // whole areas apply only if no other mod changes how the managers draw the squares (for example mods that
        // raise the prop or tree limit with their own lists): checked again from time to time, mods can hook in later
        public static void ControllaAree()
        {
            if (!areeAgganciate || !harmonyCreato) return;
            string altri = "";
            foreach (Type gt in new Type[] { typeof(BuildingManager), typeof(NetManager), typeof(PropManager), typeof(TreeManager), typeof(RenderManager) })
            {
                foreach (MethodInfo er in gt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (er.Name != "EndRenderingImpl" && er.Name != "LateUpdate") continue;
                    string o = AltriProprietari(er, er.Name == "LateUpdate" ? new string[] { "Prefixes", "Transpilers" } : new string[] { "Prefixes", "Postfixes", "Transpilers", "Finalizers" }, gt.Name);
                    if (o != "") altri += (altri != "" ? ", " : "") + gt.Name + "." + er.Name + " (" + o + ")";
                }
            }
            if (altri != "") { Occlusion.AreeAmmesse = false; Occlusion.StatoAree = "whole areas: off, other mods change how areas are drawn: " + altri; }
            else { Occlusion.AreeAmmesse = true; Occlusion.StatoAree = ""; }
        }

        // owners (Harmony ids) of the changes made by OTHER mods to a game method; "" if none.
        // types: list of "Prefixes", "Postfixes", "Transpilers", "Finalizers" to consider
        // changes by other mods verified and compatible with whole areas:
        // - Real Glass & Water (realglass.glass): postfixes that only draw the glass collected while drawing the
        //   single objects (PropGlassDraw.Flush): they do not walk the squares, a skipped square has no glass to draw
        // - Tree Control (algernon): GameLimitTranspiler transpiler on the tree manager, it only raises the limit on the
        //   number of trees; the trees stay in the same game lists (enlarged), which the areas read
        static bool Compatibile(string gestore, string tipo, string id)
        {
            if (id == "realglass.glass" && tipo == "Postfixes") return true;
            // Fix Prestazioni, measurement part: prefixes/postfixes that only read the clock (Cronometri.Prima/Dopo), they do not
            // change what is drawn
            if (id == "andrea.fixprestazioni.misura" && (tipo == "Prefixes" || tipo == "Postfixes")) return true;
            if (id == "com.github.algernon-A.csl.treecontrol" && gestore == "TreeManager" && tipo == "Transpilers") return true;
            return false;
        }

        static string AltriProprietari(MethodBase m, string[] tipi, string gestore)
        {
            try
            {
                Patches info = Harmony.GetPatchInfo(m);
                if (info == null) return "";
                string r = "";
                foreach (string tipo in tipi)
                {
                    IEnumerable<HarmonyLib.Patch> lista = null;
                    if (tipo == "Prefixes") lista = info.Prefixes;
                    else if (tipo == "Postfixes") lista = info.Postfixes;
                    else if (tipo == "Transpilers") lista = info.Transpilers;
                    else if (tipo == "Finalizers") lista = info.Finalizers;
                    if (lista == null) continue;
                    foreach (HarmonyLib.Patch o in lista)
                    {
                        if (o == null) continue;
                        string id = o.owner;
                        if (id == null || id == ID) continue;
                        if (gestore != null && Compatibile(gestore, tipo, id)) continue;
                        if (r.IndexOf(id) < 0) r += (r != "" ? ", " : "") + id;
                    }
                }
                return r;
            }
            catch (Exception) { return ""; }
        }

        static MethodInfo M(Type t, string nome)
        {
            return t.GetMethod(nome, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        }

        static string Msg(Exception e) { return e.InnerException != null ? e.InnerException.Message : e.Message; }

        public static void Applica()
        {
            Agganciati = 0; NonAgganciati = ""; Errore = ""; StatoImt = ""; StatoOmbre = ""; StatoCorsie = ""; StatoInquadratura = "";
            Cull.AzzeraCache();
            Occlusion.AgganciaTelecamere(true);   // [revision 8] draw time of the main camera
            // [revision 25] Harmony check through CitiesHarmony.API (the Workshop mod "Harmony" installed and enabled);
            // HarmonyHelper.DoOnHarmonyReady in Mod.OnEnabled has already asked to subscribe to it if missing
            if (!HarmonyHelper.IsHarmonyInstalled) { HarmonyUsato = "not found"; Errore = "Harmony not found: subscribe to and enable the \"Harmony\" mod on the Steam Workshop"; return; }
            try { AgganciaTutto(); }
            catch (Exception e) { Errore = e.GetType().Name + ": " + Msg(e); }
        }

        // [revision 25] separate from Applica and never inlined: it uses Harmony types, so it must be compiled only
        // after the Harmony check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void AgganciaTutto()
        {
            try
            {
                if (Istanza.Valore == null) Istanza.Valore = new Harmony(ID);
                harmonyCreato = true;
                HarmonyUsato = typeof(Harmony).Assembly.GetName().Name + " " + typeof(Harmony).Assembly.GetName().Version;

                HarmonyMethod pre = HM(M(typeof(Cull), "Prefix"), 10000);
                HarmonyMethod preLibero = HM(M(typeof(Cull), "PrefixLibero"), 10000);
                HarmonyMethod post = HM(M(typeof(Cull), "Postfix"), -10000);
                HarmonyMethod postLibero = HM(M(typeof(Cull), "PostfixLibero"), -10000);
                HarmonyMethod preEsterno = HM(M(typeof(Cull), "PrefixEsterno"), 10000);
                HarmonyMethod postEsterno = HM(M(typeof(Cull), "PostfixEsterno"), -10000);

                // only the "final" overloads (those that actually draw), so as not to count the same prop twice
                foreach (MethodInfo m in typeof(PropInstance).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != "RenderInstance") continue;
                    bool cam = false, inf = false, pos = false, sc = false, ang = false, foglia = false, libera = false;
                    foreach (ParameterInfo p in m.GetParameters())
                    {
                        if (p.Name == "cameraInfo" && p.ParameterType == typeof(RenderManager.CameraInfo)) cam = true;
                        else if (p.Name == "info" && p.ParameterType == typeof(PropInfo)) inf = true;
                        else if (p.Name == "position" && p.ParameterType == typeof(Vector3)) pos = true;
                        else if (p.Name == "scale" && p.ParameterType == typeof(float)) sc = true;
                        else if (p.Name == "angle" && p.ParameterType == typeof(float)) ang = true;
                        if (p.Name == "rotation" || p.Name == "matrix" || p.Name == "heightMap") foglia = true;
                        if (p.Name == "rotation" || p.Name == "matrix") libera = true;
                    }
                    if (!(cam && inf && pos && sc && ang)) continue;
                    if (!foglia)
                    {
                        // 9/10 parameters: vertical rotation only, then they call the 11-parameter one
                        Aggancia(m, preEsterno, postEsterno);
                        continue;
                    }
                    Aggancia(m, libera ? preLibero : pre, libera ? postLibero : post);
                }

                // shadows: Graphics.DrawMesh(Mesh, Matrix4x4, Material, int, Camera, int, MaterialPropertyBlock, bool, bool, bool)
                try
                {
                    MethodInfo dm = typeof(Graphics).GetMethod("DrawMesh", BindingFlags.Public | BindingFlags.Static, null,
                        new Type[] { typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(Camera), typeof(int), typeof(MaterialPropertyBlock), typeof(bool), typeof(bool), typeof(bool) }, null);
                    if (dm == null) { StatoOmbre = "shadows: DrawMesh not found"; NonAgganciato("Graphics.DrawMesh (matrix)", null); }
                    else { Aggancia(dm, HM(M(typeof(Cull), "PrefixDrawMesh"), 10000), null); StatoOmbre = "shadows ok"; }
                }
                catch (Exception e) { StatoOmbre = "shadows: " + Msg(e); NonAgganciato("Graphics.DrawMesh (matrix)", e); }

                // near model of segments and intersections: Graphics.DrawMesh(Mesh, Vector3, Quaternion, Material, int, Camera, int,
                // MaterialPropertyBlock, bool, bool, bool) (all overloads with position and rotation go through this one)
                try
                {
                    MethodInfo dmp = typeof(Graphics).GetMethod("DrawMesh", BindingFlags.Public | BindingFlags.Static, null,
                        new Type[] { typeof(Mesh), typeof(Vector3), typeof(Quaternion), typeof(Material), typeof(int), typeof(Camera), typeof(int), typeof(MaterialPropertyBlock), typeof(bool), typeof(bool), typeof(bool) }, null);
                    if (dmp != null) Aggancia(dmp, HM(M(typeof(Cull), "PrefixDrawMeshPos"), 10000), null);
                    else NonAgganciato("Graphics.DrawMesh (position)", null);
                }
                catch (Exception e) { NonAgganciato("Graphics.DrawMesh (position)", e); }

                // groups of LOD models: never drawn as "shadow only" or skipped because of the object that fills the group
                foreach (Type tl in new Type[] { typeof(Building), typeof(PropInstance), typeof(TreeInstance), typeof(NetSegment), typeof(NetNode), typeof(Vehicle), typeof(CitizenInstance) })
                    foreach (MethodInfo ml in tl.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (ml.Name != "RenderLod" && ml.Name != "RenderUndergroundLod") continue;
                        try { Aggancia(ml, HM(M(typeof(Cull), "PrefixLod"), 10000), HM(M(typeof(Cull), "PostfixLod"), -10000)); } catch (Exception e) { NonAgganciato(tl.Name + "." + ml.Name, e); }
                    }

                // lanes
                try
                {
                    MethodInfo nl = typeof(NetLane).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance);
                    if (nl == null) { StatoCorsie = "lanes: method not found"; NonAgganciato("NetLane.RenderInstance", null); }
                    else { Aggancia(nl, HM(M(typeof(Cull), "PrefixCorsia"), 10000), null); StatoCorsie = "lanes ok"; }
                }
                catch (Exception e) { StatoCorsie = "lanes: " + Msg(e); NonAgganciato("NetLane.RenderInstance", e); }

                // buildings (only for the occlusion measurement)
                try
                {
                    MethodInfo br = typeof(Building).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance, null,
                        new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, null);
                    if (br != null) Aggancia(br, HM(M(typeof(Occlusion), "PrefixEdificio"), 10000), HM(M(typeof(Occlusion), "PostfixSoloOmbra"), -10000));
                    else NonAgganciato("Building.RenderInstance", null);
                }
                catch (Exception e) { NonAgganciato("Building.RenderInstance", e); }

                // [revision 29] distant buildings already in the block of their square: LOD model not drawn twice
                // (all four methods or nothing)
                Doppi.Pronto = false;
                Doppi.Stato = "";
                try
                {
                    MethodInfo eb = typeof(BuildingManager).GetMethod("EndRenderingImpl", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    MethodInfo bi = typeof(Building).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance, null,
                        new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, null);
                    MethodInfo rm = typeof(BuildingAI).GetMethod("RenderMesh", BindingFlags.Public | BindingFlags.Static, null,
                        new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(Building).MakeByRefType(), typeof(BuildingInfo), typeof(RenderManager.Instance).MakeByRefType() }, null);
                    MethodInfo rs = typeof(BuildingAI).GetMethod("RenderMesh", BindingFlags.Public | BindingFlags.Static, null,
                        new Type[] { typeof(RenderManager.CameraInfo), typeof(Building).MakeByRefType(), typeof(BuildingInfo), typeof(BuildingInfoBase), typeof(Matrix4x4), typeof(RenderManager.Instance).MakeByRefType(), typeof(bool) }, null);
                    if (eb == null || bi == null || rm == null || rs == null) { Doppi.Stato = "off: game method not found"; NonAgganciato("buildings already in a block", null); }
                    else
                    {
                        Aggancia(rm, HM(M(typeof(Doppi), "PrefixModello"), 10000), null);
                        Aggancia(rs, HM(M(typeof(Doppi), "PrefixSottomodello"), 10000), null);
                        AgganciaConFinale(bi, HM(M(typeof(Doppi), "PrefixEdificio"), 20000), HM(M(typeof(Doppi), "FinaleEdificio"), -20000));
                        AgganciaConFinale(eb, HM(M(typeof(Doppi), "PrefixGestore"), 20000), HM(M(typeof(Doppi), "FinaleGestore"), -20000));
                        Doppi.Pronto = true;
                    }
                }
                catch (Exception e) { Doppi.Pronto = false; Doppi.Stato = "off: " + Msg(e); NonAgganciato("buildings already in a block", e); }

                // occlusion: the calculation starts as soon as the game sets the camera of the frame
                try
                {
                    MethodInfo uc = typeof(RenderManager).GetMethod("UpdateCameraInfo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    if (uc != null) Aggancia(uc, null, HM(M(typeof(Occlusion), "PostfixCamera"), -10000));
                    else NonAgganciato("RenderManager.UpdateCameraInfo", null);
                }
                catch (Exception e) { NonAgganciato("RenderManager.UpdateCameraInfo", e); }

                // [revision 30] faster "inside the view" test: the two CameraInfo.Intersect methods get a quick answer at
                // their start (Inquadratura.Transpiler, the game's code kept whole after it), the data are prepared after the
                // camera is set, last of all postfixes (after PostfixCamera and after the other mods); first of all prefixes, the
                // quick answer is switched off while the camera data change
                try
                {
                    Inquadratura.Pronta = null;
                    Type ci = typeof(RenderManager.CameraInfo);
                    BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    MethodInfo ib = ci.GetMethod("Intersect", bf, null, new Type[] { typeof(Bounds) }, null);
                    MethodInfo isf = ci.GetMethod("Intersect", bf, null, new Type[] { typeof(Vector3), typeof(float) }, null);
                    MethodInfo uc = typeof(RenderManager).GetMethod("UpdateCameraInfo", bf, null, Type.EmptyTypes, null);
                    if (ib == null || isf == null || uc == null) StatoInquadratura = "view test: off: game method not found";
                    else
                    {
                        Istanza.Valore.Patch(ib, transpiler: HM(M(typeof(Inquadratura), "Transpiler"), 0)); Agganciati++;
                        Istanza.Valore.Patch(isf, transpiler: HM(M(typeof(Inquadratura), "Transpiler"), 0)); Agganciati++;
                        Aggancia(uc, HM(M(typeof(Occlusion), "PrefixInquadratura"), 20000), HM(M(typeof(Occlusion), "PostfixInquadratura"), -20000));
                        StatoInquadratura = "view test ok";
                    }
                }
                catch (Exception e) { Inquadratura.Pronta = null; StatoInquadratura = "view test: off: " + Msg(e); }

                // occlusion: roads, intersections, vehicles, parked cars, citizens, trees
                try
                {
                    MethodInfo ns = typeof(NetSegment).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, null);
                    if (ns != null) Aggancia(ns, HM(M(typeof(Occlusion), "PrefixSegmento"), 10000), HM(M(typeof(Occlusion), "PostfixSegmento"), -10000));
                    else NonAgganciato("NetSegment.RenderInstance", null);
                }
                catch (Exception e) { NonAgganciato("NetSegment.RenderInstance", e); }
                // distant blocks (LOD models merged per 384 m and about 2 km squares)
                try
                {
                    MethodInfo rg = typeof(RenderGroup).GetMethod("RenderMesh", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (rg != null) Aggancia(rg, HM(M(typeof(Occlusion), "PrefixGruppo"), 10000), HM(M(typeof(Occlusion), "PostfixBlocco"), -10000));
                    else NonAgganciato("RenderGroup.RenderMesh", null);
                    MethodInfo mg = typeof(MegaRenderGroup).GetMethod("RenderMesh", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (mg != null) Aggancia(mg, HM(M(typeof(Occlusion), "PrefixMega"), 10000), HM(M(typeof(Occlusion), "PostfixBlocco"), -10000));
                    else NonAgganciato("MegaRenderGroup.RenderMesh", null);
                }
                catch (Exception e) { NonAgganciato("RenderMesh of the distant blocks", e); }
                // [revision 31] bounds of the large blocks remembered until the game rebuilds one of their squares
                Occlusion.AzzeraMega(false);
                try
                {
                    MethodInfo um = typeof(RenderGroup).GetMethod("UpdateMesh", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(RenderGroup.MeshLayer) }, null);
                    if (um != null) { Aggancia(um, HM(M(typeof(Occlusion), "PrefixAggiornaMesh"), 20000), null); Occlusion.AzzeraMega(true); }
                    else NonAgganciato("RenderGroup.UpdateMesh", null);
                }
                catch (Exception e) { NonAgganciato("RenderGroup.UpdateMesh", e); }
                // draw time of the game managers (for the automatic timed pause)
                foreach (Type gt in new Type[] { typeof(BuildingManager), typeof(NetManager), typeof(PropManager), typeof(TreeManager), typeof(VehicleManager), typeof(CitizenManager) })
                {
                    try
                    {
                        MethodInfo er = gt.GetMethod("EndRenderingImpl", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                        if (er != null) Aggancia(er, HM(M(typeof(Occlusion), "PrefixGestore"), 20000), HM(M(typeof(Occlusion), "PostfixGestore"), -20000));
                        else NonAgganciato(gt.Name + ".EndRenderingImpl", null);
                    }
                    catch (Exception e) { NonAgganciato(gt.Name + ".EndRenderingImpl", e); }
                }
                // whole areas: the game's 384 m squares skipped as a block if all their content is covered
                try
                {
                    MethodInfo rr = typeof(RenderGroup).GetMethod("Render", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(RenderManager.CameraInfo) }, null);
                    MethodInfo ug = typeof(RenderManager).GetMethod("UpdateGroup", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new Type[] { typeof(int), typeof(int), typeof(int) }, null);
                    if (rr == null || ug == null) { areeAgganciate = false; Occlusion.AreeAmmesse = false; Occlusion.StatoAree = "whole areas: off, game method not found"; NonAgganciato("whole areas", null); }
                    else
                    {
                        Aggancia(ug, null, HM(M(typeof(Occlusion), "PostfixAggiornaGruppo"), 0));
                        // the problem icons alone do not change shapes or occluders: they do not count as a change
                        foreach (MethodInfo nm in new MethodInfo[] {
                            typeof(BuildingManager).GetMethod("UpdateNotifications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
                            typeof(NetManager).GetMethod("UpdateSegmentNotifications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
                            typeof(NetManager).GetMethod("UpdateNodeNotifications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) })
                            if (nm != null) { try { AgganciaConFinale(nm, HM(M(typeof(Occlusion), "PrefixNotifiche"), 0), HM(M(typeof(Occlusion), "PostfixNotifiche"), 0)); } catch (Exception ex) { NonAgganciato(nm.Name, ex); } }
                        Aggancia(rr, null, HM(M(typeof(Occlusion), "PostfixRenderGruppo"), -10000));
                        areeAgganciate = true;
                        ControllaAree();
                    }
                }
                catch (Exception e) { areeAgganciate = false; Occlusion.AreeAmmesse = false; Occlusion.StatoAree = "whole areas: off, " + Msg(e); NonAgganciato("whole areas", e); }
                // terrain modified (final heights just recomputed by the game)
                try
                {
                    MethodInfo tu = typeof(TerrainManager).GetMethod("Managers_AfterTerrainUpdate", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                    if (tu != null) Aggancia(tu, null, HM(M(typeof(Occlusion), "PostfixTerrenoModificato"), 0));
                    else NonAgganciato("TerrainManager.Managers_AfterTerrainUpdate", null);
                }
                catch (Exception e) { NonAgganciato("TerrainManager.Managers_AfterTerrainUpdate", e); }
                // terrain and water, in tiles
                try
                {
                    MethodInfo tp = typeof(TerrainPatch).GetMethod("RenderSubPatch", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (tp != null) Aggancia(tp, HM(M(typeof(Occlusion), "PrefixTerreno"), 10000), HM(M(typeof(Occlusion), "PostfixTerreno"), -10000));
                    else NonAgganciato("TerrainPatch.RenderSubPatch", null);
                }
                catch (Exception e) { NonAgganciato("TerrainPatch.RenderSubPatch", e); }
                // [revision 7] intersections, parked cars and vehicles: postfix that removes the small-shadow ticket
                AgganciaSePossibile(typeof(NetNode), "RenderInstance", new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, "PrefixNodo", "PostfixOggetto");
                AgganciaSePossibile(typeof(VehicleParked), "RenderInstance", new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort) }, "PrefixParcheggiato", "PostfixOggetto");
                AgganciaSePossibile(typeof(CitizenInstance), "RenderInstance", new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort) }, "PrefixCittadino");
                foreach (MethodInfo m in typeof(Vehicle).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    if (m.Name == "RenderInstance" && m.GetParameters().Length > 10) { try { Aggancia(m, HM(M(typeof(Occlusion), "PrefixVeicolo"), 10000), HM(M(typeof(Occlusion), "PostfixOggetto"), -10000)); } catch (Exception e) { NonAgganciato("Vehicle.RenderInstance", e); } }
                foreach (MethodInfo m in typeof(TreeInstance).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != "RenderInstance") continue;
                    bool inf = false, pos = false, sc = false;
                    foreach (ParameterInfo p in m.GetParameters())
                    {
                        if (p.Name == "info" && p.ParameterType == typeof(TreeInfo)) inf = true;
                        else if (p.Name == "position" && p.ParameterType == typeof(Vector3)) pos = true;
                        else if (p.Name == "scale" && p.ParameterType == typeof(float)) sc = true;
                    }
                    if (inf && pos && sc) { try { Aggancia(m, HM(M(typeof(Occlusion), "PrefixAlbero"), 10000), HM(M(typeof(Occlusion), "PostfixAlbero"), -10000)); } catch (Exception e) { NonAgganciato("TreeInstance.RenderInstance", e); } }
                }

                // Procedural Objects
                Assembly po = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    if (a.GetName().Name == "ProceduralObjects") { po = a; break; }
                if (po == null) StatoPo = "PO not found";
                else
                {
                    try { ApplicaPo(po); }
                    catch (Exception e) { StatoPo = "PO not hooked: " + Msg(e); }
                }

                // Intersection Marking Tool
                Assembly imt = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    if (a.GetName().Name == "IntersectionMarkingTool") { imt = a; break; }
                if (imt == null) StatoImt = "IMT not found";
                else
                {
                    try { ApplicaImt(imt); }
                    catch (Exception e) { StatoImt = "IMT not hooked: " + Msg(e); }
                }
            }
            catch (Exception e) { Errore = e.GetType().Name + ": " + Msg(e); }
        }



        static void AgganciaSePossibile(Type t, string nome, Type[] parametri, string prefix) { AgganciaSePossibile(t, nome, parametri, prefix, null); }

        static void AgganciaSePossibile(Type t, string nome, Type[] parametri, string prefix, string postfix)
        {
            try
            {
                MethodInfo m = t.GetMethod(nome, BindingFlags.Public | BindingFlags.Instance, null, parametri, null);
                if (m != null) Aggancia(m, HM(M(typeof(Occlusion), prefix), 10000), postfix != null ? HM(M(typeof(Occlusion), postfix), -10000) : null);
                else NonAgganciato(t.Name + "." + nome, null);
            }
            catch (Exception e) { NonAgganciato(t.Name + "." + nome, e); }
        }

        public static string StatoPo = "";

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void ApplicaPo(Assembly po)
        {
            if (!resolverRegistrato) { AppDomain.CurrentDomain.AssemblyResolve += Risolvi; resolverRegistrato = true; }
            Type ro = po.GetType("ProceduralObjects.Classes.RenderOptions");
            MethodInfo crs = ro != null ? ro.GetMethod("CanRenderSingle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static) : null;
            if (crs == null) { StatoPo = "PO: method not found (different version?)"; return; }
            // [revision 23] the PO code is in a separate assembly (MoreFPS.PO), inside this dll as a resource, loaded
            // only here, i.e. only if PO is present. Before it was in this dll: without PO installed, whoever examined the mod's types
            // (the game, Harmony, ModTools, Skyve) found references to the missing ProceduralObjects.dll and could fail.
            Type pc = TipoIntegrazione("MoreFPS.PO", "MoreFPS.PoCull");
            if (pc == null) { StatoPo = "PO: integration not loaded (" + ErroreIntegrazione + ")"; return; }
            Aggancia(crs, null, HM(MetodoIntegrazione(pc, "Postfix"), -10000));
            StatoPo = "PO hooked";
            // [revision 9] large POs also act as occluders: the scan and the slow work are in PoCull
            // (only after a successful hook: the heartbeat saying "PO is drawing" comes from the Postfix)
            pc.GetMethod("Collega", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
        }

        // [revision 23] integration assembly (PO, IMT): already loaded (second city) or read from the resources of
        // this dll and loaded. Its reference to "MoreFPS" is resolved with this dll, already loaded (Risolvi).
        public static string ErroreIntegrazione = "";
        static Type TipoIntegrazione(string assembly, string tipo)
        {
            ErroreIntegrazione = "";
            try
            {
                if (!resolverRegistrato) { AppDomain.CurrentDomain.AssemblyResolve += Risolvi; resolverRegistrato = true; }
                Assembly trovato = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    if (a.GetName().Name == assembly) { trovato = a; break; }
                if (trovato == null)
                {
                    using (Stream s = typeof(Patch).Assembly.GetManifestResourceStream(assembly + ".dll"))
                    {
                        if (s == null) { ErroreIntegrazione = "resource missing"; return null; }
                        byte[] b = new byte[s.Length];
                        int letti = 0;
                        while (letti < b.Length) { int n = s.Read(b, letti, b.Length - letti); if (n <= 0) break; letti += n; }
                        trovato = Assembly.Load(b);
                    }
                }
                Type t = trovato.GetType(tipo);
                if (t == null) ErroreIntegrazione = "type missing";
                return t;
            }
            catch (Exception e) { ErroreIntegrazione = Msg(e); return null; }
        }

        static MethodInfo MetodoIntegrazione(Type t, string nome)
        {
            MethodInfo m = t.GetMethod("Metodo", BindingFlags.Public | BindingFlags.Static);
            return m != null ? (MethodInfo)m.Invoke(null, new object[] { nome }) : null;
        }

        static bool resolverRegistrato;
        // [revision 23] answers ONLY for the names needed by this mod's integrations: the handler is global and
        // before it answered for any missing assembly, even of other mods (possibly with different versions)
        static readonly string[] NOMI_RISOLTI = { "MoreFPS", "ProceduralObjects", "IntersectionMarkingTool",
            "Assembly-CSharp", "ColossalManaged", "ICities", "UnityEngine" };
        static Assembly Risolvi(object sender, ResolveEventArgs args)
        {
            string nome;
            try { nome = new AssemblyName(args.Name).Name; } catch (Exception) { return null; }
            if (Array.IndexOf(NOMI_RISOLTI, nome) < 0) return null;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                if (a.GetName().Name == nome) return a;
            return null;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void ApplicaImt(Assembly imt)
        {
            if (!resolverRegistrato) { AppDomain.CurrentDomain.AssemblyResolve += Risolvi; resolverRegistrato = true; }
            List<string> esito = new List<string>();
            // [revision 23] IMT code in a separate assembly (MoreFPS.IMT), as for PO
            Type ic = TipoIntegrazione("MoreFPS.IMT", "MoreFPS.ImtCull");
            if (ic == null) { StatoImt = "IMT: integration not loaded (" + ErroreIntegrazione + ")"; return; }
            Type dd = imt.GetType("IMT.Utilities.DecalData");
            MethodInfo render = dd != null ? dd.GetMethod("Render", BindingFlags.Public | BindingFlags.Instance) : null;
            if (render != null) { Aggancia(render, HM(MetodoIntegrazione(ic, "PrefixDecal"), 10000), null); esito.Add("markings"); }
            Type pd = imt.GetType("IMT.Utilities.MarkingPropData");
            MethodInfo ri = pd != null ? pd.GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null;
            if (ri != null) { Aggancia(ri, HM(MetodoIntegrazione(ic, "PrefixProp"), 10000), HM(M(typeof(Cull), "Postfix"), -10000)); esito.Add("prop/bollard"); }
            // [revision 7] trees placed with IMT: only the small-shadow rule (no culling, no occlusion)
            try
            {
                Type td = imt.GetType("IMT.Utilities.MarkingTreeData");
                MethodInfo rt = td != null ? td.GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null;
                if (rt != null) { Aggancia(rt, HM(MetodoIntegrazione(ic, "PrefixAlberoOmbra"), 10000), HM(MetodoIntegrazione(ic, "PostfixAlberoOmbra"), -10000)); esito.Add("tree shadows"); }
            }
            catch (Exception e) { NonAgganciato("tree shadows of Intersection Marking Tool", e); }
            StatoImt = esito.Count > 0 ? "IMT: " + string.Join(" + ", esito.ToArray()) : "IMT: no method found (different version?)";
        }

        public static void Rimuovi()
        {
            Occlusion.AgganciaTelecamere(false);
            Doppi.Pronto = false;   // [revision 29]
            Occlusion.AzzeraMega(false);   // [revision 31]
            Inquadratura.Pronta = null;   // [revision 30] the original Intersect code from now on, also before the patches go
            if (!harmonyCreato) return;
            try { Smonta(); }
            catch (Exception e) { Loading.Registra("hooks not removed", e); }
            Cull.SenzaOmbra = false;
            Occlusion.AzzeraOmbre();
        }

        // [revision 25] removes only this mod's patches (its Harmony identifier); compiled only once Harmony was used
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void Smonta()
        {
            Istanza.Valore.UnpatchAll(ID);
        }
    }
}
