// [revision 36] Every vertex the GAME places for random segments and intersections (its own CalculateCorner, UpdateBounds and
// PopulateGroupData) must lie inside the box the compiled mod tests. Copy the game's managed DLLs and MoreFPS.dll next to it (Mono):
// network_box_containment.exe <seed> same|mixed [angle spread]
using System;using System.Reflection;using System.Runtime.Serialization;using System.Collections.Generic;using ColossalFramework;using UnityEngine;
static class G{ const BindingFlags S=BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public,I=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
static System.Random r; static float F(double a,double b){return (float)(a+r.NextDouble()*(b-a));}
static T Vivo<T>() where T:UnityEngine.Object{T o=(T)FormatterServices.GetUninitializedObject(typeof(T));typeof(UnityEngine.Object).GetField("m_CachedPtr",I).SetValue(o,new IntPtr(1));return o;}
static void Pref(NetInfo[] p){var f=typeof(PrefabCollection<NetInfo>).GetField("m_simulationPrefabs",S);object l=f.GetValue(null)??Activator.CreateInstance(f.FieldType);var v=f.FieldType.GetGenericArguments()[0];var a=Array.CreateInstance(v,p.Length);for(int i=0;i<p.Length;i++){object x=FormatterServices.GetUninitializedObject(v);v.GetField("m_prefab",I).SetValue(x,p[i]);a.SetValue(x,i);}f.FieldType.GetField("m_buffer").SetValue(l,a);f.FieldType.GetField("m_size").SetValue(l,p.Length);f.SetValue(null,l);}
delegate Bounds NB(ushort id,Bounds b,NetInfo info,int idx,bool lim,out float sup); delegate Bounds SB(ushort seg,Bounds b,NetInfo info,int idx,out float sup,out float al,out float ra); delegate int PZ(ushort id,NetInfo info);
static SimulationManager SMX(){var m=Vivo<SimulationManager>();m.m_metaData=(SimulationMetaData)FormatterServices.GetUninitializedObject(typeof(SimulationMetaData));return m;}
static void Seg(ref NetNode n,int q,ushort g){switch(q){case 0:n.m_segment0=g;break;case 1:n.m_segment1=g;break;case 2:n.m_segment2=g;break;case 3:n.m_segment3=g;break;case 4:n.m_segment4=g;break;case 5:n.m_segment5=g;break;}}
static object LodOf(object lod,Vector3[] v){return null;}
static void Lod(object comb,Vector3[] v){ // m_key.m_mesh.m_data
 var k=comb.GetType().GetField("m_key",I);object key=k.GetValue(comb);var mf=key.GetType().GetField("m_mesh",I);object mv=mf.GetValue(key)??FormatterServices.GetUninitializedObject(mf.FieldType);
 var md=(RenderGroup.MeshData)FormatterServices.GetUninitializedObject(typeof(RenderGroup.MeshData));md.m_vertices=v;md.m_triangles=new int[]{0,1,2};md.m_normals=null;mv.GetType().GetField("m_data",I).SetValue(mv,md);mf.SetValue(key,mv);k.SetValue(comb,key);}
static void Main(string[] a){ r=new System.Random(int.Parse(a[0])); bool misti=a[1]=="mixed"; float ang=a.Length>2?float.Parse(a[2]):1f; const int K=16;
 var occ=typeof(MoreFPS.Occlusion);var tb=occ.GetNestedType("NetworkBounds",S|I);var lim=(Array)occ.GetField("limitiReti",S).GetValue(null);
 var ni=new NetInfo[K];var vert=new Vector3[K][];
 for(int i=0;i<K;i++){var n=ni[i]=Vivo<NetInfo>();n.m_halfWidth=F(2,18);n.m_minHeight=-F(0,3);n.m_maxHeight=F(1,6);n.m_segmentLength=64;n.m_minCornerOffset=F(0,14);n.m_maxTurnAngleCos=-1;n.m_clipSegmentEnds=r.Next(3)!=0;n.m_twistSegmentEnds=r.Next(6)==0;n.m_netLayers=1;n.m_prefabDataIndex=i;n.m_prefabDataLayer=0;n.m_maxPropDistance=500;
  var ai=Vivo<RoadAI>();ai.m_info=n;n.m_netAI=ai;n.m_class=Vivo<ItemClass>();n.m_class.m_service=ItemClass.Service.Road;n.m_class.m_layer=ItemClass.Layer.Default;
  float la=n.m_halfWidth*F(0.8,1.3),mi=-F(0,2),ma=F(0,1.5)+(r.Next(3)==0?F(2,8):0); var v=new List<Vector3>();for(int z=0;z<=8;z++)for(int x=0;x<=4;x++)for(int y=0;y<2;y++)v.Add(new Vector3(-la+2*la*x/4f,y==0?mi:ma,-32+8*z));vert[i]=v.ToArray();
  var nd=(NetInfo.Node)Activator.CreateInstance(typeof(NetInfo.Node));var sg=(NetInfo.Segment)Activator.CreateInstance(typeof(NetInfo.Segment));
  foreach(object[] p in new object[][]{new object[]{nd,typeof(NetInfo.Node)},new object[]{sg,typeof(NetInfo.Segment)}}){var f=((Type)p[1]).GetField("m_combinedLod",I);object c=FormatterServices.GetUninitializedObject(f.FieldType);Lod(c,vert[i]);f.SetValue(p[0],c);((Type)p[1]).GetField("m_layer",I).SetValue(p[0],0);}
  var VF=new DynamicFlags<NetInfo>(new ulong[4]);nd.m_nodeTagsRequired=VF;nd.m_nodeTagsForbidden=VF;n.m_netTags=VF;n.m_nodes=new[]{nd};n.m_segments=new[]{sg};n.m_requireSegmentRenderers=true;
  object l=Activator.CreateInstance(tb,true);foreach(object[] c in new object[][]{new object[]{"haMesh",true},new object[]{"meshMin",mi},new object[]{"meshMax",ma},new object[]{"meshLarg",la},new object[]{"distProp",500f}})tb.GetField((string)c[0],I).SetValue(l,c[1]);lim.SetValue(l,i);}
 Pref(ni);var nm=Vivo<NetManager>();nm.m_segments=new Array16<NetSegment>(36864u);nm.m_nodes=new Array16<NetNode>(32768u);nm.m_segmentGrid=new ushort[72900];nm.m_nodeGrid=new ushort[72900];typeof(Singleton<NetManager>).GetField("sInstance",S).SetValue(null,nm);
 typeof(Singleton<SimulationManager>).GetField("sInstance",S).SetValue(null,SMX()); 
 var sb=nm.m_segments.m_buffer;var nb=nm.m_nodes.m_buffer; int nn=1,ns=1; int stars=1500; var centri=new List<ushort>();for(int i=0;i<nb.Length;i++)nb[i].m_tags=new DynamicFlags<NetInfo>(new ulong[4]);
 for(int s=0;s<stars;s++){ ushort c=(ushort)nn++;centri.Add(c);var pc=new Vector3(F(-7000,7000),F(50,300),F(-7000,7000));int kb=r.Next(K);int arms=2+r.Next(4);double a0=F(0,6.28);
  nb[c].m_position=pc;nb[c].m_flags=NetNode.Flags.Created|(arms==2&&r.Next(2)==0?NetNode.Flags.Bend:NetNode.Flags.Junction);float best=-1;
  for(int q=0;q<arms;q++){ int k=misti?r.Next(K):kb;double an=a0+q*6.2831853/arms+(r.NextDouble()-0.5)*ang*2.5/arms;float len=F(24,96);float pend=F(-0.18,0.18);var d=new Vector3((float)Math.Cos(an),0,(float)Math.Sin(an));
   ushort e=(ushort)nn++;var pe=pc+d*len;pe.y+=pend*len;nb[e].m_position=pe;nb[e].m_flags=NetNode.Flags.Created|NetNode.Flags.End;nb[e].m_infoIndex=(ushort)k;
   ushort g=(ushort)ns++;sb[g].m_flags=NetSegment.Flags.Created;sb[g].m_infoIndex=(ushort)k;sb[g].m_startNode=c;sb[g].m_endNode=e;double cu=F(-0.5,0.5)*(r.Next(2));sb[g].m_startDirection=new Vector3((float)Math.Cos(an+cu),pend,(float)Math.Sin(an+cu));sb[g].m_endDirection=-new Vector3((float)Math.Cos(an-cu),pend,(float)Math.Sin(an-cu));sb[g].m_leftFenceInfoIndex=sb[g].m_rightFenceInfoIndex=65535;sb[g].m_treeInfoIndex=65535;sb[g].m_modifiedIndex=1;
   Seg(ref nb[c],q,g);Seg(ref nb[e],0,g);
   if(ni[k].m_halfWidth>best){best=ni[k].m_halfWidth;nb[c].m_infoIndex=(ushort)k;} } }
 for(ushort g=1;g<ns;g++)sb[g].UpdateBounds(g); for(ushort c=1;c<nn;c++)nb[c].UpdateBounds(c);
 var scN=(NB)Delegate.CreateDelegate(typeof(NB),occ.GetMethod("ScatolaNodo",S));var scS=(SB)Delegate.CreateDelegate(typeof(SB),occ.GetMethod("ScatolaSegmento",S));var pz=(PZ)Delegate.CreateDelegate(typeof(PZ),occ.GetMethod("PezziSegmento",S));
 var pezzi=(float[])occ.GetField("pezzi",S).GetValue(null);var kp=(float[])occ.GetField("kPezzi",S).GetValue(null);occ.GetField("skinsPresenti",S).SetValue(null,0);occ.GetField("frameCorrente",S).SetValue(null,5000);
 // segments: every vertex with the game's formula
 int sf=0;double sw=0;long sv=0; double occupa=0,occN=0;
 for(ushort g=1;g<ns;g++){int k=sb[g].m_infoIndex;var n=ni[k];float su,al,ra;Bounds b=scS(g,sb[g].m_bounds,n,k,out su,out al,out ra);int np=pz(g,n);if(np==0){Console.WriteLine("no pieces");continue;}
  float lato=Math.Max(0,(float)tb.GetField("meshLarg",I).GetValue(lim.GetValue(k))-n.m_halfWidth)*Math.Max(1f,kp[g])+0.3f;
  Vector3 sl,sr,el,er,dsl,dsr,del,der,a1,a2,b1,b2;bool s1,s2;sb[g].CalculateCorner(g,true,true,true,out sl,out dsl,out s1);sb[g].CalculateCorner(g,true,false,true,out el,out del,out s2);sb[g].CalculateCorner(g,true,true,false,out sr,out dsr,out s1);sb[g].CalculateCorner(g,true,false,false,out er,out der,out s2);
  NetSegment.CalculateMiddlePoints(sl,dsl,er,der,s1,s2,out a1,out a2);NetSegment.CalculateMiddlePoints(sr,dsr,el,del,s1,s2,out b1,out b2);
  double wm=0;foreach(var p in vert[k]){float t=p.z/64f+.5f,x=p.x*.5f/n.m_halfWidth+.5f;var L=Bz(sl,a1,a2,er,t);var R=Bz(sr,b1,b2,el,t);var w=L+(R-L)*x;w.y+=p.y;sv++;
   double best2=1e9;for(int i=0;i<np;i++){int o=g*24+i*6;float dx=w.x-pezzi[o],dz=w.z-pezzi[o+1];double u=Math.Abs(dx*pezzi[o+2]+dz*pezzi[o+3])-pezzi[o+4]-lato,v2=Math.Abs(-dx*pezzi[o+3]+dz*pezzi[o+2])-pezzi[o+5]-lato;best2=Math.Min(best2,Math.Max(u,v2));}
   best2=Math.Max(best2,Math.Max(b.min.y-w.y,w.y-b.max.y));wm=Math.Max(wm,best2);}
  if(wm>0.02){sf++;} sw=Math.Max(sw,wm);}
 Console.WriteLine("segments "+(ns-1)+" vertices "+sv+": segments with a vertex out of the tested box "+sf+", worst "+sw.ToString("0.00")+" m");
 int nf=0,nd2=0,ne=0,nfy=0;double nw=0;long nv=0;string er1="";var hist=new int[6];
 foreach(ushort c in centri){int k=nb[c].m_infoIndex;float su;Bounds b=scN(c,nb[c].m_bounds,ni[k],k,false,out su);
  var md=(RenderGroup.MeshData)FormatterServices.GetUninitializedObject(typeof(RenderGroup.MeshData));int M=40000;md.m_vertices=new Vector3[M];md.m_normals=new Vector3[M];md.m_tangents=new Vector4[M];md.m_uvs=new Vector2[M];md.m_uvs2=new Vector2[M];md.m_uvs3=new Vector2[M];md.m_uvs4=new Vector4[M];md.m_colors=new Color32[M];md.m_triangles=new int[M];
  int vi=0,ti=0;Vector3 mn=Vector3.one*1e6f,mx=-mn;float d1=0,d2=0;bool rs=false;
  try{nb[c].PopulateGroupData(c,0,0,0,ref vi,ref ti,Vector3.zero,md,ref mn,ref mx,ref d1,ref d2,ref rs);}catch(Exception e){ne++;if(er1=="")er1=e.ToString();}
  if(vi==0)continue;nd2++;double wm=0,wy=0;for(int i=0;i<vi;i++){var w=md.m_vertices[i];nv++;double y=Math.Max(b.min.y-w.y,w.y-b.max.y),h=Math.Max(Math.Max(b.min.x-w.x,w.x-b.max.x),Math.Max(b.min.z-w.z,w.z-b.max.z));wm=Math.Max(wm,Math.Max(y,h));wy=Math.Max(wy,y);}
  if(wm>0.02){nf++;if(wy>=wm)nfy++;hist[wm<0.1?0:wm<0.5?1:wm<1?2:wm<2?3:wm<5?4:5]++;} nw=Math.Max(nw,wm);}
 Console.WriteLine("nodes drawn "+nd2+" vertices "+nv+": nodes with a vertex out of the tested box "+nf+" (by height "+nfy+"), worst "+nw.ToString("0.00")+" m; <0.1 m "+hist[0]+", <0.5 "+hist[1]+", <1 "+hist[2]+", <2 "+hist[3]+", <5 "+hist[4]+", more "+hist[5]+"; exceptions "+ne+"\n"+er1);
}
static Vector3 Bz(Vector3 a,Vector3 b,Vector3 c,Vector3 d,float t){float u=1-t;return a*(u*u*u)+b*(3*t*u*u)+c*(3*t*t*u)+d*(t*t*t);} }
