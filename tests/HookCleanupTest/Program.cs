// Revision 39 check outside the game: Assembly-CSharp of the game, the real Harmony (CitiesHarmony.Harmony, workshop 2040656402)
// and the compiled MoreFPS.dll.
// 1. Settings.Read: out of range, not-a-number, infinite, badly written values.
// 2. Patch.HookAll on the real game methods: all of them must be found and accepted by Harmony, with no priority outside Harmony's
//    constants. The two Graphics.DrawMesh need the Unity engine: not covered here.
// 3. Every static value that a prefix of the mod changes for the duration of one draw call must go back to what it was. The body of each
//    game method is replaced (transpiler) by Body(), which changes all those values, and five cases are tried: normal end, game method
//    that throws, prefix of another mod that skips the method, prefix of another mod that throws, finalizer of another mod that throws
//    (Harmony then runs all the finalizers a second time). The exception must reach the caller.
// 4. Detection of the patches of other mods: none, one, unreadable, our own patch missing; a method renamed by FPS Booster.
// 5. The integrations for Procedural Objects and Intersection Marking Tool, loaded from the resources of the dll with only the game's
//    own AssemblyResolve handler, their hooks and the same five cases (arguments: the two dlls).
// 6. An error inside the mod's own evaluation of a prop: the prefix lets the game draw.
// The file of the settings is never read nor written here. It needs Mono: a desktop one, or that of the game (RunInGameMono.cs); the
// detours of Harmony crash in the .NET runtime of Windows.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MoreFPS;
using UnityEngine;

internal class Boom : Exception { }

// another mod, and the replaced body of the game methods
public class Other
{
    internal static bool SkipNow, ThrowBefore, ThrowInBody, ThrowInFinalizer, Ran;
    internal static int FinalizerRuns;
    public static bool Prefix() { if (ThrowBefore) throw new Boom(); return !SkipNow; }
    // at its first run only: after an error in a finalizer Harmony runs all of them again
    public static void Finalizer() { if (ThrowInFinalizer && ++FinalizerRuns == 1) throw new Boom(); }
    public static void Body()
    {
        Ran = true;
        foreach (FieldInfo f in Program.States) f.SetValue(null, f.FieldType == typeof(bool) ? (object)!(bool)f.GetValue(null) : (object)((int)f.GetValue(null) + 3));
        if (ThrowInBody) throw new Boom();
    }
    public static IEnumerable<CodeInstruction> ReplaceBody(IEnumerable<CodeInstruction> old, ILGenerator il, MethodBase __originalMethod)
    {
        yield return new CodeInstruction(OpCodes.Call, typeof(Other).GetMethod("Body"));
        Type r = ((MethodInfo)__originalMethod).ReturnType;
        if (r != typeof(void)) yield return new CodeInstruction(OpCodes.Ldloc, il.DeclareLocal(r));
        yield return new CodeInstruction(OpCodes.Ret);
    }
    public static IEnumerable<CodeInstruction> Same(IEnumerable<CodeInstruction> old) { return old; }
    public static void Plain() { }
    public static void Plain2() { }
    void FpsBoosterLateUpdate() { }
}

internal static class Program
{
    const string ID = "andrea.cullingintelligente";
    const BindingFlags ALL = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    static int failures, checks;
    static void Check(bool ok, string what) { checks++; if (!ok) { failures++; Console.WriteLine("  FAILED: " + what); } }
    static FieldInfo F(Type t, string n) { FieldInfo f = t.GetField(n, ALL); if (f == null) throw new Exception("field " + n); return f; }
    static HarmonyMethod H(Type t, string n, int priority) { MethodInfo m = t.GetMethod(n, ALL); if (m == null) throw new Exception("method " + n); var h = new HarmonyMethod(m); h.priority = priority; return h; }

