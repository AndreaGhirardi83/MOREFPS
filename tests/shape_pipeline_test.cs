using System; using System.Collections.Generic; using MoreFPS;
class F {
  static List<float> X=new List<float>(),Y=new List<float>(),Z=new List<float>(); static List<int> T=new List<int>();
  static void Cube(float x0,float y0,float z0,float x1,float y1,float z1){
    int b=X.Count; float[] xs={x0,x1}, ys={y0,y1}, zs={z0,z1};
    for(int i=0;i<8;i++){ X.Add(xs[i&1]); Y.Add(ys[(i>>1)&1]); Z.Add(zs[(i>>2)&1]); }
    int[] f={0,1,3,0,3,2, 4,6,7,4,7,5, 0,4,5,0,5,1, 2,3,7,2,7,6, 0,2,6,0,6,4, 1,5,7,1,7,3};
    float cx=(x0+x1)/2, cy=(y0+y1)/2, cz=(z0+z1)/2;
    for(int i=0;i<f.Length;i+=3){ int p=b+f[i], q=b+f[i+1], r=b+f[i+2];
      float ux=X[q]-X[p],uy=Y[q]-Y[p],uz=Z[q]-Z[p], wx=X[r]-X[p],wy=Y[r]-Y[p],wz=Z[r]-Z[p];
      float nx=uy*wz-uz*wy, ny=uz*wx-ux*wz, nz=ux*wy-uy*wx;   // Unity Cross(b-a,c-a)
      float ox=(X[p]+X[q]+X[r])/3-cx, oy=(Y[p]+Y[q]+Y[r])/3-cy, oz=(Z[p]+Z[q]+Z[r])/3-cz;
      if(nx*ox+ny*oy+nz*oz<0){ T.Add(p); T.Add(r); T.Add(q);} else { T.Add(p); T.Add(q); T.Add(r);} }
  }
  static void Main(string[] a){
    bool newRule=a[0]=="new"; int N=int.Parse(a[1]); var rnd=new Random(99); int viol=0; double maxOut=0; int noGap=0; double sumCov=0; int shapes=0; long totB=0;
    for(int it=0;it<N;it++){
      X.Clear();Y.Clear();Z.Clear();T.Clear(); var solids=new List<float[]>();
      int nb=rnd.Next(1,9); float S=rnd.Next(15,90);
      for(int b=0;b<nb;b++){ float x0=(float)rnd.NextDouble()*S*0.7f, z0=(float)rnd.NextDouble()*S*0.7f; float w=4+(float)rnd.NextDouble()*S*0.5f, l=4+(float)rnd.NextDouble()*S*0.5f, h=4+(float)rnd.NextDouble()*60f;
        var s=new float[]{x0,0,z0,x0+w,h,z0+l}; solids.Add(s); Cube(s[0],s[1],s[2],s[3],s[4],s[5]); }
      float mnx=1e9f,mny=0,mnz=1e9f,mxx=-1e9f,mxy=-1e9f,mxz=-1e9f;
      foreach(var s in solids){ mnx=Math.Min(mnx,s[0]); mnz=Math.Min(mnz,s[2]); mxx=Math.Max(mxx,s[3]); mxy=Math.Max(mxy,s[4]); mxz=Math.Max(mxz,s[5]); }
      float[] vx=X.ToArray(), vy=Y.ToArray(), vz=Z.ToArray(); int[] tr=T.ToArray(); int nt=tr.Length/3;
      var g=OccMesh.NewGrid(mnx,mny,mnz,mxx,mxy,mxz); var visibleUntil=new OccMesh.Vis(); visibleUntil.closedOpening=2f;
      bool[] d=OccMesh.VisibleInterior(g,vx,vy,vz,tr,nt,visibleUntil);
      float footprint=(g.nx*g.dx)*(g.nz*g.dz); int q = newRule ? (footprint>1600f?32:(footprint>400f?20:12)) : (footprint>1600f?16:8);
      float[] core=OccMesh.MaximalBoxes(g,d,2f,q); float[] cr=(float[])core.Clone();
      OccMesh.Grow(cr,vx,vy,vz,tr,nt,g); int ta,sa; cr=OccMesh.Verify(core,cr,g,vx,vy,vz,tr,nt,visibleUntil,out ta,out sa);
      totB+=cr.Length/6;
      // safety: random points inside final boxes must be inside the real solid (5 cm tolerance)
      for(int b=0;b+5<cr.Length;b+=6) for(int k=0;k<400;k++){
        float px=cr[b]+(float)rnd.NextDouble()*(cr[b+3]-cr[b]), py=cr[b+1]+(float)rnd.NextDouble()*(cr[b+4]-cr[b+1]), pz=cr[b+2]+(float)rnd.NextDouble()*(cr[b+5]-cr[b+2]);
        bool inside=false; foreach(var s in solids) if(px>=s[0]-0.05f&&px<=s[3]+0.05f&&py>=s[1]-0.05f&&py<=s[4]+0.05f&&pz>=s[2]-0.05f&&pz<=s[5]+0.05f){inside=true;break;}
        if(!inside){ viol++; double best=1e9; foreach(var s in solids){ double ddx=Math.Max(0,Math.Max(s[0]-px,px-s[3])), ddy=Math.Max(0,Math.Max(s[1]-py,py-s[4])), ddz=Math.Max(0,Math.Max(s[2]-pz,pz-s[5])); best=Math.Min(best,Math.Sqrt(ddx*ddx+ddy*ddy+ddz*ddz)); }
          // gap: is this point inside a closed gap (solids on two opposite sides within 2 m)?
          bool gap=false; float[] dx={1,-1,0,0,0,0}, dz={0,0,1,-1,0,0};
          for(int ax=0;ax<2;ax++){ bool p1=false,p2=false; for(float t=0.05f;t<=2.05f;t+=0.05f){ foreach(var s in solids){ float qx=px+(ax==0?t:0), qz=pz+(ax==1?t:0); if(qx>=s[0]&&qx<=s[3]&&qz>=s[2]&&qz<=s[5]&&py<=s[4]) p1=true; qx=px-(ax==0?t:0); qz=pz-(ax==1?t:0); if(qx>=s[0]&&qx<=s[3]&&qz>=s[2]&&qz<=s[5]&&py<=s[4]) p2=true; } }
            if(p1&&p2) gap=true; }
          maxOut=Math.Max(maxOut,best); if(!gap){ noGap++; Console.WriteLine("  non-gap: shape "+it+" box "+b/6+" out "+best.ToString("0.00")+" m at "+px.ToString("0.0")+","+py.ToString("0.0")+","+pz.ToString("0.0")+" box ["+cr[b]+","+cr[b+1]+","+cr[b+2]+" .. "+cr[b+3]+","+cr[b+4]+","+cr[b+5]+"]"); foreach(var s2 in solids) Console.WriteLine("     solid ["+s2[0].ToString("0.00")+","+s2[2].ToString("0.00")+" .. "+s2[3].ToString("0.00")+","+s2[4].ToString("0.00")+","+s2[5].ToString("0.00")+"]"); } break; } }
      // coverage of the real solid volume by final boxes (Monte Carlo)
      int inS=0, cov=0; for(int k=0;k<4000;k++){ float px=mnx+(float)rnd.NextDouble()*(mxx-mnx), py=(float)rnd.NextDouble()*mxy, pz=mnz+(float)rnd.NextDouble()*(mxz-mnz);
        bool s1=false; foreach(var s in solids) if(px>=s[0]&&px<=s[3]&&py>=s[1]&&py<=s[4]&&pz>=s[2]&&pz<=s[5]){s1=true;break;} if(!s1) continue; inS++;
        for(int b=0;b+5<cr.Length;b+=6) if(px>=cr[b]&&px<=cr[b+3]&&py>=cr[b+1]&&py<=cr[b+4]&&pz>=cr[b+2]&&pz<=cr[b+5]){cov++;break;} }
      if(inS>0){ sumCov+=(double)cov/inS; shapes++; }
    }
    Console.WriteLine((newRule?"NEW":"OLD")+": buildings "+N+", final boxes "+totB+", violations "+viol+" (max outside "+maxOut.ToString("0.00")+" m, not in a gap under 2 m: "+noGap+")"+", real volume covered avg "+(100*sumCov/shapes).ToString("0.0")+"%");
  } }
