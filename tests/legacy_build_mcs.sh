#!/bin/sh
# Compiles against the GAME's libraries (mscorlib 2.0): with those of Mono 4.x the game does not load the mod (TypeLoadException)
# [revision 23] three assemblies: MoreFPS (no reference to PO or IMT), MoreFPS.PO and MoreFPS.IMT (integrations),
# these two placed INSIDE MoreFPS.dll as resources and loaded only if PO / IMT are present.
set -e
cd "$(dirname "$0")"
M=/mnt/user-data/uploads/Managed
BASE="-nostdlib -noconfig -r:$M/mscorlib.dll -r:$M/System.dll -r:$M/System.Core.dll -target:library -optimize+ -nowarn:0618,0414,0219,0169,0649 -r:../il/Assembly-CSharp.dll -r:../il/ColossalManaged.dll -r:../il/ICities.dll -r:../il/UnityEngine.dll"
CORE="Culling.cs Occlusione.cs OccCore.cs OmbraSuolo.cs Inquadratura.cs Pannello.cs"
mkdir -p obj
# 1) core without resources, only to compile the integrations
mcs $BASE -out:obj/MoreFPS.dll $CORE
# 2) integrations
mcs $BASE -r:obj/MoreFPS.dll -r:../po/ProceduralObjects.dll -r:../po/Assembly-CSharp-firstpass.dll -out:obj/MoreFPS.PO.dll PoCull.cs
mcs $BASE -r:obj/MoreFPS.dll -r:../imt/IntersectionMarkingTool.dll -r:../imt/IntersectionMarkingTool.API.dll -out:obj/MoreFPS.IMT.dll ImtCull.cs
# 3) final core with the integrations inside
mcs $BASE -resource:obj/MoreFPS.PO.dll,MoreFPS.PO.dll -resource:obj/MoreFPS.IMT.dll,MoreFPS.IMT.dll -out:MoreFPS.dll $CORE
