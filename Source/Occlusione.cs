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
//    to the bottom of the object: see OmbraSuolo.cs and BaseSuolo.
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
        public const int CAT_PROP = 0, CAT_DECAL = 1, CAT_IMT = 2, CAT_STRADE = 3, CAT_NODI = 4, CAT_EDIFICI = 5,
            CAT_CITTADINI = 6, CAT_VEICOLI = 7, CAT_PARCHEGGIATI = 8, CAT_ALBERI_P = 9, CAT_ALBERI_M = 10, CAT_ALBERI_G = 11, CAT_PO = 12, CAT_TERRENO = 13, CAT_BLOCCHI = 14, CAT_AREE = 15;
        public const int NCAT = 16;
        public static readonly string[] NOMI = { "props", "decals", "IMT", "roads", "intersections", "buildings", "citizens", "vehicles", "parked vehicles", "small trees", "medium trees", "large trees", "Procedural Objects", "terrain and water", "distant blocks", "whole areas" };
        public static readonly string[] CHIAVI = { "props", "decals", "imt", "roads", "intersections", "buildings", "citizens", "vehicles", "parked", "trees_small", "trees_medium", "trees_large", "po", "terrain", "blocks", "areas" };

        static readonly int[] RIS_W = { 256, 384, 512 };
        static readonly int[] RIS_H = { 144, 216, 288 };
        public static int W = 256, H = 144;

        const float RAGGIO = 1200f;          // buildings: all of them as occluders up to here
        const float RAGGIO_MAX = 19000f;     // beyond RAGGIO, up to the whole map: only those large enough on screen
                                             // (the game draws buildings up to 20 km: beyond that they must not occlude)
        const float PIXEL_MIN_LONTANI = 2f;  // minimum size (calculation pixels) of a distant building to count
        const float RAGGIO_TERRENO = 3000f;
        public const float LUCE = 30f;       // at night: range of the lights (street lights, headlights, building lights)
        public const float EFFETTI = 40f;    // effects that are not lights (smoke, fountains...): always
        const float OMBRA_MAX = 250f;        // maximum length considered for a shadow
        const int ATTESA_MAX_MS = 40;

        public static volatile bool Attiva;

        // ------------------------------------------------------------------ buffer
        static float[][] pirL, pirS;           // pyramids: reading (main thread) / writing (cores)
        static float[][] pirMinL, pirMinS;     // minimum pyramids (to say "visible" right away)
        static int[] livW, livH;
        static float[][] privati;              // a complete buffer per core (phase 1)
        // [revision 27] overlay by occluder type (Ctrl+Shift+Alt+L), only while it is on: each core keeps a copy of its buffer
        // after the buildings and one after the Procedural Objects; the merge says, pixel by pixel, which of the three
        // (terrain, building, PO) is the closest. tipoL/tipoS: 0 empty, 1 terrain, 2 building, 3 PO (reading / writing, as the pyramids)
        static float[][] privEdi, privOgg, jPrivEdi, jPrivOgg;
        static byte[] tipoL, tipoS;
        static bool tipiL, tipiS, jTipi;
        static LocalRaster[] locali;
        static float[] vpL = new float[16], vpS = new float[16];
        static float projXL, projYL, projXS, projYS;
        static float nearL, nearS, vvNear;   // [revision 22] near plane of the occluders (OccCore.nearOcc) of the buffer being read / being computed / of the view
        static Vector3 camL, camS, fwdL, fwdS;
        static bool letturaValida;
        static int frameLettura = -1;          // frame for which the reading is EXACT

        // ------------------------------------------------------------------ work of the cores
        public static int NumeroCore;
        static Thread[] threads;
        static AutoResetEvent[] segnali, segnali2;
        static ManualResetEvent fatto = new ManualResetEvent(false);
        static volatile bool lavoroFinito, inCorso;
        static volatile int generazione;
        static int fase1, fase2;
        static int rigaEdifici, rigaTerreno, rigaTerreno4, rigaPo;
        static float jFocale;   // calculation pixels per meter at 1 m distance (vertical axis)
        // [revision 22] radius around the camera that contains the part of the view cut by the near plane
        // (depth up to the near plane, inside the screen). An occluder made of INTERIOR boxes whose real model
        // reaches in here does not occlude: the game does not draw the cut wall, you see inside (and through) the building,
        // while the interior box, farther than the plane, would still occlude.
        static float jRaggioVicino = 1.5f;
        static int frameLavoro = -1;
        static bool lavoroEsatto;              // false = started from Update (fallback): camera not final
        static long inizioLavoro, ticksRaster, ticksAttesa;
        static int rasterFatti;
        static int[] scatoleCore, poligoniCore, poCore;
        public static int Ostacoli, Poligoni;
        // [revision 5] calculation times per phase (CPU ticks summed over all cores, except where stated), for the log
        static long rtPulizia, rtEdifici, rtTerreno, rtFusione, rtPiramide, rtSveglia, rtFase1, rtPo;
        static long rtSvegliaMax;
        // the 5 planes of the calculation view pyramid (a, b, c, d, length of (a,b,c)): inside if a*x+b*y+c*z+d >= 0
        static readonly float[] jPiani = new float[25];

        static void PianiVista()
        {
            float[] m = vpS, P = jPiani;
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

        static float MaxNorma2(float[] sc, float r2)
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
        static float RaggioScatole(OccInfo oi)
        {
            float r2 = MaxNorma2(oi.vicino, 0f);
            r2 = MaxNorma2(oi.lontano, r2);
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
        static int jW, jH;
        static float jCamX, jCamY, jCamZ;
        static bool jTerreno;
        static float jPianta, jAltezza;
        static float jFwdX, jFwdY, jFwdZ;
        static Building[] jEdifici;
        static ushort[] jGriglia;
        static int jRes; static float jCella;

        // ------------------------------------------------------------------ building shape (per type)
        sealed class OccInfo
        {
            public float[] vicino;     // local boxes (6 values each) from the model
            public float[] lontano;    // boxes also valid with the LOD (intersection), null = none
            public float lod;          // distance beyond which the game can use the LOD
            public BuildingInfo info;  // to reread m_minLodDistance live
            public bool fallback;      // unreadable model: box reduced by the limits
            public float mnx, mny, mnz, mxx, mxy, mxz;
            public float raggio;       // [revision 5] sphere around the position that contains all the boxes (0 = to be computed)
            public float interno = -1f; // [revision 24] % of the found interior covered by the boxes (diagnostics only; -1 = unknown)
        }
        sealed class Analysis
        {
            public int idx;
            public Vector3[] v1; public int[] t1;
            public Vector3[] v2; public int[] t2;
            public OccInfo oi;
            public int gen;
            public string nome;
            public bool soloLod;
            public List<Vector3[]> varV = new List<Vector3[]>();   // sub-models with conditions (variants), already moved
            public List<int[]> varT = new List<int[]>();
            public List<int[]> varF = new List<int[]>();           // conditions: required, forbidden, required2, forbidden2
        }
        static readonly OccInfo VUOTO = new OccInfo();
        static OccInfo[] infoOcc = new OccInfo[65536];
        static bool[] richiesto = new bool[65536];
        static readonly Queue<int> richieste = new Queue<int>();
        static readonly Queue<Analysis> daAnalizzare = new Queue<Analysis>();
        static readonly AutoResetEvent segnaleAnalisi = new AutoResetEvent(false);
        static int analizzati, illeggibili, senzaLod;
        static volatile int genForme;

        // ------------------------------------------------------------------ terrain
        const int TG = 270;
        const float TCELLA = 64f;
        static float[] terrMin = new float[TG * TG];  // (terrMin4 starts empty: see Avvia)
        const int TG4 = (TG + 3) / 4;                    // 4 x 4 cells (256 m) for distant terrain
        static float[] terrMin4 = new float[TG4 * TG4];
        // [revision 18] fine level near the camera: 4 x 4 sub-cells of 16 m for every 64 m cell, each with
        // ITS OWN minimum (edge nodes included). Always written and removed together with the parent cell, under the same lock.
        // Used only where the game draws the terrain with vertices every 16 m or less (see jRaggioFine).
        const int FG = TG * 4;
        const float FCELLA = TCELLA / 4f;
        const float RAGGIO_FINE = 512f;      // half side of the square around the camera
        const float SOGLIA_FINE = 2f;        // sub-cell drawn only if it exceeds the parent cell by this much
        static float[] terrFine = new float[FG * FG];
        static float jRaggioFine;            // 0 = fine level off in this calculation
        static int rigaFine, fineLav, fineDisegnate;

        // coarse cell = minimum of the 16 fine cells; if one is cut (tunnel, underpass) the coarse cell does not count
        // [revision 3] returns true if the value of the coarse cell changed
        static bool AggiornaCella4(int i, int j)
        {
            int I = i / 4, J = j / 4;
            float mn = float.MaxValue;
            for (int b = J * 4; b < Math.Min(TG, J * 4 + 4); b++)
                for (int a = I * 4; a < Math.Min(TG, I * 4 + 4); a++)
                {
                    float q = terrMin[b * TG + a];
                    if (float.IsNaN(q)) { mn = float.NaN; break; }
                    if (q < mn) mn = q;
                }
            float prima = terrMin4[J * TG4 + I];
            terrMin4[J * TG4 + I] = mn;
            return !(prima == mn || (float.IsNaN(prima) && float.IsNaN(mn)));
        }
        static bool terrPronto;
        static int terrRiga;

        // ------------------------------------------------------------------ frame state
        static int frameModo = -1, modo;       // 0 nothing, 1 exact, 2 old buffer with a still camera
        static bool attesoFrame;
        static int frameSotterraneo = -1;
        static bool cameraAgganciata;
        public static bool SoloOmbraAttiva;    // set while drawing an object to be shown only as a shadow
        public static bool SoloCorsieAttiva;   // covered segment but with visible props: the road is not drawn, only the props
        public static int Figli;               // >0 while drawing a prop/tree inside a segment (it must be drawn)
        static long superficiNascoste;
        public static int AlberiPiccoli, AlberiValutati, RetiPiccole, RetiValutate;
        static bool[] segPiccolo = new bool[65536], nodoPiccolo = new bool[65536];
        static bool[] alberoPiccolo = new bool[1 << CACHE_BIT];

        // ---- objects too small on screen (before occlusion: it costs very little and removes work)
        // Networks: what counts is the CROSS-SECTION (width or height, the larger), not the length: a 30 cm curb seen from
        // far away is a line below one pixel even if it is 100 m long. Lane props enter the calculation if the game
        // draws them; at night networks with lights are never skipped (street lights are seen from far away).
        static bool RetePiccola(RenderManager.CameraInfo ci, bool nodo, ushort id, Bounds b0, NetInfo info, int infoIdx)
        {
            float soglia = Settings.SogliaReti;
            if (soglia <= 0f || !Settings.Attivo || Cull.Sospeso || (object)info == null || ci == null) return false;
            Cull.Prepara(ci);
            RetiValutate++;
            NetworkBounds l = Limiti(info, infoIdx);
            float sup, giu;
            // [fable_mesh] tree chosen for the stretch and fences at the edges: they count in the cross-section
            float altoS = l.alto, ragS = l.rag;
            Bounds b = nodo ? ScatolaVera(b0, info, l, out sup, out giu) : ScatolaSegmento(id, b0, info, infoIdx, out sup, out altoS, out ragS);
            float d2 = Cull.SqrDistanza(b, Cull.camPos);
            if (d2 < 1f) return false;
            float dist = Mathf.Sqrt(d2);
            float sezione = SezioneVera(info, l);
            if (l.alto > 0f && dist < info.m_maxPropDistance + 20f)
            {
                if (SimulationManager.instance.m_isNightTime && l.luci) return false;
                sezione = Mathf.Max(sezione, Mathf.Max(altoS, 2f * ragS));
            }
            if (l.particelle && dist < info.m_maxPropDistance + 20f) return false;
            bool[] prima = nodo ? nodoPiccolo : segPiccolo;
            float f = prima[id] && Settings.Isteresi ? 1.25f : 1f;
            bool piccola = sezione / dist * Cull.focale < soglia * f;
            // [revision 36] the node also draws the models of its arms: they are measured only when the node would be skipped
            if (piccola && nodo) piccola = SezioneBracci(id, infoIdx, sezione) / dist * Cull.focale < soglia * f;
            prima[id] = piccola;
            if (piccola) RetiPiccole++;
            return piccola;
        }

        // [revision 36] largest cross-section among the node's own and its arms with another network (see UnisciBracci)
        static float SezioneBracci(ushort id, int infoIdx, float sezione)
        {
            NetManager nm = NetManager.instance;
            NetNode[] nb = nm.m_nodes.m_buffer;
            NetSegment[] sb = nm.m_segments.m_buffer;
            for (int i = 0; i < 8; i++)
            {
                ushort sg = nb[id].GetSegment(i);
                if (sg == 0 || sb[sg].m_infoIndex == infoIdx) continue;
                NetInfo q = sb[sg].Info;
                if ((object)q != null) sezione = Mathf.Max(sezione, SezioneVera(q, Limiti(q, sb[sg].m_infoIndex)));
            }
            return sezione;
        }

        // cross-section of a network: width of the models and their vertical THICKNESS. Not the height of the box: on a
        // slope the box of a segment is as tall as the height difference between its ends (10 m over 100 m at 10%), and an
        // 8 m wide road came out "10 m tall" and never disappeared from far away
        static float SezioneVera(NetInfo info, NetworkBounds l)
        {
            float larg = l.haMesh ? 2f * l.meshLarg : 2f * info.m_halfWidth;
            float spess = l.haMesh ? l.meshMax - l.meshMin : info.m_maxHeight - info.m_minHeight;
            return Mathf.Max(larg, spess);
        }

        // light of the frame
        static bool ombreAttive, notte;
        static bool ombreIgnote;   // shadows on but light not found or grazing sun: unknown direction
        static float ombraX, ombraZ, distOmbre;

        // statistics
        static long[] testati = new long[NCAT], occlusi = new long[NCAT], nascosti = new long[NCAT], soloOmbra = new long[NCAT];
        static long ticksTest;
        static int contaTest;
        static long[] ticksCat = new long[NCAT];
        static long[] saltatiCache = new long[NCAT];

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
        static long tFuoriCampione, fuoriInizio;
        static long Inizio() { return (++contaTest & 15) == 0 ? InizioCampione() : 0; }
        static long InizioCampione() { fuoriInizio = tFuoriCampione; return Stopwatch.GetTimestamp(); }
        static void Fine(long t0, int cat)
        {
            if (t0 == 0) return;
            long grezzo = Stopwatch.GetTimestamp() - t0 - (tFuoriCampione - fuoriInizio);
            long d = (long)Math.Round((grezzo - TickOrologio()) * 16.0);
            ticksTest += d; ticksCat[cat] += d; tTestF += d;
            if (dentroGestore) tTestInF += d;
        }

        // ---- measurements for the TIMED automatic pause: per frame, time of the game managers' draws (buildings,
        // networks, props, trees, vehicles, citizens), time of our checks and of the wait, number of objects passed.
        // [revision 2] Checks and waits that happen OUTSIDE the managers (whole areas, distant blocks, terrain,
        // Procedural Objects) are not inside tGestF: for the draw cost only those that happened inside are subtracted
        // (tTestInF, tAttInF) and only the objects passed inside the managers (chiamateF) and those really
        // skipped there (fSaltatiIn) are counted. For the cost/saving balance the totals remain (tTestF, tAttF).
        static long tGestF, tTestF, tAttF, tTestInF, tAttInF;
        static int chiamateF, fFuori, fSaltatiIn, fVeri;
        static bool dentroGestore;
        static float cDisegno = -1f;   // average cost (ticks) of the game for one drawn object
        public static void PrefixGestore(out long __state)
        {
            // [revision 30] camera data changed by another mod after the game: the quick view test prepares them again
            // (before the clock reading: not part of the measured manager time)
            try { Inquadratura.Controlla(RenderManager.instance.CurrentCameraInfo); }
            catch (Exception ex) { Loading.Una("view test (before)", ex); Inquadratura.Pronta = null; }
            __state = Stopwatch.GetTimestamp(); dentroGestore = true;
        }

        // [revision 30] before RenderManager.UpdateCameraInfo, first of all prefixes: while the game changes the camera data
        // (and until PostfixInquadratura prepares them again, also if the game method throws) the original code runs
        public static void PrefixInquadratura() { Inquadratura.Pronta = null; }

        // [revision 30] after RenderManager.UpdateCameraInfo, last of all postfixes: data of the quick view test
        public static void PostfixInquadratura()
        {
            try { Inquadratura.Prepara(RenderManager.instance.CurrentCameraInfo); }
            catch (Exception ex) { Loading.Una("view test (after the camera)", ex); Inquadratura.Pronta = null; }
        }
        public static void PostfixGestore(long __state) { tGestF += Stopwatch.GetTimestamp() - __state; dentroGestore = false; }

        // ---- [revision 8] Unity time to draw the main camera (culling, submitting draws, shadows):
        // from Camera.onPreCull to Camera.onPostRender of the RenderManager.CurrentCameraInfo camera, on the main
        // thread. Other cameras drawn in between (nested) are subtracted. Two clock readings per
        // camera per frame: nothing measurable. camRenderF = how many times it was drawn in the
        // frame (usually 1; two frames are compared only if it is equal; 100 or more = brackets not closed properly).
        static Camera camMisura;
        static bool camDentro, camAgganci;
        static int camAnnidate, camRenderF;
        static long camT0, camAnnT0, camAnnT, tCamF;
        static long mCam; static int mCamN;
        static void PrimaDelCull(Camera c)
        {
            if (camDentro) { if (camAnnidate++ == 0) camAnnT0 = Stopwatch.GetTimestamp(); return; }
            if ((object)c != (object)camMisura || (object)c == null) return;
            camDentro = true; camAnnidate = 0; camAnnT = 0; camT0 = Stopwatch.GetTimestamp();
        }
        static void DopoIlRender(Camera c)
        {
            if (!camDentro) return;
            if ((object)c == (object)camMisura)
            {
                long t = Stopwatch.GetTimestamp();
                if (camAnnidate != 0) camRenderF += 100;
                tCamF += t - camT0 - camAnnT; camRenderF++; camDentro = false;
            }
            else if (camAnnidate > 0 && --camAnnidate == 0) camAnnT += Stopwatch.GetTimestamp() - camAnnT0;
        }
        public static void AgganciaTelecamere(bool si)
        {
            try
            {
                if (si == camAgganci) return;
                if (si) { Camera.onPreCull += PrimaDelCull; Camera.onPostRender += DopoIlRender; DrawCostEstimate.Azzera(); }
                else { Camera.onPreCull -= PrimaDelCull; Camera.onPostRender -= DopoIlRender; camMisura = null; }
                camAgganci = si; camDentro = false; tCamF = 0; camRenderF = 0;
            }
            catch (Exception) { }
        }

        // measurements of the previous frame, collected at the first camera hook of every frame (always, even
        // with occlusion or automatic pause off: otherwise the counters grow without limit and on restart give an
        // absurd draw cost). Valid only if they cover exactly one normal frame (one camera, not metro).
        static long mGest, mTest, mAtt, mTestIn, mAttIn;
        static int mCh, mSaltatiIn, mVeri, mNTest, mCoperti, mFuori;
        static bool mValide;
        static int fotMisure = -10, fotSporco = -10;
        static bool camSottoTerreno;
        static int secondeLog;

        static void RaccogliMisure(int f)
        {
            mGest = tGestF; mTest = Math.Max(0L, tTestF); mAtt = tAttF; mTestIn = Math.Max(0L, tTestInF); mAttIn = tAttInF;
            mCh = chiamateF; mSaltatiIn = fSaltatiIn; mVeri = fVeri; mNTest = fTest; mCoperti = fCoperti; mFuori = fFuori;
            mCam = tCamF; mCamN = camDentro ? 100 : camRenderF; tCamF = 0; camRenderF = 0; camDentro = false;
            tGestF = 0; tTestF = 0; tAttF = 0; tTestInF = 0; tAttInF = 0;
            chiamateF = 0; fSaltatiIn = 0; fVeri = 0; fTest = 0; fCoperti = 0; fFuori = 0;
            mValide = fotMisure == f - 1 && fotSporco != f - 1;
            fotMisure = f;
            dentroGestore = false;
        }

        // cost (ticks) of one clock reading: it is inside every measured sample and must be subtracted, otherwise a check
        // of a few tens of nanoseconds appears to cost even twice as much
        static float tickOrologio = -1f;
        static float TickOrologio()
        {
            if (tickOrologio >= 0f) return tickOrologio;
            float migliore = float.MaxValue;
            for (int g = 0; g < 8; g++)
            {
                long somma = 0;
                for (int i = 0; i < 256; i++) { long a = Stopwatch.GetTimestamp(); long b = Stopwatch.GetTimestamp(); somma += b - a; }
                float m = somma / 256f;
                if (m < migliore) migliore = m;
            }
            tickOrologio = Math.Max(0f, migliore);
            return tickOrologio;
        }
        static int fotEsatti, fotVecchi, fotNulli;
        public static string Testo = "";
        public static Texture2D Anteprima;
        static float prossimaAnteprima;
        static string fileOcc;

        // [revision 5] at most 8 (before up to 16). The cores wait on an event (they do not spin), but every
        // calculation costs, per core, clearing a whole buffer, one more read per pixel in the merge and two
        // wake-ups; and the calculation ends only when the LAST core has finished (a slow or late-woken core makes
        // everyone wait). With the fast exits of revision 5 the real work is much less: beyond 8 cores the wall-clock
        // time no longer drops. The r_* columns of the log tell whether it is worth changing (setting "cores").
        public static int CoreAutomatici()
        {
            return Mathf.Clamp(Environment.ProcessorCount / 2 - 2, 2, 8);
        }

        static void Alloca(int r)
        {
            W = RIS_W[r]; H = RIS_H[r];
            int n = 1, w = W, h = H;
            while (w > 2 || h > 2) { w = (w + 1) / 2; h = (h + 1) / 2; n++; }
            livW = new int[n]; livH = new int[n];
            w = W; h = H;
            for (int l = 0; l < n; l++) { livW[l] = w; livH[l] = h; w = (w + 1) / 2; h = (h + 1) / 2; }
            pirL = new float[n][]; pirS = new float[n][];
            pirMinL = new float[n][]; pirMinS = new float[n][];
            for (int l = 0; l < n; l++)
            {
                pirL[l] = new float[livW[l] * livH[l]]; pirS[l] = new float[livW[l] * livH[l]];
                pirMinL[l] = new float[livW[l] * livH[l]]; pirMinS[l] = new float[livW[l] * livH[l]];
            }
            privati = new float[NumeroCore][];
            for (int i = 0; i < NumeroCore; i++) privati[i] = new float[W * H];
            privEdi = null; privOgg = null; tipoL = null; tipoS = null; tipiL = false; tipiS = false;   // [revision 27]
            letturaValida = false;
            frameLettura = -1;
            Anteprima = null;
        }

        public static void Avvia()
        {
            if (Attiva) return;
            try
            {
                string c = Settings.CartellaDati();
                Directory.CreateDirectory(c);
                cartellaMod = c;
            }
            catch (Exception ex) { Loading.Una("data folder", ex); }
            letturaValida = false;
            scartaLavoroVecchio = inCorso;   // [revision 28] a job still in flight from before Ferma must not be read
            cameraFermaPrima = false; framePrima = -1;
            // new city or occlusion turned back on: the memory of hidden objects and of cells is no longer valid (same camera
            // after reloading a save = same "view version", but the world can be different)
            versioneVista++; if (versioneVista == 0) versioneVista = 1;
            versioneCam++; if (versioneCam == 0) versioneCam = 1;
            Azzera();
            if (threads == null)
            {
                int core = Settings.CoreOcclusione > 0 ? Settings.CoreOcclusione : CoreAutomatici();
                NumeroCore = Mathf.Clamp(core, 1, 16);
                threads = new Thread[NumeroCore];
                segnali = new AutoResetEvent[NumeroCore];
                segnali2 = new AutoResetEvent[NumeroCore];
                locali = new LocalRaster[NumeroCore];
                scatoleCore = new int[NumeroCore];
                poligoniCore = new int[NumeroCore];
                poCore = new int[NumeroCore];
                for (int i = 0; i < NumeroCore; i++)
                {
                    segnali[i] = new AutoResetEvent(false);
                    segnali2[i] = new AutoResetEvent(false);
                    locali[i] = new LocalRaster();
                    int indice = i;
                    threads[i] = new Thread(() => Ciclo(indice));
                    threads[i].IsBackground = true;
                    threads[i].Name = "MoreFPS-Occlusion-" + i;
                    threads[i].Start();
                }
                // building shapes: a few low-priority threads (they work only while there are new types)
                int na = Mathf.Clamp(Environment.ProcessorCount / 5, 1, 6);   // the shape calculation is heavy the first time, then it stays on disk
                for (int i = 0; i < na; i++)
                {
                    Thread t = new Thread(CicloAnalisi);
                    t.IsBackground = true;
                    t.Priority = System.Threading.ThreadPriority.BelowNormal;
                    t.Name = "MoreFPS-BuildingShapes-" + i;
                    t.Start();
                }
            }
            int r = Mathf.Clamp(Settings.RisoluzioneOcclusione, 0, 2);
            if (pirL == null || (RIS_W[r] != W && !inCorso)) Alloca(r);
            RifaiTerreno();   // the terrain may have changed while occlusion was off
            Attiva = true;
        }

        public static void Ferma()
        {
            Attiva = false;
            letturaValida = false;
            frameLettura = -1;
            SoloOmbraAttiva = false;
            SoloCorsieAttiva = false;
            Figli = 0;
        }

        // new game / asset change: the shapes must be recomputed
        public static void AzzeraForme()
        {
            lock (richieste)
            {
                genForme++;   // [revision 28] inside the lock: an analysis of the old city cannot publish after the clear
                richieste.Clear();
                for (int i = 0; i < infoOcc.Length; i++) { infoOcc[i] = null; richiesto[i] = false; }
            }
            lock (daAnalizzare) daAnalizzare.Clear();
            lock (daAnalizzarePo) daAnalizzarePo.Clear();
            // [revision 9] new city: no PO occluders until PoCull is reconnected (Patch.ApplicaPo)
            PoScansione = null; PoLavoro = null; PoStato = "";
            PoGenerazione++; PoSpegni();
            Array.Clear(limitiEdifici, 0, limitiEdifici.Length);
            Array.Clear(limitiReti, 0, limitiReti.Length);
            Array.Clear(mem, 0, mem.Length);
            Array.Clear(visBit, 0, visBit.Length);
            effettiProp.Clear();
            Array.Clear(effettiIdx, 0, effettiIdx.Length);
            Array.Clear(scatolaVeicoloPronta, 0, scatolaVeicoloPronta.Length);
            Array.Clear(nPezzi, 0, nPezzi.Length);
            stratiSolidi = null;
            terrPronto = false; terrRiga = 0;
            RifaiTerreno();
            AzzeraSuolo();   // [revision 29c]
            for (int i = 0; i < terrMin4.Length; i++) terrMin4[i] = float.NaN;   // distant terrain: nothing until it is computed
            analizzati = 0; illeggibili = 0; senzaLod = 0; daMemoria = 0; nonOstacoli = 0;
            fileEsclusi = null; motiviPiatti.Clear();
            CaricaMaiOstacoli();   // [revision 19]
            // [revision 28] new city: the terrain-height and network-node memories belong to the previous map
            Interlocked.Increment(ref versioneQuote);
            Interlocked.Increment(ref versioneTerreno);   // small-shadow terrain caches
            Array.Clear(nodoPronto, 0, nodoPronto.Length);
        }

        static void Azzera()
        {
            superficiNascoste = 0; oggettiAree = 0; areeVicine = 0; areeVicineNascoste = 0; fuoriVista = 0; celleUsate = 0; celleProvate = 0; cilindriUsati = 0; cilindriProvati = 0; nascostiRicordati = 0; Array.Clear(motivi, 0, motivi.Length);
            for (int i = 0; i < NCAT; i++) { testati[i] = 0; occlusi[i] = 0; nascosti[i] = 0; soloOmbra[i] = 0; ticksCat[i] = 0; saltatiCache[i] = 0; }
            ticksTest = 0; ticksAttesa = 0; fotEsatti = 0; fotVecchi = 0; fotNulli = 0;
        }

        // ================================================================== main thread
        static Camera TrovaCamera()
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
        static int frameRender = -1;
        public static int FotogrammaRender() { return cameraAgganciata ? frameRender : Time.frameCount; }

        // ---- automatic pause: where there is little to hide (top-down views for building) occlusion costs more than
        // it saves. If on average less than 5% of the objects turn out covered, it pauses: no calculation,
        // no wait, checks that exit immediately. One test every second, or as soon as the camera moves or rotates
        // considerably; if the test finds at least 8% covered, it turns back on.
        const float SOGLIA_PAUSA = 0.05f, SOGLIA_RIPRESA = 0.08f, SOGLIA_CULL = 0.03f;
        // ---- automatic pause of SIZE culling, independent of occlusion: if for 8 frames it skips on
        // average less than 3% of what it evaluates, it stops (every check exits immediately). One test every second, or as soon as
        // the camera moves or rotates considerably; if the test skips at least 5%, it restarts.
        const float SOGLIA_CULL_RIPRESA = 0.05f;
        public static bool CullInPausa;
        static float sommaC, prossimaProvaC;
        static int nC, ultimoFrameCull = -10, ultimaProvaC = -100;
        static Vector3 camC, fwdC;

        // average cost (ticks) of a "size" evaluation; estimated cost of size culling in the previous
        // frame (subtracted from the managers' time when the draw cost is measured); last balance
        static float cValCull = -1f;
        static long costoCullUltimo;
        static float ultimoRispC, ultimoCostoC, sommaRispC, sommaCostoC;
        static bool cullAtempo;

        public static string MotivoPausaCull()
        {
            if (!cullAtempo) return "removes under 3% in this view";
            return string.Format("costs over 1 ms more than it saves: saves {0:0.00} ms, costs {1:0.00} ms",
                ultimoRispC * 1000.0 / Stopwatch.Frequency, ultimoCostoC * 1000.0 / Stopwatch.Frequency);
        }

        static void DecidiPausaCull(int f, Camera cam)
        {
            costoCullUltimo = 0;
            if (!Settings.PausaAutomatica || cam == null) { CullInPausa = false; Cull.TempoCampioni = 0; Cull.NumCampioni = 0; return; }
            float ora = Time.realtimeSinceStartup;
            if (Cull.NumCampioni >= 8)
            {
                // minus the cost of the clock reading included in every sample (never below a tenth of the measured value)
                float grezzo = (float)Cull.TempoCampioni / Cull.NumCampioni;
                float c = Math.Max(grezzo * 0.1f, grezzo - TickOrologio());
                cValCull = cValCull < 0f ? c : cValCull * 0.9f + c * 0.1f;
            }
            Cull.TempoCampioni = 0; Cull.NumCampioni = 0;
            if (ultimoFrameCull == f - 1 && Cull.UltimiValutati >= 200)
            {
                if (cValCull > 0f) costoCullUltimo = (long)(Cull.UltimiValutati * cValCull);
                if (cValCull > 0f && cDisegno > 0f)
                {
                    // timed calculation, same rule as occlusion: fixed tolerance of 1 ms. Saving = objects (and shadows)
                    // removed x average draw cost; cost = evaluations x average cost of one evaluation.
                    if (!cullAtempo) { nC = 0; sommaRispC = 0f; sommaCostoC = 0f; }   // rule change: window from scratch
                    cullAtempo = true;
                    float margine = Stopwatch.Frequency / 1000f;
                    float risp = Cull.UltimiScartati * cDisegno, costo = Cull.UltimiValutati * cValCull;
                    if (CullInPausa)
                    {
                        if (risp + margine >= costo) { CullInPausa = false; sommaRispC = 0f; sommaCostoC = 0f; nC = 0; }
                        else { prossimaProvaC = ora + 1f; camC = cam.transform.position; fwdC = cam.transform.forward; }
                    }
                    else
                    {
                        sommaRispC += risp; sommaCostoC += costo; nC++;
                        if (nC >= 8)
                        {
                            if (sommaRispC + margine * nC < sommaCostoC)
                            {
                                CullInPausa = true; prossimaProvaC = ora + 1f;
                                camC = cam.transform.position; fwdC = cam.transform.forward;
                            }
                            sommaRispC = 0f; sommaCostoC = 0f; nC = 0;
                        }
                    }
                    ultimoRispC = risp; ultimoCostoC = costo;
                }
                else
                {
                    // before having the measurements (or with occlusion off, which measures the draw cost): percentage rule
                    if (cullAtempo) { nC = 0; sommaC = 0f; }
                    cullAtempo = false;
                    float rr = (float)Cull.UltimiScartati / Cull.UltimiValutati;
                    if (CullInPausa)
                    {
                        if (rr >= SOGLIA_CULL_RIPRESA) { CullInPausa = false; sommaC = 0f; nC = 0; }
                        else { prossimaProvaC = ora + 1f; camC = cam.transform.position; fwdC = cam.transform.forward; }
                    }
                    else
                    {
                        sommaC += rr; nC++;
                        if (nC >= 8)
                        {
                            if (sommaC / nC < SOGLIA_CULL)
                            {
                                CullInPausa = true; prossimaProvaC = ora + 1f;
                                camC = cam.transform.position; fwdC = cam.transform.forward;
                            }
                            sommaC = 0f; nC = 0;
                        }
                    }
                }
            }
            if (CullInPausa)
            {
                Vector3 p = cam.transform.position, fw = cam.transform.forward;
                bool mossa = (p - camC).sqrMagnitude > 30f * 30f || Vector3.Dot(fw, fwdC) < 0.97f;
                bool prova = ora >= prossimaProvaC || (mossa && f - ultimaProvaC >= 5);
                // the next test is scheduled right away: if the test frame gives no result (fewer than 200 evaluations)
                // without this it would retry at every frame
                if (prova) { ultimaProvaC = f; prossimaProvaC = ora + 1f; camC = p; fwdC = fw; }
                else { Cull.Sospeso = true; return; }
            }
            ultimoFrameCull = f;
        }
        public static bool InPausa;
        static float prossimaProva, sommaRapporti;
        static int nRapporti, ultimoFrameAttivo = -10, ultimaProva = -100;
        static int fTest, fCoperti;
        static Vector3 camPausa, fwdPausa;

        static float sommaRisp, sommaCosto;
        // [revision 8] per-object cost used in the last balance and where it comes from; camera and state of the measured
        // frame (saved at the previous call); sums for the file (per-second balances, camera time)
        static float ultimoCostoOgg; static bool ultimoDaPendenza;
        static Vector3 stimaPos, stimaFwd; static int stimaFot = -10, stimaStato;
        static double logRisp, logCosto, logCamT; static int logBilanci, logCamN;

        static bool pausaAtempo;

        // LONG warm test. The per-second test is a "cold" frame: memory of hidden and visible objects empty,
        // everything is checked from scratch, so it costs much more than at steady state and with a still camera it kept the pause even where
        // occlusion, at steady state, pays off. If the cold test loses by a little (cost within 4 times the saving + 1 ms) and the
        // camera and the world are still, at most every 5 s it really turns back on: 5 frames to fill the memory
        // (not counted), then the usual window of 8 frames decides with the steady-state costs.
        static bool provaLunga;
        static int inizioMisuraProva;
        static float prossimaProvaLunga;

        static bool DecidiPausa(int f, Camera cam)
        {
            if (!Settings.PausaAutomatica) { InPausa = false; return false; }
            float ora = Time.realtimeSinceStartup;
            // measurements of the previous frame (RaccogliMisure), without the cost of size culling
            bool attivoPrima = ultimoFrameAttivo == f - 1;
            if (mValide)
            {
                // cost of the game per object drawn inside the managers: our checks and the wait that happened
                // in there are subtracted, and only the objects not really skipped are counted (those of whole areas do not pass
                // here; in "measurement only" or with the category off, covered objects are drawn anyway)
                long tg = mGest - costoCullUltimo - mTestIn - mAttIn;
                int disegnati = mCh - mSaltatiIn;
                if (disegnati >= 200 && tg > 0)
                {
                    float c = (float)tg / disegnati;
                    // a frame with a hitch (loading a model, garbage collector) must not move the average
                    if (cDisegno > 0f && c > cDisegno * 4f) c = cDisegno * 4f;
                    cDisegno = cDisegno <= 0f ? c : cDisegno * 0.9f + c * 0.1f;
                }
            }
            // [revision 8] REAL cost of a hidden object, from the pairs of frames in which occlusion has just been
            // turned off or on (see DrawCostEstimate). Camera and state of the measured frame = those of the previous call.
            Vector3 pOra = cam.transform.position, fOra = cam.transform.forward;
            {
                long tgS = mGest - costoCullUltimo - mTestIn - mAttIn;
                int disS = mCh - mSaltatiIn;
                bool valido = mValide && mCamN >= 1 && mCamN < 100 && tgS > 0 && disS >= 200 && cDisegno > 0f && stimaFot == f - 1;
                DrawCostEstimate.Campione(f - 1, valido, (double)tgS + mCam, disS, Settings.OcclusioneReale ? mVeri : 0, stimaStato | (mCamN << 3),
                    stimaPos.x, stimaPos.y, stimaPos.z, stimaFwd.x, stimaFwd.y, stimaFwd.z, cDisegno, ora, Stopwatch.Frequency / 1000.0);
                stimaPos = pOra; stimaFwd = fOra; stimaFot = f;
                stimaStato = (Cull.Sospeso ? 1 : 0) | (OmbreAttive ? 2 : 0) | (Settings.OcclusioneReale ? 4 : 0);
                if (mValide && mCamN >= 1 && mCamN < 100) { logCamT += mCam; logCamN++; }
            }
            // per-object cost used in the calculation: the measured slope if present and of this view, otherwise cDisegno
            float cOgg = cDisegno > 0f ? DrawCostEstimate.Costo(pOra.x, pOra.y, pOra.z, fOra.y, cDisegno, ora) : cDisegno;
            if (attivoPrima && mValide && mNTest >= 200 && cDisegno > 0f)
            {
                // timed calculation: how much is saved (hidden objects x draw cost) against how much it costs (checks +
                // wait). Fixed tolerance of 1 ms: it stays active as long as the cost does not exceed the saving by more than 1 ms
                // (average of 8 frames); when paused it restarts with the same rule at the per-second test. Hiding
                // also lightens the graphics card, which this calculation does not see.
                if (!pausaAtempo) { nRapporti = 0; sommaRisp = 0f; sommaCosto = 0f; }   // rule change: window from scratch
                pausaAtempo = true;
                // in real mode only what was really hidden counts (categories on); in measurement only,
                // what would be hidden
                int nascostiPrima = Settings.OcclusioneReale ? mVeri : mCoperti + mFuori;
                float risp = nascostiPrima * cOgg, costo = mTest + mAtt;
                float margine = Stopwatch.Frequency / 1000f;
                ultimoCostoOgg = cOgg; ultimoDaPendenza = DrawCostEstimate.Usata;
                logRisp += risp; logCosto += costo; logBilanci++;
                if (InPausa)
                {
                    // the test always computed and waited for the buffer; if from this frame the buffer can be reused
                    // (camera and world still), at steady state there is no wait: it is not counted when resuming
                    float costoRipresa = PuoRiusare(cam, f) ? mTest : costo;
                    if (risp + margine >= costoRipresa) { InPausa = false; provaLunga = false; sommaRisp = 0f; sommaCosto = 0f; nRapporti = 0; }
                    else if (ora >= prossimaProvaLunga && PuoRiusare(cam, f) && (risp + margine) * 4f >= costoRipresa)
                    {
                        InPausa = false; provaLunga = true; inizioMisuraProva = f + 5; prossimaProvaLunga = ora + 5f;
                        sommaRisp = 0f; sommaCosto = 0f; nRapporti = 0;
                    }
                    else { prossimaProva = ora + 1f; camPausa = cam.transform.position; fwdPausa = cam.transform.forward; }
                }
                else if (provaLunga && f < inizioMisuraProva) { }   // long test: warm-up frames, they do not count
                else
                {
                    sommaRisp += risp; sommaCosto += costo; nRapporti++;
                    if (nRapporti >= 8)
                    {
                        if (sommaRisp + margine * nRapporti < sommaCosto)
                        {
                            InPausa = true; prossimaProva = ora + 1f;
                            camPausa = cam.transform.position; fwdPausa = cam.transform.forward;
                        }
                        provaLunga = false;
                        sommaRisp = 0f; sommaCosto = 0f; nRapporti = 0;
                    }
                }
            }
            else if (attivoPrima && mValide && mNTest >= 200)
            {
                // before having a measurement of the draw cost: percentage rule
                if (pausaAtempo) { nRapporti = 0; sommaRapporti = 0f; }
                pausaAtempo = false;
                float rr = (float)mCoperti / mNTest;
                if (InPausa)
                {
                    if (rr >= SOGLIA_RIPRESA) { InPausa = false; sommaRapporti = 0f; nRapporti = 0; }
                    else { prossimaProva = ora + 1f; camPausa = cam.transform.position; fwdPausa = cam.transform.forward; }
                }
                else
                {
                    sommaRapporti += rr; nRapporti++;
                    if (nRapporti >= 8)
                    {
                        if (sommaRapporti / nRapporti < SOGLIA_PAUSA)
                        {
                            InPausa = true; prossimaProva = ora + 1f;
                            camPausa = cam.transform.position; fwdPausa = cam.transform.forward;
                        }
                        sommaRapporti = 0f; nRapporti = 0;
                    }
                }
            }
            // (Cull.Sospeso is NOT touched here: PostfixCamera resets it and DecidiPausaCull decides it, independently)
            if (!InPausa) return false;
            Vector3 p = cam.transform.position, fw = cam.transform.forward;
            bool mossa = (p - camPausa).sqrMagnitude > 30f * 30f || Vector3.Dot(fw, fwdPausa) < 0.97f;
            bool prova = ora >= prossimaProva || (mossa && f - ultimaProva >= 5);
            // the next test is scheduled right away: if the test gives no result (buffer not arrived in time, fewer than 200
            // objects) without this it would retry at every frame, each time with the full wait for the buffer
            if (prova) { ultimaProva = f; prossimaProva = ora + 1f; camPausa = p; fwdPausa = fw; return false; }
            return true;   // paused for this frame
        }

        public static void PostfixCamera()
        {
            int fc = Time.frameCount;
            // second UpdateCameraInfo in the same frame (game thumbnails and photos, with another view)
            bool seconda = cameraAgganciata && frameRender == fc;
            cameraAgganciata = true;
            frameRender = fc;
            SoloCorsieAttiva = false; Figli = 0; SoloOmbraAttiva = false; Cull.SenzaOmbra = false; Cull.AzzeraEsterno();
            ParametriOmbre(seconda);   // [revision 7] small shadows: light, shadow distance, camera
            // measurements are collected once per frame; a frame with two views does not count
            if (seconda) { fotSporco = fc; secondeLog++; }
            else { Cull.Sospeso = false; RaccogliMisure(fc); }
            if (!Settings.Attivo) return;
            if (!seconda)
            {
                try
                {
                    RenderManager.CameraInfo cic = RenderManager.instance.CurrentCameraInfo;
                    if (cic != null) { camMisura = cic.m_camera; DecidiPausaCull(fc, cic.m_camera); }
                }
                catch (Exception ex) { Loading.Una("automatic pause", ex); }
            }
            if (!Attiva) return;
            try
            {
                int f = fc;
                // second view: the calculation is not valid for it, it is turned off for the whole frame
                if (seconda || frameLavoro == f) { frameSotterraneo = f; return; }
                // [revision 9] Procedural Objects: what changed since the last frame (moved, modified,
                // deleted, hidden). Here, i.e. AFTER the Updates of this frame (PO draws in its Update) and
                // BEFORE deciding whether to reuse or recompute the buffer. Also with occlusion paused or in metro
                // view: the scan must not lose frames (see PoCull.Scansione).
                PoPrima(f);
                RenderManager.CameraInfo ci = RenderManager.instance.CurrentCameraInfo;
                if (ci == null || ci.m_camera == null) return;
                int metro = TransportManager.instance.m_metroLayer;
                if (metro >= 0 && metro < 32 && (ci.m_layerMask & (1 << metro)) != 0) { frameSotterraneo = f; fotSporco = f; return; }
                if (DecidiPausa(f, ci.m_camera)) { frameSotterraneo = f; return; }
                if (PuoRiusare(ci.m_camera, f))
                {
                    // nothing changed: the buffer of the last calculation counts as exact for this frame too
                    frameLavoro = f; frameLettura = f; riusiConsecutivi++; buffersRiusati++; riusiLog++;
                    // camera identical to the buffer for two frames in a row: counts as "still between the last two
                    // buffers" (without this, after a stop Procedural Objects stayed without occlusion until the
                    // forced recalculation, i.e. up to 15 frames)
                    cameraFermaPrima = true;
                    ultimoFrameAttivo = f;
                    return;
                }
                riusiConsecutivi = 0;
                AvviaLavoro(ci.m_camera, f, true);
                ultimoFrameAttivo = f;
            }
            catch (Exception ex) { Loading.Una("start of the occlusion calculation", ex); }
        }

        // Tolerances for "still camera": 5 mm and 0.2 thousandths of a radian. With 5 cm / 0.06 degrees, the tail of a
        // movement (the game camera slows down exponentially) left the camera up to 5 cm from the point
        // where objects had been remembered as hidden: next to a nearby occluder (a few meters) the parallax
        // exceeds the 1-pixel margin of the buffer and an object in view stayed hidden until you moved.
        const float TOLL_POS2 = 0.005f * 0.005f, TOLL_DIR2 = 2e-4f * 2e-4f;
        static bool cameraFermaPrima;   // the last two computed buffers had the same camera
        static int framePrima = -1, modoPrima;

        // ---- buffer reuse: with an identical camera (same matrix, to the bit), no change to the world, the terrain,
        // the building shapes or the settings, redoing the calculation would give the same buffer. It is skipped, freeing the
        // cores and removing the wait; every 15 frames it is recomputed anyway.
        static int terrenoScritture, riusiConsecutivi;
        static long buffersRiusati, buffersCalcolati;
        static int lavCambi = -1, lavTerreno = -1, lavScritture = -1, lavForme = -1, lavRis = -1, lavPo = -1;
        static float lavPianta, lavAltezza;
        static bool lavTerrOst;

        static bool PuoRiusare(Camera cam, int f)
        {
            if (inCorso || !letturaValida || frameLettura != f - 1 || riusiConsecutivi >= 15) return false;
            // world changes count only if they touch the screen (distant ones do not change the buffer)
            if (Thread.VolatileRead(ref cambiTotali) != cambiVisti || cambiSchermo != lavCambi || VersioneTerreno() != lavTerreno
                || Thread.VolatileRead(ref terrenoScritture) != lavScritture || Thread.VolatileRead(ref analizzati) != lavForme) return false;
            if (poVersione != lavPo) return false;   // [revision 9] set of PO occluders changed
            if (Settings.OstacoliPianta != lavPianta || Settings.OstacoliAltezza != lavAltezza
                || Settings.TerrenoOstacolo != lavTerrOst || Settings.RisoluzioneOcclusione != lavRis) return false;
            Matrix4x4 vp = cam.projectionMatrix * cam.worldToCameraMatrix;
            for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) if (vp[r, c] != vpL[r * 4 + c]) return false;
            return true;
        }

        static void Scambia()
        {
            cameraFermaPrima = letturaValida && (camS - camL).sqrMagnitude <= TOLL_POS2 && (fwdS - fwdL).sqrMagnitude <= TOLL_DIR2
                && projXS == projXL && projYS == projYL && nearS == nearL;
            float[][] t = pirL; pirL = pirS; pirS = t;
            t = pirMinL; pirMinL = pirMinS; pirMinS = t;
            { byte[] tb = tipoL; tipoL = tipoS; tipoS = tb; bool tv = tipiL; tipiL = tipiS; tipiS = tv; }   // [revision 27]
            Array.Copy(vpS, vpL, 16);
            normeVp = false;   // [revision 6] the norms of the matrix rows (sphere test) must be recomputed
            projXL = projXS; projYL = projYS; nearL = nearS;
            camL = camS; fwdL = fwdS;
            stampaL = stampaS;
            letturaValida = true;
            frameLettura = lavoroEsatto ? frameLavoro : -1;
            lavoroFinito = false;
            inCorso = false;
            // [revision 28] job started before Ferma/Avvia (old world, old camera): swapped out, never read
            if (scartaLavoroVecchio) { scartaLavoroVecchio = false; letturaValida = false; frameLettura = -1; cameraFermaPrima = false; }
        }

        static bool scartaLavoroVecchio;

        // [revision 22] near plane for the occluders: the camera one (2% margin), never below 1 m
        static float NearOstacoli(Camera cam)
        {
            float nc = cam.nearClipPlane * 1.02f;
            return (nc > 1f && nc < 1000f) ? nc : 1f;
        }

        static void AvviaLavoro(Camera cam, int f, bool esatto)
        {
            if (inCorso)
            {
                if (!lavoroFinito) return;   // the previous calculation has not finished yet: this frame stays without one
                Scambia();
            }
            if (pirS == null) return;
            Matrix4x4 pm = cam.projectionMatrix;
            Matrix4x4 vp = pm * cam.worldToCameraMatrix;
            // [revision 22] real near plane (with a small margin) to clip the occluders
            OccCore.nearOcc = NearOstacoli(cam); nearS = OccCore.nearOcc;
            {
                float tx = Mathf.Abs(pm[0, 0]) > 1e-4f ? 1f / pm[0, 0] : 10f, ty = Mathf.Abs(pm[1, 1]) > 1e-4f ? 1f / pm[1, 1] : 10f;
                float r = OccCore.nearOcc * (float)Math.Sqrt(1f + tx * tx + ty * ty) * 1.05f;
                jRaggioVicino = (r > 0f && r < 5000f) ? r : 1.5f;
            }
            for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) vpS[r * 4 + c] = vp[r, c];
            PianiVista();
            projXS = pm[0, 0]; projYS = pm[1, 1];
            Vector3 cp = cam.transform.position;
            camS = cp; fwdS = cam.transform.forward;
            jFwdX = fwdS.x; jFwdY = fwdS.y; jFwdZ = fwdS.z;
            jW = W; jH = H;
            jFocale = Mathf.Abs(projYS) * H * 0.5f;
            jCamX = cp.x; jCamY = cp.y; jCamZ = cp.z;
            jPianta = Mathf.Clamp(Settings.OstacoliPianta, 0.3f, 1f);
            jAltezza = Mathf.Clamp(Settings.OstacoliAltezza, 0.3f, 1f);
            BuildingManager bm = BuildingManager.instance;
            jEdifici = bm.m_buildings.m_buffer;
            jGriglia = bm.m_buildingGrid;
            jRes = BuildingManager.BUILDINGGRID_RESOLUTION;
            jCella = BuildingManager.BUILDINGGRID_CELL_SIZE;
            // [revision 27] overlay by type: the copies exist only while the overlay is on (allocated here, cores stopped)
            jTipi = Sovrapposizione;
            if (jTipi)
            {
                int np = W * H;
                if (privEdi == null || privEdi.Length != NumeroCore || privEdi[0].Length != np)
                {
                    privEdi = new float[NumeroCore][]; privOgg = new float[NumeroCore][];
                    for (int i = 0; i < NumeroCore; i++) { privEdi[i] = new float[np]; privOgg[i] = new float[np]; }
                }
                if (tipoS == null || tipoS.Length != np) tipoS = new byte[np];
                if (tipoL == null || tipoL.Length != np) { tipoL = new byte[np]; tipiL = false; }
            }
            else { privEdi = null; privOgg = null; }   // overlay off: the per-core copies (several MB) are released
            jPrivEdi = privEdi; jPrivOgg = privOgg;
            tipiS = jTipi;
            jTerreno = false;
            camSottoTerreno = false;
            jPoSotto = false;
            bool quotaProvata = false;   // [revision 10] camera already compared with the terrain in this calculation
            if (Settings.TerrenoOstacolo && terrPronto)
            {
                jTerreno = true;   // the camera under the cell where it is located is handled cell by cell (ColonnaTerreno)
                // camera BELOW the terrain surface at the point where it is (squares or lowered platforms made with
                // surfaces, PO or assets over higher terrain, camera stuck into the terrain): the game draws the
                // terrain from one side only and from below it covers nothing, while the walls of the nearby cells would cover
                // the whole screen. In that frame the terrain does not act as an occluder.
                try
                {
                    float suolo = TerrainManager.instance.SampleDetailHeight(cp);
                    quotaProvata = true;
                    // [revision 10] jPoSotto: see below, where the PO occluders of this calculation are set
                    if (cp.y < suolo + 0.5f) { jTerreno = false; camSottoTerreno = true; jPoSotto = true; }
                }
                catch (Exception) { }
            }
            // world changes arrived up to here: they are recorded before starting, so the buffer includes them all and carries
            // their stamp (those arriving during or after the calculation will have a higher stamp)
            // [fable] here vpL may not be the camera of the current view version (buffer swapped without
            // AggiornaVersioneVista having run: frames in mode 0): the tiles projected with vpL would not
            // match the rectangles of the remembered objects. In that case the whole screen is marked.
            bool vistaDiversa = !letturaValida || (camL - vvPos).sqrMagnitude > TOLL_POS2 || (fwdL - vvFwd).sqrMagnitude > TOLL_DIR2
                || projXL != vvPx || projYL != vvPy || nearL != vvNear || Settings.RisoluzioneOcclusione != vvRis;
            PoPrima(f);   // [revision 9] (already done by PostfixCamera; needed for the fallback start from Update)
            ElaboraCambi(vistaDiversa);
            stampaS = stampa;
            // [revision 9] PO occluders of this calculation: snapshot and flags "drawn by PO in this frame".
            // The cores read only jPo / jPoFlag, which change only here, with the calculation stopped; the next scan
            // writes into the other flag table (that of the calculation before, already finished).
            jPo = poCorrente; jPoFlag = poFlagProssimi;
            { byte[] tf = poFlagProssimi; poFlagProssimi = poFlagAltro; poFlagAltro = tf; }
            lavPo = poVersione;
            // [revision 10] camera under the terrain: the shapes of "grounded" POs (PoOccluder.suolo) count the terrain
            // as an opaque bottom, but from underground the terrain is not visible (a PO without a bottom, seen from below, is
            // transparent): in this calculation those POs do not occlude. If the terrain does not act as an occluder the test above
            // was not done: one reading of the terrain height, only if there are PO occluders.
            if (!quotaProvata && jPo.n > 0)
            {
                try { if (cp.y < TerrainManager.instance.SampleDetailHeight(cp) + 0.5f) jPoSotto = true; }
                catch (Exception) { }
            }
            fatto.Reset();
            lavoroFinito = false;
            inCorso = true;
            frameLavoro = f;
            lavoroEsatto = esatto;
            versioneLavoro = VersioneTerreno();
            lavCambi = cambiSchermo; lavTerreno = versioneLavoro; lavScritture = Thread.VolatileRead(ref terrenoScritture);
            lavForme = Thread.VolatileRead(ref analizzati); lavRis = Settings.RisoluzioneOcclusione;
            lavPianta = Settings.OstacoliPianta; lavAltezza = Settings.OstacoliAltezza; lavTerrOst = Settings.TerrenoOstacolo;
            buffersCalcolati++; calcoliLog++;
            attesoFrame = false;
            fase1 = NumeroCore; fase2 = NumeroCore;
            rigaEdifici = 0; rigaTerreno = 0; rigaTerreno4 = 0; rigaPo = 0;
            // [revision 18] fine level only where the game draws the terrain with vertices every 16 m or less: the 960 m
            // tiles (vertices every 32 m) and the seams toward them appear beyond 960 * sqrt(LOD factor) meters from the
            // camera (TerrainPatch.RenderSubPatch; height counts only above 1024 m). 80 m margin, inscribed square.
            rigaFine = 0; fineDisegnate = fineLav; fineLav = 0;
            jRaggioFine = 0f;
            if (jTerreno)
            {
                float dyF = Mathf.Max(0f, Mathf.Abs(cp.y - 512f) - 512f);
                float r2F = 960f * 960f * Mathf.Min(RenderManager.LevelOfDetailFactor2, 4f) - dyF * dyF;
                float rF = r2F > 0f ? Mathf.Min(RAGGIO_FINE, (Mathf.Sqrt(r2F) - 80f) * 0.7071f) : 0f;
                if (rF >= FCELLA) jRaggioFine = rF;
            }
            inizioLavoro = Stopwatch.GetTimestamp();
            generazione++;
            for (int i = 0; i < NumeroCore; i++) segnali[i].Set();
        }

        // every frame, from Update: terrain, building shapes, resolution; fallback start if the hook is missing
        static bool terrenoPrima = true, attivoPrima = true;

        public static void AggiornaThreadPrincipale()
        {
            if (Settings.TerrenoOstacolo && !terrenoPrima) RifaiTerreno();
            if (Settings.Attivo && !attivoPrima) RifaiTerreno();
            terrenoPrima = Settings.TerrenoOstacolo; attivoPrima = Settings.Attivo;
            if (!Attiva || !Settings.Attivo) return;
            AggiornaTerreno();
            ElaboraRichieste();
            // [revision 9] Procedural Objects: slow work in installments (search for large ones, model reading, checks)
            {
                Azione pl = PoLavoro;
                if (pl != null) { try { pl(); } catch (Exception e) { PoGuasto(e); } }
            }
            if (inCorso && lavoroFinito && frameLavoro != Time.frameCount) Scambia();
            int ris = Mathf.Clamp(Settings.RisoluzioneOcclusione, 0, 2);
            if (RIS_W[ris] != W && !inCorso) Alloca(ris);
            if (Anteprima == null) { Anteprima = new Texture2D(W, H, TextureFormat.RGBA32, false); Anteprima.filterMode = FilterMode.Point; }
            if (!cameraAgganciata)
            {
                Camera cam = TrovaCamera();
                if (cam != null && !inCorso) AvviaLavoro(cam, Time.frameCount, false);
            }
        }

        // ------------------------------------------------------------------ test preparation (once per frame)
        static int frameContato = -1, modoContato;
        static int saltaAttesa;

        // during rendering the frame comes from the camera hook (no Unity calls for every object)
        static int Prepara() { return Prepara(cameraAgganciata ? frameRender : Time.frameCount); }

        static int Prepara(int f)
        {
            // called before the camera hook of this frame (Procedural Objects, in their Update):
            // pause, metro view and second camera of this frame are not decided yet. It answers without
            // storing anything, otherwise the decision taken here would stay valid for the whole frame.
            if (dentroGestore) chiamateF++;
            if (cameraAgganciata && frameRender != f) return PrimaDellaCamera(f);
            if (f == frameModo)
            {
                // re-evaluated only if in this frame there is an exact calculation not yet used
                bool rivaluta = modo != 1 && frameLavoro == f && inCorso && (!attesoFrame || lavoroFinito);
                if (!rivaluta) return modo;
            }
            frameModo = f;
            modo = 0;
            if (Attiva && Settings.Attivo && frameSotterraneo != f)
            {
                if (frameLavoro == f && inCorso)
                {
                    if (!lavoroFinito && !attesoFrame)
                    {
                        attesoFrame = true;
                        if (saltaAttesa > 0 && !InPausa) saltaAttesa--;   // the pause test always waits: it must measure
                        else
                        {
                            long t0 = Stopwatch.GetTimestamp();
                            bool arrivato = fatto.WaitOne(ATTESA_MAX_MS);
                            long dt = Stopwatch.GetTimestamp() - t0;
                            ticksAttesa += dt; tAttF += dt;
                            if (dentroGestore) tAttInF += dt;
                            // arrived past the limit: for 30 frames the game is no longer blocked waiting for it
                            // (only if the time has really run out: a signal left over from the previous calculation brings the wait
                            // back immediately without this calculation being late)
                            if (!lavoroFinito && !arrivato) saltaAttesa = 30;
                        }
                    }
                    if (lavoroFinito) Scambia();
                }
                if (letturaValida && frameLettura == f) modo = 1;
                else if (letturaValida && (frameLavoro != f || attesoFrame) && CameraFerma()) modo = 2;
                // terrain modified by the game after the calculation started: in this frame the calculation is not valid
                if (modo != 0 && Settings.TerrenoOstacolo && versioneLavoro != VersioneTerreno()) modo = 0;
                if (modo != 0) { ParametriLuce(); AggiornaVersioneVista(); }
            frameCorrente = f;
            diagFrame = elenco != null && frameElenco == f;
            }
            // statistics: counts the best mode reached in the frame
            if (frameContato != f) { frameContato = f; modoContato = -1; }
            if (modoContato < 0 || Rango(modo) > Rango(modoContato))
            {
                if (modoContato == 1) fotEsatti--; else if (modoContato == 2) fotVecchi--; else if (modoContato == 0) fotNulli--;
                if (modo == 1) fotEsatti++; else if (modo == 2) fotVecchi++; else fotNulli++;
                modoContato = modo;
            }
            return modo;
        }

        // The game camera moves in LateUpdate (CameraController), AFTER the mods' Updates: in Update the
        // camera is still that of the previous frame, so "still" compared to the last buffer even while it is in
        // full motion, and objects were judged with the old view (they disappeared for one frame at the edges
        // of the screen and behind corners). It answers only if the camera was already still between the last two buffers.
        // The decision holds for the whole frame (a single reading of camera and lights, not one per object).
        static int PrimaDellaCamera(int f)
        {
            if (framePrima == f) { if (modoPrima == 2) modo = 2; return modoPrima; }
            framePrima = f; modoPrima = 0;
            if (!Attiva || !Settings.Attivo) return 0;
            if (InPausa || frameSotterraneo == f - 1) return 0;   // previous frame paused, metro or second camera
            if (!letturaValida || !cameraFermaPrima || !CameraFerma()) return 0;
            if (Settings.TerrenoOstacolo && versioneLavoro != VersioneTerreno()) return 0;
            ParametriLuce();
            modoPrima = 2;
            modo = 2;   // buffer of the previous frame: the checks treat it as "old" (edges not certain)
            return 2;
        }

        static int Rango(int m) { return m == 1 ? 2 : (m == 2 ? 1 : 0); }

        // [revision 3] true if for this frame occlusion is already decided off (automatic pause, metro view,
        // second camera): Prepara would answer 0. Used by the hooks that do expensive work before Prepara
        // (interpolated position of citizens, mesh bounds of Procedural Objects...), which was wasted when paused.
        // Counts the object as Prepara would (needed for the draw cost measurement).
        public static bool Spento()
        {
            if (!cameraAgganciata || frameSotterraneo != frameRender) return false;
            if (dentroGestore) chiamateF++;
            return true;
        }

        static int VersioneTerreno() { return Interlocked.CompareExchange(ref versioneTerreno, 0, 0); }

        static bool CameraFerma()
        {
            Camera cam = TrovaCamera();
            if (cam == null) return false;
            if ((cam.transform.position - camL).sqrMagnitude > TOLL_POS2) return false;
            if ((cam.transform.forward - fwdL).sqrMagnitude > TOLL_DIR2) return false;
            Matrix4x4 pm = cam.projectionMatrix;
            return Mathf.Abs(pm[0, 0] - projXL) < 1e-4f && Mathf.Abs(pm[1, 1] - projYL) < 1e-4f && NearOstacoli(cam) == nearL;
        }

        static void ParametriLuce()
        {
            LeggiLuce();
            AggiornaSuolo();   // [revision 29c]
        }

        static void LeggiLuce()
        {
            ombreAttive = false;
            ombreIgnote = false;
            try
            {
                // with the day/night cycle disabled the game keeps the time at noon: m_isNightTime stays false
                notte = SimulationManager.instance.m_isNightTime;
                simFerma = SimulationManager.instance.SimulationPaused;
                AggiornaNotteAree();
                distOmbre = QualitySettings.shadowDistance;
                if (QualitySettings.shadows == ShadowQuality.Disable || distOmbre <= 0f) return;
                // The direction is read from the real light (sun, moon, or the scene "sun" if a mod replaces it).
                // If no light is usable but shadows are on, the direction is unknown: it stays conservative and
                // objects with their shadow within the shadow distance are not hidden.
                DayNightProperties dn = DayNightProperties.instance;
                bool dubbio = false;
                Light l = null;
                if (dn != null) { l = Scegli(dn.sunLightSource, ref dubbio); if (l == null) l = Scegli(dn.moonLightSource, ref dubbio); }
                if (l == null) l = Scegli(RenderSettings.sun, ref dubbio);
                if (l == null)
                {
                    bool qualcuna = dn != null && (Accesa(dn.sunLightSource) || Accesa(dn.moonLightSource)) || Accesa(RenderSettings.sun);
                    ombreIgnote = dubbio || !qualcuna;
                    return;
                }
                Vector3 dir = l.transform.forward;
                float k = 1f / -dir.y;
                ombraX = dir.x * k; ombraZ = dir.z * k;
                ombreAttive = true;
            }
            catch (Exception ex) { Loading.Una("light direction", ex); ombreAttive = false; ombreIgnote = true; }   // [revision 28] unknown = conservative
        }

        // [revision 4] simulation paused: citizens and vehicles are still, so with a still camera the memories
        // (hidden / recently visible) also apply to them; they are tied to the box and the view, not to the object
        static bool simFerma;

        static bool Accesa(Light l) { return l != null && l.enabled && l.gameObject.activeInHierarchy; }

        static Light Scegli(Light l, ref bool dubbio)
        {
            if (!Accesa(l)) return null;
            if (l.shadows == LightShadows.None || l.intensity <= 0.001f) return null;   // casts no shadows: no problem
            float y = l.transform.forward.y;
            if (y > 0.02f) return null;                     // light from below the horizon
            if (y > -0.1f) { dubbio = true; return null; }  // grazing sun: very long shadows, unusable direction
            return l;
        }

        // ------------------------------------------------------------------ building shapes: requests and analysis
        static void Richiedi(int idx)
        {
            lock (richieste)
            {
                if (richiesto[idx]) return;
                richiesto[idx] = true;
                richieste.Enqueue(idx);
            }
        }

        // main thread: reads the models (it can only be done here) within ~2 ms per frame
        static void ElaboraRichieste()
        {
            long limite = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500;
            while (Stopwatch.GetTimestamp() < limite)
            {
                int idx;
                lock (richieste)
                {
                    if (richieste.Count == 0) return;
                    idx = richieste.Dequeue();
                }
                try { PreparaAnalisi(idx); }
                catch (Exception ex) { Loading.Una("building shape, reading", ex); infoOcc[idx] = VUOTO; }
            }
        }

        // reads a model (detailed or LOD); null if not readable
        static bool Leggi(BuildingInfoBase bi, bool lod, out Vector3[] v, out int[] t)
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
            public void Aggiungi(Vector3[] vv, int[] tt, bool conMatrice, Matrix4x4 mat)
            {
                int b = v.Count;
                for (int i = 0; i < vv.Length; i++) v.Add(conMatrice ? mat.MultiplyPoint3x4(vv[i]) : vv[i]);
                for (int i = 0; i < tt.Length; i++) t.Add(tt[i] + b);
            }
        }

        // Parts of a building that the game ALWAYS draws: the main model and the sub-models without conditions
        // (for example the roof made as a separate model and placed on top of the house).
        static bool Componi(BuildingInfo info, bool lod, Union u, ref bool usatoLod) { return Componi(info, lod, u, ref usatoLod, null); }

        // varianti != null: the sub-models with conditions are set aside (one per variant)
        static bool Componi(BuildingInfo info, bool lod, Union u, ref bool usatoLod, Analysis varianti)
        {
            Vector3[] v; int[] t;
            if (Leggi(info, lod, out v, out t)) u.Aggiungi(v, t, false, Matrix4x4.identity);
            else if (!lod && Leggi(info, true, out v, out t)) { u.Aggiungi(v, t, false, Matrix4x4.identity); usatoLod = true; }
            else return false;
            if (info.m_subMeshes != null)
                foreach (BuildingInfo.MeshInfo sm in info.m_subMeshes)
                {
                    if (sm == null || sm.m_subInfo == null || sm.m_followTerrain) continue;
                    bool condizionato = sm.m_flagsRequired != Building.Flags.None || sm.m_flagsForbidden != Building.Flags.None
                                     || sm.m_flagsRequired2 != Building.Flags2.None || sm.m_flagsForbidden2 != Building.Flags2.None;
                    if (condizionato)
                    {
                        if (varianti != null && !lod)
                        {
                            if (Leggi(sm.m_subInfo, false, out v, out t))
                            {
                                Vector3[] vv = new Vector3[v.Length];
                                for (int i = 0; i < v.Length; i++) vv[i] = sm.m_matrix.MultiplyPoint3x4(v[i]);
                                varianti.varV.Add(vv); varianti.varT.Add(t);
                                varianti.varF.Add(new int[] { (int)sm.m_flagsRequired, (int)sm.m_flagsForbidden, (int)sm.m_flagsRequired2, (int)sm.m_flagsForbidden2 });
                            }
                            else varianti.soloLod = true;   // used here as a "variant unreadable" signal
                        }
                        continue;
                    }
                    if (Leggi(sm.m_subInfo, lod, out v, out t)) u.Aggiungi(v, t, true, sm.m_matrix);
                    else if (!lod && Leggi(sm.m_subInfo, true, out v, out t)) { u.Aggiungi(v, t, true, sm.m_matrix); usatoLod = true; }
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
                    if (Leggi(si, lod, out v, out t)) u.Aggiungi(v, t, true, mt);
                    else if (!lod && Leggi(si, true, out v, out t)) { u.Aggiungi(v, t, true, mt); usatoLod = true; }
                    else continue;
                    if (si.m_subMeshes != null)
                        foreach (BuildingInfo.MeshInfo sm in si.m_subMeshes)
                        {
                            if (sm == null || sm.m_subInfo == null || sm.m_followTerrain) continue;
                            if (sm.m_flagsRequired != Building.Flags.None || sm.m_flagsForbidden != Building.Flags.None
                                || sm.m_flagsRequired2 != Building.Flags2.None || sm.m_flagsForbidden2 != Building.Flags2.None) continue;
                            if (Leggi(sm.m_subInfo, lod, out v, out t)) u.Aggiungi(v, t, true, mt * sm.m_matrix);
                            else if (!lod && Leggi(sm.m_subInfo, true, out v, out t)) { u.Aggiungi(v, t, true, mt * sm.m_matrix); usatoLod = true; }
                        }
                }
            return true;
        }

        static int Bit(int x) { int n = 0; while (x != 0) { x &= x - 1; n++; } return n; }

        static bool Complementari(List<int[]> f)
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

        static int nonOstacoli;
        // [revision 9] the part that looks at the material, also used for Procedural Objects (PoCull)
        public static bool MaterialeNonCopre(Material mt)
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
        static string MotivoMateriale(Material mt)
        {
            if ((object)mt == null) return "no material";
            if (mt.shader == null) return "no shader";
            return "see-through shader " + (mt.shader.name ?? "?");
        }

        // [revision 19] USER LIST: never_occluders.txt in the data folder, one name (or part of a name)
        // per line, case-insensitive; lines starting with # are comments. Buildings and Procedural Objects whose
        // name contains one of those lines never act as occluders (assets with transparent parts the mod cannot
        // recognize, for example twigs on the ground with a tall invisible volume)
        static string[] maiOstacoli = new string[0];
        static void CaricaMaiOstacoli()
        {
            try
            {
                // [revision 33] the folder is asked for here: in the first city after the start of the game this runs before Avvia
                // has set cartellaMod, and the list was ignored
                string c = Settings.CartellaDati();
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
                maiOstacoli = l.ToArray();
            }
            catch (Exception ex) { Loading.Una("never_occluders.txt", ex); maiOstacoli = new string[0]; }
        }
        public static bool MaiOstacolo(string nome)
        {
            if (nome == null || maiOstacoli.Length == 0) return false;
            string n = nome.ToLowerInvariant();
            for (int i = 0; i < maiOstacoli.Length; i++) if (n.IndexOf(maiOstacoli[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        static string fileEsclusi;
        static void RegistraEscluso(BuildingInfo info, string motivo)
        {
            if (!Settings.Diagnostica) return;
            try
            {
                lock (lockForme)
                {
                    if (cartellaMod == null) return;
                    if (fileEsclusi == null)
                    {
                        fileEsclusi = Path.Combine(cartellaMod, "excluded_buildings.csv");
                        File.WriteAllText(fileEsclusi, "building;reason\n");
                    }
                    File.AppendAllText(fileEsclusi, (info.name ?? "?").Replace(';', ',') + ";" + motivo + "\n");
                }
            }
            catch (Exception) { }
        }

        // sub-models or sub-buildings with a real model (at least 20 triangles)
        static bool HaParti(BuildingInfo info)
        {
            if (info.m_subMeshes != null)
                foreach (BuildingInfo.MeshInfo sm in info.m_subMeshes)
                    if (sm != null && sm.m_subInfo != null && !sm.m_followTerrain && ModelloVero(sm.m_subInfo.m_mesh)) return true;
            if (info.m_subBuildings != null)
                foreach (BuildingInfo.SubInfo sb in info.m_subBuildings)
                    if (sb != null && sb.m_buildingInfo != null && sb.m_buildingInfo != info && ModelloVero(sb.m_buildingInfo.m_mesh)) return true;
            return false;
        }

        static bool ModelloVero(Mesh me)
        {
            if ((object)me == null) return false;
            try
            {
                if (me.isReadable) { int[] t = me.triangles; return t != null && t.Length >= 20 * 3; }
                return me.vertexCount >= 24;
            }
            catch (Exception) { return false; }
        }

        static bool NonCopre(BuildingInfo info)
        {
            try
            {
                if (MaterialeNonCopre(info.m_material)) return true;
                Mesh me = info.m_mesh;
                if ((object)me != null && me.isReadable)
                {
                    int[] t = me.triangles;
                    // [revision 21] tiny main model but real building made of sub-models (variants, pieces)
                    // or of sub-buildings (Capitol): it is not a placeholder, it must be analyzed with its parts (Componi).
                    // Before they were discarded: R69 Tamurakoma, Prague Office, Boley's, Chatsworth, Osborne, Capitol...
                    if (t != null && t.Length > 0 && t.Length < 20 * 3 && !HaParti(info)) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        static void PreparaAnalisi(int idx)
        {
            BuildingInfo info = PrefabCollection<BuildingInfo>.GetPrefab((uint)idx);
            if (info == null || info.m_generatedInfo == null) { infoOcc[idx] = VUOTO; return; }
            // buildings that do not really occlude: invisible models or placeholders (people generators in parks, empty
            // lots, markers: very few triangles) and models with "cutout" shaders (fences, hedges, scaffolding: you
            // see through them). As occluders they would hide what is behind a volume that cannot be seen.
            if (NonCopre(info))
            {
                infoOcc[idx] = VUOTO; nonOstacoli++;
                RegistraEscluso(info, MaterialeNonCopre(info.m_material) ? MotivoMateriale(info.m_material) : "under 20 triangles");
                return;
            }
            if (MaiOstacolo(info.name)) { infoOcc[idx] = VUOTO; nonOstacoli++; RegistraEscluso(info, "in never_occluders.txt"); return; }   // [revision 19]
            Union u1 = new Union();
            bool usatoLod = false;
            Analysis varianti = new Analysis();
            if (!Componi(info, false, u1, ref usatoLod, varianti))
            {
                // nothing to read: fallback box from the game bounds.
                // [revision 11] but only if the game really draws a real model. Buildings without their own model
                // (Park People Generator "PPG INVISIBLE 1x1/2x2/3x3": the package contains only the BuildingInfo, no
                // mesh) and placeholders with an unreadable model of few vertices cover nothing: before they became
                // a solid box as large as the lot.
                Mesh mm = info.m_mesh;
                bool lodVero = (info.m_lodMeshData != null && info.m_lodMeshData.m_vertices != null && info.m_lodMeshData.m_vertices.Length >= 24)
                    || ((object)info.m_lodMesh != null && info.m_lodMesh.vertexCount >= 24);
                if (((object)mm == null && !lodVero) || ((object)mm != null && mm.vertexCount < 24 && !lodVero) || (object)info.m_material == null)
                { infoOcc[idx] = VUOTO; nonOstacoli++; RegistraEscluso(info, "no model drawn"); return; }
                illeggibili++;
                Vector3 gmn = info.m_generatedInfo.m_min, gmx = info.m_generatedInfo.m_max;
                // game bounds restricted to those of the model, if present (the lot bounds can be larger)
                if ((object)mm != null)
                {
                    Bounds mb = mm.bounds;
                    gmn = Vector3.Max(gmn, mb.min); gmx = Vector3.Min(gmx, mb.max);
                    if (gmx.x - gmn.x < 6f || gmx.z - gmn.z < 6f || gmx.y - Mathf.Max(gmn.y, 0f) < 6f) { infoOcc[idx] = VUOTO; return; }
                }
                infoOcc[idx] = new OccInfo { mnx = gmn.x, mny = Mathf.Max(gmn.y, 0f), mnz = gmn.z, mxx = gmx.x, mxy = gmx.y, mxz = gmx.z, lod = info.m_minLodDistance, fallback = true, info = info };
                return;
            }
            if (usatoLod) illeggibili++;
            // bounds from the real set of parts
            // too many variants: they are not used (it stays conservative with the base model only)
            // An unreadable variant would make the intersection unsafe: in that case only the base model is used
            // (adding parts can only increase the interior, so the base alone is always conservative)
            if (varianti.varV.Count > 6 || varianti.soloLod) { varianti.varV.Clear(); varianti.varT.Clear(); varianti.varF.Clear(); }
            // The base model ALONE is also a possible state (no condition satisfied), unless two
            // variants are complementary on a single flag (one requires it, the other forbids it: one of the two is always present).
            // Without this, a wing or a floor that appears only with a certain flag would act as an occluder even when missing.
            if (varianti.varV.Count > 0 && !Complementari(varianti.varF))
            {
                varianti.varV.Insert(0, new Vector3[0]); varianti.varT.Insert(0, new int[0]); varianti.varF.Insert(0, new int[4]);
            }
            Vector3 mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), mx = -mn;
            foreach (Vector3 p in u1.v) { mn = Vector3.Min(mn, p); mx = Vector3.Max(mx, p); }
            foreach (Vector3[] vv in varianti.varV) foreach (Vector3 p in vv) { mn = Vector3.Min(mn, p); mx = Vector3.Max(mx, p); }
            float baseY = Mathf.Max(mn.y, 0f);
            if (mx.y - baseY < 6f || mx.x - mn.x < 6f || mx.z - mn.z < 6f) { infoOcc[idx] = VUOTO; return; }
            OccInfo oi = new OccInfo { mnx = mn.x, mny = baseY, mnz = mn.z, mxx = mx.x, mxy = mx.y, mxz = mx.z, lod = info.m_minLodDistance, info = info };
            Analysis a = new Analysis { idx = idx, oi = oi, v1 = u1.v.ToArray(), t1 = u1.t.ToArray(), gen = genForme,
                                      nome = info.name + (usatoLod ? " [partly LOD]" : "") + (varianti.varV.Count > 0 ? " [variants " + varianti.varV.Count + "]" : ""), soloLod = usatoLod };
            a.varV = varianti.varV; a.varT = varianti.varT;
            if (!usatoLod)
            {
                Union u2 = new Union();
                bool dummy = false;
                if (Componi(info, true, u2, ref dummy)) { a.v2 = u2.v.ToArray(); a.t2 = u2.t.ToArray(); }
            }
            lock (daAnalizzare) daAnalizzare.Enqueue(a);
            segnaleAnalisi.Set();
        }

        static void CicloAnalisi()
        {
            while (true)
            {
                segnaleAnalisi.WaitOne();
                while (true)
                {
                    Analysis a = null;
                    PoAnalysis ap = null;
                    lock (daAnalizzare)
                    {
                        if (daAnalizzare.Count > 0) a = daAnalizzare.Dequeue();
                    }
                    // [revision 9] Procedural Objects shapes only when no buildings are queued
                    if (a == null)
                        lock (daAnalizzarePo)
                        {
                            if (daAnalizzarePo.Count > 0) ap = daAnalizzarePo.Dequeue();
                        }
                    if (a == null && ap == null) break;
                    if (ap != null)
                    {
                        Interlocked.Increment(ref inAnalisiPo);
                        try { AnalizzaPo(ap); }
                        catch (Exception ex) { Loading.Una("Procedural Object shape", ex); ap.f.sc = null; ap.f.stato = 1; }
                        finally { Interlocked.Decrement(ref inAnalisiPo); }
                        continue;
                    }
                    Interlocked.Increment(ref inAnalisi);
                    try { Analizza(a); }
                    catch (Exception ex) { Loading.Una("building shape", ex); lock (richieste) if (a.gen == genForme) infoOcc[a.idx] = VUOTO; }
                    finally { Interlocked.Decrement(ref inAnalisi); }
                }
            }
        }

        sealed class MeshF { public float[] x, y, z; public int[] t; public int nt; }

        static MeshF Converti(Vector3[] v, int[] t)
        {
            if (v == null || t == null || v.Length == 0 || t.Length < 3) return null;
            int n = v.Length;
            MeshF m = new MeshF { x = new float[n], y = new float[n], z = new float[n], t = t, nt = t.Length / 3 };
            for (int i = 0; i < n; i++) { m.x[i] = v[i].x; m.y[i] = v[i].y; m.z[i] = v[i].z; }
            for (int i = 0; i < m.nt * 3; i++) if (t[i] < 0 || t[i] >= n) return null;
            return m;
        }

        // shape log: to understand which buildings act as occluders and how much
        static readonly object lockForme = new object();
        static string fileForme;
        static volatile string cartellaMod;

        static float Volume(float[] sc)
        {
            float v = 0f;
            if (sc != null) for (int i = 0; i + 5 < sc.Length; i += 6) v += (sc[i + 3] - sc[i]) * (sc[i + 4] - sc[i + 1]) * (sc[i + 5] - sc[i + 2]);
            return v;
        }

        static void RegistraForma(Analysis a, MeshF m1, MeshF m2)
        {
            try
            {
                OccInfo oi = a.oi;
                float vol = (oi.mxx - oi.mnx) * (oi.mxy - oi.mny) * (oi.mxz - oi.mnz);
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                string r = (a.nome ?? "?").Replace(';', ',') + ";" + m1.nt + ";" + (m2 != null ? m2.nt.ToString() : "-") + ";"
                    + (oi.mxx - oi.mnx).ToString("0.0", ci) + "x" + (oi.mxz - oi.mnz).ToString("0.0", ci) + "x" + (oi.mxy - oi.mny).ToString("0.0", ci) + ";"
                    + (oi.vicino != null ? oi.vicino.Length / 6 : 0) + ";" + (100f * Volume(oi.vicino) / Math.Max(vol, 1f)).ToString("0", ci) + ";"
                    + (oi.lontano != null ? oi.lontano.Length / 6 : 0) + ";" + (100f * Volume(oi.lontano) / Math.Max(vol, 1f)).ToString("0", ci) + ";" + oi.lod.ToString("0", ci)
                    + ";" + (oi.interno >= 0f ? oi.interno.ToString("0", ci) : "-");
                lock (lockForme)
                {
                    if (fileForme == null)
                    {
                        if (cartellaMod == null) return;
                        fileForme = Path.Combine(cartellaMod, "building_shapes.csv");
                        File.WriteAllText(fileForme, "building;triangles;lod_triangles;size;boxes;filled_volume_pct;lod_boxes;lod_volume_pct;lod_distance;interior_covered_pct\n");
                    }
                    File.AppendAllText(fileForme, r + "\n");
                }
            }
            catch (Exception) { }
        }

        // diagnostics: models that give little or no occlusion are saved as .obj (at most 25) to study them
        static int objSalvati, objPiccoli;

        static void SalvaObjSeScarsa(Analysis a, MeshF m)
        {
            try
            {
                OccInfo oi = a.oi;
                float vol = (oi.mxx - oi.mnx) * (oi.mxy - oi.mny) * (oi.mxz - oi.mnz);
                if (Volume(oi.vicino) > 0.2f * vol) return;
                // buildings with a footprint below 30 x 30 m: only the first 20; large ones (Duomo, palaces, stations) up to 60 in total
                bool grande = (oi.mxx - oi.mnx) * (oi.mxz - oi.mnz) > 900f;
                if (!grande && Interlocked.Increment(ref objPiccoli) > 20) return;
                if (cartellaMod == null || Interlocked.Increment(ref objSalvati) > 60) return;
                string dir = Path.Combine(cartellaMod, "debug_models");
                Directory.CreateDirectory(dir);
                string nome = a.nome ?? "unnamed";
                foreach (char ch in Path.GetInvalidFileNameChars()) nome = nome.Replace(ch, '_');
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append("# ").Append(a.nome).Append("  boxes ").Append(oi.vicino != null ? oi.vicino.Length / 6 : 0).Append('\n');
                for (int i = 0; i < m.x.Length; i++)
                    sb.Append("v ").Append(m.x[i].ToString("0.###", ci)).Append(' ').Append(m.y[i].ToString("0.###", ci)).Append(' ').Append(m.z[i].ToString("0.###", ci)).Append('\n');
                for (int t = 0; t + 2 < m.nt * 3; t += 3)
                    sb.Append("f ").Append(m.t[t] + 1).Append(' ').Append(m.t[t + 1] + 1).Append(' ').Append(m.t[t + 2] + 1).Append('\n');
                File.WriteAllText(Path.Combine(dir, nome + ".obj"), sb.ToString());
            }
            catch (Exception) { }
        }

        // ---- building interior: VISIBILITY method (Fable). The interior is what cannot be seen from any of ~200
        // directions (plus refinements where needed) through the real triangles of the model. Openings up to 2 m count as
        // closed (user's choice: gaining fps matters; windows and narrow porticoes do not empty the building).
        // Then: largest boxes, growth up to the walls, check that no grown face can be seen.
        const float APERTURA_CHIUSA = 2f;
        const int VERSIONE_FORME = 3;   // changes if the method changes: invalidates the memory on disk ([revision 24] boxes by visible surface)

        static OccMesh.Vis NuovoVis()
        {
            OccMesh.Vis v = new OccMesh.Vis();
            v.aperturaChiusa = APERTURA_CHIUSA;
            return v;
        }

        static bool[] InternoDi(OccInfo oi, MeshF m, out OccMesh.Grid g, out OccMesh.Vis vis)
        {
            g = OccMesh.NuovaGriglia(oi.mnx, oi.mny, oi.mnz, oi.mxx, oi.mxy, oi.mxz);
            vis = NuovoVis();
            return OccMesh.InternoVisibile(g, m.x, m.y, m.z, m.t, m.nt, vis);
        }

        // [revision 24] maximum boxes per building, by footprint. Before 8 (16 above 1600 m2): in the user's
        // city 198 buildings out of 1009 reached the limit, 131 of them with less than half of the volume covered (the most
        // limited were the medium ones, 400-1600 m2). The stop criterion (3% of the first) avoids crumbs.
        static int QuanteScatole(OccMesh.Grid g)
        {
            float pianta = (g.nx * g.dx) * (g.nz * g.dz);
            return pianta > 1600f ? 32 : (pianta > 400f ? 20 : 12);
        }

        // ---- shape memory on disk: the calculation is heavy (tenths of a second, seconds for monuments) and is done
        // only once per model. Key = hash of vertices, triangles, variants and LOD + method version.
        static ulong Impronta(Analysis a)
        {
            ulong h = 1469598103934665603UL;
            h = Mescola(h, VERSIONE_FORME); h = Mescola(h, a.soloLod ? 1 : 0); h = Mescola(h, 2);   // (2 = visibility method; value kept so as not to invalidate shapes already saved)
            h = MescolaMesh(h, a.v1, a.t1);
            h = Mescola(h, a.varV.Count);
            for (int k = 0; k < a.varV.Count; k++) h = MescolaMesh(h, a.varV[k], a.varT[k]);
            h = MescolaMesh(h, a.v2, a.t2);
            OccInfo oi = a.oi;
            h = MescolaF(h, oi.mnx); h = MescolaF(h, oi.mxx); h = MescolaF(h, oi.mny);
            h = MescolaF(h, oi.mxy); h = MescolaF(h, oi.mnz); h = MescolaF(h, oi.mxz);
            return h;
        }
        static ulong MescolaF(ulong h, float f) { return Mescola(h, BitConverter.ToInt32(BitConverter.GetBytes(f), 0)); }
        static ulong Mescola(ulong h, int x) { unchecked { for (int b = 0; b < 4; b++) { h ^= (byte)(x >> (8 * b)); h *= 1099511628211UL; } } return h; }
        static ulong MescolaMesh(ulong h, Vector3[] v, int[] t)
        {
            if (v == null || t == null) return Mescola(h, -1);
            h = Mescola(h, v.Length); h = Mescola(h, t.Length);
            for (int i = 0; i < v.Length; i++)
            {
                h = Mescola(h, (int)Math.Round(v[i].x * 1000f)); h = Mescola(h, (int)Math.Round(v[i].y * 1000f)); h = Mescola(h, (int)Math.Round(v[i].z * 1000f));
            }
            for (int i = 0; i < t.Length; i++) h = Mescola(h, t[i]);
            return h;
        }

        // A SINGLE file (shape_cache.bin): read entirely once at startup, on an analysis thread, then new shapes are
        // appended at the end. Record: hash, version, near boxes, far boxes. A damaged record (game closed
        // while writing) stops the reading there: what follows is recomputed.
        static readonly object lockMemoria = new object();
        static Dictionary<ulong, float[][]> memoria;

        static string FileMemoria()
        {
            if (cartellaMod == null) return null;
            return Path.Combine(cartellaMod, "shape_cache.bin");
        }

        static void CaricaMemoria()
        {
            lock (lockMemoria)
            {
                if (memoria != null) return;
                memoria = new Dictionary<ulong, float[][]>();
                string f = FileMemoria();
                if (f == null) return;
                long buoni = 0;
                int vecchi = 0;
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
                                    float[] vic = LeggiScatole(r), lon = LeggiScatole(r);
                                    if (ver == VERSIONE_FORME && vic != null)
                                    {
                                        if (memoria.ContainsKey(h)) vecchi++;
                                        memoria[h] = new float[][] { vic, lon };
                                    }
                                    else vecchi++;
                                    buoni = r.BaseStream.Position;
                                }
                                catch (Exception) { break; }
                            }
                        }
                    // damaged tail: it is cut, so new records are appended after the last good one
                    if (File.Exists(f) && new FileInfo(f).Length != buoni)
                        using (FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Write)) fs.SetLength(buoni);
                }
                catch (Exception ex) { Loading.Una("shape cache, reading", ex); }
                // [revision 24] the file is written only by appending at the end: shapes from old versions of the method (and any
                // duplicates) stayed forever. If there are any, the file is rewritten with only the valid shapes.
                if (vecchi > 0) RiscriviMemoria(f);
            }
        }

        // to be called with lockMemoria held: new file alongside, then it replaces the old one (if something goes wrong the old
        // one stays, and it works anyway)
        static void RiscriviMemoria(string f)
        {
            string tmp = f + ".tmp";
            try
            {
                using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                using (BinaryWriter w = new BinaryWriter(fs))
                    foreach (KeyValuePair<ulong, float[][]> kv in memoria)
                    {
                        w.Write(kv.Key); w.Write(VERSIONE_FORME);
                        ScriviScatole(w, kv.Value[0]); ScriviScatole(w, kv.Value[1]);
                    }
                File.Delete(f);
                File.Move(tmp, f);
            }
            catch (Exception ex) { Loading.Una("shape cache, rewriting", ex); try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { } }
        }

        static bool LeggiMemoria(ulong h, OccInfo oi)
        {
            CaricaMemoria();
            float[][] e;
            lock (lockMemoria)
            {
                if (!memoria.TryGetValue(h, out e)) return false;
                // damaged but readable file: a box outside the model bounds would cover things in view -> it is recomputed
                if (!ScatoleDentro(e[0], oi) || !ScatoleDentro(e[1], oi)) { memoria.Remove(h); return false; }
            }
            oi.vicino = (float[])e[0].Clone(); oi.lontano = e[1] != null ? (float[])e[1].Clone() : null;
            return true;
        }
        static bool ScatoleDentro(float[] a, OccInfo oi)
        {
            if (a == null) return true;
            const float M = 0.6f;
            for (int i = 0; i + 5 < a.Length; i += 6)
                if (a[i] < oi.mnx - M || a[i + 3] > oi.mxx + M || a[i + 1] < oi.mny - M || a[i + 4] > oi.mxy + M || a[i + 2] < oi.mnz - M || a[i + 5] > oi.mxz + M) return false;
            return true;
        }
        static float[] LeggiScatole(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            if (n > 6 * 64 || n % 6 != 0) throw new IOException("damaged cache");
            float[] a = new float[n];
            for (int i = 0; i < n; i++) { a[i] = r.ReadSingle(); if (float.IsNaN(a[i]) || float.IsInfinity(a[i])) throw new IOException("damaged cache"); }
            return a;
        }
        static void ScriviMemoria(ulong h, OccInfo oi)
        {
            CaricaMemoria();
            lock (lockMemoria)
            {
                if (oi.vicino == null || memoria.ContainsKey(h)) return;
                memoria[h] = new float[][] { (float[])oi.vicino.Clone(), oi.lontano != null ? (float[])oi.lontano.Clone() : null };
                Aggiungi(h, oi.vicino, oi.lontano);
            }
        }
        // to be called with lockMemoria held
        static void Aggiungi(ulong h, float[] vic, float[] lon)
        {
            try
            {
                string f = FileMemoria();
                if (f == null) return;
                using (FileStream fs = new FileStream(f, FileMode.Append, FileAccess.Write))
                using (BinaryWriter w = new BinaryWriter(fs))
                {
                    w.Write(h); w.Write(VERSIONE_FORME);
                    ScriviScatole(w, vic); ScriviScatole(w, lon);
                }
            }
            catch (Exception ex) { Loading.Una("shape cache, writing", ex); }
        }
        static void ScriviScatole(BinaryWriter w, float[] a)
        {
            if (a == null) { w.Write(-1); return; }
            w.Write(a.Length);
            for (int i = 0; i < a.Length; i++) w.Write(a[i]);
        }

        static int daMemoria, inAnalisi;

        public static void ContaForme(out int fatti, out int coda, out int memoria)
        {
            fatti = analizzati; memoria = daMemoria;
            int c;
            lock (richieste) c = richieste.Count;
            lock (daAnalizzare) c += daAnalizzare.Count;
            coda = c + Thread.VolatileRead(ref inAnalisi);
        }

        static void Analizza(Analysis a)
        {
            OccInfo oi = a.oi;
            MeshF m1 = Converti(a.v1, a.t1);
            if (m1 == null) { lock (richieste) if (a.gen == genForme) infoOcc[a.idx] = VUOTO; return; }
            MeshF m2 = Converti(a.v2, a.t2);
            ulong imp = 0;
            try { imp = Impronta(a); } catch (Exception) { imp = 0; }
            if (imp != 0 && LeggiMemoria(imp, oi))
            {
                lock (richieste) { if (a.gen != genForme) return; infoOcc[a.idx] = oi; }   // [revision 28]
                if (Settings.Diagnostica) RegistraForma(a, m1, m2);
                if (oi.lontano == null) Interlocked.Increment(ref senzaLod);
                Interlocked.Increment(ref analizzati);
                Interlocked.Increment(ref daMemoria);
                return;
            }
            OccMesh.Grid g;
            OccMesh.Vis vis1;
            bool[] d1;
            // for the final check: every model the game can draw (base, base + each variant)
            List<MeshF> modelli = new List<MeshF>(); List<OccMesh.Vis> viste = new List<OccMesh.Vis>();
            MeshF tutte = m1;
            if (a.varV.Count == 0)
            {
                d1 = InternoDi(oi, m1, out g, out vis1);
                modelli.Add(m1); viste.Add(vis1);
            }
            else
            {
                // valid for ANY variant: only the interior common to "base + variant" for every variant is kept
                d1 = null; g = null;
                List<Vector3> tv = new List<Vector3>(a.v1); List<int> tt = new List<int>(a.t1);
                for (int k = 0; k < a.varV.Count; k++)
                {
                    Union u = new Union();
                    u.Aggiungi(a.v1, a.t1, false, Matrix4x4.identity);
                    u.Aggiungi(a.varV[k], a.varT[k], false, Matrix4x4.identity);
                    MeshF mk = Converti(u.v.ToArray(), u.t.ToArray());
                    if (mk == null) mk = m1;   // variant with broken indices: only the base model counts (conservative)
                    OccMesh.Grid gk;
                    OccMesh.Vis vk;
                    bool[] dk = InternoDi(oi, mk, out gk, out vk);
                    if (d1 == null) { d1 = dk; g = gk; }
                    else for (int i = 0; i < d1.Length; i++) d1[i] = d1[i] && dk[i];
                    modelli.Add(mk); viste.Add(vk);
                    int b = tv.Count;
                    tv.AddRange(a.varV[k]);
                    foreach (int x in a.varT[k]) tt.Add(x + b);
                    if (a.gen != genForme) return;
                }
                if (d1 == null) { d1 = InternoDi(oi, m1, out g, out vis1); modelli.Add(m1); viste.Add(vis1); }
                MeshF mt = Converti(tv.ToArray(), tt.ToArray());
                if (mt != null) tutte = mt;
            }
            if (a.gen != genForme) return;
            int quante = QuanteScatole(g);
            float[] nucleo = OccMesh.ScatoleMassime(g, d1, 2f, quante);
            if (Settings.Diagnostica)
            {
                // [revision 24] how much of the interior the chosen boxes cover (they are disjoint, before growth)
                int nInt = 0;
                for (int i = 0; i < d1.Length; i++) if (d1[i]) nInt++;
                if (nInt > 0) oi.interno = 100f * Volume(nucleo) / (nInt * g.dx * g.dy * g.dz);
            }
            // growth stops at the first surface of ANY variant; then the check on every model moves
            // back the grown faces that would be visible
            float[] cresciute = (float[])nucleo.Clone();
            OccMesh.Cresci(cresciute, tutte.x, tutte.y, tutte.z, tutte.t, tutte.nt, g);
            for (int k = 0; k < modelli.Count; k++)
            {
                int ta, sa;
                MeshF mk = modelli[k];
                cresciute = OccMesh.Verifica(nucleo, cresciute, g, mk.x, mk.y, mk.z, mk.t, mk.nt, viste[k], out ta, out sa);
            }
            oi.vicino = cresciute;
            if (a.soloLod)
            {
                // the LOD is an approximation of the real model: half a meter of margin toward the inside
                float[] v = (float[])oi.vicino.Clone();
                for (int i = 0; i + 5 < v.Length; i += 6)
                {
                    v[i] += 0.5f; v[i + 2] += 0.5f; v[i + 3] -= 0.5f; v[i + 5] -= 0.5f; v[i + 4] -= 0.5f;
                    if (v[i + 3] <= v[i]) { v[i + 3] = v[i]; v[i + 4] = v[i + 1]; }
                    if (v[i + 5] <= v[i + 2]) { v[i + 5] = v[i + 2]; v[i + 4] = v[i + 1]; }
                }
                oi.lontano = v;
                m2 = null;
            }
            if (m2 != null)
            {
                OccMesh.Grid g2;
                OccMesh.Vis vis2;
                bool[] d2 = InternoDi(oi, m2, out g2, out vis2);
                for (int i = 0; i < d1.Length && i < d2.Length; i++) d2[i] = d2[i] && d1[i];
                float[] lonN = OccMesh.ScatoleMassime(g, d2, 2f, quante);
                // valid for both: grows only as far as both models reach
                float[] c1 = (float[])lonN.Clone(), c2 = (float[])lonN.Clone();
                OccMesh.Cresci(c1, tutte.x, tutte.y, tutte.z, tutte.t, tutte.nt, g);
                OccMesh.Cresci(c2, m2.x, m2.y, m2.z, m2.t, m2.nt, g2);
                float[] lon = (float[])lonN.Clone();
                for (int i = 0; i + 5 < lon.Length; i += 6)
                    for (int k = 0; k < 3; k++)
                    {
                        lon[i + k] = Math.Max(c1[i + k], c2[i + k]);
                        lon[i + 3 + k] = Math.Min(c1[i + 3 + k], c2[i + 3 + k]);
                    }
                int ta, sa;
                lon = OccMesh.Verifica(lonN, lon, g2, m2.x, m2.y, m2.z, m2.t, m2.nt, vis2, out ta, out sa);
                for (int k = 0; k < modelli.Count; k++)
                {
                    MeshF mk = modelli[k];
                    lon = OccMesh.Verifica(lonN, lon, g, mk.x, mk.y, mk.z, mk.t, mk.nt, viste[k], out ta, out sa);
                }
                oi.lontano = lon;
            }
            lock (richieste) { if (a.gen != genForme) return; infoOcc[a.idx] = oi; }   // [revision 28]
            if (imp != 0) ScriviMemoria(imp, oi);
            if (Settings.Diagnostica) { RegistraForma(a, m1, m2); SalvaObjSeScarsa(a, m1); }
            if (oi.lontano == null) Interlocked.Increment(ref senzaLod);
            Interlocked.Increment(ref analizzati);
        }

        // ------------------------------------------------------------------ terrain
        // Occluder = horizontal square at the MINIMUM height of the terrain DRAWN in the cell. The game draws the
        // detail heights (4 m grid, already modified by networks that raise/lower, quays, buildings that
        // flatten) where the area has detail, elsewhere the final ones (16 m). The minimum is taken among raw, final and
        // detail heights on the points of the 4 m grid: between the points the terrain is interpolated, so the minimum is exact.
        // The whole calculation runs on a low-priority thread; when the game modifies the terrain, the touched cells
        // IMMEDIATELY stop acting as occluders (NaN) and come back after the recalculation.
        static float prossimoControlloVicino;
        static readonly Queue<int> celleSporche = new Queue<int>();
        static bool[] cellaInCoda = new bool[TG * TG];
        static readonly object bloccoTerreno = new object();
        static Thread threadTerreno;
        static volatile bool rifaiTerreno;
        static int versioneTerreno, versioneLavoro;   // changes at every terrain modification made by the game
        static int cursoreGiro;
        static int[] genCella = new int[TG * TG];      // grows when the game modifies the cell: a calculation started before is not written

        // fine = false: networks with the rule of revision 25 only (first pass after loading, see CicloTerreno)
        static void CalcolaCella(TerrainManager tm, int i, int j, bool fine)
        {
            float meta = TG * TCELLA * 0.5f;
            int kc = j * TG + i;
            int g0 = Thread.VolatileRead(ref genCella[kc]);
            // [revision 26] networks that cut the terrain: one floor per 16 m sub-cell, only where they really pass
            float[] rete = reteLavoro;
            float sottoReti;   // floor of the whole cell (rule of revision 25, see TagliaTerreno)
            if (TagliaTerreno(i, j, rete, fine, out sottoReti)) { cellaConReti[kc] = false; ScriviCella(i, j, float.NaN, g0); return; }
            cellaConReti[kc] = sottoReti < float.MaxValue;
            const int SUB = 16; // points every 4 m (detail grid)
            float min = float.MaxValue;
            float[] sub = subLavoro;   // [revision 18] minimums of the 16 sub-cells (terrain thread only)
            for (int n = 0; n < 16; n++) sub[n] = float.MaxValue;
            for (int sz = 0; sz <= SUB; sz++)
                for (int sx = 0; sx <= SUB; sx++)
                {
                    float x = -meta + i * TCELLA + sx * (TCELLA / SUB);
                    float z = -meta + j * TCELLA + sz * (TCELLA / SUB);
                    Vector3 v = new Vector3(x, 0f, z);
                    float h = tm.SampleDetailHeight(v);                          // meters; without detail it uses the final ones
                    if ((sx & 3) == 0 && (sz & 3) == 0)
                    {
                        h = Mathf.Min(h, tm.SampleRawHeightSmooth(v));
                        // final: coordinates of the 16 m grid and units of 1/64 m
                        h = Mathf.Min(h, tm.SampleFinalHeightSmooth(x / 16f + 540f, z / 16f + 540f) * 0.015625f);
                    }
                    if (float.IsNaN(h)) { ScriviCella(i, j, float.NaN, g0); return; }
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
            if (sottoReti < min) min = sottoReti;
            // [revision 18] same rule for the sub-cells, 1 m margin.
            // [revision 26] each sub-cell is lowered only below the networks that pass IN it (before: below the lowest
            // point of every network touching the 64 m cell, for all 16 sub-cells). A sub-cell is drawn only where it
            // is higher than its parent (SOGLIA_FINE), so it can never go below the parent: the parent keeps the rule
            // of revision 25 (lowest point of every segment whose box touches the cell).
            // [revision 26b] The parent does NOT take the minimum of the sub-cells: their safety margins (half width
            // + RETE_LATO, junction boxes) reach into neighbouring cells, and through the parent they lowered the 64 m
            // cells and the 256 m blocks used beyond 3 km: a road in a valley next to a block opened the whole
            // distant crest (17/12, a city 11 km away left drawn).
            // [revision 26b] and never below the floor of the parent: where the margins of a network that does not touch
            // the cell lowered a sub-cell, it stays as in revision 25, never lower (a sub-cell 0.5 m lower could also
            // fall under the SOGLIA_FINE threshold and leave the parent, lower, in its place)
            // [revision 28] so, with the parent floor computed exactly as in revision 25 (same grid, see TagliaTerreno),
            // every occluder height here is >= that of revision 25: max(rete, padre) >= padre gives min(sub, max(rete, padre))
            // >= min(sub, padre), and the parent cell (and the 256 m blocks made from it) is the same. The fine walls are
            // all drawn (Parete, tutte) and the screen cull of a sub-cell looks at its whole column, so the higher steps
            // do not open gaps in the buffer that the flat revision 25 sub-cells did not have.
            for (int n = 0; n < 16; n++) sub[n] = Math.Min(sub[n], Math.Max(rete[n], sottoReti)) - 1f;
            ScriviCella(i, j, min - 1f, g0, sub);   // 1 m margin for rounding
        }
        static readonly float[] subLavoro = new float[16];
        static readonly float[] reteLavoro = new float[16];   // [revision 26] network floors per sub-cell (terrain thread only)

        static void ScriviCella(int i, int j, float q, int g0) { ScriviCella(i, j, q, g0, null); }
        static void ScriviCella(int i, int j, float q, int g0, float[] sub)
        {
            int k = j * TG + i;
            lock (bloccoTerreno)
            {
                if (genCella[k] != g0) return;   // modified by the game during the calculation: stays excluded, it is already queued
                // [revision 3] "write" only if a value really changes. The safety sweep of the terrain thread
                // continuously rewrites the same cells with the same values: counting them all, buffer reuse with a
                // still camera (PuoRiusare) never triggered with the terrain occluder on.
                float prima = terrMin[k];
                bool cambiata = !(prima == q || (float.IsNaN(prima) && float.IsNaN(q)));
                terrMin[k] = q;
                if (cambiata && !(q >= prima)) SegnaAbbasso(i, j, i, j);   // [revision 29c] lower, or excluded / included
                // [revision 18] sub-cells in the same step: excluded (NaN) if the parent is excluded
                bool fineGiu = false;
                bool senza = sub == null || float.IsNaN(q);
                for (int n = 0; n < 16; n++)
                {
                    int kf = (j * 4 + (n >> 2)) * FG + i * 4 + (n & 3);
                    float v = senza ? float.NaN : sub[n], pf = terrFine[kf];
                    if (pf == v || (float.IsNaN(pf) && float.IsNaN(v))) continue;
                    terrFine[kf] = v;
                    cambiata = true;
                    if (!float.IsNaN(pf) && !(v >= pf)) fineGiu = true;
                }
                if (AggiornaCella4(i, j)) cambiata = true;
                if (cambiata)
                {
                    Interlocked.Increment(ref terrenoScritture);
                    if (fineGiu) SegnaGruppiIntorno(i, j);   // [revision 18] sub-cell lowered or excluded
                    // [fable] occluder lowered or excluded by the terrain thread (cut discovered by the periodic check):
                    // what it covered may have been uncovered, and no notification from the game arrives AFTER this write
                    if (!float.IsNaN(prima) && !(q >= prima)) SegnaGruppiIntorno(i, j);
                }
            }
        }

        // [revision 29c] a terrain cell went lower (or stopped counting): besides what it covered, the shadows that can land
        // on it come from up to OMBRA_MAX away, so the neighbouring 384 m squares are tested again too
        static void SegnaGruppiIntorno(int i, int j)
        {
            int gi = i / 6, gj = j / 6;
            for (int b = Math.Max(0, gj - 1); b <= Math.Min(NG - 1, gj + 1); b++)
                for (int a = Math.Max(0, gi - 1); a <= Math.Min(NG - 1, gi + 1); a++)
                    SegnaGruppoCambiato(b * NG + a);
        }

        // networks or buildings that "cut" the terrain (underpasses, trenches, clipping assets): there the terrain is not solid
        // Buildings that cut the terrain (underpasses, metro entrances...): cell excluded (true).
        // Networks that cut: padre = lowest point of every segment whose box touches the cell (rule of revision 25, +infinity
        // if none); rete[n] = floor of sub-cell n (index b * 4 + a, a along x, b along z), that is the lowest point of the
        // networks that pass in that sub-cell; float.MaxValue where none passes. rete is not computed (left at MaxValue)
        // when padre is +infinity, and is float.MinValue everywhere (= parent floor) with fine = false.
        // [revision 26] Before, ALL the cell was lowered below the lowest point of the whole box of every segment touching it:
        // a road running along a crest and then going down the hill lowered the crest to the bottom of the descent, and
        // the crest stopped covering what lies behind it (hairpins, valley, city). Now each segment is followed along its
        // curve (the Bezier curve of its center line) and lowers only the sub-cells it really crosses, below the lowest
        // point of its own box (the game computes it from the drawn shape). Margins, all on the safe side:
        //  - sideways: half width of the network + RETE_LATO (the game cuts the terrain inside the road edges; the
        //    model can be a little wider; the drawn edges differ a little from the center curve);
        //  - downward: RETE_SOTTO below the lowest point of the segment box (which holds m_minHeight of the network);
        //  - edges moved by other mods beyond the margin (segment box wider than the curve): whole cell, as before;
        //  - junctions: the box of the node (with the corners of the intersection) widened, below its lowest point.
        // Anything that does not add up (nodes missing, curve too long, non-finite numbers): the whole cell below the
        // lowest point of the segment box, as before.
        const float RETE_LATO = 8f;      // m beyond the half width of the network
        const float RETE_PASSO = 2f;     // m between two samples along the curve
        const float RETE_SOTTO = 0.5f;   // m below (CalcolaCella then removes 1 m more)
        const float NODO_LATO = 6f;      // m beyond the box of a junction

        static bool TagliaTerreno(int i, int j, float[] rete, bool fine, out float padre)
        {
            padre = float.MaxValue;
            for (int n = 0; n < 16; n++) rete[n] = float.MaxValue;
            float meta = TG * TCELLA * 0.5f;
            float x0 = -meta + i * TCELLA, x1 = x0 + TCELLA, z0 = -meta + j * TCELLA, z1 = z0 + TCELLA;
            NetManager nm = NetManager.instance;
            NetSegment[] seg = nm.m_segments.m_buffer;
            ushort[] sg = nm.m_segmentGrid;
            BuildingManager bm = BuildingManager.instance;
            Building[] bb = bm.m_buildings.m_buffer;
            ushort[] bg = bm.m_buildingGrid;
            // [revision 28] first exactly the rule of revision 25 (same grid, same test): buildings that cut the terrain,
            // and the floor of the parent cell = lowest point of every segment whose box touches the cell
            for (int gz = Math.Max(0, j - 2); gz <= Math.Min(TG - 1, j + 2); gz++)
                for (int gx = Math.Max(0, i - 2); gx <= Math.Min(TG - 1, i + 2); gx++)
                {
                    ushort s = sg[gz * TG + gx];
                    int guardia = 0;
                    while (s != 0 && guardia++ < 65536)
                    {
                        NetInfo ni = seg[s].Info;
                        if (ni != null && ni.m_clipTerrain)
                        {
                            Bounds b = seg[s].m_bounds;
                            if (b.max.x >= x0 && b.min.x <= x1 && b.max.z >= z0 && b.min.z <= z1 && b.min.y < padre) padre = b.min.y;
                            AbbassaFondo(b.min.y);   // [revision 29c] see FondoSuolo
                        }
                        s = seg[s].m_nextGridSegment;
                    }
                    ushort k = bg[gz * TG + gx];
                    guardia = 0;
                    while (k != 0 && guardia++ < 65536)
                    {
                        BuildingInfo bi = bb[k].Info;
                        if (bi != null && bi.m_clipTerrain)
                        {
                            Vector3 p = bb[k].m_position;
                            float r = Mathf.Max(bi.m_cellWidth, bi.m_cellLength) * 8f * 0.75f + Math.Abs(SpostamentoLotto(bi, bb[k].m_length));   // [revision 36]
                            if (p.x + r >= x0 && p.x - r <= x1 && p.z + r >= z0 && p.z - r <= z1) return true;
                        }
                        k = bb[k].m_nextGridBuilding;
                    }
                }
            // [revision 28] no segment touches the cell: the sub-cell floors could not change anything (CalcolaCella
            // takes max(rete, padre) and padre is +infinity), so they are not computed
            if (padre >= float.MaxValue) return false;
            // first pass after loading: the rule of revision 25 (every sub-cell below the parent floor), so the terrain
            // is ready as soon as before; the following pass refines it (CicloTerreno)
            if (!fine) { for (int n = 0; n < 16; n++) rete[n] = float.MinValue; return false; }
            NetNode[] nodi = nm.m_nodes.m_buffer;
            ushort[] ng = nm.m_nodeGrid;
            for (int gz = Math.Max(0, j - 2); gz <= Math.Min(TG - 1, j + 2); gz++)
                for (int gx = Math.Max(0, i - 2); gx <= Math.Min(TG - 1, i + 2); gx++)
                {
                    // junctions (the node grid has the same 64 m cells)
                    ushort nd = ng[gz * TG + gx];
                    int guardia = 0;
                    while (nd != 0 && guardia++ < 65536)
                    {
                        // the game cuts the terrain of a junction for each attached segment whose network cuts it
                        // (NetNode.UpdateJunctionTerrain), even when the network of the node itself does not
                        NetInfo ni = nodi[nd].Info;
                        bool taglia = false, suT = false;
                        float hw = 0f, mh = 0f;
                        if (ni != null)
                        {
                            hw = ni.m_halfWidth;
                            if (ni.m_clipTerrain)
                            {
                                taglia = true; suT = SuTerreno(ni);
                                if (Finito(ni.m_minHeight)) mh = ni.m_minHeight;
                            }
                        }
                        for (int q = 0; q < 8; q++)
                        {
                            ushort sq = nodi[nd].GetSegment(q);
                            if (sq == 0 || sq >= seg.Length) continue;
                            NetInfo si = seg[sq].Info;
                            if (si == null) continue;
                            if (si.m_halfWidth > hw) hw = si.m_halfWidth;
                            if (!si.m_clipTerrain) continue;
                            taglia = true;
                            if (SuTerreno(si)) suT = true;
                            if (Finito(si.m_minHeight) && si.m_minHeight < mh) mh = si.m_minHeight;
                        }
                        if (taglia) NodoTaglia(ref nodi[nd], hw, mh, suT, x0, z0, rete);
                        nd = nodi[nd].m_nextGridNode;
                    }
                }
            // segments, followed along their curve: the grid holds them in the cell of their middle point; one cell more
            // than for the parent (192 m), for the side margins. Segments with a box wider than about 330 m (only with mods) could
            // reach the cell from farther away: while the map has one, this rule is off (see ControllaRetiLunghe).
            for (int gz = Math.Max(0, j - 3); gz <= Math.Min(TG - 1, j + 3); gz++)
                for (int gx = Math.Max(0, i - 3); gx <= Math.Min(TG - 1, i + 3); gx++)
                {
                    ushort s = sg[gz * TG + gx];
                    int guardia = 0;
                    while (s != 0 && guardia++ < 65536)
                    {
                        NetInfo ni = seg[s].Info;
                        if (ni != null && ni.m_clipTerrain)
                        {
                            Bounds b = seg[s].m_bounds;
                            float R = ni.m_halfWidth + RETE_LATO;
                            if (!Finito(R) || (b.max.x + R >= x0 && b.min.x - R <= x1 && b.max.z + R >= z0 && b.min.z - R <= z1))
                                SegmentoTaglia(ref seg[s], nodi, ni, b, x0, z0, rete);
                        }
                        s = seg[s].m_nextGridSegment;
                    }
                }
            return false;
        }

        // [revision 26] the whole cell below y (the rule used before for every segment)
        static void TuttaSotto(float[] rete, float y)
        {
            for (int n = 0; n < 16; n++) if (y < rete[n]) rete[n] = y;
        }

        // [revision 26] sub-cells of the cell (x0, z0) touched by the rectangle [ax, bx] x [az, bz]: floor at most y
        static void RettangoloSotto(float[] rete, float x0, float z0, float ax, float az, float bx, float bz, float y)
        {
            if (bx < x0 || ax > x0 + TCELLA || bz < z0 || az > z0 + TCELLA) return;
            int a0 = Mathf.Clamp((int)Math.Floor((ax - x0) / FCELLA), 0, 3), a1 = Mathf.Clamp((int)Math.Floor((bx - x0) / FCELLA), 0, 3);
            int b0 = Mathf.Clamp((int)Math.Floor((az - z0) / FCELLA), 0, 3), b1 = Mathf.Clamp((int)Math.Floor((bz - z0) / FCELLA), 0, 3);
            for (int c = b0; c <= b1; c++)
                for (int a = a0; a <= a1; a++)
                    if (y < rete[c * 4 + a]) rete[c * 4 + a] = y;
        }

        static bool Finito(float v) { return !float.IsNaN(v) && !float.IsInfinity(v) && Math.Abs(v) < 100000f; }

        // [revision 26] a segment that cuts the terrain, followed along its curve
        static void SegmentoTaglia(ref NetSegment s, NetNode[] nodi, NetInfo ni, Bounds b, float x0, float z0, float[] rete)
        {
            float fondo = b.min.y;
            if (!Finito(fondo)) fondo = -1000f;   // box not readable: everything goes below (excluded in practice)
            // the game adds m_minHeight of the network to the lowest point of the box: a positive value would raise it
            else if (Finito(ni.m_minHeight) && ni.m_minHeight > 0f) fondo -= ni.m_minHeight;
            // networks whose model is laid on the terrain by the shader (height map): it can be lower than the curve
            // between the two ends. For them the rule of before (whole cell below the lowest point of the box).
            if (SuTerreno(ni)) { TuttaSotto(rete, fondo); return; }
            ushort na = s.m_startNode, ne = s.m_endNode;
            const NetNode.Flags CREATO = NetNode.Flags.Created;
            if (na == 0 || ne == 0 || na >= nodi.Length || ne >= nodi.Length
                || (nodi[na].m_flags & CREATO) == 0 || (nodi[ne].m_flags & CREATO) == 0) { TuttaSotto(rete, fondo); return; }
            Vector3 p0 = nodi[na].m_position, p3 = nodi[ne].m_position, p1, p2;
            bool smS = (nodi[na].m_flags & NetNode.Flags.Middle) != 0, smE = (nodi[ne].m_flags & NetNode.Flags.Middle) != 0;
            NetSegment.CalculateMiddlePoints(p0, s.m_startDirection, p3, s.m_endDirection, smS, smE, out p1, out p2);
            float lung = (p1 - p0).magnitude + (p2 - p1).magnitude + (p3 - p2).magnitude;
            if (!Finito(lung) || lung > 2000f || !Finito(p0.x) || !Finito(p0.y) || !Finito(p0.z) || !Finito(p1.x) || !Finito(p1.y) || !Finito(p1.z)
                || !Finito(p2.x) || !Finito(p2.y) || !Finito(p2.z) || !Finito(p3.x) || !Finito(p3.y) || !Finito(p3.z)) { TuttaSotto(rete, fondo); return; }
            // mods that move the drawn edges (Node Controller, Adaptive Networks...) patch NetSegment.CalculateCorner: the
            // box of the game follows the edges, the center curve does not. Box wider than the control points of the curve
            // + half width + RETE_LATO on any side: the edges are not where the curve says, rule of before.
            float lim = ni.m_halfWidth + RETE_LATO;
            if (!Finito(lim) || !Finito(b.min.x) || !Finito(b.max.x) || !Finito(b.min.z) || !Finito(b.max.z) || b.min.x < Math.Min(Math.Min(p0.x, p1.x), Math.Min(p2.x, p3.x)) - lim
                || b.max.x > Math.Max(Math.Max(p0.x, p1.x), Math.Max(p2.x, p3.x)) + lim
                || b.min.z < Math.Min(Math.Min(p0.z, p1.z), Math.Min(p2.z, p3.z)) - lim
                || b.max.z > Math.Max(Math.Max(p0.z, p1.z), Math.Max(p2.z, p3.z)) + lim) { TuttaSotto(rete, fondo); return; }
            int n = Mathf.Clamp(Mathf.CeilToInt(lung / RETE_PASSO), 1, 1000);
            // height: the lowest point of the box the game itself computes from the drawn shape (NetSegment.UpdateBounds:
            // the four corners from CalculateCorner, the control points of both drawn edges, plus m_minHeight of the network,
            // a value set by the author of the asset: a model that goes deeper than it is not covered, as before).
            // The drawn road can differ from the curve between the two nodes (ends pulled back from junctions and set to
            // the node height, flat ends at bends, averaged directions at middle nodes), so its height is not followed
            // along the curve: every sub-cell the segment crosses goes below the lowest drawn point of the whole segment.
            // Only the position (x, z) comes from the curve.
            float yS = fondo - RETE_SOTTO;
            // samples are evenly spaced in t, and a Bezier curve moves at most 3 x the longest side of its control polygon
            // per unit of t, so two samples are never farther apart than 3 x lung / n: half of it on each side
            float R = ni.m_halfWidth + RETE_LATO + 1.5f * lung / n;
            float cx0 = x0 - R, cx1 = x0 + TCELLA + R, cz0 = z0 - R, cz1 = z0 + TCELLA + R;
            for (int k = 0; k <= n; k++)
            {
                float t = (float)k / n, u = 1f - t;
                Vector3 p = u * u * u * p0 + 3f * u * u * t * p1 + 3f * u * t * t * p2 + t * t * t * p3;
                if (p.x < cx0 || p.x > cx1 || p.z < cz0 || p.z > cz1) continue;
                RettangoloSotto(rete, x0, z0, p.x - R, p.z - R, p.x + R, p.z + R, yS);
            }
        }

        // [revision 26] a model of the network that the shader lays on the terrain height map (NetInfo.Segment.m_requireHeightMap,
        // set by the game from the material): its vertices do not follow the curve. (m_followTerrain only changes how
        // the game finds directions, not the drawn shape: it does not matter here.)
        static bool SuTerreno(NetInfo ni)
        {
            NetInfo.Segment[] ss = ni.m_segments;
            if (ss != null)
                for (int k = 0; k < ss.Length; k++)
                    if (ss[k] != null && ss[k].m_requireHeightMap) return true;
            return false;
        }

        // [revision 26] a junction (or the end of a network) that cuts the terrain: its box with the corners, widened
        static void NodoTaglia(ref NetNode nd, float halfWidth, float minHeight, bool suTerreno, float x0, float z0, float[] rete)
        {
            Bounds b = nd.m_bounds;
            Vector3 p = nd.m_position;
            Vector3 mn = b.min, mx = b.max;
            if (!Finito(p.x) || !Finito(p.y) || !Finito(p.z)) return;
            if (!Finito(halfWidth)) { TuttaSotto(rete, Finito(b.min.y) ? Math.Min(p.y, b.min.y) - 10f : -1000f); return; }   // broken asset
            float r = halfWidth * 1.5f + NODO_LATO;
            float ax = p.x - r, bx = p.x + r, az = p.z - r, bz = p.z + r, y = p.y;
            y += Math.Min(0f, minHeight);   // lowest point of the network models (finite, checked by the caller)
            if (Finito(mn.x) && Finito(mx.x) && Finito(mn.z) && Finito(mx.z) && Finito(mn.y) && mx.x >= mn.x && mx.z >= mn.z
                && mx.x - mn.x < 2000f && mx.z - mn.z < 2000f
                && p.x >= mn.x - 100f && p.x <= mx.x + 100f && p.z >= mn.z - 100f && p.z <= mx.z + 100f)   // box that belongs to this node
            {
                ax = Math.Min(ax, mn.x - NODO_LATO); bx = Math.Max(bx, mx.x + NODO_LATO);
                az = Math.Min(az, mn.z - NODO_LATO); bz = Math.Max(bz, mx.z + NODO_LATO);
                y = Math.Min(y, mn.y);
            }
            if (!suTerreno) { RettangoloSotto(rete, x0, z0, ax, az, bx, bz, y - RETE_SOTTO); return; }
            // network laid on the terrain (see SegmentoTaglia): if it touches the cell, the whole cell goes below it
            if (bx >= x0 && ax <= x0 + TCELLA && bz >= z0 && az <= z0 + TCELLA) TuttaSotto(rete, y - RETE_SOTTO);
        }

        // cells to recompute; with urgente = true they immediately stop acting as occluders
        static void SegnaArea(float x0, float z0, float x1, float z1, bool urgente)
        {
            float meta = TG * TCELLA * 0.5f;
            int i0 = Mathf.Clamp((int)((x0 + meta) / TCELLA) - 1, 0, TG - 1), i1 = Mathf.Clamp((int)((x1 + meta) / TCELLA) + 1, 0, TG - 1);
            int j0 = Mathf.Clamp((int)((z0 + meta) / TCELLA) - 1, 0, TG - 1), j1 = Mathf.Clamp((int)((z1 + meta) / TCELLA) + 1, 0, TG - 1);
            lock (bloccoTerreno)
            {
                for (int j = j0; j <= j1; j++)
                    for (int i = i0; i <= i1; i++)
                    {
                        int k = j * TG + i;
                        if (urgente)
                        {
                            genCella[k]++; terrMin[k] = float.NaN; terrMin4[(j / 4) * TG4 + i / 4] = float.NaN; Interlocked.Increment(ref terrenoScritture);
                            for (int n = 0; n < 16; n++) terrFine[(j * 4 + (n >> 2)) * FG + i * 4 + (n & 3)] = float.NaN;   // [revision 18]
                        }
                        if (!cellaInCoda[k]) { cellaInCoda[k] = true; celleSporche.Enqueue(k); }
                    }
                if (urgente) SegnaAbbasso(i0, j0, i1, j1);   // [revision 29c] excluded: the reserve grid answers there
            }
        }

        // TerrainManager.Managers_AfterTerrainUpdate: the game has just recomputed the heights (terrain modified by
        // hand, networks that raise/lower or flatten, quays, buildings that flatten) and the cut surfaces. The area
        // is reset by the game right after: it must be taken here. It can run on the simulation thread.
        public static void PostfixTerrenoModificato(TerrainArea heightArea, TerrainArea surfaceArea)
        {
            try
            {
                Interlocked.Increment(ref versioneTerreno);
                // [revision 12] only if the HEIGHTS changed (not the surface alone): empties the memories of the terrain
                // heights (see TerrenoMemorieValide). Before the stamps, like versioneTerreno.
                if (heightArea != null && heightArea.m_minX <= heightArea.m_maxX && heightArea.m_minZ <= heightArea.m_maxZ)
                    Interlocked.Increment(ref versioneQuote);
                // [fable] first the occluder is removed, then it is stamped: a calculation that starts in between and still sees the old
                // terrain must find the stamp AFTER its start. The cut surface alone must also be stamped.
                AreaModificata(heightArea);
                AreaModificata(surfaceArea);
                AreeTerreno(heightArea);
                AreeTerreno(surfaceArea);
            }
            catch (Exception ex) { Loading.Una("terrain changed", ex); }
        }

        static void AreeTerreno(TerrainArea a)
        {
            if (a == null || a.m_minX > a.m_maxX || a.m_minZ > a.m_maxZ) return;
            AreeModificate((a.m_minX - 540) * 16f - 16f, (a.m_minZ - 540) * 16f - 16f, (a.m_maxX - 540) * 16f + 16f, (a.m_maxZ - 540) * 16f + 16f);
        }

        static void AreaModificata(TerrainArea a)
        {
            if (a == null || a.m_minX > a.m_maxX || a.m_minZ > a.m_maxZ) return;
            SegnaArea((a.m_minX - 540) * 16f - 16f, (a.m_minZ - 540) * 16f - 16f, (a.m_maxX - 540) * 16f + 16f, (a.m_maxZ - 540) * 16f + 16f, true);
        }

        // from Update: only light notifications; the calculation is in the terrain thread
        static void AggiornaTerreno()
        {
            if (!Settings.TerrenoOstacolo) return;
            if (threadTerreno == null)
            {
                threadTerreno = new Thread(CicloTerreno);
                threadTerreno.IsBackground = true;
                threadTerreno.Priority = System.Threading.ThreadPriority.BelowNormal;
                threadTerreno.Name = "MoreFPS-Terrain";
                threadTerreno.Start();
            }
            // around the camera, every second (also for newly built networks and buildings that cut the terrain)
            if (terrPronto && Time.realtimeSinceStartup >= prossimoControlloVicino)
            {
                prossimoControlloVicino = Time.realtimeSinceStartup + 1f;
                Vector3 c = camS;
                SegnaArea(c.x - 320f, c.z - 320f, c.x + 320f, c.z + 320f, false);
            }
        }

        // full recalculation (at startup, when occlusion or the terrain occluder is turned back on)
        static void RifaiTerreno()
        {
            terrPronto = false;
            rifaiTerreno = true;
        }

        static volatile int rigaAffina = TG;   // [revision 28] next row of the second pass (TG = done; written by the terrain thread only)
        static readonly bool[] cellaConReti = new bool[TG * TG];   // [revision 28] some network touched the cell at its last calculation

        // [revision 28] TagliaTerreno finds segments through the grid, which holds each one in the cell of its middle point:
        // a segment whose box is wider than about 330 m along x or z (only with mods: the game splits roads every 100 m) can
        // reach a cell from farther than the cells it looks at.
        // Revision 25 then kept the whole cell below the other networks in it; the finer rule would raise the sub-cells
        // where it sees no network. So while the map has a segment that cuts the terrain with a box wider than 320 m,
        // the finer rule is off everywhere (rule of revision 25). Checked about once a second on the terrain thread.
        static volatile bool retiLunghe;

        static int prossimoControlloReti;

        // true when retiLunghe changed (all the cells with networks must be recalculated)
        static bool ControllaRetiLunghe()
        {
            int ora = Environment.TickCount;
            if (prossimoControlloReti != 0 && ora - prossimoControlloReti < 0) return false;
            prossimoControlloReti = ora + 1000;
            if (prossimoControlloReti == 0) prossimoControlloReti = 1;
            bool lunghe = false;
            NetSegment[] seg = NetManager.instance.m_segments.m_buffer;
            for (int s = 1; s < seg.Length && !lunghe; s++)
            {
                if ((seg[s].m_flags & NetSegment.Flags.Created) == 0) continue;
                NetInfo ni = seg[s].Info;
                if (ni == null || !ni.m_clipTerrain) continue;
                Bounds b = seg[s].m_bounds;
                float sx = b.max.x - b.min.x, sz = b.max.z - b.min.z;
                if (!(sx <= 320f && sz <= 320f)) lunghe = true;   // NaN too
            }
            if (lunghe == retiLunghe) return false;
            retiLunghe = lunghe;
            return true;
        }

        static void CicloTerreno()
        {
            while (true)
            {
                try
                {
                    if (!Attiva || !Settings.Attivo || !Settings.TerrenoOstacolo) { Thread.Sleep(100); continue; }
                    TerrainManager tm = TerrainManager.instance;
                    if (rifaiTerreno)
                    {
                        rifaiTerreno = false;
                        terrPronto = false;
                        for (int i = 0; i < terrMin4.Length; i++) terrMin4[i] = float.NaN;
                        // [revision 28] first pass with the rule of revision 25 (as fast as before: the terrain
                        // acts as an occluder just as soon), then a second pass refines the cells with networks
                        rigaAffina = TG;
                        for (terrRiga = 0; terrRiga < TG && !rifaiTerreno; terrRiga++)
                            for (int i = 0; i < TG; i++) CalcolaCella(tm, i, terrRiga, false);
                        if (!rifaiTerreno) { rigaAffina = 0; prossimoControlloReti = 0; terrPronto = true; }   // long segments: checked before the second pass
                        continue;
                    }
                    int k = -1;
                    lock (bloccoTerreno)
                    {
                        if (celleSporche.Count > 0) { k = celleSporche.Dequeue(); cellaInCoda[k] = false; }
                    }
                    if (k >= 0) { CalcolaCella(tm, k % TG, k / TG, !retiLunghe); continue; }
                    // [revision 28] very long segments that cut the terrain (see ControllaRetiLunghe): fine rule off
                    if (ControllaRetiLunghe()) { rigaAffina = 0; continue; }
                    // [revision 28] second pass after loading, one row at a time (the queued cells go first), only the
                    // cells with networks: the others give the same result with both rules
                    if (rigaAffina < TG)
                    {
                        int r = rigaAffina++;   // advanced first: a cell that throws cannot block the pass
                        for (int i = 0; i < TG; i++) if (cellaConReti[r * TG + i]) CalcolaCella(tm, i, r, !retiLunghe);
                        continue;
                    }
                    // nothing queued: safety net, the whole map in rotation, slowly
                    for (int n = 0; n < 8; n++)
                    {
                        int c = cursoreGiro; cursoreGiro = (cursoreGiro + 1) % (TG * TG);
                        CalcolaCella(tm, c % TG, c / TG, !retiLunghe);
                    }
                    Thread.Sleep(2);
                }
                catch (Exception ex) { Loading.Una("terrain thread", ex); Thread.Sleep(50); }
            }
        }

        // A terrain cell as a solid COLUMN below its minimum height: the "floor" on top (if the camera is
        // above) and the WALLS toward the lower neighboring cells, only those facing the camera. Without walls a
        // hill seen almost from the side is a staircase of steps seen edge-on and covers nothing. Everything
        // below the minimum height of the cell is solid terrain (cells with tunnels or underpasses are excluded, NaN),
        // so the wall is too. Excluded neighbor (NaN): the wall goes down 100 m. Map edge: no wall.
        static void ColonnaTerreno(float[] m, float[] d, int w, int h, LocalRaster L, float[] griglia, int N, int i, int j,
                                   float xa, float za, float xb, float zb, float q, float cx, float cy, float cz)
        {
            // camera inside the column of this cell (below its minimum height): the cell is not drawn
            if (cx >= xa && cx <= xb && cz >= za && cz <= zb && cy <= q + 0.5f) return;
            // cell entirely behind the camera: no point transforming it
            float ccx = (xa + xb) * 0.5f - cx, ccz = (za + zb) * 0.5f - cz;
            if (ccx * jFwdX + ccz * jFwdZ < -(xb - xa) && jFwdY > -0.7f) return;
            if (cy > q)
            {
                L.px[0] = xa; L.pz[0] = za;
                L.px[1] = xb; L.pz[1] = za;
                L.px[2] = xb; L.pz[2] = zb;
                L.px[3] = xa; L.pz[3] = zb;
                L.py[0] = L.py[1] = L.py[2] = L.py[3] = q;
                OccCore.Poligono(m, d, w, h, L, 4);
            }
            // walls: side x = xa (facing -x) visible if cx < xa, etc.
            if (cx < xa && i > 0) Parete(m, d, w, h, L, griglia[j * N + i - 1], q, xa, za, xa, zb, cx, cz);
            if (cx > xb && i < N - 1) Parete(m, d, w, h, L, griglia[j * N + i + 1], q, xb, za, xb, zb, cx, cz);
            if (cz < za && j > 0) Parete(m, d, w, h, L, griglia[(j - 1) * N + i], q, xa, za, xb, za, cx, cz);
            if (cz > zb && j < N - 1) Parete(m, d, w, h, L, griglia[(j + 1) * N + i], q, xa, zb, xb, zb, cx, cz);
        }

        // [revision 18] 16 m sub-cell as a column, same as ColonnaTerreno. The wall goes down to what is
        // drawn in the neighboring sub-cell: its fine column if present, otherwise the column of its 64 m cell.
        static void ColonnaFine(float[] m, float[] d, int w, int h, LocalRaster L, int fi, int fj, float q,
                                float cx, float cy, float cz, int i0, int i1, int j0, int j1)
        {
            float meta = TG * TCELLA * 0.5f;
            float xa = -meta + fi * FCELLA, za = -meta + fj * FCELLA, xb = xa + FCELLA, zb = za + FCELLA;
            if (cx >= xa && cx <= xb && cz >= za && cz <= zb && cy <= q + 0.5f) return;   // camera inside the column
            float ccx = (xa + xb) * 0.5f - cx, ccz = (za + zb) * 0.5f - cz;
            if (ccx * jFwdX + ccz * jFwdZ < -FCELLA && jFwdY > -0.7f) return;
            if (cy > q)
            {
                L.px[0] = xa; L.pz[0] = za;
                L.px[1] = xb; L.pz[1] = za;
                L.px[2] = xb; L.pz[2] = zb;
                L.px[3] = xa; L.pz[3] = zb;
                L.py[0] = L.py[1] = L.py[2] = L.py[3] = q;
                OccCore.Poligono(m, d, w, h, L, 4);
            }
            // [revision 28] fine walls: all of them (tutte = true), see Parete
            if (cx < xa && fi > 0) Parete(m, d, w, h, L, VicinaFine(fi - 1, fj, i0, i1, j0, j1), q, xa, za, xa, zb, cx, cz, true);
            if (cx > xb && fi < FG - 1) Parete(m, d, w, h, L, VicinaFine(fi + 1, fj, i0, i1, j0, j1), q, xb, za, xb, zb, cx, cz, true);
            if (cz < za && fj > 0) Parete(m, d, w, h, L, VicinaFine(fi, fj - 1, i0, i1, j0, j1), q, xa, za, xb, za, cx, cz, true);
            if (cz > zb && fj < FG - 1) Parete(m, d, w, h, L, VicinaFine(fi, fj + 1, i0, i1, j0, j1), q, xa, zb, xb, zb, cx, cz, true);
        }

        // [revision 18] height of what is drawn in a sub-cell (same rule as the cores' loop)
        static float VicinaFine(int fi, int fj, int i0, int i1, int j0, int j1)
        {
            float p = terrMin[(fj >> 2) * TG + (fi >> 2)];
            if (float.IsNaN(p) || fi < i0 || fi > i1 || fj < j0 || fj > j1) return p;
            float f = terrFine[fj * FG + fi];
            return f > p + SOGLIA_FINE ? f : p;
        }

        static void Parete(float[] m, float[] d, int w, int h, LocalRaster L, float vicina, float q,
                           float x0, float z0, float x1, float z1, float cx, float cz)
        {
            Parete(m, d, w, h, L, vicina, q, x0, z0, x1, z1, cx, cz, false);
        }

        // [revision 28] tutte = true (16 m sub-cells): every wall toward a lower neighbor is drawn. Polygons are sampled at
        // pixel centres, so a skipped low riser between two floors can leave a line of uncovered pixels: with the finer
        // rule along roads the sub-cells keep their natural steps (revision 25 flattened them under the parent floor),
        // and skipping those risers could let something far away show through. The wall is inside the solid column, so
        // drawing it is always safe; it costs a few percent more terrain polygons.
        static void Parete(float[] m, float[] d, int w, int h, LocalRaster L, float vicina, float q,
                           float x0, float z0, float x1, float z1, float cx, float cz, bool tutte)
        {
            float basso = float.IsNaN(vicina) || vicina >= float.MaxValue ? q - 100f : vicina;
            if (tutte) { if (!(basso < q)) return; }
            else
            {
                if (basso > q - 0.5f) return;   // the neighbor is as high or higher: its floor or its wall covers it
                // wall too low on screen to count (less than half a pixel): skipped
                float mx = (x0 + x1) * 0.5f - cx, mz = (z0 + z1) * 0.5f - cz;
                float dist = (float)Math.Sqrt(mx * mx + mz * mz) + 1f;
                if ((q - basso) * jFocale < 0.5f * dist) return;
            }
            L.px[0] = x0; L.pz[0] = z0; L.py[0] = basso;
            L.px[1] = x1; L.pz[1] = z1; L.py[1] = basso;
            L.px[2] = x1; L.pz[2] = z1; L.py[2] = q;
            L.px[3] = x0; L.pz[3] = z0; L.py[3] = q;
            OccCore.Poligono(m, d, w, h, L, 4);
        }

        // ================================================================== worker cores
        // Phase 1: every core takes one row of the building grid every N (and one terrain cell every N) and draws
        //         into its buffer. Phase 2: every core merges a band of rows (minimum). The last one builds the pyramid.
        static void Ciclo(int indice)
        {
            float[] angoli = new float[24];
            int ultimaGenerazione = 0;
            while (true)
            {
                segnali[indice].WaitOne();
                int g = generazione;
                if (g == ultimaGenerazione) continue;
                ultimaGenerazione = g;
                int n = NumeroCore, w = jW, h = jH;
                LocalRaster L = locali[indice];
                L.poligoni = 0;
                int scatole = 0;
                // [revision 5] times per phase: 5 clock readings per core and per calculation
                long t0 = Stopwatch.GetTimestamp(), t1 = t0, t2 = t0, t3 = t0, t2p = 0;
                int poDisegnati = 0;
                {
                    long sv = t0 - inizioLavoro;
                    Interlocked.Add(ref rtSveglia, sv);
                    long mx = Interlocked.Read(ref rtSvegliaMax);
                    while (sv > mx) { long visto = Interlocked.CompareExchange(ref rtSvegliaMax, sv, mx); if (visto == mx) break; mx = visto; }
                }
                try
                {
                    float[] d = privati[indice];
                    for (int i = 0; i < d.Length; i++) d[i] = float.MaxValue;
                    t1 = Stopwatch.GetTimestamp();
                    float[] m = vpS;
                    float cx = jCamX, cy = jCamY, cz = jCamZ;

                    // buildings
                    Building[] buf = jEdifici;
                    ushort[] grid = jGriglia;
                    int res = jRes; float cell = jCella;
                    int minX = Math.Max((int)((cx - RAGGIO_MAX) / cell + res / 2f), 0);
                    int maxX = Math.Min((int)((cx + RAGGIO_MAX) / cell + res / 2f), res - 1);
                    int minZ = Math.Max((int)((cz - RAGGIO_MAX) / cell + res / 2f), 0);
                    int maxZ = Math.Min((int)((cz + RAGGIO_MAX) / cell + res / 2f), res - 1);
                    // dynamic distribution: every core takes the next free row, so the fast cores (P) do
                    // more rows and the slow ones (E) fewer, and nobody falls behind making the others wait
                    for (int z = minZ + Interlocked.Increment(ref rigaEdifici) - 1; z <= maxZ; z = minZ + Interlocked.Increment(ref rigaEdifici) - 1)
                        for (int x = minX; x <= maxX; x++)
                        {
                            ushort id = grid[z * res + x];
                            int guardia = 0;
                            while (id != 0 && guardia++ < 65536)
                            {
                                scatole += Edificio(ref buf[id], m, d, w, h, L, angoli, cx, cy, cz);
                                id = buf[id].m_nextGridBuilding;
                            }
                        }

                    t2 = Stopwatch.GetTimestamp();
                    if (jTipi) Array.Copy(d, jPrivEdi[indice], d.Length);   // [revision 27] overlay by type: buildings only
                    // [revision 9] large Procedural Objects: one row of 384 m squares at a time, like buildings
                    // (an error here must not make this core skip the terrain)
                    try
                    {
                        PoInstance ist = jPo; byte[] fl = jPoFlag;
                        if (ist != null && ist.n > 0 && fl != null && fl.Length >= ist.n)
                            for (int z = Interlocked.Increment(ref rigaPo) - 1; z < NG; z = Interlocked.Increment(ref rigaPo) - 1)
                                scatole += PoRiga(ist, fl, z, m, d, w, h, L, angoli, cx, cy, cz, ref poDisegnati);
                    }
                    catch (Exception ex) { Loading.Una("occlusion core, Procedural Objects", ex); }
                    if (jTipi) Array.Copy(d, jPrivOgg[indice], d.Length);   // [revision 27] overlay by type: buildings + PO
                    t2p = Stopwatch.GetTimestamp();
                    // terrain
                    if (jTerreno)
                    {
                        float meta = TG * TCELLA * 0.5f;
                        int ci0 = Math.Max(0, (int)((cx - RAGGIO_TERRENO + meta) / TCELLA));
                        int ci1 = Math.Min(TG - 1, (int)((cx + RAGGIO_TERRENO + meta) / TCELLA));
                        int cj0 = Math.Max(0, (int)((cz - RAGGIO_TERRENO + meta) / TCELLA));
                        int cj1 = Math.Min(TG - 1, (int)((cz + RAGGIO_TERRENO + meta) / TCELLA));
                        for (int j = cj0 + Interlocked.Increment(ref rigaTerreno) - 1; j <= cj1; j = cj0 + Interlocked.Increment(ref rigaTerreno) - 1)
                            for (int i = ci0; i <= ci1; i++)
                            {
                                float q = terrMin[j * TG + i];
                                if (float.IsNaN(q)) continue;   // excluded cell (tunnels, underpasses, changes in progress)
                                float xa = -meta + i * TCELLA, za = -meta + j * TCELLA;
                                ColonnaTerreno(m, d, w, h, L, terrMin, TG, i, j, xa, za, xa + TCELLA, za + TCELLA, q, cx, cy, cz);
                            }
                        // beyond: 256 m cells up to the map edges (those entirely inside the near area are already done)
                        float C4 = TCELLA * 4f;
                        float nx0 = cx - RAGGIO_TERRENO, nx1 = cx + RAGGIO_TERRENO, nz0 = cz - RAGGIO_TERRENO, nz1 = cz + RAGGIO_TERRENO;
                        for (int j = Interlocked.Increment(ref rigaTerreno4) - 1; j < TG4; j = Interlocked.Increment(ref rigaTerreno4) - 1)
                            for (int i = 0; i < TG4; i++)
                            {
                                float q = terrMin4[j * TG4 + i];
                                if (float.IsNaN(q) || q >= float.MaxValue) continue;
                                float xa = -meta + i * C4, za = -meta + j * C4;
                                float xb = Math.Min(xa + C4, meta), zb = Math.Min(za + C4, meta);
                                if (xa >= nx0 && xb <= nx1 && za >= nz0 && zb <= nz1) continue;
                                ColonnaTerreno(m, d, w, h, L, terrMin4, TG4, i, j, xa, za, xb, zb, q, cx, cy, cz);
                            }
                        // [revision 18] near the camera: 16 m sub-cells higher than their 64 m cell
                        // (which stays drawn below: overlapping, both below the terrain)
                        float rf = jRaggioFine;
                        if (rf > 0f)
                        {
                            int fi0 = Math.Max(0, Mathf.CeilToInt((cx - rf + meta) / FCELLA)), fi1 = Math.Min(FG - 1, Mathf.FloorToInt((cx + rf + meta) / FCELLA) - 1);
                            int fj0 = Math.Max(0, Mathf.CeilToInt((cz - rf + meta) / FCELLA)), fj1 = Math.Min(FG - 1, Mathf.FloorToInt((cz + rf + meta) / FCELLA) - 1);
                            int fatte = 0;
                            float mrg = 12f * (Math.Abs(m[0]) + Math.Abs(m[2]) + 1f);   // half a sub-cell on screen, generously
                            for (int j = fj0 + Interlocked.Increment(ref rigaFine) - 1; j <= fj1; j = fj0 + Interlocked.Increment(ref rigaFine) - 1)
                                for (int i = fi0; i <= fi1; i++)
                                {
                                    float p = terrMin[(j >> 2) * TG + (i >> 2)];
                                    float q = terrFine[j * FG + i];
                                    if (float.IsNaN(p) || !(q > p + SOGLIA_FINE)) continue;   // parent excluded, or nothing to add
                                    // outside the sides of the screen (or behind): no point transforming its polygons
                                    float xc = -meta + (i + 0.5f) * FCELLA, zc = -meta + (j + 0.5f) * FCELLA;
                                    // [revision 28] tested at the top AND at the parent floor: the column between them only grows
                                    // with a higher top, and a camera pitched down can move the top off screen while its lower part
                                    // (which revision 25 drew at the parent height) is still on it
                                    float xq = m[0] * xc + m[1] * q + m[2] * zc + m[3], wq = m[12] * xc + m[13] * q + m[14] * zc + m[15] + mrg;
                                    float xp = m[0] * xc + m[1] * p + m[2] * zc + m[3], wp = m[12] * xc + m[13] * p + m[14] * zc + m[15] + mrg;
                                    if ((xq > wq && xp > wp) || (-xq > wq && -xp > wp)) continue;
                                    ColonnaFine(m, d, w, h, L, i, j, q, cx, cy, cz, fi0, fi1, fj0, fj1);
                                    fatte++;
                                }
                            Interlocked.Add(ref fineLav, fatte);
                        }
                    }
                }
                catch (Exception ex) { Loading.Una("occlusion core, drawing", ex); }
                t3 = Stopwatch.GetTimestamp();
                if (t2 < t1) t2 = t1;   // error before the end of buildings
                if (t2p < t2) t2p = t2; // error before the end of Procedural Objects
                Interlocked.Add(ref rtPulizia, t1 - t0); Interlocked.Add(ref rtEdifici, t2 - t1); Interlocked.Add(ref rtPo, t2p - t2); Interlocked.Add(ref rtTerreno, t3 - t2p);
                poCore[indice] = poDisegnati;
                scatoleCore[indice] = scatole;
                poligoniCore[indice] = L.poligoni;
                if (Interlocked.Decrement(ref fase1) == 0)
                {
                    Interlocked.Add(ref rtFase1, t3 - inizioLavoro);   // wall-clock time up to the end of phase 1
                    for (int k = 0; k < n; k++) segnali2[k].Set();
                }
                segnali2[indice].WaitOne();

                long t4 = Stopwatch.GetTimestamp();
                // [revision 5] bands aligned to 4 rows: every core also builds levels 1 and 2 of the pyramid for
                // its band (they are 15/16 of the pyramid work, before all on a single core at the end of the calculation)
                int livPar = Math.Min(2, pirS.Length - 1);
                try
                {
                    int y0 = (indice * h / n) & ~3, y1 = indice == n - 1 ? h : (((indice + 1) * h / n) & ~3);
                    float[] dst = pirS[0];
                    float[][] pr = privati;
                    // [revision 5] one row at a time, one buffer at a time (sequential reading, without jumping between n buffers
                    // at every pixel): same minimum
                    for (int y = y0; y < y1; y++)
                    {
                        int riga = y * w, fine = riga + w;
                        float[] p0 = pr[0];
                        for (int i = riga; i < fine; i++) dst[i] = p0[i];
                        for (int k = 1; k < n; k++)
                        {
                            float[] pk = pr[k];
                            for (int i = riga; i < fine; i++) { float q = pk[i]; if (q < dst[i]) dst[i] = q; }
                        }
                    }
                    for (int l = 1; l <= livPar; l++)
                        OccCore.PiramideRighe(pirS, pirMinS, livW, livH, l, y0 >> l, y1 == h ? livH[l] : (y1 >> l));
                }
                catch (Exception ex) { Loading.Una("occlusion core, pyramid", ex); }
                // [revision 27] overlay by type: who is the closest in every pixel of the band (only while the overlay is on;
                // after the pyramid and in its own try: an error here can only spoil the overlay)
                if (jTipi)
                {
                    try
                    {
                        int y0 = (indice * h / n) & ~3, y1 = indice == n - 1 ? h : (((indice + 1) * h / n) & ~3);
                        float[] dst = pirS[0];
                        byte[] tp = tipoS; float[][] pe = jPrivEdi, pog = jPrivOgg;
                        for (int i = y0 * w, fine = y1 * w; i < fine; i++)
                        {
                            float f = dst[i];
                            if (f >= float.MaxValue) { tp[i] = 0; continue; }
                            float me = float.MaxValue, mo = float.MaxValue;
                            for (int k = 0; k < n; k++) { if (pe[k][i] < me) me = pe[k][i]; if (pog[k][i] < mo) mo = pog[k][i]; }
                            tp[i] = f < mo ? (byte)1 : (mo < me ? (byte)3 : (byte)2);
                        }
                    }
                    catch (Exception) { }
                }
                Interlocked.Add(ref rtFusione, Stopwatch.GetTimestamp() - t4);
                if (Interlocked.Decrement(ref fase2) == 0)
                {
                    long t5 = Stopwatch.GetTimestamp();
                    try { for (int l = livPar + 1; l < pirS.Length; l++) OccCore.PiramideRighe(pirS, pirMinS, livW, livH, l, 0, livH[l]); } catch (Exception ex) { Loading.Una("occlusion core, last levels", ex); }
                    Interlocked.Add(ref rtPiramide, Stopwatch.GetTimestamp() - t5);
                    int sc = 0, po = 0, pd = 0;
                    for (int k = 0; k < n; k++) { sc += scatoleCore[k]; po += poligoniCore[k]; pd += poCore[k]; }
                    Ostacoli = sc; Poligoni = po; PoInBuffer = pd;
                    Interlocked.Add(ref ticksRaster, Stopwatch.GetTimestamp() - inizioLavoro);
                    Interlocked.Increment(ref rasterFatti);
                    lavoroFinito = true;
                    fatto.Set();
                }
            }
        }

        // [revision 36] WHERE THE GAME DRAWS A BUILDING. A building grown in a zone can stand on a lot deeper than its model: the game
        // draws it (model, props and LOD) at Building.CalculateMeshPosition, i.e. m_position moved along the lot by 4 m for
        // every cell of difference. Before, occluder and tested box stayed at m_position, 4-12 m away from the model.
        // Same formula as the game (CalculateLocalMeshOffset); no static state: also called by the cores.
        static float SpostamentoLotto(BuildingInfo info, int lunghezza)
        {
            float s = (lunghezza - info.m_cellLength) * 4f;
            return info.m_expandFrontYard ? s : -s;
        }

        // model as deep as the lot (every building placed by hand, almost all the others): m_position unchanged, no sine or cosine
        static Vector3 PosDisegnata(ref Building b, BuildingInfo info)
        {
            Vector3 p = b.m_position;
            if ((object)info == null) return p;
            float s = SpostamentoLotto(info, b.m_length);
            if (s != 0f)
            {
                float a = b.m_angle;
                p.x += (float)Math.Sin(a) * s;
                p.z -= (float)Math.Cos(a) * s;
            }
            return p;
        }

        // a building as an occluder: returns how many boxes it drew
        static int Edificio(ref Building b, float[] m, float[] d, int w, int h, LocalRaster L, float[] c, float cx, float cy, float cz)
        {
            const Building.Flags VOLUTI = Building.Flags.Created | Building.Flags.Completed;
            const Building.Flags CONTROLLO = VOLUTI | Building.Flags.Deleted | Building.Flags.Hidden | Building.Flags.Collapsed;
            if ((b.m_flags & CONTROLLO) != VOLUTI) return 0;
            float dx = b.m_position.x - cx, dz = b.m_position.z - cz;
            float dist2 = dx * dx + dz * dz;
            if (dist2 > RAGGIO_MAX * RAGGIO_MAX) return 0;
            int idx = b.m_infoIndex;
            OccInfo oi = infoOcc[idx];
            if (oi == null) { Richiedi(idx); return 0; }
            if (oi == VUOTO) return 0;
            Vector3 pos = PosDisegnata(ref b, oi.info);   // [revision 36] the point where the game draws the model
            if (dist2 > RAGGIO * RAGGIO)
            {
                dx = pos.x - cx; dz = pos.z - cz; dist2 = dx * dx + dz * dz;
                float dyc = pos.y - cy;
                float dist = (float)Math.Sqrt(dist2 + dyc * dyc);
                if (dist > RAGGIO_MAX) return 0;
                float dim = Math.Max(oi.mxy - oi.mny, Math.Max(oi.mxx - oi.mnx, oi.mxz - oi.mnz));
                if (dim * jFocale < PIXEL_MIN_LONTANI * dist) return 0;               // too small to count
                if (dx * jFwdX + dz * jFwdZ < -dim) return 0;                           // behind the camera
            }
            // [revision 5] building entirely outside the view (sphere beyond a plane of the view pyramid, half a meter
            // of margin): none of its boxes can write a pixel (OccCore.Scatola would discard them one by one, after
            // sine, cosine and 8 corners per box). At street level this is the case for more than half of the nearby buildings.
            {
                float R = oi.raggio;
                if (R <= 0f) { R = RaggioScatole(oi); oi.raggio = R; }
                float[] P = jPiani;
                float bx = pos.x, by = pos.y, bz = pos.z;
                for (int k = 0; k < 25; k += 5)
                    if (P[k] * bx + P[k + 1] * by + P[k + 2] * bz + P[k + 3] < -(R + 0.5f) * P[k + 4]) return 0;
            }
            // [revision 22] camera closer than jRaggioVicino to the real model (building bounds, rotated): the near
            // plane can cut one of its walls, the building does not occlude in this calculation
            float ca = (float)Math.Cos(b.m_angle), sa = (float)Math.Sin(b.m_angle);
            {
                float ex = cx - pos.x, ey = cy - pos.y, ez = cz - pos.z;
                float lx = ex * ca + ez * sa, ly = ey, lz = -ex * sa + ez * ca;
                float qx = lx < oi.mnx ? oi.mnx - lx : (lx > oi.mxx ? lx - oi.mxx : 0f);
                float qy = ly < oi.mny ? oi.mny - ly : (ly > oi.mxy ? ly - oi.mxy : 0f);
                float qz = lz < oi.mnz ? oi.mnz - lz : (lz > oi.mxz ? lz - oi.mxz : 0f);
                float rv = jRaggioVicino;
                if (qx * qx + qy * qy + qz * qz < rv * rv) return 0;
            }
            float[] sc;
            if (oi.fallback)
            {
                float fx = (oi.mxx - oi.mnx) * jPianta * 0.5f, fz = (oi.mxz - oi.mnz) * jPianta * 0.5f;
                float mx = (oi.mnx + oi.mxx) * 0.5f, mz = (oi.mnz + oi.mxz) * 0.5f;
                sc = L.sc;
                sc[0] = mx - fx; sc[1] = oi.mny; sc[2] = mz - fz; sc[3] = mx + fx; sc[4] = oi.mny + (oi.mxy - oi.mny) * jAltezza; sc[5] = mz + fz;
            }
            else
            {
                // The game draws the detailed model only inside a sphere of radius 0.55 D centered 0.45 D in front of
                // the camera (D = m_minLodDistance, read every time: some mods change it). Outside there can be the
                // LOD: the shape valid for both is used. Margin: radius 0.5 D instead of 0.55.
                float D = oi.lod;
                BuildingInfo bi = oi.info; if ((object)bi != null) D = bi.m_minLodDistance;
                float sx = pos.x - (cx + jFwdX * 0.45f * D), sy = pos.y - (cy + jFwdY * 0.45f * D), sz = pos.z - (cz + jFwdZ * 0.45f * D);
                bool dettaglio = sx * sx + sy * sy + sz * sz < 0.25f * D * D;
                sc = dettaglio ? oi.vicino : oi.lontano;
            }
            if (sc == null || sc.Length < 6) return 0;
            float px = pos.x, py = pos.y, pz = pos.z;
            int fatte = 0;
            for (int s = 0; s + 5 < sc.Length; s += 6)
            {
                if (ScatolaMinuscola(sc, s, px + ((sc[s] + sc[s + 3]) * ca - (sc[s + 2] + sc[s + 5]) * sa) * 0.5f,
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
                OccCore.Scatola(m, d, w, h, L, c, 0, cx, cy, cz);
                fatte++;
            }
            return fatte;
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
        public delegate void Azione();
        public static Azione PoScansione;   // PoCull.Scansione: before every buffer (main thread)
        public static Azione PoLavoro;      // PoCull.Lavoro: from Update, slow work
        public static Azione PoPulizia;     // [revision 10] PoCull.Pulisci: when the city is closed
        public static int PoVisti;          // heartbeat: objects PO decided to draw since the last scan
        public static int PoGenerazione;    // changes at every new city (AzzeraForme)
        public static string PoStato = "";
        public static int PoRegistrati, PoInBuffer, PoCandidati, PoInAttesa;
        public static bool PoNuoviPendenti;   // [revision 17]
        // [revision 28] for the A/B test: first pass done and the finer second pass along roads too
        public static bool TerrenoPronto { get { return !Attiva || !Settings.TerrenoOstacolo || (terrPronto && rigaAffina >= TG); } }

        const float PIXEL_MIN_PO = 6f;      // a PO counts as an occluder only if its largest face exceeds these calculation pixels
        const float APERTURA_PO_EDIFICIO = 2f;   // [revision 19] POs made from a building: like buildings
        const float APERTURA_PO = 0.5f;     // openings narrower than this count as closed (buildings: 2 m)
        const int PO_MAX_TRIANGOLI = 150000;

        public struct PoOccluder
        {
            public float px, py, pz;                                   // position
            public float m00, m01, m02, m10, m11, m12, m20, m21, m22;  // rotation (local -> world)
            public float bnx, bny, bnz, bxx, bxy, bxz;                 // local bounds of the model (camera inside = does not occlude)
            public float raggio;                                       // sphere around the position with all the boxes
            public float dim;                                          // square root of the area of the largest face among the boxes
            public float[] sc;                                         // local boxes (6 numbers each), never modified
            public float[] tri;                                        // [revision 20] local triangles of a flat surface (10 numbers each: 3 vertices and the border sides)
            public bool suolo;                                         // [revision 10] shape computed counting the terrain below as an opaque bottom
        }

        public sealed class PoInstance
        {
            public PoOccluder[] v; public int n;
            public int[] inizio;     // NG * NG + 1: first object of every 384 m square
            public float[] cella;    // per square: x min, z min, x max, z max of the content (with the radii), maximum size
        }

        public sealed class PoShape
        {
            public volatile int stato;   // 0 = being computed, 1 = ready
            public float[] sc;           // null = no useful box (the object does not act as an occluder)
            public float[] tri;          // [revision 20] flat surface: local triangles (10 numbers each, see FormaPiatta); null = none
            public float raggio, dim;
        }

        sealed class PoAnalysis
        {
            public PoShape f; public Vector3[] v; public int[] t;
            public float mnx, mny, mnz, mxx, mxy, mxz;
            public bool suolo; public string nome; public int gen;
            public bool daEdificio;   // [revision 19]
        }

        static readonly PoInstance PO_VUOTA = new PoInstance { v = new PoOccluder[0], n = 0, inizio = new int[NG * NG + 1], cella = new float[NG * NG * 5] };
        static PoInstance poCorrente = PO_VUOTA, jPo = PO_VUOTA;
        static bool jPoSotto;   // [revision 10] camera under the terrain in this calculation: POs with a "grounded" shape do not occlude
        static byte[] poFlagProssimi = new byte[0], poFlagAltro = new byte[0], jPoFlag = new byte[0];
        static int poVersione, poFrameScan = -1;
        static readonly List<float> poSfere = new List<float>();
        static bool poTutto;
        static readonly Queue<PoAnalysis> daAnalizzarePo = new Queue<PoAnalysis>();
        static int inAnalisiPo, poAnalizzati, poDaMemoria;

        static void PoPrima(int f)
        {
            if (poFrameScan == f) return;
            poFrameScan = f;
            Azione a = PoScansione;
            if (a == null) return;
            try { a(); }
            catch (Exception e) { PoGuasto(e); }
        }

        // an error in the PO part (different PO version, missing field...): PO occluders turn off, the rest continues
        static void PoGuasto(Exception e)
        {
            PoScansione = null; PoLavoro = null;
            PoSpegni();
            PoStato = "PO occluders off (error: " + e.GetType().Name + ")";
            Loading.Una("Procedural Objects as occluders, now off", e);
        }

        // [revision 10] city closed (Loading.Ferma): the PO part lets go of the city objects and
        // disconnects; at the next loading Patch.ApplicaPo reconnects it (PoCull.Collega)
        public static void PoFineCitta()
        {
            Azione p = PoPulizia;
            PoScansione = null; PoLavoro = null; PoPulizia = null;
            if (p != null) { try { p(); } catch (Exception ex) { Loading.Una("Procedural Objects, city closed", ex); } }
            PoSpegni();
            jPo = PO_VUOTA; jPoFlag = new byte[0];   // (the cores are stopped or are finishing with their local copy)
        }

        // no PO occluder from now on; the whole screen must be checked again (if there were any)
        public static void PoSpegni()
        {
            bool cerano = poCorrente.n > 0;
            PoPubblica(null, 0);
            if (cerano) PoOstacoliToltiTutti();
        }

        // n: number of valid occluders in the list. Returns the order: for every slot of the snapshot, the index in the list.
        // (main thread)
        public static int[] PoPubblica(PoOccluder[] elenco, int quanti)
        {
            int n = elenco != null ? Math.Min(quanti, elenco.Length) : 0;
            if (n <= 0)
            {
                if (poCorrente != PO_VUOTA) poVersione++;
                poCorrente = PO_VUOTA; poFlagProssimi = new byte[0]; poFlagAltro = new byte[0];
                PoRegistrati = 0;
                return new int[0];
            }
            PoInstance ist = new PoInstance { v = new PoOccluder[n], n = n, inizio = new int[NG * NG + 1], cella = new float[NG * NG * 5] };
            int[] quad = new int[n], conta = new int[NG * NG + 1], ordine = new int[n];
            for (int i = 0; i < n; i++)
            {
                int gx = (int)((elenco[i].px + 8640f) / 384f), gz = (int)((elenco[i].pz + 8640f) / 384f);
                if (gx < 0) gx = 0; else if (gx >= NG) gx = NG - 1;      // outside the map: in the edge square (the real bounds
                if (gz < 0) gz = 0; else if (gz >= NG) gz = NG - 1;      // of the content are in "cella", not those of the square)
                quad[i] = gz * NG + gx;
                conta[quad[i] + 1]++;
            }
            for (int g = 0; g < NG * NG; g++) conta[g + 1] += conta[g];
            Array.Copy(conta, ist.inizio, NG * NG + 1);
            for (int g = 0; g < NG * NG; g++) { int k = g * 5; ist.cella[k] = float.MaxValue; ist.cella[k + 1] = float.MaxValue; ist.cella[k + 2] = float.MinValue; ist.cella[k + 3] = float.MinValue; }
            for (int i = 0; i < n; i++)
            {
                int g = quad[i], dove = conta[g]++;
                ist.v[dove] = elenco[i];
                ordine[dove] = i;
                int k = g * 5;
                float R = elenco[i].raggio;
                if (elenco[i].px - R < ist.cella[k]) ist.cella[k] = elenco[i].px - R;
                if (elenco[i].pz - R < ist.cella[k + 1]) ist.cella[k + 1] = elenco[i].pz - R;
                if (elenco[i].px + R > ist.cella[k + 2]) ist.cella[k + 2] = elenco[i].px + R;
                if (elenco[i].pz + R > ist.cella[k + 3]) ist.cella[k + 3] = elenco[i].pz + R;
                if (elenco[i].dim > ist.cella[k + 4]) ist.cella[k + 4] = elenco[i].dim;
            }
            poCorrente = ist;
            poFlagProssimi = new byte[n]; poFlagAltro = new byte[n];
            PoRegistrati = n;
            poVersione++;
            return ordine;
        }

        // table to fill at every scan (one byte per slot of the current snapshot: 1 = PO is drawing it)
        public static byte[] PoFlag() { return poFlagProssimi; }

        // an occluder is gone (or no longer drawn): what it covered on screen must be checked again
        public static void PoOstacoloTolto(float x, float y, float z, float r)
        {
            if (poSfere.Count < 4 * 512) { poSfere.Add(x); poSfere.Add(y); poSfere.Add(z); poSfere.Add(r); }
            else poTutto = true;
            Interlocked.Increment(ref cambiTotali);
        }

        public static void PoOstacoliToltiTutti()
        {
            poTutto = true;
            Interlocked.Increment(ref cambiTotali);
        }

        // new shape to compute (main thread: v and t already read from the model and no longer touched)
        public static PoShape PoRichiediForma(Vector3[] v, int[] t, Vector3 mn, Vector3 mx, bool suolo, string nome, bool daEdificio)
        {
            PoShape f = new PoShape();
            if (v == null || t == null || v.Length < 4 || t.Length < 12 || t.Length / 3 > PO_MAX_TRIANGOLI) { f.stato = 1; return f; }
            PoAnalysis a = new PoAnalysis { f = f, v = v, t = t, mnx = mn.x, mny = mn.y, mnz = mn.z, mxx = mx.x, mxy = mx.y, mxz = mx.z, suolo = suolo, nome = nome, gen = genForme, daEdificio = daEdificio };
            lock (daAnalizzarePo) daAnalizzarePo.Enqueue(a);
            segnaleAnalisi.Set();
            return f;
        }

        // [revision 20] FLAT SURFACE of Ploppable Asphalt (asphalt, pavement, gravel, grass), from PO or from props.
        // The model of these objects is written in a special way: the road shader draws it with z
        // multiplied by -2.2173 (the same correction PO uses for the selection outline). The real faces are
        // kept (at most the 256 largest): from above they cover exactly what they cover on screen. The road
        // shader is solid (no transparency), which is why this applies only to these objects.
        public const float PA_Z = -2.2173f;
        const int PIATTO_MAX = 256;

        public static PoShape FormaPiatta(List<Vector3> V, List<int> T, string nome)
        {
            PoShape f = new PoShape();
            int nt = T.Count / 3;
            List<float> aree = new List<float>();
            List<int> quali = new List<int>();
            for (int i = 0; i < nt; i++)
            {
                int ia = T[3 * i], ib = T[3 * i + 1], ic = T[3 * i + 2];
                if (ia < 0 || ib < 0 || ic < 0 || ia >= V.Count || ib >= V.Count || ic >= V.Count) continue;
                Vector3 a = V[ia], b = V[ib], c = V[ic];
                a.z *= PA_Z; b.z *= PA_Z; c.z *= PA_Z;
                float ar = 0.5f * Vector3.Cross(b - a, c - a).magnitude;
                if (!(ar >= 0.05f) || float.IsInfinity(ar)) continue;   // (also NaN)
                aree.Add(ar); quali.Add(i);
            }
            int k = quali.Count;
            if (k > PIATTO_MAX)
            {
                float[] chiavi = new float[k]; int[] ord = new int[k];
                for (int i = 0; i < k; i++) { chiavi[i] = -aree[i]; ord[i] = i; }
                Array.Sort(chiavi, ord);
                List<int> q2 = new List<int>(); List<float> a2 = new List<float>();
                for (int i = 0; i < PIATTO_MAX; i++) { q2.Add(quali[ord[i]]); a2.Add(aree[ord[i]]); }
                quali = q2; aree = a2; k = PIATTO_MAX;
            }
            float amax = 0f, r2 = 0f;
            float[] tri = k > 0 ? new float[k * 10] : null;
            Vector3[] nor = new Vector3[k];
            for (int j = 0; j < k; j++)
            {
                int i = quali[j];
                for (int e = 0; e < 3; e++)
                {
                    Vector3 p = V[T[3 * i + e]];
                    p.z *= PA_Z;
                    tri[j * 10 + e * 3] = p.x; tri[j * 10 + e * 3 + 1] = p.y; tri[j * 10 + e * 3 + 2] = p.z;
                    float n2 = p.x * p.x + p.y * p.y + p.z * p.z;
                    if (n2 > r2) r2 = n2;
                }
                Vector3 a0 = new Vector3(tri[j * 10], tri[j * 10 + 1], tri[j * 10 + 2]);
                Vector3 a1 = new Vector3(tri[j * 10 + 3], tri[j * 10 + 4], tri[j * 10 + 5]);
                Vector3 a2 = new Vector3(tri[j * 10 + 6], tri[j * 10 + 7], tri[j * 10 + 8]);
                nor[j] = Vector3.Cross(a1 - a0, a2 - a0).normalized;
                if (aree[j] > amax) amax = aree[j];
            }
            // [revision 21] BORDER SIDES: a side is interior only if another kept triangle, almost in the same plane
            // (normals within 18 degrees), has the same side (same two points, to the millimeter: vertices duplicated for UVs
            // count as one). Along border sides only pixels entirely inside are covered; not along interior sides, otherwise
            // every joint between two triangles (the diagonal of squares, the radii of circles) would leave an uncovered line.
            // A side shared with a side face (thickness) stays a border: from some angles that face is not visible.
            if (tri != null)
            {
                Dictionary<string, List<int>> lati = new Dictionary<string, List<int>>();
                string[] chiaviLato = new string[k * 3];
                for (int j = 0; j < k; j++)
                    for (int e = 0; e < 3; e++)
                    {
                        int o1 = j * 10 + e * 3, o2 = j * 10 + ((e + 1) % 3) * 3;
                        string c1 = PuntoMm(tri[o1], tri[o1 + 1], tri[o1 + 2]), c2 = PuntoMm(tri[o2], tri[o2 + 1], tri[o2 + 2]);
                        string ch = string.CompareOrdinal(c1, c2) < 0 ? c1 + "|" + c2 : c2 + "|" + c1;
                        chiaviLato[j * 3 + e] = ch;
                        List<int> l;
                        if (!lati.TryGetValue(ch, out l)) { l = new List<int>(2); lati[ch] = l; }
                        l.Add(j);
                    }
                for (int j = 0; j < k; j++)
                {
                    int bordi = 0;
                    for (int e = 0; e < 3; e++)
                    {
                        bool interno = false;
                        List<int> l = lati[chiaviLato[j * 3 + e]];
                        for (int x = 0; x < l.Count; x++)
                            if (l[x] != j && Vector3.Dot(nor[j], nor[l[x]]) > 0.95f) { interno = true; break; }
                        if (!interno) bordi |= 1 << e;
                    }
                    tri[j * 10 + 9] = bordi;
                }
            }
            if (tri != null)
            {
                f.raggio = (float)Math.Sqrt(r2) + 0.01f;
                f.dim = (float)Math.Sqrt(2f * amax);   // a square made of two triangles: its side
                if (float.IsNaN(f.raggio) || float.IsInfinity(f.raggio)) tri = null;
                else f.tri = tri;
            }
            if (Settings.Diagnostica) RegistraPiatto(nome, nt, f.tri != null ? k : 0, "");
            f.stato = 1;
            return f;
        }

        // an exclusion reason is written only once (thousands of asphalts discarded for the same shader
        // would slow down loading by writing the file thousands of times)
        static readonly HashSet<string> motiviPiatti = new HashSet<string>();
        static string PuntoMm(float x, float y, float z)
        {
            return Math.Round(x * 1000f) + "," + Math.Round(y * 1000f) + "," + Math.Round(z * 1000f);
        }

        public static void RegistraPiattoEscluso(string nome, string motivo)
        {
            if (!Settings.Diagnostica || !motiviPiatti.Add(motivo)) return;
            RegistraPiatto(nome, 0, 0, motivo + " (first object; others with the same reason are not listed)");
        }

        static void RegistraPiatto(string nome, int triangoli, int usati, string motivo)
        {
            try
            {
                string r = (nome ?? "?").Replace(';', ',') + " [flat" + (motivo.Length > 0 ? ", not used: " + motivo.Replace(';', ',') : "") + "];"
                    + triangoli + ";-;0;" + usati + ";" + usati + ";-;0";
                lock (lockForme)
                {
                    if (fileFormePo == null)
                    {
                        if (cartellaMod == null) return;
                        fileFormePo = Path.Combine(cartellaMod, "po_shapes.csv");
                        File.WriteAllText(fileFormePo, "object;triangles;size;on_ground;boxes;useful_boxes;filled_volume_pct;from_cache\n");
                    }
                    File.AppendAllText(fileFormePo, r + "\n");
                }
            }
            catch (Exception) { }
        }

        public static int PoCodaForme()
        {
            int c;
            lock (daAnalizzarePo) c = daAnalizzarePo.Count;
            return c + Thread.VolatileRead(ref inAnalisiPo);
        }

        // shape thread. Same visibility method as buildings, with three differences: terrain below only if
        // the object really rests on it (a.suolo), openings closed up to 0.5 m instead of 2, no growth "up to the
        // edge" where a wall is missing.
        static void AnalizzaPo(PoAnalysis a)
        {
            PoShape f = a.f;
            if (a.gen != genForme) { f.stato = 1; return; }
            MeshF m = Converti(a.v, a.t);
            if (m == null) { f.stato = 1; return; }
            OccInfo oi = new OccInfo { mnx = a.mnx, mny = a.mny, mnz = a.mnz, mxx = a.mxx, mxy = a.mxy, mxz = a.mxz };
            ulong imp = 1469598103934665603UL;
            imp = Mescola(imp, VERSIONE_FORME); imp = Mescola(imp, 9001); imp = Mescola(imp, a.suolo ? 1 : 0); imp = MescolaF(imp, a.daEdificio ? APERTURA_PO_EDIFICIO : APERTURA_PO);
            imp = MescolaMesh(imp, a.v, a.t);
            imp = MescolaF(imp, oi.mnx); imp = MescolaF(imp, oi.mxx); imp = MescolaF(imp, oi.mny);
            imp = MescolaF(imp, oi.mxy); imp = MescolaF(imp, oi.mnz); imp = MescolaF(imp, oi.mxz);
            bool daDisco = imp != 0 && LeggiMemoria(imp, oi);
            if (!daDisco)
            {
                OccMesh.Grid g = OccMesh.NuovaGriglia(oi.mnx, oi.mny, oi.mnz, oi.mxx, oi.mxy, oi.mxz);
                OccMesh.Vis vis = new OccMesh.Vis();
                vis.aperturaChiusa = a.daEdificio ? APERTURA_PO_EDIFICIO : APERTURA_PO;
                vis.suolo = a.suolo;
                bool[] d1 = OccMesh.InternoVisibile(g, m.x, m.y, m.z, m.t, m.nt, vis);
                if (a.gen != genForme) { f.stato = 1; return; }
                int quante = (g.nx * g.dx) * (g.nz * g.dz) > 1600f ? 16 : 8;   // [revision 24] before 10 / 6
                // minimum height 0.2 m and minimum footprint 0.5 m2: a thin wall is a useful occluder (the real filter is below)
                float[] nucleo = OccMesh.ScatoleMassime(g, d1, 0.2f, quante, 0.5f);
                float[] cresciute = (float[])nucleo.Clone();
                OccMesh.Cresci(cresciute, m.x, m.y, m.z, m.t, m.nt, g, false);
                int ta, sa;
                cresciute = OccMesh.Verifica(nucleo, cresciute, g, m.x, m.y, m.z, m.t, m.nt, vis, out ta, out sa);
                oi.vicino = cresciute;
                if (a.gen != genForme) { f.stato = 1; return; }
                if (imp != 0) ScriviMemoria(imp, oi);
            }
            else Interlocked.Increment(ref poDaMemoria);
            // useful boxes: largest face at least 3 x 3 m (or 2 m by 4.5), thickness at least 10 cm, inside the bounds.
            // Every face shrinks by 4 cm: with PO cubes the voxels match the walls and the box would reach
            // EXACTLY the surface of the model (for buildings this almost never happens).
            const float RIENTRO = 0.04f;
            List<float> buone = new List<float>();
            float[] sc = oi.vicino;
            float dimMax = 0f;
            if (sc != null)
                for (int i = 0; i + 5 < sc.Length; i += 6)
                {
                    float x0 = Math.Max(sc[i], oi.mnx) + RIENTRO, y0 = Math.Max(sc[i + 1], oi.mny) + RIENTRO, z0 = Math.Max(sc[i + 2], oi.mnz) + RIENTRO;
                    float x1 = Math.Min(sc[i + 3], oi.mxx) - RIENTRO, y1 = Math.Min(sc[i + 4], oi.mxy) - RIENTRO, z1 = Math.Min(sc[i + 5], oi.mxz) - RIENTRO;
                    float a1 = x1 - x0, a2 = y1 - y0, a3 = z1 - z0, tmp;
                    if (a1 < a2) { tmp = a1; a1 = a2; a2 = tmp; }
                    if (a2 < a3) { tmp = a2; a2 = a3; a3 = tmp; }
                    if (a1 < a2) { tmp = a1; a1 = a2; a2 = tmp; }
                    if (!(a3 >= 0.1f) || !(a2 >= 2f) || !(a1 * a2 >= 9f)) continue;
                    buone.Add(x0); buone.Add(y0); buone.Add(z0); buone.Add(x1); buone.Add(y1); buone.Add(z1);
                    float dm = (float)Math.Sqrt(a1 * a2);
                    if (dm > dimMax) dimMax = dm;
                }
            if (Settings.Diagnostica) RegistraFormaPo(a, m, oi, buone.Count / 6, daDisco);
            if (buone.Count >= 6)
            {
                float[] r = buone.ToArray();
                float rr = (float)Math.Sqrt(MaxNorma2(r, 0f)) + 0.01f;
                if (!float.IsNaN(rr) && !float.IsInfinity(rr)) { f.raggio = rr; f.dim = dimMax; f.sc = r; }
            }
            Interlocked.Increment(ref poAnalizzati);
            f.stato = 1;
        }

        static string fileFormePo;
        static void RegistraFormaPo(PoAnalysis a, MeshF m, OccInfo oi, int utili, bool daDisco)
        {
            try
            {
                float vol = (oi.mxx - oi.mnx) * (oi.mxy - oi.mny) * (oi.mxz - oi.mnz);
                System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
                string r = (a.nome ?? "?").Replace(';', ',') + ";" + m.nt + ";"
                    + (oi.mxx - oi.mnx).ToString("0.0", ci) + "x" + (oi.mxz - oi.mnz).ToString("0.0", ci) + "x" + (oi.mxy - oi.mny).ToString("0.0", ci) + ";"
                    + (a.suolo ? "1" : "0") + ";" + (oi.vicino != null ? oi.vicino.Length / 6 : 0) + ";" + utili + ";"
                    + (100f * Volume(oi.vicino) / Math.Max(vol, 0.001f)).ToString("0", ci) + ";" + (daDisco ? "1" : "0");
                lock (lockForme)
                {
                    if (fileFormePo == null)
                    {
                        if (cartellaMod == null) return;
                        fileFormePo = Path.Combine(cartellaMod, "po_shapes.csv");
                        File.WriteAllText(fileFormePo, "object;triangles;size;on_ground;boxes;useful_boxes;filled_volume_pct;from_cache\n");
                    }
                    File.AppendAllText(fileFormePo, r + "\n");
                }
            }
            catch (Exception) { }
        }

        // worker core: the PO occluders of a row of squares. Returns the boxes drawn.
        static int PoRiga(PoInstance ist, byte[] fl, int z, float[] m, float[] d, int w, int h, LocalRaster L, float[] c, float cx, float cy, float cz, ref int disegnati)
        {
            int fatte = 0;
            int[] ini = ist.inizio; float[] cb = ist.cella; PoOccluder[] v = ist.v; float[] P = jPiani;
            float foc = jFocale;
            bool sotto = jPoSotto;
            for (int x = 0; x < NG; x++)
            {
                int ce = z * NG + x, i0 = ini[ce], i1 = ini[ce + 1];
                if (i0 >= i1) continue;
                int kc = ce * 5;
                // square entirely too far, or with all objects too small from here: skipped without looking at them
                float ddx = cb[kc] - cx; if (ddx < 0f) { ddx = cx - cb[kc + 2]; if (ddx < 0f) ddx = 0f; }
                float ddz = cb[kc + 1] - cz; if (ddz < 0f) { ddz = cz - cb[kc + 3]; if (ddz < 0f) ddz = 0f; }
                float dmin2 = ddx * ddx + ddz * ddz;
                if (dmin2 > RAGGIO_MAX * RAGGIO_MAX) continue;
                float lim = cb[kc + 4] * foc;
                if (lim * lim < PIXEL_MIN_PO * PIXEL_MIN_PO * dmin2) continue;
                for (int i = i0; i < i1; i++)
                {
                    if (fl[i] == 0) continue;   // PO is not drawing it (draw distance, hidden layer, being edited)
                    if (sotto && v[i].suolo) continue;   // [revision 10] camera underground: the "bottom" of this shape is not there
                    float px = v[i].px, py = v[i].py, pz = v[i].pz;
                    float ex = cx - px, ey = cy - py, ez = cz - pz;
                    float R = v[i].raggio;
                    float dn = (float)Math.Sqrt(ex * ex + ey * ey + ez * ez) - R;
                    if (dn > RAGGIO_MAX) continue;
                    if (dn > 0f && v[i].dim * foc < PIXEL_MIN_PO * dn) continue;                 // too small on screen
                    bool fuori = false;
                    for (int k = 0; k < 25; k += 5)
                        if (P[k] * px + P[k + 1] * py + P[k + 2] * pz + P[k + 3] < -(R + 0.5f) * P[k + 4]) { fuori = true; break; }
                    if (fuori) continue;
                    float m00 = v[i].m00, m01 = v[i].m01, m02 = v[i].m02, m10 = v[i].m10, m11 = v[i].m11, m12 = v[i].m12, m20 = v[i].m20, m21 = v[i].m21, m22 = v[i].m22;
                    // camera inside the volume of the model (shed, dome, closed portico: from inside you see
                    // the interior, and the interior boxes would cover what is in there): the object does not occlude
                    float lx = m00 * ex + m10 * ey + m20 * ez, ly = m01 * ex + m11 * ey + m21 * ez, lz = m02 * ex + m12 * ey + m22 * ez;
                    if (lx > v[i].bnx - 1f && lx < v[i].bxx + 1f && ly > v[i].bny - 1f && ly < v[i].bxy + 1f && lz > v[i].bnz - 1f && lz < v[i].bxz + 1f) continue;
                    float[] sc = v[i].sc;
                    // [revision 22] interior boxes and near plane: as for buildings (see jRaggioVicino). The flat
                    // surfaces below are the real faces, clipped by the near plane as the game does: they stay.
                    if (sc != null)
                    {
                        float qx = lx < v[i].bnx ? v[i].bnx - lx : (lx > v[i].bxx ? lx - v[i].bxx : 0f);
                        float qy = ly < v[i].bny ? v[i].bny - ly : (ly > v[i].bxy ? ly - v[i].bxy : 0f);
                        float qz = lz < v[i].bnz ? v[i].bnz - lz : (lz > v[i].bxz ? lz - v[i].bxz : 0f);
                        if (qx * qx + qy * qy + qz * qz < jRaggioVicino * jRaggioVicino) sc = null;
                    }
                    if (sc != null)   // [revision 20] flat surfaces have no boxes
                    for (int s = 0; s + 5 < sc.Length; s += 6)
                    {
                        float mbx = (sc[s] + sc[s + 3]) * 0.5f, mby = (sc[s + 1] + sc[s + 4]) * 0.5f, mbz = (sc[s + 2] + sc[s + 5]) * 0.5f;
                        if (ScatolaMinuscola(sc, s, px + m00 * mbx + m01 * mby + m02 * mbz, py + m10 * mbx + m11 * mby + m12 * mbz,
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
                        OccCore.Scatola(m, d, w, h, L, c, 0, cx, cy, cz);
                        fatte++;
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
                            Allontana(ref ax, ref ay, ref az, cx, cy, cz);
                            Allontana(ref bx, ref by, ref bz, cx, cy, cz);
                            Allontana(ref qx, ref qy, ref qz, cx, cy, cz);
                            L.px[0] = ax; L.py[0] = ay; L.pz[0] = az;
                            L.px[1] = bx; L.py[1] = by; L.pz[1] = bz;
                            L.px[2] = qx; L.py[2] = qy; L.pz[2] = qz;
                            OccCore.Poligono(m, d, w, h, L, 3, (int)tr[s + 9]);   // [revision 21] border sides: only pixels entirely inside
                            fatte++;
                        }
                    disegnati++;
                }
            }
            return fatte;
        }

        // [revision 24] with more boxes per building, those whose longest side from far away is below one calculation
        // pixel are not drawn: at most they would cover an isolated pixel (usually on the building edge, where
        // it matters little), and they are useless work for the cores. Threshold deliberately low: for fps what matters is hiding more on the
        // main thread, not saving on the cores. Skipping an occluder never hides anything wrongly.
        // (cx, cy, cz) camera; (wx, wy, wz) center of the box in the world.
        const float PIXEL_SCATOLA = 1f;
        static bool ScatolaMinuscola(float[] sc, int s, float wx, float wy, float wz, float cx, float cy, float cz)
        {
            float lato = Math.Max(sc[s + 3] - sc[s], Math.Max(sc[s + 4] - sc[s + 1], sc[s + 5] - sc[s + 2]));
            float dp = (wx - cx) * jFwdX + (wy - cy) * jFwdY + (wz - cz) * jFwdZ;
            return dp > lato && lato * jFocale < PIXEL_SCATOLA * dp;
        }

        const float SCOSTA_PIATTI = 0.15f;
        static void Allontana(ref float x, ref float y, ref float z, float cx, float cy, float cz)
        {
            float ex = x - cx, ey = y - cy, ez = z - cz;
            float dd = (float)Math.Sqrt(ex * ex + ey * ey + ez * ez);
            if (!(dd > 0.001f)) return;
            float k = 1f + SCOSTA_PIATTI / dd;
            x = cx + ex * k; y = cy + ey * k; z = cz + ez * k;
        }

        // ================================================================== object tests (main thread)
        static float[] pts = new float[16 * 3];

        static void PuntiAABB(float x0, float y0, float z0, float x1, float y1, float z1)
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
        const int SC_VOCI = 1 << 16;
        static float[] scChiave, scVal;

        public static void SenCos(float a, out float sa, out float ca)
        {
            float[] ch = scChiave;
            if (ch == null)
            {
                ch = new float[SC_VOCI];
                for (int i = 0; i < SC_VOCI; i++) ch[i] = float.NaN;
                scVal = new float[2 * SC_VOCI];
                scChiave = ch;
            }
            // 65536 / 2 pi: game prop angles are multiples of 2 pi / 65536 -> one entry per angle
            int h = (int)(a * 10430.378f) & (SC_VOCI - 1);
            float[] v = scVal;
            if (ch[h] == a) { sa = v[2 * h]; ca = v[2 * h + 1]; return; }
            ca = (float)Math.Cos(a); sa = (float)Math.Sin(a);
            ch[h] = a; v[2 * h] = sa; v[2 * h + 1] = ca;
        }

        // [revision 6] the (axis-aligned) bounding rectangle of the 8 corners that PuntiOBB would write, without writing them:
        // minimum and maximum of every coordinate computed with the same operations and in the same order as the corners
        // (rounding is monotonic: the minimum of the corners is the corner made with the minimum terms), so they are
        // the same numbers the loop over the 8 points would give.
        static float obX0, obY0, obZ0, obX1, obY1, obZ1;

        static void RiquadroOBB(Vector3 pos, float sa, float ca, Vector3 lmn, Vector3 lmx, float margine)
        {
            float lx0 = lmn.x - margine, lx1 = lmx.x + margine, ly0 = lmn.y - margine, ly1 = lmx.y + margine, lz0 = lmn.z - margine, lz1 = lmx.z + margine;
            // x = pos.x + lx * ca - lz * sa ;  z = pos.z + lx * sa + lz * ca ;  y = pos.y + ly
            float a0 = lx0 * ca, a1 = lx1 * ca, b0 = lz0 * sa, b1 = lz1 * sa, c0 = lx0 * sa, c1 = lx1 * sa, d0 = lz0 * ca, d1 = lz1 * ca, t;
            if (a0 > a1) { t = a0; a0 = a1; a1 = t; }
            if (b0 > b1) { t = b0; b0 = b1; b1 = t; }
            if (c0 > c1) { t = c0; c0 = c1; c1 = t; }
            if (d0 > d1) { t = d0; d0 = d1; d1 = t; }
            obX0 = pos.x + a0 - b1; obX1 = pos.x + a1 - b0;
            obZ0 = pos.z + c0 + d0; obZ1 = pos.z + c1 + d1;
            float y0 = pos.y + ly0, y1 = pos.y + ly1;
            if (y0 > y1) { t = y0; y0 = y1; y1 = t; }
            obY0 = y0; obY1 = y1;
        }

        // [revision 6] horizontal radius, around the position, of the box PuntiOBB would write (the corner
        // farthest from the vertical axis; it does not depend on rotation), a hair generous: for the cylinder test
        static float RaggioOBB(Vector3 lmn, Vector3 lmx, float margine)
        {
            float a = lmn.x - margine, b = lmx.x + margine, c = lmn.z - margine, d = lmx.z + margine;
            a *= a; b *= b; c *= c; d *= d;
            return Mathf.Sqrt((a > b ? a : b) + (c > d ? c : d)) * 1.0001f;
        }

        static void PuntiOBB(Vector3 pos, float sa, float ca, Vector3 lmn, Vector3 lmx, float margine)
        {
            int k = 0;
            for (int v = 0; v < 8; v++)
            {
                float lx = (v & 1) != 0 ? lmx.x + margine : lmn.x - margine;
                float ly = (v & 4) != 0 ? lmx.y + margine : lmn.y - margine;
                float lz = (v & 2) != 0 ? lmx.z + margine : lmn.z - margine;
                pts[k++] = pos.x + lx * ca - lz * sa;
                pts[k++] = pos.y + ly;
                pts[k++] = pos.z + lx * sa + lz * ca;
            }
        }

        // adds the shadow footprint: every corner projected along the light down to the base height.
        // baseY: height on which the shadow falls (NaN = base of the object; for elevated roads = terrain)
        static bool ombraTroncata;

        static void AggiungiOmbra(float baseFissa)
        {
            ombraTroncata = false;
            float baseY = float.MaxValue;
            for (int v = 0; v < 8; v++) if (pts[v * 3 + 1] < baseY) baseY = pts[v * 3 + 1];
            if (!float.IsNaN(baseFissa) && baseFissa < baseY)
            {
                // [revision 29c] base unknown (-infinity): the shadow counts as truncated (the object is drawn, at least its
                // shadow); a finite base far down keeps the points finite
                if (baseFissa > float.NegativeInfinity) baseY = baseFissa;
                else { baseY -= OMBRA_MAX * 10f; ombraTroncata = true; }
            }
            float lung = Mathf.Sqrt(ombraX * ombraX + ombraZ * ombraZ);
            for (int v = 0; v < 8; v++)
            {
                float alt = pts[v * 3 + 1] - baseY;
                float l = alt * lung;
                float f = 1f;
                if (l > OMBRA_MAX) { f = OMBRA_MAX / l; ombraTroncata = true; }
                pts[24 + v * 3] = pts[v * 3] + ombraX * alt * f;
                pts[24 + v * 3 + 1] = baseY;
                pts[24 + v * 3 + 2] = pts[v * 3 + 2] + ombraZ * alt * f;
            }
        }

        // [revision 5] test of a rectangle already projected on screen, against the buffer
        static bool TestProiettati(float minW, float mnx, float mxx, float mny, float mxy)
        {
            float vicino = minW - (modo == 1 ? 0.05f : 0.1f);
            if (!(vicino >= OccCore.NEAR)) { motivo = MV_DIETRO; return false; }   // [revision 28] NaN too: visible
            int x0 = (int)Math.Floor(mnx - 1f), x1 = (int)Math.Ceiling(mxx + 1f);
            int y0 = (int)Math.Floor(mny - 1f), y1 = (int)Math.Ceiling(mxy + 1f);
            if (x1 < 0 || y1 < 0 || x0 >= W || y0 >= H) { motivo = MV_BORDO; return false; }       // outside the screen: the game decides
            if (x0 < 0 || y0 < 0 || x1 >= W || y1 >= H)
            {
                if (modo != 1) { motivo = MV_BORDO; return false; }           // with the old buffer the edges are not certain
                if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0; if (x1 >= W) x1 = W - 1; if (y1 >= H) y1 = H - 1;
            }
            motivo = MV_SCOPERTO;
            UnisciRett(x0, y0, x1, y1);
            bool coperto = OccCore.TestRettangolo(pirL, pirMinL, livW, x0, x1, y0, y1, vicino);
            if (!coperto && diagFrame) ContaAperti(x0, y0, x1, y1, vicino);
            return coperto;
        }

        // ---- diagnostics: why an object was NOT hidden
        const int MV_SCOPERTO = 0, MV_DIETRO = 1, MV_BORDO = 2, MV_OMBRA = 3, MV_FUORI_OMBRA = 4, MV_CACHE = 5, NMV = 6;
        static readonly string[] NOMI_MV = { "not covered", "crosses the camera plane", "screen edge", "shadow may show", "outside view but shadow may enter", "seen in the last frames" };
        static int motivo;
        static long[] motivi = new long[NCAT * NMV];
        static float vcx, vcy, vcz, vrag;
        static int frameElenco = -1;
        static System.Text.StringBuilder elenco;
        static int righeElenco;
        // [revision 4] in the list frame: no memory of "recently visible" objects (every visible object is
        // checked again and written with ITS position and ITS reason: before, the "seen in the last frames" lines
        // carried the position of the last object really checked, i.e. of another object), plus the rectangle
        // tested on the buffer (pixels) and how many of its pixels are uncovered: few = gap between occluders, many = open area
        static bool diagFrame;
        static int diagRw = -1, diagRh, diagAperti;
        static string diagNota;
        static bool marginiScritti;

        static void ContaAperti(int x0, int y0, int x1, int y1, float vicino)
        {
            diagRw = x1 - x0 + 1; diagRh = y1 - y0 + 1;
            float[] d = pirL[0];
            int n = 0;
            for (int y = y0; y <= y1; y++)
            {
                int riga = y * W;
                for (int x = x0; x <= x1; x++) if (d[riga + x] >= vicino) n++;
            }
            diagAperti = n;
        }

        static void NotaMotivo(int cat, int mv)
        {
            motivi[cat * NMV + mv]++;
            if (elenco != null && frameElenco == frameCorrente && righeElenco < 5000)
            {
                float dx = vcx - camL.x, dy = vcy - camL.y, dz = vcz - camL.z;
                elenco.Append(CHIAVI[cat]).Append(';').Append(NOMI_MV[mv]).Append(';')
                      .Append(vcx.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                      .Append(vcy.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                      .Append(vcz.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                      .Append(vrag.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                      .Append(Mathf.Sqrt(dx * dx + dy * dy + dz * dz).ToString("0", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
                if (diagRw >= 0 && (mv == MV_SCOPERTO || mv == MV_OMBRA)) elenco.Append(diagRw).Append(';').Append(diagRh).Append(';').Append(diagAperti).Append(';');
                else elenco.Append(";;;");
                if (diagNota != null) elenco.Append(diagNota);
                elenco.Append('\n');
                diagNota = null;
                righeElenco++;
            }
        }

        // 0 = visible; 1 = hidden with its shadow; 2 = body hidden but the shadow could be visible
        static int Valuta(bool ombra, float cx, float cy, float cz, float raggio) { return Valuta(ombra, cx, cy, cz, raggio, float.NaN); }

        // [revision 29c] the shadow falls down to the real terrain (BaseSuolo) from the box of the 8 corners in pts (also the
        // box of a cell or an area); with ombreAttive only, when the shadow decides
        static float BaseValuta(float baseOmbra)
        {
            float bx0 = float.MaxValue, bz0 = float.MaxValue, bx1 = float.MinValue, bz1 = float.MinValue, yb = float.MaxValue, ya = float.MinValue;
            for (int v = 0; v < 24; v += 3)
            {
                float x = pts[v], y = pts[v + 1], z = pts[v + 2];
                if (x < bx0) bx0 = x; if (x > bx1) bx1 = x;
                if (y < yb) yb = y; if (y > ya) ya = y;
                if (z < bz0) bz0 = z; if (z > bz1) bz1 = z;
            }
            float bs = BaseSuolo(bx0, bz0, bx1, bz1, yb, ya);
            return float.IsNaN(baseOmbra) || bs < baseOmbra ? bs : baseOmbra;
        }

        // all of the first n points outside the same plane of the view pyramid (left, right, above, below, behind).
        // Test on the planes in homogeneous coordinates: it also works for points behind the camera. Pyramid widened by 3%.
        static bool FuoriVista(int n)
        {
            float[] m = vpL;
            int sx = 0, dx = 0, gi = 0, su = 0, di = 0;
            for (int v = 0; v < n; v++)
            {
                float x = pts[v * 3], y = pts[v * 3 + 1], z = pts[v * 3 + 2];
                float cw = m[12] * x + m[13] * y + m[14] * z + m[15];
                float cx = m[0] * x + m[1] * y + m[2] * z + m[3];
                float cy = m[4] * x + m[5] * y + m[6] * z + m[7];
                float w = cw * 1.03f;
                if (cx > w) dx++;
                if (cx < -w) sx++;
                if (cy > w) su++;
                if (cy < -w) gi++;
                if (cw < 0f) di++;   // behind the camera (not "within 1 m in front": there an object can be visible)
            }
            return dx == n || sx == n || su == n || gi == n || di == n;
        }

        // [revision 5] FuoriVista(8) and the projection of the 8 corners (OccCore.Proietta) in ONE single pass: before every
        // corner was transformed twice (once for the planes of the view pyramid, once for the screen rectangle).
        // Returns true if the volume is entirely outside the view (like FuoriVista(8)); otherwise leaves in prDietro
        // whether a corner is behind the near plane (Proietta would have answered false) and in prMinW, prMnx... the rectangle.
        static float prMinW, prMnx, prMxx, prMny, prMxy;
        static bool prDietro;

        static bool FuoriVistaProietta()
        {
            float[] m = vpL, p = pts;
            float m0 = m[0], m1 = m[1], m2 = m[2], m3 = m[3], m4 = m[4], m5 = m[5], m6 = m[6], m7 = m[7], m12 = m[12], m13 = m[13], m14 = m[14], m15 = m[15];
            int w = W, h = H;
            int sx = 0, dx = 0, gi = 0, su = 0, di = 0;
            bool dietro = false;
            float minW = float.MaxValue, mnx = float.MaxValue, mxx = float.MinValue, mny = float.MaxValue, mxy = float.MinValue;
            for (int k = 0; k < 24; k += 3)
            {
                float x = p[k], y = p[k + 1], z = p[k + 2];
                float cw = m12 * x + m13 * y + m14 * z + m15;
                float cx = m0 * x + m1 * y + m2 * z + m3;
                float cy = m4 * x + m5 * y + m6 * z + m7;
                float wl = cw * 1.03f;
                if (cx > wl) dx++;
                if (cx < -wl) sx++;
                if (cy > wl) su++;
                if (cy < -wl) gi++;
                if (cw < 0f) di++;
                if (cw < OccCore.NEAR) dietro = true;
                else if (!dietro)
                {
                    float inv = 1f / cw;
                    float px = (cx * inv * 0.5f + 0.5f) * w;
                    float py = (cy * inv * 0.5f + 0.5f) * h;
                    if (cw < minW) minW = cw;
                    if (px < mnx) mnx = px; if (px > mxx) mxx = px;
                    if (py < mny) mny = py; if (py > mxy) mxy = py;
                }
            }
            if (dx == 8 || sx == 8 || su == 8 || gi == 8 || di == 8) return true;
            prDietro = dietro; prMinW = minW; prMnx = mnx; prMxx = mxx; prMny = mny; prMxy = mxy;
            return false;
        }

        static long fuoriVista;

        // object entirely outside the view: the game would prepare it anyway (Unity then discards it), it only costs CPU.
        // It is skipped if its shadow too (and lights and effects, already in the box margins) stays outside.
        // the last "hidden" result comes from out-of-view (not from something covering it): it does not count for the automatic pause,
        // because the game would discard those objects anyway after preparing them
        static bool ultimoFuori;
        static bool[] cellaFuori = new bool[270 * 270];

        static int ValutaFuori(bool ombra, float cx, float cy, float cz, float raggio, float baseOmbra)
        {
            ultimoFuori = true;
            if (!ombra || !(ombreAttive || ombreIgnote)) { fuoriVista++; return 1; }
            float dx = cx - camL.x, dy = cy - camL.y, dz = cz - camL.z;
            float dist = Mathf.Sqrt(dx * dx + dy * dy + dz * dz) - raggio;
            if (ombreIgnote) { if (dist > distOmbre) { fuoriVista++; return 1; } motivo = MV_FUORI_OMBRA; return 0; }
            baseOmbra = BaseValuta(baseOmbra);   // [revision 29c]
            float ymin = float.MaxValue, ymax = float.MinValue;
            for (int v = 0; v < 8; v++) { float y = pts[v * 3 + 1]; if (y < ymin) ymin = y; if (y > ymax) ymax = y; }
            if (!float.IsNaN(baseOmbra) && baseOmbra < ymin) ymin = baseOmbra;
            float lungOmbra = (ymax - ymin) * Mathf.Sqrt(ombraX * ombraX + ombraZ * ombraZ);
            if (dist - lungOmbra > distOmbre) { fuoriVista++; return 1; }
            AggiungiOmbra(baseOmbra);
            if (!ombraTroncata && FuoriVista(16)) { fuoriVista++; return 1; }
            motivo = MV_FUORI_OMBRA;
            return 0;
        }

        // ---- 64 m CELLS (the same as the game grid). For every cell the bounding rectangle of all its
        // fixed content is kept (buildings, roads, intersections, props, trees, with the wide margins of whole areas). Once per
        // frame it is checked whether the rectangle, shadow included, is covered. Then every object whose box lies ENTIRELY
        // inside that covered rectangle is covered too, with its shadow: no projection or buffer check.
        // It is a geometric test (containment), so it also holds for objects of other cells or moving ones that
        // fit inside; an object that sticks out does the normal check.
        const int NC = 270;
        static float[] cellaB = new float[NC * NC * 6];
        static int[] cellaVerCalc = new int[NC * NC];
        static bool[] cellaVuota = new bool[NC * NC];
        static int[] cellaFrame = new int[NC * NC];
        static byte[] cellaEsito = new byte[NC * NC];
        static int[] cellaStampa = new int[NC * NC], cellaRett = new int[NC * NC];
        static bool celleIniziate, inCella;
        static readonly float[] ptsSalvati = new float[24];
        static long celleUsate, celleProvate;


        // [revision 29c] containment of the object's own box: the shadow base of the cell comes from the march from the top of
        // the cell box (BaseSuolo in Valuta), valid for every point inside it, so the object's shadow lies in the cell's volume
        static int ProvaCella()
        {
            float x0 = float.MaxValue, y0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue, z1 = float.MinValue;
            for (int v = 0; v < 8; v++)
            {
                float x = pts[v * 3], y = pts[v * 3 + 1], z = pts[v * 3 + 2];
                if (x < x0) x0 = x; if (x > x1) x1 = x;
                if (y < y0) y0 = y; if (y > y1) y1 = y;
                if (z < z0) z0 = z; if (z > z1) z1 = z;
            }
            return CellaRiquadro(x0, y0, z0, x1, y1, z1);
        }

        // [revision 6] THE CELL TEST BEFORE THE CORNERS. Whoever already knows the bounding rectangle of its volume (straight
        // boxes, spheres, trees; rotated boxes: rectangle computed from the half-axes) asks here whether the cell covers it,
        // BEFORE writing the 8 corners and looking for their minimum and maximum. It is exactly the same test as ProvaCella
        // (same rectangle, same cell, same result): only when it is done changes. If the cell does not cover it, the
        // normal check (Valuta) does not repeat the test (saltaCella).
        // true = covered by its cell (result 1, as Valuta would have answered).
        static bool saltaCella;

        static bool CellaNasconde(float x0, float y0, float z0, float x1, float y1, float z1, float cx, float cy, float cz, float raggio)
        {
            if (inCella || !Settings.OccCategoria[CAT_AREE]) return false;
            vcx = cx; vcy = cy; vcz = cz; vrag = raggio;   // as at the beginning of Valuta
            ultimoFuori = false;
            if (CellaRiquadro(x0, y0, z0, x1, y1, z1) == 1) return true;
            ultimoFuori = false;
            saltaCella = true;
            return false;
        }

        // box with three arbitrary half-axes (the corners are c +- a +- b +- d, summed in this order): aa, ab, ad
        // are the absolute values of the half-axis components
        static bool CellaAssi(float cx, float cy, float cz, float aax, float abx, float adx, float aay, float aby, float ady, float aaz, float abz, float adz, float baseOmbra, float raggio)
        {
            if (inCella || !Settings.OccCategoria[CAT_AREE]) return false;
            float y0 = cy - aay - aby - ady;
            if (!float.IsNaN(baseOmbra) && baseOmbra < y0) y0 = baseOmbra;
            return CellaNasconde(cx - aax - abx - adx, y0, cz - aaz - abz - adz, cx + aax + abx + adx, cy + aay + aby + ady, cz + aaz + abz + adz, cx, cy, cz, raggio);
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
        // - cylinder entirely outside the same plane of the view pyramid (widened by 3% like FuoriVista) =>
        //   so are the 8 corners and the 8 shadow points: it is the "outside the view" result;
        // - in every other case (not covered, straddling the screen edge, too close, truncated shadow, light
        //   not recognized) NOTHING is decided: the full check is done, as before.
        // Sine and cosine, the 8 corners, their projection, the cell, the 8 shadow points and the second
        // buffer test are saved.
        // (cx, cyc, cz) = center passed to Valuta; y0..y1 = extreme heights of the box; rho = horizontal radius of the
        // box around (cx, cz); incerto = how far the real center can be horizontally from (cx, cz);
        // raggio = the one passed to Valuta (used only for the shadow distance).
        static long cilindriUsati, cilindriProvati;
        static bool normeVp;
        static float normaX, normaY, normaW, normaDx, normaSx, normaSu, normaGiu, luceX, luceZ, luceLung;

        // [revision 12] THE TERRAIN MEMORIES (tdC*, toX...) ARE EMPTIED WHEN THE TERRAIN CHANGES. Before they lasted
        // 256-383 frames whatever happened: after a terrain modification (by hand, a road, a building that
        // flattens) the objects of the area are retested immediately (AreaModificata stamps), but with the OLD heights, and with a
        // still camera the "hidden" result computed on the old box stayed remembered (NascostoFermo) until the
        // camera moved: grass or fences on freshly raised terrain could stay removed. versioneQuote
        // is incremented (PostfixTerrenoModificato) BEFORE the stamps, so every retest already finds the memories empty.
        static int versioneQuote;   // increases at every terrain height change (also from the simulation thread)
        static int terrMemVer = int.MinValue;
        static void TerrenoMemorieValide()
        {
            int v = Interlocked.CompareExchange(ref versioneQuote, 0, 0);
            if (v == terrMemVer) return;
            terrMemVer = v;
            int vecchio = int.MinValue / 2;
            for (int i = 0; i < TD_N; i++) tdCf[i] = vecchio;
            for (int i = 0; i < TO_N; i++) toF[i] = vecchio;
        }

        // [revision 29c] THE SHADOW FALLS DOWN TO THE REAL TERRAIN, for every object tested with its shadow. Replaces the
        // rule of revision 11 (Procedural Objects and large props only: terrain under the anchor point minus a 15% slope;
        // every other object: the bottom of its own box), too short on embankments, river banks and steep slopes. The base
        // is computed by OmbraSuolo.Base (see OmbraSuolo.cs for the proof) on a lower bound of the terrain:
        //  - the terrain occluder cells when they are ready (16 m sub-cells, 64 m cells, 256 m blocks): minimum of the
        //    drawn terrain minus 1 m, below the networks that cut the terrain; excluded (NaN) where a building cuts it or the
        //    game has just modified it. They must already be at or below the real surface, or the occluder itself would hide
        //    visible objects;
        //  - elsewhere (occluder off or not ready yet, excluded cells) a reserve grid of its own, computed here on request
        //    (at most 1 ms per frame) with the same samples as the occluder (detail, raw and final heights on the 4 m
        //    grid), the whole 64 m cell below every network that cuts the terrain and touches it (rule of revision 25) and
        //    below the bottom of the model of every building that cuts it, refreshed every second around the camera. A cell
        //    not computed yet counts as unknown: the base is then FondoSuolo (the shadow is truncated, the object is not hidden unless it is
        //    beyond the shadow distance) and the result is not kept.
        //  - the 16 m cells only where the game draws the terrain every 16 m (rFineSuolo), 64 m cells elsewhere; beyond the
        //    map edge there is nothing to land on.
        // The result of each box is kept (BaseSuolo) until the terrain or the grids change or the light leaves the
        // tolerance of the light it was computed for (OmbraSuolo.Tolleranza: the march is valid for every light within it,
        // so a sun moved by the day/night cycle does not recompute everything at every frame): with a still camera and a
        // fixed sun no terrain is read again.
        static float[] suoloFine = new float[FG * FG];   // reserve grid: 16 m cells
        static float[] suolo64 = new float[TG * TG];     // reserve grid: 64 m cells (minimum of their 16 sub-cells)
        static int[] suoloGen = new int[TG * TG];        // genCella of the 64 m cell when it was computed
        static bool[] suoloOk = new bool[TG * TG];
        static bool occSuolo;                            // terrain occluder cells usable in this frame
        static int verSuolo = 1;                         // version of the kept results
        static bool svOcc, suoloCambiato;
        static int svQuote = int.MinValue, svScritture = int.MinValue;
        static float refOx = float.NaN, refOz = float.NaN, refRho;   // light of the kept results and its tolerance
        static int frameRiserva = -1;
        static long ticksRiserva;
        static bool suoloIncompleto;                     // the march met a cell not computed yet (budget): result not kept
        static float rFineSuolo, fineCx, fineCz, oraSuolo;         // square around the camera where the game draws the terrain every 16 m
        // [revision 29c] lowest height any surface can have where the terrain is unknown: the terrain heights of the game are
        // 0..1024 m, water is higher, only the networks and buildings that cut the terrain go below it. FondoSuolo = the lower
        // of -200 m and 10 m below the lowest model of a network or building that cuts the terrain (whole city scanned once
        // after loading, then every one met by the occluder and the reserve grid). A sound base for every shadow, used for
        // "unknown" instead of -infinity, so that the shadow distance still counts
        const float FONDO_SUOLO = -200f;
        static float fondoTagli;             // lowest bottom seen (written also by the terrain thread: only ever lowered)
        static float fondoUsato = FONDO_SUOLO;
        static bool fondoScansionato;
        static float FondoSuolo() { return fondoUsato; }

        // lowers fondoTagli to y (finite values only: an unreadable object leaves its own cell unknown, not the whole city);
        // main and terrain thread: compare-and-swap, a lower value is never lost
        static void AbbassaFondo(float y)
        {
            if (!Finito(y)) return;
            float v = fondoTagli;
            while (y < v)
            {
                float w = Interlocked.CompareExchange(ref fondoTagli, y, v);
                if (w == v) return;
                v = w;
            }
        }
        const int CS_N = 131072;                         // kept results (24 bytes each, 3 MB)
        static readonly ulong[] csK1 = new ulong[CS_N];  // key: the 2 m grid indices x0, z0, x1, z1 (16 bits each)
        static readonly uint[] csK2 = new uint[CS_N];    // yb, yt
        static readonly float[] csB = new float[CS_N];
        static readonly int[] csV = new int[CS_N];

        // [revision 29c, step 2] wide base of the quick cylinder test (OmbraSuolo.LARGA_R): per 64 m cell, the lowest terrain
        // lower bound within LARGA_CELLE cells. Kept until a cell within that distance goes lower (abbassoT, stamped from the
        // counter contaAbbassi AFTER the new value is written) or the source changes (epocaLarga); never the light.
        static readonly float[] larga = new float[TG * TG];
        static readonly int[] largaG = new int[TG * TG];      // contaAbbassi read BEFORE the values were read
        static readonly int[] largaEp = new int[TG * TG];
        static readonly int[] abbassoT = new int[TG * TG];
        static int contaAbbassi, epocaLarga = 1;
        static bool svOccLarga;

        // once per frame, after ParametriLuce
        static void AggiornaSuolo()
        {
            bool occ = Settings.TerrenoOstacolo && terrPronto;
            int q = Interlocked.CompareExchange(ref versioneQuote, 0, 0);
            int w = Thread.VolatileRead(ref terrenoScritture);
            oraSuolo = Time.realtimeSinceStartup;
            int fr = FotogrammaRender();
            if (fr != frameGiro) { frameGiro = fr; GiroRiserva(); }   // before the version check below; once per frame
            if (!fondoScansionato) ScansionaFondo();
            float fondo = Math.Min(FONDO_SUOLO, Thread.VolatileRead(ref fondoTagli) - 10f);
            if (float.IsNaN(fondo)) fondo = FONDO_SUOLO;
            if (fondo < fondoUsato)
            {
                // lower floor: the kept results and the remembered hidden objects that used the old one are redone (rare)
                fondoUsato = fondo; suoloCambiato = true;
                versioneVista++; if (versioneVista == 0) versioneVista = 1;
            }
            bool luce = false;
            if (ombreAttive)
            {
                float dx = ombraX - refOx, dz = ombraZ - refOz;
                if (!(dx * dx + dz * dz <= refRho * refRho)) { refOx = ombraX; refOz = ombraZ; refRho = OmbraSuolo.Tolleranza(ombraX, ombraZ); luce = true; }
            }
            if (occ != svOcc || q != svQuote || w != svScritture || luce || suoloCambiato)
            {
                verSuolo++;
                if (verSuolo == 0) verSuolo = 1;
                svOcc = occ; svQuote = q; svScritture = w;
                suoloCambiato = false;
            }
            if (occ != svOccLarga) { svOccLarga = occ; epocaLarga++; if (epocaLarga == 0) epocaLarga = 1; }   // other source
            occSuolo = occ;
            // [revision 29c] the 16 m cells bound the drawn terrain only where the game draws it with vertices every 16 m (the
            // same radius as the fine occluder level, see AvviaLavoro, 64 m more margin); elsewhere 64 m cells, which the 32 m
            // vertices of the far tiles never cross
            rFineSuolo = 0f;
            float dyF = Mathf.Max(0f, Mathf.Abs(camL.y - 512f) - 512f);
            float r2F = 960f * 960f * Mathf.Min(RenderManager.LevelOfDetailFactor2, 4f) - dyF * dyF;
            if (r2F > 0f) rFineSuolo = Mathf.Max(0f, (Mathf.Sqrt(r2F) - 240f) * 0.7071f);   // margin also for a fast camera
            fineCx = camL.x; fineCz = camL.z;
        }

        // [revision 29c] like the occluder's check around the camera (AggiornaTerreno): every second the reserve cells already
        // computed within 320 m of the camera are computed again (new networks or buildings that cut the terrain do not
        // always notify), at most 0.5 ms per frame; a cell that went lower redoes the kept results and the tests around it
        static float prossimoGiroRiserva;
        static int giroRiserva = -1, frameGiro = -1;
        static void GiroRiserva()
        {
            if (giroRiserva < 0)
            {
                if (oraSuolo < prossimoGiroRiserva) return;
                prossimoGiroRiserva = oraSuolo + 1f;
                giroRiserva = 0;
            }
            float meta = TG * TCELLA * 0.5f;
            int ci = (int)((camL.x + meta) / TCELLA), cj = (int)((camL.z + meta) / TCELLA);
            long t0 = Stopwatch.GetTimestamp(), lim = Stopwatch.Frequency / 2000;
            try
            {
                while (giroRiserva < 121)
                {
                    int i = ci - 5 + giroRiserva % 11, j = cj - 5 + giroRiserva / 11;
                    giroRiserva++;
                    if (i < 0 || j < 0 || i >= TG || j >= TG) continue;
                    int k = j * TG + i;
                    if (!suoloOk[k] || suoloGen[k] != Thread.VolatileRead(ref genCella[k])) continue;
                    if (occSuolo && !float.IsNaN(terrMin[k])) continue;   // the occluder cell is used there
                    if (CalcolaRiserva(i, j, k, suoloGen[k], true)) { suoloCambiato = true; SegnaGruppiIntorno(i, j); SegnaAbbasso(i, j, i, j); }
                    if (Stopwatch.GetTimestamp() - t0 > lim) return;
                }
                giroRiserva = -1;
            }
            catch (Exception ex) { Loading.Una("terrain reserve", ex); giroRiserva = -1; }
        }

        // new city: the reserve grid belongs to the previous map
        static void AzzeraSuolo()
        {
            Array.Clear(suoloOk, 0, suoloOk.Length);
            fondoTagli = 0f; fondoUsato = FONDO_SUOLO; fondoScansionato = false;
            epocaLarga++; if (epocaLarga == 0) epocaLarga = 1;
            suoloCambiato = true;
        }

        // once per city: the lowest bottom of every network and building that cuts the terrain
        static void ScansionaFondo()
        {
            fondoScansionato = true;
            try
            {
                NetSegment[] seg = NetManager.instance.m_segments.m_buffer;
                for (int s = 1; s < seg.Length; s++)
                {
                    if ((seg[s].m_flags & NetSegment.Flags.Created) == 0) continue;
                    NetInfo ni = seg[s].Info;
                    if (ni == null || !ni.m_clipTerrain) continue;
                    float y = seg[s].m_bounds.min.y;
                    AbbassaFondo(y);
                }
                NetNode[] nodi = NetManager.instance.m_nodes.m_buffer;
                for (int n = 1; n < nodi.Length; n++)
                {
                    if ((nodi[n].m_flags & NetNode.Flags.Created) == 0) continue;
                    NetInfo ni = nodi[n].Info;
                    if (ni == null || !ni.m_clipTerrain) continue;
                    float y = Math.Min(nodi[n].m_bounds.min.y, nodi[n].m_position.y + Math.Min(0f, Finito(ni.m_minHeight) ? ni.m_minHeight : 0f));
                    AbbassaFondo(y);
                }
                Building[] bb = BuildingManager.instance.m_buildings.m_buffer;
                for (int k = 1; k < bb.Length; k++)
                {
                    if ((bb[k].m_flags & Building.Flags.Created) == 0) continue;
                    BuildingInfo bi = bb[k].Info;
                    if (bi == null || !bi.m_clipTerrain || (object)bi.m_generatedInfo == null) continue;
                    float y = bb[k].m_position.y + Math.Min(0f, bi.m_generatedInfo.m_min.y);
                    AbbassaFondo(y);
                }
            }
            catch (Exception ex) { Loading.Una("lowest building", ex); }   // what was read so far counts; the occluder and the reserve grid add the rest
        }

        struct SuoloGioco : ISuolo
        {
            public float MinRett(int liv, float x0, float z0, float x1, float z1) { return MinSuoloRett(liv, x0, z0, x1, z1); }
        }

        // base of the shadow of the box (footprint x0..x1, z0..z1, heights yb..yt) with the light of the frame; unknown terrain
        // or a shadow longer than the checked one gives FondoSuolo (AggiungiOmbra then truncates the shadow). Only with ombreAttive.
        static float BaseSuolo(float x0, float z0, float x1, float z1, float yb, float yt)
        {
            // outward to a 2 m grid (a larger box gives a base that is valid for the smaller one): moving vehicles and citizens
            // and small differences between the quick and the full test meet the same kept result. Integer grid indices
            // (OmbraSuolo.Giu2 / Su2); out of range or NaN: computed on the box as given, not kept
            if (!(OmbraSuolo.InGriglia(x0) && OmbraSuolo.InGriglia(z0) && OmbraSuolo.InGriglia(x1) && OmbraSuolo.InGriglia(z1)
                && OmbraSuolo.InGriglia(yb) && OmbraSuolo.InGriglia(yt)))
                return BaseSuoloCalcola(x0, z0, x1, z1, yb, yt);
            const int O = OmbraSuolo.GRIGLIA_OFF;
            int ix0 = OmbraSuolo.Giu2(x0), iz0 = OmbraSuolo.Giu2(z0), iyb = OmbraSuolo.Giu2(yb);
            int ix1 = OmbraSuolo.Su2(x1), iz1 = OmbraSuolo.Su2(z1), iyt = OmbraSuolo.Su2(yt);
            ulong k1;
            uint k2;
            int h;
            unchecked
            {
                // each index + O is in 1..32767 (|v| <= 30000): 16 bits, no overlap
                k1 = (ulong)(ushort)(ix0 + O) | ((ulong)(ushort)(iz0 + O) << 16) | ((ulong)(ushort)(ix1 + O) << 32) | ((ulong)(ushort)(iz1 + O) << 48);
                k2 = (uint)(ushort)(iyb + O) | ((uint)(ushort)(iyt + O) << 16);
                ulong m = k1 * 0x9E3779B97F4A7C15UL ^ (ulong)k2 * 0xC2B2AE3D27D4EB4FUL;
                h = (int)(m >> 47) & (CS_N - 1);
            }
            if (csV[h] == verSuolo && csK1[h] == k1 && csK2[h] == k2) return csB[h];
            float b = BaseSuoloCalcola(ix0 * 2f, iz0 * 2f, ix1 * 2f, iz1 * 2f, iyb * 2f, iyt * 2f);
            if (suoloIncompleto) return b;   // not kept: retried at the next test
            csK1[h] = k1; csK2[h] = k2; csB[h] = b; csV[h] = verSuolo;
            return b;
        }

        static float BaseSuoloCalcola(float x0, float z0, float x1, float z1, float yb, float yt)
        {
            SuoloGioco sg = default(SuoloGioco);
            suoloIncompleto = false;
            float b = OmbraSuolo.Base(ref sg, refOx, refOz, refRho, x0, z0, x1, z1, yb, yt);
            // unknown terrain on the way or shadow longer than OMBRA_MAX: the lowest possible surface (finite, AggiungiOmbra
            // then truncates the shadow, and beyond the shadow distance the object can still be hidden)
            if (!(b > float.NegativeInfinity)) b = Math.Min(FondoSuolo(), yb);
            return b;
        }

        // [revision 29c, step 2] wide base for an object centred at (cx, cz) with horizontal radius R (see OmbraSuolo.LARGA_R):
        // one array read when kept; -infinity = not usable (radius too large, outside the map, unknown terrain)
        static float BaseLarga(float cx, float cz, float R)
        {
            if (!(R <= OmbraSuolo.LARGA_R)) return float.NegativeInfinity;
            float meta = TG * TCELLA * 0.5f;
            if (!(cx >= -meta && cx < meta && cz >= -meta && cz < meta)) return float.NegativeInfinity;
            int ci = Math.Min(TG - 1, (int)((cx + meta) / TCELLA)), cj = Math.Min(TG - 1, (int)((cz + meta) / TCELLA));
            int k = cj * TG + ci;
            if (largaEp[k] == epocaLarga && Thread.VolatileRead(ref abbassoT[k]) <= largaG[k]) return larga[k];
            int g0 = Thread.VolatileRead(ref contaAbbassi);
            const int L = OmbraSuolo.LARGA_CELLE;
            int i0 = Math.Max(0, ci - L), i1 = Math.Min(TG - 1, ci + L), j0 = Math.Max(0, cj - L), j1 = Math.Min(TG - 1, cj + L);
            float mn = float.PositiveInfinity;
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    // only values already there: the occluder cell, or a reserve cell computed and still valid (no reserve
                    // computation here, so the 1 ms budget stays for the exact path, as in step 1; a reserve cell whose
                    // calculation overlapped a change of the game, suoloOk false, is never used)
                    int kk = j * TG + i;
                    float v = float.NaN;
                    if (occSuolo) v = terrMin[kk];
                    if (float.IsNaN(v))
                    {
                        if (!suoloOk[kk] || suoloGen[kk] != Thread.VolatileRead(ref genCella[kk])) return float.NegativeInfinity;
                        v = suolo64[kk];
                    }
                    if (!(v > float.NegativeInfinity) || !(v < float.MaxValue)) return float.NegativeInfinity;   // unknown: not kept
                    if (v < mn) mn = v;
                }
            larga[k] = mn; largaG[k] = g0; largaEp[k] = epocaLarga;
            return mn;
        }

        // [revision 29c, step 2] the lower bound of the 64 m cells i0..i1 x j0..j1 went lower (or changed source): the wide
        // bases within LARGA_CELLE cells are recomputed. Call AFTER writing the new values. Any thread.
        static void SegnaAbbasso(int i0, int j0, int i1, int j1)
        {
            int g = Interlocked.Increment(ref contaAbbassi);
            const int L = OmbraSuolo.LARGA_CELLE;
            int a0 = Math.Max(0, i0 - L), a1 = Math.Min(TG - 1, i1 + L), b0 = Math.Max(0, j0 - L), b1 = Math.Min(TG - 1, j1 + L);
            for (int b = b0; b <= b1; b++)
                for (int a = a0; a <= a1; a++)
                {
                    int k = b * TG + a;
                    // only ever raised: a later, lower stamp written by another thread never hides this one
                    int v = Thread.VolatileRead(ref abbassoT[k]);
                    while (v < g)
                    {
                        int w = Interlocked.CompareExchange(ref abbassoT[k], g, v);
                        if (w == v) break;
                        v = w;
                    }
                }
        }

        // lowest possible terrain height in the rectangle, on the cells of level liv; -infinity = unknown or outside the map
        static float MinSuoloRett(int liv, float x0, float z0, float x1, float z1)
        {
            float meta = TG * TCELLA * 0.5f;
            if (float.IsNaN(x0 + z0 + x1 + z1)) return float.NegativeInfinity;
            // beyond the map there is nothing a ray can land on, and a straight ray that left the (convex) map never comes
            // back: only the part inside counts; a rectangle entirely outside has no terrain (+infinity)
            x0 = Math.Max(x0, -meta); z0 = Math.Max(z0, -meta); x1 = Math.Min(x1, meta - 0.01f); z1 = Math.Min(z1, meta - 0.01f);
            if (x0 > x1 || z0 > z1) return float.PositiveInfinity;
            if (liv == 0 && !(x0 >= fineCx - rFineSuolo && x1 <= fineCx + rFineSuolo && z0 >= fineCz - rFineSuolo && z1 <= fineCz + rFineSuolo)) liv = 1;
            float lato = OmbraSuolo.LatoLivello(liv);
            int n = liv == 0 ? FG : (liv == 1 ? TG : TG4);
            int i0 = Math.Min(n - 1, (int)((x0 + meta) / lato)), i1 = Math.Min(n - 1, (int)((x1 + meta) / lato));
            int j0 = Math.Min(n - 1, (int)((z0 + meta) / lato)), j1 = Math.Min(n - 1, (int)((z1 + meta) / lato));
            float mn = float.PositiveInfinity;
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    float v = liv == 0 ? SuoloF(i, j) : (liv == 1 ? Suolo64(i, j) : Suolo256(i, j));
                    if (!(v > float.NegativeInfinity) || !(v < float.MaxValue)) return float.NegativeInfinity;   // NaN, never computed
                    if (v < mn) mn = v;
                }
            return mn;
        }

        static float SuoloF(int fi, int fj)
        {
            int kf = fj * FG + fi;
            if (occSuolo)
            {
                float v = terrFine[kf];
                if (!float.IsNaN(v)) return v;
            }
            return Riserva(fi >> 2, fj >> 2) ? suoloFine[kf] : float.NegativeInfinity;
        }

        static float Suolo64(int i, int j)
        {
            int k = j * TG + i;
            if (occSuolo)
            {
                float v = terrMin[k];
                if (!float.IsNaN(v)) return v;
            }
            return Riserva(i, j) ? suolo64[k] : float.NegativeInfinity;
        }

        static float Suolo256(int I, int J)
        {
            if (occSuolo)
            {
                float v = terrMin4[J * TG4 + I];
                if (!float.IsNaN(v) && v < float.MaxValue) return v;
            }
            float mn = float.PositiveInfinity;
            for (int j = J * 4; j < Math.Min(TG, J * 4 + 4); j++)
                for (int i = I * 4; i < Math.Min(TG, I * 4 + 4); i++)
                {
                    float v = Suolo64(i, j);
                    if (!(v > float.NegativeInfinity) || !(v < float.MaxValue)) return float.NegativeInfinity;
                    if (v < mn) mn = v;
                }
            return mn;
        }

        // reserve grid of the 64 m cell (i, j): true if available. Computed on request within 1 ms per frame; recomputed
        // when the game modifies the cell (genCella); around the camera also every second (GiroRiserva).
        static bool Riserva(int i, int j)
        {
            int k = j * TG + i;
            int g = Thread.VolatileRead(ref genCella[k]);
            if (suoloOk[k] && suoloGen[k] == g) return true;
            int f = FotogrammaRender();
            if (frameRiserva != f) { frameRiserva = f; ticksRiserva = 0; }
            if (ticksRiserva > Stopwatch.Frequency / 1000)
            {
                suoloIncompleto = true;    // not computed yet: unknown in this frame, the result is not kept
                return false;
            }
            long t0 = Stopwatch.GetTimestamp();
            bool avevaValori = suoloOk[k];
            try { if (CalcolaRiserva(i, j, k, g, avevaValori)) SegnaAbbasso(i, j, i, j); }
            catch (Exception ex)
            {
                Loading.Una("terrain reserve, cell", ex);
                // unreadable: unknown for the whole cell
                for (int n = 0; n < 16; n++) suoloFine[(j * 4 + (n >> 2)) * FG + i * 4 + (n & 3)] = float.NegativeInfinity;
                suolo64[k] = float.NegativeInfinity;
                suoloGen[k] = g; suoloOk[k] = true;
                SegnaAbbasso(i, j, i, j);
            }
            long dt = Stopwatch.GetTimestamp() - t0;
            ticksRiserva += dt;
            tFuoriCampione += dt;   // like the cell rectangles: not a steady-state cost, outside the timer sample (see Fine)
            return true;
        }

        static readonly float[] subRiserva = new float[16];

        // true if confronta and a value went lower than before
        static bool CalcolaRiserva(int i, int j, int k, int g, bool confronta)
        {
            float meta = TG * TCELLA * 0.5f;
            float x0 = -meta + i * TCELLA, x1 = x0 + TCELLA, z0 = -meta + j * TCELLA, z1 = z0 + TCELLA;
            TerrainManager tm = TerrainManager.instance;
            float[] sub = subRiserva;
            for (int n = 0; n < 16; n++) sub[n] = float.MaxValue;
            const int SUB = 16;
            bool ignota = false;
            for (int sz = 0; sz <= SUB && !ignota; sz++)
                for (int sx = 0; sx <= SUB; sx++)
                {
                    float x = x0 + sx * (TCELLA / SUB), z = z0 + sz * (TCELLA / SUB);
                    Vector3 v = new Vector3(x, 0f, z);
                    float hh = tm.SampleDetailHeight(v);
                    if ((sx & 3) == 0 && (sz & 3) == 0)
                    {
                        hh = Mathf.Min(hh, tm.SampleRawHeightSmooth(v));
                        hh = Mathf.Min(hh, tm.SampleFinalHeightSmooth(x / 16f + 540f, z / 16f + 540f) * 0.015625f);
                    }
                    if (float.IsNaN(hh)) { ignota = true; break; }
                    int a1 = Math.Min(sx >> 2, 3), a0 = (sx & 3) == 0 && sx > 0 ? (sx >> 2) - 1 : a1;
                    int b1 = Math.Min(sz >> 2, 3), b0 = (sz & 3) == 0 && sz > 0 ? (sz >> 2) - 1 : b1;
                    for (int b = b0; b <= b1; b++)
                        for (int a = a0; a <= a1; a++)
                            if (hh < sub[b * 4 + a]) sub[b * 4 + a] = hh;
                }
            // networks and buildings that cut the terrain: there the drawn surface is their own model
            float sotto = ignota ? float.NegativeInfinity : PavimentoTagli(x0, z0, x1, z1);
            float mn = float.PositiveInfinity;
            bool giu = false;
            for (int n = 0; n < 16; n++)
            {
                float q = ignota ? float.NegativeInfinity : Math.Min(sub[n], sotto) - 1f;   // 1 m margin, as the occluder
                int kf = (j * 4 + (n >> 2)) * FG + i * 4 + (n & 3);
                if (confronta && !(q >= suoloFine[kf])) giu = true;
                suoloFine[kf] = q;
                if (q < mn) mn = q;
            }
            suolo64[k] = mn;
            suoloGen[k] = g;
            // modified by the game during the calculation: used now, computed again at the next request
            suoloOk[k] = Thread.VolatileRead(ref genCella[k]) == g;
            return giu;
        }

        // lowest point of the networks and buildings that cut the terrain near the cell (+infinity if none; -infinity if
        // one cannot be read). Generous: segment and node boxes widened by RETE_LATO, buildings by their whole diagonal.
        // The game grids hold a segment in the cell of its middle point: 3 cells around (192 m beyond the cell edge) cover
        // segments up to about 450 m long (the occluder looks 2 cells around).
        static float PavimentoTagli(float x0, float z0, float x1, float z1)
        {
            float meta = TG * TCELLA * 0.5f;
            int i = (int)((x0 + meta) / TCELLA), j = (int)((z0 + meta) / TCELLA);
            float ax = x0 - RETE_LATO, bx = x1 + RETE_LATO, az = z0 - RETE_LATO, bz = z1 + RETE_LATO;
            float y = float.PositiveInfinity;
            NetManager nm = NetManager.instance;
            NetSegment[] seg = nm.m_segments.m_buffer;
            NetNode[] nodi = nm.m_nodes.m_buffer;
            ushort[] sg = nm.m_segmentGrid, ng = nm.m_nodeGrid;
            BuildingManager bm = BuildingManager.instance;
            Building[] bb = bm.m_buildings.m_buffer;
            ushort[] bg = bm.m_buildingGrid;
            for (int gz = Math.Max(0, j - 3); gz <= Math.Min(TG - 1, j + 3); gz++)
                for (int gx = Math.Max(0, i - 3); gx <= Math.Min(TG - 1, i + 3); gx++)
                {
                    int c = gz * TG + gx;
                    ushort s = sg[c];
                    int guardia = 0;
                    while (s != 0 && guardia++ < 65536)
                    {
                        NetInfo ni = seg[s].Info;
                        if (ni != null && ni.m_clipTerrain)
                        {
                            Bounds b = seg[s].m_bounds;
                            if (b.max.x >= ax && b.min.x <= bx && b.max.z >= az && b.min.z <= bz)
                                y = Math.Min(y, Finito(b.min.y) ? b.min.y - RETE_SOTTO : float.NegativeInfinity);
                        }
                        s = seg[s].m_nextGridSegment;
                    }
                    ushort nd = ng[c];
                    guardia = 0;
                    while (nd != 0 && guardia++ < 65536)
                    {
                        // the game cuts the terrain of a junction for each attached segment whose network cuts it (as TagliaTerreno)
                        NetInfo nin = nodi[nd].Info;
                        bool taglia = nin != null && nin.m_clipTerrain;
                        float mh = nin != null && nin.m_clipTerrain && Finito(nin.m_minHeight) ? Math.Min(0f, nin.m_minHeight) : 0f;
                        for (int q = 0; q < 8; q++)
                        {
                            ushort sq = nodi[nd].GetSegment(q);
                            if (sq == 0 || sq >= seg.Length) continue;
                            NetInfo si = seg[sq].Info;
                            if (si == null || !si.m_clipTerrain) continue;
                            taglia = true;
                            if (Finito(si.m_minHeight) && si.m_minHeight < mh) mh = si.m_minHeight;
                        }
                        if (taglia)
                        {
                            Bounds b = nodi[nd].m_bounds;
                            Vector3 p = nodi[nd].m_position;
                            float r = 64f;   // around the node, or its own box (corners of the junction)
                            if ((p.x + r >= ax && p.x - r <= bx && p.z + r >= az && p.z - r <= bz)
                                || (b.max.x >= ax && b.min.x <= bx && b.max.z >= az && b.min.z <= bz))
                                y = Math.Min(y, Finito(b.min.y) && Finito(p.y) ? Math.Min(b.min.y, p.y + mh) - RETE_SOTTO - 1f : float.NegativeInfinity);
                        }
                        nd = nodi[nd].m_nextGridNode;
                    }
                    ushort kb = bg[c];
                    guardia = 0;
                    while (kb != 0 && guardia++ < 65536)
                    {
                        BuildingInfo bi = bb[kb].Info;
                        if (bi != null && bi.m_clipTerrain)
                        {
                            Vector3 p = bb[kb].m_position;
                            float r = Mathf.Max(bi.m_cellWidth, bi.m_cellLength) * 8f * 1.5f + 8f + Math.Abs(SpostamentoLotto(bi, bb[kb].m_length));   // [revision 36]
                            if (p.x + r >= ax && p.x - r <= bx && p.z + r >= az && p.z - r <= bz)
                            {
                                BuildingInfoGen gi = bi.m_generatedInfo;
                                float fondo = (object)gi != null && Finito(gi.m_min.y) && Finito(p.y) ? p.y + Math.Min(0f, gi.m_min.y) - 1f : float.NegativeInfinity;
                                y = Math.Min(y, fondo);
                            }
                        }
                        kb = bb[kb].m_nextGridBuilding;
                    }
                }
            AbbassaFondo(y);   // see FondoSuolo
            return y;
        }

        static bool CilindroNasconde(float cx, float cyc, float cz, float y0, float y1, float rho, float incerto, float raggio, bool ombra)
        {
            if (inCella || diagFrame) return false;
            if (!(y0 <= y1)) return false;
            float R = rho + incerto;
            if (ombra && ombreAttive)
            {
                // [revision 29c, step 2] first the wide base (one array read, OmbraSuolo.LARGA_R): lower than the exact one,
                // so a hidden result is sound; only if it does not hide, the exact base (as in step 1)
                float bl = BaseLarga(cx, cz, R);
                if (bl > float.NegativeInfinity && CilindroCorpo(cx, cyc, cz, bl < y0 ? bl : y0, y1, R, incerto, raggio, ombra, true, false)) return true;
                // [revision 29c] the shadow base of the full check, on the square around the cylinder: the cylinder goes down
                // to it (it contains the box and every shadow point). Unknown or too long: the full check decides
                float bs = BaseSuolo(cx - R, cz - R, cx + R, cz + R, y0, y1);
                if (!(bs > float.NegativeInfinity)) return false;
                if (bs < y0) y0 = bs;
                return CilindroCorpo(cx, cyc, cz, y0, y1, R, incerto, raggio, ombra, false, bl > float.NegativeInfinity);
            }
            return CilindroCorpo(cx, cyc, cz, y0, y1, R, incerto, raggio, ombra, false, false);
        }

        // the cylinder test proper, with the base y0 already chosen. larga = base from BaseLarga, valid only with a shadow
        // shorter than OMBRA_MAX at any distance (OmbraSuolo.LARGA_R); seconda = second try of the same object (not counted again)
        static bool CilindroCorpo(float cx, float cyc, float cz, float y0, float y1, float R, float incerto, float raggio, bool ombra, bool larga, bool seconda)
        {
            if (ombra && (ombreAttive || ombreIgnote))
            {
                if (ombreIgnote) return false;   // light not recognized: the result depends on the distance, the full check decides
                if (ombraX != luceX || ombraZ != luceZ) { luceX = ombraX; luceZ = ombraZ; luceLung = Mathf.Sqrt(ombraX * ombraX + ombraZ * ombraZ); }
                float lo = (y1 - y0) * luceLung;
                if (larga && !(lo < OMBRA_MAX - 0.01f)) return false;   // the wide base bounds the shadow only below OMBRA_MAX
                // the full check ignores the shadow only if distance - radius - shadow > shadow distance
                float lim = distOmbre + lo + raggio + incerto + 0.01f;
                float dx = cx - camL.x, dy = cyc - camL.y, dz = cz - camL.z;
                if (!(lim < 0f) && !(dx * dx + dy * dy + dz * dz > lim * lim))
                {
                    if (!(lo < OMBRA_MAX - 0.01f)) return false;   // truncated shadow: the result would be 2, not 1
                    R += lo * 1.0001f;
                }
            }
            float[] m = vpL;
            if (!normeVp)
            {
                // norms of the horizontal part (x, z) of the matrix rows and of the planes of the view pyramid
                // widened by 3% (the same as FuoriVista: X - 1.03 w > 0 etc.), a hair generous
                float k = 1.03f, ax, az;
                normaX = Mathf.Sqrt(m[0] * m[0] + m[2] * m[2]) * 1.0001f;
                normaY = Mathf.Sqrt(m[4] * m[4] + m[6] * m[6]) * 1.0001f;
                normaW = Mathf.Sqrt(m[12] * m[12] + m[14] * m[14]) * 1.0001f;
                ax = m[0] - k * m[12]; az = m[2] - k * m[14]; normaDx = Mathf.Sqrt(ax * ax + az * az) * 1.0001f;
                ax = m[0] + k * m[12]; az = m[2] + k * m[14]; normaSx = Mathf.Sqrt(ax * ax + az * az) * 1.0001f;
                ax = m[4] - k * m[12]; az = m[6] - k * m[14]; normaSu = Mathf.Sqrt(ax * ax + az * az) * 1.0001f;
                ax = m[4] + k * m[12]; az = m[6] + k * m[14]; normaGiu = Mathf.Sqrt(ax * ax + az * az) * 1.0001f;
                normeVp = true;
            }
            if (!seconda) cilindriProvati++;
            // the two centers of the bases: (cx, y0, cz) and (cx, y1, cz)
            float h = y1 - y0;
            float wA = m[12] * cx + m[13] * y0 + m[14] * cz + m[15], wB = wA + m[13] * h;
            float xA = m[0] * cx + m[1] * y0 + m[2] * cz + m[3], xB = xA + m[1] * h;
            float yA = m[4] * cx + m[5] * y0 + m[6] * cz + m[7], yB = yA + m[5] * h;
            float wlo = wA < wB ? wA : wB, whi = wA < wB ? wB : wA;
            float xlo = xA < xB ? xA : xB, xhi = xA < xB ? xB : xA;
            float ylo = yA < yB ? yA : yB, yhi = yA < yB ? yB : yA;
            // the whole cylinder outside the same plane: the plane value is linear, its minimum lies on one
            // of the two bases, minus radius x norm (computed on the two centers, a hair generous: 1e-3 of the value)
            float fA, fB, f;
            fA = xA - wA * 1.03f; fB = xB - wB * 1.03f; f = fA < fB ? fA : fB; bool fuori = f > R * normaDx + 0.001f * (f < 0f ? -f : f) + 0.001f;
            if (!fuori) { fA = -xA - wA * 1.03f; fB = -xB - wB * 1.03f; f = fA < fB ? fA : fB; fuori = f > R * normaSx + 0.001f * (f < 0f ? -f : f) + 0.001f; }
            if (!fuori) { fA = yA - wA * 1.03f; fB = yB - wB * 1.03f; f = fA < fB ? fA : fB; fuori = f > R * normaSu + 0.001f * (f < 0f ? -f : f) + 0.001f; }
            if (!fuori) { fA = -yA - wA * 1.03f; fB = -yB - wB * 1.03f; f = fA < fB ? fA : fB; fuori = f > R * normaGiu + 0.001f * (f < 0f ? -f : f) + 0.001f; }
            float rw = R * normaW;
            if (!fuori) fuori = -whi > rw + 0.001f;
            if (fuori)
            {
                vcx = cx; vcy = cyc; vcz = cz; vrag = raggio;
                ultimoFuori = true;
                fuoriVista++;
                cilindriUsati++;
                return true;
            }
            float wmin = wlo - rw;
            float vicino = wmin - (modo == 1 ? 0.05f : 0.1f);
            if (!(vicino >= OccCore.NEAR)) return false;
            float rx = R * normaX, ry = R * normaY;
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
            if (!OccCore.TestRettangolo(pirL, pirMinL, livW, px0, px1, py0, py1, vicino)) return false;
            vcx = cx; vcy = cyc; vcz = cz; vrag = raggio;
            ultimoFuori = false;
            UnisciRett(px0, py0, px1, py1);
            cilindriUsati++;
            return true;
        }

        static int CellaRiquadro(float x0, float y0, float z0, float x1, float y1, float z1)
        {
            if (!celleIniziate)
            {
                for (int i = 0; i < NC * NC; i++) { cellaVerCalc[i] = -1; cellaFrame[i] = 0; }
                celleIniziate = true;
            }
            if (x1 - x0 > 160f || z1 - z0 > 160f || float.IsNaN(x0 + x1 + z0 + z1)) return 0;
            int ci = (int)((x0 + x1) * 0.5f / 64f + 135f), cj = (int)((z0 + z1) * 0.5f / 64f + 135f);
            if (ci < 0 || cj < 0 || ci >= NC || cj >= NC) return 0;
            int c = cj * NC + ci;
            int gc = (cj / 6) * NG + ci / 6;
            if (cellaFrame[c] != versioneVista || !ValidoLocale(cellaStampa[c], cellaRett[c], gc))
            {
                int g = gc;
                int ver = Thread.VolatileRead(ref areaVer[g]);
                if (cellaVerCalc[c] != ver)
                {
                    int f = FotogrammaRender();
                    if (frameBudgetAree != f) { frameBudgetAree = f; ticksAreeFrame = 0; }
                    if (ticksAreeFrame > Stopwatch.Frequency / 333) return 0;   // ~3 ms per frame for the rectangles
                    long tc = Stopwatch.GetTimestamp();
                    int n;
                    bool ok = false;
                    // [revision 5] the cell rectangle goes through all the segments of the cell: no memory of the current segment
                    int memoPrima = memoPer; memoPer = 0;
                    try { ok = CalcolaContenuto(ci, cj, 1, -1, out n); } catch (Exception ex) { Loading.Una("content of a cell", ex); ok = false; n = 0; }
                    memoPer = memoPrima;
                    ticksAreeFrame += Stopwatch.GetTimestamp() - tc;
                    int k0 = c * 6;
                    // unreadable content (object without a model...): the cell is not used, and it is NOT retried at every object
                    // and at every frame (it cost up to 3 ms per frame, forever): only when the square changes
                    cellaVuota[c] = n == 0 || !ok;
                    if (ok && n > 0)
                    {
                        // the shadow falls down to the terrain: the bottom goes down to the lowest terrain of the cell (5 points)
                        try
                        {
                            TerrainManager tm = TerrainManager.instance;
                            float bx = (ci - 135) * 64f, bz = (cj - 135) * 64f;
                            float tmin = Mathf.Min(Mathf.Min(tm.SampleRawHeightSmooth(new Vector3(bx, 0f, bz)), tm.SampleRawHeightSmooth(new Vector3(bx + 64f, 0f, bz))),
                                Mathf.Min(Mathf.Min(tm.SampleRawHeightSmooth(new Vector3(bx, 0f, bz + 64f)), tm.SampleRawHeightSmooth(new Vector3(bx + 64f, 0f, bz + 64f))), tm.SampleRawHeightSmooth(new Vector3(bx + 32f, 0f, bz + 32f))));
                            if (tmin - 2f < amny) amny = tmin - 2f;
                        }
                        catch (Exception) { }
                        cellaB[k0] = amnx; cellaB[k0 + 1] = amny; cellaB[k0 + 2] = amnz; cellaB[k0 + 3] = amxx; cellaB[k0 + 4] = amxy; cellaB[k0 + 5] = amxz;
                    }
                    cellaVerCalc[c] = ver;
                    tFuoriCampione += Stopwatch.GetTimestamp() - tc;   // [revision 3] outside the timer sample (see Fine)
                }
                byte es = 0;
                if (!cellaVuota[c])
                {
                    int k = c * 6;
                    for (int i = 0; i < 24; i++) ptsSalvati[i] = pts[i];
                    float sx = vcx, sy = vcy, sz = vcz, sr = vrag;
                    float bx0 = cellaB[k], by0 = cellaB[k + 1], bz0 = cellaB[k + 2], bx1 = cellaB[k + 3], by1 = cellaB[k + 4], bz1 = cellaB[k + 5];
                    PuntiAABB(bx0, by0, bz0, bx1, by1, bz1);
                    int sr0 = rx0, sr1 = ry0, sr2 = rx1, sr3 = ry1;
                    AzzeraRett();
                    inCella = true;
                    try
                    {
                        float rr = 0.5f * Mathf.Sqrt((bx1 - bx0) * (bx1 - bx0) + (by1 - by0) * (by1 - by0) + (bz1 - bz0) * (bz1 - bz0));
                        es = (byte)Valuta(true, (bx0 + bx1) * 0.5f, (by0 + by1) * 0.5f, (bz0 + bz1) * 0.5f, rr, by0);
                        cellaFuori[c] = ultimoFuori;
                    }
                    finally { inCella = false; }
                    cellaRett[c] = cellaFuori[c] ? -1 : RettImpaccato();
                    rx0 = sr0; ry0 = sr1; rx1 = sr2; ry1 = sr3;
                    for (int i = 0; i < 24; i++) pts[i] = ptsSalvati[i];
                    vcx = sx; vcy = sy; vcz = sz; vrag = sr;
                    celleProvate++;
                }
                cellaEsito[c] = es;
                cellaFrame[c] = versioneVista;
                cellaStampa[c] = stampaL;   // [fable] stamp of the BUFFER with which the cell was tested (like Ricorda), not the current one
            }
            if (cellaEsito[c] != 1) return 0;
            int kb = c * 6;
            if (x0 >= cellaB[kb] && y0 >= cellaB[kb + 1] && z0 >= cellaB[kb + 2] && x1 <= cellaB[kb + 3] && y1 <= cellaB[kb + 4] && z1 <= cellaB[kb + 5])
            {
                celleUsate++;
                ultimoFuori = cellaFuori[c];
                UnisciRettImpaccato(cellaRett[c]);
                return 1;
            }
            ultimoFuori = false;
            return 0;
        }

        static int Valuta(bool ombra, float cx, float cy, float cz, float raggio, float baseOmbra)
        {
            vcx = cx; vcy = cy; vcz = cz; vrag = raggio;
            ultimoFuori = false;
            bool cellaFatta = saltaCella;   // [revision 6] the cell test has already been done by the caller (CellaNasconde)
            saltaCella = false;
            if (!cellaFatta && !inCella && Settings.OccCategoria[CAT_AREE])
            {
                if (ProvaCella() == 1) return 1;
                ultimoFuori = false;   // the (nested) cell test may have left it on
            }
            diagRw = -1;
            if (FuoriVistaProietta()) return ValutaFuori(ombra, cx, cy, cz, raggio, baseOmbra);
            if (prDietro) { motivo = MV_DIETRO; return 0; }
            float cW = prMinW, cX0 = prMnx, cX1 = prMxx, cY0 = prMny, cY1 = prMxy;   // rectangle of the body
            if (!TestProiettati(cW, cX0, cX1, cY0, cY1)) return 0;
            if (!ombra || !(ombreAttive || ombreIgnote)) return 1;
            float dx = cx - camL.x, dy = cy - camL.y, dz = cz - camL.z;
            float dist = Mathf.Sqrt(dx * dx + dy * dy + dz * dz) - raggio;
            if (ombreIgnote) return dist > distOmbre ? 1 : 2;
            baseOmbra = BaseValuta(baseOmbra);   // [revision 29c] only now: the body is covered and the shadow decides
            // Unity draws the shadow of an object beyond the shadow distance if the shadow falls inside: its length counts
            float ymin = float.MaxValue, ymax = float.MinValue;
            for (int v = 0; v < 8; v++) { float y = pts[v * 3 + 1]; if (y < ymin) ymin = y; if (y > ymax) ymax = y; }
            if (!float.IsNaN(baseOmbra) && baseOmbra < ymin) ymin = baseOmbra;
            float lungOmbra = (ymax - ymin) * Mathf.Sqrt(ombraX * ombraX + ombraZ * ombraZ);
            if (dist - lungOmbra > distOmbre) return 1;
            AggiungiOmbra(baseOmbra);
            // [revision 5] body + shadow: only the 8 shadow points are projected and merged with the rectangle of the body
            // already computed (before all 16 were reprojected)
            float oW, oX0, oX1, oY0, oY1;
            if (!OccCore.Proietta(vpL, W, H, pts, 8, 16, out oW, out oX0, out oX1, out oY0, out oY1)) { motivo = MV_DIETRO; return 2; }
            if (cW < oW) oW = cW;
            if (cX0 < oX0) oX0 = cX0; if (cX1 > oX1) oX1 = cX1;
            if (cY0 < oY0) oY0 = cY0; if (cY1 > oY1) oY1 = cY1;
            if (!TestProiettati(oW, oX0, oX1, oY0, oY1)) return 2;
            return ombraTroncata ? 2 : 1;   // shadow longer than what was checked: at least the shadow is drawn
        }

        // records the result: true if the object must be skipped entirely; soloOmbra = only the shadow must be drawn
        static bool Esito(int cat, int r, bool ombraPossibile, out bool soloOmbraOut)
        {
            soloOmbraOut = false;
            testati[cat]++;
            fTest++;
            if (r == 0) { NotaMotivo(cat, motivo); return false; }
            if (r == 2) NotaMotivo(cat, MV_OMBRA);
            bool fuori = r == 1 && ultimoFuori;
            occlusi[cat]++;
            if (!fuori) fCoperti++; else fFuori++;
            if (!Settings.OcclusioneReale || !Settings.OccCategoria[cat]) return false;
            // saving: only what is really not drawn (hidden, or reduced to shadow only)
            if (r == 1) { fVeri++; nascosti[cat]++; if (dentroGestore) fSaltatiIn++; return true; }
            if (ombraPossibile && Settings.SoloOmbra) { fVeri++; soloOmbra[cat]++; soloOmbraOut = true; }
            return false;
        }

        // ---- recently visible objects: for a few frames they are drawn without checking them again.
        // Table with collisions allowed: in the worst case an object is drawn without a check (always safe).
        const int CACHE_BIT = 20;
        // [revision 5] PACKED MEMORY. Before there were 7 parallel tables of a million entries (cacheVis, versioneVis,
        // chiaveNasc, versioneNasc, stampaNasc, rettNasc, gruppoNasc: 26 MB in total): every remembered object read
        // from 2 to 7 scattered memory locations (up to 7 "cache misses"). Now one 32-byte entry per object: everything
        // needed is in the same cache line (Mono's large arrays start 32 bytes from a page
        // boundary: a 32-byte entry never straddles two lines).
        // At the end of the table: 4 DIRECT-index zones of 65536 entries for numbered objects (buildings, segments,
        // nodes, segment surfaces): no hash to compute and no collision among them or with props.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct Mem
        {
            public int vis;       // visible until this frame (formerly cacheVis)
            public int verVis;    // camera version for which the long window applies (formerly versioneVis)
            public int verNasc;   // view version in which it was remembered hidden (formerly versioneNasc)
            public int chiave;    // second hash of the hidden object (formerly chiaveNasc)
            public int stampa;    // stamp of the buffer with which it was tested (formerly stampaNasc)
            public int rett;      // rectangle on screen in tiles (formerly rettNasc)
            public int gruppo;    // 384 m square (formerly gruppoNasc)
            public int riserva;   // brings the entry to 32 bytes
        }
        const int MEM_DIRETTI = 1 << CACHE_BIT;
        static Mem[] mem = new Mem[MEM_DIRETTI + 4 * 65536];
        static int frameCorrente;
        // [revision 6] MEMORY WITH A MOVING CAMERA. While the camera moves the view version changes at
        // every frame: the hidden-object memory cannot answer (it applies only to the very same view) but
        // it still cost, for every object, one read and one write at a random point of a 40 MB table.
        // - vistaCambiataFrame = frame in which the view version changed. In that frame hidden objects are not
        //   looked up (no entry can have the version just born) and not written (at the next frame, if the
        //   view changes again, they would be useless; if the camera has stopped, the first still frame does the
        //   full checks and remembers them: the memory answers from the second). Skipping the memory never changes a
        //   result: the full check is done in its place.
        // - visBit = one bit per entry: on if the entry carries a "recently visible" window. It fits in 160 KB (it stays
        //   in the processor cache): for hidden objects, i.e. almost all, the bit is off and the large table
        //   is not touched. Bit off = vis and verVis at zero (the bit is turned on every time vis is written and
        //   turned off only by clearing the entry); bit on = the entry is read as before.
        static int vistaCambiataFrame = -1;
        static byte[] visBit = new byte[(MEM_DIRETTI + 4 * 65536) >> 3];

        // numbered objects (type 1 = buildings, 2 = segments, 3 = nodes, 4 = segment surfaces): direct entry
        static int SlotId(int tipo, int id)
        {
            chiaveUltima = 1;
            AzzeraRett();
            return MEM_DIRETTI + ((tipo - 1) << 16) + (id & 65535);
        }

        static int Slot(int a, int b, int c, int d)
        {
            uint h = (uint)a * 0x9E3779B1u ^ (uint)b * 0x85EBCA77u ^ (uint)c * 0xC2B2AE3Du ^ (uint)d * 0x27D4EB2Fu;
            h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12;
            // independent second hash: identifies the object in the hidden-object memory (the slot alone can collide)
            uint k = (uint)a * 0x7FEB352Du ^ (uint)b * 0x846CA68Bu ^ (uint)c * 0x9E3779B9u ^ (uint)d * 0x632BE5ABu;
            k ^= k >> 16; k *= 0x45D9F3Bu; k ^= k >> 16;
            chiaveUltima = (int)(k | 1u);
            AzzeraRett();
            return (int)(h >> (32 - CACHE_BIT));
        }

        // ---- memory of HIDDEN objects with a still camera. With camera, light, settings and world identical to when a
        // fixed object turned out hidden, the result cannot change: it is not checked again. Any movement of the
        // camera (even minimal), a change to buildings/roads/props/trees or to the terrain, a change of light or of
        // settings change the "view version" and the memory empties by itself.
        static int chiaveUltima;
        static int versioneVista = 1;
        static int versioneCam = 1;   // like versioneVista, but it does not change with the light (applies to "recently visible" objects)
        static Vector3 vvPos, vvFwd;
        static float vvPx, vvPy, vvOx, vvOz, vvDist, vvPianta, vvAltezza;
        static bool vvOmbre, vvIgnote, vvNotte, vvTerreno;
        static int vvRis;
        static long nascostiRicordati;

        // ---- LOCAL world changes. The game signals the 384 m square that changes (RenderManager.UpdateGroup);
        // the problem icons alone do not count. The square (tall from -100 to 4000 m) is projected on screen and the
        // 32-pixel tiles it covers are marked: an object remembered as hidden must be checked again only if its
        // rectangle on screen touches a tile changed after it was remembered, or if its square
        // changed. A removed occluder, in fact, uncovers only what was behind it on screen.
        const int TILE = 32;
        static int[] mattStampa = new int[64 * 64];
        static int[] gruppoStampa = new int[NG * NG];
        static int[] gruppoCambiato = new int[NG * NG];
        static int cambiTotali, cambiVisti, stampa = 1, cambiSchermo;
        // stamp of the changes already included in a buffer: stampaS = calculation in progress, stampaL = buffer read. An object
        // remembered as hidden stays valid until a change with a stamp HIGHER than that of the buffer with which it was tested
        // arrives in its rectangle (or square). Before it was remembered with the current stamp and discarded with ">=": the area
        // of the last change (projected 4 km tall, at street level almost the whole screen) stayed discarded forever,
        // until the next change, and with a still camera the hidden-object memory almost never triggered.
        static int stampaS, stampaL;
        static long riusiLog, calcoliLog, cambiLogPrima, visteLog, schermoLogPrima, timbriLogPrima;
        [ThreadStatic] public static bool SoloNotifiche;
        static int rx0, ry0, rx1, ry1;   // rectangle (buffer pixels) of the current object

        static void AzzeraRett() { rx0 = int.MaxValue; ry0 = int.MaxValue; rx1 = int.MinValue; ry1 = int.MinValue; }
        static void UnisciRett(int x0, int y0, int x1, int y1)
        {
            if (x0 < rx0) rx0 = x0; if (y0 < ry0) ry0 = y0; if (x1 > rx1) rx1 = x1; if (y1 > ry1) ry1 = y1;
        }
        static void UnisciRettImpaccato(int r)
        {
            if (r == -1) return;
            UnisciRett((r & 255) * TILE, ((r >> 8) & 255) * TILE, ((r >> 16) & 255) * TILE, ((r >> 24) & 255) * TILE);
        }
        // current rectangle in tiles, packed; -1 = none (all outside the screen)
        static int RettImpaccato()
        {
            if (rx1 < rx0) return -1;
            int tw = (W + TILE - 1) / TILE, th = (H + TILE - 1) / TILE;
            int a = Mathf.Clamp(rx0 / TILE, 0, tw - 1), b = Mathf.Clamp(ry0 / TILE, 0, th - 1);
            int c = Mathf.Clamp(rx1 / TILE, 0, tw - 1), d = Mathf.Clamp(ry1 / TILE, 0, th - 1);
            return a | (b << 8) | (c << 16) | (d << 24);
        }

        static bool ValidoLocale(int st, int rett, int g)
        {
            // [revision 5] no world change after the buffer with which the object was tested: all the stamps
            // written (squares and tiles) are at most "stampa", so none can exceed st. This is the normal case
            // with a still camera: one comparison instead of the loop over the tiles (up to 16 x 9).
            if (st >= stampa) return true;
            if (g >= 0 && g < NG * NG && gruppoStampa[g] > st) return false;
            if (rett == -1) return true;
            int tw = (W + TILE - 1) / TILE;
            int a = rett & 255, b = (rett >> 8) & 255, c = (rett >> 16) & 255, d = (rett >> 24) & 255;
            for (int y = b; y <= d; y++) for (int x = a; x <= c; x++) if (mattStampa[y * tw + x] > st) return false;
            return true;
        }

        static int GruppoDi(float x, float z)
        {
            int gx = (int)((x + 8640f) / 384f), gz = (int)((z + 8640f) / 384f);
            if (gx < 0 || gz < 0 || gx >= NG || gz >= NG) return -1;
            return gz * NG + gx;
        }

        public static void SegnaGruppoCambiato(int g)
        {
            if (g < 0 || g >= NG * NG) return;
            Interlocked.Exchange(ref gruppoCambiato[g], 1);
            Interlocked.Increment(ref cambiTotali);
        }

        static void ElaboraCambi(bool schermoIntero)
        {
            int ct = Thread.VolatileRead(ref cambiTotali);
            if (ct == cambiVisti) return;
            cambiVisti = ct;
            stampa++;
            int tw = (W + TILE - 1) / TILE, th = (H + TILE - 1) / TILE;
            for (int g = 0; g < NG * NG; g++)
            {
                if (Interlocked.Exchange(ref gruppoCambiato[g], 0) == 0) continue;
                // also the neighboring squares: an object is registered in the square of its center, but its pieces can
                // stick out into the neighbors (long roads, large buildings)
                int gxx = g % NG, gzz = g / NG;
                for (int zz = Math.Max(0, gzz - 1); zz <= Math.Min(NG - 1, gzz + 1); zz++)
                    for (int xx = Math.Max(0, gxx - 1); xx <= Math.Min(NG - 1, gxx + 1); xx++) gruppoStampa[zz * NG + xx] = stampa;
                float x0 = gxx * 384f - 8640f, z0 = gzz * 384f - 8640f;
                PuntiAABB(x0 - 200f, -100f, z0 - 200f, x0 + 584f, 4000f, z0 + 584f);
                float minW, mnx, mxx, mny, mxy;
                int a = 0, b = 0, c = tw - 1, d = th - 1;
                if (!schermoIntero && OccCore.Proietta(vpL, W, H, pts, 8, out minW, out mnx, out mxx, out mny, out mxy))
                {
                    if (mxx < 0f || mxy < 0f || mnx >= W || mny >= H) continue;   // all outside the screen
                    a = Mathf.Clamp((int)Math.Floor(mnx - 1f) / TILE, 0, tw - 1); b = Mathf.Clamp((int)Math.Floor(mny - 1f) / TILE, 0, th - 1);
                    c = Mathf.Clamp((int)Math.Ceiling(mxx + 1f) / TILE, 0, tw - 1); d = Mathf.Clamp((int)Math.Ceiling(mxy + 1f) / TILE, 0, th - 1);
                }
                for (int y = b; y <= d; y++) for (int x = a; x <= c; x++) mattStampa[y * tw + x] = stampa;
                cambiSchermo++;   // a change visible on screen: the buffer must be recomputed
            }
            // [revision 9] PO occluders removed (moved, modified, deleted, hidden, out of the draw
            // distance): a removed occluder uncovers only what was behind it ON SCREEN, so only the
            // tiles covered by its sphere are marked (no 384 m square: the objects of that square have not changed)
            if (poTutto || poSfere.Count > 0)
            {
                bool tutto = poTutto || schermoIntero;
                int ns = tutto ? 1 : poSfere.Count / 4;
                for (int i = 0; i < ns; i++)
                {
                    int a = 0, b = 0, c = tw - 1, d = th - 1;
                    if (!tutto)
                    {
                        float sx = poSfere[i * 4], sy = poSfere[i * 4 + 1], sz = poSfere[i * 4 + 2], sr = poSfere[i * 4 + 3];
                        // entirely behind the camera: it uncovers nothing on screen
                        if (vpL[12] * sx + vpL[13] * sy + vpL[14] * sz + vpL[15] + sr * 1.01f * (float)Math.Sqrt(vpL[12] * vpL[12] + vpL[13] * vpL[13] + vpL[14] * vpL[14]) < OccCore.NEAR) continue;
                        PuntiAABB(sx - sr, sy - sr, sz - sr, sx + sr, sy + sr, sz + sr);
                        float minW, mnx, mxx, mny, mxy;
                        if (OccCore.Proietta(vpL, W, H, pts, 8, out minW, out mnx, out mxx, out mny, out mxy))
                        {
                            if (mxx < 0f || mxy < 0f || mnx >= W || mny >= H) continue;   // all outside the screen
                            a = Mathf.Clamp((int)Math.Floor(mnx - 1f) / TILE, 0, tw - 1); b = Mathf.Clamp((int)Math.Floor(mny - 1f) / TILE, 0, th - 1);
                            c = Mathf.Clamp((int)Math.Ceiling(mxx + 1f) / TILE, 0, tw - 1); d = Mathf.Clamp((int)Math.Ceiling(mxy + 1f) / TILE, 0, th - 1);
                        }
                    }
                    for (int y = b; y <= d; y++) for (int x = a; x <= c; x++) mattStampa[y * tw + x] = stampa;
                    cambiSchermo++;
                }
                poSfere.Clear(); poTutto = false;
            }
        }

        static void AggiornaVersioneVista()
        {
            // same tolerances as CameraFerma (see TOLL_POS2)
            // [revision 3] camera and buffer settings on one side, light on the other. With the day/night cycle
            // on and the simulation running the sun moves at every frame: the view version kept
            // changing and with a still camera no memory applied anymore. For VISIBLE objects the light does not matter
            // (continuing to draw them is always safe): their long window follows versioneCam, which the light does not touch.
            bool cambioCam = (camL - vvPos).sqrMagnitude > TOLL_POS2 || (fwdL - vvFwd).sqrMagnitude > TOLL_DIR2
                || projXL != vvPx || projYL != vvPy || nearL != vvNear
                || Settings.OstacoliPianta != vvPianta || Settings.OstacoliAltezza != vvAltezza
                || Settings.RisoluzioneOcclusione != vvRis || Settings.TerrenoOstacolo != vvTerreno;
            bool cambio = cambioCam
                || ombraX != vvOx || ombraZ != vvOz || distOmbre != vvDist || ombreAttive != vvOmbre || ombreIgnote != vvIgnote || notte != vvNotte;
            if (cambioCam) { versioneCam++; if (versioneCam == 0) versioneCam = 1; }
            if (cambio)
            {
                versioneVista++;
                if (versioneVista == 0) versioneVista = 1;
                vvPos = camL; vvFwd = fwdL; vvPx = projXL; vvPy = projYL; vvNear = nearL;
                vvOx = ombraX; vvOz = ombraZ; vvDist = distOmbre; vvOmbre = ombreAttive; vvIgnote = ombreIgnote; vvNotte = notte;
                vvPianta = Settings.OstacoliPianta; vvAltezza = Settings.OstacoliAltezza;
                vvRis = Settings.RisoluzioneOcclusione; vvTerreno = Settings.TerrenoOstacolo;
                vistaCambiataFrame = frameModo;   // [revision 6] in this frame the hidden-object memory is not needed
                visteLog++;
            }
            ElaboraCambi(false);
        }

        // true = the object (that of the last Slot) is remembered as hidden in this same view: it is counted and must be skipped
        static bool NascostoFermo(int slot, int cat)
        {
            if (vistaCambiataFrame == frameCorrente) return false;   // [revision 6] view just changed: nothing to find
            Mem[] t = mem;
            if (t[slot].verNasc != versioneVista || t[slot].chiave != chiaveUltima) return false;
            int rett = t[slot].rett;
            if (!ValidoLocale(t[slot].stampa, rett, t[slot].gruppo)) { t[slot].verNasc = 0; return false; }
            testati[cat]++; fTest++; occlusi[cat]++;
            if (rett != -1) fCoperti++; else fFuori++;   // out of view: counts only in the timed calculation
            nascostiRicordati++;   // [fable] counted also in measurement only / category off: it tells whether the memory triggers
            if (!Settings.OcclusioneReale || !Settings.OccCategoria[cat]) return false;
            fVeri++; if (dentroGestore) fSaltatiIn++;
            nascosti[cat]++;
            return true;
        }

        static int SlotPos(int cat, Vector3 p, int extra)
        {
            return Slot(cat * 7919 + extra, (int)(p.x * 8f), (int)(p.y * 8f), (int)(p.z * 8f));
        }

        static bool VisibileDaPoco(int slot, int cat)
        {
            // recently visible; or, with a still camera (same view version), visible in the last 45-76
            // frames: it stays visible (at worst a newly built occluder is not discovered immediately)
            if (VistoDaPoco(slot))
            { saltatiCache[cat]++; fTest++; NotaMotivo(cat, MV_CACHE); return true; }
            return false;
        }

        // [revision 3] with a still camera the window is no longer 60 frames for all but between 45 and 76 depending on
        // the object: with the same duration for all, the visible objects (all checked together as soon as the camera
        // stops) went back to the full check all in the same few frames, every ~65: a periodic spike
        // of checks (stutter, and an automatic pause that could trigger wrongly on that window of 8 frames).
        static bool VistoDaPoco(int slot)
        {
            if (diagFrame) return false;   // list frame: everything checked again (see diagFrame)
            if ((visBit[slot >> 3] & (1 << (slot & 7))) == 0) return false;   // [revision 6] no window in this entry
            int v = mem[slot].vis;
            return v >= frameCorrente || (mem[slot].verVis == versioneCam && v + 45 + ((slot >> 2) & 31) >= frameCorrente);
        }

        static void Ricorda(int slot, int r)
        {
            // a visible object is redrawn without rechecking for a few frames (always safe: at worst it is
            // drawn a little longer). From far away visibility changes slowly: up to 12 extra frames beyond 3 km.
            Mem[] t = mem;
            int bi = slot >> 3, bm = 1 << (slot & 7);
            if (r != 0)
            {
                // [revision 6] the "visible" window is reset only if present (bit on); with the view changed in
                // this frame the hidden entry is not written (see vistaCambiataFrame)
                if ((visBit[bi] & bm) != 0) { visBit[bi] = (byte)(visBit[bi] & ~bm); t[slot].vis = 0; t[slot].verVis = 0; }
                if (vistaCambiataFrame == frameCorrente) return;
                if (r == 1)
                {
                    t[slot].chiave = chiaveUltima; t[slot].verNasc = versioneVista;
                    t[slot].stampa = stampaL; t[slot].rett = RettImpaccato(); t[slot].gruppo = (short)GruppoDi(vcx, vcz);
                }
                else t[slot].verNasc = 0;
                return;
            }
            visBit[bi] = (byte)(visBit[bi] | bm);
            t[slot].verNasc = 0;
            t[slot].verVis = versioneCam;
            float dx = vcx - camL.x, dz = vcz - camL.z;
            int extra = (int)Mathf.Min(12f, Mathf.Sqrt(dx * dx + dz * dz) / 250f);
            t[slot].vis = frameCorrente + 2 + (slot & 3) + extra;
        }

        // ---- generic API: sphere (props, decals, IMT, PO). ombra = the object casts shadows; margine = lights/effects
        public static bool NascondiSfera(int cat, Vector3 c, float r, bool ombra, float margine)
        {
            return NascondiSfera(cat, c, r, ombra, margine, true, false);
        }

        // usaCache = still object (not moving vehicles); inUpdate = called outside rendering (Procedural Objects)
        public static bool NascondiSfera(int cat, Vector3 c, float r, bool ombra, float margine, bool usaCache, bool inUpdate)
        {
            if (!Attiva || !Settings.Attivo) return false;
            if ((inUpdate ? Prepara(Time.frameCount) : Prepara()) == 0) return false;
            // the timer starts before the memory (recently visible / hidden with a still camera): that per-object work too
            // is a cost of occlusion and the automatic pause must see it
            long t0 = Inizio();
            int slot = 0;
            if (usaCache)
            {
                slot = SlotPos(cat, c, (int)(r * 4f));
                if (VisibileDaPoco(slot, cat)) { Fine(t0, cat); return false; }
                if (NascostoFermo(slot, cat)) { Fine(t0, cat); return true; }
            }
            float rr = r + margine;
            float x0 = c.x - rr, y0 = c.y - rr, z0 = c.z - rr, x1 = c.x + rr, y1 = c.y + rr, z1 = c.z + rr;
            int esito;
            // [revision 6] cylinder test (around the cube: radius times sqrt 2), then cell before the corners
            if (CilindroNasconde(c.x, c.y, c.z, y0, y1, rr * 1.4142137f, 0f, rr, ombra)) esito = 1;
            else if (CellaNasconde(x0, y0, z0, x1, y1, z1, c.x, c.y, c.z, rr)) esito = 1;
            else
            {
                PuntiAABB(x0, y0, z0, x1, y1, z1);
                esito = Valuta(ombra, c.x, c.y, c.z, rr);
            }
            if (usaCache) Ricorda(slot, esito);
            bool so;
            bool nasc = Esito(cat, esito, false, out so);
            Fine(t0, cat);
            return nasc;
        }

        // ---- oriented-box API: center + three half-axes already rotated (much tighter than the cube around the
        //      sphere: a 4.5 x 1.8 x 1.5 m car became a cube 5 m on a side, three times as tall)
        // [revision 3] The memory (recently visible / hidden with a still camera) is consulted BEFORE rotating the
        // box: the key is made of position, rotation and local sizes (all available without calculations), no
        // longer of the rotated center. For a prop already in memory sine and cosine (or four quaternion rotations) are saved
        // at every frame; the timer starts earlier, so this work is measured too.
        // any 3D rotation (vehicles, Procedural Objects)
        public static bool NascondiScatola(int cat, Vector3 pos, Quaternion rot, Vector3 lmn, Vector3 lmx, bool ombra, float margine, bool usaCache, bool inUpdate)
        {
            if (!Attiva || !Settings.Attivo) return false;
            if ((inUpdate ? Prepara(Time.frameCount) : Prepara()) == 0) return false;
            long t0 = Inizio();
            // [revision 5] local sizes and center as separate numbers (same calculations, without 5 Unity Vector3
            // operations before even looking at the memory)
            float ex = Mathf.Abs((lmx.x - lmn.x) * 0.5f) + margine, ey = Mathf.Abs((lmx.y - lmn.y) * 0.5f) + margine, ez = Mathf.Abs((lmx.z - lmn.z) * 0.5f) + margine;
            float clx = (lmn.x + lmx.x) * 0.5f, cly = (lmn.y + lmx.y) * 0.5f, clz = (lmn.z + lmx.z) * 0.5f;
            float raggio = Mathf.Sqrt(ex * ex + ey * ey + ez * ez);
            int slot = 0;
            if (usaCache)
            {
                int extra = (int)(raggio * 4f) + 127 * (int)(clx * 8f) + 31 * (int)(cly * 8f) + 524287 * (int)(clz * 8f)
                    + 7 * (int)(rot.x * 4096f) + 8191 * (int)(rot.y * 4096f) + 131 * (int)(rot.z * 4096f) + 131071 * (int)(rot.w * 4096f);
                slot = SlotPos(cat, pos, extra);
                if (VisibileDaPoco(slot, cat)) { Fine(t0, cat); return false; }
                if (NascostoFermo(slot, cat)) { Fine(t0, cat); return true; }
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
            int esito;
            // [revision 6] cylinder test: the corners are at most "raggio" (half diagonal) from the center, also
            // horizontally; the extreme heights are cy -+ (sum of the absolute values of the vertical components of the half-axes)
            float aQx = axy < 0f ? -axy : axy, aQy = ayy < 0f ? -ayy : ayy, aQz = azy < 0f ? -azy : azy;
            if (CilindroNasconde(cx, cy, cz, cy - aQx - aQy - aQz, cy + aQx + aQy + aQz, raggio * 1.0001f, 0f, raggio, ombra)) esito = 1;
            else if (CellaAssi(cx, cy, cz, axx < 0f ? -axx : axx, ayx < 0f ? -ayx : ayx, azx < 0f ? -azx : azx,
                    axy < 0f ? -axy : axy, ayy < 0f ? -ayy : ayy, azy < 0f ? -azy : azy,
                    axz < 0f ? -axz : axz, ayz < 0f ? -ayz : ayz, azz < 0f ? -azz : azz, float.NaN, raggio)) esito = 1;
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
                esito = Valuta(ombra, cx, cy, cz, raggio);
            }
            if (usaCache) Ricorda(slot, esito);
            bool so;
            bool nasc = Esito(cat, esito, false, out so);
            Fine(t0, cat);
            return nasc;
        }

        // [revision 5] box NOT rotated (citizens: a vertical column). Same volume, same memory key and
        // same result as NascondiScatola with Quaternion.identity, without the four quaternion rotations (which with
        // the identity return the vectors unchanged) and without the Unity Vector3 operations.
        // [revision 11] PROPS AND DECALS THAT FOLLOW THE TERRAIN (grass, surfaces laid on the slope: m_requireHeightMap). The
        // model bends to the terrain heights, so the box of the flat model at the anchor point does not
        // contain it: before they were excluded from occlusion entirely, even inside or behind a building. Now the volume goes from the
        // lowest to the highest terrain under the footprint (read on the 4 m nodes of the terrain detail, see
        // TerrenoNodo: between nodes the terrain is bilinear, so minimum and maximum are exact), plus the model height, plus 0.5 m, merged with the box
        // at the anchor point. The terrain in the buffer is already conservative (squares at the MINIMUM height of the cell), it is not
        // what hid them by mistake: it was the flat box.
        // r = horizontal radius of the footprint around (px, pz) for any rotation; yLmn/yLmx = local heights of the model
        const int TD_N = 32768;
        static readonly int[] tdCx = new int[TD_N], tdCz = new int[TD_N], tdCf = InitTd();
        static readonly float[] tdCh = new float[TD_N];
        const int TO_N = 32768;
        static readonly int[] toX = new int[TO_N], toZ = new int[TO_N], toR = new int[TO_N], toF = InitTd();
        static readonly float[] toMin = new float[TO_N], toMax = new float[TO_N];
        static int[] InitTd() { int[] a = new int[TD_N]; for (int i = 0; i < TD_N; i++) a[i] = int.MinValue / 2; return a; }
        // [revision 11c] terrain height at a NODE of the detail grid (x = 4 m * ix, z = 4 m * iz). The game
        // (SampleDetailHeightSmooth, and the height map in the shader) interpolates bilinearly between nodes: the
        // minimum and maximum over a rectangle with its edges on nodes always lie on a node. Reading arbitrary points at
        // 4 m steps (as before) a ridge or ditch one node wide between two points stayed outside the volume, even by meters.
        // Without detail the grid is 16 m, and its nodes are also multiples of 4 m.
        static float TerrenoNodo(int ix, int iz, int fc)
        {
            int k = (ix * 73856093 ^ iz * 19349663) & (TD_N - 1);
            int eta = fc - tdCf[k];
            if (tdCx[k] == ix && tdCz[k] == iz && eta >= 0 && eta < 256 + (k & 127)) return tdCh[k];
            float h;
            try { h = TerrainManager.instance.SampleDetailHeightSmooth(new Vector3(ix * 4f, 0f, iz * 4f)); }
            catch (Exception) { h = float.NaN; }
            tdCx[k] = ix; tdCz[k] = iz; tdCf[k] = fc; tdCh[k] = h;
            return h;
        }
        // [revision 11] minimum and maximum height of the terrain drawn under the footprint (radius r around px, pz): exact,
        // from the 4 m detail nodes (see TerrenoNodo), with memory per rectangle of nodes. false = not available
        public static bool TerrenoImpronta(float px, float pz, float r, out float tmin, out float tmax)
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
            int dim = (ix1 - ix0) | (iz1 - iz0) << 8;
            int io = (ix0 * 73856093 ^ iz0 * 19349663 ^ dim * 83492791) & (TO_N - 1);
            int fc = FotogrammaRender();   // [revision 13] no Unity call per object (used only for the age of the entries)
            TerrenoMemorieValide();   // [revision 12] terrain changed: memories empty (see TerrenoMemorieValide)
            int etaO = fc - toF[io];
            if (toX[io] == ix0 && toZ[io] == iz0 && toR[io] == dim && etaO >= 0 && etaO < 256 + (io & 127)) { tmin = toMin[io]; tmax = toMax[io]; }
            else
            {
                tmin = float.MaxValue; tmax = float.MinValue;
                for (int i = ix0; i <= ix1; i++)
                    for (int j = iz0; j <= iz1; j++)
                    {
                        float t = TerrenoNodo(i, j, fc);
                        if (float.IsNaN(t)) { tmin = 0f; tmax = 0f; return false; }
                        if (t < tmin) tmin = t;
                        if (t > tmax) tmax = t;
                    }
                toX[io] = ix0; toZ[io] = iz0; toR[io] = dim; toF[io] = fc; toMin[io] = tmin; toMax[io] = tmax;
            }
            return true;
        }

        public static bool NascondiConforme(int cat, float px, float py, float pz, float r, float yLmn, float yLmx, bool ombra)
        {
            if (!Attiva || !Settings.Attivo) return false;
            float tmin, tmax;
            if (!TerrenoImpronta(px, pz, r, out tmin, out tmax)) return false;
            float y0 = Mathf.Min(py + yLmn, tmin + Mathf.Min(yLmn, 0f)) - 0.5f;
            float y1 = Mathf.Max(py + yLmx, tmax + Mathf.Max(yLmx, 0f)) + 0.5f;
            return NascondiScatolaDritta(cat, new Vector3(px, 0f, pz), new Vector3(-r, y0, -r), new Vector3(r, y1, r), ombra, 0.1f, true, false);
        }

        public static bool NascondiScatolaDritta(int cat, Vector3 pos, Vector3 lmn, Vector3 lmx, bool ombra, float margine, bool usaCache, bool inUpdate)
        {
            if (!Attiva || !Settings.Attivo) return false;
            if ((inUpdate ? Prepara(Time.frameCount) : Prepara()) == 0) return false;
            long t0 = Inizio();
            float ex = Mathf.Abs((lmx.x - lmn.x) * 0.5f) + margine, ey = Mathf.Abs((lmx.y - lmn.y) * 0.5f) + margine, ez = Mathf.Abs((lmx.z - lmn.z) * 0.5f) + margine;
            float lx = (lmn.x + lmx.x) * 0.5f, ly = (lmn.y + lmx.y) * 0.5f, lz = (lmn.z + lmx.z) * 0.5f;
            float raggio = Mathf.Sqrt(ex * ex + ey * ey + ez * ez);
            int slot = 0;
            if (usaCache)
            {
                // same key as the quaternion version for rotation (0, 0, 0, 1)
                int extra = (int)(raggio * 4f) + 127 * (int)(lx * 8f) + 31 * (int)(ly * 8f) + 524287 * (int)(lz * 8f) + 131071 * 4096;
                slot = SlotPos(cat, pos, extra);
                if (VisibileDaPoco(slot, cat)) { Fine(t0, cat); return false; }
                if (NascostoFermo(slot, cat)) { Fine(t0, cat); return true; }
            }
            float cx = pos.x + lx, cy = pos.y + ly, cz = pos.z + lz;
            float x0 = cx - ex, y0 = cy - ey, z0 = cz - ez, x1 = cx + ex, y1 = cy + ey, z1 = cz + ez;
            int esito;
            // [revision 6] cylinder test, then cell before the corners
            if (CilindroNasconde(cx, cy, cz, y0, y1, Mathf.Sqrt(ex * ex + ez * ez) * 1.0001f, 0f, raggio, ombra)) esito = 1;
            else if (CellaNasconde(x0, y0, z0, x1, y1, z1, cx, cy, cz, raggio)) esito = 1;
            else
            {
                PuntiAABB(x0, y0, z0, x1, y1, z1);
                esito = Valuta(ombra, cx, cy, cz, raggio);
            }
            if (usaCache) Ricorda(slot, esito);
            bool so;
            bool nasc = Esito(cat, esito, false, out so);
            Fine(t0, cat);
            return nasc;
        }

        // game props and decals: rotated only around the vertical. Game convention AngleAxis(angle, down):
        // local x -> (cos, 0, sin), local z -> (-sin, 0, cos). Computed by hand (no Unity calls per prop).
        // [revision 5] the same test with separate numbers: for every prop about ten Unity Vector3 operations are saved
        // (each one is a call with a struct copy) between the caller, this function and ProvaAssi.
        // Same calculations, in the same order: same volume, same memory key, same result.
        public static bool NascondiScatola(int cat, float px, float py, float pz, float angolo, float nx, float ny, float nz, float xx, float xy, float xz, bool ombra, float margine)
        {
            if (!Attiva || !Settings.Attivo) return false;
            if (Prepara() == 0) return false;
            long t0 = Inizio();
            float ex = Mathf.Abs(xx - nx) * 0.5f + margine, ey = Mathf.Abs(xy - ny) * 0.5f + margine, ez = Mathf.Abs(xz - nz) * 0.5f + margine;
            float lx = (nx + xx) * 0.5f, ly = (ny + xy) * 0.5f, lz = (nz + xz) * 0.5f;
            float raggio = Mathf.Sqrt(ex * ex + ey * ey + ez * ez);
            int slot = Slot(cat * 7919 + ((int)(raggio * 4f) + 8191 * (int)(angolo * 1024f) + 127 * (int)(lx * 8f) + 31 * (int)(ly * 8f) + 524287 * (int)(lz * 8f) + 131 * (int)(ey * 8f)),
                (int)(px * 8f), (int)(py * 8f), (int)(pz * 8f));
            if (VisibileDaPoco(slot, cat)) { Fine(t0, cat); return false; }
            if (NascostoFermo(slot, cat)) { Fine(t0, cat); return true; }
            // [revision 6] cylinder test, without even sine and cosine: axis on the position, heights of the box;
            // the real center is at most |lx| + |lz| horizontally from the position
            float aey = ey < 0f ? -ey : ey;
            if (CilindroNasconde(px, py + ly, pz, py + ly - aey, py + ly + aey, Mathf.Sqrt(ex * ex + ez * ez) * 1.0001f, (lx < 0f ? -lx : lx) + (lz < 0f ? -lz : lz), raggio, ombra))
            {
                Ricorda(slot, 1);
                bool so1;
                bool nasc1 = Esito(cat, 1, false, out so1);
                Fine(t0, cat);
                return nasc1;
            }
            float ca, sa;
            SenCos(angolo, out sa, out ca);   // [revision 6] from the table (same values as Math.Sin / Math.Cos)
            float cx = px + lx * ca - lz * sa, cy = py + ly, cz = pz + lx * sa + lz * ca;
            // rotated half-axes: local x -> (ca, 0, sa) * ex, local z -> (-sa, 0, ca) * ez, y -> (0, ey, 0)
            float axx = ca * ex, axz = sa * ex, azx = -sa * ez, azz = ca * ez;
            int esito;
            // [revision 6] cell before the corners (rectangle from the half-axes: the same numbers the 8 corners would give)
            if (CellaAssi(cx, cy, cz, axx < 0f ? -axx : axx, 0f, azx < 0f ? -azx : azx, 0f, ey < 0f ? -ey : ey, 0f,
                    axz < 0f ? -axz : axz, 0f, azz < 0f ? -azz : azz, float.NaN, raggio)) esito = 1;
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
                esito = Valuta(ombra, cx, cy, cz, raggio);
            }
            Ricorda(slot, esito);
            bool so;
            bool nasc = Esito(cat, esito, false, out so);
            Fine(t0, cat);
            return nasc;
        }


        // ================================================================== hooks for the categories
        // ---- buildings: two volumes to check: the model (with sub-models and foundations) and, if the game draws them
        //      at this distance, the lot props. At night + lights; effects (smoke...) always; two-level shadow.
        sealed class BuildingBounds
        {
            public Vector3 mn, mx;          // model + sub-models
            public bool haProp;
            public Vector3 pmn, pmx;        // union of the lot props
            public bool luci, particelle;
            public float distProp;          // beyond this distance the game does not draw the props
            // [revision 13] half diagonal of the two volumes: it depends only on the building type, but it was recomputed for every
            // building at every frame (Vector3 difference + length: two Unity calls and a square root)
            public float semiDiag, semiDiagP;
        }
        static BuildingBounds[] limitiEdifici = new BuildingBounds[65536];

        static BuildingBounds Limiti(BuildingInfo info, int idx)
        {
            BuildingBounds l = limitiEdifici[idx];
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
                        float alto = 0f, rag = 0f;
                        PropInfo pi = p.m_finalProp != null ? p.m_finalProp : p.m_prop;
                        TreeInfo ti = p.m_finalTree != null ? p.m_finalTree : p.m_tree;
                        if (pi == null && ti == null) continue;
                        DimProp(pi, ref alto, ref rag, ref l.luci, ref l.particelle);
                        if (pi != null && pi.m_variations != null)
                            foreach (PropInfo.Variation v in pi.m_variations) DimProp(v.m_finalProp != null ? v.m_finalProp : v.m_prop, ref alto, ref rag, ref l.luci, ref l.particelle);
                        if (ti != null && ti.m_generatedInfo != null)
                        {
                            float sc = ti.m_maxScale > 0f ? ti.m_maxScale : 1f;
                            Vector3 sz = ti.m_generatedInfo.m_size * sc;
                            alto = Mathf.Max(alto, sz.y); rag = Mathf.Max(rag, Mathf.Max(sz.x, sz.z) * 0.5f);
                        }
                        Vector3 pp = p.m_position;
                        float margY = p.m_fixedHeight ? 0.5f : 6f; // non-fixed props follow the terrain
                        pmn = Vector3.Min(pmn, new Vector3(pp.x - rag, pp.y - margY, pp.z - rag));
                        pmx = Vector3.Max(pmx, new Vector3(pp.x + rag, pp.y + alto + margY, pp.z + rag));
                        l.haProp = true;
                    }
                if (info.m_subMeshes != null)
                    foreach (BuildingInfo.MeshInfo sm in info.m_subMeshes)
                    {
                        if (sm == null || sm.m_subInfo == null || sm.m_subInfo.m_generatedInfo == null) continue;
                        Vector3 smn = sm.m_subInfo.m_generatedInfo.m_min, smx = sm.m_subInfo.m_generatedInfo.m_max;
                        float rag = Mathf.Max(Mathf.Abs(smn.x), Mathf.Abs(smx.x), Mathf.Abs(smn.z), Mathf.Abs(smx.z)) * 1.4143f;
                        Vector3 pp = sm.m_position;
                        mn = Vector3.Min(mn, new Vector3(pp.x - rag, pp.y + smn.y, pp.z - rag));
                        mx = Vector3.Max(mx, new Vector3(pp.x + rag, pp.y + smx.y, pp.z + rag));
                    }
                l.distProp = info.m_maxPropDistance;
            }
            catch (Exception ex)
            {
                Loading.Una("building bounds", ex);
                mn -= Vector3.one * 20f; mx += Vector3.one * 20f; l.luci = true; l.particelle = true;
                l.haProp = false; l.distProp = float.MaxValue;
            }
            l.mn = mn; l.mx = mx; l.pmn = pmn; l.pmx = pmx;
            // [revision 13] same calculation PrefixEdificio did (the product by 0.5 is exact: same number)
            l.semiDiag = (l.mx - l.mn).magnitude * 0.5f; l.semiDiagP = (l.pmx - l.pmn).magnitude * 0.5f;
            limitiEdifici[idx] = l;
            return l;
        }

        static void DimProp(PropInfo pi, ref float alto, ref float rag, ref bool luci, ref bool particelle)
        {
            if (pi == null || pi.m_generatedInfo == null) return;
            float s = pi.m_maxScale > 0f ? pi.m_maxScale : 1f;
            Vector3 sz = pi.m_generatedInfo.m_size * s;
            Vector3 ce = pi.m_generatedInfo.m_center * s;
            alto = Mathf.Max(alto, ce.y + sz.y * 0.5f);
            rag = Mathf.Max(rag, new Vector2(ce.x, ce.z).magnitude + new Vector2(sz.x, sz.z).magnitude * 0.5f);
            Effetti(pi, ref luci, ref particelle);
        }

        // lights (they count only at night) and other effects like smoke and water (they always count)
        sealed class EffectKinds { public bool luci, particelle; }
        static readonly Dictionary<PropInfo, EffectKinds> effettiProp = new Dictionary<PropInfo, EffectKinds>();
        static EffectKinds[] effettiIdx = new EffectKinds[65536];

        static void Effetti(PropInfo pi, ref bool luci, ref bool particelle)
        {
            if ((object)pi == null || !pi.m_hasEffects) return;
            int pidx = pi.m_prefabDataIndex;
            bool conIdx = pidx >= 0 && pidx < 65536;
            EffectKinds t = conIdx ? effettiIdx[pidx] : null;
            if (t == null && !conIdx) effettiProp.TryGetValue(pi, out t);
            if (t == null)
            {
                t = new EffectKinds();
                try
                {
                    if (pi.m_effects != null)
                        foreach (PropInfo.Effect e in pi.m_effects) Classifica(e.m_effect, t, 0);
                    else t.particelle = true;
                }
                catch (Exception ex) { Loading.Una("prop effects", ex); t.luci = true; t.particelle = true; }
                if (conIdx) effettiIdx[pidx] = t; else effettiProp[pi] = t;
            }
            if (t.luci) luci = true;
            if (t.particelle) particelle = true;
        }

        static void Classifica(EffectInfo e, EffectKinds t, int livello)
        {
            if (e == null) return;
            if (e is LightEffect) { t.luci = true; return; }
            MultiEffect me = e as MultiEffect;
            if (me != null && me.m_effects != null && livello < 4)
            {
                foreach (MultiEffect.SubEffect se in me.m_effects) Classifica(se.m_effect, t, livello + 1);
                return;
            }
            t.particelle = true;
        }

        // margin for a prop with effects, to be used with NascondiSfera
        public static float MargineEffetti(PropInfo pi)
        {
            if ((object)pi == null || !pi.m_hasEffects) return 0f;
            bool luci = false, part = false;
            Effetti(pi, ref luci, ref part);
            if (part) return EFFETTI;
            return luci && notte ? LUCE : 0f;
        }

        // ---- [revision 36] PROBLEM ICONS. The game draws the icon inside the RenderInstance of the building, segment or node: before,
        // an icon in view made the game draw the whole covered object too. Now the object is decided without its icon and, when
        // it is skipped, the icon alone is given to the game (Notification.RenderInstance), at the point where the game puts it.

        // the icon's own volume: above the point, larger from far away (the game enlarges it). True = covered or out of view
        static bool IconaCoperta(int cat, int tipo, int id, Vector3 p)
        {
            if (!Attiva || !Settings.OcclusioneReale || !Settings.OccCategoria[cat] || Prepara() == 0) return false;
            int slot = Slot(9036, tipo, id, 0);
            if (VistoDaPoco(slot)) return false;
            if (vistaCambiataFrame != frameCorrente && mem[slot].verNasc == versioneVista && mem[slot].chiave == chiaveUltima)
            {
                if (ValidoLocale(mem[slot].stampa, mem[slot].rett, mem[slot].gruppo)) return true;
                mem[slot].verNasc = 0;
            }
            float dx = p.x - camL.x, dz = p.z - camL.z;
            float h = 8f + 0.02f * Mathf.Sqrt(dx * dx + dz * dz);
            PuntiAABB(p.x - h, p.y - 1f, p.z - h, p.x + h, p.y + h, p.z + h);
            int r = Valuta(false, p.x, p.y + h * 0.5f, p.z, h * 1.5f + 1f);
            Ricorda(slot, r);
            return r == 1;
        }

        static void DisegnaIcona(RenderManager.CameraInfo ci, int cat, int tipo, int id, Notification.ProblemStruct problemi, Vector3 p)
        {
            if (!IconaCoperta(cat, tipo, id, p)) Notification.RenderInstance(ci, problemi, p, 1f);
        }

        // same conditions and same point as Building.RenderInstance, for a completed building (m_dataVector0.y, the height reached
        // by the construction, is then above the roof)
        static void IconaEdificio(RenderManager.CameraInfo ci, ref Building b, ushort id, BuildingInfo info, int layerMask, Notification.ProblemStruct problemi)
        {
            const Building.Flags CONTROLLO = Building.Flags.Created | Building.Flags.Deleted | Building.Flags.Hidden;
            if ((object)info == null || (b.m_flags & CONTROLLO) != Building.Flags.Created) return;
            if ((layerMask & (1 << (NotificationManager.instance.m_notificationLayer & 31))) == 0) return;
            ToolController tc = ToolManager.instance.m_properties;
            if ((object)tc != null && tc.m_mode == ItemClass.Availability.AssetEditor) return;
            Vector3 p;
            float alto;
            if (b.m_subBuilding != 0 && info.m_placementMode == BuildingInfo.PlacementMode.Roadside)
            {
                Quaternion rot;
                Vector3 dim;
                b.GetTotalPosition(out p, out rot, out dim);
                alto = dim.y;
            }
            else { p = PosDisegnata(ref b, info); alto = info.m_size.y; }
            p.y += Mathf.Min(alto, 1000f);
            DisegnaIcona(ci, CAT_EDIFICI, 1, id, problemi, p);
        }

        // same conditions and same point as NetSegment.RenderInstance and NetNode.RenderInstance
        static void IconaRete(RenderManager.CameraInfo ci, int cat, int tipo, int id, Vector3 p, NetInfo info, int layerMask, Notification.ProblemStruct problemi)
        {
            if ((layerMask & (1 << (NotificationManager.instance.m_notificationLayer & 31))) == 0) return;
            p.y += Mathf.Max(5f, info.m_maxHeight);
            DisegnaIcona(ci, cat, tipo, id, problemi, p);
        }

        public static bool PrefixEdificio(ref Building __instance, RenderManager.CameraInfo cameraInfo, ushort buildingID, int layerMask, out bool __state)
        {
            __state = SoloOmbraAttiva;
            if (OmbreAttive) { ombOgg = CAT_EDIFICI + 1; oggId = buildingID; ombOggStato = 0; ombFig = 0; }   // [revision 7]
            if (!Attiva) return true;
            try
            {
                // [revision 4] building layer not drawn one by one in this square: the game exits immediately
                // [revision 5] in the per-object paths the models (Info) are compared with null as simple
                // references, "(object)x == null": Unity's comparison (operator ==) costs 4-5 calls every time
                // to know whether the native object was destroyed, and a model is not destroyed during gameplay.
                BuildingInfo info = __instance.Info;
                if ((object)info != null && (layerMask & (1 << (info.m_prefabDataLayer & 31))) == 0) return true;
                if (Prepara() == 0) return true;
                long t0 = Inizio();
                int slot = SlotId(1, buildingID);
                Notification.ProblemStruct problemi = __instance.m_problems;   // read once (the simulation thread can change it)
                bool conIcona = problemi.IsNotNone;
                // [revision 36] drawn whole by the game: under construction or levelling up (a second, possibly taller model and
                // the scaffold rise there, and the height of the icon is known only by the game), collapsed, on fire (flames and
                // smoke are emitted by this call and rise above the roofs in front)
                if (__instance.m_fireIntensity != 0 || (__instance.m_flags & (Building.Flags.Completed | Building.Flags.Collapsed)) != Building.Flags.Completed) { Fine(t0, CAT_EDIFICI); return true; }
                if (VisibileDaPoco(slot, CAT_EDIFICI)) { Fine(t0, CAT_EDIFICI); return true; }
                if (NascostoFermo(slot, CAT_EDIFICI))
                {
                    if (conIcona) IconaEdificio(cameraInfo, ref __instance, buildingID, info, layerMask, problemi);
                    Fine(t0, CAT_EDIFICI);
                    return false;
                }
                if ((object)info == null || (object)info.m_generatedInfo == null) { Fine(t0, CAT_EDIFICI); return true; }
                BuildingBounds l = Limiti(info, __instance.m_infoIndex);
                Vector3 pos = PosDisegnata(ref __instance, info);   // [revision 36] the point where the game draws the model
                float dx = pos.x - camL.x, dz = pos.z - camL.z;
                // the game draws props within m_maxPropDistance (read every time: some mods change it live)
                float dp = l.distProp == float.MaxValue ? float.MaxValue : info.m_maxPropDistance + 50f;
                bool conProp = l.haProp && (dp == float.MaxValue || dx * dx + dz * dz < dp * dp);
                float marg = (conProp && l.particelle) ? EFFETTI : (notte && l.luci ? LUCE : 0f);
                // model: the foundations go down to the terrain (m_baseHeight below the position)
                Vector3 mnB = l.mn; mnB.y = Mathf.Min(mnB.y, -__instance.m_baseHeight - 1f);
                Vector3 mxB = l.mx;   // [revision 36] without the problem icon: it has its own check (IconaEdificio)
                // [revision 6] sine and cosine from the table (once for the two volumes) and cell before the corners:
                // the rectangle of the two volumes is computed without writing their 8 corners (RiquadroOBB: same numbers)
                // Even before that, for each volume, the cylinder test (vertical axis on the building position).
                float sa = 0f, ca = 1f;
                bool conAngolo = false;
                float rag = l.semiDiag + marg;   // [revision 13] half diagonal already ready per type
                float cyB = pos.y + (l.mn.y + l.mx.y) * 0.5f;
                int r;
                if (CilindroNasconde(pos.x, cyB, pos.z, pos.y + (mnB.y - marg), pos.y + (mxB.y + marg), RaggioOBB(mnB, mxB, marg), 0f, rag, true)) r = 1;
                else
                {
                    SenCos(__instance.m_angle, out sa, out ca); conAngolo = true;
                    RiquadroOBB(pos, sa, ca, mnB, mxB, marg);
                    if (CellaNasconde(obX0, obY0, obZ0, obX1, obY1, obZ1, pos.x, cyB, pos.z, rag)) r = 1;
                    else
                    {
                        PuntiOBB(pos, sa, ca, mnB, mxB, marg);
                        r = Valuta(true, pos.x, cyB, pos.z, rag);
                    }
                }
                if (r != 0 && conProp)
                {
                    float ragP = l.semiDiagP + marg;   // [revision 13]
                    float cyP = pos.y + (l.pmn.y + l.pmx.y) * 0.5f;
                    int rp;
                    if (CilindroNasconde(pos.x, cyP, pos.z, pos.y + (l.pmn.y - marg), pos.y + (l.pmx.y + marg), RaggioOBB(l.pmn, l.pmx, marg), 0f, ragP, true)) rp = 1;
                    else
                    {
                        if (!conAngolo) SenCos(__instance.m_angle, out sa, out ca);
                        RiquadroOBB(pos, sa, ca, l.pmn, l.pmx, marg);
                        if (CellaNasconde(obX0, obY0, obZ0, obX1, obY1, obZ1, pos.x, cyP, pos.z, ragP)) rp = 1;
                        else
                        {
                            PuntiOBB(pos, sa, ca, l.pmn, l.pmx, marg);
                            rp = Valuta(true, pos.x, cyP, pos.z, ragP);
                        }
                    }
                    if (rp == 0) r = 0; else if (rp == 2) r = 2;
                }
                Ricorda(slot, r);
                bool so;
                bool salta = Esito(CAT_EDIFICI, r, true, out so);
                if (salta && conIcona) IconaEdificio(cameraInfo, ref __instance, buildingID, info, layerMask, problemi);
                Fine(t0, CAT_EDIFICI);
                if (salta) return false;
                if (so) SoloOmbraAttiva = true;
            }
            catch (Exception ex) { Loading.Una("buildings", ex); }
            return true;
        }

        // restores the previous state (a tree inside a building must not turn off the building state)
        public static void PostfixSoloOmbra(bool __state) { SoloOmbraAttiva = __state; ombOgg = 0; }

        // ---- roads and intersections: the game box is ~5 m tall; the lane props (street lights, trees) are added
        //      only if the game draws them at that distance
        sealed class NetworkBounds
        {
            public float alto, rag, distProp; public bool luci, particelle;
            public bool haMesh;                       // real heights from the network models (relative to the surface)
            public float meshMin, meshMax, meshLarg;
            // [fable_mesh] margins the vertices do not tell: extraY = height (networks that follow the terrain, cables in the wind),
            // extraLato = in plan (cables in the wind, models longer than m_segmentLength); alberi = the lanes have trees
            public float extraY, extraLato;
            public bool alberi;
        }
        static NetworkBounds[] limitiReti = new NetworkBounds[65536];
        static int skinsPresenti = -1;

        static NetworkBounds Limiti(NetInfo info, int idx)
        {
            NetworkBounds l = limitiReti[idx];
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
                            float alto = 0f, rag = 0f;
                            PropInfo pi = pr.m_finalProp != null ? pr.m_finalProp : pr.m_prop;
                            DimProp(pi, ref alto, ref rag, ref l.luci, ref l.particelle);
                            if (pi != null && pi.m_variations != null)
                                foreach (PropInfo.Variation v in pi.m_variations) DimProp(v.m_finalProp != null ? v.m_finalProp : v.m_prop, ref alto, ref rag, ref l.luci, ref l.particelle);
                            TreeInfo ti = pr.m_finalTree != null ? pr.m_finalTree : pr.m_tree;
                            if (ti != null && ti.m_generatedInfo != null)
                            {
                                float sc = ti.m_maxScale > 0f ? ti.m_maxScale : 1f;
                                Vector3 sz = ti.m_generatedInfo.m_size * sc;
                                alto = Mathf.Max(alto, sz.y); rag = Mathf.Max(rag, Mathf.Max(sz.x, sz.z) * 0.5f);
                            }
                            if (ti != null) l.alberi = true;
                            l.alto = Mathf.Max(l.alto, alto + Mathf.Max(0f, pr.m_position.y));
                            l.rag = Mathf.Max(l.rag, rag + Mathf.Max(0f, Mathf.Abs(lane.m_position + pr.m_position.x) - info.m_halfWidth));
                        }
                    }
                l.distProp = info.m_maxPropDistance;
                // the game box uses m_maxHeight/m_minHeight declared by the author: the real models (poles,
                // catenaries, barriers, pylons) can stick out of it. How much is measured from the model bounds.
                // NOT from the bounds of the models: the game overwrites them (NetInfo.InitSegmentInfo/InitNodeInfo) with a
                // fake box 128 m wide and as tall as the declared heights plus the maximum slope times 64 m (network
                // models bend in the shader). From there it always came out half width 64 m and heights of +-30/45 m:
                // networks "128 m wide" for size culling and huge occlusion boxes. The real vertices are read;
                // if even a single model is not readable it stays on the values declared by the author (haMesh = false).
                float mi = float.MaxValue, ma = float.MinValue, la = 0f, lu = 0f, nolu = 0f;
                bool tutti = true, vento = false, terreno = false;
                if (info.m_segments != null)
                    foreach (NetInfo.Segment sg in info.m_segments)
                    {
                        if (sg == null) continue;
                        if (!MisuraVertici(sg.m_mesh, sg.m_segmentMesh, sg.m_lodMesh, ref mi, ref ma, ref la, ref lu)) tutti = false;
                        if (sg.m_requireHeightMap) terreno = true;
                        if (sg.m_requireWindSpeed) vento = true;
                    }
                if (info.m_nodes != null)
                    foreach (NetInfo.Node nd in info.m_nodes)
                    {
                        if (nd == null) continue;
                        if (!MisuraVertici(nd.m_mesh, nd.m_nodeMesh, nd.m_lodMesh, ref mi, ref ma, ref la, ref nolu)) tutti = false;
                        if (nd.m_requireWindSpeed) vento = true;
                    }
                if (tutti && ma >= mi) { l.haMesh = true; l.meshMin = mi; l.meshMax = ma; l.meshLarg = la; }
                // [fable_mesh] "Fence" networks (m_requireHeightMap): the height of every vertex is the TERRAIN at that point + y
                // (NetSegment.PopulateGroupData: SampleDetailHeight; in the shader the height map), not the curve between
                // the corners: between the two nodes the terrain can go up or down. The margin there was before with the
                // game's fake bounds is kept (maximum slope x 64 m + 10 m), only in height and only for these networks.
                if (terreno) l.extraY = Mathf.Max(l.extraY, Mathf.Max(0f, info.m_maxSlope) * 64f + 10f);
                // cables moved by the wind in the shader (m_requireWindSpeed): amplitude not readable from the code
                if (vento) { l.extraY = Mathf.Max(l.extraY, 2f); l.extraLato += 2f; }
                // model longer than m_segmentLength: the shader extends the curve beyond the ends (t < 0 or t > 1);
                // a real segment can be up to ~2 times m_segmentLength long
                float fuoriZ = lu - info.m_segmentLength * 0.5f;
                if (fuoriZ > 0.01f) l.extraLato += 2f * fuoriZ;
            }
            catch (Exception ex) { Loading.Una("network limits", ex); l.alto = 20f; l.rag = 10f; l.luci = true; l.particelle = true; l.distProp = float.MaxValue; l.haMesh = false; }
            // Network Skins can add trees and street lights that are not visible here
            if (skinsPresenti < 0)
            {
                skinsPresenti = 0;
                foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    if (a.GetName().Name.StartsWith("NetworkSkins")) { skinsPresenti = 1; break; }
            }
            if (skinsPresenti == 1)
            {
                l.alto = Mathf.Max(l.alto, 15f); l.rag = Mathf.Max(l.rag, 5f); l.luci = true;
                l.distProp = Mathf.Max(l.distProp, 1000f);
            }
            limitiReti[idx] = l;
            return l;
        }

        // bounds from the vertices of the first readable model among original, network model and LOD; false if none
        // is readable (a piece without a model does not count: true)
        // [fable_mesh] a = original model, b = network model (after InitSegmentInfo/InitNodeInfo it is the SAME object
        // as a), c = LOD. The near model must be readable: the LOD does not replace it (it is simplified: it may not
        // have poles, cables, railings, and the box would come out lower than the real model). The LOD, if readable, is
        // ADDED: from far away and in the merged models of the squares the game draws that, and it can stick out of the near model.
        // lu = maximum |z| (along the road).
        static bool MisuraVertici(Mesh a, Mesh b, Mesh c, ref float mi, ref float ma, ref float la, ref float lu)
        {
            Mesh vicino = b != null ? b : a;
            if (vicino == null && c == null) return true;
            if (vicino != null)
            {
                if (!MisuraUno(vicino, ref mi, ref ma, ref la, ref lu)) return false;
                if (a != null && a != vicino && !MisuraUno(a, ref mi, ref ma, ref la, ref lu)) return false;
            }
            if (c != null && c != vicino) { if (!MisuraUno(c, ref mi, ref ma, ref la, ref lu) && vicino == null) return false; }
            return true;
        }

        static bool MisuraUno(Mesh m, ref float mi, ref float ma, ref float la, ref float lu)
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

        // [fable_mesh] part of the models beyond the edge of the roadway, IN METERS ON THE GROUND. The shader does not use the x
        // of the vertex in meters: it maps it to [0,1] with 0.5 / m_halfWidth (m_dataVector0) and interpolates WITHOUT limits between the
        // curve of the left edge and that of the right (NetSegment.PopulateGroupData does the same calculation for LODs). A
        // vertex beyond m_halfWidth therefore goes out of the edge by (|x| - halfWidth) x k, with k = real distance between the two
        // edges / (2 x halfWidth), in the right - left direction: k > 1 at ends cut at a slant, in
        // intersections (the curves of the two sides diverge) and with Node Controller (modified widths and angles).
        // k exact where there are control points (kPezzi); elsewhere 2.
        const float K_LATO = 2f;
        static float Lato(NetInfo info, NetworkBounds l, float k)
        {
            if ((object)info == null || !l.haMesh) return 0f;
            return Mathf.Max(0f, l.meshLarg - info.m_halfWidth) * Mathf.Max(1f, k) + l.extraLato;
        }

        // [fable_mesh] things of the SINGLE segment that Limiti (per network type) cannot see and that before were inside
        // the box only thanks to the +-40 m of the fake bounds:
        //  - fences at the edges (m_left/m_rightFenceInfoIndex): the game draws along the edges the models of ANOTHER network
        //    (NetSegment.RefreshRoadFence; at intersections NetNode.RenderInstance with GetJunctionFences), shifted by
        //    NetAI.GetFencePosition and, if that network follows the terrain, at terrain height;
        //  - the tree chosen for that stretch (m_treeInfoIndex): NetLane.RenderInstance uses it instead of the lane
        //    trees, and it can be taller and wider than those measured in Limiti.
        // supGiu/supSu = surface heights. Widens b and, if the lanes have trees, alto and rag.
        static void AggiunteSegmento(ushort seg, NetworkBounds l, float supGiu, float supSu, ref Vector3 mn, ref Vector3 mx, ref float alto, ref float rag)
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
                    float giu = -10f, su = 20f, fuori = 10f;
                    if (f != null)
                    {
                        NetworkBounds q = Limiti(f, fi);
                        giu = (q.haMesh ? Mathf.Min(q.meshMin, 0f) : Mathf.Min(f.m_minHeight, 0f)) - q.extraY;
                        su = (q.haMesh ? Mathf.Max(q.meshMax, 0f) : Mathf.Max(f.m_maxHeight, 0f)) + q.extraY;
                        float pos = 0f;
                        NetInfo proprietario = sb[seg].Info;
                        if (proprietario != null && proprietario.m_netAI != null)
                            pos = Mathf.Max(Mathf.Abs(proprietario.m_netAI.GetFencePosition(true)), Mathf.Abs(proprietario.m_netAI.GetFencePosition(false)));
                        fuori = pos + K_LATO * Mathf.Max(q.haMesh ? q.meshLarg : 0f, f.m_halfWidth) + q.extraLato + q.rag;
                        su = Mathf.Max(su, q.alto);
                    }
                    if (supGiu + giu - 0.1f < mn.y) mn.y = supGiu + giu - 0.1f;
                    if (supSu + su + 0.1f > mx.y) mx.y = supSu + su + 0.1f;
                    mn.x -= fuori; mn.z -= fuori; mx.x += fuori; mx.z += fuori;
                }
            }
            if (l.alberi && sb[seg].m_treeInfoIndex != 65535)
            {
                TreeInfo t = sb[seg].TreeInfo;
                if (t != null && t.m_generatedInfo != null)
                {
                    float sc = t.m_maxScale > 0f ? t.m_maxScale : 1f;
                    Vector3 sz = t.m_generatedInfo.m_size * sc;
                    alto = Mathf.Max(alto, sz.y + 1f);
                    rag += Mathf.Max(sz.x, sz.z) * 0.5f;
                }
                else { alto = Mathf.Max(alto, 40f); rag += 10f; }
            }
        }

        // box of a segment with its additions; alto/rag = props and trees of the lanes of THAT segment
        // [revision 5] During the check of ONE segment (PrefixSegmento) this box was recomputed up to 4
        // times with the same data (too small? / covered? / has props? / surface covered?), and the terrain height
        // under its center read 2 times. Now the first result holds for the whole check of that segment.
        // memoPer = current segment (0 outside PrefixSegmento and during the calculation of the cell rectangles).
        static int memoPer;
        static bool memoOk, memoTqOk;
        static Bounds memoB;
        static float memoSup, memoAlto, memoRag, memoTq;

        static Bounds ScatolaSegmento(ushort seg, Bounds b0, NetInfo info, int infoIdx, out float superficieSu, out float alto, out float rag)
        {
            if (memoOk && seg == memoPer && seg != 0) { superficieSu = memoSup; alto = memoAlto; rag = memoRag; return memoB; }
            if ((object)info == null) { alto = 20f; rag = 10f; return ScatolaVera(b0, info, infoIdx, out superficieSu); }
            NetworkBounds l = Limiti(info, infoIdx);
            float superficieGiu;
            Bounds b = ScatolaVera(b0, info, l, out superficieSu, out superficieGiu);
            alto = l.alto; rag = l.rag;
            try
            {
                // [revision 32] Bounds.min / max / SetMinMax written by hand (see ScatolaVera)
                Vector3 c = b.center, e = b.extents, mn, mx;
                mn.x = (float)(c.x - e.x); mn.y = (float)(c.y - e.y); mn.z = (float)(c.z - e.z);
                mx.x = (float)(c.x + e.x); mx.y = (float)(c.y + e.y); mx.z = (float)(c.z + e.z);
                AggiunteSegmento(seg, l, superficieGiu, superficieSu, ref mn, ref mx, ref alto, ref rag);
                e.x = (float)((float)(mx.x - mn.x) * 0.5f); e.y = (float)((float)(mx.y - mn.y) * 0.5f); e.z = (float)((float)(mx.z - mn.z) * 0.5f);
                c.x = (float)(mn.x + e.x); c.y = (float)(mn.y + e.y); c.z = (float)(mn.z + e.z);
                b.extents = e; b.center = c;
            }
            catch (Exception ex) { Loading.Una("road box", ex); b.Expand(new Vector3(20f, 80f, 20f)); alto = Mathf.Max(alto, 40f); rag += 10f; }
            if (seg == memoPer && seg != 0) { memoB = b; memoSup = superficieSu; memoAlto = alto; memoRag = rag; memoOk = true; }
            return b;
        }


        // [revision 4] diagnostics: for every network used in the city, the margins that the lane props add to the
        // boxes (height and radius) and the prop that determines them. A long prop (cables, catenaries) or a very tall one inflates the
        // boxes of segments, of 64 m cells and of whole areas by tens of meters: here you can see which networks.
        static void ScriviMargini()
        {
            NetSegment[] sb = NetManager.instance.m_segments.m_buffer;
            int[] uso = new int[65536];
            for (int i = 1; i < sb.Length; i++) if (sb[i].m_flags != NetSegment.Flags.None) uso[sb[i].m_infoIndex]++;
            System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
            System.Text.StringBuilder t = new System.Text.StringBuilder();
            t.Append("network;segments;half_width;prop_height;prop_radius;lights;effects;max_prop_distance;mesh_min;mesh_max;mesh_half_width;tallest_prop;tallest_m;widest_prop;widest_m\n");
            uint n = (uint)PrefabCollection<NetInfo>.LoadedCount();
            for (uint i = 0; i < n; i++)
            {
                NetInfo ni = PrefabCollection<NetInfo>.GetLoaded(i);
                if (ni == null) continue;
                int idx = ni.m_prefabDataIndex;
                if (idx < 0 || idx >= 65536 || uso[idx] == 0) continue;
                NetworkBounds l = Limiti(ni, idx);
                string nAlto = "", nRag = ""; float mAlto = 0f, mRag = 0f;
                try
                {
                    if (ni.m_lanes != null)
                        foreach (NetInfo.Lane lane in ni.m_lanes)
                        {
                            if (lane == null || lane.m_laneProps == null || lane.m_laneProps.m_props == null) continue;
                            foreach (NetLaneProps.Prop pr in lane.m_laneProps.m_props)
                            {
                                if (pr == null) continue;
                                float alto = 0f, rag = 0f; bool b1 = false, b2 = false;
                                PropInfo pi = pr.m_finalProp != null ? pr.m_finalProp : pr.m_prop;
                                DimProp(pi, ref alto, ref rag, ref b1, ref b2);
                                TreeInfo ti = pr.m_finalTree != null ? pr.m_finalTree : pr.m_tree;
                                if (ti != null && ti.m_generatedInfo != null)
                                {
                                    float sc = ti.m_maxScale > 0f ? ti.m_maxScale : 1f;
                                    Vector3 sz = ti.m_generatedInfo.m_size * sc;
                                    alto = Mathf.Max(alto, sz.y); rag = Mathf.Max(rag, Mathf.Max(sz.x, sz.z) * 0.5f);
                                }
                                string nome = pi != null ? pi.name : (ti != null ? ti.name : "");
                                float a = alto + Mathf.Max(0f, pr.m_position.y);
                                float r = rag + Mathf.Max(0f, Mathf.Abs(lane.m_position + pr.m_position.x) - ni.m_halfWidth);
                                if (a > mAlto) { mAlto = a; nAlto = nome; }
                                if (r > mRag) { mRag = r; nRag = nome; }
                            }
                        }
                }
                catch (Exception) { }
                t.Append((ni.name ?? "").Replace(';', ',')).Append(';').Append(uso[idx]).Append(';')
                 .Append(ni.m_halfWidth.ToString("0.0", ci)).Append(';').Append(l.alto.ToString("0.0", ci)).Append(';').Append(l.rag.ToString("0.0", ci)).Append(';')
                 .Append(l.luci ? "1" : "0").Append(';').Append(l.particelle ? "1" : "0").Append(';')
                 .Append(l.distProp == float.MaxValue ? "always" : ni.m_maxPropDistance.ToString("0", ci)).Append(';')
                 .Append(l.haMesh ? l.meshMin.ToString("0.0", ci) : "").Append(';').Append(l.haMesh ? l.meshMax.ToString("0.0", ci) : "").Append(';').Append(l.haMesh ? l.meshLarg.ToString("0.0", ci) : "").Append(';')
                 .Append((nAlto ?? "").Replace(';', ',')).Append(';').Append(mAlto.ToString("0.0", ci)).Append(';')
                 .Append((nRag ?? "").Replace(';', ',')).Append(';').Append(mRag.ToString("0.0", ci)).Append('\n');
            }
            File.WriteAllText(Path.Combine(Settings.CartellaDati(), "network_margins.csv"), t.ToString());
        }

        // ---- [revision 4] REAL heights of the surface of a node. The game box for a node is
        // "position + m_minHeight/m_maxHeight" merged with the CORNERS of the segments (NetNode.UpdateBounds), without heights
        // added to the corners: from there the surface height cannot be derived as for segments. With sloped
        // intersections (Node Controller: slope, twist, corner heights) a corner can be up to m_maxHeight above or
        // m_minHeight below the node position without the game box changing, and the tight box left it
        // out. Here the real corners are read (NetSegment.CalculateCorner, the same call the game and Node
        // Controller use) and the minimum and maximum height is kept in memory; it is reread if the game box changes
        // and anyway every ~900-1150 frames (a change in height only may not change the box).
        static float[] nodoGiu = new float[65536], nodoSu = new float[65536];
        static Vector3[] nodoLim = new Vector3[65536 * 2];
        static int[] nodoFrame = new int[65536];
        static bool[] nodoPronto = new bool[65536];

        static int nodoFrameConto = -1, nodoLetti;

        // conLimite: at most 150 readings per frame (camera turning toward an area never seen: thousands of
        // new nodes in one frame); beyond that, this time the node uses the game box (tall, safe)
        static bool QuoteNodo(ushort id, Bounds b0, bool conLimite, out float giu, out float su)
        {
            // [revision 13] as for segment stretches: center and half sizes, exact comparison (before min and max
            // with Unity's "==": eight calls per intersection at every frame); the age is checked first
            if (nodoPronto[id] && frameCorrente - nodoFrame[id] < 900 + (id & 255) && frameCorrente >= nodoFrame[id])
            {
                Vector3 bc = b0.center, be = b0.extents;
                Vector3[] lp = nodoLim; int li = 2 * id;
                if (lp[li].x == bc.x && lp[li].y == bc.y && lp[li].z == bc.z && lp[li + 1].x == be.x && lp[li + 1].y == be.y && lp[li + 1].z == be.z)
                { giu = nodoGiu[id]; su = nodoSu[id]; return !float.IsNaN(giu); }
            }
            giu = float.NaN; su = float.NaN;
            if (conLimite)
            {
                if (nodoFrameConto != frameCorrente) { nodoFrameConto = frameCorrente; nodoLetti = 0; }
                if (++nodoLetti > 150) return false;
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
                    bool inizio = sb[sg].m_startNode == id;
                    for (int lato = 0; lato < 2; lato++)
                    {
                        Vector3 p, d; bool sm;
                        sb[sg].CalculateCorner(sg, true, inizio, lato == 0, out p, out d, out sm);
                        // the curves between the corners (control points along the corner direction) can go up or
                        // down beyond the corner: slope of the direction x distance in plan from the node center
                        float oriz = Mathf.Sqrt(d.x * d.x + d.z * d.z);
                        float dx = p.x - pn.x, dz = p.z - pn.z;
                        float extra = Mathf.Abs(d.y) / Mathf.Max(0.05f, oriz) * Mathf.Sqrt(dx * dx + dz * dz);
                        if (extra > 10f) extra = 10f;
                        if (p.y - extra < lo) lo = p.y - extra;
                        if (p.y + extra > hi) hi = p.y + extra;
                    }
                }
                if (!float.IsNaN(lo + hi) && !float.IsInfinity(lo + hi)) { giu = lo; su = hi; }
            }
            catch (Exception ex) { Loading.Una("intersection heights", ex); giu = float.NaN; su = float.NaN; }
            nodoGiu[id] = giu; nodoSu[id] = su;
            nodoLim[2 * id] = b0.center; nodoLim[2 * id + 1] = b0.extents;   // [revision 13]
            nodoFrame[id] = frameCorrente; nodoPronto[id] = true;
            return !float.IsNaN(giu);
        }

        // [revision 36] MODELS OF A NODE. At an intersection the game draws, for every arm, the node models of the network of THAT arm
        // (NetNode.RefreshJunctionData and RenderInstance: Info of the segment), not only those of the node's own network. The
        // sizes of the arms with another network are added to those of the node: before, where networks of different height
        // meet (cable poles, barriers), the taller pieces stuck out of the tested box. The box can only grow.
        static float brMin, brMax, brLato, brExtraY;

        // true if at least one arm has another network; recinti = at least one arm has fences
        static bool UnisciBracci(ushort id, NetInfo info, int infoIdx, NetworkBounds l, out bool recinti)
        {
            brMin = l.meshMin; brMax = l.meshMax; brLato = Lato(info, l, K_LATO); brExtraY = l.extraY;
            recinti = false;
            bool altra = false;
            NetManager nm = NetManager.instance;
            NetNode[] nb = nm.m_nodes.m_buffer;
            NetSegment[] sb = nm.m_segments.m_buffer;
            for (int i = 0; i < 8; i++)
            {
                ushort sg = nb[id].GetSegment(i);
                if (sg == 0) continue;
                if (sb[sg].m_leftFenceInfoIndex != 65535 || sb[sg].m_rightFenceInfoIndex != 65535) recinti = true;
                int qi = sb[sg].m_infoIndex;
                if (qi == infoIdx) continue;
                NetInfo q = sb[sg].Info;
                if ((object)q == null) continue;
                altra = true;
                NetworkBounds lq = Limiti(q, qi);
                // models not readable: the heights declared by the author
                float su = lq.haMesh ? lq.meshMax : q.m_maxHeight, giu = lq.haMesh ? lq.meshMin : q.m_minHeight;
                if (giu < brMin) brMin = giu;
                if (su > brMax) brMax = su;
                if (lq.extraY > brExtraY) brExtraY = lq.extraY;
                float lato = Lato(q, lq, K_LATO);
                if (lato > brLato) brLato = lato;
            }
            return altra;
        }

        // box of a NODE: in plan the game one (real corners, also moved by Node Controller, because the game
        // recomputes it from the corners) plus the part of the models beyond the roadway; in height the real corner heights
        // with the real heights of the models. If the corners cannot be read: game box (tall, but safe).
        public static Bounds ScatolaNodo(ushort id, Bounds b, NetInfo info, int infoIdx, bool conLimite, out float superficieSu)
        {
            superficieSu = b.max.y;
            if ((object)info == null) { b.Expand(new Vector3(10f, 20f, 10f)); return b; }
            NetworkBounds l = Limiti(info, infoIdx);
            superficieSu = b.max.y - info.m_maxHeight;
            float giu, su;
            Vector3 mn = b.min, mx = b.max;
            float supGiu = b.min.y, supSu = b.max.y;   // surface heights for the fences (conservative if not readable)
            bool recinti;
            bool altra = UnisciBracci(id, info, infoIdx, l, out recinti);   // [revision 36]
            if (l.haMesh)
            {
                if (QuoteNodo(id, b, conLimite, out giu, out su))
                {
                    mn.y = Mathf.Max(mn.y + Mathf.Min(0f, brMin) - 0.1f, giu + brMin - 0.1f);
                    mx.y = Mathf.Min(mx.y + Mathf.Max(0f, brMax) + 0.1f, su + brMax + 0.1f);
                    superficieSu = su; supGiu = giu; supSu = su;
                }
                else
                {
                    mn.y += Mathf.Min(0f, brMin) - 0.1f;
                    mx.y += Mathf.Max(0f, brMax) + 0.1f;
                    superficieSu = b.max.y;
                }
            }
            else if (altra)   // models of the node's network not readable: game box, plus the arms with another network
            {
                mn.y += Mathf.Min(0f, brMin) - 0.1f;
                mx.y += Mathf.Max(0f, brMax) + 0.1f;
            }
            if (l.haMesh || altra) { mn.x -= brLato; mn.z -= brLato; mx.x += brLato; mx.z += brLato; }
            // [fable_mesh] bend nodes: they draw the SEGMENT models, including those that follow the terrain or move with the wind
            mn.y -= brExtraY; mx.y += brExtraY;
            // [fable_mesh] fences of the connected segments: at intersections the node draws them
            if (recinti)
            {
                try
                {
                    NetManager nm = NetManager.instance;
                    NetSegment[] sb = nm.m_segments.m_buffer;
                    float na = 0f, nr = 0f;
                    NetworkBounds senzaAlberi = vuoti;
                    for (int i = 0; i < 8; i++)
                    {
                        ushort sg = nm.m_nodes.m_buffer[id].GetSegment(i);
                        if (sg == 0 || (sb[sg].m_leftFenceInfoIndex == 65535 && sb[sg].m_rightFenceInfoIndex == 65535)) continue;
                        AggiunteSegmento(sg, senzaAlberi, supGiu, supSu, ref mn, ref mx, ref na, ref nr);
                    }
                }
                catch (Exception ex) { Loading.Una("road additions", ex); mn.y -= 20f; mx.y += 30f; }
            }
            b.SetMinMax(mn, mx);
            return b;
        }
        static readonly NetworkBounds vuoti = new NetworkBounds();

        // The game box is "surface + m_minHeight .. surface + m_maxHeight", heights written by the author
        // (often 5 m even for roads, tracks, curbs and flat surfaces a few centimeters tall, and sometimes too
        // little for catenaries or barriers). The surface height is derived and the REAL heights of the models are used.
        // superficieSu = maximum surface height (base for the lane props)
        public static Bounds ScatolaVera(Bounds b, NetInfo info, int infoIdx, out float superficieSu)
        {
            if ((object)info == null) { superficieSu = b.max.y; b.Expand(new Vector3(10f, 20f, 10f)); return b; }
            float superficieGiu;
            return ScatolaVera(b, info, Limiti(info, infoIdx), out superficieSu, out superficieGiu);
        }

        // [revision 32] It runs for every segment and node at every frame. Bounds.min / max / SetMinMax and the Vector3
        // operators inside them are calls that Mono does not inline: here the same operations, in the same order, on single
        // numbers. Every (float) stands where Unity stored the value in a Vector3: the result is identical to the last bit.
        // superficieGiu = lowest surface height. info must not be null.
        static Bounds ScatolaVera(Bounds b, NetInfo info, NetworkBounds l, out float superficieSu, out float superficieGiu)
        {
            Vector3 c = b.center, e = b.extents;
            float x0 = (float)(c.x - e.x), y0 = (float)(c.y - e.y), z0 = (float)(c.z - e.z);
            float x1 = (float)(c.x + e.x), y1 = (float)(c.y + e.y), z1 = (float)(c.z + e.z);
            float sGiu = y0 - info.m_minHeight, sSu = y1 - info.m_maxHeight;
            superficieSu = sSu; superficieGiu = sGiu;
            if (l.haMesh)
            {
                y0 = (float)(sGiu + l.meshMin - 0.1f);
                y1 = (float)(sSu + l.meshMax + 0.1f);
                float lato = Lato(info, l, K_LATO);
                x0 = (float)(x0 - lato); z0 = (float)(z0 - lato); x1 = (float)(x1 + lato); z1 = (float)(z1 + lato);
            }
            y0 = (float)(y0 - l.extraY); y1 = (float)(y1 + l.extraY);   // [fable_mesh] networks that follow the terrain, cables in the wind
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
        const int MAX_PEZZI = 4;
        static float[] pezzi = new float[65536 * MAX_PEZZI * 6];
        static byte[] nPezzi = new byte[65536];
        static uint[] chiavePezzi = new uint[65536];
        // [fable_mesh] maximum distance between the two edges / (2 x halfWidth): see Lato
        static float[] kPezzi = new float[65536];
        static Vector3[] limPezzi = new Vector3[65536 * 2];
        static readonly Vector3[] cp = new Vector3[12];

        static void Sotto(Vector3 a, Vector3 b, Vector3 c, Vector3 d, float t0, float t1, Vector3[] o, int k)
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
        static int PezziSegmento(ushort id, NetInfo info)
        {
            NetSegment[] sb = NetManager.instance.m_segments.m_buffer;
            Bounds bb = sb[id].m_bounds;
            uint chiave = sb[id].m_modifiedIndex * 2654435761u ^ (uint)sb[id].m_flags ^ ((uint)sb[id].m_infoIndex << 16);
            // [revision 13] the game box is compared by CENTER and HALF SIZES (the two real fields of Bounds,
            // read without calculations), number by number. Before: bb.min and bb.max (two Vector3 subtractions) and two Unity
            // "==" (two more subtractions and two lengths): eight calls per segment at every frame. The
            // exact comparison is stricter than Unity's (which tolerates 1e-5): at worst the stretches are recomputed
            // one extra time, with the current data.
            if (nPezzi[id] != 0 && chiavePezzi[id] == chiave)
            {
                Vector3 bc = bb.center, be = bb.extents;
                Vector3[] lp = limPezzi; int li = 2 * id;
                if (lp[li].x == bc.x && lp[li].y == bc.y && lp[li].z == bc.z && lp[li + 1].x == be.x && lp[li + 1].y == be.y && lp[li + 1].z == be.z)
                    return nPezzi[id] == 255 ? 0 : nPezzi[id];
            }
            nPezzi[id] = 0;
            // fences with another network (special edges): the game box is kept
            // (65535 = no fence; LeftFenceInfo in that case returns null, not the network itself)
            if (sb[id].m_leftFenceInfoIndex != 65535 || sb[id].m_rightFenceInfoIndex != 65535) { MemoPezzi(id, chiave, bb, 255); return 0; }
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
            float poli = (m1 - m0).magnitude + (m2 - m1).magnitude + (m3 - m2).magnitude, corda = (m3 - m0).magnitude;
            if (float.IsNaN(poli) || poli > 5000f) { MemoPezzi(id, chiave, bb, 255); return 0; }
            int n = poli - corda < 0.5f ? 1 : (poli < 40f ? 2 : MAX_PEZZI);
            {
                // the distance between the two edges at every point is a weighted average of these four (same Bezier weights)
                float dm = Mathf.Max(Mathf.Max((sr - sl).magnitude, (b1 - a1).magnitude), Mathf.Max((b2 - a2).magnitude, (el - er).magnitude));
                float kk = info.m_halfWidth > 0.01f ? dm / (2f * info.m_halfWidth) : 8f;
                kPezzi[id] = float.IsNaN(kk) ? 8f : Mathf.Clamp(kk, 1f, 8f);
            }
            // the lanes (and their props: traffic lights, street lights) reach the center of the nodes, beyond the corners
            NetNode[] nb = NetManager.instance.m_nodes.m_buffer;
            Vector3 pS = nb[sb[id].m_startNode].m_position, pE = nb[sb[id].m_endNode].m_position;
            Vector3 dS = sb[id].m_startDirection, dE = sb[id].m_endDirection;
            float hw = info.m_halfWidth;
            Vector3 perS = new Vector3(-dS.z, 0f, dS.x).normalized * hw, perE = new Vector3(-dE.z, 0f, dE.x).normalized * hw;
            int baseI = id * MAX_PEZZI * 6;
            for (int i = 0; i < n; i++)
            {
                float t0 = (float)i / n, t1 = (float)(i + 1) / n;
                Sotto(sl, a1, a2, er, t0, t1, cp, 0);
                Sotto(sr, b1, b2, el, t0, t1, cp, 4);
                int nk = 8;
                if (i == 0) { cp[nk++] = pS + perS; cp[nk++] = pS - perS; }
                if (i == n - 1) { cp[nk++] = pE + perE; cp[nk++] = pE - perE; }
                // axis: from the start center to the end center of the stretch, in plan
                Vector3 c0 = (cp[0] + cp[4]) * 0.5f, c1 = (cp[3] + cp[7]) * 0.5f;
                float ux = c1.x - c0.x, uz = c1.z - c0.z, ul = Mathf.Sqrt(ux * ux + uz * uz);
                if (ul < 0.01f) { ux = cp[4].x - cp[0].x; uz = cp[4].z - cp[0].z; ul = Mathf.Sqrt(ux * ux + uz * uz); float t = ux; ux = -uz; uz = t; }
                if (ul < 0.01f) { MemoPezzi(id, chiave, bb, 255); return 0; }
                ux /= ul; uz /= ul;
                float mnU = float.MaxValue, mxU = float.MinValue, mnV = float.MaxValue, mxV = float.MinValue;
                for (int k = 0; k < nk; k++)
                {
                    float pu = cp[k].x * ux + cp[k].z * uz, pv = -cp[k].x * uz + cp[k].z * ux;
                    if (pu < mnU) mnU = pu; if (pu > mxU) mxU = pu; if (pv < mnV) mnV = pv; if (pv > mxV) mxV = pv;
                }
                float cu = (mnU + mxU) * 0.5f, cv = (mnV + mxV) * 0.5f;
                int o = baseI + i * 6;
                pezzi[o] = cu * ux - cv * uz;      // center x
                pezzi[o + 1] = cu * uz + cv * ux;  // center z
                pezzi[o + 2] = ux; pezzi[o + 3] = uz;
                pezzi[o + 4] = (mxU - mnU) * 0.5f; pezzi[o + 5] = (mxV - mnV) * 0.5f;
            }
            MemoPezzi(id, chiave, bb, n);
            return n;
        }

        static void MemoPezzi(ushort id, uint chiave, Bounds bb, int n)
        {
            chiavePezzi[id] = chiave; limPezzi[2 * id] = bb.center; limPezzi[2 * id + 1] = bb.extents;   // [revision 13] center and half sizes
            nPezzi[id] = (byte)n;
        }

        // test of the stretches: hidden (1) only if all of them are; 0 as soon as one is visible; 2 = shadow in view
        static int ValutaPezzi(ushort id, int n, float margLat, float margLon, float y0, float y1, bool ombra, float terreno)
        {
            int baseI = id * MAX_PEZZI * 6;
            int r = 1;
            float cy = (y0 + y1) * 0.5f, ey = (y1 - y0) * 0.5f;
            for (int i = 0; i < n; i++)
            {
                int o = baseI + i * 6;
                float cx = pezzi[o], cz = pezzi[o + 1], ux = pezzi[o + 2], uz = pezzi[o + 3];
                float hu = pezzi[o + 4] + margLon, hv = pezzi[o + 5] + margLat;
                float rg = Mathf.Sqrt(hu * hu + hv * hv + ey * ey);
                // [revision 6] cell before the corners. The corners are (cx + su * ux) - sv * uz and (cz + su * uz) + sv * ux
                // with su = +-hu and sv = +-hv: minimum and maximum come from the absolute values of the four products
                float qy0 = y0 < y1 ? y0 : y1, qy1 = y0 < y1 ? y1 : y0;
                if (!float.IsNaN(terreno) && terreno < qy0) qy0 = terreno;
                int ri;
                // cylinder test (axis on the center of the stretch; with an elevated network the shadow falls down to the terrain:
                // the low height is that of the terrain), then the cell
                // [revision 13] the four products of the rectangle (pa..pd) are needed only for the cell test: they are
                // computed after the cylinder, which alone decides most of the stretches (same numbers, same order of tests)
                if (CilindroNasconde(cx, cy, cz, qy0, qy1, Mathf.Sqrt(hu * hu + hv * hv) * 1.0001f, 0f, rg, ombra)) ri = 1;
                else
                {
                float pa = hu * ux, pb = hv * uz, pc = hu * uz, pd = hv * ux;
                if (pa < 0f) pa = -pa; if (pb < 0f) pb = -pb; if (pc < 0f) pc = -pc; if (pd < 0f) pd = -pd;
                // [revision 29c] containment of the stretch's own box (the cell's shadow base already reaches the terrain)
                if (CellaNasconde(cx - pa - pb, y0 < y1 ? y0 : y1, cz - pc - pd, cx + pa + pb, qy1, cz + pc + pd, cx, cy, cz, rg)) ri = 1;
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
                    ri = Valuta(ombra, cx, cy, cz, rg, terreno);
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
        // as long as the point (x, z) is identical and versioneQuote has not increased (the same rule as the terrain memories
        // of revision 12), and anyway reread every 256-383 frames. Same number as before, so same result.
        static readonly float[] rtX = new float[2 * 65536], rtZ = new float[2 * 65536], rtQ = new float[2 * 65536];
        static readonly int[] rtVer = new int[2 * 65536], rtF = InitRt();
        static int[] InitRt() { int[] a = new int[2 * 65536]; for (int i = 0; i < a.Length; i++) a[i] = int.MinValue / 2; return a; }

        // k = segment number, or 65536 + intersection number
        static float TerrenoRete(int k, float x, float z)
        {
            int v = Interlocked.CompareExchange(ref versioneQuote, 0, 0);
            int eta = frameCorrente - rtF[k];
            if (rtVer[k] == v && rtX[k] == x && rtZ[k] == z && eta >= 0 && eta < 256 + (k & 127)) return rtQ[k];
            float q = TerrainManager.instance.SampleRawHeightSmooth(new Vector3(x, 0f, z));
            rtX[k] = x; rtZ[k] = z; rtQ[k] = q; rtVer[k] = v; rtF[k] = frameCorrente;
            return q;
        }

        static bool Rete(int cat, int tipo, ushort id, Bounds b, NetInfo info, int infoIdx)
        {
            bool conProp;
            return Rete(cat, tipo, id, b, info, infoIdx, out conProp);
        }

        // does the game draw the network props at this distance? (same calculation used by Rete)
        static bool ConProp(ushort seg, Bounds b, NetInfo info, int infoIdx)
        {
            if ((object)info == null) return true;
            NetworkBounds l = Limiti(info, infoIdx);
            if (l.alto <= 0f && l.rag <= 0f) return false;
            if (l.distProp == float.MaxValue) return true;
            // [fable_mesh] same box as Rete (with fences): otherwise the two calculations can diverge
            float supC, altoC, ragC;
            b = ScatolaSegmento(seg, b, info, infoIdx, out supC, out altoC, out ragC);
            Vector3 mn = b.min, mx = b.max;
            float ddx = Mathf.Max(0f, Mathf.Max(mn.x - camL.x, camL.x - mx.x));
            float ddz = Mathf.Max(0f, Mathf.Max(mn.z - camL.z, camL.z - mx.z));
            float dp = Mathf.Max(info.m_maxPropDistance, skinsPresenti == 1 ? 1000f : 0f) + 20f;
            return ddx * ddx + ddz * ddz < dp * dp;
        }

        static bool Rete(int cat, int tipo, ushort id, Bounds b, NetInfo info, int infoIdx, out bool conPropOut)
        {
            conPropOut = false;
            if (Prepara() == 0) return false;
            long t0 = Inizio();
            int slot = SlotId(tipo, id);
            if (VisibileDaPoco(slot, cat)) { Fine(t0, cat); return false; }
            if (NascostoFermo(slot, cat)) { Fine(t0, cat); return true; }
            bool conInfo = (object)info != null;   // [revision 5] simple comparison (see note in PrefixEdificio)
            NetworkBounds l = conInfo ? Limiti(info, infoIdx) : new NetworkBounds { alto = 20f, rag = 10f, luci = true, distProp = float.MaxValue };
            float superficie;
            // [revision 4] NODES: for a node the game draws only its models (NetNode.RenderInstance: Graphics.DrawMesh
            // and that's it); props, trees, street lights and lane effects are drawn by the SEGMENT (NetLane.RenderInstance), which
            // already has its box with those margins and the prop-by-prop checks. Before, the node also took the height and
            // radius of the props (tens of meters with cables, catenaries, trees) and the margins of lights and effects: a huge
            // box for an asphalt slab, almost never covered and with a very long "possible" shadow.
            bool nodo = tipo == 3 && conInfo;
            float altoS = l.alto, ragS = l.rag;
            if (nodo) b = ScatolaNodo(id, b, info, infoIdx, true, out superficie);
            else if (tipo == 2 && conInfo) b = ScatolaSegmento(id, b, info, infoIdx, out superficie, out altoS, out ragS);
            else b = ScatolaVera(b, info, infoIdx, out superficie);
            Vector3 mn = b.min, mx = b.max;
            // distance from the camera to the rectangle
            // [revision 13] maximums written by hand (Mathf.Max(a, b) is "a > b ? a : b": same numbers, six fewer calls)
            float ddx = mn.x - camL.x, ddx2 = camL.x - mx.x; if (!(ddx > ddx2)) ddx = ddx2; if (0f > ddx) ddx = 0f;
            float ddz = mn.z - camL.z, ddz2 = camL.z - mx.z; if (!(ddz > ddz2)) ddz = ddz2; if (0f > ddz) ddz = 0f;
            float dp = l.distProp == float.MaxValue || !conInfo ? float.MaxValue : Mathf.Max(info.m_maxPropDistance, skinsPresenti == 1 ? 1000f : 0f) + 20f;
            bool conProp = !nodo && (dp == float.MaxValue || ddx * ddx + ddz * ddz < dp * dp);
            conPropOut = conProp && (l.alto > 0f || l.rag > 0f);
            float alto = conProp ? altoS : 0f, rag = conProp ? ragS : 0f;
            float marg = nodo ? 0f : ((conProp && l.particelle) ? EFFETTI : (notte && l.luci ? LUCE : 0f));
            float o = rag + marg;
            // the props stand on the surface: the top is the higher of model and surface + props
            float cima = Mathf.Max(mx.y, superficie + alto);
            int np = 0;
            if (tipo == 2 && conInfo) { try { np = PezziSegmento(id, info); } catch (Exception) { np = 0; } }
            if (np == 0) PuntiAABB(mn.x - o, mn.y - marg, mn.z - o, mx.x + o, cima + marg, mx.z + o);
            Vector3 c = b.center;
            // shadow: it counts if there are drawn props, if the model is tall, or if the network is elevated (the shadow falls
            // on the terrain below); an at-grade road without props is almost flat and its shadow is not visible
            float terreno = float.NaN;
            bool ombra = conProp || (l.haMesh && l.meshMax - l.meshMin > 1.5f) || (nodo && brMax - brMin > 1.5f);   // [revision 36] arms too (ScatolaNodo)
            if (ombreAttive || ombreIgnote)
            {
                try
                {
                    float tq;
                    if (tipo == 2 && memoTqOk && id == memoPer) tq = memoTq;
                    else
                    {
                        // [revision 13] from the memory per segment / intersection (see TerrenoRete)
                        if (tipo == 2) tq = TerrenoRete(id, c.x, c.z);
                        else if (tipo == 3) tq = TerrenoRete(65536 + id, c.x, c.z);
                        else tq = TerrainManager.instance.SampleRawHeightSmooth(c);
                        if (tipo == 2 && memoOk && id == memoPer) { memoTq = tq; memoTqOk = true; }   // same center as the box in memory
                    }
                    if (mn.y > tq + 1.5f) { ombra = true; terreno = tq; }
                }
                catch (Exception) { }
            }
            int r;
            if (np > 0)
            {
                // models wider than the roadway (sidewalks, barriers) + props + lights/effects + 0.3 m
                float lato = Lato(info, l, kPezzi[id]);
                r = ValutaPezzi(id, np, lato + o + 0.3f, lato + o + 0.3f, mn.y - marg, cima + marg, ombra, terreno);
            }
            else
            {
                // [revision 6] cylinder test around the rectangle written by PuntiAABB above (axis on the center,
                // radius = farthest corner in plan; with an elevated network the low height is that of the terrain)
                float ragA = b.extents.magnitude + o + alto;
                float hx0 = c.x - (mn.x - o), hx1 = mx.x + o - c.x, hz0 = c.z - (mn.z - o), hz1 = mx.z + o - c.z;
                if (hx1 > hx0) hx0 = hx1; if (hz1 > hz0) hz0 = hz1;
                float qy0 = mn.y - marg;
                if (!float.IsNaN(terreno) && terreno < qy0) qy0 = terreno;
                if (CilindroNasconde(c.x, c.y, c.z, qy0, cima + marg, Mathf.Sqrt(hx0 * hx0 + hz0 * hz0) * 1.0001f, 0f, ragA, ombra)) r = 1;
                else r = Valuta(ombra, c.x, c.y, c.z, ragA, terreno);
            }
            Ricorda(slot, r);
            bool so;
            bool nasc = Esito(cat, r, false, out so);
            Fine(t0, cat);
            return nasc;
        }

        public static bool PrefixSegmento(RenderManager.CameraInfo cameraInfo, ushort segmentID, int layerMask, out bool __state)
        {
            __state = SoloCorsieAttiva;
            Figli = 0;
            if (OmbreAttive) { ombOgg = CAT_STRADE + 1; oggId = segmentID; ombOggStato = 0; ombFig = 0; }   // [revision 7]
            memoPer = segmentID; memoOk = false; memoTqOk = false;
            try
            {
                NetSegment[] buf = NetManager.instance.m_segments.m_buffer;
                NetInfo ni = buf[segmentID].Info;
                // [revision 4] as for nodes: if neither the network nor its props are in a layer drawn one by one
                // in this square, the game exits immediately without drawing anything: no check to do
                if ((object)ni != null && (layerMask & (ni.m_netLayers | ni.m_propLayers)) == 0) return true;
                // [revision 36] problem icon: a segment skipped because small or covered still gives its icon to the game
                Notification.ProblemStruct problemi = buf[segmentID].m_problems;   // read once (the simulation thread can change it)
                bool conIcona = problemi.IsNotNone && buf[segmentID].m_flags != NetSegment.Flags.None;
                if (conIcona && (object)ni == null) return true;
                if (RetePiccola(cameraInfo, false, segmentID, buf[segmentID].m_bounds, ni, buf[segmentID].m_infoIndex))
                {
                    if (conIcona) IconaRete(cameraInfo, CAT_STRADE, 2, segmentID, buf[segmentID].m_middlePosition, ni, layerMask, problemi);
                    return false;
                }
                if (!Attiva) return true;
                Bounds b0 = buf[segmentID].m_bounds;
                int nidx = buf[segmentID].m_infoIndex;
                bool conProp;
                if (Rete(CAT_STRADE, 2, segmentID, b0, ni, nidx, out conProp))
                {
                    if (conIcona) IconaRete(cameraInfo, CAT_STRADE, 2, segmentID, buf[segmentID].m_middlePosition, ni, layerMask, problemi);
                    return false;
                }
                // the segment is visible only because of some prop (street light, tree): if the road alone is covered,
                // only props and trees are drawn, each with its own check. ConProp is recomputed here (and not taken from
                // Rete) because when Rete exits immediately for "recently visible" it does not compute it: the road would flicker.
                if (modo != 0 && Settings.OcclusioneReale && Settings.OccCategoria[CAT_STRADE])
                {
                    long t0 = Inizio();
                    int slot = SlotId(4, segmentID);
                    // [revision 3] same memory as the other objects also for the surface: before, with a still
                    // camera, a visible surface was rechecked every 3-18 frames and a covered one (or with only its
                    // shadow in view) at EVERY frame, with a full check and a terrain height reading
                    if (VistoDaPoco(slot)) { Fine(t0, CAT_STRADE); return true; }
                    // [revision 31] after the memory and not before it: both answers draw the road whole, and ConProp measures
                    // the segment again (it was done at every frame for every visible road)
                    if (!ConProp(segmentID, b0, ni, nidx)) { Fine(t0, CAT_STRADE); return true; }
                    // [revision 6] view changed in this frame: nothing to find (see vistaCambiataFrame)
                    if (vistaCambiataFrame != frameCorrente && mem[slot].verNasc == versioneVista && mem[slot].chiave == chiaveUltima)
                    {
                        if (ValidoLocale(mem[slot].stampa, mem[slot].rett, mem[slot].gruppo))
                        {
                            Fine(t0, CAT_STRADE);
                            SoloCorsieAttiva = true; superficiNascoste++;
                            return true;
                        }
                        mem[slot].verNasc = 0;
                    }
                    float supS, altoS, ragS;
                    Bounds b = ScatolaSegmento(segmentID, b0, ni, nidx, out supS, out altoS, out ragS);
                    Vector3 mn = b.min, mx = b.max;
                    float terreno = float.NaN;
                    try
                    {
                        float tq;
                        if (memoTqOk && memoOk) tq = memoTq;   // already read by Rete for the same center
                        else { Vector3 bc = b.center; tq = TerrenoRete(segmentID, bc.x, bc.z); }   // [revision 13] with memory
                        if (mn.y > tq + 1.5f) terreno = tq;
                    }
                    catch (Exception) { }
                    int np = 0;
                    try { np = PezziSegmento(segmentID, ni); } catch (Exception) { np = 0; }
                    int r;
                    if (np > 0)
                    {
                        NetworkBounds lr = Limiti(ni, nidx);
                        float lato = Lato(ni, lr, kPezzi[segmentID]);
                        r = ValutaPezzi(segmentID, np, lato + 0.3f, lato + 0.3f, mn.y, mx.y, true, terreno);
                    }
                    else
                    {
                        PuntiAABB(mn.x, mn.y, mn.z, mx.x, mx.y, mx.z);
                        r = Valuta(true, b.center.x, b.center.y, b.center.z, b.extents.magnitude, terreno);
                    }
                    // body covered but shadow in view (2): the road is drawn, for the memory it counts as visible
                    Ricorda(slot, r == 1 ? 1 : 0);
                    Fine(t0, CAT_STRADE);
                    if (r == 1) { SoloCorsieAttiva = true; superficiNascoste++; }
                }
            }
            catch (Exception ex) { Loading.Una("roads", ex); }
            finally { memoPer = 0; memoOk = false; memoTqOk = false; }
            return true;
        }

        // ================= terrain and water. The game draws them in tiles (TerrainPatch.RenderSubPatch): same tile
        // for terrain, cliff details and water; near the camera the tile splits into 4 children (recursion).
        // A hidden tile skips its whole branch. Extra caution because an error here would be very visible (sky instead
        // of terrain): only with the exact buffer of this frame, box widened by 2 m on the sides and below and
        // 4 m above (cliff details), water of the two animation frames, shadow that can fall up to 50 m
        // lower. The terrain casts shadows: if the tile is covered but its shadow is not, only the shadow is drawn.
        public static bool PrefixTerreno(TerrainPatch __instance, int level, int x, int z, Vector3 position, float patchSize, out bool __state)
        {
            __state = SoloOmbraAttiva;
            if (!Attiva || !Settings.Attivo) return true;
            try
            {
                if (Prepara() != 1) return true;
                TerrainManager.CellBounds cb = TerrainManager.instance.GetBounds(x, z, level + 1);
                float mnY = cb.m_minHeight * 0.015625f, mxY = cb.m_maxHeight * 0.015625f;
                TerrainPatch.WaterHeightFrame[] wh = __instance.m_waterHeight;
                if (wh != null)
                    for (int i = 0; i < wh.Length; i++) { mnY = Mathf.Min(mnY, wh[i].m_waterMinY); mxY = Mathf.Max(mxY, wh[i].m_waterMaxY); }
                long t0 = Inizio();
                float h = patchSize * 0.5f + 2f;
                float y0 = mnY - 2f, y1 = mxY + 4f;
                PuntiAABB(position.x - h, y0, position.z - h, position.x + h, y1, position.z + h);
                int r = Valuta(true, position.x, (y0 + y1) * 0.5f, position.z, Mathf.Sqrt(2f * h * h + 0.25f * (y1 - y0) * (y1 - y0)), y0 - 50f);
                bool so;
                bool salta = Esito(CAT_TERRENO, r, true, out so);
                Fine(t0, CAT_TERRENO);
                if (salta) return false;
                // a visible child inside a "shadow only" parent goes back to being drawn normally
                SoloOmbraAttiva = so;
            }
            catch (Exception ex) { Loading.Una("terrain tiles", ex); }
            return true;
        }

        public static void PostfixTerreno(bool __state) { SoloOmbraAttiva = __state; }

        // ================= distant blocks. Beyond the distance of single objects the game merges the LOD models of all the
        // objects of a 384 m square (RenderGroup, one per type: buildings, trees, props, networks...) and, farther away, of
        // 5 x 5 squares (MegaRenderGroup, about 2 km). The whole block is hidden only if it is entirely covered. Caution as
        // for the terrain: only exact buffer, box widened by 2 m; if the block is covered but its shadow is not, shadow only.
        static bool[] stratiSolidi;

        static void PreparaStrati()
        {
            bool[] ok = new bool[32];
            System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            Action<object, string> campo = (o, n) =>
            {
                try { System.Reflection.FieldInfo fi = o.GetType().GetField(n, bf); if (fi != null) { int l = (int)fi.GetValue(o); if (l >= 0 && l < 32) ok[l] = true; } }
                catch (Exception) { }
            };
            campo(BuildingManager.instance, "m_buildingLayer");
            campo(NetManager.instance, "m_roadLayer");
            campo(NetManager.instance, "m_netBuildingLayer");
            campo(PropManager.instance, "m_propLayer");
            campo(TreeManager.instance, "m_treeLayer");
            // layers chosen by the single models (buildings, networks, props, trees)
            try
            {
                for (uint i = 0; i < PrefabCollection<BuildingInfo>.LoadedCount(); i++) { BuildingInfo x = PrefabCollection<BuildingInfo>.GetLoaded(i); if (x != null && x.m_prefabDataLayer >= 0 && x.m_prefabDataLayer < 32) ok[x.m_prefabDataLayer] = true; }
                for (uint i = 0; i < PrefabCollection<NetInfo>.LoadedCount(); i++) { NetInfo x = PrefabCollection<NetInfo>.GetLoaded(i); if (x != null && x.m_prefabDataLayer >= 0 && x.m_prefabDataLayer < 32) ok[x.m_prefabDataLayer] = true; }
                for (uint i = 0; i < PrefabCollection<PropInfo>.LoadedCount(); i++) { PropInfo x = PrefabCollection<PropInfo>.GetLoaded(i); if (x != null && x.m_prefabDataLayer >= 0 && x.m_prefabDataLayer < 32) ok[x.m_prefabDataLayer] = true; }
                for (uint i = 0; i < PrefabCollection<TreeInfo>.LoadedCount(); i++) { TreeInfo x = PrefabCollection<TreeInfo>.GetLoaded(i); if (x != null && x.m_prefabDataLayer >= 0 && x.m_prefabDataLayer < 32) ok[x.m_prefabDataLayer] = true; }
            }
            catch (Exception ex) { Loading.Una("layers", ex); }
            // covered problem icons are hidden (like objects); never arrows and lights
            try { int l = NotificationManager.instance.m_notificationLayer; if (l >= 0 && l < 32) ok[l] = true; } catch (Exception) { }
            try { int l = NetManager.instance.m_arrowLayer; if (l >= 0 && l < 32) ok[l] = false; } catch (Exception) { }
            try { int l = RenderManager.instance.lightSystem.m_lightLayer; if (l >= 0 && l < 32) ok[l] = false; } catch (Exception) { }
            stratiSolidi = ok;
        }

        static bool Blocco(Vector3 mn, Vector3 mx, bool ombre, int strato)
        {
            if (Prepara() != 1) return false;
            if (stratiSolidi == null) PreparaStrati();
            if (strato < 0 || strato >= 32 || !stratiSolidi[strato]) return false;
            Vector3 sz = mx - mn;
            if (sz.x < 0f || sz.y < 0f || sz.z < 0f || sz.x > 20000f || sz.z > 20000f || sz.y > 5000f) return false;   // invalid bounds
            long t0 = Inizio();
            PuntiAABB(mn.x - 2f, mn.y - 2f, mn.z - 2f, mx.x + 2f, mx.y + 2f, mx.z + 2f);
            Vector3 c = (mn + mx) * 0.5f;
            int r = Valuta(ombre, c.x, c.y, c.z, sz.magnitude * 0.5f + 4f);
            bool so;
            bool salta = Esito(CAT_BLOCCHI, r, ombre, out so);
            Fine(t0, CAT_BLOCCHI);
            if (salta) return true;
            SoloOmbraAttiva = so;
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
        const int NG = 45;
        static float[] areaB = new float[NG * NG * 6];
        static int[] areaN = new int[NG * NG];
        static int[] areaVer = new int[NG * NG];        // changes at every signaled change
        static int[] areaVerCalc = new int[NG * NG];    // version for which the rectangle was computed (-1 = never)
        static bool areeIniziate;
        public static string StatoAree = "";
        public static bool AreeAmmesse = true;
        static int frameBudgetAree = -1;
        static long ticksAreeFrame;

        // new city loaded: no rectangle is valid anymore
        public static void AzzeraAree()
        {
            areeIniziate = false; celleIniziate = false;
            fattoreAlberi = 1.25f; fattoreProp = 1.5f;
            mascheraRetiPronta = false; sezioniIniziate = false;
        }

        static void IniziaAree()
        {
            if (areeIniziate) return;
            for (int i = 0; i < NG * NG; i++) areaVerCalc[i] = -1;
            areeIniziate = true;
        }

        // RenderManager.UpdateGroup(x, z, layer): the game signals that the content of the square has changed
        public static void PrefixNotifiche() { SoloNotifiche = true; }
        // finalizer: always runs, even if the game method fails (otherwise the signal would stay on)
        public static void PostfixNotifiche() { SoloNotifiche = false; }

        public static void PostfixAggiornaGruppo(int x, int z)
        {
            if (SoloNotifiche) return;   // only the problem icons change: shapes and occluders stay the same
            if (x >= 0 && x < NG && z >= 0 && z < NG) { Interlocked.Increment(ref areaVer[z * NG + x]); SegnaGruppoCambiato(z * NG + x); }
        }

        static void AreeModificate(float x0, float z0, float x1, float z1)
        {
            int gx0 = Mathf.Clamp((int)((x0 + 8640f) / 384f) - 1, 0, NG - 1), gx1 = Mathf.Clamp((int)((x1 + 8640f) / 384f) + 1, 0, NG - 1);
            int gz0 = Mathf.Clamp((int)((z0 + 8640f) / 384f) - 1, 0, NG - 1), gz1 = Mathf.Clamp((int)((z1 + 8640f) / 384f) + 1, 0, NG - 1);
            for (int z = gz0; z <= gz1; z++) for (int x = gx0; x <= gx1; x++) { Interlocked.Increment(ref areaVer[z * NG + x]); SegnaGruppoCambiato(z * NG + x); }
        }

        static float amnx, amny, amnz, amxx, amxy, amxz;
        static void AU(float x0, float y0, float z0, float x1, float y1, float z1)
        {
            if (float.IsNaN(x0 + y0 + z0 + x1 + y1 + z1) || float.IsInfinity(x0 + y0 + z0 + x1 + y1 + z1)) { amnx = float.NaN; return; }
            if (x0 < amnx) amnx = x0; if (y0 < amny) amny = y0; if (z0 < amnz) amnz = z0;
            if (x1 > amxx) amxx = x1; if (y1 > amxy) amxy = y1; if (z1 > amxz) amxz = z1;
        }

        // oriented box (angle in radians around the vertical) -> aligned rectangle
        static void AUObb(Vector3 pos, float ang, Vector3 mn, Vector3 mx, float m)
        {
            // same corners as the single checks (PuntiOBB)
            float ca = Mathf.Cos(ang), sa = Mathf.Sin(ang);
            for (int v = 0; v < 4; v++)
            {
                float lx = (v & 1) != 0 ? mx.x + m : mn.x - m;
                float lz = (v & 2) != 0 ? mx.z + m : mn.z - m;
                float wx = pos.x + lx * ca - lz * sa, wz = pos.z + lx * sa + lz * ca;
                AU(wx, pos.y + mn.y - m, wz, wx, pos.y + mx.y + m, wz);
            }
        }

        // scale: some mods enlarge trees and props beyond the model's maximum scale. The highest ratio
        // seen is recorded (scale used by the game / maximum scale of the model); if it exceeds the one used for the rectangles, they are
        // all recomputed
        // [revision 4] trees: it starts from 1.25 (maximum scale of the model + 25%) and not from 1.5: without mods that enlarge
        // trees the game never exceeds the maximum scale, and that extra 50% (10 m on a 20 m tree) made
        // the area rectangles stick out above the roofs. At the first enlarged tree seen the factor rises by itself (VistaScala).
        static float fattoreAlberi = 1.25f, fattoreProp = 1.5f;
        public static void VistaScala(bool albero, float scala, float scalaMax)
        {
            float rr = scala / (scalaMax > 0.01f ? scalaMax : 1f) * 1.2f;
            if (albero ? rr <= fattoreAlberi : rr <= fattoreProp) return;
            if (float.IsNaN(rr) || rr > 50f) return;
            // 5% more: without it, every tree just slightly larger than the previous one would make all the rectangles be recomputed
            if (albero) fattoreAlberi = rr * 1.05f; else fattoreProp = rr * 1.05f;
            for (int i = 0; i < NG * NG; i++) Interlocked.Increment(ref areaVer[i]);
        }

        // content rectangle of the 64 m cells [x0, x0+nc) x [z0, z0+nc) (game grid 270), plus the list
        // of the large buildings of square g2 (-1 = no). Result in amnx..amxz; false if something cannot be read.
        static bool CalcolaContenuto(int x0, int z0, int nc, int g2, out int n)
        {
            amnx = amny = amnz = float.MaxValue; amxx = amxy = amxz = float.MinValue;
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
                                if (info == null || info.m_generatedInfo == null) { amnx = float.NaN; return false; }
                                BuildingBounds l = Limiti(info, eb[id].m_infoIndex);
                                float marg = l.particelle ? EFFETTI : (l.luci && notteAree ? LUCE : 0f);
                                // [revision 36] on fire: flames and smoke; start and end of a fire refresh the square (UpdateGroup)
                                if (eb[id].m_fireIntensity != 0) marg = EFFETTI;
                                if ((eb[id].m_flags & (Building.Flags.Completed | Building.Flags.Collapsed)) == 0) AUCantiere(id, ref eb[id], info, l, marg);
                                Vector3 mn = l.mn; mn.y = Mathf.Min(mn.y, -eb[id].m_baseHeight - 1f);
                                Vector3 pos = PosDisegnata(ref eb[id], info);   // [revision 36]
                                AUObb(pos, eb[id].m_angle, mn, l.mx, marg + 1f);
                                if (l.haProp) AUObb(pos, eb[id].m_angle, l.pmn, l.pmx, marg + 1f);
                                n++;
                            }
                            id = pass == 0 ? eb[id].m_nextGridBuilding : eb[id].m_nextGridBuilding2;
                            if (++guard > 49152) { amnx = float.NaN; return false; }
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
                        if (sb[id].m_flags != NetSegment.Flags.None) { AURete(sb[id].m_bounds, sb[id].Info, sb[id].m_infoIndex, -1, id); n++; }
                        id = sb[id].m_nextGridSegment;
                        if (++guard > 65536) { amnx = float.NaN; return false; }
                    }
                    id = nm.m_nodeGrid[cz * 270 + cx];
                    guard = 0;
                    while (id != 0)
                    {
                        if (nb[id].m_flags != NetNode.Flags.None) { AURete(nb[id].m_bounds, nb[id].Info, nb[id].m_infoIndex, id, 0); n++; }
                        id = nb[id].m_nextGridNode;
                        if (++guard > 65536) { amnx = float.NaN; return false; }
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
                            float alto = 0f, rag = 0f; bool lu = false, pa = false;
                            if (pi == null) { amnx = float.NaN; return false; }
                            DimProp(pi, ref alto, ref rag, ref lu, ref pa);
                            if (pi.m_variations != null)
                                foreach (PropInfo.Variation v in pi.m_variations) DimProp(v.m_finalProp != null ? v.m_finalProp : v.m_prop, ref alto, ref rag, ref lu, ref pa);
                            if (pi.m_hasEffects) { bool l2 = false, p2 = false; Effetti(pi, ref l2, ref p2); lu |= l2; pa |= p2; }
                            float marg = pa ? EFFETTI : (lu && notteAree ? LUCE : 0f);
                            Vector3 p = pb[id].Position;
                            float r = rag * fattoreProp + 1f + marg, a = alto * fattoreProp + 1f + marg;
                            AU(p.x - r, p.y - 2f - marg, p.z - r, p.x + r, p.y + a, p.z + r);
                            n++;
                        }
                        id = pb[id].m_nextGridProp;
                        if (++guard > 65536) { amnx = float.NaN; return false; }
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
                        if (id >= tb.Length) { amnx = float.NaN; return false; }
                        if (tb[id].m_flags != 0)
                        {
                            TreeInfo ti = tb[id].Info;
                            if (ti == null || ti.m_generatedInfo == null) { amnx = float.NaN; return false; }
                            float sc = Mathf.Max(1f, ti.m_maxScale) * fattoreAlberi;
                            Vector3 sz = ti.m_generatedInfo.m_size * sc;
                            Vector3 p = tb[id].Position;
                            float r = Mathf.Max(sz.x, sz.z) * 0.5f + 1f;
                            AU(p.x - r, p.y - 2f, p.z - r, p.x + r, p.y + sz.y + 1f, p.z + r);
                            n++;
                        }
                        id = tb[id].m_nextGridTree;
                        if (++guard > 4000000) { amnx = float.NaN; return false; }
                    }
                }
            return !float.IsNaN(amnx);
        }

        // farthest corner of a box from its anchor point, in plan
        static float RaggioPianta(Vector3 mn, Vector3 mx)
        {
            float x = Mathf.Max(Mathf.Abs(mn.x), Mathf.Abs(mx.x)), z = Mathf.Max(Mathf.Abs(mn.z), Mathf.Abs(mx.z));
            return Mathf.Sqrt(x * x + z * z);
        }

        // [revision 36] building under construction or levelling up: the game also draws the scaffold (up to 1.1 times the height
        // + 3 m) and, when levelling up, the new model, possibly turned by 90 degrees on corner lots. Generous upright box
        static void AUCantiere(ushort id, ref Building b, BuildingInfo info, BuildingBounds l, float marg)
        {
            float alto = Mathf.Max(info.m_size.y, l.mx.y), lato = RaggioPianta(l.mn, l.mx);
            float fuori = Mathf.Max(Mathf.Abs(SpostamentoLotto(info, b.Length)), Mathf.Abs(SpostamentoLotto(info, b.Width)));   // models not on the center of the lot
            if ((b.m_flags & Building.Flags.Upgrading) != 0)
            {
                BuildingInfo nuovo = info.m_buildingAI.GetUpgradeInfo(id, ref b);
                if ((object)nuovo != null && (object)nuovo.m_generatedInfo != null)
                {
                    BuildingBounds q = Limiti(nuovo, nuovo.m_prefabDataIndex);
                    alto = Mathf.Max(alto, Mathf.Max(nuovo.m_size.y, q.mx.y));
                    lato = Mathf.Max(lato, RaggioPianta(q.mn, q.mx));
                    if (q.haProp) { alto = Mathf.Max(alto, q.pmx.y); lato = Mathf.Max(lato, RaggioPianta(q.pmn, q.pmx)); }
                    fuori = Mathf.Max(fuori, Mathf.Max(Mathf.Abs(SpostamentoLotto(nuovo, b.Length)), Mathf.Abs(SpostamentoLotto(nuovo, b.Width))));
                    if (q.particelle) marg = EFFETTI; else if (q.luci && notteAree) marg = Mathf.Max(marg, LUCE);
                }
            }
            // the scaffold is as wide as the two models together: its corner can be 1.42 times as far as theirs
            lato = lato * 1.42f + 2f * fuori + 2f + marg;
            Vector3 p = b.m_position;
            AU(p.x - lato, p.y - b.m_baseHeight - 2f - marg, p.z - lato, p.x + lato, p.y + alto * 1.1f + 4f + marg, p.z + lato);
        }

        static bool CalcolaArea(int gx, int gz)
        {
            int g = gz * NG + gx;
            int ver = Thread.VolatileRead(ref areaVer[g]);
            int n;
            if (!CalcolaContenuto(gx * 6, gz * 6, 6, g, out n)) return false;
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
                    if (tmin - 2f < amny) amny = tmin - 2f;
                }
                catch (Exception) { }
            }
            if (n == 0) { areaB[k] = float.NaN; }
            else { areaB[k] = amnx; areaB[k + 1] = amny; areaB[k + 2] = amnz; areaB[k + 3] = amxx; areaB[k + 4] = amxy; areaB[k + 5] = amxz; }
            areaN[g] = n;
            areaVerCalc[g] = ver;   // if a change arrived in the meantime, ver is already old: it is recomputed next time
            return true;
        }

        // nodoId >= 0: it is a node (only its models: see Rete); otherwise a segment with the props of its lanes
        static void AURete(Bounds b0, NetInfo info, int idx, int nodoId, ushort segId)
        {
            NetworkBounds l = info != null ? Limiti(info, idx) : new NetworkBounds { alto = 20f, rag = 10f, luci = true, particelle = true };
            float sup;
            if (nodoId >= 0 && info != null)
            {
                Bounds bn = ScatolaNodo((ushort)nodoId, b0, info, idx, false, out sup);
                AU(bn.min.x - 1f, bn.min.y - 1f, bn.min.z - 1f, bn.max.x + 1f, bn.max.y + 1f, bn.max.z + 1f);
                return;
            }
            float altoS, ragS;
            Bounds b = ScatolaSegmento(segId, b0, info, idx, out sup, out altoS, out ragS);
            float marg = l.particelle ? EFFETTI : (l.luci && notteAree ? LUCE : 0f);
            float o = ragS + marg + 1f;
            float cima = Mathf.Max(b.max.y, sup + altoS) + marg + 1f;
            AU(b.min.x - o, b.min.y - marg - 1f, b.min.z - o, b.max.x + o, cima, b.max.z + o);
        }

        // [revision 4] the rectangles of whole areas and cells ALWAYS included the range of the lights (30 m around and
        // above every street light, every building and every prop with a light), even by day, when the lights are off and the
        // single-object checks do not use that margin. By day a 384 m square came out 60 m wider and
        // 30 m taller than its content and at street level it stuck out above the roofs: it was almost never hidden.
        // Now the range of the lights enters only at night; at the day/night change the rectangles are recomputed (a little per
        // frame, as after a change). Effects that are not lights (smoke, fountains) always stay.
        static bool notteAree;
        static void AggiornaNotteAree()
        {
            if (notte == notteAree) return;
            notteAree = notte;
            for (int i = 0; i < NG * NG; i++) Interlocked.Increment(ref areaVer[i]);
        }

        // ---- DISTANT networks too small. Beyond the distance of single objects the game does not draw roads and railways one
        // by one (so the network size culling does not see them): it merges them into one model per 384 m
        // square and per layer. The layer of a square is removed when the LARGEST network it contains (cross-section:
        // width, height of the models, poles and street lights) is below the network threshold. Only layers used solely by
        // networks (not by buildings, props or trees). Lights and effects of networks are props: they are in other layers.
        public static int RetiLontaneTolte, RetiLontaneValutate;
        static uint mascheraReti;
        static bool mascheraRetiPronta, sezioniIniziate;
        static float[] sezGruppo = new float[NG * NG * 32];
        static int[] sezVer = new int[NG * NG];
        static uint[] luciGruppo = new uint[NG * NG], effettiGruppo = new uint[NG * NG], lontanaPiccola = new uint[NG * NG];
        static int frameBudgetReti = -1;
        static long ticksRetiFrame;

        static void PreparaMascheraReti()
        {
            uint reti = 0, altri = 0;
            for (uint i = 0; i < PrefabCollection<NetInfo>.LoadedCount(); i++)
            {
                NetInfo ni = PrefabCollection<NetInfo>.GetLoaded(i);
                if (ni == null) continue;
                reti |= (uint)ni.m_netLayers;
                altri |= (uint)ni.m_propLayers;
            }
            for (uint i = 0; i < PrefabCollection<BuildingInfo>.LoadedCount(); i++)
            {
                BuildingInfo bi = PrefabCollection<BuildingInfo>.GetLoaded(i);
                if (bi == null) continue;
                if (bi.m_prefabDataLayer >= 0 && bi.m_prefabDataLayer < 32) altri |= 1u << bi.m_prefabDataLayer;
                altri |= (uint)bi.m_treeLayers;
            }
            for (uint i = 0; i < PrefabCollection<PropInfo>.LoadedCount(); i++)
            {
                PropInfo pi = PrefabCollection<PropInfo>.GetLoaded(i);
                if (pi == null) continue;
                if (pi.m_prefabDataLayer >= 0 && pi.m_prefabDataLayer < 32) altri |= 1u << pi.m_prefabDataLayer;
                if (pi.m_effectLayer >= 0 && pi.m_effectLayer < 32) altri |= 1u << pi.m_effectLayer;
            }
            for (uint i = 0; i < PrefabCollection<TreeInfo>.LoadedCount(); i++)
            {
                TreeInfo ti = PrefabCollection<TreeInfo>.GetLoaded(i);
                if (ti != null && ti.m_prefabDataLayer >= 0 && ti.m_prefabDataLayer < 32) altri |= 1u << ti.m_prefabDataLayer;
            }
            mascheraReti = reti & ~altri;
            mascheraRetiPronta = true;
        }

        static void SezioneRete(NetInfo info, int idx, int g)
        {
            if (info == null) return;
            uint lm = (uint)info.m_netLayers & mascheraReti;
            if (lm == 0) return;
            // in the merged model of the network there are only its models: lane props, trees, lights and effects are
            // in the prop and tree layers of the square (excluded from the mask), so they do not count here
            float sez = SezioneVera(info, Limiti(info, idx));
            for (int k = 0; k < 32; k++)
                if ((lm & (1u << k)) != 0 && sez > sezGruppo[g * 32 + k]) sezGruppo[g * 32 + k] = sez;
        }

        static bool CalcolaSezioni(int gx, int gz, int g)
        {
            for (int k = 0; k < 32; k++) sezGruppo[g * 32 + k] = 0f;
            luciGruppo[g] = 0; effettiGruppo[g] = 0;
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
                        if (sb[id].m_flags != NetSegment.Flags.None) SezioneRete(sb[id].Info, sb[id].m_infoIndex, g);
                        id = sb[id].m_nextGridSegment;
                        if (++guard > 65536) return false;
                    }
                    id = nm.m_nodeGrid[cz * 270 + cx];
                    guard = 0;
                    while (id != 0)
                    {
                        if (nb[id].m_flags != NetNode.Flags.None) SezioneRete(nb[id].Info, nb[id].m_infoIndex, g);
                        id = nb[id].m_nextGridNode;
                        if (++guard > 65536) return false;
                    }
                }
            return true;
        }

        static void RetiLontane(RenderGroup gr)
        {
            float soglia = Settings.SogliaReti;
            if (soglia <= 0f || !Settings.Attivo || Cull.Sospeso) return;
            if (!mascheraRetiPronta) PreparaMascheraReti();
            uint fuse = (uint)(gr.m_layersRendered & ~gr.m_instanceMask) & mascheraReti;
            if (fuse == 0) return;
            int gx = gr.m_x, gz = gr.m_z;
            if (gx < 0 || gx >= NG || gz < 0 || gz >= NG) return;
            int g = gz * NG + gx;
            if (!sezioniIniziate) { for (int i = 0; i < NG * NG; i++) sezVer[i] = int.MinValue; sezioniIniziate = true; }
            int ver = Thread.VolatileRead(ref areaVer[g]);
            if (sezVer[g] != ver)
            {
                // recalculation: at most ~1 ms per frame, the rest in the next ones (meanwhile the square is drawn)
                int f = Time.frameCount;
                if (frameBudgetReti != f) { frameBudgetReti = f; ticksRetiFrame = 0; }
                if (ticksRetiFrame > Stopwatch.Frequency / 1000) return;
                long tc = Stopwatch.GetTimestamp();
                bool ok;
                try { ok = CalcolaSezioni(gx, gz, g); } catch (Exception ex) { Loading.Una("distant roads of an area", ex); ok = false; }
                ticksRetiFrame += Stopwatch.GetTimestamp() - tc;
                if (!ok) { for (int k = 0; k < 32; k++) sezGruppo[g * 32 + k] = float.MaxValue; }
                sezVer[g] = ver;
            }
            RenderManager.CameraInfo ci = RenderManager.instance.CurrentCameraInfo;
            if (ci == null) return;
            Cull.Prepara(ci);
            bool notte = SimulationManager.instance.m_isNightTime;
            for (RenderGroup.MeshLayer ly = gr.m_layers; ly != null; ly = ly.m_nextLayer)
            {
                int k = ly.m_layer;
                if (k < 0 || k >= 32 || (fuse & (1u << k)) == 0) continue;
                float sez = sezGruppo[g * 32 + k];
                if (sez <= 0f) continue;   // the layer is there but the networks of the square are not found: it is drawn
                if ((effettiGruppo[g] & (1u << k)) != 0) continue;
                if (notte && (luciGruppo[g] & (1u << k)) != 0) continue;
                Vector3 lsz = ly.m_bounds.size;
                if ((lsz.x <= 0f && lsz.z <= 0f) || float.IsNaN(lsz.x + lsz.y + lsz.z)) continue;   // bounds not yet computed
                RetiLontaneValutate++;
                float d2 = Cull.SqrDistanza(ly.m_bounds, Cull.camPos);
                if (d2 < 1f) continue;
                float f = (lontanaPiccola[g] & (1u << k)) != 0 && Settings.Isteresi ? 1.25f : 1f;
                bool piccola = sez / Mathf.Sqrt(d2) * Cull.focale < soglia * f;
                if (piccola) { lontanaPiccola[g] |= 1u << k; gr.m_layersRendered &= ~(1 << k); RetiLontaneTolte++; }
                else lontanaPiccola[g] &= ~(1u << k);
            }
        }

        public static void PostfixRenderGruppo(RenderGroup __instance, ref bool __result)
        {
            if (__result && __instance != null)
            {
                try { RetiLontane(__instance); } catch (Exception ex) { Loading.Una("distant roads", ex); }
            }
            if (!__result || !Attiva || !Settings.Attivo || !AreeAmmesse || __instance == null) return;
            try
            {
                if (Prepara() == 0) return;
                IniziaAree();
                int gx = __instance.m_x, gz = __instance.m_z;
                if (gx < 0 || gx >= NG || gz < 0 || gz >= NG) return;
                int g = gz * NG + gx;
                int verArea = Thread.VolatileRead(ref areaVer[g]);
                if (areaVerCalc[g] != verArea)
                {
                    // recalculation: at most ~2 ms per frame, the rest in the next one
                    int f = FotogrammaRender();
                    if (frameBudgetAree != f) { frameBudgetAree = f; ticksAreeFrame = 0; }
                    if (ticksAreeFrame > Stopwatch.Frequency / 500) return;
                    long tc = Stopwatch.GetTimestamp();
                    bool ok = false;
                    try { ok = CalcolaArea(gx, gz); } catch (Exception ex) { Loading.Una("content of an area", ex); ok = false; }
                    ticksAreeFrame += Stopwatch.GetTimestamp() - tc;
                    if (!ok)
                    {
                        // unreadable content: the square is never skipped, and it is not retried at every frame (only
                        // when the game signals a change in the square)
                        areaB[g * 6] = float.NaN; areaN[g] = 0; areaVerCalc[g] = verArea;
                        return;
                    }
                }
                int k = g * 6;
                if (float.IsNaN(areaB[k])) return;   // no objects: nothing to gain
                float x0 = areaB[k], y0 = areaB[k + 1], z0 = areaB[k + 2], x1 = areaB[k + 3], y1 = areaB[k + 4], z1 = areaB[k + 5];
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
                long t0 = Inizio();
                PuntiAABB(x0, y0, z0, x1, y1, z1);
                float cx = (x0 + x1) * 0.5f, cy = (y0 + y1) * 0.5f, cz = (z0 + z1) * 0.5f;
                float rag = 0.5f * Mathf.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0) + (z1 - z0) * (z1 - z0));
                int r = Valuta(true, cx, cy, cz, rag);
                testati[CAT_AREE]++;
                bool vicina = __instance.m_instanceMask != 0;   // square whose objects the game passes one by one
                if (vicina) areeVicine++;
                Fine(t0, CAT_AREE);
                if (r != 1)
                {
                    if (diagFrame)
                    {
                        System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
                        diagNota = (vicina ? "near objects=" + areaN[g] : "far") + " box=" + (x1 - x0).ToString("0", inv) + "x" + (y1 - y0).ToString("0", inv) + "x" + (z1 - z0).ToString("0", inv)
                            + " content=" + (areaB[k + 3] - areaB[k]).ToString("0", inv) + "x" + (areaB[k + 4] - areaB[k + 1]).ToString("0", inv) + "x" + (areaB[k + 5] - areaB[k + 2]).ToString("0", inv);
                        NotaMotivo(CAT_AREE, r == 2 ? MV_OMBRA : motivo);
                    }
                    return;
                }
                occlusi[CAT_AREE]++;
                // for the automatic pause: it counts as all the objects of the square covered.
                // [revision 3] Only if the game would have passed them one by one: the managers walk the objects of a
                // square only if m_instanceMask is not zero (square within the distance of single objects). From
                // far away the square is just a few merged models: skipping it does not remove thousands of objects, and counting them
                // inflated the saving seen by the pause (it kept occlusion on where it hides only distant areas).
                int nA = __instance.m_instanceMask != 0 ? areaN[g] : 1;
                fTest += nA; if (!ultimoFuori) fCoperti += nA; else fFuori += nA;
                if (!Settings.OcclusioneReale || !Settings.OccCategoria[CAT_AREE]) return;
                fVeri += nA;
                nascosti[CAT_AREE]++;
                if (vicina) areeVicineNascoste++;
                if (__instance.m_instanceMask != 0) oggettiAree += areaN[g];
                __instance.m_layersRendered = 0;
                __instance.m_instanceMask = 0;
                __result = false;
            }
            catch (Exception ex) { Loading.Una("whole areas", ex); }
        }
        static long oggettiAree, areeVicine, areeVicineNascoste;

        public static bool PrefixGruppo(RenderGroup.MeshLayer layer, out bool __state)
        {
            __state = SoloOmbraAttiva;
            if (!Attiva || !Settings.Attivo || layer == null) return true;
            try { return !Blocco(layer.m_bounds.min, layer.m_bounds.max, layer.m_shadows, layer.m_layer); }
            catch (Exception ex) { Loading.Una("distant blocks", ex); return true; }
        }

        // [revision 31] bounds of the large blocks, remembered. Before, every large block drawn walked the layer lists of its 25
        // squares at every frame (about 200 objects scattered in memory) to find the same bounds as in the previous frame.
        // The game writes the bounds of a layer in one place only, RenderGroup.UpdateMesh (main thread, like the drawing);
        // layers are only ever added at the end of a list, never removed or renumbered, and a new one has no bounds and no mesh
        // until its first UpdateMesh. So the bounds of a large block hold until UpdateMesh runs on one of its 25 squares:
        // the prefix below counts it BEFORE the game writes (no exception in the game can leave an old value valid).
        // Without that hook the lists are walked every time, as before.
        const int MEGA_N = RenderManager.MEGA_GROUP_RESOLUTION, MEGA_K = RenderManager.GROUP_RESOLUTION / RenderManager.MEGA_GROUP_RESOLUTION;
        static bool megaAgganciata;
        static RenderGroup[] megaGruppi;   // array the memory refers to
        static readonly int[] megaVer = new int[MEGA_N * MEGA_N];
        static readonly int[] megaVerCalc = new int[MEGA_N * MEGA_N * 32];   // version of the remembered bounds
        static readonly byte[] megaStato = new byte[MEGA_N * MEGA_N * 32];   // 0 never computed, 1 bounds found, 2 all layers empty
        static readonly Vector3[] megaMin = new Vector3[MEGA_N * MEGA_N * 32], megaMax = new Vector3[MEGA_N * MEGA_N * 32];

        // forgets everything; agganciata = the hook on RenderGroup.UpdateMesh is in place
        public static void AzzeraMega(bool agganciata)
        {
            megaAgganciata = agganciata;
            megaGruppi = null;
            Array.Clear(megaStato, 0, megaStato.Length);
        }

        // RenderGroup.UpdateMesh(layer): the bounds of one layer of this square are about to change
        public static void PrefixAggiornaMesh(RenderGroup __instance)
        {
            int x = __instance.m_x / MEGA_K, z = __instance.m_z / MEGA_K;
            if (x >= 0 && x < MEGA_N && z >= 0 && z < MEGA_N) megaVer[z * MEGA_N + x]++;
        }

        // bounds of layer "strato" in the 25 squares of the large block (mx0, mz0); false = no layer with something in it
        static bool ConfiniMega(RenderGroup[] gr, int mx0, int mz0, int strato, out Vector3 mn, out Vector3 mx)
        {
            if (!megaAgganciata || strato < 0 || strato >= 32 || mx0 < 0 || mz0 < 0 || mx0 >= MEGA_N || mz0 >= MEGA_N)
                return CalcolaMega(gr, mx0, mz0, strato, out mn, out mx);
            if (!ReferenceEquals(gr, megaGruppi)) { Array.Clear(megaStato, 0, megaStato.Length); megaGruppi = gr; }
            int m = mz0 * MEGA_N + mx0, i = m * 32 + strato;
            if (megaStato[i] != 0 && megaVerCalc[i] == megaVer[m]) { mn = megaMin[i]; mx = megaMax[i]; return megaStato[i] == 1; }
            bool trovato = CalcolaMega(gr, mx0, mz0, strato, out mn, out mx);
            megaMin[i] = mn; megaMax[i] = mx; megaVerCalc[i] = megaVer[m]; megaStato[i] = trovato ? (byte)1 : (byte)2;
            return trovato;
        }

        static bool CalcolaMega(RenderGroup[] gr, int mx0, int mz0, int strato, out Vector3 mn, out Vector3 mx)
        {
            const int R = RenderManager.GROUP_RESOLUTION;
            mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue); mx = -mn;
            bool trovato = false;
            for (int z = mz0 * MEGA_K; z < (mz0 + 1) * MEGA_K && z < R; z++)
                for (int x = mx0 * MEGA_K; x < (mx0 + 1) * MEGA_K && x < R; x++)
                {
                    RenderGroup g = gr[z * R + x];
                    if (g == null) continue;
                    int guardia = 0;
                    for (RenderGroup.MeshLayer l = g.m_layers; l != null && guardia++ < 32; l = l.m_nextLayer)
                    {
                        if (l.m_layer != strato) continue;
                        Vector3 a = l.m_bounds.min, b = l.m_bounds.max;
                        if (b.x < a.x) continue;   // empty layer
                        mn = Vector3.Min(mn, a); mx = Vector3.Max(mx, b); trovato = true;
                    }
                }
            return trovato;
        }

        public static bool PrefixMega(MegaRenderGroup __instance, MegaRenderGroup.MeshLayer layer, out bool __state)
        {
            __state = SoloOmbraAttiva;
            if (!Attiva || !Settings.Attivo || layer == null) return true;
            try
            {
                // bounds = union of the same layers of the 5 x 5 squares from which the game builds the large block
                Vector3 mn, mx;
                if (!ConfiniMega(RenderManager.instance.m_groups, __instance.m_x, __instance.m_z, layer.m_layer, out mn, out mx)) return true;
                return !Blocco(mn, mx, layer.m_shadows, layer.m_layer);
            }
            catch (Exception ex) { Loading.Una("large distant blocks", ex); return true; }
        }

        public static void PostfixBlocco(bool __state) { SoloOmbraAttiva = __state; }

        public static void PostfixSegmento(bool __state) { SoloCorsieAttiva = __state; Figli = 0; ombOgg = 0; }

        // [revision 4] The game calls NetNode.RenderInstance for EVERY node of the nearby squares, but exits immediately (after
        // any problem icon) if: the network layer is not among those drawn one by one in that square
        // (layerMask), the node is not an intersection, a bend or an end (the "Middle" nodes between two aligned segments have no
        // model), or the network has no models for that node type. In all these cases there is nothing to
        // hide: before, the size check and the occlusion check were done anyway (wasted time, and
        // "intersections" counted thousands of nodes without a model). Now control goes back to the game immediately.
        const NetNode.Flags NODO_CON_MODELLO = NetNode.Flags.End | NetNode.Flags.Bend | NetNode.Flags.Junction;

        public static bool PrefixNodo(RenderManager.CameraInfo cameraInfo, ushort nodeID, int layerMask)
        {
            if (OmbreAttive) { ombOgg = CAT_NODI + 1; oggId = nodeID; ombOggStato = 0; ombFig = 0; }   // [revision 7] (PostfixOggetto removes it)
            try
            {
                NetNode[] buf = NetManager.instance.m_nodes.m_buffer;
                NetNode.Flags fl = buf[nodeID].m_flags;
                if ((fl & NODO_CON_MODELLO) == NetNode.Flags.None) return true;
                NetInfo ni = buf[nodeID].Info;
                if ((object)ni != null)
                {
                    if ((layerMask & ni.m_netLayers) == 0) return true;
                    if ((fl & NetNode.Flags.Bend) != NetNode.Flags.None) { if (ni.m_segments == null || ni.m_segments.Length == 0) return true; }
                    else if (ni.m_nodes == null || ni.m_nodes.Length == 0) return true;
                }
                // [revision 36] problem icon: as for the segments (the game draws none on temporary nodes)
                Notification.ProblemStruct problemi = buf[nodeID].m_problems;
                bool conIcona = problemi.IsNotNone && (fl & NetNode.Flags.Temporary) == NetNode.Flags.None;
                if (conIcona && (object)ni == null) return true;
                if (!RetePiccola(cameraInfo, true, nodeID, buf[nodeID].m_bounds, ni, buf[nodeID].m_infoIndex)
                    && (!Attiva || !Rete(CAT_NODI, 3, nodeID, buf[nodeID].m_bounds, ni, buf[nodeID].m_infoIndex))) return true;
                if (conIcona) IconaRete(cameraInfo, CAT_NODI, 3, nodeID, buf[nodeID].m_position, ni, layerMask, problemi);
                return false;
            }
            catch (Exception ex) { Loading.Una("intersections", ex); return true; }
        }

        // ---- moving vehicles: no cache; at night the headlights light up to ~30 m
        // vehicle box: width and length centered, from below (m_negativeHeight) to the roof; +1 m above for
        // pantographs and added parts, 0.4 m of margin for swaying and sub-models
        static Vector3[] scatoleVeicoli = new Vector3[2 * 65536];
        static bool[] scatolaVeicoloPronta = new bool[65536];

        static void ScatolaVeicolo(VehicleInfo info, out Vector3 mn, out Vector3 mx)
        {
            int pi = info.m_prefabDataIndex;
            bool conIdx = pi >= 0 && pi < 65536;
            if (conIdx && scatolaVeicoloPronta[pi]) { mn = scatoleVeicoli[2 * pi]; mx = scatoleVeicoli[2 * pi + 1]; return; }
            CalcolaScatolaVeicolo(info, out mn, out mx);
            if (conIdx) { scatoleVeicoli[2 * pi] = mn; scatoleVeicoli[2 * pi + 1] = mx; scatolaVeicoloPronta[pi] = true; }
        }

        static void CalcolaScatolaVeicolo(VehicleInfo info, out Vector3 mn, out Vector3 mx)
        {
            Vector3 s = info.m_generatedInfo.m_size;
            float giu = Mathf.Max(0f, info.m_generatedInfo.m_negativeHeight);
            mn = new Vector3(-s.x * 0.5f, -giu, -s.z * 0.5f);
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

        public static bool PrefixVeicolo(VehicleInfo info, Vector3 position, Quaternion rotation)
        {
            if (OmbreAttive) { ombOgg = CAT_VEICOLI + 1; oggVeicolo = info; oggPos = position; ombOggStato = 0; ombFig = 0; }   // [revision 7]
            if (!Attiva || (object)info == null || (object)info.m_generatedInfo == null || Spento()) return true;
            try
            {
                Vector3 mn, mx;
                ScatolaVeicolo(info, out mn, out mx);
                return !NascondiScatola(CAT_VEICOLI, position, rotation, mn, mx, true, notte ? LUCE : 0f, simFerma, false);
            }
            catch (Exception ex) { Loading.Una("vehicles", ex); return true; }
        }

        public static bool PrefixParcheggiato(ref VehicleParked __instance, RenderManager.CameraInfo cameraInfo, ushort parkedVehicleID, ref bool __result)
        {
            if (OmbreAttive) { ombOgg = CAT_PARCHEGGIATI + 1; oggId = parkedVehicleID; ombOggStato = 0; ombFig = 0; }   // [revision 7]
            if (!Attiva || Spento()) return true;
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
                ScatolaVeicolo(info, out mn, out mx);
                if (NascondiScatola(CAT_PARCHEGGIATI, __instance.m_position, __instance.m_rotation, mn, mx, true, 0f, true, false))
                {
                    __result = true;
                    return false;
                }
            }
            catch (Exception ex) { Loading.Una("parked cars", ex); }
            return true;
        }

        // citizens (they move: no cache)
        public static bool PrefixCittadino(ref CitizenInstance __instance, RenderManager.CameraInfo cameraInfo, ushort instanceID)
        {
            if (!Attiva || Spento()) return true;   // [revision 3] when paused no interpolated position for nothing
            try
            {
                // [revision 28c] the game's own first checks, as for parked vehicles: a citizen it would not draw (without
                // the Character flag, 16, or beyond min(LOD factor x 800, render distance + camera height / 2)) is left to the game, which
                // skips it at once. 10 m of margin: the game measures from the frame position, this from the smooth one
                CitizenInfo ci = __instance.Info;
                if (((int)__instance.m_flags & 16) == 0 || (object)ci == null || (object)cameraInfo == null) return true;
                Vector3 p = __instance.GetSmoothPosition(instanceID);
                float distCit = Mathf.Min(RenderManager.LevelOfDetailFactor * 800f, ci.m_maxRenderDistance + cameraInfo.m_height * 0.5f);
                if (!cameraInfo.CheckRenderDistance(p, distCit + 10f)) return true;
                // vertical column (rotation not needed): radius and height from the model, with margin for animals
                // longer than wide and for animations
                float rr = 0.6f, hh = 2.1f;
                if ((object)ci != null) { rr = Mathf.Max(0.6f, ci.m_radius * 1.5f + 0.3f); hh = Mathf.Max(1f, ci.m_height) + 0.3f; }
                if (NascondiScatolaDritta(CAT_CITTADINI, p, new Vector3(-rr, -0.2f, -rr), new Vector3(rr, hh, rr), true, 0f, simFerma, false)) return false;
            }
            catch (Exception ex) { Loading.Una("citizens", ex); }
            return true;
        }

        // trees: body hidden but shadow visible -> shadow only (if active)
        public static void PostfixAlbero(bool __state) { SoloOmbraAttiva = __state; ombFig = 0; if (Figli > 0) Figli--; }

        public static bool PrefixAlbero(RenderManager.CameraInfo cameraInfo, TreeInfo info, Vector3 position, float scale, out bool __state)
        {
            __state = SoloOmbraAttiva;
            Figli++;
            if ((object)info == null || (object)info.m_generatedInfo == null) return true;
            if (OmbreAttive) OmbraAlbero(info, position, scale, -1);   // [revision 7]
            // the scale must be recorded also for trees skipped by size (it is needed for the whole-area rectangles)
            // [revision 13] called only if the scale exceeds the model's maximum (see Cull.Prefix): in the other
            // cases VistaScala exited immediately doing nothing (ratio at most 1.2, factor never below 1.25)
            if (Attiva)
            {
                float smx = info.m_maxScale;
                if (!(smx > 0.01f && scale <= smx)) VistaScala(true, scale, smx);
            }
            // small and medium trees (below 15 m, already with the scale given by tree mods) too small on
            // screen: they are not drawn. Large ones always stay.
            if (Settings.Attivo && !Cull.Sospeso && Settings.SogliaAlberi > 0f && cameraInfo != null)
            {
                Vector3 sz = info.m_generatedInfo.m_size * scale;
                if (sz.y < 15f)
                {
                    Cull.Prepara(cameraInfo);
                    AlberiValutati++;
                    float dist = (position + new Vector3(0f, sz.y * 0.5f, 0f) - Cull.camPos).magnitude;
                    if (dist > 1f)
                    {
                        int sl = SlotPos(CAT_ALBERI_P, position, 99);
                        float f = alberoPiccolo[sl] && Settings.Isteresi ? 1.25f : 1f;
                        bool piccolo = Mathf.Max(sz.y, Mathf.Max(sz.x, sz.z)) / dist * Cull.focale < Settings.SogliaAlberi * f;
                        alberoPiccolo[sl] = piccolo;
                        if (piccolo) { AlberiPiccoli++; return false; }
                    }
                }
            }
            if (!Attiva) return true;
            if (Prepara() == 0) return true;
            Vector3 s = info.m_generatedInfo.m_size * scale;
            int cat = s.y < 5f ? CAT_ALBERI_P : (s.y < 15f ? CAT_ALBERI_M : CAT_ALBERI_G);
            long t0 = Inizio();
            int slot = SlotPos(cat, position, 0);
            if (VisibileDaPoco(slot, cat)) { Fine(t0, cat); return true; }
            if (NascostoFermo(slot, cat)) { Fine(t0, cat); return false; }
            float rx = Mathf.Max(s.x, s.z) * 0.5f;
            float tx0 = position.x - rx, tz0 = position.z - rx, tx1 = position.x + rx, ty1 = position.y + s.y, tz1 = position.z + rx;
            float tcy = position.y + s.y * 0.5f, trag = Mathf.Max(rx, s.y * 0.5f);
            int r;
            // [revision 6] cylinder test, then cell before the corners (same rectangle as PuntiAABB)
            if (CilindroNasconde(position.x, tcy, position.z, position.y, ty1, (rx < 0f ? -rx : rx) * 1.4142137f, 0f, trag, true)) r = 1;
            else if (CellaNasconde(tx0, position.y < ty1 ? position.y : ty1, tz0, tx1, position.y < ty1 ? ty1 : position.y, tz1, position.x, tcy, position.z, trag)) r = 1;
            else
            {
                PuntiAABB(tx0, position.y, tz0, tx1, ty1, tz1);
                r = Valuta(true, position.x, tcy, position.z, trag);
            }
            Ricorda(slot, r);
            bool so;
            bool salta = Esito(cat, r, true, out so);
            Fine(t0, cat);
            if (salta) return false;
            if (so) SoloOmbraAttiva = true;
            return true;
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
        // can fall down to the ground). Slopes: terrain descending up to 15% (OM_PENDIO) is allowed both under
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
        // i.e. with Figli == 0) and "child" (prop, tree: it takes precedence). Procedural Objects draws in Update, outside
        // any hook: the ticket applies only to the DrawMesh with the same mesh in the same position.
        const float OM_PENDIO = 0.15f, OM_AGG = 0.25f;
        public static bool OmbreAttive;        // the rule applies in this frame
        public static string OmbreStato = "";  // why it does not apply (text for the panel)
        public static int ombFig, ombOgg;      // tickets: 0 = none; child 1 = tree, 2 = prop; object = category + 1
        static int ombFigStato, ombOggStato;   // 0 = to be evaluated, 1 = the shadow stays, 2 = shadow removed
        static PropInfo figProp; static TreeInfo figAlbero; static Vector3 figPos; static float figScala; static bool figLibera; static int figCat;
        static int oggId; static VehicleInfo oggVeicolo; static Vector3 oggPos;
        public static Mesh poMesh; static Vector3 poPos, poMn, poMx; static float poScala;
        // light: direction (unit, downward), length of the ray per meter of height, shadow distance
        static float omDx, omDy = -1f, omDz, omLen = 1f, omDist;
        static float omPend = 1f;   // lengthening of the ray on terrain descending along the light
        // beyond shadow distance + 100 m from the draw point it is not even evaluated (exit after a few calculations: the
        // objects out of range are the majority and there is nothing to save there)
        static float omLim2;
        // automatic pause: where almost no shadow is below the threshold the calculations cost more than they return
        // (over 500 objects evaluated per frame and less than 2% of shadows removed). One test per second.
        static long omValutate, omTolteSec; static int omFotAttivi; static bool omInPausa, omProva;
        static int omVerTerreno;
        static Building[] omEdifici; static NetSegment[] omSegmenti; static NetNode[] omNodi; static VehicleParked[] omParcheggiati;
        public static long[] ombreTolteCat = new long[NCAT];
        // hysteresis: key of the object whose shadow was removed last time (direct table)
        static uint[] omPrima = new uint[1 << 16];
        // terrain height under still objects (direct table: key, point, terrain version)
        static uint[] tcChiave = new uint[1 << 15]; static float[] tcX = new float[1 << 15], tcZ = new float[1 << 15], tcR = new float[1 << 15], tcQ = new float[1 << 15]; static int[] tcVer = new int[1 << 15];
        // height of the top above the terrain of segments and intersections (per id; redone if they change place, type or terrain)
        static float[] segH = new float[65536], segK1 = new float[65536], segK2 = new float[65536]; static int[] segVer = new int[65536];
        static float[] nodH = new float[65536], nodK1 = new float[65536], nodK2 = new float[65536]; static int[] nodVer = new int[65536];

        // once per frame, as soon as the game sets the camera (even with occlusion off or paused)
        static void ParametriOmbre(bool seconda)
        {
            ombFig = 0; ombOgg = 0; poMesh = null;
            OmbreAttive = false;
            if (!Settings.Attivo || Settings.SogliaOmbraTutti <= 0f) { OmbreStato = ""; return; }
            // second view in the same frame (thumbnails, photos): different camera, nothing is touched
            if (seconda) return;
            try
            {
                float sd = QualitySettings.shadowDistance;
                if (QualitySettings.shadows == ShadowQuality.Disable || sd <= 0f) { OmbreStato = "off: shadows are disabled"; return; }
                // same light choice as occlusion: sun, then moon, then the scene "sun"; only if it casts shadows
                DayNightProperties dn = DayNightProperties.instance;
                bool dubbio = false;
                Light l = null;
                if (dn != null) { l = Scegli(dn.sunLightSource, ref dubbio); if (l == null) l = Scegli(dn.moonLightSource, ref dubbio); }
                if (l == null) l = Scegli(RenderSettings.sun, ref dubbio);
                if (l == null) { OmbreStato = dubbio ? "off: sun too low (shadows too long)" : "off: no light casting shadows"; return; }
                Vector3 d = l.transform.forward;
                float m = d.magnitude;
                // below ~10.6 degrees (15% x cotangent >= 0.8) the margin for slopes is no longer enough: nothing
                if (!(m > 0.5f) || !(d.y / m < -0.185f)) { OmbreStato = "off: sun too low (shadows too long)"; return; }
                omDx = d.x / m; omDy = d.y / m; omDz = d.z / m;
                omLen = 1f / -omDy;
                omPend = AllungamentoPendio(omDx, omDy, omDz);
                omDist = sd;
                omLim2 = (sd + 100f) * (sd + 100f);
                if (omInPausa)
                {
                    if (!omProva) { OmbreStato = "paused here: almost no shadow is below the threshold (one check per second)"; return; }
                    omProva = false;
                }
                RenderManager.CameraInfo ci = RenderManager.instance.CurrentCameraInfo;
                if (ci == null) return;
                Cull.Prepara(ci);
                omVerTerreno = VersioneTerreno();
                omEdifici = BuildingManager.instance.m_buildings.m_buffer;
                NetManager nm = NetManager.instance;
                omSegmenti = nm.m_segments.m_buffer; omNodi = nm.m_nodes.m_buffer;
                omParcheggiati = VehicleManager.instance.m_parkedVehicles.m_buffer;
                OmbreStato = "";
                omFotAttivi++;
                OmbreAttive = true;
            }
            catch (Exception ex) { Loading.Una("small shadows, frame", ex); OmbreAttive = false; }
        }

        static float AllungamentoPendio(float dx, float dy, float dz)
        {
            float k = Mathf.Sqrt(dx * dx + dz * dz) / -dy * OM_PENDIO;
            return 1f / (1f - (k < 0.8f ? k : 0.8f));
        }

        public static void AzzeraOmbre() { ombFig = 0; ombOgg = 0; poMesh = null; OmbreAttive = false; figProp = null; figAlbero = null; oggVeicolo = null; }

        // 0 = the shadow stays (too large, or camera very close), 1 = below the threshold, 2 = beyond the shadow distance
        static int OmbraProva(float cx, float cy, float cz, float R, float H, float soglia)
        {
            float lr = (H * omPend + OM_AGG) * omLen;
            Vector3 cam = Cull.camPos;
            float wx = cx - cam.x, wy = cy - cam.y, wz = cz - cam.z;
            float w2 = wx * wx + wy * wy + wz * wz;
            float lim = omDist + R + lr;
            if (w2 > lim * lim) return 2;
            float a = wx * omDx + wy * omDy + wz * omDz;
            float rho2 = w2 - a * a;
            if (rho2 < 0f) rho2 = 0f;
            // closest point of the segment [center, center + lr * light]
            float t = -a;
            if (t < 0f) t = 0f; else if (t > lr) t = lr;
            float at = a + t;
            float dmin = Mathf.Sqrt(rho2 + at * at) - R;
            if (dmin > omDist) return 2;
            if (!(dmin >= 1f)) return 0;
            float s = lr / dmin;
            float rho = Mathf.Sqrt(rho2) + R;
            if (rho < dmin) s *= rho / dmin;
            return s * Cull.focale < soglia ? 1 : 0;
        }

        static uint ChiaveOmbra(int tipo, int id) { return ((uint)tipo << 20) | (uint)(id & 0xFFFFF); }
        static uint ChiaveOmbraPos(int cat, float x, float y, float z)
        {
            unchecked { return ((uint)(int)(x * 8f) * 73856093u ^ (uint)(int)(z * 8f) * 19349663u ^ (uint)(int)(y * 8f) * 83492791u ^ (uint)cat * 0x9E3779B1u) | 0x80000000u; }
        }

        static float Terreno(float x, float z)
        {
            return TerrainManager.instance.SampleRawHeightSmooth(new Vector3(x, 0f, z));
        }

        // lowest terrain height under an object of radius R around (x,z). Small objects: the point, minus the
        // height difference of a 15% slope over the radius. Wide objects: center and four sides; the height differences on the two axes
        // are added (diagonal slope).
        static float TerrenoMin(float x, float z, float R)
        {
            float tc = Terreno(x, z);
            if (R <= 2f) return tc - OM_PENDIO * R;
            float lx = tc - Mathf.Min(Terreno(x + R, z), Terreno(x - R, z)), lz = tc - Mathf.Min(Terreno(x, z + R), Terreno(x, z - R));
            return tc - (lx > 0f ? lx : 0f) - (lz > 0f ? lz : 0f);
        }

        // with memory for still objects (key != 0)
        static float TerrenoSotto(uint chiave, float x, float z, float R)
        {
            if (chiave == 0) return TerrenoMin(x, z, R);
            int i; unchecked { i = (int)((chiave * 2654435761u) >> 17); }
            if (tcChiave[i] == chiave && tcVer[i] == omVerTerreno && tcX[i] == x && tcZ[i] == z && tcR[i] == R) return tcQ[i];
            float q = TerrenoMin(x, z, R);
            tcChiave[i] = chiave; tcVer[i] = omVerTerreno; tcX[i] = x; tcZ[i] = z; tcR[i] = R; tcQ[i] = q;
            return q;
        }

        // true = shadow to be removed. (cx,cy,cz), R = sphere containing the object; cima and base = heights; conTerreno: the
        // height on which the shadow falls is the terrain at (tx,tz) if it lies below the base (read only if the first test passes)
        static bool OmbraPiccola(int cat, uint chiave, float cx, float cy, float cz, float R, float cima, float bas, bool conTerreno, float tx, float tz)
        {
            float soglia = Settings.SogliaOmbraTutti;
            omValutate++;
            int hi = 0; bool prima = false;
            if (chiave != 0)
            {
                unchecked { hi = (int)((chiave * 2654435761u) >> 16); }
                prima = omPrima[hi] == chiave;
                if (prima && Settings.Isteresi) soglia *= 1.25f;
            }
            float h = cima - bas;
            if (h < 0f) h = 0f;
            // first with the object height alone (the minimum possible): if the shadow is already large this way, it stays
            int r = OmbraProva(cx, cy, cz, R, h, soglia);
            if (r == 1 && conTerreno)
            {
                float q = TerrenoSotto(chiave, tx, tz, R);
                if (q < bas) r = OmbraProva(cx, cy, cz, R, cima - q, soglia);
            }
            if (r == 1)
            {
                if (chiave != 0) omPrima[hi] = chiave;
                ombreTolteCat[cat]++; omTolteSec++;
                return true;
            }
            if (prima) omPrima[hi] = 0;
            return false;
        }

        // ---- child tickets
        public static void OmbraProp(PropInfo info, Vector3 position, float scale, bool libera, bool daImt)
        {
            // props that follow the terrain: the model bends to the terrain heights, the box does not describe it
            if ((object)info == null || info.m_requireHeightMap) return;
            ombFig = 2; ombFigStato = 0; figProp = info; figPos = position; figScala = scale; figLibera = libera || daImt;
            figCat = daImt ? CAT_IMT : (info.m_isDecal ? CAT_DECAL : CAT_PROP);
        }

        public static void OmbraAlbero(TreeInfo info, Vector3 position, float scale, int cat)
        {
            ombFig = 1; ombFigStato = 0; figAlbero = info; figPos = position; figScala = scale; figCat = cat;
        }

        static bool FigProp()
        {
            PropInfoGen g = figProp.m_generatedInfo;
            if ((object)g == null) return false;
            float sc = figScala;
            float sx = g.m_size.x * sc, sy = g.m_size.y * sc, sz = g.m_size.z * sc;
            float gx = g.m_center.x * sc, gy = g.m_center.y * sc, gz = g.m_center.z * sc;
            float mezzo = Mathf.Sqrt(sx * sx + sy * sy + sz * sz) * 0.5f;
            float px = figPos.x, py = figPos.y, pz = figPos.z;
            uint ch = ChiaveOmbraPos(figCat, px, py, pz);
            if (figLibera)
            {
                // any rotation (IMT, floats, full matrix): sphere around the anchor point
                float r = Mathf.Sqrt(gx * gx + gy * gy + gz * gz) + mezzo;
                return OmbraPiccola(figCat, ch, px, py, pz, r, py + r, py - r, true, px, pz);
            }
            float sy2 = (sy < 0f ? -sy : sy) * 0.5f;
            return OmbraPiccola(figCat, ch, px, py + gy, pz, Mathf.Sqrt(gx * gx + gz * gz) + mezzo, py + gy + sy2, py + gy - sy2, true, px, pz);
        }

        static bool FigAlbero()
        {
            TreeInfoGen g = figAlbero.m_generatedInfo;
            if ((object)g == null) return false;
            Vector3 s = g.m_size * figScala;
            float rx = Mathf.Max(s.x, s.z) * 0.5f, hy = s.y * 0.5f;
            int cat = figCat >= 0 ? figCat : (s.y < 5f ? CAT_ALBERI_P : (s.y < 15f ? CAT_ALBERI_M : CAT_ALBERI_G));
            float px = figPos.x, py = figPos.y, pz = figPos.z;
            return OmbraPiccola(cat, ChiaveOmbraPos(CAT_ALBERI_P, px, py, pz), px, py + hy, pz, Mathf.Sqrt(2f * rx * rx + hy * hy), py + s.y, py, true, px, pz);
        }

        // ---- objects
        static bool OggEdificio(int id)
        {
            Building[] buf = omEdifici;
            BuildingInfo info = buf[id].Info;
            if ((object)info == null || (object)info.m_generatedInfo == null) return false;
            BuildingBounds l = Limiti(info, buf[id].m_infoIndex);
            Vector3 p = PosDisegnata(ref buf[id], info);   // [revision 36]
            float hx = Mathf.Max(Mathf.Abs(l.mn.x), Mathf.Abs(l.mx.x)), hz = Mathf.Max(Mathf.Abs(l.mn.z), Mathf.Abs(l.mx.z)), hy = (l.mx.y - l.mn.y) * 0.5f;
            // the foundations go down to the terrain (m_baseHeight below the position)
            float bas = p.y + Mathf.Min(l.mn.y, -buf[id].m_baseHeight);
            return OmbraPiccola(CAT_EDIFICI, ChiaveOmbra(1, id), p.x, p.y + (l.mn.y + l.mx.y) * 0.5f, p.z, Mathf.Sqrt(hx * hx + hy * hy + hz * hz), p.y + l.mx.y, bas, true, p.x, p.z);
        }

        // top of the models above the network surface (-1 = unknown: the shadow stays)
        static float CimaRete(NetInfo info, int infoIdx)
        {
            if ((object)info == null) return -1f;
            NetworkBounds l = Limiti(info, infoIdx);
            float su = l.haMesh ? l.meshMax : info.m_maxHeight;
            if (su < 0f) su = 0f;
            return su + l.extraY;
        }

        // height of the top above the terrain: surface at the ends and in the middle against the terrain below and at the two
        // sides (raised roads, quays, bridges: the shadow falls lower)
        static float AltezzaSegmento(int id)
        {
            NetSegment[] buf = omSegmenti;
            NetInfo info = buf[id].Info;
            float su = CimaRete(info, buf[id].m_infoIndex);
            if (su < 0f) return -1f;
            Vector3 a = omNodi[buf[id].m_startNode].m_position, b = omNodi[buf[id].m_endNode].m_position, m = buf[id].m_middlePosition;
            float em = m.y - Terreno(m.x, m.z);
            float e = Mathf.Max(a.y - Terreno(a.x, a.z), Mathf.Max(b.y - Terreno(b.x, b.z), em));
            float dx = b.x - a.x, dz = b.z - a.z, len = Mathf.Sqrt(dx * dx + dz * dz);
            if (len > 0.01f)
            {
                // on the side the terrain can descend (embankments, quays): that height difference is added to the one along the axis
                float w = (info.m_halfWidth + 2f) / len;
                float nx = -dz * w, nz = dx * w;
                float lato = Mathf.Max(m.y - Terreno(m.x + nx, m.z + nz), m.y - Terreno(m.x - nx, m.z - nz)) - em;
                if (lato > 0f) e += lato;
            }
            if (e < 0f) e = 0f;
            return e + su;
        }

        static float AltezzaNodo(int id)
        {
            NetNode[] buf = omNodi;
            NetInfo info = buf[id].Info;
            float su = CimaRete(info, buf[id].m_infoIndex);
            if (su < 0f) return -1f;
            // [revision 36] the node also draws the models of its arms with another network
            for (int i = 0; i < 8; i++)
            {
                ushort sg = buf[id].GetSegment(i);
                if (sg == 0 || omSegmenti[sg].m_infoIndex == buf[id].m_infoIndex) continue;
                float q = CimaRete(omSegmenti[sg].Info, omSegmenti[sg].m_infoIndex);
                if (q < 0f) return -1f;
                if (q > su) su = q;
            }
            Vector3 p = buf[id].m_position, ex = buf[id].m_bounds.extents;
            float w = Mathf.Max(info.m_halfWidth, Mathf.Max(ex.x, ex.z)) + 2f;
            // terrain at the center and at the four sides: the height differences on the two axes are added (diagonal slope)
            float tc = Terreno(p.x, p.z);
            float lx = tc - Mathf.Min(Terreno(p.x + w, p.z), Terreno(p.x - w, p.z)), lz = tc - Mathf.Min(Terreno(p.x, p.z + w), Terreno(p.x, p.z - w));
            float e = p.y - tc + (lx > 0f ? lx : 0f) + (lz > 0f ? lz : 0f);
            if (e < 0f) e = 0f;
            return e + su;
        }

        static bool OggSegmento(int id)
        {
            Bounds b = omSegmenti[id].m_bounds;
            Vector3 c = b.center, e = b.extents;
            float k1 = c.x + c.z * 0.5f, k2 = c.y + omSegmenti[id].m_infoIndex;
            float h;
            if (segVer[id] == omVerTerreno + 1 && segK1[id] == k1 && segK2[id] == k2) h = segH[id];
            else { h = AltezzaSegmento(id); segH[id] = h; segK1[id] = k1; segK2[id] = k2; segVer[id] = omVerTerreno + 1; }
            if (h < 0f) return false;
            return OmbraPiccola(CAT_STRADE, ChiaveOmbra(2, id), c.x, c.y, c.z, e.magnitude + 2f, h, 0f, false, 0f, 0f);
        }

        static bool OggNodo(int id)
        {
            Bounds b = omNodi[id].m_bounds;
            Vector3 c = b.center, e = b.extents;
            float k1 = c.x + c.z * 0.5f, k2 = c.y + omNodi[id].m_infoIndex;
            float h;
            if (nodVer[id] == omVerTerreno + 1 && nodK1[id] == k1 && nodK2[id] == k2) h = nodH[id];
            else { h = AltezzaNodo(id); nodH[id] = h; nodK1[id] = k1; nodK2[id] = k2; nodVer[id] = omVerTerreno + 1; }
            if (h < 0f) return false;
            return OmbraPiccola(CAT_NODI, ChiaveOmbra(3, id), c.x, c.y, c.z, e.magnitude + 2f, h, 0f, false, 0f, 0f);
        }

        // vehicle: sphere around the anchor point (any rotation); the top is that of the upright model plus
        // 10% of the half length (uphill). The box in memory already has 1 m of margin above: 0.2 of it is kept
        static bool OggVeicolo(VehicleInfo info, Vector3 p, int cat, uint chiave)
        {
            if ((object)info == null || (object)info.m_generatedInfo == null) return false;
            Vector3 mn, mx;
            ScatolaVeicolo(info, out mn, out mx);
            float hx = Mathf.Max(Mathf.Abs(mn.x), Mathf.Abs(mx.x)), hy = Mathf.Max(Mathf.Abs(mn.y), Mathf.Abs(mx.y)), hz = Mathf.Max(Mathf.Abs(mn.z), Mathf.Abs(mx.z));
            return OmbraPiccola(cat, chiave, p.x, p.y, p.z, Mathf.Sqrt(hx * hx + hy * hy + hz * hz), p.y + mx.y - 0.8f + 0.1f * hz, p.y + mn.y, true, p.x, p.z);
        }

        // called by the Graphics.DrawMesh prefixes when there is a ticket and the draw would cast a shadow
        // (x,y,z) = point where the game draws the model
        public static bool OmbraDaTogliere(float x, float y, float z)
        {
            if (ombFig != 0)
            {
                if (ombFigStato == 0)
                {
                    ombFigStato = 1;
                    if (OmbraLontana(x, y, z)) return false;
                    try { if (ombFig == 1 ? FigAlbero() : FigProp()) ombFigStato = 2; } catch (Exception ex) { Loading.Una("small shadows, props and trees", ex); }
                }
                return ombFigStato == 2;
            }
            // prop or tree without a ticket inside an object (shadow already decided elsewhere), or no object
            if (Figli != 0 || ombOgg == 0) return false;
            if (ombOggStato == 0)
            {
                ombOggStato = 1;
                if (OmbraLontana(x, y, z)) return false;
                try
                {
                    bool r;
                    switch (ombOgg - 1)
                    {
                        case CAT_EDIFICI: r = OggEdificio(oggId); break;
                        case CAT_STRADE: r = OggSegmento(oggId); break;
                        case CAT_NODI: r = OggNodo(oggId); break;
                        case CAT_VEICOLI: r = OggVeicolo(oggVeicolo, oggPos, CAT_VEICOLI, 0); break;
                        case CAT_PARCHEGGIATI: r = OggVeicolo(omParcheggiati[oggId].Info, omParcheggiati[oggId].m_position, CAT_PARCHEGGIATI, ChiaveOmbra(4, oggId)); break;
                        default: r = false; break;
                    }
                    if (r) ombOggStato = 2;
                }
                catch (Exception ex) { Loading.Una("small shadows, objects", ex); }
            }
            return ombOggStato == 2;
        }

        public static bool OmbraLontana(float x, float y, float z)
        {
            Vector3 cam = Cull.camPos;
            float dx = x - cam.x, dy = y - cam.y, dz = z - cam.z;
            return dx * dx + dy * dy + dz * dz > omLim2;
        }

        // Procedural Objects: PoCull leaves mesh, position and bounds of the object PO is about to draw
        public static void OmbraPoPrepara(Mesh mesh, Vector3 pos, Vector3 mn, Vector3 mx, float scala)
        {
            poMesh = mesh; poPos = pos; poMn = mn; poMx = mx; poScala = scala > 1f ? scala : 1f;
        }

        public static bool OmbraPo(ref Vector3 position, ref Quaternion q)
        {
            if (position.x != poPos.x || position.y != poPos.y || position.z != poPos.z || !OmbreAttive) return false;
            try
            {
                // highest and lowest height of the rotated box: row y of the rotation matrix
                float r0 = 2f * (q.x * q.y + q.w * q.z), r1 = 1f - 2f * (q.x * q.x + q.z * q.z), r2 = 2f * (q.y * q.z - q.w * q.x);
                float s = poScala;
                float a0 = r0 * poMn.x * s, b0 = r0 * poMx.x * s, a1 = r1 * poMn.y * s, b1 = r1 * poMx.y * s, a2 = r2 * poMn.z * s, b2 = r2 * poMx.z * s;
                float su = (a0 > b0 ? a0 : b0) + (a1 > b1 ? a1 : b1) + (a2 > b2 ? a2 : b2);
                float giu = (a0 < b0 ? a0 : b0) + (a1 < b1 ? a1 : b1) + (a2 < b2 ? a2 : b2);
                float hx = Mathf.Max(Mathf.Abs(poMn.x), Mathf.Abs(poMx.x)), hy = Mathf.Max(Mathf.Abs(poMn.y), Mathf.Abs(poMx.y)), hz = Mathf.Max(Mathf.Abs(poMn.z), Mathf.Abs(poMx.z));
                float px = position.x, py = position.y, pz = position.z;
                return OmbraPiccola(CAT_PO, ChiaveOmbraPos(CAT_PO, px, py, pz), px, py, pz, Mathf.Sqrt(hx * hx + hy * hy + hz * hz) * s, py + su, py + giu, true, px, pz);
            }
            catch (Exception ex) { Loading.Una("small shadows, Procedural Objects", ex); return false; }
        }

        public static void PostfixOggetto() { ombOgg = 0; }

        // text for panel and statistics: shadows removed per frame, per category
        static readonly int[] OM_CAT = { CAT_STRADE, CAT_NODI, CAT_EDIFICI, CAT_VEICOLI, CAT_PARCHEGGIATI, CAT_ALBERI_P, CAT_ALBERI_M, CAT_ALBERI_G, CAT_PROP, CAT_DECAL, CAT_IMT, CAT_PO };
        public static string OmbreTesto(float fotogrammi)
        {
            if (Settings.SogliaOmbraTutti <= 0f || !Settings.Attivo) return "";
            long tot = 0;
            string s = "";
            foreach (int c in OM_CAT)
            {
                tot += ombreTolteCat[c];
                if (ombreTolteCat[c] > 0) s += (s != "" ? ", " : "") + NOMI[c] + " " + (ombreTolteCat[c] / fotogrammi).ToString("0");
            }
            string t = "\n   small shadows removed  " + (tot / fotogrammi).ToString("0");   // [revision 15] on a line of its own
            if (s != "") t += "  (" + s + ")";
            if (!OmbreAttive && OmbreStato != "") t += " [" + OmbreStato + "]";
            return t;
        }

        // once per second (main thread): decides the pause for the next second and resets the counts
        public static void SecondoOmbre()
        {
            omInPausa = omFotAttivi > 0 && omValutate > 500L * omFotAttivi && omTolteSec * 50 < omValutate;
            omProva = omInPausa;
            omValutate = 0; omTolteSec = 0; omFotAttivi = 0;
            AzzeraContiOmbre();
        }

        static string OmbreIntestazione()
        {
            string h = ";small_shadow_px;shadow_distance";
            foreach (int c in OM_CAT) h += ";" + CHIAVI[c] + "_shadow_removed";
            return h;
        }

        public static void AzzeraContiOmbre() { for (int i = 0; i < NCAT; i++) ombreTolteCat[i] = 0; }

        // ================================================================== text, preview, files
        static int secondiAree;
        public static void ChiudiSecondo(float fotogrammi, bool registra)
        {
            if (++secondiAree >= 10) { secondiAree = 0; try { Patch.ControllaAree(); } catch (Exception ex) { Loading.Una("other mods on areas", ex); } }
            if (!Attiva) { Testo = ""; return; }
            double msRaster = rasterFatti > 0 ? ticksRaster * 1000.0 / Stopwatch.Frequency / rasterFatti : 0;
            double msTest = Math.Max(0L, ticksTest) * 1000.0 / Stopwatch.Frequency / Math.Max(1f, fotogrammi);
            double msAttesa = ticksAttesa * 1000.0 / Stopwatch.Frequency / Math.Max(1f, fotogrammi);
            // [revision 15] text in sections, one item per line
            string s = Settings.OcclusioneReale ? "OCCLUSION  ON (hides covered objects)" : "OCCLUSION  measuring only (nothing hidden)";
            if (InPausa) s += "\n   PAUSED here: it would cost over 1 ms more than it saves (checked once per second)";
            if (StatoAree != "") s += "\n   " + StatoAree;
            // [revision 15] on screen only measured numbers: the cost of the checks (timed) and the saving of the last
            // A/B test. The saving estimate used by the automatic pause is not shown (it can be quite wrong)
            s += string.Format("\nMeasured cost: checks {0:0.00} ms + waiting for the buffer {1:0.00} ms per frame", msTest, msAttesa);
            string ab = MoreFpsBehaviour.UltimoAB;
            s += ab != "" ? "\n   " + ab : "\n   real saving: run an A/B test (camera still) to measure it";
            s += Settings.OcclusioneReale ? "\nHidden per frame (hidden / in the game's view, time):" : "\nCovered per frame (covered / in the game's view, time):";
            for (int i = 0; i < NCAT; i++)
            {
                if (testati[i] == 0 && saltatiCache[i] == 0) continue;
                long n = Settings.OcclusioneReale && Settings.OccCategoria[i] ? nascosti[i] : occlusi[i];
                // percentage over ALL objects (checked + recently visible): stable with a still camera
                long tutti = testati[i] + saltatiCache[i];
                bool reale = Settings.OcclusioneReale && Settings.OccCategoria[i];
                s += string.Format("\n   {0}  {1:0}%  ({2:0} / {3:0}, {5:0.0} ms){4}", NOMI[i], 100.0 * n / Math.Max(1L, tutti), n / fotogrammi, tutti / fotogrammi,
                    Settings.OcclusioneReale && !reale ? "  [estimate only, not hidden]" : "", Math.Max(0L, ticksCat[i]) * 1000.0 / Stopwatch.Frequency / fotogrammi);
                if (i == CAT_STRADE && superficiNascoste > 0) s += string.Format("  +{0:0} surface only", superficiNascoste / fotogrammi);
                if (soloOmbra[i] > 0) s += string.Format("  +{0:0} shadow only", soloOmbra[i] / fotogrammi);
                if (i == CAT_AREE) s += string.Format("\n      = {0:0} objects skipped without checks; near areas drawn one by one {1:0} / {2:0}", oggettiAree / fotogrammi, areeVicineNascoste / fotogrammi, areeVicine / fotogrammi);
            }
            int tot = fotEsatti + fotVecchi + fotNulli;
            int coda;
            lock (richieste) coda = richieste.Count;
            lock (daAnalizzare) coda += daAnalizzare.Count;
            string terr = !Settings.TerrenoOstacolo ? "no" : (terrPronto ? (jTerreno ? "yes" : (camSottoTerreno ? "not used now: camera below the ground" : "yes (not used now)")) : string.Format("preparing {0:0}%", 100.0 * terrRiga / TG));
            if (terrPronto && Settings.TerrenoOstacolo)
            {
                // excluded cells (NaN) within the near terrain radius around the camera
                float meta = TG * TCELLA * 0.5f;
                int ci0 = Math.Max(0, (int)((camS.x - RAGGIO_TERRENO + meta) / TCELLA)), ci1 = Math.Min(TG - 1, (int)((camS.x + RAGGIO_TERRENO + meta) / TCELLA));
                int cj0 = Math.Max(0, (int)((camS.z - RAGGIO_TERRENO + meta) / TCELLA)), cj1 = Math.Min(TG - 1, (int)((camS.z + RAGGIO_TERRENO + meta) / TCELLA));
                int celleTot = 0, esc = 0;
                for (int j = cj0; j <= cj1; j++) for (int i = ci0; i <= ci1; i++) { celleTot++; if (float.IsNaN(terrMin[j * TG + i])) esc++; }
                terr += string.Format(", {0:0}% cells excluded", celleTot > 0 ? 100.0 * esc / celleTot : 0.0);
                terr += string.Format(", fine cells {0} near the camera", fineDisegnate);   // [revision 18]
                // [revision 28] state of the finer rule along roads
                int ra = rigaAffina;
                terr += retiLunghe ? ", finer rule along roads OFF (a terrain-cutting segment has a box wider than 320 m)"
                    : ra < TG ? string.Format(", refining along roads {0:0}%", 100.0 * ra / TG) : ", finer rule along roads on";
            }
            s += string.Format("\nShortcuts per frame:\n   outside the view (with shadow)  {0:0}\n   remembered hidden (camera still)  {3:0}\n   quick test  {4:0} of {5:0}\n   64 m cells  {1:0} checked, {2:0} objects hidden by their cell", fuoriVista / fotogrammi, celleProvate / fotogrammi, celleUsate / fotogrammi, nascostiRicordati / fotogrammi, cilindriUsati / fotogrammi, cilindriProvati / fotogrammi);
            {
                // why the non-hidden objects are not hidden (per frame, all categories except terrain and blocks)
                string mv = "";
                for (int k = 0; k < NMV; k++)
                {
                    long t = 0;
                    for (int c = 0; c < NCAT; c++) if (c != CAT_TERRENO && c != CAT_BLOCCHI && c != CAT_AREE) t += motivi[c * NMV + k];
                    if (t > 0) mv += string.Format("\n   {0}  {1:0}", NOMI_MV[k], t / fotogrammi);
                }
                if (mv != "") s += "\nNot hidden because (per frame):" + mv;
            }
            s += string.Format("\nCost:\n   tests {13:0.00} ms/frame   wait {12:0.00} ms/frame{14}\n   buffer {8}x{9} on {10} cores: {11:0.0} ms   (exact {0:0}%, stale {1:0}%)" +
                "\nOccluders:\n   boxes {2}, polygons {3}\n   building shapes {4} (queued {5}, from disk {16}, unreadable {6}, no LOD {15}, invisible or see-through {17})\n   terrain: {7}",
                tot > 0 ? 100.0 * fotEsatti / tot : 0, tot > 0 ? 100.0 * fotVecchi / tot : 0, Ostacoli, Poligoni, analizzati, coda, illeggibili,
                terr, W, H, NumeroCore, msRaster, msAttesa, msTest, cameraAgganciata ? "" : "   WARNING: camera hook missing", senzaLod, daMemoria, nonOstacoli);
            if (buffersRiusati + buffersCalcolati > 0)
                s += string.Format("\n   buffer reused (nothing changed): {0:0}% of frames", 100.0 * buffersRiusati / (buffersRiusati + buffersCalcolati));
            // [revision 9] Procedural Objects acting as occluders
            if (PoStato != "") s += "\n   " + PoStato;
            else if (PoScansione != null)
                s += !Settings.OstacoliPo ? "\n   PO occluders off"
                    : string.Format("\n   PO occluders {0} (in this view {1})\n      large PO found {2}, waiting or analysing {3}, shapes analysed {4}, from disk {5}; {6:0.00} ms CPU per buffer",
                        PoRegistrati, PoInBuffer, PoCandidati, PoInAttesa + PoCodaForme(), poAnalizzati, poDaMemoria,
                        Interlocked.Read(ref rtPo) * 1000.0 / Stopwatch.Frequency / Math.Max(1, rasterFatti));
            buffersRiusati = 0; buffersCalcolati = 0;
            Testo = s;
            if (registra) Registra(fotogrammi, msRaster, msTest, msAttesa, tot);
            // list of the non-hidden objects of a frame, every 10 s (only with diagnostics): not_hidden_objects.csv
            try
            {
                if (elenco != null && frameCorrente > frameElenco)
                {
                    if (righeElenco > 0)
                    {
                        string f = Path.Combine(Settings.CartellaDati(), "not_hidden_objects.csv");
                        File.WriteAllText(f, "category;reason;x;y;z;radius;distance;rect_w;rect_h;open_px;note;cam " + camS.x.ToString("0") + " " + camS.y.ToString("0") + " " + camS.z.ToString("0") + "\n" + elenco.ToString());
                        if (!marginiScritti) { marginiScritti = true; try { ScriviMargini(); } catch (Exception) { } }
                    }
                    elenco = null; righeElenco = 0;
                }
                if (Settings.Diagnostica && secondiAree == 5 && elenco == null)
                {
                    elenco = new System.Text.StringBuilder();
                    righeElenco = 0;
                    frameElenco = FotogrammaRender() + 3;
                }
            }
            catch (Exception ex) { Loading.Una("statistics, second", ex); }
            Azzera();
            Interlocked.Exchange(ref ticksRaster, 0); Interlocked.Exchange(ref rasterFatti, 0);
            Interlocked.Exchange(ref rtPulizia, 0); Interlocked.Exchange(ref rtEdifici, 0); Interlocked.Exchange(ref rtTerreno, 0); Interlocked.Exchange(ref rtFusione, 0); Interlocked.Exchange(ref rtPo, 0);
            Interlocked.Exchange(ref rtPiramide, 0); Interlocked.Exchange(ref rtFase1, 0); Interlocked.Exchange(ref rtSveglia, 0); Interlocked.Exchange(ref rtSvegliaMax, 0);

            AggiornaAnteprime();
        }

        // buffer preview: gray = something that occludes (light near, dark far; the buffer contains the depth
        // along the camera axis, in meters), black = empty.
        // Overlay (Ctrl+Shift+Alt+L): the same buffer full screen over the game, transparent where it occludes (red terrain,
        // blue buildings, yellow Procedural Objects [revision 27]), to check that the occlusion view matches the game view.
        public static bool Sovrapposizione;
        public static Texture2D AnteprimaSopra;
        static Color32[] pxAnteprima, pxSopra;

        public static void AggiornaAnteprime()
        {
            if (!(Settings.Statistiche || Sovrapposizione)) return;
            if (Time.realtimeSinceStartup < prossimaAnteprima || !letturaValida || pirL == null) return;
            prossimaAnteprima = Time.realtimeSinceStartup + (Sovrapposizione ? 0.1f : 0.5f);
            float[] d = pirL[0];
            int n = W * H;
            if (Settings.Statistiche && Anteprima != null && Anteprima.width == W)
            {
                if (pxAnteprima == null || pxAnteprima.Length != n) pxAnteprima = new Color32[n];
                for (int i = 0; i < n && i < d.Length; i++)
                {
                    // gray by distance (near light, far dark): the shapes of the buildings can be told apart
                    float v = d[i];
                    byte g = v >= float.MaxValue ? (byte)0 : (byte)Mathf.Clamp(255f - v / RAGGIO_TERRENO * 225f, 30f, 255f);
                    pxAnteprima[i] = new Color32(g, g, g, 255);
                }
                Anteprima.SetPixels32(pxAnteprima);
                Anteprima.Apply();
            }
            if (Sovrapposizione)
            {
                if (AnteprimaSopra == null || AnteprimaSopra.width != W || AnteprimaSopra.height != H)
                {
                    AnteprimaSopra = new Texture2D(W, H, TextureFormat.RGBA32, false);
                    AnteprimaSopra.filterMode = FilterMode.Point;
                }
                if (pxSopra == null || pxSopra.Length != n) pxSopra = new Color32[n];
                // [revision 27] colour by type of the closest occluder: red terrain, blue buildings, yellow Procedural
                // Objects. Until the first calculation with the overlay on (at most 15 frames), all red as before.
                byte[] tp = tipiL ? tipoL : null;
                if (tp != null && tp.Length < n) tp = null;
                for (int i = 0; i < n && i < d.Length; i++)
                {
                    if (d[i] >= float.MaxValue) { pxSopra[i] = new Color32(0, 0, 0, 0); continue; }
                    int ti = tp != null ? tp[i] : 1;
                    pxSopra[i] = ti == 2 ? new Color32(40, 110, 255, 120) : ti == 3 ? new Color32(255, 210, 0, 120) : new Color32(255, 30, 30, 110);
                }
                AnteprimaSopra.SetPixels32(pxSopra);
                AnteprimaSopra.Apply();
            }
        }

        static void Registra(float n, double msRaster, double msTest, double msAttesa, int tot)
        {
            try
            {
                if (fileOcc == null)
                {
                    string cartella = Settings.CartellaDati();
                    Directory.CreateDirectory(cartella);
                    fileOcc = Path.Combine(cartella, "occlusion_log_v8.csv");   // [revision 9] v8: Procedural Objects occluders at the end
                    if (!File.Exists(fileOcc))
                    {
                        string hd = "time;real";
                        for (int i = 0; i < NCAT; i++) hd += ";" + CHIAVI[i] + "_covered;" + CHIAVI[i] + "_hidden;" + CHIAVI[i] + "_shadowonly;" + CHIAVI[i] + "_tested;" + CHIAVI[i] + "_cached;" + CHIAVI[i] + "_ms";
                        File.AppendAllText(fileOcc, hd + ";exact_pct;stale_pct;boxes;polygons;shapes;terrain;buffer;cores;raster_ms;wait_ms;tests_ms;cam_x;cam_y;cam_z;remembered_hidden;outside_view;area_objects;buffer_reused_pct;world_changes;screen_changes;change_batches;view_changes"
                            // [revision 5] per buffer calculation: CPU ms summed over the cores per phase; r_phase1_wall = wall-clock
                            // time up to the end of phase 1; r_wake = average delay (and maximum in the second) between the start and the
                            // start of a core; then per frame: objects hidden by their cell, cells tested
                            + ";r_clear_cpu_ms;r_buildings_cpu_ms;r_terrain_cpu_ms;r_merge_cpu_ms;r_pyramid_ms;r_phase1_wall_ms;r_wake_avg_ms;r_wake_max_ms;cell_hidden;cells_checked;second_views"
                            // [revision 6] per frame: objects (or volumes) resolved by the cylinder test, and how many tests
                            + ";quick_hidden;quick_tried"
                            // [revision 7] small shadows: threshold (px), game shadow distance (m, 0 = rule not
                            // active), shadows removed per frame per category
                            + OmbreIntestazione()
                            // [revision 8] per-object cost used by the pause (us), fixed part of the draw time (ms),
                            // average balance of the second (ms per frame); then, for checking outside the game: base cost
                            // (cDisegno), raw slope and its error, weighted on/off pairs, 1 = slope used,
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
                string r = DateTime.Now.ToString("HH:mm:ss") + ";" + (Settings.OcclusioneReale ? "1" : "0");
                for (int i = 0; i < NCAT; i++)
                    r += ";" + (occlusi[i] / n).ToString("0", ci) + ";" + (nascosti[i] / n).ToString("0", ci) + ";" + (soloOmbra[i] / n).ToString("0", ci) + ";" + (testati[i] / n).ToString("0", ci)
                       + ";" + (saltatiCache[i] / n).ToString("0", ci) + ";" + (Math.Max(0L, ticksCat[i]) * 1000.0 / Stopwatch.Frequency / n).ToString("0.00", ci);
                Vector3 c = camS;
                r += ";" + (tot > 0 ? 100.0 * fotEsatti / tot : 0).ToString("0", ci) + ";" + (tot > 0 ? 100.0 * fotVecchi / tot : 0).ToString("0", ci)
                    + ";" + Ostacoli + ";" + Poligoni + ";" + analizzati + ";" + (jTerreno ? "1" : "0") + ";" + W + "x" + H + ";" + NumeroCore
                    + ";" + msRaster.ToString("0.00", ci) + ";" + msAttesa.ToString("0.00", ci) + ";" + msTest.ToString("0.00", ci)
                    + ";" + c.x.ToString("0", ci) + ";" + c.y.ToString("0", ci) + ";" + c.z.ToString("0", ci);
                int ctNow = Thread.VolatileRead(ref cambiTotali);
                r += ";" + (nascostiRicordati / n).ToString("0", ci) + ";" + (fuoriVista / n).ToString("0", ci) + ";" + (oggettiAree / n).ToString("0", ci)
                    + ";" + (riusiLog + calcoliLog > 0 ? 100.0 * riusiLog / (riusiLog + calcoliLog) : 0).ToString("0", ci) + ";" + (ctNow - cambiLogPrima).ToString(ci);
                // [fable] per second: changes touching the screen, groups of changes (stamps), view version changes
                r += ";" + (cambiSchermo - schermoLogPrima).ToString(ci) + ";" + (stampa - timbriLogPrima).ToString(ci) + ";" + visteLog.ToString(ci);
                schermoLogPrima = cambiSchermo; timbriLogPrima = stampa; visteLog = 0;
                cambiLogPrima = ctNow; riusiLog = 0; calcoliLog = 0;
                {
                    double k = 1000.0 / Stopwatch.Frequency / Math.Max(1, rasterFatti);
                    r += ";" + (Interlocked.Read(ref rtPulizia) * k).ToString("0.00", ci) + ";" + (Interlocked.Read(ref rtEdifici) * k).ToString("0.00", ci)
                        + ";" + (Interlocked.Read(ref rtTerreno) * k).ToString("0.00", ci) + ";" + (Interlocked.Read(ref rtFusione) * k).ToString("0.00", ci)
                        + ";" + (Interlocked.Read(ref rtPiramide) * k).ToString("0.00", ci) + ";" + (Interlocked.Read(ref rtFase1) * k).ToString("0.00", ci)
                        + ";" + (Interlocked.Read(ref rtSveglia) * k / Math.Max(1, NumeroCore)).ToString("0.000", ci)
                        + ";" + (Interlocked.Read(ref rtSvegliaMax) * 1000.0 / Stopwatch.Frequency).ToString("0.000", ci)
                        + ";" + (celleUsate / n).ToString("0", ci) + ";" + (celleProvate / n).ToString("0", ci);
                }
                // per second: frames in which the game prepared a second view (thumbnails, photos)
                r += ";" + secondeLog.ToString(ci); secondeLog = 0;
                r += ";" + (cilindriUsati / n).ToString("0", ci) + ";" + (cilindriProvati / n).ToString("0", ci);
                r += ";" + Settings.SogliaOmbraTutti.ToString(ci) + ";" + (OmbreAttive ? omDist : 0f).ToString("0", ci);
                foreach (int oc in OM_CAT) r += ";" + (ombreTolteCat[oc] / n).ToString("0", ci);
                {
                    double us = 1e6 / Stopwatch.Frequency, ms = 1000.0 / Stopwatch.Frequency;
                    double cU = ultimoCostoOgg > 0f ? ultimoCostoOgg : Math.Max(0f, cDisegno);
                    r += ";" + (cU * us).ToString("0.000", ci) + ";" + ((DrawCostEstimate.MediaY - cU * DrawCostEstimate.MediaX) * ms).ToString("0.00", ci)
                        + ";" + (logBilanci > 0 ? logRisp / logBilanci * ms : 0).ToString("0.00", ci) + ";" + (logBilanci > 0 ? logCosto / logBilanci * ms : 0).ToString("0.00", ci)
                        + ";" + (Math.Max(0f, cDisegno) * us).ToString("0.000", ci) + ";" + (DrawCostEstimate.Pendenza * us).ToString("0.000", ci)
                        + ";" + (DrawCostEstimate.Errore * us).ToString("0.000", ci) + ";" + DrawCostEstimate.Coppie.ToString("0.0", ci) + ";" + (ultimoDaPendenza ? "1" : "0")
                        + ";" + (DrawCostEstimate.MediaY * ms).ToString("0.00", ci) + ";" + DrawCostEstimate.MediaX.ToString("0", ci)
                        + ";" + (logCamN > 0 ? logCamT * ms / logCamN : 0).ToString("0.00", ci) + ";" + (InPausa ? "1" : "0");
                    logRisp = 0; logCosto = 0; logBilanci = 0; logCamT = 0; logCamN = 0;
                }
                r += ";" + (Interlocked.Read(ref rtPo) * 1000.0 / Stopwatch.Frequency / Math.Max(1, rasterFatti)).ToString("0.000", ci)
                    + ";" + PoRegistrati.ToString(ci) + ";" + PoInBuffer.ToString(ci) + ";" + PoCandidati.ToString(ci) + ";" + (PoInAttesa + PoCodaForme()).ToString(ci);
                File.AppendAllText(fileOcc, r + "\n");
            }
            catch (Exception ex) { Loading.Una("occlusion log file", ex); }
        }
    }
    // ==== [revision 8] ESTIMATE-START (numbers only, no Unity: the same class can be tested outside the game)
    // REAL cost, on the main thread, of an object that occlusion hides. cDisegno sees only the time of the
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
    // (height, tilt, area); otherwise cDisegno stays, as before. Clamped between 0.5 and 4 times cDisegno.
    public static class DrawCostEstimate
    {
        const double MEMORIA = 64.0;
        const int DH_MIN = 200;
        const float SCADENZA = 300f;
        const double LIM_RUMORE = 2.0, LIM_EFFETTO = 0.25;
        static bool haPrec, ancora;
        static int fPrec, hPrec, statoPrec;
        static double yPrec, sxx, sxy, rumore = -1.0;
        static float pxP, pyP, pzP, fxP, fyP, fzP, ax, ay, az, afy, tUltima;
        public static double Coppie, Pendenza, Errore, MediaY, MediaX;
        public static bool Usata;

        public static void Azzera()
        {
            haPrec = false; ancora = false; sxx = 0.0; sxy = 0.0; rumore = -1.0;
            Coppie = 0.0; Pendenza = 0.0; Errore = 0.0; MediaY = 0.0; MediaX = 0.0; Usata = false;
        }

        // measurements of frame f (times in ticks): y = managers (without our checks) + camera, x = objects
        // drawn inside the managers, h = objects really hidden as the balance counts them (zero with
        // occlusion off), stato = things that change the drawing without going through h (size culling
        // pause, small shadows, mode), then position and direction of the camera of that frame
        public static void Campione(int f, bool valido, double y, int x, int h, int stato,
            float px, float py, float pz, float fx, float fy, float fz, float cDis, float ora, double tickMs)
        {
            if (!valido) { haPrec = false; return; }
            if (MediaY <= 0.0) { MediaY = y; MediaX = x; }
            else { MediaY += (y - MediaY) * 0.02; MediaX += (x - MediaX) * 0.02; }
            if (haPrec && fPrec == f - 1 && statoPrec == stato)
            {
                double dx = px - pxP, dyy = py - pyP, dz = pz - pzP;
                double d2 = dx * dx + dyy * dyy + dz * dz, dot = fx * fxP + fy * fyP + fz * fzP;
                double q = Math.Abs(py), dy = y - yPrec;
                int dh = h - hPrec, adh = dh < 0 ? -dh : dh;
                if (rumore < 0.0) rumore = tickMs;
                // the camera may have moved a little between the two frames (movement in progress), not jumped elsewhere
                double lm = 5.0 + 0.05 * q;
                bool confrontabili = d2 <= lm * lm && dot >= 0.995;
                int hMin = h < hPrec ? h : hPrec;
                if (confrontabili && hMin * 20 <= adh && adh >= DH_MIN)
                {
                    // useful pair: in one of the two frames there was (almost) nothing hidden (pause, per-second test,
                    // resume, buffer not arrived), in the other at least 200 objects
                    if (ancora && !Vicina(px, py, pz, fy)) { sxx = 0.0; sxy = 0.0; Coppie = 0.0; }   // other view: from scratch
                    double b = 2.0 * cDis;
                    if (Coppie > 0.0) b = Math.Min(6.0 * cDis, Math.Max(0.25 * cDis, Pendenza));
                    // residual compared to what is expected, clamped: noise + a part of the expected effect
                    double r = dy + b * dh, lim = LIM_RUMORE * rumore + LIM_EFFETTO * b * adh;
                    if (r > lim) r = lim; else if (r < -lim) r = -lim;
                    double k = 1.0 - 1.0 / MEMORIA;
                    sxx = sxx * k + (double)dh * dh;
                    sxy = sxy * k + dh * (b * dh - r);
                    Coppie = Coppie * k + 1.0;
                    Pendenza = sxy / sxx;
                    ancora = true; ax = px; ay = py; az = pz; afy = fy; tUltima = ora;
                }
                else if (confrontabili)
                {
                    // no state change: the difference is noise (also the part due to movement, which weighs
                    // the same on the useful pairs). A hitch counts at most 5 times the noise.
                    double a = Math.Abs(dy);
                    if (a > rumore * 5.0) a = rumore * 5.0;
                    rumore += (a - rumore) * 0.05;
                }
                if (sxx > 0.0) Errore = 1.25 * rumore / Math.Sqrt(sxx);
            }
            haPrec = true; fPrec = f; hPrec = h; statoPrec = stato; yPrec = y;
            pxP = px; pyP = py; pzP = pz; fxP = fx; fyP = fy; fzP = fz;
        }

        // view similar to that of the last pairs: height between 0.6 and 1.6 times, tilt within about ten
        // degrees, no farther than 300 m (or twice the height)
        static bool Vicina(float px, float py, float pz, float fy)
        {
            double qa = Math.Max(20.0, Math.Abs(ay)), q = Math.Max(20.0, Math.Abs(py));
            if (q < qa * 0.6 || q > qa * 1.6 || Math.Abs(fy - afy) > 0.17) return false;
            double dx = px - ax, dz = pz - az, lim = Math.Max(300.0, 2.0 * qa);
            return dx * dx + dz * dz <= lim * lim;
        }

        // cost (ticks) of a hidden object to use in the balance for the given view; Usata says where it comes from
        public static float Costo(float px, float py, float pz, float fy, float cDis, float ora)
        {
            Usata = false;
            if (!ancora || Coppie < 4.0 || sxx <= 0.0 || ora - tUltima > SCADENZA || Errore > 0.25 * cDis || !Vicina(px, py, pz, fy)) return cDis;
            Usata = true;
            return (float)Math.Min(4.0 * cDis, Math.Max(0.5 * cDis, Pendenza));
        }
    }
    // ==== [revision 8] ESTIMATE-END
}
