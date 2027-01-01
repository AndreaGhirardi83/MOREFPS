// [revision 36] Rectangle of a building levelling up (Occlusion.AreaUnionConstructionSite) against the corners of the old model, the new model (also turned by
// 90 degrees on corner lots) and the scaffold, placed with the game's own Building.CalculateMeshPosition. Mono: <Managed folder/> <full path of MoreFPS.dll>
using System;using System.Reflection;using System.Runtime.Serialization;
class P{const BindingFlags A=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
static void Main(string[] a){Run(a);}
static void Run(string[] a){string M=a[0],dll=a[1];AppDomain.CurrentDomain.AssemblyResolve+=(s,e)=>{var n=new AssemblyName(e.Name).Name+".dll";foreach(var d in new[]{M,System.IO.Path.GetDirectoryName(dll)+"/"})if(System.IO.File.Exists(d+n))return Assembly.LoadFrom(d+n);return null;};T.Go(dll);}}
static class T{const BindingFlags A=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
class AI:PrivateBuildingAI{public BuildingInfo t;public override BuildingInfo GetUpgradeInfo(ushort i,ref Building b){return t;}}
static object New(Type t){return FormatterServices.GetUninitializedObject(t);}
public static void Go(string dll){var oc=Assembly.LoadFrom(dll).GetType("MoreFPS.Occlusion");var lb=oc.GetNestedType("BuildingBounds",A);
var tab=(Array)oc.GetField("buildingLimits",A).GetValue(null);if(tab==null){tab=Array.CreateInstance(lb,65536);oc.GetField("buildingLimits",A).SetValue(null,tab);}
var m=oc.GetMethod("AreaUnionConstructionSite",A);var rnd=new Random(3);int bad=0,n=200000;float worst=0;var g=new[]{"areaMinX","areaMinY","areaMinZ","areaMaxX","areaMaxY","areaMaxZ"};var f=new FieldInfo[6];for(int i=0;i<6;i++)f[i]=oc.GetField(g[i],A);
Func<double,double,float> R=(x,y)=>(float)(x+rnd.NextDouble()*(y-x));
var idx=typeof(PrefabInfo).GetField("m_prefabDataIndex",A);
BuildingInfo[] I=new BuildingInfo[2];object[] L=new object[2];
for(int j=0;j<2;j++){I[j]=(BuildingInfo)New(typeof(BuildingInfo));I[j].m_generatedInfo=(BuildingInfoGen)New(typeof(BuildingInfoGen));I[j].m_prefabDataIndex=j+1;L[j]=Activator.CreateInstance(lb,true);tab.SetValue(L[j],j+1);}
var ai=(AI)New(typeof(AI));ai.t=I[1];I[0].m_buildingAI=ai;
for(int k=0;k<n;k++){var b=new Building();b.m_width=(byte)rnd.Next(1,5);b.m_length=(byte)rnd.Next(1,5);b.m_angle=R(-7,7);b.m_position=new UnityEngine.Vector3(R(-5000,5000),R(0,300),R(-5000,5000));b.m_baseHeight=(byte)rnd.Next(0,20);b.m_flags=Building.Flags.Created|Building.Flags.Upgrading;
var mn=new UnityEngine.Vector3[2];var mx=new UnityEngine.Vector3[2];
for(int j=0;j<2;j++){I[j].m_cellWidth=b.m_width;I[j].m_cellLength=rnd.Next(1,5);I[j].m_expandFrontYard=rnd.Next(2)==0;float cx=R(-4,4),cz=R(-4,4),hx=R(2,18),hz=R(2,18),h=R(3,200);mn[j]=new UnityEngine.Vector3(cx-hx,R(-3,0),cz-hz);mx[j]=new UnityEngine.Vector3(cx+hx,h,cz+hz);I[j].m_size=new UnityEngine.Vector3(2*hx,h,2*hz);
lb.GetField("mn",A).SetValue(L[j],mn[j]);lb.GetField("mx",A).SetValue(L[j],mx[j]);}
for(int i=0;i<6;i++)f[i].SetValue(null,i<3?float.MaxValue:float.MinValue);
m.Invoke(null,new object[]{(ushort)1,b,I[0],L[0],0f});var q=new float[6];for(int i=0;i<6;i++)q[i]=(float)f[i].GetValue(null);
{var z=UnityEngine.Vector3.zero;z.z=-Building.CalculateLocalMeshOffset(I[1],b.m_length)+Building.CalculateLocalMeshOffset(I[0],b.m_length);var v3=UnityEngine.Vector3.Max(mx[1],mx[0]-z);var v4=UnityEngine.Vector3.Min(mn[1],mn[0]-z);var p=Building.CalculateMeshPosition(I[1],b.m_position,b.m_angle,b.m_length);double c=Math.Cos(b.m_angle),s=Math.Sin(b.m_angle);for(int v=0;v<4;v++){double lx=(v&1)!=0?v3.x+.5:v4.x-.5,lz=(v&2)!=0?v3.z+.5:v4.z-.5;double wx=p.x+lx*c-lz*s,wz=p.z+lx*s+lz*c;double o=Math.Max(Math.Max(q[0]-wx,wx-q[3]),Math.Max(q[2]-wz,wz-q[5]));if(o>0.01){bad++;if(o>worst)worst=(float)o;}}}
float H=Math.Max(mx[0].y,mx[1].y);float st=Math.Max(.5f,H/60f);float sc=(float)Math.Ceiling(H/st/6f)*6f*st;
for(int j=0;j<2;j++)for(int turn=(j==0?0:-1);turn<=(j==0?0:1);turn++){float an=b.m_angle+turn*(float)Math.PI/2;var p=Building.CalculateMeshPosition(I[j],b.m_position,an,turn==0?b.m_length:b.m_width);
double c=Math.Cos(an),s=Math.Sin(an);for(int v=0;v<4;v++){double lx=(v&1)!=0?mx[j].x+.5:mn[j].x-.5,lz=(v&2)!=0?mx[j].z+.5:mn[j].z-.5;double wx=p.x+lx*c-lz*s,wz=p.z+lx*s+lz*c;double o=Math.Max(Math.Max(q[0]-wx,wx-q[3]),Math.Max(q[2]-wz,wz-q[5]));o=Math.Max(o,Math.Max(p.y+sc-q[4],q[1]-(p.y-b.m_baseHeight)));if(o>0.01){bad++;if(o>worst)worst=(float)o;}}}}
Console.WriteLine("upgrading buildings "+n+": corners out of the rectangle "+bad+", worst "+worst+" m");}}
