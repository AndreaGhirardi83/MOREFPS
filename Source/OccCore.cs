// Mathematical core of occlusion culling: no calls to Unity or the game, it can be tested outside the game.
// - Raster of convex polygons with clipping (near plane + guard band), conservative interpolated depth.
// - Boxes: only the faces turned toward the camera are drawn.
// - Depth pyramid (maximum = farthest) and hierarchical test of a rectangle.
// - Analysis of a building mesh: interior voxels by visibility (see below), then a few boxes surely inside.
using System;
using System.Collections.Generic;

namespace MoreFPS
{
    // working memory of a single thread (no allocation during the raster)
    public sealed class LocalRaster
    {
        public float[] ax = new float[20], ay = new float[20], aw = new float[20];
        public float[] bx = new float[20], by = new float[20], bw = new float[20];
        public float[] sx = new float[20], sy = new float[20], si = new float[20];
        public float[] px = new float[4], py = new float[4], pz = new float[4];
        public float[] sc = new float[6];
        public int poligoni;
        // [revision 5] the 8 corners of a box transformed only once (before: 4 per face, up to 12)
        public float[] vx = new float[8], vy = new float[8], vw = new float[8];
        public float[] qx = new float[8], qy = new float[8], qi = new float[8];
    }

    public static class OccCore
    {
        public const float NEAR = 1f;
        // [revision 22] near plane for the OCCLUDERS: the real camera one if it is beyond 1 m. The game raises its
        // near plane as the view moves away (0.5% of the distance) and mods like First Person Camera or ACME let it
        // be chosen (up to 32 m): the part of a building closer than that plane is not drawn (you see
        // through it), so it must not occlude. Set at every calculation (AvviaLavoro), read only by the cores.
        public static float nearOcc = 1f;
        const float GUARDIA = 2f; // clipping at 2 times the field of view: coordinates always small and precise

        // ------------------------------------------------------------------ raster
        static float Fp(int piano, float x, float y, float w)
        {
            switch (piano)
            {
                case 0: return w - nearOcc;
                case 1: return GUARDIA * w - x;
                case 2: return GUARDIA * w + x;
                case 3: return GUARDIA * w - y;
                default: return GUARDIA * w + y;
            }
        }

        static int Ritaglia(int piano, float[] ax, float[] ay, float[] aw, int n, float[] bx, float[] by, float[] bw)
        {
            int m = 0;
            for (int i = 0; i < n; i++)
            {
                int j = i + 1 == n ? 0 : i + 1;
                float fi = Fp(piano, ax[i], ay[i], aw[i]);
                float fj = Fp(piano, ax[j], ay[j], aw[j]);
                if (fi >= 0f) { bx[m] = ax[i]; by[m] = ay[i]; bw[m] = aw[i]; m++; }
                if ((fi >= 0f) != (fj >= 0f))
                {
                    float t = fi / (fi - fj);
                    bx[m] = ax[i] + t * (ax[j] - ax[i]);
                    by[m] = ay[i] + t * (ay[j] - ay[i]);
                    bw[m] = aw[i] + t * (aw[j] - aw[i]);
                    m++;
                }
            }
            return m;
        }

        // [revision 5] sides of the REAL view pyramid beyond which the point lies (homogeneous coordinates): 1 behind the near
        // plane, 2 right, 4 left, 8 above, 16 below. If all vertices of a convex polygon have a bit
        // in common, after clipping every point of it has x (or y) projected outside [0, w] ([0, h]): pixel
        // centers lie between 0.5 and w - 0.5, so it covers none of them (half a pixel of margin: rounding does not matter).
        static int Fuori(float x, float y, float w)
        {
            int f = 0;
            if (w < nearOcc) f |= 1;
            if (x > w) f |= 2;
            if (x < -w) f |= 4;
            if (y > w) f |= 8;
            if (y < -w) f |= 16;
            return f;
        }

        // FLAT convex polygon in world coordinates (L.px/py/pz, n <= 4) drawn into buffer d (w x h).
        public static void Poligono(float[] m, float[] d, int w, int h, LocalRaster L, int n) { Poligono(m, d, w, h, L, n, 0); }

        // [revision 21] edges: one bit per side (bit i = side from vertex i to vertex i + 1). Along those sides only pixels
        // ENTIRELY inside are written (the center is not enough). Needed where the side is the real edge of the object (flat
        // surfaces): with the center alone, along the edge up to half a computed pixel (about 4 pixels on a
        // 4K screen) of what lies beyond would be covered. If the polygon must be clipped, the sides change: then it applies to all.
        public static void Poligono(float[] m, float[] d, int w, int h, LocalRaster L, int n, int bordi)
        {
            float[] ax = L.ax, ay = L.ay, aw = L.aw, bx = L.bx, by = L.by, bw = L.bw;
            bool tuttoDentro = true;
            int fuori = 31;
            for (int i = 0; i < n; i++)
            {
                float x = L.px[i], y = L.py[i], z = L.pz[i];
                ax[i] = m[0] * x + m[1] * y + m[2] * z + m[3];
                ay[i] = m[4] * x + m[5] * y + m[6] * z + m[7];
                aw[i] = m[12] * x + m[13] * y + m[14] * z + m[15];
                if (aw[i] < nearOcc || ax[i] > GUARDIA * aw[i] || ax[i] < -GUARDIA * aw[i] || ay[i] > GUARDIA * aw[i] || ay[i] < -GUARDIA * aw[i]) tuttoDentro = false;
                fuori &= Fuori(ax[i], ay[i], aw[i]);
            }
            // [revision 5] all vertices beyond the same side of the screen (or behind the near plane): the polygon cannot
            // cover the center of any pixel. Before it went through clipping (guard band at 2 times the screen)
            // and through the row loop only to write nothing. The result in the buffer is identical.
            if (fuori != 0) return;
            if (!tuttoDentro)
            {
                for (int p = 0; p < 5 && n >= 3; p++)
                {
                    n = Ritaglia(p, ax, ay, aw, n, bx, by, bw);
                    float[] t;
                    t = ax; ax = bx; bx = t;
                    t = ay; ay = by; by = t;
                    t = aw; aw = bw; bw = t;
                }
                if (n < 3) return;
                if (bordi != 0) bordi = -1;
            }
            float[] sx = L.sx, sy = L.sy, si = L.si;
            for (int i = 0; i < n; i++)
            {
                float inv = 1f / aw[i];
                sx[i] = (ax[i] * inv * 0.5f + 0.5f) * w;
                sy[i] = (ay[i] * inv * 0.5f + 0.5f) * h;
                si[i] = inv;
            }
            L.poligoni++;
            RasterSchermo(d, w, h, sx, sy, si, n, bordi);
        }

        // convex polygon already projected: sx, sy in pixels, si = 1/depth
        public static void RasterSchermo(float[] d, int w, int h, float[] sx, float[] sy, float[] si, int n) { RasterSchermo(d, w, h, sx, sy, si, n, 0); }

        public static void RasterSchermo(float[] d, int w, int h, float[] sx, float[] sy, float[] si, int n, int bordi)
        {
            // signed area and choice of the largest triangle for the 1/w plane
            float area = 0f;
            for (int i = 0; i < n; i++)
            {
                int j = i + 1 == n ? 0 : i + 1;
                area += sx[i] * sy[j] - sx[j] * sy[i];
            }
            if (Math.Abs(area) < 1e-4f) return;
            float s = area > 0f ? 1f : -1f;

            int best = 1; float bestA = 0f;
            for (int i = 1; i + 1 < n; i++)
            {
                float a = Math.Abs((sx[i] - sx[0]) * (sy[i + 1] - sy[0]) - (sx[i + 1] - sx[0]) * (sy[i] - sy[0]));
                if (a > bestA) { bestA = a; best = i; }
            }
            float x0 = sx[0], y0 = sy[0], i0 = si[0];
            float x1 = sx[best], y1 = sy[best], i1 = si[best];
            float x2 = sx[best + 1], y2 = sy[best + 1], i2 = si[best + 1];
            float den = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
            if (Math.Abs(den) < 1e-6f) return;
            float A = ((i1 - i0) * (y2 - y0) - (i2 - i0) * (y1 - y0)) / den;
            float B = ((x1 - x0) * (i2 - i0) - (x2 - x0) * (i1 - i0)) / den;
            float C = i0 - A * x0 - B * y0;
            float invMin = float.MaxValue, invMax = 0f;
            float minYf = float.MaxValue, maxYf = float.MinValue;
            for (int i = 0; i < n; i++)
            {
                if (si[i] < invMin) invMin = si[i];
                if (si[i] > invMax) invMax = si[i];
                if (sy[i] < minYf) minYf = sy[i];
                if (sy[i] > maxYf) maxYf = sy[i];
            }
            // the farthest point inside a pixel: 1/w is linear, the minimum lies at a corner
            float pend = 0.5f * (Math.Abs(A) + Math.Abs(B));
            float zVicino = 1f / invMax;   // the smallest depth this polygon can write

            int pyA = Math.Max(0, (int)Math.Ceiling(minYf - 0.5f));
            int pyB = Math.Min(h - 1, (int)Math.Floor(maxYf - 0.5f));
            for (int py = pyA; py <= pyB; py++)
            {
                float fy = py + 0.5f;
                float xl = float.MinValue, xr = float.MaxValue;
                bool vuota = false;
                for (int i = 0; i < n; i++)
                {
                    int j = i + 1 == n ? 0 : i + 1;
                    // inside if ((xj-xi)*(fy-yi) - (yj-yi)*(x-xi)) * s >= 0
                    float q = (sy[j] - sy[i]) * s;
                    float p = ((sx[j] - sx[i]) * (fy - sy[i]) + (sy[j] - sy[i]) * sx[i]) * s;
                    // [revision 21] pixel entirely inside: the side function, moving half a pixel in x and in y from the
                    // center, changes by at most 0.5 (|dx| + |dy|); the center must be inside by at least that much
                    if (((bordi >> i) & 1) != 0) p -= 0.5f * (Math.Abs(sx[j] - sx[i]) + Math.Abs(sy[j] - sy[i]));
                    if (q > 0f) { float lim = p / q; if (lim < xr) xr = lim; }
                    else if (q < 0f) { float lim = p / q; if (lim > xl) xl = lim; }
                    else if (p < 0f) { vuota = true; break; }
                }
                if (vuota || xl > xr) continue;
                int pxA = Math.Max(0, (int)Math.Ceiling(xl - 0.5f));
                int pxB = Math.Min(w - 1, (int)Math.Floor(xr - 0.5f));
                if (pxA > pxB) continue;
                int riga = py * w;
                float baseRiga = B * fy + C - pend;
                for (int px = pxA; px <= pxB; px++)
                {
                    // [revision 5] pixel already covered by something closer than the closest point of this polygon:
                    // it cannot change (z >= zVicino always), the calculation is skipped. The buffer stays identical.
                    float dk = d[riga + px];
                    if (dk <= zVicino) continue;
                    float inv = A * (px + 0.5f) + baseRiga;
                    if (inv < invMin) inv = invMin; else if (inv > invMax) inv = invMax;
                    float z = 1f / inv;
                    if (z < dk) d[riga + px] = z;
                }
            }
        }

