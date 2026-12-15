using System; using System.Reflection;
class G { static void Main(string[] a) {
  var asm = Assembly.LoadFrom(a[0]);
  Type[] ts;
  try { ts = asm.GetTypes(); Console.WriteLine("GetTypes ok: " + ts.Length); }
  catch (ReflectionTypeLoadException e) { Console.WriteLine("GetTypes FAIL: " + e.LoaderExceptions[0].Message.Split('\n')[0]); ts = e.Types; }
  var bf = BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance|BindingFlags.DeclaredOnly;
  foreach (var t in ts) { if (t == null) continue;
    try { foreach (var f in t.GetFields(bf)) { var x = f.FieldType; } foreach (var m in t.GetMethods(bf)) m.GetParameters(); }
    catch (Exception e) { Console.WriteLine("  members FAIL " + t.FullName + ": " + e.GetType().Name); } }
}}
