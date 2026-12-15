using System; using MoreFPS; using System.Diagnostics;
class P { static void Main(string[] a){
  int q=int.Parse(a[0]); var rnd=new Random(3);
  var g=OccMesh.NuovaGriglia(0,0,0,64,120,64); int NX=g.nx,NY=g.ny,NZ=g.nz; var d=new bool[NX*NY*NZ];
  for(int y=0;y<NY;y++)for(int z=0;z<NZ;z++)for(int x=0;x<NX;x++){ double u=(x-32+z-32)/1.4142, v=(x-z)/1.4142; if(Math.Abs(u)<32&&Math.Abs(v)<14&&y<100) d[(y*NZ+z)*NX+x]=true; }
  for(int i=0;i<20;i++){int x=rnd.Next(0,50),z=rnd.Next(0,50),h=rnd.Next(10,120); for(int y=0;y<h;y++)for(int zz=z;zz<z+12&&zz<NZ;zz++)for(int xx=x;xx<x+12&&xx<NX;xx++) d[(y*NZ+zz)*NX+xx]=true;}
  OccMesh.ScatoleMassime(g,d,2f,q); var sw=Stopwatch.StartNew(); float[] r=null; for(int i=0;i<3;i++) r=OccMesh.ScatoleMassime(g,d,2f,q);
  Console.WriteLine("boxes "+r.Length/6+"  ms per building "+(sw.Elapsed.TotalMilliseconds/3).ToString("0")); } }
