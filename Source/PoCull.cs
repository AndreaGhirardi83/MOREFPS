// Part that depends on Procedural Objects: loaded only if PO is present.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using ProceduralObjects;
using ProceduralObjects.Classes;

namespace MoreFPS
{
    public static class PoCull
    {
        // the copy of the main dll this one is tied to (checked when it is loaded)
        public static Assembly Core() { return typeof(Patch).Assembly; }

        public static MethodInfo FindMethod(string name)
        {
            return typeof(PoCull).GetMethod(name, BindingFlags.Public | BindingFlags.Static);
        }

        // PO asks "can I draw this object?": if it is covered by the buildings we answer no
        public static void Postfix(ProceduralObject obj, ref bool __result)
        {
            // (IsOff: occlusion paused in this frame, no mesh reading for nothing)
            if (!__result || obj == null) return;
            // [revision 9] heartbeat: PO is drawing (by ITS rules, before we decide). Without a heartbeat in a
            // frame no PO acts as an occluder (PO off, city closing, no object within the draw radius).
            Occlusion.PoSeen++;
            // [revision 7] small shadows: they apply even with occlusion off or paused
            bool shadows = Occlusion.SmallShadowsActive && !Occlusion.FarShadow(obj.m_position.x, obj.m_position.y, obj.m_position.z);
            bool occ = Occlusion.Active && !Occlusion.IsOff();
            if (!occ && !shadows) return;
            try
            {
                Mesh mesh = obj.m_mesh;
                if (mesh == null) return;
                Bounds b = mesh.bounds;
                // [revision 11c] PO draws without m_scale (the scale of old saves is already in the vertices): a scale
                // below 1 would shrink the box under the drawn model. Never below 1 (conservative in both cases)
                float sc = obj.m_scale > 1f ? obj.m_scale : 1f;
                // exact oriented box of the model (position, 3D rotation, scale)
                if (occ && Occlusion.HideBox(Occlusion.CAT_PO, obj.m_position, obj.m_rotation, b.min * sc, b.max * sc, true, 0.1f, true, true)) { __result = false; return; }
                // PO draws right after, with Graphics.DrawMesh(mesh, position, rotation, ...)
                if (shadows) Occlusion.PreparePoShadow(mesh, obj.m_position, b.min, b.max, sc);
            }
            catch (Exception ex) { Loading.LogOnce("Procedural Objects", ex); }
        }

        // ================================================================== [revision 9] LARGE POs AS OCCLUDERS
        // How PO draws (ProceduralObjectsLogic.Update, verified on PO's code):
        //   for every object: _insideRenderView = distance from the camera (of the previous frame) within renderDistance x
        //   global multiplier (always true from 16001 m up); if it is inside, the layer is not hidden and
        //   RenderOptions.CanRenderSingle says yes (modules, day only / night only):
        //   Graphics.DrawMesh(m_mesh, m_position, m_rotation, m_material, 0, null, 0, null, shadows, true).
        //   So: no scale (m_scale does not enter the drawing: the scale of old saves is already in the vertices),
        //   only the first part of the model (submesh 0), no LOD.
        // A PO acts as an occluder only if:
        //   - it is large (second-longest side of the model >= Settings.PoMinSize, the shortest >= 20 cm);
        //   - it is opaque and always drawn: no ploppable asphalt, decals, inverted faces, day only / night only,
        //     modules (they can move it or not draw it), non-solid shaders, user-chosen texture with transparency;
        //   - it has been still for 20 frames, it is not selected or being edited;
        //   - its interior shape (computed on the shape threads) has at least one useful box.
        // In every frame it occludes only if PO is drawing it (_insideRenderView and layer read from the object: these are
        // PO's rules, not "we saw it being drawn": a PO that we hide stays an occluder, like a building).
        // A PO cannot hide itself: its boxes are INSIDE its model, and the test of who gets
        // hidden (Postfix above) uses the box of the whole model, whose closest point is always in front.
        //
        // COSTS. Scan (at every frame, before the buffer): only fields already in memory, no Unity calls;
        // it touches only the large POs under observation, never all of them. Work (from Update): at most half a millisecond per
        // frame while there is searching / model reading to do, then a few microseconds (one slow check in rotation).
        const byte STATE_GONE = 0, STATE_STILL = 1, STATE_SHAPE = 2, STATE_OCCLUDER = 3, STATE_NONE = 4;
        const int STILL_FOR = 20;          // frames without changes before (re)becoming an occluder
        const float MIN_THICKNESS = 0.2f;

        sealed class ScanEntry
        {
            public ProceduralObject o;
            public int index;               // last known slot in the PO list
            public byte state;
            public bool watched;            // in the list checked at every frame
            public bool unsure = true;       // content (model, material) possibly changed: at verification everything is reread
            public bool active;              // flag of the last frame
            public bool lost;
            public Vector3 pos; public Quaternion rot;       // last state seen (and that of the snapshot, if an occluder)
            public Mesh mesh; public Material mat; public Texture tex;
            public bool flip, modules; public int visibility;
            public int stillSince, beingEdited = -1, seenAt = -1;
            public Occlusion.PoShape shape;
            public ulong meshKey, signature;
            public bool ground, materialOk;
            public Vector3 bmn, bmx;
        }

