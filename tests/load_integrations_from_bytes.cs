using System; using System.Reflection;
class R { static void Main(string[] a) {
  foreach (var g in new[]{"UnityEngine.dll","Assembly-CSharp.dll","ColossalManaged.dll","ICities.dll"}) Assembly.LoadFrom(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(a[0]), g));
  var main = Assembly.Load(System.IO.File.ReadAllBytes(a[0]));
  string dir = System.IO.Path.GetDirectoryName(a[0]);
  // the mod has no AssemblyResolve handler of its own: the game's one finds the loaded assemblies by name
  AppDomain.CurrentDomain.AssemblyResolve += (s, e) => { foreach (var x in AppDomain.CurrentDomain.GetAssemblies()) if (x.GetName().Name == new AssemblyName(e.Name).Name) return x; return null; };
  // like the game: PO and IMT are already loaded when the mod hooks them
  var mods = new System.Collections.Generic.List<Assembly>();
  foreach (var n in new[]{"ProceduralObjects.dll","IntersectionMarkingTool.dll"}) { var p = System.IO.Path.Combine(dir, n); if (System.IO.File.Exists(p)) mods.Add(Assembly.Load(System.IO.File.ReadAllBytes(p))); }
  var patch = main.GetType("MoreFPS.Patch");
  var typeLookup = patch.GetMethod("IntegrationType", BindingFlags.NonPublic|BindingFlags.Static);
  var methodLookup = patch.GetMethod("IntegrationMethod", BindingFlags.NonPublic|BindingFlags.Static);
  foreach (var p in new[]{new[]{"MoreFPS.PO","MoreFPS.PoCull","Postfix"}, new[]{"MoreFPS.IMT","MoreFPS.ImtCull","PrefixDecal"}, new[]{"MoreFPS.IMT","MoreFPS.ImtCull","PrefixProp"}, new[]{"MoreFPS.IMT","MoreFPS.ImtCull","PrefixTreeShadow"}, new[]{"MoreFPS.IMT","MoreFPS.ImtCull","FinalizerProp"}, new[]{"MoreFPS.IMT","MoreFPS.ImtCull","FinalizerTreeShadow"}}) {
    var t = (Type)typeLookup.Invoke(null, new object[]{p[0], p[1]});
    var err = (string)patch.GetField("IntegrationError").GetValue(null);
    if (t == null) { Console.WriteLine(p[0] + ": NOT loaded, error = " + err); continue; }
    var m = (MethodInfo)methodLookup.Invoke(null, new object[]{t, p[2], p[0] == "MoreFPS.PO" ? mods[0] : mods[1]});
    // the integration must point at THIS core, not at a second copy
    Assembly coreSeen = null; foreach (var r in t.Assembly.GetReferencedAssemblies()) if (r.Name == "MoreFPS") coreSeen = Assembly.Load(r);
    Console.WriteLine(p[0] + "." + p[2] + ": " + (m != null ? "method " + m.Name + " found" : "METHOD MISSING") + ", core is same object: " + ReferenceEquals(coreSeen, main) + ", Connect: " + (t.GetMethod("Connect") != null));
  }
  // a second copy of Procedural Objects in memory: the integration, tied to the first one, must refuse to hook it
  var second = Assembly.Load(System.IO.File.ReadAllBytes(System.IO.Path.Combine(dir, "ProceduralObjects.dll")));
  try { methodLookup.Invoke(null, new object[]{ typeLookup.Invoke(null, new object[]{"MoreFPS.PO","MoreFPS.PoCull"}), "Postfix", second }); Console.WriteLine("second copy of PO: ACCEPTED, WRONG"); }
  catch (TargetInvocationException e) { Console.WriteLine("second copy of PO refused: " + e.InnerException.Message); }
  int copies = 0; foreach (var x in AppDomain.CurrentDomain.GetAssemblies()) if (x.GetName().Name == "MoreFPS") copies++;
  Console.WriteLine("copies of MoreFPS loaded: " + copies);
}}
