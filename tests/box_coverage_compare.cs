using System; using System.Collections.Generic; using MoreFPS;
class T {
  static int NX,NY,NZ;
  static bool[] Grid0(out OccMesh.Grid g, int nx,int ny,int nz){ g=OccMesh.NewGrid(0,0,0,nx,ny,nz); NX=g.nx;NY=g.ny;NZ=g.nz; return new bool[NX*NY*NZ]; }
  static void Box(bool[] d,int x0,int y0,int z0,int x1,int y1,int z1,bool v=true){ for(int y=y0;y<y1;y++)for(int z=z0;z<z1;z++)for(int x=x0;x<x1;x++) if(x>=0&&x<NX&&y>=0&&y<NY&&z>=0&&z<NZ) d[(y*NZ+z)*NX+x]=v; }
  // screen coverage: project interior voxel centres and box volumes along view dir (elev 35, yaw k*15) onto a 0.5 m grid
  static double Cov(bool[] d, float[] sc, OccMesh.Grid g){
    double total=0; int nv=0;
    foreach(int eld in new[]{-30,-10,0,10,25,40,55,70,85}) for(int k=0;k<12;k++){ double yaw=k*30*Math.PI/180+eld*0.01, el=eld*Math.PI/180;
      double dx=Math.Cos(el)*Math.Cos(yaw), dy=-Math.Sin(el), dz=Math.Cos(el)*Math.Sin(yaw);
      // basis u,v perpendicular to dir
      double ux=-Math.Sin(yaw),uy=0,uz=Math.Cos(yaw); double vx=dy*uz-dz*uy, vy=dz*ux-dx*uz, vz=dx*uy-dy*ux;
      var A=new HashSet<long>(); var B=new HashSet<long>();
      Func<double,double,double,long> key=(x,y,z)=>{ long a=(long)Math.Floor((x*ux+y*uy+z*uz)*2), b=(long)Math.Floor((x*vx+y*vy+z*vz)*2); return a*100000+b; };
      for(int y=0;y<NY;y++)for(int z=0;z<NZ;z++)for(int x=0;x<NX;x++) if(d[(y*NZ+z)*NX+x]) for(int s=0;s<4;s++){ double ox=(s&1)*0.5+0.25, oz=((s>>1)&1)*0.5+0.25; A.Add(key(x+ox,y+0.5,z+oz)); A.Add(key(x+ox,y+0.25,z+oz)); A.Add(key(x+ox,y+0.75,z+oz)); }
      for(int i=0;i+5<sc.Length;i+=6) for(double y=sc[i+1]+0.25;y<sc[i+4];y+=0.5)for(double z=sc[i+2]+0.25;z<sc[i+5];z+=0.5)for(double x=sc[i]+0.25;x<sc[i+3];x+=0.5) B.Add(key(x,y,z));
      int inter=0; foreach(var b in B) if(A.Contains(b)) inter++;
      total+= (double)inter/A.Count; nv++; }
    return 100*total/nv; }
  static double VolCov(bool[] d,float[] sc){ int n=0; foreach(var b in d) if(b) n++; double v=0; for(int i=0;i+5<sc.Length;i+=6) v+=(sc[i+3]-sc[i])*(sc[i+4]-sc[i+1])*(sc[i+5]-sc[i+2]); return 100*v/n; }
  static void Run(string name, bool[] d, OccMesh.Grid g, int maxBoxes){
    var sc=OccMesh.MaximalBoxes(g,d,2f,maxBoxes);
    Console.WriteLine(string.Format("{0,-26} boxes {1,2}  interior {2,5:0.0}%  screen {3,5:0.0}%", name, sc.Length/6, VolCov(d,sc), Cov(d,sc,g)));
  }
  static int Q(OccMesh.Grid g, bool newRule){ float p=g.nx*g.dx*g.nz*g.dz; return newRule ? (p>1600?32:(p>400?20:12)) : (p>1600?16:8); }
  static void Main(string[] a){
    bool newRule = a[0]=="new"; OccMesh.Grid g; bool[] d; var rnd=new Random(7);
    d=Grid0(out g,60,95,60); Box(d,0,0,0,60,15,60); Box(d,20,15,20,40,95,40); Run("tower on podium",d,g,Q(g,newRule));
    d=Grid0(out g,60,30,60); Box(d,0,0,0,60,30,15); Box(d,0,0,0,15,30,60); Run("L-shape",d,g,Q(g,newRule));
    d=Grid0(out g,50,25,50); Box(d,0,0,0,50,25,50); Box(d,10,0,10,40,25,40,false); Run("U/courtyard",d,g,Q(g,newRule));
    d=Grid0(out g,60,40,60); for(int i=0;i<4;i++) Box(d,i*7,i*10,i*7,60-i*7,i*10+10,60-i*7); Run("stepped",d,g,Q(g,newRule));
    d=Grid0(out g,12,13,20); Box(d,0,0,0,12,8,20); for(int y=8;y<13;y++) Box(d,(y-8),y,0,12-(y-8),y+1,20); Run("house, pitched roof",d,g,Q(g,newRule));
    d=Grid0(out g,60,30,60); for(int y=0;y<30;y++)for(int z=0;z<60;z++)for(int x=0;x<60;x++){ double u=(x-30+z-30)/1.4142, v=(x-z)/1.4142; if(Math.Abs(u)<30&&Math.Abs(v)<10) d[(y*NZ+z)*NX+x]=true; } Run("diagonal block",d,g,Q(g,newRule));
    d=Grid0(out g,64,50,64); for(int i=0;i<14;i++){ int x=rnd.Next(0,50),z=rnd.Next(0,50),w=rnd.Next(6,20),l=rnd.Next(6,20),h=rnd.Next(8,50); Box(d,x,0,z,x+w,h,z+l);} Run("complex (14 blocks)",d,g,Q(g,newRule));
    d=Grid0(out g,30,24,30); Box(d,0,0,0,30,18,30); Box(d,3,18,3,27,24,27); Box(d,8,0,0,22,6,2,false); Run("medium block + attic",d,g,Q(g,newRule));
    d=Grid0(out g,36,30,36); for(int i=0;i<6;i++){ int x=rnd.Next(0,26),z=rnd.Next(0,26); Box(d,x,0,z,x+rnd.Next(6,12),rnd.Next(10,30),z+rnd.Next(6,12)); } Run("medium complex (6 blocks)",d,g,Q(g,newRule));
  }
}