    static int Main(string[] args)
    {
        States = new FieldInfo[] { F(typeof(Cull), "NoShadow"), F(typeof(Cull), "insideExternal"), F(typeof(Occlusion), "Children"), F(typeof(Occlusion), "ShadowOnlyActive"), F(typeof(Occlusion), "LanesOnlyActive"),
            F(typeof(Occlusion), "childShadowTicket"), F(typeof(Occlusion), "objectShadowTicket"), F(typeof(Occlusion), "insideManager"), F(typeof(Occlusion), "NotificationsOnly"), F(typeof(DoubleBuildings), "inManager"), F(typeof(DoubleBuildings), "skipLod") };
        ReadSettings();
        RealHooks();
        Cleanup();
        OwnError();
        Owners();
        if (args.Length == 2) Integrations(args[0], args[1]); else Console.WriteLine("integrations NOT checked: paths of the two dlls not given");
        Console.WriteLine("{0} checks, {1} failed", checks, failures);
        return failures == 0 ? 0 : 1;
    }

    static void ReadSettings()
    {
        Action<string> read = r => MoreFPS.Settings.Read(new string[] { r });
        Check(MoreFPS.Settings.Read(new string[] { "TreeThreshold=2", "Hysteresis=1", "FromANewerVersion=7" }) == "", "good rows reported as corrected");
        Check(MoreFPS.Settings.Read(new string[] { "TreeThreshold=99", "Hysteresis=yes", "DecalThreshold=NaN" }) == "TreeThreshold=99, Hysteresis=yes, DecalThreshold=NaN", "corrected rows not reported");
        Check(MoreFPS.Settings.Read(new string[] { "", "no equal sign", "TreeThreshold=" + new string('9', 5000) }) == "no equal sign, TreeThreshold=" + new string('9', 46) + "...", "rows badly written not reported: " + MoreFPS.Settings.Read(new string[] { "no equal sign" }));
        float keep = MoreFPS.Settings.DecalThreshold;
        foreach (string bad in new string[] { "NaN", "Infinity", "-Infinity", "", "abc", "5,75", "1e99" })
        { read("DecalThreshold=" + bad); Check(MoreFPS.Settings.DecalThreshold == keep, "DecalThreshold=" + bad + " gave " + MoreFPS.Settings.DecalThreshold); }
        read("PoOccluderMinSize=NaN"); Check(MoreFPS.Settings.PoMinSize == 8f, "PoOccluderMinSize=NaN");
        Action<string, string, float, float> range = (key, field, min, max) =>
        {
            FieldInfo f = F(typeof(MoreFPS.Settings), field);
            read(key + "=-1000"); Check(Convert.ToSingle(f.GetValue(null)) == min, key + " below its range");
            read(key + "=1000"); Check(Convert.ToSingle(f.GetValue(null)) == max, key + " above its range");
            read(key + "=" + min.ToString(System.Globalization.CultureInfo.InvariantCulture)); Check(Convert.ToSingle(f.GetValue(null)) == min, key + " at its limit");
        };
        range("DecalThreshold", "DecalThreshold", 0.25f, 16f); range("PropThreshold", "PropThreshold", 0.25f, 16f); range("ImtThreshold", "ImtThreshold", 0.25f, 16f);
        range("GroundPropThreshold", "GroundPropThreshold", 0f, 16f); range("TreeThreshold", "TreeThreshold", 0f, 16f); range("NetworkThreshold", "NetworkThreshold", 0f, 16f);
        range("ShadowThreshold", "ShadowThreshold", 0f, 64f); range("SmallShadowThreshold", "SmallShadowThreshold", 0f, 32f);
        range("FallbackFootprint", "OccluderFootprint", 0.5f, 1f); range("FallbackHeight", "OccluderHeight", 0.5f, 1f);
        range("PoOccluderMinSize", "PoMinSize", 4f, 40f); range("OcclusionResolution", "OcclusionResolution", 0f, 2f); range("OcclusionCores", "OcclusionCores", 0f, 16f);
        read("TreeThreshold=5.5"); Check(MoreFPS.Settings.TreeThreshold == 5.5f, "a valid number");
        read("Hysteresis=true"); Check(MoreFPS.Settings.Hysteresis, "switch with an unknown value");
        read("Hysteresis=0"); Check(!MoreFPS.Settings.Hysteresis, "switch off"); read("Hysteresis=1"); Check(MoreFPS.Settings.Hysteresis, "switch on");
        read("Nonsense"); read("Occ_nonsense=1"); read("=");
        Console.WriteLine("settings read");
    }

