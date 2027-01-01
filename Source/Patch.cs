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
        // [revision 15] Harmony identifier: the old one stays as long as "Fix Prestazioni" (another mod of the author) uses it to recognize this
        // mod (it refers to it by name); before publication it changes to "morefps" together with the update of that mod
        const string ID = "andrea.cullingintelligente";
        // [revision 25] true once the Harmony instance exists (it stays, as before: reused by the next city)
        static bool harmonyCreated;
        public static int HookedCount;
        public static string ErrorText = "";
        public static string ImtState = "";
        public static string ShadowsState = "";
        public static string LanesState = "";
        public static string ViewTestState = "";   // [revision 30]

        // [revision 33] methods of the game (or of PO and IMT) that could not be hooked, for the start line in the game log:
        // before, only a lower number of hooks told that a part of the mod was missing
        public static string NotHooked = "";
        static void ReportNotHooked(string method, Exception e)
        {
            NotHooked += (NotHooked.Length > 0 ? ", " : "") + method + (e != null ? " (" + e.GetType().Name + ": " + Msg(e) + ")" : " (not found)");
        }

        public static string HarmonyUsed = "not found";

        // [revision 25] Harmony is referenced directly (CitiesHarmony.API + CitiesHarmony.Harmony from NuGet, the
        // standard for CS1 mods). Every method that uses Harmony types runs only after HarmonyHelper.IsHarmonyInstalled
        // (see Apply): without the "Harmony" mod the game can still load this dll and the log says what is missing.
        // The priorities stay the old numbers (10000/20000 and 0) until publication, when they change together with
        // "Fix Prestazioni" and the Harmony identifier.
        public static HarmonyMethod HM(MethodInfo m, int priority)
        {
            if (m == null) return null;
            HarmonyMethod hm = new HarmonyMethod(m);
            hm.priority = priority;
            return hm;
        }

        // prefix + finalizer
        public static void HookWithFinalizer(MethodBase original, HarmonyMethod pre, HarmonyMethod finalizer)
        {
            HarmonyInstance.Value.Patch(original, prefix: pre, finalizer: finalizer);
            HookedCount++;
        }

        public static void Hook(MethodBase original, HarmonyMethod pre, HarmonyMethod post)
        {
            HarmonyInstance.Value.Patch(original, prefix: pre, postfix: post);
            HookedCount++;
        }

        // [revision 25] the Harmony instance lives in its own class: a field of type Harmony in Patch would make
        // the whole class unusable (type not loadable) when the "Harmony" mod is missing, also for the panel that only
        // reads the status texts
        static class HarmonyInstance
        {
            public static Harmony Value;
        }

        static bool areasHooked;

        // whole areas apply only if no other mod changes how the managers draw the squares (for example mods that
        // raise the prop or tree limit with their own lists): checked again from time to time, mods can hook in later
        public static void CheckAreas()
        {
            if (!areasHooked || !harmonyCreated) return;
            string others = "";
            foreach (Type gt in new Type[] { typeof(BuildingManager), typeof(NetManager), typeof(PropManager), typeof(TreeManager), typeof(RenderManager) })
            {
                foreach (MethodInfo er in gt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (er.Name != "EndRenderingImpl" && er.Name != "LateUpdate") continue;
                    string o = OtherOwners(er, er.Name == "LateUpdate" ? new string[] { "Prefixes", "Transpilers" } : new string[] { "Prefixes", "Postfixes", "Transpilers", "Finalizers" }, gt.Name);
                    if (o != "") others += (others != "" ? ", " : "") + gt.Name + "." + er.Name + " (" + o + ")";
                }
            }
            if (others != "") { Occlusion.AreasAllowed = false; Occlusion.AreasState = "whole areas: off, other mods change how areas are drawn: " + others; }
            else { Occlusion.AreasAllowed = true; Occlusion.AreasState = ""; }
        }

        // owners (Harmony ids) of the changes made by OTHER mods to a game method; "" if none.
        // types: list of "Prefixes", "Postfixes", "Transpilers", "Finalizers" to consider
        // changes by other mods verified and compatible with whole areas:
        // - Real Glass & Water (realglass.glass): postfixes that only draw the glass collected while drawing the
        //   single objects (PropGlassDraw.Flush): they do not walk the squares, a skipped square has no glass to draw
        // - Tree Control (algernon): GameLimitTranspiler transpiler on the tree manager, it only raises the limit on the
        //   number of trees; the trees stay in the same game lists (enlarged), which the areas read
        static bool IsCompatible(string manager, string typeName, string id)
        {
            if (id == "realglass.glass" && typeName == "Postfixes") return true;
            // "Fix Prestazioni", measurement part: prefixes/postfixes that only read the clock, they do not
            // change what is drawn
            if (id == "andrea.fixprestazioni.misura" && (typeName == "Prefixes" || typeName == "Postfixes")) return true;
            if (id == "com.github.algernon-A.csl.treecontrol" && manager == "TreeManager" && typeName == "Transpilers") return true;
            return false;
        }

        static string OtherOwners(MethodBase m, string[] typeNames, string manager)
        {
            try
            {
                Patches info = Harmony.GetPatchInfo(m);
                if (info == null) return "";
                string r = "";
                foreach (string typeName in typeNames)
                {
                    IEnumerable<HarmonyLib.Patch> patches = null;
                    if (typeName == "Prefixes") patches = info.Prefixes;
                    else if (typeName == "Postfixes") patches = info.Postfixes;
                    else if (typeName == "Transpilers") patches = info.Transpilers;
                    else if (typeName == "Finalizers") patches = info.Finalizers;
                    if (patches == null) continue;
                    foreach (HarmonyLib.Patch o in patches)
                    {
                        if (o == null) continue;
                        string id = o.owner;
                        if (id == null || id == ID) continue;
                        if (manager != null && IsCompatible(manager, typeName, id)) continue;
                        if (r.IndexOf(id) < 0) r += (r != "" ? ", " : "") + id;
                    }
                }
                return r;
            }
            catch (Exception) { return ""; }
        }

        static MethodInfo M(Type t, string name)
        {
            return t.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        }

        static string Msg(Exception e) { return e.InnerException != null ? e.InnerException.Message : e.Message; }

        public static void Apply()
        {
            HookedCount = 0; NotHooked = ""; ErrorText = ""; ImtState = ""; ShadowsState = ""; LanesState = ""; ViewTestState = "";
            Cull.ClearCache();
            Occlusion.HookCameras(true);   // [revision 8] draw time of the main camera
            // [revision 25] Harmony check through CitiesHarmony.API (the Workshop mod "Harmony" installed and enabled);
            // HarmonyHelper.DoOnHarmonyReady in Mod.OnEnabled has already asked to subscribe to it if missing
            if (!HarmonyHelper.IsHarmonyInstalled) { HarmonyUsed = "not found"; ErrorText = "Harmony not found: subscribe to and enable the \"Harmony\" mod on the Steam Workshop"; return; }
            try { HookAll(); }
            catch (Exception e) { ErrorText = e.GetType().Name + ": " + Msg(e); }
        }

        // [revision 25] separate from Apply and never inlined: it uses Harmony types, so it must be compiled only
        // after the Harmony check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void HookAll()
        {
            try
            {
                if (HarmonyInstance.Value == null) HarmonyInstance.Value = new Harmony(ID);
                harmonyCreated = true;
                HarmonyUsed = typeof(Harmony).Assembly.GetName().Name + " " + typeof(Harmony).Assembly.GetName().Version;

                HarmonyMethod pre = HM(M(typeof(Cull), "Prefix"), 10000);
                HarmonyMethod preFree = HM(M(typeof(Cull), "PrefixFree"), 10000);
                HarmonyMethod post = HM(M(typeof(Cull), "Postfix"), -10000);
                HarmonyMethod postFree = HM(M(typeof(Cull), "PostfixFree"), -10000);
                HarmonyMethod preExternal = HM(M(typeof(Cull), "PrefixExternal"), 10000);
                HarmonyMethod postExternal = HM(M(typeof(Cull), "PostfixExternal"), -10000);

                // only the "final" overloads (those that actually draw), so as not to count the same prop twice
                foreach (MethodInfo m in typeof(PropInstance).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != "RenderInstance") continue;
                    bool cam = false, withCamera = false, pos = false, sc = false, ang = false, leaf = false, freeRotation = false;
                    foreach (ParameterInfo p in m.GetParameters())
                    {
                        if (p.Name == "cameraInfo" && p.ParameterType == typeof(RenderManager.CameraInfo)) cam = true;
                        else if (p.Name == "info" && p.ParameterType == typeof(PropInfo)) withCamera = true;
                        else if (p.Name == "position" && p.ParameterType == typeof(Vector3)) pos = true;
                        else if (p.Name == "scale" && p.ParameterType == typeof(float)) sc = true;
                        else if (p.Name == "angle" && p.ParameterType == typeof(float)) ang = true;
                        if (p.Name == "rotation" || p.Name == "matrix" || p.Name == "heightMap") leaf = true;
                        if (p.Name == "rotation" || p.Name == "matrix") freeRotation = true;
                    }
                    if (!(cam && withCamera && pos && sc && ang)) continue;
                    if (!leaf)
                    {
                        // 9/10 parameters: vertical rotation only, then they call the 11-parameter one
                        Hook(m, preExternal, postExternal);
                        continue;
                    }
                    Hook(m, freeRotation ? preFree : pre, freeRotation ? postFree : post);
                }

                // shadows: Graphics.DrawMesh(Mesh, Matrix4x4, Material, int, Camera, int, MaterialPropertyBlock, bool, bool, bool)
                try
                {
                    MethodInfo dm = typeof(Graphics).GetMethod("DrawMesh", BindingFlags.Public | BindingFlags.Static, null,
                        new Type[] { typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(Camera), typeof(int), typeof(MaterialPropertyBlock), typeof(bool), typeof(bool), typeof(bool) }, null);
                    if (dm == null) { ShadowsState = "shadows: DrawMesh not found"; ReportNotHooked("Graphics.DrawMesh (matrix)", null); }
                    else { Hook(dm, HM(M(typeof(Cull), "PrefixDrawMesh"), 10000), null); ShadowsState = "shadows ok"; }
                }
                catch (Exception e) { ShadowsState = "shadows: " + Msg(e); ReportNotHooked("Graphics.DrawMesh (matrix)", e); }

                // near model of segments and intersections: Graphics.DrawMesh(Mesh, Vector3, Quaternion, Material, int, Camera, int,
                // MaterialPropertyBlock, bool, bool, bool) (all overloads with position and rotation go through this one)
                try
                {
                    MethodInfo dmp = typeof(Graphics).GetMethod("DrawMesh", BindingFlags.Public | BindingFlags.Static, null,
                        new Type[] { typeof(Mesh), typeof(Vector3), typeof(Quaternion), typeof(Material), typeof(int), typeof(Camera), typeof(int), typeof(MaterialPropertyBlock), typeof(bool), typeof(bool), typeof(bool) }, null);
                    if (dmp != null) Hook(dmp, HM(M(typeof(Cull), "PrefixDrawMeshPos"), 10000), null);
                    else ReportNotHooked("Graphics.DrawMesh (position)", null);
                }
                catch (Exception e) { ReportNotHooked("Graphics.DrawMesh (position)", e); }

                // groups of LOD models: never drawn as "shadow only" or skipped because of the object that fills the group
                foreach (Type tl in new Type[] { typeof(Building), typeof(PropInstance), typeof(TreeInstance), typeof(NetSegment), typeof(NetNode), typeof(Vehicle), typeof(CitizenInstance) })
                    foreach (MethodInfo ml in tl.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (ml.Name != "RenderLod" && ml.Name != "RenderUndergroundLod") continue;
                        try { Hook(ml, HM(M(typeof(Cull), "PrefixLod"), 10000), HM(M(typeof(Cull), "PostfixLod"), -10000)); } catch (Exception e) { ReportNotHooked(tl.Name + "." + ml.Name, e); }
                    }

                // lanes
                try
                {
                    MethodInfo nl = typeof(NetLane).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance);
                    if (nl == null) { LanesState = "lanes: method not found"; ReportNotHooked("NetLane.RenderInstance", null); }
                    else { Hook(nl, HM(M(typeof(Cull), "PrefixLane"), 10000), null); LanesState = "lanes ok"; }
                }
                catch (Exception e) { LanesState = "lanes: " + Msg(e); ReportNotHooked("NetLane.RenderInstance", e); }

                // buildings (only for the occlusion measurement)
                try
                {
                    MethodInfo br = typeof(Building).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance, null,
                        new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, null);
                    if (br != null) Hook(br, HM(M(typeof(Occlusion), "PrefixBuilding"), 10000), HM(M(typeof(Occlusion), "PostfixShadowOnly"), -10000));
                    else ReportNotHooked("Building.RenderInstance", null);
                }
                catch (Exception e) { ReportNotHooked("Building.RenderInstance", e); }

                // [revision 29] distant buildings already in the block of their square: LOD model not drawn twice
                // (all four methods or nothing)
                DoubleBuildings.Ready = false;
                DoubleBuildings.State = "";
                try
                {
                    MethodInfo eb = typeof(BuildingManager).GetMethod("EndRenderingImpl", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    MethodInfo bi = typeof(Building).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance, null,
                        new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, null);
                    MethodInfo rm = typeof(BuildingAI).GetMethod("RenderMesh", BindingFlags.Public | BindingFlags.Static, null,
                        new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(Building).MakeByRefType(), typeof(BuildingInfo), typeof(RenderManager.Instance).MakeByRefType() }, null);
                    MethodInfo rs = typeof(BuildingAI).GetMethod("RenderMesh", BindingFlags.Public | BindingFlags.Static, null,
                        new Type[] { typeof(RenderManager.CameraInfo), typeof(Building).MakeByRefType(), typeof(BuildingInfo), typeof(BuildingInfoBase), typeof(Matrix4x4), typeof(RenderManager.Instance).MakeByRefType(), typeof(bool) }, null);
                    if (eb == null || bi == null || rm == null || rs == null) { DoubleBuildings.State = "off: game method not found"; ReportNotHooked("buildings already in a block", null); }
                    else
                    {
                        Hook(rm, HM(M(typeof(DoubleBuildings), "PrefixModel"), 10000), null);
                        Hook(rs, HM(M(typeof(DoubleBuildings), "PrefixSubmodel"), 10000), null);
                        HookWithFinalizer(bi, HM(M(typeof(DoubleBuildings), "PrefixBuilding"), 20000), HM(M(typeof(DoubleBuildings), "BuildingFinalizer"), -20000));
                        HookWithFinalizer(eb, HM(M(typeof(DoubleBuildings), "PrefixManager"), 20000), HM(M(typeof(DoubleBuildings), "ManagerFinalizer"), -20000));
                        DoubleBuildings.Ready = true;
                    }
                }
                catch (Exception e) { DoubleBuildings.Ready = false; DoubleBuildings.State = "off: " + Msg(e); ReportNotHooked("buildings already in a block", e); }

                // occlusion: the calculation starts as soon as the game sets the camera of the frame
                try
                {
                    MethodInfo uc = typeof(RenderManager).GetMethod("UpdateCameraInfo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    if (uc != null) Hook(uc, null, HM(M(typeof(Occlusion), "PostfixCamera"), -10000));
                    else ReportNotHooked("RenderManager.UpdateCameraInfo", null);
                }
                catch (Exception e) { ReportNotHooked("RenderManager.UpdateCameraInfo", e); }

                // [revision 30] faster "inside the view" test: the two CameraInfo.Intersect methods get a quick answer at
                // their start (ViewTest.Transpiler, the game's code kept whole after it), the data are prepared after the
                // camera is set, last of all postfixes (after PostfixCamera and after the other mods); first of all prefixes, the
                // quick answer is switched off while the camera data change
                try
                {
                    ViewTest.Ready = null;
                    Type ci = typeof(RenderManager.CameraInfo);
                    BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    MethodInfo ib = ci.GetMethod("Intersect", bf, null, new Type[] { typeof(Bounds) }, null);
                    MethodInfo intersectSphere = ci.GetMethod("Intersect", bf, null, new Type[] { typeof(Vector3), typeof(float) }, null);
                    MethodInfo uc = typeof(RenderManager).GetMethod("UpdateCameraInfo", bf, null, Type.EmptyTypes, null);
                    if (ib == null || intersectSphere == null || uc == null) ViewTestState = "view test: off: game method not found";
                    else
                    {
                        HarmonyInstance.Value.Patch(ib, transpiler: HM(M(typeof(ViewTest), "Transpiler"), 0)); HookedCount++;
                        HarmonyInstance.Value.Patch(intersectSphere, transpiler: HM(M(typeof(ViewTest), "Transpiler"), 0)); HookedCount++;
                        Hook(uc, HM(M(typeof(Occlusion), "PrefixView"), 20000), HM(M(typeof(Occlusion), "PostfixView"), -20000));
                        ViewTestState = "view test ok";
                    }
                }
                catch (Exception e) { ViewTest.Ready = null; ViewTestState = "view test: off: " + Msg(e); }

                // occlusion: roads, intersections, vehicles, parked cars, citizens, trees
                try
                {
                    MethodInfo ns = typeof(NetSegment).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, null);
                    if (ns != null) Hook(ns, HM(M(typeof(Occlusion), "PrefixSegment"), 10000), HM(M(typeof(Occlusion), "PostfixSegment"), -10000));
                    else ReportNotHooked("NetSegment.RenderInstance", null);
                }
                catch (Exception e) { ReportNotHooked("NetSegment.RenderInstance", e); }
                // distant blocks (LOD models merged per 384 m and about 2 km squares)
                try
                {
                    MethodInfo rg = typeof(RenderGroup).GetMethod("RenderMesh", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (rg != null) Hook(rg, HM(M(typeof(Occlusion), "PrefixGroup"), 10000), HM(M(typeof(Occlusion), "PostfixBlock"), -10000));
                    else ReportNotHooked("RenderGroup.RenderMesh", null);
                    MethodInfo mg = typeof(MegaRenderGroup).GetMethod("RenderMesh", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (mg != null) Hook(mg, HM(M(typeof(Occlusion), "PrefixMega"), 10000), HM(M(typeof(Occlusion), "PostfixBlock"), -10000));
                    else ReportNotHooked("MegaRenderGroup.RenderMesh", null);
                }
                catch (Exception e) { ReportNotHooked("RenderMesh of the distant blocks", e); }
                // [revision 31] bounds of the large blocks remembered until the game rebuilds one of their squares
                Occlusion.ClearMega(false);
                try
                {
                    MethodInfo um = typeof(RenderGroup).GetMethod("UpdateMesh", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(RenderGroup.MeshLayer) }, null);
                    if (um != null) { Hook(um, HM(M(typeof(Occlusion), "PrefixUpdateMesh"), 20000), null); Occlusion.ClearMega(true); }
                    else ReportNotHooked("RenderGroup.UpdateMesh", null);
                }
                catch (Exception e) { ReportNotHooked("RenderGroup.UpdateMesh", e); }
                // draw time of the game managers (for the automatic timed pause)
                foreach (Type gt in new Type[] { typeof(BuildingManager), typeof(NetManager), typeof(PropManager), typeof(TreeManager), typeof(VehicleManager), typeof(CitizenManager) })
                {
                    try
                    {
                        MethodInfo er = gt.GetMethod("EndRenderingImpl", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                        if (er != null) Hook(er, HM(M(typeof(Occlusion), "PrefixManager"), 20000), HM(M(typeof(Occlusion), "PostfixManager"), -20000));
                        else ReportNotHooked(gt.Name + ".EndRenderingImpl", null);
                    }
                    catch (Exception e) { ReportNotHooked(gt.Name + ".EndRenderingImpl", e); }
                }
                // whole areas: the game's 384 m squares skipped as a block if all their content is covered
                try
                {
                    MethodInfo rr = typeof(RenderGroup).GetMethod("Render", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(RenderManager.CameraInfo) }, null);
                    MethodInfo ug = typeof(RenderManager).GetMethod("UpdateGroup", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new Type[] { typeof(int), typeof(int), typeof(int) }, null);
                    if (rr == null || ug == null) { areasHooked = false; Occlusion.AreasAllowed = false; Occlusion.AreasState = "whole areas: off, game method not found"; ReportNotHooked("whole areas", null); }
                    else
                    {
                        Hook(ug, null, HM(M(typeof(Occlusion), "PostfixUpdateGroup"), 0));
                        // the problem icons alone do not change shapes or occluders: they do not count as a change
                        foreach (MethodInfo nm in new MethodInfo[] {
                            typeof(BuildingManager).GetMethod("UpdateNotifications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
                            typeof(NetManager).GetMethod("UpdateSegmentNotifications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
                            typeof(NetManager).GetMethod("UpdateNodeNotifications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) })
                            if (nm != null) { try { HookWithFinalizer(nm, HM(M(typeof(Occlusion), "PrefixNotifications"), 0), HM(M(typeof(Occlusion), "PostfixNotifications"), 0)); } catch (Exception ex) { ReportNotHooked(nm.Name, ex); } }
                        Hook(rr, null, HM(M(typeof(Occlusion), "PostfixRenderGroup"), -10000));
                        areasHooked = true;
                        CheckAreas();
                    }
                }
                catch (Exception e) { areasHooked = false; Occlusion.AreasAllowed = false; Occlusion.AreasState = "whole areas: off, " + Msg(e); ReportNotHooked("whole areas", e); }
                // terrain modified (final heights just recomputed by the game)
                try
                {
                    MethodInfo tu = typeof(TerrainManager).GetMethod("Managers_AfterTerrainUpdate", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                    if (tu != null) Hook(tu, null, HM(M(typeof(Occlusion), "PostfixTerrainModified"), 0));
                    else ReportNotHooked("TerrainManager.Managers_AfterTerrainUpdate", null);
                }
                catch (Exception e) { ReportNotHooked("TerrainManager.Managers_AfterTerrainUpdate", e); }
                // terrain and water, in tiles
                try
                {
                    MethodInfo tp = typeof(TerrainPatch).GetMethod("RenderSubPatch", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (tp != null) Hook(tp, HM(M(typeof(Occlusion), "PrefixTerrain"), 10000), HM(M(typeof(Occlusion), "PostfixTerrain"), -10000));
                    else ReportNotHooked("TerrainPatch.RenderSubPatch", null);
                }
                catch (Exception e) { ReportNotHooked("TerrainPatch.RenderSubPatch", e); }
                // [revision 7] intersections, parked cars and vehicles: postfix that removes the small-shadow ticket
                HookIfPossible(typeof(NetNode), "RenderInstance", new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, "PrefixNode", "PostfixObject");
                HookIfPossible(typeof(VehicleParked), "RenderInstance", new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort) }, "PrefixParked", "PostfixObject");
                HookIfPossible(typeof(CitizenInstance), "RenderInstance", new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort) }, "PrefixCitizen");
                foreach (MethodInfo m in typeof(Vehicle).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    if (m.Name == "RenderInstance" && m.GetParameters().Length > 10) { try { Hook(m, HM(M(typeof(Occlusion), "PrefixVehicle"), 10000), HM(M(typeof(Occlusion), "PostfixObject"), -10000)); } catch (Exception e) { ReportNotHooked("Vehicle.RenderInstance", e); } }
                foreach (MethodInfo m in typeof(TreeInstance).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != "RenderInstance") continue;
                    bool withCamera = false, pos = false, sc = false;
                    foreach (ParameterInfo p in m.GetParameters())
                    {
                        if (p.Name == "info" && p.ParameterType == typeof(TreeInfo)) withCamera = true;
                        else if (p.Name == "position" && p.ParameterType == typeof(Vector3)) pos = true;
                        else if (p.Name == "scale" && p.ParameterType == typeof(float)) sc = true;
                    }
                    if (withCamera && pos && sc) { try { Hook(m, HM(M(typeof(Occlusion), "PrefixTree"), 10000), HM(M(typeof(Occlusion), "PostfixTree"), -10000)); } catch (Exception e) { ReportNotHooked("TreeInstance.RenderInstance", e); } }
                }

                // Procedural Objects
                Assembly po = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    if (a.GetName().Name == "ProceduralObjects") { po = a; break; }
                if (po == null) PoState = "PO not found";
                else
                {
                    try { ApplyPo(po); }
                    catch (Exception e) { PoState = "PO not hooked: " + Msg(e); }
                }

                // Intersection Marking Tool
                Assembly imt = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    if (a.GetName().Name == "IntersectionMarkingTool") { imt = a; break; }
                if (imt == null) ImtState = "IMT not found";
                else
                {
                    try { ApplyImt(imt); }
                    catch (Exception e) { ImtState = "IMT not hooked: " + Msg(e); }
                }
            }
            catch (Exception e) { ErrorText = e.GetType().Name + ": " + Msg(e); }
        }



        static void HookIfPossible(Type t, string name, Type[] parameters, string prefix) { HookIfPossible(t, name, parameters, prefix, null); }

        static void HookIfPossible(Type t, string name, Type[] parameters, string prefix, string postfix)
        {
            try
            {
                MethodInfo m = t.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, null, parameters, null);
                if (m != null) Hook(m, HM(M(typeof(Occlusion), prefix), 10000), postfix != null ? HM(M(typeof(Occlusion), postfix), -10000) : null);
                else ReportNotHooked(t.Name + "." + name, null);
            }
            catch (Exception e) { ReportNotHooked(t.Name + "." + name, e); }
        }

        public static string PoState = "";

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void ApplyPo(Assembly po)
        {
            if (!resolverRegistered) { AppDomain.CurrentDomain.AssemblyResolve += Resolve; resolverRegistered = true; }
            Type ro = po.GetType("ProceduralObjects.Classes.RenderOptions");
            MethodInfo canRenderSingle = ro != null ? ro.GetMethod("CanRenderSingle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static) : null;
            if (canRenderSingle == null) { PoState = "PO: method not found (different version?)"; return; }
            // [revision 23] the PO code is in a separate assembly (MoreFPS.PO), inside this dll as a resource, loaded
            // only here, i.e. only if PO is present. Before it was in this dll: without PO installed, whoever examined the mod's types
            // (the game, Harmony, ModTools, Skyve) found references to the missing ProceduralObjects.dll and could fail.
            Type pc = IntegrationType("MoreFPS.PO", "MoreFPS.PoCull");
            if (pc == null) { PoState = "PO: integration not loaded (" + IntegrationError + ")"; return; }
            Hook(canRenderSingle, null, HM(IntegrationMethod(pc, "Postfix"), -10000));
            PoState = "PO hooked";
            // [revision 9] large POs also act as occluders: the scan and the slow work are in PoCull
            // (only after a successful hook: the heartbeat saying "PO is drawing" comes from the Postfix)
            pc.GetMethod("Connect", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
        }

        // [revision 23] integration assembly (PO, IMT): already loaded (second city) or read from the resources of
        // this dll and loaded. Its reference to "MoreFPS" is resolved with this dll, already loaded (Resolve).
        public static string IntegrationError = "";
        static Type IntegrationType(string assembly, string typeName)
        {
            IntegrationError = "";
            try
            {
                if (!resolverRegistered) { AppDomain.CurrentDomain.AssemblyResolve += Resolve; resolverRegistered = true; }
                Assembly found = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    if (a.GetName().Name == assembly) { found = a; break; }
                if (found == null)
                {
                    using (Stream s = typeof(Patch).Assembly.GetManifestResourceStream(assembly + ".dll"))
                    {
                        if (s == null) { IntegrationError = "resource missing"; return null; }
                        byte[] b = new byte[s.Length];
                        int readCount = 0;
                        while (readCount < b.Length) { int n = s.Read(b, readCount, b.Length - readCount); if (n <= 0) break; readCount += n; }
                        found = Assembly.Load(b);
                    }
                }
                Type t = found.GetType(typeName);
                if (t == null) IntegrationError = "type missing";
                return t;
            }
            catch (Exception e) { IntegrationError = Msg(e); return null; }
        }

        static MethodInfo IntegrationMethod(Type t, string name)
        {
            MethodInfo m = t.GetMethod("FindMethod", BindingFlags.Public | BindingFlags.Static);
            return m != null ? (MethodInfo)m.Invoke(null, new object[] { name }) : null;
        }

        static bool resolverRegistered;
        // [revision 23] answers ONLY for the names needed by this mod's integrations: the handler is global and
        // before it answered for any missing assembly, even of other mods (possibly with different versions)
        static readonly string[] RESOLVED_NAMES = { "MoreFPS", "ProceduralObjects", "IntersectionMarkingTool",
            "Assembly-CSharp", "ColossalManaged", "ICities", "UnityEngine" };
        static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            string name;
            try { name = new AssemblyName(args.Name).Name; } catch (Exception) { return null; }
            if (Array.IndexOf(RESOLVED_NAMES, name) < 0) return null;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                if (a.GetName().Name == name) return a;
            return null;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void ApplyImt(Assembly imt)
        {
            if (!resolverRegistered) { AppDomain.CurrentDomain.AssemblyResolve += Resolve; resolverRegistered = true; }
            List<string> results = new List<string>();
            // [revision 23] IMT code in a separate assembly (MoreFPS.IMT), as for PO
            Type ic = IntegrationType("MoreFPS.IMT", "MoreFPS.ImtCull");
            if (ic == null) { ImtState = "IMT: integration not loaded (" + IntegrationError + ")"; return; }
            Type dd = imt.GetType("IMT.Utilities.DecalData");
            MethodInfo render = dd != null ? dd.GetMethod("Render", BindingFlags.Public | BindingFlags.Instance) : null;
            if (render != null) { Hook(render, HM(IntegrationMethod(ic, "PrefixDecal"), 10000), null); results.Add("markings"); }
            Type pd = imt.GetType("IMT.Utilities.MarkingPropData");
            MethodInfo ri = pd != null ? pd.GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null;
            if (ri != null) { Hook(ri, HM(IntegrationMethod(ic, "PrefixProp"), 10000), HM(M(typeof(Cull), "Postfix"), -10000)); results.Add("prop/bollard"); }
            // [revision 7] trees placed with IMT: only the small-shadow rule (no culling, no occlusion)
            try
            {
                Type td = imt.GetType("IMT.Utilities.MarkingTreeData");
                MethodInfo rt = td != null ? td.GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null;
                if (rt != null) { Hook(rt, HM(IntegrationMethod(ic, "PrefixTreeShadow"), 10000), HM(IntegrationMethod(ic, "PostfixTreeShadow"), -10000)); results.Add("tree shadows"); }
            }
            catch (Exception e) { ReportNotHooked("tree shadows of Intersection Marking Tool", e); }
            ImtState = results.Count > 0 ? "IMT: " + string.Join(" + ", results.ToArray()) : "IMT: no method found (different version?)";
        }

        public static void Remove()
        {
            Occlusion.HookCameras(false);
            DoubleBuildings.Ready = false;   // [revision 29]
            Occlusion.ClearMega(false);   // [revision 31]
            ViewTest.Ready = null;   // [revision 30] the original Intersect code from now on, also before the patches go
            if (!harmonyCreated) return;
            try { TearDown(); }
            catch (Exception e) { Loading.Log("hooks not removed", e); }
            Cull.NoShadow = false;
            Occlusion.ClearShadows();
        }

        // [revision 25] removes only this mod's patches (its Harmony identifier); compiled only once Harmony was used
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void TearDown()
        {
            HarmonyInstance.Value.UnpatchAll(ID);
        }
    }
}
