// Stand-alone test of ShadowBase.Base (revision 29c), compiled with the very same source file as the mod.
// Random terrains (embankments, vertical walls, steep slopes up to 80 degrees, double steps, sunken roads, a ditch in
// front of a wall, gentle hills) on a 4 m height grid with bilinear interpolation, as the game's detail heights. The
// lower bound given to the march is the exact minimum of each 16/64/256 m cell (the game adds 1 m of margin: here none,
// a stricter test). Random boxes (on the ground, sunk, raised), sun elevation 5-85 degrees. The march is computed for a
// reference light with a tolerance (0 to 5 times the game's one); the rays use a real light anywhere within it, its edge
// included. From the corners of every box and from random points inside it rays are traced in 0.1 m steps until they
// meet the terrain (the crossing refined by bisection); the landing height must be >= the base given by the march,
// unless the march answered "unknown / too long" or the shadow is longer than SHADOW_MAX (then the game draws the
// object). The old rule (base = bottom of the box) is checked on the same rays, to show where it fails.
// [step 2] The wide base of the quick cylinder test (ShadowBase.WIDE_R / WIDE_CELLS: lowest 64 m cell minimum within 5
// cells of the centre's cell, for objects of radius <= 64 m, real light, only when the shadow down to it is < SHADOW_MAX)
// is checked on the same rays: landing >= min(yb, wide base) and horizontal shadow length <= lo. Optional third argument:
// the number of cells (a mutation check: fewer cells must fail). Then the 2 m grid rounding (Down2 / Up2) is checked to be
// exact and outward on random and edge values.
using System;
using MoreFPS;

internal struct TestTerrain : IGround
{
    public const float STEP = 4f, HALF_MAP = 1024f;
    public const int N = 513;   // nodes per side: 2048 m
    public float[] H;
    public float[][] Min;       // per level: cell minimum

    public float HeightAt(float x, float z)
    {
        float fx = (x + HALF_MAP) / STEP, fz = (z + HALF_MAP) / STEP;
        int i = (int)Math.Floor(fx), j = (int)Math.Floor(fz);
        if (i < 0 || j < 0 || i >= N - 1 || j >= N - 1) return float.NaN;
        float tx = fx - i, tz = fz - j;
        float a = H[j * N + i], b = H[j * N + i + 1], c = H[(j + 1) * N + i], d = H[(j + 1) * N + i + 1];
        return (a * (1 - tx) + b * tx) * (1 - tz) + (c * (1 - tx) + d * tx) * tz;
    }

    public void PrepareMinimums()
    {
        Min = new float[3][];
        for (int levelBuf = 0; levelBuf < 3; levelBuf++)
        {
            float side = ShadowBase.LevelSide(levelBuf);
            int n = (int)(2 * HALF_MAP / side);
            int k = (int)(side / STEP);
            float[] m = new float[n * n];
            for (int cj = 0; cj < n; cj++)
                for (int ci = 0; ci < n; ci++)
                {
                    float mn = float.PositiveInfinity;
                    for (int j = cj * k; j <= cj * k + k; j++)
                        for (int i = ci * k; i <= ci * k + k; i++)
                            if (H[j * N + i] < mn) mn = H[j * N + i];
                    m[cj * n + ci] = mn;
                }
            Min[levelBuf] = m;
        }
    }

    public float MinRect(int levelBuf, float x0, float z0, float x1, float z1)
    {
        float side = ShadowBase.LevelSide(levelBuf);
        int n = (int)(2 * HALF_MAP / side);
        float fi0 = (x0 + HALF_MAP) / side, fi1 = (x1 + HALF_MAP) / side, fj0 = (z0 + HALF_MAP) / side, fj1 = (z1 + HALF_MAP) / side;
        if (!(fi0 >= 0f) || !(fj0 >= 0f) || !(fi1 < n) || !(fj1 < n)) return float.NegativeInfinity;
        float mn = float.PositiveInfinity;
        for (int j = (int)fj0; j <= (int)fj1; j++)
            for (int i = (int)fi0; i <= (int)fi1; i++)
                if (Min[levelBuf][j * n + i] < mn) mn = Min[levelBuf][j * n + i];
        return mn;
    }
}

internal static class Program
{
    static Random rnd;