        // faces of a box: corners with index ix + 2*iz + 4*iy
        static readonly int[] FACCE = {
            0, 2, 6, 4,   // x-
            1, 3, 7, 5,   // x+
            0, 1, 5, 4,   // z-
            2, 3, 7, 6,   // z+
            0, 1, 3, 2,   // y-
            4, 5, 7, 6    // y+
        };

        // box (8 corners from c[o..o+23]); draws only the faces turned toward the camera (cx, cy, cz)
        // [revision 5] The 8 corners are transformed only once. Three exits that leave the buffer IDENTICAL:
        //  1) all corners beyond the same side of the screen or behind the near plane: nothing to draw (at street
        //     level this is the fate of more than half of the buildings: before, each of their faces went through 5 clippings);
        //  2) box entirely inside the guard band (normal case) whose screen rectangle contains the center
        //     of no pixel (distant buildings smaller than a pixel): nothing to draw;
        //  3) box entirely inside the guard band: the faces are drawn from the already projected corners, without clipping.
        // Only boxes crossing the near plane or the guard band take the old path, face by face.
        public static void Scatola(float[] m, float[] d, int w, int h, LocalRaster L, float[] c, int o, float camX, float camY, float camZ)
        {
            float[] vx = L.vx, vy = L.vy, vw = L.vw;
            int fuori = 31;
            bool dentro = true;
            for (int v = 0; v < 8; v++)
            {
                int k = o + v * 3;
                float x = c[k], y = c[k + 1], z = c[k + 2];
                vx[v] = m[0] * x + m[1] * y + m[2] * z + m[3];
                vy[v] = m[4] * x + m[5] * y + m[6] * z + m[7];
                vw[v] = m[12] * x + m[13] * y + m[14] * z + m[15];
                if (vw[v] < nearOcc || vx[v] > GUARDIA * vw[v] || vx[v] < -GUARDIA * vw[v] || vy[v] > GUARDIA * vw[v] || vy[v] < -GUARDIA * vw[v]) dentro = false;
                fuori &= Fuori(vx[v], vy[v], vw[v]);
            }
            if (fuori != 0) return;
            float[] qx = L.qx, qy = L.qy, qi = L.qi;
            if (dentro)
            {
                float mnx = float.MaxValue, mxx = float.MinValue, mny = float.MaxValue, mxy = float.MinValue;
                for (int v = 0; v < 8; v++)
                {
                    // same expressions as Poligono (the values in the buffer stay the same, to the bit)
                    float inv = 1f / vw[v];
                    qx[v] = (vx[v] * inv * 0.5f + 0.5f) * w;
                    qy[v] = (vy[v] * inv * 0.5f + 0.5f) * h;
                    qi[v] = inv;
                    if (qx[v] < mnx) mnx = qx[v]; if (qx[v] > mxx) mxx = qx[v];
                    if (qy[v] < mny) mny = qy[v]; if (qy[v] > mxy) mxy = qy[v];
                }
                // a pixel is written only if its center (k + 0.5) lies in the polygon: no center between minimum and maximum
                // (with a thousandth of a pixel of tolerance) = no pixel
                if (Math.Ceiling(mnx - 0.501f) > Math.Floor(mxx - 0.499f) || Math.Ceiling(mny - 0.501f) > Math.Floor(mxy - 0.499f)) return;
            }
            float exx = c[o + 3] - c[o], exy = c[o + 4] - c[o + 1], exz = c[o + 5] - c[o + 2];       // 1 - 0
            float ezx = c[o + 6] - c[o], ezy = c[o + 7] - c[o + 1], ezz = c[o + 8] - c[o + 2];       // 2 - 0
            float eyx = c[o + 12] - c[o], eyy = c[o + 13] - c[o + 1], eyz = c[o + 14] - c[o + 2];    // 4 - 0
            float[] sx = L.sx, sy = L.sy, si = L.si;
            for (int f = 0; f < 6; f++)
            {
                float nx, ny, nz; int rif;
                switch (f)
                {
                    case 0: nx = -exx; ny = -exy; nz = -exz; rif = 0; break;
                    case 1: nx = exx; ny = exy; nz = exz; rif = 1; break;
                    case 2: nx = -ezx; ny = -ezy; nz = -ezz; rif = 0; break;
                    case 3: nx = ezx; ny = ezy; nz = ezz; rif = 2; break;
                    case 4: nx = -eyx; ny = -eyy; nz = -eyz; rif = 0; break;
                    default: nx = eyx; ny = eyy; nz = eyz; rif = 4; break;
                }
                int r = o + rif * 3;
                float verso = nx * (camX - c[r]) + ny * (camY - c[r + 1]) + nz * (camZ - c[r + 2]);
                if (verso <= 0f) continue;
                if (dentro)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        int v = FACCE[f * 4 + k];
                        sx[k] = qx[v]; sy[k] = qy[v]; si[k] = qi[v];
                    }
                    L.poligoni++;
                    RasterSchermo(d, w, h, sx, sy, si, 4);
                    continue;
                }
                for (int k = 0; k < 4; k++)
                {
                    int v = o + FACCE[f * 4 + k] * 3;
                    L.px[k] = c[v]; L.py[k] = c[v + 1]; L.pz[k] = c[v + 2];
                }
                Poligono(m, d, w, h, L, 4);
            }
        }

        // ------------------------------------------------------------------ pyramid and test

        // [revision 5] rows [yDa, yA) of level l (from level l - 1, which must already be ready for rows
        // 2*yDa .. 2*yA - 1): this way the first levels, the largest ones, are built by each core for its band
        public static void PiramideRighe(float[][] pir, float[][] pirMin, int[] livW, int[] livH, int l, int yDa, int yA)
        {
            {
                float[] src = pir[l - 1], dst = pir[l];
                float[] srcM = pirMin != null ? (l == 1 ? pir[0] : pirMin[l - 1]) : null, dstM = pirMin != null ? pirMin[l] : null;
                int sw = livW[l - 1], sh = livH[l - 1], dw = livW[l], dh = livH[l];
                if (yA > dh) yA = dh;
                for (int y = yDa; y < yA; y++)
                {
                    int ya = y * 2, yb = Math.Min(ya + 1, sh - 1);
                    for (int x = 0; x < dw; x++)
                    {
                        int xa = x * 2, xb = Math.Min(xa + 1, sw - 1);
                        int k0 = ya * sw + xa, k1 = ya * sw + xb, k2 = yb * sw + xa, k3 = yb * sw + xb;
                        float v = src[k0], q = src[k1]; if (q > v) v = q;
                        q = src[k2]; if (q > v) v = q;
                        q = src[k3]; if (q > v) v = q;
                        dst[y * dw + x] = v;
                        if (dstM != null)
                        {
                            float m = srcM[k0]; q = srcM[k1]; if (q < m) m = q;
                            q = srcM[k2]; if (q < m) m = q;
                            q = srcM[k3]; if (q < m) m = q;
                            dstM[y * dw + x] = m;
                        }
                    }
                }
            }
        }

        public static bool TestRettangolo(float[][] pir, int[] livW, int x0, int x1, int y0, int y1, float vicino)
        {
            return TestRettangolo(pir, null, livW, x0, x1, y0, y1, vicino);
        }

        // true if the whole rectangle [x0..x1] x [y0..y1] (level 0 pixels, already inside the screen)
        // has an occluder closer than "vicino" in front of it. Starts from a coarse level and descends only where needed.
        // With pirMin: if a touched block is ENTIRELY farther than the object, the object is visible (fast exit).
        public static bool TestRettangolo(float[][] pir, float[][] pirMin, int[] livW, int x0, int x1, int y0, int y1, float vicino)
        {
            int lev = 0, top = pir.Length - 1;
            while (((x1 >> lev) - (x0 >> lev) > 3 || (y1 >> lev) - (y0 >> lev) > 3) && lev < top) lev++;
            int ty0 = y0 >> lev, ty1 = y1 >> lev, tx0 = x0 >> lev, tx1 = x1 >> lev;
            float[] liv = pir[lev];
            float[] livM = pirMin != null ? (lev == 0 ? pir[0] : pirMin[lev]) : null;
            int lw = livW[lev];
            bool tutti = true;
            for (int ty = ty0; ty <= ty1; ty++)
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    int k = ty * lw + tx;
                    if (livM != null && livM[k] >= vicino) return false;
                    if (liv[k] >= vicino) tutti = false;
                }
            if (tutti) return true;
            int budget = 200;
            for (int ty = ty0; ty <= ty1; ty++)
                for (int tx = tx0; tx <= tx1; tx++)
                    if (!Coperto(pir, livW, lev, tx, ty, x0, x1, y0, y1, vicino, ref budget)) return false;
            return true;
        }

        static bool Coperto(float[][] pir, int[] livW, int lev, int tx, int ty, int x0, int x1, int y0, int y1, float vicino, ref int budget)
        {
            if (pir[lev][ty * livW[lev] + tx] < vicino) return true;
            if (lev == 0 || --budget <= 0) return false;
            int cl = lev - 1;
            int cw = livW[cl], ch = pir[cl].Length / cw;
            int ax = Math.Max(tx * 2, x0 >> cl), bx = Math.Min(Math.Min(tx * 2 + 1, x1 >> cl), cw - 1);
            int ay = Math.Max(ty * 2, y0 >> cl), by = Math.Min(Math.Min(ty * 2 + 1, y1 >> cl), ch - 1);
            for (int y = ay; y <= by; y++)
                for (int x = ax; x <= bx; x++)
                    if (!Coperto(pir, livW, cl, x, y, x0, x1, y0, y1, vicino, ref budget)) return false;
            return true;
        }

        // Projects n points (consecutive x,y,z). false if a point is behind the near plane.
        public static bool Proietta(float[] m, int w, int h, float[] p, int n, out float minW, out float mnx, out float mxx, out float mny, out float mxy)
        {
            return Proietta(m, w, h, p, 0, n, out minW, out mnx, out mxx, out mny, out mxy);
        }

        // [revision 5] as above, for points from "da" (included) to "a" (excluded)
        public static bool Proietta(float[] m, int w, int h, float[] p, int da, int a, out float minW, out float mnx, out float mxx, out float mny, out float mxy)
        {
            minW = float.MaxValue; mnx = float.MaxValue; mxx = float.MinValue; mny = float.MaxValue; mxy = float.MinValue;
            for (int v = da; v < a; v++)
            {
                float x = p[v * 3], y = p[v * 3 + 1], z = p[v * 3 + 2];
                float cw = m[12] * x + m[13] * y + m[14] * z + m[15];
                if (cw < NEAR) return false;
                float inv = 1f / cw;
                float sx = ((m[0] * x + m[1] * y + m[2] * z + m[3]) * inv * 0.5f + 0.5f) * w;
                float sy = ((m[4] * x + m[5] * y + m[6] * z + m[7]) * inv * 0.5f + 0.5f) * h;
                if (cw < minW) minW = cw;
                if (sx < mnx) mnx = sx; if (sx > mxx) mxx = sx;
                if (sy < mny) mny = sy; if (sy > mxy) mxy = sy;
            }
            return true;
        }
    }

    // ------------------------------------------------------------------ building voxel grid
    // Voxels over the building volume and growth of the boxes up to the walls; which voxels are interior is decided
    // by the visibility analysis (part of OccMesh further down).
    public static partial class OccMesh
    {


        // voxels of about 1 m (between 8 and 64 per side in plan, up to 128 in height)
        public sealed class Grid
        {
            public int nx, ny, nz;
            public float mnx, mny, mnz, dx, dy, dz;
            public bool[] superficie;
        }

        static int Dim(float lato, int min, int max)
        {
            int n = (int)Math.Ceiling(lato / 1.0f);
            return n < min ? min : (n > max ? max : n);
        }

        public static Grid NuovaGriglia(float mnx, float mny, float mnz, float mxx, float mxy, float mxz) { return NuovaGriglia(mnx, mny, mnz, mxx, mxy, mxz, 64); }

        // maxPianta: maximum number of voxels per side in plan (64 = as before; the visibility analysis supports 128)
        public static Grid NuovaGriglia(float mnx, float mny, float mnz, float mxx, float mxy, float mxz, int maxPianta)
        {
            Grid g = new Grid();
            g.mnx = mnx; g.mny = mny; g.mnz = mnz;
            float lx = Math.Max(mxx - mnx, 1e-3f), ly = Math.Max(mxy - mny, 1e-3f), lz = Math.Max(mxz - mnz, 1e-3f);
            g.nx = Dim(lx, 8, maxPianta); g.ny = Dim(ly, 8, 128); g.nz = Dim(lz, 8, maxPianta);
            g.dx = lx / g.nx; g.dy = ly / g.ny; g.dz = lz / g.nz;
            g.superficie = new bool[g.nx * g.ny * g.nz];
            return g;
        }


        // Widens the boxes up to the real surface: from every face (except the bottom) rays go outward;
        // the face advances to the first wall hit by ALL the rays (minus 5 cm). If no ray hits anything and the
        // face is on the edge of the building (wall missing toward the neighbor) it goes up to the edge.
        public static void Cresci(float[] sc, float[] vx, float[] vy, float[] vz, int[] tri, int ntri, Grid g) { Cresci(sc, vx, vy, vz, tri, ntri, g, true); }

        // [revision 9] finoAlBordo = false: a face that finds no wall does NOT advance up to the edge of the model
        // (the "wall missing toward the neighbor" rule applies to row buildings, not to a free-standing object)
        public static void Cresci(float[] sc, float[] vx, float[] vy, float[] vz, int[] tri, int ntri, Grid g, bool finoAlBordo)
        {
            const float MAX = 2.5f;
            float[] bmn = { g.mnx, g.mny, g.mnz };
            float[] bmx = { g.mnx + g.dx * g.nx, g.mny + g.dy * g.ny, g.mnz + g.dz * g.nz };
            float[][] V = { vx, vy, vz };
            List<int> cand = new List<int>();
            for (int b = 0; b + 5 < sc.Length; b += 6)
            {
                for (int f = 0; f < 5; f++)
                {
                    int a; float sgn;
                    switch (f)
                    {
                        case 0: a = 0; sgn = -1f; break;
                        case 1: a = 0; sgn = 1f; break;
                        case 2: a = 2; sgn = -1f; break;
                        case 3: a = 2; sgn = 1f; break;
                        default: a = 1; sgn = 1f; break;
                    }
                    int u = a == 0 ? 2 : 0, v = a == 1 ? 2 : 1;
                    float p0 = sgn > 0 ? sc[b + 3 + a] : sc[b + a];
                    float lb = sgn > 0 ? bmx[a] - p0 : p0 - bmn[a];
                    if (lb <= 0.01f) continue;
                    float L = Math.Min(MAX, lb + 0.01f);
                    float u0 = sc[b + u], u1 = sc[b + 3 + u], v0 = sc[b + v], v1 = sc[b + 3 + v];
                    float lo = sgn > 0 ? p0 - 0.02f : p0 - L, hi = sgn > 0 ? p0 + L : p0 + 0.02f;
                    cand.Clear();
                    for (int t = 0; t + 2 < ntri * 3; t += 3)
                    {
                        int i0 = tri[t], i1 = tri[t + 1], i2 = tri[t + 2];
                        float[] A = V[a], U = V[u], W = V[v];
                        if (Math.Max(A[i0], Math.Max(A[i1], A[i2])) < lo || Math.Min(A[i0], Math.Min(A[i1], A[i2])) > hi) continue;
                        if (Math.Max(U[i0], Math.Max(U[i1], U[i2])) < u0 - 0.05f || Math.Min(U[i0], Math.Min(U[i1], U[i2])) > u1 + 0.05f) continue;
                        if (Math.Max(W[i0], Math.Max(W[i1], W[i2])) < v0 - 0.05f || Math.Min(W[i0], Math.Min(W[i1], W[i2])) > v1 + 0.05f) continue;
                        cand.Add(t);
                    }
                    float passo = cand.Count > 2000 ? 1f : 0.5f;
                    int nu = Math.Min(24, Math.Max(1, (int)Math.Ceiling((u1 - u0) / passo)));
                    int nv = Math.Min(24, Math.Max(1, (int)Math.Ceiling((v1 - v0) / passo)));
                    float tMin = float.MaxValue;
                    int mancati = 0, totali = 0;
                    for (int iu = 0; iu <= nu; iu++)
                        for (int iv = 0; iv <= nv; iv++)
                        {
                            float pu = u0 + (u1 - u0) * iu / nu, pv = v0 + (v1 - v0) * iv / nv;
                            float best = float.MaxValue;
                            foreach (int t in cand)
                            {
                                float h;
                                if (!Colpisce(V[a], V[u], V[v], tri[t], tri[t + 1], tri[t + 2], pu, pv, out h)) continue;
                                float dist = (h - p0) * sgn;
                                if (dist < -0.01f || dist > L) continue;
                                if (dist < best) best = dist;
                            }
                            totali++;
                            if (best == float.MaxValue) mancati++;
                            else if (best < tMin) tMin = best;
                        }
                    float nuovo;
                    if (mancati == 0) nuovo = Math.Max(0f, Math.Min(tMin, lb) - 0.05f);
                    else if (finoAlBordo && mancati == totali && a != 1 && lb <= MAX) nuovo = lb;
                    else continue;
                    if (sgn > 0) sc[b + 3 + a] += nuovo; else sc[b + a] -= nuovo;
                }
            }
        }

        // does the ray parallel to axis "a" through (pu, pv) cross the triangle? h = coordinate on axis a
        static bool Colpisce(float[] A, float[] U, float[] W, int i0, int i1, int i2, float pu, float pv, out float h)
        {
            h = 0f;
            float u0 = U[i0], v0 = W[i0], u1 = U[i1], v1 = W[i1], u2 = U[i2], v2 = W[i2];
            float den = (v1 - v2) * (u0 - u2) + (u2 - u1) * (v0 - v2);
            if (Math.Abs(den) < 1e-8f) return false;
            float l0 = ((v1 - v2) * (pu - u2) + (u2 - u1) * (pv - v2)) / den;
            float l1 = ((v2 - v0) * (pu - u2) + (u0 - u2) * (pv - v2)) / den;
            float l2 = 1f - l0 - l1;
            const float E = -1e-4f;
            if (l0 < E || l1 < E || l2 < E) return false;
            h = l0 * A[i0] + l1 * A[i1] + l2 * A[i2];
            return true;
        }

    }
}

