// Part that depends on Intersection Marking Tool: loaded only if IMT is present.
using System.Reflection;
using UnityEngine;

namespace MoreFPS
{
    public static class ImtCull
    {
        public static MethodInfo Metodo(string nome)
        {
            return typeof(ImtCull).GetMethod(nome, BindingFlags.Public | BindingFlags.Static);
        }

        // stripes, crosswalks, fillers
        public static bool PrefixDecal(ref IMT.Utilities.DecalData __instance, RenderManager.CameraInfo cameraInfo)
        {
            return Cull.ValutaDecalImt(cameraInfo, __instance.position, __instance.size);
        }

        // props placed along the lines (bollards, posts...)
        public static bool PrefixProp(RenderManager.CameraInfo cameraInfo, PropInfo info, ref IMT.Utilities.MarkingObjectItemData data)
        {
            Occlusion.Figli++;   // the shared postfix (Cull.Postfix) restores it
            bool ombra;
            bool vis = Cull.ValutaProp(cameraInfo, info, data.position, data.scale, 0f, true, out ombra);
            Cull.SenzaOmbra = vis && ombra;
            // [revision 7] shadow not already removed by the prop rule: ticket for the general rule
            if (Occlusion.OmbreAttive)
            {
                Occlusion.ombFig = 0;
                if (vis && !ombra && (object)info != null && !info.m_isDecal) Occlusion.OmbraProp(info, data.position, data.scale, true, true);
            }
            return vis;
        }

        // [revision 7] trees along the lines: only the small-shadow ticket (the drawing does not change)
        public static void PrefixAlberoOmbra(TreeInfo info, ref IMT.Utilities.MarkingObjectItemData data)
        {
            Occlusion.Figli++;   // [revision 28] drawn with Graphics.DrawMesh inside the segment: not part of a "lanes only" road
            if (Occlusion.OmbreAttive && (object)info != null) Occlusion.OmbraAlbero(info, data.position, data.scale, Occlusion.CAT_IMT);
        }

        public static void PostfixAlberoOmbra() { Occlusion.ombFig = 0; if (Occlusion.Figli > 0) Occlusion.Figli--; }
    }
}
