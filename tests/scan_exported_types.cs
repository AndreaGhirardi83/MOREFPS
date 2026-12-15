using System; using System.Reflection; using System.Linq;
class L { static void Main(string[] a) {
  var asm = Assembly.LoadFrom(a[0]);
  try {
    var ts = asm.GetExportedTypes();
    Console.WriteLine("exported types: " + ts.Length);
    foreach (var t in ts) {
      try { if (t.IsClass && !t.IsAbstract) { var i = t.GetInterfaces(); if (i.Any(x => x.Name == "IUserMod")) Console.WriteLine("  IUserMod found: " + t.FullName); } }
      catch (Exception e) { Console.WriteLine("  FAIL on " + t.FullName + ": " + e.GetType().Name + " " + e.Message.Split('\n')[0]); }
    }
  } catch (Exception e) { Console.WriteLine("GetExportedTypes FAIL: " + e.GetType().Name + " " + e.Message.Split('\n')[0]); }
}}