// ====================================================================================================
// VISIBILITY analysis of building meshes: finds the interior voxels.
// A voxel is "interior" only if NO line coming from outside reaches it without first meeting a triangle.
// It is tested with K directions spread over the sphere: for each direction the REAL mesh (not the voxels) is drawn into an orthographic
// depth map (a "shadow" with parallel light) and every voxel still a candidate is compared with the map.
// A door, a portico or a missing piece of roof light up only the cone of space really visible through
// the opening: the rest of the building stays interior.
namespace MoreFPS
{
    public static partial class OccMesh
    {
        // parameters + working memory of ONE analysis (one object per thread / per building)
        public sealed class Vis
        {
            public int direzioni = 200;        // K0: base directions on the sphere (Fibonacci), about 15 degrees apart
            public int livelliMax = 4;         // successive refinements (each level halves the angle) around the directions that "enter"
            public int direzioniMax = 1500;    // cap on the total number of directions
            public float aperturaMin = 1f;     // meters: beams entering through openings wider than this are followed all the way
            public float raggioApertura = 2f;  // meters: around the line the edge of the opening is searched within this radius
            public float pixel = 0f;           // side of a map pixel, in meters; 0 = automatic (0.25 m, up to 0.5 m for large ones)
            public int latoMax = 384;          // maximum side of the map: beyond it, the pixel gets larger
            public float triMin = 0f;          // triangles whose longest side is below triMin * pixel are skipped (details: they cost time, not light)
            internal int[] utili; internal int nutili; internal int[] utiliDi;
            public float crepa = 0.03f;        // meters: triangles are enlarged by this much on the edges (closes cracks up to 2*crepa between pieces)
            public float aperturaChiusa = 0f;  // CONSERVATIVE CHOICE, in meters: openings narrower than this count as closed (0 = none)
            internal int chiusura;
            public int margine = 0;            // extra pixels around the voxel footprint
            public double msMappa, msFiltro, msVoxel; public long esatti;
            public bool unaFaccia = true;      // true: only faces turned toward the viewer stop the view (as in the game)
            public float elevMax = 90f;        // degrees: only views that go down to this angle below the horizon are tested
            public float elevSu = 90f;         // degrees: and that go up to this angle above the horizon (90 and 90 = all: boxes always valid)
            // [revision 9] true = there is terrain under the model (buildings): an opaque plane at the bottom of the bbox stops the
            // lines coming up from below. false = object that can be raised or rotated (Procedural Objects not
            // resting on the terrain): it is also viewed from below, a model without a bottom stays "open".
            public bool suolo = true;
            public float[] tappi;              // added opaque rectangles (blind walls toward the neighbors): 12 numbers = 4 corners
            public int ntappi; public float areaTappi;
            internal float[] tx = new float[4], ty = new float[4], tz = new float[4];
            // statistics
            public int mappe; public long triDisegnati;

