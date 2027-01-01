// Timing of the shadow base lookups done by the quick cylinder test for every object tested with its shadow, 28,000 calls
// (the market view, moving camera, every call a hit in the kept results, as for still objects):
//  BEFORE  = GroundBase of step 1: 12 Math.Floor / Math.Ceiling, float key of 6 values in a 4 MB table
//  AFTER a = WideBase hit (step 2): cell index, 4 array reads; what a hidden object costs now
//  AFTER b = GroundBase of step 2: integer grid indices (ShadowBase.Down2 / Up2), packed key; objects the wide base does not hide
// "cold" = a 64 MB buffer is read between frames, so the tables are not in the CPU cache.
using System;
using System.Diagnostics;
using System.Threading;
using MoreFPS;

internal static class Program
{
    const int N = 28000, BASE_CACHE_SIZE = 131072, TERRAIN_GRID = 270;
    static readonly float[] csK = new float[BASE_CACHE_SIZE * 6];
    static readonly ulong[] baseCacheKey1 = new ulong[BASE_CACHE_SIZE];
    static readonly uint[] baseCacheKey2 = new uint[BASE_CACHE_SIZE];
    static readonly float[] baseCacheValue = new float[BASE_CACHE_SIZE];
    static readonly int[] baseCacheVersion = new int[BASE_CACHE_SIZE];
    static readonly float[] wideBase = new float[TERRAIN_GRID * TERRAIN_GRID];
    static readonly int[] wideBaseStamp = new int[TERRAIN_GRID * TERRAIN_GRID], wideBaseEpoch = new int[TERRAIN_GRID * TERRAIN_GRID], loweredStamp = new int[TERRAIN_GRID * TERRAIN_GRID];
    static int groundVersion = 1, wideEpoch = 1;
    static readonly byte[] dirtyBuffer = new byte[64 << 20];
    static float[] ox = new float[N], oz = new float[N], oy = new float[N], orr = new float[N], oh = new float[N];

    static float Before(float x0, float z0, float x1, float z1, float yb, float yt)
    {
        x0 = (float)Math.Floor(x0 * 0.5f) * 2f; z0 = (float)Math.Floor(z0 * 0.5f) * 2f; yb = (float)Math.Floor(yb * 0.5f) * 2f;
        x1 = (float)Math.Ceiling(x1 * 0.5f) * 2f; z1 = (float)Math.Ceiling(z1 * 0.5f) * 2f; yt = (float)Math.Ceiling(yt * 0.5f) * 2f;
        int h;
        unchecked
        {
            h = (int)Math.Floor(x0 * 2f) * 73856093 ^ (int)Math.Floor(z0 * 2f) * 19349663 ^ (int)Math.Floor(x1 * 2f) * 83492791
                ^ (int)Math.Floor(z1 * 2f) * 50331653 ^ (int)Math.Floor(yb * 2f) * 25165843 ^ (int)Math.Floor(yt * 2f) * 12582917;
            h = (h ^ (h >> 15)) & (BASE_CACHE_SIZE - 1);
        }
        int o = h * 6;
        if (baseCacheVersion[h] == groundVersion && csK[o] == x0 && csK[o + 1] == z0 && csK[o + 2] == x1 && csK[o + 3] == z1 && csK[o + 4] == yb && csK[o + 5] == yt)
            return baseCacheValue[h];
        csK[o] = x0; csK[o + 1] = z0; csK[o + 2] = x1; csK[o + 3] = z1; csK[o + 4] = yb; csK[o + 5] = yt;
        baseCacheValue[h] = yb - 3f; baseCacheVersion[h] = groundVersion;
        return yb - 3f;
    }

