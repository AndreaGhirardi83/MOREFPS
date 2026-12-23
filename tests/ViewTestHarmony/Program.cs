// Revision 30 check outside the game: Assembly-CSharp of the game, the real Harmony (CitiesHarmony.Harmony, workshop
// 2040656402) and the compiled MoreFPS.dll. Random cameras (perspective view pyramids at random places, sizes and angles,
// random shadow offsets, also zero and negative) and random objects (spheres and boxes: inside, outside, and many exactly
// on or one rounding step from a plane or a box side, plus huge, zero, negative and not-a-number values). The game's
// answers of the game method are compared with those of the replacement Harmony builds with the mod's transpiler
// (Inquadratura.Transpiler) after Inquadratura.Prepara: every answer must be identical.
using System;
using System.Reflection;
using HarmonyLib;
using MoreFPS;
using UnityEngine;

internal static class Program
{
    static System.Random rnd;
    static float R(float a, float b) { return a + (float)rnd.NextDouble() * (b - a); }

    static RenderManager.CameraInfo Camera(int seed)
    {
        rnd = new System.Random(seed);
        var c = new RenderManager.CameraInfo();
        Vector3 pos = new Vector3(R(-9000f, 9000f), R(0f, 3000f), R(-9000f, 9000f));
        float yaw = R(0f, 360f), pitch = R(-89f, 89f);
        // camera axes from yaw and pitch, computed here (Quaternion.Euler is a call into the Unity engine, not available outside the game)
        float cy = (float)Math.Cos(yaw * Math.PI / 180), sy0 = (float)Math.Sin(yaw * Math.PI / 180), cp = (float)Math.Cos(pitch * Math.PI / 180), sp = (float)Math.Sin(pitch * Math.PI / 180);
        float fov = R(20f, 90f), aspect = R(1f, 2.4f), near = R(0.5f, 5f), far = rnd.Next(4) == 0 ? R(100f, 1000f) : R(2000f, 30000f);
        float ty = Mathf.Tan(fov * 0.5f * Mathf.Deg2Rad), tx = ty * aspect;
        Vector3 f = new Vector3(sy0 * cp, -sp, cy * cp), r = new Vector3(cy, 0f, -sy0), u = new Vector3(sy0 * sp, cp, cy * sp);
        // planes with normals pointing inside (GetDistanceToPoint > 0 inside), as GeometryUtility gives them
        c.m_planeA = new Plane((r + f * tx).normalized, pos);        // left
        c.m_planeB = new Plane((-r + f * tx).normalized, pos);       // right
        c.m_planeC = new Plane((u + f * ty).normalized, pos);        // bottom
        c.m_planeD = new Plane((-u + f * ty).normalized, pos);       // top
        c.m_planeE = new Plane(f, pos + f * near);                   // near
        c.m_planeF = new Plane(-f, pos + f * far);                   // far
        Bounds b = new Bounds(pos + f * near, Vector3.zero);
        for (int i = 0; i < 4; i++)
        {
            float sx = (i & 1) != 0 ? 1f : -1f, sy = (i & 2) != 0 ? 1f : -1f;
            b.Encapsulate(pos + (f + r * (sx * tx) + u * (sy * ty)) * near);
            b.Encapsulate(pos + (f + r * (sx * tx) + u * (sy * ty)) * far);
        }
        c.m_bounds = b;
        int k = rnd.Next(4);
        c.m_shadowOffset = k == 0 ? Vector3.zero : new Vector3(R(-400f, 400f), R(-300f, 0f), R(-400f, 400f)) * (k == 1 ? 0.01f : 1f);
        return c;
    }

    static float Strano(float v)
    {
        switch (rnd.Next(40))
        {
            case 0: return float.NaN;
            case 1: return float.PositiveInfinity;
            case 2: return float.NegativeInfinity;
            case 3: return 0f;
            case 4: return -v;
            case 5: return v * 1e6f;
            default: return v;
        }
    }