            // memory
            public float[] D; internal float[] A, B, C, M;    // depth (then filtered), two scratch buffers, unfiltered copy, surrounding minimum
            public double[] dir = new double[0]; public byte[] dlev = new byte[0]; public int nd;   // list of the directions used (x,y,z) and their level
            public int[] perLivello = new int[8];
            internal float[] px, py, pz;       // projected vertices
            internal int W, H, pad;
            internal float p;                  // effective pixel
            internal double rx, ry, rz, ux, uy, uz, dx, dy, dz, r0, u0;
        }

        // direction i of K (where the camera looks); Fibonacci spiral
        public static void Direzione(int i, int K, out double x, out double y, out double z)
        {
            double t = (i + 0.5) / K;
            y = 1.0 - 2.0 * t;
            double s = Math.Sqrt(Math.Max(0.0, 1.0 - y * y)), a = i * 2.399963229728653;
            x = s * Math.Cos(a); z = s * Math.Sin(a);
        }

        // angular distance between neighboring directions at the given level
        static double PassoAngolo(Vis v, int livello)
        {
            return Math.Sqrt(8.0 * Math.PI / (Math.Sqrt(3.0) * v.direzioni)) / (1 << livello);
        }

        static void AggiungiDir(Vis v, double x, double y, double z, int livello)
        {
            if (v.nd * 3 + 3 > v.dir.Length) { Array.Resize(ref v.dir, Math.Max(600, v.dir.Length * 2)); Array.Resize(ref v.dlev, v.dir.Length / 3); }
            v.dir[v.nd * 3] = x; v.dir[v.nd * 3 + 1] = y; v.dir[v.nd * 3 + 2] = z; v.dlev[v.nd] = (byte)livello; v.nd++;
            v.perLivello[livello]++;
        }

        // six directions around the given one, at half the step of its level (skipping those already present)
        static void Figlie(Vis v, int k)
        {
            double dx = v.dir[k * 3], dy = v.dir[k * 3 + 1], dz = v.dir[k * 3 + 2];
            int liv = v.dlev[k] + 1;
            double passo = PassoAngolo(v, liv), tg = Math.Tan(passo);
            double rx, ry, rz;
            if (Math.Abs(dy) < 0.9) { rx = -dz; ry = 0; rz = dx; } else { rx = 0; ry = dz; rz = -dy; }
            double l = Math.Sqrt(rx * rx + ry * ry + rz * rz); rx /= l; ry /= l; rz /= l;
            double ux = dy * rz - dz * ry, uy = dz * rx - dx * rz, uz = dx * ry - dy * rx;
            double cosVicino = Math.Cos(passo * 0.4);
            for (int i = 0; i < 6; i++)
            {
                double an = (i + 0.5 * (liv & 1)) * Math.PI / 3.0, c = Math.Cos(an) * tg, sn = Math.Sin(an) * tg;
                double x = dx + c * rx + sn * ux, y = dy + c * ry + sn * uy, z = dz + c * rz + sn * uz;
                l = Math.Sqrt(x * x + y * y + z * z); x /= l; y /= l; z /= l;
                bool doppia = false;
                for (int j = 0; j < v.nd && !doppia; j++)
                    if (v.dlev[j] >= liv - 1 && v.dir[j * 3] * x + v.dir[j * 3 + 1] * y + v.dir[j * 3 + 2] * z > cosVicino) doppia = true;
                if (!doppia && v.nd < v.direzioniMax) AggiungiDir(v, x, y, z, liv);
            }
        }

        static void Riserva(Vis v, Grid g, int nvert)
        {
            double lx = g.dx * g.nx, ly = g.dy * g.ny, lz = g.dz * g.nz;
            double diag = Math.Sqrt(lx * lx + ly * ly + lz * lz);
            float pixel = v.pixel;
            if (pixel <= 0f) { pixel = (float)(diag / 256.0); if (pixel < 0.25f) pixel = 0.25f; else if (pixel > 0.5f) pixel = 0.5f; }
            v.p = pixel;
            if (diag / v.p > v.latoMax) v.p = (float)(diag / v.latoMax);
            double vox = Math.Sqrt(g.dx * g.dx + g.dy * g.dy + g.dz * g.dz);
            v.chiusura = v.aperturaChiusa > 0f ? Math.Max(1, (int)Math.Round(v.aperturaChiusa / (2f * v.p))) : 0;
            v.pad = Math.Max((int)Math.Ceiling(0.5 * vox / v.p) + v.margine, (int)Math.Ceiling(v.raggioApertura / v.p)) + v.chiusura + 3;
            int lato = (int)Math.Ceiling(diag / v.p) + 2 * v.pad + 2;
            if (v.D == null || v.D.Length < lato * lato) { v.D = new float[lato * lato]; v.C = new float[lato * lato]; v.M = new float[lato * lato]; v.A = new float[lato + 8]; v.B = new float[lato + 8]; }
            if (v.px == null || v.px.Length < nvert) { v.px = new float[nvert]; v.py = new float[nvert]; v.pz = new float[nvert]; }
        }

