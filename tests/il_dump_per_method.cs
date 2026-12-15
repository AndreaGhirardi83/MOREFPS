using System; using System.Reflection; using System.IO; using System.Collections.Generic; using System.Reflection.Emit; using System.Text;
class D { static Dictionary<short,OpCode> ops = new Dictionary<short,OpCode>();
  static string N(MemberInfo x) { return x == null ? "?" : (x.DeclaringType != null ? x.DeclaringType.FullName + "." : "") + x.Name; }
  static void Main(string[] a) {
    foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public|BindingFlags.Static)) { var o=(OpCode)f.GetValue(null); ops[o.Value]=o; }
    string dir = Path.GetDirectoryName(Path.GetFullPath(a[0]));
    AppDomain.CurrentDomain.AssemblyResolve += (s,e)=>{ var n=new AssemblyName(e.Name).Name; foreach (var d in new[]{dir,"/home/claude/il","/home/claude/po","/home/claude/imt","/mnt/user-data/uploads/Managed"}) { var p=Path.Combine(d, n+".dll"); if (File.Exists(p)) return Assembly.LoadFrom(p);} return null; };
    var asm = Assembly.LoadFrom(a[0]); var bf = BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static|BindingFlags.DeclaredOnly;
    Type[] ts; try { ts = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types; }
    var outp = new List<string>();
    foreach (var t in ts) { if (t == null) continue;
      var ms = new List<MethodBase>(); ms.AddRange(t.GetMethods(bf)); ms.AddRange(t.GetConstructors(bf));
      foreach (var m in ms) { var body = m.GetMethodBody(); if (body == null) continue;
        var sb = new StringBuilder(); sb.Append("### " + t.FullName + " :: " + m.ToString() + "\n");
        var il = body.GetILAsByteArray(); int i=0;
        while (i<il.Length) { short v=il[i]; if (v==0xFE){ v=(short)(0xFE00|il[i+1]); i+=2;} else i+=1; var op=ops[v];
          int sz = op.OperandType==OperandType.InlineNone?0: op.OperandType==OperandType.ShortInlineBrTarget||op.OperandType==OperandType.ShortInlineI||op.OperandType==OperandType.ShortInlineVar?1: op.OperandType==OperandType.InlineVar?2: op.OperandType==OperandType.InlineI8||op.OperandType==OperandType.InlineR?8: op.OperandType==OperandType.InlineSwitch? 4+4*BitConverter.ToInt32(il,i):4;
          string arg=""; int tok = sz==4 ? BitConverter.ToInt32(il,i) : 0;
          try {
            if (op.OperandType==OperandType.InlineField) arg=N(m.Module.ResolveField(tok));
            else if (op.OperandType==OperandType.InlineMethod) arg=N(m.Module.ResolveMethod(tok));
            else if (op.OperandType==OperandType.InlineType) arg=m.Module.ResolveType(tok).FullName;
            else if (op.OperandType==OperandType.InlineTok) arg=N(m.Module.ResolveMember(tok));
            else if (op.OperandType==OperandType.InlineString) arg=m.Module.ResolveString(tok);
            else if (sz>0) { for (int k=0;k<sz;k++) arg+=il[i+k].ToString("x2"); }
          } catch (Exception) { arg="!unresolved"; }
          sb.Append(op.Name+" "+arg+"\n"); i+=sz; }
        outp.Add(sb.ToString()); } }
    outp.Sort(StringComparer.Ordinal); File.WriteAllText(a[1], string.Join("", outp.ToArray()));
  } }