        sealed class ByReference<T> : IEqualityComparer<T> where T : class
        {
            public bool Equals(T a, T b) { return ReferenceEquals(a, b); }
            public int GetHashCode(T a) { return RuntimeHelpers.GetHashCode(a); }
        }

        static ProceduralObjectsLogic logic;
        static List<ProceduralObject> list;
        static int gen = -1, counter, lastFrame = -1000;
        static float usedThreshold = -1f;
        static bool bulkBefore;
        static readonly Dictionary<ProceduralObject, ScanEntry> all = new Dictionary<ProceduralObject, ScanEntry>(new ByReference<ProceduralObject>());
        static readonly Dictionary<ProceduralObject, int> touched = new Dictionary<ProceduralObject, int>(new ByReference<ProceduralObject>());
        static readonly List<ScanEntry> watchList = new List<ScanEntry>();    // STATE_STILL, STATE_SHAPE, STATE_OCCLUDER: at every frame
        static readonly List<ScanEntry> candidates = new List<ScanEntry>();   // all large POs: slow check in rotation
        static ProceduralObject[] known = new ProceduralObject[0];
        static int cursor, slowCursor, toCheck;
        static bool dirty;
        // [revision 10] NEW occluders waiting to enter the snapshot. Removing an occluder must be immediate
        // (dirty); adding one can wait. Without this, after loading a city with thousands of large
        // POs the shapes arrive from the threads one per frame and the snapshot (hundreds of KB) was rebuilt
        // at every frame for tens of seconds: a lot of memory to throw away, i.e. garbage collector stutters.
        static bool newPending;
        static int lastRebuild;
        const int REBUILD_EVERY = 30;   // frames between two rebuilds for additions only (if there are many occluders)
        static ScanEntry[] entrySlot = new ScanEntry[0];
        // shapes per content (model + grounded or not): clones and objects with the same base model share it
        static readonly Dictionary<ulong, Occlusion.PoShape> shapes = new Dictionary<ulong, Occlusion.PoShape>();
        static readonly Dictionary<Mesh, ulong> baseKeys = new Dictionary<Mesh, ulong>(new ByReference<Mesh>());
        static readonly Dictionary<Texture, bool> alphaTex = new Dictionary<Texture, bool>(new ByReference<Texture>());
        static readonly List<Vector3> listV = new List<Vector3>();
        static readonly List<int> listT = new List<int>();
        static readonly List<ProceduralObject> tmpObjects = new List<ProceduralObject>();
        static readonly List<ScanEntry> tmpEntries = new List<ScanEntry>();

        public static void Connect()
        {
            Clear(true);
            Occlusion.PoState = "";
            Occlusion.PoScan = Scan;
            Occlusion.PoJob = RunJob;
            Occlusion.PoCleanup = Clean;
        }

        // [revision 10] city closed (back to the menu): the PO objects, their vertices and the
        // models of the city just closed are not kept in memory until the next loading
        static void Clean()
        {
            Clear(true);
            known = new ProceduralObject[0];
            listV.Clear(); listT.Clear(); tmpObjects.Clear(); tmpEntries.Clear();
            listV.TrimExcess(); listT.TrimExcess();
        }

        static void Clear(bool shapesToo)
        {
            all.Clear(); touched.Clear(); watchList.Clear(); candidates.Clear();
            known = new ProceduralObject[0]; cursor = 0; slowCursor = 0; toCheck = 0;
            entrySlot = new ScanEntry[0]; dirty = false; newPending = false; bulkBefore = false;
            logic = null; list = null;
            if (shapesToo) { shapes.Clear(); baseKeys.Clear(); alphaTex.Clear(); }
            Occlusion.PoTurnOff();
            Occlusion.PoCandidates = 0; Occlusion.PoWaiting = 0;
        }

        static bool AreEqual(Vector3 a, Vector3 b) { return a.x == b.x && a.y == b.y && a.z == b.z; }
        static bool AreEqual(Quaternion a, Quaternion b) { return a.x == b.x && a.y == b.y && a.z == b.z && a.w == b.w; }