        // triangles worth drawing: not degenerate and not tiny (removing some can only show more: conservative)
        static void Utili(Vis v, float[] vx, float[] vy, float[] vz, int[] tri, int ntri)
        {
            if (v.utiliDi == tri && v.utili != null) return;
            int[] u = new int[ntri]; int n = 0;
            float lim = v.triMin * v.p; lim *= lim;
            for (int t = 0; t + 2 < ntri * 3; t += 3)
            {
                int a = tri[t], b = tri[t + 1], c = tri[t + 2];
                float x = vx[a] - vx[b], y = vy[a] - vy[b], z = vz[a] - vz[b]; float l1 = x * x + y * y + z * z;
                x = vx[c] - vx[b]; y = vy[c] - vy[b]; z = vz[c] - vz[b]; float l2 = x * x + y * y + z * z;
                x = vx[a] - vx[c]; y = vy[a] - vy[c]; z = vz[a] - vz[c]; float l3 = x * x + y * y + z * z;
                float mx = l1 > l2 ? (l1 > l3 ? l1 : l3) : (l2 > l3 ? l2 : l3);
                if (mx >= lim) u[n++] = t;
            }
            v.utili = u; v.nutili = n; v.utiliDi = tri;
        }

        // Depth map for direction (dx,dy,dz): in v.D the distance (along the direction) of the first occluder
        // of every line through a pixel center; +inf = no occluder. Then the "closing" of the cracks.
        static void Mappa(Vis v, Grid g, float[] vx, float[] vy, float[] vz, int[] tri, int ntri, double dx, double dy, double dz)
        {
            // basis: r x u = d
            double ax = Math.Abs(dx), ay = Math.Abs(dy), az = Math.Abs(dz);
            double rx, ry, rz;
            if (ay <= ax && ay <= az) { rx = -dz; ry = 0; rz = dx; }          // d x (0,1,0) ... a perpendicular vector
            else if (ax <= az) { rx = 0; ry = dz; rz = -dy; }
            else { rx = dy; ry = -dx; rz = 0; }
            double l = Math.Sqrt(rx * rx + ry * ry + rz * rz); rx /= l; ry /= l; rz /= l;
            double ux = dy * rz - dz * ry, uy = dz * rx - dx * rz, uz = dx * ry - dy * rx;
            v.rx = rx; v.ry = ry; v.rz = rz; v.ux = ux; v.uy = uy; v.uz = uz; v.dx = dx; v.dy = dy; v.dz = dz;
            double lx = g.dx * g.nx, ly = g.dy * g.ny, lz = g.dz * g.nz;
            // extent of the projected bbox
            double cr = g.mnx * rx + g.mny * ry + g.mnz * rz, cu = g.mnx * ux + g.mny * uy + g.mnz * uz;
            double rmin = cr + Math.Min(0, lx * rx) + Math.Min(0, ly * ry) + Math.Min(0, lz * rz);
            double rmax = cr + Math.Max(0, lx * rx) + Math.Max(0, ly * ry) + Math.Max(0, lz * rz);
            double umin = cu + Math.Min(0, lx * ux) + Math.Min(0, ly * uy) + Math.Min(0, lz * uz);
            double umax = cu + Math.Max(0, lx * ux) + Math.Max(0, ly * uy) + Math.Max(0, lz * uz);
            float p = v.p; double ip = 1.0 / p;
            int pad = v.pad;
            int W = (int)Math.Ceiling((rmax - rmin) * ip) + 2 * pad + 1, H = (int)Math.Ceiling((umax - umin) * ip) + 2 * pad + 1;
            v.W = W; v.H = H; v.r0 = rmin - pad * p; v.u0 = umin - pad * p;
            float[] D = v.D;
            int n = W * H;
            for (int i = 0; i < n; i++) D[i] = float.PositiveInfinity;
            // projection of the vertices (in pixels) and depth (in meters)
            float[] PX = v.px, PY = v.py, PZ = v.pz;
            int nv = vx.Length;
            float frx = (float)(rx * ip), fry = (float)(ry * ip), frz = (float)(rz * ip), fr0 = (float)(v.r0 * ip);
            float fux = (float)(ux * ip), fuy = (float)(uy * ip), fuz = (float)(uz * ip), fu0 = (float)(v.u0 * ip);
            float fdx = (float)dx, fdy = (float)dy, fdz = (float)dz;
            for (int i = 0; i < nv; i++)
            {
                float x = vx[i], y = vy[i], z = vz[i];
                PX[i] = x * frx + y * fry + z * frz - fr0;
                PY[i] = x * fux + y * fuy + z * fuz - fu0;
                PZ[i] = x * fdx + y * fdy + z * fdz;
            }
            bool una = v.unaFaccia; float grasso = v.crepa / p;
            int[] ut = v.utili; int nu = v.nutili;
            for (int i = 0; i < nu; i++)
            {
                int t = ut[i];
                int a = tri[t], b = tri[t + 1], c = tri[t + 2];
                float x0 = PX[a], y0 = PY[a], x1 = PX[b], y1 = PY[b], x2 = PX[c], y2 = PY[c];
                float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
                if (una && area >= -1e-9f) continue;                    // face turned the other way
                Triangolo(D, W, H, x0, y0, PZ[a], x1, y1, PZ[b], x2, y2, PZ[c], una, grasso);
            }
            v.triDisegnati += nu; v.mappe++;
            // the terrain under the building: no looking from underground (stops lines coming up from the bottom of the bbox)
            if (v.suolo)
            {
                float y0 = g.mny;
                float x0 = g.mnx, x1 = (float)(g.mnx + lx), z0 = g.mnz, z1 = (float)(g.mnz + lz);
                float q0x = x0 * frx + y0 * fry + z0 * frz - fr0, q0y = x0 * fux + y0 * fuy + z0 * fuz - fu0, q0z = x0 * fdx + y0 * fdy + z0 * fdz;
                float q1x = x1 * frx + y0 * fry + z0 * frz - fr0, q1y = x1 * fux + y0 * fuy + z0 * fuz - fu0, q1z = x1 * fdx + y0 * fdy + z0 * fdz;
                float q2x = x1 * frx + y0 * fry + z1 * frz - fr0, q2y = x1 * fux + y0 * fuy + z1 * fuz - fu0, q2z = x1 * fdx + y0 * fdy + z1 * fdz;
                float q3x = x0 * frx + y0 * fry + z1 * frz - fr0, q3y = x0 * fux + y0 * fuy + z1 * fuz - fu0, q3z = x0 * fdx + y0 * fdy + z1 * fdz;
                Triangolo(D, W, H, q0x, q0y, q0z, q1x, q1y, q1z, q2x, q2y, q2z, false, 0f);
                Triangolo(D, W, H, q0x, q0y, q0z, q2x, q2y, q2z, q3x, q3y, q3z, false, 0f);
            }
            // blind walls (if requested): opaque rectangles from both sides
            for (int k = 0; k < v.ntappi; k++)
            {
                float[] q = v.tappi; int o = k * 12;
                float[] sx = v.tx, sy = v.ty, sz = v.tz;
                for (int j = 0; j < 4; j++)
                {
                    float x = q[o + j * 3], y = q[o + j * 3 + 1], z = q[o + j * 3 + 2];
                    sx[j] = x * frx + y * fry + z * frz - fr0; sy[j] = x * fux + y * fuy + z * fuz - fu0; sz[j] = x * fdx + y * fdy + z * fdz;
                }
                Triangolo(D, W, H, sx[0], sy[0], sz[0], sx[1], sy[1], sz[1], sx[2], sy[2], sz[2], false, 0f);
                Triangolo(D, W, H, sx[0], sy[0], sz[0], sx[2], sy[2], sz[2], sx[3], sy[3], sz[3], false, 0f);
            }
            // closing (first the minimum, then the maximum): a hole up to 2*c pixels wide takes the depth of the edge
            int cc = v.chiusura;
            if (cc > 0)
            {
                Filtro(D, v.A, v.B, W, H, cc, cc, false);
                Filtro(D, v.A, v.B, W, H, cc, cc, true);
            }
        }