    static float Su(float v, int passi) { int b = BitConverter.ToInt32(BitConverter.GetBytes(v), 0); return BitConverter.ToSingle(BitConverter.GetBytes(b + passi), 0); }

    // a point on or next to a plane or a side of the camera box
    static Vector3 Punto(RenderManager.CameraInfo c, float raggio)
    {
        int tipo = rnd.Next(10);
        Vector3 p = c.m_bounds.center + new Vector3(R(-1f, 1f) * c.m_bounds.extents.x, R(-1f, 1f) * c.m_bounds.extents.y, R(-1f, 1f) * c.m_bounds.extents.z) * 1.3f;
        if (tipo < 4)
        {
            Plane[] pl = { c.m_planeA, c.m_planeB, c.m_planeC, c.m_planeD, c.m_planeE, c.m_planeF };
            Plane g = pl[rnd.Next(6)];
            float d = g.GetDistanceToPoint(p);
            // move onto the plane, then by the radius term (sphere touching it) and a few rounding steps
            float k = Mathf.Abs(g.normal.x) + Mathf.Abs(g.normal.y) + Mathf.Abs(g.normal.z);
            p -= g.normal * (d + k * raggio * (rnd.Next(2) == 0 ? 1f : 0f));
        }
        else if (tipo < 7)
        {
            Vector3 mn = c.m_bounds.min, mx = c.m_bounds.max;
            int ax = rnd.Next(3);
            float lato = rnd.Next(2) == 0 ? mn[ax] - raggio : mx[ax] + raggio;
            p[ax] = Su(lato, rnd.Next(-3, 4)) - (rnd.Next(2) == 0 ? c.m_shadowOffset[ax] : 0f);
        }
        if (rnd.Next(3) == 0) { p.x = Su(p.x, rnd.Next(-2, 3)); p.y = Su(p.y, rnd.Next(-2, 3)); p.z = Su(p.z, rnd.Next(-2, 3)); }
        return new Vector3(Strano(p.x), Strano(p.y), Strano(p.z));
    }

    static float Raggio()
    {
        int t = rnd.Next(6);
        float r = t == 0 ? R(0f, 1f) : t == 1 ? R(1f, 30f) : t == 2 ? R(30f, 400f) : t == 3 ? R(400f, 5000f) : t == 4 ? 0f : R(0f, 100f);
        return Strano(r);
    }

    const int CAMERE = 400, PER = 10000;

    delegate bool FSfera(RenderManager.CameraInfo c, Vector3 p, float r);
    delegate bool FScatola(RenderManager.CameraInfo c, Bounds b);
    static FSfera nuovaSfera;
    static FScatola nuovaScatola;

