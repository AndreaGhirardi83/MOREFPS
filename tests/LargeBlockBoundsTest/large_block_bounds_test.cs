// Revision 31 check outside the game (Mono, with the game's Assembly-CSharp.dll and UnityEngine.dll next to the program):
// random life of the 45 x 45 squares (squares created, layers added, bounds rebuilt or emptied, as the game does) and, after every step,
// the remembered bounds of the large blocks (Occlusion.ConfiniMega) against a full walk of the lists (Occlusion.CalcolaMega).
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
        bool rotto = args.Length > 1 && args[1] == "break";
        Type t = Assembly.LoadFrom(args[0]).GetType("MoreFPS.Occlusion");
        BindingFlags bf = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        Bounds5 memoria = (Bounds5)Delegate.CreateDelegate(typeof(Bounds5), t.GetMethod("ConfiniMega", bf));
        Bounds5 piena = (Bounds5)Delegate.CreateDelegate(typeof(Bounds5), t.GetMethod("CalcolaMega", bf));
        Action<RenderGroup> segnala = (Action<RenderGroup>)Delegate.CreateDelegate(typeof(Action<RenderGroup>), t.GetMethod("PrefixAggiornaMesh", bf));
        Action<bool> azzera = (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), t.GetMethod("AzzeraMega", bf));
        System.Random r = new System.Random(31);
        long casi = 0, diversi = 0, pieni = 0;
        azzera(true);
        RenderGroup[] gr = new RenderGroup[45 * 45];
        for (int passo = 0; passo < 400000; passo++)
        {
            if (passo % 100000 == 99999 && passo < 300000) gr = new RenderGroup[45 * 45];   // new city, new array
            if (passo % 70000 == 69999) azzera(true);
            int x = r.Next(45), z = r.Next(45);
            if (r.Next(3) == 0) { x = r.Next(10); z = r.Next(10); }   // some blocks change often
            RenderGroup g = gr[z * 45 + x];
            if (g == null)
            {
                g = (RenderGroup)FormatterServices.GetUninitializedObject(typeof(RenderGroup));
                g.m_x = x; g.m_z = z; gr[z * 45 + x] = g;
            }
            int strato = r.Next(9) * 3, n = 0;
            RenderGroup.MeshLayer l = g.m_layers, coda = null;
            while (l != null && l.m_layer != strato) { coda = l; l = l.m_nextLayer; n++; }
            if (l == null)
            {
                l = new RenderGroup.MeshLayer { m_layer = strato };
                if (coda == null) g.m_layers = l; else coda.m_nextLayer = l;
            }
            if (!rotto) segnala(g);
            Bounds b = default(Bounds);
            if (r.Next(5) == 0) b.SetMinMax(new Vector3(1e6f, 1e6f, 1e6f), new Vector3(-1e6f, -1e6f, -1e6f));   // empty layer
            else b.SetMinMax(new Vector3(x * 384f - r.Next(200), r.Next(100), z * 384f - r.Next(200)), new Vector3(x * 384f + r.Next(600), 100 + r.Next(300), z * 384f + r.Next(600)));
            l.m_bounds = b;
            for (int k = 0; k < 6; k++)
            {
                int mx = k < 3 ? x / 5 : r.Next(9), mz = k < 3 ? z / 5 : r.Next(9), s = k == 0 ? strato : r.Next(34) - 1;
                Vector3 a0, a1, b0, b1;
                bool p = memoria(gr, mx, mz, s, out a0, out a1), q = piena(gr, mx, mz, s, out b0, out b1);
                casi++; if (q) pieni++;
                if (p != q || a0.x != b0.x || a0.y != b0.y || a0.z != b0.z || a1.x != b1.x || a1.y != b1.y || a1.z != b1.z) diversi++;
            }
        }
        Console.WriteLine("{0} comparisons ({1} with something inside), {2} different", casi, pieni, diversi);
        foreach (Bounds5 f in new Bounds5[] { piena, memoria })
        {
            double tot = 0;
            byte[] altro = new byte[300 << 20];
            long somma = 0;
            for (int giro = 0; giro < 11; giro++)
            {
                for (int i = 0; i < altro.Length; i += 64) somma += altro[i]++;
                long t0 = Stopwatch.GetTimestamp();
                Vector3 a, b;
                for (int m = 0; m < 162; m++) f(gr, m % 81 % 9, m % 81 / 9, m < 81 ? 3 : 9, out a, out b);
                if (giro > 0) tot += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            }
            Console.WriteLine("{0}: {1:0.0000} ms per frame (162 blocks, cold memory)", f == piena ? "full walk" : "remembered", tot / 10);
        }
        return diversi == 0 ? 0 : 1;
    }
}
