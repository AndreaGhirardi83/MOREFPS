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
        public static MethodInfo Metodo(string nome)
        {
            return typeof(PoCull).GetMethod(nome, BindingFlags.Public | BindingFlags.Static);
        }

        // PO asks "can I draw this object?": if it is covered by the buildings we answer no
        public static void Postfix(ProceduralObject obj, ref bool __result)
        {
            // (Spento: occlusion paused in this frame, no mesh reading for nothing)
            if (!__result || obj == null) return;
            // [revision 9] heartbeat: PO is drawing (by ITS rules, before we decide). Without a heartbeat in a
            // frame no PO acts as an occluder (PO off, city closing, no object within the draw radius).
            Occlusion.PoVisti++;
            // [revision 7] small shadows: they apply even with occlusion off or paused
            bool ombre = Occlusion.OmbreAttive && !Occlusion.OmbraLontana(obj.m_position.x, obj.m_position.y, obj.m_position.z);
            bool occ = Occlusion.Attiva && !Occlusion.Spento();
            if (!occ && !ombre) return;
            try
            {
                Mesh mesh = obj.m_mesh;
                if (mesh == null) return;
                Bounds b = mesh.bounds;
                // [revision 11c] PO draws without m_scale (the scale of old saves is already in the vertices): a scale
                // below 1 would shrink the box under the drawn model. Never below 1 (conservative in both cases)
                float sc = obj.m_scale > 1f ? obj.m_scale : 1f;
                // exact oriented box of the model (position, 3D rotation, scale)
                if (occ && Occlusion.NascondiScatola(Occlusion.CAT_PO, obj.m_position, obj.m_rotation, b.min * sc, b.max * sc, true, 0.1f, true, true)) { __result = false; return; }
                // PO draws right after, with Graphics.DrawMesh(mesh, position, rotation, ...)
                if (ombre) Occlusion.OmbraPoPrepara(mesh, obj.m_position, b.min, b.max, sc);
            }
            catch (Exception ex) { Loading.Una("Procedural Objects", ex); }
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
        const byte ST_VIA = 0, ST_FERMO = 1, ST_FORMA = 2, ST_OSTACOLO = 3, ST_NIENTE = 4;
        const int FERMO_PER = 20;          // frames without changes before (re)becoming an occluder
        const float SPESSORE_MIN = 0.2f;

        sealed class ScanEntry
        {
            public ProceduralObject o;
            public int indice;               // last known slot in the PO list
            public byte stato;
            public bool guardata;            // in the list checked at every frame
            public bool dubbio = true;       // content (model, material) possibly changed: at verification everything is reread
            public bool attivo;              // flag of the last frame
            public bool perso;
            public Vector3 pos; public Quaternion rot;       // last state seen (and that of the snapshot, if an occluder)
            public Mesh mesh; public Material mat; public Texture tex;
            public bool flip, moduli; public int vis;
            public int fermoDa, inModifica = -1, vistoA = -1;
            public Occlusion.PoShape forma;
            public ulong chiaveMesh, firma;
            public bool suolo, materialeOk;
            public Vector3 bmn, bmx;
        }

        sealed class ByReference<T> : IEqualityComparer<T> where T : class
        {
            public bool Equals(T a, T b) { return ReferenceEquals(a, b); }
            public int GetHashCode(T a) { return RuntimeHelpers.GetHashCode(a); }
        }

        static ProceduralObjectsLogic logica;
        static List<ProceduralObject> lista;
        static int gen = -1, contatore, ultimoFrame = -1000;
        static float sogliaUsata = -1f;
        static bool massaPrima;
        static readonly Dictionary<ProceduralObject, ScanEntry> tutte = new Dictionary<ProceduralObject, ScanEntry>(new ByReference<ProceduralObject>());
        static readonly Dictionary<ProceduralObject, int> toccati = new Dictionary<ProceduralObject, int>(new ByReference<ProceduralObject>());
        static readonly List<ScanEntry> guardate = new List<ScanEntry>();    // ST_FERMO, ST_FORMA, ST_OSTACOLO: at every frame
        static readonly List<ScanEntry> candidate = new List<ScanEntry>();   // all large POs: slow check in rotation
        static ProceduralObject[] noti = new ProceduralObject[0];
        static int cursore, cursoreLento, daVerificare;
        static bool sporco;
        // [revision 10] NEW occluders waiting to enter the snapshot. Removing an occluder must be immediate
        // (sporco); adding one can wait. Without this, after loading a city with thousands of large
        // POs the shapes arrive from the threads one per frame and the snapshot (hundreds of KB) was rebuilt
        // at every frame for tens of seconds: a lot of memory to throw away, i.e. garbage collector stutters.
        static bool nuovi;
        static int ultimaRicostruzione;
        const int RICOSTRUISCI_OGNI = 30;   // frames between two rebuilds for additions only (if there are many occluders)
        static ScanEntry[] postoVoce = new ScanEntry[0];
        // shapes per content (model + grounded or not): clones and objects with the same base model share it
        static readonly Dictionary<ulong, Occlusion.PoShape> forme = new Dictionary<ulong, Occlusion.PoShape>();
        static readonly Dictionary<Mesh, ulong> chiaviBase = new Dictionary<Mesh, ulong>(new ByReference<Mesh>());
        static readonly Dictionary<Texture, bool> alphaTex = new Dictionary<Texture, bool>(new ByReference<Texture>());
        static readonly List<Vector3> listaV = new List<Vector3>();
        static readonly List<int> listaT = new List<int>();
        static readonly List<ProceduralObject> tmpOgg = new List<ProceduralObject>();
        static readonly List<ScanEntry> tmpVoci = new List<ScanEntry>();

        public static void Collega()
        {
            Azzera(true);
            Occlusion.PoStato = "";
            Occlusion.PoScansione = Scansione;
            Occlusion.PoLavoro = Lavoro;
            Occlusion.PoPulizia = Pulisci;
        }

        // [revision 10] city closed (back to the menu): the PO objects, their vertices and the
        // models of the city just closed are not kept in memory until the next loading
        static void Pulisci()
        {
            Azzera(true);
            noti = new ProceduralObject[0];
            listaV.Clear(); listaT.Clear(); tmpOgg.Clear(); tmpVoci.Clear();
            listaV.TrimExcess(); listaT.TrimExcess();
        }

        static void Azzera(bool ancheForme)
        {
            tutte.Clear(); toccati.Clear(); guardate.Clear(); candidate.Clear();
            noti = new ProceduralObject[0]; cursore = 0; cursoreLento = 0; daVerificare = 0;
            postoVoce = new ScanEntry[0]; sporco = false; nuovi = false; massaPrima = false;
            logica = null; lista = null;
            if (ancheForme) { forme.Clear(); chiaviBase.Clear(); alphaTex.Clear(); }
            Occlusion.PoSpegni();
            Occlusion.PoCandidati = 0; Occlusion.PoInAttesa = 0;
        }

        static bool Uguali(Vector3 a, Vector3 b) { return a.x == b.x && a.y == b.y && a.z == b.z; }
        static bool Uguali(Quaternion a, Quaternion b) { return a.x == b.x && a.y == b.y && a.z == b.z && a.w == b.w; }

        // ------------------------------------------------------------------ at every frame, before the buffer
        // Called after the Updates of the frame (PO has already decided what to draw and has already applied the user's
        // changes) and before the cores start: the buffer of this frame never contains an occluder that PO
        // has moved, modified, deleted or stopped drawing.
        public static void Scansione()
        {
            ProceduralObjectsLogic lg = ProceduralObjectsLogic.instance;
            List<ProceduralObject> ls = (object)lg != null ? lg.proceduralObjects : null;
            bool vivo = Occlusion.PoVisti > 0;
            Occlusion.PoVisti = 0;
            if (ls == null || !Settings.OstacoliPo)
            {
                if (lista != null || Occlusion.PoRegistrati > 0) Azzera(false);
                return;
            }
            if (!ReferenceEquals(lg, logica) || !ReferenceEquals(ls, lista) || gen != Occlusion.PoGenerazione || sogliaUsata != Settings.PoMinSize)
            {
                Azzera(gen != Occlusion.PoGenerazione);
                logica = lg; lista = ls; gen = Occlusion.PoGenerazione; sogliaUsata = Settings.PoMinSize;
            }
            contatore++;
            int fr = Occlusion.FotogrammaRender();
            // scan skipped for more than 3 frames (mod or occlusion off): the changes made in the meantime were not
            // seen -> all large POs go back to verification (fast if nothing changed)
            if (fr - ultimoFrame > 3 && ultimoFrame != -1000) TuttiDaVerificare();
            ultimoFrame = fr;

            int n = ls.Count;
            // objects in the user's hands: the one being edited and the selected ones (there PO changes vertices, position...)
            bool massa = false;
            ProceduralObject ed = lg.currentlyEditingObject;
            if ((object)ed != null) Tocca(ed);
            List<ProceduralObject> sel = lg.pObjSelection;
            if (sel != null)
            {
                int ns = sel.Count;
                if (ns > 300) massa = true;   // huge selection: all large POs as "being edited", without looking for them one by one
                else for (int i = 0; i < ns; i++) Tocca(sel[i]);
            }
            // selection tools (distortion, projection, alignments, textures...): they work on their own list
            ProceduralObjects.SelectionMode.SelectionModeAction az = lg.selectionModeAction;
            List<ProceduralObject> sel2 = az != null ? az.selection : null;
            if (sel2 != null && !ReferenceEquals(sel2, sel))
            {
                int ns = sel2.Count;
                if (ns > 300) massa = true;
                else for (int i = 0; i < ns; i++) Tocca(sel2[i]);
            }
            // end of a huge selection: small ones may also have become large -> start over
            if (massaPrima && !massa) { Azzera(false); logica = lg; lista = ls; gen = Occlusion.PoGenerazione; sogliaUsata = Settings.PoMinSize; }
            massaPrima = massa;

            int persi = 0, attesa = 0;
            for (int i = guardate.Count - 1; i >= 0; i--)
            {
                ScanEntry v = guardate[i];
                if (v.stato == ST_VIA || v.stato == ST_NIENTE)
                {
                    v.guardata = false;
                    guardate[i] = guardate[guardate.Count - 1]; guardate.RemoveAt(guardate.Count - 1);
                    continue;
                }
                ProceduralObject o = v.o;
                int ix = v.indice;
                if (ix < 0 || ix >= n || !ReferenceEquals(ls[ix], o))
                {
                    int tr = Vicino(ls, n, ix, o);
                    if (tr >= 0) v.indice = tr; else { v.perso = true; persi++; }
                }
                Vector3 p = o.m_position; Quaternion q = o.m_rotation;
                Mesh me = o.m_mesh; Material mt = o.m_material; Texture tx = o.customTexture;
                bool contenuto = !ReferenceEquals(me, v.mesh) || !ReferenceEquals(mt, v.mat) || !ReferenceEquals(tx, v.tex);
                bool inMano = massa || v.inModifica == contatore;
                List<POModule> md = o.m_modules;
                bool moduli = md != null && md.Count > 0;
                bool cambiato = contenuto || inMano || !Uguali(p, v.pos) || !Uguali(q, v.rot)
                    || o.flipFaces != v.flip || (int)o.m_visibility != v.vis || moduli != v.moduli;
                if (cambiato)
                {
                    if (v.stato == ST_OSTACOLO) Togli(v);   // (with the old position: the one in the buffers)
                    if (contenuto || inMano) v.dubbio = true;
                    v.stato = ST_FERMO; v.fermoDa = contatore;
                    v.pos = p; v.rot = q; v.mesh = me; v.mat = mt; v.tex = tx;
                    v.flip = o.flipFaces; v.vis = (int)o.m_visibility; v.moduli = moduli;
                }
                else if (v.stato == ST_FORMA && v.forma != null && v.forma.stato == 1)
                {
                    // shape arrived from the threads: occluder, or nothing (no useful box)
                    // (it enters the snapshot at the next rebuild: see "nuovi")
                    if (v.forma.sc != null || v.forma.tri != null) { v.stato = ST_OSTACOLO; nuovi = true; }
                    else v.stato = ST_NIENTE;
                }
                if (v.stato == ST_FERMO || v.stato == ST_FORMA) attesa++;
            }
            if (persi > 0) Persi(ls, n, persi);
            // [revision 10] a removed occluder: immediately. Only new occluders: immediately if they are few (it costs nothing),
            // otherwise at most one rebuild every RICOSTRUISCI_OGNI frames.
            if (sporco || (nuovi && (guardate.Count <= 256 || contatore - ultimaRicostruzione >= RICOSTRUISCI_OGNI))) Ricostruisci();
            Occlusion.PoNuoviPendenti = nuovi;   // [revision 17] occluders ready but not yet in the threads' list (for the A/B test)

            // flags of this frame: it occludes only what PO is drawing
            byte[] fl = Occlusion.PoFlag();
            ScanEntry[] pv = postoVoce;
            int np = Math.Min(pv.Length, fl.Length);
            for (int d = 0; d < np; d++)
            {
                ScanEntry v = pv[d];
                ProceduralObject o = v.o;
                bool att = vivo && o._insideRenderView;
                if (att) { Layer ly = o.layer; if (ly != null && ly.m_isHidden) att = false; }
                fl[d] = att ? (byte)1 : (byte)0;
                // it stops occluding with a still camera (hidden layer, draw distance changed, PO off): the
                // objects remembered as hidden behind it must be checked again
                // ([revision 10] missing shape: it should not happen; when in doubt the whole screen is checked again
                // instead of breaking the scan, which would turn off the PO occluders for the whole game)
                if (!att && v.attivo)
                {
                    if (v.forma != null) Occlusion.PoOstacoloTolto(v.pos.x, v.pos.y, v.pos.z, v.forma.raggio + 1f);
                    else Occlusion.PoOstacoliToltiTutti();
                }
                v.attivo = att;
            }
            Occlusion.PoCandidati = candidate.Count;
            Occlusion.PoInAttesa = attesa;
            daVerificare = attesa;
        }

        static void Tocca(ProceduralObject o)
        {
            if ((object)o == null) return;
            ScanEntry v;
            if (tutte.TryGetValue(o, out v))
            {
                if (v == null) { toccati[o] = contatore; return; }   // small: reclassified when the user lets go of it
                v.inModifica = contatore;
                if (v.stato == ST_NIENTE) Rivaluta(v);
            }
        }

        static int Vicino(List<ProceduralObject> ls, int n, int ix, ProceduralObject o)
        {
            if (ix < 0) return -1;
            // an object deleted before this one shifts the index by one: it is searched around there
            for (int k = 1; k <= 16; k++) { int j = ix - k; if (j < 0) break; if (j < n && ReferenceEquals(ls[j], o)) return j; }
            for (int k = 1; k <= 4; k++) { int j = ix + k; if (j >= n) break; if (ReferenceEquals(ls[j], o)) return j; }
            return -1;
        }

        static int Cerca(List<ProceduralObject> ls, int n, ProceduralObject o)
        {
            for (int i = 0; i < n; i++) if (ReferenceEquals(ls[i], o)) return i;
            return -1;
        }

        // objects under observation not found in their slot: searched in the whole list; if not there, deleted
        static void Persi(List<ProceduralObject> ls, int n, int persi)
        {
            if (persi > 8)
            {
                for (int i = 0; i < n; i++)
                {
                    ProceduralObject o = ls[i];
                    ScanEntry w;
                    if ((object)o != null && tutte.TryGetValue(o, out w) && w != null) { w.indice = i; w.vistoA = contatore; }
                }
            }
            for (int i = guardate.Count - 1; i >= 0; i--)
            {
                ScanEntry v = guardate[i];
                if (!v.perso) continue;
                v.perso = false;
                int j = persi > 8 ? (v.vistoA == contatore ? v.indice : -1) : Cerca(ls, n, v.o);
                if (j >= 0) v.indice = j; else Elimina(v);
            }
        }

        static void Elimina(ScanEntry v)
        {
            if (v.stato == ST_OSTACOLO) Togli(v);
            v.stato = ST_VIA;
            tutte.Remove(v.o);
        }

        // the occluder leaves the snapshot; what it covered must be checked again
        static void Togli(ScanEntry v)
        {
            if (v.attivo && v.forma != null) Occlusion.PoOstacoloTolto(v.pos.x, v.pos.y, v.pos.z, v.forma.raggio + 1f);
            v.attivo = false;
            sporco = true;
        }

        static void Rivaluta(ScanEntry v)
        {
            if (v.stato == ST_VIA) return;
            if (v.stato == ST_OSTACOLO) Togli(v);
            v.stato = ST_FERMO; v.fermoDa = contatore;
            if (!v.guardata) { v.guardata = true; guardate.Add(v); }
        }

        static void TuttiDaVerificare()
        {
            for (int i = 0; i < candidate.Count; i++)
            {
                ScanEntry v = candidate[i];
                if (v.stato == ST_VIA) continue;
                Rivaluta(v);
                v.fermoDa = contatore - FERMO_PER;   // verifiable immediately (the verification checks again that it is still)
            }
        }

        static void Ricostruisci()
        {
            sporco = false; nuovi = false; ultimaRicostruzione = contatore;
            tmpVoci.Clear();
            for (int i = 0; i < guardate.Count; i++) if (guardate[i].stato == ST_OSTACOLO) tmpVoci.Add(guardate[i]);
            int k = tmpVoci.Count;
            Occlusion.PoOccluder[] el = new Occlusion.PoOccluder[k];
            for (int i = 0; i < k; i++)
            {
                ScanEntry v = tmpVoci[i];
                Quaternion r = v.rot;
                // same formula as Unity (Quaternion * Vector3), as in Occlusion.NascondiScatola
                float qx2 = r.x * 2f, qy2 = r.y * 2f, qz2 = r.z * 2f;
                float xx = r.x * qx2, yy = r.y * qy2, zz = r.z * qz2;
                float xy = r.x * qy2, xz = r.x * qz2, yz = r.y * qz2;
                float wx = r.w * qx2, wy = r.w * qy2, wz = r.w * qz2;
                el[i].px = v.pos.x; el[i].py = v.pos.y; el[i].pz = v.pos.z;
                el[i].m00 = 1f - (yy + zz); el[i].m01 = xy - wz; el[i].m02 = xz + wy;
                el[i].m10 = xy + wz; el[i].m11 = 1f - (xx + zz); el[i].m12 = yz - wx;
                el[i].m20 = xz - wy; el[i].m21 = yz + wx; el[i].m22 = 1f - (xx + yy);
                el[i].bnx = v.bmn.x; el[i].bny = v.bmn.y; el[i].bnz = v.bmn.z; el[i].bxx = v.bmx.x; el[i].bxy = v.bmx.y; el[i].bxz = v.bmx.z;
                el[i].raggio = v.forma.raggio; el[i].dim = v.forma.dim; el[i].sc = v.forma.sc; el[i].tri = v.forma.tri;
                el[i].suolo = v.suolo;   // [revision 10] shape computed with the terrain below: not valid with the camera underground
            }
            int[] ordine = Occlusion.PoPubblica(el, k);
            ScanEntry[] pv = new ScanEntry[ordine.Length];
            for (int d = 0; d < ordine.Length; d++) { ScanEntry v = tmpVoci[ordine[d]]; pv[d] = v; }
            postoVoce = pv;
            tmpVoci.Clear();
        }

        // ------------------------------------------------------------------ slow work (from Update)
        public static void Lavoro()
        {
            List<ProceduralObject> ls = lista;
            if (ls == null || !Settings.OstacoliPo) return;
            long limite = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2000;   // half a millisecond per frame
            int n = ls.Count;

            // 1) large POs still for long enough: verification (models are read here) and shape request
            if (daVerificare > 0)
            {
                for (int i = guardate.Count - 1; i >= 0; i--)
                {
                    ScanEntry v = guardate[i];
                    if (v.stato != ST_FERMO || contatore - v.fermoDa < FERMO_PER) continue;
                    try { Verifica(v); }
                    catch (Exception ex) { Loading.Una("Procedural Object, check", ex); v.stato = ST_NIENTE; v.forma = null; }
                    if (Stopwatch.GetTimestamp() > limite) return;
                }
            }

            // 2) search for new POs: reference comparison (a few thousand per frame); only objects never
            //    seen cost a reading of the model bounds
            if (noti.Length < n) Array.Resize(ref noti, n + 256);
            int passi = Math.Min(n, 1024);
            for (int s = 0; s < passi; s++)
            {
                if (cursore >= n) cursore = 0;
                int i = cursore++;
                ProceduralObject o = ls[i];
                if (ReferenceEquals(o, noti[i])) continue;
                noti[i] = o;
                if ((object)o == null) continue;
                ScanEntry v;
                if (tutte.TryGetValue(o, out v)) { if (v != null) v.indice = i; continue; }
                Classifica(o, i);
                if (Stopwatch.GetTimestamp() > limite) return;
            }

            // 3) small ones the user had in hand: reclassified when released
            if (toccati.Count > 0)
            {
                tmpOgg.Clear();
                foreach (KeyValuePair<ProceduralObject, int> kv in toccati) if (contatore - kv.Value >= FERMO_PER) tmpOgg.Add(kv.Key);
                for (int i = 0; i < tmpOgg.Count; i++)
                {
                    ProceduralObject o = tmpOgg[i];
                    toccati.Remove(o);
                    ScanEntry v;
                    // (slot in the list unknown: -1. If it is large, the scan looks for it; if in the meantime it has
                    // been deleted, the scan does not find it and removes it)
                    if (tutte.TryGetValue(o, out v) && v == null) { tutte.Remove(o); Classifica(o, -1); }
                    if (Stopwatch.GetTimestamp() > limite) break;   // the others stay in "toccati" for the next frame
                }
                tmpOgg.Clear();
                if (Stopwatch.GetTimestamp() > limite) return;
            }

            // 4) safety net: one large PO per frame checked thoroughly (changes arrived by paths that
            //    the scan does not see: tools that change non-selected objects, terrain dug underneath...)
            if (candidate.Count > 0)
            {
                if (cursoreLento >= candidate.Count) cursoreLento = 0;
                ScanEntry v = candidate[cursoreLento];
                if (v.stato == ST_VIA) { candidate[cursoreLento] = candidate[candidate.Count - 1]; candidate.RemoveAt(candidate.Count - 1); }
                else
                {
                    cursoreLento++;
                    if (v.stato == ST_OSTACOLO || v.stato == ST_NIENTE)
                    {
                        try { Controllo(v, ls, n); }
                        catch (Exception ex) { Loading.Una("Procedural Object, slow check", ex); v.dubbio = true; Rivaluta(v); }
                    }
                }
            }

            // the table of all POs must not grow with deleted objects
            if (tutte.Count > n + 4096)
            {
                tmpOgg.Clear();
                Dictionary<ProceduralObject, bool> vivi = new Dictionary<ProceduralObject, bool>(new ByReference<ProceduralObject>());
                for (int i = 0; i < n; i++) if ((object)ls[i] != null) vivi[ls[i]] = true;
                foreach (KeyValuePair<ProceduralObject, ScanEntry> kv in tutte) if (!vivi.ContainsKey(kv.Key)) tmpOgg.Add(kv.Key);
                for (int i = 0; i < tmpOgg.Count; i++)
                {
                    ScanEntry v;
                    if (tutte.TryGetValue(tmpOgg[i], out v) && v != null) Elimina(v); else tutte.Remove(tmpOgg[i]);
                }
                tmpOgg.Clear();
            }
        }

        // second-longest side >= threshold and shortest side >= 20 cm
        static bool Grande(Vector3 sz)
        {
            float a = Mathf.Abs(sz.x), b = Mathf.Abs(sz.y), c = Mathf.Abs(sz.z), t;
            if (a < b) { t = a; a = b; b = t; }
            if (b < c) { t = b; b = c; c = t; }
            if (a < b) { t = a; a = b; b = t; }
            return b >= sogliaUsata && c >= SPESSORE_MIN && a < 4000f;
        }

        // [revision 20] Ploppable Asphalt (asphalt, pavement, gravel, grass): flat surfaces, thickness does not matter
        // (z multiplied by 2.2173: if PO has not yet set the correct bounds, those of the raw model are
        // shorter in z; better one more candidate than a real asphalt discarded forever)
        static bool GrandePiatto(Vector3 sz)
        {
            float a = Mathf.Abs(sz.x), b = Mathf.Abs(sz.y), c = Mathf.Abs(sz.z) * -Occlusion.PA_Z, t;
            if (a < b) { t = a; a = b; b = t; }
            if (b < c) { t = b; b = c; c = t; }
            if (a < b) { t = a; a = b; b = t; }
            return b >= sogliaUsata && a < 4000f;
        }

        static void Classifica(ProceduralObject o, int indice)
        {
            ScanEntry v = null;
            try
            {
                Mesh me = o.m_mesh;
                if (me != null && (o.isPloppableAsphalt ? GrandePiatto(me.bounds.size) : Grande(me.bounds.size)))
                    v = new ScanEntry { o = o, indice = indice, stato = ST_FERMO, fermoDa = contatore, pos = o.m_position, rot = o.m_rotation, mesh = me, mat = o.m_material, tex = o.customTexture };
            }
            catch (Exception) { v = null; }
            tutte[o] = v;
            if (v == null) return;
            candidate.Add(v);
            v.guardata = true; guardate.Add(v);
            daVerificare++;
        }

        static ulong Mescola(ulong h, int x) { unchecked { return (h ^ (uint)x) * 1099511628211UL; } }

        // quick hash of the model from the vertices PO keeps in memory (no Unity calls)
        static ulong Firma(ProceduralObject o)
        {
            Vertex[] vs = o.vertices;
            if (vs == null) return 1UL;
            int n = vs.Length, passo = n <= 4096 ? 1 : (n + 4095) / 4096;
            ulong h = Mescola(1469598103934665603UL, n);
            for (int i = 0; i < n; i += passo)
            {
                Vertex x = vs[i];
                if ((object)x == null) { h = Mescola(h, -7); continue; }
                Vector3 p = x.Position;
                h = Mescola(h, (int)(p.x * 1000f)); h = Mescola(h, (int)(p.y * 1000f)); h = Mescola(h, (int)(p.z * 1000f));
            }
            return h;
        }

        // under the whole lower edge of the model there is terrain (within 30 cm): it cannot be looked at from below
        static bool Appoggiato(Vector3 p, Quaternion q, Vector3 mn, Vector3 mx)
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
        static bool MaterialePiatto(ProceduralObject o)
        {
            Material mt = o.m_material;
            string nome = (o.basePrefabName ?? "?") + " #" + o.id;
            if (mt == null || mt.shader == null) { Occlusion.RegistraPiattoEscluso(nome, "no material"); return false; }
            string sn = mt.shader.name ?? "";
            if (Occlusion.MaterialeNonCopre(mt) || Occlusion.MaiOstacolo(o.basePrefabName)) { Occlusion.RegistraPiattoEscluso(nome, "excluded shader or never_occluders.txt: " + sn); return false; }
            // the model correction (z times -2.2173) applies only with the road (Net) shader that Ploppable Asphalt
            // gives these objects; with another shader the model is drawn as it is and the shape would be wrong
            if (sn.IndexOf("Net", StringComparison.OrdinalIgnoreCase) < 0) { Occlusion.RegistraPiattoEscluso(nome, "not a road shader: " + sn); return false; }
            for (int i = 0; i < SHADER_NO.Length; i++)
                if (sn.IndexOf(SHADER_NO[i], StringComparison.OrdinalIgnoreCase) >= 0) { Occlusion.RegistraPiattoEscluso(nome, "shader " + sn); return false; }
            Texture tx = o.customTexture;
            if ((object)tx != null && ConAlpha(tx)) { Occlusion.RegistraPiattoEscluso(nome, "custom texture with transparency"); return false; }
            return true;
        }

        static bool MaterialeOpaco(ProceduralObject o)
        {
            Material mt = o.m_material;
            if (mt == null || mt.shader == null) return false;
            if (Occlusion.MaterialeNonCopre(mt)) return false;
            if (Occlusion.MaiOstacolo(o.basePrefabName)) return false;   // [revision 19] user list
            string sn = mt.shader.name ?? "";
            // only the solid shaders of buildings and props; everything else (decals, fences, water, flags...) does not occlude
            if (sn.IndexOf("Building", StringComparison.OrdinalIgnoreCase) < 0 && sn.IndexOf("Prop", StringComparison.OrdinalIgnoreCase) < 0) return false;
            for (int i = 0; i < SHADER_NO.Length; i++) if (sn.IndexOf(SHADER_NO[i], StringComparison.OrdinalIgnoreCase) >= 0) return false;
            Texture tx = o.customTexture;
            if ((object)tx != null && ConAlpha(tx)) return false;
            return true;
        }

        // user-chosen texture with transparent areas (PNG with alpha channel): if the shader cuts them out, you can see
        // through the object. Since it is impossible to know here what the shader does, such an object does not occlude.
        static bool ConAlpha(Texture tx)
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

        static void Niente(ScanEntry v) { v.stato = ST_NIENTE; v.forma = null; }

        // main thread: the PO has been still for FERMO_PER frames. It is decided whether it can occlude and with which shape.
        static void Verifica(ScanEntry v)
        {
            ProceduralObject o = v.o;
            Mesh me = o.m_mesh; Material mt = o.m_material; Texture tx = o.customTexture;
            Vector3 p = o.m_position; Quaternion q = o.m_rotation;
            // changed between the last scan and now: it is not still, try again later
            if (!ReferenceEquals(me, v.mesh) || !ReferenceEquals(mt, v.mat) || !ReferenceEquals(tx, v.tex) || !Uguali(p, v.pos) || !Uguali(q, v.rot))
            {
                v.dubbio = true; v.fermoDa = contatore;
                v.pos = p; v.rot = q; v.mesh = me; v.mat = mt; v.tex = tx;
                return;
            }
            List<POModule> md = o.m_modules;
            v.flip = o.flipFaces; v.vis = (int)o.m_visibility; v.moduli = md != null && md.Count > 0;
            if (me == null) { v.dubbio = true; Niente(v); return; }
            Bounds b = me.bounds;
            Vector3 bmn = b.min, bmx = b.max;
            bool pa = o.isPloppableAsphalt;   // [revision 20]
            if (pa ? !GrandePiatto(bmx - bmn) : !Grande(bmx - bmn))
            {
                // no longer large (shrunk): back among the small ones
                Elimina(v);
                tutte[o] = null;
                return;
            }
            float qn = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            PropInfo bp = o._baseProp;
            ulong firma = Firma(o);
            if (v.flip || v.vis != (int)ProceduralObjectVisibility.Always || v.moduli
                || (!pa && (object)bp != null && bp.m_isDecal) || !(qn > 0.998f && qn < 1.002f) || !me.isReadable)
            { v.bmn = bmn; v.bmx = bmx; v.firma = firma; v.dubbio = true; Niente(v); return; }
            bool stesso = !v.dubbio && v.chiaveMesh != 0 && firma == v.firma && Uguali(bmn, v.bmn) && Uguali(bmx, v.bmx);
            if (!stesso) { v.materialeOk = pa ? MaterialePiatto(o) : MaterialeOpaco(o); v.chiaveMesh = 0; }
            v.firma = firma; v.bmn = bmn; v.bmx = bmx;
            v.dubbio = false;
            if (!v.materialeOk) { if (v.chiaveMesh == 0) v.chiaveMesh = 1; Niente(v); return; }   // (1 = content never read)
            bool suolo = !pa && Appoggiato(p, q, bmn, bmx);
            bool letto = false;
            if (v.chiaveMesh <= 1)
            {
                // model content: unmodified POs use the model of the starting prop / building, the same for
                // all (read only once); the others have their own model
                BuildingInfo bb = o._baseBuilding;
                bool diBase = ((object)bp != null && ReferenceEquals(bp.m_mesh, me)) || ((object)bb != null && ReferenceEquals(bb.m_mesh, me));
                ulong ch;
                if (!diBase || !chiaviBase.TryGetValue(me, out ch))
                {
                    Leggi(me);
                    letto = true;
                    ch = Mescola(1469598103934665603UL, listaV.Count);
                    for (int i = 0; i < listaV.Count; i++)
                    {
                        Vector3 x = listaV[i];
                        ch = Mescola(ch, (int)(x.x * 1000f)); ch = Mescola(ch, (int)(x.y * 1000f)); ch = Mescola(ch, (int)(x.z * 1000f));
                    }
                    ch = Mescola(ch, listaT.Count);
                    for (int i = 0; i < listaT.Count; i++) ch = Mescola(ch, listaT[i]);
                    if (ch <= 1) ch = 2;
                    if (diBase) chiaviBase[me] = ch;
                }
                v.chiaveMesh = ch;
            }
            v.suolo = suolo;
            Occlusion.PoShape f;
            if (pa)
            {
                // [revision 20] flat surface: its real faces, no box analysis
                ulong chiaveP = Mescola(v.chiaveMesh, 4242);
                if (!forme.TryGetValue(chiaveP, out f))
                {
                    if (!letto) Leggi(me);
                    f = Occlusion.FormaPiatta(listaV, listaT, (o.basePrefabName ?? "?") + " #" + o.id);
                    forme[chiaveP] = f;
                }
                listaV.Clear(); listaT.Clear();
                v.forma = f;
                v.stato = ST_FORMA;
                return;
            }
            // [revision 19] POs made from a BUILDING: openings closed up to 2 m as for buildings (the Italian Flats and
            // similar, with balconies and arches between 0.5 and 2 m, gave no occluder anymore as POs)
            bool daEdificio = (object)o._baseBuilding != null || o.baseInfoType == "BUILDING";
            ulong chiave = Mescola(Mescola(v.chiaveMesh, suolo ? 77 : 33), daEdificio ? 5 : 3);
            if (!forme.TryGetValue(chiave, out f))
            {
                if (!letto) Leggi(me);
                Vector3[] vv = listaV.ToArray();
                int[] tt = listaT.ToArray();
                // real bounds of the vertices read (those declared by the model can be wider)
                Vector3 mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), mx = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                for (int i = 0; i < vv.Length; i++) { mn = Vector3.Min(mn, vv[i]); mx = Vector3.Max(mx, vv[i]); }
                string nome = (o.basePrefabName ?? "?") + " #" + o.id;
                f = Occlusion.PoRichiediForma(vv, tt, mn, mx, suolo, nome, daEdificio);
                forme[chiave] = f;
            }
            listaV.Clear(); listaT.Clear();
            v.forma = f;
            v.stato = ST_FORMA;
        }

        static void Leggi(Mesh me)
        {
            listaV.Clear(); listaT.Clear();
            me.GetVertices(listaV);
            if (me.subMeshCount > 0) me.GetTriangles(listaT, 0);   // PO draws only the first part of the model
        }

        // slow check of a large PO already decided (occluder or not): if something does not add up, the verification is redone
        static void Controllo(ScanEntry v, List<ProceduralObject> ls, int n)
        {
            ProceduralObject o = v.o;
            if (v.indice < 0 || v.indice >= n || !ReferenceEquals(ls[v.indice], o))
            {
                int j = Cerca(ls, n, o);
                if (j < 0) { Elimina(v); return; }
                v.indice = j;
            }
            Mesh me = o.m_mesh;
            List<POModule> md = o.m_modules;
            bool diverso = !ReferenceEquals(me, v.mesh) || !ReferenceEquals(o.m_material, v.mat) || !ReferenceEquals(o.customTexture, v.tex)
                || o.flipFaces != v.flip || (int)o.m_visibility != v.vis || (md != null && md.Count > 0) != v.moduli;
            if (!diverso && me != null)
            {
                if (Firma(o) != v.firma) diverso = true;
                else
                {
                    Bounds b = me.bounds;
                    if (!Uguali(b.min, v.bmn) || !Uguali(b.max, v.bmx)) diverso = true;
                    // terrain dug under an object that counted as grounded (or filled under one that was not)
                    else if (v.forma != null && !o.isPloppableAsphalt && Appoggiato(o.m_position, o.m_rotation, v.bmn, v.bmx) != v.suolo) diverso = true;
                }
            }
            if (diverso) { v.dubbio = true; Rivaluta(v); v.pos = o.m_position; v.rot = o.m_rotation; v.mesh = me; v.mat = o.m_material; v.tex = o.customTexture; }
        }
    }
}
