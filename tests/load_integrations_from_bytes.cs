using System; using System.Reflection;
class R { static void Main(string[] a) {
  foreach (var g in new[]{"UnityEngine.dll","Assembly-CSharp.dll","ColossalManaged.dll","ICities.dll"}) Assembly.LoadFrom(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(a[0]), g));
  var main = Assembly.Load(System.IO.File.ReadAllBytes(a[0]));
  string dir = System.IO.Path.GetDirectoryName(a[0]);
  // like the game: PO and IMT are already loaded when the mod hooks them
  foreach (var n in new[]{"ProceduralObjects.dll","IntersectionMarkingTool.dll"}) { var p = System.IO.Path.Combine(dir, n); if (System.IO.File.Exists(p)) Assembly.Load(System.IO.File.ReadAllBytes(p)); }
  var patch = main.GetType("MoreFPS.Patch");
  var typeLookup = patch.GetMethod("IntegrationType", BindingFlags.NonPublic|BindingFlags.Static);
  var methodLookup = patch.GetMethod("IntegrationMethod", BindingFlags.NonPublic|BindingFlags.Static);
  foreach (var p in new[]{new[]{"MoreFPS.PO","MoreFPS.PoCull","Postfix"}, new[]{"MoreFPS.IMT","MoreFPS.ImtCull","PrefixDecal"}, new[]{"MoreFPS.IMT","MoreFPS.ImtCull","PrefixProp"}, new[]{"MoreFPS.IMT","MoreFPS.ImtCull","PrefixTreeShadow"}, new[]{"MoreFPS.IMT","MoreFPS.ImtCull","PostfixTreeShadow"}}) {
    var t = (Type)typeLookup.Invoke(null, new object[]{p[0], p[1]});
    var err = (string)patch.GetField("IntegrationError").GetValue(null);
    if (t == null) { Console.WriteLine(p[0] + ": NOT loaded, error = " + err); continue; }
    var m = (MethodInfo)methodLookup.Invoke(null, new object[]{t, p[2]});
    // the integration must point at THIS core, not at a second copy
    Assembly coreSeen = null; foreach (var r in t.Assembly.GetReferencedAssemblies()) if (r.Name == "MoreFPS") coreSeen = Assembly.Load(r);
    Console.WriteLine(p[0] + "." + p[2] + ": " + (m != null ? "method " + m.Name + " found" : "METHOD MISSING") + ", core is same object: " + ReferenceEquals(coreSeen, main) + ", Connect: " + (t.GetMethod("Connect") != null));
  }
  int copies = 0; foreach (var x in AppDomain.CurrentDomain.GetAssemblies()) if (x.GetName().Name == "MoreFPS") copies++;
  Console.WriteLine("copies of MoreFPS loaded: " + copies);
}}
