// [revision 29c] WHERE THE SHADOW OF A BOX CAN LAND ON THE TERRAIN.
//
// The occlusion test hides an object (outside the view, or covered) only if the volume made of the object and of its
// shadow is hidden too. That volume is the object's box plus every box corner moved along the light down to a "base"
// height (Occlusion.AddShadow). Before revision 29c the base was the bottom of the object's own box (for
// Procedural Objects and large props: the terrain under the anchor point minus a 15% slope). On an embankment, a
// river bank or a steep slope the real shadow keeps going down beyond the object and lands much lower and farther
// away: the volume was too short, trees just outside the screen (or behind a building) were hidden and their
// shadow, which did enter the image, disappeared (23/12 test, river banks and steep slopes).
//
// Here the base is computed from a LOWER BOUND of the terrain (IGround.MinRect: the lowest possible terrain height in a
// rectangle, on cells of 16, 64 or 256 m), marching down along the light from the box footprint. The light is given as
// the horizontal offset per metre of descent o = (ox, oz); the result holds for EVERY light whose offset is within rho
// of o (so it can be kept while the sun moves a little):
//  - every point p of the box (height y <= top yt) casts a ray that, after a descent t, is at height y - t and at the
//    horizontal position p + o' t (o' = the real light, |o' - o| <= rho). The ray stops where it meets the terrain
//    (or anything standing on it, which is higher);
//  - the march goes by steps of descent [t0, t1] (about one cell of horizontal advance each); the swath of a step is
//    the box footprint moved by o t for every t of the step, widened by rho t1 on every side; m_k = lowest terrain under
//    it. If the ray from the TOP comes down to m_k within the step (at t* = max(t0, yt - m_k)), then at t* every ray of
//    every such light is at or below the terrain wherever it is: every ray has already landed;
//  - a ray that lands at t <= t* lands on terrain under one of the swaths walked so far, so at a height >= the lowest
//    m seen (runMin); and, since a ray only goes down, at a height >= its height at t*, which is >= yb - t*.
//    The base is max(runMin, yb - t*), never above the box bottom yb.
// Both bounds hold for every point of the box, whatever the terrain does in between (walls, ditches, double steps): a
// second, lower drop beyond the first one is either beyond t* (no ray gets there) or inside a swath (runMin). Using only
// the ray from the top (its height where it meets the terrain) would NOT be enough: a lower ray can cross a ditch and
// land on the far wall below it (the test program shows such failures, up to 24 m).
// If the march goes beyond SHADOW_MAX (the longest shadow checked) or the terrain is unknown (outside the map, cell not
// available: the lower bound is -infinity), the result is -infinity: the mod then uses the lowest height any surface can
// have (Occlusion.GroundFloor), so the shadow is truncated and the object is drawn (or drawn as shadow only) unless it is
// beyond the shadow distance. Beyond the map edge there is nothing to land on (+infinity: a straight ray that leaves the
// square map never comes back).
// Pure function, no allocations: the same file is compiled into the test program (tests\ShadowBaseTest).
using System;

namespace MoreFPS
{
    // lowest possible terrain height in the rectangle [x0, x1] x [z0, z1] on the cells of level levelBuf (0 = 16 m,
    // 1 = 64 m, 2 = 256 m); float.NegativeInfinity if unknown, float.PositiveInfinity if entirely outside the map
    internal interface IGround
    {
        float MinRect(int levelIdx, float x0, float z0, float x1, float z1);
    }

    internal static class ShadowBase
    {
        public const float SHADOW_MAX = 250f;   // the same as Occlusion.SHADOW_MAX

        static readonly float[] CellSide = { 16f, 64f, 256f };

        public static float LevelSide(int levelIdx) { return CellSide[levelIdx]; }

        // cell level for a footprint of side fw: 16 m cells for objects up to 64 m (ordinary slopes do not lose
        // hiding), 64 m for cells and large buildings, 256 m for areas, blocks and terrain patches
        public static int Level(float fw) { return fw <= 64f ? 0 : (fw <= 320f ? 1 : 2); }

