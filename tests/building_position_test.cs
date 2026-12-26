// [revision 36] Where the game draws a building grown on a lot deeper than its model. Runs the compiled mod:
// 1) Occlusion.PosDisegnata against the game's own Building.CalculateMeshPosition; 2) the depth buffer written by
// Occlusion.Edificio (with an older DLL, option "game", the building is put by hand where the game draws it).
// mcs building_position_test.cs; mono building_position_test.exe <Managed folder/> <MoreFPS.dll> no|game zero|shift out.bin
using System; using System.Reflection; using System.Runtime.Serialization; using System.Collections.Generic;
class P{ const BindingFlags A=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
static uint Hash(float[] d){uint h=2166136261;foreach(var f in d){h=(h^(uint)BitConverter.ToInt32(BitConverter.GetBytes(f),0))*16777619;}return h;}
static void Main(string[] a){ string M=a[0]; string dll=a[1]; bool game=a[2]=="game"; // game = place at the game's mesh position
 AppDomain.CurrentDomain.AssemblyResolve+=(s,e)=>{var n=new AssemblyName(e.Name).Name+".dll"; foreach(var d in new[]{M,System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(dll))+"/"}) if(System.IO.File.Exists(d+n)) return Assembly.LoadFrom(d+n); return null;};
 var asm=Assembly.LoadFrom(M+"Assembly-CSharp.dll"); var ue=Assembly.LoadFrom(M+"UnityEngine.dll"); var mod=Assembly.LoadFrom(dll);
 var tb=asm.GetType("Building"); var ti=asm.GetType("BuildingInfo"); var v3=ue.GetType("UnityEngine.Vector3"); var oc=mod.GetType("MoreFPS.Occlusion"); var toi=oc.GetNestedType("OccInfo",A); var lr=mod.GetType("MoreFPS.LocalRaster");
 MethodInfo mp=null; foreach(var m in tb.GetMethods(BindingFlags.Public|BindingFlags.Static)) if(m.Name=="CalculateMeshPosition"&&m.GetParameters().Length==4) mp=m;
 var ed=oc.GetMethod("Edificio",A); var pd=oc.GetMethod("PosDisegnata",A);
 Action<string,object> S=(n,v)=>{var f=oc.GetField(n,A); if(f==null) throw new Exception(n); f.SetValue(null,v);};
 var rnd=new Random(7); int W=512,H=288; float[] buf=new float[W*H]; for(int i=0;i<buf.Length;i++)buf[i]=float.MaxValue;
 var infos=(Array)oc.GetField("infoOcc",A).GetValue(null);
 S("jFocale",300f);S("jPianta",0.65f);S("jAltezza",0.65f);S("jFwdX",0f);S("jFwdY",0f);S("jFwdZ",1f);
 float t=2.4f; float[] vp=new float[16]; vp[0]=t*H/W; vp[5]=t; vp[14]=1; vp[7]=-40f*t; // camera at (0,40,0) looking +z
 int drawn=0; double maxd=0; bool shift=a[3]=="shift"; int nb=0;
 for(int i=0;i<4000;i++){ int cells=1+rnd.Next(4), lot=shift?cells+rnd.Next(5-cells):cells; bool front=rnd.Next(2)==0;
  object info=FormatterServices.GetUninitializedObject(ti); ti.GetField("m_cellLength").SetValue(info,cells); ti.GetField("m_expandFrontYard").SetValue(info,front); ti.GetField("m_minLodDistance").SetValue(info,300f);
  float hx=5+(float)rnd.NextDouble()*10,hz=cells*4f,hy=7+(float)rnd.NextDouble()*40; bool fb=rnd.Next(3)==0;
  object oi=Activator.CreateInstance(toi,true); Action<string,object> O=(n,v)=>toi.GetField(n,A).SetValue(oi,v);
  O("mnx",-hx);O("mny",0f);O("mnz",-hz);O("mxx",hx);O("mxy",hy);O("mxz",hz);O("lod",300f);O("info",info);O("fallback",fb);
  if(!fb){O("vicino",new float[]{-hx,0,-hz,hx,hy,hz,-hx*.5f,hy,-hz*.5f,hx*.5f,hy+3,hz*.5f});O("lontano",new float[]{-hx,0,-hz,hx,hy*.9f,hz});}
  infos.SetValue(oi,1);
  float x=(float)(rnd.NextDouble()-.5)*1500,y=(float)rnd.NextDouble()*20,z=(float)rnd.NextDouble()*2600; float ang=(float)(rnd.NextDouble()*6.2831853);
  object pos=Activator.CreateInstance(v3,new object[]{x,y,z}); object g=mp.Invoke(null,new object[]{info,pos,ang,lot});
  object b=Activator.CreateInstance(tb); tb.GetField("m_flags").SetValue(b,Enum.ToObject(tb.GetNestedType("Flags"),1|65536)); tb.GetField("m_infoIndex").SetValue(b,(ushort)1); tb.GetField("m_angle").SetValue(b,ang); tb.GetField("m_length").SetValue(b,(byte)lot);
  tb.GetField("m_position").SetValue(b,pos);
  if(pd!=null){ object q=pd.Invoke(null,new object[]{b,info}); foreach(var n in new[]{"x","y","z"}) maxd=Math.Max(maxd,Math.Abs((float)v3.GetField(n).GetValue(q)-(float)v3.GetField(n).GetValue(g))); }
  if(game){tb.GetField("m_position").SetValue(b,g);tb.GetField("m_length").SetValue(b,(byte)cells);}
  int k=(int)ed.Invoke(null,new object[]{b,vp,buf,W,H,Activator.CreateInstance(lr),new float[24],0f,40f,0f}); drawn+=k; if(k>0)nb++;
  }
 int filled=0; foreach(var f in buf) if(f<float.MaxValue) filled++;
 var o=new byte[buf.Length*4]; Buffer.BlockCopy(buf,0,o,0,o.Length); System.IO.File.WriteAllBytes(a[4],o);
 Console.WriteLine(System.IO.Path.GetFileName(dll)+" "+a[2]+" "+a[3]+": buildings "+nb+" boxes "+drawn+" pixels "+filled+" hash "+Hash(buf)+(pd!=null?" max difference from the game's position "+maxd+" m":""));
 } }