        // triangle already projected: covers the pixels whose CENTER falls inside; exact depth at the pixel center
        static void Triangolo(float[] D, int W, int H, float x0, float y0, float z0, float x1, float y1, float z1, float x2, float y2, float z2, bool soloFronte, float grasso)
        {
            float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);   // = n . d (in pixel^2): front if < 0
            if (soloFronte) { if (area >= -1e-9f) return; }
            else if (area > -1e-9f && area < 1e-9f) return;
            float mnx = x0 < x1 ? (x0 < x2 ? x0 : x2) : (x1 < x2 ? x1 : x2), mxx = x0 > x1 ? (x0 > x2 ? x0 : x2) : (x1 > x2 ? x1 : x2);
            float mny = y0 < y1 ? (y0 < y2 ? y0 : y2) : (y1 < y2 ? y1 : y2), mxy = y0 > y1 ? (y0 > y2 ? y0 : y2) : (y1 > y2 ? y1 : y2);
            // pixels whose center can fall in the triangle (positive coordinates: truncation acts as "floor")
            float ax0 = mnx - grasso + 0.5f, ax1 = mxx + grasso + 0.5f, ay0 = mny - grasso + 0.5f, ay1 = mxy + grasso + 0.5f;
            if (ax1 < 1f || ay1 < 1f) return;
            int ix0 = ax0 <= 0f ? 0 : (int)ax0, ix1 = (int)ax1 - 1;
            int iy0 = ay0 <= 0f ? 0 : (int)ay0, iy1 = (int)ay1 - 1;
            if (ix1 >= W) ix1 = W - 1; if (iy1 >= H) iy1 = H - 1;
            if (ix0 > ix1 || iy0 > iy1) return;
            float inv = 1f / area;
            // depth plane: z = z0 + A*(x-x0) + B*(y-y0)
            float A = ((z1 - z0) * (y2 - y0) - (z2 - z0) * (y1 - y0)) * inv;
            float B = ((x1 - x0) * (z2 - z0) - (x2 - x0) * (z1 - z0)) * inv;
            float zmin = z0 < z1 ? (z0 < z2 ? z0 : z2) : (z1 < z2 ? z1 : z2), zmax = z0 > z1 ? (z0 > z2 ? z0 : z2) : (z1 > z2 ? z1 : z2);
            float s = area > 0f ? 1f : -1f;
            // edge functions (>= 0 inside, with a hair of tolerance so as not to leave cracks between neighboring triangles)
            float e0a = (y1 - y0) * -s, e0b = (x1 - x0) * s, e0c = -(e0a * x0 + e0b * y0);
            float e1a = (y2 - y1) * -s, e1b = (x2 - x1) * s, e1c = -(e1a * x1 + e1b * y1);
            float e2a = (y0 - y2) * -s, e2b = (x0 - x2) * s, e2c = -(e2a * x2 + e2b * y2);
            // tolerance: "grasso" pixels of distance from the side (the edge function equals distance * side length)
            float E0 = -1e-4f, E1 = -1e-4f, E2 = -1e-4f;
            if (grasso > 0f)
            {
                // side length overestimated with |a|+|b| (no square roots)
                E0 -= grasso * ((e0a < 0f ? -e0a : e0a) + (e0b < 0f ? -e0b : e0b)); E1 -= grasso * ((e1a < 0f ? -e1a : e1a) + (e1b < 0f ? -e1b : e1b)); E2 -= grasso * ((e2a < 0f ? -e2a : e2a) + (e2b < 0f ? -e2b : e2b));
            }
            for (int y = iy0; y <= iy1; y++)
            {
                float fy = y + 0.5f;
                int riga = y * W;
                float w0 = e0a * (ix0 + 0.5f) + e0b * fy + e0c, w1 = e1a * (ix0 + 0.5f) + e1b * fy + e1c, w2 = e2a * (ix0 + 0.5f) + e2b * fy + e2c;
                float z = z0 + A * (ix0 + 0.5f - x0) + B * (fy - y0);
                for (int x = ix0; x <= ix1; x++)
                {
                    if (w0 >= E0 && w1 >= E1 && w2 >= E2)
                    {
                        float q = z < zmin ? zmin : (z > zmax ? zmax : z);
                        if (q < D[riga + x]) D[riga + x] = q;
                    }
                    w0 += e0a; w1 += e1a; w2 += e2a; z += A;
                }
            }
        }

        // maximum (or minimum) over a (2*rx+1) x (2*ry+1) window, in place on D; A and B are scratch buffers. Border: +inf.
        static void Filtro(float[] D, float[] A, float[] B, int W, int H, int rx, int ry, bool massimo)
        {
            // rows: D -> A
            if (rx > 0)
            {
                for (int y = 0; y < H; y++) Filtro1D(D, y * W, 1, W, rx, massimo, A, B);
            }
            if (ry > 0)
            {
                for (int x = 0; x < W; x++) Filtro1D(D, x, W, H, ry, massimo, A, B);
            }
        }

        // van Herk / Gil-Werman: 3 comparisons per element, whatever the radius. Outside the array it is +inf.
        static void Filtro1D(float[] D, int o, int passo, int n, int R, bool massimo, float[] G, float[] Hh)
        {
            int w = 2 * R + 1;
            if (n < w) { return; }
            // G[i]: extreme from the start of the block up to i; Hh[i]: from i to the end of the block
            for (int i = 0; i < n; i++)
            {
                float a = D[o + i * passo];
                if (i % w == 0) G[i] = a; else { float q = G[i - 1]; G[i] = massimo ? (a > q ? a : q) : (a < q ? a : q); }
            }
            for (int i = n - 1; i >= 0; i--)
            {
                float a = D[o + i * passo];
                if (i == n - 1 || (i + 1) % w == 0) Hh[i] = a; else { float q = Hh[i + 1]; Hh[i] = massimo ? (a > q ? a : q) : (a < q ? a : q); }
            }
            for (int i = 0; i < n; i++)
            {
                float r;
                if (i < R || i >= n - R) r = massimo ? float.PositiveInfinity : (i < R ? G[Math.Min(i + R, n - 1)] : Hh[i - R]);
                else { float a = Hh[i - R], b = G[i + R]; r = massimo ? (a > b ? a : b) : (a < b ? a : b); }
                D[o + i * passo] = r;
            }
        }

