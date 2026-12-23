// Timing of the shadow base lookups done by the quick cylinder test for every object tested with its shadow, 28,000 calls
// (the market view, moving camera, every call a hit in the kept results, as for still objects):
//  BEFORE  = BaseSuolo of step 1: 12 Math.Floor / Math.Ceiling, float key of 6 values in a 4 MB table
//  AFTER a = BaseLarga hit (step 2): cell index, 4 array reads; what a hidden object costs now
//  AFTER b = BaseSuolo of step 2: integer grid indices (OmbraSuolo.Giu2 / Su2), packed key; objects the wide base does not hide
// "cold" = a 64 MB buffer is read between frames, so the tables are not in the CPU cache.
using System;
using System.Diagnostics;
using System.Threading;
using MoreFPS;

internal static class Program
{
    const int N = 28000, CS_N = 131072, TG = 270;
    static readonly float[] csK = new float[CS_N * 6];
    static readonly ulong[] csK1 = new ulong[CS_N];
    static readonly uint[] csK2 = new uint[CS_N];
    static readonly float[] csB = new float[CS_N];
    static readonly int[] csV = new int[CS_N];
    static readonly float[] larga = new float[TG * TG];
    static readonly int[] largaG = new int[TG * TG], largaEp = new int[TG * TG], abbassoT = new int[TG * TG];
    static int verSuolo = 1, epocaLarga = 1;
    static readonly byte[] sporco = new byte[64 << 20];
    static float[] ox = new float[N], oz = new float[N], oy = new float[N], orr = new float[N], oh = new float[N];

    static float Prima(float x0, float z0, float x1, float z1, float yb, float yt)
    {
        x0 = (float)Math.Floor(x0 * 0.5f) * 2f; z0 = (float)Math.Floor(z0 * 0.5f) * 2f; yb = (float)Math.Floor(yb * 0.5f) * 2f;
        x1 = (float)Math.Ceiling(x1 * 0.5f) * 2f; z1 = (float)Math.Ceiling(z1 * 0.5f) * 2f; yt = (float)Math.Ceiling(yt * 0.5f) * 2f;
        int h;
        unchecked
        {
            h = (int)Math.Floor(x0 * 2f) * 73856093 ^ (int)Math.Floor(z0 * 2f) * 19349663 ^ (int)Math.Floor(x1 * 2f) * 83492791
                ^ (int)Math.Floor(z1 * 2f) * 50331653 ^ (int)Math.Floor(yb * 2f) * 25165843 ^ (int)Math.Floor(yt * 2f) * 12582917;
            h = (h ^ (h >> 15)) & (CS_N - 1);
        }
        int o = h * 6;
        if (csV[h] == verSuolo && csK[o] == x0 && csK[o + 1] == z0 && csK[o + 2] == x1 && csK[o + 3] == z1 && csK[o + 4] == yb && csK[o + 5] == yt)
            return csB[h];
        csK[o] = x0; csK[o + 1] = z0; csK[o + 2] = x1; csK[o + 3] = z1; csK[o + 4] = yb; csK[o + 5] = yt;
        csB[h] = yb - 3f; csV[h] = verSuolo;
        return yb - 3f;
    }

