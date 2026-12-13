#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.Compilation;

public static class PorterDllBuild
{
    static readonly StringBuilder Report = new StringBuilder();
    static bool failed;
    static bool runtimeDone;
    static bool editorDone;
    static string projectRoot;
    static string outDir;
    static AssemblyBuilder editorBuilder;
    static double started;
    static bool finished;
    static bool useModules;

    static void StartEditor(string editorDll, string[] editorFiles, string runtimeDll)
    {
        try
        {
            editorBuilder = new AssemblyBuilder(editorDll, editorFiles);
            editorBuilder.buildTarget = BuildTarget.StandaloneWindows64;
            editorBuilder.buildTargetGroup = BuildTargetGroup.Standalone;
            editorBuilder.flags = AssemblyBuilderFlags.EditorAssembly;
            var refs = new List<string> { runtimeDll };
            string core = FindManagedDll("UnityEditor.CoreModule.dll");
            if (core != null) refs.Add(core);
            bool editorModules = useModules && UseEngineModules(editorBuilder);
            if (!editorModules)
            {
                // EditorWindow derives from ScriptableObject, which lives in UnityEngine.CoreModule (error CS0012 without it).
                string engine = FindManagedDll("UnityEngine.CoreModule.dll");
                if (engine != null && !refs.Contains(engine)) refs.Add(engine);
            }
            editorBuilder.additionalReferences = refs.ToArray();
            editorBuilder.buildFinished += (p, m) =>
            {
                Collect("editor", m);
                editorDone = true;
                Finish();
            };
            if (!editorBuilder.Build()) { Report.AppendLine("ERROR the editor assembly could not start"); failed = true; Finish(); }
        }
        catch (Exception ex)
        {
            Report.AppendLine("ERROR " + ex.GetType().Name + ": " + ex.Message);
            failed = true;
            Finish();
        }
    }

    // The editor types (EditorWindow, AssetPostprocessor, ...) live in UnityEditor.CoreModule; the UnityEditor facade only
    // forwards to it, so the compiler needs the real assembly referenced too (error CS1069 otherwise).
    static string FindManagedDll(string name)
    {
        try
        {
            string managed = Path.Combine(EditorApplication.applicationContentsPath, "Managed");
            if (!Directory.Exists(managed)) return null;
            return Directory.GetFiles(managed, name, SearchOption.AllDirectories).FirstOrDefault();
        }
        catch (Exception) { return null; }
    }

    // The default references hold the combined UnityEngine.dll, so adding UnityEngine.CoreModule.dll on top gives error CS0433
    // (the same type in both). Asking for the separate engine modules instead avoids the clash.
    static bool UseEngineModules(AssemblyBuilder builder)
    {
        try
        {
            object value = Enum.Parse(typeof(ReferencesOptions), "UseEngineModules");
            Type t = typeof(AssemblyBuilder);
            FieldInfo field = t.GetField("referencesOptions");
            if (field != null)
            {
                field.SetValue(builder, value);
                return true;
            }
            PropertyInfo prop = t.GetProperty("referencesOptions");
            if (prop != null && prop.CanWrite)
            {
                prop.SetValue(builder, value, null);
                return true;
            }
        }
        catch (Exception)
        {
        }
        return false;
    }

    static void Watchdog()
    {
        if (!finished && EditorApplication.timeSinceStartup - started > 600)
        {
            Report.AppendLine("ERROR the compile did not finish within 10 minutes");
            failed = true;
            Finish();
        }
    }

    public static void Run()
    {
        try
        {
            projectRoot = Directory.GetCurrentDirectory();
            string src = Path.Combine(projectRoot, "PorterDllSource");
            outDir = Path.Combine(projectRoot, "PorterDllOut");
            if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
            Directory.CreateDirectory(outDir);
            string runtimeDll = Path.Combine(outDir, "PorterRuntime.dll");
            string editorDll = Path.Combine(outDir, "PorterEditor.dll");
            string[] runtimeFiles = Directory.GetFiles(Path.Combine(src, "Runtime"), "*.cs");
            string[] editorFiles = Directory.GetFiles(Path.Combine(src, "Editor"), "*.cs");

            var runtime = new AssemblyBuilder(runtimeDll, runtimeFiles);
            runtime.buildTarget = BuildTarget.StandaloneWindows64;
            runtime.buildTargetGroup = BuildTargetGroup.Standalone;
            runtime.flags = AssemblyBuilderFlags.None;
            useModules = UseEngineModules(runtime);
            runtime.buildFinished += (path, messages) =>
            {
                Collect("runtime", messages);
                runtimeDone = true;
                if (failed || !File.Exists(runtimeDll)) { Finish(); return; }
                EditorApplication.delayCall += () => StartEditor(editorDll, editorFiles, runtimeDll);
            };
            started = EditorApplication.timeSinceStartup;
            EditorApplication.update += Watchdog;
            if (!runtime.Build()) { Report.AppendLine("ERROR the runtime assembly could not start"); failed = true; Finish(); }
        }
        catch (Exception ex)
        {
            Report.AppendLine("ERROR " + ex.GetType().Name + ": " + ex.Message);
            failed = true;
            Finish();
        }
    }

    static void Collect(string which, CompilerMessage[] messages)
    {
        foreach (CompilerMessage m in messages)
        {
            if (m.type == CompilerMessageType.Error)
            {
                failed = true;
                Report.AppendLine("ERROR " + which + ": " + m.message);
            }
        }
    }

    static void Finish()
    {
        if (finished) return;
        finished = true;
        bool ok = !failed && runtimeDone && editorDone
            && File.Exists(Path.Combine(outDir, "PorterRuntime.dll")) && File.Exists(Path.Combine(outDir, "PorterEditor.dll"));
        File.WriteAllText(Path.Combine(projectRoot, "PorterDllBuild.txt"), (ok ? "OK\n" : "FAILED\n") + Report, new UTF8Encoding(false));
        EditorApplication.Exit(ok ? 0 : 1);
    }
}
#endif
