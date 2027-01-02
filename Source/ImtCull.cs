// Part that depends on Intersection Marking Tool: loaded only if IMT is present.
using System;
using System.Reflection;
using UnityEngine;

namespace MoreFPS
{
    // [revision 39] an error in our own checks never stops the draw: IMT draws the object, the finalizer gives the state back
    public static class ImtCull
    {
        // the copy of the main dll this one is tied to (checked when it is loaded)
        public static Assembly Core() { return typeof(Patch).Assembly; }

        public static MethodInfo FindMethod(string name)
        {
            return typeof(ImtCull).GetMethod(name, BindingFlags.Public | BindingFlags.Static);
        }

        // stripes, crosswalks, fillers
        public static bool PrefixDecal(ref IMT.Utilities.DecalData __instance, RenderManager.CameraInfo cameraInfo)
        {
            try { return Cull.EvaluateImtDecal(cameraInfo, __instance.position, __instance.size); }
            catch (Exception ex) { Loading.LogOnce("IMT markings", ex); return true; }
        }

        // props placed along the lines (bollards, posts...)
        public static bool PrefixProp(RenderManager.CameraInfo cameraInfo, PropInfo info, ref IMT.Utilities.MarkingObjectItemData data, out int __state)
        {
            __state = Occlusion.Children << 1 | 1;   // see Cull.Prefix
            Occlusion.Children++;
            try
            {
                bool shadow;
                bool visible = Cull.EvaluateProp(cameraInfo, info, data.position, data.scale, 0f, true, out shadow);
                Cull.NoShadow = visible && shadow;
                // [revision 7] shadow not already removed by the prop rule: ticket for the general rule
                if (Occlusion.SmallShadowsActive)
                {
                    Occlusion.childShadowTicket = 0;
                    if (visible && !shadow && (object)info != null && !info.m_isDecal) Occlusion.PropShadow(info, data.position, data.scale, true, true);
                }
                return visible;
            }
            catch (Exception ex) { Loading.LogOnce("IMT props", ex); Cull.NoShadow = false; Occlusion.childShadowTicket = 0; return true; }
        }

        // here and not in Cull: Harmony shares __state only between the patches of the same class
        public static void FinalizerProp(int __state) { if (__state != 0) Cull.End(__state >> 1); }

        // [revision 7] trees along the lines: only the small-shadow ticket (the drawing does not change)
        public static void PrefixTreeShadow(TreeInfo info, ref IMT.Utilities.MarkingObjectItemData data, out int __state)
        {
            __state = Occlusion.Children << 1 | 1;
            Occlusion.Children++;   // [revision 28] drawn with Graphics.DrawMesh inside the segment: not part of a "lanes only" road
            try { if (Occlusion.SmallShadowsActive && (object)info != null) Occlusion.TreeShadow(info, data.position, data.scale, Occlusion.CAT_IMT); }
            catch (Exception ex) { Loading.LogOnce("IMT trees", ex); Occlusion.childShadowTicket = 0; }
        }

        public static void FinalizerTreeShadow(int __state) { if (__state == 0) return; Occlusion.childShadowTicket = 0; Occlusion.Children = __state >> 1; }
    }
}