    // Harmony's own code generation with the mod's transpiler on the game method: a reverse patch (the game method's IL,
    // passed through Inquadratura.Transpiler by Harmony, compiled into the stand-in below). Harmony.Patch itself cannot
    // be used outside Unity's Mono: redirecting any Assembly-CSharp method crashes this process (also with an empty
    // transpiler), while Harmony works on this program's own methods.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static bool CopiaSfera(RenderManager.CameraInfo self, Vector3 p, float r)
    {
        System.Collections.Generic.IEnumerable<CodeInstruction> Transpiler(System.Collections.Generic.IEnumerable<CodeInstruction> i, System.Reflection.Emit.ILGenerator g, MethodBase o) { return Inquadratura.Transpiler(i, g, o); }
        Transpiler(null, null, null);
        throw new InvalidOperationException("stand-in");
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static bool CopiaScatola(RenderManager.CameraInfo self, Bounds b)
    {
        System.Collections.Generic.IEnumerable<CodeInstruction> Transpiler(System.Collections.Generic.IEnumerable<CodeInstruction> i, System.Reflection.Emit.ILGenerator g, MethodBase o) { return Inquadratura.Transpiler(i, g, o); }
        Transpiler(null, null, null);
        throw new InvalidOperationException("stand-in");
    }

    static void Copia(Harmony h, MethodInfo originale, string standin)
    {
        h.CreateReversePatcher(originale, new HarmonyMethod(typeof(Program).GetMethod(standin, BindingFlags.NonPublic | BindingFlags.Static))).Patch();
    }

    static int Main(string[] args)
    {
        Type ci = typeof(RenderManager.CameraInfo);
        MethodInfo ib = ci.GetMethod("Intersect", new Type[] { typeof(Bounds) });
        MethodInfo isf = ci.GetMethod("Intersect", new Type[] { typeof(Vector3), typeof(float) });
        Console.WriteLine("Harmony " + typeof(Harmony).Assembly.GetName().Version + ", game Assembly-CSharp, MoreFPS.dll; runtime CLR " + Environment.Version);
        var h = new Harmony("andrea.test.inquadratura");
        if (args.Length > 0) Harmony.DEBUG = true;
        Copia(h, isf, "CopiaSfera"); Copia(h, ib, "CopiaScatola");
        Console.WriteLine("2 reverse patches with the transpiler built by Harmony, no exception");
        nuovaSfera = CopiaSfera; nuovaScatola = CopiaScatola;
        int n = CAMERE * PER * 2;
        bool[] atteso = new bool[n], ottenuto = new bool[n];
        int[] veloci = new int[1];
        Esegui(atteso, false, null);
        Esegui(ottenuto, true, veloci);
        long diversi = 0;
        for (int i = 0; i < n; i++) if (atteso[i] != ottenuto[i]) diversi++;
        Console.WriteLine("{0} calls compared ({1} cameras x {2} spheres + {2} boxes): {3} different; answered by the quick test {4} ({5:0.0}%), by the game's code the rest",
            n, CAMERE, PER, diversi, veloci[0], 100.0 * veloci[0] / n);
        // another CameraInfo object than the prepared one: the original code
        var altra = Camera(1); var pronta = Camera(2);
        Inquadratura.Prepara(pronta);
        rnd = new System.Random(9);
        long altriDiversi = 0;
        for (int i = 0; i < 100000; i++) { float r = Raggio(); Vector3 p = Punto(altra, r); if (nuovaSfera(altra, p, r) != altra.Intersect(p, r)) altriDiversi++; }
        Console.WriteLine("camera object not the prepared one: 100000 calls, {0} different", altriDiversi);
        // option off: never prepared
        MoreFPS.Settings.InquadraturaVeloce = false; Inquadratura.Prepara(pronta);
        Console.WriteLine("option off: prepared = {0}", Inquadratura.Pronta != null);
        MoreFPS.Settings.InquadraturaVeloce = true;
        return diversi == 0 && altriDiversi == 0 ? 0 : 1;
    }

    static void Esegui(bool[] esito, bool patch, int[] veloci)
    {
        int k = 0;
        for (int cam = 0; cam < CAMERE; cam++)
        {
            var c = Camera(1000 + cam);
            if (patch)
            {
                Inquadratura.Prepara(c);
                if (Inquadratura.Pronta == null) Console.WriteLine("camera {0}: not prepared (original code)", cam);
            }
            rnd = new System.Random(5000 + cam);
            for (int i = 0; i < PER; i++)
            {
                float r = Raggio();
                Vector3 p = Punto(c, r);
                bool v = patch ? nuovaSfera(c, p, r) : c.Intersect(p, r);
                esito[k++] = v;
                if (patch && Inquadratura.Pronta != null && Inquadratura.Sfera(ref p, r) >= 0) veloci[0]++;
                Vector3 e = new Vector3(Raggio(), Raggio(), Raggio());
                if (rnd.Next(5) == 0) e = new Vector3(Mathf.Abs(e.x), Mathf.Abs(e.y), Mathf.Abs(e.z));
                Vector3 q = Punto(c, e.x);
                Bounds b = new Bounds(q, e * 2f);
                if (rnd.Next(4) == 0) { b.center = q; b.extents = e; }
                esito[k++] = patch ? nuovaScatola(c, b) : c.Intersect(b);
                if (patch && Inquadratura.Pronta != null && Inquadratura.Scatola(ref b) >= 0) veloci[0]++;
            }
        }
    }
}
