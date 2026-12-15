using System;
class T {
  static void Run(string nome, float[] xs, float[] ys, int m1, int m2) {
    int w=40,h=40; float[] d=new float[w*h]; for(int i=0;i<d.Length;i++) d[i]=1e9f;
    // square from (10.3,10.3) to (29.7,29.7) split on diagonal: tri A (0,1,2) tri B (0,2,3)
    float[] sx={xs[0],xs[1],xs[2]}, sy={ys[0],ys[1],ys[2]}, si={1f,1f,1f};
    MoreFPS.OccCore.RasterSchermo(d,w,h,sx,sy,si,3,m1);
    float[] tx={xs[0],xs[2],xs[3]}, ty={ys[0],ys[2],ys[3]};
    MoreFPS.OccCore.RasterSchermo(d,w,h,tx,ty,si,3,m2);
    int cov=0, bad=0, miss=0;
    for(int y=0;y<h;y++) for(int x=0;x<w;x++){ bool c=d[y*w+x]<1e8f; if(c)cov++;
      bool full = x>=10.3f && x+1<=29.7f && y>=10.3f && y+1<=29.7f;
      if(c && !full) bad++; if(!c && full) miss++; }
    Console.WriteLine(nome+": covered="+cov+" partially-outside="+bad+" fully-inside-missed="+miss);
  }
  static void Main(){
    float[] xs={10.3f,29.7f,29.7f,10.3f}, ys={10.3f,10.3f,29.7f,29.7f};
    Run("centre rule (old)", xs, ys, 0, 0);
    // A edges: 0-1 bottom (border), 1-2 right (border), 2-0 diagonal (inner) => mask 3; B: 0-2 diag inner, 2-3 top border, 3-0 left border => mask 6
    Run("border edges only (new)", xs, ys, 3, 6);
    Run("all edges", xs, ys, 7, 7);
  }
}