    static float After(float x0, float z0, float x1, float z1, float yb, float yt)
    {
        if (!(ShadowBase.IsInGrid(x0) && ShadowBase.IsInGrid(z0) && ShadowBase.IsInGrid(x1) && ShadowBase.IsInGrid(z1)
            && ShadowBase.IsInGrid(yb) && ShadowBase.IsInGrid(yt))) return float.NegativeInfinity;
        const int O = ShadowBase.GRID_OFF;
        int ix0 = ShadowBase.Down2(x0), iz0 = ShadowBase.Down2(z0), iyb = ShadowBase.Down2(yb);
        int ix1 = ShadowBase.Up2(x1), iz1 = ShadowBase.Up2(z1), iyt = ShadowBase.Up2(yt);
        ulong k1; uint k2; int h;
        unchecked
        {
            k1 = (ulong)(ushort)(ix0 + O) | ((ulong)(ushort)(iz0 + O) << 16) | ((ulong)(ushort)(ix1 + O) << 32) | ((ulong)(ushort)(iz1 + O) << 48);
            k2 = (uint)(ushort)(iyb + O) | ((uint)(ushort)(iyt + O) << 16);
            ulong m = k1 * 0x9E3779B97F4A7C15UL ^ (ulong)k2 * 0xC2B2AE3D27D4EB4FUL;
            h = (int)(m >> 47) & (BASE_CACHE_SIZE - 1);
        }
        if (baseCacheVersion[h] == groundVersion && baseCacheKey1[h] == k1 && baseCacheKey2[h] == k2) return baseCacheValue[h];
        float b = iyb * 2f - 3f;
        baseCacheKey1[h] = k1; baseCacheKey2[h] = k2; baseCacheValue[h] = b; baseCacheVersion[h] = groundVersion;
        return b;
    }

    static float Wide(float cx, float cz, float R)
    {
        if (!(R <= ShadowBase.WIDE_R)) return float.NegativeInfinity;
        float half = TERRAIN_GRID * 64f * 0.5f;
        if (!(cx >= -half && cx < half && cz >= -half && cz < half)) return float.NegativeInfinity;
        int ci = Math.Min(TERRAIN_GRID - 1, (int)((cx + half) / 64f)), cj = Math.Min(TERRAIN_GRID - 1, (int)((cz + half) / 64f));
        int k = cj * TERRAIN_GRID + ci;
        if (wideBaseEpoch[k] == wideEpoch && Thread.VolatileRead(ref loweredStamp[k]) <= wideBaseStamp[k]) return wideBase[k];
        wideBase[k] = -5f; wideBaseStamp[k] = 0; wideBaseEpoch[k] = wideEpoch;
        return -5f;
    }

    static long Dirty() { long s = 0; for (int i = 0; i < dirtyBuffer.Length; i += 64) s += dirtyBuffer[i]++; return s; }

    static int Main()
    {
        var r = new Random(1);
        for (int i = 0; i < N; i++)
        {
            ox[i] = (float)(r.NextDouble() * 3000 - 1500); oz[i] = (float)(r.NextDouble() * 3000 - 1500);
            oy[i] = (float)(r.NextDouble() * 60); orr[i] = (float)(r.NextDouble() * 12 + 0.5); oh[i] = (float)(r.NextDouble() * 20 + 1);
        }
        float acc = 0f; long junk = 0;
        string[] names = { "BEFORE  (step 1 GroundBase, Math.Floor/Ceiling)", "AFTER a (WideBase hit)", "AFTER b (step 2 GroundBase, integer key)" };
        for (int scenario = 0; scenario < 3; scenario++)
        {
            double warmMs = 0, coldMs = 0; int rounds = 0;
            for (int g = 0; g < 60; g++)
            {
                bool cold = (g & 1) == 0;
                if (cold) junk += Dirty();
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < N; i++)
                {
                    float R = orr[i], cx = ox[i], cz = oz[i];
                    if (scenario == 0) acc += Before(cx - R, cz - R, cx + R, cz + R, oy[i], oy[i] + oh[i]);
                    else if (scenario == 1) acc += Wide(cx, cz, R);
                    else acc += After(cx - R, cz - R, cx + R, cz + R, oy[i], oy[i] + oh[i]);
                }
                double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                if (g >= 10) { if (cold) coldMs += ms; else warmMs += ms; rounds++; }
            }
            Console.WriteLine("{0,-48} per 28,000 calls: warm {1:0.000} ms, cold {2:0.000} ms", names[scenario], warmMs / (rounds / 2), coldMs / (rounds / 2));
        }
        Console.WriteLine("runtime: {0} {1}, {2}-bit", Type.GetType("Mono.Runtime") != null ? "Mono" : ".NET CLR", Environment.Version, IntPtr.Size * 8);
        return (acc == 12345f && junk == 1) ? 1 : 0;
    }
}