        // ------------------------------------------------------------------ step 1: voxels hidden from every direction
        // Returns, on grid g, the voxels that none of the K directions reaches (whole: the entire voxel footprint
        // must be behind an occluder). "Superficie" is not needed: a voxel inside a solid wall is interior too.
        public static bool[] InternoVisibile(Grid g, float[] vx, float[] vy, float[] vz, int[] tri, int ntri, Vis v)
        {
            int NX = g.nx, NY = g.ny, NZ = g.nz, N = NX * NY * NZ;
            Riserva(v, g, vx.Length);
            Utili(v, vx, vy, vz, tri, ntri);
            int[] att = new int[N]; int na = 0;      // voxels still to follow (seen fewer than 3 times): x | z << 8 | y << 16
            for (int y = 0; y < NY; y++) for (int z = 0; z < NZ; z++) for (int x = 0; x < NX; x++) att[na++] = x | (z << 8) | (y << 16);
            // for each voxel: how many directions see it (up to 3) and the first two (direction, distance traveled inside)
            byte[] visto = new byte[N];
            int[] ed = new int[2 * N]; float[] ep = new float[2 * N];
            v.nd = 0; for (int i = 0; i < v.perLivello.Length; i++) v.perLivello[i] = 0;
            for (int k = 0; k < v.direzioni; k++) { double x, y, z; Direzione(k, v.direzioni, out x, out y, out z); AggiungiDir(v, x, y, z, 0); }
            double sinMax = Math.Sin(v.elevMax * Math.PI / 180.0), sinSu = Math.Sin(v.elevSu * Math.PI / 180.0);
            float[] D = v.D, C = v.C, M = v.M;
            double[] o = new double[3], d = new double[3];
            float[] vb = new float[6];
            double bx1 = g.mnx + g.dx * NX, by1 = g.mny + g.dy * NY, bz1 = g.mnz + g.dz * NZ;
            bool[] segnata = new bool[v.direzioniMax + 8];
            System.Diagnostics.Stopwatch sw = new System.Diagnostics.Stopwatch();
            int fatto = 0;
            for (int livello = 0; livello <= v.livelliMax && fatto < v.nd && na > 0; livello++)
            {
                int primo = fatto, ultimo = v.nd;
                for (int k = primo; k < ultimo && na > 0; k++)
                {
                    double dx = v.dir[k * 3], dy = v.dir[k * 3 + 1], dz = v.dir[k * 3 + 2];
                    if (-dy > sinMax + 1e-9 || dy > sinSu + 1e-9) continue;       // view steeper than allowed
                    sw.Reset(); sw.Start();
                    Mappa(v, g, vx, vy, vz, tri, ntri, dx, dy, dz);
                    v.msMappa += sw.Elapsed.TotalMilliseconds; sw.Reset(); sw.Start();
                    float p = v.p; double ip = 1.0 / p;
                    int W = v.W, H = v.H;
                    Array.Copy(D, C, W * H);
                    // voxel footprint in the map (rectangle that contains it) and half thickness along the direction
                    double hr = 0.5 * (Math.Abs(v.rx) * g.dx + Math.Abs(v.ry) * g.dy + Math.Abs(v.rz) * g.dz);
                    double hu = 0.5 * (Math.Abs(v.ux) * g.dx + Math.Abs(v.uy) * g.dy + Math.Abs(v.uz) * g.dz);
                    double hd = 0.5 * (Math.Abs(dx) * g.dx + Math.Abs(dy) * g.dy + Math.Abs(dz) * g.dz);
                    int ra = (int)Math.Ceiling(hr * ip) + v.margine, rb = (int)Math.Ceiling(hu * ip) + v.margine;
                    Filtro(D, v.A, v.B, W, H, ra, rb, true);
                    v.msFiltro += sw.Elapsed.TotalMilliseconds; sw.Reset(); sw.Start();
                    bool minimoPronto = false;
                    // voxel center (0,0,0) and steps
                    double c0x = g.mnx + 0.5 * g.dx, c0y = g.mny + 0.5 * g.dy, c0z = g.mnz + 0.5 * g.dz;
                    float bR = (float)((c0x * v.rx + c0y * v.ry + c0z * v.rz - v.r0) * ip), bU = (float)((c0x * v.ux + c0y * v.uy + c0z * v.uz - v.u0) * ip);
                    float bD = (float)(c0x * dx + c0y * dy + c0z * dz - hd - 1e-3);
                    float rX = (float)(v.rx * g.dx * ip), rY = (float)(v.ry * g.dy * ip), rZ = (float)(v.rz * g.dz * ip);
                    float uX = (float)(v.ux * g.dx * ip), uY = (float)(v.uy * g.dy * ip), uZ = (float)(v.uz * g.dz * ip);
                    float dX = (float)(dx * g.dx), dY = (float)(dy * g.dy), dZ = (float)(dz * g.dz);
                    float hrp = (float)(hr * ip) + v.margine, hup = (float)(hu * ip) + v.margine;
                    d[0] = dx; d[1] = dy; d[2] = dz;
                    int m = 0;
                    for (int i = 0; i < na; i++)
                    {
                        int q = att[i];
                        int x = q & 255, z = (q >> 8) & 255, y = q >> 16;
                        float fx = bR + x * rX + y * rY + z * rZ, fy = bU + x * uX + y * uY + z * uZ;
                        float zv = bD + x * dX + y * dY + z * dZ;          // closest point of the voxel
                        if (D[(int)fy * W + (int)fx] <= zv) { att[m++] = q; continue; }   // the whole rectangle is covered: hidden
                        // exact test: the lines (pixel centers) that REALLY cross the voxel
                        v.esatti++;
                        int ix0 = (int)Math.Ceiling(fx - hrp - 0.5f), ix1 = (int)Math.Floor(fx + hrp - 0.5f);
                        int iy0 = (int)Math.Ceiling(fy - hup - 0.5f), iy1 = (int)Math.Floor(fy + hup - 0.5f);
                        int dove = -1;
                        bool pronto = false;
                        for (int py = iy0; py <= iy1 && dove < 0; py++)
                        {
                            int riga = py * W;
                            for (int px = ix0; px <= ix1; px++)
                            {
                                float zo = C[riga + px];
                                if (zo <= zv) continue;
                                if (!pronto)
                                {
                                    vb[0] = g.mnx + x * g.dx; vb[1] = g.mny + y * g.dy; vb[2] = g.mnz + z * g.dz;
                                    vb[3] = vb[0] + g.dx; vb[4] = vb[1] + g.dy; vb[5] = vb[2] + g.dz; pronto = true;
                                }
                                double pr = v.r0 + (px + 0.5) * p, pu = v.u0 + (py + 0.5) * p;
                                o[0] = pr * v.rx + pu * v.ux; o[1] = pr * v.ry + pu * v.uy; o[2] = pr * v.rz + pu * v.uz;
                                double t0, t1;
                                if (!RettaScatola(vb, 0, o, d, out t0, out t1)) continue;
                                if (zo > t0 + 1e-3) { dove = riga + px; break; }
                            }
                        }
                        if (dove < 0) { att[m++] = q; continue; }
                        // seen from this direction: recorded (direction, distance traveled INSIDE the building before arriving here)
                        int iv = (y * NZ + z) * NX + x;
                        int quanti = visto[iv];
                        // beam at least 2 x 2 pixels wide? Blades of light passing through a thin crack still
                        // "see" the voxel, but they do not deserve refining the directions.
                        bool largo = false;
                        if (quanti < 2)
                        {
                            for (int qy = -1; qy <= 0 && !largo; qy++)
                                for (int qx = -1; qx <= 0 && !largo; qx++)
                                {
                                    int b0 = dove + qy * W + qx;
                                    if (C[b0] > zv && C[b0 + 1] > zv && C[b0 + W] > zv && C[b0 + W + 1] > zv) largo = true;
                                }
                            if (!largo) { ed[2 * iv + quanti] = k; ep[2 * iv + quanti] = 0f; }
                        }
                        if (largo)
                        {
                            if (!minimoPronto)
                            {
                                Array.Copy(C, M, W * H);
                                int rm = (int)Math.Ceiling(v.raggioApertura * ip);
                                Filtro(M, v.A, v.B, W, H, rm, rm, false);
                                minimoPronto = true;
                            }
                            // from the edge of the bbox to the voxel, along the line
                            double cx = g.mnx + (x + 0.5) * g.dx, cy = g.mny + (y + 0.5) * g.dy, cz = g.mnz + (z + 0.5) * g.dz;
                            double strada = 1e30, s1;
                            if (dx > 1e-9) { s1 = (cx - g.mnx) / dx; if (s1 < strada) strada = s1; } else if (dx < -1e-9) { s1 = (cx - bx1) / dx; if (s1 < strada) strada = s1; }
                            if (dy > 1e-9) { s1 = (cy - g.mny) / dy; if (s1 < strada) strada = s1; } else if (dy < -1e-9) { s1 = (cy - by1) / dy; if (s1 < strada) strada = s1; }
                            if (dz > 1e-9) { s1 = (cz - g.mnz) / dz; if (s1 < strada) strada = s1; } else if (dz < -1e-9) { s1 = (cz - bz1) / dz; if (s1 < strada) strada = s1; }
                            // or from the first occluder near the line (the edge of the opening)
                            double zc = zv + hd;
                            double daBordo = zc - M[dove];
                            if (daBordo < strada) strada = daBordo;
                            ed[2 * iv + quanti] = k; ep[2 * iv + quanti] = (float)strada;
                        }
                        visto[iv] = (byte)(quanti + 1);
                        if (quanti + 1 < 3) att[m++] = q;
                    }
                    na = m;
                    v.msVoxel += sw.Elapsed.TotalMilliseconds;
                }
                fatto = ultimo;
                if (livello == v.livelliMax) break;
                // directions of this level that "discovered" voxels seen rarely (1 or 2 times) and deep inside:
                // there the beam is narrower than the step between directions, so deeper ones get lost. It is refined.
                double passoL = PassoAngolo(v, livello);
                for (int k = primo; k < ultimo; k++) segnata[k] = false;
                for (int i = 0; i < na; i++)
                {
                    int q = att[i];
                    int iv = ((q >> 16) * NZ + ((q >> 8) & 255)) * NX + (q & 255);
                    int quanti = visto[iv];
                    for (int e = 0; e < quanti && e < 2; e++)
                    {
                        int k = ed[2 * iv + e];
                        if (k >= primo && k < ultimo && ep[2 * iv + e] * passoL > v.aperturaMin) segnata[k] = true;
                    }
                }
                for (int k = primo; k < ultimo; k++) if (segnata[k]) Figlie(v, k);
            }
            bool[] dentro = new bool[N];
            for (int i = 0; i < N; i++) dentro[i] = visto[i] == 0;
            return dentro;
        }

        // ------------------------------------------------------------------ step 2: verification of the boxes
        // nucleo: boxes made only of hidden voxels; cresciute: the same after Cresci (same order).
        // For every direction and every line (pixel center) entering a grown box with no occluder in front:
        // the grown faces crossed by the visible stretch return to the core position. If the visible stretch
        // touches the core itself the box is discarded. Returns the final boxes.
        public static float[] Verifica(float[] nucleo, float[] cresciute, Grid g, float[] vx, float[] vy, float[] vz, int[] tri, int ntri, Vis v, out int tornate, out int scartate)
        {
            int nb = nucleo.Length / 6;
            tornate = 0; scartate = 0;
            if (nb == 0) return nucleo;
            Riserva(v, g, vx.Length);
            Utili(v, vx, vy, vz, tri, ntri);
            int[] facce = new int[nb];       // bit a: minimum side of axis a; bit 3+a: maximum side
            bool[] morta = new bool[nb];
            // the same directions as step 1 (including the added ones); without step 1, the base ones
            if (v.nd == 0) for (int k = 0; k < v.direzioni; k++) { double x, y, z; Direzione(k, v.direzioni, out x, out y, out z); AggiungiDir(v, x, y, z, 0); }
            int K = v.nd;
            double sinMax = Math.Sin(v.elevMax * Math.PI / 180.0), sinSu = Math.Sin(v.elevSu * Math.PI / 180.0);
            float[] D = v.D;
            double[] o = new double[3], d = new double[3];
            const double TOL = 0.01;
            for (int k = 0; k < K; k++)
            {
                double dx = v.dir[k * 3], dy = v.dir[k * 3 + 1], dz = v.dir[k * 3 + 2];
                if (-dy > sinMax + 1e-9 || dy > sinSu + 1e-9) continue;
                Mappa(v, g, vx, vy, vz, tri, ntri, dx, dy, dz);
                double p = v.p, ip = 1.0 / p; int W = v.W, H = v.H;
                d[0] = dx; d[1] = dy; d[2] = dz;
                for (int b = 0; b < nb; b++)
                {
                    if (morta[b]) continue;
                    int bo = b * 6;
                    // pixel rectangle containing the projection of the grown box
                    double rmin = 1e30, rmax = -1e30, umin = 1e30, umax = -1e30, zvicino = 1e30;
                    for (int c = 0; c < 8; c++)
                    {
                        double X = cresciute[bo + ((c & 1) != 0 ? 3 : 0)], Y = cresciute[bo + 1 + ((c & 2) != 0 ? 3 : 0)], Z = cresciute[bo + 2 + ((c & 4) != 0 ? 3 : 0)];
                        double r = X * v.rx + Y * v.ry + Z * v.rz, u = X * v.ux + Y * v.uy + Z * v.uz;
                        double zz = X * dx + Y * dy + Z * dz; if (zz < zvicino) zvicino = zz;
                        if (r < rmin) rmin = r; if (r > rmax) rmax = r; if (u < umin) umin = u; if (u > umax) umax = u;
                    }
                    int ix0 = Math.Max(0, (int)Math.Floor((rmin - v.r0) * ip)), ix1 = Math.Min(W - 1, (int)Math.Ceiling((rmax - v.r0) * ip));
                    int iy0 = Math.Max(0, (int)Math.Floor((umin - v.u0) * ip)), iy1 = Math.Min(H - 1, (int)Math.Ceiling((umax - v.u0) * ip));
                    for (int y = iy0; y <= iy1 && !morta[b]; y++)
                        for (int x = ix0; x <= ix1; x++)
                        {
                            float zo = D[y * W + x];
                            if (zo <= zvicino) continue;                     // occluder in front of the whole box
                            // line: point with depth 0 = r*(...)+u*(...)
                            double pr = v.r0 + (x + 0.5) * p, pu = v.u0 + (y + 0.5) * p;
                            o[0] = pr * v.rx + pu * v.ux; o[1] = pr * v.ry + pu * v.uy; o[2] = pr * v.rz + pu * v.uz;
                            double t0, t1;
                            if (!RettaScatola(cresciute, bo, o, d, out t0, out t1)) continue;
                            if (zo <= t0 + TOL) continue;                    // occluder in front: hidden
                            double fine = Math.Min(t1, zo);                  // visible stretch [t0, end]
                            double c0, c1;
                            if (RettaScatola(nucleo, bo, o, d, out c0, out c1) && c0 < Math.Min(c1, zo) - TOL) { morta[b] = true; break; }
                            for (int a = 0; a < 3; a++)
                            {
                                double q0 = o[a] + t0 * d[a], q1 = o[a] + fine * d[a];
                                double lo = q0 < q1 ? q0 : q1, hi = q0 < q1 ? q1 : q0;
                                if (lo < nucleo[bo + a] - 1e-4) facce[b] |= 1 << a;
                                if (hi > nucleo[bo + 3 + a] + 1e-4) facce[b] |= 8 << a;
                            }
                        }
                }
            }
            List<float> r2 = new List<float>();
            for (int b = 0; b < nb; b++)
            {
                if (morta[b]) { scartate++; continue; }
                int bo = b * 6;
                for (int a = 0; a < 3; a++)
                {
                    bool cresciuta = cresciute[bo + a] < nucleo[bo + a] - 1e-4f;
                    if ((facce[b] & (1 << a)) != 0) { r2.Add(nucleo[bo + a]); if (cresciuta) tornate++; } else r2.Add(cresciute[bo + a]);
                }
                for (int a = 0; a < 3; a++)
                {
                    bool cresciuta = cresciute[bo + 3 + a] > nucleo[bo + 3 + a] + 1e-4f;
                    if ((facce[b] & (8 << a)) != 0) { r2.Add(nucleo[bo + 3 + a]); if (cresciuta) tornate++; } else r2.Add(cresciute[bo + 3 + a]);
                }
            }
            return r2.ToArray();
        }

