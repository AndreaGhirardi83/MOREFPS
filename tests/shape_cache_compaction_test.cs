using System; using System.IO; using System.Reflection; using System.Collections.Generic;
class C { static void Rec(BinaryWriter w, ulong h, int ver, int nbox){ w.Write(h); w.Write(ver); w.Write(nbox*6); for(int i=0;i<nbox*6;i++) w.Write((float)(i%6<3?0:1+i)); w.Write(-1); }
  static void Main(){
    string dir="/tmp/cm/data", f=Path.Combine(dir,"shape_cache.bin");
    using (var w=new BinaryWriter(File.Create(f))) { Rec(w,1,2,4); Rec(w,2,2,8); Rec(w,10,3,5); Rec(w,11,3,32); Rec(w,10,3,6); Rec(w,12,3,3); w.Write((ulong)99); }  // + damaged tail
    Console.WriteLine("file before: "+new FileInfo(f).Length+" bytes");
    var asm=Assembly.LoadFrom("/tmp/lt/with/MoreFPS.dll"); var t=asm.GetType("MoreFPS.Occlusion");
    var bf=BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public;
    t.GetField("modFolder",bf).SetValue(null,dir);
    t.GetMethod("LoadShapeCache",bf).Invoke(null,null);
    var entries=(System.Collections.IDictionary)t.GetField("memory",bf).GetValue(null);
    Console.WriteLine("loaded shapes: "+entries.Count+" (expected 3: keys 10,11,12)");
    foreach (System.Collections.DictionaryEntry e in entries) Console.WriteLine("  key "+e.Key+" boxes "+((float[][])e.Value)[0].Length/6);
    Console.WriteLine("file after: "+new FileInfo(f).Length+" bytes, tmp left: "+File.Exists(f+".tmp"));
    // reload from the rewritten file: same content, no rewrite needed
    t.GetField("memory",bf).SetValue(null,null);
    long before=new FileInfo(f).Length; DateTime m0=File.GetLastWriteTimeUtc(f); System.Threading.Thread.Sleep(1100);
    t.GetMethod("LoadShapeCache",bf).Invoke(null,null);
    entries=(System.Collections.IDictionary)t.GetField("memory",bf).GetValue(null);
    Console.WriteLine("reload: shapes "+entries.Count+", file rewritten again: "+(File.GetLastWriteTimeUtc(f)!=m0));
    // a new shape is appended and read back
    var oiT=asm.GetType("MoreFPS.Occlusion+OccInfo"); var oi=Activator.CreateInstance(oiT,true);
    oiT.GetField("nearBoxes").SetValue(oi,new float[]{0,0,0,1,1,1}); t.GetMethod("WriteShapeCache",bf).Invoke(null,new object[]{(ulong)50,oi});
    t.GetField("memory",bf).SetValue(null,null); t.GetMethod("LoadShapeCache",bf).Invoke(null,null);
    Console.WriteLine("after adding one: shapes "+((System.Collections.IDictionary)t.GetField("memory",bf).GetValue(null)).Count+" (expected 4)");
  } }
