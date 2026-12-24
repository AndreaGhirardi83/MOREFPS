// Revision 32 check outside the game (Mono, with the game's Assembly-CSharp.dll, ColossalManaged.dll and UnityEngine.dll next to the
// program): the network size rule, the lane skip, the network boxes and the decal size rule of a COMPILED MoreFPS.dll run on a random
// city (fences, chosen trees, lane props, moving camera) and every answer is written bit by bit to a file. Run it once for each of
// two builds, the two files must be identical:
//   network_size_compare.exe <MoreFPS.dll> <output file> [break]
// "break": one network height is changed by one unit in the last place, the files MUST differ.
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using ColossalFramework;
using UnityEngine;

static class NetworkSizeCompare
{
    const BindingFlags S = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    const BindingFlags I = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    delegate bool SmallNetwork(RenderManager.CameraInfo ci, bool node, ushort id, Bounds b, NetInfo info, int idx);
    delegate Bounds SegmentBox(ushort seg, Bounds b, NetInfo info, int idx, out float sup, out float alto, out float rag);
    delegate Bounds NetworkBox(Bounds b, NetInfo info, int idx, out float sup);
    delegate bool LaneSkip(RenderManager.CameraInfo ci, ushort id);
    delegate bool PropTest(RenderManager.CameraInfo ci, PropInfo info, Vector3 p, float scale, float angle, bool imt, out bool noShadow);
    delegate bool ImtTest(RenderManager.CameraInfo ci, Vector3 p, Vector4 size);

    static System.Random r = new System.Random(32);
    static Type occ, cull, set;
    static float F(double a, double b) { return (float)(a + r.NextDouble() * (b - a)); }

    // Unity objects without the engine: a non-zero native pointer makes "== null" answer as for a living object
    static T Vivo<T>() where T : UnityEngine.Object
    {
        T o = (T)FormatterServices.GetUninitializedObject(typeof(T));
        typeof(UnityEngine.Object).GetField("m_CachedPtr", I).SetValue(o, new IntPtr(1));
        return o;
    }
    static void Metti(Type t, string campo, object v) { t.GetField(campo, S).SetValue(null, v); }
    static void Prefabbricati<T>(T[] p) where T : PrefabInfo
    {
        FieldInfo f = typeof(PrefabCollection<T>).GetField("m_simulationPrefabs", S);
        object lista = f.GetValue(null) ?? Activator.CreateInstance(f.FieldType);
        Type voce = f.FieldType.GetGenericArguments()[0];
        Array a = Array.CreateInstance(voce, p.Length);
        for (int i = 0; i < p.Length; i++)
        {
            object v = FormatterServices.GetUninitializedObject(voce);
            voce.GetField("m_prefab", I).SetValue(v, p[i]);
            a.SetValue(v, i);
        }
        f.FieldType.GetField("m_buffer").SetValue(lista, a);
        f.FieldType.GetField("m_size").SetValue(lista, p.Length);
        f.SetValue(null, lista);
    }

    static D Prendi<D>(Type t, string nome) where D : class
    {
        ParameterInfo[] q = typeof(D).GetMethod("Invoke").GetParameters();
        Type[] tipi = new Type[q.Length];
        for (int i = 0; i < q.Length; i++) tipi[i] = q[i].ParameterType;
        return (D)(object)Delegate.CreateDelegate(typeof(D), t.GetMethod(nome, S, null, tipi, null));
    }

    static PropInfo NuovaProp(bool decal)
    {
        PropInfo p = Vivo<PropInfo>();
        p.m_generatedInfo = Vivo<PropInfoGen>();
        p.m_generatedInfo.m_size = new Vector3(F(0.2, 12), F(0.1, 9), F(0.2, 12));
        p.m_generatedInfo.m_center = new Vector3(F(-1, 1), F(0, 4), F(-1, 1));
        p.m_maxScale = F(0.5, 1.5); p.m_minScale = p.m_maxScale;
        p.m_isDecal = decal; p.m_hasEffects = r.Next(9) == 0; p.m_requireHeightMap = r.Next(5) == 0;
        p.m_prefabDataIndex = r.Next(2000);
        return p;
    }

