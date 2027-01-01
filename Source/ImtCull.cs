// Part that depends on Intersection Marking Tool: loaded only if IMT is present.
using System.Reflection;
using UnityEngine;

namespace MoreFPS
{
    public static class ImtCull
    {
        public static MethodInfo FindMethod(string name)
        {
            return typeof(ImtCull).GetMethod(name, BindingFlags.Public | BindingFlags.Static);
        }

        // stripes, crosswalks, fillers
        public static bool PrefixDecal(ref IMT.Utilities.DecalData __instance, RenderManager.CameraInfo cameraInfo)
        {
            return Cull.EvaluateImtDecal(cameraInfo, __instance.position, __instance.size);
        }

        // props placed along the lines (bollards, posts...)
        public static bool PrefixProp(RenderManager.CameraInfo cameraInfo, PropInfo info, ref IMT.Utilities.MarkingObjectItemData data)
        {
            Occlusion.Children++;   // the shared postfix (Cull.Postfix) restores it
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

        // [revision 7] trees along the lines: only the small-shadow ticket (the drawing does not change)
        public static void PrefixTreeShadow(TreeInfo info, ref IMT.Utilities.MarkingObjectItemData data)
        {
            Occlusion.Children++;   // [revision 28] drawn with Graphics.DrawMesh inside the segment: not part of a "lanes only" road
            if (Occlusion.SmallShadowsActive && (object)info != null) Occlusion.TreeShadow(info, data.position, data.scale, Occlusion.CAT_IMT);
        }

        public static void PostfixTreeShadow() { Occlusion.childShadowTicket = 0; if (Occlusion.Children > 0) Occlusion.Children--; }
    }
}