        // ------------------------------------------------------------------ at every frame, before the buffer
        // Called after the Updates of the frame (PO has already decided what to draw and has already applied the user's
        // changes) and before the cores start: the buffer of this frame never contains an occluder that PO
        // has moved, modified, deleted or stopped drawing.
        public static void Scan()
        {
            ProceduralObjectsLogic lg = ProceduralObjectsLogic.instance;
            List<ProceduralObject> ls = (object)lg != null ? lg.proceduralObjects : null;
            bool isAlive = Occlusion.PoSeen > 0;
            Occlusion.PoSeen = 0;
            if (ls == null || !Settings.PoOccluders)
            {
                if (list != null || Occlusion.PoRegistered > 0) Clear(false);
                return;
            }
            if (!ReferenceEquals(lg, logic) || !ReferenceEquals(ls, list) || gen != Occlusion.PoGeneration || usedThreshold != Settings.PoMinSize)
            {
                Clear(gen != Occlusion.PoGeneration);
                logic = lg; list = ls; gen = Occlusion.PoGeneration; usedThreshold = Settings.PoMinSize;
            }
            counter++;
            int fr = Occlusion.RenderFrame();
            // scan skipped for more than 3 frames (mod or occlusion off): the changes made in the meantime were not
            // seen -> all large POs go back to verification (fast if nothing changed)
            if (fr - lastFrame > 3 && lastFrame != -1000) AllToCheck();
            lastFrame = fr;

            int n = ls.Count;
            // objects in the user's hands: the one being edited and the selected ones (there PO changes vertices, position...)
            bool bulk = false;
            ProceduralObject ed = lg.currentlyEditingObject;
            if ((object)ed != null) Touch(ed);
            List<ProceduralObject> selection = lg.pObjSelection;
            if (selection != null)
            {
                int ns = selection.Count;
                if (ns > 300) bulk = true;   // huge selection: all large POs as "being edited", without looking for them one by one
                else for (int i = 0; i < ns; i++) Touch(selection[i]);
            }
            // selection tools (distortion, projection, alignments, textures...): they work on their own list
            ProceduralObjects.SelectionMode.SelectionModeAction az = lg.selectionModeAction;
            List<ProceduralObject> selectionAz = az != null ? az.selection : null;
            if (selectionAz != null && !ReferenceEquals(selectionAz, selection))
            {
                int ns = selectionAz.Count;
                if (ns > 300) bulk = true;
                else for (int i = 0; i < ns; i++) Touch(selectionAz[i]);
            }
            // end of a huge selection: small ones may also have become large -> start over
            if (bulkBefore && !bulk) { Clear(false); logic = lg; list = ls; gen = Occlusion.PoGeneration; usedThreshold = Settings.PoMinSize; }
            bulkBefore = bulk;

            int lostCount = 0, wait = 0;
            for (int i = watchList.Count - 1; i >= 0; i--)
            {
                ScanEntry v = watchList[i];
                if (v.state == STATE_GONE || v.state == STATE_NONE)
                {
                    v.watched = false;
                    watchList[i] = watchList[watchList.Count - 1]; watchList.RemoveAt(watchList.Count - 1);
                    continue;
                }
                ProceduralObject o = v.o;
                int ix = v.index;
                if (ix < 0 || ix >= n || !ReferenceEquals(ls[ix], o))
                {
                    int tr = FindNearby(ls, n, ix, o);
                    if (tr >= 0) v.index = tr; else { v.lost = true; lostCount++; }
                }
                Vector3 p = o.m_position; Quaternion q = o.m_rotation;
                Mesh me = o.m_mesh; Material mt = o.m_material; Texture tx = o.customTexture;
                bool contents = !ReferenceEquals(me, v.mesh) || !ReferenceEquals(mt, v.mat) || !ReferenceEquals(tx, v.tex);
                bool inHand = bulk || v.beingEdited == counter;
                List<POModule> md = o.m_modules;
                bool modules = md != null && md.Count > 0;
                bool changed = contents || inHand || !AreEqual(p, v.pos) || !AreEqual(q, v.rot)
                    || o.flipFaces != v.flip || (int)o.m_visibility != v.visibility || modules != v.modules;
                if (changed)
                {
                    if (v.state == STATE_OCCLUDER) RemoveOccluder(v);   // (with the old position: the one in the buffers)
                    if (contents || inHand) v.unsure = true;
                    v.state = STATE_STILL; v.stillSince = counter;
                    v.pos = p; v.rot = q; v.mesh = me; v.mat = mt; v.tex = tx;
                    v.flip = o.flipFaces; v.visibility = (int)o.m_visibility; v.modules = modules;
                }
                else if (v.state == STATE_SHAPE && v.shape != null && v.shape.state == 1)
                {
                    // shape arrived from the threads: occluder, or nothing (no useful box)
                    // (it enters the snapshot at the next rebuild: see "newPending")
                    if (v.shape.sc != null || v.shape.tri != null) { v.state = STATE_OCCLUDER; newPending = true; }
                    else v.state = STATE_NONE;
                }
                if (v.state == STATE_STILL || v.state == STATE_SHAPE) wait++;
            }
            if (lostCount > 0) FindLost(ls, n, lostCount);
            // [revision 10] a removed occluder: immediately. Only new occluders: immediately if they are few (it costs nothing),
            // otherwise at most one rebuild every REBUILD_EVERY frames.
            if (dirty || (newPending && (watchList.Count <= 256 || counter - lastRebuild >= REBUILD_EVERY))) Rebuild();
            Occlusion.PoNewPending = newPending;   // [revision 17] occluders ready but not yet in the threads' list (for the A/B test)

            // flags of this frame: it occludes only what PO is drawing
            byte[] fl = Occlusion.PoFlag();
            ScanEntry[] pv = entrySlot;
            int np = Math.Min(pv.Length, fl.Length);
            for (int d = 0; d < np; d++)
            {
                ScanEntry v = pv[d];
                ProceduralObject o = v.o;
                bool activeNow = isAlive && o._insideRenderView;
                if (activeNow) { Layer ly = o.layer; if (ly != null && ly.m_isHidden) activeNow = false; }
                fl[d] = activeNow ? (byte)1 : (byte)0;
                // it stops occluding with a still camera (hidden layer, draw distance changed, PO off): the
                // objects remembered as hidden behind it must be checked again
                // ([revision 10] missing shape: it should not happen; when in doubt the whole screen is checked again
                // instead of breaking the scan, which would turn off the PO occluders for the whole game)
                if (!activeNow && v.active)
                {
                    if (v.shape != null) Occlusion.PoOccluderRemoved(v.pos.x, v.pos.y, v.pos.z, v.shape.radius + 1f);
                    else Occlusion.PoAllOccludersRemoved();
                }
                v.active = activeNow;
            }
            Occlusion.PoCandidates = candidates.Count;
            Occlusion.PoWaiting = wait;
            toCheck = wait;
        }