    internal static FieldInfo[] States;
    static object Default(Type t) { if (t.IsByRef) t = t.GetElementType(); return t.IsValueType ? Activator.CreateInstance(t) : null; }

    // the real game methods hooked by the mod, and what must be given back after each of them
    static void Cleanup()
    {
        string shadow = "ShadowOnlyActive", ticket = "objectShadowTicket";
        var expected = new Dictionary<string, string>
        {
            { "TreeInstance.RenderInstance", "Children ShadowOnlyActive childShadowTicket" }, { "Building.RenderInstance", shadow + " skipLod " + ticket },
            { "NetSegment.RenderInstance", "LanesOnlyActive Children " + ticket }, { "NetNode.RenderInstance", ticket }, { "Vehicle.RenderInstance", ticket }, { "VehicleParked.RenderInstance", ticket },
            { "RenderGroup.RenderMesh", shadow }, { "MegaRenderGroup.RenderMesh", shadow }, { "TerrainPatch.RenderSubPatch", shadow },
            { "BuildingManager.UpdateNotifications", "NotificationsOnly" }, { "NetManager.UpdateSegmentNotifications", "NotificationsOnly" }, { "NetManager.UpdateNodeNotifications", "NotificationsOnly" }
        };
        foreach (string manager in new string[] { "NetManager", "PropManager", "TreeManager", "VehicleManager", "CitizenManager" }) expected[manager + ".EndRenderingImpl"] = "insideManager";
        expected["BuildingManager.EndRenderingImpl"] = "insideManager inManager skipLod";
        int methods = 0;
        var seen = new HashSet<string>();
        foreach (MethodBase m in Harmony.GetAllPatchedMethods().ToList())
        {
            Patches p = Harmony.GetPatchInfo(m);
            if (!p.Finalizers.Any(q => q.owner == ID)) continue;
            string key = m.DeclaringType.Name + "." + m.Name, fields;
            if (key == "PropInstance.RenderInstance") fields = "NoShadow Children childShadowTicket" + (p.Finalizers.Any(q => q.PatchMethod.Name == "FinalizerExternal") ? " insideExternal" : "");
            else if (m.Name.EndsWith("Lod")) fields = "ShadowOnlyActive LanesOnlyActive childShadowTicket objectShadowTicket";
            else if (!expected.TryGetValue(key, out fields)) { Check(false, "hook not foreseen by this test: " + key); continue; }
            seen.Add(key); methods++;
            FiveCases(m, fields.Split(' '));
        }
        foreach (string k in expected.Keys) Check(seen.Contains(k), "not hooked: " + k);
        Console.WriteLine("cleanup checked on " + methods + " game methods");
    }

    static void FiveCases(MethodBase m, string[] fields)
    {
        var other = new Harmony("test.othermod");
        other.Patch(m, transpiler: H(typeof(Other), "ReplaceBody", Priority.Last));
        foreach (bool inside in new bool[] { false, true })
        {
            Other.ThrowInBody = false; Call(m, fields, inside, "normal end", false, true);
            Other.ThrowInBody = true; Call(m, fields, inside, "game method throws", true, true); Other.ThrowInBody = false;
        }
        // before ours: with the same priority the order is that of registration
        other.Patch(m, prefix: H(typeof(Other), "Prefix", Priority.First + 1), finalizer: H(typeof(Other), "Finalizer", Priority.Last));
        foreach (bool inside in new bool[] { false, true })
        {
            Other.SkipNow = true; Call(m, fields, inside, "another mod skips the method", false, false); Other.SkipNow = false;
            Other.ThrowBefore = true; Call(m, fields, inside, "prefix of another mod throws", true, false); Other.ThrowBefore = false;
            Other.ThrowInFinalizer = true; Call(m, fields, inside, "finalizer of another mod throws", true, true); Other.ThrowInFinalizer = false;
        }
        other.UnpatchAll("test.othermod");
    }