    static float Dopo(float x0, float z0, float x1, float z1, float yb, float yt)
    {
        if (!(OmbraSuolo.InGriglia(x0) && OmbraSuolo.InGriglia(z0) && OmbraSuolo.InGriglia(x1) && OmbraSuolo.InGriglia(z1)
            && OmbraSuolo.InGriglia(yb) && OmbraSuolo.InGriglia(yt))) return float.NegativeInfinity;
        const int O = OmbraSuolo.GRIGLIA_OFF;
        int ix0 = OmbraSuolo.Giu2(x0), iz0 = OmbraSuolo.Giu2(z0), iyb = OmbraSuolo.Giu2(yb);
        int ix1 = OmbraSuolo.Su2(x1), iz1 = OmbraSuolo.Su2(z1), iyt = OmbraSuolo.Su2(yt);
        ulong k1; uint k2; int h;
        unchecked
        {
            k1 = (ulong)(ushort)(ix0 + O) | ((ulong)(ushort)(iz0 + O) << 16) | ((ulong)(ushort)(ix1 + O) << 32) | ((ulong)(ushort)(iz1 + O) << 48);
            k2 = (uint)(ushort)(iyb + O) | ((uint)(ushort)(iyt + O) << 16);
            ulong m = k1 * 0x9E3779B97F4A7C15UL ^ (ulong)k2 * 0xC2B2AE3D27D4EB4FUL;
            h = (int)(m >> 47) & (CS_N - 1);
        }
        if (csV[h] == verSuolo && csK1[h] == k1 && csK2[h] == k2) return csB[h];
        float b = iyb * 2f - 3f;
        csK1[h] = k1; csK2[h] = k2; csB[h] = b; csV[h] = verSuolo;
        return b;
    }

    static float Larga(float cx, float cz, float R)
    {
        if (!(R <= OmbraSuolo.LARGA_R)) return float.NegativeInfinity;
        float meta = TG * 64f * 0.5f;
        if (!(cx >= -meta && cx < meta && cz >= -meta && cz < meta)) return float.NegativeInfinity;
        int ci = Math.Min(TG - 1, (int)((cx + meta) / 64f)), cj = Math.Min(TG - 1, (int)((cz + meta) / 64f));
        int k = cj * TG + ci;
        if (largaEp[k] == epocaLarga && Thread.VolatileRead(ref abbassoT[k]) <= largaG[k]) return larga[k];
        larga[k] = -5f; largaG[k] = 0; largaEp[k] = epocaLarga;
        return -5f;
    }

    static long Sporca() { long s = 0; for (int i = 0; i < sporco.Length; i += 64) s += sporco[i]++; return s; }

    static int Main()
    {
        var r = new Random(1);
        for (int i = 0; i < N; i++)
        {
            ox[i] = (float)(r.NextDouble() * 3000 - 1500); oz[i] = (float)(r.NextDouble() * 3000 - 1500);
            oy[i] = (float)(r.NextDouble() * 60); orr[i] = (float)(r.NextDouble() * 12 + 0.5); oh[i] = (float)(r.NextDouble() * 20 + 1);
        }
        float acc = 0f; long junk = 0;
        string[] nomi = { "BEFORE  (step 1 BaseSuolo, Math.Floor/Ceiling)", "AFTER a (BaseLarga hit)", "AFTER b (step 2 BaseSuolo, integer key)" };
        for (int caso = 0; caso < 3; caso++)
        {
            double caldo = 0, freddo = 0; int giri = 0;
            for (int g = 0; g < 60; g++)
            {
                bool cold = (g & 1) == 0;
                if (cold) junk += Sporca();
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < N; i++)
                {
                    float R = orr[i], cx = ox[i], cz = oz[i];
                    if (caso == 0) acc += Prima(cx - R, cz - R, cx + R, cz + R, oy[i], oy[i] + oh[i]);
                    else if (caso == 1) acc += Larga(cx, cz, R);
                    else acc += Dopo(cx - R, cz - R, cx + R, cz + R, oy[i], oy[i] + oh[i]);
                }
                double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                if (g >= 10) { if (cold) freddo += ms; else caldo += ms; giri++; }
            }
            Console.WriteLine("{0,-48} per 28,000 calls: warm {1:0.000} ms, cold {2:0.000} ms", nomi[caso], caldo / (giri / 2), freddo / (giri / 2));
        }
        Console.WriteLine("runtime: {0} {1}, {2}-bit", Type.GetType("Mono.Runtime") != null ? "Mono" : ".NET CLR", Environment.Version, IntPtr.Size * 8);
        return (acc == 12345f && junk == 1) ? 1 : 0;
    }
}
