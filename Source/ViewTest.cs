// [revision 30] Faster "is it inside the view?" test. The game asks RenderManager.CameraInfo.Intersect for every tree,
// prop, building, road, intersection, vehicle and block it examines; each call copies the six planes of the camera by
// value up to six times (5-6 ms per frame in a heavy view, measured with VTune on 23/12/2026).
// Here the planes are prepared once per camera update: the shadow offset is already included, so each plane needs one
// sum. THE RESULT IS THE ONE OF THE GAME: when the value is closer to a border than the rounding error can explain
// ("margin"), or anything is not a normal number, the answer is Unsure and the original code runs.
// Main thread only, like the game's own method; no allocations.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace MoreFPS
{
    public static class ViewTest
    {
        const int Outside = 0, Inside = 1, Unsure = -1;
        // beyond this size the margin would no longer cover the rounding: the original code decides
        const float MAX_RADIUS = 4000f;

        // the camera data prepared below belong to this object; null = the original code always runs.
        // It is a public field because the changed Intersect reads it directly
        public static RenderManager.CameraInfo Ready;
        // [revision 39] off until Patch.CheckViewTest has verified that no other mod changes the code of the two Intersect methods
        public static bool Allowed;

        // six planes: normal, distance (shadow offset included) and absolute value of the normal
        static float ax, ay, az, ad, aux, auy, auz, ak;
        static float bx, by, bz, bd, bux, buy, buz, bk;
        static float cx, cy, cz, cd, cux, cuy, cuz, ck;
        static float dx, dy, dz, dd, dux, duy, duz, dk;
        static float ex, ey, ez, ed, eux, euy, euz, ek;
        static float fx, fy, fz, fd, fux, fuy, fuz, fk;
        // box around the view, shadow offset included
        static float minX, minY, minZ, maxX, maxY, maxZ;
        static float margin;

        // copies of the game's values, to notice a change made after the preparation (see Check)
        static Plane oA, oB, oC, oD, oE, oF;
        static Bounds oBounds;
        static Vector3 oShadow;

        // called right after the game has set the camera (RenderManager.UpdateCameraInfo)
        public static void Prepare(RenderManager.CameraInfo c)
        {
            Ready = null;
            if (c == null || !Allowed || !Settings.FastViewTest || !Settings.Enabled) return;
            oA = c.m_planeA; oB = c.m_planeB; oC = c.m_planeC; oD = c.m_planeD; oE = c.m_planeE; oF = c.m_planeF;
            oBounds = c.m_bounds; oShadow = c.m_shadowOffset;

            float m = 0f;
            ReadPlane(ref oA, ref m, out ax, out ay, out az, out ad, out aux, out auy, out auz, out ak);
            ReadPlane(ref oB, ref m, out bx, out by, out bz, out bd, out bux, out buy, out buz, out bk);
            ReadPlane(ref oC, ref m, out cx, out cy, out cz, out cd, out cux, out cuy, out cuz, out ck);
            ReadPlane(ref oD, ref m, out dx, out dy, out dz, out dd, out dux, out duy, out duz, out dk);
            ReadPlane(ref oE, ref m, out ex, out ey, out ez, out ed, out eux, out euy, out euz, out ek);
            ReadPlane(ref oF, ref m, out fx, out fy, out fz, out fd, out fux, out fuy, out fuz, out fk);

            // the object's box grows by the offset on one side: the same as moving the opposite side of the view
            Vector3 mn = oBounds.min, mx = oBounds.max;
            minX = mn.x - Mathf.Max(0f, oShadow.x); maxX = mx.x - Mathf.Min(0f, oShadow.x);
            minY = mn.y - Mathf.Max(0f, oShadow.y); maxY = mx.y - Mathf.Min(0f, oShadow.y);
            minZ = mn.z - Mathf.Max(0f, oShadow.z); maxZ = mx.z - Mathf.Min(0f, oShadow.z);

            // rounding: an upper limit of the sum of all terms that can appear (object inside the
            // box, largest radius) times 2e-6, i.e. more than thirty times the error of one single precision operation
            float p = Mathf.Max(Mathf.Max(Mathf.Max(Mathf.Abs(minX), Mathf.Abs(maxX)), Mathf.Max(Mathf.Abs(minY), Mathf.Abs(maxY))), Mathf.Max(Mathf.Abs(minZ), Mathf.Abs(maxZ)));
            float shadowDistance = Mathf.Abs(oShadow.x) + Mathf.Abs(oShadow.y) + Mathf.Abs(oShadow.z);
            margin = 0.001f + 2E-06f * (3f * p + m + 3f * shadowDistance + 4f * MAX_RADIUS);
            // a value that is not a number, or a view out of scale: the original code decides
            if (!(margin < 5f)) return;
            Ready = c;
        }

        static void ReadPlane(ref Plane g, ref float m, out float x, out float y, out float z, out float d, out float ux, out float uy, out float uz, out float k)
        {
            Vector3 n = g.normal;
            x = n.x; y = n.y; z = n.z;
            ux = Mathf.Abs(x); uy = Mathf.Abs(y); uz = Mathf.Abs(z);
            k = ux + uy + uz;
            d = g.distance + Mathf.Max(0f, x * oShadow.x) + Mathf.Max(0f, y * oShadow.y) + Mathf.Max(0f, z * oShadow.z);
            m += Mathf.Abs(g.distance);   // a sum: a distance that is not a number stays visible in the margin
            if (!(k < 2f)) m = float.NaN;   // normals are of length 1: at most 1.74
        }

        // before each manager draws: if another mod has changed the camera data after the game, they are prepared again.
        // A dozen comparisons, a few times per frame
        public static void Check(RenderManager.CameraInfo c)
        {
            if (Ready == null || (object)c != (object)Ready) return;
            if (IsSame(ref oA, ref c.m_planeA) && IsSame(ref oB, ref c.m_planeB) && IsSame(ref oC, ref c.m_planeC)
                && IsSame(ref oD, ref c.m_planeD) && IsSame(ref oE, ref c.m_planeE) && IsSame(ref oF, ref c.m_planeF)
                && IsSame(oBounds.center, c.m_bounds.center) && IsSame(oBounds.extents, c.m_bounds.extents)
                && IsSame(oShadow, c.m_shadowOffset)) return;
            Prepare(c);
        }

        static bool IsSame(ref Plane a, ref Plane b) { return a.distance == b.distance && IsSame(a.normal, b.normal); }
        // exact comparison (the == of Vector3 accepts small differences)
        static bool IsSame(Vector3 a, Vector3 b) { return a.x == b.x && a.y == b.y && a.z == b.z; }

        // object given as center and radius (the game uses the cube around the sphere)
        public static int TestSphere(ref Vector3 p, float r)
        {
            float x = p.x, y = p.y, z = p.z, m = margin;
            if (!(r <= MAX_RADIUS && r >= -MAX_RADIUS)) return Unsure;
            float s = r - m;
            if (!(x + s >= minX && x - s <= maxX && y + s >= minY && y - s <= maxY && z + s >= minZ && z - s <= maxZ))
            {
                s = r + m;
                return x + s < minX || x - s > maxX || y + s < minY || y - s > maxY || z + s < minZ || z - s > maxZ ? Outside : Unsure;
            }
            float v = ax * x + ay * y + az * z + ad + ak * r; if (!(v > m)) return v < -m ? Outside : Unsure;
            v = bx * x + by * y + bz * z + bd + bk * r; if (!(v > m)) return v < -m ? Outside : Unsure;
            v = cx * x + cy * y + cz * z + cd + ck * r; if (!(v > m)) return v < -m ? Outside : Unsure;
            v = dx * x + dy * y + dz * z + dd + dk * r; if (!(v > m)) return v < -m ? Outside : Unsure;
            v = ex * x + ey * y + ez * z + ed + ek * r; if (!(v > m)) return v < -m ? Outside : Unsure;
            v = fx * x + fy * y + fz * z + fd + fk * r; if (!(v > m)) return v < -m ? Outside : Unsure;
            return Inside;
        }

        // object given as a box
        public static int TestBox(ref Bounds b)
        {
            Vector3 c = b.center, e = b.extents;
            float x = c.x, y = c.y, z = c.z, m = margin, rx = e.x, ry = e.y, rz = e.z;
            if (!(rx <= MAX_RADIUS && ry <= MAX_RADIUS && rz <= MAX_RADIUS && rx >= -MAX_RADIUS && ry >= -MAX_RADIUS && rz >= -MAX_RADIUS)) return Unsure;
            float sx = rx - m, sy = ry - m, sz = rz - m;
            if (!(x + sx >= minX && x - sx <= maxX && y + sy >= minY && y - sy <= maxY && z + sz >= minZ && z - sz <= maxZ))
            {
                sx = rx + m; sy = ry + m; sz = rz + m;
                return x + sx < minX || x - sx > maxX || y + sy < minY || y - sy > maxY || z + sz < minZ || z - sz > maxZ ? Outside : Unsure;
            }
            float v = ax * x + ay * y + az * z + ad + aux * rx + auy * ry + auz * rz; if (!(v > m)) return v < -m ? Outside : Unsure;
            v = bx * x + by * y + bz * z + bd + bux * rx + buy * ry + buz * rz; if (!(v > m)) return v < -m ? Outside : Unsure;
            v = cx * x + cy * y + cz * z + cd + cux * rx + cuy * ry + cuz * rz; if (!(v > m)) return v < -m ? Outside : Unsure;
            v = dx * x + dy * y + dz * z + dd + dux * rx + duy * ry + duz * rz; if (!(v > m)) return v < -m ? Outside : Unsure;
            v = ex * x + ey * y + ez * z + ed + eux * rx + euy * ry + euz * rz; if (!(v > m)) return v < -m ? Outside : Unsure;
            v = fx * x + fy * y + fz * z + fd + fux * rx + fuy * ry + fuz * rz; if (!(v > m)) return v < -m ? Outside : Unsure;
            return Inside;
        }

        // the game's method is kept whole; only this is added at the beginning:
        //   if (this == Ready) { int r = TestSphere/TestBox(ref argument...); if (r >= 0) return r; }
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator il, MethodBase __originalMethod)
        {
            List<CodeInstruction> l = new List<CodeInstruction>(instructions);
            bool box = __originalMethod.GetParameters()[0].ParameterType == typeof(Bounds);
            MethodInfo testMethod = typeof(ViewTest).GetMethod(box ? "TestBox" : "TestSphere", BindingFlags.Public | BindingFlags.Static);
            Label original = il.DefineLabel();
            LocalBuilder r = il.DeclareLocal(typeof(int));
            List<CodeInstruction> n = new List<CodeInstruction>();
            n.Add(new CodeInstruction(OpCodes.Ldarg_0));
            n.Add(new CodeInstruction(OpCodes.Ldsfld, typeof(ViewTest).GetField("Ready", BindingFlags.Public | BindingFlags.Static)));
            n.Add(new CodeInstruction(OpCodes.Bne_Un, original));
            n.Add(new CodeInstruction(OpCodes.Ldarga_S, (byte)1));
            if (!box) n.Add(new CodeInstruction(OpCodes.Ldarg_2));
            n.Add(new CodeInstruction(OpCodes.Call, testMethod));
            n.Add(new CodeInstruction(OpCodes.Stloc, r));
            n.Add(new CodeInstruction(OpCodes.Ldloc, r));
            n.Add(new CodeInstruction(OpCodes.Ldc_I4_0));
            n.Add(new CodeInstruction(OpCodes.Blt, original));
            n.Add(new CodeInstruction(OpCodes.Ldloc, r));
            n.Add(new CodeInstruction(OpCodes.Ret));
            l[0].labels.Add(original);
            n.AddRange(l);
            return n;
        }
    }
}