    // inside: the values that can be on around the call (this object is drawn by another one) are on
    static void Call(MethodBase m, string[] fields, bool inside, string what, bool mustThrow, bool mustRun)
    {
        foreach (FieldInfo f in States)
        {
            bool on = inside && (f.Name == "Children" || f.Name == "ShadowOnlyActive" || f.Name == "LanesOnlyActive" || (f.Name.EndsWith("Ticket") && m.Name.EndsWith("Lod")));
            f.SetValue(null, f.FieldType == typeof(bool) ? (object)on : (object)(on ? 2 : 0));
        }
        object[] before = States.Select(f => f.GetValue(null)).ToArray(), args = m.GetParameters().Select(p => Default(p.ParameterType)).ToArray();
        object self = m.IsStatic ? null : m.DeclaringType.IsValueType ? Activator.CreateInstance(m.DeclaringType) : System.Runtime.Serialization.FormatterServices.GetUninitializedObject(m.DeclaringType);
        what = m.DeclaringType.Name + "." + m.Name + "/" + args.Length + ", " + what + (inside ? ", inside another object" : "") + ": ";
        Other.Ran = false; Other.FinalizerRuns = 0;
        bool thrown = false;
        try { m.Invoke(self, args); } catch (TargetInvocationException e) { thrown = true; Check(e.InnerException is Boom, what + e.InnerException); }
        Check(thrown == mustThrow, what + "exception " + (thrown ? "invented" : "lost"));
        Check(Other.Ran == mustRun, what + "method " + (Other.Ran ? "run" : "not run"));
        for (int i = 0; i < States.Length; i++)
            if (Array.IndexOf(fields, States[i].Name) >= 0) Check(Equals(before[i], States[i].GetValue(null)), what + States[i].Name + " " + before[i] + " -> " + States[i].GetValue(null));
    }

