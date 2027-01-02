// Software occlusion culling for CS1 - version 6.
//
// HOW IT WORKS
// 1) As soon as the game sets the camera of the frame (RenderManager.UpdateCameraInfo) the calculation starts on the cores:
//    each core collects part of the nearby buildings and of the terrain cells and draws them into a low-resolution depth
//    buffer; then the buffers are merged and a depth pyramid is built.
// 2) The main thread, when the game asks to draw the first object, waits for the end of the calculation only if needed.
//    The buffer is therefore computed with the EXACT camera of the frame: it works even while the camera moves.
// 3) For every object its volume is projected (with props, street lights, shadow and night lights) and it is checked whether it is entirely
//    behind the occluders. If so, it is not drawn (or only its shadow is drawn).
//    [revision 29c] The shadow goes down along the light to the real terrain (embankments, river banks, steep slopes), not only
//    to the bottom of the object: see ShadowBase.cs and GroundBase.
//
// OCCLUDERS
// - Buildings: boxes derived from the real shape of the model (interior voxels by visibility, see OccCore.cs), computed
//   once per building type on a separate thread. Courtyards, stadiums, canopies, pylons stay "empty".
//   Beyond the LOD distance the intersection between model and LOD is used. Unreadable model: box reduced with the sliders.
// - Terrain: 64 m cells at the minimum height minus 1 m; cells with buildings that cut the terrain are excluded; under networks
//   that cut it the 64 m cell (and the 256 m blocks made from it) goes below their lowest point, as in revision 25, while
//   the 16 m sub-cells go down only where a network really passes [revision 26, kept since revision 28: never lower
//   than with the rule of revision 25].
// - [revision 9] Large Procedural Objects: interior boxes derived from the model of EACH object (same visibility method
//   as buildings), rotated like the object. The part that knows PO is in PoCull.cs; here there is only the
//   generic part (snapshot for the cores, shapes, changes). See "PROCEDURAL OBJECTS AS OCCLUDERS" further down.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using UnityEngine;

namespace MoreFPS
{
    public static class Occlusion
    {
        public const int CAT_PROP = 0, CAT_DECAL = 1, CAT_IMT = 2, CAT_ROADS = 3, CAT_NODES = 4, CAT_BUILDINGS = 5,
            CAT_CITIZENS = 6, CAT_VEHICLES = 7, CAT_PARKED = 8, CAT_TREES_S = 9, CAT_TREES_M = 10, CAT_TREES_L = 11, CAT_PO = 12, CAT_TERRAIN = 13, CAT_BLOCKS = 14, CAT_AREAS = 15;
        public const int CATEGORY_COUNT = 16;
        public static readonly string[] NAMES = { "props", "decals", "IMT", "roads", "intersections", "buildings", "citizens", "vehicles", "parked vehicles", "small trees", "medium trees", "large trees", "Procedural Objects", "terrain and water", "distant blocks", "whole areas" };
        public static readonly string[] KEYS = { "props", "decals", "imt", "roads", "intersections", "buildings", "citizens", "vehicles", "parked", "trees_small", "trees_medium", "trees_large", "po", "terrain", "blocks", "areas" };

        static readonly int[] RES_W = { 256, 384, 512 };
        static readonly int[] RES_H = { 144, 216, 288 };
        public static int W = 256, H = 144;

        const float RADIUS = 1200f;          // buildings: all of them as occluders up to here
        const float MAX_RADIUS = 19000f;     // beyond RADIUS, up to the whole map: only those large enough on screen
                                             // (the game draws buildings up to 20 km: beyond that they must not occlude)
        const float PIXEL_MIN_FAR = 2f;  // minimum size (calculation pixels) of a distant building to count
        const float TERRAIN_RADIUS = 3000f;
        public const float LIGHT = 30f;       // at night: range of the lights (street lights, headlights, building lights)
        public const float EFFECTS = 40f;    // effects that are not lights (smoke, fountains...): always
        const float SHADOW_MAX = 250f;        // maximum length considered for a shadow
        const int MAX_WAIT_MS = 40;

        public static volatile bool Active;

        // ------------------------------------------------------------------ buffer
        static float[][] pyramidRead, pyramidWrite;           // pyramids: reading (main thread) / writing (cores)
        static float[][] minPyramidRead, minPyramidWrite;     // minimum pyramids (to say "visible" right away)
        static int[] levelWidth, levelHeight;
        static float[][] privateBuffers;              // a complete buffer per core (phase 1)
        // [revision 27] overlay by occluder type (Ctrl+Shift+Alt+L), only while it is on: each core keeps a copy of its buffer
        // after the buildings and one after the Procedural Objects; the merge says, pixel by pixel, which of the three
        // (terrain, building, PO) is the closest. typeRead/typeWrite: 0 empty, 1 terrain, 2 building, 3 PO (reading / writing, as the pyramids)
        static float[][] privateBuildings, privateObjects, jobPrivateBuildings, jobPrivateObjects;
        static byte[] typeRead, typeWrite;
        static bool typesReadValid, typesWriteValid, jobTypes;
        static LocalRaster[] locals;
        static float[] viewProjRead = new float[16], viewProjWrite = new float[16];
        static float projXRead, projYRead, projXWrite, projYWrite;
        static float nearRead, nearWrite, lastViewNear;   // [revision 22] near plane of the occluders (OccCore.nearOcc) of the buffer being read / being computed / of the view
        static Vector3 camPosRead, camPosWrite, forwardRead, forwardWrite;
        static bool readValid;
        static int readFrame = -1;          // frame for which the reading is EXACT

        // ------------------------------------------------------------------ work of the cores
        public static int CoreCount;
        static Thread[] threads;
        static AutoResetEvent[] signals, signals2;
        static ManualResetEvent done = new ManualResetEvent(false);
        static volatile bool jobFinished, running;
        static volatile int generation;
        static int phase1, phase2;
        static int buildingRow, terrainRow, terrainRow4, poRow;
        static float jobFocal;   // calculation pixels per meter at 1 m distance (vertical axis)
        // [revision 22] radius around the camera that contains the part of the view cut by the near plane
        // (depth up to the near plane, inside the screen). An occluder made of INTERIOR boxes whose real model
        // reaches in here does not occlude: the game does not draw the cut wall, you see inside (and through) the building,
        // while the interior box, farther than the plane, would still occlude.
        static float jobNearRadius = 1.5f;
        static int jobFrame = -1;
        static bool jobExact;              // false = started from Update (fallback): camera not final
        static long jobStart, ticksRaster, ticksWait;
        static int rastersDone;
        static int[] coreBoxes, corePolygons, poCore;
        public static int Occluders, Polygons;
        // [revision 5] calculation times per phase (CPU ticks summed over all cores, except where stated), for the log
        static long rasterClearTicks, rasterBuildingsTicks, rasterTerrainTicks, rasterMergeTicks, rasterPyramidTicks, rasterWakeTicks, rasterPhase1Ticks, rasterPoTicks;
        static long rasterWakeMaxTicks;
        // the 5 planes of the calculation view pyramid (a, b, c, d, length of (a,b,c)): inside if a*x+b*y+c*z+d >= 0
        static readonly float[] jobPlanes = new float[25];

        static void ViewPlanes()
        {
            float[] m = viewProjWrite, P = jobPlanes;
            for (int p = 0; p < 5; p++)
            {
                float a, b, c, d;
                switch (p)
                {
                    case 0: a = m[12]; b = m[13]; c = m[14]; d = m[15] - OccCore.NEAR; break;                       // w >= NEAR
                    case 1: a = m[12] - m[0]; b = m[13] - m[1]; c = m[14] - m[2]; d = m[15] - m[3]; break;          // x <= w
                    case 2: a = m[12] + m[0]; b = m[13] + m[1]; c = m[14] + m[2]; d = m[15] + m[3]; break;          // x >= -w
                    case 3: a = m[12] - m[4]; b = m[13] - m[5]; c = m[14] - m[6]; d = m[15] - m[7]; break;          // y <= w
                    default: a = m[12] + m[4]; b = m[13] + m[5]; c = m[14] + m[6]; d = m[15] + m[7]; break;         // y >= -w
                }
                int k = p * 5;
                P[k] = a; P[k + 1] = b; P[k + 2] = c; P[k + 3] = d; P[k + 4] = (float)Math.Sqrt(a * a + b * b + c * c);
            }
        }

        static float MaxNorm2(float[] sc, float r2)
        {
            if (sc == null) return r2;
            for (int s = 0; s + 5 < sc.Length; s += 6)
            {
                float x = Math.Max(Math.Abs(sc[s]), Math.Abs(sc[s + 3])), y = Math.Max(Math.Abs(sc[s + 1]), Math.Abs(sc[s + 4])), z = Math.Max(Math.Abs(sc[s + 2]), Math.Abs(sc[s + 5]));
                float q = x * x + y * y + z * z;
                if (q > r2) r2 = q;
            }
            return r2;
        }

        // radius of the sphere, centered on the building position, that contains all its boxes in every rotation
        // around the vertical (the boxes of a type no longer change after publication in infoOcc)
        static float BoxesRadius(OccInfo oi)
        {
            float r2 = MaxNorm2(oi.nearBoxes, 0f);
            r2 = MaxNorm2(oi.farBoxes, r2);
            if (oi.fallback)
            {
                float x = Math.Max(Math.Abs(oi.mnx), Math.Abs(oi.mxx)), y = Math.Max(Math.Abs(oi.mny), Math.Abs(oi.mxy)), z = Math.Max(Math.Abs(oi.mnz), Math.Abs(oi.mxz));
                float q = x * x + y * y + z * z;
                if (q > r2) r2 = q;
            }
            float r = (float)Math.Sqrt(r2) + 0.01f;
            return float.IsNaN(r) || float.IsInfinity(r) ? float.MaxValue : r;
        }

        // work parameters (written by the main thread before starting it)
        static int jobWidth, jobHeightPx;
        static float jobCamX, jobCamY, jobCamZ;
        static bool jobTerrain;
        static float jobFootprint, jobHeight;
        static float jobForwardX, jobForwardY, jobForwardZ;
        static Building[] jobBuildings;
        static ushort[] jobGrid;
        static int jobGridResolution; static float jobCellSize;

        // ------------------------------------------------------------------ building shape (per type)
        sealed class OccInfo
        {
            public float[] nearBoxes;     // local boxes (6 values each) from the model
            public float[] farBoxes;    // boxes also valid with the LOD (intersection), null = none
            public float lod;          // distance beyond which the game can use the LOD
            public BuildingInfo info;  // to reread m_minLodDistance live
            public bool fallback;      // unreadable model: box reduced by the limits
            public float mnx, mny, mnz, mxx, mxy, mxz;
            public float radius;       // [revision 5] sphere around the position that contains all the boxes (0 = to be computed)
            public float interior = -1f; // [revision 24] % of the found interior covered by the boxes (diagnostics only; -1 = unknown)
        }
        sealed class Analysis
        {
            public int idx;
            public Vector3[] v1; public int[] t1;
            public Vector3[] v2; public int[] t2;
            public OccInfo oi;
            public int gen;
            public string name;
            public bool lodOnly;
            public List<Vector3[]> varV = new List<Vector3[]>();   // sub-models with conditions (variants), already moved
            public List<int[]> varT = new List<int[]>();
            public List<int[]> varF = new List<int[]>();           // conditions: required, forbidden, required2, forbidden2
        }
        static readonly OccInfo EMPTY = new OccInfo();
        static OccInfo[] infoOcc = new OccInfo[65536];
        static bool[] requested = new bool[65536];
        static readonly Queue<int> requests = new Queue<int>();
        static readonly Queue<Analysis> toAnalyze = new Queue<Analysis>();
        static readonly AutoResetEvent analysisSignal = new AutoResetEvent(false);
        static int analyzedCount, unreadableCount, noLod;
        static volatile int shapesGen;

        // ------------------------------------------------------------------ terrain
        const int TERRAIN_GRID = 270;
        const float TERRAIN_CELL = 64f;
        static float[] terrainMin = new float[TERRAIN_GRID * TERRAIN_GRID];  // (terrainMin4 starts empty: see Activate)
        const int TERRAIN_GRID4 = (TERRAIN_GRID + 3) / 4;                    // 4 x 4 cells (256 m) for distant terrain
        static float[] terrainMin4 = new float[TERRAIN_GRID4 * TERRAIN_GRID4];
        // [revision 18] fine level near the camera: 4 x 4 sub-cells of 16 m for every 64 m cell, each with
        // ITS OWN minimum (edge nodes included). Always written and removed together with the parent cell, under the same lock.
        // Used only where the game draws the terrain with vertices every 16 m or less (see jobFineRadius).
        const int FINE_GRID = TERRAIN_GRID * 4;
        const float FINE_CELL = TERRAIN_CELL / 4f;
        const float FINE_RADIUS = 512f;      // half side of the square around the camera
        const float FINE_THRESHOLD = 2f;        // sub-cell drawn only if it exceeds the parent cell by this much
        static float[] terrainFine = new float[FINE_GRID * FINE_GRID];
        static float jobFineRadius;            // 0 = fine level off in this calculation
        static int fineRow, fineInJob, fineDrawn;

        // coarse cell = minimum of the 16 fine cells; if one is cut (tunnel, underpass) the coarse cell does not count
        // [revision 3] returns true if the value of the coarse cell changed
        static bool UpdateCell4(int i, int j)
        {
            int I = i / 4, J = j / 4;
            float mn = float.MaxValue;
            for (int b = J * 4; b < Math.Min(TERRAIN_GRID, J * 4 + 4); b++)
                for (int a = I * 4; a < Math.Min(TERRAIN_GRID, I * 4 + 4); a++)
                {
                    float q = terrainMin[b * TERRAIN_GRID + a];
                    if (float.IsNaN(q)) { mn = float.NaN; break; }
                    if (q < mn) mn = q;
                }
            float previous = terrainMin4[J * TERRAIN_GRID4 + I];
            terrainMin4[J * TERRAIN_GRID4 + I] = mn;
            return !(previous == mn || (float.IsNaN(previous) && float.IsNaN(mn)));
        }
        static bool terrainReady;
        static int terrainRowDone;

        // ------------------------------------------------------------------ frame state
        static int modeFrame = -1, mode;       // 0 nothing, 1 exact, 2 old buffer with a still camera
        static bool waitedThisFrame;
        static int undergroundFrame = -1;
        static bool cameraHooked;
        public static bool ShadowOnlyActive;    // set while drawing an object to be shown only as a shadow
        public static bool LanesOnlyActive;   // covered segment but with visible props: the road is not drawn, only the props
        public static int Children;               // >0 while drawing a prop/tree inside a segment (it must be drawn)
        static long hiddenSurfaces;
        public static int SmallTreesCulled, TreesEvaluated, SmallNetworksCulled, NetworksEvaluated;
        static bool[] smallSegment = new bool[65536], smallNode = new bool[65536];
        static bool[] smallTree = new bool[1 << CACHE_BIT];

        // ---- objects too small on screen (before occlusion: it costs very little and removes work)
        // Networks: what counts is the CROSS-SECTION (width or height, the larger), not the length: a 30 cm curb seen from
        // far away is a line below one pixel even if it is 100 m long. Lane props enter the calculation if the game
        // draws them; at night networks with lights are never skipped (street lights are seen from far away).
        static bool IsSmallNetwork(RenderManager.CameraInfo ci, bool node, ushort id, Bounds b0, NetInfo info, int infoIdx)
        {
            float threshold = Settings.NetworkThreshold;
            if (threshold <= 0f || !Settings.Enabled || Cull.Suspended || (object)info == null || ci == null) return false;
            Cull.Prepare(ci);
            NetworksEvaluated++;
            NetworkBounds l = GetLimits(info, infoIdx);
            float surfaceTop, lowSurface;
            // tree chosen for the stretch and fences at the edges: they count in the cross-section
            float topSeg = l.top, radSeg = l.rad;
            Bounds b = node ? TrueBox(b0, info, l, out surfaceTop, out lowSurface) : SegmentBox(id, b0, info, infoIdx, out surfaceTop, out topSeg, out radSeg);
            float d2 = Cull.SqrDistance(b, Cull.camPos);
            if (d2 < 1f) return false;
            float dist = Mathf.Sqrt(d2);
            float crossSection = TrueSection(info, l);
            if (l.top > 0f && dist < info.m_maxPropDistance + 20f)
            {
                if (SimulationManager.instance.m_isNightTime && l.lights) return false;
                crossSection = Mathf.Max(crossSection, Mathf.Max(topSeg, 2f * radSeg));
            }
            if (l.particles && dist < info.m_maxPropDistance + 20f) return false;
            bool[] wasSmall = node ? smallNode : smallSegment;
            float f = wasSmall[id] && Settings.Hysteresis ? 1.25f : 1f;
            bool tooSmall = crossSection / dist * Cull.focal < threshold * f;
            // [revision 36] the node also draws the models of its arms: they are measured only when the node would be skipped
            if (tooSmall && node) tooSmall = ArmsSection(id, infoIdx, crossSection) / dist * Cull.focal < threshold * f;
            wasSmall[id] = tooSmall;
            if (tooSmall) SmallNetworksCulled++;
            return tooSmall;
        }

        // [revision 36] largest cross-section among the node's own and its arms with another network (see MergeArms)
        static float ArmsSection(ushort id, int infoIdx, float crossSection)
        {
            NetManager nm = NetManager.instance;
            NetNode[] nb = nm.m_nodes.m_buffer;
            NetSegment[] sb = nm.m_segments.m_buffer;
            for (int i = 0; i < 8; i++)
            {
                ushort sg = nb[id].GetSegment(i);
                if (sg == 0 || sb[sg].m_infoIndex == infoIdx) continue;
                NetInfo q = sb[sg].Info;
                if ((object)q != null) crossSection = Mathf.Max(crossSection, TrueSection(q, GetLimits(q, sb[sg].m_infoIndex)));
            }
            return crossSection;
        }

        // cross-section of a network: width of the models and their vertical THICKNESS. Not the height of the box: on a
        // slope the box of a segment is as tall as the height difference between its ends (10 m over 100 m at 10%), and an
        // 8 m wide road came out "10 m tall" and never disappeared from far away
        static float TrueSection(NetInfo info, NetworkBounds l)
        {
            float widthPx = l.hasMesh ? 2f * l.meshWidth : 2f * info.m_halfWidth;
            float thickness = l.hasMesh ? l.meshMax - l.meshMin : info.m_maxHeight - info.m_minHeight;
            return Mathf.Max(widthPx, thickness);
        }

        // light of the frame
        static bool shadowsActive, night;
        static bool shadowsUnknown;   // shadows on but light not found or grazing sun: unknown direction
        static float shadowX, shadowZ, shadowDist;

        // statistics
        static long[] tested = new long[CATEGORY_COUNT], occluded = new long[CATEGORY_COUNT], hidden = new long[CATEGORY_COUNT], shadowOnly = new long[CATEGORY_COUNT];
        static long ticksTest;
        static int testCount;
        static long[] ticksCat = new long[CATEGORY_COUNT];
        static long[] skippedCache = new long[CATEGORY_COUNT];

        // measures the time of 1 check in 16 (reading the clock costs almost as much as a check)
        // [revision 3] Since the timer also covers memory (recently visible / hidden with a still camera) most
        // samples last a few tens of nanoseconds, as long as a clock reading: that reading,
        // included in every sample, is subtracted (as already done for size culling), otherwise the cost seen
        // by the automatic pause came out up to twice the real one. The calculation of the bounding rectangle of a 64 m cell (done
        // only once, then kept in memory) is not a steady-state cost: it does not enter the sample (multiplied by 16 it gave
        // spikes of several milliseconds in a single frame).
        // The game clock (Mono 2) counts in steps of 100 ns, longer than many samples: a sample can be worth
        // 0 or 1 step and, with the reading subtracted, come out negative. That is fine: the sum counts (it stays right on
        // average); clamping every sample to zero would inflate it. Sums are clamped to zero where they are used.
        static long tOutOfSample, outsideStart;
        static long BeginTiming() { return (++testCount & 15) == 0 ? BeginSample() : 0; }
        static long BeginSample() { outsideStart = tOutOfSample; return Stopwatch.GetTimestamp(); }
        static void EndTiming(long t0, int cat)
        {
            if (t0 == 0) return;
            long raw = Stopwatch.GetTimestamp() - t0 - (tOutOfSample - outsideStart);
            long d = (long)Math.Round((raw - ClockTick()) * 16.0);
            ticksTest += d; ticksCat[cat] += d; frameTestTicks += d;
            if (insideManager) frameTestTicksInManager += d;
        }

        // ---- measurements for the TIMED automatic pause: per frame, time of the game managers' draws (buildings,
        // networks, props, trees, vehicles, citizens), time of our checks and of the wait, number of objects passed.
        // [revision 2] Checks and waits that happen OUTSIDE the managers (whole areas, distant blocks, terrain,
        // Procedural Objects) are not inside frameManagerTicks: for the draw cost only those that happened inside are subtracted
        // (frameTestTicksInManager, frameWaitTicksInManager) and only the objects passed inside the managers (frameCalls) and those really
        // skipped there (frameSkippedInManager) are counted. For the cost/saving balance the totals remain (frameTestTicks, frameWaitTicks).
        static long frameManagerTicks, frameTestTicks, frameWaitTicks, frameTestTicksInManager, frameWaitTicksInManager;
        static int frameCalls, frameOutside, frameSkippedInManager, frameReallySkipped;
        static bool insideManager;
        static float drawCost = -1f;   // average cost (ticks) of the game for one drawn object
        public static void PrefixManager(out long __state)
        {
            // [revision 30] camera data changed by another mod after the game: the quick view test prepares them again
            // (before the clock reading: not part of the measured manager time)
            try { ViewTest.Check(RenderManager.instance.CurrentCameraInfo); }
            catch (Exception ex) { Loading.LogOnce("view test (before)", ex); ViewTest.Ready = null; }
            __state = Stopwatch.GetTimestamp(); insideManager = true;
        }

        // [revision 30] before RenderManager.UpdateCameraInfo: while the game changes the camera data
        // (and until PostfixView prepares them again, also if the game method throws) the original code runs
        public static void PrefixView() { ViewTest.Ready = null; }

        // [revision 30] after RenderManager.UpdateCameraInfo: data of the quick view test
        public static void PostfixView()
        {
            try { ViewTest.Prepare(RenderManager.instance.CurrentCameraInfo); }
            catch (Exception ex) { Loading.LogOnce("view test (after the camera)", ex); ViewTest.Ready = null; }
        }
        // finalizer; __state 0 = the prefix did not run: no start time to measure from. By reference and cleared, so that a second run
        // (Harmony repeats the finalizers if one of another mod throws) does not count the same time twice
        public static void FinalizerManager(ref long __state)
        {
            insideManager = false;
            if (__state != 0) frameManagerTicks += Stopwatch.GetTimestamp() - __state;
            __state = 0;
        }

        // [revision 39] __state of the hooks that may set ShadowOnlyActive or LanesOnlyActive: 0 = the prefix did not run (nothing to
        // give back), otherwise bit 0 set, the previous value in bit 1 and, for trees and segments, the previous Children from bit 2
        static int SaveState(bool previous) { return previous ? 3 : 1; }

        // ---- [revision 8] Unity time to draw the main camera (culling, submitting draws, shadows):
        // from Camera.onPreCull to Camera.onPostRender of the RenderManager.CurrentCameraInfo camera, on the main
        // thread. Other cameras drawn in between (nested) are subtracted. Two clock readings per
        // camera per frame: nothing measurable. frameCameraRenders = how many times it was drawn in the
        // frame (usually 1; two frames are compared only if it is equal; 100 or more = brackets not closed properly).
        static Camera measuredCamera;
        static bool insideCamera, cameraHooksOn;
        static int nestedCameras, frameCameraRenders;
        static long cameraStart, nestedCameraStart, nestedCameraTicks, frameCameraTicks;
        static long measuredCameraTicks; static int measuredCameraCount;
        static void BeforeCull(Camera c)
        {
            if (insideCamera) { if (nestedCameras++ == 0) nestedCameraStart = Stopwatch.GetTimestamp(); return; }
            if ((object)c != (object)measuredCamera || (object)c == null) return;
            insideCamera = true; nestedCameras = 0; nestedCameraTicks = 0; cameraStart = Stopwatch.GetTimestamp();
        }
        static void AfterRender(Camera c)
        {
            if (!insideCamera) return;
            if ((object)c == (object)measuredCamera)
            {
                long t = Stopwatch.GetTimestamp();
                if (nestedCameras != 0) frameCameraRenders += 100;
                frameCameraTicks += t - cameraStart - nestedCameraTicks; frameCameraRenders++; insideCamera = false;
            }
            else if (nestedCameras > 0 && --nestedCameras == 0) nestedCameraTicks += Stopwatch.GetTimestamp() - nestedCameraStart;
        }
        public static void HookCameras(bool si)
        {
            try
            {
                if (si == cameraHooksOn) return;
                if (si) { Camera.onPreCull += BeforeCull; Camera.onPostRender += AfterRender; DrawCostEstimate.Clear(); }
                else { Camera.onPreCull -= BeforeCull; Camera.onPostRender -= AfterRender; measuredCamera = null; }
                cameraHooksOn = si; insideCamera = false; frameCameraTicks = 0; frameCameraRenders = 0;
            }
            catch (Exception) { }
        }

        // measurements of the previous frame, collected at the first camera hook of every frame (always, even
        // with occlusion or automatic pause off: otherwise the counters grow without limit and on restart give an
        // absurd draw cost). Valid only if they cover exactly one normal frame (one camera, not metro).
        static long measuredManagerTicks, measuredTestTicks, measuredWaitTicks, measuredTestTicksInManager, measuredWaitTicksInManager;
        static int measuredCalls, measuredSkippedInManager, measuredReallySkipped, measuredTests, measuredCovered, measuredOutside;
        static bool measuresValid;
        static int measuresFrame = -10, dirtyFrame = -10;
        static bool camBelowTerrain;
        static int secondsLog;

        static void CollectMeasures(int f)
        {
            measuredManagerTicks = frameManagerTicks; measuredTestTicks = Math.Max(0L, frameTestTicks); measuredWaitTicks = frameWaitTicks; measuredTestTicksInManager = Math.Max(0L, frameTestTicksInManager); measuredWaitTicksInManager = frameWaitTicksInManager;
            measuredCalls = frameCalls; measuredSkippedInManager = frameSkippedInManager; measuredReallySkipped = frameReallySkipped; measuredTests = frameTests; measuredCovered = frameCovered; measuredOutside = frameOutside;
            measuredCameraTicks = frameCameraTicks; measuredCameraCount = insideCamera ? 100 : frameCameraRenders; frameCameraTicks = 0; frameCameraRenders = 0; insideCamera = false;
            frameManagerTicks = 0; frameTestTicks = 0; frameWaitTicks = 0; frameTestTicksInManager = 0; frameWaitTicksInManager = 0;
            frameCalls = 0; frameSkippedInManager = 0; frameReallySkipped = 0; frameTests = 0; frameCovered = 0; frameOutside = 0;
            measuresValid = measuresFrame == f - 1 && dirtyFrame != f - 1;
            measuresFrame = f;
            insideManager = false;
        }

        // cost (ticks) of one clock reading: it is inside every measured sample and must be subtracted, otherwise a check
        // of a few tens of nanoseconds appears to cost even twice as much
        static float clockTick = -1f;
        static float ClockTick()
        {
            if (clockTick >= 0f) return clockTick;
            float bestSoFar = float.MaxValue;
            for (int g = 0; g < 8; g++)
            {
                long sum = 0;
                for (int i = 0; i < 256; i++) { long a = Stopwatch.GetTimestamp(); long b = Stopwatch.GetTimestamp(); sum += b - a; }
                float m = sum / 256f;
                if (m < bestSoFar) bestSoFar = m;
            }
            clockTick = Math.Max(0f, bestSoFar);
            return clockTick;
        }
        static int exactFrames, staleFrames, emptyFrames;
        public static string OverlayText = "";
        public static Texture2D Preview;
        static float nextPreview;
        static string occFile;

        // [revision 5] at most 8 (before up to 16). The cores wait on an event (they do not spin), but every
        // calculation costs, per core, clearing a whole buffer, one more read per pixel in the merge and two
        // wake-ups; and the calculation ends only when the LAST core has finished (a slow or late-woken core makes
        // everyone wait). With the fast exits of revision 5 the real work is much less: beyond 8 cores the wall-clock
        // time no longer drops. The r_* columns of the log tell whether it is worth changing (setting "cores").
        public static int AutomaticCores()
        {
            return Mathf.Clamp(Environment.ProcessorCount / 2 - 2, 2, 8);
        }

        static void Allocate(int r)
        {
            W = RES_W[r]; H = RES_H[r];
            int n = 1, w = W, h = H;
            while (w > 2 || h > 2) { w = (w + 1) / 2; h = (h + 1) / 2; n++; }
            levelWidth = new int[n]; levelHeight = new int[n];
            w = W; h = H;
            for (int l = 0; l < n; l++) { levelWidth[l] = w; levelHeight[l] = h; w = (w + 1) / 2; h = (h + 1) / 2; }
            pyramidRead = new float[n][]; pyramidWrite = new float[n][];
            minPyramidRead = new float[n][]; minPyramidWrite = new float[n][];
            for (int l = 0; l < n; l++)
            {
                pyramidRead[l] = new float[levelWidth[l] * levelHeight[l]]; pyramidWrite[l] = new float[levelWidth[l] * levelHeight[l]];
                minPyramidRead[l] = new float[levelWidth[l] * levelHeight[l]]; minPyramidWrite[l] = new float[levelWidth[l] * levelHeight[l]];
            }
            privateBuffers = new float[CoreCount][];
            for (int i = 0; i < CoreCount; i++) privateBuffers[i] = new float[W * H];
            privateBuildings = null; privateObjects = null; typeRead = null; typeWrite = null; typesReadValid = false; typesWriteValid = false;   // [revision 27]
            readValid = false;
            readFrame = -1;
            Preview = null;
        }

        public static void Activate()
        {
            if (Active) return;
            try
            {
                string c = Settings.DataFolder();
                Directory.CreateDirectory(c);
                modFolder = c;
            }
            catch (Exception ex) { Loading.LogOnce("data folder", ex); }
            readValid = false;
            discardOldJob = running;   // [revision 28] a job still in flight from before Deactivate must not be read
            cameraWasStill = false; frameBefore = -1;
            // new city or occlusion turned back on: the memory of hidden objects and of cells is no longer valid (same camera
            // after reloading a save = same "view version", but the world can be different)
            viewVersion++; if (viewVersion == 0) viewVersion = 1;
            camVersion++; if (camVersion == 0) camVersion = 1;
            Clear();
            if (threads == null)
            {
                int core = Settings.OcclusionCores > 0 ? Settings.OcclusionCores : AutomaticCores();
                CoreCount = Mathf.Clamp(core, 1, 16);
                threads = new Thread[CoreCount];
                signals = new AutoResetEvent[CoreCount];
                signals2 = new AutoResetEvent[CoreCount];
                locals = new LocalRaster[CoreCount];
                coreBoxes = new int[CoreCount];
                corePolygons = new int[CoreCount];
                poCore = new int[CoreCount];
                for (int i = 0; i < CoreCount; i++)
                {
                    signals[i] = new AutoResetEvent(false);
                    signals2[i] = new AutoResetEvent(false);
                    locals[i] = new LocalRaster();
                    int index = i;
                    threads[i] = new Thread(() => WorkerLoop(index));
                    threads[i].IsBackground = true;
                    threads[i].Name = "MoreFPS-Occlusion-" + i;
                    threads[i].Start();
                }
                // building shapes: a few low-priority threads (they work only while there are new types)
                int na = Mathf.Clamp(Environment.ProcessorCount / 5, 1, 6);   // the shape calculation is heavy the first time, then it stays on disk
                for (int i = 0; i < na; i++)
                {
                    Thread t = new Thread(AnalysisLoop);
                    t.IsBackground = true;
                    t.Priority = System.Threading.ThreadPriority.BelowNormal;
                    t.Name = "MoreFPS-BuildingShapes-" + i;
                    t.Start();
                }
            }
            int r = Mathf.Clamp(Settings.OcclusionResolution, 0, 2);
            if (pyramidRead == null || (RES_W[r] != W && !running)) Allocate(r);
            RedoTerrain();   // the terrain may have changed while occlusion was off
            Active = true;
        }

        public static void Deactivate()
        {
            Active = false;
            readValid = false;
            readFrame = -1;
            ShadowOnlyActive = false;
            LanesOnlyActive = false;
            Children = 0;
        }

        // new game / asset change: the shapes must be recomputed
        public static void ClearShapes()
        {
            lock (requests)
            {
                shapesGen++;   // [revision 28] inside the lock: an analysis of the old city cannot publish after the clear
                requests.Clear();
                for (int i = 0; i < infoOcc.Length; i++) { infoOcc[i] = null; requested[i] = false; }
            }
            lock (toAnalyze) toAnalyze.Clear();
            lock (toAnalyzePo) toAnalyzePo.Clear();
            // [revision 9] new city: no PO occluders until PoCull is reconnected (Patch.ApplyPo)
            PoScan = null; PoJob = null; PoState = "";
            PoGeneration++; PoTurnOff();
            Array.Clear(buildingLimits, 0, buildingLimits.Length);
            Array.Clear(networkLimits, 0, networkLimits.Length);
            Array.Clear(entries, 0, entries.Length);
            Array.Clear(visibleBits, 0, visibleBits.Length);
            propEffects.Clear();
            Array.Clear(effectsIdx, 0, effectsIdx.Length);
            Array.Clear(vehicleBoxReady, 0, vehicleBoxReady.Length);
            Array.Clear(nPieces, 0, nPieces.Length);
            solidLayers = null;
            terrainReady = false; terrainRowDone = 0;
            RedoTerrain();
            ClearGround();   // [revision 29c]
            for (int i = 0; i < terrainMin4.Length; i++) terrainMin4[i] = float.NaN;   // distant terrain: nothing until it is computed
            analyzedCount = 0; unreadableCount = 0; noLod = 0; fromCache = 0; nonOccluders = 0;
            excludedFile = null; flatReasons.Clear();
            LoadNeverOccluders();   // [revision 19]
            // [revision 28] new city: the terrain-height and network-node memories belong to the previous map
            Interlocked.Increment(ref heightsVersion);
            Interlocked.Increment(ref terrainVersion);   // small-shadow terrain caches
            Array.Clear(nodeReady, 0, nodeReady.Length);
        }

        static void Clear()
        {
            hiddenSurfaces = 0; areaObjects = 0; nearAreas = 0; nearAreasHidden = 0; outOfView = 0; cellsUsed = 0; cellsTested = 0; cylindersUsed = 0; cylindersTested = 0; rememberedHidden = 0; Array.Clear(reasons, 0, reasons.Length);
            for (int i = 0; i < CATEGORY_COUNT; i++) { tested[i] = 0; occluded[i] = 0; hidden[i] = 0; shadowOnly[i] = 0; ticksCat[i] = 0; skippedCache[i] = 0; }
            ticksTest = 0; ticksWait = 0; exactFrames = 0; staleFrames = 0; emptyFrames = 0;
        }

        // ================================================================== main thread
        static Camera FindCamera()
        {
            try
            {
                RenderManager.CameraInfo ci = RenderManager.instance.CurrentCameraInfo;
                if (ci != null && ci.m_camera != null) return ci.m_camera;
            }
            catch (Exception) { }
            return Camera.main;
        }

        // called by the game right after setting the camera of the frame
        static int renderFrame = -1;
        public static int RenderFrame() { return cameraHooked ? renderFrame : Time.frameCount; }

        // ---- automatic pause: where there is little to hide (top-down views for building) occlusion costs more than
        // it saves. If on average less than 5% of the objects turn out covered, it pauses: no calculation,
        // no wait, checks that exit immediately. One test every second, or as soon as the camera moves or rotates
        // considerably; if the test finds at least 8% covered, it turns back on.
        const float PAUSE_THRESHOLD = 0.05f, RESUME_THRESHOLD = 0.08f, CULL_THRESHOLD = 0.03f;
        // ---- automatic pause of SIZE culling, independent of occlusion: if for 8 frames it skips on
        // average less than 3% of what it evaluates, it stops (every check exits immediately). One test every second, or as soon as
        // the camera moves or rotates considerably; if the test skips at least 5%, it restarts.
        const float CULL_RESUME_THRESHOLD = 0.05f;
        public static bool CullPaused;
        static float cullRatioSum, nextCullProbe;
        static int cullRatioCount, lastCullFrame = -10, lastCullProbe = -100;
        static Vector3 cullTestCamPos, cullTestForward;

        // average cost (ticks) of a "size" evaluation; estimated cost of size culling in the previous
        // frame (subtracted from the managers' time when the draw cost is measured); last balance
        static float cullEvalCost = -1f;
        static long lastCullCostTicks;
        static float lastCullSaving, lastCullBalanceCost, cullSavingSum, cullCostSum;
        static bool cullTimed;

        public static string CullPauseReason()
        {
            if (!cullTimed) return "removes under 3% in this view";
            return string.Format("costs over 1 ms more than it saves: saves {0:0.00} ms, costs {1:0.00} ms",
                lastCullSaving * 1000.0 / Stopwatch.Frequency, lastCullBalanceCost * 1000.0 / Stopwatch.Frequency);
        }

        static void DecideCullPause(int f, Camera cam)
        {
            lastCullCostTicks = 0;
            if (!Settings.AutoPause || cam == null) { CullPaused = false; Cull.SampleTime = 0; Cull.SampleCount = 0; return; }
            float now = Time.realtimeSinceStartup;
            if (Cull.SampleCount >= 8)
            {
                // minus the cost of the clock reading included in every sample (never below a tenth of the measured value)
                float raw = (float)Cull.SampleTime / Cull.SampleCount;
                float c = Math.Max(raw * 0.1f, raw - ClockTick());
                cullEvalCost = cullEvalCost < 0f ? c : cullEvalCost * 0.9f + c * 0.1f;
            }
            Cull.SampleTime = 0; Cull.SampleCount = 0;
            if (lastCullFrame == f - 1 && Cull.LastEvaluated >= 200)
            {
                if (cullEvalCost > 0f) lastCullCostTicks = (long)(Cull.LastEvaluated * cullEvalCost);
                if (cullEvalCost > 0f && drawCost > 0f)
                {
                    // timed calculation, same rule as occlusion: fixed tolerance of 1 ms. Saving = objects (and shadows)
                    // removed x average draw cost; cost = evaluations x average cost of one evaluation.
                    if (!cullTimed) { cullRatioCount = 0; cullSavingSum = 0f; cullCostSum = 0f; }   // rule change: window from scratch
                    cullTimed = true;
                    float margin = Stopwatch.Frequency / 1000f;
                    float saving = Cull.LastCulled * drawCost, cost = Cull.LastEvaluated * cullEvalCost;
                    if (CullPaused)
                    {
                        if (saving + margin >= cost) { CullPaused = false; cullSavingSum = 0f; cullCostSum = 0f; cullRatioCount = 0; }
                        else { nextCullProbe = now + 1f; cullTestCamPos = cam.transform.position; cullTestForward = cam.transform.forward; }
                    }
                    else
                    {
                        cullSavingSum += saving; cullCostSum += cost; cullRatioCount++;
                        if (cullRatioCount >= 8)
                        {
                            if (cullSavingSum + margin * cullRatioCount < cullCostSum)
                            {
                                CullPaused = true; nextCullProbe = now + 1f;
                                cullTestCamPos = cam.transform.position; cullTestForward = cam.transform.forward;
                            }
                            cullSavingSum = 0f; cullCostSum = 0f; cullRatioCount = 0;
                        }
                    }
                    lastCullSaving = saving; lastCullBalanceCost = cost;
                }
                else
                {
                    // before having the measurements (or with occlusion off, which measures the draw cost): percentage rule
                    if (cullTimed) { cullRatioCount = 0; cullRatioSum = 0f; }
                    cullTimed = false;
                    float rr = (float)Cull.LastCulled / Cull.LastEvaluated;
                    if (CullPaused)
                    {
                        if (rr >= CULL_RESUME_THRESHOLD) { CullPaused = false; cullRatioSum = 0f; cullRatioCount = 0; }
                        else { nextCullProbe = now + 1f; cullTestCamPos = cam.transform.position; cullTestForward = cam.transform.forward; }
                    }
                    else
                    {
                        cullRatioSum += rr; cullRatioCount++;
                        if (cullRatioCount >= 8)
                        {
                            if (cullRatioSum / cullRatioCount < CULL_THRESHOLD)
                            {
                                CullPaused = true; nextCullProbe = now + 1f;
                                cullTestCamPos = cam.transform.position; cullTestForward = cam.transform.forward;
                            }
                            cullRatioSum = 0f; cullRatioCount = 0;
                        }
                    }
                }
            }
            if (CullPaused)
            {
                Vector3 p = cam.transform.position, fw = cam.transform.forward;
                bool moved = (p - cullTestCamPos).sqrMagnitude > 30f * 30f || Vector3.Dot(fw, cullTestForward) < 0.97f;
                bool probe = now >= nextCullProbe || (moved && f - lastCullProbe >= 5);
                // the next test is scheduled right away: if the test frame gives no result (fewer than 200 evaluations)
                // without this it would retry at every frame
                if (probe) { lastCullProbe = f; nextCullProbe = now + 1f; cullTestCamPos = p; cullTestForward = fw; }
                else { Cull.Suspended = true; return; }
            }
            lastCullFrame = f;
        }
        public static bool Paused;
        static float nextProbe, ratioSum;
        static int nRatios, lastActiveFrame = -10, lastProbe = -100;
        static int frameTests, frameCovered;
        static Vector3 pauseCamPos, pauseForward;

        static float savingSum, costSum;
        // [revision 8] per-object cost used in the last balance and where it comes from; camera and state of the measured
        // frame (saved at the previous call); sums for the file (per-second balances, camera time)
        static float lastObjectCost; static bool lastFromSlope;
        static Vector3 estimatePos, estimateFwd; static int estimateFrame = -10, estimateState;
        static double logSaving, logCost, logCameraTicks; static int logBalances, logCameraCount;

        static bool timedPause;

        // LONG warm test. The per-second test is a "cold" frame: memory of hidden and visible objects empty,
        // everything is checked from scratch, so it costs much more than at steady state and with a still camera it kept the pause even where
        // occlusion, at steady state, pays off. If the cold test loses by a little (cost within 4 times the saving + 1 ms) and the
        // camera and the world are still, at most every 5 s it really turns back on: 5 frames to fill the memory
        // (not counted), then the usual window of 8 frames decides with the steady-state costs.
        static bool longProbe;
        static int testMeasureStart;
        static float nextLongProbe;

        static bool DecidePause(int f, Camera cam)
        {
            if (!Settings.AutoPause) { Paused = false; return false; }
            float now = Time.realtimeSinceStartup;
            // measurements of the previous frame (CollectMeasures), without the cost of size culling
            bool wasActive = lastActiveFrame == f - 1;
            if (measuresValid)
            {
                // cost of the game per object drawn inside the managers: our checks and the wait that happened
                // in there are subtracted, and only the objects not really skipped are counted (those of whole areas do not pass
                // here; in "measurement only" or with the category off, covered objects are drawn anyway)
                long tg = measuredManagerTicks - lastCullCostTicks - measuredTestTicksInManager - measuredWaitTicksInManager;
                int drawnCount = measuredCalls - measuredSkippedInManager;
                if (drawnCount >= 200 && tg > 0)
                {
                    float c = (float)tg / drawnCount;
                    // a frame with a hitch (loading a model, garbage collector) must not move the average
                    if (drawCost > 0f && c > drawCost * 4f) c = drawCost * 4f;
                    drawCost = drawCost <= 0f ? c : drawCost * 0.9f + c * 0.1f;
                }
            }
            // [revision 8] REAL cost of a hidden object, from the pairs of frames in which occlusion has just been
            // turned off or on (see DrawCostEstimate). Camera and state of the measured frame = those of the previous call.
            Vector3 posNow = cam.transform.position, forwardNow = cam.transform.forward;
            {
                long managerTicksNow = measuredManagerTicks - lastCullCostTicks - measuredTestTicksInManager - measuredWaitTicksInManager;
                int drawnNow = measuredCalls - measuredSkippedInManager;
                bool valid = measuresValid && measuredCameraCount >= 1 && measuredCameraCount < 100 && managerTicksNow > 0 && drawnNow >= 200 && drawCost > 0f && estimateFrame == f - 1;
                DrawCostEstimate.Sample(f - 1, valid, (double)managerTicksNow + measuredCameraTicks, drawnNow, Settings.RealOcclusion ? measuredReallySkipped : 0, estimateState | (measuredCameraCount << 3),
                    estimatePos.x, estimatePos.y, estimatePos.z, estimateFwd.x, estimateFwd.y, estimateFwd.z, drawCost, now, Stopwatch.Frequency / 1000.0);
                estimatePos = posNow; estimateFwd = forwardNow; estimateFrame = f;
                estimateState = (Cull.Suspended ? 1 : 0) | (SmallShadowsActive ? 2 : 0) | (Settings.RealOcclusion ? 4 : 0);
                if (measuresValid && measuredCameraCount >= 1 && measuredCameraCount < 100) { logCameraTicks += measuredCameraTicks; logCameraCount++; }
            }
            // per-object cost used in the calculation: the measured slope if present and of this view, otherwise drawCost
            float objectCost = drawCost > 0f ? DrawCostEstimate.Cost(posNow.x, posNow.y, posNow.z, forwardNow.y, drawCost, now) : drawCost;
            if (wasActive && measuresValid && measuredTests >= 200 && drawCost > 0f)
            {
                // timed calculation: how much is saved (hidden objects x draw cost) against how much it costs (checks +
                // wait). Fixed tolerance of 1 ms: it stays active as long as the cost does not exceed the saving by more than 1 ms
                // (average of 8 frames); when paused it restarts with the same rule at the per-second test. Hiding
                // also lightens the graphics card, which this calculation does not see.
                if (!timedPause) { nRatios = 0; savingSum = 0f; costSum = 0f; }   // rule change: window from scratch
                timedPause = true;
                // in real mode only what was really hidden counts (categories on); in measurement only,
                // what would be hidden
                int hiddenBefore = Settings.RealOcclusion ? measuredReallySkipped : measuredCovered + measuredOutside;
                float saving = hiddenBefore * objectCost, cost = measuredTestTicks + measuredWaitTicks;
                float margin = Stopwatch.Frequency / 1000f;
                lastObjectCost = objectCost; lastFromSlope = DrawCostEstimate.Used;
                logSaving += saving; logCost += cost; logBalances++;
                if (Paused)
                {
                    // the test always computed and waited for the buffer; if from this frame the buffer can be reused
                    // (camera and world still), at steady state there is no wait: it is not counted when resuming
                    float resumeCost = CanReuse(cam, f) ? measuredTestTicks : cost;
                    if (saving + margin >= resumeCost) { Paused = false; longProbe = false; savingSum = 0f; costSum = 0f; nRatios = 0; }
                    else if (now >= nextLongProbe && CanReuse(cam, f) && (saving + margin) * 4f >= resumeCost)
                    {
                        Paused = false; longProbe = true; testMeasureStart = f + 5; nextLongProbe = now + 5f;
                        savingSum = 0f; costSum = 0f; nRatios = 0;
                    }
                    else { nextProbe = now + 1f; pauseCamPos = cam.transform.position; pauseForward = cam.transform.forward; }
                }
                else if (longProbe && f < testMeasureStart) { }   // long test: warm-up frames, they do not count
                else
                {
                    savingSum += saving; costSum += cost; nRatios++;
                    if (nRatios >= 8)
                    {
                        if (savingSum + margin * nRatios < costSum)
                        {
                            Paused = true; nextProbe = now + 1f;
                            pauseCamPos = cam.transform.position; pauseForward = cam.transform.forward;
                        }
                        longProbe = false;
                        savingSum = 0f; costSum = 0f; nRatios = 0;
                    }
                }
            }
            else if (wasActive && measuresValid && measuredTests >= 200)
            {
                // before having a measurement of the draw cost: percentage rule
                if (timedPause) { nRatios = 0; ratioSum = 0f; }
                timedPause = false;
                float rr = (float)measuredCovered / measuredTests;
                if (Paused)
                {
                    if (rr >= RESUME_THRESHOLD) { Paused = false; ratioSum = 0f; nRatios = 0; }
                    else { nextProbe = now + 1f; pauseCamPos = cam.transform.position; pauseForward = cam.transform.forward; }
                }
                else
                {
                    ratioSum += rr; nRatios++;
                    if (nRatios >= 8)
                    {
                        if (ratioSum / nRatios < PAUSE_THRESHOLD)
                        {
                            Paused = true; nextProbe = now + 1f;
                            pauseCamPos = cam.transform.position; pauseForward = cam.transform.forward;
                        }
                        ratioSum = 0f; nRatios = 0;
                    }
                }
            }
            // (Cull.Suspended is NOT touched here: PostfixCamera resets it and DecideCullPause decides it, independently)
            if (!Paused) return false;
            Vector3 p = cam.transform.position, fw = cam.transform.forward;
            bool moved = (p - pauseCamPos).sqrMagnitude > 30f * 30f || Vector3.Dot(fw, pauseForward) < 0.97f;
            bool probe = now >= nextProbe || (moved && f - lastProbe >= 5);
            // the next test is scheduled right away: if the test gives no result (buffer not arrived in time, fewer than 200
            // objects) without this it would retry at every frame, each time with the full wait for the buffer
            if (probe) { lastProbe = f; nextProbe = now + 1f; pauseCamPos = p; pauseForward = fw; return false; }
            return true;   // paused for this frame
        }

        public static void PostfixCamera()
        {
            int fc = Time.frameCount;
            // second UpdateCameraInfo in the same frame (game thumbnails and photos, with another view)
            bool second = cameraHooked && renderFrame == fc;
            cameraHooked = true;
            renderFrame = fc;
            LanesOnlyActive = false; Children = 0; ShadowOnlyActive = false; Cull.NoShadow = false; Cull.ClearExternal();
            ShadowParameters(second);   // [revision 7] small shadows: light, shadow distance, camera
            // measurements are collected once per frame; a frame with two views does not count
            if (second) { dirtyFrame = fc; secondsLog++; }
            else { Cull.Suspended = false; CollectMeasures(fc); }
            if (!Settings.Enabled) return;
            if (!second)
            {
                try
                {
                    RenderManager.CameraInfo currentCamera = RenderManager.instance.CurrentCameraInfo;
                    if (currentCamera != null) { measuredCamera = currentCamera.m_camera; DecideCullPause(fc, currentCamera.m_camera); }
                }
                catch (Exception ex) { Loading.LogOnce("automatic pause", ex); }
            }
            if (!Active) return;
            try
            {
                int f = fc;
                // second view: the calculation is not valid for it, it is turned off for the whole frame
                if (second || jobFrame == f) { undergroundFrame = f; return; }
                // [revision 9] Procedural Objects: what changed since the last frame (moved, modified,
                // deleted, hidden). Here, i.e. AFTER the Updates of this frame (PO draws in its Update) and
                // BEFORE deciding whether to reuse or recompute the buffer. Also with occlusion paused or in metro
                // view: the scan must not lose frames (see PoCull.Scan).
                PoBefore(f);
                RenderManager.CameraInfo ci = RenderManager.instance.CurrentCameraInfo;
                if (ci == null || ci.m_camera == null) return;
                int metroLayer = TransportManager.instance.m_metroLayer;
                if (metroLayer >= 0 && metroLayer < 32 && (ci.m_layerMask & (1 << metroLayer)) != 0) { undergroundFrame = f; dirtyFrame = f; return; }
                if (DecidePause(f, ci.m_camera)) { undergroundFrame = f; return; }
                if (CanReuse(ci.m_camera, f))
                {
                    // nothing changed: the buffer of the last calculation counts as exact for this frame too
                    jobFrame = f; readFrame = f; consecutiveReuses++; buffersReused++; reusesLog++;
                    // camera identical to the buffer for two frames in a row: counts as "still between the last two
                    // buffers" (without this, after a stop Procedural Objects stayed without occlusion until the
                    // forced recalculation, i.e. up to 15 frames)
                    cameraWasStill = true;
                    lastActiveFrame = f;
                    return;
                }
                consecutiveReuses = 0;
                StartJob(ci.m_camera, f, true);
                lastActiveFrame = f;
            }
            catch (Exception ex) { Loading.LogOnce("start of the occlusion calculation", ex); }
        }

        // Tolerances for "still camera": 5 mm and 0.2 thousandths of a radian. With 5 cm / 0.06 degrees, the tail of a
        // movement (the game camera slows down exponentially) left the camera up to 5 cm from the point
        // where objects had been remembered as hidden: next to a nearby occluder (a few meters) the parallax
        // exceeds the 1-pixel margin of the buffer and an object in view stayed hidden until you moved.
        const float TOLL_POS2 = 0.005f * 0.005f, TOLL_DIR2 = 2e-4f * 2e-4f;
        static bool cameraWasStill;   // the last two computed buffers had the same camera
        static int frameBefore = -1, modeBefore;

        // ---- buffer reuse: with an identical camera (same matrix, to the bit), no change to the world, the terrain,
        // the building shapes or the settings, redoing the calculation would give the same buffer. It is skipped, freeing the
        // cores and removing the wait; every 15 frames it is recomputed anyway.
        static int terrainWrites, consecutiveReuses;
        static long buffersReused, buffersComputed;
        static int lastJobChanges = -1, lastJobTerrain = -1, lastJobWrites = -1, lastJobShapes = -1, lastJobResolution = -1, lastJobPo = -1;
        static float lastJobFootprint, lastJobHeight;
        static bool lastJobTerrainOccluder;

        static bool CanReuse(Camera cam, int f)
        {
            if (running || !readValid || readFrame != f - 1 || consecutiveReuses >= 15) return false;
            // world changes count only if they touch the screen (distant ones do not change the buffer)
            if (Thread.VolatileRead(ref totalChanges) != changesSeen || screenChanges != lastJobChanges || TerrainVersion() != lastJobTerrain
                || Thread.VolatileRead(ref terrainWrites) != lastJobWrites || Thread.VolatileRead(ref analyzedCount) != lastJobShapes) return false;
            if (poVersion != lastJobPo) return false;   // [revision 9] set of PO occluders changed
            if (Settings.OccluderFootprint != lastJobFootprint || Settings.OccluderHeight != lastJobHeight
                || Settings.TerrainOccluder != lastJobTerrainOccluder || Settings.OcclusionResolution != lastJobResolution) return false;
            Matrix4x4 vp = cam.projectionMatrix * cam.worldToCameraMatrix;
            for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) if (vp[r, c] != viewProjRead[r * 4 + c]) return false;
            return true;
        }

        static void Swap()
        {
            cameraWasStill = readValid && (camPosWrite - camPosRead).sqrMagnitude <= TOLL_POS2 && (forwardWrite - forwardRead).sqrMagnitude <= TOLL_DIR2
                && projXWrite == projXRead && projYWrite == projYRead && nearWrite == nearRead;
            float[][] t = pyramidRead; pyramidRead = pyramidWrite; pyramidWrite = t;
            t = minPyramidRead; minPyramidRead = minPyramidWrite; minPyramidWrite = t;
            { byte[] tb = typeRead; typeRead = typeWrite; typeWrite = tb; bool tv = typesReadValid; typesReadValid = typesWriteValid; typesWriteValid = tv; }   // [revision 27]
            Array.Copy(viewProjWrite, viewProjRead, 16);
            normsVp = false;   // [revision 6] the norms of the matrix rows (sphere test) must be recomputed
            projXRead = projXWrite; projYRead = projYWrite; nearRead = nearWrite;
            camPosRead = camPosWrite; forwardRead = forwardWrite;
            stampRead = stampWrite;
            readValid = true;
            readFrame = jobExact ? jobFrame : -1;
            jobFinished = false;
            running = false;
            // [revision 28] job started before Deactivate/Activate (old world, old camera): swapped out, never read
            if (discardOldJob) { discardOldJob = false; readValid = false; readFrame = -1; cameraWasStill = false; }
        }

        static bool discardOldJob;

        // [revision 22] near plane for the occluders: the camera one (2% margin), never below 1 m
        static float OccluderNear(Camera cam)
        {
            float nc = cam.nearClipPlane * 1.02f;
            return (nc > 1f && nc < 1000f) ? nc : 1f;
        }

        static void StartJob(Camera cam, int f, bool exact)
        {
            if (running)
            {
                if (!jobFinished) return;   // the previous calculation has not finished yet: this frame stays without one
                Swap();
            }
            if (pyramidWrite == null) return;
            Matrix4x4 pm = cam.projectionMatrix;
            Matrix4x4 vp = pm * cam.worldToCameraMatrix;
            // [revision 22] real near plane (with a small margin) to clip the occluders
            OccCore.nearOcc = OccluderNear(cam); nearWrite = OccCore.nearOcc;
            {
                float tx = Mathf.Abs(pm[0, 0]) > 1e-4f ? 1f / pm[0, 0] : 10f, ty = Mathf.Abs(pm[1, 1]) > 1e-4f ? 1f / pm[1, 1] : 10f;
                float r = OccCore.nearOcc * (float)Math.Sqrt(1f + tx * tx + ty * ty) * 1.05f;
                jobNearRadius = (r > 0f && r < 5000f) ? r : 1.5f;
            }
            for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) viewProjWrite[r * 4 + c] = vp[r, c];
            ViewPlanes();
            projXWrite = pm[0, 0]; projYWrite = pm[1, 1];
            Vector3 cp = cam.transform.position;
            camPosWrite = cp; forwardWrite = cam.transform.forward;
            jobForwardX = forwardWrite.x; jobForwardY = forwardWrite.y; jobForwardZ = forwardWrite.z;
            jobWidth = W; jobHeightPx = H;
            jobFocal = Mathf.Abs(projYWrite) * H * 0.5f;
            jobCamX = cp.x; jobCamY = cp.y; jobCamZ = cp.z;
            jobFootprint = Mathf.Clamp(Settings.OccluderFootprint, 0.3f, 1f);
            jobHeight = Mathf.Clamp(Settings.OccluderHeight, 0.3f, 1f);
            BuildingManager bm = BuildingManager.instance;
            jobBuildings = bm.m_buildings.m_buffer;
            jobGrid = bm.m_buildingGrid;
            jobGridResolution = BuildingManager.BUILDINGGRID_RESOLUTION;
            jobCellSize = BuildingManager.BUILDINGGRID_CELL_SIZE;
            // [revision 27] overlay by type: the copies exist only while the overlay is on (allocated here, cores stopped)
            jobTypes = Overlay;
            if (jobTypes)
            {
                int np = W * H;
                if (privateBuildings == null || privateBuildings.Length != CoreCount || privateBuildings[0].Length != np)
                {
                    privateBuildings = new float[CoreCount][]; privateObjects = new float[CoreCount][];
                    for (int i = 0; i < CoreCount; i++) { privateBuildings[i] = new float[np]; privateObjects[i] = new float[np]; }
                }
                if (typeWrite == null || typeWrite.Length != np) typeWrite = new byte[np];
                if (typeRead == null || typeRead.Length != np) { typeRead = new byte[np]; typesReadValid = false; }
            }
            else { privateBuildings = null; privateObjects = null; }   // overlay off: the per-core copies (several MB) are released
            jobPrivateBuildings = privateBuildings; jobPrivateObjects = privateObjects;
            typesWriteValid = jobTypes;
            jobTerrain = false;
            camBelowTerrain = false;
            jobPoBelow = false;
            bool heightTested = false;   // [revision 10] camera already compared with the terrain in this calculation
            if (Settings.TerrainOccluder && terrainReady)
            {
                jobTerrain = true;   // the camera under the cell where it is located is handled cell by cell (TerrainColumn)
                // camera BELOW the terrain surface at the point where it is (squares or lowered platforms made with
                // surfaces, PO or assets over higher terrain, camera stuck into the terrain): the game draws the
                // terrain from one side only and from below it covers nothing, while the walls of the nearby cells would cover
                // the whole screen. In that frame the terrain does not act as an occluder.
                try
                {
                    float groundHeight = TerrainManager.instance.SampleDetailHeight(cp);
                    heightTested = true;
                    // [revision 10] jobPoBelow: see below, where the PO occluders of this calculation are set
                    if (cp.y < groundHeight + 0.5f) { jobTerrain = false; camBelowTerrain = true; jobPoBelow = true; }
                }
                // [revision 39] not known if the camera is below the ground: as if it were, neither the terrain nor those POs hide anything
                catch (Exception ex) { Loading.LogOnce("ground below the camera", ex); jobTerrain = false; camBelowTerrain = true; jobPoBelow = true; heightTested = true; }
            }
            // world changes arrived up to here: they are recorded before starting, so the buffer includes them all and carries
            // their stamp (those arriving during or after the calculation will have a higher stamp)
            // here viewProjRead may not be the camera of the current view version (buffer swapped without
            // UpdateViewVersion having run: frames in mode 0): the tiles projected with viewProjRead would not
            // match the rectangles of the remembered objects. In that case the whole screen is marked.
            bool differentView = !readValid || (camPosRead - lastViewPos).sqrMagnitude > TOLL_POS2 || (forwardRead - lastViewForward).sqrMagnitude > TOLL_DIR2
                || projXRead != lastViewProjX || projYRead != lastViewProjY || nearRead != lastViewNear || Settings.OcclusionResolution != lastViewResolution;
            PoBefore(f);   // [revision 9] (already done by PostfixCamera; needed for the fallback start from Update)
            ProcessChanges(differentView);
            stampWrite = stamp;
            // [revision 9] PO occluders of this calculation: snapshot and flags "drawn by PO in this frame".
            // The cores read only jobPo / jobPoFlag, which change only here, with the calculation stopped; the next scan
            // writes into the other flag table (that of the calculation before, already finished).
            jobPo = poCurrent; jobPoFlag = poFlagNext;
            { byte[] tf = poFlagNext; poFlagNext = poFlagOther; poFlagOther = tf; }
            lastJobPo = poVersion;
            // [revision 10] camera under the terrain: the shapes of "grounded" POs (PoOccluder.ground) count the terrain
            // as an opaque bottom, but from underground the terrain is not visible (a PO without a bottom, seen from below, is
            // transparent): in this calculation those POs do not occlude. If the terrain does not act as an occluder the test above
            // was not done: one reading of the terrain height, only if there are PO occluders.
            if (!heightTested && jobPo.n > 0)
            {
                try { if (cp.y < TerrainManager.instance.SampleDetailHeight(cp) + 0.5f) jobPoBelow = true; }
                catch (Exception ex) { Loading.LogOnce("ground below the camera", ex); jobPoBelow = true; }
            }
            done.Reset();
            jobFinished = false;
            running = true;
            jobFrame = f;
            jobExact = exact;
            jobVersion = TerrainVersion();
            lastJobChanges = screenChanges; lastJobTerrain = jobVersion; lastJobWrites = Thread.VolatileRead(ref terrainWrites);
            lastJobShapes = Thread.VolatileRead(ref analyzedCount); lastJobResolution = Settings.OcclusionResolution;
            lastJobFootprint = Settings.OccluderFootprint; lastJobHeight = Settings.OccluderHeight; lastJobTerrainOccluder = Settings.TerrainOccluder;
            buffersComputed++; computationsLog++;
            waitedThisFrame = false;
            phase1 = CoreCount; phase2 = CoreCount;
            buildingRow = 0; terrainRow = 0; terrainRow4 = 0; poRow = 0;
            // [revision 18] fine level only where the game draws the terrain with vertices every 16 m or less: the 960 m
            // tiles (vertices every 32 m) and the seams toward them appear beyond 960 * sqrt(LOD factor) meters from the
            // camera (TerrainPatch.RenderSubPatch; height counts only above 1024 m). 80 m margin, inscribed square.
            fineRow = 0; fineDrawn = fineInJob; fineInJob = 0;
            jobFineRadius = 0f;
            if (jobTerrain)
            {
                float dyF = Mathf.Max(0f, Mathf.Abs(cp.y - 512f) - 512f);
                float r2F = 960f * 960f * Mathf.Min(RenderManager.LevelOfDetailFactor2, 4f) - dyF * dyF;
                float rF = r2F > 0f ? Mathf.Min(FINE_RADIUS, (Mathf.Sqrt(r2F) - 80f) * 0.7071f) : 0f;
                if (rF >= FINE_CELL) jobFineRadius = rF;
            }
            jobStart = Stopwatch.GetTimestamp();
            generation++;
            for (int i = 0; i < CoreCount; i++) signals[i].Set();
        }

        // every frame, from Update: terrain, building shapes, resolution; fallback start if the hook is missing
        static bool terrainBefore = true, wasActive = true;

        public static void UpdateMainThread()
        {
            if (Settings.TerrainOccluder && !terrainBefore) RedoTerrain();
            if (Settings.Enabled && !wasActive) RedoTerrain();
            terrainBefore = Settings.TerrainOccluder; wasActive = Settings.Enabled;
            if (!Active || !Settings.Enabled) return;
            UpdateTerrain();
            ProcessRequests();
            // [revision 9] Procedural Objects: slow work in installments (search for large ones, model reading, checks)
            {
                Callback pl = PoJob;
                if (pl != null) { try { pl(); } catch (Exception e) { PoBroken(e); } }
            }
            if (running && jobFinished && jobFrame != Time.frameCount) Swap();
            int resolution = Mathf.Clamp(Settings.OcclusionResolution, 0, 2);
            if (RES_W[resolution] != W && !running) Allocate(resolution);
            if (Preview == null) { Preview = new Texture2D(W, H, TextureFormat.RGBA32, false); Preview.filterMode = FilterMode.Point; }
            if (!cameraHooked)
            {
                Camera cam = FindCamera();
                if (cam != null && !running) StartJob(cam, Time.frameCount, false);
            }
        }

        // ------------------------------------------------------------------ test preparation (once per frame)
        static int countedFrame = -1, countedMode;
        static int skipWait;

        // during rendering the frame comes from the camera hook (no Unity calls for every object)
        static int Prepare() { return Prepare(cameraHooked ? renderFrame : Time.frameCount); }

        static int Prepare(int f)
        {
            // called before the camera hook of this frame (Procedural Objects, in their Update):
            // pause, metro view and second camera of this frame are not decided yet. It answers without
            // storing anything, otherwise the decision taken here would stay valid for the whole frame.
            if (insideManager) frameCalls++;
            if (cameraHooked && renderFrame != f) return BeforeCamera(f);
            if (f == modeFrame)
            {
                // re-evaluated only if in this frame there is an exact calculation not yet used
                bool reevaluate = mode != 1 && jobFrame == f && running && (!waitedThisFrame || jobFinished);
                if (!reevaluate) return mode;
            }
            modeFrame = f;
            mode = 0;
            if (Active && Settings.Enabled && undergroundFrame != f)
            {
                if (jobFrame == f && running)
                {
                    if (!jobFinished && !waitedThisFrame)
                    {
                        waitedThisFrame = true;
                        if (skipWait > 0 && !Paused) skipWait--;   // the pause test always waits: it must measure
                        else
                        {
                            long t0 = Stopwatch.GetTimestamp();
                            bool arrived = done.WaitOne(MAX_WAIT_MS);
                            long dt = Stopwatch.GetTimestamp() - t0;
                            ticksWait += dt; frameWaitTicks += dt;
                            if (insideManager) frameWaitTicksInManager += dt;
                            // arrived past the limit: for 30 frames the game is no longer blocked waiting for it
                            // (only if the time has really run out: a signal left over from the previous calculation brings the wait
                            // back immediately without this calculation being late)
                            if (!jobFinished && !arrived) skipWait = 30;
                        }
                    }
                    if (jobFinished) Swap();
                }
                if (readValid && readFrame == f) mode = 1;
                else if (readValid && (jobFrame != f || waitedThisFrame) && IsCameraStill()) mode = 2;
                // terrain modified by the game after the calculation started: in this frame the calculation is not valid
                if (mode != 0 && Settings.TerrainOccluder && jobVersion != TerrainVersion()) mode = 0;
                if (mode != 0) { LightParameters(); UpdateViewVersion(); }
            currentFrame = f;
            diagFrame = list != null && listFrame == f;
            }
            // statistics: counts the best mode reached in the frame
            if (countedFrame != f) { countedFrame = f; countedMode = -1; }
            if (countedMode < 0 || Rank(mode) > Rank(countedMode))
            {
                if (countedMode == 1) exactFrames--; else if (countedMode == 2) staleFrames--; else if (countedMode == 0) emptyFrames--;
                if (mode == 1) exactFrames++; else if (mode == 2) staleFrames++; else emptyFrames++;
                countedMode = mode;
            }
            return mode;
        }

        // The game camera moves in LateUpdate (CameraController), AFTER the mods' Updates: in Update the
        // camera is still that of the previous frame, so "still" compared to the last buffer even while it is in
        // full motion, and objects were judged with the old view (they disappeared for one frame at the edges
        // of the screen and behind corners). It answers only if the camera was already still between the last two buffers.
        // The decision holds for the whole frame (a single reading of camera and lights, not one per object).
        static int BeforeCamera(int f)
        {
            if (frameBefore == f) { if (modeBefore == 2) mode = 2; return modeBefore; }
            frameBefore = f; modeBefore = 0;
            if (!Active || !Settings.Enabled) return 0;
            if (Paused || undergroundFrame == f - 1) return 0;   // previous frame paused, metro or second camera
            if (!readValid || !cameraWasStill || !IsCameraStill()) return 0;
            if (Settings.TerrainOccluder && jobVersion != TerrainVersion()) return 0;
            LightParameters();
            modeBefore = 2;
            mode = 2;   // buffer of the previous frame: the checks treat it as "old" (edges not certain)
            return 2;
        }

        static int Rank(int m) { return m == 1 ? 2 : (m == 2 ? 1 : 0); }

        // [revision 3] true if for this frame occlusion is already decided off (automatic pause, metro view,
        // second camera): Prepare would answer 0. Used by the hooks that do expensive work before Prepare
        // (interpolated position of citizens, mesh bounds of Procedural Objects...), which was wasted when paused.
        // Counts the object as Prepare would (needed for the draw cost measurement).
        public static bool IsOff()
        {
            if (!cameraHooked || undergroundFrame != renderFrame) return false;
            if (insideManager) frameCalls++;
            return true;
        }

        static int TerrainVersion() { return Interlocked.CompareExchange(ref terrainVersion, 0, 0); }

        static bool IsCameraStill()
        {
            Camera cam = FindCamera();
            if (cam == null) return false;
            if ((cam.transform.position - camPosRead).sqrMagnitude > TOLL_POS2) return false;
            if ((cam.transform.forward - forwardRead).sqrMagnitude > TOLL_DIR2) return false;
            Matrix4x4 pm = cam.projectionMatrix;
            return Mathf.Abs(pm[0, 0] - projXRead) < 1e-4f && Mathf.Abs(pm[1, 1] - projYRead) < 1e-4f && OccluderNear(cam) == nearRead;
        }

        static void LightParameters()
        {
            ReadLight();
            UpdateGround();   // [revision 29c]
        }

        static void ReadLight()
        {
            shadowsActive = false;
            shadowsUnknown = false;
            try
            {
                // with the day/night cycle disabled the game keeps the time at noon: m_isNightTime stays false
                night = SimulationManager.instance.m_isNightTime;
                simStopped = SimulationManager.instance.SimulationPaused;
                UpdateAreasNight();
                shadowDist = QualitySettings.shadowDistance;
                if (QualitySettings.shadows == ShadowQuality.Disable || shadowDist <= 0f) return;
                // The direction is read from the real light (sun, moon, or the scene "sun" if a mod replaces it).
                // If no light is usable but shadows are on, the direction is unknown: it stays conservative and
                // objects with their shadow within the shadow distance are not hidden.
                DayNightProperties dn = DayNightProperties.instance;
                bool unsure = false;
                Light l = null;
                if (dn != null) { l = Choose(dn.sunLightSource, ref unsure); if (l == null) l = Choose(dn.moonLightSource, ref unsure); }
                if (l == null) l = Choose(RenderSettings.sun, ref unsure);
                if (l == null)
                {
                    bool anyLit = dn != null && (IsLit(dn.sunLightSource) || IsLit(dn.moonLightSource)) || IsLit(RenderSettings.sun);
                    shadowsUnknown = unsure || !anyLit;
                    return;
                }
                Vector3 dir = l.transform.forward;
                float k = 1f / -dir.y;
                shadowX = dir.x * k; shadowZ = dir.z * k;
                shadowsActive = true;
            }
            catch (Exception ex) { Loading.LogOnce("light direction", ex); shadowsActive = false; shadowsUnknown = true; }   // [revision 28] unknown = conservative
        }

        // [revision 4] simulation paused: citizens and vehicles are still, so with a still camera the memories
        // (hidden / recently visible) also apply to them; they are tied to the box and the view, not to the object
        static bool simStopped;

        static bool IsLit(Light l) { return l != null && l.enabled && l.gameObject.activeInHierarchy; }

        static Light Choose(Light l, ref bool unsure)
        {
            if (!IsLit(l)) return null;
            if (l.shadows == LightShadows.None || l.intensity <= 0.001f) return null;   // casts no shadows: no problem
            float y = l.transform.forward.y;
            if (y > 0.02f) return null;                     // light from below the horizon
            if (y > -0.1f) { unsure = true; return null; }  // grazing sun: very long shadows, unusable direction
            return l;
        }

        // ------------------------------------------------------------------ building shapes: requests and analysis
        static void Request(int idx)
        {
            lock (requests)
            {
                if (requested[idx]) return;
                requested[idx] = true;
                requests.Enqueue(idx);
            }
        }

        // main thread: reads the models (it can only be done here) within ~2 ms per frame
        static void ProcessRequests()
        {
            long limit = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500;
            while (Stopwatch.GetTimestamp() < limit)
            {
                int idx;
                lock (requests)
                {
                    if (requests.Count == 0) return;
                    idx = requests.Dequeue();
                }
                try { PrepareAnalysis(idx); }
                catch (Exception ex) { Loading.LogOnce("building shape, reading", ex); infoOcc[idx] = EMPTY; }
            }
        }

        // reads a model (detailed or LOD); null if not readable
        static bool Read(BuildingInfoBase bi, bool lod, out Vector3[] v, out int[] t)
        {
            v = null; t = null;
            try
            {
                if (!lod)
                {
                    Mesh m = bi.m_mesh;
                    if (m != null && m.isReadable) { v = m.vertices; t = m.triangles; }
                }
                else
                {
                    if (bi.m_lodMeshData != null && bi.m_lodMeshData.m_vertices != null && bi.m_lodMeshData.m_triangles != null)
                    { v = bi.m_lodMeshData.m_vertices; t = bi.m_lodMeshData.m_triangles; }
                    else if (bi.m_lodMesh != null && bi.m_lodMesh.isReadable) { v = bi.m_lodMesh.vertices; t = bi.m_lodMesh.triangles; }
                }
            }
            catch (Exception) { v = null; t = null; }
            return v != null && t != null && v.Length > 0 && t.Length >= 3;
        }

        // merges several parts into a single model (the secondary parts moved with their matrix)
        sealed class Union
        {
            public List<Vector3> v = new List<Vector3>();
            public List<int> t = new List<int>();
            public void Add(Vector3[] vv, int[] tt, bool withMatrix, Matrix4x4 mat)
            {
                int b = v.Count;
                for (int i = 0; i < vv.Length; i++) v.Add(withMatrix ? mat.MultiplyPoint3x4(vv[i]) : vv[i]);
                for (int i = 0; i < tt.Length; i++) t.Add(tt[i] + b);
            }
        }

        // Parts of a building that the game ALWAYS draws: the main model and the sub-models without conditions
        // (for example the roof made as a separate model and placed on top of the house).
        static bool Compose(BuildingInfo info, bool lod, Union u, ref bool usedLod) { return Compose(info, lod, u, ref usedLod, null); }

        // variants != null: the sub-models with conditions are set aside (one per variant)
        static bool Compose(BuildingInfo info, bool lod, Union u, ref bool usedLod, Analysis variants)
        {
            Vector3[] v; int[] t;
            if (Read(info, lod, out v, out t)) u.Add(v, t, false, Matrix4x4.identity);
            else if (!lod && Read(info, true, out v, out t)) { u.Add(v, t, false, Matrix4x4.identity); usedLod = true; }
            else return false;
            if (info.m_subMeshes != null)
                foreach (BuildingInfo.MeshInfo sm in info.m_subMeshes)
                {
                    if (sm == null || sm.m_subInfo == null || sm.m_followTerrain) continue;
                    bool conditional = sm.m_flagsRequired != Building.Flags.None || sm.m_flagsForbidden != Building.Flags.None
                                     || sm.m_flagsRequired2 != Building.Flags2.None || sm.m_flagsForbidden2 != Building.Flags2.None;
                    if (conditional)
                    {
                        if (variants != null && !lod)
                        {
                            if (Read(sm.m_subInfo, false, out v, out t))
                            {
                                Vector3[] vv = new Vector3[v.Length];
                                for (int i = 0; i < v.Length; i++) vv[i] = sm.m_matrix.MultiplyPoint3x4(v[i]);
                                variants.varV.Add(vv); variants.varT.Add(t);
                                variants.varF.Add(new int[] { (int)sm.m_flagsRequired, (int)sm.m_flagsForbidden, (int)sm.m_flagsRequired2, (int)sm.m_flagsForbidden2 });
                            }
                            else variants.lodOnly = true;   // used here as a "variant unreadable" signal
                        }
                        continue;
                    }
                    if (Read(sm.m_subInfo, lod, out v, out t)) u.Add(v, t, true, sm.m_matrix);
                    else if (!lod && Read(sm.m_subInfo, true, out v, out t)) { u.Add(v, t, true, sm.m_matrix); usedLod = true; }
                    // an unreadable part is skipped: the building will come out more "open" (conservative)
                }
            // Buildings made of several pieces (m_subBuildings: Duomo, stations, complexes): each piece alone is open
            // (nave without facade, dome without drum...). They are analyzed TOGETHER with the main building, in the
            // relative position the game uses (BuildingAI.UpdateSubBuilding: local position, angle in degrees around
            // "down"). Only one level (pieces of pieces are rare) and only the parts without conditions.
            if (info.m_subBuildings != null)
                foreach (BuildingInfo.SubInfo sb in info.m_subBuildings)
                {
                    if (sb == null || sb.m_buildingInfo == null || sb.m_buildingInfo == info) continue;
                    BuildingInfo si = sb.m_buildingInfo;
                    Matrix4x4 mt = Matrix4x4.TRS(sb.m_position, Quaternion.AngleAxis(sb.m_angle, Vector3.down), Vector3.one);
                    if (Read(si, lod, out v, out t)) u.Add(v, t, true, mt);
                    else if (!lod && Read(si, true, out v, out t)) { u.Add(v, t, true, mt); usedLod = true; }
                    else continue;
                    if (si.m_subMeshes != null)
                        foreach (BuildingInfo.MeshInfo sm in si.m_subMeshes)
                        {
                            if (sm == null || sm.m_subInfo == null || sm.m_followTerrain) continue;
                            if (sm.m_flagsRequired != Building.Flags.None || sm.m_flagsForbidden != Building.Flags.None
                                || sm.m_flagsRequired2 != Building.Flags2.None || sm.m_flagsForbidden2 != Building.Flags2.None) continue;
                            if (Read(sm.m_subInfo, lod, out v, out t)) u.Add(v, t, true, mt * sm.m_matrix);
                            else if (!lod && Read(sm.m_subInfo, true, out v, out t)) { u.Add(v, t, true, mt * sm.m_matrix); usedLod = true; }
                        }
                }
            return true;
        }

        static int Bit(int x) { int n = 0; while (x != 0) { x &= x - 1; n++; } return n; }

        static bool AreComplementary(List<int[]> f)
        {
            for (int i = 0; i < f.Count; i++)
            {
                int[] a = f[i];
                if (Bit(a[0]) + Bit(a[1]) + Bit(a[2]) + Bit(a[3]) != 1) continue;
                for (int j = 0; j < f.Count; j++)
                {
                    int[] b = f[j];
                    if (j != i && b[0] == a[1] && b[1] == a[0] && b[2] == a[3] && b[3] == a[2]) return true;
                }
            }
            return false;
        }

        static int nonOccluders;
        // [revision 9] the part that looks at the material, also used for Procedural Objects (PoCull)
        public static bool MaterialDoesNotCover(Material mt)
        {
            if ((object)mt != null && mt.shader != null)
            {
                string sn = mt.shader.name ?? "";
                if (sn.IndexOf("Fence", StringComparison.OrdinalIgnoreCase) >= 0 || sn.IndexOf("Invisible", StringComparison.OrdinalIgnoreCase) >= 0
                    || sn.IndexOf("Transparent", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                // [revision 19] removed the rules "without main texture" and "color with zero alpha": the solid shaders of
                // buildings do not use the color alpha, and a missing texture is drawn anyway (gray). They excluded
                // real buildings (151 types in the user's city). The truly invisible ones (PPG parks without a model, placeholders
                // with few triangles) stay excluded by the other rules; special cases go in never_occluders.txt
            }
            return false;
        }

        // [revision 19] reason for the exclusion, for excluded_buildings.csv (diagnostics only)
        static string MaterialReason(Material mt)
        {
            if ((object)mt == null) return "no material";
            if (mt.shader == null) return "no shader";
            return "see-through shader " + (mt.shader.name ?? "?");
        }

        // [revision 19] USER LIST: never_occluders.txt in the data folder, one name (or part of a name)
        // per line, case-insensitive; lines starting with # are comments. Buildings and Procedural Objects whose
        // name contains one of those lines never act as occluders (assets with transparent parts the mod cannot
        // recognize, for example twigs on the ground with a tall invisible volume)
        static string[] neverOccluders = new string[0];
        static void LoadNeverOccluders()
        {
            try
            {
                // [revision 33] the folder is asked for here: in the first city after the start of the game this runs before Activate
                // has set modFolder, and the list was ignored
                string c = Settings.DataFolder();
                Directory.CreateDirectory(c);
                string f = Path.Combine(c, "never_occluders.txt");
                if (!File.Exists(f))
                    File.WriteAllText(f, "# More FPS: assets that must never hide what is behind them.\n# One name (or part of a name) per line, case-insensitive. Lines starting with # are ignored.\n# Applies to buildings and Procedural Objects from the next city load.\n");
                List<string> l = new List<string>();
                foreach (string r in File.ReadAllLines(f))
                {
                    string t = r.Trim();
                    if (t.Length > 0 && !t.StartsWith("#")) l.Add(t.ToLowerInvariant());
                }
                neverOccluders = l.ToArray();
            }
            catch (Exception ex) { Loading.LogOnce("never_occluders.txt", ex); }   // [revision 39] the list read before stays
        }
        public static bool IsNeverOccluder(string name)
        {
            if (name == null || neverOccluders.Length == 0) return false;
            string n = name.ToLowerInvariant();
            for (int i = 0; i < neverOccluders.Length; i++) if (n.IndexOf(neverOccluders[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        static string excludedFile;
        static void LogExcluded(BuildingInfo info, string reason)
        {
            if (!Settings.Diagnostics) return;
            try
            {
                lock (shapesLock)
                {
                    if (modFolder == null) return;
                    if (excludedFile == null)
                    {
                        excludedFile = Path.Combine(modFolder, "excluded_buildings.csv");
                        File.WriteAllText(excludedFile, "building;reason\n");
                    }
                    File.AppendAllText(excludedFile, (info.name ?? "?").Replace(';', ',') + ";" + reason + "\n");
                }
            }
            catch (Exception) { }
        }

        // sub-models or sub-buildings with a real model (at least 20 triangles)
        static bool HasParts(BuildingInfo info)
        {
            if (info.m_subMeshes != null)
                foreach (BuildingInfo.MeshInfo sm in info.m_subMeshes)
                    if (sm != null && sm.m_subInfo != null && !sm.m_followTerrain && IsRealModel(sm.m_subInfo.m_mesh)) return true;
            if (info.m_subBuildings != null)
                foreach (BuildingInfo.SubInfo sb in info.m_subBuildings)
                    if (sb != null && sb.m_buildingInfo != null && sb.m_buildingInfo != info && IsRealModel(sb.m_buildingInfo.m_mesh)) return true;
            return false;
        }

        static bool IsRealModel(Mesh me)
        {
            if ((object)me == null) return false;
            try
            {
                if (me.isReadable) { int[] t = me.triangles; return t != null && t.Length >= 20 * 3; }
                return me.vertexCount >= 24;
            }
            catch (Exception) { return false; }
        }

        static bool DoesNotCover(BuildingInfo info)
        {
            try
            {
                if (MaterialDoesNotCover(info.m_material)) return true;
                Mesh me = info.m_mesh;
                if ((object)me != null && me.isReadable)
                {
                    int[] t = me.triangles;
                    // [revision 21] tiny main model but real building made of sub-models (variants, pieces)
                    // or of sub-buildings (Capitol): it is not a placeholder, it must be analyzed with its parts (Compose).
                    // Before they were discarded: R69 Tamurakoma, Prague Office, Boley's, Chatsworth, Osborne, Capitol...
                    if (t != null && t.Length > 0 && t.Length < 20 * 3 && !HasParts(info)) return true;
                }
            }
            // [revision 39] a model that cannot be read hides nothing
            catch (Exception ex) { Loading.LogOnce("model of a building", ex); return true; }
            return false;
        }

        static void PrepareAnalysis(int idx)
        {
            BuildingInfo info = PrefabCollection<BuildingInfo>.GetPrefab((uint)idx);
            if (info == null || info.m_generatedInfo == null) { infoOcc[idx] = EMPTY; return; }
            // buildings that do not really occlude: invisible models or placeholders (people generators in parks, empty
            // lots, markers: very few triangles) and models with "cutout" shaders (fences, hedges, scaffolding: you
            // see through them). As occluders they would hide what is behind a volume that cannot be seen.
            if (DoesNotCover(info))
            {
                infoOcc[idx] = EMPTY; nonOccluders++;
                string reason;
                try { reason = MaterialDoesNotCover(info.m_material) ? MaterialReason(info.m_material) : "under 20 triangles"; }
                catch (Exception) { reason = "unreadable model"; }
                LogExcluded(info, reason);
                return;
            }
            if (IsNeverOccluder(info.name)) { infoOcc[idx] = EMPTY; nonOccluders++; LogExcluded(info, "in never_occluders.txt"); return; }   // [revision 19]
            Union u1 = new Union();
            bool usedLod = false;
            Analysis variants = new Analysis();
            if (!Compose(info, false, u1, ref usedLod, variants))
            {
                // nothing to read: fallback box from the game bounds.
                // [revision 11] but only if the game really draws a real model. Buildings without their own model
                // (Park People Generator "PPG INVISIBLE 1x1/2x2/3x3": the package contains only the BuildingInfo, no
                // mesh) and placeholders with an unreadable model of few vertices cover nothing: before they became
                // a solid box as large as the lot.
                Mesh mm = info.m_mesh;
                bool realLod = (info.m_lodMeshData != null && info.m_lodMeshData.m_vertices != null && info.m_lodMeshData.m_vertices.Length >= 24)
                    || ((object)info.m_lodMesh != null && info.m_lodMesh.vertexCount >= 24);
                if (((object)mm == null && !realLod) || ((object)mm != null && mm.vertexCount < 24 && !realLod) || (object)info.m_material == null)
                { infoOcc[idx] = EMPTY; nonOccluders++; LogExcluded(info, "no model drawn"); return; }
                unreadableCount++;
                Vector3 gmn = info.m_generatedInfo.m_min, gmx = info.m_generatedInfo.m_max;
                // game bounds restricted to those of the model, if present (the lot bounds can be larger)
                if ((object)mm != null)
                {
                    Bounds mb = mm.bounds;
                    gmn = Vector3.Max(gmn, mb.min); gmx = Vector3.Min(gmx, mb.max);
                    if (gmx.x - gmn.x < 6f || gmx.z - gmn.z < 6f || gmx.y - Mathf.Max(gmn.y, 0f) < 6f) { infoOcc[idx] = EMPTY; return; }
                }
                infoOcc[idx] = new OccInfo { mnx = gmn.x, mny = Mathf.Max(gmn.y, 0f), mnz = gmn.z, mxx = gmx.x, mxy = gmx.y, mxz = gmx.z, lod = info.m_minLodDistance, fallback = true, info = info };
                return;
            }
            if (usedLod) unreadableCount++;
            // bounds from the real set of parts
            // too many variants: they are not used (it stays conservative with the base model only)
            // An unreadable variant would make the intersection unsafe: in that case only the base model is used
            // (adding parts can only increase the interior, so the base alone is always conservative)
            if (variants.varV.Count > 6 || variants.lodOnly) { variants.varV.Clear(); variants.varT.Clear(); variants.varF.Clear(); }
            // The base model ALONE is also a possible state (no condition satisfied), unless two
            // variants are complementary on a single flag (one requires it, the other forbids it: one of the two is always present).
            // Without this, a wing or a floor that appears only with a certain flag would act as an occluder even when missing.
            if (variants.varV.Count > 0 && !AreComplementary(variants.varF))
            {
                variants.varV.Insert(0, new Vector3[0]); variants.varT.Insert(0, new int[0]); variants.varF.Insert(0, new int[4]);
            }
            Vector3 mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), mx = -mn;
            foreach (Vector3 p in u1.v) { mn = Vector3.Min(mn, p); mx = Vector3.Max(mx, p); }
            foreach (Vector3[] vv in variants.varV) foreach (Vector3 p in vv) { mn = Vector3.Min(mn, p); mx = Vector3.Max(mx, p); }
            float baseY = Mathf.Max(mn.y, 0f);
            if (mx.y - baseY < 6f || mx.x - mn.x < 6f || mx.z - mn.z < 6f) { infoOcc[idx] = EMPTY; return; }
            OccInfo oi = new OccInfo { mnx = mn.x, mny = baseY, mnz = mn.z, mxx = mx.x, mxy = mx.y, mxz = mx.z, lod = info.m_minLodDistance, info = info };
            Analysis a = new Analysis { idx = idx, oi = oi, v1 = u1.v.ToArray(), t1 = u1.t.ToArray(), gen = shapesGen,
                                      name = info.name + (usedLod ? " [partly LOD]" : "") + (variants.varV.Count > 0 ? " [variants " + variants.varV.Count + "]" : ""), lodOnly = usedLod };
            a.varV = variants.varV; a.varT = variants.varT;
            if (!usedLod)
            {
                Union u2 = new Union();
                bool dummy = false;
                if (Compose(info, true, u2, ref dummy)) { a.v2 = u2.v.ToArray(); a.t2 = u2.t.ToArray(); }
            }
            lock (toAnalyze) toAnalyze.Enqueue(a);
            analysisSignal.Set();
        }

        static void AnalysisLoop()
        {
            while (true)
            {
                analysisSignal.WaitOne();
                while (true)
                {
                    Analysis a = null;
                    PoAnalysis ap = null;
                    lock (toAnalyze)
                    {
                        if (toAnalyze.Count > 0) a = toAnalyze.Dequeue();
                    }
                    // [revision 9] Procedural Objects shapes only when no buildings are queued
                    if (a == null)
                        lock (toAnalyzePo)
                        {
                            if (toAnalyzePo.Count > 0) ap = toAnalyzePo.Dequeue();
                        }
                    if (a == null && ap == null) break;
                    if (ap != null)
                    {
                        Interlocked.Increment(ref analyzingPo);
                        try { AnalyzePo(ap); }
                        catch (Exception ex) { Loading.LogOnce("Procedural Object shape", ex); ap.f.sc = null; ap.f.state = 1; }
                        finally { Interlocked.Decrement(ref analyzingPo); }
                        continue;
                    }
                    Interlocked.Increment(ref analyzing);
                    try { Analyze(a); }
                    catch (Exception ex) { Loading.LogOnce("building shape", ex); lock (requests) if (a.gen == shapesGen) infoOcc[a.idx] = EMPTY; }
                    finally { Interlocked.Decrement(ref analyzing); }
                }
            }
        }

        sealed class MeshF { public float[] x, y, z; public int[] t; public int nt; }

        static MeshF Convert(Vector3[] v, int[] t)
        {
            if (v == null || t == null || v.Length == 0 || t.Length < 3) return null;
            int n = v.Length;
            MeshF m = new MeshF { x = new float[n], y = new float[n], z = new float[n], t = t, nt = t.Length / 3 };
            for (int i = 0; i < n; i++) { m.x[i] = v[i].x; m.y[i] = v[i].y; m.z[i] = v[i].z; }
            for (int i = 0; i < m.nt * 3; i++) if (t[i] < 0 || t[i] >= n) return null;
            return m;
        }

        // shape log: to understand which buildings act as occluders and how much
        static readonly object shapesLock = new object();
        static string shapesFile;
        static volatile string modFolder;

        static float Volume(float[] sc)
        {
            float v = 0f;
            if (sc != null) for (int i = 0; i + 5 < sc.Length; i += 6) v += (sc[i + 3] - sc[i]) * (sc[i + 4] - sc[i + 1]) * (sc[i + 5] - sc[i + 2]);
            return v;
        }

        static void LogShape(Analysis a, MeshF m1, MeshF m2)
        {
            try
            {
                OccInfo oi = a.oi;
                float vol = (oi.mxx - oi.mnx) * (oi.mxy - oi.mny) * (oi.mxz - oi.mnz);
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                string r = (a.name ?? "?").Replace(';', ',') + ";" + m1.nt + ";" + (m2 != null ? m2.nt.ToString() : "-") + ";"
                    + (oi.mxx - oi.mnx).ToString("0.0", ci) + "x" + (oi.mxz - oi.mnz).ToString("0.0", ci) + "x" + (oi.mxy - oi.mny).ToString("0.0", ci) + ";"
                    + (oi.nearBoxes != null ? oi.nearBoxes.Length / 6 : 0) + ";" + (100f * Volume(oi.nearBoxes) / Math.Max(vol, 1f)).ToString("0", ci) + ";"
                    + (oi.farBoxes != null ? oi.farBoxes.Length / 6 : 0) + ";" + (100f * Volume(oi.farBoxes) / Math.Max(vol, 1f)).ToString("0", ci) + ";" + oi.lod.ToString("0", ci)
                    + ";" + (oi.interior >= 0f ? oi.interior.ToString("0", ci) : "-");
                lock (shapesLock)
                {
                    if (shapesFile == null)
                    {
                        if (modFolder == null) return;
                        shapesFile = Path.Combine(modFolder, "building_shapes.csv");
                        File.WriteAllText(shapesFile, "building;triangles;lod_triangles;size;boxes;filled_volume_pct;lod_boxes;lod_volume_pct;lod_distance;interior_covered_pct\n");
                    }
                    File.AppendAllText(shapesFile, r + "\n");
                }
            }
            catch (Exception) { }
        }

        // diagnostics: models that give little or no occlusion are saved as .obj (at most 25) to study them
        static int objSaved, objSmall;

        static void SaveObjIfPoor(Analysis a, MeshF m)
        {
            try
            {
                OccInfo oi = a.oi;
                float vol = (oi.mxx - oi.mnx) * (oi.mxy - oi.mny) * (oi.mxz - oi.mnz);
                if (Volume(oi.nearBoxes) > 0.2f * vol) return;
                // buildings with a footprint below 30 x 30 m: only the first 20; large ones (Duomo, palaces, stations) up to 60 in total
                bool large = (oi.mxx - oi.mnx) * (oi.mxz - oi.mnz) > 900f;
                if (!large && Interlocked.Increment(ref objSmall) > 20) return;
                if (modFolder == null || Interlocked.Increment(ref objSaved) > 60) return;
                string dir = Path.Combine(modFolder, "debug_models");
                Directory.CreateDirectory(dir);
                string name = a.name ?? "unnamed";
                foreach (char ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append("# ").Append(a.name).Append("  boxes ").Append(oi.nearBoxes != null ? oi.nearBoxes.Length / 6 : 0).Append('\n');
                for (int i = 0; i < m.x.Length; i++)
                    sb.Append("v ").Append(m.x[i].ToString("0.###", ci)).Append(' ').Append(m.y[i].ToString("0.###", ci)).Append(' ').Append(m.z[i].ToString("0.###", ci)).Append('\n');
                for (int t = 0; t + 2 < m.nt * 3; t += 3)
                    sb.Append("f ").Append(m.t[t] + 1).Append(' ').Append(m.t[t + 1] + 1).Append(' ').Append(m.t[t + 2] + 1).Append('\n');
                File.WriteAllText(Path.Combine(dir, name + ".obj"), sb.ToString());
            }
            catch (Exception) { }
        }

        // ---- building interior: VISIBILITY method (Fable). The interior is what cannot be seen from any of ~200
        // directions (plus refinements where needed) through the real triangles of the model. Openings up to 2 m count as
        // closed (user's choice: gaining fps matters; windows and narrow porticoes do not empty the building).
        // Then: largest boxes, growth up to the walls, check that no grown face can be seen.
        const float CLOSED_OPENING = 2f;
        const int SHAPES_VERSION = 3;   // changes if the method changes: invalidates the memory on disk ([revision 24] boxes by visible surface)

        static OccMesh.Vis NewVis()
        {
            OccMesh.Vis v = new OccMesh.Vis();
            v.closedOpening = CLOSED_OPENING;
            return v;
        }

        static bool[] InteriorOf(OccInfo oi, MeshF m, out OccMesh.Grid g, out OccMesh.Vis view)
        {
            g = OccMesh.NewGrid(oi.mnx, oi.mny, oi.mnz, oi.mxx, oi.mxy, oi.mxz);
            view = NewVis();
            return OccMesh.VisibleInterior(g, m.x, m.y, m.z, m.t, m.nt, view);
        }

        // [revision 24] maximum boxes per building, by footprint. Before 8 (16 above 1600 m2): in the user's
        // city 198 buildings out of 1009 reached the limit, 131 of them with less than half of the volume covered (the most
        // limited were the medium ones, 400-1600 m2). The stop criterion (3% of the first) avoids crumbs.
        static int CountBoxes(OccMesh.Grid g)
        {
            float footprint = (g.nx * g.dx) * (g.nz * g.dz);
            return footprint > 1600f ? 32 : (footprint > 400f ? 20 : 12);
        }

        // ---- shape memory on disk: the calculation is heavy (tenths of a second, seconds for monuments) and is done
        // only once per model. Key = hash of vertices, triangles, variants and LOD + method version.
        static ulong Fingerprint(Analysis a)
        {
            ulong h = 1469598103934665603UL;
            h = Mix(h, SHAPES_VERSION); h = Mix(h, a.lodOnly ? 1 : 0); h = Mix(h, 2);   // (2 = visibility method; value kept so as not to invalidate shapes already saved)
            h = MixMesh(h, a.v1, a.t1);
            h = Mix(h, a.varV.Count);
            for (int k = 0; k < a.varV.Count; k++) h = MixMesh(h, a.varV[k], a.varT[k]);
            h = MixMesh(h, a.v2, a.t2);
            OccInfo oi = a.oi;
            h = MixF(h, oi.mnx); h = MixF(h, oi.mxx); h = MixF(h, oi.mny);
            h = MixF(h, oi.mxy); h = MixF(h, oi.mnz); h = MixF(h, oi.mxz);
            return h;
        }
        static ulong MixF(ulong h, float f) { return Mix(h, BitConverter.ToInt32(BitConverter.GetBytes(f), 0)); }
        static ulong Mix(ulong h, int x) { unchecked { for (int b = 0; b < 4; b++) { h ^= (byte)(x >> (8 * b)); h *= 1099511628211UL; } } return h; }
        static ulong MixMesh(ulong h, Vector3[] v, int[] t)
        {
            if (v == null || t == null) return Mix(h, -1);
            h = Mix(h, v.Length); h = Mix(h, t.Length);
            for (int i = 0; i < v.Length; i++)
            {
                h = Mix(h, (int)Math.Round(v[i].x * 1000f)); h = Mix(h, (int)Math.Round(v[i].y * 1000f)); h = Mix(h, (int)Math.Round(v[i].z * 1000f));
            }
            for (int i = 0; i < t.Length; i++) h = Mix(h, t[i]);
            return h;
        }

        // A SINGLE file (shape_cache.bin): read entirely once at startup, on an analysis thread, then new shapes are
        // appended at the end. Record: hash, version, near boxes, far boxes. A damaged record (game closed
        // while writing) stops the reading there: what follows is recomputed.
        static readonly object cacheLock = new object();
        static Dictionary<ulong, float[][]> memory;

        static string ShapeCacheFile()
        {
            if (modFolder == null) return null;
            return Path.Combine(modFolder, "shape_cache.bin");
        }

        static void LoadShapeCache()
        {
            lock (cacheLock)
            {
                if (memory != null) return;
                memory = new Dictionary<ulong, float[][]>();
                string f = ShapeCacheFile();
                if (f == null) return;
                long goodBytes = 0;
                int oldOnes = 0;
                try
                {
                    if (File.Exists(f))
                        using (BinaryReader r = new BinaryReader(File.OpenRead(f)))
                        {
                            long len = r.BaseStream.Length;
                            while (r.BaseStream.Position < len)
                            {
                                try
                                {
                                    ulong h = r.ReadUInt64();
                                    int ver = r.ReadInt32();
                                    float[] nearBoxes = ReadBoxes(r), farBoxes = ReadBoxes(r);
                                    if (ver == SHAPES_VERSION && nearBoxes != null)
                                    {
                                        if (memory.ContainsKey(h)) oldOnes++;
                                        memory[h] = new float[][] { nearBoxes, farBoxes };
                                    }
                                    else oldOnes++;
                                    goodBytes = r.BaseStream.Position;
                                }
                                catch (Exception) { break; }
                            }
                        }
                    // damaged tail: it is cut, so new records are appended after the last good one
                    if (File.Exists(f) && new FileInfo(f).Length != goodBytes)
                        using (FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Write)) fs.SetLength(goodBytes);
                }
                catch (Exception ex) { Loading.LogOnce("shape cache, reading", ex); }
                // [revision 24] the file is written only by appending at the end: shapes from old versions of the method (and any
                // duplicates) stayed forever. If there are any, the file is rewritten with only the valid shapes.
                if (oldOnes > 0) RewriteShapeCache(f);
            }
        }

        // to be called with cacheLock held: new file alongside, then it replaces the old one (if something goes wrong the old
        // one stays, and it works anyway)
        static void RewriteShapeCache(string f)
        {
            string tmp = f + ".tmp";
            try
            {
                using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                using (BinaryWriter w = new BinaryWriter(fs))
                    foreach (KeyValuePair<ulong, float[][]> kv in memory)
                    {
                        w.Write(kv.Key); w.Write(SHAPES_VERSION);
                        WriteBoxes(w, kv.Value[0]); WriteBoxes(w, kv.Value[1]);
                    }
                File.Delete(f);
                File.Move(tmp, f);
            }
            catch (Exception ex) { Loading.LogOnce("shape cache, rewriting", ex); try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { } }
        }

        static bool ReadShapeCache(ulong h, OccInfo oi)
        {
            LoadShapeCache();
            float[][] e;
            lock (cacheLock)
            {
                if (!memory.TryGetValue(h, out e)) return false;
                // damaged but readable file: a box outside the model bounds would cover things in view -> it is recomputed
                if (!BoxesInside(e[0], oi) || !BoxesInside(e[1], oi)) { memory.Remove(h); return false; }
            }
            oi.nearBoxes = (float[])e[0].Clone(); oi.farBoxes = e[1] != null ? (float[])e[1].Clone() : null;
            return true;
        }
        static bool BoxesInside(float[] a, OccInfo oi)
        {
            if (a == null) return true;
            const float M = 0.6f;
            for (int i = 0; i + 5 < a.Length; i += 6)
                if (!(a[i] <= a[i + 3] && a[i + 1] <= a[i + 4] && a[i + 2] <= a[i + 5])
                    || a[i] < oi.mnx - M || a[i + 3] > oi.mxx + M || a[i + 1] < oi.mny - M || a[i + 4] > oi.mxy + M || a[i + 2] < oi.mnz - M || a[i + 5] > oi.mxz + M) return false;
            return true;
        }
        static float[] ReadBoxes(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            if (n > 6 * 64 || n % 6 != 0) throw new IOException("damaged cache");
            float[] a = new float[n];
            for (int i = 0; i < n; i++) { a[i] = r.ReadSingle(); if (float.IsNaN(a[i]) || float.IsInfinity(a[i])) throw new IOException("damaged cache"); }
            return a;
        }
        static void WriteShapeCache(ulong h, OccInfo oi)
        {
            LoadShapeCache();
            lock (cacheLock)
            {
                if (oi.nearBoxes == null || memory.ContainsKey(h)) return;
                memory[h] = new float[][] { (float[])oi.nearBoxes.Clone(), oi.farBoxes != null ? (float[])oi.farBoxes.Clone() : null };
                Add(h, oi.nearBoxes, oi.farBoxes);
            }
        }
        // to be called with cacheLock held
        static void Add(ulong h, float[] nearBoxes, float[] farBoxes)
        {
            try
            {
                string f = ShapeCacheFile();
                if (f == null) return;
                using (FileStream fs = new FileStream(f, FileMode.Append, FileAccess.Write))
                using (BinaryWriter w = new BinaryWriter(fs))
                {
                    w.Write(h); w.Write(SHAPES_VERSION);
                    WriteBoxes(w, nearBoxes); WriteBoxes(w, farBoxes);
                }
            }
            catch (Exception ex) { Loading.LogOnce("shape cache, writing", ex); }
        }
        static void WriteBoxes(BinaryWriter w, float[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++) w.Write(a[i]);
        }

        static int fromCache, analyzing;

        public static void CountShapes(out int doneShapes, out int queue, out int fromDiskCount)
        {
            doneShapes = analyzedCount; fromDiskCount = fromCache;
            int c;
            lock (requests) c = requests.Count;
            lock (toAnalyze) c += toAnalyze.Count;
            queue = c + Thread.VolatileRead(ref analyzing);
        }

        static void Analyze(Analysis a)
        {
            OccInfo oi = a.oi;
            MeshF m1 = Convert(a.v1, a.t1);
            if (m1 == null) { lock (requests) if (a.gen == shapesGen) infoOcc[a.idx] = EMPTY; return; }
            MeshF m2 = Convert(a.v2, a.t2);
            ulong fingerprint = 0;
            try { fingerprint = Fingerprint(a); } catch (Exception) { fingerprint = 0; }
            if (fingerprint != 0 && ReadShapeCache(fingerprint, oi))
            {
                lock (requests) { if (a.gen != shapesGen) return; infoOcc[a.idx] = oi; }   // [revision 28]
                if (Settings.Diagnostics) LogShape(a, m1, m2);
                if (oi.farBoxes == null) Interlocked.Increment(ref noLod);
                Interlocked.Increment(ref analyzedCount);
                Interlocked.Increment(ref fromCache);
                return;
            }
            OccMesh.Grid g;
            OccMesh.Vis vis1;
            bool[] d1;
            // for the final check: every model the game can draw (base, base + each variant)
            List<MeshF> models = new List<MeshF>(); List<OccMesh.Vis> views = new List<OccMesh.Vis>();
            MeshF merged = m1;
            if (a.varV.Count == 0)
            {
                d1 = InteriorOf(oi, m1, out g, out vis1);
                models.Add(m1); views.Add(vis1);
            }
            else
            {
                // valid for ANY variant: only the interior common to "base + variant" for every variant is kept
                d1 = null; g = null;
                List<Vector3> tv = new List<Vector3>(a.v1); List<int> tt = new List<int>(a.t1);
                for (int k = 0; k < a.varV.Count; k++)
                {
                    Union u = new Union();
                    u.Add(a.v1, a.t1, false, Matrix4x4.identity);
                    u.Add(a.varV[k], a.varT[k], false, Matrix4x4.identity);
                    MeshF mk = Convert(u.v.ToArray(), u.t.ToArray());
                    if (mk == null) mk = m1;   // variant with broken indices: only the base model counts (conservative)
                    OccMesh.Grid gk;
                    OccMesh.Vis vk;
                    bool[] dk = InteriorOf(oi, mk, out gk, out vk);
                    if (d1 == null) { d1 = dk; g = gk; }
                    else for (int i = 0; i < d1.Length; i++) d1[i] = d1[i] && dk[i];
                    models.Add(mk); views.Add(vk);
                    int b = tv.Count;
                    tv.AddRange(a.varV[k]);
                    foreach (int x in a.varT[k]) tt.Add(x + b);
                    if (a.gen != shapesGen) return;
                }
                if (d1 == null) { d1 = InteriorOf(oi, m1, out g, out vis1); models.Add(m1); views.Add(vis1); }
                MeshF mt = Convert(tv.ToArray(), tt.ToArray());
                if (mt != null) merged = mt;
            }
            if (a.gen != shapesGen) return;
            int maxBoxes = CountBoxes(g);
            float[] core = OccMesh.MaximalBoxes(g, d1, 2f, maxBoxes);
            if (Settings.Diagnostics)
            {
                // [revision 24] how much of the interior the chosen boxes cover (they are disjoint, before growth)
                int nInt = 0;
                for (int i = 0; i < d1.Length; i++) if (d1[i]) nInt++;
                if (nInt > 0) oi.interior = 100f * Volume(core) / (nInt * g.dx * g.dy * g.dz);
            }
            // growth stops at the first surface of ANY variant; then the check on every model moves
            // back the grown faces that would be visible
            float[] grownBoxes = (float[])core.Clone();
            OccMesh.Grow(grownBoxes, merged.x, merged.y, merged.z, merged.t, merged.nt, g);
            for (int k = 0; k < models.Count; k++)
            {
                int ta, sa;
                MeshF mk = models[k];
                grownBoxes = OccMesh.Verify(core, grownBoxes, g, mk.x, mk.y, mk.z, mk.t, mk.nt, views[k], out ta, out sa);
            }
            oi.nearBoxes = grownBoxes;
            if (a.lodOnly)
            {
                // the LOD is an approximation of the real model: half a meter of margin toward the inside
                float[] v = (float[])oi.nearBoxes.Clone();
                for (int i = 0; i + 5 < v.Length; i += 6)
                {
                    v[i] += 0.5f; v[i + 2] += 0.5f; v[i + 3] -= 0.5f; v[i + 5] -= 0.5f; v[i + 4] -= 0.5f;
                    if (v[i + 3] <= v[i]) { v[i + 3] = v[i]; v[i + 4] = v[i + 1]; }
                    if (v[i + 5] <= v[i + 2]) { v[i + 5] = v[i + 2]; v[i + 4] = v[i + 1]; }
                }
                oi.farBoxes = v;
                m2 = null;
            }
            if (m2 != null)
            {
                OccMesh.Grid g2;
                OccMesh.Vis vis2;
                bool[] d2 = InteriorOf(oi, m2, out g2, out vis2);
                for (int i = 0; i < d1.Length && i < d2.Length; i++) d2[i] = d2[i] && d1[i];
                float[] farBoxesNew = OccMesh.MaximalBoxes(g, d2, 2f, maxBoxes);
                // valid for both: grows only as far as both models reach
                float[] c1 = (float[])farBoxesNew.Clone(), c2 = (float[])farBoxesNew.Clone();
                OccMesh.Grow(c1, merged.x, merged.y, merged.z, merged.t, merged.nt, g);
                OccMesh.Grow(c2, m2.x, m2.y, m2.z, m2.t, m2.nt, g2);
                float[] farBoxes = (float[])farBoxesNew.Clone();
                for (int i = 0; i + 5 < farBoxes.Length; i += 6)
                    for (int k = 0; k < 3; k++)
                    {
                        farBoxes[i + k] = Math.Max(c1[i + k], c2[i + k]);
                        farBoxes[i + 3 + k] = Math.Min(c1[i + 3 + k], c2[i + 3 + k]);
                    }
                int ta, sa;
                farBoxes = OccMesh.Verify(farBoxesNew, farBoxes, g2, m2.x, m2.y, m2.z, m2.t, m2.nt, vis2, out ta, out sa);
                for (int k = 0; k < models.Count; k++)
                {
                    MeshF mk = models[k];
                    farBoxes = OccMesh.Verify(farBoxesNew, farBoxes, g, mk.x, mk.y, mk.z, mk.t, mk.nt, views[k], out ta, out sa);
                }
                oi.farBoxes = farBoxes;
            }
            lock (requests) { if (a.gen != shapesGen) return; infoOcc[a.idx] = oi; }   // [revision 28]
            if (fingerprint != 0) WriteShapeCache(fingerprint, oi);
            if (Settings.Diagnostics) { LogShape(a, m1, m2); SaveObjIfPoor(a, m1); }
            if (oi.farBoxes == null) Interlocked.Increment(ref noLod);
            Interlocked.Increment(ref analyzedCount);
        }

        // ------------------------------------------------------------------ terrain
        // Occluder = horizontal square at the MINIMUM height of the terrain DRAWN in the cell. The game draws the
        // detail heights (4 m grid, already modified by networks that raise/lower, quays, buildings that
        // flatten) where the area has detail, elsewhere the final ones (16 m). The minimum is taken among raw, final and
        // detail heights on the points of the 4 m grid: between the points the terrain is interpolated, so the minimum is exact.
        // The whole calculation runs on a low-priority thread; when the game modifies the terrain, the touched cells
        // IMMEDIATELY stop acting as occluders (NaN) and come back after the recalculation.
        static float nextNearCheck;
        static readonly Queue<int> dirtyCells = new Queue<int>();
        static bool[] cellQueued = new bool[TERRAIN_GRID * TERRAIN_GRID];
        static readonly object terrainLock = new object();
        static Thread terrainThread;
        static volatile bool redoTerrain;
        static int terrainVersion, jobVersion;   // changes at every terrain modification made by the game
        static int roundCursor;
        static int[] cellGen = new int[TERRAIN_GRID * TERRAIN_GRID];      // grows when the game modifies the cell: a calculation started before is not written

        // fine = false: networks with the rule of revision 25 only (first pass after loading, see TerrainLoop)
        static void ComputeCell(TerrainManager tm, int i, int j, bool fine)
        {
            float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
            int kc = j * TERRAIN_GRID + i;
            int g0 = Thread.VolatileRead(ref cellGen[kc]);
            // [revision 26] networks that cut the terrain: one floor per 16 m sub-cell, only where they really pass
            float[] networkFloor = networkWork;
            float underNetworks;   // floor of the whole cell (rule of revision 25, see CutsTerrain)
            if (CutsTerrain(i, j, networkFloor, fine, out underNetworks)) { cellHasNetworks[kc] = false; WriteCell(i, j, float.NaN, g0); return; }
            cellHasNetworks[kc] = underNetworks < float.MaxValue;
            const int SUB = 16; // points every 4 m (detail grid)
            float min = float.MaxValue;
            float[] sub = subWork;   // [revision 18] minimums of the 16 sub-cells (terrain thread only)
            for (int n = 0; n < 16; n++) sub[n] = float.MaxValue;
            for (int sz = 0; sz <= SUB; sz++)
                for (int sx = 0; sx <= SUB; sx++)
                {
                    float x = -half + i * TERRAIN_CELL + sx * (TERRAIN_CELL / SUB);
                    float z = -half + j * TERRAIN_CELL + sz * (TERRAIN_CELL / SUB);
                    Vector3 v = new Vector3(x, 0f, z);
                    float h = tm.SampleDetailHeight(v);                          // meters; without detail it uses the final ones
                    if ((sx & 3) == 0 && (sz & 3) == 0)
                    {
                        h = Mathf.Min(h, tm.SampleRawHeightSmooth(v));
                        // final: coordinates of the 16 m grid and units of 1/64 m
                        h = Mathf.Min(h, tm.SampleFinalHeightSmooth(x / 16f + 540f, z / 16f + 540f) * 0.015625f);
                    }
                    if (float.IsNaN(h)) { WriteCell(i, j, float.NaN, g0); return; }
                    if (h < min) min = h;
                    // [revision 18] the point counts for every sub-cell that contains it, edge included (up to 4)
                    int a1 = Math.Min(sx >> 2, 3), a0 = (sx & 3) == 0 && sx > 0 ? (sx >> 2) - 1 : a1;
                    int b1 = Math.Min(sz >> 2, 3), b0 = (sz & 3) == 0 && sz > 0 ? (sz >> 2) - 1 : b1;
                    for (int b = b0; b <= b1; b++)
                        for (int a = a0; a <= a1; a++)
                            if (h < sub[b * 4 + a]) sub[b * 4 + a] = h;
                }
            // networks that cut the terrain (at-grade roads, tunnel ramps, trenches): there the terrain is not drawn
            // and the network replaces it; below the lowest point of the network the terrain is solid
            if (underNetworks < min) min = underNetworks;
            // [revision 18] same rule for the sub-cells, 1 m margin.
            // [revision 26] each sub-cell is lowered only below the networks that pass IN it (before: below the lowest
            // point of every network touching the 64 m cell, for all 16 sub-cells). A sub-cell is drawn only where it
            // is higher than its parent (FINE_THRESHOLD), so it can never go below the parent: the parent keeps the rule
            // of revision 25 (lowest point of every segment whose box touches the cell).
            // [revision 26b] The parent does NOT take the minimum of the sub-cells: their safety margins (half width
            // + NET_SIDE, junction boxes) reach into neighbouring cells, and through the parent they lowered the 64 m
            // cells and the 256 m blocks used beyond 3 km: a road in a valley next to a block opened the whole
            // distant crest (17/12, a city 11 km away left drawn).
            // [revision 26b] and never below the floor of the parent: where the margins of a network that does not touch
            // the cell lowered a sub-cell, it stays as in revision 25, never lower (a sub-cell 0.5 m lower could also
            // fall under the FINE_THRESHOLD threshold and leave the parent, lower, in its place)
            // [revision 28] so, with the parent floor computed exactly as in revision 25 (same grid, see CutsTerrain),
            // every occluder height here is >= that of revision 25: max(network, parent) >= parent gives min(sub, max(network, parent))
            // >= min(sub, parent), and the parent cell (and the 256 m blocks made from it) is the same. The fine walls are
            // all drawn (Wall, all) and the screen cull of a sub-cell looks at its whole column, so the higher steps
            // do not open gaps in the buffer that the flat revision 25 sub-cells did not have.
            for (int n = 0; n < 16; n++) sub[n] = Math.Min(sub[n], Math.Max(networkFloor[n], underNetworks)) - 1f;
            WriteCell(i, j, min - 1f, g0, sub);   // 1 m margin for rounding
        }
        static readonly float[] subWork = new float[16];
        static readonly float[] networkWork = new float[16];   // [revision 26] network floors per sub-cell (terrain thread only)

        static void WriteCell(int i, int j, float q, int g0) { WriteCell(i, j, q, g0, null); }
        static void WriteCell(int i, int j, float q, int g0, float[] sub)
        {
            int k = j * TERRAIN_GRID + i;
            lock (terrainLock)
            {
                if (cellGen[k] != g0) return;   // modified by the game during the calculation: stays excluded, it is already queued
                // [revision 3] "write" only if a value really changes. The safety sweep of the terrain thread
                // continuously rewrites the same cells with the same values: counting them all, buffer reuse with a
                // still camera (CanReuse) never triggered with the terrain occluder on.
                float previous = terrainMin[k];
                bool changed = !(previous == q || (float.IsNaN(previous) && float.IsNaN(q)));
                terrainMin[k] = q;
                if (changed && !(q >= previous)) MarkLowered(i, j, i, j);   // [revision 29c] lower, or excluded / included
                // [revision 18] sub-cells in the same step: excluded (NaN) if the parent is excluded
                bool fineBelow = false;
                bool without = sub == null || float.IsNaN(q);
                for (int n = 0; n < 16; n++)
                {
                    int kf = (j * 4 + (n >> 2)) * FINE_GRID + i * 4 + (n & 3);
                    float v = without ? float.NaN : sub[n], pf = terrainFine[kf];
                    if (pf == v || (float.IsNaN(pf) && float.IsNaN(v))) continue;
                    terrainFine[kf] = v;
                    changed = true;
                    if (!float.IsNaN(pf) && !(v >= pf)) fineBelow = true;
                }
                if (UpdateCell4(i, j)) changed = true;
                if (changed)
                {
                    Interlocked.Increment(ref terrainWrites);
                    if (fineBelow) MarkGroupsAround(i, j);   // [revision 18] sub-cell lowered or excluded
                    // occluder lowered or excluded by the terrain thread (cut discovered by the periodic check):
                    // what it covered may have been uncovered, and no notification from the game arrives AFTER this write
                    if (!float.IsNaN(previous) && !(q >= previous)) MarkGroupsAround(i, j);
                }
            }
        }

        // [revision 29c] a terrain cell went lower (or stopped counting): besides what it covered, the shadows that can land
        // on it come from up to SHADOW_MAX away, so the neighbouring 384 m squares are tested again too
        static void MarkGroupsAround(int i, int j)
        {
            int gi = i / 6, gj = j / 6;
            for (int b = Math.Max(0, gj - 1); b <= Math.Min(AREA_GRID - 1, gj + 1); b++)
                for (int a = Math.Max(0, gi - 1); a <= Math.Min(AREA_GRID - 1, gi + 1); a++)
                    MarkGroupChanged(b * AREA_GRID + a);
        }

        // networks or buildings that "cut" the terrain (underpasses, trenches, clipping assets): there the terrain is not solid
        // Buildings that cut the terrain (underpasses, metro entrances...): cell excluded (true).
        // Networks that cut: parent = lowest point of every segment whose box touches the cell (rule of revision 25, +infinity
        // if none); network[n] = floor of sub-cell n (index b * 4 + a, a along x, b along z), that is the lowest point of the
        // networks that pass in that sub-cell; float.MaxValue where none passes. network is not computed (left at MaxValue)
        // when parent is +infinity, and is float.MinValue everywhere (= parent floor) with fine = false.
        // [revision 26] Before, ALL the cell was lowered below the lowest point of the whole box of every segment touching it:
        // a road running along a crest and then going down the hill lowered the crest to the bottom of the descent, and
        // the crest stopped covering what lies behind it (hairpins, valley, city). Now each segment is followed along its
        // curve (the Bezier curve of its center line) and lowers only the sub-cells it really crosses, below the lowest
        // point of its own box (the game computes it from the drawn shape). Margins, all on the safe side:
        //  - sideways: half width of the network + NET_SIDE (the game cuts the terrain inside the road edges; the
        //    model can be a little wider; the drawn edges differ a little from the center curve);
        //  - downward: NET_BELOW below the lowest point of the segment box (which holds m_minHeight of the network);
        //  - edges moved by other mods beyond the margin (segment box wider than the curve): whole cell, as before;
        //  - junctions: the box of the node (with the corners of the intersection) widened, below its lowest point.
        // Anything that does not add up (nodes missing, curve too long, non-finite numbers): the whole cell below the
        // lowest point of the segment box, as before.
        const float NET_SIDE = 8f;      // m beyond the half width of the network
        const float NET_STEP = 2f;     // m between two samples along the curve
        const float NET_BELOW = 0.5f;   // m below (ComputeCell then removes 1 m more)
        const float NODE_SIDE = 6f;      // m beyond the box of a junction

        static bool CutsTerrain(int i, int j, float[] networkFloor, bool fine, out float parent)
        {
            parent = float.MaxValue;
            for (int n = 0; n < 16; n++) networkFloor[n] = float.MaxValue;
            float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
            float x0 = -half + i * TERRAIN_CELL, x1 = x0 + TERRAIN_CELL, z0 = -half + j * TERRAIN_CELL, z1 = z0 + TERRAIN_CELL;
            NetManager nm = NetManager.instance;
            NetSegment[] seg = nm.m_segments.m_buffer;
            ushort[] sg = nm.m_segmentGrid;
            BuildingManager bm = BuildingManager.instance;
            Building[] bb = bm.m_buildings.m_buffer;
            ushort[] bg = bm.m_buildingGrid;
            // [revision 28] first exactly the rule of revision 25 (same grid, same test): buildings that cut the terrain,
            // and the floor of the parent cell = lowest point of every segment whose box touches the cell
            for (int gz = Math.Max(0, j - 2); gz <= Math.Min(TERRAIN_GRID - 1, j + 2); gz++)
                for (int gx = Math.Max(0, i - 2); gx <= Math.Min(TERRAIN_GRID - 1, i + 2); gx++)
                {
                    ushort s = sg[gz * TERRAIN_GRID + gx];
                    int safety = 0;
                    while (s != 0 && safety++ < 65536)
                    {
                        NetInfo ni = seg[s].Info;
                        if (ni != null && ni.m_clipTerrain)
                        {
                            Bounds b = seg[s].m_bounds;
                            if (b.max.x >= x0 && b.min.x <= x1 && b.max.z >= z0 && b.min.z <= z1 && b.min.y < parent) parent = b.min.y;
                            LowerFloor(b.min.y);   // [revision 29c] see GroundFloor
                        }
                        s = seg[s].m_nextGridSegment;
                    }
                    ushort k = bg[gz * TERRAIN_GRID + gx];
                    safety = 0;
                    while (k != 0 && safety++ < 65536)
                    {
                        BuildingInfo bi = bb[k].Info;
                        if (bi != null && bi.m_clipTerrain)
                        {
                            Vector3 p = bb[k].m_position;
                            float r = Mathf.Max(bi.m_cellWidth, bi.m_cellLength) * 8f * 0.75f + Math.Abs(LotOffset(bi, bb[k].m_length));   // [revision 36]
                            if (p.x + r >= x0 && p.x - r <= x1 && p.z + r >= z0 && p.z - r <= z1) return true;
                        }
                        k = bb[k].m_nextGridBuilding;
                    }
                }
            // [revision 28] no segment touches the cell: the sub-cell floors could not change anything (ComputeCell
            // takes max(network, parent) and parent is +infinity), so they are not computed
            if (parent >= float.MaxValue) return false;
            // first pass after loading: the rule of revision 25 (every sub-cell below the parent floor), so the terrain
            // is ready as soon as before; the following pass refines it (TerrainLoop)
            if (!fine) { for (int n = 0; n < 16; n++) networkFloor[n] = float.MinValue; return false; }
            NetNode[] nodes = nm.m_nodes.m_buffer;
            ushort[] ng = nm.m_nodeGrid;
            for (int gz = Math.Max(0, j - 2); gz <= Math.Min(TERRAIN_GRID - 1, j + 2); gz++)
                for (int gx = Math.Max(0, i - 2); gx <= Math.Min(TERRAIN_GRID - 1, i + 2); gx++)
                {
                    // junctions (the node grid has the same 64 m cells)
                    ushort nd = ng[gz * TERRAIN_GRID + gx];
                    int safety = 0;
                    while (nd != 0 && safety++ < 65536)
                    {
                        // the game cuts the terrain of a junction for each attached segment whose network cuts it
                        // (NetNode.UpdateJunctionTerrain), even when the network of the node itself does not
                        NetInfo ni = nodes[nd].Info;
                        bool cuts = false, onT = false;
                        float hw = 0f, mh = 0f;
                        if (ni != null)
                        {
                            hw = ni.m_halfWidth;
                            if (ni.m_clipTerrain)
                            {
                                cuts = true; onT = IsOnTerrain(ni);
                                if (IsFinite(ni.m_minHeight)) mh = ni.m_minHeight;
                            }
                        }
                        for (int q = 0; q < 8; q++)
                        {
                            ushort sq = nodes[nd].GetSegment(q);
                            if (sq == 0 || sq >= seg.Length) continue;
                            NetInfo si = seg[sq].Info;
                            if (si == null) continue;
                            if (si.m_halfWidth > hw) hw = si.m_halfWidth;
                            if (!si.m_clipTerrain) continue;
                            cuts = true;
                            if (IsOnTerrain(si)) onT = true;
                            if (IsFinite(si.m_minHeight) && si.m_minHeight < mh) mh = si.m_minHeight;
                        }
                        if (cuts) NodeCuts(ref nodes[nd], hw, mh, onT, x0, z0, networkFloor);
                        nd = nodes[nd].m_nextGridNode;
                    }
                }
            // segments, followed along their curve: the grid holds them in the cell of their middle point; one cell more
            // than for the parent (192 m), for the side margins. Segments with a box wider than about 330 m (only with mods) could
            // reach the cell from farther away: while the map has one, this rule is off (see CheckLongNetworks).
            for (int gz = Math.Max(0, j - 3); gz <= Math.Min(TERRAIN_GRID - 1, j + 3); gz++)
                for (int gx = Math.Max(0, i - 3); gx <= Math.Min(TERRAIN_GRID - 1, i + 3); gx++)
                {
                    ushort s = sg[gz * TERRAIN_GRID + gx];
                    int safety = 0;
                    while (s != 0 && safety++ < 65536)
                    {
                        NetInfo ni = seg[s].Info;
                        if (ni != null && ni.m_clipTerrain)
                        {
                            Bounds b = seg[s].m_bounds;
                            float R = ni.m_halfWidth + NET_SIDE;
                            if (!IsFinite(R) || (b.max.x + R >= x0 && b.min.x - R <= x1 && b.max.z + R >= z0 && b.min.z - R <= z1))
                                SegmentCuts(ref seg[s], nodes, ni, b, x0, z0, networkFloor);
                        }
                        s = seg[s].m_nextGridSegment;
                    }
                }
            return false;
        }

        // [revision 26] the whole cell below y (the rule used before for every segment)
        static void AllBelow(float[] networkFloor, float y)
        {
            for (int n = 0; n < 16; n++) if (y < networkFloor[n]) networkFloor[n] = y;
        }

        // [revision 26] sub-cells of the cell (x0, z0) touched by the rectangle [ax, bx] x [az, bz]: floor at most y
        static void RectBelow(float[] networkFloor, float x0, float z0, float ax, float az, float bx, float bz, float y)
        {
            if (bx < x0 || ax > x0 + TERRAIN_CELL || bz < z0 || az > z0 + TERRAIN_CELL) return;
            int a0 = Mathf.Clamp((int)Math.Floor((ax - x0) / FINE_CELL), 0, 3), a1 = Mathf.Clamp((int)Math.Floor((bx - x0) / FINE_CELL), 0, 3);
            int b0 = Mathf.Clamp((int)Math.Floor((az - z0) / FINE_CELL), 0, 3), b1 = Mathf.Clamp((int)Math.Floor((bz - z0) / FINE_CELL), 0, 3);
            for (int c = b0; c <= b1; c++)
                for (int a = a0; a <= a1; a++)
                    if (y < networkFloor[c * 4 + a]) networkFloor[c * 4 + a] = y;
        }

        static bool IsFinite(float v) { return !float.IsNaN(v) && !float.IsInfinity(v) && Math.Abs(v) < 100000f; }

        // [revision 26] a segment that cuts the terrain, followed along its curve
        static void SegmentCuts(ref NetSegment s, NetNode[] nodes, NetInfo ni, Bounds b, float x0, float z0, float[] networkFloor)
        {
            float bottom = b.min.y;
            if (!IsFinite(bottom)) bottom = -1000f;   // box not readable: everything goes below (excluded in practice)
            // the game adds m_minHeight of the network to the lowest point of the box: a positive value would raise it
            else if (IsFinite(ni.m_minHeight) && ni.m_minHeight > 0f) bottom -= ni.m_minHeight;
            // networks whose model is laid on the terrain by the shader (height map): it can be lower than the curve
            // between the two ends. For them the rule of before (whole cell below the lowest point of the box).
            if (IsOnTerrain(ni)) { AllBelow(networkFloor, bottom); return; }
            ushort na = s.m_startNode, ne = s.m_endNode;
            const NetNode.Flags CREATED = NetNode.Flags.Created;
            if (na == 0 || ne == 0 || na >= nodes.Length || ne >= nodes.Length
                || (nodes[na].m_flags & CREATED) == 0 || (nodes[ne].m_flags & CREATED) == 0) { AllBelow(networkFloor, bottom); return; }
            Vector3 p0 = nodes[na].m_position, p3 = nodes[ne].m_position, p1, p2;
            bool smS = (nodes[na].m_flags & NetNode.Flags.Middle) != 0, smE = (nodes[ne].m_flags & NetNode.Flags.Middle) != 0;
            NetSegment.CalculateMiddlePoints(p0, s.m_startDirection, p3, s.m_endDirection, smS, smE, out p1, out p2);
            float length = (p1 - p0).magnitude + (p2 - p1).magnitude + (p3 - p2).magnitude;
            if (!IsFinite(length) || length > 2000f || !IsFinite(p0.x) || !IsFinite(p0.y) || !IsFinite(p0.z) || !IsFinite(p1.x) || !IsFinite(p1.y) || !IsFinite(p1.z)
                || !IsFinite(p2.x) || !IsFinite(p2.y) || !IsFinite(p2.z) || !IsFinite(p3.x) || !IsFinite(p3.y) || !IsFinite(p3.z)) { AllBelow(networkFloor, bottom); return; }
            // mods that move the drawn edges (Node Controller, Adaptive Networks...) patch NetSegment.CalculateCorner: the
            // box of the game follows the edges, the center curve does not. Box wider than the control points of the curve
            // + half width + NET_SIDE on any side: the edges are not where the curve says, rule of before.
            float lim = ni.m_halfWidth + NET_SIDE;
            if (!IsFinite(lim) || !IsFinite(b.min.x) || !IsFinite(b.max.x) || !IsFinite(b.min.z) || !IsFinite(b.max.z) || b.min.x < Math.Min(Math.Min(p0.x, p1.x), Math.Min(p2.x, p3.x)) - lim
                || b.max.x > Math.Max(Math.Max(p0.x, p1.x), Math.Max(p2.x, p3.x)) + lim
                || b.min.z < Math.Min(Math.Min(p0.z, p1.z), Math.Min(p2.z, p3.z)) - lim
                || b.max.z > Math.Max(Math.Max(p0.z, p1.z), Math.Max(p2.z, p3.z)) + lim) { AllBelow(networkFloor, bottom); return; }
            int n = Mathf.Clamp(Mathf.CeilToInt(length / NET_STEP), 1, 1000);
            // height: the lowest point of the box the game itself computes from the drawn shape (NetSegment.UpdateBounds:
            // the four corners from CalculateCorner, the control points of both drawn edges, plus m_minHeight of the network,
            // a value set by the author of the asset: a model that goes deeper than it is not covered, as before).
            // The drawn road can differ from the curve between the two nodes (ends pulled back from junctions and set to
            // the node height, flat ends at bends, averaged directions at middle nodes), so its height is not followed
            // along the curve: every sub-cell the segment crosses goes below the lowest drawn point of the whole segment.
            // Only the position (x, z) comes from the curve.
            float yS = bottom - NET_BELOW;
            // samples are evenly spaced in t, and a Bezier curve moves at most 3 x the longest side of its control polygon
            // per unit of t, so two samples are never farther apart than 3 x length / n: half of it on each side
            float R = ni.m_halfWidth + NET_SIDE + 1.5f * length / n;
            float cx0 = x0 - R, cx1 = x0 + TERRAIN_CELL + R, cz0 = z0 - R, cz1 = z0 + TERRAIN_CELL + R;
            for (int k = 0; k <= n; k++)
            {
                float t = (float)k / n, u = 1f - t;
                Vector3 p = u * u * u * p0 + 3f * u * u * t * p1 + 3f * u * t * t * p2 + t * t * t * p3;
                if (p.x < cx0 || p.x > cx1 || p.z < cz0 || p.z > cz1) continue;
                RectBelow(networkFloor, x0, z0, p.x - R, p.z - R, p.x + R, p.z + R, yS);
            }
        }

        // [revision 26] a model of the network that the shader lays on the terrain height map (NetInfo.Segment.m_requireHeightMap,
        // set by the game from the material): its vertices do not follow the curve. (m_followTerrain only changes how
        // the game finds directions, not the drawn shape: it does not matter here.)
        static bool IsOnTerrain(NetInfo ni)
        {
            NetInfo.Segment[] ss = ni.m_segments;
            if (ss != null)
                for (int k = 0; k < ss.Length; k++)
                    if (ss[k] != null && ss[k].m_requireHeightMap) return true;
            return false;
        }

        // [revision 26] a junction (or the end of a network) that cuts the terrain: its box with the corners, widened
        static void NodeCuts(ref NetNode nd, float halfWidth, float minHeight, bool onTerrain, float x0, float z0, float[] networkFloor)
        {
            Bounds b = nd.m_bounds;
            Vector3 p = nd.m_position;
            Vector3 mn = b.min, mx = b.max;
            if (!IsFinite(p.x) || !IsFinite(p.y) || !IsFinite(p.z)) return;
            if (!IsFinite(halfWidth)) { AllBelow(networkFloor, IsFinite(b.min.y) ? Math.Min(p.y, b.min.y) - 10f : -1000f); return; }   // broken asset
            float r = halfWidth * 1.5f + NODE_SIDE;
            float ax = p.x - r, bx = p.x + r, az = p.z - r, bz = p.z + r, y = p.y;
            y += Math.Min(0f, minHeight);   // lowest point of the network models (finite, checked by the caller)
            if (IsFinite(mn.x) && IsFinite(mx.x) && IsFinite(mn.z) && IsFinite(mx.z) && IsFinite(mn.y) && mx.x >= mn.x && mx.z >= mn.z
                && mx.x - mn.x < 2000f && mx.z - mn.z < 2000f
                && p.x >= mn.x - 100f && p.x <= mx.x + 100f && p.z >= mn.z - 100f && p.z <= mx.z + 100f)   // box that belongs to this node
            {
                ax = Math.Min(ax, mn.x - NODE_SIDE); bx = Math.Max(bx, mx.x + NODE_SIDE);
                az = Math.Min(az, mn.z - NODE_SIDE); bz = Math.Max(bz, mx.z + NODE_SIDE);
                y = Math.Min(y, mn.y);
            }
            if (!onTerrain) { RectBelow(networkFloor, x0, z0, ax, az, bx, bz, y - NET_BELOW); return; }
            // network laid on the terrain (see SegmentCuts): if it touches the cell, the whole cell goes below it
            if (bx >= x0 && ax <= x0 + TERRAIN_CELL && bz >= z0 && az <= z0 + TERRAIN_CELL) AllBelow(networkFloor, y - NET_BELOW);
        }

        // cells to recompute; with urgent = true they immediately stop acting as occluders
        static void MarkArea(float x0, float z0, float x1, float z1, bool urgent)
        {
            float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
            int i0 = Mathf.Clamp((int)((x0 + half) / TERRAIN_CELL) - 1, 0, TERRAIN_GRID - 1), i1 = Mathf.Clamp((int)((x1 + half) / TERRAIN_CELL) + 1, 0, TERRAIN_GRID - 1);
            int j0 = Mathf.Clamp((int)((z0 + half) / TERRAIN_CELL) - 1, 0, TERRAIN_GRID - 1), j1 = Mathf.Clamp((int)((z1 + half) / TERRAIN_CELL) + 1, 0, TERRAIN_GRID - 1);
            lock (terrainLock)
            {
                for (int j = j0; j <= j1; j++)
                    for (int i = i0; i <= i1; i++)
                    {
                        int k = j * TERRAIN_GRID + i;
                        if (urgent)
                        {
                            cellGen[k]++; terrainMin[k] = float.NaN; terrainMin4[(j / 4) * TERRAIN_GRID4 + i / 4] = float.NaN; Interlocked.Increment(ref terrainWrites);
                            for (int n = 0; n < 16; n++) terrainFine[(j * 4 + (n >> 2)) * FINE_GRID + i * 4 + (n & 3)] = float.NaN;   // [revision 18]
                        }
                        if (!cellQueued[k]) { cellQueued[k] = true; dirtyCells.Enqueue(k); }
                    }
                if (urgent) MarkLowered(i0, j0, i1, j1);   // [revision 29c] excluded: the reserve grid answers there
            }
        }

        // TerrainManager.Managers_AfterTerrainUpdate: the game has just recomputed the heights (terrain modified by
        // hand, networks that raise/lower or flatten, quays, buildings that flatten) and the cut surfaces. The area
        // is reset by the game right after: it must be taken here. It can run on the simulation thread.
        public static void PostfixTerrainModified(TerrainArea heightArea, TerrainArea surfaceArea)
        {
            try
            {
                Interlocked.Increment(ref terrainVersion);
                // [revision 12] only if the HEIGHTS changed (not the surface alone): empties the memories of the terrain
                // heights (see ValidateTerrainCaches). Before the stamps, like terrainVersion.
                if (heightArea != null && heightArea.m_minX <= heightArea.m_maxX && heightArea.m_minZ <= heightArea.m_maxZ)
                    Interlocked.Increment(ref heightsVersion);
                // first the occluder is removed, then it is stamped: a calculation that starts in between and still sees the old
                // terrain must find the stamp AFTER its start. The cut surface alone must also be stamped.
                AreaModified(heightArea);
                AreaModified(surfaceArea);
                TerrainAreas(heightArea);
                TerrainAreas(surfaceArea);
            }
            catch (Exception ex) { Loading.LogOnce("terrain changed", ex); }
        }

        static void TerrainAreas(TerrainArea a)
        {
            if (a == null || a.m_minX > a.m_maxX || a.m_minZ > a.m_maxZ) return;
            AreasModified((a.m_minX - 540) * 16f - 16f, (a.m_minZ - 540) * 16f - 16f, (a.m_maxX - 540) * 16f + 16f, (a.m_maxZ - 540) * 16f + 16f);
        }

        static void AreaModified(TerrainArea a)
        {
            if (a == null || a.m_minX > a.m_maxX || a.m_minZ > a.m_maxZ) return;
            MarkArea((a.m_minX - 540) * 16f - 16f, (a.m_minZ - 540) * 16f - 16f, (a.m_maxX - 540) * 16f + 16f, (a.m_maxZ - 540) * 16f + 16f, true);
        }

        // from Update: only light notifications; the calculation is in the terrain thread
        static void UpdateTerrain()
        {
            if (!Settings.TerrainOccluder) return;
            if (terrainThread == null)
            {
                terrainThread = new Thread(TerrainLoop);
                terrainThread.IsBackground = true;
                terrainThread.Priority = System.Threading.ThreadPriority.BelowNormal;
                terrainThread.Name = "MoreFPS-Terrain";
                terrainThread.Start();
            }
            // around the camera, every second (also for newly built networks and buildings that cut the terrain)
            if (terrainReady && Time.realtimeSinceStartup >= nextNearCheck)
            {
                nextNearCheck = Time.realtimeSinceStartup + 1f;
                Vector3 c = camPosWrite;
                MarkArea(c.x - 320f, c.z - 320f, c.x + 320f, c.z + 320f, false);
            }
        }

        // full recalculation (at startup, when occlusion or the terrain occluder is turned back on)
        static void RedoTerrain()
        {
            terrainReady = false;
            redoTerrain = true;
        }

        static volatile int refineRow = TERRAIN_GRID;   // [revision 28] next row of the second pass (TERRAIN_GRID = done; written by the terrain thread only)
        static readonly bool[] cellHasNetworks = new bool[TERRAIN_GRID * TERRAIN_GRID];   // [revision 28] some network touched the cell at its last calculation

        // [revision 28] CutsTerrain finds segments through the grid, which holds each one in the cell of its middle point:
        // a segment whose box is wider than about 330 m along x or z (only with mods: the game splits roads every 100 m) can
        // reach a cell from farther than the cells it looks at.
        // Revision 25 then kept the whole cell below the other networks in it; the finer rule would raise the sub-cells
        // where it sees no network. So while the map has a segment that cuts the terrain with a box wider than 320 m,
        // the finer rule is off everywhere (rule of revision 25). Checked about once a second on the terrain thread.
        static volatile bool longNetworks;

        static int nextNetworkCheck;

        // true when longNetworks changed (all the cells with networks must be recalculated)
        static bool CheckLongNetworks()
        {
            int now = Environment.TickCount;
            if (nextNetworkCheck != 0 && now - nextNetworkCheck < 0) return false;
            nextNetworkCheck = now + 1000;
            if (nextNetworkCheck == 0) nextNetworkCheck = 1;
            bool longCount = false;
            NetSegment[] seg = NetManager.instance.m_segments.m_buffer;
            for (int s = 1; s < seg.Length && !longCount; s++)
            {
                if ((seg[s].m_flags & NetSegment.Flags.Created) == 0) continue;
                NetInfo ni = seg[s].Info;
                if (ni == null || !ni.m_clipTerrain) continue;
                Bounds b = seg[s].m_bounds;
                float sx = b.max.x - b.min.x, sz = b.max.z - b.min.z;
                if (!(sx <= 320f && sz <= 320f)) longCount = true;   // NaN too
            }
            if (longCount == longNetworks) return false;
            longNetworks = longCount;
            return true;
        }

        static void TerrainLoop()
        {
            while (true)
            {
                try
                {
                    if (!Active || !Settings.Enabled || !Settings.TerrainOccluder) { Thread.Sleep(100); continue; }
                    TerrainManager tm = TerrainManager.instance;
                    if (redoTerrain)
                    {
                        redoTerrain = false;
                        terrainReady = false;
                        for (int i = 0; i < terrainMin4.Length; i++) terrainMin4[i] = float.NaN;
                        // [revision 28] first pass with the rule of revision 25 (as fast as before: the terrain
                        // acts as an occluder just as soon), then a second pass refines the cells with networks
                        refineRow = TERRAIN_GRID;
                        for (terrainRowDone = 0; terrainRowDone < TERRAIN_GRID && !redoTerrain; terrainRowDone++)
                            for (int i = 0; i < TERRAIN_GRID; i++) ComputeCell(tm, i, terrainRowDone, false);
                        if (!redoTerrain) { refineRow = 0; nextNetworkCheck = 0; terrainReady = true; }   // long segments: checked before the second pass
                        continue;
                    }
                    int k = -1;
                    lock (terrainLock)
                    {
                        if (dirtyCells.Count > 0) { k = dirtyCells.Dequeue(); cellQueued[k] = false; }
                    }
                    if (k >= 0) { ComputeCell(tm, k % TERRAIN_GRID, k / TERRAIN_GRID, !longNetworks); continue; }
                    // [revision 28] very long segments that cut the terrain (see CheckLongNetworks): fine rule off
                    if (CheckLongNetworks()) { refineRow = 0; continue; }
                    // [revision 28] second pass after loading, one row at a time (the queued cells go first), only the
                    // cells with networks: the others give the same result with both rules
                    if (refineRow < TERRAIN_GRID)
                    {
                        int r = refineRow++;   // advanced first: a cell that throws cannot block the pass
                        for (int i = 0; i < TERRAIN_GRID; i++) if (cellHasNetworks[r * TERRAIN_GRID + i]) ComputeCell(tm, i, r, !longNetworks);
                        continue;
                    }
                    // nothing queued: safety net, the whole map in rotation, slowly
                    for (int n = 0; n < 8; n++)
                    {
                        int c = roundCursor; roundCursor = (roundCursor + 1) % (TERRAIN_GRID * TERRAIN_GRID);
                        ComputeCell(tm, c % TERRAIN_GRID, c / TERRAIN_GRID, !longNetworks);
                    }
                    Thread.Sleep(2);
                }
                catch (Exception ex) { Loading.LogOnce("terrain thread", ex); Thread.Sleep(50); }
            }
        }

        // A terrain cell as a solid COLUMN below its minimum height: the "floor" on top (if the camera is
        // above) and the WALLS toward the lower neighboring cells, only those facing the camera. Without walls a
        // hill seen almost from the side is a staircase of steps seen edge-on and covers nothing. Everything
        // below the minimum height of the cell is solid terrain (cells with tunnels or underpasses are excluded, NaN),
        // so the wall is too. Excluded neighbor (NaN): the wall goes down 100 m. Map edge: no wall.
        static void TerrainColumn(float[] m, float[] d, int w, int h, LocalRaster L, float[] gridBuffer, int N, int i, int j,
                                   float xa, float za, float xb, float zb, float q, float cx, float cy, float cz)
        {
            // camera inside the column of this cell (below its minimum height): the cell is not drawn
            if (cx >= xa && cx <= xb && cz >= za && cz <= zb && cy <= q + 0.5f) return;
            // cell entirely behind the camera: no point transforming it
            float ccx = (xa + xb) * 0.5f - cx, ccz = (za + zb) * 0.5f - cz;
            if (ccx * jobForwardX + ccz * jobForwardZ < -(xb - xa) && jobForwardY > -0.7f) return;
            if (cy > q)
            {
                L.px[0] = xa; L.pz[0] = za;
                L.px[1] = xb; L.pz[1] = za;
                L.px[2] = xb; L.pz[2] = zb;
                L.px[3] = xa; L.pz[3] = zb;
                L.py[0] = L.py[1] = L.py[2] = L.py[3] = q;
                OccCore.Polygon(m, d, w, h, L, 4);
            }
            // walls: side x = xa (facing -x) visible if cx < xa, etc.
            if (cx < xa && i > 0) Wall(m, d, w, h, L, gridBuffer[j * N + i - 1], q, xa, za, xa, zb, cx, cz);
            if (cx > xb && i < N - 1) Wall(m, d, w, h, L, gridBuffer[j * N + i + 1], q, xb, za, xb, zb, cx, cz);
            if (cz < za && j > 0) Wall(m, d, w, h, L, gridBuffer[(j - 1) * N + i], q, xa, za, xb, za, cx, cz);
            if (cz > zb && j < N - 1) Wall(m, d, w, h, L, gridBuffer[(j + 1) * N + i], q, xa, zb, xb, zb, cx, cz);
        }

        // [revision 18] 16 m sub-cell as a column, same as TerrainColumn. The wall goes down to what is
        // drawn in the neighboring sub-cell: its fine column if present, otherwise the column of its 64 m cell.
        static void FineColumn(float[] m, float[] d, int w, int h, LocalRaster L, int fi, int fj, float q,
                                float cx, float cy, float cz, int i0, int i1, int j0, int j1)
        {
            float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
            float xa = -half + fi * FINE_CELL, za = -half + fj * FINE_CELL, xb = xa + FINE_CELL, zb = za + FINE_CELL;
            if (cx >= xa && cx <= xb && cz >= za && cz <= zb && cy <= q + 0.5f) return;   // camera inside the column
            float ccx = (xa + xb) * 0.5f - cx, ccz = (za + zb) * 0.5f - cz;
            if (ccx * jobForwardX + ccz * jobForwardZ < -FINE_CELL && jobForwardY > -0.7f) return;
            if (cy > q)
            {
                L.px[0] = xa; L.pz[0] = za;
                L.px[1] = xb; L.pz[1] = za;
                L.px[2] = xb; L.pz[2] = zb;
                L.px[3] = xa; L.pz[3] = zb;
                L.py[0] = L.py[1] = L.py[2] = L.py[3] = q;
                OccCore.Polygon(m, d, w, h, L, 4);
            }
            // [revision 28] fine walls: all of them (all = true), see Wall
            if (cx < xa && fi > 0) Wall(m, d, w, h, L, FineNeighbor(fi - 1, fj, i0, i1, j0, j1), q, xa, za, xa, zb, cx, cz, true);
            if (cx > xb && fi < FINE_GRID - 1) Wall(m, d, w, h, L, FineNeighbor(fi + 1, fj, i0, i1, j0, j1), q, xb, za, xb, zb, cx, cz, true);
            if (cz < za && fj > 0) Wall(m, d, w, h, L, FineNeighbor(fi, fj - 1, i0, i1, j0, j1), q, xa, za, xb, za, cx, cz, true);
            if (cz > zb && fj < FINE_GRID - 1) Wall(m, d, w, h, L, FineNeighbor(fi, fj + 1, i0, i1, j0, j1), q, xa, zb, xb, zb, cx, cz, true);
        }

        // [revision 18] height of what is drawn in a sub-cell (same rule as the cores' loop)
        static float FineNeighbor(int fi, int fj, int i0, int i1, int j0, int j1)
        {
            float p = terrainMin[(fj >> 2) * TERRAIN_GRID + (fi >> 2)];
            if (float.IsNaN(p) || fi < i0 || fi > i1 || fj < j0 || fj > j1) return p;
            float f = terrainFine[fj * FINE_GRID + fi];
            return f > p + FINE_THRESHOLD ? f : p;
        }

        static void Wall(float[] m, float[] d, int w, int h, LocalRaster L, float neighborHeight, float q,
                           float x0, float z0, float x1, float z1, float cx, float cz)
        {
            Wall(m, d, w, h, L, neighborHeight, q, x0, z0, x1, z1, cx, cz, false);
        }

        // [revision 28] all = true (16 m sub-cells): every wall toward a lower neighbor is drawn. Polygons are sampled at
        // pixel centres, so a skipped low riser between two floors can leave a line of uncovered pixels: with the finer
        // rule along roads the sub-cells keep their natural steps (revision 25 flattened them under the parent floor),
        // and skipping those risers could let something far away show through. The wall is inside the solid column, so
        // drawing it is always safe; it costs a few percent more terrain polygons.
        static void Wall(float[] m, float[] d, int w, int h, LocalRaster L, float neighborHeight, float q,
                           float x0, float z0, float x1, float z1, float cx, float cz, bool all)
        {
            float lowest = float.IsNaN(neighborHeight) || neighborHeight >= float.MaxValue ? q - 100f : neighborHeight;
            if (all) { if (!(lowest < q)) return; }
            else
            {
                if (lowest > q - 0.5f) return;   // the neighbor is as high or higher: its floor or its wall covers it
                // wall too low on screen to count (less than half a pixel): skipped
                float mx = (x0 + x1) * 0.5f - cx, mz = (z0 + z1) * 0.5f - cz;
                float dist = (float)Math.Sqrt(mx * mx + mz * mz) + 1f;
                if ((q - lowest) * jobFocal < 0.5f * dist) return;
            }
            L.px[0] = x0; L.pz[0] = z0; L.py[0] = lowest;
            L.px[1] = x1; L.pz[1] = z1; L.py[1] = lowest;
            L.px[2] = x1; L.pz[2] = z1; L.py[2] = q;
            L.px[3] = x0; L.pz[3] = z0; L.py[3] = q;
            OccCore.Polygon(m, d, w, h, L, 4);
        }

        // ================================================================== worker cores
        // Phase 1: every core takes one row of the building grid every N (and one terrain cell every N) and draws
        //         into its buffer. Phase 2: every core merges a band of rows (minimum). The last one builds the pyramid.
        static void WorkerLoop(int index)
        {
            float[] corners = new float[24];
            int lastGeneration = 0;
            while (true)
            {
                signals[index].WaitOne();
                int g = generation;
                if (g == lastGeneration) continue;
                lastGeneration = g;
                int n = CoreCount, w = jobWidth, h = jobHeightPx;
                LocalRaster L = locals[index];
                L.polygons = 0;
                int boxes = 0;
                // [revision 5] times per phase: 5 clock readings per core and per calculation
                long t0 = Stopwatch.GetTimestamp(), t1 = t0, t2 = t0, t3 = t0, t2p = 0;
                int poDrawn = 0;
                {
                    long sv = t0 - jobStart;
                    Interlocked.Add(ref rasterWakeTicks, sv);
                    long mx = Interlocked.Read(ref rasterWakeMaxTicks);
                    while (sv > mx) { long lastTicks = Interlocked.CompareExchange(ref rasterWakeMaxTicks, sv, mx); if (lastTicks == mx) break; mx = lastTicks; }
                }
                try
                {
                    float[] d = privateBuffers[index];
                    for (int i = 0; i < d.Length; i++) d[i] = float.MaxValue;
                    t1 = Stopwatch.GetTimestamp();
                    float[] m = viewProjWrite;
                    float cx = jobCamX, cy = jobCamY, cz = jobCamZ;

                    // buildings
                    Building[] buf = jobBuildings;
                    ushort[] grid = jobGrid;
                    int res = jobGridResolution; float cell = jobCellSize;
                    int minX = Math.Max((int)((cx - MAX_RADIUS) / cell + res / 2f), 0);
                    int maxX = Math.Min((int)((cx + MAX_RADIUS) / cell + res / 2f), res - 1);
                    int minZ = Math.Max((int)((cz - MAX_RADIUS) / cell + res / 2f), 0);
                    int maxZ = Math.Min((int)((cz + MAX_RADIUS) / cell + res / 2f), res - 1);
                    // dynamic distribution: every core takes the next free row, so the fast cores (P) do
                    // more rows and the slow ones (E) fewer, and nobody falls behind making the others wait
                    for (int z = minZ + Interlocked.Increment(ref buildingRow) - 1; z <= maxZ; z = minZ + Interlocked.Increment(ref buildingRow) - 1)
                        for (int x = minX; x <= maxX; x++)
                        {
                            ushort id = grid[z * res + x];
                            int safety = 0;
                            while (id != 0 && safety++ < 65536)
                            {
                                boxes += DrawBuilding(ref buf[id], m, d, w, h, L, corners, cx, cy, cz);
                                id = buf[id].m_nextGridBuilding;
                            }
                        }

                    t2 = Stopwatch.GetTimestamp();
                    if (jobTypes) Array.Copy(d, jobPrivateBuildings[index], d.Length);   // [revision 27] overlay by type: buildings only
                    // [revision 9] large Procedural Objects: one row of 384 m squares at a time, like buildings
                    // (an error here must not make this core skip the terrain)
                    try
                    {
                        PoInstance snapshot = jobPo; byte[] fl = jobPoFlag;
                        if (snapshot != null && snapshot.n > 0 && fl != null && fl.Length >= snapshot.n)
                            for (int z = Interlocked.Increment(ref poRow) - 1; z < AREA_GRID; z = Interlocked.Increment(ref poRow) - 1)
                                boxes += PoRow(snapshot, fl, z, m, d, w, h, L, corners, cx, cy, cz, ref poDrawn);
                    }
                    catch (Exception ex) { Loading.LogOnce("occlusion core, Procedural Objects", ex); }
                    if (jobTypes) Array.Copy(d, jobPrivateObjects[index], d.Length);   // [revision 27] overlay by type: buildings + PO
                    t2p = Stopwatch.GetTimestamp();
                    // terrain
                    if (jobTerrain)
                    {
                        float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
                        int ci0 = Math.Max(0, (int)((cx - TERRAIN_RADIUS + half) / TERRAIN_CELL));
                        int ci1 = Math.Min(TERRAIN_GRID - 1, (int)((cx + TERRAIN_RADIUS + half) / TERRAIN_CELL));
                        int cj0 = Math.Max(0, (int)((cz - TERRAIN_RADIUS + half) / TERRAIN_CELL));
                        int cj1 = Math.Min(TERRAIN_GRID - 1, (int)((cz + TERRAIN_RADIUS + half) / TERRAIN_CELL));
                        for (int j = cj0 + Interlocked.Increment(ref terrainRow) - 1; j <= cj1; j = cj0 + Interlocked.Increment(ref terrainRow) - 1)
                            for (int i = ci0; i <= ci1; i++)
                            {
                                float q = terrainMin[j * TERRAIN_GRID + i];
                                if (float.IsNaN(q)) continue;   // excluded cell (tunnels, underpasses, changes in progress)
                                float xa = -half + i * TERRAIN_CELL, za = -half + j * TERRAIN_CELL;
                                TerrainColumn(m, d, w, h, L, terrainMin, TERRAIN_GRID, i, j, xa, za, xa + TERRAIN_CELL, za + TERRAIN_CELL, q, cx, cy, cz);
                            }
                        // beyond: 256 m cells up to the map edges (those entirely inside the near area are already done)
                        float C4 = TERRAIN_CELL * 4f;
                        float nx0 = cx - TERRAIN_RADIUS, nx1 = cx + TERRAIN_RADIUS, nz0 = cz - TERRAIN_RADIUS, nz1 = cz + TERRAIN_RADIUS;
                        for (int j = Interlocked.Increment(ref terrainRow4) - 1; j < TERRAIN_GRID4; j = Interlocked.Increment(ref terrainRow4) - 1)
                            for (int i = 0; i < TERRAIN_GRID4; i++)
                            {
                                float q = terrainMin4[j * TERRAIN_GRID4 + i];
                                if (float.IsNaN(q) || q >= float.MaxValue) continue;
                                float xa = -half + i * C4, za = -half + j * C4;
                                float xb = Math.Min(xa + C4, half), zb = Math.Min(za + C4, half);
                                if (xa >= nx0 && xb <= nx1 && za >= nz0 && zb <= nz1) continue;
                                TerrainColumn(m, d, w, h, L, terrainMin4, TERRAIN_GRID4, i, j, xa, za, xb, zb, q, cx, cy, cz);
                            }
                        // [revision 18] near the camera: 16 m sub-cells higher than their 64 m cell
                        // (which stays drawn below: overlapping, both below the terrain)
                        float rf = jobFineRadius;
                        if (rf > 0f)
                        {
                            int fi0 = Math.Max(0, Mathf.CeilToInt((cx - rf + half) / FINE_CELL)), fi1 = Math.Min(FINE_GRID - 1, Mathf.FloorToInt((cx + rf + half) / FINE_CELL) - 1);
                            int fj0 = Math.Max(0, Mathf.CeilToInt((cz - rf + half) / FINE_CELL)), fj1 = Math.Min(FINE_GRID - 1, Mathf.FloorToInt((cz + rf + half) / FINE_CELL) - 1);
                            int doneCount = 0;
                            float marginRow = 12f * (Math.Abs(m[0]) + Math.Abs(m[2]) + 1f);   // half a sub-cell on screen, generously
                            for (int j = fj0 + Interlocked.Increment(ref fineRow) - 1; j <= fj1; j = fj0 + Interlocked.Increment(ref fineRow) - 1)
                                for (int i = fi0; i <= fi1; i++)
                                {
                                    float p = terrainMin[(j >> 2) * TERRAIN_GRID + (i >> 2)];
                                    float q = terrainFine[j * FINE_GRID + i];
                                    if (float.IsNaN(p) || !(q > p + FINE_THRESHOLD)) continue;   // parent excluded, or nothing to add
                                    // outside the sides of the screen (or behind): no point transforming its polygons
                                    float xc = -half + (i + 0.5f) * FINE_CELL, zc = -half + (j + 0.5f) * FINE_CELL;
                                    // [revision 28] tested at the top AND at the parent floor: the column between them only grows
                                    // with a higher top, and a camera pitched down can move the top off screen while its lower part
                                    // (which revision 25 drew at the parent height) is still on it
                                    float xq = m[0] * xc + m[1] * q + m[2] * zc + m[3], wq = m[12] * xc + m[13] * q + m[14] * zc + m[15] + marginRow;
                                    float xp = m[0] * xc + m[1] * p + m[2] * zc + m[3], wp = m[12] * xc + m[13] * p + m[14] * zc + m[15] + marginRow;
                                    if ((xq > wq && xp > wp) || (-xq > wq && -xp > wp)) continue;
                                    FineColumn(m, d, w, h, L, i, j, q, cx, cy, cz, fi0, fi1, fj0, fj1);
                                    doneCount++;
                                }
                            Interlocked.Add(ref fineInJob, doneCount);
                        }
                    }
                }
                catch (Exception ex) { Loading.LogOnce("occlusion core, drawing", ex); }
                t3 = Stopwatch.GetTimestamp();
                if (t2 < t1) t2 = t1;   // error before the end of buildings
                if (t2p < t2) t2p = t2; // error before the end of Procedural Objects
                Interlocked.Add(ref rasterClearTicks, t1 - t0); Interlocked.Add(ref rasterBuildingsTicks, t2 - t1); Interlocked.Add(ref rasterPoTicks, t2p - t2); Interlocked.Add(ref rasterTerrainTicks, t3 - t2p);
                poCore[index] = poDrawn;
                coreBoxes[index] = boxes;
                corePolygons[index] = L.polygons;
                if (Interlocked.Decrement(ref phase1) == 0)
                {
                    Interlocked.Add(ref rasterPhase1Ticks, t3 - jobStart);   // wall-clock time up to the end of phase 1
                    for (int k = 0; k < n; k++) signals2[k].Set();
                }
                signals2[index].WaitOne();

                long t4 = Stopwatch.GetTimestamp();
                // [revision 5] bands aligned to 4 rows: every core also builds levels 1 and 2 of the pyramid for
                // its band (they are 15/16 of the pyramid work, before all on a single core at the end of the calculation)
                int parentLevel = Math.Min(2, pyramidWrite.Length - 1);
                try
                {
                    int y0 = (index * h / n) & ~3, y1 = index == n - 1 ? h : (((index + 1) * h / n) & ~3);
                    float[] dst = pyramidWrite[0];
                    float[][] pr = privateBuffers;
                    // [revision 5] one row at a time, one buffer at a time (sequential reading, without jumping between n buffers
                    // at every pixel): same minimum
                    for (int y = y0; y < y1; y++)
                    {
                        int row = y * w, rowEnd = row + w;
                        float[] p0 = pr[0];
                        for (int i = row; i < rowEnd; i++) dst[i] = p0[i];
                        for (int k = 1; k < n; k++)
                        {
                            float[] pk = pr[k];
                            for (int i = row; i < rowEnd; i++) { float q = pk[i]; if (q < dst[i]) dst[i] = q; }
                        }
                    }
                    for (int l = 1; l <= parentLevel; l++)
                        OccCore.PyramidRows(pyramidWrite, minPyramidWrite, levelWidth, levelHeight, l, y0 >> l, y1 == h ? levelHeight[l] : (y1 >> l));
                }
                catch (Exception ex) { Loading.LogOnce("occlusion core, pyramid", ex); }
                // [revision 27] overlay by type: who is the closest in every pixel of the band (only while the overlay is on;
                // after the pyramid and in its own try: an error here can only spoil the overlay)
                if (jobTypes)
                {
                    try
                    {
                        int y0 = (index * h / n) & ~3, y1 = index == n - 1 ? h : (((index + 1) * h / n) & ~3);
                        float[] dst = pyramidWrite[0];
                        byte[] tp = typeWrite; float[][] pe = jobPrivateBuildings, objectsByCore = jobPrivateObjects;
                        for (int i = y0 * w, rowEnd = y1 * w; i < rowEnd; i++)
                        {
                            float f = dst[i];
                            if (f >= float.MaxValue) { tp[i] = 0; continue; }
                            float me = float.MaxValue, mo = float.MaxValue;
                            for (int k = 0; k < n; k++) { if (pe[k][i] < me) me = pe[k][i]; if (objectsByCore[k][i] < mo) mo = objectsByCore[k][i]; }
                            tp[i] = f < mo ? (byte)1 : (mo < me ? (byte)3 : (byte)2);
                        }
                    }
                    catch (Exception) { }
                }
                Interlocked.Add(ref rasterMergeTicks, Stopwatch.GetTimestamp() - t4);
                if (Interlocked.Decrement(ref phase2) == 0)
                {
                    long t5 = Stopwatch.GetTimestamp();
                    try { for (int l = parentLevel + 1; l < pyramidWrite.Length; l++) OccCore.PyramidRows(pyramidWrite, minPyramidWrite, levelWidth, levelHeight, l, 0, levelHeight[l]); } catch (Exception ex) { Loading.LogOnce("occlusion core, last levels", ex); }
                    Interlocked.Add(ref rasterPyramidTicks, Stopwatch.GetTimestamp() - t5);
                    int sc = 0, po = 0, pd = 0;
                    for (int k = 0; k < n; k++) { sc += coreBoxes[k]; po += corePolygons[k]; pd += poCore[k]; }
                    Occluders = sc; Polygons = po; PoInBuffer = pd;
                    Interlocked.Add(ref ticksRaster, Stopwatch.GetTimestamp() - jobStart);
                    Interlocked.Increment(ref rastersDone);
                    jobFinished = true;
                    done.Set();
                }
            }
        }

        // [revision 36] WHERE THE GAME DRAWS A BUILDING. A building grown in a zone can stand on a lot deeper than its model: the game
        // draws it (model, props and LOD) at Building.CalculateMeshPosition, i.e. m_position moved along the lot by 4 m for
        // every cell of difference. Before, occluder and tested box stayed at m_position, 4-12 m away from the model.
        // Same formula as the game (CalculateLocalMeshOffset); no static state: also called by the cores.
        static float LotOffset(BuildingInfo info, int lengthM)
        {
            float s = (lengthM - info.m_cellLength) * 4f;
            return info.m_expandFrontYard ? s : -s;
        }

        // model as deep as the lot (every building placed by hand, almost all the others): m_position unchanged, no sine or cosine
        static Vector3 DrawnPosition(ref Building b, BuildingInfo info)
        {
            Vector3 p = b.m_position;
            if ((object)info == null) return p;
            float s = LotOffset(info, b.m_length);
            if (s != 0f)
            {
                float a = b.m_angle;
                p.x += (float)Math.Sin(a) * s;
                p.z -= (float)Math.Cos(a) * s;
            }
            return p;
        }

        // a building as an occluder: returns how many boxes it drew
        static int DrawBuilding(ref Building b, float[] m, float[] d, int w, int h, LocalRaster L, float[] c, float cx, float cy, float cz)
        {
            const Building.Flags WANTED_FLAGS = Building.Flags.Created | Building.Flags.Completed;
            const Building.Flags CHECKED_FLAGS = WANTED_FLAGS | Building.Flags.Deleted | Building.Flags.Hidden | Building.Flags.Collapsed;
            if ((b.m_flags & CHECKED_FLAGS) != WANTED_FLAGS) return 0;
            float dx = b.m_position.x - cx, dz = b.m_position.z - cz;
            float dist2 = dx * dx + dz * dz;
            if (dist2 > MAX_RADIUS * MAX_RADIUS) return 0;
            int idx = b.m_infoIndex;
            OccInfo oi = infoOcc[idx];
            if (oi == null) { Request(idx); return 0; }
            if (oi == EMPTY) return 0;
            Vector3 pos = DrawnPosition(ref b, oi.info);   // [revision 36] the point where the game draws the model
            if (dist2 > RADIUS * RADIUS)
            {
                dx = pos.x - cx; dz = pos.z - cz; dist2 = dx * dx + dz * dz;
                float dyc = pos.y - cy;
                float dist = (float)Math.Sqrt(dist2 + dyc * dyc);
                if (dist > MAX_RADIUS) return 0;
                float size = Math.Max(oi.mxy - oi.mny, Math.Max(oi.mxx - oi.mnx, oi.mxz - oi.mnz));
                if (size * jobFocal < PIXEL_MIN_FAR * dist) return 0;               // too small to count
                if (dx * jobForwardX + dz * jobForwardZ < -size) return 0;                           // behind the camera
            }
            // [revision 5] building entirely outside the view (sphere beyond a plane of the view pyramid, half a meter
            // of margin): none of its boxes can write a pixel (OccCore.TestBox would discard them one by one, after
            // sine, cosine and 8 corners per box). At street level this is the case for more than half of the nearby buildings.
            {
                float R = oi.radius;
                if (R <= 0f) { R = BoxesRadius(oi); oi.radius = R; }
                float[] P = jobPlanes;
                float bx = pos.x, by = pos.y, bz = pos.z;
                for (int k = 0; k < 25; k += 5)
                    if (P[k] * bx + P[k + 1] * by + P[k + 2] * bz + P[k + 3] < -(R + 0.5f) * P[k + 4]) return 0;
            }
            // [revision 22] camera closer than jobNearRadius to the real model (building bounds, rotated): the near
            // plane can cut one of its walls, the building does not occlude in this calculation
            float ca = (float)Math.Cos(b.m_angle), sa = (float)Math.Sin(b.m_angle);
            {
                float ex = cx - pos.x, ey = cy - pos.y, ez = cz - pos.z;
                float lx = ex * ca + ez * sa, ly = ey, lz = -ex * sa + ez * ca;
                float qx = lx < oi.mnx ? oi.mnx - lx : (lx > oi.mxx ? lx - oi.mxx : 0f);
                float qy = ly < oi.mny ? oi.mny - ly : (ly > oi.mxy ? ly - oi.mxy : 0f);
                float qz = lz < oi.mnz ? oi.mnz - lz : (lz > oi.mxz ? lz - oi.mxz : 0f);
                float rv = jobNearRadius;
                if (qx * qx + qy * qy + qz * qz < rv * rv) return 0;
            }
            float[] sc;
            if (oi.fallback)
            {
                float fx = (oi.mxx - oi.mnx) * jobFootprint * 0.5f, fz = (oi.mxz - oi.mnz) * jobFootprint * 0.5f;
                float mx = (oi.mnx + oi.mxx) * 0.5f, mz = (oi.mnz + oi.mxz) * 0.5f;
                sc = L.sc;
                sc[0] = mx - fx; sc[1] = oi.mny; sc[2] = mz - fz; sc[3] = mx + fx; sc[4] = oi.mny + (oi.mxy - oi.mny) * jobHeight; sc[5] = mz + fz;
            }
            else
            {
                // The game draws the detailed model only inside a sphere of radius 0.55 D centered 0.45 D in front of
                // the camera (D = m_minLodDistance, read every time: some mods change it). Outside there can be the
                // LOD: the shape valid for both is used. Margin: radius 0.5 D instead of 0.55.
                float D = oi.lod;
                BuildingInfo bi = oi.info; if ((object)bi != null) D = bi.m_minLodDistance;
                float sx = pos.x - (cx + jobForwardX * 0.45f * D), sy = pos.y - (cy + jobForwardY * 0.45f * D), sz = pos.z - (cz + jobForwardZ * 0.45f * D);
                bool detail = sx * sx + sy * sy + sz * sz < 0.25f * D * D;
                sc = detail ? oi.nearBoxes : oi.farBoxes;
            }
            if (sc == null || sc.Length < 6) return 0;
            float px = pos.x, py = pos.y, pz = pos.z;
            int doneCount = 0;
            for (int s = 0; s + 5 < sc.Length; s += 6)
            {
                if (IsTinyBox(sc, s, px + ((sc[s] + sc[s + 3]) * ca - (sc[s + 2] + sc[s + 5]) * sa) * 0.5f,
                    py + (sc[s + 1] + sc[s + 4]) * 0.5f, pz + ((sc[s] + sc[s + 3]) * sa + (sc[s + 2] + sc[s + 5]) * ca) * 0.5f, cx, cy, cz)) continue;
                int k = 0;
                for (int iy = 0; iy < 2; iy++)
                    for (int iz = 0; iz < 2; iz++)
                        for (int ix = 0; ix < 2; ix++)
                        {
                            float lx = ix == 0 ? sc[s] : sc[s + 3];
                            float lz = iz == 0 ? sc[s + 2] : sc[s + 5];
                            c[k++] = px + lx * ca - lz * sa;
                            c[k++] = py + (iy == 0 ? sc[s + 1] : sc[s + 4]);
                            c[k++] = pz + lx * sa + lz * ca;
                        }
                OccCore.TestBox(m, d, w, h, L, c, 0, cx, cy, cz);
                doneCount++;
            }
            return doneCount;
        }

        // ================================================================== [revision 9] PROCEDURAL OBJECTS AS OCCLUDERS
        // Whoever builds half a city with Procedural Objects (PO) had little occlusion: POs were hidden but did not
        // hide. Now LARGE POs act as occluders like buildings.
        // - Only those above a threshold (Settings.PoMinSize: second-longest side of the model): the thousands of
        //   small objects never enter the calculation.
        // - Shape: interior boxes derived from the model of every object (POs have editable vertices) with the same
        //   visibility method as buildings, on the shape threads; the models are read on the main thread,
        //   a few per frame. Without terrain below (raised or rotated object) it is also viewed from below.
        // - The cores receive an immutable SNAPSHOT (PoInstance) built on the main thread: never a PO object.
        //   For every calculation, a flag table says which PO objects are being drawn in that frame (PO
        //   rules: draw distance, hidden layer): a PO that PO does not draw does not occlude.
        // - Changes (moved, rotated, modified, deleted, hidden): PoCull sees them at every frame BEFORE the
        //   buffer calculation and removes the occluder; here the screen tiles that occluder covered are
        //   marked, so the objects remembered as hidden behind it are checked again (as for buildings).
        // This class does not name any PO type: without PO the delegates stay empty and nothing happens.
        public delegate void Callback();
        public static Callback PoScan;   // PoCull.Scan: before every buffer (main thread)
        public static Callback PoJob;      // PoCull.RunJob: from Update, slow work
        public static Callback PoCleanup;     // [revision 10] PoCull.Clean: when the city is closed
        public static int PoSeen;          // heartbeat: objects PO decided to draw since the last scan
        public static int PoGeneration;    // changes at every new city (ClearShapes)
        public static string PoState = "";
        public static int PoRegistered, PoInBuffer, PoCandidates, PoWaiting;
        public static bool PoNewPending;   // [revision 17]
        // [revision 28] for the A/B test: first pass done and the finer second pass along roads too
        public static bool TerrainReady { get { return !Active || !Settings.TerrainOccluder || (terrainReady && refineRow >= TERRAIN_GRID); } }

        const float PIXEL_MIN_PO = 6f;      // a PO counts as an occluder only if its largest face exceeds these calculation pixels
        const float PO_BUILDING_OPENING = 2f;   // [revision 19] POs made from a building: like buildings
        const float PO_OPENING = 0.5f;     // openings narrower than this count as closed (buildings: 2 m)
        const int PO_MAX_TRIANGLES = 150000;

        public struct PoOccluder
        {
            public float px, py, pz;                                   // position
            public float m00, m01, m02, m10, m11, m12, m20, m21, m22;  // rotation (local -> world)
            public float bnx, bny, bnz, bxx, bxy, bxz;                 // local bounds of the model (camera inside = does not occlude)
            public float radius;                                       // sphere around the position with all the boxes
            public float size;                                          // square root of the area of the largest face among the boxes
            public float[] sc;                                         // local boxes (6 numbers each), never modified
            public float[] tri;                                        // [revision 20] local triangles of a flat surface (10 numbers each: 3 vertices and the border sides)
            public bool ground;                                         // [revision 10] shape computed counting the terrain below as an opaque bottom
        }

        public sealed class PoInstance
        {
            public PoOccluder[] v; public int n;
            public int[] start;     // AREA_GRID * AREA_GRID + 1: first object of every 384 m square
            public float[] cell;    // per square: x min, z min, x max, z max of the content (with the radii), maximum size
        }

        public sealed class PoShape
        {
            public volatile int state;   // 0 = being computed, 1 = ready
            public float[] sc;           // null = no useful box (the object does not act as an occluder)
            public float[] tri;          // [revision 20] flat surface: local triangles (10 numbers each, see FlatShape); null = none
            public float radius, size;
        }

        sealed class PoAnalysis
        {
            public PoShape f; public Vector3[] v; public int[] t;
            public float mnx, mny, mnz, mxx, mxy, mxz;
            public bool ground; public string name; public int gen;
            public bool fromBuilding;   // [revision 19]
        }

        static readonly PoInstance PO_EMPTY = new PoInstance { v = new PoOccluder[0], n = 0, start = new int[AREA_GRID * AREA_GRID + 1], cell = new float[AREA_GRID * AREA_GRID * 5] };
        static PoInstance poCurrent = PO_EMPTY, jobPo = PO_EMPTY;
        static bool jobPoBelow;   // [revision 10] camera under the terrain in this calculation: POs with a "grounded" shape do not occlude
        static byte[] poFlagNext = new byte[0], poFlagOther = new byte[0], jobPoFlag = new byte[0];
        static int poVersion, poFrameScan = -1;
        static readonly List<float> poSpheres = new List<float>();
        static bool poAll;
        static readonly Queue<PoAnalysis> toAnalyzePo = new Queue<PoAnalysis>();
        static int analyzingPo, poAnalyzed, poFromCache;

        static void PoBefore(int f)
        {
            if (poFrameScan == f) return;
            poFrameScan = f;
            Callback a = PoScan;
            if (a == null) return;
            try { a(); }
            catch (Exception e) { PoBroken(e); }
        }

        // an error in the PO part (different PO version, missing field...): PO occluders turn off, the rest continues
        static void PoBroken(Exception e)
        {
            PoScan = null; PoJob = null;
            PoTurnOff();
            PoState = "PO occluders off (error: " + e.GetType().Name + ")";
            Loading.LogOnce("Procedural Objects as occluders, now off", e);
        }

        // [revision 10] city closed (Loading.Deactivate): the PO part lets go of the city objects and
        // disconnects; at the next loading Patch.ApplyPo reconnects it (PoCull.Connect)
        public static void PoCityEnd()
        {
            Callback p = PoCleanup;
            PoScan = null; PoJob = null; PoCleanup = null;
            if (p != null) { try { p(); } catch (Exception ex) { Loading.LogOnce("Procedural Objects, city closed", ex); } }
            PoTurnOff();
            jobPo = PO_EMPTY; jobPoFlag = new byte[0];   // (the cores are stopped or are finishing with their local copy)
        }

        // no PO occluder from now on; the whole screen must be checked again (if there were any)
        public static void PoTurnOff()
        {
            bool hadAny = poCurrent.n > 0;
            PoPublish(null, 0);
            if (hadAny) PoAllOccludersRemoved();
        }

        // n: number of valid occluders in the list. Returns the order: for every slot of the snapshot, the index in the list.
        // (main thread)
        public static int[] PoPublish(PoOccluder[] list, int timesSeen)
        {
            int n = list != null ? Math.Min(timesSeen, list.Length) : 0;
            if (n <= 0)
            {
                if (poCurrent != PO_EMPTY) poVersion++;
                poCurrent = PO_EMPTY; poFlagNext = new byte[0]; poFlagOther = new byte[0];
                PoRegistered = 0;
                return new int[0];
            }
            PoInstance snapshot = new PoInstance { v = new PoOccluder[n], n = n, start = new int[AREA_GRID * AREA_GRID + 1], cell = new float[AREA_GRID * AREA_GRID * 5] };
            int[] quad = new int[n], counts = new int[AREA_GRID * AREA_GRID + 1], order = new int[n];
            for (int i = 0; i < n; i++)
            {
                int gx = (int)((list[i].px + 8640f) / 384f), gz = (int)((list[i].pz + 8640f) / 384f);
                if (gx < 0) gx = 0; else if (gx >= AREA_GRID) gx = AREA_GRID - 1;      // outside the map: in the edge square (the real bounds
                if (gz < 0) gz = 0; else if (gz >= AREA_GRID) gz = AREA_GRID - 1;      // of the content are in "cell", not those of the square)
                quad[i] = gz * AREA_GRID + gx;
                counts[quad[i] + 1]++;
            }
            for (int g = 0; g < AREA_GRID * AREA_GRID; g++) counts[g + 1] += counts[g];
            Array.Copy(counts, snapshot.start, AREA_GRID * AREA_GRID + 1);
            for (int g = 0; g < AREA_GRID * AREA_GRID; g++) { int k = g * 5; snapshot.cell[k] = float.MaxValue; snapshot.cell[k + 1] = float.MaxValue; snapshot.cell[k + 2] = float.MinValue; snapshot.cell[k + 3] = float.MinValue; }
            for (int i = 0; i < n; i++)
            {
                int g = quad[i], where = counts[g]++;
                snapshot.v[where] = list[i];
                order[where] = i;
                int k = g * 5;
                float R = list[i].radius;
                if (list[i].px - R < snapshot.cell[k]) snapshot.cell[k] = list[i].px - R;
                if (list[i].pz - R < snapshot.cell[k + 1]) snapshot.cell[k + 1] = list[i].pz - R;
                if (list[i].px + R > snapshot.cell[k + 2]) snapshot.cell[k + 2] = list[i].px + R;
                if (list[i].pz + R > snapshot.cell[k + 3]) snapshot.cell[k + 3] = list[i].pz + R;
                if (list[i].size > snapshot.cell[k + 4]) snapshot.cell[k + 4] = list[i].size;
            }
            poCurrent = snapshot;
            poFlagNext = new byte[n]; poFlagOther = new byte[n];
            PoRegistered = n;
            poVersion++;
            return order;
        }

        // table to fill at every scan (one byte per slot of the current snapshot: 1 = PO is drawing it)
        public static byte[] PoFlag() { return poFlagNext; }

        // an occluder is gone (or no longer drawn): what it covered on screen must be checked again
        public static void PoOccluderRemoved(float x, float y, float z, float r)
        {
            if (poSpheres.Count < 4 * 512) { poSpheres.Add(x); poSpheres.Add(y); poSpheres.Add(z); poSpheres.Add(r); }
            else poAll = true;
            Interlocked.Increment(ref totalChanges);
        }

        public static void PoAllOccludersRemoved()
        {
            poAll = true;
            Interlocked.Increment(ref totalChanges);
        }

        // new shape to compute (main thread: v and t already read from the model and no longer touched)
        public static PoShape PoRequestShape(Vector3[] v, int[] t, Vector3 mn, Vector3 mx, bool grounded, string name, bool fromBuilding)
        {
            PoShape f = new PoShape();
            if (v == null || t == null || v.Length < 4 || t.Length < 12 || t.Length / 3 > PO_MAX_TRIANGLES) { f.state = 1; return f; }
            PoAnalysis a = new PoAnalysis { f = f, v = v, t = t, mnx = mn.x, mny = mn.y, mnz = mn.z, mxx = mx.x, mxy = mx.y, mxz = mx.z, ground = grounded, name = name, gen = shapesGen, fromBuilding = fromBuilding };
            lock (toAnalyzePo) toAnalyzePo.Enqueue(a);
            analysisSignal.Set();
            return f;
        }

        // [revision 20] FLAT SURFACE of Ploppable Asphalt (asphalt, pavement, gravel, grass), from PO or from props.
        // The model of these objects is written in a special way: the road shader draws it with z
        // multiplied by -2.2173 (the same correction PO uses for the selection outline). The real faces are
        // kept (at most the 256 largest): from above they cover exactly what they cover on screen. The road
        // shader is solid (no transparency), which is why this applies only to these objects.
        public const float PLOPPABLE_ASPHALT_Z = -2.2173f;
        const int FLAT_MAX = 256;

        public static PoShape FlatShape(List<Vector3> V, List<int> T, string name)
        {
            PoShape f = new PoShape();
            int nt = T.Count / 3;
            List<float> areas = new List<float>();
            List<int> which = new List<int>();
            for (int i = 0; i < nt; i++)
            {
                int ia = T[3 * i], ib = T[3 * i + 1], ic = T[3 * i + 2];
                if (ia < 0 || ib < 0 || ic < 0 || ia >= V.Count || ib >= V.Count || ic >= V.Count) continue;
                Vector3 a = V[ia], b = V[ib], c = V[ic];
                a.z *= PLOPPABLE_ASPHALT_Z; b.z *= PLOPPABLE_ASPHALT_Z; c.z *= PLOPPABLE_ASPHALT_Z;
                float ar = 0.5f * Vector3.Cross(b - a, c - a).magnitude;
                if (!(ar >= 0.05f) || float.IsInfinity(ar)) continue;   // (also NaN)
                areas.Add(ar); which.Add(i);
            }
            int k = which.Count;
            if (k > FLAT_MAX)
            {
                float[] keys = new float[k]; int[] orderIdx = new int[k];
                for (int i = 0; i < k; i++) { keys[i] = -areas[i]; orderIdx[i] = i; }
                Array.Sort(keys, orderIdx);
                List<int> q2 = new List<int>(); List<float> a2 = new List<float>();
                for (int i = 0; i < FLAT_MAX; i++) { q2.Add(which[orderIdx[i]]); a2.Add(areas[orderIdx[i]]); }
                which = q2; areas = a2; k = FLAT_MAX;
            }
            float amax = 0f, r2 = 0f;
            float[] tri = k > 0 ? new float[k * 10] : null;
            Vector3[] faceNormals = new Vector3[k];
            for (int j = 0; j < k; j++)
            {
                int i = which[j];
                for (int e = 0; e < 3; e++)
                {
                    Vector3 p = V[T[3 * i + e]];
                    p.z *= PLOPPABLE_ASPHALT_Z;
                    tri[j * 10 + e * 3] = p.x; tri[j * 10 + e * 3 + 1] = p.y; tri[j * 10 + e * 3 + 2] = p.z;
                    float n2 = p.x * p.x + p.y * p.y + p.z * p.z;
                    if (n2 > r2) r2 = n2;
                }
                Vector3 a0 = new Vector3(tri[j * 10], tri[j * 10 + 1], tri[j * 10 + 2]);
                Vector3 a1 = new Vector3(tri[j * 10 + 3], tri[j * 10 + 4], tri[j * 10 + 5]);
                Vector3 a2 = new Vector3(tri[j * 10 + 6], tri[j * 10 + 7], tri[j * 10 + 8]);
                faceNormals[j] = Vector3.Cross(a1 - a0, a2 - a0).normalized;
                if (areas[j] > amax) amax = areas[j];
            }
            // [revision 21] BORDER SIDES: a side is interior only if another kept triangle, almost in the same plane
            // (normals within 18 degrees), has the same side (same two points, to the millimeter: vertices duplicated for UVs
            // count as one). Along border sides only pixels entirely inside are covered; not along interior sides, otherwise
            // every joint between two triangles (the diagonal of squares, the radii of circles) would leave an uncovered line.
            // A side shared with a side face (thickness) stays a border: from some angles that face is not visible.
            if (tri != null)
            {
                Dictionary<string, List<int>> sides = new Dictionary<string, List<int>>();
                string[] sideKeys = new string[k * 3];
                for (int j = 0; j < k; j++)
                    for (int e = 0; e < 3; e++)
                    {
                        int o1 = j * 10 + e * 3, o2 = j * 10 + ((e + 1) % 3) * 3;
                        string c1 = PointMm(tri[o1], tri[o1 + 1], tri[o1 + 2]), c2 = PointMm(tri[o2], tri[o2 + 1], tri[o2 + 2]);
                        string ch = string.CompareOrdinal(c1, c2) < 0 ? c1 + "|" + c2 : c2 + "|" + c1;
                        sideKeys[j * 3 + e] = ch;
                        List<int> l;
                        if (!sides.TryGetValue(ch, out l)) { l = new List<int>(2); sides[ch] = l; }
                        l.Add(j);
                    }
                for (int j = 0; j < k; j++)
                {
                    int edges = 0;
                    for (int e = 0; e < 3; e++)
                    {
                        bool interior = false;
                        List<int> l = sides[sideKeys[j * 3 + e]];
                        for (int x = 0; x < l.Count; x++)
                            if (l[x] != j && Vector3.Dot(faceNormals[j], faceNormals[l[x]]) > 0.95f) { interior = true; break; }
                        if (!interior) edges |= 1 << e;
                    }
                    tri[j * 10 + 9] = edges;
                }
            }
            if (tri != null)
            {
                f.radius = (float)Math.Sqrt(r2) + 0.01f;
                f.size = (float)Math.Sqrt(2f * amax);   // a square made of two triangles: its side
                if (float.IsNaN(f.radius) || float.IsInfinity(f.radius)) tri = null;
                else f.tri = tri;
            }
            if (Settings.Diagnostics) LogFlat(name, nt, f.tri != null ? k : 0, "");
            f.state = 1;
            return f;
        }

        // an exclusion reason is written only once (thousands of asphalts discarded for the same shader
        // would slow down loading by writing the file thousands of times)
        static readonly HashSet<string> flatReasons = new HashSet<string>();
        static string PointMm(float x, float y, float z)
        {
            return Math.Round(x * 1000f) + "," + Math.Round(y * 1000f) + "," + Math.Round(z * 1000f);
        }

        public static void LogFlatExcluded(string name, string reason)
        {
            if (!Settings.Diagnostics || !flatReasons.Add(reason)) return;
            LogFlat(name, 0, 0, reason + " (first object; others with the same reason are not listed)");
        }

        static void LogFlat(string name, int triangles, int usedTriangles, string reason)
        {
            try
            {
                string r = (name ?? "?").Replace(';', ',') + " [flat" + (reason.Length > 0 ? ", not used: " + reason.Replace(';', ',') : "") + "];"
                    + triangles + ";-;0;" + usedTriangles + ";" + usedTriangles + ";-;0";
                lock (shapesLock)
                {
                    if (poShapesFile == null)
                    {
                        if (modFolder == null) return;
                        poShapesFile = Path.Combine(modFolder, "po_shapes.csv");
                        File.WriteAllText(poShapesFile, "object;triangles;size;on_ground;boxes;useful_boxes;filled_volume_pct;from_cache\n");
                    }
                    File.AppendAllText(poShapesFile, r + "\n");
                }
            }
            catch (Exception) { }
        }

        public static int PoShapeQueue()
        {
            int c;
            lock (toAnalyzePo) c = toAnalyzePo.Count;
            return c + Thread.VolatileRead(ref analyzingPo);
        }

        // shape thread. Same visibility method as buildings, with three differences: terrain below only if
        // the object really rests on it (a.ground), openings closed up to 0.5 m instead of 2, no growth "up to the
        // edge" where a wall is missing.
        static void AnalyzePo(PoAnalysis a)
        {
            PoShape f = a.f;
            if (a.gen != shapesGen) { f.state = 1; return; }
            MeshF m = Convert(a.v, a.t);
            if (m == null) { f.state = 1; return; }
            OccInfo oi = new OccInfo { mnx = a.mnx, mny = a.mny, mnz = a.mnz, mxx = a.mxx, mxy = a.mxy, mxz = a.mxz };
            ulong fingerprint = 1469598103934665603UL;
            fingerprint = Mix(fingerprint, SHAPES_VERSION); fingerprint = Mix(fingerprint, 9001); fingerprint = Mix(fingerprint, a.ground ? 1 : 0); fingerprint = MixF(fingerprint, a.fromBuilding ? PO_BUILDING_OPENING : PO_OPENING);
            fingerprint = MixMesh(fingerprint, a.v, a.t);
            fingerprint = MixF(fingerprint, oi.mnx); fingerprint = MixF(fingerprint, oi.mxx); fingerprint = MixF(fingerprint, oi.mny);
            fingerprint = MixF(fingerprint, oi.mxy); fingerprint = MixF(fingerprint, oi.mnz); fingerprint = MixF(fingerprint, oi.mxz);
            bool fromDisk = fingerprint != 0 && ReadShapeCache(fingerprint, oi);
            if (!fromDisk)
            {
                OccMesh.Grid g = OccMesh.NewGrid(oi.mnx, oi.mny, oi.mnz, oi.mxx, oi.mxy, oi.mxz);
                OccMesh.Vis view = new OccMesh.Vis();
                view.closedOpening = a.fromBuilding ? PO_BUILDING_OPENING : PO_OPENING;
                view.ground = a.ground;
                bool[] d1 = OccMesh.VisibleInterior(g, m.x, m.y, m.z, m.t, m.nt, view);
                if (a.gen != shapesGen) { f.state = 1; return; }
                int maxBoxes = (g.nx * g.dx) * (g.nz * g.dz) > 1600f ? 16 : 8;   // [revision 24] before 10 / 6
                // minimum height 0.2 m and minimum footprint 0.5 m2: a thin wall is a useful occluder (the real filter is below)
                float[] core = OccMesh.MaximalBoxes(g, d1, 0.2f, maxBoxes, 0.5f);
                float[] grownBoxes = (float[])core.Clone();
                OccMesh.Grow(grownBoxes, m.x, m.y, m.z, m.t, m.nt, g, false);
                int ta, sa;
                grownBoxes = OccMesh.Verify(core, grownBoxes, g, m.x, m.y, m.z, m.t, m.nt, view, out ta, out sa);
                oi.nearBoxes = grownBoxes;
                if (a.gen != shapesGen) { f.state = 1; return; }
                if (fingerprint != 0) WriteShapeCache(fingerprint, oi);
            }
            else Interlocked.Increment(ref poFromCache);
            // useful boxes: largest face at least 3 x 3 m (or 2 m by 4.5), thickness at least 10 cm, inside the bounds.
            // Every face shrinks by 4 cm: with PO cubes the voxels match the walls and the box would reach
            // EXACTLY the surface of the model (for buildings this almost never happens).
            const float INSET = 0.04f;
            List<float> goodBoxes = new List<float>();
            float[] sc = oi.nearBoxes;
            float maxSize = 0f;
            if (sc != null)
                for (int i = 0; i + 5 < sc.Length; i += 6)
                {
                    float x0 = Math.Max(sc[i], oi.mnx) + INSET, y0 = Math.Max(sc[i + 1], oi.mny) + INSET, z0 = Math.Max(sc[i + 2], oi.mnz) + INSET;
                    float x1 = Math.Min(sc[i + 3], oi.mxx) - INSET, y1 = Math.Min(sc[i + 4], oi.mxy) - INSET, z1 = Math.Min(sc[i + 5], oi.mxz) - INSET;
                    float a1 = x1 - x0, a2 = y1 - y0, a3 = z1 - z0, tmp;
                    if (a1 < a2) { tmp = a1; a1 = a2; a2 = tmp; }
                    if (a2 < a3) { tmp = a2; a2 = a3; a3 = tmp; }
                    if (a1 < a2) { tmp = a1; a1 = a2; a2 = tmp; }
                    if (!(a3 >= 0.1f) || !(a2 >= 2f) || !(a1 * a2 >= 9f)) continue;
                    goodBoxes.Add(x0); goodBoxes.Add(y0); goodBoxes.Add(z0); goodBoxes.Add(x1); goodBoxes.Add(y1); goodBoxes.Add(z1);
                    float dm = (float)Math.Sqrt(a1 * a2);
                    if (dm > maxSize) maxSize = dm;
                }
            if (Settings.Diagnostics) LogPoShape(a, m, oi, goodBoxes.Count / 6, fromDisk);
            if (goodBoxes.Count >= 6)
            {
                float[] r = goodBoxes.ToArray();
                float rr = (float)Math.Sqrt(MaxNorm2(r, 0f)) + 0.01f;
                if (!float.IsNaN(rr) && !float.IsInfinity(rr)) { f.radius = rr; f.size = maxSize; f.sc = r; }
            }
            Interlocked.Increment(ref poAnalyzed);
            f.state = 1;
        }

        static string poShapesFile;
        static void LogPoShape(PoAnalysis a, MeshF m, OccInfo oi, int usefulTriangles, bool fromDisk)
        {
            try
            {
                float vol = (oi.mxx - oi.mnx) * (oi.mxy - oi.mny) * (oi.mxz - oi.mnz);
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                string r = (a.name ?? "?").Replace(';', ',') + ";" + m.nt + ";"
                    + (oi.mxx - oi.mnx).ToString("0.0", ci) + "x" + (oi.mxz - oi.mnz).ToString("0.0", ci) + "x" + (oi.mxy - oi.mny).ToString("0.0", ci) + ";"
                    + (a.ground ? "1" : "0") + ";" + (oi.nearBoxes != null ? oi.nearBoxes.Length / 6 : 0) + ";" + usefulTriangles + ";"
                    + (100f * Volume(oi.nearBoxes) / Math.Max(vol, 0.001f)).ToString("0", ci) + ";" + (fromDisk ? "1" : "0");
                lock (shapesLock)
                {
                    if (poShapesFile == null)
                    {
                        if (modFolder == null) return;
                        poShapesFile = Path.Combine(modFolder, "po_shapes.csv");
                        File.WriteAllText(poShapesFile, "object;triangles;size;on_ground;boxes;useful_boxes;filled_volume_pct;from_cache\n");
                    }
                    File.AppendAllText(poShapesFile, r + "\n");
                }
            }
            catch (Exception) { }
        }

        // worker core: the PO occluders of a row of squares. Returns the boxes drawn.
        static int PoRow(PoInstance snapshot, byte[] fl, int z, float[] m, float[] d, int w, int h, LocalRaster L, float[] c, float cx, float cy, float cz, ref int drawnCount)
        {
            int doneCount = 0;
            int[] ini = snapshot.start; float[] cb = snapshot.cell; PoOccluder[] v = snapshot.v; float[] P = jobPlanes;
            float focalNow = jobFocal;
            bool isBelow = jobPoBelow;
            for (int x = 0; x < AREA_GRID; x++)
            {
                int ce = z * AREA_GRID + x, i0 = ini[ce], i1 = ini[ce + 1];
                if (i0 >= i1) continue;
                int kc = ce * 5;
                // square entirely too far, or with all objects too small from here: skipped without looking at them
                float ddx = cb[kc] - cx; if (ddx < 0f) { ddx = cx - cb[kc + 2]; if (ddx < 0f) ddx = 0f; }
                float ddz = cb[kc + 1] - cz; if (ddz < 0f) { ddz = cz - cb[kc + 3]; if (ddz < 0f) ddz = 0f; }
                float dmin2 = ddx * ddx + ddz * ddz;
                if (dmin2 > MAX_RADIUS * MAX_RADIUS) continue;
                float lim = cb[kc + 4] * focalNow;
                if (lim * lim < PIXEL_MIN_PO * PIXEL_MIN_PO * dmin2) continue;
                for (int i = i0; i < i1; i++)
                {
                    if (fl[i] == 0) continue;   // PO is not drawing it (draw distance, hidden layer, being edited)
                    if (isBelow && v[i].ground) continue;   // [revision 10] camera underground: the "bottom" of this shape is not there
                    float px = v[i].px, py = v[i].py, pz = v[i].pz;
                    float ex = cx - px, ey = cy - py, ez = cz - pz;
                    float R = v[i].radius;
                    float dn = (float)Math.Sqrt(ex * ex + ey * ey + ez * ez) - R;
                    if (dn > MAX_RADIUS) continue;
                    if (dn > 0f && v[i].size * focalNow < PIXEL_MIN_PO * dn) continue;                 // too small on screen
                    bool isOutside = false;
                    for (int k = 0; k < 25; k += 5)
                        if (P[k] * px + P[k + 1] * py + P[k + 2] * pz + P[k + 3] < -(R + 0.5f) * P[k + 4]) { isOutside = true; break; }
                    if (isOutside) continue;
                    float m00 = v[i].m00, m01 = v[i].m01, m02 = v[i].m02, m10 = v[i].m10, m11 = v[i].m11, m12 = v[i].m12, m20 = v[i].m20, m21 = v[i].m21, m22 = v[i].m22;
                    // camera inside the volume of the model (shed, dome, closed portico: from inside you see
                    // the interior, and the interior boxes would cover what is in there): the object does not occlude
                    float lx = m00 * ex + m10 * ey + m20 * ez, ly = m01 * ex + m11 * ey + m21 * ez, lz = m02 * ex + m12 * ey + m22 * ez;
                    if (lx > v[i].bnx - 1f && lx < v[i].bxx + 1f && ly > v[i].bny - 1f && ly < v[i].bxy + 1f && lz > v[i].bnz - 1f && lz < v[i].bxz + 1f) continue;
                    float[] sc = v[i].sc;
                    // [revision 22] interior boxes and near plane: as for buildings (see jobNearRadius). The flat
                    // surfaces below are the real faces, clipped by the near plane as the game does: they stay.
                    if (sc != null)
                    {
                        float qx = lx < v[i].bnx ? v[i].bnx - lx : (lx > v[i].bxx ? lx - v[i].bxx : 0f);
                        float qy = ly < v[i].bny ? v[i].bny - ly : (ly > v[i].bxy ? ly - v[i].bxy : 0f);
                        float qz = lz < v[i].bnz ? v[i].bnz - lz : (lz > v[i].bxz ? lz - v[i].bxz : 0f);
                        if (qx * qx + qy * qy + qz * qz < jobNearRadius * jobNearRadius) sc = null;
                    }
                    if (sc != null)   // [revision 20] flat surfaces have no boxes
                    for (int s = 0; s + 5 < sc.Length; s += 6)
                    {
                        float mbx = (sc[s] + sc[s + 3]) * 0.5f, mby = (sc[s + 1] + sc[s + 4]) * 0.5f, mbz = (sc[s + 2] + sc[s + 5]) * 0.5f;
                        if (IsTinyBox(sc, s, px + m00 * mbx + m01 * mby + m02 * mbz, py + m10 * mbx + m11 * mby + m12 * mbz,
                            pz + m20 * mbx + m21 * mby + m22 * mbz, cx, cy, cz)) continue;
                        int q = 0;
                        for (int iy = 0; iy < 2; iy++)
                            for (int iz = 0; iz < 2; iz++)
                                for (int ix = 0; ix < 2; ix++)
                                {
                                    float bx = ix == 0 ? sc[s] : sc[s + 3], by = iy == 0 ? sc[s + 1] : sc[s + 4], bz = iz == 0 ? sc[s + 2] : sc[s + 5];
                                    c[q++] = px + m00 * bx + m01 * by + m02 * bz;
                                    c[q++] = py + m10 * bx + m11 * by + m12 * bz;
                                    c[q++] = pz + m20 * bx + m21 * by + m22 * bz;
                                }
                        OccCore.TestBox(m, d, w, h, L, c, 0, cx, cy, cz);
                        doneCount++;
                    }
                    // [revision 20] flat surface (Ploppable Asphalt): its real faces are drawn, only those
                    // facing the camera (as the graphics card does: an asphalt cannot be seen from below, it does not occlude)
                    float[] tr = v[i].tri;
                    if (tr != null)
                        for (int s = 0; s + 9 < tr.Length; s += 10)
                        {
                            float ax = px + m00 * tr[s] + m01 * tr[s + 1] + m02 * tr[s + 2], ay = py + m10 * tr[s] + m11 * tr[s + 1] + m12 * tr[s + 2], az = pz + m20 * tr[s] + m21 * tr[s + 1] + m22 * tr[s + 2];
                            float bx = px + m00 * tr[s + 3] + m01 * tr[s + 4] + m02 * tr[s + 5], by = py + m10 * tr[s + 3] + m11 * tr[s + 4] + m12 * tr[s + 5], bz = pz + m20 * tr[s + 3] + m21 * tr[s + 4] + m22 * tr[s + 5];
                            float qx = px + m00 * tr[s + 6] + m01 * tr[s + 7] + m02 * tr[s + 8], qy = py + m10 * tr[s + 6] + m11 * tr[s + 7] + m12 * tr[s + 8], qz = pz + m20 * tr[s + 6] + m21 * tr[s + 7] + m22 * tr[s + 8];
                            float ux = bx - ax, uy = by - ay, uz = bz - az, wx = qx - ax, wy = qy - ay, wz = qz - az;
                            // normal (b - a) x (c - a): toward the visible face (Unity convention)
                            float nx = uy * wz - uz * wy, ny = uz * wx - ux * wz, nz = ux * wy - uy * wx;
                            if (nx * (cx - ax) + ny * (cy - ay) + nz * (cz - az) <= 0f) continue;
                            // every vertex moves 15 cm farther along its line from the camera: on screen the
                            // triangle stays identical, but it is farther everywhere (1/w interpolated from all smaller
                            // values). A decal or a thin object laid on the asphalt is never hidden by
                            // rounding.
                            MoveAway(ref ax, ref ay, ref az, cx, cy, cz);
                            MoveAway(ref bx, ref by, ref bz, cx, cy, cz);
                            MoveAway(ref qx, ref qy, ref qz, cx, cy, cz);
                            L.px[0] = ax; L.py[0] = ay; L.pz[0] = az;
                            L.px[1] = bx; L.py[1] = by; L.pz[1] = bz;
                            L.px[2] = qx; L.py[2] = qy; L.pz[2] = qz;
                            OccCore.Polygon(m, d, w, h, L, 3, (int)tr[s + 9]);   // [revision 21] border sides: only pixels entirely inside
                            doneCount++;
                        }
                    drawnCount++;
                }
            }
            return doneCount;
        }

        // [revision 24] with more boxes per building, those whose longest side from far away is below one calculation
        // pixel are not drawn: at most they would cover an isolated pixel (usually on the building edge, where
        // it matters little), and they are useless work for the cores. Threshold deliberately low: for fps what matters is hiding more on the
        // main thread, not saving on the cores. Skipping an occluder never hides anything wrongly.
        // (cx, cy, cz) camera; (wx, wy, wz) center of the box in the world.
        const float PIXEL_BOX = 1f;
        static bool IsTinyBox(float[] sc, int s, float wx, float wy, float wz, float cx, float cy, float cz)
        {
            float side = Math.Max(sc[s + 3] - sc[s], Math.Max(sc[s + 4] - sc[s + 1], sc[s + 5] - sc[s + 2]));
            float dp = (wx - cx) * jobForwardX + (wy - cy) * jobForwardY + (wz - cz) * jobForwardZ;
            return dp > side && side * jobFocal < PIXEL_BOX * dp;
        }

        const float FLAT_OFFSET = 0.15f;
        static void MoveAway(ref float x, ref float y, ref float z, float cx, float cy, float cz)
        {
            float ex = x - cx, ey = y - cy, ez = z - cz;
            float dd = (float)Math.Sqrt(ex * ex + ey * ey + ez * ez);
            if (!(dd > 0.001f)) return;
            float k = 1f + FLAT_OFFSET / dd;
            x = cx + ex * k; y = cy + ey * k; z = cz + ez * k;
        }

        // ================================================================== object tests (main thread)
        static float[] pts = new float[16 * 3];

        static void PointsAABB(float x0, float y0, float z0, float x1, float y1, float z1)
        {
            int k = 0;
            for (int v = 0; v < 8; v++)
            {
                pts[k++] = (v & 1) != 0 ? x1 : x0;
                pts[k++] = (v & 4) != 0 ? y1 : y0;
                pts[k++] = (v & 2) != 0 ? z1 : z0;
            }
        }

        // [revision 6] sine and cosine of an object's angle: direct-index table (16384 entries). The objects
        // tested are the same from one frame to the next, with the same angle: almost always the pair is already in the
        // table and the two calls to Math.Sin / Math.Cos are saved (alone about a fifth of the time of a
        // full check of a prop). The returned value is EXACTLY the same as before (the entry applies only to
        // the very same number; the keys start from NaN, which is not equal to any angle).
        // Main thread only (like pts).
        // [revision 13] 65536 entries, not 16384: prop angles are multiples of 2 pi / 65536, and with 16384 entries
        // the four angles a quarter turn apart (k, k + 16384, ...) ended up in the same entry, i.e.
        // exactly the four directions of a grid city: objects tested in turn with those angles
        // evicted each other and sine and cosine were recomputed almost every time. Now really one entry per angle
        // (768 KB instead of 192, only the used entries touched). The returned values are the same: only how many
        // times they are recomputed changes. Public: size culling also uses it (oriented decals).
        const int SIN_COS_ENTRIES = 1 << 16;
        static float[] sinCosKey, sinCosValue;

        public static void SinCos(float a, out float sa, out float ca)
        {
            float[] ch = sinCosKey;
            if (ch == null)
            {
                ch = new float[SIN_COS_ENTRIES];
                for (int i = 0; i < SIN_COS_ENTRIES; i++) ch[i] = float.NaN;
                sinCosValue = new float[2 * SIN_COS_ENTRIES];
                sinCosKey = ch;
            }
            // 65536 / 2 pi: game prop angles are multiples of 2 pi / 65536 -> one entry per angle
            int h = (int)(a * 10430.378f) & (SIN_COS_ENTRIES - 1);
            float[] v = sinCosValue;
            if (ch[h] == a) { sa = v[2 * h]; ca = v[2 * h + 1]; return; }
            ca = (float)Math.Cos(a); sa = (float)Math.Sin(a);
            ch[h] = a; v[2 * h] = sa; v[2 * h + 1] = ca;
        }

        // [revision 6] the (axis-aligned) bounding rectangle of the 8 corners that PointsOBB would write, without writing them:
        // minimum and maximum of every coordinate computed with the same operations and in the same order as the corners
        // (rounding is monotonic: the minimum of the corners is the corner made with the minimum terms), so they are
        // the same numbers the loop over the 8 points would give.
        static float boxMinX, boxMinY, boxMinZ, boxMaxX, boxMaxY, boxMaxZ;

        static void ScreenRectOBB(Vector3 pos, float sa, float ca, Vector3 localMin, Vector3 localMax, float margin)
        {
            float lx0 = localMin.x - margin, lx1 = localMax.x + margin, ly0 = localMin.y - margin, ly1 = localMax.y + margin, lz0 = localMin.z - margin, lz1 = localMax.z + margin;
            // x = pos.x + lx * ca - lz * sa ;  z = pos.z + lx * sa + lz * ca ;  y = pos.y + ly
            float a0 = lx0 * ca, a1 = lx1 * ca, b0 = lz0 * sa, b1 = lz1 * sa, c0 = lx0 * sa, c1 = lx1 * sa, d0 = lz0 * ca, d1 = lz1 * ca, t;
            if (a0 > a1) { t = a0; a0 = a1; a1 = t; }
            if (b0 > b1) { t = b0; b0 = b1; b1 = t; }
            if (c0 > c1) { t = c0; c0 = c1; c1 = t; }
            if (d0 > d1) { t = d0; d0 = d1; d1 = t; }
            boxMinX = pos.x + a0 - b1; boxMaxX = pos.x + a1 - b0;
            boxMinZ = pos.z + c0 + d0; boxMaxZ = pos.z + c1 + d1;
            float y0 = pos.y + ly0, y1 = pos.y + ly1;
            if (y0 > y1) { t = y0; y0 = y1; y1 = t; }
            boxMinY = y0; boxMaxY = y1;
        }

        // [revision 6] horizontal radius, around the position, of the box PointsOBB would write (the corner
        // farthest from the vertical axis; it does not depend on rotation), a hair generous: for the cylinder test
        static float RadiusOBB(Vector3 localMin, Vector3 localMax, float margin)
        {
            float a = localMin.x - margin, b = localMax.x + margin, c = localMin.z - margin, d = localMax.z + margin;
            a *= a; b *= b; c *= c; d *= d;
            return Mathf.Sqrt((a > b ? a : b) + (c > d ? c : d)) * 1.0001f;
        }

        static void PointsOBB(Vector3 pos, float sa, float ca, Vector3 localMin, Vector3 localMax, float margin)
        {
            int k = 0;
            for (int v = 0; v < 8; v++)
            {
                float lx = (v & 1) != 0 ? localMax.x + margin : localMin.x - margin;
                float ly = (v & 4) != 0 ? localMax.y + margin : localMin.y - margin;
                float lz = (v & 2) != 0 ? localMax.z + margin : localMin.z - margin;
                pts[k++] = pos.x + lx * ca - lz * sa;
                pts[k++] = pos.y + ly;
                pts[k++] = pos.z + lx * sa + lz * ca;
            }
        }

        // adds the shadow footprint: every corner projected along the light down to the base height.
        // baseY: height on which the shadow falls (NaN = base of the object; for elevated roads = terrain)
        static bool shadowTruncated;

        static void AddShadow(float fixedBase)
        {
            shadowTruncated = false;
            float baseY = float.MaxValue;
            for (int v = 0; v < 8; v++) if (pts[v * 3 + 1] < baseY) baseY = pts[v * 3 + 1];
            if (!float.IsNaN(fixedBase) && fixedBase < baseY)
            {
                // [revision 29c] base unknown (-infinity): the shadow counts as truncated (the object is drawn, at least its
                // shadow); a finite base far down keeps the points finite
                if (fixedBase > float.NegativeInfinity) baseY = fixedBase;
                else { baseY -= SHADOW_MAX * 10f; shadowTruncated = true; }
            }
            float length = Mathf.Sqrt(shadowX * shadowX + shadowZ * shadowZ);
            for (int v = 0; v < 8; v++)
            {
                float height = pts[v * 3 + 1] - baseY;
                float l = height * length;
                float f = 1f;
                if (l > SHADOW_MAX) { f = SHADOW_MAX / l; shadowTruncated = true; }
                pts[24 + v * 3] = pts[v * 3] + shadowX * height * f;
                pts[24 + v * 3 + 1] = baseY;
                pts[24 + v * 3 + 2] = pts[v * 3 + 2] + shadowZ * height * f;
            }
        }

        // [revision 5] test of a rectangle already projected on screen, against the buffer
        static bool TestProjected(float minW, float mnx, float mxx, float mny, float mxy)
        {
            float near = minW - (mode == 1 ? 0.05f : 0.1f);
            if (!(near >= OccCore.NEAR)) { reason = REASON_BEHIND; return false; }   // [revision 28] NaN too: visible
            int x0 = (int)Math.Floor(mnx - 1f), x1 = (int)Math.Ceiling(mxx + 1f);
            int y0 = (int)Math.Floor(mny - 1f), y1 = (int)Math.Ceiling(mxy + 1f);
            if (x1 < 0 || y1 < 0 || x0 >= W || y0 >= H) { reason = REASON_EDGE; return false; }       // outside the screen: the game decides
            if (x0 < 0 || y0 < 0 || x1 >= W || y1 >= H)
            {
                if (mode != 1) { reason = REASON_EDGE; return false; }           // with the old buffer the edges are not certain
                if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0; if (x1 >= W) x1 = W - 1; if (y1 >= H) y1 = H - 1;
            }
            reason = REASON_UNCOVERED;
            MergeRect(x0, y0, x1, y1);
            bool covered = OccCore.TestRect(pyramidRead, minPyramidRead, levelWidth, x0, x1, y0, y1, near);
            if (!covered && diagFrame) CountOpen(x0, y0, x1, y1, near);
            return covered;
        }

        // ---- diagnostics: why an object was NOT hidden
        const int REASON_UNCOVERED = 0, REASON_BEHIND = 1, REASON_EDGE = 2, REASON_SHADOW = 3, REASON_OUTSIDE_SHADOW = 4, REASON_CACHE = 5, REASON_COUNT = 6;
        static readonly string[] REASON_NAMES = { "not covered", "crosses the camera plane", "screen edge", "shadow may show", "outside view but shadow may enter", "seen in the last frames" };
        static int reason;
        static long[] reasons = new long[CATEGORY_COUNT * REASON_COUNT];
        static float evaluatedX, evaluatedY, evaluatedZ, evaluatedRadius;
        static int listFrame = -1;
        static System.Text.StringBuilder list;
        static int listRows;
        // [revision 4] in the list frame: no memory of "recently visible" objects (every visible object is
        // checked again and written with ITS position and ITS reason: before, the "seen in the last frames" lines
        // carried the position of the last object really checked, i.e. of another object), plus the rectangle
        // tested on the buffer (pixels) and how many of its pixels are uncovered: few = gap between occluders, many = open area
        static bool diagFrame;
        static int diagRw = -1, diagRh, diagOpen;
        static string diagNote;
        static bool marginsWritten;

        static void CountOpen(int x0, int y0, int x1, int y1, float near)
        {
            diagRw = x1 - x0 + 1; diagRh = y1 - y0 + 1;
            float[] d = pyramidRead[0];
            int n = 0;
            for (int y = y0; y <= y1; y++)
            {
                int row = y * W;
                for (int x = x0; x <= x1; x++) if (d[row + x] >= near) n++;
            }
            diagOpen = n;
        }

        static void NoteReason(int cat, int mv)
        {
            reasons[cat * REASON_COUNT + mv]++;
            if (list != null && listFrame == currentFrame && listRows < 5000)
            {
                float dx = evaluatedX - camPosRead.x, dy = evaluatedY - camPosRead.y, dz = evaluatedZ - camPosRead.z;
                list.Append(KEYS[cat]).Append(';').Append(REASON_NAMES[mv]).Append(';')
                      .Append(evaluatedX.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                      .Append(evaluatedY.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                      .Append(evaluatedZ.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                      .Append(evaluatedRadius.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                      .Append(Mathf.Sqrt(dx * dx + dy * dy + dz * dz).ToString("0", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
                if (diagRw >= 0 && (mv == REASON_UNCOVERED || mv == REASON_SHADOW)) list.Append(diagRw).Append(';').Append(diagRh).Append(';').Append(diagOpen).Append(';');
                else list.Append(";;;");
                if (diagNote != null) list.Append(diagNote);
                list.Append('\n');
                diagNote = null;
                listRows++;
            }
        }

        // 0 = visible; 1 = hidden with its shadow; 2 = body hidden but the shadow could be visible
        static int Evaluate(bool shadow, float cx, float cy, float cz, float radius) { return Evaluate(shadow, cx, cy, cz, radius, float.NaN); }

        // [revision 29c] the shadow falls down to the real terrain (GroundBase) from the box of the 8 corners in pts (also the
        // box of a cell or an area); with shadowsActive only, when the shadow decides
        static float EvaluateBase(float shadowBase)
        {
            float bx0 = float.MaxValue, bz0 = float.MaxValue, bx1 = float.MinValue, bz1 = float.MinValue, yb = float.MaxValue, ya = float.MinValue;
            for (int v = 0; v < 24; v += 3)
            {
                float x = pts[v], y = pts[v + 1], z = pts[v + 2];
                if (x < bx0) bx0 = x; if (x > bx1) bx1 = x;
                if (y < yb) yb = y; if (y > ya) ya = y;
                if (z < bz0) bz0 = z; if (z > bz1) bz1 = z;
            }
            float bs = GroundBase(bx0, bz0, bx1, bz1, yb, ya);
            return float.IsNaN(shadowBase) || bs < shadowBase ? bs : shadowBase;
        }

        // all of the first n points outside the same plane of the view pyramid (left, right, above, below, behind).
        // Test on the planes in homogeneous coordinates: it also works for points behind the camera. Pyramid widened by 3%.
        static bool IsOutOfView(int n)
        {
            float[] m = viewProjRead;
            int left = 0, right = 0, below = 0, above = 0, behind = 0;
            for (int v = 0; v < n; v++)
            {
                float x = pts[v * 3], y = pts[v * 3 + 1], z = pts[v * 3 + 2];
                float cw = m[12] * x + m[13] * y + m[14] * z + m[15];
                float cx = m[0] * x + m[1] * y + m[2] * z + m[3];
                float cy = m[4] * x + m[5] * y + m[6] * z + m[7];
                float w = cw * 1.03f;
                if (cx > w) right++;
                if (cx < -w) left++;
                if (cy > w) above++;
                if (cy < -w) below++;
                if (cw < 0f) behind++;   // behind the camera (not "within 1 m in front": there an object can be visible)
            }
            return right == n || left == n || above == n || below == n || behind == n;
        }

        // [revision 5] IsOutOfView(8) and the projection of the 8 corners (OccCore.Project) in ONE single pass: before every
        // corner was transformed twice (once for the planes of the view pyramid, once for the screen rectangle).
        // Returns true if the volume is entirely outside the view (like IsOutOfView(8)); otherwise leaves in prBehind
        // whether a corner is behind the near plane (Project would have answered false) and in prMinW, prMnx... the rectangle.
        static float prMinW, prMnx, prMxx, prMny, prMxy;
        static bool prBehind;

        static bool OutOfViewProject()
        {
            float[] m = viewProjRead, p = pts;
            float m0 = m[0], m1 = m[1], m2 = m[2], m3 = m[3], m4 = m[4], m5 = m[5], m6 = m[6], m7 = m[7], m12 = m[12], m13 = m[13], m14 = m[14], m15 = m[15];
            int w = W, h = H;
            int left = 0, right = 0, below = 0, above = 0, behindCount = 0;
            bool behind = false;
            float minW = float.MaxValue, mnx = float.MaxValue, mxx = float.MinValue, mny = float.MaxValue, mxy = float.MinValue;
            for (int k = 0; k < 24; k += 3)
            {
                float x = p[k], y = p[k + 1], z = p[k + 2];
                float cw = m12 * x + m13 * y + m14 * z + m15;
                float cx = m0 * x + m1 * y + m2 * z + m3;
                float cy = m4 * x + m5 * y + m6 * z + m7;
                float wl = cw * 1.03f;
                if (cx > wl) right++;
                if (cx < -wl) left++;
                if (cy > wl) above++;
                if (cy < -wl) below++;
                if (cw < 0f) behindCount++;
                if (cw < OccCore.NEAR) behind = true;
                else if (!behind)
                {
                    float inv = 1f / cw;
                    float px = (cx * inv * 0.5f + 0.5f) * w;
                    float py = (cy * inv * 0.5f + 0.5f) * h;
                    if (cw < minW) minW = cw;
                    if (px < mnx) mnx = px; if (px > mxx) mxx = px;
                    if (py < mny) mny = py; if (py > mxy) mxy = py;
                }
            }
            if (right == 8 || left == 8 || above == 8 || below == 8 || behindCount == 8) return true;
            prBehind = behind; prMinW = minW; prMnx = mnx; prMxx = mxx; prMny = mny; prMxy = mxy;
            return false;
        }

        static long outOfView;

        // object entirely outside the view: the game would prepare it anyway (Unity then discards it), it only costs CPU.
        // It is skipped if its shadow too (and lights and effects, already in the box margins) stays outside.
        // the last "hidden" result comes from out-of-view (not from something covering it): it does not count for the automatic pause,
        // because the game would discard those objects anyway after preparing them
        static bool lastOutside;
        static bool[] cellOutside = new bool[270 * 270];

        static int EvaluateOutside(bool shadow, float cx, float cy, float cz, float radius, float shadowBase)
        {
            lastOutside = true;
            if (!shadow || !(shadowsActive || shadowsUnknown)) { outOfView++; return 1; }
            float dx = cx - camPosRead.x, dy = cy - camPosRead.y, dz = cz - camPosRead.z;
            float dist = Mathf.Sqrt(dx * dx + dy * dy + dz * dz) - radius;
            if (shadowsUnknown) { if (dist > shadowDist) { outOfView++; return 1; } reason = REASON_OUTSIDE_SHADOW; return 0; }
            shadowBase = EvaluateBase(shadowBase);   // [revision 29c]
            float ymin = float.MaxValue, ymax = float.MinValue;
            for (int v = 0; v < 8; v++) { float y = pts[v * 3 + 1]; if (y < ymin) ymin = y; if (y > ymax) ymax = y; }
            if (!float.IsNaN(shadowBase) && shadowBase < ymin) ymin = shadowBase;
            float shadowLength = (ymax - ymin) * Mathf.Sqrt(shadowX * shadowX + shadowZ * shadowZ);
            if (dist - shadowLength > shadowDist) { outOfView++; return 1; }
            AddShadow(shadowBase);
            if (!shadowTruncated && IsOutOfView(16)) { outOfView++; return 1; }
            reason = REASON_OUTSIDE_SHADOW;
            return 0;
        }

        // ---- 64 m CELLS (the same as the game grid). For every cell the bounding rectangle of all its
        // fixed content is kept (buildings, roads, intersections, props, trees, with the wide margins of whole areas). Once per
        // frame it is checked whether the rectangle, shadow included, is covered. Then every object whose box lies ENTIRELY
        // inside that covered rectangle is covered too, with its shadow: no projection or buffer check.
        // It is a geometric test (containment), so it also holds for objects of other cells or moving ones that
        // fit inside; an object that sticks out does the normal check.
        const int CELL_GRID = 270;
        static float[] cellBounds = new float[CELL_GRID * CELL_GRID * 6];
        static int[] cellVersionComputed = new int[CELL_GRID * CELL_GRID];
        static bool[] cellEmpty = new bool[CELL_GRID * CELL_GRID];
        static int[] cellFrame = new int[CELL_GRID * CELL_GRID];
        static byte[] cellResult = new byte[CELL_GRID * CELL_GRID];
        static int[] cellStamp = new int[CELL_GRID * CELL_GRID], cellRect = new int[CELL_GRID * CELL_GRID];
        static bool cellsStarted, inCell;
        static readonly float[] ptsSaved = new float[24];
        static long cellsUsed, cellsTested;


        // [revision 29c] containment of the object's own box: the shadow base of the cell comes from the march from the top of
        // the cell box (GroundBase in Evaluate), valid for every point inside it, so the object's shadow lies in the cell's volume
        static int TestCell()
        {
            float x0 = float.MaxValue, y0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue, z1 = float.MinValue;
            for (int v = 0; v < 8; v++)
            {
                float x = pts[v * 3], y = pts[v * 3 + 1], z = pts[v * 3 + 2];
                if (x < x0) x0 = x; if (x > x1) x1 = x;
                if (y < y0) y0 = y; if (y > y1) y1 = y;
                if (z < z0) z0 = z; if (z > z1) z1 = z;
            }
            return TestCellBounds(x0, y0, z0, x1, y1, z1);
        }

        // [revision 6] THE CELL TEST BEFORE THE CORNERS. Whoever already knows the bounding rectangle of its volume (straight
        // boxes, spheres, trees; rotated boxes: rectangle computed from the half-axes) asks here whether the cell covers it,
        // BEFORE writing the 8 corners and looking for their minimum and maximum. It is exactly the same test as TestCell
        // (same rectangle, same cell, same result): only when it is done changes. If the cell does not cover it, the
        // normal check (Evaluate) does not repeat the test (skipCell).
        // true = covered by its cell (result 1, as Evaluate would have answered).
        static bool skipCell;

        static bool CellHides(float x0, float y0, float z0, float x1, float y1, float z1, float cx, float cy, float cz, float radius)
        {
            if (inCell || !Settings.OccCategory[CAT_AREAS]) return false;
            evaluatedX = cx; evaluatedY = cy; evaluatedZ = cz; evaluatedRadius = radius;   // as at the beginning of Evaluate
            lastOutside = false;
            if (TestCellBounds(x0, y0, z0, x1, y1, z1) == 1) return true;
            lastOutside = false;
            skipCell = true;
            return false;
        }

        // box with three arbitrary half-axes (the corners are c +- a +- b +- d, summed in this order): aa, ab, ad
        // are the absolute values of the half-axis components
        static bool TestCellAxes(float cx, float cy, float cz, float aax, float abx, float adx, float aay, float aby, float ady, float aaz, float abz, float adz, float shadowBase, float radius)
        {
            if (inCell || !Settings.OccCategory[CAT_AREAS]) return false;
            float y0 = cy - aay - aby - ady;
            if (!float.IsNaN(shadowBase) && shadowBase < y0) y0 = shadowBase;
            return CellHides(cx - aax - abx - adx, y0, cz - aaz - abz - adz, cx + aax + abx + adx, cy + aay + aby + ady, cz + aaz + abz + adz, cx, cy, cz, radius);
        }

        // [revision 6] THE CYLINDER TEST. Almost all tested objects are well hidden behind a building or
        // outside the view: for them a test much shorter than the full one is enough. Take the vertical
        // cylinder that contains the whole box of the object AND all its possible shadow: axis on the center, from the
        // lowest to the highest height of the box, radius = maximum horizontal distance of a corner from the center
        // + shadow length (the shadow points lie at the lowest height, shifted horizontally by at most
        // that length). Only the two centers of the bases are projected; every other point of the cylinder is at most
        // radius x horizontal norm of the matrix rows away from them, on screen and in depth.
        // From this a rectangle is obtained that surely contains the whole cylinder, and the depth of its closest point.
        // - rectangle entirely covered on the buffer => everything in the cylinder is covered: the box, the shadow, and
        //   the rectangles (smaller, and farther) that the full check would have tested with the same
        //   margins (1 pixel, 5-10 cm): the full check would have answered "hidden with its shadow" (1);
        // - cylinder entirely outside the same plane of the view pyramid (widened by 3% like IsOutOfView) =>
        //   so are the 8 corners and the 8 shadow points: it is the "outside the view" result;
        // - in every other case (not covered, straddling the screen edge, too close, truncated shadow, light
        //   not recognized) NOTHING is decided: the full check is done, as before.
        // Sine and cosine, the 8 corners, their projection, the cell, the 8 shadow points and the second
        // buffer test are saved.
        // (cx, cyc, cz) = center passed to Evaluate; y0..y1 = extreme heights of the box; rho = horizontal radius of the
        // box around (cx, cz); uncertainty = how far the real center can be horizontally from (cx, cz);
        // radius = the one passed to Evaluate (used only for the shadow distance).
        static long cylindersUsed, cylindersTested;
        static bool normsVp;
        static float normX, normY, normW, normRight, normLeft, normUp, normDown, lightX, lightZ, lightLen;

        // [revision 12] THE TERRAIN MEMORIES (terrainCacheX..., footprintCacheX...) ARE EMPTIED WHEN THE TERRAIN CHANGES. Before they lasted
        // 256-383 frames whatever happened: after a terrain modification (by hand, a road, a building that
        // flattens) the objects of the area are retested immediately (AreaModified stamps), but with the OLD heights, and with a
        // still camera the "hidden" result computed on the old box stayed remembered (IsRememberedHidden) until the
        // camera moved: grass or fences on freshly raised terrain could stay removed. heightsVersion
        // is incremented (PostfixTerrainModified) BEFORE the stamps, so every retest already finds the memories empty.
        static int heightsVersion;   // increases at every terrain height change (also from the simulation thread)
        static int terrMemVer = int.MinValue;
        static void ValidateTerrainCaches()
        {
            int v = Interlocked.CompareExchange(ref heightsVersion, 0, 0);
            if (v == terrMemVer) return;
            terrMemVer = v;
            int old = int.MinValue / 2;
            for (int i = 0; i < TERRAIN_CACHE_SIZE; i++) terrainCacheVersion[i] = old;
            for (int i = 0; i < FOOTPRINT_CACHE_SIZE; i++) footprintCacheVersion[i] = old;
        }

        // [revision 29c] THE SHADOW FALLS DOWN TO THE REAL TERRAIN, for every object tested with its shadow. Replaces the
        // rule of revision 11 (Procedural Objects and large props only: terrain under the anchor point minus a 15% slope;
        // every other object: the bottom of its own box), too short on embankments, river banks and steep slopes. The base
        // is computed by ShadowBase.Base (see ShadowBase.cs for the proof) on a lower bound of the terrain:
        //  - the terrain occluder cells when they are ready (16 m sub-cells, 64 m cells, 256 m blocks): minimum of the
        //    drawn terrain minus 1 m, below the networks that cut the terrain; excluded (NaN) where a building cuts it or the
        //    game has just modified it. They must already be at or below the real surface, or the occluder itself would hide
        //    visible objects;
        //  - elsewhere (occluder off or not ready yet, excluded cells) a reserve grid of its own, computed here on request
        //    (at most 1 ms per frame) with the same samples as the occluder (detail, raw and final heights on the 4 m
        //    grid), the whole 64 m cell below every network that cuts the terrain and touches it (rule of revision 25) and
        //    below the bottom of the model of every building that cuts it, refreshed every second around the camera. A cell
        //    not computed yet counts as unknown: the base is then GroundFloor (the shadow is truncated, the object is not hidden unless it is
        //    beyond the shadow distance) and the result is not kept.
        //  - the 16 m cells only where the game draws the terrain every 16 m (fineGroundRadius), 64 m cells elsewhere; beyond the
        //    map edge there is nothing to land on.
        // The result of each box is kept (GroundBase) until the terrain or the grids change or the light leaves the
        // tolerance of the light it was computed for (ShadowBase.Tolerance: the march is valid for every light within it,
        // so a sun moved by the day/night cycle does not recompute everything at every frame): with a still camera and a
        // fixed sun no terrain is read again.
        static float[] groundFine = new float[FINE_GRID * FINE_GRID];   // reserve grid: 16 m cells
        static float[] ground64 = new float[TERRAIN_GRID * TERRAIN_GRID];     // reserve grid: 64 m cells (minimum of their 16 sub-cells)
        static int[] groundGen = new int[TERRAIN_GRID * TERRAIN_GRID];        // cellGen of the 64 m cell when it was computed
        static bool[] groundOk = new bool[TERRAIN_GRID * TERRAIN_GRID];
        static bool occGround;                            // terrain occluder cells usable in this frame
        static int groundVer = 1;                         // version of the kept results
        static bool savedTerrainOccluder, groundChanged;
        static int savedHeightsVersion = int.MinValue, savedTerrainWrites = int.MinValue;
        static float refShadowX = float.NaN, refShadowZ = float.NaN, refTolerance;   // light of the kept results and its tolerance
        static int reserveFrame = -1;
        static long ticksReserve;
        static bool groundIncomplete;                     // the march met a cell not computed yet (budget): result not kept
        static float fineGroundRadius, fineCenterX, fineCenterZ, groundTime;         // square around the camera where the game draws the terrain every 16 m
        // [revision 29c] lowest height any surface can have where the terrain is unknown: the terrain heights of the game are
        // 0..1024 m, water is higher, only the networks and buildings that cut the terrain go below it. GroundFloor = the lower
        // of -200 m and 10 m below the lowest model of a network or building that cuts the terrain (whole city scanned once
        // after loading, then every one met by the occluder and the reserve grid). A sound base for every shadow, used for
        // "unknown" instead of -infinity, so that the shadow distance still counts
        const float GROUND_FLOOR = -200f;
        static float cutsFloor;             // lowest bottom seen (written also by the terrain thread: only ever lowered)
        static float usedFloor = GROUND_FLOOR;
        static bool floorScanned;
        static float GroundFloor() { return usedFloor; }

        // lowers cutsFloor to y (finite values only: an unreadable object leaves its own cell unknown, not the whole city);
        // main and terrain thread: compare-and-swap, a lower value is never lost
        static void LowerFloor(float y)
        {
            if (!IsFinite(y)) return;
            float v = cutsFloor;
            while (y < v)
            {
                float w = Interlocked.CompareExchange(ref cutsFloor, y, v);
                if (w == v) return;
                v = w;
            }
        }
        const int BASE_CACHE_SIZE = 131072;                         // kept results (24 bytes each, 3 MB)
        static readonly ulong[] baseCacheKey1 = new ulong[BASE_CACHE_SIZE];  // key: the 2 m grid indices x0, z0, x1, z1 (16 bits each)
        static readonly uint[] baseCacheKey2 = new uint[BASE_CACHE_SIZE];    // yb, yt
        static readonly float[] baseCacheValue = new float[BASE_CACHE_SIZE];
        static readonly int[] baseCacheVersion = new int[BASE_CACHE_SIZE];

        // [revision 29c, step 2] wide base of the quick cylinder test (ShadowBase.WIDE_R): per 64 m cell, the lowest terrain
        // lower bound within WIDE_CELLS cells. Kept until a cell within that distance goes lower (loweredStamp, stamped from the
        // counter loweredCount AFTER the new value is written) or the source changes (wideEpoch); never the light.
        static readonly float[] wideBase = new float[TERRAIN_GRID * TERRAIN_GRID];
        static readonly int[] wideBaseStamp = new int[TERRAIN_GRID * TERRAIN_GRID];      // loweredCount read BEFORE the values were read
        static readonly int[] wideBaseEpoch = new int[TERRAIN_GRID * TERRAIN_GRID];
        static readonly int[] loweredStamp = new int[TERRAIN_GRID * TERRAIN_GRID];
        static int loweredCount, wideEpoch = 1;
        static bool savedTerrainOccluderWide;

        // once per frame, after LightParameters
        static void UpdateGround()
        {
            bool occ = Settings.TerrainOccluder && terrainReady;
            int q = Interlocked.CompareExchange(ref heightsVersion, 0, 0);
            int w = Thread.VolatileRead(ref terrainWrites);
            groundTime = Time.realtimeSinceStartup;
            int fr = RenderFrame();
            if (fr != roundFrame) { roundFrame = fr; ReserveRound(); }   // before the version check below; once per frame
            if (!floorScanned) ScanFloor();
            float bottom = Math.Min(GROUND_FLOOR, Thread.VolatileRead(ref cutsFloor) - 10f);
            if (float.IsNaN(bottom)) bottom = GROUND_FLOOR;
            if (bottom < usedFloor)
            {
                // lower floor: the kept results and the remembered hidden objects that used the old one are redone (rare)
                usedFloor = bottom; groundChanged = true;
                viewVersion++; if (viewVersion == 0) viewVersion = 1;
            }
            bool light = false;
            if (shadowsActive)
            {
                float dx = shadowX - refShadowX, dz = shadowZ - refShadowZ;
                if (!(dx * dx + dz * dz <= refTolerance * refTolerance)) { refShadowX = shadowX; refShadowZ = shadowZ; refTolerance = ShadowBase.Tolerance(shadowX, shadowZ); light = true; }
            }
            if (occ != savedTerrainOccluder || q != savedHeightsVersion || w != savedTerrainWrites || light || groundChanged)
            {
                groundVer++;
                if (groundVer == 0) groundVer = 1;
                savedTerrainOccluder = occ; savedHeightsVersion = q; savedTerrainWrites = w;
                groundChanged = false;
            }
            if (occ != savedTerrainOccluderWide) { savedTerrainOccluderWide = occ; wideEpoch++; if (wideEpoch == 0) wideEpoch = 1; }   // other source
            occGround = occ;
            // [revision 29c] the 16 m cells bound the drawn terrain only where the game draws it with vertices every 16 m (the
            // same radius as the fine occluder level, see StartJob, 64 m more margin); elsewhere 64 m cells, which the 32 m
            // vertices of the far tiles never cross
            fineGroundRadius = 0f;
            float dyF = Mathf.Max(0f, Mathf.Abs(camPosRead.y - 512f) - 512f);
            float r2F = 960f * 960f * Mathf.Min(RenderManager.LevelOfDetailFactor2, 4f) - dyF * dyF;
            if (r2F > 0f) fineGroundRadius = Mathf.Max(0f, (Mathf.Sqrt(r2F) - 240f) * 0.7071f);   // margin also for a fast camera
            fineCenterX = camPosRead.x; fineCenterZ = camPosRead.z;
        }

        // [revision 29c] like the occluder's check around the camera (UpdateTerrain): every second the reserve cells already
        // computed within 320 m of the camera are computed again (new networks or buildings that cut the terrain do not
        // always notify), at most 0.5 ms per frame; a cell that went lower redoes the kept results and the tests around it
        static float nextReserveRound;
        static int reserveRound = -1, roundFrame = -1;
        static void ReserveRound()
        {
            if (reserveRound < 0)
            {
                if (groundTime < nextReserveRound) return;
                nextReserveRound = groundTime + 1f;
                reserveRound = 0;
            }
            float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
            int ci = (int)((camPosRead.x + half) / TERRAIN_CELL), cj = (int)((camPosRead.z + half) / TERRAIN_CELL);
            long t0 = Stopwatch.GetTimestamp(), lim = Stopwatch.Frequency / 2000;
            try
            {
                while (reserveRound < 121)
                {
                    int i = ci - 5 + reserveRound % 11, j = cj - 5 + reserveRound / 11;
                    reserveRound++;
                    if (i < 0 || j < 0 || i >= TERRAIN_GRID || j >= TERRAIN_GRID) continue;
                    int k = j * TERRAIN_GRID + i;
                    if (!groundOk[k] || groundGen[k] != Thread.VolatileRead(ref cellGen[k])) continue;
                    if (occGround && !float.IsNaN(terrainMin[k])) continue;   // the occluder cell is used there
                    if (ComputeReserve(i, j, k, groundGen[k], true)) { groundChanged = true; MarkGroupsAround(i, j); MarkLowered(i, j, i, j); }
                    if (Stopwatch.GetTimestamp() - t0 > lim) return;
                }
                reserveRound = -1;
            }
            catch (Exception ex) { Loading.LogOnce("terrain reserve", ex); reserveRound = -1; }
        }

        // new city: the reserve grid belongs to the previous map
        static void ClearGround()
        {
            Array.Clear(groundOk, 0, groundOk.Length);
            cutsFloor = 0f; usedFloor = GROUND_FLOOR; floorScanned = false;
            wideEpoch++; if (wideEpoch == 0) wideEpoch = 1;
            groundChanged = true;
        }

        // once per city: the lowest bottom of every network and building that cuts the terrain
        static void ScanFloor()
        {
            floorScanned = true;
            try
            {
                NetSegment[] seg = NetManager.instance.m_segments.m_buffer;
                for (int s = 1; s < seg.Length; s++)
                {
                    if ((seg[s].m_flags & NetSegment.Flags.Created) == 0) continue;
                    NetInfo ni = seg[s].Info;
                    if (ni == null || !ni.m_clipTerrain) continue;
                    float y = seg[s].m_bounds.min.y;
                    LowerFloor(y);
                }
                NetNode[] nodes = NetManager.instance.m_nodes.m_buffer;
                for (int n = 1; n < nodes.Length; n++)
                {
                    if ((nodes[n].m_flags & NetNode.Flags.Created) == 0) continue;
                    NetInfo ni = nodes[n].Info;
                    if (ni == null || !ni.m_clipTerrain) continue;
                    float y = Math.Min(nodes[n].m_bounds.min.y, nodes[n].m_position.y + Math.Min(0f, IsFinite(ni.m_minHeight) ? ni.m_minHeight : 0f));
                    LowerFloor(y);
                }
                Building[] bb = BuildingManager.instance.m_buildings.m_buffer;
                for (int k = 1; k < bb.Length; k++)
                {
                    if ((bb[k].m_flags & Building.Flags.Created) == 0) continue;
                    BuildingInfo bi = bb[k].Info;
                    if (bi == null || !bi.m_clipTerrain || (object)bi.m_generatedInfo == null) continue;
                    float y = bb[k].m_position.y + Math.Min(0f, bi.m_generatedInfo.m_min.y);
                    LowerFloor(y);
                }
            }
            catch (Exception ex) { Loading.LogOnce("lowest building", ex); }   // what was read so far counts; the occluder and the reserve grid add the rest
        }

        struct GameGround : IGround
        {
            public float MinRect(int levelIdx, float x0, float z0, float x1, float z1) { return MinGroundRect(levelIdx, x0, z0, x1, z1); }
        }

        // base of the shadow of the box (footprint x0..x1, z0..z1, heights yb..yt) with the light of the frame; unknown terrain
        // or a shadow longer than the checked one gives GroundFloor (AddShadow then truncates the shadow). Only with shadowsActive.
        static float GroundBase(float x0, float z0, float x1, float z1, float yb, float yt)
        {
            // outward to a 2 m grid (a larger box gives a base that is valid for the smaller one): moving vehicles and citizens
            // and small differences between the quick and the full test meet the same kept result. Integer grid indices
            // (ShadowBase.Down2 / Up2); out of range or NaN: computed on the box as given, not kept
            if (!(ShadowBase.IsInGrid(x0) && ShadowBase.IsInGrid(z0) && ShadowBase.IsInGrid(x1) && ShadowBase.IsInGrid(z1)
                && ShadowBase.IsInGrid(yb) && ShadowBase.IsInGrid(yt)))
                return ComputeGroundBase(x0, z0, x1, z1, yb, yt);
            const int O = ShadowBase.GRID_OFF;
            int ix0 = ShadowBase.Down2(x0), iz0 = ShadowBase.Down2(z0), iyb = ShadowBase.Down2(yb);
            int ix1 = ShadowBase.Up2(x1), iz1 = ShadowBase.Up2(z1), iyt = ShadowBase.Up2(yt);
            ulong k1;
            uint k2;
            int h;
            unchecked
            {
                // each index + O is in 1..32767 (|v| <= 30000): 16 bits, no overlap
                k1 = (ulong)(ushort)(ix0 + O) | ((ulong)(ushort)(iz0 + O) << 16) | ((ulong)(ushort)(ix1 + O) << 32) | ((ulong)(ushort)(iz1 + O) << 48);
                k2 = (uint)(ushort)(iyb + O) | ((uint)(ushort)(iyt + O) << 16);
                ulong m = k1 * 0x9E3779B97F4A7C15UL ^ (ulong)k2 * 0xC2B2AE3D27D4EB4FUL;
                h = (int)(m >> 47) & (BASE_CACHE_SIZE - 1);
            }
            if (baseCacheVersion[h] == groundVer && baseCacheKey1[h] == k1 && baseCacheKey2[h] == k2) return baseCacheValue[h];
            float b = ComputeGroundBase(ix0 * 2f, iz0 * 2f, ix1 * 2f, iz1 * 2f, iyb * 2f, iyt * 2f);
            if (groundIncomplete) return b;   // not kept: retried at the next test
            baseCacheKey1[h] = k1; baseCacheKey2[h] = k2; baseCacheValue[h] = b; baseCacheVersion[h] = groundVer;
            return b;
        }

        static float ComputeGroundBase(float x0, float z0, float x1, float z1, float yb, float yt)
        {
            GameGround sg = default(GameGround);
            groundIncomplete = false;
            float b = ShadowBase.Base(ref sg, refShadowX, refShadowZ, refTolerance, x0, z0, x1, z1, yb, yt);
            // unknown terrain on the way or shadow longer than SHADOW_MAX: the lowest possible surface (finite, AddShadow
            // then truncates the shadow, and beyond the shadow distance the object can still be hidden)
            if (!(b > float.NegativeInfinity)) b = Math.Min(GroundFloor(), yb);
            return b;
        }

        // [revision 29c, step 2] wide base for an object centred at (cx, cz) with horizontal radius R (see ShadowBase.WIDE_R):
        // one array read when kept; -infinity = not usable (radius too large, outside the map, unknown terrain)
        static float WideBase(float cx, float cz, float R)
        {
            if (!(R <= ShadowBase.WIDE_R)) return float.NegativeInfinity;
            float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
            if (!(cx >= -half && cx < half && cz >= -half && cz < half)) return float.NegativeInfinity;
            int ci = Math.Min(TERRAIN_GRID - 1, (int)((cx + half) / TERRAIN_CELL)), cj = Math.Min(TERRAIN_GRID - 1, (int)((cz + half) / TERRAIN_CELL));
            int k = cj * TERRAIN_GRID + ci;
            if (wideBaseEpoch[k] == wideEpoch && Thread.VolatileRead(ref loweredStamp[k]) <= wideBaseStamp[k]) return wideBase[k];
            int g0 = Thread.VolatileRead(ref loweredCount);
            const int L = ShadowBase.WIDE_CELLS;
            int i0 = Math.Max(0, ci - L), i1 = Math.Min(TERRAIN_GRID - 1, ci + L), j0 = Math.Max(0, cj - L), j1 = Math.Min(TERRAIN_GRID - 1, cj + L);
            float mn = float.PositiveInfinity;
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    // only values already there: the occluder cell, or a reserve cell computed and still valid (no reserve
                    // computation here, so the 1 ms budget stays for the exact path, as in step 1; a reserve cell whose
                    // calculation overlapped a change of the game, groundOk false, is never used)
                    int kk = j * TERRAIN_GRID + i;
                    float v = float.NaN;
                    if (occGround) v = terrainMin[kk];
                    if (float.IsNaN(v))
                    {
                        if (!groundOk[kk] || groundGen[kk] != Thread.VolatileRead(ref cellGen[kk])) return float.NegativeInfinity;
                        v = ground64[kk];
                    }
                    if (!(v > float.NegativeInfinity) || !(v < float.MaxValue)) return float.NegativeInfinity;   // unknown: not kept
                    if (v < mn) mn = v;
                }
            wideBase[k] = mn; wideBaseStamp[k] = g0; wideBaseEpoch[k] = wideEpoch;
            return mn;
        }

        // [revision 29c, step 2] the lower bound of the 64 m cells i0..i1 x j0..j1 went lower (or changed source): the wide
        // bases within WIDE_CELLS cells are recomputed. Call AFTER writing the new values. Any thread.
        static void MarkLowered(int i0, int j0, int i1, int j1)
        {
            int g = Interlocked.Increment(ref loweredCount);
            const int L = ShadowBase.WIDE_CELLS;
            int a0 = Math.Max(0, i0 - L), a1 = Math.Min(TERRAIN_GRID - 1, i1 + L), b0 = Math.Max(0, j0 - L), b1 = Math.Min(TERRAIN_GRID - 1, j1 + L);
            for (int b = b0; b <= b1; b++)
                for (int a = a0; a <= a1; a++)
                {
                    int k = b * TERRAIN_GRID + a;
                    // only ever raised: a later, lower stamp written by another thread never hides this one
                    int v = Thread.VolatileRead(ref loweredStamp[k]);
                    while (v < g)
                    {
                        int w = Interlocked.CompareExchange(ref loweredStamp[k], g, v);
                        if (w == v) break;
                        v = w;
                    }
                }
        }

        // lowest possible terrain height in the rectangle, on the cells of level levelBuf; -infinity = unknown or outside the map
        static float MinGroundRect(int levelIdx, float x0, float z0, float x1, float z1)
        {
            float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
            if (float.IsNaN(x0 + z0 + x1 + z1)) return float.NegativeInfinity;
            // beyond the map there is nothing a ray can land on, and a straight ray that left the (convex) map never comes
            // back: only the part inside counts; a rectangle entirely outside has no terrain (+infinity)
            x0 = Math.Max(x0, -half); z0 = Math.Max(z0, -half); x1 = Math.Min(x1, half - 0.01f); z1 = Math.Min(z1, half - 0.01f);
            if (x0 > x1 || z0 > z1) return float.PositiveInfinity;
            if (levelIdx == 0 && !(x0 >= fineCenterX - fineGroundRadius && x1 <= fineCenterX + fineGroundRadius && z0 >= fineCenterZ - fineGroundRadius && z1 <= fineCenterZ + fineGroundRadius)) levelIdx = 1;
            float side = ShadowBase.LevelSide(levelIdx);
            int n = levelIdx == 0 ? FINE_GRID : (levelIdx == 1 ? TERRAIN_GRID : TERRAIN_GRID4);
            int i0 = Math.Min(n - 1, (int)((x0 + half) / side)), i1 = Math.Min(n - 1, (int)((x1 + half) / side));
            int j0 = Math.Min(n - 1, (int)((z0 + half) / side)), j1 = Math.Min(n - 1, (int)((z1 + half) / side));
            float mn = float.PositiveInfinity;
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    float v = levelIdx == 0 ? GroundFine(i, j) : (levelIdx == 1 ? Ground64(i, j) : Ground256(i, j));
                    if (!(v > float.NegativeInfinity) || !(v < float.MaxValue)) return float.NegativeInfinity;   // NaN, never computed
                    if (v < mn) mn = v;
                }
            return mn;
        }

        static float GroundFine(int fi, int fj)
        {
            int kf = fj * FINE_GRID + fi;
            if (occGround)
            {
                float v = terrainFine[kf];
                if (!float.IsNaN(v)) return v;
            }
            return Reserve(fi >> 2, fj >> 2) ? groundFine[kf] : float.NegativeInfinity;
        }

        static float Ground64(int i, int j)
        {
            int k = j * TERRAIN_GRID + i;
            if (occGround)
            {
                float v = terrainMin[k];
                if (!float.IsNaN(v)) return v;
            }
            return Reserve(i, j) ? ground64[k] : float.NegativeInfinity;
        }

        static float Ground256(int I, int J)
        {
            if (occGround)
            {
                float v = terrainMin4[J * TERRAIN_GRID4 + I];
                if (!float.IsNaN(v) && v < float.MaxValue) return v;
            }
            float mn = float.PositiveInfinity;
            for (int j = J * 4; j < Math.Min(TERRAIN_GRID, J * 4 + 4); j++)
                for (int i = I * 4; i < Math.Min(TERRAIN_GRID, I * 4 + 4); i++)
                {
                    float v = Ground64(i, j);
                    if (!(v > float.NegativeInfinity) || !(v < float.MaxValue)) return float.NegativeInfinity;
                    if (v < mn) mn = v;
                }
            return mn;
        }

        // reserve grid of the 64 m cell (i, j): true if available. Computed on request within 1 ms per frame; recomputed
        // when the game modifies the cell (cellGen); around the camera also every second (ReserveRound).
        static bool Reserve(int i, int j)
        {
            int k = j * TERRAIN_GRID + i;
            int g = Thread.VolatileRead(ref cellGen[k]);
            if (groundOk[k] && groundGen[k] == g) return true;
            int f = RenderFrame();
            if (reserveFrame != f) { reserveFrame = f; ticksReserve = 0; }
            if (ticksReserve > Stopwatch.Frequency / 1000)
            {
                groundIncomplete = true;    // not computed yet: unknown in this frame, the result is not kept
                return false;
            }
            long t0 = Stopwatch.GetTimestamp();
            bool hadValues = groundOk[k];
            try { if (ComputeReserve(i, j, k, g, hadValues)) MarkLowered(i, j, i, j); }
            catch (Exception ex)
            {
                Loading.LogOnce("terrain reserve, cell", ex);
                // unreadable: unknown for the whole cell
                for (int n = 0; n < 16; n++) groundFine[(j * 4 + (n >> 2)) * FINE_GRID + i * 4 + (n & 3)] = float.NegativeInfinity;
                ground64[k] = float.NegativeInfinity;
                groundGen[k] = g; groundOk[k] = true;
                MarkLowered(i, j, i, j);
            }
            long dt = Stopwatch.GetTimestamp() - t0;
            ticksReserve += dt;
            tOutOfSample += dt;   // like the cell rectangles: not a steady-state cost, outside the timer sample (see EndTiming)
            return true;
        }

        static readonly float[] subReserve = new float[16];

        // true if compare and a value went lower than before
        static bool ComputeReserve(int i, int j, int k, int g, bool compare)
        {
            float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
            float x0 = -half + i * TERRAIN_CELL, x1 = x0 + TERRAIN_CELL, z0 = -half + j * TERRAIN_CELL, z1 = z0 + TERRAIN_CELL;
            TerrainManager tm = TerrainManager.instance;
            float[] sub = subReserve;
            for (int n = 0; n < 16; n++) sub[n] = float.MaxValue;
            const int SUB = 16;
            bool unknown = false;
            for (int sz = 0; sz <= SUB && !unknown; sz++)
                for (int sx = 0; sx <= SUB; sx++)
                {
                    float x = x0 + sx * (TERRAIN_CELL / SUB), z = z0 + sz * (TERRAIN_CELL / SUB);
                    Vector3 v = new Vector3(x, 0f, z);
                    float hh = tm.SampleDetailHeight(v);
                    if ((sx & 3) == 0 && (sz & 3) == 0)
                    {
                        hh = Mathf.Min(hh, tm.SampleRawHeightSmooth(v));
                        hh = Mathf.Min(hh, tm.SampleFinalHeightSmooth(x / 16f + 540f, z / 16f + 540f) * 0.015625f);
                    }
                    if (float.IsNaN(hh)) { unknown = true; break; }
                    int a1 = Math.Min(sx >> 2, 3), a0 = (sx & 3) == 0 && sx > 0 ? (sx >> 2) - 1 : a1;
                    int b1 = Math.Min(sz >> 2, 3), b0 = (sz & 3) == 0 && sz > 0 ? (sz >> 2) - 1 : b1;
                    for (int b = b0; b <= b1; b++)
                        for (int a = a0; a <= a1; a++)
                            if (hh < sub[b * 4 + a]) sub[b * 4 + a] = hh;
                }
            // networks and buildings that cut the terrain: there the drawn surface is their own model
            float belowHeight = unknown ? float.NegativeInfinity : CutsFloor(x0, z0, x1, z1);
            float mn = float.PositiveInfinity;
            bool lowered = false;
            for (int n = 0; n < 16; n++)
            {
                float q = unknown ? float.NegativeInfinity : Math.Min(sub[n], belowHeight) - 1f;   // 1 m margin, as the occluder
                int kf = (j * 4 + (n >> 2)) * FINE_GRID + i * 4 + (n & 3);
                if (compare && !(q >= groundFine[kf])) lowered = true;
                groundFine[kf] = q;
                if (q < mn) mn = q;
            }
            ground64[k] = mn;
            groundGen[k] = g;
            // modified by the game during the calculation: used now, computed again at the next request
            groundOk[k] = Thread.VolatileRead(ref cellGen[k]) == g;
            return lowered;
        }

        // lowest point of the networks and buildings that cut the terrain near the cell (+infinity if none; -infinity if
        // one cannot be read). Generous: segment and node boxes widened by NET_SIDE, buildings by their whole diagonal.
        // The game grids hold a segment in the cell of its middle point: 3 cells around (192 m beyond the cell edge) cover
        // segments up to about 450 m long (the occluder looks 2 cells around).
        static float CutsFloor(float x0, float z0, float x1, float z1)
        {
            float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
            int i = (int)((x0 + half) / TERRAIN_CELL), j = (int)((z0 + half) / TERRAIN_CELL);
            float ax = x0 - NET_SIDE, bx = x1 + NET_SIDE, az = z0 - NET_SIDE, bz = z1 + NET_SIDE;
            float y = float.PositiveInfinity;
            NetManager nm = NetManager.instance;
            NetSegment[] seg = nm.m_segments.m_buffer;
            NetNode[] nodes = nm.m_nodes.m_buffer;
            ushort[] sg = nm.m_segmentGrid, ng = nm.m_nodeGrid;
            BuildingManager bm = BuildingManager.instance;
            Building[] bb = bm.m_buildings.m_buffer;
            ushort[] bg = bm.m_buildingGrid;
            for (int gz = Math.Max(0, j - 3); gz <= Math.Min(TERRAIN_GRID - 1, j + 3); gz++)
                for (int gx = Math.Max(0, i - 3); gx <= Math.Min(TERRAIN_GRID - 1, i + 3); gx++)
                {
                    int c = gz * TERRAIN_GRID + gx;
                    ushort s = sg[c];
                    int safety = 0;
                    while (s != 0 && safety++ < 65536)
                    {
                        NetInfo ni = seg[s].Info;
                        if (ni != null && ni.m_clipTerrain)
                        {
                            Bounds b = seg[s].m_bounds;
                            if (b.max.x >= ax && b.min.x <= bx && b.max.z >= az && b.min.z <= bz)
                                y = Math.Min(y, IsFinite(b.min.y) ? b.min.y - NET_BELOW : float.NegativeInfinity);
                        }
                        s = seg[s].m_nextGridSegment;
                    }
                    ushort nd = ng[c];
                    safety = 0;
                    while (nd != 0 && safety++ < 65536)
                    {
                        // the game cuts the terrain of a junction for each attached segment whose network cuts it (as CutsTerrain)
                        NetInfo nin = nodes[nd].Info;
                        bool cuts = nin != null && nin.m_clipTerrain;
                        float mh = nin != null && nin.m_clipTerrain && IsFinite(nin.m_minHeight) ? Math.Min(0f, nin.m_minHeight) : 0f;
                        for (int q = 0; q < 8; q++)
                        {
                            ushort sq = nodes[nd].GetSegment(q);
                            if (sq == 0 || sq >= seg.Length) continue;
                            NetInfo si = seg[sq].Info;
                            if (si == null || !si.m_clipTerrain) continue;
                            cuts = true;
                            if (IsFinite(si.m_minHeight) && si.m_minHeight < mh) mh = si.m_minHeight;
                        }
                        if (cuts)
                        {
                            Bounds b = nodes[nd].m_bounds;
                            Vector3 p = nodes[nd].m_position;
                            float r = 64f;   // around the node, or its own box (corners of the junction)
                            if ((p.x + r >= ax && p.x - r <= bx && p.z + r >= az && p.z - r <= bz)
                                || (b.max.x >= ax && b.min.x <= bx && b.max.z >= az && b.min.z <= bz))
                                y = Math.Min(y, IsFinite(b.min.y) && IsFinite(p.y) ? Math.Min(b.min.y, p.y + mh) - NET_BELOW - 1f : float.NegativeInfinity);
                        }
                        nd = nodes[nd].m_nextGridNode;
                    }
                    ushort kb = bg[c];
                    safety = 0;
                    while (kb != 0 && safety++ < 65536)
                    {
                        BuildingInfo bi = bb[kb].Info;
                        if (bi != null && bi.m_clipTerrain)
                        {
                            Vector3 p = bb[kb].m_position;
                            float r = Mathf.Max(bi.m_cellWidth, bi.m_cellLength) * 8f * 1.5f + 8f + Math.Abs(LotOffset(bi, bb[kb].m_length));   // [revision 36]
                            if (p.x + r >= ax && p.x - r <= bx && p.z + r >= az && p.z - r <= bz)
                            {
                                BuildingInfoGen gi = bi.m_generatedInfo;
                                float bottom = (object)gi != null && IsFinite(gi.m_min.y) && IsFinite(p.y) ? p.y + Math.Min(0f, gi.m_min.y) - 1f : float.NegativeInfinity;
                                y = Math.Min(y, bottom);
                            }
                        }
                        kb = bb[kb].m_nextGridBuilding;
                    }
                }
            LowerFloor(y);   // see GroundFloor
            return y;
        }

        static bool CylinderHides(float cx, float cyc, float cz, float y0, float y1, float rho, float uncertainty, float radius, bool shadow)
        {
            if (inCell || diagFrame) return false;
            if (!(y0 <= y1)) return false;
            float R = rho + uncertainty;
            if (shadow && shadowsActive)
            {
                // [revision 29c, step 2] first the wide base (one array read, ShadowBase.WIDE_R): lower than the exact one,
                // so a hidden result is sound; only if it does not hide, the exact base (as in step 1)
                float bl = WideBase(cx, cz, R);
                if (bl > float.NegativeInfinity && BodyCylinder(cx, cyc, cz, bl < y0 ? bl : y0, y1, R, uncertainty, radius, shadow, true, false)) return true;
                // [revision 29c] the shadow base of the full check, on the square around the cylinder: the cylinder goes down
                // to it (it contains the box and every shadow point). Unknown or too long: the full check decides
                float bs = GroundBase(cx - R, cz - R, cx + R, cz + R, y0, y1);
                if (!(bs > float.NegativeInfinity)) return false;
                if (bs < y0) y0 = bs;
                return BodyCylinder(cx, cyc, cz, y0, y1, R, uncertainty, radius, shadow, false, bl > float.NegativeInfinity);
            }
            return BodyCylinder(cx, cyc, cz, y0, y1, R, uncertainty, radius, shadow, false, false);
        }

        // the cylinder test proper, with the base y0 already chosen. wideBase = base from WideBase, valid only with a shadow
        // shorter than SHADOW_MAX at any distance (ShadowBase.WIDE_R); second = second try of the same object (not counted again)
        static bool BodyCylinder(float cx, float cyc, float cz, float y0, float y1, float R, float uncertainty, float radius, bool shadow, bool wide, bool second)
        {
            if (shadow && (shadowsActive || shadowsUnknown))
            {
                if (shadowsUnknown) return false;   // light not recognized: the result depends on the distance, the full check decides
                if (shadowX != lightX || shadowZ != lightZ) { lightX = shadowX; lightZ = shadowZ; lightLen = Mathf.Sqrt(shadowX * shadowX + shadowZ * shadowZ); }
                float lo = (y1 - y0) * lightLen;
                if (wide && !(lo < SHADOW_MAX - 0.01f)) return false;   // the wide base bounds the shadow only below SHADOW_MAX
                // the full check ignores the shadow only if distance - radius - shadow > shadow distance
                float lim = shadowDist + lo + radius + uncertainty + 0.01f;
                float dx = cx - camPosRead.x, dy = cyc - camPosRead.y, dz = cz - camPosRead.z;
                if (!(lim < 0f) && !(dx * dx + dy * dy + dz * dz > lim * lim))
                {
                    if (!(lo < SHADOW_MAX - 0.01f)) return false;   // truncated shadow: the result would be 2, not 1
                    R += lo * 1.0001f;
                }
            }
            float[] m = viewProjRead;
            if (!normsVp)
            {
                // norms of the horizontal part (x, z) of the matrix rows and of the planes of the view pyramid
                // widened by 3% (the same as IsOutOfView: X - 1.03 w > 0 etc.), a hair generous
                float k = 1.03f, ax, az;
                normX = Mathf.Sqrt(m[0] * m[0] + m[2] * m[2]) * 1.0001f;
                normY = Mathf.Sqrt(m[4] * m[4] + m[6] * m[6]) * 1.0001f;
                normW = Mathf.Sqrt(m[12] * m[12] + m[14] * m[14]) * 1.0001f;
                ax = m[0] - k * m[12]; az = m[2] - k * m[14]; normRight = Mathf.Sqrt(ax * ax + az * az) * 1.0001f;
                ax = m[0] + k * m[12]; az = m[2] + k * m[14]; normLeft = Mathf.Sqrt(ax * ax + az * az) * 1.0001f;
                ax = m[4] - k * m[12]; az = m[6] - k * m[14]; normUp = Mathf.Sqrt(ax * ax + az * az) * 1.0001f;
                ax = m[4] + k * m[12]; az = m[6] + k * m[14]; normDown = Mathf.Sqrt(ax * ax + az * az) * 1.0001f;
                normsVp = true;
            }
            if (!second) cylindersTested++;
            // the two centers of the bases: (cx, y0, cz) and (cx, y1, cz)
            float h = y1 - y0;
            float wA = m[12] * cx + m[13] * y0 + m[14] * cz + m[15], wB = wA + m[13] * h;
            float xA = m[0] * cx + m[1] * y0 + m[2] * cz + m[3], xB = xA + m[1] * h;
            float yTo = m[4] * cx + m[5] * y0 + m[6] * cz + m[7], yB = yTo + m[5] * h;
            float wlo = wA < wB ? wA : wB, whi = wA < wB ? wB : wA;
            float xlo = xA < xB ? xA : xB, xhi = xA < xB ? xB : xA;
            float ylo = yTo < yB ? yTo : yB, yhi = yTo < yB ? yB : yTo;
            // the whole cylinder outside the same plane: the plane value is linear, its minimum lies on one
            // of the two bases, minus radius x norm (computed on the two centers, a hair generous: 1e-3 of the value)
            float fA, fB, f;
            fA = xA - wA * 1.03f; fB = xB - wB * 1.03f; f = fA < fB ? fA : fB; bool isOutside = f > R * normRight + 0.001f * (f < 0f ? -f : f) + 0.001f;
            if (!isOutside) { fA = -xA - wA * 1.03f; fB = -xB - wB * 1.03f; f = fA < fB ? fA : fB; isOutside = f > R * normLeft + 0.001f * (f < 0f ? -f : f) + 0.001f; }
            if (!isOutside) { fA = yTo - wA * 1.03f; fB = yB - wB * 1.03f; f = fA < fB ? fA : fB; isOutside = f > R * normUp + 0.001f * (f < 0f ? -f : f) + 0.001f; }
            if (!isOutside) { fA = -yTo - wA * 1.03f; fB = -yB - wB * 1.03f; f = fA < fB ? fA : fB; isOutside = f > R * normDown + 0.001f * (f < 0f ? -f : f) + 0.001f; }
            float rw = R * normW;
            if (!isOutside) isOutside = -whi > rw + 0.001f;
            if (isOutside)
            {
                evaluatedX = cx; evaluatedY = cyc; evaluatedZ = cz; evaluatedRadius = radius;
                lastOutside = true;
                outOfView++;
                cylindersUsed++;
                return true;
            }
            float wmin = wlo - rw;
            float near = wmin - (mode == 1 ? 0.05f : 0.1f);
            if (!(near >= OccCore.NEAR)) return false;
            float rx = R * normX, ry = R * normY;
            // every point of the cylinder has X between xlo - rx and xhi + rx and depth between wmin and whi + rw: the ratio X / w
            // largest (and smallest) possible, depending on the sign
            float iv = 1f / wmin, il = 1f / (whi + rw);
            float xa = xlo - rx, xb = xhi + rx, ya = ylo - ry, yb = yhi + ry;
            float mnx = ((xa <= 0f ? xa * iv : xa * il) * 0.5f + 0.5f) * W - 1f;
            float mxx = ((xb >= 0f ? xb * iv : xb * il) * 0.5f + 0.5f) * W + 1f;
            float mny = ((ya <= 0f ? ya * iv : ya * il) * 0.5f + 0.5f) * H - 1f;
            float mxy = ((yb >= 0f ? yb * iv : yb * il) * 0.5f + 0.5f) * H + 1f;
            // all inside the screen, otherwise the full check decides (truncating a number >= 0 = rounding down)
            if (!(mnx >= 0f) || !(mny >= 0f) || !(mxx < W - 1) || !(mxy < H - 1)) return false;
            int px0 = (int)mnx, py0 = (int)mny, px1 = (int)mxx + 1, py1 = (int)mxy + 1;
            if (!OccCore.TestRect(pyramidRead, minPyramidRead, levelWidth, px0, px1, py0, py1, near)) return false;
            evaluatedX = cx; evaluatedY = cyc; evaluatedZ = cz; evaluatedRadius = radius;
            lastOutside = false;
            MergeRect(px0, py0, px1, py1);
            cylindersUsed++;
            return true;
        }

        static int TestCellBounds(float x0, float y0, float z0, float x1, float y1, float z1)
        {
            if (!cellsStarted)
            {
                for (int i = 0; i < CELL_GRID * CELL_GRID; i++) { cellVersionComputed[i] = -1; cellFrame[i] = 0; }
                cellsStarted = true;
            }
            if (x1 - x0 > 160f || z1 - z0 > 160f || float.IsNaN(x0 + x1 + z0 + z1)) return 0;
            int ci = (int)((x0 + x1) * 0.5f / 64f + 135f), cj = (int)((z0 + z1) * 0.5f / 64f + 135f);
            if (ci < 0 || cj < 0 || ci >= CELL_GRID || cj >= CELL_GRID) return 0;
            int c = cj * CELL_GRID + ci;
            int gc = (cj / 6) * AREA_GRID + ci / 6;
            if (cellFrame[c] != viewVersion || !IsLocallyValid(cellStamp[c], cellRect[c], gc))
            {
                int g = gc;
                int ver = Thread.VolatileRead(ref areaVersion[g]);
                if (cellVersionComputed[c] != ver)
                {
                    int f = RenderFrame();
                    if (areaBudgetFrame != f) { areaBudgetFrame = f; areaTicksFrame = 0; }
                    if (areaTicksFrame > Stopwatch.Frequency / 333) return 0;   // ~3 ms per frame for the rectangles
                    long tc = Stopwatch.GetTimestamp();
                    int n;
                    bool ok = false;
                    // [revision 5] the cell rectangle goes through all the segments of the cell: no memory of the current segment
                    int memoBefore = memoInfoIdx; memoInfoIdx = 0;
                    try { ok = ComputeContents(ci, cj, 1, -1, out n); } catch (Exception ex) { Loading.LogOnce("content of a cell", ex); ok = false; n = 0; }
                    memoInfoIdx = memoBefore;
                    areaTicksFrame += Stopwatch.GetTimestamp() - tc;
                    int k0 = c * 6;
                    // unreadable content (object without a model...): the cell is not used, and it is NOT retried at every object
                    // and at every frame (it cost up to 3 ms per frame, forever): only when the square changes
                    cellEmpty[c] = n == 0 || !ok;
                    if (ok && n > 0)
                    {
                        // the shadow falls down to the terrain: the bottom goes down to the lowest terrain of the cell (5 points)
                        try
                        {
                            TerrainManager tm = TerrainManager.instance;
                            float bx = (ci - 135) * 64f, bz = (cj - 135) * 64f;
                            float tmin = Mathf.Min(Mathf.Min(tm.SampleRawHeightSmooth(new Vector3(bx, 0f, bz)), tm.SampleRawHeightSmooth(new Vector3(bx + 64f, 0f, bz))),
                                Mathf.Min(Mathf.Min(tm.SampleRawHeightSmooth(new Vector3(bx, 0f, bz + 64f)), tm.SampleRawHeightSmooth(new Vector3(bx + 64f, 0f, bz + 64f))), tm.SampleRawHeightSmooth(new Vector3(bx + 32f, 0f, bz + 32f))));
                            if (tmin - 2f < areaMinY) areaMinY = tmin - 2f;
                        }
                        // [revision 39] unknown ground: the lowest one the game can have (height 0)
                        catch (Exception ex) { Loading.LogOnce("ground below a cell", ex); if (-2f < areaMinY) areaMinY = -2f; }
                        cellBounds[k0] = areaMinX; cellBounds[k0 + 1] = areaMinY; cellBounds[k0 + 2] = areaMinZ; cellBounds[k0 + 3] = areaMaxX; cellBounds[k0 + 4] = areaMaxY; cellBounds[k0 + 5] = areaMaxZ;
                    }
                    cellVersionComputed[c] = ver;
                    tOutOfSample += Stopwatch.GetTimestamp() - tc;   // [revision 3] outside the timer sample (see EndTiming)
                }
                byte es = 0;
                if (!cellEmpty[c])
                {
                    int k = c * 6;
                    for (int i = 0; i < 24; i++) ptsSaved[i] = pts[i];
                    float sx = evaluatedX, sy = evaluatedY, sz = evaluatedZ, sr = evaluatedRadius;
                    float bx0 = cellBounds[k], by0 = cellBounds[k + 1], bz0 = cellBounds[k + 2], bx1 = cellBounds[k + 3], by1 = cellBounds[k + 4], bz1 = cellBounds[k + 5];
                    PointsAABB(bx0, by0, bz0, bx1, by1, bz1);
                    int sr0 = rx0, sr1 = ry0, sr2 = rx1, sr3 = ry1;
                    ClearRect();
                    inCell = true;
                    try
                    {
                        float rr = 0.5f * Mathf.Sqrt((bx1 - bx0) * (bx1 - bx0) + (by1 - by0) * (by1 - by0) + (bz1 - bz0) * (bz1 - bz0));
                        es = (byte)Evaluate(true, (bx0 + bx1) * 0.5f, (by0 + by1) * 0.5f, (bz0 + bz1) * 0.5f, rr, by0);
                        cellOutside[c] = lastOutside;
                    }
                    finally { inCell = false; }
                    cellRect[c] = cellOutside[c] ? -1 : PackedRect();
                    rx0 = sr0; ry0 = sr1; rx1 = sr2; ry1 = sr3;
                    for (int i = 0; i < 24; i++) pts[i] = ptsSaved[i];
                    evaluatedX = sx; evaluatedY = sy; evaluatedZ = sz; evaluatedRadius = sr;
                    cellsTested++;
                }
                cellResult[c] = es;
                cellFrame[c] = viewVersion;
                cellStamp[c] = stampRead;   // stamp of the BUFFER with which the cell was tested (like Remember), not the current one
            }
            if (cellResult[c] != 1) return 0;
            int kb = c * 6;
            if (x0 >= cellBounds[kb] && y0 >= cellBounds[kb + 1] && z0 >= cellBounds[kb + 2] && x1 <= cellBounds[kb + 3] && y1 <= cellBounds[kb + 4] && z1 <= cellBounds[kb + 5])
            {
                cellsUsed++;
                lastOutside = cellOutside[c];
                MergePackedRect(cellRect[c]);
                return 1;
            }
            lastOutside = false;
            return 0;
        }

        static int Evaluate(bool shadow, float cx, float cy, float cz, float radius, float shadowBase)
        {
            evaluatedX = cx; evaluatedY = cy; evaluatedZ = cz; evaluatedRadius = radius;
            lastOutside = false;
            bool cellDone = skipCell;   // [revision 6] the cell test has already been done by the caller (CellHides)
            skipCell = false;
            if (!cellDone && !inCell && Settings.OccCategory[CAT_AREAS])
            {
                if (TestCell() == 1) return 1;
                lastOutside = false;   // the (nested) cell test may have left it on
            }
            diagRw = -1;
            if (OutOfViewProject()) return EvaluateOutside(shadow, cx, cy, cz, radius, shadowBase);
            if (prBehind) { reason = REASON_BEHIND; return 0; }
            float cW = prMinW, cX0 = prMnx, cX1 = prMxx, cY0 = prMny, cY1 = prMxy;   // rectangle of the body
            if (!TestProjected(cW, cX0, cX1, cY0, cY1)) return 0;
            if (!shadow || !(shadowsActive || shadowsUnknown)) return 1;
            float dx = cx - camPosRead.x, dy = cy - camPosRead.y, dz = cz - camPosRead.z;
            float dist = Mathf.Sqrt(dx * dx + dy * dy + dz * dz) - radius;
            if (shadowsUnknown) return dist > shadowDist ? 1 : 2;
            shadowBase = EvaluateBase(shadowBase);   // [revision 29c] only now: the body is covered and the shadow decides
            // Unity draws the shadow of an object beyond the shadow distance if the shadow falls inside: its length counts
            float ymin = float.MaxValue, ymax = float.MinValue;
            for (int v = 0; v < 8; v++) { float y = pts[v * 3 + 1]; if (y < ymin) ymin = y; if (y > ymax) ymax = y; }
            if (!float.IsNaN(shadowBase) && shadowBase < ymin) ymin = shadowBase;
            float shadowLength = (ymax - ymin) * Mathf.Sqrt(shadowX * shadowX + shadowZ * shadowZ);
            if (dist - shadowLength > shadowDist) return 1;
            AddShadow(shadowBase);
            // [revision 5] body + shadow: only the 8 shadow points are projected and merged with the rectangle of the body
            // already computed (before all 16 were reprojected)
            float oW, oX0, oX1, oY0, oY1;
            if (!OccCore.Project(viewProjRead, W, H, pts, 8, 16, out oW, out oX0, out oX1, out oY0, out oY1)) { reason = REASON_BEHIND; return 2; }
            if (cW < oW) oW = cW;
            if (cX0 < oX0) oX0 = cX0; if (cX1 > oX1) oX1 = cX1;
            if (cY0 < oY0) oY0 = cY0; if (cY1 > oY1) oY1 = cY1;
            if (!TestProjected(oW, oX0, oX1, oY0, oY1)) return 2;
            return shadowTruncated ? 2 : 1;   // shadow longer than what was checked: at least the shadow is drawn
        }

        // records the result: true if the object must be skipped entirely; shadowOnly = only the shadow must be drawn
        static bool Outcome(int cat, int r, bool shadowPossible, out bool shadowOnlyOut)
        {
            shadowOnlyOut = false;
            tested[cat]++;
            frameTests++;
            if (r == 0) { NoteReason(cat, reason); return false; }
            if (r == 2) NoteReason(cat, REASON_SHADOW);
            bool isOutside = r == 1 && lastOutside;
            occluded[cat]++;
            if (!isOutside) frameCovered++; else frameOutside++;
            if (!Settings.RealOcclusion || !Settings.OccCategory[cat]) return false;
            // saving: only what is really not drawn (hidden, or reduced to shadow only)
            if (r == 1) { frameReallySkipped++; hidden[cat]++; if (insideManager) frameSkippedInManager++; return true; }
            if (shadowPossible && Settings.ShadowOnly) { frameReallySkipped++; shadowOnly[cat]++; shadowOnlyOut = true; }
            return false;
        }

        // ---- recently visible objects: for a few frames they are drawn without checking them again.
        // Table with collisions allowed: in the worst case an object is drawn without a check (always safe).
        const int CACHE_BIT = 20;
        // [revision 5] PACKED MEMORY. Before there were 7 parallel tables of a million entries (one per field
        // below, 26 MB in total): every remembered object read
        // from 2 to 7 scattered memory locations (up to 7 "cache misses"). Now one 32-byte entry per object: everything
        // needed is in the same cache line (Mono's large arrays start 32 bytes from a page
        // boundary: a 32-byte entry never straddles two lines).
        // At the end of the table: 4 DIRECT-index zones of 65536 entries for numbered objects (buildings, segments,
        // nodes, segment surfaces): no hash to compute and no collision among them or with props.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct MemoryEntry
        {
            public int visibleUntil;       // visible until this frame
            public int visibleVersion;    // camera version for which the long window applies
            public int hiddenVersion;   // view version in which it was remembered hidden
            public int key;    // second hash of the hidden object
            public int stamp;    // stamp of the buffer with which it was tested
            public int rect;      // rectangle on screen in tiles
            public int group;    // 384 m square
            public int reserve;   // brings the entry to 32 bytes
        }
        const int HASHED_ENTRIES = 1 << CACHE_BIT;
        static MemoryEntry[] entries = new MemoryEntry[HASHED_ENTRIES + 4 * 65536];
        static int currentFrame;
        // [revision 6] MEMORY WITH A MOVING CAMERA. While the camera moves the view version changes at
        // every frame: the hidden-object memory cannot answer (it applies only to the very same view) but
        // it still cost, for every object, one read and one write at a random point of a 40 MB table.
        // - viewChangedFrame = frame in which the view version changed. In that frame hidden objects are not
        //   looked up (no entry can have the version just born) and not written (at the next frame, if the
        //   view changes again, they would be useless; if the camera has stopped, the first still frame does the
        //   full checks and remembers them: the memory answers from the second). Skipping the memory never changes a
        //   result: the full check is done in its place.
        // - visibleBits = one bit per entry: on if the entry carries a "recently visible" window. It fits in 160 KB (it stays
        //   in the processor cache): for hidden objects, i.e. almost all, the bit is off and the large table
        //   is not touched. Bit off = visibleUntil and visibleVersion at zero (the bit is turned on every time visibleUntil is written and
        //   turned off only by clearing the entry); bit on = the entry is read as before.
        static int viewChangedFrame = -1;
        static byte[] visibleBits = new byte[(HASHED_ENTRIES + 4 * 65536) >> 3];

        // numbered objects (type 1 = buildings, 2 = segments, 3 = nodes, 4 = segment surfaces): direct entry
        static int SlotId(int kind, int id)
        {
            lastKey = 1;
            ClearRect();
            return HASHED_ENTRIES + ((kind - 1) << 16) + (id & 65535);
        }

        static int Slot(int a, int b, int c, int d)
        {
            uint h = (uint)a * 0x9E3779B1u ^ (uint)b * 0x85EBCA77u ^ (uint)c * 0xC2B2AE3Du ^ (uint)d * 0x27D4EB2Fu;
            h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12;
            // independent second hash: identifies the object in the hidden-object memory (the slot alone can collide)
            uint k = (uint)a * 0x7FEB352Du ^ (uint)b * 0x846CA68Bu ^ (uint)c * 0x9E3779B9u ^ (uint)d * 0x632BE5ABu;
            k ^= k >> 16; k *= 0x45D9F3Bu; k ^= k >> 16;
            lastKey = (int)(k | 1u);
            ClearRect();
            return (int)(h >> (32 - CACHE_BIT));
        }

        // ---- memory of HIDDEN objects with a still camera. With camera, light, settings and world identical to when a
        // fixed object turned out hidden, the result cannot change: it is not checked again. Any movement of the
        // camera (even minimal), a change to buildings/roads/props/trees or to the terrain, a change of light or of
        // settings change the "view version" and the memory empties by itself.
        static int lastKey;
        static int viewVersion = 1;
        static int camVersion = 1;   // like viewVersion, but it does not change with the light (applies to "recently visible" objects)
        static Vector3 lastViewPos, lastViewForward;
        static float lastViewProjX, lastViewProjY, lastViewShadowX, lastViewShadowZ, lastViewShadowDist, lastViewFootprint, lastViewHeight;
        static bool lastViewShadows, lastViewUnknown, lastViewNight, lastViewTerrain;
        static int lastViewResolution;
        static long rememberedHidden;

        // ---- LOCAL world changes. The game signals the 384 m square that changes (RenderManager.UpdateGroup);
        // the problem icons alone do not count. The square (tall from -100 to 4000 m) is projected on screen and the
        // 32-pixel tiles it covers are marked: an object remembered as hidden must be checked again only if its
        // rectangle on screen touches a tile changed after it was remembered, or if its square
        // changed. A removed occluder, in fact, uncovers only what was behind it on screen.
        const int TILE = 32;
        static int[] tileStamp = new int[64 * 64];
        static int[] groupStamp = new int[AREA_GRID * AREA_GRID];
        static int[] groupChanged = new int[AREA_GRID * AREA_GRID];
        static int totalChanges, changesSeen, stamp = 1, screenChanges;
        // stamp of the changes already included in a buffer: stampWrite = calculation in progress, stampRead = buffer read. An object
        // remembered as hidden stays valid until a change with a stamp HIGHER than that of the buffer with which it was tested
        // arrives in its rectangle (or square). Before it was remembered with the current stamp and discarded with ">=": the area
        // of the last change (projected 4 km tall, at street level almost the whole screen) stayed discarded forever,
        // until the next change, and with a still camera the hidden-object memory almost never triggered.
        static int stampWrite, stampRead;
        static long reusesLog, computationsLog, changesLogBefore, viewsLog, screenLogBefore, stampsLogBefore;
        [ThreadStatic] public static bool NotificationsOnly;
        static int rx0, ry0, rx1, ry1;   // rectangle (buffer pixels) of the current object

        static void ClearRect() { rx0 = int.MaxValue; ry0 = int.MaxValue; rx1 = int.MinValue; ry1 = int.MinValue; }
        static void MergeRect(int x0, int y0, int x1, int y1)
        {
            if (x0 < rx0) rx0 = x0; if (y0 < ry0) ry0 = y0; if (x1 > rx1) rx1 = x1; if (y1 > ry1) ry1 = y1;
        }
        static void MergePackedRect(int r)
        {
            if (r == -1) return;
            MergeRect((r & 255) * TILE, ((r >> 8) & 255) * TILE, ((r >> 16) & 255) * TILE, ((r >> 24) & 255) * TILE);
        }
        // current rectangle in tiles, packed; -1 = none (all outside the screen)
        static int PackedRect()
        {
            if (rx1 < rx0) return -1;
            int tw = (W + TILE - 1) / TILE, th = (H + TILE - 1) / TILE;
            int a = Mathf.Clamp(rx0 / TILE, 0, tw - 1), b = Mathf.Clamp(ry0 / TILE, 0, th - 1);
            int c = Mathf.Clamp(rx1 / TILE, 0, tw - 1), d = Mathf.Clamp(ry1 / TILE, 0, th - 1);
            return a | (b << 8) | (c << 16) | (d << 24);
        }

        static bool IsLocallyValid(int st, int rect, int g)
        {
            // [revision 5] no world change after the buffer with which the object was tested: all the stamps
            // written (squares and tiles) are at most "stamp", so none can exceed st. This is the normal case
            // with a still camera: one comparison instead of the loop over the tiles (up to 16 x 9).
            if (st >= stamp) return true;
            if (g >= 0 && g < AREA_GRID * AREA_GRID && groupStamp[g] > st) return false;
            if (rect == -1) return true;
            int tw = (W + TILE - 1) / TILE;
            int a = rect & 255, b = (rect >> 8) & 255, c = (rect >> 16) & 255, d = (rect >> 24) & 255;
            for (int y = b; y <= d; y++) for (int x = a; x <= c; x++) if (tileStamp[y * tw + x] > st) return false;
            return true;
        }

        static int GroupOf(float x, float z)
        {
            int gx = (int)((x + 8640f) / 384f), gz = (int)((z + 8640f) / 384f);
            if (gx < 0 || gz < 0 || gx >= AREA_GRID || gz >= AREA_GRID) return -1;
            return gz * AREA_GRID + gx;
        }

        public static void MarkGroupChanged(int g)
        {
            if (g < 0 || g >= AREA_GRID * AREA_GRID) return;
            Interlocked.Exchange(ref groupChanged[g], 1);
            Interlocked.Increment(ref totalChanges);
        }

        static void ProcessChanges(bool fullScreen)
        {
            int ct = Thread.VolatileRead(ref totalChanges);
            if (ct == changesSeen) return;
            changesSeen = ct;
            stamp++;
            int tw = (W + TILE - 1) / TILE, th = (H + TILE - 1) / TILE;
            for (int g = 0; g < AREA_GRID * AREA_GRID; g++)
            {
                if (Interlocked.Exchange(ref groupChanged[g], 0) == 0) continue;
                // also the neighboring squares: an object is registered in the square of its center, but its pieces can
                // stick out into the neighbors (long roads, large buildings)
                int gxx = g % AREA_GRID, gzz = g / AREA_GRID;
                for (int zz = Math.Max(0, gzz - 1); zz <= Math.Min(AREA_GRID - 1, gzz + 1); zz++)
                    for (int xx = Math.Max(0, gxx - 1); xx <= Math.Min(AREA_GRID - 1, gxx + 1); xx++) groupStamp[zz * AREA_GRID + xx] = stamp;
                float x0 = gxx * 384f - 8640f, z0 = gzz * 384f - 8640f;
                PointsAABB(x0 - 200f, -100f, z0 - 200f, x0 + 584f, 4000f, z0 + 584f);
                float minW, mnx, mxx, mny, mxy;
                int a = 0, b = 0, c = tw - 1, d = th - 1;
                if (!fullScreen && OccCore.Project(viewProjRead, W, H, pts, 8, out minW, out mnx, out mxx, out mny, out mxy))
                {
                    if (mxx < 0f || mxy < 0f || mnx >= W || mny >= H) continue;   // all outside the screen
                    a = Mathf.Clamp((int)Math.Floor(mnx - 1f) / TILE, 0, tw - 1); b = Mathf.Clamp((int)Math.Floor(mny - 1f) / TILE, 0, th - 1);
                    c = Mathf.Clamp((int)Math.Ceiling(mxx + 1f) / TILE, 0, tw - 1); d = Mathf.Clamp((int)Math.Ceiling(mxy + 1f) / TILE, 0, th - 1);
                }
                for (int y = b; y <= d; y++) for (int x = a; x <= c; x++) tileStamp[y * tw + x] = stamp;
                screenChanges++;   // a change visible on screen: the buffer must be recomputed
            }
            // [revision 9] PO occluders removed (moved, modified, deleted, hidden, out of the draw
            // distance): a removed occluder uncovers only what was behind it ON SCREEN, so only the
            // tiles covered by its sphere are marked (no 384 m square: the objects of that square have not changed)
            if (poAll || poSpheres.Count > 0)
            {
                bool whole = poAll || fullScreen;
                int ns = whole ? 1 : poSpheres.Count / 4;
                for (int i = 0; i < ns; i++)
                {
                    int a = 0, b = 0, c = tw - 1, d = th - 1;
                    if (!whole)
                    {
                        float sx = poSpheres[i * 4], sy = poSpheres[i * 4 + 1], sz = poSpheres[i * 4 + 2], sr = poSpheres[i * 4 + 3];
                        // entirely behind the camera: it uncovers nothing on screen
                        if (viewProjRead[12] * sx + viewProjRead[13] * sy + viewProjRead[14] * sz + viewProjRead[15] + sr * 1.01f * (float)Math.Sqrt(viewProjRead[12] * viewProjRead[12] + viewProjRead[13] * viewProjRead[13] + viewProjRead[14] * viewProjRead[14]) < OccCore.NEAR) continue;
                        PointsAABB(sx - sr, sy - sr, sz - sr, sx + sr, sy + sr, sz + sr);
                        float minW, mnx, mxx, mny, mxy;
                        if (OccCore.Project(viewProjRead, W, H, pts, 8, out minW, out mnx, out mxx, out mny, out mxy))
                        {
                            if (mxx < 0f || mxy < 0f || mnx >= W || mny >= H) continue;   // all outside the screen
                            a = Mathf.Clamp((int)Math.Floor(mnx - 1f) / TILE, 0, tw - 1); b = Mathf.Clamp((int)Math.Floor(mny - 1f) / TILE, 0, th - 1);
                            c = Mathf.Clamp((int)Math.Ceiling(mxx + 1f) / TILE, 0, tw - 1); d = Mathf.Clamp((int)Math.Ceiling(mxy + 1f) / TILE, 0, th - 1);
                        }
                    }
                    for (int y = b; y <= d; y++) for (int x = a; x <= c; x++) tileStamp[y * tw + x] = stamp;
                    screenChanges++;
                }
                poSpheres.Clear(); poAll = false;
            }
        }

        static void UpdateViewVersion()
        {
            // same tolerances as IsCameraStill (see TOLL_POS2)
            // [revision 3] camera and buffer settings on one side, light on the other. With the day/night cycle
            // on and the simulation running the sun moves at every frame: the view version kept
            // changing and with a still camera no memory applied anymore. For VISIBLE objects the light does not matter
            // (continuing to draw them is always safe): their long window follows camVersion, which the light does not touch.
            bool cameraChange = (camPosRead - lastViewPos).sqrMagnitude > TOLL_POS2 || (forwardRead - lastViewForward).sqrMagnitude > TOLL_DIR2
                || projXRead != lastViewProjX || projYRead != lastViewProjY || nearRead != lastViewNear
                || Settings.OccluderFootprint != lastViewFootprint || Settings.OccluderHeight != lastViewHeight
                || Settings.OcclusionResolution != lastViewResolution || Settings.TerrainOccluder != lastViewTerrain;
            bool change = cameraChange
                || shadowX != lastViewShadowX || shadowZ != lastViewShadowZ || shadowDist != lastViewShadowDist || shadowsActive != lastViewShadows || shadowsUnknown != lastViewUnknown || night != lastViewNight;
            if (cameraChange) { camVersion++; if (camVersion == 0) camVersion = 1; }
            if (change)
            {
                viewVersion++;
                if (viewVersion == 0) viewVersion = 1;
                lastViewPos = camPosRead; lastViewForward = forwardRead; lastViewProjX = projXRead; lastViewProjY = projYRead; lastViewNear = nearRead;
                lastViewShadowX = shadowX; lastViewShadowZ = shadowZ; lastViewShadowDist = shadowDist; lastViewShadows = shadowsActive; lastViewUnknown = shadowsUnknown; lastViewNight = night;
                lastViewFootprint = Settings.OccluderFootprint; lastViewHeight = Settings.OccluderHeight;
                lastViewResolution = Settings.OcclusionResolution; lastViewTerrain = Settings.TerrainOccluder;
                viewChangedFrame = modeFrame;   // [revision 6] in this frame the hidden-object memory is not needed
                viewsLog++;
            }
            ProcessChanges(false);
        }

        // true = the object (that of the last Slot) is remembered as hidden in this same view: it is counted and must be skipped
        static bool IsRememberedHidden(int slot, int cat)
        {
            if (viewChangedFrame == currentFrame) return false;   // [revision 6] view just changed: nothing to find
            MemoryEntry[] t = entries;
            if (t[slot].hiddenVersion != viewVersion || t[slot].key != lastKey) return false;
            int rect = t[slot].rect;
            if (!IsLocallyValid(t[slot].stamp, rect, t[slot].group)) { t[slot].hiddenVersion = 0; return false; }
            tested[cat]++; frameTests++; occluded[cat]++;
            if (rect != -1) frameCovered++; else frameOutside++;   // out of view: counts only in the timed calculation
            rememberedHidden++;   // counted also in measurement only / category off: it tells whether the memory triggers
            if (!Settings.RealOcclusion || !Settings.OccCategory[cat]) return false;
            frameReallySkipped++; if (insideManager) frameSkippedInManager++;
            hidden[cat]++;
            return true;
        }

        static int SlotPos(int cat, Vector3 p, int extra)
        {
            return Slot(cat * 7919 + extra, (int)(p.x * 8f), (int)(p.y * 8f), (int)(p.z * 8f));
        }

        static bool IsRecentlyVisible(int slot, int cat)
        {
            // recently visible; or, with a still camera (same view version), visible in the last 45-76
            // frames: it stays visible (at worst a newly built occluder is not discovered immediately)
            if (WasSeenRecently(slot))
            { skippedCache[cat]++; frameTests++; NoteReason(cat, REASON_CACHE); return true; }
            return false;
        }

        // [revision 3] with a still camera the window is no longer 60 frames for all but between 45 and 76 depending on
        // the object: with the same duration for all, the visible objects (all checked together as soon as the camera
        // stops) went back to the full check all in the same few frames, every ~65: a periodic spike
        // of checks (stutter, and an automatic pause that could trigger wrongly on that window of 8 frames).
        static bool WasSeenRecently(int slot)
        {
            if (diagFrame) return false;   // list frame: everything checked again (see diagFrame)
            if ((visibleBits[slot >> 3] & (1 << (slot & 7))) == 0) return false;   // [revision 6] no window in this entry
            int v = entries[slot].visibleUntil;
            return v >= currentFrame || (entries[slot].visibleVersion == camVersion && v + 45 + ((slot >> 2) & 31) >= currentFrame);
        }

        static void Remember(int slot, int r)
        {
            // a visible object is redrawn without rechecking for a few frames (always safe: at worst it is
            // drawn a little longer). From far away visibility changes slowly: up to 12 extra frames beyond 3 km.
            MemoryEntry[] t = entries;
            int bi = slot >> 3, bm = 1 << (slot & 7);
            if (r != 0)
            {
                // [revision 6] the "visible" window is reset only if present (bit on); with the view changed in
                // this frame the hidden entry is not written (see viewChangedFrame)
                if ((visibleBits[bi] & bm) != 0) { visibleBits[bi] = (byte)(visibleBits[bi] & ~bm); t[slot].visibleUntil = 0; t[slot].visibleVersion = 0; }
                if (viewChangedFrame == currentFrame) return;
                if (r == 1)
                {
                    t[slot].key = lastKey; t[slot].hiddenVersion = viewVersion;
                    t[slot].stamp = stampRead; t[slot].rect = PackedRect(); t[slot].group = (short)GroupOf(evaluatedX, evaluatedZ);
                }
                else t[slot].hiddenVersion = 0;
                return;
            }
            visibleBits[bi] = (byte)(visibleBits[bi] | bm);
            t[slot].hiddenVersion = 0;
            t[slot].visibleVersion = camVersion;
            float dx = evaluatedX - camPosRead.x, dz = evaluatedZ - camPosRead.z;
            int extra = (int)Mathf.Min(12f, Mathf.Sqrt(dx * dx + dz * dz) / 250f);
            t[slot].visibleUntil = currentFrame + 2 + (slot & 3) + extra;
        }

        // ---- generic API: sphere (props, decals, IMT, PO). shadow = the object casts shadows; margin = lights/effects
        public static bool HideSphere(int cat, Vector3 c, float r, bool shadow, float margin)
        {
            return HideSphere(cat, c, r, shadow, margin, true, false);
        }

        // useCache = still object (not moving vehicles); inUpdate = called outside rendering (Procedural Objects)
        public static bool HideSphere(int cat, Vector3 c, float r, bool shadow, float margin, bool useCache, bool inUpdate)
        {
            if (!Active || !Settings.Enabled) return false;
            if ((inUpdate ? Prepare(Time.frameCount) : Prepare()) == 0) return false;
            // the timer starts before the memory (recently visible / hidden with a still camera): that per-object work too
            // is a cost of occlusion and the automatic pause must see it
            long t0 = BeginTiming();
            int slot = 0;
            if (useCache)
            {
                slot = SlotPos(cat, c, (int)(r * 4f));
                if (IsRecentlyVisible(slot, cat)) { EndTiming(t0, cat); return false; }
                if (IsRememberedHidden(slot, cat)) { EndTiming(t0, cat); return true; }
            }
            float rr = r + margin;
            float x0 = c.x - rr, y0 = c.y - rr, z0 = c.z - rr, x1 = c.x + rr, y1 = c.y + rr, z1 = c.z + rr;
            int outcome;
            // [revision 6] cylinder test (around the cube: radius times sqrt 2), then cell before the corners
            if (CylinderHides(c.x, c.y, c.z, y0, y1, rr * 1.4142137f, 0f, rr, shadow)) outcome = 1;
            else if (CellHides(x0, y0, z0, x1, y1, z1, c.x, c.y, c.z, rr)) outcome = 1;
            else
            {
                PointsAABB(x0, y0, z0, x1, y1, z1);
                outcome = Evaluate(shadow, c.x, c.y, c.z, rr);
            }
            if (useCache) Remember(slot, outcome);
            bool so;
            bool hiddenNow = Outcome(cat, outcome, false, out so);
            EndTiming(t0, cat);
            return hiddenNow;
        }

        // ---- oriented-box API: center + three half-axes already rotated (much tighter than the cube around the
        //      sphere: a 4.5 x 1.8 x 1.5 m car became a cube 5 m on a side, three times as tall)
        // [revision 3] The memory (recently visible / hidden with a still camera) is consulted BEFORE rotating the
        // box: the key is made of position, rotation and local sizes (all available without calculations), no
        // longer of the rotated center. For a prop already in memory sine and cosine (or four quaternion rotations) are saved
        // at every frame; the timer starts earlier, so this work is measured too.
        // any 3D rotation (vehicles, Procedural Objects)
        public static bool HideBox(int cat, Vector3 pos, Quaternion rot, Vector3 localMin, Vector3 localMax, bool shadow, float margin, bool useCache, bool inUpdate)
        {
            if (!Active || !Settings.Enabled) return false;
            if ((inUpdate ? Prepare(Time.frameCount) : Prepare()) == 0) return false;
            long t0 = BeginTiming();
            // [revision 5] local sizes and center as separate numbers (same calculations, without 5 Unity Vector3
            // operations before even looking at the memory)
            float ex = Mathf.Abs((localMax.x - localMin.x) * 0.5f) + margin, ey = Mathf.Abs((localMax.y - localMin.y) * 0.5f) + margin, ez = Mathf.Abs((localMax.z - localMin.z) * 0.5f) + margin;
            float clx = (localMin.x + localMax.x) * 0.5f, cly = (localMin.y + localMax.y) * 0.5f, clz = (localMin.z + localMax.z) * 0.5f;
            float radius = Mathf.Sqrt(ex * ex + ey * ey + ez * ez);
            int slot = 0;
            if (useCache)
            {
                int extra = (int)(radius * 4f) + 127 * (int)(clx * 8f) + 31 * (int)(cly * 8f) + 524287 * (int)(clz * 8f)
                    + 7 * (int)(rot.x * 4096f) + 8191 * (int)(rot.y * 4096f) + 131 * (int)(rot.z * 4096f) + 131071 * (int)(rot.w * 4096f);
                slot = SlotPos(cat, pos, extra);
                if (IsRecentlyVisible(slot, cat)) { EndTiming(t0, cat); return false; }
                if (IsRememberedHidden(slot, cat)) { EndTiming(t0, cat); return true; }
            }
            // [revision 6] the rotation is computed only once, with separate numbers: before there were four Unity
            // quaternion x vector products (four calls with struct copies; three were only needed to rotate a
            // vector with two zero components). Same formula as Unity (Quaternion * Vector3), same half-axes.
            float qx2 = rot.x * 2f, qy2 = rot.y * 2f, qz2 = rot.z * 2f;
            float xx = rot.x * qx2, yy = rot.y * qy2, zz = rot.z * qz2;
            float xy = rot.x * qy2, xz = rot.x * qz2, yz = rot.y * qz2;
            float wx = rot.w * qx2, wy = rot.w * qy2, wz = rot.w * qz2;
            float m00 = 1f - (yy + zz), m01 = xy - wz, m02 = xz + wy;
            float m10 = xy + wz, m11 = 1f - (xx + zz), m12 = yz - wx;
            float m20 = xz - wy, m21 = yz + wx, m22 = 1f - (xx + yy);
            float cx = pos.x + (m00 * clx + m01 * cly + m02 * clz);
            float cy = pos.y + (m10 * clx + m11 * cly + m12 * clz);
            float cz = pos.z + (m20 * clx + m21 * cly + m22 * clz);
            float axx = m00 * ex, axy = m10 * ex, axz = m20 * ex;
            float ayx = m01 * ey, ayy = m11 * ey, ayz = m21 * ey;
            float azx = m02 * ez, azy = m12 * ez, azz = m22 * ez;
            int outcome;
            // [revision 6] cylinder test: the corners are at most "radius" (half diagonal) from the center, also
            // horizontally; the extreme heights are cy -+ (sum of the absolute values of the vertical components of the half-axes)
            float aQx = axy < 0f ? -axy : axy, aQy = ayy < 0f ? -ayy : ayy, aQz = azy < 0f ? -azy : azy;
            if (CylinderHides(cx, cy, cz, cy - aQx - aQy - aQz, cy + aQx + aQy + aQz, radius * 1.0001f, 0f, radius, shadow)) outcome = 1;
            else if (TestCellAxes(cx, cy, cz, axx < 0f ? -axx : axx, ayx < 0f ? -ayx : ayx, azx < 0f ? -azx : azx,
                    axy < 0f ? -axy : axy, ayy < 0f ? -ayy : ayy, azy < 0f ? -azy : azy,
                    axz < 0f ? -axz : axz, ayz < 0f ? -ayz : ayz, azz < 0f ? -azz : azz, float.NaN, radius)) outcome = 1;
            else
            {
                float[] p = pts;
                int k = 0;
                for (int v = 0; v < 8; v++)
                {
                    float sx = (v & 1) != 0 ? 1f : -1f, sy = (v & 4) != 0 ? 1f : -1f, sz = (v & 2) != 0 ? 1f : -1f;
                    p[k++] = cx + sx * axx + sy * ayx + sz * azx;
                    p[k++] = cy + sx * axy + sy * ayy + sz * azy;
                    p[k++] = cz + sx * axz + sy * ayz + sz * azz;
                }
                outcome = Evaluate(shadow, cx, cy, cz, radius);
            }
            if (useCache) Remember(slot, outcome);
            bool so;
            bool hiddenNow = Outcome(cat, outcome, false, out so);
            EndTiming(t0, cat);
            return hiddenNow;
        }

        // [revision 5] box NOT rotated (citizens: a vertical column). Same volume, same memory key and
        // same result as HideBox with Quaternion.identity, without the four quaternion rotations (which with
        // the identity return the vectors unchanged) and without the Unity Vector3 operations.
        // [revision 11] PROPS AND DECALS THAT FOLLOW THE TERRAIN (grass, surfaces laid on the slope: m_requireHeightMap). The
        // model bends to the terrain heights, so the box of the flat model at the anchor point does not
        // contain it: before they were excluded from occlusion entirely, even inside or behind a building. Now the volume goes from the
        // lowest to the highest terrain under the footprint (read on the 4 m nodes of the terrain detail, see
        // TerrainNode: between nodes the terrain is bilinear, so minimum and maximum are exact), plus the model height, plus 0.5 m, merged with the box
        // at the anchor point. The terrain in the buffer is already conservative (squares at the MINIMUM height of the cell), it is not
        // what hid them by mistake: it was the flat box.
        // r = horizontal radius of the footprint around (px, pz) for any rotation; yLocalMin/yLocalMax = local heights of the model
        const int TERRAIN_CACHE_SIZE = 32768;
        static readonly int[] terrainCacheX = new int[TERRAIN_CACHE_SIZE], terrainCacheZ = new int[TERRAIN_CACHE_SIZE], terrainCacheVersion = InitCacheVersions();
        static readonly float[] terrainCacheHeight = new float[TERRAIN_CACHE_SIZE];
        const int FOOTPRINT_CACHE_SIZE = 32768;
        static readonly int[] footprintCacheX = new int[FOOTPRINT_CACHE_SIZE], footprintCacheZ = new int[FOOTPRINT_CACHE_SIZE], footprintCacheRadius = new int[FOOTPRINT_CACHE_SIZE], footprintCacheVersion = InitCacheVersions();
        static readonly float[] footprintCacheMin = new float[FOOTPRINT_CACHE_SIZE], footprintCacheMax = new float[FOOTPRINT_CACHE_SIZE];
        static int[] InitCacheVersions() { int[] a = new int[TERRAIN_CACHE_SIZE]; for (int i = 0; i < TERRAIN_CACHE_SIZE; i++) a[i] = int.MinValue / 2; return a; }
        // [revision 11c] terrain height at a NODE of the detail grid (x = 4 m * ix, z = 4 m * iz). The game
        // (SampleDetailHeightSmooth, and the height map in the shader) interpolates bilinearly between nodes: the
        // minimum and maximum over a rectangle with its edges on nodes always lie on a node. Reading arbitrary points at
        // 4 m steps (as before) a ridge or ditch one node wide between two points stayed outside the volume, even by meters.
        // Without detail the grid is 16 m, and its nodes are also multiples of 4 m.
        static float TerrainNode(int ix, int iz, int fc)
        {
            int k = (ix * 73856093 ^ iz * 19349663) & (TERRAIN_CACHE_SIZE - 1);
            int age = fc - terrainCacheVersion[k];
            if (terrainCacheX[k] == ix && terrainCacheZ[k] == iz && age >= 0 && age < 256 + (k & 127)) return terrainCacheHeight[k];
            float h;
            try { h = TerrainManager.instance.SampleDetailHeightSmooth(new Vector3(ix * 4f, 0f, iz * 4f)); }
            catch (Exception) { h = float.NaN; }
            terrainCacheX[k] = ix; terrainCacheZ[k] = iz; terrainCacheVersion[k] = fc; terrainCacheHeight[k] = h;
            return h;
        }
        // [revision 11] minimum and maximum height of the terrain drawn under the footprint (radius r around px, pz): exact,
        // from the 4 m detail nodes (see TerrainNode), with memory per rectangle of nodes. false = not available
        public static bool TerrainFootprint(float px, float pz, float r, out float tmin, out float tmax)
        {
            tmin = 0f; tmax = 0f;
            if (!(r > 0f) || r > 64f) return false;   // huge footprints: too many points
            if (!(px > -9000f && px < 9000f && pz > -9000f && pz < 9000f)) return false;   // outside the map (or NaN)
            // rectangle of nodes that contains the whole footprint (widened outward to the nodes)
            int ix0 = (int)Math.Floor((px - r) * 0.25f), ix1 = (int)Math.Ceiling((px + r) * 0.25f);
            int iz0 = (int)Math.Floor((pz - r) * 0.25f), iz1 = (int)Math.Ceiling((pz + r) * 0.25f);
            if (ix1 <= ix0) ix1 = ix0 + 1;
            if (iz1 <= iz0) iz1 = iz0 + 1;
            // memory per rectangle of nodes: all props with the same footprint in nodes (nearby grass tufts) read
            // a single entry, and the key is exact (same nodes = same minimum and maximum). Staggered expiry (256-383
            // frames) so as not to reread the whole terrain in the same frame with a still camera.
            int size = (ix1 - ix0) | (iz1 - iz0) << 8;
            int io = (ix0 * 73856093 ^ iz0 * 19349663 ^ size * 83492791) & (FOOTPRINT_CACHE_SIZE - 1);
            int fc = RenderFrame();   // [revision 13] no Unity call per object (used only for the age of the entries)
            ValidateTerrainCaches();   // [revision 12] terrain changed: memories empty (see ValidateTerrainCaches)
            int otherAge = fc - footprintCacheVersion[io];
            if (footprintCacheX[io] == ix0 && footprintCacheZ[io] == iz0 && footprintCacheRadius[io] == size && otherAge >= 0 && otherAge < 256 + (io & 127)) { tmin = footprintCacheMin[io]; tmax = footprintCacheMax[io]; }
            else
            {
                tmin = float.MaxValue; tmax = float.MinValue;
                for (int i = ix0; i <= ix1; i++)
                    for (int j = iz0; j <= iz1; j++)
                    {
                        float t = TerrainNode(i, j, fc);
                        if (float.IsNaN(t)) { tmin = 0f; tmax = 0f; return false; }
                        if (t < tmin) tmin = t;
                        if (t > tmax) tmax = t;
                    }
                footprintCacheX[io] = ix0; footprintCacheZ[io] = iz0; footprintCacheRadius[io] = size; footprintCacheVersion[io] = fc; footprintCacheMin[io] = tmin; footprintCacheMax[io] = tmax;
            }
            return true;
        }

        public static bool HideConforming(int cat, float px, float py, float pz, float r, float yLocalMin, float yLocalMax, bool shadow)
        {
            if (!Active || !Settings.Enabled) return false;
            float tmin, tmax;
            if (!TerrainFootprint(px, pz, r, out tmin, out tmax)) return false;
            float y0 = Mathf.Min(py + yLocalMin, tmin + Mathf.Min(yLocalMin, 0f)) - 0.5f;
            float y1 = Mathf.Max(py + yLocalMax, tmax + Mathf.Max(yLocalMax, 0f)) + 0.5f;
            return HideAlignedBox(cat, new Vector3(px, 0f, pz), new Vector3(-r, y0, -r), new Vector3(r, y1, r), shadow, 0.1f, true, false);
        }

        public static bool HideAlignedBox(int cat, Vector3 pos, Vector3 localMin, Vector3 localMax, bool shadow, float margin, bool useCache, bool inUpdate)
        {
            if (!Active || !Settings.Enabled) return false;
            if ((inUpdate ? Prepare(Time.frameCount) : Prepare()) == 0) return false;
            long t0 = BeginTiming();
            float ex = Mathf.Abs((localMax.x - localMin.x) * 0.5f) + margin, ey = Mathf.Abs((localMax.y - localMin.y) * 0.5f) + margin, ez = Mathf.Abs((localMax.z - localMin.z) * 0.5f) + margin;
            float lx = (localMin.x + localMax.x) * 0.5f, ly = (localMin.y + localMax.y) * 0.5f, lz = (localMin.z + localMax.z) * 0.5f;
            float radius = Mathf.Sqrt(ex * ex + ey * ey + ez * ez);
            int slot = 0;
            if (useCache)
            {
                // same key as the quaternion version for rotation (0, 0, 0, 1)
                int extra = (int)(radius * 4f) + 127 * (int)(lx * 8f) + 31 * (int)(ly * 8f) + 524287 * (int)(lz * 8f) + 131071 * 4096;
                slot = SlotPos(cat, pos, extra);
                if (IsRecentlyVisible(slot, cat)) { EndTiming(t0, cat); return false; }
                if (IsRememberedHidden(slot, cat)) { EndTiming(t0, cat); return true; }
            }
            float cx = pos.x + lx, cy = pos.y + ly, cz = pos.z + lz;
            float x0 = cx - ex, y0 = cy - ey, z0 = cz - ez, x1 = cx + ex, y1 = cy + ey, z1 = cz + ez;
            int outcome;
            // [revision 6] cylinder test, then cell before the corners
            if (CylinderHides(cx, cy, cz, y0, y1, Mathf.Sqrt(ex * ex + ez * ez) * 1.0001f, 0f, radius, shadow)) outcome = 1;
            else if (CellHides(x0, y0, z0, x1, y1, z1, cx, cy, cz, radius)) outcome = 1;
            else
            {
                PointsAABB(x0, y0, z0, x1, y1, z1);
                outcome = Evaluate(shadow, cx, cy, cz, radius);
            }
            if (useCache) Remember(slot, outcome);
            bool so;
            bool hiddenNow = Outcome(cat, outcome, false, out so);
            EndTiming(t0, cat);
            return hiddenNow;
        }

        // game props and decals: rotated only around the vertical. Game convention AngleAxis(angle, down):
        // local x -> (cos, 0, sin), local z -> (-sin, 0, cos). Computed by hand (no Unity calls per prop).
        // [revision 5] the same test with separate numbers: for every prop about ten Unity Vector3 operations are saved
        // (each one is a call with a struct copy) between the caller, this function and TestCellAxes.
        // Same calculations, in the same order: same volume, same memory key, same result.
        public static bool HideBox(int cat, float px, float py, float pz, float corner, float nx, float ny, float nz, float xx, float xy, float xz, bool shadow, float margin)
        {
            if (!Active || !Settings.Enabled) return false;
            if (Prepare() == 0) return false;
            long t0 = BeginTiming();
            float ex = Mathf.Abs(xx - nx) * 0.5f + margin, ey = Mathf.Abs(xy - ny) * 0.5f + margin, ez = Mathf.Abs(xz - nz) * 0.5f + margin;
            float lx = (nx + xx) * 0.5f, ly = (ny + xy) * 0.5f, lz = (nz + xz) * 0.5f;
            float radius = Mathf.Sqrt(ex * ex + ey * ey + ez * ez);
            int slot = Slot(cat * 7919 + ((int)(radius * 4f) + 8191 * (int)(corner * 1024f) + 127 * (int)(lx * 8f) + 31 * (int)(ly * 8f) + 524287 * (int)(lz * 8f) + 131 * (int)(ey * 8f)),
                (int)(px * 8f), (int)(py * 8f), (int)(pz * 8f));
            if (IsRecentlyVisible(slot, cat)) { EndTiming(t0, cat); return false; }
            if (IsRememberedHidden(slot, cat)) { EndTiming(t0, cat); return true; }
            // [revision 6] cylinder test, without even sine and cosine: axis on the position, heights of the box;
            // the real center is at most |lx| + |lz| horizontally from the position
            float aey = ey < 0f ? -ey : ey;
            if (CylinderHides(px, py + ly, pz, py + ly - aey, py + ly + aey, Mathf.Sqrt(ex * ex + ez * ez) * 1.0001f, (lx < 0f ? -lx : lx) + (lz < 0f ? -lz : lz), radius, shadow))
            {
                Remember(slot, 1);
                bool so1;
                bool hiddenOnce = Outcome(cat, 1, false, out so1);
                EndTiming(t0, cat);
                return hiddenOnce;
            }
            float ca, sa;
            SinCos(corner, out sa, out ca);   // [revision 6] from the table (same values as Math.Sin / Math.Cos)
            float cx = px + lx * ca - lz * sa, cy = py + ly, cz = pz + lx * sa + lz * ca;
            // rotated half-axes: local x -> (ca, 0, sa) * ex, local z -> (-sa, 0, ca) * ez, y -> (0, ey, 0)
            float axx = ca * ex, axz = sa * ex, azx = -sa * ez, azz = ca * ez;
            int outcome;
            // [revision 6] cell before the corners (rectangle from the half-axes: the same numbers the 8 corners would give)
            if (TestCellAxes(cx, cy, cz, axx < 0f ? -axx : axx, 0f, azx < 0f ? -azx : azx, 0f, ey < 0f ? -ey : ey, 0f,
                    axz < 0f ? -axz : axz, 0f, azz < 0f ? -azz : azz, float.NaN, radius)) outcome = 1;
            else
            {
                float[] p = pts;
                int k = 0;
                for (int v = 0; v < 8; v++)
                {
                    float sx = (v & 1) != 0 ? 1f : -1f, sy = (v & 4) != 0 ? 1f : -1f, sz = (v & 2) != 0 ? 1f : -1f;
                    p[k++] = cx + sx * axx + sz * azx;
                    p[k++] = cy + sy * ey;
                    p[k++] = cz + sx * axz + sz * azz;
                }
                outcome = Evaluate(shadow, cx, cy, cz, radius);
            }
            Remember(slot, outcome);
            bool so;
            bool hiddenNow = Outcome(cat, outcome, false, out so);
            EndTiming(t0, cat);
            return hiddenNow;
        }


        // ================================================================== hooks for the categories
        // ---- buildings: two volumes to check: the model (with sub-models and foundations) and, if the game draws them
        //      at this distance, the lot props. At night + lights; effects (smoke...) always; two-level shadow.
        sealed class BuildingBounds
        {
            public Vector3 mn, mx;          // model + sub-models
            public bool hasProps;
            public Vector3 pmn, pmx;        // union of the lot props
            public bool lights, particles;
            public float propDist;          // beyond this distance the game does not draw the props
            // [revision 13] half diagonal of the two volumes: it depends only on the building type, but it was recomputed for every
            // building at every frame (Vector3 difference + length: two Unity calls and a square root)
            public float semiDiag, semiDiagP;
        }
        static BuildingBounds[] buildingLimits = new BuildingBounds[65536];

        static BuildingBounds GetLimits(BuildingInfo info, int idx)
        {
            BuildingBounds l = buildingLimits[idx];
            if (l != null) return l;
            l = new BuildingBounds();
            Vector3 mn = info.m_generatedInfo.m_min, mx = info.m_generatedInfo.m_max;
            Vector3 pmn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), pmx = -pmn;
            try
            {
                if (info.m_props != null)
                    foreach (BuildingInfo.Prop p in info.m_props)
                    {
                        if (p == null) continue;
                        float top = 0f, rad = 0f;
                        PropInfo pi = p.m_finalProp != null ? p.m_finalProp : p.m_prop;
                        TreeInfo ti = p.m_finalTree != null ? p.m_finalTree : p.m_tree;
                        if (pi == null && ti == null) continue;
                        PropSize(pi, ref top, ref rad, ref l.lights, ref l.particles);
                        if (pi != null && pi.m_variations != null)
                            foreach (PropInfo.Variation v in pi.m_variations) PropSize(v.m_finalProp != null ? v.m_finalProp : v.m_prop, ref top, ref rad, ref l.lights, ref l.particles);
                        if (ti != null && ti.m_generatedInfo != null)
                        {
                            float sc = ti.m_maxScale > 0f ? ti.m_maxScale : 1f;
                            Vector3 sz = ti.m_generatedInfo.m_size * sc;
                            top = Mathf.Max(top, sz.y); rad = Mathf.Max(rad, Mathf.Max(sz.x, sz.z) * 0.5f);
                        }
                        Vector3 pp = p.m_position;
                        float verticalMargin = p.m_fixedHeight ? 0.5f : 6f; // non-fixed props follow the terrain
                        pmn = Vector3.Min(pmn, new Vector3(pp.x - rad, pp.y - verticalMargin, pp.z - rad));
                        pmx = Vector3.Max(pmx, new Vector3(pp.x + rad, pp.y + top + verticalMargin, pp.z + rad));
                        l.hasProps = true;
                    }
                if (info.m_subMeshes != null)
                    foreach (BuildingInfo.MeshInfo sm in info.m_subMeshes)
                    {
                        if (sm == null || sm.m_subInfo == null || sm.m_subInfo.m_generatedInfo == null) continue;
                        Vector3 smn = sm.m_subInfo.m_generatedInfo.m_min, smx = sm.m_subInfo.m_generatedInfo.m_max;
                        float rad = Mathf.Max(Mathf.Abs(smn.x), Mathf.Abs(smx.x), Mathf.Abs(smn.z), Mathf.Abs(smx.z)) * 1.4143f;
                        Vector3 pp = sm.m_position;
                        mn = Vector3.Min(mn, new Vector3(pp.x - rad, pp.y + smn.y, pp.z - rad));
                        mx = Vector3.Max(mx, new Vector3(pp.x + rad, pp.y + smx.y, pp.z + rad));
                    }
                l.propDist = info.m_maxPropDistance;
            }
            catch (Exception ex)
            {
                Loading.LogOnce("building bounds", ex);
                mn -= Vector3.one * 20f; mx += Vector3.one * 20f; l.lights = true; l.particles = true;
                l.hasProps = false; l.propDist = float.MaxValue;
            }
            l.mn = mn; l.mx = mx; l.pmn = pmn; l.pmx = pmx;
            // [revision 13] same calculation PrefixBuilding did (the product by 0.5 is exact: same number)
            l.semiDiag = (l.mx - l.mn).magnitude * 0.5f; l.semiDiagP = (l.pmx - l.pmn).magnitude * 0.5f;
            buildingLimits[idx] = l;
            return l;
        }

        static void PropSize(PropInfo pi, ref float top, ref float rad, ref bool lights, ref bool particles)
        {
            if (pi == null || pi.m_generatedInfo == null) return;
            float s = pi.m_maxScale > 0f ? pi.m_maxScale : 1f;
            Vector3 sz = pi.m_generatedInfo.m_size * s;
            Vector3 ce = pi.m_generatedInfo.m_center * s;
            top = Mathf.Max(top, ce.y + sz.y * 0.5f);
            rad = Mathf.Max(rad, new Vector2(ce.x, ce.z).magnitude + new Vector2(sz.x, sz.z).magnitude * 0.5f);
            Effects(pi, ref lights, ref particles);
        }

        // lights (they count only at night) and other effects like smoke and water (they always count)
        sealed class EffectKinds { public bool lights, particles; }
        static readonly Dictionary<PropInfo, EffectKinds> propEffects = new Dictionary<PropInfo, EffectKinds>();
        static EffectKinds[] effectsIdx = new EffectKinds[65536];

        static void Effects(PropInfo pi, ref bool lights, ref bool particles)
        {
            if ((object)pi == null || !pi.m_hasEffects) return;
            int pidx = pi.m_prefabDataIndex;
            bool withIndex = pidx >= 0 && pidx < 65536;
            EffectKinds t = withIndex ? effectsIdx[pidx] : null;
            if (t == null && !withIndex) propEffects.TryGetValue(pi, out t);
            if (t == null)
            {
                t = new EffectKinds();
                try
                {
                    if (pi.m_effects != null)
                        foreach (PropInfo.Effect e in pi.m_effects) Classify(e.m_effect, t, 0);
                    else t.particles = true;
                }
                catch (Exception ex) { Loading.LogOnce("prop effects", ex); t.lights = true; t.particles = true; }
                if (withIndex) effectsIdx[pidx] = t; else propEffects[pi] = t;
            }
            if (t.lights) lights = true;
            if (t.particles) particles = true;
        }

        static void Classify(EffectInfo e, EffectKinds t, int level)
        {
            if (e == null) return;
            if (e is LightEffect) { t.lights = true; return; }
            MultiEffect me = e as MultiEffect;
            if (me != null && me.m_effects != null && level < 4)
            {
                foreach (MultiEffect.SubEffect se in me.m_effects) Classify(se.m_effect, t, level + 1);
                return;
            }
            t.particles = true;
        }

        // margin for a prop with effects, to be used with HideSphere
        public static float EffectsMargin(PropInfo pi)
        {
            if ((object)pi == null || !pi.m_hasEffects) return 0f;
            bool lights = false, part = false;
            Effects(pi, ref lights, ref part);
            if (part) return EFFECTS;
            return lights && night ? LIGHT : 0f;
        }

        // ---- [revision 36] PROBLEM ICONS. The game draws the icon inside the RenderInstance of the building, segment or node: before,
        // an icon in view made the game draw the whole covered object too. Now the object is decided without its icon and, when
        // it is skipped, the icon alone is given to the game (Notification.RenderInstance), at the point where the game puts it.

        // the icon's own volume: above the point, larger from far away (the game enlarges it). True = covered or out of view
        static bool IsIconCovered(int cat, int kind, int id, Vector3 p)
        {
            if (!Active || !Settings.RealOcclusion || !Settings.OccCategory[cat] || Prepare() == 0) return false;
            int slot = Slot(9036, kind, id, 0);
            if (WasSeenRecently(slot)) return false;
            if (viewChangedFrame != currentFrame && entries[slot].hiddenVersion == viewVersion && entries[slot].key == lastKey)
            {
                if (IsLocallyValid(entries[slot].stamp, entries[slot].rect, entries[slot].group)) return true;
                entries[slot].hiddenVersion = 0;
            }
            float dx = p.x - camPosRead.x, dz = p.z - camPosRead.z;
            float h = 8f + 0.02f * Mathf.Sqrt(dx * dx + dz * dz);
            PointsAABB(p.x - h, p.y - 1f, p.z - h, p.x + h, p.y + h, p.z + h);
            int r = Evaluate(false, p.x, p.y + h * 0.5f, p.z, h * 1.5f + 1f);
            Remember(slot, r);
            return r == 1;
        }

        static void DrawIcon(RenderManager.CameraInfo ci, int cat, int kind, int id, Notification.ProblemStruct problems, Vector3 p)
        {
            if (!IsIconCovered(cat, kind, id, p)) Notification.RenderInstance(ci, problems, p, 1f);
        }

        // same conditions and same point as Building.RenderInstance, for a completed building (m_dataVector0.y, the height reached
        // by the construction, is then above the roof)
        static void BuildingIcon(RenderManager.CameraInfo ci, ref Building b, ushort id, BuildingInfo info, int layerMask, Notification.ProblemStruct problems)
        {
            const Building.Flags CHECKED_FLAGS = Building.Flags.Created | Building.Flags.Deleted | Building.Flags.Hidden;
            if ((object)info == null || (b.m_flags & CHECKED_FLAGS) != Building.Flags.Created) return;
            if ((layerMask & (1 << (NotificationManager.instance.m_notificationLayer & 31))) == 0) return;
            ToolController tc = ToolManager.instance.m_properties;
            if ((object)tc != null && tc.m_mode == ItemClass.Availability.AssetEditor) return;
            Vector3 p;
            float top;
            if (b.m_subBuilding != 0 && info.m_placementMode == BuildingInfo.PlacementMode.Roadside)
            {
                Quaternion rot;
                Vector3 size;
                b.GetTotalPosition(out p, out rot, out size);
                top = size.y;
            }
            else { p = DrawnPosition(ref b, info); top = info.m_size.y; }
            p.y += Mathf.Min(top, 1000f);
            DrawIcon(ci, CAT_BUILDINGS, 1, id, problems, p);
        }

        // same conditions and same point as NetSegment.RenderInstance and NetNode.RenderInstance
        static void NetworkIcon(RenderManager.CameraInfo ci, int cat, int kind, int id, Vector3 p, NetInfo info, int layerMask, Notification.ProblemStruct problems)
        {
            if ((layerMask & (1 << (NotificationManager.instance.m_notificationLayer & 31))) == 0) return;
            p.y += Mathf.Max(5f, info.m_maxHeight);
            DrawIcon(ci, cat, kind, id, problems, p);
        }

        public static bool PrefixBuilding(ref Building __instance, RenderManager.CameraInfo cameraInfo, ushort buildingID, int layerMask, out int __state)
        {
            __state = SaveState(ShadowOnlyActive);
            if (SmallShadowsActive) { objectShadowTicket = CAT_BUILDINGS + 1; objId = buildingID; objectShadowState = 0; childShadowTicket = 0; }   // [revision 7]
            if (!Active) return true;
            try
            {
                // [revision 4] building layer not drawn one by one in this square: the game exits immediately
                // [revision 5] in the per-object paths the models (Info) are compared with null as simple
                // references, "(object)x == null": Unity's comparison (operator ==) costs 4-5 calls every time
                // to know whether the native object was destroyed, and a model is not destroyed during gameplay.
                BuildingInfo info = __instance.Info;
                if ((object)info != null && (layerMask & (1 << (info.m_prefabDataLayer & 31))) == 0) return true;
                if (Prepare() == 0) return true;
                long t0 = BeginTiming();
                int slot = SlotId(1, buildingID);
                Notification.ProblemStruct problems = __instance.m_problems;   // read once (the simulation thread can change it)
                bool withIcon = problems.IsNotNone;
                // [revision 36] drawn whole by the game: under construction or levelling up (a second, possibly taller model and
                // the scaffold rise there, and the height of the icon is known only by the game), collapsed, on fire (flames and
                // smoke are emitted by this call and rise above the roofs in front)
                if (__instance.m_fireIntensity != 0 || (__instance.m_flags & (Building.Flags.Completed | Building.Flags.Collapsed)) != Building.Flags.Completed) { EndTiming(t0, CAT_BUILDINGS); return true; }
                if (IsRecentlyVisible(slot, CAT_BUILDINGS)) { EndTiming(t0, CAT_BUILDINGS); return true; }
                if (IsRememberedHidden(slot, CAT_BUILDINGS))
                {
                    if (withIcon) BuildingIcon(cameraInfo, ref __instance, buildingID, info, layerMask, problems);
                    EndTiming(t0, CAT_BUILDINGS);
                    return false;
                }
                if ((object)info == null || (object)info.m_generatedInfo == null) { EndTiming(t0, CAT_BUILDINGS); return true; }
                BuildingBounds l = GetLimits(info, __instance.m_infoIndex);
                Vector3 pos = DrawnPosition(ref __instance, info);   // [revision 36] the point where the game draws the model
                float dx = pos.x - camPosRead.x, dz = pos.z - camPosRead.z;
                // the game draws props within m_maxPropDistance (read every time: some mods change it live)
                float dp = l.propDist == float.MaxValue ? float.MaxValue : info.m_maxPropDistance + 50f;
                bool withProps = l.hasProps && (dp == float.MaxValue || dx * dx + dz * dz < dp * dp);
                float marginNow = (withProps && l.particles) ? EFFECTS : (night && l.lights ? LIGHT : 0f);
                // model: the foundations go down to the terrain (m_baseHeight below the position)
                Vector3 mnB = l.mn; mnB.y = Mathf.Min(mnB.y, -__instance.m_baseHeight - 1f);
                Vector3 mxB = l.mx;   // [revision 36] without the problem icon: it has its own check (BuildingIcon)
                // [revision 6] sine and cosine from the table (once for the two volumes) and cell before the corners:
                // the rectangle of the two volumes is computed without writing their 8 corners (ScreenRectOBB: same numbers)
                // Even before that, for each volume, the cylinder test (vertical axis on the building position).
                float sa = 0f, ca = 1f;
                bool withAngle = false;
                float rad = l.semiDiag + marginNow;   // [revision 13] half diagonal already ready per type
                float cyB = pos.y + (l.mn.y + l.mx.y) * 0.5f;
                int r;
                if (CylinderHides(pos.x, cyB, pos.z, pos.y + (mnB.y - marginNow), pos.y + (mxB.y + marginNow), RadiusOBB(mnB, mxB, marginNow), 0f, rad, true)) r = 1;
                else
                {
                    SinCos(__instance.m_angle, out sa, out ca); withAngle = true;
                    ScreenRectOBB(pos, sa, ca, mnB, mxB, marginNow);
                    if (CellHides(boxMinX, boxMinY, boxMinZ, boxMaxX, boxMaxY, boxMaxZ, pos.x, cyB, pos.z, rad)) r = 1;
                    else
                    {
                        PointsOBB(pos, sa, ca, mnB, mxB, marginNow);
                        r = Evaluate(true, pos.x, cyB, pos.z, rad);
                    }
                }
                if (r != 0 && withProps)
                {
                    float radP = l.semiDiagP + marginNow;   // [revision 13]
                    float cyP = pos.y + (l.pmn.y + l.pmx.y) * 0.5f;
                    int rp;
                    if (CylinderHides(pos.x, cyP, pos.z, pos.y + (l.pmn.y - marginNow), pos.y + (l.pmx.y + marginNow), RadiusOBB(l.pmn, l.pmx, marginNow), 0f, radP, true)) rp = 1;
                    else
                    {
                        if (!withAngle) SinCos(__instance.m_angle, out sa, out ca);
                        ScreenRectOBB(pos, sa, ca, l.pmn, l.pmx, marginNow);
                        if (CellHides(boxMinX, boxMinY, boxMinZ, boxMaxX, boxMaxY, boxMaxZ, pos.x, cyP, pos.z, radP)) rp = 1;
                        else
                        {
                            PointsOBB(pos, sa, ca, l.pmn, l.pmx, marginNow);
                            rp = Evaluate(true, pos.x, cyP, pos.z, radP);
                        }
                    }
                    if (rp == 0) r = 0; else if (rp == 2) r = 2;
                }
                Remember(slot, r);
                bool so;
                bool skip = Outcome(CAT_BUILDINGS, r, true, out so);
                if (skip && withIcon) BuildingIcon(cameraInfo, ref __instance, buildingID, info, layerMask, problems);
                EndTiming(t0, CAT_BUILDINGS);
                if (skip) return false;
                if (so) ShadowOnlyActive = true;
            }
            catch (Exception ex) { Loading.LogOnce("buildings", ex); }
            return true;
        }

        // restores the previous state (a tree inside a building must not turn off the building state)
        public static void FinalizerBuilding(int __state) { if (__state == 0) return; ShadowOnlyActive = (__state & 2) != 0; objectShadowTicket = 0; }

        // ---- roads and intersections: the game box is ~5 m tall; the lane props (street lights, trees) are added
        //      only if the game draws them at that distance
        sealed class NetworkBounds
        {
            public float top, rad, propDist; public bool lights, particles;
            public bool hasMesh;                       // real heights from the network models (relative to the surface)
            public float meshMin, meshMax, meshWidth;
            // margins the vertices do not tell: extraY = height (networks that follow the terrain, cables in the wind),
            // extraSide = in plan (cables in the wind, models longer than m_segmentLength); trees = the lanes have trees
            public float extraY, extraSide;
            public bool trees;
        }
        static NetworkBounds[] networkLimits = new NetworkBounds[65536];
        static int skinsPresent = -1;

        static NetworkBounds GetLimits(NetInfo info, int idx)
        {
            NetworkBounds l = networkLimits[idx];
            if (l != null) return l;
            l = new NetworkBounds();
            try
            {
                if (info.m_lanes != null)
                    foreach (NetInfo.Lane lane in info.m_lanes)
                    {
                        if (lane == null || lane.m_laneProps == null || lane.m_laneProps.m_props == null) continue;
                        foreach (NetLaneProps.Prop pr in lane.m_laneProps.m_props)
                        {
                            if (pr == null) continue;
                            float top = 0f, rad = 0f;
                            PropInfo pi = pr.m_finalProp != null ? pr.m_finalProp : pr.m_prop;
                            PropSize(pi, ref top, ref rad, ref l.lights, ref l.particles);
                            if (pi != null && pi.m_variations != null)
                                foreach (PropInfo.Variation v in pi.m_variations) PropSize(v.m_finalProp != null ? v.m_finalProp : v.m_prop, ref top, ref rad, ref l.lights, ref l.particles);
                            TreeInfo ti = pr.m_finalTree != null ? pr.m_finalTree : pr.m_tree;
                            if (ti != null && ti.m_generatedInfo != null)
                            {
                                float sc = ti.m_maxScale > 0f ? ti.m_maxScale : 1f;
                                Vector3 sz = ti.m_generatedInfo.m_size * sc;
                                top = Mathf.Max(top, sz.y); rad = Mathf.Max(rad, Mathf.Max(sz.x, sz.z) * 0.5f);
                            }
                            if (ti != null) l.trees = true;
                            l.top = Mathf.Max(l.top, top + Mathf.Max(0f, pr.m_position.y));
                            l.rad = Mathf.Max(l.rad, rad + Mathf.Max(0f, Mathf.Abs(lane.m_position + pr.m_position.x) - info.m_halfWidth));
                        }
                    }
                l.propDist = info.m_maxPropDistance;
                // the game box uses m_maxHeight/m_minHeight declared by the author: the real models (poles,
                // catenaries, barriers, pylons) can stick out of it. How much is measured from the model bounds.
                // NOT from the bounds of the models: the game overwrites them (NetInfo.InitSegmentInfo/InitNodeInfo) with a
                // fake box 128 m wide and as tall as the declared heights plus the maximum slope times 64 m (network
                // models bend in the shader). From there it always came out half width 64 m and heights of +-30/45 m:
                // networks "128 m wide" for size culling and huge occlusion boxes. The real vertices are read;
                // if even a single model is not readable it stays on the values declared by the author (hasMesh = false).
                float mi = float.MaxValue, ma = float.MinValue, la = 0f, lu = 0f, lengthNoLod = 0f;
                bool allMatch = true, wind = false, followsTerrain = false;
                if (info.m_segments != null)
                    foreach (NetInfo.Segment sg in info.m_segments)
                    {
                        if (sg == null) continue;
                        if (!MeasureVertices(sg.m_mesh, sg.m_segmentMesh, sg.m_lodMesh, ref mi, ref ma, ref la, ref lu)) allMatch = false;
                        if (sg.m_requireHeightMap) followsTerrain = true;
                        if (sg.m_requireWindSpeed) wind = true;
                    }
                if (info.m_nodes != null)
                    foreach (NetInfo.Node nd in info.m_nodes)
                    {
                        if (nd == null) continue;
                        if (!MeasureVertices(nd.m_mesh, nd.m_nodeMesh, nd.m_lodMesh, ref mi, ref ma, ref la, ref lengthNoLod)) allMatch = false;
                        if (nd.m_requireWindSpeed) wind = true;
                    }
                if (allMatch && ma >= mi) { l.hasMesh = true; l.meshMin = mi; l.meshMax = ma; l.meshWidth = la; }
                // "Fence" networks (m_requireHeightMap): the height of every vertex is the TERRAIN at that point + y
                // (NetSegment.PopulateGroupData: SampleDetailHeight; in the shader the height map), not the curve between
                // the corners: between the two nodes the terrain can go up or down. The margin there was before with the
                // game's fake bounds is kept (maximum slope x 64 m + 10 m), only in height and only for these networks.
                if (followsTerrain) l.extraY = Mathf.Max(l.extraY, Mathf.Max(0f, info.m_maxSlope) * 64f + 10f);
                // cables moved by the wind in the shader (m_requireWindSpeed): amplitude not readable from the code
                if (wind) { l.extraY = Mathf.Max(l.extraY, 2f); l.extraSide += 2f; }
                // model longer than m_segmentLength: the shader extends the curve beyond the ends (t < 0 or t > 1);
                // a real segment can be up to ~2 times m_segmentLength long
                float overhangZ = lu - info.m_segmentLength * 0.5f;
                if (overhangZ > 0.01f) l.extraSide += 2f * overhangZ;
            }
            catch (Exception ex) { Loading.LogOnce("network limits", ex); l.top = 20f; l.rad = 10f; l.lights = true; l.particles = true; l.propDist = float.MaxValue; l.hasMesh = false; }
            // Network Skins can add trees and street lights that are not visible here
            if (skinsPresent < 0)
            {
                skinsPresent = 0;
                foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    if (a.GetName().Name.StartsWith("NetworkSkins")) { skinsPresent = 1; break; }
            }
            if (skinsPresent == 1)
            {
                l.top = Mathf.Max(l.top, 15f); l.rad = Mathf.Max(l.rad, 5f); l.lights = true;
                l.propDist = Mathf.Max(l.propDist, 1000f);
            }
            networkLimits[idx] = l;
            return l;
        }

        // bounds from the vertices of the first readable model among original, network model and LOD; false if none
        // is readable (a piece without a model does not count: true)
        // a = original model, b = network model (after InitSegmentInfo/InitNodeInfo it is the SAME object
        // as a), c = LOD. The near model must be readable: the LOD does not replace it (it is simplified: it may not
        // have poles, cables, railings, and the box would come out lower than the real model). The LOD, if readable, is
        // ADDED: from far away and in the merged models of the squares the game draws that, and it can stick out of the near model.
        // lu = maximum |z| (along the road).
        static bool MeasureVertices(Mesh a, Mesh b, Mesh c, ref float mi, ref float ma, ref float la, ref float lu)
        {
            Mesh nearMesh = b != null ? b : a;
            if (nearMesh == null && c == null) return true;
            if (nearMesh != null)
            {
                if (!MeasureOne(nearMesh, ref mi, ref ma, ref la, ref lu)) return false;
                if (a != null && a != nearMesh && !MeasureOne(a, ref mi, ref ma, ref la, ref lu)) return false;
            }
            if (c != null && c != nearMesh) { if (!MeasureOne(c, ref mi, ref ma, ref la, ref lu) && nearMesh == null) return false; }
            return true;
        }

        static bool MeasureOne(Mesh m, ref float mi, ref float ma, ref float la, ref float lu)
        {
            Vector3[] v = null;
            try { if (m.isReadable) v = m.vertices; } catch (Exception) { v = null; }
            if (v == null) return false;
            // without vertices it draws nothing: measured, it adds nothing
            for (int i = 0; i < v.Length; i++)
            {
                Vector3 p = v[i];
                if (float.IsNaN(p.x + p.y + p.z) || float.IsInfinity(p.x + p.y + p.z)) continue;
                if (p.y < mi) mi = p.y;
                if (p.y > ma) ma = p.y;
                float ax = Mathf.Abs(p.x);
                if (ax > la) la = ax;
                float az = Mathf.Abs(p.z);
                if (az > lu) lu = az;
            }
            return true;
        }

        // part of the models beyond the edge of the roadway, IN METERS ON THE GROUND. The shader does not use the x
        // of the vertex in meters: it maps it to [0,1] with 0.5 / m_halfWidth (m_dataVector0) and interpolates WITHOUT limits between the
        // curve of the left edge and that of the right (NetSegment.PopulateGroupData does the same calculation for LODs). A
        // vertex beyond m_halfWidth therefore goes out of the edge by (|x| - halfWidth) x k, with k = real distance between the two
        // edges / (2 x halfWidth), in the right - left direction: k > 1 at ends cut at a slant, in
        // intersections (the curves of the two sides diverge) and with Node Controller (modified widths and angles).
        // k exact where there are control points (kPieces); elsewhere 2.
        const float K_SIDE = 2f;
        static float Side(NetInfo info, NetworkBounds l, float k)
        {
            if ((object)info == null || !l.hasMesh) return 0f;
            return Mathf.Max(0f, l.meshWidth - info.m_halfWidth) * Mathf.Max(1f, k) + l.extraSide;
        }

        // things of the SINGLE segment that GetLimits (per network type) cannot see and that before were inside
        // the box only thanks to the +-40 m of the fake bounds:
        //  - fences at the edges (m_left/m_rightFenceInfoIndex): the game draws along the edges the models of ANOTHER network
        //    (NetSegment.RefreshRoadFence; at intersections NetNode.RenderInstance with GetJunctionFences), shifted by
        //    NetAI.GetFencePosition and, if that network follows the terrain, at terrain height;
        //  - the tree chosen for that stretch (m_treeInfoIndex): NetLane.RenderInstance uses it instead of the lane
        //    trees, and it can be taller and wider than those measured in GetLimits.
        // roadLow/roadHigh = surface heights. Widens b and, if the lanes have trees, top and rad.
        static void SegmentAdditions(ushort seg, NetworkBounds l, float roadLow, float roadHigh, ref Vector3 mn, ref Vector3 mx, ref float top, ref float rad)
        {
            if (seg == 0) return;
            NetSegment[] sb = NetManager.instance.m_segments.m_buffer;
            ushort fl = sb[seg].m_leftFenceInfoIndex, fr = sb[seg].m_rightFenceInfoIndex;
            if (fl != 65535 || fr != 65535)
            {
                for (int k = 0; k < 2; k++)
                {
                    ushort fi = k == 0 ? fl : fr;
                    if (fi == 65535) continue;
                    NetInfo f = k == 0 ? sb[seg].LeftFenceInfo : sb[seg].RightFenceInfo;
                    float lowSurface = -10f, highSurface = 20f, maxOffset = 10f;
                    if (f != null)
                    {
                        NetworkBounds q = GetLimits(f, fi);
                        lowSurface = (q.hasMesh ? Mathf.Min(q.meshMin, 0f) : Mathf.Min(f.m_minHeight, 0f)) - q.extraY;
                        highSurface = (q.hasMesh ? Mathf.Max(q.meshMax, 0f) : Mathf.Max(f.m_maxHeight, 0f)) + q.extraY;
                        float pos = 0f;
                        NetInfo owner = sb[seg].Info;
                        if (owner != null && owner.m_netAI != null)
                            pos = Mathf.Max(Mathf.Abs(owner.m_netAI.GetFencePosition(true)), Mathf.Abs(owner.m_netAI.GetFencePosition(false)));
                        maxOffset = pos + K_SIDE * Mathf.Max(q.hasMesh ? q.meshWidth : 0f, f.m_halfWidth) + q.extraSide + q.rad;
                        highSurface = Mathf.Max(highSurface, q.top);
                    }
                    if (roadLow + lowSurface - 0.1f < mn.y) mn.y = roadLow + lowSurface - 0.1f;
                    if (roadHigh + highSurface + 0.1f > mx.y) mx.y = roadHigh + highSurface + 0.1f;
                    mn.x -= maxOffset; mn.z -= maxOffset; mx.x += maxOffset; mx.z += maxOffset;
                }
            }
            if (l.trees && sb[seg].m_treeInfoIndex != 65535)
            {
                TreeInfo t = sb[seg].TreeInfo;
                if (t != null && t.m_generatedInfo != null)
                {
                    float sc = t.m_maxScale > 0f ? t.m_maxScale : 1f;
                    Vector3 sz = t.m_generatedInfo.m_size * sc;
                    top = Mathf.Max(top, sz.y + 1f);
                    rad += Mathf.Max(sz.x, sz.z) * 0.5f;
                }
                else { top = Mathf.Max(top, 40f); rad += 10f; }
            }
        }

        // box of a segment with its additions; top/rad = props and trees of the lanes of THAT segment
        // [revision 5] During the check of ONE segment (PrefixSegment) this box was recomputed up to 4
        // times with the same data (too small? / covered? / has props? / surface covered?), and the terrain height
        // under its center read 2 times. Now the first result holds for the whole check of that segment.
        // memoInfoIdx = current segment (0 outside PrefixSegment and during the calculation of the cell rectangles).
        static int memoInfoIdx;
        static bool memoOk, memoTerrainOk;
        static Bounds memoBounds;
        static float memoSurface, memoTop, memoRadius, memoTerrain;

        static Bounds SegmentBox(ushort seg, Bounds b0, NetInfo info, int infoIdx, out float surfaceTop, out float top, out float rad)
        {
            if (memoOk && seg == memoInfoIdx && seg != 0) { surfaceTop = memoSurface; top = memoTop; rad = memoRadius; return memoBounds; }
            if ((object)info == null) { top = 20f; rad = 10f; return TrueBox(b0, info, infoIdx, out surfaceTop); }
            NetworkBounds l = GetLimits(info, infoIdx);
            float surfaceLow;
            Bounds b = TrueBox(b0, info, l, out surfaceTop, out surfaceLow);
            top = l.top; rad = l.rad;
            try
            {
                // [revision 32] Bounds.min / max / SetMinMax written by hand (see TrueBox)
                Vector3 c = b.center, e = b.extents, mn, mx;
                mn.x = (float)(c.x - e.x); mn.y = (float)(c.y - e.y); mn.z = (float)(c.z - e.z);
                mx.x = (float)(c.x + e.x); mx.y = (float)(c.y + e.y); mx.z = (float)(c.z + e.z);
                SegmentAdditions(seg, l, surfaceLow, surfaceTop, ref mn, ref mx, ref top, ref rad);
                e.x = (float)((float)(mx.x - mn.x) * 0.5f); e.y = (float)((float)(mx.y - mn.y) * 0.5f); e.z = (float)((float)(mx.z - mn.z) * 0.5f);
                c.x = (float)(mn.x + e.x); c.y = (float)(mn.y + e.y); c.z = (float)(mn.z + e.z);
                b.extents = e; b.center = c;
            }
            catch (Exception ex) { Loading.LogOnce("road box", ex); b.Expand(new Vector3(20f, 80f, 20f)); top = Mathf.Max(top, 40f); rad += 10f; }
            if (seg == memoInfoIdx && seg != 0) { memoBounds = b; memoSurface = surfaceTop; memoTop = top; memoRadius = rad; memoOk = true; }
            return b;
        }


        // [revision 4] diagnostics: for every network used in the city, the margins that the lane props add to the
        // boxes (height and radius) and the prop that determines them. A long prop (cables, catenaries) or a very tall one inflates the
        // boxes of segments, of 64 m cells and of whole areas by tens of meters: here you can see which networks.
        static void WriteMargins()
        {
            NetSegment[] sb = NetManager.instance.m_segments.m_buffer;
            int[] usage = new int[65536];
            for (int i = 1; i < sb.Length; i++) if (sb[i].m_flags != NetSegment.Flags.None) usage[sb[i].m_infoIndex]++;
            System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
            System.Text.StringBuilder t = new System.Text.StringBuilder();
            t.Append("network;segments;half_width;prop_height;prop_radius;lights;effects;max_prop_distance;mesh_min;mesh_max;mesh_half_width;tallest_prop;tallest_m;widest_prop;widest_m\n");
            uint n = (uint)PrefabCollection<NetInfo>.LoadedCount();
            for (uint i = 0; i < n; i++)
            {
                NetInfo ni = PrefabCollection<NetInfo>.GetLoaded(i);
                if (ni == null) continue;
                int idx = ni.m_prefabDataIndex;
                if (idx < 0 || idx >= 65536 || usage[idx] == 0) continue;
                NetworkBounds l = GetLimits(ni, idx);
                string nameTop = "", nameRad = ""; float maxTop = 0f, maxRad = 0f;
                try
                {
                    if (ni.m_lanes != null)
                        foreach (NetInfo.Lane lane in ni.m_lanes)
                        {
                            if (lane == null || lane.m_laneProps == null || lane.m_laneProps.m_props == null) continue;
                            foreach (NetLaneProps.Prop pr in lane.m_laneProps.m_props)
                            {
                                if (pr == null) continue;
                                float top = 0f, rad = 0f; bool b1 = false, b2 = false;
                                PropInfo pi = pr.m_finalProp != null ? pr.m_finalProp : pr.m_prop;
                                PropSize(pi, ref top, ref rad, ref b1, ref b2);
                                TreeInfo ti = pr.m_finalTree != null ? pr.m_finalTree : pr.m_tree;
                                if (ti != null && ti.m_generatedInfo != null)
                                {
                                    float sc = ti.m_maxScale > 0f ? ti.m_maxScale : 1f;
                                    Vector3 sz = ti.m_generatedInfo.m_size * sc;
                                    top = Mathf.Max(top, sz.y); rad = Mathf.Max(rad, Mathf.Max(sz.x, sz.z) * 0.5f);
                                }
                                string name = pi != null ? pi.name : (ti != null ? ti.name : "");
                                float a = top + Mathf.Max(0f, pr.m_position.y);
                                float r = rad + Mathf.Max(0f, Mathf.Abs(lane.m_position + pr.m_position.x) - ni.m_halfWidth);
                                if (a > maxTop) { maxTop = a; nameTop = name; }
                                if (r > maxRad) { maxRad = r; nameRad = name; }
                            }
                        }
                }
                catch (Exception) { }
                t.Append((ni.name ?? "").Replace(';', ',')).Append(';').Append(usage[idx]).Append(';')
                 .Append(ni.m_halfWidth.ToString("0.0", ci)).Append(';').Append(l.top.ToString("0.0", ci)).Append(';').Append(l.rad.ToString("0.0", ci)).Append(';')
                 .Append(l.lights ? "1" : "0").Append(';').Append(l.particles ? "1" : "0").Append(';')
                 .Append(l.propDist == float.MaxValue ? "always" : ni.m_maxPropDistance.ToString("0", ci)).Append(';')
                 .Append(l.hasMesh ? l.meshMin.ToString("0.0", ci) : "").Append(';').Append(l.hasMesh ? l.meshMax.ToString("0.0", ci) : "").Append(';').Append(l.hasMesh ? l.meshWidth.ToString("0.0", ci) : "").Append(';')
                 .Append((nameTop ?? "").Replace(';', ',')).Append(';').Append(maxTop.ToString("0.0", ci)).Append(';')
                 .Append((nameRad ?? "").Replace(';', ',')).Append(';').Append(maxRad.ToString("0.0", ci)).Append('\n');
            }
            File.WriteAllText(Path.Combine(Settings.DataFolder(), "network_margins.csv"), t.ToString());
        }

        // ---- [revision 4] REAL heights of the surface of a node. The game box for a node is
        // "position + m_minHeight/m_maxHeight" merged with the CORNERS of the segments (NetNode.UpdateBounds), without heights
        // added to the corners: from there the surface height cannot be derived as for segments. With sloped
        // intersections (Node Controller: slope, twist, corner heights) a corner can be up to m_maxHeight above or
        // m_minHeight below the node position without the game box changing, and the tight box left it
        // out. Here the real corners are read (NetSegment.CalculateCorner, the same call the game and Node
        // Controller use) and the minimum and maximum height is kept in memory; it is reread if the game box changes
        // and anyway every ~900-1150 frames (a change in height only may not change the box).
        static float[] nodeLow = new float[65536], nodeHigh = new float[65536];
        static Vector3[] nodeLimits = new Vector3[65536 * 2];
        static int[] nodeFrame = new int[65536];
        static bool[] nodeReady = new bool[65536];

        static int nodeCountFrame = -1, nodesRead;

        // withLimit: at most 150 readings per frame (camera turning toward an area never seen: thousands of
        // new nodes in one frame); beyond that, this time the node uses the game box (tall, safe)
        static bool NodeHeights(ushort id, Bounds b0, bool withLimit, out float lowSurface, out float highSurface)
        {
            // [revision 13] as for segment stretches: center and half sizes, exact comparison (before min and max
            // with Unity's "==": eight calls per intersection at every frame); the age is checked first
            if (nodeReady[id] && currentFrame - nodeFrame[id] < 900 + (id & 255) && currentFrame >= nodeFrame[id])
            {
                Vector3 bc = b0.center, be = b0.extents;
                Vector3[] lp = nodeLimits; int li = 2 * id;
                if (lp[li].x == bc.x && lp[li].y == bc.y && lp[li].z == bc.z && lp[li + 1].x == be.x && lp[li + 1].y == be.y && lp[li + 1].z == be.z)
                { lowSurface = nodeLow[id]; highSurface = nodeHigh[id]; return !float.IsNaN(lowSurface); }
            }
            lowSurface = float.NaN; highSurface = float.NaN;
            if (withLimit)
            {
                if (nodeCountFrame != currentFrame) { nodeCountFrame = currentFrame; nodesRead = 0; }
                if (++nodesRead > 150) return false;
            }
            try
            {
                NetManager nm = NetManager.instance;
                NetNode[] nb = nm.m_nodes.m_buffer;
                NetSegment[] sb = nm.m_segments.m_buffer;
                Vector3 pn = nb[id].m_position;
                float lo = pn.y, hi = pn.y;
                for (int i = 0; i < 8; i++)
                {
                    ushort sg = nb[id].GetSegment(i);
                    if (sg == 0) continue;
                    bool atStart = sb[sg].m_startNode == id;
                    for (int side = 0; side < 2; side++)
                    {
                        Vector3 p, d; bool sm;
                        sb[sg].CalculateCorner(sg, true, atStart, side == 0, out p, out d, out sm);
                        // the curves between the corners (control points along the corner direction) can go up or
                        // down beyond the corner: slope of the direction x distance in plan from the node center
                        float horizontal = Mathf.Sqrt(d.x * d.x + d.z * d.z);
                        float dx = p.x - pn.x, dz = p.z - pn.z;
                        float extra = Mathf.Abs(d.y) / Mathf.Max(0.05f, horizontal) * Mathf.Sqrt(dx * dx + dz * dz);
                        if (extra > 10f) extra = 10f;
                        if (p.y - extra < lo) lo = p.y - extra;
                        if (p.y + extra > hi) hi = p.y + extra;
                    }
                }
                if (!float.IsNaN(lo + hi) && !float.IsInfinity(lo + hi)) { lowSurface = lo; highSurface = hi; }
            }
            catch (Exception ex) { Loading.LogOnce("intersection heights", ex); lowSurface = float.NaN; highSurface = float.NaN; }
            nodeLow[id] = lowSurface; nodeHigh[id] = highSurface;
            nodeLimits[2 * id] = b0.center; nodeLimits[2 * id + 1] = b0.extents;   // [revision 13]
            nodeFrame[id] = currentFrame; nodeReady[id] = true;
            return !float.IsNaN(lowSurface);
        }

        // [revision 36] MODELS OF A NODE. At an intersection the game draws, for every arm, the node models of the network of THAT arm
        // (NetNode.RefreshJunctionData and RenderInstance: Info of the segment), not only those of the node's own network. The
        // sizes of the arms with another network are added to those of the node: before, where networks of different height
        // meet (cable poles, barriers), the taller pieces stuck out of the tested box. The box can only grow.
        static float armsMin, armsMax, armsSide, armsExtraY;

        // true if at least one arm has another network; fences = at least one arm has fences
        static bool MergeArms(ushort id, NetInfo info, int infoIdx, NetworkBounds l, out bool fences)
        {
            armsMin = l.meshMin; armsMax = l.meshMax; armsSide = Side(info, l, K_SIDE); armsExtraY = l.extraY;
            fences = false;
            bool other = false;
            NetManager nm = NetManager.instance;
            NetNode[] nb = nm.m_nodes.m_buffer;
            NetSegment[] sb = nm.m_segments.m_buffer;
            for (int i = 0; i < 8; i++)
            {
                ushort sg = nb[id].GetSegment(i);
                if (sg == 0) continue;
                if (sb[sg].m_leftFenceInfoIndex != 65535 || sb[sg].m_rightFenceInfoIndex != 65535) fences = true;
                int qi = sb[sg].m_infoIndex;
                if (qi == infoIdx) continue;
                NetInfo q = sb[sg].Info;
                if ((object)q == null) continue;
                other = true;
                NetworkBounds lq = GetLimits(q, qi);
                // models not readable: the heights declared by the author
                float highSurface = lq.hasMesh ? lq.meshMax : q.m_maxHeight, lowSurface = lq.hasMesh ? lq.meshMin : q.m_minHeight;
                if (lowSurface < armsMin) armsMin = lowSurface;
                if (highSurface > armsMax) armsMax = highSurface;
                if (lq.extraY > armsExtraY) armsExtraY = lq.extraY;
                float side = Side(q, lq, K_SIDE);
                if (side > armsSide) armsSide = side;
            }
            return other;
        }

        // box of a NODE: in plan the game one (real corners, also moved by Node Controller, because the game
        // recomputes it from the corners) plus the part of the models beyond the roadway; in height the real corner heights
        // with the real heights of the models. If the corners cannot be read: game box (tall, but safe).
        public static Bounds NodeBox(ushort id, Bounds b, NetInfo info, int infoIdx, bool withLimit, out float surfaceTop)
        {
            surfaceTop = b.max.y;
            if ((object)info == null) { b.Expand(new Vector3(10f, 20f, 10f)); return b; }
            NetworkBounds l = GetLimits(info, infoIdx);
            surfaceTop = b.max.y - info.m_maxHeight;
            float lowSurface, highSurface;
            Vector3 mn = b.min, mx = b.max;
            float roadLow = b.min.y, roadHigh = b.max.y;   // surface heights for the fences (conservative if not readable)
            bool fences;
            bool other = MergeArms(id, info, infoIdx, l, out fences);   // [revision 36]
            if (l.hasMesh)
            {
                if (NodeHeights(id, b, withLimit, out lowSurface, out highSurface))
                {
                    mn.y = Mathf.Max(mn.y + Mathf.Min(0f, armsMin) - 0.1f, lowSurface + armsMin - 0.1f);
                    mx.y = Mathf.Min(mx.y + Mathf.Max(0f, armsMax) + 0.1f, highSurface + armsMax + 0.1f);
                    surfaceTop = highSurface; roadLow = lowSurface; roadHigh = highSurface;
                }
                else
                {
                    mn.y += Mathf.Min(0f, armsMin) - 0.1f;
                    mx.y += Mathf.Max(0f, armsMax) + 0.1f;
                    surfaceTop = b.max.y;
                }
            }
            else if (other)   // models of the node's network not readable: game box, plus the arms with another network
            {
                mn.y += Mathf.Min(0f, armsMin) - 0.1f;
                mx.y += Mathf.Max(0f, armsMax) + 0.1f;
            }
            if (l.hasMesh || other) { mn.x -= armsSide; mn.z -= armsSide; mx.x += armsSide; mx.z += armsSide; }
            // bend nodes: they draw the SEGMENT models, including those that follow the terrain or move with the wind
            mn.y -= armsExtraY; mx.y += armsExtraY;
            // fences of the connected segments: at intersections the node draws them
            if (fences)
            {
                try
                {
                    NetManager nm = NetManager.instance;
                    NetSegment[] sb = nm.m_segments.m_buffer;
                    float na = 0f, nr = 0f;
                    NetworkBounds noTrees = empties;
                    for (int i = 0; i < 8; i++)
                    {
                        ushort sg = nm.m_nodes.m_buffer[id].GetSegment(i);
                        if (sg == 0 || (sb[sg].m_leftFenceInfoIndex == 65535 && sb[sg].m_rightFenceInfoIndex == 65535)) continue;
                        SegmentAdditions(sg, noTrees, roadLow, roadHigh, ref mn, ref mx, ref na, ref nr);
                    }
                }
                catch (Exception ex) { Loading.LogOnce("road additions", ex); mn.y -= 20f; mx.y += 30f; }
            }
            b.SetMinMax(mn, mx);
            return b;
        }
        static readonly NetworkBounds empties = new NetworkBounds();

        // The game box is "surface + m_minHeight .. surface + m_maxHeight", heights written by the author
        // (often 5 m even for roads, tracks, curbs and flat surfaces a few centimeters tall, and sometimes too
        // little for catenaries or barriers). The surface height is derived and the REAL heights of the models are used.
        // surfaceTop = maximum surface height (base for the lane props)
        public static Bounds TrueBox(Bounds b, NetInfo info, int infoIdx, out float surfaceTop)
        {
            if ((object)info == null) { surfaceTop = b.max.y; b.Expand(new Vector3(10f, 20f, 10f)); return b; }
            float surfaceLow;
            return TrueBox(b, info, GetLimits(info, infoIdx), out surfaceTop, out surfaceLow);
        }

        // [revision 32] It runs for every segment and node at every frame. Bounds.min / max / SetMinMax and the Vector3
        // operators inside them are calls that Mono does not inline: here the same operations, in the same order, on single
        // numbers. Every (float) stands where Unity stored the value in a Vector3: the result is identical to the last bit.
        // surfaceLow = lowest surface height. info must not be null.
        static Bounds TrueBox(Bounds b, NetInfo info, NetworkBounds l, out float surfaceTop, out float surfaceLow)
        {
            Vector3 c = b.center, e = b.extents;
            float x0 = (float)(c.x - e.x), y0 = (float)(c.y - e.y), z0 = (float)(c.z - e.z);
            float x1 = (float)(c.x + e.x), y1 = (float)(c.y + e.y), z1 = (float)(c.z + e.z);
            float lowSurface = y0 - info.m_minHeight, highSurface = y1 - info.m_maxHeight;
            surfaceTop = highSurface; surfaceLow = lowSurface;
            if (l.hasMesh)
            {
                y0 = (float)(lowSurface + l.meshMin - 0.1f);
                y1 = (float)(highSurface + l.meshMax + 0.1f);
                float side = Side(info, l, K_SIDE);
                x0 = (float)(x0 - side); z0 = (float)(z0 - side); x1 = (float)(x1 + side); z1 = (float)(z1 + side);
            }
            y0 = (float)(y0 - l.extraY); y1 = (float)(y1 + l.extraY);   // networks that follow the terrain, cables in the wind
            e.x = (float)((float)(x1 - x0) * 0.5f); e.y = (float)((float)(y1 - y0) * 0.5f); e.z = (float)((float)(z1 - z0) * 0.5f);
            c.x = (float)(x0 + e.x); c.y = (float)(y0 + e.y); c.z = (float)(z0 + e.z);
            b.extents = e; b.center = c;
            return b;
        }

        // ================= segments as boxes ORIENTED along the road (not aligned with the map axes).
        // The game draws the segment between two Bezier curves: left edge (start-left -> end-right) and right
        // edge (start-right -> end-left), from the 4 corners of CalculateCorner. Every point of the road is a
        // combination of the control points of the two curves, so it lies inside their hull: the oriented box
        // that contains the 8 control points of a stretch really contains that stretch. Curves: up to 4 stretches.
        // In memory per segment (recomputed only if the segment changes); per stretch: center x/z, axis (ux, uz),
        // half length, half width (without margins, which depend on the distance and are added in the test).
        const int MAX_PIECES = 4;
        static float[] pieces = new float[65536 * MAX_PIECES * 6];
        static byte[] nPieces = new byte[65536];
        static uint[] pieceKeys = new uint[65536];
        // maximum distance between the two edges / (2 x halfWidth): see Side
        static float[] kPieces = new float[65536];
        static Vector3[] pieceLimits = new Vector3[65536 * 2];
        static readonly Vector3[] cp = new Vector3[12];

        static void SubCurve(Vector3 a, Vector3 b, Vector3 c, Vector3 d, float t0, float t1, Vector3[] o, int k)
        {
            // stretch [t0, t1] of the curve: de Casteljau twice
            Vector3 ab = Vector3.Lerp(a, b, t1), bc = Vector3.Lerp(b, c, t1), cd = Vector3.Lerp(c, d, t1);
            Vector3 abc = Vector3.Lerp(ab, bc, t1), bcd = Vector3.Lerp(bc, cd, t1);
            Vector3 e = Vector3.Lerp(abc, bcd, t1);            // curve [0,t1]: a, ab, abc, e
            float u = t1 > 1e-6f ? t0 / t1 : 0f;
            Vector3 p1 = Vector3.Lerp(a, ab, u), p2 = Vector3.Lerp(ab, abc, u), p3 = Vector3.Lerp(abc, e, u);
            Vector3 q1 = Vector3.Lerp(p1, p2, u), q2 = Vector3.Lerp(p2, p3, u);
            o[k] = Vector3.Lerp(q1, q2, u); o[k + 1] = q2; o[k + 2] = p3; o[k + 3] = e;
        }

        // prepares (or takes from memory) the stretches of the segment; 0 = not available (the game box is used)
        static int SegmentPieces(ushort id, NetInfo info)
        {
            NetSegment[] sb = NetManager.instance.m_segments.m_buffer;
            Bounds bb = sb[id].m_bounds;
            uint key = sb[id].m_modifiedIndex * 2654435761u ^ (uint)sb[id].m_flags ^ ((uint)sb[id].m_infoIndex << 16);
            // [revision 13] the game box is compared by CENTER and HALF SIZES (the two real fields of Bounds,
            // read without calculations), number by number. Before: bb.min and bb.max (two Vector3 subtractions) and two Unity
            // "==" (two more subtractions and two lengths): eight calls per segment at every frame. The
            // exact comparison is stricter than Unity's (which tolerates 1e-5): at worst the stretches are recomputed
            // one extra time, with the current data.
            if (nPieces[id] != 0 && pieceKeys[id] == key)
            {
                Vector3 bc = bb.center, be = bb.extents;
                Vector3[] lp = pieceLimits; int li = 2 * id;
                if (lp[li].x == bc.x && lp[li].y == bc.y && lp[li].z == bc.z && lp[li + 1].x == be.x && lp[li + 1].y == be.y && lp[li + 1].z == be.z)
                    return nPieces[id] == 255 ? 0 : nPieces[id];
            }
            nPieces[id] = 0;
            // fences with another network (special edges): the game box is kept
            // (65535 = no fence; LeftFenceInfo in that case returns null, not the network itself)
            if (sb[id].m_leftFenceInfoIndex != 65535 || sb[id].m_rightFenceInfoIndex != 65535) { StorePieces(id, key, bb, 255); return 0; }
            Vector3 sl, sr, el, er, dsl, dsr, del, der, a1, a2, b1, b2;
            bool smS, smE;
            sb[id].CalculateCorner(id, true, true, true, out sl, out dsl, out smS);
            sb[id].CalculateCorner(id, true, false, true, out el, out del, out smE);
            sb[id].CalculateCorner(id, true, true, false, out sr, out dsr, out smS);
            sb[id].CalculateCorner(id, true, false, false, out er, out der, out smE);
            NetSegment.CalculateMiddlePoints(sl, dsl, er, der, smS, smE, out a1, out a2);
            NetSegment.CalculateMiddlePoints(sr, dsr, el, del, smS, smE, out b1, out b2);
            // how many stretches: straight -> 1; curve -> 2 or 4 (gap between control polygon and chord of the center line)
            Vector3 m0 = (sl + sr) * 0.5f, m1 = (a1 + b1) * 0.5f, m2 = (a2 + b2) * 0.5f, m3 = (er + el) * 0.5f;
            float polyline = (m1 - m0).magnitude + (m2 - m1).magnitude + (m3 - m2).magnitude, chord = (m3 - m0).magnitude;
            if (float.IsNaN(polyline) || polyline > 5000f) { StorePieces(id, key, bb, 255); return 0; }
            int n = polyline - chord < 0.5f ? 1 : (polyline < 40f ? 2 : MAX_PIECES);
            {
                // the distance between the two edges at every point is a weighted average of these four (same Bezier weights)
                float dm = Mathf.Max(Mathf.Max((sr - sl).magnitude, (b1 - a1).magnitude), Mathf.Max((b2 - a2).magnitude, (el - er).magnitude));
                float kk = info.m_halfWidth > 0.01f ? dm / (2f * info.m_halfWidth) : 8f;
                kPieces[id] = float.IsNaN(kk) ? 8f : Mathf.Clamp(kk, 1f, 8f);
            }
            // the lanes (and their props: traffic lights, street lights) reach the center of the nodes, beyond the corners
            NetNode[] nb = NetManager.instance.m_nodes.m_buffer;
            Vector3 pS = nb[sb[id].m_startNode].m_position, pE = nb[sb[id].m_endNode].m_position;
            Vector3 dS = sb[id].m_startDirection, dE = sb[id].m_endDirection;
            float hw = info.m_halfWidth;
            Vector3 perpStart = new Vector3(-dS.z, 0f, dS.x).normalized * hw, perpEnd = new Vector3(-dE.z, 0f, dE.x).normalized * hw;
            int baseI = id * MAX_PIECES * 6;
            for (int i = 0; i < n; i++)
            {
                float t0 = (float)i / n, t1 = (float)(i + 1) / n;
                SubCurve(sl, a1, a2, er, t0, t1, cp, 0);
                SubCurve(sr, b1, b2, el, t0, t1, cp, 4);
                int nk = 8;
                if (i == 0) { cp[nk++] = pS + perpStart; cp[nk++] = pS - perpStart; }
                if (i == n - 1) { cp[nk++] = pE + perpEnd; cp[nk++] = pE - perpEnd; }
                // axis: from the start center to the end center of the stretch, in plan
                Vector3 c0 = (cp[0] + cp[4]) * 0.5f, c1 = (cp[3] + cp[7]) * 0.5f;
                float ux = c1.x - c0.x, uz = c1.z - c0.z, ul = Mathf.Sqrt(ux * ux + uz * uz);
                if (ul < 0.01f) { ux = cp[4].x - cp[0].x; uz = cp[4].z - cp[0].z; ul = Mathf.Sqrt(ux * ux + uz * uz); float t = ux; ux = -uz; uz = t; }
                if (ul < 0.01f) { StorePieces(id, key, bb, 255); return 0; }
                ux /= ul; uz /= ul;
                float mnU = float.MaxValue, mxU = float.MinValue, mnV = float.MaxValue, mxV = float.MinValue;
                for (int k = 0; k < nk; k++)
                {
                    float pu = cp[k].x * ux + cp[k].z * uz, pv = -cp[k].x * uz + cp[k].z * ux;
                    if (pu < mnU) mnU = pu; if (pu > mxU) mxU = pu; if (pv < mnV) mnV = pv; if (pv > mxV) mxV = pv;
                }
                float cu = (mnU + mxU) * 0.5f, cv = (mnV + mxV) * 0.5f;
                int o = baseI + i * 6;
                pieces[o] = cu * ux - cv * uz;      // center x
                pieces[o + 1] = cu * uz + cv * ux;  // center z
                pieces[o + 2] = ux; pieces[o + 3] = uz;
                pieces[o + 4] = (mxU - mnU) * 0.5f; pieces[o + 5] = (mxV - mnV) * 0.5f;
            }
            StorePieces(id, key, bb, n);
            return n;
        }

        static void StorePieces(ushort id, uint key, Bounds bb, int n)
        {
            pieceKeys[id] = key; pieceLimits[2 * id] = bb.center; pieceLimits[2 * id + 1] = bb.extents;   // [revision 13] center and half sizes
            nPieces[id] = (byte)n;
        }

        // test of the stretches: hidden (1) only if all of them are; 0 as soon as one is visible; 2 = shadow in view
        static int EvaluatePieces(ushort id, int n, float sideMargin, float lengthMargin, float y0, float y1, bool shadow, float terrainHeight)
        {
            int baseI = id * MAX_PIECES * 6;
            int r = 1;
            float cy = (y0 + y1) * 0.5f, ey = (y1 - y0) * 0.5f;
            for (int i = 0; i < n; i++)
            {
                int o = baseI + i * 6;
                float cx = pieces[o], cz = pieces[o + 1], ux = pieces[o + 2], uz = pieces[o + 3];
                float hu = pieces[o + 4] + lengthMargin, hv = pieces[o + 5] + sideMargin;
                float rg = Mathf.Sqrt(hu * hu + hv * hv + ey * ey);
                // [revision 6] cell before the corners. The corners are (cx + su * ux) - sv * uz and (cz + su * uz) + sv * ux
                // with su = +-hu and sv = +-hv: minimum and maximum come from the absolute values of the four products
                float qy0 = y0 < y1 ? y0 : y1, qy1 = y0 < y1 ? y1 : y0;
                if (!float.IsNaN(terrainHeight) && terrainHeight < qy0) qy0 = terrainHeight;
                int ri;
                // cylinder test (axis on the center of the stretch; with an elevated network the shadow falls down to the terrain:
                // the low height is that of the terrain), then the cell
                // [revision 13] the four products of the rectangle (pa..pd) are needed only for the cell test: they are
                // computed after the cylinder, which alone decides most of the stretches (same numbers, same order of tests)
                if (CylinderHides(cx, cy, cz, qy0, qy1, Mathf.Sqrt(hu * hu + hv * hv) * 1.0001f, 0f, rg, shadow)) ri = 1;
                else
                {
                float pa = hu * ux, pb = hv * uz, pc = hu * uz, pd = hv * ux;
                if (pa < 0f) pa = -pa; if (pb < 0f) pb = -pb; if (pc < 0f) pc = -pc; if (pd < 0f) pd = -pd;
                // [revision 29c] containment of the stretch's own box (the cell's shadow base already reaches the terrain)
                if (CellHides(cx - pa - pb, y0 < y1 ? y0 : y1, cz - pc - pd, cx + pa + pb, qy1, cz + pc + pd, cx, cy, cz, rg)) ri = 1;
                else
                {
                    int k = 0;
                    for (int v = 0; v < 8; v++)
                    {
                        float su = (v & 1) != 0 ? hu : -hu, sv = (v & 2) != 0 ? hv : -hv;
                        pts[k++] = cx + su * ux - sv * uz;
                        pts[k++] = (v & 4) != 0 ? y1 : y0;
                        pts[k++] = cz + su * uz + sv * ux;
                    }
                    ri = Evaluate(shadow, cx, cy, cz, rg, terrainHeight);
                }
                }
                if (ri == 0) return 0;
                if (ri == 2) r = 2;
            }
            return r;
        }

        // [revision 13] TERRAIN HEIGHT UNDER THE CENTER OF SEGMENTS AND INTERSECTIONS, WITH MEMORY. With shadows on every
        // segment and every intersection tested (i.e. not in memory: with a moving camera all of them, at every frame)
        // read TerrainManager.SampleRawHeightSmooth: bicubic interpolation over 16 points, about twenty calls.
        // The height at a point changes only if the terrain changes: one entry per segment / intersection number, valid
        // as long as the point (x, z) is identical and heightsVersion has not increased (the same rule as the terrain memories
        // of revision 12), and anyway reread every 256-383 frames. Same number as before, so same result.
        static readonly float[] networkTerrainX = new float[2 * 65536], networkTerrainZ = new float[2 * 65536], networkTerrainHeight = new float[2 * 65536];
        static readonly int[] networkTerrainVer = new int[2 * 65536], networkTerrainFlags = InitNetworkTerrain();
        static int[] InitNetworkTerrain() { int[] a = new int[2 * 65536]; for (int i = 0; i < a.Length; i++) a[i] = int.MinValue / 2; return a; }

        // k = segment number, or 65536 + intersection number
        static float NetworkTerrain(int k, float x, float z)
        {
            int v = Interlocked.CompareExchange(ref heightsVersion, 0, 0);
            int age = currentFrame - networkTerrainFlags[k];
            if (networkTerrainVer[k] == v && networkTerrainX[k] == x && networkTerrainZ[k] == z && age >= 0 && age < 256 + (k & 127)) return networkTerrainHeight[k];
            float q = TerrainManager.instance.SampleRawHeightSmooth(new Vector3(x, 0f, z));
            networkTerrainX[k] = x; networkTerrainZ[k] = z; networkTerrainHeight[k] = q; networkTerrainVer[k] = v; networkTerrainFlags[k] = currentFrame;
            return q;
        }

        static bool TestNetwork(int cat, int kind, ushort id, Bounds b, NetInfo info, int infoIdx)
        {
            bool withProps;
            return TestNetwork(cat, kind, id, b, info, infoIdx, out withProps);
        }

        // does the game draw the network props at this distance? (same calculation used by TestNetwork)
        static bool HasProps(ushort seg, Bounds b, NetInfo info, int infoIdx)
        {
            if ((object)info == null) return true;
            NetworkBounds l = GetLimits(info, infoIdx);
            if (l.top <= 0f && l.rad <= 0f) return false;
            if (l.propDist == float.MaxValue) return true;
            // same box as TestNetwork (with fences): otherwise the two calculations can diverge
            float surfaceTopChild, topChild, radChild;
            b = SegmentBox(seg, b, info, infoIdx, out surfaceTopChild, out topChild, out radChild);
            Vector3 mn = b.min, mx = b.max;
            float ddx = Mathf.Max(0f, Mathf.Max(mn.x - camPosRead.x, camPosRead.x - mx.x));
            float ddz = Mathf.Max(0f, Mathf.Max(mn.z - camPosRead.z, camPosRead.z - mx.z));
            float dp = Mathf.Max(info.m_maxPropDistance, skinsPresent == 1 ? 1000f : 0f) + 20f;
            return ddx * ddx + ddz * ddz < dp * dp;
        }

        static bool TestNetwork(int cat, int kind, ushort id, Bounds b, NetInfo info, int infoIdx, out bool withPropsOut)
        {
            withPropsOut = false;
            if (Prepare() == 0) return false;
            long t0 = BeginTiming();
            int slot = SlotId(kind, id);
            if (IsRecentlyVisible(slot, cat)) { EndTiming(t0, cat); return false; }
            if (IsRememberedHidden(slot, cat)) { EndTiming(t0, cat); return true; }
            bool withInfo = (object)info != null;   // [revision 5] simple comparison (see note in PrefixBuilding)
            NetworkBounds l = withInfo ? GetLimits(info, infoIdx) : new NetworkBounds { top = 20f, rad = 10f, lights = true, propDist = float.MaxValue };
            float surfaceTop;
            // [revision 4] NODES: for a node the game draws only its models (NetNode.RenderInstance: Graphics.DrawMesh
            // and that's it); props, trees, street lights and lane effects are drawn by the SEGMENT (NetLane.RenderInstance), which
            // already has its box with those margins and the prop-by-prop checks. Before, the node also took the height and
            // radius of the props (tens of meters with cables, catenaries, trees) and the margins of lights and effects: a huge
            // box for an asphalt slab, almost never covered and with a very long "possible" shadow.
            bool node = kind == 3 && withInfo;
            float topSeg = l.top, radSeg = l.rad;
            if (node) b = NodeBox(id, b, info, infoIdx, true, out surfaceTop);
            else if (kind == 2 && withInfo) b = SegmentBox(id, b, info, infoIdx, out surfaceTop, out topSeg, out radSeg);
            else b = TrueBox(b, info, infoIdx, out surfaceTop);
            Vector3 mn = b.min, mx = b.max;
            // distance from the camera to the rectangle
            // [revision 13] maximums written by hand (Mathf.Max(a, b) is "a > b ? a : b": same numbers, six fewer calls)
            float ddx = mn.x - camPosRead.x, ddx2 = camPosRead.x - mx.x; if (!(ddx > ddx2)) ddx = ddx2; if (0f > ddx) ddx = 0f;
            float ddz = mn.z - camPosRead.z, ddz2 = camPosRead.z - mx.z; if (!(ddz > ddz2)) ddz = ddz2; if (0f > ddz) ddz = 0f;
            float dp = l.propDist == float.MaxValue || !withInfo ? float.MaxValue : Mathf.Max(info.m_maxPropDistance, skinsPresent == 1 ? 1000f : 0f) + 20f;
            bool withProps = !node && (dp == float.MaxValue || ddx * ddx + ddz * ddz < dp * dp);
            withPropsOut = withProps && (l.top > 0f || l.rad > 0f);
            float top = withProps ? topSeg : 0f, rad = withProps ? radSeg : 0f;
            float marginNow = node ? 0f : ((withProps && l.particles) ? EFFECTS : (night && l.lights ? LIGHT : 0f));
            float o = rad + marginNow;
            // the props stand on the surface: the top is the higher of model and surface + props
            float peak = Mathf.Max(mx.y, surfaceTop + top);
            int np = 0;
            if (kind == 2 && withInfo) { try { np = SegmentPieces(id, info); } catch (Exception) { np = 0; } }
            if (np == 0) PointsAABB(mn.x - o, mn.y - marginNow, mn.z - o, mx.x + o, peak + marginNow, mx.z + o);
            Vector3 c = b.center;
            // shadow: it counts if there are drawn props, if the model is tall, or if the network is elevated (the shadow falls
            // on the terrain below); an at-grade road without props is almost flat and its shadow is not visible
            float terrainHeight = float.NaN;
            bool shadow = withProps || (l.hasMesh && l.meshMax - l.meshMin > 1.5f) || (node && armsMax - armsMin > 1.5f);   // [revision 36] arms too (NodeBox)
            if (shadowsActive || shadowsUnknown)
            {
                try
                {
                    float tq;
                    if (kind == 2 && memoTerrainOk && id == memoInfoIdx) tq = memoTerrain;
                    else
                    {
                        // [revision 13] from the memory per segment / intersection (see NetworkTerrain)
                        if (kind == 2) tq = NetworkTerrain(id, c.x, c.z);
                        else if (kind == 3) tq = NetworkTerrain(65536 + id, c.x, c.z);
                        else tq = TerrainManager.instance.SampleRawHeightSmooth(c);
                        if (kind == 2 && memoOk && id == memoInfoIdx) { memoTerrain = tq; memoTerrainOk = true; }   // same center as the box in memory
                    }
                    if (mn.y > tq + 1.5f) { shadow = true; terrainHeight = tq; }
                }
                // [revision 39] unknown ground: the lowest one the game can have (height 0), so its shadow counts and falls far
                catch (Exception ex) { Loading.LogOnce("ground below a network", ex); shadow = true; terrainHeight = 0f; }
            }
            int r;
            if (np > 0)
            {
                // models wider than the roadway (sidewalks, barriers) + props + lights/effects + 0.3 m
                float side = Side(info, l, kPieces[id]);
                r = EvaluatePieces(id, np, side + o + 0.3f, side + o + 0.3f, mn.y - marginNow, peak + marginNow, shadow, terrainHeight);
            }
            else
            {
                // [revision 6] cylinder test around the rectangle written by PointsAABB above (axis on the center,
                // radius = farthest corner in plan; with an elevated network the low height is that of the terrain)
                float radA = b.extents.magnitude + o + top;
                float hx0 = c.x - (mn.x - o), hx1 = mx.x + o - c.x, hz0 = c.z - (mn.z - o), hz1 = mx.z + o - c.z;
                if (hx1 > hx0) hx0 = hx1; if (hz1 > hz0) hz0 = hz1;
                float qy0 = mn.y - marginNow;
                if (!float.IsNaN(terrainHeight) && terrainHeight < qy0) qy0 = terrainHeight;
                if (CylinderHides(c.x, c.y, c.z, qy0, peak + marginNow, Mathf.Sqrt(hx0 * hx0 + hz0 * hz0) * 1.0001f, 0f, radA, shadow)) r = 1;
                else r = Evaluate(shadow, c.x, c.y, c.z, radA, terrainHeight);
            }
            Remember(slot, r);
            bool so;
            bool hiddenNow = Outcome(cat, r, false, out so);
            EndTiming(t0, cat);
            return hiddenNow;
        }

        public static bool PrefixSegment(RenderManager.CameraInfo cameraInfo, ushort segmentID, int layerMask, out int __state)
        {
            __state = Children << 2 | SaveState(LanesOnlyActive);
            Children = 0;
            if (SmallShadowsActive) { objectShadowTicket = CAT_ROADS + 1; objId = segmentID; objectShadowState = 0; childShadowTicket = 0; }   // [revision 7]
            memoInfoIdx = segmentID; memoOk = false; memoTerrainOk = false;
            try
            {
                NetSegment[] buf = NetManager.instance.m_segments.m_buffer;
                NetInfo ni = buf[segmentID].Info;
                // [revision 4] as for nodes: if neither the network nor its props are in a layer drawn one by one
                // in this square, the game exits immediately without drawing anything: no check to do
                if ((object)ni != null && (layerMask & (ni.m_netLayers | ni.m_propLayers)) == 0) return true;
                // [revision 36] problem icon: a segment skipped because small or covered still gives its icon to the game
                Notification.ProblemStruct problems = buf[segmentID].m_problems;   // read once (the simulation thread can change it)
                bool withIcon = problems.IsNotNone && buf[segmentID].m_flags != NetSegment.Flags.None;
                if (withIcon && (object)ni == null) return true;
                if (IsSmallNetwork(cameraInfo, false, segmentID, buf[segmentID].m_bounds, ni, buf[segmentID].m_infoIndex))
                {
                    if (withIcon) NetworkIcon(cameraInfo, CAT_ROADS, 2, segmentID, buf[segmentID].m_middlePosition, ni, layerMask, problems);
                    return false;
                }
                if (!Active) return true;
                Bounds b0 = buf[segmentID].m_bounds;
                int nidx = buf[segmentID].m_infoIndex;
                bool withProps;
                if (TestNetwork(CAT_ROADS, 2, segmentID, b0, ni, nidx, out withProps))
                {
                    if (withIcon) NetworkIcon(cameraInfo, CAT_ROADS, 2, segmentID, buf[segmentID].m_middlePosition, ni, layerMask, problems);
                    return false;
                }
                // the segment is visible only because of some prop (street light, tree): if the road alone is covered,
                // only props and trees are drawn, each with its own check. HasProps is recomputed here (and not taken from
                // TestNetwork) because when TestNetwork exits immediately for "recently visible" it does not compute it: the road would flicker.
                if (mode != 0 && Settings.RealOcclusion && Settings.OccCategory[CAT_ROADS])
                {
                    long t0 = BeginTiming();
                    int slot = SlotId(4, segmentID);
                    // [revision 3] same memory as the other objects also for the surface: before, with a still
                    // camera, a visible surface was rechecked every 3-18 frames and a covered one (or with only its
                    // shadow in view) at EVERY frame, with a full check and a terrain height reading
                    if (WasSeenRecently(slot)) { EndTiming(t0, CAT_ROADS); return true; }
                    // [revision 31] after the memory and not before it: both answers draw the road whole, and HasProps measures
                    // the segment again (it was done at every frame for every visible road)
                    if (!HasProps(segmentID, b0, ni, nidx)) { EndTiming(t0, CAT_ROADS); return true; }
                    // [revision 6] view changed in this frame: nothing to find (see viewChangedFrame)
                    if (viewChangedFrame != currentFrame && entries[slot].hiddenVersion == viewVersion && entries[slot].key == lastKey)
                    {
                        if (IsLocallyValid(entries[slot].stamp, entries[slot].rect, entries[slot].group))
                        {
                            EndTiming(t0, CAT_ROADS);
                            LanesOnlyActive = true; hiddenSurfaces++;
                            return true;
                        }
                        entries[slot].hiddenVersion = 0;
                    }
                    float surfaceTopSeg, topSeg, radSeg;
                    Bounds b = SegmentBox(segmentID, b0, ni, nidx, out surfaceTopSeg, out topSeg, out radSeg);
                    Vector3 mn = b.min, mx = b.max;
                    float terrainHeight = float.NaN;
                    try
                    {
                        float tq;
                        if (memoTerrainOk && memoOk) tq = memoTerrain;   // already read by TestNetwork for the same center
                        else { Vector3 bc = b.center; tq = NetworkTerrain(segmentID, bc.x, bc.z); }   // [revision 13] with memory
                        if (mn.y > tq + 1.5f) terrainHeight = tq;
                    }
                    catch (Exception ex) { Loading.LogOnce("ground below a road", ex); terrainHeight = 0f; }   // as in TestNetwork
                    int np = 0;
                    try { np = SegmentPieces(segmentID, ni); } catch (Exception) { np = 0; }
                    int r;
                    if (np > 0)
                    {
                        NetworkBounds lr = GetLimits(ni, nidx);
                        float side = Side(ni, lr, kPieces[segmentID]);
                        r = EvaluatePieces(segmentID, np, side + 0.3f, side + 0.3f, mn.y, mx.y, true, terrainHeight);
                    }
                    else
                    {
                        PointsAABB(mn.x, mn.y, mn.z, mx.x, mx.y, mx.z);
                        r = Evaluate(true, b.center.x, b.center.y, b.center.z, b.extents.magnitude, terrainHeight);
                    }
                    // body covered but shadow in view (2): the road is drawn, for the memory it counts as visible
                    Remember(slot, r == 1 ? 1 : 0);
                    EndTiming(t0, CAT_ROADS);
                    if (r == 1) { LanesOnlyActive = true; hiddenSurfaces++; }
                }
            }
            catch (Exception ex) { Loading.LogOnce("roads", ex); }
            finally { memoInfoIdx = 0; memoOk = false; memoTerrainOk = false; }
            return true;
        }

        // ================= terrain and water. The game draws them in tiles (TerrainPatch.RenderSubPatch): same tile
        // for terrain, cliff details and water; near the camera the tile splits into 4 children (recursion).
        // A hidden tile skips its whole branch. Extra caution because an error here would be very visible (sky instead
        // of terrain): only with the exact buffer of this frame, box widened by 2 m on the sides and below and
        // 4 m above (cliff details), water of the two animation frames, shadow that can fall up to 50 m
        // lower. The terrain casts shadows: if the tile is covered but its shadow is not, only the shadow is drawn.
        public static bool PrefixTerrain(TerrainPatch __instance, int level, int x, int z, Vector3 position, float patchSize, out int __state)
        {
            __state = SaveState(ShadowOnlyActive);
            if (!Active || !Settings.Enabled) return true;
            try
            {
                if (Prepare() != 1) return true;
                TerrainManager.CellBounds cb = TerrainManager.instance.GetBounds(x, z, level + 1);
                float mnY = cb.m_minHeight * 0.015625f, mxY = cb.m_maxHeight * 0.015625f;
                TerrainPatch.WaterHeightFrame[] wh = __instance.m_waterHeight;
                if (wh != null)
                    for (int i = 0; i < wh.Length; i++) { mnY = Mathf.Min(mnY, wh[i].m_waterMinY); mxY = Mathf.Max(mxY, wh[i].m_waterMaxY); }
                long t0 = BeginTiming();
                float h = patchSize * 0.5f + 2f;
                float y0 = mnY - 2f, y1 = mxY + 4f;
                PointsAABB(position.x - h, y0, position.z - h, position.x + h, y1, position.z + h);
                int r = Evaluate(true, position.x, (y0 + y1) * 0.5f, position.z, Mathf.Sqrt(2f * h * h + 0.25f * (y1 - y0) * (y1 - y0)), y0 - 50f);
                bool so;
                bool skip = Outcome(CAT_TERRAIN, r, true, out so);
                EndTiming(t0, CAT_TERRAIN);
                if (skip) return false;
                // a visible child inside a "shadow only" parent goes back to being drawn normally
                ShadowOnlyActive = so;
            }
            catch (Exception ex) { Loading.LogOnce("terrain tiles", ex); }
            return true;
        }

        // terrain tiles and distant blocks
        public static void FinalizerShadowOnly(int __state) { if (__state != 0) ShadowOnlyActive = (__state & 2) != 0; }

        // ================= distant blocks. Beyond the distance of single objects the game merges the LOD models of all the
        // objects of a 384 m square (RenderGroup, one per type: buildings, trees, props, networks...) and, farther away, of
        // 5 x 5 squares (MegaRenderGroup, about 2 km). The whole block is hidden only if it is entirely covered. Caution as
        // for the terrain: only exact buffer, box widened by 2 m; if the block is covered but its shadow is not, shadow only.
        static bool[] solidLayers;

        static void PrepareLayers()
        {
            bool[] ok = new bool[32];
            System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            Action<object, string> field = (o, n) =>
            {
                try { System.Reflection.FieldInfo fi = o.GetType().GetField(n, bf); if (fi != null) { int l = (int)fi.GetValue(o); if (l >= 0 && l < 32) ok[l] = true; } }
                catch (Exception) { }
            };
            field(BuildingManager.instance, "m_buildingLayer");
            field(NetManager.instance, "m_roadLayer");
            field(NetManager.instance, "m_netBuildingLayer");
            field(PropManager.instance, "m_propLayer");
            field(TreeManager.instance, "m_treeLayer");
            // layers chosen by the single models (buildings, networks, props, trees)
            try
            {
                for (uint i = 0; i < PrefabCollection<BuildingInfo>.LoadedCount(); i++) { BuildingInfo x = PrefabCollection<BuildingInfo>.GetLoaded(i); if (x != null && x.m_prefabDataLayer >= 0 && x.m_prefabDataLayer < 32) ok[x.m_prefabDataLayer] = true; }
                for (uint i = 0; i < PrefabCollection<NetInfo>.LoadedCount(); i++) { NetInfo x = PrefabCollection<NetInfo>.GetLoaded(i); if (x != null && x.m_prefabDataLayer >= 0 && x.m_prefabDataLayer < 32) ok[x.m_prefabDataLayer] = true; }
                for (uint i = 0; i < PrefabCollection<PropInfo>.LoadedCount(); i++) { PropInfo x = PrefabCollection<PropInfo>.GetLoaded(i); if (x != null && x.m_prefabDataLayer >= 0 && x.m_prefabDataLayer < 32) ok[x.m_prefabDataLayer] = true; }
                for (uint i = 0; i < PrefabCollection<TreeInfo>.LoadedCount(); i++) { TreeInfo x = PrefabCollection<TreeInfo>.GetLoaded(i); if (x != null && x.m_prefabDataLayer >= 0 && x.m_prefabDataLayer < 32) ok[x.m_prefabDataLayer] = true; }
            }
            catch (Exception ex) { Loading.LogOnce("layers", ex); }
            // covered problem icons are hidden (like objects); never arrows and lights
            try { int l = NotificationManager.instance.m_notificationLayer; if (l >= 0 && l < 32) ok[l] = true; } catch (Exception) { }
            try
            {
                int arrows = NetManager.instance.m_arrowLayer, lights = RenderManager.instance.lightSystem.m_lightLayer;
                if (arrows >= 0 && arrows < 32) ok[arrows] = false;
                if (lights >= 0 && lights < 32) ok[lights] = false;
            }
            // [revision 39] not known which layers they are: no distant block is hidden
            catch (Exception ex) { Loading.LogOnce("layers of arrows and lights", ex); ok = new bool[32]; }
            solidLayers = ok;
        }

        static bool TestBlock(Vector3 mn, Vector3 mx, bool shadows, int layerIndex)
        {
            if (Prepare() != 1) return false;
            if (solidLayers == null) PrepareLayers();
            if (layerIndex < 0 || layerIndex >= 32 || !solidLayers[layerIndex]) return false;
            Vector3 sz = mx - mn;
            if (sz.x < 0f || sz.y < 0f || sz.z < 0f || sz.x > 20000f || sz.z > 20000f || sz.y > 5000f) return false;   // invalid bounds
            long t0 = BeginTiming();
            PointsAABB(mn.x - 2f, mn.y - 2f, mn.z - 2f, mx.x + 2f, mx.y + 2f, mx.z + 2f);
            Vector3 c = (mn + mx) * 0.5f;
            int r = Evaluate(shadows, c.x, c.y, c.z, sz.magnitude * 0.5f + 4f);
            bool so;
            bool skip = Outcome(CAT_BLOCKS, r, shadows, out so);
            EndTiming(t0, CAT_BLOCKS);
            if (skip) return true;
            ShadowOnlyActive = so;
            return false;
        }

        // ================= WHOLE AREAS. The game divides the map into 45 x 45 squares of 384 m (RenderGroup). For every
        // square in view, RenderGroup.Render says whether it must be drawn; only then are the buildings, roads, intersections, props and trees
        // of the square passed one by one (EndRenderingImpl of the respective managers). If all the content of the
        // square, shadows included, is covered, the answer is "do not draw": the game skips the whole square, without
        // examining (nor us checking) thousands of objects. The content rectangle is computed from the real objects
        // (same boxes as the single checks, with the wider margins: lights and effects always, props at the maximum scale
        // x1.5) and stays in memory until the game signals a change in the square (RenderManager.UpdateGroup) or the
        // terrain changes below it. It applies only if no other mod changes the way the managers draw the squares.
        const int AREA_GRID = 45;
        static float[] areaBounds = new float[AREA_GRID * AREA_GRID * 6];
        static int[] areaBoxCount = new int[AREA_GRID * AREA_GRID];
        static int[] areaVersion = new int[AREA_GRID * AREA_GRID];        // changes at every signaled change
        static int[] areaVersionComputed = new int[AREA_GRID * AREA_GRID];    // version for which the rectangle was computed (-1 = never)
        static bool areasStarted;
        public static string AreasState = "";
        public static bool AreasAllowed;   // [revision 39] off until Patch.CheckAreas has proved that no other mod changes the squares
        static int areaBudgetFrame = -1;
        static long areaTicksFrame;

        // new city loaded: no rectangle is valid anymore
        public static void ClearAreas()
        {
            areasStarted = false; cellsStarted = false;
            treeFactor = 1.25f; propFactor = 1.5f;
            networkMaskReady = false; sectionsStarted = false;
        }

        static void BeginAreas()
        {
            if (areasStarted) return;
            for (int i = 0; i < AREA_GRID * AREA_GRID; i++) areaVersionComputed[i] = -1;
            areasStarted = true;
        }

        // RenderManager.UpdateGroup(x, z, layer): the game signals that the content of the square has changed
        public static void PrefixNotifications() { NotificationsOnly = true; }
        // finalizer: always runs, even if the game method fails (otherwise the signal would stay on)
        public static void FinalizerNotifications() { NotificationsOnly = false; }

        public static void PostfixUpdateGroup(int x, int z)
        {
            if (NotificationsOnly) return;   // only the problem icons change: shapes and occluders stay the same
            if (x >= 0 && x < AREA_GRID && z >= 0 && z < AREA_GRID) { Interlocked.Increment(ref areaVersion[z * AREA_GRID + x]); MarkGroupChanged(z * AREA_GRID + x); }
        }

        static void AreasModified(float x0, float z0, float x1, float z1)
        {
            int gx0 = Mathf.Clamp((int)((x0 + 8640f) / 384f) - 1, 0, AREA_GRID - 1), gx1 = Mathf.Clamp((int)((x1 + 8640f) / 384f) + 1, 0, AREA_GRID - 1);
            int gz0 = Mathf.Clamp((int)((z0 + 8640f) / 384f) - 1, 0, AREA_GRID - 1), gz1 = Mathf.Clamp((int)((z1 + 8640f) / 384f) + 1, 0, AREA_GRID - 1);
            for (int z = gz0; z <= gz1; z++) for (int x = gx0; x <= gx1; x++) { Interlocked.Increment(ref areaVersion[z * AREA_GRID + x]); MarkGroupChanged(z * AREA_GRID + x); }
        }

        static float areaMinX, areaMinY, areaMinZ, areaMaxX, areaMaxY, areaMaxZ;
        static void AreaUnionPoint(float x0, float y0, float z0, float x1, float y1, float z1)
        {
            if (float.IsNaN(x0 + y0 + z0 + x1 + y1 + z1) || float.IsInfinity(x0 + y0 + z0 + x1 + y1 + z1)) { areaMinX = float.NaN; return; }
            if (x0 < areaMinX) areaMinX = x0; if (y0 < areaMinY) areaMinY = y0; if (z0 < areaMinZ) areaMinZ = z0;
            if (x1 > areaMaxX) areaMaxX = x1; if (y1 > areaMaxY) areaMaxY = y1; if (z1 > areaMaxZ) areaMaxZ = z1;
        }

        // oriented box (angle in radians around the vertical) -> aligned rectangle
        static void AreaUnionObb(Vector3 pos, float ang, Vector3 mn, Vector3 mx, float m)
        {
            // same corners as the single checks (PointsOBB)
            float ca = Mathf.Cos(ang), sa = Mathf.Sin(ang);
            for (int v = 0; v < 4; v++)
            {
                float lx = (v & 1) != 0 ? mx.x + m : mn.x - m;
                float lz = (v & 2) != 0 ? mx.z + m : mn.z - m;
                float wx = pos.x + lx * ca - lz * sa, wz = pos.z + lx * sa + lz * ca;
                AreaUnionPoint(wx, pos.y + mn.y - m, wz, wx, pos.y + mx.y + m, wz);
            }
        }

        // scale: some mods enlarge trees and props beyond the model's maximum scale. The highest ratio
        // seen is recorded (scale used by the game / maximum scale of the model); if it exceeds the one used for the rectangles, they are
        // all recomputed
        // [revision 4] trees: it starts from 1.25 (maximum scale of the model + 25%) and not from 1.5: without mods that enlarge
        // trees the game never exceeds the maximum scale, and that extra 50% (10 m on a 20 m tree) made
        // the area rectangles stick out above the roofs. At the first enlarged tree seen the factor rises by itself (ScaleSeen).
        static float treeFactor = 1.25f, propFactor = 1.5f;
        public static void ScaleSeen(bool tree, float scale, float maxScale)
        {
            float rr = scale / (maxScale > 0.01f ? maxScale : 1f) * 1.2f;
            if (tree ? rr <= treeFactor : rr <= propFactor) return;
            if (float.IsNaN(rr) || rr > 50f) return;
            // 5% more: without it, every tree just slightly larger than the previous one would make all the rectangles be recomputed
            if (tree) treeFactor = rr * 1.05f; else propFactor = rr * 1.05f;
            for (int i = 0; i < AREA_GRID * AREA_GRID; i++) Interlocked.Increment(ref areaVersion[i]);
        }

        // content rectangle of the 64 m cells [x0, x0+nc) x [z0, z0+nc) (game grid 270), plus the list
        // of the large buildings of square g2 (-1 = no). Result in areaMinX..areaMaxZ; false if something cannot be read.
        static bool ComputeContents(int x0, int z0, int nc, int g2, out int n)
        {
            areaMinX = areaMinY = areaMinZ = float.MaxValue; areaMaxX = areaMaxY = areaMaxZ = float.MinValue;
            n = 0;
            // buildings (64 m grid: 6 x 6 cells per square, plus the list of the large ones of the square)
            BuildingManager bm = BuildingManager.instance;
            Building[] eb = bm.m_buildings.m_buffer;
            for (int pass = 0; pass < (g2 >= 0 ? 2 : 1); pass++)
                for (int cz = z0; cz < z0 + nc; cz++)
                    for (int cx = x0; cx < x0 + nc; cx++)
                    {
                        if (pass == 1 && (cz != z0 || cx != x0)) continue;
                        ushort id = pass == 0 ? bm.m_buildingGrid[cz * 270 + cx] : bm.m_buildingGrid2[g2];
                        int guard = 0;
                        while (id != 0)
                        {
                            if (eb[id].m_flags != Building.Flags.None)
                            {
                                BuildingInfo info = eb[id].Info;
                                if (info == null || info.m_generatedInfo == null) { areaMinX = float.NaN; return false; }
                                BuildingBounds l = GetLimits(info, eb[id].m_infoIndex);
                                float marginNow = l.particles ? EFFECTS : (l.lights && areasNight ? LIGHT : 0f);
                                // [revision 36] on fire: flames and smoke; start and end of a fire refresh the square (UpdateGroup)
                                if (eb[id].m_fireIntensity != 0) marginNow = EFFECTS;
                                if ((eb[id].m_flags & (Building.Flags.Completed | Building.Flags.Collapsed)) == 0) AreaUnionConstructionSite(id, ref eb[id], info, l, marginNow);
                                Vector3 mn = l.mn; mn.y = Mathf.Min(mn.y, -eb[id].m_baseHeight - 1f);
                                Vector3 pos = DrawnPosition(ref eb[id], info);   // [revision 36]
                                AreaUnionObb(pos, eb[id].m_angle, mn, l.mx, marginNow + 1f);
                                if (l.hasProps) AreaUnionObb(pos, eb[id].m_angle, l.pmn, l.pmx, marginNow + 1f);
                                n++;
                            }
                            id = pass == 0 ? eb[id].m_nextGridBuilding : eb[id].m_nextGridBuilding2;
                            if (++guard > 49152) { areaMinX = float.NaN; return false; }
                        }
                    }
            // roads and intersections (64 m grids)
            NetManager nm = NetManager.instance;
            NetSegment[] sb = nm.m_segments.m_buffer;
            NetNode[] nb = nm.m_nodes.m_buffer;
            for (int cz = z0; cz < z0 + nc; cz++)
                for (int cx = x0; cx < x0 + nc; cx++)
                {
                    ushort id = nm.m_segmentGrid[cz * 270 + cx];
                    int guard = 0;
                    while (id != 0)
                    {
                        if (sb[id].m_flags != NetSegment.Flags.None) { AreaUnionNetwork(sb[id].m_bounds, sb[id].Info, sb[id].m_infoIndex, -1, id); n++; }
                        id = sb[id].m_nextGridSegment;
                        if (++guard > 65536) { areaMinX = float.NaN; return false; }
                    }
                    id = nm.m_nodeGrid[cz * 270 + cx];
                    guard = 0;
                    while (id != 0)
                    {
                        if (nb[id].m_flags != NetNode.Flags.None) { AreaUnionNetwork(nb[id].m_bounds, nb[id].Info, nb[id].m_infoIndex, id, 0); n++; }
                        id = nb[id].m_nextGridNode;
                        if (++guard > 65536) { areaMinX = float.NaN; return false; }
                    }
                }
            // props (64 m grid)
            PropManager pm = PropManager.instance;
            PropInstance[] pb = pm.m_props.m_buffer;
            for (int cz = z0; cz < z0 + nc; cz++)
                for (int cx = x0; cx < x0 + nc; cx++)
                {
                    ushort id = pm.m_propGrid[cz * 270 + cx];
                    int guard = 0;
                    while (id != 0)
                    {
                        if (pb[id].m_flags != 0)
                        {
                            PropInfo pi = pb[id].Info;
                            float top = 0f, rad = 0f; bool lu = false, pa = false;
                            if (pi == null) { areaMinX = float.NaN; return false; }
                            PropSize(pi, ref top, ref rad, ref lu, ref pa);
                            if (pi.m_variations != null)
                                foreach (PropInfo.Variation v in pi.m_variations) PropSize(v.m_finalProp != null ? v.m_finalProp : v.m_prop, ref top, ref rad, ref lu, ref pa);
                            if (pi.m_hasEffects) { bool l2 = false, p2 = false; Effects(pi, ref l2, ref p2); lu |= l2; pa |= p2; }
                            float marginNow = pa ? EFFECTS : (lu && areasNight ? LIGHT : 0f);
                            Vector3 p = pb[id].Position;
                            float r = rad * propFactor + 1f + marginNow, a = top * propFactor + 1f + marginNow;
                            AreaUnionPoint(p.x - r, p.y - 2f - marginNow, p.z - r, p.x + r, p.y + a, p.z + r);
                            n++;
                        }
                        id = pb[id].m_nextGridProp;
                        if (++guard > 65536) { areaMinX = float.NaN; return false; }
                    }
                }
            // trees (32 m grid: 12 x 12 cells per square)
            TreeManager tm = TreeManager.instance;
            TreeInstance[] tb = tm.m_trees.m_buffer;
            for (int cz = z0 * 2; cz < (z0 + nc) * 2; cz++)
                for (int cx = x0 * 2; cx < (x0 + nc) * 2; cx++)
                {
                    uint id = tm.m_treeGrid[cz * 540 + cx];
                    int guard = 0;
                    while (id != 0)
                    {
                        if (id >= tb.Length) { areaMinX = float.NaN; return false; }
                        if (tb[id].m_flags != 0)
                        {
                            TreeInfo ti = tb[id].Info;
                            if (ti == null || ti.m_generatedInfo == null) { areaMinX = float.NaN; return false; }
                            float sc = Mathf.Max(1f, ti.m_maxScale) * treeFactor;
                            Vector3 sz = ti.m_generatedInfo.m_size * sc;
                            Vector3 p = tb[id].Position;
                            float r = Mathf.Max(sz.x, sz.z) * 0.5f + 1f;
                            AreaUnionPoint(p.x - r, p.y - 2f, p.z - r, p.x + r, p.y + sz.y + 1f, p.z + r);
                            n++;
                        }
                        id = tb[id].m_nextGridTree;
                        if (++guard > 4000000) { areaMinX = float.NaN; return false; }
                    }
                }
            return !float.IsNaN(areaMinX);
        }

        // farthest corner of a box from its anchor point, in plan
        static float FootprintRadius(Vector3 mn, Vector3 mx)
        {
            float x = Mathf.Max(Mathf.Abs(mn.x), Mathf.Abs(mx.x)), z = Mathf.Max(Mathf.Abs(mn.z), Mathf.Abs(mx.z));
            return Mathf.Sqrt(x * x + z * z);
        }

        // [revision 36] building under construction or levelling up: the game also draws the scaffold (up to 1.1 times the height
        // + 3 m) and, when levelling up, the new model, possibly turned by 90 degrees on corner lots. Generous upright box
        static void AreaUnionConstructionSite(ushort id, ref Building b, BuildingInfo info, BuildingBounds l, float marginNow)
        {
            float top = Mathf.Max(info.m_size.y, l.mx.y), side = FootprintRadius(l.mn, l.mx);
            float maxOffset = Mathf.Max(Mathf.Abs(LotOffset(info, b.Length)), Mathf.Abs(LotOffset(info, b.Width)));   // models not on the center of the lot
            if ((b.m_flags & Building.Flags.Upgrading) != 0)
            {
                BuildingInfo newInfo = info.m_buildingAI.GetUpgradeInfo(id, ref b);
                if ((object)newInfo != null && (object)newInfo.m_generatedInfo != null)
                {
                    BuildingBounds q = GetLimits(newInfo, newInfo.m_prefabDataIndex);
                    top = Mathf.Max(top, Mathf.Max(newInfo.m_size.y, q.mx.y));
                    side = Mathf.Max(side, FootprintRadius(q.mn, q.mx));
                    if (q.hasProps) { top = Mathf.Max(top, q.pmx.y); side = Mathf.Max(side, FootprintRadius(q.pmn, q.pmx)); }
                    maxOffset = Mathf.Max(maxOffset, Mathf.Max(Mathf.Abs(LotOffset(newInfo, b.Length)), Mathf.Abs(LotOffset(newInfo, b.Width))));
                    if (q.particles) marginNow = EFFECTS; else if (q.lights && areasNight) marginNow = Mathf.Max(marginNow, LIGHT);
                }
            }
            // the scaffold is as wide as the two models together: its corner can be 1.42 times as far as theirs
            side = side * 1.42f + 2f * maxOffset + 2f + marginNow;
            Vector3 p = b.m_position;
            AreaUnionPoint(p.x - side, p.y - b.m_baseHeight - 2f - marginNow, p.z - side, p.x + side, p.y + top * 1.1f + 4f + marginNow, p.z + side);
        }

        static bool ComputeArea(int gx, int gz)
        {
            int g = gz * AREA_GRID + gx;
            int ver = Thread.VolatileRead(ref areaVersion[g]);
            int n;
            if (!ComputeContents(gx * 6, gz * 6, 6, g, out n)) return false;
            int k = g * 6;
            if (n > 0)
            {
                // [revision 11b] as for the 64 m cells: the shadow of the content (raised props, elevated roads,
                // buildings above a depression) falls down to the terrain, which can lie below the lowest object of the
                // square: the bottom goes down to the lowest terrain (grid of 7 x 7 points, one every 64 m)
                try
                {
                    TerrainManager tm = TerrainManager.instance;
                    float bx = (gx * 6 - 135) * 64f, bz = (gz * 6 - 135) * 64f, tmin = float.MaxValue;
                    for (int j = 0; j <= 6; j++)
                        for (int i = 0; i <= 6; i++)
                        {
                            float t = tm.SampleRawHeightSmooth(new Vector3(bx + i * 64f, 0f, bz + j * 64f));
                            if (t < tmin) tmin = t;
                        }
                    if (tmin - 2f < areaMinY) areaMinY = tmin - 2f;
                }
                catch (Exception ex) { Loading.LogOnce("ground below an area", ex); if (-2f < areaMinY) areaMinY = -2f; }   // as for the cells
            }
            if (n == 0) { areaBounds[k] = float.NaN; }
            else { areaBounds[k] = areaMinX; areaBounds[k + 1] = areaMinY; areaBounds[k + 2] = areaMinZ; areaBounds[k + 3] = areaMaxX; areaBounds[k + 4] = areaMaxY; areaBounds[k + 5] = areaMaxZ; }
            areaBoxCount[g] = n;
            areaVersionComputed[g] = ver;   // if a change arrived in the meantime, ver is already old: it is recomputed next time
            return true;
        }

        // nodeId >= 0: it is a node (only its models: see TestNetwork); otherwise a segment with the props of its lanes
        static void AreaUnionNetwork(Bounds b0, NetInfo info, int idx, int nodeId, ushort segmentId)
        {
            NetworkBounds l = info != null ? GetLimits(info, idx) : new NetworkBounds { top = 20f, rad = 10f, lights = true, particles = true };
            float surfaceTop;
            if (nodeId >= 0 && info != null)
            {
                Bounds bn = NodeBox((ushort)nodeId, b0, info, idx, false, out surfaceTop);
                AreaUnionPoint(bn.min.x - 1f, bn.min.y - 1f, bn.min.z - 1f, bn.max.x + 1f, bn.max.y + 1f, bn.max.z + 1f);
                return;
            }
            float topSeg, radSeg;
            Bounds b = SegmentBox(segmentId, b0, info, idx, out surfaceTop, out topSeg, out radSeg);
            float marginNow = l.particles ? EFFECTS : (l.lights && areasNight ? LIGHT : 0f);
            float o = radSeg + marginNow + 1f;
            float peak = Mathf.Max(b.max.y, surfaceTop + topSeg) + marginNow + 1f;
            AreaUnionPoint(b.min.x - o, b.min.y - marginNow - 1f, b.min.z - o, b.max.x + o, peak, b.max.z + o);
        }

        // [revision 4] the rectangles of whole areas and cells ALWAYS included the range of the lights (30 m around and
        // above every street light, every building and every prop with a light), even by day, when the lights are off and the
        // single-object checks do not use that margin. By day a 384 m square came out 60 m wider and
        // 30 m taller than its content and at street level it stuck out above the roofs: it was almost never hidden.
        // Now the range of the lights enters only at night; at the day/night change the rectangles are recomputed (a little per
        // frame, as after a change). Effects that are not lights (smoke, fountains) always stay.
        static bool areasNight;
        static void UpdateAreasNight()
        {
            if (night == areasNight) return;
            areasNight = night;
            for (int i = 0; i < AREA_GRID * AREA_GRID; i++) Interlocked.Increment(ref areaVersion[i]);
        }

        // ---- DISTANT networks too small. Beyond the distance of single objects the game does not draw roads and railways one
        // by one (so the network size culling does not see them): it merges them into one model per 384 m
        // square and per layer. The layer of a square is removed when the LARGEST network it contains (cross-section:
        // width, height of the models, poles and street lights) is below the network threshold. Only layers used solely by
        // networks (not by buildings, props or trees). Lights and effects of networks are props: they are in other layers.
        public static int FarNetworksRemoved, FarNetworksEvaluated;
        static uint networkMask;
        static bool networkMaskReady, sectionsStarted;
        static float[] groupSection = new float[AREA_GRID * AREA_GRID * 32];
        static int[] sectionVer = new int[AREA_GRID * AREA_GRID];
        static uint[] groupLights = new uint[AREA_GRID * AREA_GRID], groupEffects = new uint[AREA_GRID * AREA_GRID], farSmall = new uint[AREA_GRID * AREA_GRID];
        static int networkBudgetFrame = -1;
        static long networkTicksFrame;

        static void PrepareNetworkMask()
        {
            uint networkLayers = 0, otherLayers = 0;
            for (uint i = 0; i < PrefabCollection<NetInfo>.LoadedCount(); i++)
            {
                NetInfo ni = PrefabCollection<NetInfo>.GetLoaded(i);
                if (ni == null) continue;
                networkLayers |= (uint)ni.m_netLayers;
                otherLayers |= (uint)ni.m_propLayers;
            }
            for (uint i = 0; i < PrefabCollection<BuildingInfo>.LoadedCount(); i++)
            {
                BuildingInfo bi = PrefabCollection<BuildingInfo>.GetLoaded(i);
                if (bi == null) continue;
                if (bi.m_prefabDataLayer >= 0 && bi.m_prefabDataLayer < 32) otherLayers |= 1u << bi.m_prefabDataLayer;
                otherLayers |= (uint)bi.m_treeLayers;
            }
            for (uint i = 0; i < PrefabCollection<PropInfo>.LoadedCount(); i++)
            {
                PropInfo pi = PrefabCollection<PropInfo>.GetLoaded(i);
                if (pi == null) continue;
                if (pi.m_prefabDataLayer >= 0 && pi.m_prefabDataLayer < 32) otherLayers |= 1u << pi.m_prefabDataLayer;
                if (pi.m_effectLayer >= 0 && pi.m_effectLayer < 32) otherLayers |= 1u << pi.m_effectLayer;
            }
            for (uint i = 0; i < PrefabCollection<TreeInfo>.LoadedCount(); i++)
            {
                TreeInfo ti = PrefabCollection<TreeInfo>.GetLoaded(i);
                if (ti != null && ti.m_prefabDataLayer >= 0 && ti.m_prefabDataLayer < 32) otherLayers |= 1u << ti.m_prefabDataLayer;
            }
            networkMask = networkLayers & ~otherLayers;
            networkMaskReady = true;
        }

        static void NetworkSection(NetInfo info, int idx, int g)
        {
            if (info == null) return;
            uint lm = (uint)info.m_netLayers & networkMask;
            if (lm == 0) return;
            // in the merged model of the network there are only its models: lane props, trees, lights and effects are
            // in the prop and tree layers of the square (excluded from the mask), so they do not count here
            float section = TrueSection(info, GetLimits(info, idx));
            for (int k = 0; k < 32; k++)
                if ((lm & (1u << k)) != 0 && section > groupSection[g * 32 + k]) groupSection[g * 32 + k] = section;
        }

        static bool ComputeSections(int gx, int gz, int g)
        {
            for (int k = 0; k < 32; k++) groupSection[g * 32 + k] = 0f;
            groupLights[g] = 0; groupEffects[g] = 0;
            NetManager nm = NetManager.instance;
            NetSegment[] sb = nm.m_segments.m_buffer;
            NetNode[] nb = nm.m_nodes.m_buffer;
            for (int cz = gz * 6; cz < gz * 6 + 6; cz++)
                for (int cx = gx * 6; cx < gx * 6 + 6; cx++)
                {
                    ushort id = nm.m_segmentGrid[cz * 270 + cx];
                    int guard = 0;
                    while (id != 0)
                    {
                        if (sb[id].m_flags != NetSegment.Flags.None) NetworkSection(sb[id].Info, sb[id].m_infoIndex, g);
                        id = sb[id].m_nextGridSegment;
                        if (++guard > 65536) return false;
                    }
                    id = nm.m_nodeGrid[cz * 270 + cx];
                    guard = 0;
                    while (id != 0)
                    {
                        if (nb[id].m_flags != NetNode.Flags.None) NetworkSection(nb[id].Info, nb[id].m_infoIndex, g);
                        id = nb[id].m_nextGridNode;
                        if (++guard > 65536) return false;
                    }
                }
            return true;
        }

        static void FarNetworks(RenderGroup gr)
        {
            float threshold = Settings.NetworkThreshold;
            if (threshold <= 0f || !Settings.Enabled || Cull.Suspended) return;
            if (!networkMaskReady) PrepareNetworkMask();
            uint merged = (uint)(gr.m_layersRendered & ~gr.m_instanceMask) & networkMask;
            if (merged == 0) return;
            int gx = gr.m_x, gz = gr.m_z;
            if (gx < 0 || gx >= AREA_GRID || gz < 0 || gz >= AREA_GRID) return;
            int g = gz * AREA_GRID + gx;
            if (!sectionsStarted) { for (int i = 0; i < AREA_GRID * AREA_GRID; i++) sectionVer[i] = int.MinValue; sectionsStarted = true; }
            int ver = Thread.VolatileRead(ref areaVersion[g]);
            if (sectionVer[g] != ver)
            {
                // recalculation: at most ~1 ms per frame, the rest in the next ones (meanwhile the square is drawn)
                int f = Time.frameCount;
                if (networkBudgetFrame != f) { networkBudgetFrame = f; networkTicksFrame = 0; }
                if (networkTicksFrame > Stopwatch.Frequency / 1000) return;
                long tc = Stopwatch.GetTimestamp();
                bool ok;
                try { ok = ComputeSections(gx, gz, g); } catch (Exception ex) { Loading.LogOnce("distant roads of an area", ex); ok = false; }
                networkTicksFrame += Stopwatch.GetTimestamp() - tc;
                if (!ok) { for (int k = 0; k < 32; k++) groupSection[g * 32 + k] = float.MaxValue; }
                sectionVer[g] = ver;
            }
            RenderManager.CameraInfo ci = RenderManager.instance.CurrentCameraInfo;
            if (ci == null) return;
            Cull.Prepare(ci);
            bool night = SimulationManager.instance.m_isNightTime;
            for (RenderGroup.MeshLayer ly = gr.m_layers; ly != null; ly = ly.m_nextLayer)
            {
                int k = ly.m_layer;
                if (k < 0 || k >= 32 || (merged & (1u << k)) == 0) continue;
                float section = groupSection[g * 32 + k];
                if (section <= 0f) continue;   // the layer is there but the networks of the square are not found: it is drawn
                if ((groupEffects[g] & (1u << k)) != 0) continue;
                if (night && (groupLights[g] & (1u << k)) != 0) continue;
                Vector3 layerSize = ly.m_bounds.size;
                if ((layerSize.x <= 0f && layerSize.z <= 0f) || float.IsNaN(layerSize.x + layerSize.y + layerSize.z)) continue;   // bounds not yet computed
                FarNetworksEvaluated++;
                float d2 = Cull.SqrDistance(ly.m_bounds, Cull.camPos);
                if (d2 < 1f) continue;
                float f = (farSmall[g] & (1u << k)) != 0 && Settings.Hysteresis ? 1.25f : 1f;
                bool tooSmall = section / Mathf.Sqrt(d2) * Cull.focal < threshold * f;
                if (tooSmall) { farSmall[g] |= 1u << k; gr.m_layersRendered &= ~(1 << k); FarNetworksRemoved++; }
                else farSmall[g] &= ~(1u << k);
            }
        }

        public static void PostfixRenderGroup(RenderGroup __instance, ref bool __result)
        {
            if (__result && __instance != null)
            {
                try { FarNetworks(__instance); } catch (Exception ex) { Loading.LogOnce("distant roads", ex); }
            }
            if (!__result || !Active || !Settings.Enabled || !AreasAllowed || __instance == null) return;
            try
            {
                if (Prepare() == 0) return;
                BeginAreas();
                int gx = __instance.m_x, gz = __instance.m_z;
                if (gx < 0 || gx >= AREA_GRID || gz < 0 || gz >= AREA_GRID) return;
                int g = gz * AREA_GRID + gx;
                int areaVersionNow = Thread.VolatileRead(ref areaVersion[g]);
                if (areaVersionComputed[g] != areaVersionNow)
                {
                    // recalculation: at most ~2 ms per frame, the rest in the next one
                    int f = RenderFrame();
                    if (areaBudgetFrame != f) { areaBudgetFrame = f; areaTicksFrame = 0; }
                    if (areaTicksFrame > Stopwatch.Frequency / 500) return;
                    long tc = Stopwatch.GetTimestamp();
                    bool ok = false;
                    try { ok = ComputeArea(gx, gz); } catch (Exception ex) { Loading.LogOnce("content of an area", ex); ok = false; }
                    areaTicksFrame += Stopwatch.GetTimestamp() - tc;
                    if (!ok)
                    {
                        // unreadable content: the square is never skipped, and it is not retried at every frame (only
                        // when the game signals a change in the square)
                        areaBounds[g * 6] = float.NaN; areaBoxCount[g] = 0; areaVersionComputed[g] = areaVersionNow;
                        return;
                    }
                }
                int k = g * 6;
                if (float.IsNaN(areaBounds[k])) return;   // no objects: nothing to gain
                float x0 = areaBounds[k], y0 = areaBounds[k + 1], z0 = areaBounds[k + 2], x1 = areaBounds[k + 3], y1 = areaBounds[k + 4], z1 = areaBounds[k + 5];
                // merged models of the square (from far away): they are inside too
                for (RenderGroup.MeshLayer ly = __instance.m_layers; ly != null; ly = ly.m_nextLayer)
                {
                    if ((__instance.m_layersRendered & (1 << (ly.m_layer & 31))) == 0) continue;
                    Vector3 mn = ly.m_bounds.min, mx = ly.m_bounds.max;
                    Vector3 sz = mx - mn;
                    if (sz.x <= 0f && sz.z <= 0f) continue;
                    if (sz.x > 20000f || sz.z > 20000f || sz.y > 5000f || float.IsNaN(sz.x + sz.y + sz.z)) return;
                    x0 = Mathf.Min(x0, mn.x); y0 = Mathf.Min(y0, mn.y); z0 = Mathf.Min(z0, mn.z);
                    x1 = Mathf.Max(x1, mx.x); y1 = Mathf.Max(y1, mx.y); z1 = Mathf.Max(z1, mx.z);
                }
                long t0 = BeginTiming();
                PointsAABB(x0, y0, z0, x1, y1, z1);
                float cx = (x0 + x1) * 0.5f, cy = (y0 + y1) * 0.5f, cz = (z0 + z1) * 0.5f;
                float rad = 0.5f * Mathf.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0) + (z1 - z0) * (z1 - z0));
                int r = Evaluate(true, cx, cy, cz, rad);
                tested[CAT_AREAS]++;
                bool isNear = __instance.m_instanceMask != 0;   // square whose objects the game passes one by one
                if (isNear) nearAreas++;
                EndTiming(t0, CAT_AREAS);
                if (r != 1)
                {
                    if (diagFrame)
                    {
                        System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
                        diagNote = (isNear ? "near objects=" + areaBoxCount[g] : "far") + " box=" + (x1 - x0).ToString("0", inv) + "x" + (y1 - y0).ToString("0", inv) + "x" + (z1 - z0).ToString("0", inv)
                            + " content=" + (areaBounds[k + 3] - areaBounds[k]).ToString("0", inv) + "x" + (areaBounds[k + 4] - areaBounds[k + 1]).ToString("0", inv) + "x" + (areaBounds[k + 5] - areaBounds[k + 2]).ToString("0", inv);
                        NoteReason(CAT_AREAS, r == 2 ? REASON_SHADOW : reason);
                    }
                    return;
                }
                occluded[CAT_AREAS]++;
                // for the automatic pause: it counts as all the objects of the square covered.
                // [revision 3] Only if the game would have passed them one by one: the managers walk the objects of a
                // square only if m_instanceMask is not zero (square within the distance of single objects). From
                // far away the square is just a few merged models: skipping it does not remove thousands of objects, and counting them
                // inflated the saving seen by the pause (it kept occlusion on where it hides only distant areas).
                int nA = __instance.m_instanceMask != 0 ? areaBoxCount[g] : 1;
                frameTests += nA; if (!lastOutside) frameCovered += nA; else frameOutside += nA;
                if (!Settings.RealOcclusion || !Settings.OccCategory[CAT_AREAS]) return;
                frameReallySkipped += nA;
                hidden[CAT_AREAS]++;
                if (isNear) nearAreasHidden++;
                if (__instance.m_instanceMask != 0) areaObjects += areaBoxCount[g];
                __instance.m_layersRendered = 0;
                __instance.m_instanceMask = 0;
                __result = false;
            }
            catch (Exception ex) { Loading.LogOnce("whole areas", ex); }
        }
        static long areaObjects, nearAreas, nearAreasHidden;

        public static bool PrefixGroup(RenderGroup.MeshLayer layer, out int __state)
        {
            __state = SaveState(ShadowOnlyActive);
            if (!Active || !Settings.Enabled || layer == null) return true;
            try { return !TestBlock(layer.m_bounds.min, layer.m_bounds.max, layer.m_shadows, layer.m_layer); }
            catch (Exception ex) { Loading.LogOnce("distant blocks", ex); return true; }
        }

        // [revision 31] bounds of the large blocks, remembered. Before, every large block drawn walked the layer lists of its 25
        // squares at every frame (about 200 objects scattered in memory) to find the same bounds as in the previous frame.
        // The game writes the bounds of a layer in one place only, RenderGroup.UpdateMesh (main thread, like the drawing);
        // layers are only ever added at the end of a list, never removed or renumbered, and a new one has no bounds and no mesh
        // until its first UpdateMesh. So the bounds of a large block hold until UpdateMesh runs on one of its 25 squares:
        // the prefix below counts it BEFORE the game writes (no exception in the game can leave an old value valid).
        // Without that hook the lists are walked every time, as before.
        const int MEGA_N = RenderManager.MEGA_GROUP_RESOLUTION, MEGA_K = RenderManager.GROUP_RESOLUTION / RenderManager.MEGA_GROUP_RESOLUTION;
        static bool megaHooked;
        static RenderGroup[] megaGroups;   // array the memory refers to
        static readonly int[] megaVersion = new int[MEGA_N * MEGA_N];
        static readonly int[] megaVersionComputed = new int[MEGA_N * MEGA_N * 32];   // version of the remembered bounds
        static readonly byte[] megaState = new byte[MEGA_N * MEGA_N * 32];   // 0 never computed, 1 bounds found, 2 all layers empty
        static readonly Vector3[] megaMin = new Vector3[MEGA_N * MEGA_N * 32], megaMax = new Vector3[MEGA_N * MEGA_N * 32];

        // forgets everything; hooked = the hook on RenderGroup.UpdateMesh is in place
        public static void ClearMega(bool hooked)
        {
            megaHooked = hooked;
            megaGroups = null;
            Array.Clear(megaState, 0, megaState.Length);
        }

        // RenderGroup.UpdateMesh(layer): the bounds of one layer of this square are about to change
        public static void PrefixUpdateMesh(RenderGroup __instance)
        {
            int x = __instance.m_x / MEGA_K, z = __instance.m_z / MEGA_K;
            if (x >= 0 && x < MEGA_N && z >= 0 && z < MEGA_N) megaVersion[z * MEGA_N + x]++;
        }

        // bounds of layer "layerIndex" in the 25 squares of the large block (mx0, mz0); false = no layer with something in it
        static bool MegaBounds(RenderGroup[] gr, int mx0, int mz0, int layerIndex, out Vector3 mn, out Vector3 mx)
        {
            if (!megaHooked || layerIndex < 0 || layerIndex >= 32 || mx0 < 0 || mz0 < 0 || mx0 >= MEGA_N || mz0 >= MEGA_N)
                return ComputeMega(gr, mx0, mz0, layerIndex, out mn, out mx);
            if (!ReferenceEquals(gr, megaGroups)) { Array.Clear(megaState, 0, megaState.Length); megaGroups = gr; }
            int m = mz0 * MEGA_N + mx0, i = m * 32 + layerIndex;
            if (megaState[i] != 0 && megaVersionComputed[i] == megaVersion[m]) { mn = megaMin[i]; mx = megaMax[i]; return megaState[i] == 1; }
            bool found = ComputeMega(gr, mx0, mz0, layerIndex, out mn, out mx);
            megaMin[i] = mn; megaMax[i] = mx; megaVersionComputed[i] = megaVersion[m]; megaState[i] = found ? (byte)1 : (byte)2;
            return found;
        }

        static bool ComputeMega(RenderGroup[] gr, int mx0, int mz0, int layerIndex, out Vector3 mn, out Vector3 mx)
        {
            const int R = RenderManager.GROUP_RESOLUTION;
            mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue); mx = -mn;
            bool found = false;
            for (int z = mz0 * MEGA_K; z < (mz0 + 1) * MEGA_K && z < R; z++)
                for (int x = mx0 * MEGA_K; x < (mx0 + 1) * MEGA_K && x < R; x++)
                {
                    RenderGroup g = gr[z * R + x];
                    if (g == null) continue;
                    int safety = 0;
                    for (RenderGroup.MeshLayer l = g.m_layers; l != null && safety++ < 32; l = l.m_nextLayer)
                    {
                        if (l.m_layer != layerIndex) continue;
                        Vector3 a = l.m_bounds.min, b = l.m_bounds.max;
                        if (b.x < a.x) continue;   // empty layer
                        mn = Vector3.Min(mn, a); mx = Vector3.Max(mx, b); found = true;
                    }
                }
            return found;
        }

        public static bool PrefixMega(MegaRenderGroup __instance, MegaRenderGroup.MeshLayer layer, out int __state)
        {
            __state = SaveState(ShadowOnlyActive);
            if (!Active || !Settings.Enabled || layer == null) return true;
            try
            {
                // bounds = union of the same layers of the 5 x 5 squares from which the game builds the large block
                Vector3 mn, mx;
                if (!MegaBounds(RenderManager.instance.m_groups, __instance.m_x, __instance.m_z, layer.m_layer, out mn, out mx)) return true;
                return !TestBlock(mn, mx, layer.m_shadows, layer.m_layer);
            }
            catch (Exception ex) { Loading.LogOnce("large distant blocks", ex); return true; }
        }

        public static void FinalizerSegment(int __state) { if (__state == 0) return; LanesOnlyActive = (__state & 2) != 0; Children = __state >> 2; objectShadowTicket = 0; }

        // [revision 4] The game calls NetNode.RenderInstance for EVERY node of the nearby squares, but exits immediately (after
        // any problem icon) if: the network layer is not among those drawn one by one in that square
        // (layerMask), the node is not an intersection, a bend or an end (the "Middle" nodes between two aligned segments have no
        // model), or the network has no models for that node type. In all these cases there is nothing to
        // hide: before, the size check and the occlusion check were done anyway (wasted time, and
        // "intersections" counted thousands of nodes without a model). Now control goes back to the game immediately.
        const NetNode.Flags NODE_WITH_MODEL = NetNode.Flags.End | NetNode.Flags.Bend | NetNode.Flags.Junction;

        public static bool PrefixNode(RenderManager.CameraInfo cameraInfo, ushort nodeID, int layerMask)
        {
            if (SmallShadowsActive) { objectShadowTicket = CAT_NODES + 1; objId = nodeID; objectShadowState = 0; childShadowTicket = 0; }   // [revision 7] (FinalizerObject removes it)
            try
            {
                NetNode[] buf = NetManager.instance.m_nodes.m_buffer;
                NetNode.Flags fl = buf[nodeID].m_flags;
                if ((fl & NODE_WITH_MODEL) == NetNode.Flags.None) return true;
                NetInfo ni = buf[nodeID].Info;
                if ((object)ni != null)
                {
                    if ((layerMask & ni.m_netLayers) == 0) return true;
                    if ((fl & NetNode.Flags.Bend) != NetNode.Flags.None) { if (ni.m_segments == null || ni.m_segments.Length == 0) return true; }
                    else if (ni.m_nodes == null || ni.m_nodes.Length == 0) return true;
                }
                // [revision 36] problem icon: as for the segments (the game draws none on temporary nodes)
                Notification.ProblemStruct problems = buf[nodeID].m_problems;
                bool withIcon = problems.IsNotNone && (fl & NetNode.Flags.Temporary) == NetNode.Flags.None;
                if (withIcon && (object)ni == null) return true;
                if (!IsSmallNetwork(cameraInfo, true, nodeID, buf[nodeID].m_bounds, ni, buf[nodeID].m_infoIndex)
                    && (!Active || !TestNetwork(CAT_NODES, 3, nodeID, buf[nodeID].m_bounds, ni, buf[nodeID].m_infoIndex))) return true;
                if (withIcon) NetworkIcon(cameraInfo, CAT_NODES, 3, nodeID, buf[nodeID].m_position, ni, layerMask, problems);
                return false;
            }
            catch (Exception ex) { Loading.LogOnce("intersections", ex); return true; }
        }

        // ---- moving vehicles: no cache; at night the headlights light up to ~30 m
        // vehicle box: width and length centered, from below (m_negativeHeight) to the roof; +1 m above for
        // pantographs and added parts, 0.4 m of margin for swaying and sub-models
        static Vector3[] vehicleBoxes = new Vector3[2 * 65536];
        static bool[] vehicleBoxReady = new bool[65536];

        static void VehicleBox(VehicleInfo info, out Vector3 mn, out Vector3 mx)
        {
            int pi = info.m_prefabDataIndex;
            bool withIndex = pi >= 0 && pi < 65536;
            if (withIndex && vehicleBoxReady[pi]) { mn = vehicleBoxes[2 * pi]; mx = vehicleBoxes[2 * pi + 1]; return; }
            ComputeVehicleBox(info, out mn, out mx);
            if (withIndex) { vehicleBoxes[2 * pi] = mn; vehicleBoxes[2 * pi + 1] = mx; vehicleBoxReady[pi] = true; }
        }

        static void ComputeVehicleBox(VehicleInfo info, out Vector3 mn, out Vector3 mx)
        {
            Vector3 s = info.m_generatedInfo.m_size;
            float lowSurface = Mathf.Max(0f, info.m_generatedInfo.m_negativeHeight);
            mn = new Vector3(-s.x * 0.5f, -lowSurface, -s.z * 0.5f);
            mx = new Vector3(s.x * 0.5f, s.y, s.z * 0.5f);
            // some models are not centered on the anchor point: the real mesh rectangle is merged
            if (info.m_mesh != null)
            {
                Bounds b = info.m_mesh.bounds;
                mn = Vector3.Min(mn, b.min); mx = Vector3.Max(mx, b.max);
            }
            mn -= new Vector3(0.4f, 0.4f, 0.4f);
            mx += new Vector3(0.4f, 1f, 0.4f);
        }

        public static bool PrefixVehicle(VehicleInfo info, Vector3 position, Quaternion rotation)
        {
            if (SmallShadowsActive) { objectShadowTicket = CAT_VEHICLES + 1; objVehicle = info; objPos = position; objectShadowState = 0; childShadowTicket = 0; }   // [revision 7]
            if (!Active || (object)info == null || (object)info.m_generatedInfo == null || IsOff()) return true;
            try
            {
                Vector3 mn, mx;
                VehicleBox(info, out mn, out mx);
                return !HideBox(CAT_VEHICLES, position, rotation, mn, mx, true, night ? LIGHT : 0f, simStopped, false);
            }
            catch (Exception ex) { Loading.LogOnce("vehicles", ex); return true; }
        }

        public static bool PrefixParked(ref VehicleParked __instance, RenderManager.CameraInfo cameraInfo, ushort parkedVehicleID, ref bool __result)
        {
            if (SmallShadowsActive) { objectShadowTicket = CAT_PARKED + 1; objId = parkedVehicleID; objectShadowState = 0; childShadowTicket = 0; }   // [revision 7]
            if (!Active || IsOff()) return true;
            try
            {
                VehicleInfo info = __instance.Info;
                if ((object)info == null || (object)info.m_generatedInfo == null) return true;
                // [revision 28c] the game's own first checks, in its order: a vehicle it would not draw (not created, or
                // beyond its render distance, 500-700 m) is left to the game, which skips it at once. Before, every parked
                // vehicle of the 2 km frustum box was tested and counted as hidden (1182 at 4-7 km in the 21/12 test)
                if (((int)__instance.m_flags & 11) != 1) return true;
                if ((object)cameraInfo == null || !cameraInfo.CheckRenderDistance(__instance.m_position, info.m_maxRenderDistance)) return true;
                Vector3 mn, mx;
                VehicleBox(info, out mn, out mx);
                if (HideBox(CAT_PARKED, __instance.m_position, __instance.m_rotation, mn, mx, true, 0f, true, false))
                {
                    __result = true;
                    return false;
                }
            }
            catch (Exception ex) { Loading.LogOnce("parked cars", ex); }
            return true;
        }

        // citizens (they move: no cache)
        public static bool PrefixCitizen(ref CitizenInstance __instance, RenderManager.CameraInfo cameraInfo, ushort instanceID)
        {
            if (!Active || IsOff()) return true;   // [revision 3] when paused no interpolated position for nothing
            try
            {
                // [revision 28c] the game's own first checks, as for parked vehicles: a citizen it would not draw (without
                // the Character flag, 16, or beyond min(LOD factor x 800, render distance + camera height / 2)) is left to the game, which
                // skips it at once. 10 m of margin: the game measures from the frame position, this from the smooth one
                CitizenInfo ci = __instance.Info;
                if (((int)__instance.m_flags & 16) == 0 || (object)ci == null || (object)cameraInfo == null) return true;
                Vector3 p = __instance.GetSmoothPosition(instanceID);
                float citizenDist = Mathf.Min(RenderManager.LevelOfDetailFactor * 800f, ci.m_maxRenderDistance + cameraInfo.m_height * 0.5f);
                if (!cameraInfo.CheckRenderDistance(p, citizenDist + 10f)) return true;
                // vertical column (rotation not needed): radius and height from the model, with margin for animals
                // longer than wide and for animations
                float rr = 0.6f, hh = 2.1f;
                if ((object)ci != null) { rr = Mathf.Max(0.6f, ci.m_radius * 1.5f + 0.3f); hh = Mathf.Max(1f, ci.m_height) + 0.3f; }
                if (HideAlignedBox(CAT_CITIZENS, p, new Vector3(-rr, -0.2f, -rr), new Vector3(rr, hh, rr), true, 0f, simStopped, false)) return false;
            }
            catch (Exception ex) { Loading.LogOnce("citizens", ex); }
            return true;
        }

        // trees: body hidden but shadow visible -> shadow only (if active)
        public static void FinalizerTree(int __state) { if (__state == 0) return; ShadowOnlyActive = (__state & 2) != 0; childShadowTicket = 0; Children = __state >> 2; }

        public static bool PrefixTree(RenderManager.CameraInfo cameraInfo, TreeInfo info, Vector3 position, float scale, out int __state)
        {
            __state = Children << 2 | SaveState(ShadowOnlyActive);
            Children++;
            // [revision 39] in a try, here and not in a method of its own: this runs for every tree
            try
            {
                if ((object)info == null || (object)info.m_generatedInfo == null) return true;
                if (SmallShadowsActive) TreeShadow(info, position, scale, -1);   // [revision 7]
                // the scale must be recorded also for trees skipped by size (it is needed for the whole-area rectangles)
                // [revision 13] called only if the scale exceeds the model's maximum (see Cull.Prefix): in the other
                // cases ScaleSeen exited immediately doing nothing (ratio at most 1.2, factor never below 1.25)
                if (Active)
                {
                    float smx = info.m_maxScale;
                    if (!(smx > 0.01f && scale <= smx)) ScaleSeen(true, scale, smx);
                }
                // small and medium trees (below 15 m, already with the scale given by tree mods) too small on
                // screen: they are not drawn. Large ones always stay.
                if (Settings.Enabled && !Cull.Suspended && Settings.TreeThreshold > 0f && cameraInfo != null)
                {
                    Vector3 sz = info.m_generatedInfo.m_size * scale;
                    if (sz.y < 15f)
                    {
                        Cull.Prepare(cameraInfo);
                        TreesEvaluated++;
                        float dist = (position + new Vector3(0f, sz.y * 0.5f, 0f) - Cull.camPos).magnitude;
                        if (dist > 1f)
                        {
                            int sl = SlotPos(CAT_TREES_S, position, 99);
                            float f = smallTree[sl] && Settings.Hysteresis ? 1.25f : 1f;
                            bool small = Mathf.Max(sz.y, Mathf.Max(sz.x, sz.z)) / dist * Cull.focal < Settings.TreeThreshold * f;
                            smallTree[sl] = small;
                            if (small) { SmallTreesCulled++; return false; }
                        }
                    }
                }
                if (!Active) return true;
                if (Prepare() == 0) return true;
                Vector3 s = info.m_generatedInfo.m_size * scale;
                int cat = s.y < 5f ? CAT_TREES_S : (s.y < 15f ? CAT_TREES_M : CAT_TREES_L);
                long t0 = BeginTiming();
                int slot = SlotPos(cat, position, 0);
                if (IsRecentlyVisible(slot, cat)) { EndTiming(t0, cat); return true; }
                if (IsRememberedHidden(slot, cat)) { EndTiming(t0, cat); return false; }
                float rx = Mathf.Max(s.x, s.z) * 0.5f;
                float tx0 = position.x - rx, tz0 = position.z - rx, tx1 = position.x + rx, ty1 = position.y + s.y, tz1 = position.z + rx;
                float tcy = position.y + s.y * 0.5f, shadowRadius = Mathf.Max(rx, s.y * 0.5f);
                int r;
                // [revision 6] cylinder test, then cell before the corners (same rectangle as PointsAABB)
                if (CylinderHides(position.x, tcy, position.z, position.y, ty1, (rx < 0f ? -rx : rx) * 1.4142137f, 0f, shadowRadius, true)) r = 1;
                else if (CellHides(tx0, position.y < ty1 ? position.y : ty1, tz0, tx1, position.y < ty1 ? ty1 : position.y, tz1, position.x, tcy, position.z, shadowRadius)) r = 1;
                else
                {
                    PointsAABB(tx0, position.y, tz0, tx1, ty1, tz1);
                    r = Evaluate(true, position.x, tcy, position.z, shadowRadius);
                }
                Remember(slot, r);
                bool so;
                bool skip = Outcome(cat, r, true, out so);
                EndTiming(t0, cat);
                if (skip) return false;
                if (so) ShadowOnlyActive = true;
                return true;
            }
            // an error in our own checks: the game draws the tree (the finalizer gives the state back)
            catch (Exception ex) { Loading.LogOnce("trees", ex); childShadowTicket = 0; return true; }
        }

        // ====================================================================================================
        // [revision 7] SMALL SHADOWS, ALL CATEGORIES. A visible object stops casting a shadow (castShadows = false
        // in its Graphics.DrawMesh) when its shadow on screen is below the "Remove shadows smaller than" threshold.
        //
        // MEASUREMENT (conservative). Every point of the object at height h above the ground casts its shadow along the light for a stretch
        // at most L = h / sin(sun elevation) long: the shadow of that point - on the terrain, on another object or
        // on the object itself - lies on the ray of length L starting from it. An upper bound is computed for the angle
        // under which the camera sees the longest ray (that of the top), in pixels with the same convention as the
        // other thresholds (angle x focal length):
        //     pixel <= focal * (L / dmin) * min(1, (rho + R) / dmin)
        // dmin = minimum distance from the camera to the volume containing the object and all its shadow rays (sphere
        // of radius R around the object, dragged for L along the light); rho = distance of the camera from the line
        // of light through the center (looking along the sun the rays are seen end-on: shadow hidden behind
        // the object). Below the threshold no shadowed point can be more than N pixels from the point casting the shadow on it.
        // h = top of the object - TERRAIN below it (elevated roads, cars on bridges, props on roofs: the shadow
        // can fall down to the ground). Slopes: terrain descending up to 15% (SMALL_SHADOW_SLOPE) is allowed both under
        // the object (terrain read at the center and at the sides; for small objects at the center, minus 15% of the radius) and along the shadow (ray lengthened
        // by 1 / (1 - 15% x cotangent of the sun elevation); sun below ~10.6 degrees: rule off), plus 0.25 m.
        //
        // Beyond QualitySettings.shadowDistance (read at every frame) Unity does not draw shadows: nothing is done there.
        // Without a shadow-casting light (night without a shadow-casting moon, shadows off) or with a grazing sun: nothing.
        //
        // MECHANISM. The per-object hooks leave only a "ticket" (category + id, 3 writes); the calculation is done
        // at the first Graphics.DrawMesh with castShadows of the object and applies to its other models. So it costs
        // nothing for objects drawn in groups (LOD: RenderLod suspends the tickets), covered or skipped.
        // Two levels: "object" (building, segment, intersection, vehicle, parked car; applies only to its own models,
        // i.e. with Children == 0) and "child" (prop, tree: it takes precedence). Procedural Objects draws in Update, outside
        // any hook: the ticket applies only to the DrawMesh with the same mesh in the same position.
        const float SMALL_SHADOW_SLOPE = 0.15f, SMALL_SHADOW_ADD = 0.25f;
        public static bool SmallShadowsActive;        // the rule applies in this frame
        public static string ShadowsState = "";  // why it does not apply (text for the panel)
        public static int childShadowTicket, objectShadowTicket;      // tickets: 0 = none; child 1 = tree, 2 = prop; object = category + 1
        static int childShadowState, objectShadowState;   // 0 = to be evaluated, 1 = the shadow stays, 2 = shadow removed
        static PropInfo childProp; static TreeInfo childTree; static Vector3 childPos; static float childScale; static bool childFree; static int childCat;
        static int objId; static VehicleInfo objVehicle; static Vector3 objPos;
        public static Mesh poMesh; static Vector3 poPos, poMn, poMx; static float poScale;
        // light: direction (unit, downward), length of the ray per meter of height, shadow distance
        static float shadowDirX, shadowDirY = -1f, shadowDirZ, shadowDirLength = 1f, smallShadowDist;
        static float smallShadowSlope = 1f;   // lengthening of the ray on terrain descending along the light
        // beyond shadow distance + 100 m from the draw point it is not even evaluated (exit after a few calculations: the
        // objects out of range are the majority and there is nothing to save there)
        static float smallShadowLimit2;
        // automatic pause: where almost no shadow is below the threshold the calculations cost more than they return
        // (over 500 objects evaluated per frame and less than 2% of shadows removed). One test per second.
        static long smallShadowsEvaluated, smallShadowsRemovedSec; static int smallShadowFrames; static bool smallShadowsPaused, smallShadowsProbe;
        static int smallShadowTerrainVer;
        static Building[] smallShadowBuildings; static NetSegment[] smallShadowSegments; static NetNode[] smallShadowNodes; static VehicleParked[] smallShadowParked;
        public static long[] shadowsRemovedCat = new long[CATEGORY_COUNT];
        // hysteresis: key of the object whose shadow was removed last time (direct table)
        static uint[] smallShadowLastKeys = new uint[1 << 16];
        // terrain height under still objects (direct table: key, point, terrain version)
        static uint[] slopeCacheKey = new uint[1 << 15]; static float[] slopeCacheX = new float[1 << 15], slopeCacheZ = new float[1 << 15], slopeCacheRadius = new float[1 << 15], slopeCacheValue = new float[1 << 15]; static int[] slopeCacheVersion = new int[1 << 15];
        // height of the top above the terrain of segments and intersections (per id; redone if they change place, type or terrain)
        static float[] segmentTop = new float[65536], segmentKey1 = new float[65536], segmentKey2 = new float[65536]; static int[] segmentTopVersion = new int[65536];
        static float[] nodeTop = new float[65536], nodeKey1 = new float[65536], nodeKey2 = new float[65536]; static int[] nodeTopVersion = new int[65536];

        // once per frame, as soon as the game sets the camera (even with occlusion off or paused)
        static void ShadowParameters(bool second)
        {
            childShadowTicket = 0; objectShadowTicket = 0; poMesh = null;
            SmallShadowsActive = false;
            if (!Settings.Enabled || Settings.SmallShadowThreshold <= 0f) { ShadowsState = ""; return; }
            // second view in the same frame (thumbnails, photos): different camera, nothing is touched
            if (second) return;
            try
            {
                float sd = QualitySettings.shadowDistance;
                if (QualitySettings.shadows == ShadowQuality.Disable || sd <= 0f) { ShadowsState = "off: shadows are disabled"; return; }
                // same light choice as occlusion: sun, then moon, then the scene "sun"; only if it casts shadows
                DayNightProperties dn = DayNightProperties.instance;
                bool unsure = false;
                Light l = null;
                if (dn != null) { l = Choose(dn.sunLightSource, ref unsure); if (l == null) l = Choose(dn.moonLightSource, ref unsure); }
                if (l == null) l = Choose(RenderSettings.sun, ref unsure);
                if (l == null) { ShadowsState = unsure ? "off: sun too low (shadows too long)" : "off: no light casting shadows"; return; }
                Vector3 d = l.transform.forward;
                float m = d.magnitude;
                // below ~10.6 degrees (15% x cotangent >= 0.8) the margin for slopes is no longer enough: nothing
                if (!(m > 0.5f) || !(d.y / m < -0.185f)) { ShadowsState = "off: sun too low (shadows too long)"; return; }
                shadowDirX = d.x / m; shadowDirY = d.y / m; shadowDirZ = d.z / m;
                shadowDirLength = 1f / -shadowDirY;
                smallShadowSlope = SlopeLengthening(shadowDirX, shadowDirY, shadowDirZ);
                smallShadowDist = sd;
                smallShadowLimit2 = (sd + 100f) * (sd + 100f);
                if (smallShadowsPaused)
                {
                    if (!smallShadowsProbe) { ShadowsState = "paused here: almost no shadow is below the threshold (one check per second)"; return; }
                    smallShadowsProbe = false;
                }
                RenderManager.CameraInfo ci = RenderManager.instance.CurrentCameraInfo;
                if (ci == null) return;
                Cull.Prepare(ci);
                smallShadowTerrainVer = TerrainVersion();
                smallShadowBuildings = BuildingManager.instance.m_buildings.m_buffer;
                NetManager nm = NetManager.instance;
                smallShadowSegments = nm.m_segments.m_buffer; smallShadowNodes = nm.m_nodes.m_buffer;
                smallShadowParked = VehicleManager.instance.m_parkedVehicles.m_buffer;
                ShadowsState = "";
                smallShadowFrames++;
                SmallShadowsActive = true;
            }
            catch (Exception ex) { Loading.LogOnce("small shadows, frame", ex); SmallShadowsActive = false; }
        }

        static float SlopeLengthening(float dx, float dy, float dz)
        {
            float k = Mathf.Sqrt(dx * dx + dz * dz) / -dy * SMALL_SHADOW_SLOPE;
            return 1f / (1f - (k < 0.8f ? k : 0.8f));
        }

        public static void ClearShadows() { childShadowTicket = 0; objectShadowTicket = 0; poMesh = null; SmallShadowsActive = false; childProp = null; childTree = null; objVehicle = null; }

        // 0 = the shadow stays (too large, or camera very close), 1 = below the threshold, 2 = beyond the shadow distance
        static int TestShadow(float cx, float cy, float cz, float R, float H, float threshold)
        {
            float lr = (H * smallShadowSlope + SMALL_SHADOW_ADD) * shadowDirLength;
            Vector3 cam = Cull.camPos;
            float wx = cx - cam.x, wy = cy - cam.y, wz = cz - cam.z;
            float w2 = wx * wx + wy * wy + wz * wz;
            float lim = smallShadowDist + R + lr;
            if (w2 > lim * lim) return 2;
            float a = wx * shadowDirX + wy * shadowDirY + wz * shadowDirZ;
            float rho2 = w2 - a * a;
            if (rho2 < 0f) rho2 = 0f;
            // closest point of the segment [center, center + lr * light]
            float t = -a;
            if (t < 0f) t = 0f; else if (t > lr) t = lr;
            float at = a + t;
            float dmin = Mathf.Sqrt(rho2 + at * at) - R;
            if (dmin > smallShadowDist) return 2;
            if (!(dmin >= 1f)) return 0;
            float s = lr / dmin;
            float rho = Mathf.Sqrt(rho2) + R;
            if (rho < dmin) s *= rho / dmin;
            return s * Cull.focal < threshold ? 1 : 0;
        }

        static uint ShadowKey(int kind, int id) { return ((uint)kind << 20) | (uint)(id & 0xFFFFF); }
        static uint ShadowKeyPos(int cat, float x, float y, float z)
        {
            unchecked { return ((uint)(int)(x * 8f) * 73856093u ^ (uint)(int)(z * 8f) * 19349663u ^ (uint)(int)(y * 8f) * 83492791u ^ (uint)cat * 0x9E3779B1u) | 0x80000000u; }
        }

        static float TerrainAt(float x, float z)
        {
            return TerrainManager.instance.SampleRawHeightSmooth(new Vector3(x, 0f, z));
        }

        // lowest terrain height under an object of radius R around (x,z). Small objects: the point, minus the
        // height difference of a 15% slope over the radius. Wide objects: center and four sides; the height differences on the two axes
        // are added (diagonal slope).
        static float TerrainMin(float x, float z, float R)
        {
            float tc = TerrainAt(x, z);
            if (R <= 2f) return tc - SMALL_SHADOW_SLOPE * R;
            float lx = tc - Mathf.Min(TerrainAt(x + R, z), TerrainAt(x - R, z)), lz = tc - Mathf.Min(TerrainAt(x, z + R), TerrainAt(x, z - R));
            return tc - (lx > 0f ? lx : 0f) - (lz > 0f ? lz : 0f);
        }

        // with memory for still objects (key != 0)
        static float TerrainBelow(uint key, float x, float z, float R)
        {
            if (key == 0) return TerrainMin(x, z, R);
            int i; unchecked { i = (int)((key * 2654435761u) >> 17); }
            if (slopeCacheKey[i] == key && slopeCacheVersion[i] == smallShadowTerrainVer && slopeCacheX[i] == x && slopeCacheZ[i] == z && slopeCacheRadius[i] == R) return slopeCacheValue[i];
            float q = TerrainMin(x, z, R);
            slopeCacheKey[i] = key; slopeCacheVersion[i] = smallShadowTerrainVer; slopeCacheX[i] = x; slopeCacheZ[i] = z; slopeCacheRadius[i] = R; slopeCacheValue[i] = q;
            return q;
        }

        // true = shadow to be removed. (cx,cy,cz), R = sphere containing the object; peak and base = heights; withTerrain: the
        // height on which the shadow falls is the terrain at (tx,tz) if it lies below the base (read only if the first test passes)
        static bool IsSmallShadow(int cat, uint key, float cx, float cy, float cz, float R, float peak, float low, bool withTerrain, float tx, float tz)
        {
            float threshold = Settings.SmallShadowThreshold;
            smallShadowsEvaluated++;
            int hi = 0; bool wasRemoved = false;
            if (key != 0)
            {
                unchecked { hi = (int)((key * 2654435761u) >> 16); }
                wasRemoved = smallShadowLastKeys[hi] == key;
                if (wasRemoved && Settings.Hysteresis) threshold *= 1.25f;
            }
            float h = peak - low;
            if (h < 0f) h = 0f;
            // first with the object height alone (the minimum possible): if the shadow is already large this way, it stays
            int r = TestShadow(cx, cy, cz, R, h, threshold);
            if (r == 1 && withTerrain)
            {
                float q = TerrainBelow(key, tx, tz, R);
                if (q < low) r = TestShadow(cx, cy, cz, R, peak - q, threshold);
            }
            if (r == 1)
            {
                if (key != 0) smallShadowLastKeys[hi] = key;
                shadowsRemovedCat[cat]++; smallShadowsRemovedSec++;
                return true;
            }
            if (wasRemoved) smallShadowLastKeys[hi] = 0;
            return false;
        }

        // ---- child tickets
        public static void PropShadow(PropInfo info, Vector3 position, float scale, bool freeRotation, bool fromImt)
        {
            // props that follow the terrain: the model bends to the terrain heights, the box does not describe it
            if ((object)info == null || info.m_requireHeightMap) return;
            childShadowTicket = 2; childShadowState = 0; childProp = info; childPos = position; childScale = scale; childFree = freeRotation || fromImt;
            childCat = fromImt ? CAT_IMT : (info.m_isDecal ? CAT_DECAL : CAT_PROP);
        }

        public static void TreeShadow(TreeInfo info, Vector3 position, float scale, int cat)
        {
            childShadowTicket = 1; childShadowState = 0; childTree = info; childPos = position; childScale = scale; childCat = cat;
        }

        static bool ChildProp()
        {
            PropInfoGen g = childProp.m_generatedInfo;
            if ((object)g == null) return false;
            float sc = childScale;
            float sx = g.m_size.x * sc, sy = g.m_size.y * sc, sz = g.m_size.z * sc;
            float gx = g.m_center.x * sc, gy = g.m_center.y * sc, gz = g.m_center.z * sc;
            float halfSize = Mathf.Sqrt(sx * sx + sy * sy + sz * sz) * 0.5f;
            float px = childPos.x, py = childPos.y, pz = childPos.z;
            uint ch = ShadowKeyPos(childCat, px, py, pz);
            if (childFree)
            {
                // any rotation (IMT, floats, full matrix): sphere around the anchor point
                float r = Mathf.Sqrt(gx * gx + gy * gy + gz * gz) + halfSize;
                return IsSmallShadow(childCat, ch, px, py, pz, r, py + r, py - r, true, px, pz);
            }
            float sy2 = (sy < 0f ? -sy : sy) * 0.5f;
            return IsSmallShadow(childCat, ch, px, py + gy, pz, Mathf.Sqrt(gx * gx + gz * gz) + halfSize, py + gy + sy2, py + gy - sy2, true, px, pz);
        }

        static bool ChildTree()
        {
            TreeInfoGen g = childTree.m_generatedInfo;
            if ((object)g == null) return false;
            Vector3 s = g.m_size * childScale;
            float rx = Mathf.Max(s.x, s.z) * 0.5f, hy = s.y * 0.5f;
            int cat = childCat >= 0 ? childCat : (s.y < 5f ? CAT_TREES_S : (s.y < 15f ? CAT_TREES_M : CAT_TREES_L));
            float px = childPos.x, py = childPos.y, pz = childPos.z;
            return IsSmallShadow(cat, ShadowKeyPos(CAT_TREES_S, px, py, pz), px, py + hy, pz, Mathf.Sqrt(2f * rx * rx + hy * hy), py + s.y, py, true, px, pz);
        }

        // ---- objects
        static bool ObjBuilding(int id)
        {
            Building[] buf = smallShadowBuildings;
            BuildingInfo info = buf[id].Info;
            if ((object)info == null || (object)info.m_generatedInfo == null) return false;
            BuildingBounds l = GetLimits(info, buf[id].m_infoIndex);
            Vector3 p = DrawnPosition(ref buf[id], info);   // [revision 36]
            float hx = Mathf.Max(Mathf.Abs(l.mn.x), Mathf.Abs(l.mx.x)), hz = Mathf.Max(Mathf.Abs(l.mn.z), Mathf.Abs(l.mx.z)), hy = (l.mx.y - l.mn.y) * 0.5f;
            // the foundations go down to the terrain (m_baseHeight below the position)
            float low = p.y + Mathf.Min(l.mn.y, -buf[id].m_baseHeight);
            return IsSmallShadow(CAT_BUILDINGS, ShadowKey(1, id), p.x, p.y + (l.mn.y + l.mx.y) * 0.5f, p.z, Mathf.Sqrt(hx * hx + hy * hy + hz * hz), p.y + l.mx.y, low, true, p.x, p.z);
        }

        // top of the models above the network surface (-1 = unknown: the shadow stays)
        static float NetworkTop(NetInfo info, int infoIdx)
        {
            if ((object)info == null) return -1f;
            NetworkBounds l = GetLimits(info, infoIdx);
            float highSurface = l.hasMesh ? l.meshMax : info.m_maxHeight;
            if (highSurface < 0f) highSurface = 0f;
            return highSurface + l.extraY;
        }

        // height of the top above the terrain: surface at the ends and in the middle against the terrain below and at the two
        // sides (raised roads, quays, bridges: the shadow falls lower)
        static float SegmentHeight(int id)
        {
            NetSegment[] buf = smallShadowSegments;
            NetInfo info = buf[id].Info;
            float highSurface = NetworkTop(info, buf[id].m_infoIndex);
            if (highSurface < 0f) return -1f;
            Vector3 a = smallShadowNodes[buf[id].m_startNode].m_position, b = smallShadowNodes[buf[id].m_endNode].m_position, m = buf[id].m_middlePosition;
            float em = m.y - TerrainAt(m.x, m.z);
            float e = Mathf.Max(a.y - TerrainAt(a.x, a.z), Mathf.Max(b.y - TerrainAt(b.x, b.z), em));
            float dx = b.x - a.x, dz = b.z - a.z, len = Mathf.Sqrt(dx * dx + dz * dz);
            if (len > 0.01f)
            {
                // on the side the terrain can descend (embankments, quays): that height difference is added to the one along the axis
                float w = (info.m_halfWidth + 2f) / len;
                float nx = -dz * w, nz = dx * w;
                float side = Mathf.Max(m.y - TerrainAt(m.x + nx, m.z + nz), m.y - TerrainAt(m.x - nx, m.z - nz)) - em;
                if (side > 0f) e += side;
            }
            if (e < 0f) e = 0f;
            return e + highSurface;
        }

        static float NodeHeight(int id)
        {
            NetNode[] buf = smallShadowNodes;
            NetInfo info = buf[id].Info;
            float highSurface = NetworkTop(info, buf[id].m_infoIndex);
            if (highSurface < 0f) return -1f;
            // [revision 36] the node also draws the models of its arms with another network
            for (int i = 0; i < 8; i++)
            {
                ushort sg = buf[id].GetSegment(i);
                if (sg == 0 || smallShadowSegments[sg].m_infoIndex == buf[id].m_infoIndex) continue;
                float q = NetworkTop(smallShadowSegments[sg].Info, smallShadowSegments[sg].m_infoIndex);
                if (q < 0f) return -1f;
                if (q > highSurface) highSurface = q;
            }
            Vector3 p = buf[id].m_position, ex = buf[id].m_bounds.extents;
            float w = Mathf.Max(info.m_halfWidth, Mathf.Max(ex.x, ex.z)) + 2f;
            // terrain at the center and at the four sides: the height differences on the two axes are added (diagonal slope)
            float tc = TerrainAt(p.x, p.z);
            float lx = tc - Mathf.Min(TerrainAt(p.x + w, p.z), TerrainAt(p.x - w, p.z)), lz = tc - Mathf.Min(TerrainAt(p.x, p.z + w), TerrainAt(p.x, p.z - w));
            float e = p.y - tc + (lx > 0f ? lx : 0f) + (lz > 0f ? lz : 0f);
            if (e < 0f) e = 0f;
            return e + highSurface;
        }

        static bool ObjSegment(int id)
        {
            Bounds b = smallShadowSegments[id].m_bounds;
            Vector3 c = b.center, e = b.extents;
            float k1 = c.x + c.z * 0.5f, k2 = c.y + smallShadowSegments[id].m_infoIndex;
            float h;
            if (segmentTopVersion[id] == smallShadowTerrainVer + 1 && segmentKey1[id] == k1 && segmentKey2[id] == k2) h = segmentTop[id];
            else { h = SegmentHeight(id); segmentTop[id] = h; segmentKey1[id] = k1; segmentKey2[id] = k2; segmentTopVersion[id] = smallShadowTerrainVer + 1; }
            if (h < 0f) return false;
            return IsSmallShadow(CAT_ROADS, ShadowKey(2, id), c.x, c.y, c.z, e.magnitude + 2f, h, 0f, false, 0f, 0f);
        }

        static bool ObjNode(int id)
        {
            Bounds b = smallShadowNodes[id].m_bounds;
            Vector3 c = b.center, e = b.extents;
            float k1 = c.x + c.z * 0.5f, k2 = c.y + smallShadowNodes[id].m_infoIndex;
            float h;
            if (nodeTopVersion[id] == smallShadowTerrainVer + 1 && nodeKey1[id] == k1 && nodeKey2[id] == k2) h = nodeTop[id];
            else { h = NodeHeight(id); nodeTop[id] = h; nodeKey1[id] = k1; nodeKey2[id] = k2; nodeTopVersion[id] = smallShadowTerrainVer + 1; }
            if (h < 0f) return false;
            return IsSmallShadow(CAT_NODES, ShadowKey(3, id), c.x, c.y, c.z, e.magnitude + 2f, h, 0f, false, 0f, 0f);
        }

        // vehicle: sphere around the anchor point (any rotation); the top is that of the upright model plus
        // 10% of the half length (uphill). The box in memory already has 1 m of margin above: 0.2 of it is kept
        static bool ObjVehicle(VehicleInfo info, Vector3 p, int cat, uint key)
        {
            if ((object)info == null || (object)info.m_generatedInfo == null) return false;
            Vector3 mn, mx;
            VehicleBox(info, out mn, out mx);
            float hx = Mathf.Max(Mathf.Abs(mn.x), Mathf.Abs(mx.x)), hy = Mathf.Max(Mathf.Abs(mn.y), Mathf.Abs(mx.y)), hz = Mathf.Max(Mathf.Abs(mn.z), Mathf.Abs(mx.z));
            return IsSmallShadow(cat, key, p.x, p.y, p.z, Mathf.Sqrt(hx * hx + hy * hy + hz * hz), p.y + mx.y - 0.8f + 0.1f * hz, p.y + mn.y, true, p.x, p.z);
        }

        // called by the Graphics.DrawMesh prefixes when there is a ticket and the draw would cast a shadow
        // (x,y,z) = point where the game draws the model
        public static bool IsShadowToRemove(float x, float y, float z)
        {
            if (childShadowTicket != 0)
            {
                if (childShadowState == 0)
                {
                    childShadowState = 1;
                    if (FarShadow(x, y, z)) return false;
                    try { if (childShadowTicket == 1 ? ChildTree() : ChildProp()) childShadowState = 2; } catch (Exception ex) { Loading.LogOnce("small shadows, props and trees", ex); }
                }
                return childShadowState == 2;
            }
            // prop or tree without a ticket inside an object (shadow already decided elsewhere), or no object
            if (Children != 0 || objectShadowTicket == 0) return false;
            if (objectShadowState == 0)
            {
                objectShadowState = 1;
                if (FarShadow(x, y, z)) return false;
                try
                {
                    bool r;
                    switch (objectShadowTicket - 1)
                    {
                        case CAT_BUILDINGS: r = ObjBuilding(objId); break;
                        case CAT_ROADS: r = ObjSegment(objId); break;
                        case CAT_NODES: r = ObjNode(objId); break;
                        case CAT_VEHICLES: r = ObjVehicle(objVehicle, objPos, CAT_VEHICLES, 0); break;
                        case CAT_PARKED: r = ObjVehicle(smallShadowParked[objId].Info, smallShadowParked[objId].m_position, CAT_PARKED, ShadowKey(4, objId)); break;
                        default: r = false; break;
                    }
                    if (r) objectShadowState = 2;
                }
                catch (Exception ex) { Loading.LogOnce("small shadows, objects", ex); }
            }
            return objectShadowState == 2;
        }

        public static bool FarShadow(float x, float y, float z)
        {
            Vector3 cam = Cull.camPos;
            float dx = x - cam.x, dy = y - cam.y, dz = z - cam.z;
            return dx * dx + dy * dy + dz * dz > smallShadowLimit2;
        }

        // Procedural Objects: PoCull leaves mesh, position and bounds of the object PO is about to draw
        public static void PreparePoShadow(Mesh mesh, Vector3 pos, Vector3 mn, Vector3 mx, float scale)
        {
            poMesh = mesh; poPos = pos; poMn = mn; poMx = mx; poScale = scale > 1f ? scale : 1f;
        }

        public static bool PoShadow(ref Vector3 position, ref Quaternion q)
        {
            if (position.x != poPos.x || position.y != poPos.y || position.z != poPos.z || !SmallShadowsActive) return false;
            try
            {
                // highest and lowest height of the rotated box: row y of the rotation matrix
                float r0 = 2f * (q.x * q.y + q.w * q.z), r1 = 1f - 2f * (q.x * q.x + q.z * q.z), r2 = 2f * (q.y * q.z - q.w * q.x);
                float s = poScale;
                float a0 = r0 * poMn.x * s, b0 = r0 * poMx.x * s, a1 = r1 * poMn.y * s, b1 = r1 * poMx.y * s, a2 = r2 * poMn.z * s, b2 = r2 * poMx.z * s;
                float topOffset = (a0 > b0 ? a0 : b0) + (a1 > b1 ? a1 : b1) + (a2 > b2 ? a2 : b2);
                float lowSurface = (a0 < b0 ? a0 : b0) + (a1 < b1 ? a1 : b1) + (a2 < b2 ? a2 : b2);
                float hx = Mathf.Max(Mathf.Abs(poMn.x), Mathf.Abs(poMx.x)), hy = Mathf.Max(Mathf.Abs(poMn.y), Mathf.Abs(poMx.y)), hz = Mathf.Max(Mathf.Abs(poMn.z), Mathf.Abs(poMx.z));
                float px = position.x, py = position.y, pz = position.z;
                return IsSmallShadow(CAT_PO, ShadowKeyPos(CAT_PO, px, py, pz), px, py, pz, Mathf.Sqrt(hx * hx + hy * hy + hz * hz) * s, py + topOffset, py + lowSurface, true, px, pz);
            }
            catch (Exception ex) { Loading.LogOnce("small shadows, Procedural Objects", ex); return false; }
        }

        // intersections, vehicles, parked cars
        public static void FinalizerObject() { objectShadowTicket = 0; }

        // text for panel and statistics: shadows removed per frame, per category
        static readonly int[] SMALL_SHADOW_CAT = { CAT_ROADS, CAT_NODES, CAT_BUILDINGS, CAT_VEHICLES, CAT_PARKED, CAT_TREES_S, CAT_TREES_M, CAT_TREES_L, CAT_PROP, CAT_DECAL, CAT_IMT, CAT_PO };
        public static string ShadowsText(float frames)
        {
            if (Settings.SmallShadowThreshold <= 0f || !Settings.Enabled) return "";
            long total = 0;
            string s = "";
            foreach (int c in SMALL_SHADOW_CAT)
            {
                total += shadowsRemovedCat[c];
                if (shadowsRemovedCat[c] > 0) s += (s != "" ? ", " : "") + NAMES[c] + " " + (shadowsRemovedCat[c] / frames).ToString("0");
            }
            string t = "\n   small shadows removed  " + (total / frames).ToString("0");   // [revision 15] on a line of its own
            if (s != "") t += "  (" + s + ")";
            if (!SmallShadowsActive && ShadowsState != "") t += " [" + ShadowsState + "]";
            return t;
        }

        // once per second (main thread): decides the pause for the next second and resets the counts
        public static void ShadowsSecond()
        {
            smallShadowsPaused = smallShadowFrames > 0 && smallShadowsEvaluated > 500L * smallShadowFrames && smallShadowsRemovedSec * 50 < smallShadowsEvaluated;
            smallShadowsProbe = smallShadowsPaused;
            smallShadowsEvaluated = 0; smallShadowsRemovedSec = 0; smallShadowFrames = 0;
            ClearShadowCounts();
        }

        static string ShadowsHeader()
        {
            string h = ";small_shadow_px;shadow_distance";
            foreach (int c in SMALL_SHADOW_CAT) h += ";" + KEYS[c] + "_shadow_removed";
            return h;
        }

        public static void ClearShadowCounts() { for (int i = 0; i < CATEGORY_COUNT; i++) shadowsRemovedCat[i] = 0; }

        // ================================================================== text, preview, files
        static int areaSeconds;
        // the other mods can hook in at any moment: looked at again every 10 seconds
        static void CheckOtherMods()
        {
            try { Patch.CheckAreas(); } catch (Exception ex) { AreasAllowed = false; Loading.LogOnce("other mods on areas", ex); }
            try { if (ViewTest.Allowed) Patch.CheckViewTest(); } catch (Exception ex) { ViewTest.Allowed = false; ViewTest.Ready = null; Loading.LogOnce("other mods on the view test", ex); }
        }

        public static void CloseSecond(float frames, bool writeLog)
        {
            if (++areaSeconds >= 10) { areaSeconds = 0; CheckOtherMods(); }
            if (!Active) { OverlayText = ""; return; }
            double msRaster = rastersDone > 0 ? ticksRaster * 1000.0 / Stopwatch.Frequency / rastersDone : 0;
            double msTest = Math.Max(0L, ticksTest) * 1000.0 / Stopwatch.Frequency / Math.Max(1f, frames);
            double msWait = ticksWait * 1000.0 / Stopwatch.Frequency / Math.Max(1f, frames);
            // [revision 15] text in sections, one item per line
            string s = Settings.RealOcclusion ? "OCCLUSION  ON (hides covered objects)" : "OCCLUSION  measuring only (nothing hidden)";
            if (Paused) s += "\n   PAUSED here: it would cost over 1 ms more than it saves (checked once per second)";
            if (AreasState != "") s += "\n   " + AreasState;
            // [revision 15] on screen only measured numbers: the cost of the checks (timed) and the saving of the last
            // A/B test. The saving estimate used by the automatic pause is not shown (it can be quite wrong)
            s += string.Format("\nMeasured cost: checks {0:0.00} ms + waiting for the buffer {1:0.00} ms per frame", msTest, msWait);
            string ab = MoreFpsBehaviour.LastAB;
            s += ab != "" ? "\n   " + ab : "\n   real saving: run an A/B test (camera still) to measure it";
            s += Settings.RealOcclusion ? "\nHidden per frame (hidden / in the game's view, time):" : "\nCovered per frame (covered / in the game's view, time):";
            for (int i = 0; i < CATEGORY_COUNT; i++)
            {
                if (tested[i] == 0 && skippedCache[i] == 0) continue;
                long n = Settings.RealOcclusion && Settings.OccCategory[i] ? hidden[i] : occluded[i];
                // percentage over ALL objects (checked + recently visible): stable with a still camera
                long totalNotHidden = tested[i] + skippedCache[i];
                bool real = Settings.RealOcclusion && Settings.OccCategory[i];
                s += string.Format("\n   {0}  {1:0}%  ({2:0} / {3:0}, {5:0.0} ms){4}", NAMES[i], 100.0 * n / Math.Max(1L, totalNotHidden), n / frames, totalNotHidden / frames,
                    Settings.RealOcclusion && !real ? "  [estimate only, not hidden]" : "", Math.Max(0L, ticksCat[i]) * 1000.0 / Stopwatch.Frequency / frames);
                if (i == CAT_ROADS && hiddenSurfaces > 0) s += string.Format("  +{0:0} surface only", hiddenSurfaces / frames);
                if (shadowOnly[i] > 0) s += string.Format("  +{0:0} shadow only", shadowOnly[i] / frames);
                if (i == CAT_AREAS) s += string.Format("\n      = {0:0} objects skipped without checks; near areas drawn one by one {1:0} / {2:0}", areaObjects / frames, nearAreasHidden / frames, nearAreas / frames);
            }
            int total = exactFrames + staleFrames + emptyFrames;
            int queue;
            lock (requests) queue = requests.Count;
            lock (toAnalyze) queue += toAnalyze.Count;
            string terrain = !Settings.TerrainOccluder ? "no" : (terrainReady ? (jobTerrain ? "yes" : (camBelowTerrain ? "not used now: camera below the ground" : "yes (not used now)")) : string.Format("preparing {0:0}%", 100.0 * terrainRowDone / TERRAIN_GRID));
            if (terrainReady && Settings.TerrainOccluder)
            {
                // excluded cells (NaN) within the near terrain radius around the camera
                float half = TERRAIN_GRID * TERRAIN_CELL * 0.5f;
                int ci0 = Math.Max(0, (int)((camPosWrite.x - TERRAIN_RADIUS + half) / TERRAIN_CELL)), ci1 = Math.Min(TERRAIN_GRID - 1, (int)((camPosWrite.x + TERRAIN_RADIUS + half) / TERRAIN_CELL));
                int cj0 = Math.Max(0, (int)((camPosWrite.z - TERRAIN_RADIUS + half) / TERRAIN_CELL)), cj1 = Math.Min(TERRAIN_GRID - 1, (int)((camPosWrite.z + TERRAIN_RADIUS + half) / TERRAIN_CELL));
                int cellsTotal = 0, excluded = 0;
                for (int j = cj0; j <= cj1; j++) for (int i = ci0; i <= ci1; i++) { cellsTotal++; if (float.IsNaN(terrainMin[j * TERRAIN_GRID + i])) excluded++; }
                terrain += string.Format(", {0:0}% cells excluded", cellsTotal > 0 ? 100.0 * excluded / cellsTotal : 0.0);
                terrain += string.Format(", fine cells {0} near the camera", fineDrawn);   // [revision 18]
                // [revision 28] state of the finer rule along roads
                int ra = refineRow;
                terrain += longNetworks ? ", finer rule along roads OFF (a terrain-cutting segment has a box wider than 320 m)"
                    : ra < TERRAIN_GRID ? string.Format(", refining along roads {0:0}%", 100.0 * ra / TERRAIN_GRID) : ", finer rule along roads on";
            }
            s += string.Format("\nShortcuts per frame:\n   outside the view (with shadow)  {0:0}\n   remembered hidden (camera still)  {3:0}\n   quick test  {4:0} of {5:0}\n   64 m cells  {1:0} checked, {2:0} objects hidden by their cell", outOfView / frames, cellsTested / frames, cellsUsed / frames, rememberedHidden / frames, cylindersUsed / frames, cylindersTested / frames);
            {
                // why the non-hidden objects are not hidden (per frame, all categories except terrain and blocks)
                string mv = "";
                for (int k = 0; k < REASON_COUNT; k++)
                {
                    long t = 0;
                    for (int c = 0; c < CATEGORY_COUNT; c++) if (c != CAT_TERRAIN && c != CAT_BLOCKS && c != CAT_AREAS) t += reasons[c * REASON_COUNT + k];
                    if (t > 0) mv += string.Format("\n   {0}  {1:0}", REASON_NAMES[k], t / frames);
                }
                if (mv != "") s += "\nNot hidden because (per frame):" + mv;
            }
            s += string.Format("\nCost:\n   tests {13:0.00} ms/frame   wait {12:0.00} ms/frame{14}\n   buffer {8}x{9} on {10} cores: {11:0.0} ms   (exact {0:0}%, stale {1:0}%)" +
                "\nOccluders:\n   boxes {2}, polygons {3}\n   building shapes {4} (queued {5}, from disk {16}, unreadable {6}, no LOD {15}, invisible or see-through {17})\n   terrain: {7}",
                total > 0 ? 100.0 * exactFrames / total : 0, total > 0 ? 100.0 * staleFrames / total : 0, Occluders, Polygons, analyzedCount, queue, unreadableCount,
                terrain, W, H, CoreCount, msRaster, msWait, msTest, cameraHooked ? "" : "   WARNING: camera hook missing", noLod, fromCache, nonOccluders);
            if (buffersReused + buffersComputed > 0)
                s += string.Format("\n   buffer reused (nothing changed): {0:0}% of frames", 100.0 * buffersReused / (buffersReused + buffersComputed));
            // [revision 9] Procedural Objects acting as occluders
            if (PoState != "") s += "\n   " + PoState;
            else if (PoScan != null)
                s += !Settings.PoOccluders ? "\n   PO occluders off"
                    : string.Format("\n   PO occluders {0} (in this view {1})\n      large PO found {2}, waiting or analysing {3}, shapes analysed {4}, from disk {5}; {6:0.00} ms CPU per buffer",
                        PoRegistered, PoInBuffer, PoCandidates, PoWaiting + PoShapeQueue(), poAnalyzed, poFromCache,
                        Interlocked.Read(ref rasterPoTicks) * 1000.0 / Stopwatch.Frequency / Math.Max(1, rastersDone));
            buffersReused = 0; buffersComputed = 0;
            OverlayText = s;
            if (writeLog) Log(frames, msRaster, msTest, msWait, total);
            // list of the non-hidden objects of a frame, every 10 s (only with diagnostics): not_hidden_objects.csv
            try
            {
                if (list != null && currentFrame > listFrame)
                {
                    if (listRows > 0)
                    {
                        string f = Path.Combine(Settings.DataFolder(), "not_hidden_objects.csv");
                        File.WriteAllText(f, "category;reason;x;y;z;radius;distance;rect_w;rect_h;open_px;note;cam " + camPosWrite.x.ToString("0") + " " + camPosWrite.y.ToString("0") + " " + camPosWrite.z.ToString("0") + "\n" + list.ToString());
                        if (!marginsWritten) { marginsWritten = true; try { WriteMargins(); } catch (Exception) { } }
                    }
                    list = null; listRows = 0;
                }
                if (Settings.Diagnostics && areaSeconds == 5 && list == null)
                {
                    list = new System.Text.StringBuilder();
                    listRows = 0;
                    listFrame = RenderFrame() + 3;
                }
            }
            catch (Exception ex) { Loading.LogOnce("statistics, second", ex); }
            Clear();
            Interlocked.Exchange(ref ticksRaster, 0); Interlocked.Exchange(ref rastersDone, 0);
            Interlocked.Exchange(ref rasterClearTicks, 0); Interlocked.Exchange(ref rasterBuildingsTicks, 0); Interlocked.Exchange(ref rasterTerrainTicks, 0); Interlocked.Exchange(ref rasterMergeTicks, 0); Interlocked.Exchange(ref rasterPoTicks, 0);
            Interlocked.Exchange(ref rasterPyramidTicks, 0); Interlocked.Exchange(ref rasterPhase1Ticks, 0); Interlocked.Exchange(ref rasterWakeTicks, 0); Interlocked.Exchange(ref rasterWakeMaxTicks, 0);

            RefreshPreviews();
        }

        // buffer preview: gray = something that occludes (light near, dark far; the buffer contains the depth
        // along the camera axis, in meters), black = empty.
        // Overlay (Ctrl+Shift+Alt+L): the same buffer full screen over the game, transparent where it occludes (red terrain,
        // blue buildings, yellow Procedural Objects [revision 27]), to check that the occlusion view matches the game view.
        public static bool Overlay;
        public static Texture2D PreviewOverlay;
        static Color32[] pxPreview, pxOverlay;

        public static void RefreshPreviews()
        {
            if (!(Settings.Statistics || Overlay)) return;
            if (Time.realtimeSinceStartup < nextPreview || !readValid || pyramidRead == null) return;
            nextPreview = Time.realtimeSinceStartup + (Overlay ? 0.1f : 0.5f);
            float[] d = pyramidRead[0];
            int n = W * H;
            if (Settings.Statistics && Preview != null && Preview.width == W)
            {
                if (pxPreview == null || pxPreview.Length != n) pxPreview = new Color32[n];
                for (int i = 0; i < n && i < d.Length; i++)
                {
                    // gray by distance (near light, far dark): the shapes of the buildings can be told apart
                    float v = d[i];
                    byte g = v >= float.MaxValue ? (byte)0 : (byte)Mathf.Clamp(255f - v / TERRAIN_RADIUS * 225f, 30f, 255f);
                    pxPreview[i] = new Color32(g, g, g, 255);
                }
                Preview.SetPixels32(pxPreview);
                Preview.Apply();
            }
            if (Overlay)
            {
                if (PreviewOverlay == null || PreviewOverlay.width != W || PreviewOverlay.height != H)
                {
                    PreviewOverlay = new Texture2D(W, H, TextureFormat.RGBA32, false);
                    PreviewOverlay.filterMode = FilterMode.Point;
                }
                if (pxOverlay == null || pxOverlay.Length != n) pxOverlay = new Color32[n];
                // [revision 27] colour by type of the closest occluder: red terrain, blue buildings, yellow Procedural
                // Objects. Until the first calculation with the overlay on (at most 15 frames), all red as before.
                byte[] tp = typesReadValid ? typeRead : null;
                if (tp != null && tp.Length < n) tp = null;
                for (int i = 0; i < n && i < d.Length; i++)
                {
                    if (d[i] >= float.MaxValue) { pxOverlay[i] = new Color32(0, 0, 0, 0); continue; }
                    int ti = tp != null ? tp[i] : 1;
                    pxOverlay[i] = ti == 2 ? new Color32(40, 110, 255, 120) : ti == 3 ? new Color32(255, 210, 0, 120) : new Color32(255, 30, 30, 110);
                }
                PreviewOverlay.SetPixels32(pxOverlay);
                PreviewOverlay.Apply();
            }
        }

        static void Log(float n, double msRaster, double msTest, double msWait, int total)
        {
            try
            {
                if (occFile == null)
                {
                    string folder = Settings.DataFolder();
                    Directory.CreateDirectory(folder);
                    occFile = Path.Combine(folder, "occlusion_log_v8.csv");   // [revision 9] v8: Procedural Objects occluders at the end
                    if (!File.Exists(occFile))
                    {
                        string hd = "time;real";
                        for (int i = 0; i < CATEGORY_COUNT; i++) hd += ";" + KEYS[i] + "_covered;" + KEYS[i] + "_hidden;" + KEYS[i] + "_shadowonly;" + KEYS[i] + "_tested;" + KEYS[i] + "_cached;" + KEYS[i] + "_ms";
                        File.AppendAllText(occFile, hd + ";exact_pct;stale_pct;boxes;polygons;shapes;terrain;buffer;cores;raster_ms;wait_ms;tests_ms;cam_x;cam_y;cam_z;remembered_hidden;outside_view;area_objects;buffer_reused_pct;world_changes;screen_changes;change_batches;view_changes"
                            // [revision 5] per buffer calculation: CPU ms summed over the cores per phase; r_phase1_wall = wall-clock
                            // time up to the end of phase 1; r_wake = average delay (and maximum in the second) between the start and the
                            // start of a core; then per frame: objects hidden by their cell, cells tested
                            + ";r_clear_cpu_ms;r_buildings_cpu_ms;r_terrain_cpu_ms;r_merge_cpu_ms;r_pyramid_ms;r_phase1_wall_ms;r_wake_avg_ms;r_wake_max_ms;cell_hidden;cells_checked;second_views"
                            // [revision 6] per frame: objects (or volumes) resolved by the cylinder test, and how many tests
                            + ";quick_hidden;quick_tried"
                            // [revision 7] small shadows: threshold (px), game shadow distance (m, 0 = rule not
                            // active), shadows removed per frame per category
                            + ShadowsHeader()
                            // [revision 8] per-object cost used by the pause (us), fixed part of the draw time (ms),
                            // average balance of the second (ms per frame); then, for checking outside the game: base cost
                            // (drawCost), raw slope and its error, weighted on/off pairs, 1 = slope used,
                            // managers + camera time and objects drawn per frame (moving averages), camera
                            // time, 1 = occlusion paused
                            + ";draw_cost_slope_us;draw_cost_intercept_ms;est_saving_ms;est_cost_ms"
                            + ";draw_cost_basic_us;slope_raw_us;slope_err_us;slope_pairs;slope_used;render_ms;drawn_objects;camera_ms;paused"
                            // [revision 9] Procedural Objects as occluders: CPU ms per calculation (sum over the cores), occluders
                            // registered, occluders drawn in the last buffer, large POs found, shapes pending
                            + ";r_po_cpu_ms;po_occluders;po_in_buffer;po_large;po_pending\n");
                    }
                }
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                string r = DateTime.Now.ToString("HH:mm:ss") + ";" + (Settings.RealOcclusion ? "1" : "0");
                for (int i = 0; i < CATEGORY_COUNT; i++)
                    r += ";" + (occluded[i] / n).ToString("0", ci) + ";" + (hidden[i] / n).ToString("0", ci) + ";" + (shadowOnly[i] / n).ToString("0", ci) + ";" + (tested[i] / n).ToString("0", ci)
                       + ";" + (skippedCache[i] / n).ToString("0", ci) + ";" + (Math.Max(0L, ticksCat[i]) * 1000.0 / Stopwatch.Frequency / n).ToString("0.00", ci);
                Vector3 c = camPosWrite;
                r += ";" + (total > 0 ? 100.0 * exactFrames / total : 0).ToString("0", ci) + ";" + (total > 0 ? 100.0 * staleFrames / total : 0).ToString("0", ci)
                    + ";" + Occluders + ";" + Polygons + ";" + analyzedCount + ";" + (jobTerrain ? "1" : "0") + ";" + W + "x" + H + ";" + CoreCount
                    + ";" + msRaster.ToString("0.00", ci) + ";" + msWait.ToString("0.00", ci) + ";" + msTest.ToString("0.00", ci)
                    + ";" + c.x.ToString("0", ci) + ";" + c.y.ToString("0", ci) + ";" + c.z.ToString("0", ci);
                int ctNow = Thread.VolatileRead(ref totalChanges);
                r += ";" + (rememberedHidden / n).ToString("0", ci) + ";" + (outOfView / n).ToString("0", ci) + ";" + (areaObjects / n).ToString("0", ci)
                    + ";" + (reusesLog + computationsLog > 0 ? 100.0 * reusesLog / (reusesLog + computationsLog) : 0).ToString("0", ci) + ";" + (ctNow - changesLogBefore).ToString(ci);
                // per second: changes touching the screen, groups of changes (stamps), view version changes
                r += ";" + (screenChanges - screenLogBefore).ToString(ci) + ";" + (stamp - stampsLogBefore).ToString(ci) + ";" + viewsLog.ToString(ci);
                screenLogBefore = screenChanges; stampsLogBefore = stamp; viewsLog = 0;
                changesLogBefore = ctNow; reusesLog = 0; computationsLog = 0;
                {
                    double k = 1000.0 / Stopwatch.Frequency / Math.Max(1, rastersDone);
                    r += ";" + (Interlocked.Read(ref rasterClearTicks) * k).ToString("0.00", ci) + ";" + (Interlocked.Read(ref rasterBuildingsTicks) * k).ToString("0.00", ci)
                        + ";" + (Interlocked.Read(ref rasterTerrainTicks) * k).ToString("0.00", ci) + ";" + (Interlocked.Read(ref rasterMergeTicks) * k).ToString("0.00", ci)
                        + ";" + (Interlocked.Read(ref rasterPyramidTicks) * k).ToString("0.00", ci) + ";" + (Interlocked.Read(ref rasterPhase1Ticks) * k).ToString("0.00", ci)
                        + ";" + (Interlocked.Read(ref rasterWakeTicks) * k / Math.Max(1, CoreCount)).ToString("0.000", ci)
                        + ";" + (Interlocked.Read(ref rasterWakeMaxTicks) * 1000.0 / Stopwatch.Frequency).ToString("0.000", ci)
                        + ";" + (cellsUsed / n).ToString("0", ci) + ";" + (cellsTested / n).ToString("0", ci);
                }
                // per second: frames in which the game prepared a second view (thumbnails, photos)
                r += ";" + secondsLog.ToString(ci); secondsLog = 0;
                r += ";" + (cylindersUsed / n).ToString("0", ci) + ";" + (cylindersTested / n).ToString("0", ci);
                r += ";" + Settings.SmallShadowThreshold.ToString(ci) + ";" + (SmallShadowsActive ? smallShadowDist : 0f).ToString("0", ci);
                foreach (int oc in SMALL_SHADOW_CAT) r += ";" + (shadowsRemovedCat[oc] / n).ToString("0", ci);
                {
                    double us = 1e6 / Stopwatch.Frequency, ms = 1000.0 / Stopwatch.Frequency;
                    double cU = lastObjectCost > 0f ? lastObjectCost : Math.Max(0f, drawCost);
                    r += ";" + (cU * us).ToString("0.000", ci) + ";" + ((DrawCostEstimate.AverageY - cU * DrawCostEstimate.AverageX) * ms).ToString("0.00", ci)
                        + ";" + (logBalances > 0 ? logSaving / logBalances * ms : 0).ToString("0.00", ci) + ";" + (logBalances > 0 ? logCost / logBalances * ms : 0).ToString("0.00", ci)
                        + ";" + (Math.Max(0f, drawCost) * us).ToString("0.000", ci) + ";" + (DrawCostEstimate.Slope * us).ToString("0.000", ci)
                        + ";" + (DrawCostEstimate.SlopeError * us).ToString("0.000", ci) + ";" + DrawCostEstimate.PairWeight.ToString("0.0", ci) + ";" + (lastFromSlope ? "1" : "0")
                        + ";" + (DrawCostEstimate.AverageY * ms).ToString("0.00", ci) + ";" + DrawCostEstimate.AverageX.ToString("0", ci)
                        + ";" + (logCameraCount > 0 ? logCameraTicks * ms / logCameraCount : 0).ToString("0.00", ci) + ";" + (Paused ? "1" : "0");
                    logSaving = 0; logCost = 0; logBalances = 0; logCameraTicks = 0; logCameraCount = 0;
                }
                r += ";" + (Interlocked.Read(ref rasterPoTicks) * 1000.0 / Stopwatch.Frequency / Math.Max(1, rastersDone)).ToString("0.000", ci)
                    + ";" + PoRegistered.ToString(ci) + ";" + PoInBuffer.ToString(ci) + ";" + PoCandidates.ToString(ci) + ";" + (PoWaiting + PoShapeQueue()).ToString(ci);
                File.AppendAllText(occFile, r + "\n");
            }
            catch (Exception ex) { Loading.LogOnce("occlusion log file", ex); }
        }
    }
    // ==== [revision 8] ESTIMATE-START (numbers only, no Unity: the same class can be tested outside the game)
    // REAL cost, on the main thread, of an object that occlusion hides. drawCost sees only the time of the
    // game managers per object; the rest (Unity culling, submitting draws, shadow passes) is in the
    // camera draw, which however also has a large fixed part (terrain, water, sky, merged models of the
    // distant squares): dividing it by the drawn objects inflates the cost in high views.
    // Here the frames that the automatic pause already produces by itself are used: every time occlusion turns off or
    // on (entering the pause, per-second test, resume, buffer not arrived) there are two frames in a row with the same view,
    // one with h hidden objects and one with zero. The difference of the measured time (managers without our checks +
    // camera) is -cost x h: the fixed part cancels out. Least-squares line through the origin on the differences,
    // with a memory of about 64 pairs; every residual is clamped (a game hitch does not move the estimate); the noise
    // is measured on the frame pairs without state changes. The slope is used only if the error is
    // small, if it is recent and if the camera is still in a view similar to the one where it was measured
    // (height, tilt, area); otherwise drawCost stays, as before. Clamped between 0.5 and 4 times drawCost.
    public static class DrawCostEstimate
    {
        const double MEMORY = 64.0;
        const int MIN_HIDDEN_CHANGE = 200;
        const float EXPIRY = 300f;
        const double LIM_NOISE = 2.0, LIM_EFFECT = 0.25;
        static bool hasPrev, hasAnchor;
        static int prevFrame, prevHiddenCount, prevState;
        static double prevCameraTime, regressionSumXX, regressionSumXY, noise = -1.0;
        static float prevPosX, prevPosY, prevPosZ, prevForwardX, prevForwardY, prevForwardZ, anchorX, anchorY, anchorZ, anchorForwardY, anchorTime;
        public static double PairWeight, Slope, SlopeError, AverageY, AverageX;
        public static bool Used;

        public static void Clear()
        {
            hasPrev = false; hasAnchor = false; regressionSumXX = 0.0; regressionSumXY = 0.0; noise = -1.0;
            PairWeight = 0.0; Slope = 0.0; SlopeError = 0.0; AverageY = 0.0; AverageX = 0.0; Used = false;
        }

        // measurements of frame f (times in ticks): y = managers (without our checks) + camera, x = objects
        // drawn inside the managers, h = objects really hidden as the balance counts them (zero with
        // occlusion off), state = things that change the drawing without going through h (size culling
        // pause, small shadows, mode), then position and direction of the camera of that frame
        public static void Sample(int f, bool valid, double y, int x, int h, int stateNow,
            float px, float py, float pz, float fx, float fy, float fz, float drawCostTicks, float now, double tickMs)
        {
            if (!valid) { hasPrev = false; return; }
            if (AverageY <= 0.0) { AverageY = y; AverageX = x; }
            else { AverageY += (y - AverageY) * 0.02; AverageX += (x - AverageX) * 0.02; }
            if (hasPrev && prevFrame == f - 1 && prevState == stateNow)
            {
                double dx = px - prevPosX, dyy = py - prevPosY, dz = pz - prevPosZ;
                double d2 = dx * dx + dyy * dyy + dz * dz, dot = fx * prevForwardX + fy * prevForwardY + fz * prevForwardZ;
                double q = Math.Abs(py), dy = y - prevCameraTime;
                int dh = h - prevHiddenCount, absDh = dh < 0 ? -dh : dh;
                if (noise < 0.0) noise = tickMs;
                // the camera may have moved a little between the two frames (movement in progress), not jumped elsewhere
                double lm = 5.0 + 0.05 * q;
                bool comparable = d2 <= lm * lm && dot >= 0.995;
                int hMin = h < prevHiddenCount ? h : prevHiddenCount;
                if (comparable && hMin * 20 <= absDh && absDh >= MIN_HIDDEN_CHANGE)
                {
                    // useful pair: in one of the two frames there was (almost) nothing hidden (pause, per-second test,
                    // resume, buffer not arrived), in the other at least 200 objects
                    if (hasAnchor && !IsNear(px, py, pz, fy)) { regressionSumXX = 0.0; regressionSumXY = 0.0; PairWeight = 0.0; }   // other view: from scratch
                    double b = 2.0 * drawCostTicks;
                    if (PairWeight > 0.0) b = Math.Min(6.0 * drawCostTicks, Math.Max(0.25 * drawCostTicks, Slope));
                    // residual compared to what is expected, clamped: noise + a part of the expected effect
                    double r = dy + b * dh, lim = LIM_NOISE * noise + LIM_EFFECT * b * absDh;
                    if (r > lim) r = lim; else if (r < -lim) r = -lim;
                    double k = 1.0 - 1.0 / MEMORY;
                    regressionSumXX = regressionSumXX * k + (double)dh * dh;
                    regressionSumXY = regressionSumXY * k + dh * (b * dh - r);
                    PairWeight = PairWeight * k + 1.0;
                    Slope = regressionSumXY / regressionSumXX;
                    hasAnchor = true; anchorX = px; anchorY = py; anchorZ = pz; anchorForwardY = fy; anchorTime = now;
                }
                else if (comparable)
                {
                    // no state change: the difference is noise (also the part due to movement, which weighs
                    // the same on the useful pairs). A hitch counts at most 5 times the noise.
                    double a = Math.Abs(dy);
                    if (a > noise * 5.0) a = noise * 5.0;
                    noise += (a - noise) * 0.05;
                }
                if (regressionSumXX > 0.0) SlopeError = 1.25 * noise / Math.Sqrt(regressionSumXX);
            }
            hasPrev = true; prevFrame = f; prevHiddenCount = h; prevState = stateNow; prevCameraTime = y;
            prevPosX = px; prevPosY = py; prevPosZ = pz; prevForwardX = fx; prevForwardY = fy; prevForwardZ = fz;
        }

        // view similar to that of the last pairs: height between 0.6 and 1.6 times, tilt within about ten
        // degrees, no farther than 300 m (or twice the height)
        static bool IsNear(float px, float py, float pz, float fy)
        {
            double qa = Math.Max(20.0, Math.Abs(anchorY)), q = Math.Max(20.0, Math.Abs(py));
            if (q < qa * 0.6 || q > qa * 1.6 || Math.Abs(fy - anchorForwardY) > 0.17) return false;
            double dx = px - anchorX, dz = pz - anchorZ, lim = Math.Max(300.0, 2.0 * qa);
            return dx * dx + dz * dz <= lim * lim;
        }

        // cost (ticks) of a hidden object to use in the balance for the given view; Used says where it comes from
        public static float Cost(float px, float py, float pz, float fy, float drawCostTicks, float now)
        {
            Used = false;
            if (!hasAnchor || PairWeight < 4.0 || regressionSumXX <= 0.0 || now - anchorTime > EXPIRY || SlopeError > 0.25 * drawCostTicks || !IsNear(px, py, pz, fy)) return drawCostTicks;
            Used = true;
            return (float)Math.Min(4.0 * drawCostTicks, Math.Max(0.5 * drawCostTicks, Slope));
        }
    }
    // ==== [revision 8] ESTIMATE-END
}