    static float R(float a, float b) { return a + (float)rnd.NextDouble() * (b - a); }
    static float BitInc(float v) { return BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(v) + (v >= 0f ? 1 : -1)); }
    static float BitDec(float v) { return v == 0f ? -float.Epsilon : BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(v) + (v > 0f ? -1 : 1)); }

    // smooth step of height h (positive = going down) at distance d along the direction, width w (w = 0: vertical wall)
    static float Step(float d, float h, float w)
    {
        if (w <= 0f) return d > 0f ? -h : 0f;
        if (d <= 0f) return 0f;
        if (d >= w) return -h;
        return -h * d / w;
    }

    static string[] KINDS = { "embankment", "vertical wall", "steep slope", "double step", "sunken road", "ditch + wall", "hills" };

    // builds the terrain of type t; returns a point near the feature (where boxes are placed)
    static void Build(ref TestTerrain T, int t, out float px, out float pz, out float dirx, out float dirz)
    {
        float ang = R(0f, 6.2831853f);
        dirx = (float)Math.Cos(ang); dirz = (float)Math.Sin(ang);
        px = R(-200f, 200f); pz = R(-200f, 200f);
        float amp = R(0f, 3f), f1 = R(0.005f, 0.03f), f2 = R(0.005f, 0.03f), ph = R(0f, 6f);
        float slope = (float)Math.Tan(R(0f, 80f) * Math.PI / 180.0);   // slope of the steep sides, up to 80 degrees
        float h1 = R(2f, 40f), h2 = R(2f, 30f), w1 = R(0f, 30f), gap = R(4f, 60f);
        for (int j = 0; j < TestTerrain.N; j++)
            for (int i = 0; i < TestTerrain.N; i++)
            {
                float x = -TestTerrain.HALF_MAP + i * TestTerrain.STEP, z = -TestTerrain.HALF_MAP + j * TestTerrain.STEP;
                float d = (x - px) * dirx + (z - pz) * dirz;     // across the feature
                float y = amp * (float)(Math.Sin(x * f1 + ph) * Math.Cos(z * f2));
                switch (t)
                {
                    case 0: y += Step(d, h1, h1 / slope); break;                                   // embankment
                    case 1: y += Step(d, h1, 0f); break;                                          // vertical wall
                    case 2: { float dd = Math.Max(-60f, Math.Min(60f, d)); y -= dd * slope; break; }  // steep slope, 120 m band
                    case 3: y += Step(d, h1, h1 / slope) + Step(d - gap - h1 / slope, h2, w1); break;   // double step
                    case 4: { float half = R(3f, 3f) + w1 * 0.3f + 3f; float ad = Math.Abs(d); y += ad < half ? -h2 : (ad < half + h2 / slope ? -h2 + (ad - half) * slope : 0f); break; }   // sunken road
                    case 5: y += (d > 0f && d < gap ? -h2 : 0f) + (d >= gap ? h1 : 0f); break;      // ditch, then wall
                    default: y += 15f * (float)(Math.Sin(x * 0.02 + ph) * Math.Sin(z * 0.017)); break;   // hills
                }
                T.H[j * TestTerrain.N + i] = y;
            }
        T.PrepareMinimums();
    }

    static int Main(string[] args)
    {
        int nBox = args.Length > 0 ? int.Parse(args[0]) : 20000;
        int seed = args.Length > 1 ? int.Parse(args[1]) : 2912;
        int cells = args.Length > 2 ? int.Parse(args[2]) : ShadowBase.WIDE_CELLS;
        long wideBox = 0, wideRays = 0, wideErrors = 0, wideLong = 0;
        float wideWorst = 0f;
        rnd = new Random(seed);
        TestTerrain T = new TestTerrain { H = new float[TestTerrain.N * TestTerrain.N] };
        int nt = KINDS.Length;
        long[] boxes = new long[nt], unknownCount = new long[nt], longOnes = new long[nt], rays = new long[nt], errorCount = new long[nt];
        long[] oldRays = new long[nt], oldErrors = new long[nt], oldBoxes = new long[nt];
        double[] drop = new double[nt];
        float worstCase = 0f;
        int perTerrain = 200;
        for (int b = 0; b < nBox; b++)
        {
            int t = (b / perTerrain) % nt;
            float px, pz, dx, dz;
            if (b % perTerrain == 0) Build(ref T, t, out px, out pz, out dx, out dz);
            // the feature point is not kept between boxes: place the boxes in a wide area around the middle
            float cx = R(-300f, 300f), cz = R(-300f, 300f);
            int shapeKind = rnd.Next(10);
            float hw = shapeKind < 6 ? R(0.3f, 8f) : (shapeKind < 9 ? R(8f, 32f) : R(32f, 150f));
            float hd = shapeKind < 6 ? R(0.3f, 8f) : (shapeKind < 9 ? R(8f, 32f) : R(32f, 150f));
            float height = R(1f, 60f);
            float ground = T.HeightAt(cx, cz);
            int pos = rnd.Next(10);
            float yb = pos < 6 ? ground - R(0f, 1f) : (pos < 8 ? ground - R(1f, 10f) : ground + R(0.5f, 25f));   // on the ground, sunk, raised
            float yt = yb + height;
            float el = R(5f, 85f) * (float)Math.PI / 180f, az = R(0f, 6.2831853f);
            float lr = 1f / (float)Math.Tan(el);
            float oxr = (float)Math.Cos(az) * lr, ozr = (float)Math.Sin(az) * lr;
            // the march is computed for the reference light with a tolerance (up to 5 times the game's one, and 0 for a
            // quarter of the boxes); the rays use a real light anywhere within it, its edge included
            float rho = rnd.Next(4) == 0 ? 0f : ShadowBase.Tolerance(oxr, ozr) * R(0f, 5f);
            float ra = R(0f, 6.2831853f), rr = rnd.Next(3) == 0 ? rho : rho * (float)Math.Sqrt(rnd.NextDouble());
            float ox = oxr + (float)Math.Cos(ra) * rr, oz = ozr + (float)Math.Sin(ra) * rr;
            float length = (float)Math.Sqrt(ox * ox + oz * oz);
            float x0 = cx - hw, x1 = cx + hw, z0 = cz - hd, z1 = cz + hd;
            boxes[t]++;
            float B = ShadowBase.Base(ref T, oxr, ozr, rho, x0, z0, x1, z1, yb, yt);
            bool isUnknown = !(B > float.NegativeInfinity);
            bool isLong = !isUnknown && (yt - B) * length > ShadowBase.SHADOW_MAX;
            if (isUnknown) unknownCount[t]++;
            else if (isLong) longOnes[t]++;
            else drop[t] += yb - B;
            bool oldLong = (yt - yb) * length > ShadowBase.SHADOW_MAX;
            bool oldWrong = false;
            // [step 2] wide base
            float rCil = (float)Math.Sqrt(hw * hw + hd * hd);
            float bw = float.NegativeInfinity;
            if (rCil <= ShadowBase.WIDE_R)
            {
                int nc = (int)(2 * TestTerrain.HALF_MAP / 64f);
                int ci = (int)((cx + TestTerrain.HALF_MAP) / 64f), cj = (int)((cz + TestTerrain.HALF_MAP) / 64f);
                float mn = float.PositiveInfinity;
                for (int j = Math.Max(0, cj - cells); j <= Math.Min(nc - 1, cj + cells); j++)
                    for (int i = Math.Max(0, ci - cells); i <= Math.Min(nc - 1, ci + cells); i++)
                        mn = Math.Min(mn, T.Min[1][j * nc + i]);
                float y0w = Math.Min(yb, mn);
                if ((yt - y0w) * length < ShadowBase.SHADOW_MAX - 0.01f) bw = y0w;
            }
            if (bw > float.NegativeInfinity) wideBox++;
            // rays: 8 corners + 32 random points inside the box
            for (int r = 0; r < 40; r++)
            {
                float sx, sy, sz;
                if (r < 8) { sx = (r & 1) != 0 ? x1 : x0; sy = (r & 4) != 0 ? yt : yb; sz = (r & 2) != 0 ? z1 : z0; }
                else { sx = R(x0, x1); sy = R(yb, yt); sz = R(z0, z1); }
                // trace: horizontal step 0.1 m
                float ux = ox / length, uz = oz / length;
                float landingHeight = float.NaN;
                for (float s = 0f; s < 700f; s += 0.1f)
                {
                    float y = sy - s / length;
                    float q = T.HeightAt(sx + ux * s, sz + uz * s);
                    if (float.IsNaN(q)) break;   // left the test map
                    if (y <= q)
                    {
                        // first crossing inside the last step: bisection (y - terrain changes sign between lo and hi)
                        float lo = s > 0f ? s - 0.1f : 0f, hi = s;
                        if (s > 0f)
                            for (int it = 0; it < 30; it++)
                            {
                                float mid = 0.5f * (lo + hi);
                                float qm = T.HeightAt(sx + ux * mid, sz + uz * mid);
                                if (sy - mid / length <= qm) hi = mid; else lo = mid;
                            }
                        landingHeight = sy - hi / length;
                        break;
                    }
                }
                float shadowRun = float.IsNaN(landingHeight) ? float.PositiveInfinity : (sy - landingHeight) * length;   // horizontal shadow length
                if (float.IsNaN(landingHeight)) landingHeight = float.NegativeInfinity;   // never landed: must be "unknown / too long"
                if (!isUnknown && !isLong)
                {
                    rays[t]++;
                    if (landingHeight < B - 1e-3f) { errorCount[t]++; worstCase = Math.Max(worstCase, B - landingHeight); }
                }
                if (bw > float.NegativeInfinity)
                {
                    wideRays++;
                    if (landingHeight < bw - 1e-3f) { wideErrors++; wideWorst = Math.Max(wideWorst, bw - landingHeight); }
                    if (shadowRun > (yt - bw) * length + 1e-2f) wideLong++;
                }
                if (!oldLong)
                {
                    oldRays[t]++;
                    if (landingHeight < yb - 1e-3f) { oldErrors[t]++; oldWrong = true; }
                }
            }
            if (oldWrong) oldBoxes[t]++;
        }
        Console.WriteLine("ShadowBase.Base test: {0} boxes, seed {1}, {2} boxes per terrain", nBox, seed, perTerrain);
        Console.WriteLine("{0,-14} {1,7} {2,8} {3,8} {4,9} {5,7} {6,10} | {7,9} {8,9} {9,10}", "terrain", "boxes", "unknown", ">250m", "rays", "errors", "avg drop", "old rays", "old err", "old boxes");
        long totalErrors = 0, totalRays = 0, totalOldErrors = 0;
        for (int t = 0; t < nt; t++)
        {
            long ok = boxes[t] - unknownCount[t] - longOnes[t];
            Console.WriteLine("{0,-14} {1,7} {2,8} {3,8} {4,9} {5,7} {6,9:0.0}m | {7,9} {8,9} {9,10}", KINDS[t], boxes[t], unknownCount[t], longOnes[t], rays[t], errorCount[t], ok > 0 ? drop[t] / ok : 0.0, oldRays[t], oldErrors[t], oldBoxes[t]);
            totalErrors += errorCount[t]; totalRays += rays[t]; totalOldErrors += oldErrors[t];
        }
        Console.WriteLine("NEW RULE: {0} rays checked, {1} landed below the base (worst {2:0.000} m)", totalRays, totalErrors, worstCase);
        Console.WriteLine("OLD RULE (base = bottom of the box): {0} rays landed below it", totalOldErrors);
        Console.WriteLine("WIDE BASE ({0} cells): {1} boxes usable, {2} rays checked, {3} landed below it (worst {4:0.000} m), {5} shadows longer than lo",
            cells, wideBox, wideRays, wideErrors, wideWorst, wideLong);
        // 2 m grid rounding: exact floor / ceiling of v / 2, so always outward
        long gridTests = 0, gridErrors = 0;
        var gr = new Random(seed + 1);
        for (int n = 0; n < 4000000; n++)
        {
            float v;
            int kind = n % 4;
            if (kind == 0) v = (float)(gr.NextDouble() * 60000.0 - 30000.0);
            else if (kind == 1) v = (float)(gr.Next(-15000, 15001) * 2);                     // exact grid values
            else if (kind == 2) { float e = (float)(gr.Next(-15000, 15001) * 2); v = gr.Next(2) == 0 ? BitDec(e) : BitInc(e); }   // one ulp around them
            else v = (float)(gr.NextDouble() * 20.0 - 10.0) * (float)Math.Pow(10, -gr.Next(0, 6));   // near zero
            if (!ShadowBase.IsInGrid(v)) continue;
            gridTests++;
            int a = ShadowBase.Down2(v), b = ShadowBase.Up2(v);
            double fa = Math.Floor(v * 0.5), fb = Math.Ceiling(v * 0.5);
            if (a != fa || b != fb || a * 2f > v || b * 2f < v) gridErrors++;
        }
        foreach (float v in new[] { -30000f, 30000f, 0f, -0f, 1e-30f, -1e-30f, 29999.998f, -29999.998f, 1.9999999f, -1.9999999f, 2f, -2f })
        {
            gridTests++;
            int a = ShadowBase.Down2(v), b = ShadowBase.Up2(v);
            if (a != Math.Floor(v * 0.5) || b != Math.Ceiling(v * 0.5)) gridErrors++;
        }
        bool outsideAccepted = ShadowBase.IsInGrid(float.NaN) || ShadowBase.IsInGrid(30001f) || ShadowBase.IsInGrid(float.NegativeInfinity);
        Console.WriteLine("GRID ROUNDING: {0} values, {1} not exact or not outward; NaN / out of range rejected: {2}", gridTests, gridErrors, outsideAccepted ? "NO" : "yes");
        return totalErrors == 0 && wideErrors == 0 && wideLong == 0 && gridErrors == 0 && !outsideAccepted ? 0 : 1;
    }
}