    // an error inside the mod's own checks (here it asks the missing Unity engine for the frame number): the prefix lets the game draw, with the shadow
    static void OwnError()
    {
        var ci = new RenderManager.CameraInfo();
        var info = (PropInfo)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(PropInfo)); info.m_isDecal = true;
        info.m_generatedInfo = (PropInfoGen)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(PropInfoGen)); info.m_generatedInfo.m_size = new Vector3(0.001f, 0.001f, 0.001f);
        foreach (FieldInfo f in States) f.SetValue(null, f.FieldType == typeof(bool) ? (object)false : 0);
        bool noShadow, failed = false;
        try { Cull.EvaluateProp(ci, info, new Vector3(0f, -100f, 0f), 1f, 0f, false, out noShadow); } catch (Exception) { failed = true; }
        Check(failed, "the evaluation was expected to fail");
        Cull.NoShadow = true; int state;
        bool draw = Cull.Prefix(ci, info, new Vector3(0f, -100f, 0f), 1f, 0f, out state);
        Check(draw && !Cull.NoShadow && Occlusion.Children == 1, "error in the evaluation of a prop: drawn " + draw + ", without shadow " + Cull.NoShadow);
        Cull.Finalizer(state);
        Check(Occlusion.Children == 0, "error in the evaluation of a prop: Children " + Occlusion.Children);
        Console.WriteLine("error in our own checks: the game draws");
    }

    static void Owners()
    {
        MethodInfo check = typeof(MoreFPS.Patch).GetMethod("CheckPatches", ALL);
        string[] kinds = { "Prefixes", "Postfixes", "Transpilers", "Finalizers" };
        Func<MethodBase, string, bool, string> ask = (m, manager, oursExpected) => { object[] a = { m, kinds, manager, oursExpected, null }; object r = check.Invoke(null, a); return r + ":" + a[4]; };
        MethodInfo plain = typeof(Other).GetMethod("Plain"), plain2 = typeof(Other).GetMethod("Plain2");
        Check(ask(plain, "PropManager", false) == "OnlyOurs:", "method nobody patches: " + ask(plain, "PropManager", false));
        Check(ask(plain, "PropManager", true) == "Unknown:", "our own patch missing: " + ask(plain, "PropManager", true));
        Check(ask(null, "PropManager", false) == "Unknown:", "method not found");
        new Harmony("com.github.algernon-A.csl.treecontrol").Patch(plain2, prefix: H(typeof(Other), "Prefix", Priority.Normal));
        Check(ask(plain2, "TreeManager", false) == "OtherMods:com.github.algernon-A.csl.treecontrol", "a prefix is not the known compatible transpiler: " + ask(plain2, "TreeManager", false));
        Check(ask(typeof(PropManager).GetMethod("EndRenderingImpl", ALL | BindingFlags.DeclaredOnly), "PropManager", true) == "OnlyOurs:", "our patch on PropManager not seen");
        MethodInfo unity = typeof(MoreFPS.Patch).GetMethod("FindUnityMethod", ALL);
        MethodInfo renamed = (MethodInfo)unity.Invoke(null, new object[] { typeof(Other), "LateUpdate" });
        Check(renamed != null && renamed.Name == "FpsBoosterLateUpdate", "LateUpdate renamed by FPS Booster not found");
        Check(((MethodInfo)unity.Invoke(null, new object[] { typeof(RenderManager), "LateUpdate" })).Name == "LateUpdate", "the game's LateUpdate not found");
        // the quick view test gives way to a transpiler of another mod
        Check(MoreFPS.Patch.CheckViewTest() && ViewTest.Allowed, "view test not allowed without other mods");
        var late = new Harmony("test.late");
        late.Patch(typeof(RenderManager.CameraInfo).GetMethod("Intersect", new Type[] { typeof(Bounds) }), transpiler: H(typeof(Other), "Same", Priority.Normal));
        Check(!MoreFPS.Patch.CheckViewTest() && !ViewTest.Allowed && MoreFPS.Patch.ViewTestState.Contains("test.late"), "transpiler on the view test not seen: " + MoreFPS.Patch.ViewTestState);
        late.UnpatchAll("test.late");
        Console.WriteLine("owners checked");
    }

    static void Integrations(string poFile, string imtFile)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (ResolveEventHandler)Delegate.CreateDelegate(typeof(ResolveEventHandler), typeof(BuildConfig).GetMethod("CurrentDomain_AssemblyResolve", ALL));
        Assembly po = Assembly.Load(System.IO.File.ReadAllBytes(poFile)), imt = Assembly.Load(System.IO.File.ReadAllBytes(imtFile));
        MethodInfo integration = typeof(MoreFPS.Patch).GetMethod("IntegrationType", ALL), ours = typeof(MoreFPS.Patch).GetMethod("IntegrationMethod", ALL);
        MethodInfo prop = imt.GetType("IMT.Utilities.MarkingPropData").GetMethod("RenderInstance", ALL), tree = imt.GetType("IMT.Utilities.MarkingTreeData").GetMethod("RenderInstance", ALL);
        int before = MoreFPS.Patch.HookedCount;
        try
        {
            typeof(MoreFPS.Patch).GetMethod("ApplyImt", ALL).Invoke(null, new object[] { imt });
            Check(MoreFPS.Patch.ImtState == "IMT: markings + prop/bollard + tree shadows" && MoreFPS.Patch.HookedCount == before + 3, MoreFPS.Patch.ImtState);
        }
        catch (TargetInvocationException e)
        {
            // outside the game's Mono DecalData cannot be prepared (its static fields ask the Unity engine for shaders): the other two alone
            Check(e.InnerException.Message.Contains("DecalData' threw"), "IMT: " + e.InnerException);
            Console.WriteLine("IMT markings NOT checked: they need the Unity engine");
            Type ic = (Type)integration.Invoke(null, new object[] { "MoreFPS.IMT", "MoreFPS.ImtCull" });
            Func<string, HarmonyMethod> method = n => MoreFPS.Patch.HM((MethodInfo)ours.Invoke(null, new object[] { ic, n, imt }), Priority.First);
            MoreFPS.Patch.HookWithFinalizer(prop, method("PrefixProp"), method("FinalizerProp"));
            MoreFPS.Patch.HookWithFinalizer(tree, method("PrefixTreeShadow"), method("FinalizerTreeShadow"));
        }
        FiveCases(prop, new string[] { "NoShadow", "Children", "childShadowTicket" });
        FiveCases(tree, new string[] { "Children", "childShadowTicket" });
        Type type = (Type)integration.Invoke(null, new object[] { "MoreFPS.PO", "MoreFPS.PoCull" });
        Check(type != null, "PO integration: " + MoreFPS.Patch.IntegrationError);
        if (type != null)
        {
            MethodInfo post = type.GetMethod("Postfix", ALL), target = po.GetType("ProceduralObjects.Classes.RenderOptions").GetMethod("CanRenderSingle", ALL);
            MoreFPS.Patch.Hook(target, null, MoreFPS.Patch.HM(post));
            Check(post.GetParameters().Length > 0, "PO postfix");
        }
        int copies = 0;
        foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies()) if (a.GetName().Name == "MoreFPS") copies++;
        Check(copies == 1, copies + " copies of MoreFPS in memory");
        Console.WriteLine("integrations: {0}; PO type {1}", MoreFPS.Patch.ImtState, type);
    }

    static void RealHooks()
    {
        typeof(MoreFPS.Patch).GetMethod("HookAll", ALL).Invoke(null, null);
        Console.WriteLine("real game methods: {0} hooked; not hooked: [{1}]; error: [{2}]", MoreFPS.Patch.HookedCount, MoreFPS.Patch.NotHooked, MoreFPS.Patch.ErrorText);
        Console.WriteLine("  {0} | {1} | {2} | buildings in a block: {3} {4} | areas allowed {5} {6}", MoreFPS.Patch.ShadowsState, MoreFPS.Patch.LanesState, MoreFPS.Patch.ViewTestState, DoubleBuildings.Ready, DoubleBuildings.State, Occlusion.AreasAllowed, Occlusion.AreasState);
        // the two Graphics.DrawMesh cannot be prepared without the Unity engine; everything else must be there
        int missing = MoreFPS.Patch.NotHooked == "" ? 0 : MoreFPS.Patch.NotHooked.Split(new string[] { " (FormatException", " (not found)", " (" + "MissingMethod" }, StringSplitOptions.None).Length - 1;
        Check(MoreFPS.Patch.ErrorText == "" && missing == 2 && MoreFPS.Patch.NotHooked.Contains("Graphics.DrawMesh (matrix)") && MoreFPS.Patch.NotHooked.Contains("Graphics.DrawMesh (position)"), "hooks missing");
        Check(Occlusion.AreasAllowed, "whole areas not allowed without other mods");
        // another mod arrives later on one of the managers: areas off at the next check
        new Harmony("test.late").Patch(typeof(PropManager).GetMethod("EndRenderingImpl", ALL | BindingFlags.DeclaredOnly), prefix: H(typeof(Other), "Prefix", Priority.Normal));
        MoreFPS.Patch.CheckAreas(); Check(!Occlusion.AreasAllowed && Occlusion.AreasState.Contains("test.late"), "late mod not seen: " + Occlusion.AreasState);
        new Harmony("test.late").UnpatchAll("test.late");
        MoreFPS.Patch.CheckAreas(); Check(Occlusion.AreasAllowed, "areas not allowed again");
        // no priority outside Harmony's constants
        foreach (MethodBase m in Harmony.GetAllPatchedMethods())
        {
            Patches p = Harmony.GetPatchInfo(m);
            foreach (var list in new System.Collections.Generic.IEnumerable<HarmonyLib.Patch>[] { p.Prefixes, p.Postfixes, p.Transpilers, p.Finalizers })
                foreach (HarmonyLib.Patch q in list)
                    if (q.owner == ID) Check(q.priority == -1 || q.priority == Priority.First || q.priority == Priority.Normal || q.priority == Priority.Last, m.Name + ": priority " + q.priority);
        }
    }
}
