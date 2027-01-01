// Revision 31 check outside the game (Mono, with the game's Assembly-CSharp.dll and UnityEngine.dll next to the program):
// random life of the 45 x 45 squares (squares created, layers added, bounds rebuilt or emptied, as the game does) and, after every step,
// the remembered bounds of the large blocks (Occlusion.MegaBounds) against a full walk of the lists (Occlusion.ComputeMega).
// The mod's own compiled code is called. Argument "break": the rebuild is not signalled, differences MUST be found.
// Then the time of one frame, 162 large blocks, with and without memory.
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Serialization;
using UnityEngine;

static class LargeBlockBoundsTest
{
    delegate bool Bounds5(RenderGroup[] gr, int x, int z, int layer, out Vector3 mn, out Vector3 mx);

    static int Main(string[] args)
    {
        bool broken = args.Length > 1 && args[1] == "break";
        Type t = Assembly.LoadFrom(args[0]).GetType("MoreFPS.Occlusion");
        BindingFlags bf = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        Bounds5 memory = (Bounds5)Delegate.CreateDelegate(typeof(Bounds5), t.GetMethod("MegaBounds", bf));
        Bounds5 full = (Bounds5)Delegate.CreateDelegate(typeof(Bounds5), t.GetMethod("ComputeMega", bf));
        Action<RenderGroup> report = (Action<RenderGroup>)Delegate.CreateDelegate(typeof(Action<RenderGroup>), t.GetMethod("PrefixUpdateMesh", bf));
        Action<bool> reset = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), t.GetMethod("ClearMega", bf));
        System.Random r = new System.Random(31);
        long comparisons = 0, differentCount = 0, fullCount = 0;
        reset(true);
        RenderGroup[] gr = new RenderGroup[45 * 45];
        for (int step = 0; step < 400000; step++)
        {
            if (step % 100000 == 99999 && step < 300000) gr = new RenderGroup[45 * 45];   // new city, new array
            if (step % 70000 == 69999) reset(true);
            int x = r.Next(45), z = r.Next(45);
            if (r.Next(3) == 0) { x = r.Next(10); z = r.Next(10); }   // some blocks change often
            RenderGroup g = gr[z * 45 + x];
            if (g == null)
            {
                g = (RenderGroup)FormatterServices.GetUninitializedObject(typeof(RenderGroup));
                g.m_x = x; g.m_z = z; gr[z * 45 + x] = g;
            }
            int layerId = r.Next(9) * 3, n = 0;
            RenderGroup.MeshLayer l = g.m_layers, lastLayer = null;
            while (l != null && l.m_layer != layerId) { lastLayer = l; l = l.m_nextLayer; n++; }
            if (l == null)
            {
                l = new RenderGroup.MeshLayer { m_layer = layerId };
                if (lastLayer == null) g.m_layers = l; else lastLayer.m_nextLayer = l;
            }
            if (!broken) report(g);
            Bounds b = default(Bounds);
            if (r.Next(5) == 0) b.SetMinMax(new Vector3(1e6f, 1e6f, 1e6f), new Vector3(-1e6f, -1e6f, -1e6f));   // empty layer
            else b.SetMinMax(new Vector3(x * 384f - r.Next(200), r.Next(100), z * 384f - r.Next(200)), new Vector3(x * 384f + r.Next(600), 100 + r.Next(300), z * 384f + r.Next(600)));
            l.m_bounds = b;
            for (int k = 0; k < 6; k++)
            {
                int mx = k < 3 ? x / 5 : r.Next(9), mz = k < 3 ? z / 5 : r.Next(9), s = k == 0 ? layerId : r.Next(34) - 1;
                Vector3 a0, a1, b0, b1;
                bool p = memory(gr, mx, mz, s, out a0, out a1), q = full(gr, mx, mz, s, out b0, out b1);
                comparisons++; if (q) fullCount++;
                if (p != q || a0.x != b0.x || a0.y != b0.y || a0.z != b0.z || a1.x != b1.x || a1.y != b1.y || a1.z != b1.z) differentCount++;
            }
        }
        Console.WriteLine("{0} comparisons ({1} with something inside), {2} different", comparisons, fullCount, differentCount);
        foreach (Bounds5 f in new Bounds5[] { full, memory })
        {
            double total = 0;
            byte[] junkBuffer = new byte[300 << 20];
            long sum = 0;
            for (int round = 0; round < 11; round++)
            {
                for (int i = 0; i < junkBuffer.Length; i += 64) sum += junkBuffer[i]++;
                long t0 = Stopwatch.GetTimestamp();
                Vector3 a, b;
                for (int m = 0; m < 162; m++) f(gr, m % 81 % 9, m % 81 / 9, m < 81 ? 3 : 9, out a, out b);
                if (round > 0) total += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            }
            Console.WriteLine("{0}: {1:0.0000} ms per frame (162 blocks, cold memory)", f == full ? "full walk" : "remembered", total / 10);
        }
        return differentCount == 0 ? 0 : 1;
    }
}