    static int Main(string[] args)
    {
        Assembly asm = Assembly.LoadFrom(args[0]);
        bool rotto = args.Length > 2 && args[2] == "break";
        occ = asm.GetType("MoreFPS.Occlusion"); cull = asm.GetType("MoreFPS.Cull"); set = asm.GetType("MoreFPS.Settings");
        const int RETI = 60, N = 6000;
        Type tb = occ.GetNestedType("NetworkBounds", S | I) ?? asm.GetType("MoreFPS.NetworkBounds");
        Array limiti = (Array)occ.GetField("limitiReti", S).GetValue(null);
        NetInfo[] reti = new NetInfo[RETI];
        TreeInfo[] alberi = new TreeInfo[8];
        for (int i = 0; i < alberi.Length; i++)
        {
            alberi[i] = Vivo<TreeInfo>(); alberi[i].m_generatedInfo = Vivo<TreeInfoGen>();
            alberi[i].m_generatedInfo.m_size = new Vector3(F(3, 14), F(5, 30), F(3, 14)); alberi[i].m_maxScale = F(0.8, 1.4);
        }
        for (int i = 0; i < RETI; i++)
        {
            NetInfo n = reti[i] = Vivo<NetInfo>();
            n.m_minHeight = -F(0, 5); n.m_maxHeight = F(0.2, 8); n.m_halfWidth = F(1, 24); n.m_maxPropDistance = F(200, 1200); n.m_segmentLength = 64f;
            if (i % 6 != 0)
            {
                n.m_lanes = new NetInfo.Lane[1 + r.Next(3)];
                for (int k = 0; k < n.m_lanes.Length; k++)
                {
                    NetLaneProps lp = Vivo<NetLaneProps>();
                    lp.m_props = new NetLaneProps.Prop[1 + r.Next(4)];
                    for (int q = 0; q < lp.m_props.Length; q++)
                    {
                        lp.m_props[q] = new NetLaneProps.Prop();
                        if (r.Next(4) == 0) lp.m_props[q].m_finalTree = alberi[r.Next(8)]; else lp.m_props[q].m_finalProp = NuovaProp(r.Next(3) == 0);
                    }
                    n.m_lanes[k] = new NetInfo.Lane { m_laneProps = lp };
                }
            }
            object l = Activator.CreateInstance(tb, true);
            bool mesh = i % 5 != 0;
            foreach (object[] c in new object[][] {
                new object[] { "alto", i % 3 == 0 ? 0f : F(1, 30) }, new object[] { "rag", F(0, 9) }, new object[] { "distProp", n.m_maxPropDistance },
                new object[] { "luci", r.Next(2) == 0 }, new object[] { "particelle", r.Next(12) == 0 }, new object[] { "haMesh", mesh },
                new object[] { "meshMin", F(-6, 0) }, new object[] { "meshMax", F(0, 12) }, new object[] { "meshLarg", F(1, 30) },
                new object[] { "extraY", i % 7 == 0 ? F(1, 40) : 0f }, new object[] { "extraLato", i % 11 == 0 ? F(1, 6) : 0f }, new object[] { "alberi", r.Next(2) == 0 } })
                tb.GetField((string)c[0], I).SetValue(l, c[1]);
            if (rotto && i == 17)
            {
                byte[] y = BitConverter.GetBytes(n.m_maxHeight); y[0] ^= 1; n.m_maxHeight = BitConverter.ToSingle(y, 0);
            }
            limiti.SetValue(l, i);
        }
        Prefabbricati(reti); Prefabbricati(alberi);
        NetManager nm = Vivo<NetManager>();
        nm.m_segments = new Array16<NetSegment>(36864u); nm.m_nodes = new Array16<NetNode>(32768u);
        typeof(Singleton<NetManager>).GetField("sInstance", S).SetValue(null, nm);
        SimulationManager sm = Vivo<SimulationManager>();
        typeof(Singleton<SimulationManager>).GetField("sInstance", S).SetValue(null, sm);
        NetSegment[] sb = nm.m_segments.m_buffer;
        ushort[] ids = new ushort[N];
        for (int i = 0; i < N; i++)
        {
            ushort id = ids[i] = (ushort)(1 + r.Next(36000));
            Vector3 mn = new Vector3(F(-8000, 8000), F(0, 900), F(-8000, 8000));
            Bounds b = new Bounds(); b.SetMinMax(mn, mn + new Vector3(F(4, 130), F(0.5, 40), F(4, 130)));
            sb[id].m_bounds = b; sb[id].m_infoIndex = (ushort)r.Next(RETI);
            sb[id].m_leftFenceInfoIndex = (ushort)(r.Next(8) == 0 ? r.Next(RETI) : 65535);
            sb[id].m_rightFenceInfoIndex = (ushort)(r.Next(8) == 0 ? r.Next(RETI) : 65535);
            sb[id].m_treeInfoIndex = (ushort)(r.Next(5) == 0 ? r.Next(8) : 65535);
        }
        RenderManager.CameraInfo ci = (RenderManager.CameraInfo)FormatterServices.GetUninitializedObject(typeof(RenderManager.CameraInfo));
        Metti(set, "Attivo", true); Metti(cull, "Sospeso", false); Metti(occ, "cameraAgganciata", true); Metti(cull, "camCache", ci); Metti(cull, "focale", 1870f);
        // occlusion off: only the size rules are compared
        FieldInfo att = occ.GetField("Attiva", S); if (att != null) att.SetValue(null, false); else Metti(set, "OcclusioneReale", false);
        SmallNetwork piccola = Prendi<SmallNetwork>(occ, "RetePiccola");
        SegmentBox scatSeg = Prendi<SegmentBox>(occ, "ScatolaSegmento");
        NetworkBox scat = Prendi<NetworkBox>(occ, "ScatolaVera");
        LaneSkip corsia = Prendi<LaneSkip>(cull, "SegmentoDaSaltare");
        PropTest prop = Prendi<PropTest>(cull, "ValutaProp");
        ImtTest imt = Prendi<ImtTest>(cull, "ValutaDecalImt");
        PropInfo[] decal = new PropInfo[50]; for (int i = 0; i < 50; i++) { decal[i] = NuovaProp(i % 4 != 0); decal[i].m_isMarker = false; }
        FieldInfo fCam = cull.GetField("camPos", S), fF1 = occ.GetField("frameRender", S), fF2 = cull.GetField("frameCache", S);
        Vector3 cam = new Vector3(300, 420, -200);
        int fr = 100, si = 0, sc = 0, sd = 0, casi = 0;
        using (BinaryWriter w = new BinaryWriter(File.Create(args[1])))
        {
            for (int giro = 0; giro < 60; giro++)
            {
                if (giro % 15 == 14) cull.GetMethod("AzzeraCache", S).Invoke(null, null);
                sm.m_isNightTime = giro % 5 == 4;
                fr++; cam += new Vector3(F(-300, 300), F(-90, 80), F(-300, 300)); if (cam.y < 5 || cam.y > 1500) cam.y = 200;
                fCam.SetValue(null, cam); fF1.SetValue(null, fr); fF2.SetValue(null, fr);
                for (int i = 0; i < N; i++)
                {
                    ushort id = ids[i]; int x = sb[id].m_infoIndex; Bounds b0 = sb[id].m_bounds; float s, a, g;
                    bool p = piccola(ci, false, id, b0, reti[x], x), q = piccola(ci, true, (ushort)(id % 32768), b0, reti[x], x), c = corsia(ci, id);
                    w.Write(p); w.Write(q); w.Write(c); if (p) si++; if (c) sc++;
                    if (giro < 5)
                    {
                        Bounds b = scatSeg(id, b0, reti[x], x, out s, out a, out g); Scrivi(w, b); w.Write(s); w.Write(a); w.Write(g);
                        b = scat(b0, reti[x], x, out s); Scrivi(w, b); w.Write(s);
                    }
                    PropInfo d = decal[i % 50]; bool ns;
                    Vector3 pos = new Vector3(cam.x + F(-900, 900), cam.y + F(-500, 60), cam.z + F(-900, 900));
                    p = prop(ci, d, pos, d.m_maxScale, F(0, 6.28), false, out ns); w.Write(p); w.Write(ns); if (!p) sd++;
                    w.Write(imt(ci, pos, new Vector4(F(0.1, 6), F(0.1, 6), F(0.1, 6), 0)));
                    casi += 5;
                }
            }
        }
        Console.WriteLine("{0} answers written; small segments {1}, lanes skipped {2}, props and decals skipped {3}", casi, si, sc, sd);
        // time per call on the compiled code
        double tS = double.MaxValue, tN = double.MaxValue, tC = double.MaxValue; double ns1 = 1e9 / Stopwatch.Frequency / (200.0 * N);
        for (int rip = 0; rip < 6; rip++)
        {
            long t0 = Stopwatch.GetTimestamp();
            for (int k = 0; k < 200; k++) for (int i = 0; i < N; i++) { ushort id = ids[i]; int x = sb[id].m_infoIndex; piccola(ci, false, id, sb[id].m_bounds, reti[x], x); }
            long t1 = Stopwatch.GetTimestamp();
            for (int k = 0; k < 200; k++) for (int i = 0; i < N; i++) { ushort id = ids[i]; int x = sb[id].m_infoIndex; piccola(ci, true, (ushort)(id % 32768), sb[id].m_bounds, reti[x], x); }
            long t2 = Stopwatch.GetTimestamp(), tot = 0;
            for (int k = 0; k < 200; k++)
            {
                fr++; fF1.SetValue(null, fr); fF2.SetValue(null, fr);
                long t3 = Stopwatch.GetTimestamp();
                for (int i = 0; i < N; i++) corsia(ci, ids[i]);
                tot += Stopwatch.GetTimestamp() - t3;
            }
            tS = Math.Min(tS, (t1 - t0) * ns1); tN = Math.Min(tN, (t2 - t1) * ns1); tC = Math.Min(tC, tot * ns1);
        }
        Console.WriteLine("ns per call: segment {0:0}, node {1:0}, first lane {2:0}", tS, tN, tC);
        return 0;
    }
    static void Scrivi(BinaryWriter w, Bounds b) { Vector3 c = b.center, e = b.extents; w.Write(c.x); w.Write(c.y); w.Write(c.z); w.Write(e.x); w.Write(e.y); w.Write(e.z); }
}