        // ---- [revision 29c, step 2] wide base for the quick cylinder test ----
        // For an object whose centre lies in a 64 m cell C and whose horizontal radius R is at most WIDE_R, let B be the
        // lowest terrain lower bound over the 64 m cells within WIDE_CELLS cells of C (only those inside the map). If the
        // longest shadow measured down to B, lo = (yt - min(yb, B)) * |o|, is below SHADOW_MAX, every shadow ray has landed at
        // a height >= min(yb, B): a ray from a box point at height y <= yt reaches height B after (y - B) * |o| <= lo < 250 m
        // sideways, so it stays within R + lo < 64 + 250 = 314 m of a point of C, inside the 320 m around C, where every
        // surface is at or above B: it met a surface at a height >= B on the way down (or it started under the terrain and
        // lands at its own height, >= yb). Beyond the map edge there is nothing to land on. So min(yb, B) is a valid base for
        // the real light |o|, and lo bounds the shadow length, also for the "beyond the shadow distance" rule. B does not
        // depend on the light; the caller must check lo < SHADOW_MAX itself, also beyond the shadow distance.
        public const float WIDE_R = 64f;
        public const int WIDE_CELLS = 5;

        // ---- 2 m grid by integer casts (no Math.Floor / Math.Ceiling calls) ----
        // GRID_OFF keeps the cast argument positive, so the truncation of the cast is a floor; the float rounding of
        // v * 0.5 + GRID_OFF can be off by one either way, corrected exactly against v (i * 2 is exact). Valid only for
        // |v| <= GRID_MAX (IsInGrid): outside, the caller does not keep the result.
        public const int GRID_OFF = 16384;
        public const float GRID_MAX = 30000f;
        public static bool IsInGrid(float v) { return v >= -GRID_MAX && v <= GRID_MAX; }   // false for NaN
        // largest i with 2i <= v
        public static int Down2(float v)
        {
            int i = (int)(v * 0.5f + GRID_OFF) - GRID_OFF;
            if (i * 2f > v) i--;
            else if ((i + 1) * 2f <= v) i++;
            return i;
        }
        // smallest i with 2i >= v
        public static int Up2(float v)
        {
            int i = GRID_OFF - (int)(GRID_OFF - v * 0.5f);
            if (i * 2f < v) i++;
            else if ((i - 1) * 2f >= v) i--;
            return i;
        }

        // tolerance kept around a light: 3% of the shadow length plus 0.01 (about 1.7 degrees of sun azimuth; in elevation
        // about 0.5 degrees with the sun at 30 degrees, 0.2 with the sun at 10). It widens the swath by tolerance x descent:
        // a few tens of centimetres for ordinary objects
        public static float Tolerance(float ox, float oz) { return 0.01f + 0.03f * (float)Math.Sqrt(ox * ox + oz * oz); }

        // base of the shadow of the box [fx0, fx1] x [yb, yt] x [fz0, fz1] for every light with offset within rho of (ox, oz);
        // float.NegativeInfinity = unknown or longer than SHADOW_MAX
        public static float Base<T>(ref T ground, float ox, float oz, float rho, float fx0, float fz0, float fx1, float fz1, float yb, float yt)
            where T : struct, IGround
        {
            if (!(fx0 <= fx1) || !(fz0 <= fz1) || !(yb <= yt) || !(yb > float.NegativeInfinity) || !(yt < float.PositiveInfinity) || !(rho >= 0f)) return float.NegativeInfinity;
            float length = (float)Math.Sqrt(ox * ox + oz * oz);
            if (!(length < 1e6f) || !(rho < 1e6f)) return float.NegativeInfinity;
            float fw = fx1 - fx0 > fz1 - fz0 ? fx1 - fx0 : fz1 - fz0;
            int levelIdx = Level(fw);
            float step = CellSide[levelIdx];
            float dt = step / (length + rho > 0.05f ? length + rho : 0.05f);   // descent of one step: about one cell sideways
            float slow = length - rho;                                         // slowest horizontal advance of the lights
            float runMin = float.PositiveInfinity;
            for (int k = 0; k < 512; k++)
            {
                float t0 = k * dt, t1 = t0 + dt;
                if (slow > 0f && t0 * slow > SHADOW_MAX) return float.NegativeInfinity;   // longer than the checked shadow
                float ax = ox * t0, bx = ox * t1, az = oz * t0, bz = oz * t1;
                if (ax > bx) { float t = ax; ax = bx; bx = t; }
                if (az > bz) { float t = az; az = bz; bz = t; }
                float e = rho * t1;
                float m = ground.MinRect(levelIdx, fx0 + ax - e, fz0 + az - e, fx1 + bx + e, fz1 + bz + e);
                if (!(m > float.NegativeInfinity)) return float.NegativeInfinity;   // unknown terrain on the way
                if (m < runMin) runMin = m;
                float tStop = yt - m;   // descent at which the ray from the top comes down to m
                if (tStop <= t1)
                {
                    float tx = tStop > t0 ? tStop : t0;
                    float b = yb - tx;
                    if (runMin > b) b = runMin;
                    return b < yb ? b : yb;
                }
            }
            return float.NegativeInfinity;
        }
    }
}
