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
        // [revision 39] PRIORITIES. Harmony's default, unless the patch needs to be at one end of the chain, for one of these two reasons:
        // - Priority.First, prefixes of props, trees and LOD groups: they can run in the middle of the draw of another object (the props of
        //   a road, a full LOD group), while this mod is removing the model or the shadow of that object. Until the prefix has lifted
        //   that state, a replacement drawn by the prefix of another mod would lose its model or its shadow too.
        // - Priority.First / Priority.Last, the camera update and the time measure of the managers: they enclose the method. The first
        //   prefix switches the quick view test off before anyone changes the camera, the last postfixes read the camera everyone has finished with.
        // All the others, finalizers included, have none: if another mod's prefix replaces the method before ours, the object is simply not culled.
        // No patch depends on the order between two of this mod, except PostfixCamera and PostfixView (see there).
        // A patch method not found is an error, never a hook installed without its prefix or its cleanup.
        public static HarmonyMethod HM(MethodInfo m)
        {
            if (m == null) throw new MissingMethodException("method of this mod not found");
            return new HarmonyMethod(m);
        }

        public static HarmonyMethod HM(MethodInfo m, int priority)
        {
            HarmonyMethod hm = HM(m);
            hm.priority = priority;
            return hm;
        }

        // prefix + finalizer. [revision 39] Every prefix that changes a state for the duration of the method gives it back in a
        // finalizer, never in a postfix: a postfix does not run when the game method (or a patch of another mod) throws. One exception on
        // purpose: PrefixView, where the state left behind by an error (quick view test off) is the safe one.
        // A void finalizer lets the exception go on. It also runs when the prefix did not (an earlier prefix of another mod
        // threw or skipped the method): __state is then 0 (false) and a saved state must be left alone. The flags that are always off
        // between two calls are simply switched off.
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

        // [revision 39] what other mods do to a game method. Nothing is taken for granted: OnlyOurs is given only after the method was
        // found and every list of its patches was read to the end; whatever cannot be read is Unknown, and is treated like OtherMods
        enum PatchCheck { Unknown, OtherMods, OnlyOurs }

        // whole areas apply only if no other mod changes how the managers draw the squares (for example mods that
        // raise the prop or tree limit with their own lists): checked again from time to time, mods can hook in later
        public static void CheckAreas()
        {
            if (!areasHooked || !harmonyCreated) return;
            string others = "", unknown = "";
            foreach (Type gt in new Type[] { typeof(BuildingManager), typeof(NetManager), typeof(PropManager), typeof(TreeManager), typeof(RenderManager) })
            {
                // the method that walks the squares: LateUpdate in RenderManager, EndRenderingImpl in the others. The second ones carry a
                // patch of this mod (PrefixManager): if the answer of Harmony does not show it, the answer cannot be trusted
                bool loop = gt == typeof(RenderManager);
                string name = loop ? "LateUpdate" : "EndRenderingImpl", owners;
                PatchCheck check = CheckPatches(FindUnityMethod(gt, name), loop ? new string[] { "Prefixes", "Transpilers" } : new string[] { "Prefixes", "Postfixes", "Transpilers", "Finalizers" }, gt.Name, !loop, out owners);
                if (check == PatchCheck.OtherMods) others += (others != "" ? ", " : "") + gt.Name + "." + name + " (" + owners + ")";
                else if (check != PatchCheck.OnlyOurs) unknown += (unknown != "" ? ", " : "") + gt.Name + "." + name;
            }
            Occlusion.AreasAllowed = others == "" && unknown == "";
            Occlusion.AreasState = Occlusion.AreasAllowed ? "" : "whole areas: off" + (others != "" ? ", other mods change how areas are drawn: " + others : "")
                + (unknown != "" ? ", could not verify the changes of other mods: " + unknown : "");
        }

        // the quick view test gives the answer of the game's own code: if a transpiler of another mod changes that code, or it cannot be
        // verified, the quick test is off and the code of the other mod runs. Checked before hooking and then from time to time
        static MethodInfo[] intersectMethods;
        public static bool CheckViewTest()
        {
            if (intersectMethods == null) return false;
            foreach (MethodInfo m in intersectMethods)
            {
                string owners;
                PatchCheck check = CheckPatches(m, new string[] { "Transpilers" }, null, false, out owners);
                if (check == PatchCheck.OnlyOurs) continue;
                ViewTest.Allowed = false; ViewTest.Ready = null;
                ViewTestState = "view test: off: " + (check == PatchCheck.OtherMods ? "changed by another mod (" + owners + ")" : "could not verify the changes of other mods");
                return false;
            }
            ViewTest.Allowed = true;
            return true;
        }

        // FPS Booster (workshop 2105755179) renames the Unity methods of the game's classes: LateUpdate becomes FpsBoosterLateUpdate
        static MethodInfo FindUnityMethod(Type t, string name)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            return t.GetMethod(name, flags) ?? t.GetMethod("FpsBooster" + name, flags);
        }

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

        // typeNames: the kinds of patches to consider; manager: name for IsCompatible, null = no compatible mods; ourPatchExpected: the method
        // is known to carry a patch of this mod; owners: Harmony ids of the other mods that change the method
        static PatchCheck CheckPatches(MethodBase m, string[] typeNames, string manager, bool ourPatchExpected, out string owners)
        {
            owners = "";
            if (m == null) return PatchCheck.Unknown;
            try
            {
                Patches info = Harmony.GetPatchInfo(m);
                // null is Harmony's answer for "never patched by anyone": right only where this mod has no patch either
                if (info == null) return ourPatchExpected ? PatchCheck.Unknown : PatchCheck.OnlyOurs;
                bool ourPatchSeen = false;
                string r = "";
                foreach (string typeName in typeNames)
                {
                    IEnumerable<HarmonyLib.Patch> patches = null;
                    if (typeName == "Prefixes") patches = info.Prefixes;
                    else if (typeName == "Postfixes") patches = info.Postfixes;
                    else if (typeName == "Transpilers") patches = info.Transpilers;
                    else if (typeName == "Finalizers") patches = info.Finalizers;
                    if (patches == null) return PatchCheck.Unknown;
                    foreach (HarmonyLib.Patch o in patches)
                    {
                        if (o == null) return PatchCheck.Unknown;
                        string id = string.IsNullOrEmpty(o.owner) ? "a mod without a name" : o.owner;
                        if (id == ID) { ourPatchSeen = true; continue; }
                        if (manager != null && IsCompatible(manager, typeName, id)) continue;
                        if (r.IndexOf(id) < 0) r += (r != "" ? ", " : "") + id;
                    }
                }
                owners = r;
                if (r != "") return PatchCheck.OtherMods;
                return ourPatchSeen || !ourPatchExpected ? PatchCheck.OnlyOurs : PatchCheck.Unknown;
            }
            catch (Exception e) { Loading.LogOnce("patches of other mods on " + m.DeclaringType.Name + "." + m.Name, e); return PatchCheck.Unknown; }
        }

        static MethodInfo M(Type t, string name)
        {
            return t.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        }

        static string Msg(Exception e) { return e.InnerException != null ? e.InnerException.Message : e.Message; }

        public static void Apply()
        {
            HookedCount = 0; NotHooked = ""; ErrorText = ""; ImtState = ""; ShadowsState = ""; LanesState = ""; ViewTestState = "";
            Occlusion.AreasAllowed = false;   // [revision 39] until CheckAreas proves it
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

                HarmonyMethod pre = HM(M(typeof(Cull), nameof(Cull.Prefix)), Priority.First);
                HarmonyMethod preFree = HM(M(typeof(Cull), nameof(Cull.PrefixFree)), Priority.First);
                HarmonyMethod cleanup = HM(M(typeof(Cull), nameof(Cull.Finalizer)));
                HarmonyMethod preExternal = HM(M(typeof(Cull), nameof(Cull.PrefixExternal)), Priority.First);
                HarmonyMethod cleanupExternal = HM(M(typeof(Cull), nameof(Cull.FinalizerExternal)));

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
                        HookWithFinalizer(m, preExternal, cleanupExternal);
                        continue;
                    }
                    HookWithFinalizer(m, freeRotation ? preFree : pre, cleanup);
                }

                // shadows: Graphics.DrawMesh(Mesh, Matrix4x4, Material, int, Camera, int, MaterialPropertyBlock, bool, bool, bool)
                try
                {
                    MethodInfo dm = typeof(Graphics).GetMethod("DrawMesh", BindingFlags.Public | BindingFlags.Static, null,
                        new Type[] { typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(Camera), typeof(int), typeof(MaterialPropertyBlock), typeof(bool), typeof(bool), typeof(bool) }, null);
                    if (dm == null) { ShadowsState = "shadows: DrawMesh not found"; ReportNotHooked("Graphics.DrawMesh (matrix)", null); }
                    else { Hook(dm, HM(M(typeof(Cull), nameof(Cull.PrefixDrawMesh))), null); ShadowsState = "shadows ok"; }
                }
                catch (Exception e) { ShadowsState = "shadows: " + Msg(e); ReportNotHooked("Graphics.DrawMesh (matrix)", e); }

                // near model of segments and intersections: Graphics.DrawMesh(Mesh, Vector3, Quaternion, Material, int, Camera, int,
                // MaterialPropertyBlock, bool, bool, bool) (all overloads with position and rotation go through this one)
                try
                {
                    MethodInfo dmp = typeof(Graphics).GetMethod("DrawMesh", BindingFlags.Public | BindingFlags.Static, null,
                        new Type[] { typeof(Mesh), typeof(Vector3), typeof(Quaternion), typeof(Material), typeof(int), typeof(Camera), typeof(int), typeof(MaterialPropertyBlock), typeof(bool), typeof(bool), typeof(bool) }, null);
                    if (dmp != null) Hook(dmp, HM(M(typeof(Cull), nameof(Cull.PrefixDrawMeshPos))), null);
                    else ReportNotHooked("Graphics.DrawMesh (position)", null);
                }
                catch (Exception e) { ReportNotHooked("Graphics.DrawMesh (position)", e); }

                // groups of LOD models: never drawn as "shadow only" or skipped because of the object that fills the group
                foreach (Type tl in new Type[] { typeof(Building), typeof(PropInstance), typeof(TreeInstance), typeof(NetSegment), typeof(NetNode), typeof(Vehicle), typeof(CitizenInstance) })
                    foreach (MethodInfo ml in tl.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (ml.Name != "RenderLod" && ml.Name != "RenderUndergroundLod") continue;
                        try { HookWithFinalizer(ml, HM(M(typeof(Cull), nameof(Cull.PrefixLod)), Priority.First), HM(M(typeof(Cull), nameof(Cull.FinalizerLod)))); } catch (Exception e) { ReportNotHooked(tl.Name + "." + ml.Name, e); }
                    }

                // lanes
                try
                {
                    MethodInfo nl = typeof(NetLane).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance);
                    if (nl == null) { LanesState = "lanes: method not found"; ReportNotHooked("NetLane.RenderInstance", null); }
                    else { Hook(nl, HM(M(typeof(Cull), nameof(Cull.PrefixLane))), null); LanesState = "lanes ok"; }
                }
                catch (Exception e) { LanesState = "lanes: " + Msg(e); ReportNotHooked("NetLane.RenderInstance", e); }

                // buildings (only for the occlusion measurement)
                try
                {
                    MethodInfo br = typeof(Building).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance, null,
                        new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, null);
                    if (br != null) HookWithFinalizer(br, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixBuilding))), HM(M(typeof(Occlusion), nameof(Occlusion.FinalizerBuilding))));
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
                        Hook(rm, HM(M(typeof(DoubleBuildings), nameof(DoubleBuildings.PrefixModel))), null);
                        Hook(rs, HM(M(typeof(DoubleBuildings), nameof(DoubleBuildings.PrefixSubmodel))), null);
                        HookWithFinalizer(bi, HM(M(typeof(DoubleBuildings), nameof(DoubleBuildings.PrefixBuilding))), HM(M(typeof(DoubleBuildings), nameof(DoubleBuildings.FinalizerBuilding))));
                        HookWithFinalizer(eb, HM(M(typeof(DoubleBuildings), nameof(DoubleBuildings.PrefixManager))), HM(M(typeof(DoubleBuildings), nameof(DoubleBuildings.FinalizerManager))));
                        DoubleBuildings.Ready = true;
                    }
                }
                catch (Exception e) { DoubleBuildings.Ready = false; DoubleBuildings.State = "off: " + Msg(e); ReportNotHooked("buildings already in a block", e); }

                // occlusion: the calculation starts as soon as the game sets the camera of the frame
                try
                {
                    MethodInfo uc = typeof(RenderManager).GetMethod("UpdateCameraInfo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    if (uc != null) Hook(uc, null, HM(M(typeof(Occlusion), nameof(Occlusion.PostfixCamera)), Priority.Last));
                    else ReportNotHooked("RenderManager.UpdateCameraInfo", null);
                }
                catch (Exception e) { ReportNotHooked("RenderManager.UpdateCameraInfo", e); }

                // [revision 30] faster "inside the view" test: the two CameraInfo.Intersect methods get a quick answer at their start
                // (ViewTest.Transpiler, the game's code kept whole after it). The data are prepared after the camera is set: Priority.Last,
                // like PostfixCamera (with equal priority Harmony keeps the order of registration, so this one runs after it); a camera
                // changed later still is noticed by ViewTest.Check before each manager draws. The prefix switches the quick answer off while
                // the camera data change. No finalizer: if the game method throws, the quick answer stays off, which is the safe state.
                // [revision 39] Only if no other mod changes the code of those two methods (CheckViewTest)
                try
                {
                    ViewTest.Ready = null;
                    Type ci = typeof(RenderManager.CameraInfo);
                    BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    MethodInfo ib = ci.GetMethod("Intersect", bf, null, new Type[] { typeof(Bounds) }, null);
                    MethodInfo intersectSphere = ci.GetMethod("Intersect", bf, null, new Type[] { typeof(Vector3), typeof(float) }, null);
                    MethodInfo uc = typeof(RenderManager).GetMethod("UpdateCameraInfo", bf, null, Type.EmptyTypes, null);
                    intersectMethods = new MethodInfo[] { ib, intersectSphere };
                    if (ib == null || intersectSphere == null || uc == null) ViewTestState = "view test: off: game method not found";
                    else if (CheckViewTest())
                    {
                        HarmonyInstance.Value.Patch(ib, transpiler: HM(M(typeof(ViewTest), nameof(ViewTest.Transpiler)))); HookedCount++;
                        HarmonyInstance.Value.Patch(intersectSphere, transpiler: HM(M(typeof(ViewTest), nameof(ViewTest.Transpiler)))); HookedCount++;
                        Hook(uc, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixView)), Priority.First), HM(M(typeof(Occlusion), nameof(Occlusion.PostfixView)), Priority.Last));
                        ViewTestState = "view test ok";
                    }
                }
                catch (Exception e) { ViewTest.Allowed = false; ViewTest.Ready = null; ViewTestState = "view test: off: " + Msg(e); }

                // occlusion: roads, intersections, vehicles, parked cars, citizens, trees
                try
                {
                    MethodInfo ns = typeof(NetSegment).GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, null);
                    if (ns != null) HookWithFinalizer(ns, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixSegment))), HM(M(typeof(Occlusion), nameof(Occlusion.FinalizerSegment))));
                    else ReportNotHooked("NetSegment.RenderInstance", null);
                }
                catch (Exception e) { ReportNotHooked("NetSegment.RenderInstance", e); }
                // distant blocks (LOD models merged per 384 m and about 2 km squares)
                try
                {
                    MethodInfo rg = typeof(RenderGroup).GetMethod("RenderMesh", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (rg != null) HookWithFinalizer(rg, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixGroup))), HM(M(typeof(Occlusion), nameof(Occlusion.FinalizerShadowOnly))));
                    else ReportNotHooked("RenderGroup.RenderMesh", null);
                    MethodInfo mg = typeof(MegaRenderGroup).GetMethod("RenderMesh", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (mg != null) HookWithFinalizer(mg, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixMega))), HM(M(typeof(Occlusion), nameof(Occlusion.FinalizerShadowOnly))));
                    else ReportNotHooked("MegaRenderGroup.RenderMesh", null);
                }
                catch (Exception e) { ReportNotHooked("RenderMesh of the distant blocks", e); }
                // [revision 31] bounds of the large blocks remembered until the game rebuilds one of their squares
                Occlusion.ClearMega(false);
                try
                {
                    MethodInfo um = typeof(RenderGroup).GetMethod("UpdateMesh", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(RenderGroup.MeshLayer) }, null);
                    if (um != null) { Hook(um, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixUpdateMesh))), null); Occlusion.ClearMega(true); }
                    else ReportNotHooked("RenderGroup.UpdateMesh", null);
                }
                catch (Exception e) { ReportNotHooked("RenderGroup.UpdateMesh", e); }
                // draw time of the game managers (for the automatic timed pause)
                foreach (Type gt in new Type[] { typeof(BuildingManager), typeof(NetManager), typeof(PropManager), typeof(TreeManager), typeof(VehicleManager), typeof(CitizenManager) })
                {
                    try
                    {
                        MethodInfo er = gt.GetMethod("EndRenderingImpl", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                        if (er != null) HookWithFinalizer(er, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixManager)), Priority.First), HM(M(typeof(Occlusion), nameof(Occlusion.FinalizerManager))));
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
                        Hook(ug, null, HM(M(typeof(Occlusion), nameof(Occlusion.PostfixUpdateGroup))));
                        // the problem icons alone do not change shapes or occluders: they do not count as a change
                        foreach (MethodInfo nm in new MethodInfo[] {
                            typeof(BuildingManager).GetMethod("UpdateNotifications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
                            typeof(NetManager).GetMethod("UpdateSegmentNotifications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
                            typeof(NetManager).GetMethod("UpdateNodeNotifications", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) })
                            if (nm != null) { try { HookWithFinalizer(nm, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixNotifications))), HM(M(typeof(Occlusion), nameof(Occlusion.FinalizerNotifications)))); } catch (Exception ex) { ReportNotHooked(nm.Name, ex); } }
                        Hook(rr, null, HM(M(typeof(Occlusion), nameof(Occlusion.PostfixRenderGroup))));
                        areasHooked = true;
                        CheckAreas();
                    }
                }
                catch (Exception e) { areasHooked = false; Occlusion.AreasAllowed = false; Occlusion.AreasState = "whole areas: off, " + Msg(e); ReportNotHooked("whole areas", e); }
                // terrain modified (final heights just recomputed by the game)
                try
                {
                    MethodInfo tu = typeof(TerrainManager).GetMethod("Managers_AfterTerrainUpdate", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                    if (tu != null) Hook(tu, null, HM(M(typeof(Occlusion), nameof(Occlusion.PostfixTerrainModified))));
                    else ReportNotHooked("TerrainManager.Managers_AfterTerrainUpdate", null);
                }
                catch (Exception e) { ReportNotHooked("TerrainManager.Managers_AfterTerrainUpdate", e); }
                // terrain and water, in tiles
                try
                {
                    MethodInfo tp = typeof(TerrainPatch).GetMethod("RenderSubPatch", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (tp != null) HookWithFinalizer(tp, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixTerrain))), HM(M(typeof(Occlusion), nameof(Occlusion.FinalizerShadowOnly))));
                    else ReportNotHooked("TerrainPatch.RenderSubPatch", null);
                }
                catch (Exception e) { ReportNotHooked("TerrainPatch.RenderSubPatch", e); }
                // [revision 7] intersections, parked cars and vehicles: a finalizer removes the small-shadow ticket
                HookIfPossible(typeof(NetNode), "RenderInstance", new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort), typeof(int) }, nameof(Occlusion.PrefixNode), nameof(Occlusion.FinalizerObject));
                HookIfPossible(typeof(VehicleParked), "RenderInstance", new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort) }, nameof(Occlusion.PrefixParked), nameof(Occlusion.FinalizerObject));
                HookIfPossible(typeof(CitizenInstance), "RenderInstance", new Type[] { typeof(RenderManager.CameraInfo), typeof(ushort) }, nameof(Occlusion.PrefixCitizen));
                foreach (MethodInfo m in typeof(Vehicle).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    if (m.Name == "RenderInstance" && m.GetParameters().Length > 10) { try { HookWithFinalizer(m, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixVehicle))), HM(M(typeof(Occlusion), nameof(Occlusion.FinalizerObject)))); } catch (Exception e) { ReportNotHooked("Vehicle.RenderInstance", e); } }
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
                    if (withCamera && pos && sc) { try { HookWithFinalizer(m, HM(M(typeof(Occlusion), nameof(Occlusion.PrefixTree)), Priority.First), HM(M(typeof(Occlusion), nameof(Occlusion.FinalizerTree)))); } catch (Exception e) { ReportNotHooked("TreeInstance.RenderInstance", e); } }
                }

                // Procedural Objects
                try
                {
                    Assembly po = EnabledModAssembly("ProceduralObjects");
                    if (po == null) PoState = "PO not found"; else ApplyPo(po);
                }
                catch (Exception e) { PoState = "PO not hooked: " + Msg(e); }

                // Intersection Marking Tool
                try
                {
                    Assembly imt = EnabledModAssembly("IntersectionMarkingTool");
                    if (imt == null) ImtState = "IMT not found"; else ApplyImt(imt);
                }
                catch (Exception e) { ImtState = "IMT not hooked: " + Msg(e); }
            }
            catch (Exception e) { ErrorText = e.GetType().Name + ": " + Msg(e); }
        }



        static void HookIfPossible(Type t, string name, Type[] parameters, string prefix) { HookIfPossible(t, name, parameters, prefix, null); }

        static void HookIfPossible(Type t, string name, Type[] parameters, string prefix, string finalizer)
        {
            try
            {
                MethodInfo m = t.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, null, parameters, null);
                if (m != null && finalizer != null) HookWithFinalizer(m, HM(M(typeof(Occlusion), prefix)), HM(M(typeof(Occlusion), finalizer)));
                else if (m != null) Hook(m, HM(M(typeof(Occlusion), prefix)), null);
                else ReportNotHooked(t.Name + "." + name, null);
            }
            catch (Exception e) { ReportNotHooked(t.Name + "." + name, e); }
        }

        public static string PoState = "";

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void ApplyPo(Assembly po)
        {
            Type ro = po.GetType("ProceduralObjects.Classes.RenderOptions");
            MethodInfo canRenderSingle = ro != null ? ro.GetMethod("CanRenderSingle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static) : null;
            if (canRenderSingle == null) { PoState = "PO: method not found (different version?)"; return; }
            // [revision 23] the PO code is in a separate assembly (MoreFPS.PO), inside this dll as a resource, loaded
            // only here, i.e. only if PO is present. Before it was in this dll: without PO installed, whoever examined the mod's types
            // (the game, Harmony, ModTools, Skyve) found references to the missing ProceduralObjects.dll and could fail.
            Type pc = IntegrationType("MoreFPS.PO", "MoreFPS.PoCull");
            if (pc == null) { PoState = "PO: integration not loaded (" + IntegrationError + ")"; return; }
            Hook(canRenderSingle, null, HM(IntegrationMethod(pc, "Postfix", po)));
            PoState = "PO hooked";
            // [revision 9] large POs also act as occluders: the scan and the slow work are in PoCull
            // (only after a successful hook: the heartbeat saying "PO is drawing" comes from the Postfix)
            pc.GetMethod("Connect", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
        }

        // [revision 23] integration assembly (PO, IMT): already loaded (second city) or read from the resources of
        // this dll and loaded. What it refers to (this dll, the game, PO or IMT) is already in memory and is found by name by the game's
        // own AssemblyResolve handler (BuildConfig.CurrentDomain_AssemblyResolve, registered when the game starts): [revision 39]
        // this mod no longer has a handler of its own.
        public static string IntegrationError = "";
        static readonly Dictionary<string, Assembly> loadedIntegrations = new Dictionary<string, Assembly>();
        static Type IntegrationType(string assembly, string typeName)
        {
            IntegrationError = "";
            try
            {
                // [revision 39] only the one loaded by this dll, not one left in memory by an older copy of the mod
                Assembly found;
                if (!loadedIntegrations.TryGetValue(assembly, out found))
                {
                    using (Stream s = typeof(Patch).Assembly.GetManifestResourceStream(assembly + ".dll"))
                    {
                        if (s == null) { IntegrationError = "resource missing"; return null; }
                        byte[] b = new byte[s.Length];
                        int readCount = 0;
                        while (readCount < b.Length) { int n = s.Read(b, readCount, b.Length - readCount); if (n <= 0) break; readCount += n; }
                        found = Assembly.Load(b);
                        // after an update of the mod without leaving the game two copies of it are in memory: an integration tied
                        // to the other one would work on the wrong classes
                        if (!ReferenceEquals(CoreUsedBy(found.GetType(typeName)), typeof(Patch).Assembly)) { IntegrationError = "another copy of this mod is installed, or still in memory after an update: remove it or restart the game"; return null; }
                        loadedIntegrations[assembly] = found;
                    }
                }
                Type t = found.GetType(typeName);
                if (t == null) IntegrationError = "type missing";
                return t;
            }
            catch (Exception e) { IntegrationError = Msg(e); return null; }
        }

        static Assembly CoreUsedBy(Type t) { return t == null ? null : (Assembly)t.GetMethod("Core", BindingFlags.Public | BindingFlags.Static).Invoke(null, null); }

        // mod: the assembly of the other mod whose methods are about to be hooked. With two copies of it in memory (stable and test
        // version) the integration can be tied to the one that is not in use: its types are not those of the hooked method
        static MethodInfo IntegrationMethod(Type t, string name, Assembly mod)
        {
            MethodInfo find = t.GetMethod("FindMethod", BindingFlags.Public | BindingFlags.Static);
            MethodInfo m = find != null ? (MethodInfo)find.Invoke(null, new object[] { name }) : null;
            if (m == null) return null;
            foreach (ParameterInfo p in m.GetParameters())
            {
                Type type = p.ParameterType.IsByRef ? p.ParameterType.GetElementType() : p.ParameterType;
                if (type.Assembly.GetName().Name == mod.GetName().Name && !ReferenceEquals(type.Assembly, mod)) throw new InvalidOperationException("two copies of " + mod.GetName().Name + " are in memory");
            }
            return m;
        }

        // [revision 39] the mods this one works with are looked for among the ENABLED mods of the game, not among all the assemblies in
        // memory: the game also loads the dlls of the disabled ones, and an older copy can stay in memory after an update
        static Assembly EnabledModAssembly(string name)
        {
            foreach (ColossalFramework.Plugins.PluginManager.PluginInfo plugin in ColossalFramework.Plugins.PluginManager.instance.GetPluginsInfo())
            {
                try
                {
                    if (plugin == null || !plugin.isEnabled) continue;
                    foreach (Assembly a in plugin.GetAssemblies())
                        if (a != null && a.GetName().Name == name) return a;
                }
                catch (Exception e) { Loading.LogOnce("search of the mod " + name, e); }
            }
            return null;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void ApplyImt(Assembly imt)
        {
            List<string> results = new List<string>();
            // [revision 23] IMT code in a separate assembly (MoreFPS.IMT), as for PO
            Type ic = IntegrationType("MoreFPS.IMT", "MoreFPS.ImtCull");
            if (ic == null) { ImtState = "IMT: integration not loaded (" + IntegrationError + ")"; return; }
            Type dd = imt.GetType("IMT.Utilities.DecalData");
            MethodInfo render = dd != null ? dd.GetMethod("Render", BindingFlags.Public | BindingFlags.Instance) : null;
            if (render != null) { Hook(render, HM(IntegrationMethod(ic, "PrefixDecal", imt)), null); results.Add("markings"); }
            Type pd = imt.GetType("IMT.Utilities.MarkingPropData");
            MethodInfo ri = pd != null ? pd.GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null;
            if (ri != null) { HookWithFinalizer(ri, HM(IntegrationMethod(ic, "PrefixProp", imt), Priority.First), HM(IntegrationMethod(ic, "FinalizerProp", imt))); results.Add("prop/bollard"); }
            // [revision 7] trees placed with IMT: only the small-shadow rule (no culling, no occlusion)
            try
            {
                Type td = imt.GetType("IMT.Utilities.MarkingTreeData");
                MethodInfo rt = td != null ? td.GetMethod("RenderInstance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null;
                if (rt != null) { HookWithFinalizer(rt, HM(IntegrationMethod(ic, "PrefixTreeShadow", imt), Priority.First), HM(IntegrationMethod(ic, "FinalizerTreeShadow", imt))); results.Add("tree shadows"); }
            }
            catch (Exception e) { ReportNotHooked("tree shadows of Intersection Marking Tool", e); }
            ImtState = results.Count > 0 ? "IMT: " + string.Join(" + ", results.ToArray()) : "IMT: no method found (different version?)";
        }

        public static void Remove()
        {
            Occlusion.HookCameras(false);
            DoubleBuildings.Ready = false;   // [revision 29]
            Occlusion.ClearMega(false);   // [revision 31]
            areasHooked = false; Occlusion.AreasAllowed = false;
            ViewTest.Allowed = false; ViewTest.Ready = null;   // [revision 30] the original Intersect code from now on, also before the patches go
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
