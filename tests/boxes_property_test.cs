using System; using MoreFPS;
class V {
  static void Main(string[] a){
    int N=int.Parse(a[0]); var rnd=new Random(12345); int errors=0; long boxes=0; int maxB=0;
    for(int it=0; it<N; it++){
      // random grid size and spacing (voxels not always 1 m: big buildings get coarser voxels)
      float sx=rnd.Next(4,140), sy=rnd.Next(3,200), sz=rnd.Next(4,140);
      var g=OccMesh.NuovaGriglia(-sx/2,0,-sz/2,sx/2,sy,sz/2); int NX=g.nx,NY=g.ny,NZ=g.nz; var d=new bool[NX*NY*NZ];
      int kind=it%5;
      if(kind==0){ for(int i=0;i<d.Length;i++) d[i]=rnd.NextDouble()<0.6; }                      // noise
      else { int nb=rnd.Next(1,20); for(int b=0;b<nb;b++){ int x0=rnd.Next(NX),z0=rnd.Next(NZ),y0=kind==4?rnd.Next(NY):0; int x1=Math.Min(NX,x0+rnd.Next(1,NX+1)),z1=Math.Min(NZ,z0+rnd.Next(1,NZ+1)),y1=Math.Min(NY,y0+rnd.Next(1,NY+1));
             bool v = kind==3 ? rnd.NextDouble()<0.7 : true;
             for(int y=y0;y<y1;y++)for(int z=z0;z<z1;z++)for(int x=x0;x<x1;x++) d[(y*NZ+z)*NX+x]=v; } }
      if(kind==2) for(int i=0;i<d.Length;i++) if(rnd.NextDouble()<0.05) d[i]=false;              // holes
      float hMin = rnd.NextDouble()<0.5 ? 2f : 0.2f, aMin = hMin==2f ? 4f : 0.5f; int q=rnd.Next(1,33);
      float[] sc=OccMesh.ScatoleMassime(g,(bool[])d.Clone(),hMin,q,aMin);
      int nb2=sc.Length/6; boxes+=nb2; if(nb2>maxB) maxB=nb2;
      if(sc.Length%6!=0 || nb2>q){ errors++; Console.WriteLine("count/format "+it); continue; }
      var used=new bool[d.Length];
      for(int b=0;b<sc.Length;b+=6){
        int x0=(int)Math.Round((sc[b]-g.mnx)/g.dx), y0=(int)Math.Round((sc[b+1]-g.mny)/g.dy), z0=(int)Math.Round((sc[b+2]-g.mnz)/g.dz);
        int x1=(int)Math.Round((sc[b+3]-g.mnx)/g.dx), y1=(int)Math.Round((sc[b+4]-g.mny)/g.dy), z1=(int)Math.Round((sc[b+5]-g.mnz)/g.dz);
        bool bad = x0<0||y0<0||z0<0||x1>NX||y1>NY||z1>NZ||x1<=x0||y1<=y0||z1<=z0;
        if(!bad && (y1-y0)*g.dy < hMin-1e-3) { bad=true; Console.Write("[height] "); }
        if(!bad && (x1-x0)*g.dx*(z1-z0)*g.dz < aMin-1e-3) { bad=true; Console.Write("[area] "); }
        if(!bad) for(int y=y0;y<y1&&!bad;y++)for(int z=z0;z<z1&&!bad;z++)for(int x=x0;x<x1&&!bad;x++){ int i=(y*NZ+z)*NX+x; if(!d[i]){bad=true;Console.Write("[OUTSIDE INTERIOR] ");} else if(used[i]){bad=true;Console.Write("[overlap] ");} else used[i]=true; }
        if(bad){ errors++; Console.WriteLine("shape "+it+" box "+b/6); break; }
      }
    }
    Console.WriteLine("shapes "+N+", boxes checked "+boxes+", max boxes "+maxB+", ERRORS "+errors);
  } }