        static void Touch(ProceduralObject o)
        {
            if ((object)o == null) return;
            ScanEntry v;
            if (all.TryGetValue(o, out v))
            {
                if (v == null) { touched[o] = counter; return; }   // small: reclassified when the user lets go of it
                v.beingEdited = counter;
                if (v.state == STATE_NONE) Reevaluate(v);
            }
        }

        static int FindNearby(List<ProceduralObject> ls, int n, int ix, ProceduralObject o)
        {
            if (ix < 0) return -1;
            // an object deleted before this one shifts the index by one: it is searched around there
            for (int k = 1; k <= 16; k++) { int j = ix - k; if (j < 0) break; if (j < n && ReferenceEquals(ls[j], o)) return j; }
            for (int k = 1; k <= 4; k++) { int j = ix + k; if (j >= n) break; if (ReferenceEquals(ls[j], o)) return j; }
            return -1;
        }

        static int Find(List<ProceduralObject> ls, int n, ProceduralObject o)
        {
            for (int i = 0; i < n; i++) if (ReferenceEquals(ls[i], o)) return i;
            return -1;
        }

        // objects under observation not found in their slot: searched in the whole list; if not there, deleted
        static void FindLost(List<ProceduralObject> ls, int n, int lostCount)
        {
            if (lostCount > 8)
            {
                for (int i = 0; i < n; i++)
                {
                    ProceduralObject o = ls[i];
                    ScanEntry w;
                    if ((object)o != null && all.TryGetValue(o, out w) && w != null) { w.index = i; w.seenAt = counter; }
                }
            }
            for (int i = watchList.Count - 1; i >= 0; i--)
            {
                ScanEntry v = watchList[i];
                if (!v.lost) continue;
                v.lost = false;
                int j = lostCount > 8 ? (v.seenAt == counter ? v.index : -1) : Find(ls, n, v.o);
                if (j >= 0) v.index = j; else RemoveEntry(v);
            }
        }

        static void RemoveEntry(ScanEntry v)
        {
            if (v.state == STATE_OCCLUDER) RemoveOccluder(v);
            v.state = STATE_GONE;
            all.Remove(v.o);
        }

        // the occluder leaves the snapshot; what it covered must be checked again
        static void RemoveOccluder(ScanEntry v)
        {
            if (v.active && v.shape != null) Occlusion.PoOccluderRemoved(v.pos.x, v.pos.y, v.pos.z, v.shape.radius + 1f);
            v.active = false;
            dirty = true;
        }

        static void Reevaluate(ScanEntry v)
        {
            if (v.state == STATE_GONE) return;
            if (v.state == STATE_OCCLUDER) RemoveOccluder(v);
            v.state = STATE_STILL; v.stillSince = counter;
            if (!v.watched) { v.watched = true; watchList.Add(v); }
        }