        static bool RettaScatola(float[] s, int b, double[] o, double[] d, out double t0, out double t1)
        {
            t0 = -1e30; t1 = 1e30;
            for (int a = 0; a < 3; a++)
            {
                double lo = s[b + a], hi = s[b + 3 + a];
                if (Math.Abs(d[a]) < 1e-12) { if (o[a] < lo || o[a] > hi) return false; continue; }
                double a0 = (lo - o[a]) / d[a], a1 = (hi - o[a]) / d[a];
                if (a0 > a1) { double q = a0; a0 = a1; a1 = q; }
                if (a0 > t0) t0 = a0; if (a1 < t1) t1 = a1;
                if (t0 >= t1) return false;
            }
            return true;
        }

        // ------------------------------------------------------------------ boxes: each time the one that covers most
        // Repeatedly picks the box made only of interior voxels that covers the most SCREEN, removes it and starts again.
        // [revision 24] Before, the choice was by maximum volume; for hiding, what counts is the surface the camera sees.
        // The camera of the game (and of camera mods) can look from almost any angle: no privileged
        // view. Seen from an arbitrary direction, a w x l x h box covers on average on screen a quarter
        // of its surface (Cauchy's theorem; it holds equally for directions from above only): the criterion is therefore
        //   w l + w h + l h
        // A tall narrow box is now worth what it should (before it lost against a squat one of the same volume).
        // It stops when the next one covers less than 3% of the first (surface decreases more slowly than volume:
        // with the previous 1%, on volume, the limit was similar).
        public static float[] ScatoleMassime(Grid g, bool[] dentro, float altezzaMin, int quante) { return ScatoleMassime(g, dentro, altezzaMin, quante, 4f); }

        // [revision 9] areaMinima = minimum footprint of a box in square meters (4 for buildings; thin walls
        // made with Procedural Objects have a smaller footprint)
        public static float[] ScatoleMassime(Grid g, bool[] dentro, float altezzaMin, int quante, float areaMinima)
        {
            int NX = g.nx, NY = g.ny, NZ = g.nz, NXZ = NX * NZ;
            bool[] d = (bool[])dentro.Clone();
            short[] su = new short[NX * NY * NZ];          // consecutive interior voxels from here upward
            int[] alt = new int[NX], pila = new int[NX + 1];
            int[] conta = new int[NY];
            int[] livelli = new int[NY]; int[] hs = new int[NY + 1]; int[] isto = new int[NY + 2];
            List<float> r = new List<float>();
            int hMin = Math.Max(1, (int)Math.Ceiling(altezzaMin / g.dy - 1e-3));
            int areaMin = Math.Max(1, (int)Math.Ceiling(areaMinima / (g.dx * g.dz) - 1e-3));
            double primo = 0;
            for (int giro = 0; giro < quante; giro++)
            {
                for (int k = 0; k < NXZ; k++)
                {
                    int run = 0;
                    for (int y = NY - 1; y >= 0; y--) { int i = y * NXZ + k; run = d[i] ? run + 1 : 0; su[i] = (short)run; }
                }
                // starting levels: those where the most columns begin (at most 16)
                int nl = 0;
                for (int y = 0; y < NY; y++)
                {
                    int c = 0;
                    for (int k = 0; k < NXZ; k++) if (su[y * NXZ + k] >= hMin && (y == 0 || !d[(y - 1) * NXZ + k])) c++;
                    conta[y] = c; if (c > 0) livelli[nl++] = y;
                }
                if (nl > 16)
                {
                    Array.Sort(livelli, 0, nl, new ByCount(conta));
                    nl = 16;
                }
                double best = 0; int bx0 = 0, bx1 = 0, bz0 = 0, bz1 = 0, by0 = 0, bh = 0;
                for (int li = 0; li < nl; li++)
                {
                    int y0 = livelli[li], o = y0 * NXZ;
                    // candidate heights: the distinct values present (at most 10, taken at regular intervals)
                    for (int i = 0; i <= NY + 1; i++) isto[i] = 0;
                    for (int k = 0; k < NXZ; k++) isto[su[o + k]]++;
                    int nh = 0;
                    for (int h = NY - y0; h >= hMin; h--) if (isto[h] > 0) hs[nh++] = h;
                    int passo = nh > 10 ? (nh + 9) / 10 : 1;
                    for (int hi = 0; hi < nh; hi += passo)
                    {
                        int H = hs[hi == 0 ? 0 : Math.Min(nh - 1, hi)];
                        if (hi + passo >= nh) H = hs[nh - 1];
                        // largest rectangle in the mask on >= H (histogram + stack)
                        for (int x = 0; x < NX; x++) alt[x] = 0;
                        for (int z = 0; z < NZ; z++)
                        {
                            int oz = o + z * NX;
                            for (int x = 0; x < NX; x++) alt[x] = su[oz + x] >= H ? alt[x] + 1 : 0;
                            int sp = 0;
                            for (int x = 0; x <= NX; x++)
                            {
                                int cur = x < NX ? alt[x] : 0;
                                while (sp > 0 && alt[pila[sp - 1]] >= cur)
                                {
                                    int hh = alt[pila[--sp]];
                                    int sx = sp > 0 ? pila[sp - 1] + 1 : 0;
                                    int larg = x - sx;
                                    if (hh * larg >= areaMin)
                                    {
                                        double wl = (double)larg * g.dx, ll = (double)hh * g.dz, hl = (double)H * g.dy;
                                        double vis = wl * ll + wl * hl + ll * hl;
                                        if (vis > best) { best = vis; bx0 = sx; bx1 = x - 1; bz1 = z; bz0 = z - hh + 1; by0 = y0; bh = H; }
                                    }
                                }
                                pila[sp++] = x;
                            }
                        }
                    }
                }
                if (best <= 0) break;
                if (giro == 0) primo = best; else if (best < 0.03 * primo) break;      // crumbs
                for (int y = by0; y < by0 + bh; y++) for (int z = bz0; z <= bz1; z++) for (int x = bx0; x <= bx1; x++) d[(y * NZ + z) * NX + x] = false;
                r.Add(g.mnx + bx0 * g.dx); r.Add(g.mny + by0 * g.dy); r.Add(g.mnz + bz0 * g.dz);
                r.Add(g.mnx + (bx1 + 1) * g.dx); r.Add(g.mny + (by0 + bh) * g.dy); r.Add(g.mnz + (bz1 + 1) * g.dz);
            }
            return r.ToArray();
        }

        sealed class ByCount : IComparer<int>
        {
            readonly int[] c; public ByCount(int[] c) { this.c = c; }
            public int Compare(int a, int b) { return c[b] != c[a] ? c[b].CompareTo(c[a]) : a.CompareTo(b); }
        }





    }
}