        static void AllToCheck()
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                ScanEntry v = candidates[i];
                if (v.state == STATE_GONE) continue;
                Reevaluate(v);
                v.stillSince = counter - STILL_FOR;   // verifiable immediately (the verification checks again that it is still)
            }
        }

        static void Rebuild()
        {
            dirty = false; newPending = false; lastRebuild = counter;
            tmpEntries.Clear();
            for (int i = 0; i < watchList.Count; i++) if (watchList[i].state == STATE_OCCLUDER) tmpEntries.Add(watchList[i]);
            int k = tmpEntries.Count;
            Occlusion.PoOccluder[] el = new Occlusion.PoOccluder[k];
            for (int i = 0; i < k; i++)
            {
                ScanEntry v = tmpEntries[i];
                Quaternion r = v.rot;
                // same formula as Unity (Quaternion * Vector3), as in Occlusion.HideBox
                float qx2 = r.x * 2f, qy2 = r.y * 2f, qz2 = r.z * 2f;
                float xx = r.x * qx2, yy = r.y * qy2, zz = r.z * qz2;
                float xy = r.x * qy2, xz = r.x * qz2, yz = r.y * qz2;
                float wx = r.w * qx2, wy = r.w * qy2, wz = r.w * qz2;
                el[i].px = v.pos.x; el[i].py = v.pos.y; el[i].pz = v.pos.z;
                el[i].m00 = 1f - (yy + zz); el[i].m01 = xy - wz; el[i].m02 = xz + wy;
                el[i].m10 = xy + wz; el[i].m11 = 1f - (xx + zz); el[i].m12 = yz - wx;
                el[i].m20 = xz - wy; el[i].m21 = yz + wx; el[i].m22 = 1f - (xx + yy);
                el[i].bnx = v.bmn.x; el[i].bny = v.bmn.y; el[i].bnz = v.bmn.z; el[i].bxx = v.bmx.x; el[i].bxy = v.bmx.y; el[i].bxz = v.bmx.z;
                el[i].radius = v.shape.radius; el[i].size = v.shape.size; el[i].sc = v.shape.sc; el[i].tri = v.shape.tri;
                el[i].ground = v.ground;   // [revision 10] shape computed with the terrain below: not valid with the camera underground
            }
            int[] order = Occlusion.PoPublish(el, k);
            ScanEntry[] pv = new ScanEntry[order.Length];
            for (int d = 0; d < order.Length; d++) { ScanEntry v = tmpEntries[order[d]]; pv[d] = v; }
            entrySlot = pv;
            tmpEntries.Clear();
        }

        // ------------------------------------------------------------------ slow work (from Update)
        public static void RunJob()
        {
            List<ProceduralObject> ls = list;
            if (ls == null || !Settings.PoOccluders) return;
            long limit = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2000;   // half a millisecond per frame
            int n = ls.Count;

            // 1) large POs still for long enough: verification (models are read here) and shape request
            if (toCheck > 0)
            {
                for (int i = watchList.Count - 1; i >= 0; i--)
                {
                    ScanEntry v = watchList[i];
                    if (v.state != STATE_STILL || counter - v.stillSince < STILL_FOR) continue;
                    try { Verify(v); }
                    catch (Exception ex) { Loading.LogOnce("Procedural Object, check", ex); v.state = STATE_NONE; v.shape = null; }
                    if (Stopwatch.GetTimestamp() > limit) return;
                }
            }

            // 2) search for new POs: reference comparison (a few thousand per frame); only objects never
            //    seen cost a reading of the model bounds
            if (known.Length < n) Array.Resize(ref known, n + 256);
            int steps = Math.Min(n, 1024);
            for (int s = 0; s < steps; s++)
            {
                if (cursor >= n) cursor = 0;
                int i = cursor++;
                ProceduralObject o = ls[i];
                if (ReferenceEquals(o, known[i])) continue;
                known[i] = o;
                if ((object)o == null) continue;
                ScanEntry v;
                if (all.TryGetValue(o, out v)) { if (v != null) v.index = i; continue; }
                Classify(o, i);
                if (Stopwatch.GetTimestamp() > limit) return;
            }

            // 3) small ones the user had in hand: reclassified when released
            if (touched.Count > 0)
            {
                tmpObjects.Clear();
                foreach (KeyValuePair<ProceduralObject, int> kv in touched) if (counter - kv.Value >= STILL_FOR) tmpObjects.Add(kv.Key);
                for (int i = 0; i < tmpObjects.Count; i++)
                {
                    ProceduralObject o = tmpObjects[i];
                    touched.Remove(o);
                    ScanEntry v;
                    // (slot in the list unknown: -1. If it is large, the scan looks for it; if in the meantime it has
                    // been deleted, the scan does not find it and removes it)
                    if (all.TryGetValue(o, out v) && v == null) { all.Remove(o); Classify(o, -1); }
                    if (Stopwatch.GetTimestamp() > limit) break;   // the others stay in "touched" for the next frame
                }
                tmpObjects.Clear();
                if (Stopwatch.GetTimestamp() > limit) return;
            }

            // 4) safety net: one large PO per frame checked thoroughly (changes arrived by paths that
            //    the scan does not see: tools that change non-selected objects, terrain dug underneath...)
            if (candidates.Count > 0)
            {
                if (slowCursor >= candidates.Count) slowCursor = 0;
                ScanEntry v = candidates[slowCursor];
                if (v.state == STATE_GONE) { candidates[slowCursor] = candidates[candidates.Count - 1]; candidates.RemoveAt(candidates.Count - 1); }
                else
                {
                    slowCursor++;
                    if (v.state == STATE_OCCLUDER || v.state == STATE_NONE)
                    {
                        try { CheckEntry(v, ls, n); }
                        catch (Exception ex) { Loading.LogOnce("Procedural Object, slow check", ex); v.unsure = true; Reevaluate(v); }
                    }
                }
            }

            // the table of all POs must not grow with deleted objects
            if (all.Count > n + 4096)
            {
                tmpObjects.Clear();
                Dictionary<ProceduralObject, bool> alive = new Dictionary<ProceduralObject, bool>(new ByReference<ProceduralObject>());
                for (int i = 0; i < n; i++) if ((object)ls[i] != null) alive[ls[i]] = true;
                foreach (KeyValuePair<ProceduralObject, ScanEntry> kv in all) if (!alive.ContainsKey(kv.Key)) tmpObjects.Add(kv.Key);
                for (int i = 0; i < tmpObjects.Count; i++)
                {
                    ScanEntry v;
                    if (all.TryGetValue(tmpObjects[i], out v) && v != null) RemoveEntry(v); else all.Remove(tmpObjects[i]);
                }
                tmpObjects.Clear();
            }
        }

        // second-longest side >= threshold and shortest side >= 20 cm
        static bool IsLarge(Vector3 sz)
        {
            float a = Mathf.Abs(sz.x), b = Mathf.Abs(sz.y), c = Mathf.Abs(sz.z), t;
            if (a < b) { t = a; a = b; b = t; }
            if (b < c) { t = b; b = c; c = t; }
            if (a < b) { t = a; a = b; b = t; }
            return b >= usedThreshold && c >= MIN_THICKNESS && a < 4000f;
        }

        // [revision 20] Ploppable Asphalt (asphalt, pavement, gravel, grass): flat surfaces, thickness does not matter
        // (z multiplied by 2.2173: if PO has not yet set the correct bounds, those of the raw model are
        // shorter in z; better one more candidate than a real asphalt discarded forever)
        static bool IsLargeFlat(Vector3 sz)
        {
            float a = Mathf.Abs(sz.x), b = Mathf.Abs(sz.y), c = Mathf.Abs(sz.z) * -Occlusion.PLOPPABLE_ASPHALT_Z, t;
            if (a < b) { t = a; a = b; b = t; }
            if (b < c) { t = b; b = c; c = t; }
            if (a < b) { t = a; a = b; b = t; }
            return b >= usedThreshold && a < 4000f;
        }

        static void Classify(ProceduralObject o, int index)
        {
            ScanEntry v = null;
            try
            {
                Mesh me = o.m_mesh;
                if (me != null && (o.isPloppableAsphalt ? IsLargeFlat(me.bounds.size) : IsLarge(me.bounds.size)))
                    v = new ScanEntry { o = o, index = index, state = STATE_STILL, stillSince = counter, pos = o.m_position, rot = o.m_rotation, mesh = me, mat = o.m_material, tex = o.customTexture };
            }
            catch (Exception) { v = null; }
            all[o] = v;
            if (v == null) return;
            candidates.Add(v);
            v.watched = true; watchList.Add(v);
            toCheck++;
        }

        static ulong Mix(ulong h, int x) { unchecked { return (h ^ (uint)x) * 1099511628211UL; } }

        // quick hash of the model from the vertices PO keeps in memory (no Unity calls)
        static ulong Signature(ProceduralObject o)
        {
            Vertex[] vs = o.vertices;
            if (vs == null) return 1UL;
            int n = vs.Length, step = n <= 4096 ? 1 : (n + 4095) / 4096;
            ulong h = Mix(1469598103934665603UL, n);
            for (int i = 0; i < n; i += step)
            {
                Vertex x = vs[i];
                if ((object)x == null) { h = Mix(h, -7); continue; }
                Vector3 p = x.Position;
                h = Mix(h, (int)(p.x * 1000f)); h = Mix(h, (int)(p.y * 1000f)); h = Mix(h, (int)(p.z * 1000f));
            }
            return h;
        }

        // under the whole lower edge of the model there is terrain (within 30 cm): it cannot be looked at from below
        static bool IsGrounded(Vector3 p, Quaternion q, Vector3 mn, Vector3 mx)
        {
            TerrainManager tm = TerrainManager.instance;
            int nx = Mathf.Clamp((int)Mathf.Ceil((mx.x - mn.x) / 16f) + 1, 3, 8), nz = Mathf.Clamp((int)Mathf.Ceil((mx.z - mn.z) / 16f) + 1, 3, 8);
            for (int j = 0; j < nz; j++)
                for (int i = 0; i < nx; i++)
                {
                    Vector3 w = p + q * new Vector3(mn.x + (mx.x - mn.x) * i / (nx - 1), mn.y, mn.z + (mx.z - mn.z) * j / (nz - 1));
                    if (w.y > tm.SampleDetailHeight(w) + 0.3f) return false;
                }
            return true;
        }

        static readonly string[] SHADER_NO = { "Fence", "Decal", "Invisible", "Transparent", "Blend", "Glass", "Marker", "Water", "Rotor", "Flag", "Tree", "Wind", "Text", "Overlay", "Float", "Anim" };

        // [revision 20] Ploppable Asphalt: road shaders (solid), not those of buildings and props. Transparent
        // shaders and custom textures with transparent areas are excluded anyway.
        static bool IsFlatMaterial(ProceduralObject o)
        {
            Material mt = o.m_material;
            string name = (o.basePrefabName ?? "?") + " #" + o.id;
            if (mt == null || mt.shader == null) { Occlusion.LogFlatExcluded(name, "no material"); return false; }
            string sn = mt.shader.name ?? "";
            if (Occlusion.MaterialDoesNotCover(mt) || Occlusion.IsNeverOccluder(o.basePrefabName)) { Occlusion.LogFlatExcluded(name, "excluded shader or never_occluders.txt: " + sn); return false; }
            // the model correction (z times -2.2173) applies only with the road (Net) shader that Ploppable Asphalt
            // gives these objects; with another shader the model is drawn as it is and the shape would be wrong
            if (sn.IndexOf("Net", StringComparison.OrdinalIgnoreCase) < 0) { Occlusion.LogFlatExcluded(name, "not a road shader: " + sn); return false; }
            for (int i = 0; i < SHADER_NO.Length; i++)
                if (sn.IndexOf(SHADER_NO[i], StringComparison.OrdinalIgnoreCase) >= 0) { Occlusion.LogFlatExcluded(name, "shader " + sn); return false; }
            Texture tx = o.customTexture;
            if ((object)tx != null && HasAlpha(tx)) { Occlusion.LogFlatExcluded(name, "custom texture with transparency"); return false; }
            return true;
        }

        static bool IsOpaqueMaterial(ProceduralObject o)
        {
            Material mt = o.m_material;
            if (mt == null || mt.shader == null) return false;
            if (Occlusion.MaterialDoesNotCover(mt)) return false;
            if (Occlusion.IsNeverOccluder(o.basePrefabName)) return false;   // [revision 19] user list
            string sn = mt.shader.name ?? "";
            // only the solid shaders of buildings and props; everything else (decals, fences, water, flags...) does not occlude
            if (sn.IndexOf("Building", StringComparison.OrdinalIgnoreCase) < 0 && sn.IndexOf("Prop", StringComparison.OrdinalIgnoreCase) < 0) return false;
            for (int i = 0; i < SHADER_NO.Length; i++) if (sn.IndexOf(SHADER_NO[i], StringComparison.OrdinalIgnoreCase) >= 0) return false;
            Texture tx = o.customTexture;
            if ((object)tx != null && HasAlpha(tx)) return false;
            return true;
        }

        // user-chosen texture with transparent areas (PNG with alpha channel): if the shader cuts them out, you can see
        // through the object. Since it is impossible to know here what the shader does, such an object does not occlude.
        static bool HasAlpha(Texture tx)
        {
            bool r;
            if (alphaTex.TryGetValue(tx, out r)) return r;
            r = false;
            try
            {
                Texture2D t2 = tx as Texture2D;
                if ((object)t2 != null)
                {
                    TextureFormat tf = t2.format;
                    if (tf == TextureFormat.ARGB32 || tf == TextureFormat.RGBA32 || tf == TextureFormat.BGRA32 || tf == TextureFormat.DXT5
                        || tf == TextureFormat.ARGB4444 || tf == TextureFormat.RGBA4444 || tf == TextureFormat.Alpha8)
                    {
                        int mip = Math.Min(t2.mipmapCount - 1, 3);
                        if (mip < 0) mip = 0;
                        int w = Math.Max(1, t2.width >> mip), h = Math.Max(1, t2.height >> mip);
                        if ((long)w * h > 300000) r = true;   // huge and without mipmaps: not read, for caution it does not occlude
                        else
                        {
                            Color32[] px = t2.GetPixels32(mip);
                            int tr = 0;
                            for (int i = 0; i < px.Length; i++) if (px[i].a < 250) tr++;
                            r = tr * 200 > px.Length;   // more than 0.5% of the points
                        }
                    }
                }
            }
            catch (Exception) { r = false; }   // not readable: like the textures of stock models (unknown, the shader decides)
            alphaTex[tx] = r;
            return r;
        }

        static void SetNotOccluder(ScanEntry v) { v.state = STATE_NONE; v.shape = null; }

        // main thread: the PO has been still for STILL_FOR frames. It is decided whether it can occlude and with which shape.
        static void Verify(ScanEntry v)
        {
            ProceduralObject o = v.o;
            Mesh me = o.m_mesh; Material mt = o.m_material; Texture tx = o.customTexture;
            Vector3 p = o.m_position; Quaternion q = o.m_rotation;
            // changed between the last scan and now: it is not still, try again later
            if (!ReferenceEquals(me, v.mesh) || !ReferenceEquals(mt, v.mat) || !ReferenceEquals(tx, v.tex) || !AreEqual(p, v.pos) || !AreEqual(q, v.rot))
            {
                v.unsure = true; v.stillSince = counter;
                v.pos = p; v.rot = q; v.mesh = me; v.mat = mt; v.tex = tx;
                return;
            }
            List<POModule> md = o.m_modules;
            v.flip = o.flipFaces; v.visibility = (int)o.m_visibility; v.modules = md != null && md.Count > 0;
            if (me == null) { v.unsure = true; SetNotOccluder(v); return; }
            Bounds b = me.bounds;
            Vector3 bmn = b.min, bmx = b.max;
            bool pa = o.isPloppableAsphalt;   // [revision 20]
            if (pa ? !IsLargeFlat(bmx - bmn) : !IsLarge(bmx - bmn))
            {
                // no longer large (shrunk): back among the small ones
                RemoveEntry(v);
                all[o] = null;
                return;
            }
            float qn = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            PropInfo bp = o._baseProp;
            ulong signature = Signature(o);
            if (v.flip || v.visibility != (int)ProceduralObjectVisibility.Always || v.modules
                || (!pa && (object)bp != null && bp.m_isDecal) || !(qn > 0.998f && qn < 1.002f) || !me.isReadable)
            { v.bmn = bmn; v.bmx = bmx; v.signature = signature; v.unsure = true; SetNotOccluder(v); return; }
            bool same = !v.unsure && v.meshKey != 0 && signature == v.signature && AreEqual(bmn, v.bmn) && AreEqual(bmx, v.bmx);
            if (!same) { v.materialOk = pa ? IsFlatMaterial(o) : IsOpaqueMaterial(o); v.meshKey = 0; }
            v.signature = signature; v.bmn = bmn; v.bmx = bmx;
            v.unsure = false;
            if (!v.materialOk) { if (v.meshKey == 0) v.meshKey = 1; SetNotOccluder(v); return; }   // (1 = content never read)
            bool grounded = !pa && IsGrounded(p, q, bmn, bmx);
            bool readValue = false;
            if (v.meshKey <= 1)
            {
                // model content: unmodified POs use the model of the starting prop / building, the same for
                // all (read only once); the others have their own model
                BuildingInfo bb = o._baseBuilding;
                bool baseSet = ((object)bp != null && ReferenceEquals(bp.m_mesh, me)) || ((object)bb != null && ReferenceEquals(bb.m_mesh, me));
                ulong ch;
                if (!baseSet || !baseKeys.TryGetValue(me, out ch))
                {
                    Read(me);
                    readValue = true;
                    ch = Mix(1469598103934665603UL, listV.Count);
                    for (int i = 0; i < listV.Count; i++)
                    {
                        Vector3 x = listV[i];
                        ch = Mix(ch, (int)(x.x * 1000f)); ch = Mix(ch, (int)(x.y * 1000f)); ch = Mix(ch, (int)(x.z * 1000f));
                    }
                    ch = Mix(ch, listT.Count);
                    for (int i = 0; i < listT.Count; i++) ch = Mix(ch, listT[i]);
                    if (ch <= 1) ch = 2;
                    if (baseSet) baseKeys[me] = ch;
                }
                v.meshKey = ch;
            }
            v.ground = grounded;
            Occlusion.PoShape f;
            if (pa)
            {
                // [revision 20] flat surface: its real faces, no box analysis
                ulong keyP = Mix(v.meshKey, 4242);
                if (!shapes.TryGetValue(keyP, out f))
                {
                    if (!readValue) Read(me);
                    f = Occlusion.FlatShape(listV, listT, (o.basePrefabName ?? "?") + " #" + o.id);
                    shapes[keyP] = f;
                }
                listV.Clear(); listT.Clear();
                v.shape = f;
                v.state = STATE_SHAPE;
                return;
            }
            // [revision 19] POs made from a BUILDING: openings closed up to 2 m as for buildings (the Italian Flats and
            // similar, with balconies and arches between 0.5 and 2 m, gave no occluder anymore as POs)
            bool fromBuilding = (object)o._baseBuilding != null || o.baseInfoType == "BUILDING";
            ulong key = Mix(Mix(v.meshKey, grounded ? 77 : 33), fromBuilding ? 5 : 3);
            if (!shapes.TryGetValue(key, out f))
            {
                if (!readValue) Read(me);
                Vector3[] vv = listV.ToArray();
                int[] tt = listT.ToArray();
                // real bounds of the vertices read (those declared by the model can be wider)
                Vector3 mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), mx = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                for (int i = 0; i < vv.Length; i++) { mn = Vector3.Min(mn, vv[i]); mx = Vector3.Max(mx, vv[i]); }
                string name = (o.basePrefabName ?? "?") + " #" + o.id;
                f = Occlusion.PoRequestShape(vv, tt, mn, mx, grounded, name, fromBuilding);
                shapes[key] = f;
            }
            listV.Clear(); listT.Clear();
            v.shape = f;
            v.state = STATE_SHAPE;
        }

        static void Read(Mesh me)
        {
            listV.Clear(); listT.Clear();
            me.GetVertices(listV);
            if (me.subMeshCount > 0) me.GetTriangles(listT, 0);   // PO draws only the first part of the model
        }

        // slow check of a large PO already decided (occluder or not): if something does not add up, the verification is redone
        static void CheckEntry(ScanEntry v, List<ProceduralObject> ls, int n)
        {
            ProceduralObject o = v.o;
            if (v.index < 0 || v.index >= n || !ReferenceEquals(ls[v.index], o))
            {
                int j = Find(ls, n, o);
                if (j < 0) { RemoveEntry(v); return; }
                v.index = j;
            }
            Mesh me = o.m_mesh;
            List<POModule> md = o.m_modules;
            bool different = !ReferenceEquals(me, v.mesh) || !ReferenceEquals(o.m_material, v.mat) || !ReferenceEquals(o.customTexture, v.tex)
                || o.flipFaces != v.flip || (int)o.m_visibility != v.visibility || (md != null && md.Count > 0) != v.modules;
            if (!different && me != null)
            {
                if (Signature(o) != v.signature) different = true;
                else
                {
                    Bounds b = me.bounds;
                    if (!AreEqual(b.min, v.bmn) || !AreEqual(b.max, v.bmx)) different = true;
                    // terrain dug under an object that counted as grounded (or filled under one that was not)
                    else if (v.shape != null && !o.isPloppableAsphalt && IsGrounded(o.m_position, o.m_rotation, v.bmn, v.bmx) != v.ground) different = true;
                }
            }
            if (different) { v.unsure = true; Reevaluate(v); v.pos = o.m_position; v.rot = o.m_rotation; v.mesh = me; v.mat = o.m_material; v.tex = o.customTexture; }
        }
    }
}
