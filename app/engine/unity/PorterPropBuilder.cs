#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

public static partial class PorterPropBuilder
{
    const float CmToM = 0.01f;
    const float StreamColourPeakCap = 16f;
    const float LightIntensityScale = 1f;

    static List<string> log;
    static int missing;
    static bool loud;
    static List<string> missingNames = new List<string>();
    static string specFolder;
    static List<bool> hasKids;
    static string currentBlueprint = "";

    [MenuItem("Tools/Porter Build Prop Blueprint Prefabs")]
    static void Menu()
    {
        int made = 0;
        foreach (string guid in AssetDatabase.FindAssets("propspec t:TextAsset"))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (!path.EndsWith(".propspec.json")) continue;
            if (Build(path, true, true) != null) made++;
        }
        Debug.Log("Porter: built " + made + " prop blueprint prefab(s)");
    }

    public static GameObject Build(string specPath, bool force, bool allowPartial)
    {
        log = new List<string>();
        missing = 0;
        loud = allowPartial;
        missingNames.Clear();
        TextAsset asset = AssetDatabase.LoadAssetAtPath<TextAsset>(specPath);
        if (asset == null) return null;
        var spec = D(PorterMiniJson.Parse(asset.text));
        string bpName = S(spec["blueprint"]);
        currentBlueprint = bpName;
        specFolder = Path.GetDirectoryName(specPath).Replace('\\', '/');
        string prefabPath = specFolder + "/" + bpName + ".prefab";
        if (AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath) != null)
        {
            if (!force) return null;
            prefabPath = AssetDatabase.GenerateUniqueAssetPath(prefabPath);
        }
        var nodes = L(spec["nodes"]);
        hasKids = new List<bool>();
        for (int i = 0; i < nodes.Count; i++) hasKids.Add(false);
        for (int i = 0; i < nodes.Count; i++)
        {
            int pi = (int)N(D(nodes[i])["parent"], -1);
            if (pi >= 0) hasKids[pi] = true;
        }
        var objs = new List<GameObject>();
        placeholders.Clear();
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = D(nodes[i]);
            int parent = (int)N(n["parent"], -1);
            var go = new GameObject(S(n["name"]));
            if (parent >= 0) go.transform.SetParent(objs[parent].transform, false);
            ApplyTransform(go.transform, n);
            objs.Add(go);
            string kind = S(n["kind"]);
            if (kind == "mesh") BuildMesh(go, n, hasKids[i]);
            else if (kind == "light") BuildLight(go, n);
            else if (kind == "audio") BuildAudio(go, n);
            else if (kind == "particles") BuildParticles(go, n);
        }
        SpreadPlaceholders(objs[0]);
        if (missing > 0 && !allowPartial)
        {
            UnityEngine.Object.DestroyImmediate(objs[0]);
            string wait = "PorterPropWait:" + specPath;
            if (!SessionState.GetBool(wait, false))
            {
                SessionState.SetBool(wait, true);
                Debug.Log("Porter: " + bpName + " is waiting for " + string.Join(", ", missingNames) + " to import. If they are not coming, use Tools/Porter Build Prop Blueprint Prefabs to build it anyway");
            }
            return null;
        }
        var prefab = PrefabUtility.SaveAsPrefabAsset(objs[0], prefabPath);
        // after saving, so playing the systems to measure them cannot change the prefab
        Diagnose(objs[0]);
        UnityEngine.Object.DestroyImmediate(objs[0]);
        AssetDatabase.SaveAssets();
        var sb = new StringBuilder();
        sb.AppendLine("Porter: saved " + prefabPath);
        foreach (var l in log) sb.AppendLine(l);
        if (spec.ContainsKey("report"))
            foreach (var r in L(spec["report"])) sb.AppendLine("[extractor] " + S(r));
        Debug.Log(sb.ToString());
        return prefab;
    }

    static readonly List<ParticleSystem> placeholders = new List<ParticleSystem>();

    static void SpreadPlaceholders(GameObject root)
    {
        float radius = 0f;
        foreach (var r in root.GetComponentsInChildren<MeshRenderer>(true))
        {
            var half = r.bounds.extents;
            radius = Mathf.Max(radius, half.x, half.y, half.z);
        }
        if (radius <= 0f) radius = 1f;
        foreach (var ps in placeholders)
        {
            if (ps == null) continue;
            var shape = ps.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = radius;
            shape.scale = Vector3.one;
            var main = ps.main;
            if (!ps.velocityOverLifetime.enabled) main.startSpeed = radius * 0.06f;
            var size = ps.sizeOverLifetime;
            if (!size.enabled)
            {
                size.enabled = true;
                size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 1f, 1f, 0f));
            }
            log.Add("APPROX " + ps.gameObject.name + ": stand-in spread over a " + radius.ToString("0.##") + " m sphere (the size of the prop's meshes), drifting and shrinking");
        }
        placeholders.Clear();
    }

    static Vector3 P(Vector3 ue)
    {
        return new Vector3(ue.x, ue.z, ue.y);
    }

    static void ApplyTransform(Transform t, Dictionary<string, object> n)
    {
        var loc = V3(n["loc"]);
        var rot = V3(n["rot"]);
        var scl = V3(n["scale"]);
        t.localPosition = P(loc) * CmToM;
        t.localRotation = PorterBlueprintSetup.RotatorToQuaternion(rot.x, rot.y, rot.z);
        t.localScale = P(scl);
    }

    static void BuildMesh(GameObject go, Dictionary<string, object> n, bool hasChildren)
    {
        if (PorterBlueprintSetup.MeshArrivesMirroredX)
        {
            if (hasChildren)
            {
                var holder = new GameObject("Mesh");
                holder.transform.SetParent(go.transform, false);
                holder.transform.localScale = new Vector3(-1f, 1f, 1f);
                go = holder;
            }
            else
            {
                Vector3 ls = go.transform.localScale;
                go.transform.localScale = new Vector3(-ls.x, ls.y, ls.z);
            }
        }
        string meshName = S(n["mesh"]);
        var mesh = FindMesh(meshName);
        var mf = go.AddComponent<MeshFilter>();
        var mr = go.AddComponent<MeshRenderer>();
        if (mesh == null) Miss("mesh", meshName, meshWhy);
        else mf.sharedMesh = mesh;
        var slots = L(n["slots"]);
        var mats = new Material[slots.Count];
        for (int i = 0; i < slots.Count; i++)
        {
            string mn = S(D(slots[i])["material"]);
            mats[i] = FindMaterial(mn);
            if (mats[i] == null && !string.IsNullOrEmpty(mn)) Miss("material", mn, "its converted shader");
        }
        mr.sharedMaterials = mats;
        // The machine's screen is driven by gameplay: _S_Cooldown 1 shows the red battery (off), 0 shows the blue activated logo.
        // Props start activated, matching the blue hologram particles that are converted.
        foreach (var m in mats)
        {
            if (m != null && m.HasProperty("_S_Cooldown") && m.GetFloat("_S_Cooldown") != 0f)
            {
                m.SetFloat("_S_Cooldown", 0f);
                EditorUtility.SetDirty(m);
                log.Add("STATE " + m.name + ": _S_Cooldown set to 0 so the machine screen starts in its activated (blue) state; set it to 1 for the off/cooldown (red) state");
            }
        }
        if (mesh != null && mesh.subMeshCount != slots.Count)
            log.Add("CHECK mesh '" + meshName + "' has " + mesh.subMeshCount + " submeshes but the blueprint lists " + slots.Count + " material slots");
    }

    static string meshWhy = "";

    static Mesh MeshIn(string path, string name)
    {
        var all = AssetDatabase.LoadAllAssetsAtPath(path);
        Mesh first = null;
        for (int i = 0; i < all.Length; i++)
        {
            var m = all[i] as Mesh;
            if (m == null) continue;
            if (m.name == name) return m;
            if (first == null) first = m;
        }
        return first;
    }

    static Mesh FindMesh(string name)
    {
        meshWhy = "";
        if (string.IsNullOrEmpty(name))
        {
            meshWhy = "the blueprint names no mesh for it";
            return null;
        }
        var found = FindAsset<Mesh>(name);
        if (found != null) return found;
        string[] exts = { ".fbx", ".obj", ".dae" };
        var candidates = new List<string>();
        foreach (string ext in exts) candidates.Add(specFolder + "/Meshes/" + name + ext);
        foreach (string guid in AssetDatabase.FindAssets(name))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            if (Path.GetFileNameWithoutExtension(p) != name) continue;
            string e = Path.GetExtension(p).ToLowerInvariant();
            if (Array.IndexOf(exts, e) >= 0 && !candidates.Contains(p)) candidates.Add(p);
        }
        string existing = null;
        foreach (string c in candidates)
        {
            if (!File.Exists(c)) continue;
            existing = c;
            AssetDatabase.ImportAsset(c, ImportAssetOptions.ForceSynchronousImport);
            var m = MeshIn(c, name);
            if (m != null) return m;
        }
        if (existing != null)
        {
            meshWhy = "the file " + existing + " exists, but Unity found no mesh inside it after importing it (open it in the Project window and check the Model import settings and the Console for import errors)";
            return null;
        }
        foreach (string e in new[] { ".glb", ".gltf" })
        {
            string g = specFolder + "/Meshes/" + name + e;
            if (File.Exists(g))
            {
                meshWhy = g + " is a " + e + " file, which Unity cannot import; the .glb to .fbx conversion failed when the mesh was exported, so check the converter log for 'fbx conversion failed'";
                return null;
            }
        }
        meshWhy = "no " + name + ".fbx was found under " + specFolder + "/Meshes or anywhere else in the project";
        return null;
    }

    static void Miss(string what, string name, string hint)
    {
        missing++;
        missingNames.Add(name);
        if (loud) Debug.LogWarning("Porter: " + what + " " + name + " was not found in the project (" + hint + "), so its slot stays empty");
        log.Add("MISSING " + what + " '" + name + "': " + hint);
    }

    static void BuildLight(GameObject go, Dictionary<string, object> n)
    {
        if (S(n["lightType"]) == "Spot")
        {
            var lg = new GameObject("Light");
            lg.transform.SetParent(go.transform, false);
            lg.transform.localRotation = Quaternion.Euler(0f, 90f, 0f);
            go = lg;
        }
        var l = go.AddComponent<Light>();
        var c = L(n["color"]);
        l.color = new Color((float)N(c[0], 255) / 255f, (float)N(c[1], 255) / 255f, (float)N(c[2], 255) / 255f);
        l.type = S(n["lightType"]) == "Spot" ? LightType.Spot : LightType.Point;
        l.intensity = (float)N(n["intensity"], 1) * LightIntensityScale;
        l.range = (float)N(n["radius"], 1000) * CmToM;
        if (l.type == LightType.Spot) l.spotAngle = (float)N(n["outer"], 45) * 2f;
        l.shadows = B(n.ContainsKey("shadows") ? n["shadows"] : null, false) ? LightShadows.Soft : LightShadows.None;
    }

    static void BuildAudio(GameObject go, Dictionary<string, object> n)
    {
        if (!n.ContainsKey("cue") || n["cue"] == null) return;
        var cue = D(n["cue"]);
        bool awake = B(n["playOnAwake"], false);
        float cueVol = (float)N(cue["volumeMultiplier"], 1);
        var cueAtt = cue.ContainsKey("attenuation") ? D(cue["attenuation"]) : null;
        foreach (var wo in L(cue["waves"]))
        {
            var w = D(wo);
            string waveName = S(w["wave"]);
            var child = new GameObject(waveName);
            child.transform.SetParent(go.transform, false);
            var src = child.AddComponent<AudioSource>();
            var clip = FindAsset<AudioClip>(waveName);
            if (clip == null) Miss("sound", waveName, "the .wav in the Audio folder");
            src.clip = clip;
            src.playOnAwake = awake;
            src.loop = B(w["loop"], false);
            src.volume = Mathf.Clamp01(cueVol * (float)N(w["volume"], 1));
            src.pitch = (float)N(w["pitch"], 1);
            src.spatialBlend = 1f;
            var att = w.ContainsKey("attenuation") && w["attenuation"] != null ? D(w["attenuation"]) : cueAtt;
            if (att != null) ApplyAttenuation(src, att);
        }
    }

    static void ApplyAttenuation(AudioSource src, Dictionary<string, object> att)
    {
        float extent = (float)N(att["extent"], 0) * CmToM;
        float falloff = (float)N(att["falloff"], 0) * CmToM;
        string algo = S(att["algorithm"]);
        src.minDistance = Mathf.Max(0.01f, extent);
        src.maxDistance = Mathf.Max(src.minDistance + 0.01f, extent + falloff);
        if (algo == "Logarithmic") src.rolloffMode = AudioRolloffMode.Logarithmic;
        else if (algo == "Custom")
        {
            var keys = L(att["curve"]);
            var curve = new AnimationCurve();
            for (int i = 0; i < keys.Count; i++)
            {
                var k = L(keys[i]);
                curve.AddKey(new Keyframe((float)N(k[0], 0), (float)N(k[1], 0), 0f, 0f));
            }
            for (int i = 0; i < curve.length; i++) curve.SmoothTangents(i, 0f);
            src.rolloffMode = AudioRolloffMode.Custom;
            src.SetCustomCurve(AudioSourceCurveType.CustomRolloff, curve);
        }
        else src.rolloffMode = AudioRolloffMode.Linear;
    }

    static void BuildParticles(GameObject go, Dictionary<string, object> n)
    {
        if (!n.ContainsKey("system") || n["system"] == null) return;
        bool awake = B(n["playOnAwake"], true);
        foreach (var eo in L(D(n["system"])["emitters"]))
            BuildEmitter(go, D(eo), awake);
    }

    static void BuildEmitter(GameObject parent, Dictionary<string, object> e, bool awake)
    {
        var all = L(e["renderers"]);
        var rl = new List<object>();
        for (int i = 0; i < all.Count; i++)
        {
            var ri = D(all[i]);
            string rkind = ri.ContainsKey("type") ? S(ri["type"]) : "";
            if (rkind != "Sprite" && rkind != "Mesh" && rkind != "Light" && rkind != "Ribbon" && rkind != "Decal")
            {
                log.Add("NOT APPLIED " + S(e["name"]) + ": " + rkind + " renderer has no Particle System equivalent");
                continue;
            }
            rl.Add(all[i]);
        }
        if (all.Count > 0 && rl.Count == 0) return;
        var parts = new List<object>();
        foreach (var ro in rl) parts.AddRange(SplitMeshParts(D(ro), S(e["name"])));
        bool split = parts.Count != rl.Count;
        rl = parts;
        if (split || rl.Count != all.Count)
        {
            e = new Dictionary<string, object>(e);
            e["renderers"] = rl;
        }
        var picks = new List<int>();
        for (int i = 0; i < rl.Count; i++)
        {
            string t = S(D(rl[i])["type"]);
            if (t == "Mesh" || t == "Sprite" || t == "Ribbon" || t == "Light" || t == "Decal") picks.Add(i);
        }
        if (picks.Count < 2)
        {
            BuildEmitterOne(parent, e, awake, -1);
            return;
        }
        string baseName = S(e["name"]);
        int seed = 17;
        for (int i = 0; i < baseName.Length; i++) seed = seed * 31 + baseName[i];
        seed = Mathf.Abs(seed % 1000003) + 1;
        for (int k = 0; k < picks.Count; k++)
        {
            var copy = new Dictionary<string, object>(e);
            copy["renderers"] = new List<object> { rl[picks[k]] };
            if (k > 0) copy["name"] = baseName + "_Renderer" + (k + 1);
            BuildEmitterOne(parent, copy, awake, seed);
        }
        log.Add("UNVERIFIED " + baseName + ": Unity draws one renderer per Particle System, so its " + picks.Count + " renderers became " + picks.Count + " separate objects with identical settings and the same random seed; per-particle random values stay in step only as far as Unity's seeded randomness does");
    }

    // A Unity particle renderer keeps its second material slot for trails, so a mesh with several materials cannot be drawn by
    // one system. Each material's part of the mesh becomes its own system (same settings and random seed).
    static List<object> SplitMeshParts(Dictionary<string, object> r, string name)
    {
        var one = new List<object> { r };
        if (S(r["type"]) != "Mesh" || !r.ContainsKey("materials") || r["materials"] == null) return one;
        string facing = r.ContainsKey("facing") ? S(r["facing"]) : "Default";
        if (facing == "CameraPosition" || facing == "CameraPlane" || facing == "Velocity") return one;
        string meshName = S(r["mesh"]);
        if (r.ContainsKey("meshes") && r["meshes"] != null)
            foreach (var mo in L(r["meshes"]))
                if (!string.IsNullOrEmpty(S(mo)) && S(mo) != meshName) return one;
        var mats = L(r["materials"]);
        var mesh = FindMesh(meshName);
        if (mesh == null || mats.Count < 2 || mesh.subMeshCount < 2) return one;
        // two parts with converted shaders share one system: see MergeParts
        if (mats.Count == 2 && CanMerge(mesh, FindMaterial(S(mats[0])), FindMaterial(S(mats[1]))))
        {
            var whole = new Dictionary<string, object>(r);
            whole["mergeParts"] = true;
            whole.Remove("meshes");
            return new List<object> { whole };
        }
        var list = new List<object>();
        for (int k = 0; k < mesh.subMeshCount; k++)
        {
            var part = new Dictionary<string, object>(r);
            part["materials"] = new List<object> { mats[Mathf.Min(k, mats.Count - 1)] };
            part["submesh"] = (double)k; // N() only reads doubles: a boxed int came back as 0, so every system drew part 1
            part.Remove("meshes");
            list.Add(part);
        }
        log.Add("APPLIED " + name + ": mesh '" + meshName + "' has " + mesh.subMeshCount + " material parts; each is drawn by its own particle system, because Unity's particle renderer keeps the second material slot for trails");
        return list;
    }

    // The source of a converted shader that MergeParts can join: one surface program with the converter's vertex function
    static string ShaderSource(Material m)
    {
        if (m == null || m.shader == null) return null;
        string path = AssetDatabase.GetAssetPath(m.shader);
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".shader") || !File.Exists(path)) return null;
        string src = File.ReadAllText(path).Replace("\r\n", "\n");
        int at = src.IndexOf("CGPROGRAM", StringComparison.Ordinal);
        bool single = at >= 0 && src.IndexOf("CGPROGRAM", at + 9, StringComparison.Ordinal) < 0;
        return single && src.Contains("void vert(inout appdata_porter v, out Input o)") ? src : null;
    }

    // Everything that can rule a merge out is checked before the emitter is built, so that it can still be split instead
    static bool CanMerge(Mesh mesh, Material one, Material two)
    {
        string a = ShaderSource(one), b = ShaderSource(two);
        if (a == null || b == null || mesh.subMeshCount != 2) return false;
        // the first program draws first: a see-through first part would be painted over by a solid second part
        const string seeThrough = "\"Queue\"=\"Transparent";
        if (a.Contains(seeThrough) && !b.Contains(seeThrough)) return false;
        var uv = new List<Vector4>();
        mesh.GetUVs(0, uv);
        foreach (var u in uv)
            if (u.x < -4f || u.x >= 4f) return false;
        var first = new HashSet<int>(mesh.GetTriangles(0));
        foreach (int i in mesh.GetTriangles(1))
            if (first.Contains(i)) return false;
        return true;
    }

    // MERGE-TEXT-BEGIN
    // Makes the vertex function draw only its own part: the part number rides in UV0.x in steps of 8
    static string OnlyPart(string src, int part)
    {
        int at = src.IndexOf("void vert(inout appdata_porter v, out Input o)", StringComparison.Ordinal);
        int open = src.IndexOf('{', at);
        int depth = 0, close = -1;
        for (int i = open; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}' && --depth == 0) { close = i; break; }
        }
        string head = "\n            float porterPart = floor((v.texcoord.x + 4.0) / 8.0);\n            v.texcoord.x -= porterPart * 8.0;";
        string tail = "    if (abs(porterPart - " + part + ".0) > 0.5) v.vertex = float4(0.0, 0.0, 0.0, 1.0);\n        ";
        return src.Substring(0, open + 1) + head + src.Substring(open + 1, close - open - 1) + tail + src.Substring(close);
    }

    // One shader with two surface programs. The second one's properties get the suffix _P2 so that each keeps its own values.
    static string MergeShaderText(string first, string second, string shaderName)
    {
        first = OnlyPart(first, 0);
        second = OnlyPart(second, 1);
        var decl = new System.Text.RegularExpressions.Regex(@"^[ \t]*(?:\[[^\]\n]*\][ \t]*)*(_\w+)[ \t]*\(", System.Text.RegularExpressions.RegexOptions.Multiline);
        int sub2 = second.IndexOf("SubShader", StringComparison.Ordinal);
        var names = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in decl.Matches(second.Substring(0, sub2))) names.Add(m.Groups[1].Value);
        foreach (var n in names)
            second = System.Text.RegularExpressions.Regex.Replace(second,
                @"(?<![A-Za-z0-9_])(sampler|uv|uv2)?(" + n + @")(?=(?:_ST|_TexelSize|_HDR)?(?![A-Za-z0-9_]))", "$1$2_P2");

        // properties of the second shader
        sub2 = second.IndexOf("SubShader", StringComparison.Ordinal);
        int propOpen = second.IndexOf('{', second.IndexOf("Properties", StringComparison.Ordinal));
        int propClose = second.LastIndexOf('}', sub2);
        string props2 = second.Substring(propOpen + 1, propClose - propOpen - 1);

        // render states and program of the second shader
        int tags2 = second.IndexOf("Tags", sub2, StringComparison.Ordinal);
        int tagsEnd2 = second.IndexOf('}', tags2) + 1;
        int end2 = second.IndexOf("ENDCG", StringComparison.Ordinal) + 5;
        string body2 = second.Substring(tagsEnd2, end2 - tagsEnd2);

        int sub1 = first.IndexOf("SubShader", StringComparison.Ordinal);
        int close1 = first.LastIndexOf('}', sub1);
        first = first.Substring(0, close1) + props2 + first.Substring(close1);

        // one material has one queue: the see-through part needs Transparent, or the sky is drawn over it
        sub1 = first.IndexOf("SubShader", StringComparison.Ordinal);
        int tags1 = first.IndexOf("Tags", sub1, StringComparison.Ordinal);
        int tagsEnd1 = first.IndexOf('}', tags1) + 1;
        string tagsText = second.Substring(tags2, tagsEnd2 - tags2);
        first = first.Substring(0, tags1) + tagsText + first.Substring(tagsEnd1);

        int end1 = first.IndexOf("ENDCG", StringComparison.Ordinal) + 5;
        first = first.Substring(0, end1) + "\n\n        // second part of the mesh\n        Blend Off\n        ZWrite On" + body2 + first.Substring(end1);

        int q = first.IndexOf('"');
        return first.Substring(0, q + 1) + shaderName + first.Substring(first.IndexOf('"', q + 1));
    }
    // MERGE-TEXT-END

    // A mesh with two materials on one Particle System: Unity draws only the first material slot for mesh particles, so the
    // two converted shaders become one shader with two passes, and every vertex is marked with the part it belongs to
    static void MergeParts(ParticleSystemRenderer pr, string name)
    {
        var mats = pr.sharedMaterials;
        var src = pr.mesh;
        string a = mats.Length == 2 ? ShaderSource(mats[0]) : null;
        string b = mats.Length == 2 ? ShaderSource(mats[1]) : null;
        if (a == null || b == null || src == null || src.subMeshCount != 2)
        {
            log.Add("CHECK " + name + ": the two mesh parts could not be merged, so the second material is not drawn");
            return;
        }
        string tag = Safe(currentBlueprint) + "_" + Safe(name) + "_merged";
        string meshDir = specFolder + "/ParticleMeshes";
        if (!AssetDatabase.IsValidFolder(meshDir)) AssetDatabase.CreateFolder(specFolder, "ParticleMeshes");

        // copy the mesh, move part 2's UV0 by 8 and put both parts in one submesh
        var merged = UnityEngine.Object.Instantiate(src);
        merged.name = tag;
        var uv = new List<Vector4>();
        merged.GetUVs(0, uv);
        while (uv.Count < merged.vertexCount) uv.Add(Vector4.zero);
        var moved = new HashSet<int>();
        foreach (int i in src.GetTriangles(1))
            if (moved.Add(i)) { var u = uv[i]; u.x += 8f; uv[i] = u; }
        merged.SetUVs(0, uv);
        var tris = new List<int>(src.GetTriangles(0));
        tris.AddRange(src.GetTriangles(1));
        merged.subMeshCount = 1;
        merged.SetTriangles(tris, 0);
        string meshPath = meshDir + "/" + tag + ".asset";
        AssetDatabase.DeleteAsset(meshPath);
        AssetDatabase.CreateAsset(merged, meshPath);

        string shaderPath = specFolder + "/" + tag + ".shader";
        File.WriteAllText(shaderPath, MergeShaderText(a, b, "UEPort/Merged/" + tag));
        AssetDatabase.ImportAsset(shaderPath, ImportAssetOptions.ForceSynchronousImport);
        var shader = AssetDatabase.LoadAssetAtPath<Shader>(shaderPath);
        if (shader == null || ShaderUtil.ShaderHasError(shader))
        {
            log.Add("CHECK " + name + ": the merged shader did not compile, so the second material is not drawn");
            return;
        }

        var mat = new Material(mats[0]);
        mat.name = tag;
        mat.shader = shader;
        var m2 = mats[1];
        for (int i = 0; i < ShaderUtil.GetPropertyCount(m2.shader); i++)
        {
            string p = ShaderUtil.GetPropertyName(m2.shader, i), to = p + "_P2";
            if (!mat.HasProperty(to)) continue;
            var type = ShaderUtil.GetPropertyType(m2.shader, i);
            if (type == ShaderUtil.ShaderPropertyType.TexEnv)
            {
                mat.SetTexture(to, m2.GetTexture(p));
                mat.SetTextureScale(to, m2.GetTextureScale(p));
                mat.SetTextureOffset(to, m2.GetTextureOffset(p));
            }
            else if (type == ShaderUtil.ShaderPropertyType.Color) mat.SetColor(to, m2.GetColor(p));
            else if (type == ShaderUtil.ShaderPropertyType.Vector) mat.SetVector(to, m2.GetVector(p));
            else mat.SetFloat(to, m2.GetFloat(p));
        }
        mat.renderQueue = -1;
        string matPath = specFolder + "/" + tag + ".mat";
        AssetDatabase.DeleteAsset(matPath);
        AssetDatabase.CreateAsset(mat, matPath);

        pr.mesh = merged;
        pr.sharedMaterials = new[] { mat };
        log.Add("APPLIED " + name + ": both material parts of the mesh are drawn by one Particle System, with one merged material");
    }

    // A copy of one material part of a mesh, holding only that part's vertices
    static Mesh SubMeshOnly(Mesh src, string meshName, int part)
    {
        try
        {
            string dir = specFolder + "/ParticleMeshes";
            if (!AssetDatabase.IsValidFolder(dir)) AssetDatabase.CreateFolder(specFolder, "ParticleMeshes");
            string assetName = Safe(meshName) + "_part" + (part + 1);
            string path = dir + "/" + assetName + ".asset";
            var tris = src.GetTriangles(part);
            var map = new Dictionary<int, int>();
            var used = new List<int>();
            for (int i = 0; i < tris.Length; i++)
            {
                int to;
                if (!map.TryGetValue(tris[i], out to)) { to = used.Count; map[tris[i]] = to; used.Add(tris[i]); }
                tris[i] = to;
            }
            if (used.Count == 0) return null;
            var existing = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            var m = existing != null ? existing : new Mesh();
            m.Clear();
            m.name = assetName;
            m.indexFormat = src.indexFormat;
            var v = src.vertices; var n = src.normals; var t = src.tangents; var c = src.colors32;
            m.vertices = used.ConvertAll(i => v[i]).ToArray();
            if (n.Length == v.Length) m.normals = used.ConvertAll(i => n[i]).ToArray();
            if (t.Length == v.Length) m.tangents = used.ConvertAll(i => t[i]).ToArray();
            if (c.Length == v.Length) m.colors32 = used.ConvertAll(i => c[i]).ToArray();
            for (int ch = 0; ch < 8; ch++)
            {
                var uvs = new List<Vector4>();
                src.GetUVs(ch, uvs);
                if (uvs.Count == v.Length) m.SetUVs(ch, used.ConvertAll(i => uvs[i]));
            }
            m.SetTriangles(tris, 0);
            m.RecalculateBounds();
            if (existing == null) AssetDatabase.CreateAsset(m, path);
            else EditorUtility.SetDirty(m);
            return m;
        }
        catch (Exception ex)
        {
            log.Add("CHECK could not copy part " + (part + 1) + " of mesh '" + meshName + "': " + ex.Message);
            return null;
        }
    }

    // Fraction of a very long particle life that Unreal's real curves run over; the last value is held after it (particles that never die in Unreal)
    static float holdFrac = 1f;

    static void BuildEmitterOne(GameObject parent, Dictionary<string, object> e, bool awake, int sharedSeed)
    {
        holdFrac = e.ContainsKey("holdFrac") && e["holdFrac"] != null ? Mathf.Clamp((float)N(e["holdFrac"], 1), 1e-6f, 1f) : 1f;
        string name = S(e["name"]);
        var mod = D(e["modules"]);
        var rends = L(e["renderers"]);
        string rtype = rends.Count > 0 ? S(D(rends[0])["type"]) : "";
        var go = new GameObject(name);
        go.transform.SetParent(parent.transform, false);

        Vector3 posMin = Vector3.zero, posMax = Vector3.zero;
        bool hasPos = mod.ContainsKey("position") && mod["position"] != null;
        if (hasPos) VecRange(mod["position"], out posMin, out posMax);

        var ps = go.AddComponent<ParticleSystem>();
        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        if (sharedSeed >= 0)
        {
            ps.useAutoRandomSeed = false;
            ps.randomSeed = (uint)sharedSeed;
        }
        var pr = go.GetComponent<ParticleSystemRenderer>();
        pr.minParticleSize = 0f;
        pr.maxParticleSize = 555f;
        var main = ps.main;
        var loop = D(e["loop"]);

        float dmin, dmax;
        ScalarRange(loop["duration"], 1.0, out dmin, out dmax);
        main.duration = Mathf.Max(0.05f, dmin);
        main.loop = S(loop["behavior"]) != "Once";
        main.playOnAwake = awake;
        bool worldSpace = e.ContainsKey("local") && !B(e["local"], true);
        main.simulationSpace = worldSpace ? ParticleSystemSimulationSpace.World : ParticleSystemSimulationSpace.Local;
        main.scalingMode = ParticleSystemScalingMode.Hierarchy;
        main.maxParticles = ParticleCap(e);
        main.startSpeed = 0f;
        if (B(loop["delayEnabled"], false) && loop["delay"] != null)
        {
            float a, b;
            ScalarRange(loop["delay"], 0, out a, out b);
            main.startDelay = new ParticleSystem.MinMaxCurve(a, b);
        }

        float lmin, lmax;
        ScalarRange(mod.ContainsKey("lifetime") ? mod["lifetime"] : null, 1.0, out lmin, out lmax);
        main.startLifetime = new ParticleSystem.MinMaxCurve(lmin, lmax);

        Color cmin = Color.white, cmax = Color.white;
        if (mod.ContainsKey("color") && mod["color"] != null) ColorRange(mod["color"], out cmin, out cmax);
        main.startColor = new ParticleSystem.MinMaxGradient(cmin.gamma, cmax.gamma);

        var emission = ps.emission;
        emission.rateOverTime = 0f;
        var bursts = new List<ParticleSystem.Burst>();
        foreach (var so in L(e["spawn"]))
        {
            var s = D(so);
            string st = S(s["type"]);
            if (st == "Burst")
            {
                float a, b;
                ScalarRange(s["amount"], 1, out a, out b);
                bursts.Add(new ParticleSystem.Burst((float)N(s["time"], 0), (short)Mathf.RoundToInt(a), (short)Mathf.RoundToInt(b)));
            }
            else if (st == "Rate")
            {
                float a, b;
                ScalarRange(s["rate"], 0, out a, out b);
                emission.rateOverTime = new ParticleSystem.MinMaxCurve(a, b);
            }
            else log.Add("UNSUPPORTED spawn type " + st + " in " + name);
        }
        emission.SetBursts(bursts.ToArray());

        BuildShape(ps, mod, name, hasPos, posMin, posMax, e);
        BuildVelocity(ps, mod, lmin, lmax, name);
        BuildForces(ps, mod, name);
        BuildMotionFit(ps, mod, name);

        bool isMesh = rtype == "Mesh";
        bool isRibbon = rtype == "Ribbon";
        bool isLight = rtype == "Light";
        bool isDecal = rtype == "Decal";
        bool tendrilParticle = false;
        if (isMesh) BuildMeshParticle(ps, pr, mod, D(rends[0]), name);
        else if (isRibbon) { tendrilParticle = BuildTendrils(ps, pr, mod, D(rends[0]), name); if (!tendrilParticle) BuildRibbonParticle(ps, pr, mod, D(rends[0]), name); }
        else if (isLight) BuildLightParticle(ps, pr, mod, D(rends[0]), name);
        else BuildSpriteParticle(ps, pr, mod, rends.Count > 0 ? D(rends[0]) : null, name, e.ContainsKey("placeholder") && B(e["placeholder"], false));
        if (isDecal) BuildDecalParticle(pr, name);
        if (!isRibbon && !isLight) BuildRotation(ps, mod, isMesh, name);
        if (!isRibbon && !isLight) BuildRotationFit(ps, mod, name);
        if (isMesh) BuildMeshSpin(ps, mod, name);
        if (isMesh) FaceFlatMesh(ps, pr, name);
        if (!tendrilParticle) BuildRadialBirth(ps, mod, name);
        BuildOrbit(ps, mod, lmin, lmax, name);
        NoFlatShape(ps);
        if (rends.Count > 0 && D(rends[0]).ContainsKey("castShadows") && B(D(rends[0])["castShadows"], false))
            pr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
        if (e.ContainsKey("unhandledModules") && L(e["unhandledModules"]).Count > 0)
        {
            var names = new List<string>();
            foreach (var u in L(e["unhandledModules"])) names.Add(S(u));
            log.Add("NOT APPLIED " + name + ": Niagara modules with no Unity mapping yet: " + string.Join(", ", names.ToArray()));
        }
        if (mod.ContainsKey("subUV") && mod["subUV"] != null && rtype != "Sprite")
        {
            var su = D(mod["subUV"]);
            log.Add("NOT APPLIED " + name + ": SubUV animation (" + S(su["frames"]) + " frames, mode " + S(su["mode"]) + "); only sprite emitters get sheet animation");
        }

        bool streamed = !isRibbon && !isLight && BuildColorStreams(ps, pr, mod, name, rends.Count > 0 ? D(rends[0]) : null);
        ApplyRendererSettings(pr, rends.Count > 0 ? D(rends[0]) : null, name);
        ApplyViewFade(pr, mod, name, streamed);
        if (!streamed && !tendrilParticle && mod.ContainsKey("scaleColor") && mod["scaleColor"] != null)
        {
            var values = L(D(mod["scaleColor"])["values"]);
            float maxScale;
            var g = BuildGradient(values, out maxScale);
            var col = ps.colorOverLifetime;
            col.enabled = true;
            col.color = new ParticleSystem.MinMaxGradient(g);
            if (maxScale > 1.001f) log.Add("APPROX " + name + ": colour scale up to " + maxScale.ToString("0.###") + " normalised to 1 (particle vertex colours are LDR)");
        }
        if (tendrilParticle)
        {
            // the baked tendril playback does not match Niagara's ribbons yet: the emitter still converts (mesh, textures, material), but its object starts switched off
            go.SetActive(false);
            log.Add("APPROX " + name + ": tendril emitter kept in the prefab as a disabled object; it does not look like the Unreal ribbons yet, tick the object on to try it");
        }
        if (e.ContainsKey("placeholder") && B(e["placeholder"], false))
        {
            if (!mod.ContainsKey("position") || mod["position"] == null) placeholders.Add(ps);
            log.Add("APPROX " + name + ": GPU emitter shown as a stand-in; its real simulation is only in the GPU shader");
            if (e.ContainsKey("startOff") && B(e["startOff"], false))
            {
                go.SetActive(false);
                log.Add("APPROX " + name + ": no colour or size of its own could be read, so it starts switched off; tick the object on to see the guess");
            }
        }
        if (!isLight) KeepVertexColor(pr, name);
        if (rends.Count > 0 && D(rends[0]).ContainsKey("mergeParts")) MergeParts(pr, name);
        KeepRunning(ps, e, lmin, name);
    }

    static void KeepVertexColor(ParticleSystemRenderer pr, string name)
    {
        var mats = pr.sharedMaterials;
        string ownTail = "_" + Safe(currentBlueprint) + "_" + Safe(name);
        bool changed = false;
        for (int i = 0; i < mats.Length; i++)
        {
            var m = mats[i];
            if (m == null || !m.HasProperty("_S_Use_Vertex_Color") || m.GetFloat("_S_Use_Vertex_Color") > 0.5f) continue;
            if (!m.name.EndsWith(ownTail) && !m.name.EndsWith(ownTail + "_params")) m = ScalarCopy(m, name);
            m.SetFloat("_S_Use_Vertex_Color", 1f);
            EditorUtility.SetDirty(m);
            mats[i] = m;
            changed = true;
        }
        if (changed) pr.sharedMaterials = mats;
    }

    static void KeepRunning(ParticleSystem ps, Dictionary<string, object> e, float lmin, string name)
    {
        var main = ps.main;
        int alive = (int)N(e.ContainsKey("maxAlive") ? e["maxAlive"] : null, 0);
        var times = new List<float>();
        int burst = 0;
        bool rate = false;
        foreach (var so in L(e["spawn"]))
        {
            var s = D(so);
            if (S(s["type"]) == "Rate") rate = true;
            if (S(s["type"]) != "Burst") continue;
            float a, b;
            ScalarRange(s["amount"], 1, out a, out b);
            burst += Mathf.RoundToInt(Mathf.Max(a, b));
            times.Add((float)N(s["time"], 0));
        }
        if (lmin >= 3599f)
        {
            main.loop = true;
            main.maxParticles = Mathf.Max(1, alive > 0 ? alive : burst);
            log.Add("APPLIED " + name + ": its particles never die, so it loops and holds at most " + main.maxParticles + " of them");
            return;
        }
        if (main.loop || rate || times.Count < 3) return;
        times.Sort();
        float step = (times[times.Count - 1] - times[0]) / (times.Count - 1);
        if (step <= 0f) return;
        for (int i = 1; i < times.Count; i++)
            if (Mathf.Abs(times[i] - times[i - 1] - step) > step * 0.1f) return;
        float period = times[times.Count - 1] - times[0] + step;
        if (main.duration - times[times.Count - 1] > step * 1.1f) return;
        main.duration = times[0] + period;
        main.loop = true;
        log.Add("APPROX " + name + ": evenly spaced bursts, so it loops every " + main.duration.ToString("0.##") + " s");
    }

    static int ParticleCap(Dictionary<string, object> e)
    {
        int alive = (int)N(e.ContainsKey("maxAlive") ? e["maxAlive"] : null, 0);
        int burst = 0;
        foreach (var so in L(e["spawn"]))
        {
            var s = D(so);
            if (S(s["type"]) != "Burst") continue;
            float a, b;
            ScalarRange(s["amount"], 1, out a, out b);
            burst += Mathf.RoundToInt(Mathf.Max(a, b));
        }
        int peak = Mathf.Max(alive, burst);
        if (peak <= 0) return 2000;
        return Mathf.Clamp(Mathf.CeilToInt(peak * 1.5f) + 16, 64, 50000);
    }

    static void BuildLightParticle(ParticleSystem ps, ParticleSystemRenderer pr, Dictionary<string, object> mod, Dictionary<string, object> r, string name)
    {
        pr.renderMode = ParticleSystemRenderMode.None;
        float range = (float)N(r["radiusScale"], 1);
        Color c = Color.white;
        if (mod.ContainsKey("scaleColor") && mod["scaleColor"] != null)
        {
            var v = L(D(mod["scaleColor"])["values"]);
            var first = D(v[0]);
            float rr = (float)N(first["R"], 1), gg = (float)N(first["G"], 1), bb = (float)N(first["B"], 1);
            float m = Mathf.Max(rr, Mathf.Max(gg, bb));
            if (m > 0f) c = new Color(rr / m, gg / m, bb / m);
        }
        bool fromReplay = false;
        if (r.ContainsKey("streams") && r["streams"] != null)
        {
            var st = D(r["streams"]);
            if (st.ContainsKey("radius") && st["radius"] != null && L(st["radius"]).Count > 0)
            {
                var radii = L(st["radius"]);
                float radiusSum = 0f;
                foreach (var rv in radii) radiusSum += (float)N(rv, 0);
                float meanRadius = radiusSum / radii.Count;
                if (meanRadius > 0f)
                {
                    range = meanRadius * (float)N(r["radiusScale"], 1) * CmToM;
                    fromReplay = true;
                }
            }
            if (st.ContainsKey("color") && st["color"] != null && L(st["color"]).Count > 0)
            {
                float sumR = 0f, sumG = 0f, sumB = 0f;
                foreach (var co in L(st["color"]))
                {
                    var cd = D(co);
                    sumR += Mathf.Max(0f, (float)N(cd["r"], 0));
                    sumG += Mathf.Max(0f, (float)N(cd["g"], 0));
                    sumB += Mathf.Max(0f, (float)N(cd["b"], 0));
                }
                float sumMax = Mathf.Max(sumR, Mathf.Max(sumG, sumB));
                if (sumMax > 0f)
                {
                    c = new Color(sumR / sumMax, sumG / sumMax, sumB / sumMax);
                    fromReplay = true;
                }
            }
        }
        var temp = new GameObject(Safe(name) + "_Light");
        var l = temp.AddComponent<Light>();
        l.type = LightType.Point;
        l.shadows = LightShadows.None;
        l.range = range;
        l.color = c.gamma;
        l.intensity = 1f;
        string lightPath = specFolder + "/" + Safe(name) + "_Light.prefab";
        var saved = PrefabUtility.SaveAsPrefabAsset(temp, lightPath);
        UnityEngine.Object.DestroyImmediate(temp);
        var lights = ps.lights;
        lights.enabled = true;
        lights.light = saved != null ? saved.GetComponent<Light>() : null;
        lights.ratio = 1f;
        lights.useRandomDistribution = false;
        lights.useParticleColor = false;
        lights.sizeAffectsRange = false;
        lights.alphaAffectsIntensity = false;
        lights.range = new ParticleSystem.MinMaxCurve(1f);
        bool faded = false;
        if (mod.ContainsKey("scaleColor") && mod["scaleColor"] != null)
        {
            var vals = L(D(mod["scaleColor"])["values"]);
            var peaks = new float[vals.Count];
            float top = 0f;
            for (int i = 0; i < vals.Count; i++)
            {
                var kv = D(vals[i]);
                peaks[i] = Mathf.Max((float)N(kv["R"], 1), Mathf.Max((float)N(kv["G"], 1), (float)N(kv["B"], 1)));
                top = Mathf.Max(top, peaks[i]);
            }
            if (top > 0f && vals.Count > 1)
            {
                var curve = new AnimationCurve();
                for (int i = 0; i < peaks.Length; i++) curve.AddKey(i / (float)(peaks.Length - 1), peaks[i] / top);
                for (int i = 0; i < curve.length; i++) curve.SmoothTangents(i, 0f);
                if (holdFrac < 0.999f) curve = Squeeze(curve, holdFrac, curve[curve.length - 1].value);
                lights.intensity = new ParticleSystem.MinMaxCurve(1f, curve);
                faded = true;
            }
        }
        if (!faded) lights.intensity = new ParticleSystem.MinMaxCurve(1f);
        log.Add("APPROX " + name + ": light renderer built as the Particle System Lights module with its own light prefab " + Safe(name) + "_Light.prefab (range " + range.ToString("0.##") + " m, " + (fromReplay ? "colour and range are the replayed light's averages" : "colour from the first colour-scale key") + ", intensity " + (faded ? "follows the colour scale over the particle's life" : "constant 1") + "); a light exists for each live particle, up to the module's Max Lights");
    }

    static void BuildDecalParticle(ParticleSystemRenderer pr, string name)
    {
        pr.renderMode = ParticleSystemRenderMode.HorizontalBillboard;
        log.Add("APPROX " + name + ": decal renderer built as a Horizontal Billboard particle lying flat on the ground (a Particle System cannot project onto surfaces); the decal material's texture and tint are used and it does not wrap over uneven ground");
    }

    static bool ReplayRange(Dictionary<string, object> e, out Vector3 lo, out Vector3 hi)
    {
        lo = hi = Vector3.zero;
        if (e == null || !e.ContainsKey("replayPosition") || e["replayPosition"] == null) return false;
        var r = D(e["replayPosition"]);
        if (r == null || !r.ContainsKey("min") || !r.ContainsKey("max")) return false;
        if ((int)N(r.ContainsKey("births") ? r["births"] : null, 0) < 6) return false;
        lo = V3(r["min"]);
        hi = V3(r["max"]);
        return true;
    }

    static void ShapeSupport(Dictionary<string, object> s, string prim, out Vector3 lo, out Vector3 hi)
    {
        lo = hi = Vector3.zero;
        float a, b;
        if (prim == "Box")
        {
            Vector3 size = VecMid(s.ContainsKey("boxSize") ? s["boxSize"] : null, new Vector3(100f, 100f, 100f));
            hi = new Vector3(Mathf.Abs(size.x), Mathf.Abs(size.y), Mathf.Abs(size.z)) * 0.5f;
            lo = -hi;
        }
        else if (prim == "Plane")
        {
            Vector3 size = VecMid(s.ContainsKey("planeSize") ? s["planeSize"] : null, new Vector3(100f, 100f, 0f));
            hi = new Vector3(Mathf.Abs(size.x), Mathf.Abs(size.y), 0f) * 0.5f;
            lo = -hi;
        }
        else if (prim == "Cylinder")
        {
            ScalarRange(s.ContainsKey("cylinderRadius") ? s["cylinderRadius"] : null, 100, out a, out b);
            float h1, h2, m1, m2;
            ScalarRange(s.ContainsKey("cylinderHeight") ? s["cylinderHeight"] : null, 100, out h1, out h2);
            ScalarRange(s.ContainsKey("heightMidpoint") ? s["heightMidpoint"] : null, 0.5, out m1, out m2);
            float r = Mathf.Max(Mathf.Abs(a), Mathf.Abs(b));
            float h = Mathf.Max(Mathf.Abs(h1), Mathf.Abs(h2));
            float mid = (m1 + m2) * 0.5f;
            lo = new Vector3(-r, -r, -mid * h);
            hi = new Vector3(r, r, (1f - mid) * h);
        }
        else if (prim == "Ring")
        {
            ScalarRange(s.ContainsKey("ringRadius") ? s["ringRadius"] : null, 100, out a, out b);
            float r = Mathf.Max(Mathf.Abs(a), Mathf.Abs(b));
            lo = new Vector3(-r, -r, 0f);
            hi = new Vector3(r, r, 0f);
        }
        else
        {
            ScalarRange(s.ContainsKey("sphereRadius") ? s["sphereRadius"] : null, 100, out a, out b);
            float r = Mathf.Max(Mathf.Abs(a), Mathf.Abs(b));
            lo = new Vector3(-r, -r, -r);
            hi = new Vector3(r, r, r);
        }
    }

    // The converter looked at where the replay's particles were born and found a round or flat shape (not a box).
    static bool ApplyFittedShape(ParticleSystem.ShapeModule shape, Dictionary<string, object> mod, string name)
    {
        if (!mod.ContainsKey("positionShape") || mod["positionShape"] == null) return false;
        var f = D(mod["positionShape"]);
        if (f == null || !f.ContainsKey("kind") || !f.ContainsKey("center") || !f.ContainsKey("extent")) return false;
        string kind = S(f["kind"]);
        Vector3 c = V3(f["center"]), ext = V3(f["extent"]);
        ext = new Vector3(Mathf.Abs(ext.x), Mathf.Abs(ext.y), Mathf.Abs(ext.z));
        float inner = Mathf.Clamp01((float)N(f.ContainsKey("inner") ? f["inner"] : null, 0));
        float thick = (kind == "shell" || kind == "ring") ? Mathf.Clamp01(1f - inner) : 1f;
        shape.rotation = Vector3.zero;
        shape.position = P(c) * CmToM;
        if (kind == "sphere" || kind == "shell")
        {
            float rad = Mathf.Max(0.01f, Mathf.Max(ext.x, Mathf.Max(ext.y, ext.z)));
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = rad * CmToM;
            shape.radiusThickness = thick;
            Vector3 u = P(ext) / rad;
            shape.scale = new Vector3(Mathf.Max(u.x, 0.001f), Mathf.Max(u.y, 0.001f), Mathf.Max(u.z, 0.001f));
            log.Add("SHAPE " + name + ": Unity Sphere (" + (kind == "shell" ? "surface" : "filled") + "), radius " + (rad * CmToM).ToString("0.###") + " m, scale " + shape.scale.ToString("0.###") + ", fitted to where the replay's particles were born");
            return true;
        }
        if (kind == "edges")
        {
            shape.shapeType = ParticleSystemShapeType.BoxEdge;
            shape.boxThickness = Vector3.zero;
            Vector3 full = P(ext) * (2f * CmToM);
            shape.scale = new Vector3(Mathf.Max(full.x, 0.001f), Mathf.Max(full.y, 0.001f), Mathf.Max(full.z, 0.001f));
            log.Add("SHAPE " + name + ": Unity BoxEdge, fitted to where the replay's particles were born");
            return true;
        }
        if (kind == "line")
        {
            shape.shapeType = ParticleSystemShapeType.SingleSidedEdge;
            shape.radius = Mathf.Max(0.0001f, (float)N(f["half"], 0) * CmToM);
            shape.scale = Vector3.one;
            shape.rotation = Quaternion.FromToRotation(Vector3.right, P(V3(f["dir"]))).eulerAngles;
            log.Add("SHAPE " + name + ": Unity Edge (a line), fitted to where the replay's particles were born");
            return true;
        }
        if (kind == "cone")
        {
            float length = (float)N(f["half"], 0) * 2f, wide = (float)N(f["radius"], 0);
            shape.shapeType = ParticleSystemShapeType.ConeVolume;
            shape.angle = Mathf.Atan2(wide, length) * Mathf.Rad2Deg;
            shape.radius = 0.0001f;
            shape.radiusThickness = 1f;
            shape.length = length * CmToM;
            shape.scale = Vector3.one;
            shape.rotation = Quaternion.LookRotation(P(V3(f["dir"]))).eulerAngles;
            log.Add("SHAPE " + name + ": Unity Cone volume, angle " + shape.angle.ToString("0.#") + ", length " + shape.length.ToString("0.###") + " m, fitted to where the replay's particles were born (Unity spreads them a little differently inside it)");
            return true;
        }
        if (kind != "disc" && kind != "ring" && kind != "rect") return false;
        string thin = f.ContainsKey("thin") ? S(f["thin"]) : "z";
        float a, b;      // the two in-plane extents, in the shape's own x and y
        if (thin == "x") { a = ext.y; b = ext.z; shape.rotation = new Vector3(0f, 90f, 0f); }
        else if (thin == "y") { a = ext.x; b = ext.z; }
        else { a = ext.x; b = ext.y; shape.rotation = new Vector3(-90f, 0f, 0f); }
        float r = Mathf.Max(0.01f, Mathf.Max(a, b));
        if (kind == "rect")
        {
            shape.shapeType = ParticleSystemShapeType.Rectangle;
            shape.scale = new Vector3(Mathf.Max(a * 2f * CmToM, 0.001f), Mathf.Max(b * 2f * CmToM, 0.001f), 1f);
        }
        else
        {
            shape.shapeType = ParticleSystemShapeType.Circle;
            shape.radius = r * CmToM;
            shape.radiusThickness = thick;
            shape.arc = 360f;
            shape.scale = new Vector3(Mathf.Max(a / r, 0.001f), Mathf.Max(b / r, 0.001f), 1f);
        }
        log.Add("SHAPE " + name + ": Unity " + shape.shapeType + " (flat across " + (thin == "x" ? "y,z" : thin == "y" ? "x,z" : "x,y") + "), " + a.ToString("0.#") + " x " + b.ToString("0.#") + " cm, fitted to where the replay's particles were born");
        return true;
    }

    static void ApplyBox(ParticleSystem.ShapeModule shape, Vector3 lo, Vector3 hi)
    {
        Vector3 c = P((lo + hi) * 0.5f) * CmToM;
        Vector3 e = P(hi - lo) * CmToM;
        shape.shapeType = ParticleSystemShapeType.Box;
        shape.rotation = Vector3.zero;
        shape.scale = new Vector3(Mathf.Max(Mathf.Abs(e.x), 0.001f), Mathf.Max(Mathf.Abs(e.y), 0.001f), Mathf.Max(Mathf.Abs(e.z), 0.001f));
        shape.position = c;
    }

    static string Cm3(Vector3 v)
    {
        return "(" + v.x.ToString("0.#") + ", " + v.y.ToString("0.#") + ", " + v.z.ToString("0.#") + ")";
    }

    static void BuildShape(ParticleSystem ps, Dictionary<string, object> mod, string name, bool hasPos, Vector3 posMin, Vector3 posMax, Dictionary<string, object> emitter)
    {
        var shape = ps.shape;
        Vector3 mid = (posMin + posMax) * 0.5f;
        bool hasShape = mod.ContainsKey("shape") && mod["shape"] != null;
        string vtype = mod.ContainsKey("velocityType") ? S(mod["velocityType"]) : "";
        Vector3 rLo, rHi;
        bool hasReplay = ReplayRange(emitter, out rLo, out rHi);
        if (vtype == "InCone" || vtype == "FromPoint")
        {
            if (!hasShape && (!hasPos || (posMax - posMin).sqrMagnitude <= 0f))
            {
                BuildDirectionalVelocity(ps, mod, name, vtype, mid);
                return;
            }
            log.Add("NOT APPLIED " + name + ": " + vtype + " velocity, because a shape or position range already drives the particle shape in Unity (its shape module sets position and direction together)");
        }
        if (hasShape)
        {
            var s = D(mod["shape"]);
            string prim = S(s["primitive"]);
            float a, b;
            shape.enabled = true;
            Vector3 offUE = s.ContainsKey("offset") && s["offset"] != null ? VecMid(s["offset"], Vector3.zero) : Vector3.zero;
            Vector3 off = P(offUE) * CmToM;
            Vector3 scaleUE = s.ContainsKey("scale") && s["scale"] != null ? VecMid(s["scale"], Vector3.one) : Vector3.one;
            Vector3 sLo, sHi;
            ShapeSupport(s, prim, out sLo, out sHi);
            Vector3 q1 = Vector3.Scale(sLo, scaleUE), q2 = Vector3.Scale(sHi, scaleUE);
            sLo = Vector3.Min(q1, q2) + offUE + (hasPos ? posMin : Vector3.zero);
            sHi = Vector3.Max(q1, q2) + offUE + (hasPos ? posMax : Vector3.zero);
            bool known = prim == "Box" || prim == "Plane" || prim == "Cylinder" || prim == "Ring" || prim == "Sphere";
            bool posSpread = hasPos && (posMax - posMin).sqrMagnitude > 0f;
            bool wider = false;
            if (hasReplay && known)
            {
                Vector3 span = sHi - sLo;
                float tolX = Mathf.Max(10f, span.x * 0.25f), tolY = Mathf.Max(10f, span.y * 0.25f), tolZ = Mathf.Max(10f, span.z * 0.25f);
                wider = rLo.x < sLo.x - tolX || rHi.x > sHi.x + tolX || rLo.y < sLo.y - tolY || rHi.y > sHi.y + tolY || rLo.z < sLo.z - tolZ || rHi.z > sHi.z + tolZ;
            }
            bool asBox = prim == "Box" || (prim == "Plane" && (posSpread || wider)) || !known || wider;
            if (asBox)
            {
                Vector3 lo = known ? sLo : (hasPos ? posMin : Vector3.zero), hi = known ? sHi : (hasPos ? posMax : Vector3.zero);
                if (hasReplay)
                {
                    lo = Vector3.Min(lo, rLo);
                    hi = Vector3.Max(hi, rHi);
                }
                ApplyBox(shape, lo, hi);
                if (prim != "Box")
                    log.Add("APPROX " + name + ": " + prim + " spawn shape drawn as a box covering the Unreal spawn spread " + Cm3(lo) + " to " + Cm3(hi) + " cm" + (!known ? " (the shape type is not supported)" : ""));
                if (posSpread && prim == "Box")
                    log.Add("APPROX " + name + ": box size and position range are added together, so the box is as wide as both; Unity spreads particles evenly over it");
            }
            else if (prim == "Cylinder")
            {
                ScalarRange(s["cylinderRadius"], 100, out a, out b);
                float h1, h2;
                ScalarRange(s["cylinderHeight"], 100, out h1, out h2);
                shape.shapeType = ParticleSystemShapeType.ConeVolume;
                shape.angle = 0f;
                shape.radius = a * CmToM;
                shape.radiusThickness = 1f;
                shape.length = h1 * CmToM;
                shape.rotation = new Vector3(-90f, 0f, 0f);
                shape.scale = new Vector3(Mathf.Abs(scaleUE.x), Mathf.Abs(scaleUE.y), Mathf.Abs(scaleUE.z));
                float m1, m2;
                ScalarRange(s.ContainsKey("heightMidpoint") ? s["heightMidpoint"] : null, 0.5, out m1, out m2);
                float midpoint = (m1 + m2) * 0.5f;
                shape.position = P(mid) * CmToM + off + new Vector3(0f, -h1 * midpoint * CmToM * Mathf.Abs(scaleUE.z), 0f);
                log.Add("DEFAULT " + name + ": cylinder surface thickness not exported, volume-filled");
            }
            else if (prim == "Ring")
            {
                ScalarRange(s["ringRadius"], 100, out a, out b);
                shape.shapeType = ParticleSystemShapeType.Circle;
                shape.radius = a * CmToM;
                shape.radiusThickness = 0f;
                shape.arc = 360f;
                shape.rotation = new Vector3(-90f, 0f, 0f);
                shape.scale = new Vector3(Mathf.Abs(scaleUE.x), Mathf.Abs(scaleUE.y), 1f);
                shape.position = P(mid) * CmToM + off;
            }
            else if (prim == "Plane")
            {
                Vector3 size = VecMid(s.ContainsKey("planeSize") ? s["planeSize"] : null, new Vector3(100f, 100f, 0f));
                shape.shapeType = ParticleSystemShapeType.Rectangle;
                shape.scale = new Vector3(Mathf.Abs(size.x * scaleUE.x), Mathf.Abs(size.y * scaleUE.y), 1f) * CmToM;
                shape.rotation = new Vector3(-90f, 0f, 0f);
                shape.position = P(mid) * CmToM + off;
            }
            else
            {
                ScalarRange(s.ContainsKey("sphereRadius") ? s["sphereRadius"] : null, 100, out a, out b);
                float rmax = Mathf.Max(a, b), rmin = Mathf.Min(a, b);
                shape.shapeType = ParticleSystemShapeType.Sphere;
                shape.radius = Mathf.Max(rmax, 0.01f) * CmToM;
                shape.radiusThickness = rmax > 0f ? Mathf.Clamp01(1f - rmin / rmax) : 1f;
                Vector3 sc = P(scaleUE);
                shape.scale = new Vector3(Mathf.Abs(sc.x), Mathf.Abs(sc.y), Mathf.Abs(sc.z));
                shape.position = P(mid) * CmToM + off;
                log.Add("APPROX " + name + ": sphere radius range mapped to Unity radius thickness");
            }
            if (!asBox && posSpread) log.Add("APPROX " + name + ": initial position range collapsed to its midpoint because the " + prim + " shape is also used");
            log.Add("SHAPE " + name + ": Unity " + shape.shapeType + " scale " + shape.scale.ToString("0.###") + " m at " + shape.position.ToString("0.###") + " m; Unreal static spread " + Cm3(sLo) + " to " + Cm3(sHi) + " cm" + (hasReplay ? ", replayed spawn spread " + Cm3(rLo) + " to " + Cm3(rHi) + " cm" : ", no replay spread available"));
            return;
        }
        if (hasPos || hasReplay)
        {
            Vector3 lo = hasPos ? posMin : rLo, hi = hasPos ? posMax : rHi;
            if (hasPos && hasReplay)
            {
                lo = Vector3.Min(lo, rLo);
                hi = Vector3.Max(hi, rHi);
            }
            shape.enabled = true;
            if (ApplyFittedShape(shape, mod, name)) return;
            ApplyBox(shape, lo, hi);
            log.Add("SHAPE " + name + ": Unity Box scale " + shape.scale.ToString("0.###") + " m at " + shape.position.ToString("0.###") + " m from the spawn spread " + Cm3(lo) + " to " + Cm3(hi) + " cm");
        }
        else shape.enabled = false;
    }

    static Vector3 VecMid(object dist, Vector3 def)
    {
        var d = dist as Dictionary<string, object>;
        if (d == null) return def;
        Vector3 a, b;
        VecRange(d, out a, out b);
        return (a + b) * 0.5f;
    }

    static void BuildDirectionalVelocity(ParticleSystem ps, Dictionary<string, object> mod, string name, string vtype, Vector3 mid)
    {
        string key = vtype == "InCone" ? "cone" : "point";
        if (!mod.ContainsKey(key) || mod[key] == null) return;
        var d = D(mod[key]);
        float s1, s2, k1, k2;
        ScalarRange(d.ContainsKey("speed") ? d["speed"] : null, vtype == "InCone" ? 500 : 100, out s1, out s2);
        ScalarRange(d.ContainsKey("scale") ? d["scale"] : null, 1, out k1, out k2);
        float k = (k1 + k2) * 0.5f;
        var main = ps.main;
        main.startSpeed = new ParticleSystem.MinMaxCurve(s1 * k * CmToM, s2 * k * CmToM);
        var shape = ps.shape;
        shape.enabled = true;
        shape.radius = 0.0001f;
        shape.radiusThickness = 1f;
        shape.position = P(mid) * CmToM;
        if (vtype == "InCone")
        {
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle = (float)N(d.ContainsKey("angle") ? d["angle"] : null, 45) * 0.5f;
            shape.rotation = new Vector3(-90f, 0f, 0f);
            if (d.ContainsKey("rotation") && d["rotation"] != null && VecMid(d["rotation"], Vector3.zero).sqrMagnitude > 0.0001f)
                log.Add("NOT APPLIED " + name + ": cone rotation " + VecMid(d["rotation"], Vector3.zero).ToString());
        }
        else
        {
            shape.shapeType = ParticleSystemShapeType.Sphere;
            if (d.ContainsKey("origin") && d["origin"] != null) shape.position = P(V3(d["origin"])) * CmToM;
        }
        log.Add("APPROX " + name + ": " + vtype + " velocity mapped to a Unity " + (vtype == "InCone" ? "cone" : "sphere") + " shape with start speed (drag is not applied to it)");
    }

    static void BuildForces(ParticleSystem ps, Dictionary<string, object> mod, string name)
    {
        Vector3 fmin, fmax;
        if (!ForceRange(mod, out fmin, out fmax)) return;
        // with drag the forces are part of the velocity curve (BuildVelocity), so that drag slows them as it does in Unreal
        if (DragOf(mod) > 0f) return;
        var f = ps.forceOverLifetime;
        f.enabled = true;
        f.space = ParticleSystemSimulationSpace.Local;
        f.x = new ParticleSystem.MinMaxCurve(Mathf.Min(fmin.x, fmax.x), Mathf.Max(fmin.x, fmax.x));
        f.y = new ParticleSystem.MinMaxCurve(Mathf.Min(fmin.y, fmax.y), Mathf.Max(fmin.y, fmax.y));
        f.z = new ParticleSystem.MinMaxCurve(Mathf.Min(fmin.z, fmax.z), Mathf.Max(fmin.z, fmax.z));
        log.Add("UNVERIFIED " + name + ": gravity/acceleration applied as a Unity force over lifetime in local space (" + fmin.ToString() + " to " + fmax.ToString() + " m/s^2)");
    }

    static void BuildRotation(ParticleSystem ps, Dictionary<string, object> mod, bool isMesh, string name)
    {
        if (isMesh) return;
        var main = ps.main;
        float a, b;
        if (mod.ContainsKey("rotation") && mod["rotation"] != null)
        {
            ScalarRange(mod["rotation"], 0, out a, out b);
            main.startRotation = new ParticleSystem.MinMaxCurve(a * Mathf.Deg2Rad, b * Mathf.Deg2Rad);
        }
        if (mod.ContainsKey("rotationRate") && mod["rotationRate"] != null)
        {
            ScalarRange(mod["rotationRate"], 0, out a, out b);
            var rol = ps.rotationOverLifetime;
            rol.enabled = true;
            rol.z = new ParticleSystem.MinMaxCurve(a * Mathf.Deg2Rad, b * Mathf.Deg2Rad);
            log.Add("UNVERIFIED " + name + ": sprite rotation rate " + a.ToString("0.###") + " to " + b.ToString("0.###") + " deg/s; the spin direction against Unreal's is not confirmed");
        }
    }

    static void BuildVelocity(ParticleSystem ps, Dictionary<string, object> mod, float lmin, float lmax, string name)
    {
        bool hasVelocity = mod.ContainsKey("velocity") && mod["velocity"] != null;
        float drag = DragOf(mod);
        Vector3 fmin, fmax;
        bool hasForce = ForceRange(mod, out fmin, out fmax);
        if (!hasVelocity && !(drag > 0f && hasForce)) return;
        Vector3 vmin = Vector3.zero, vmax = Vector3.zero;
        if (hasVelocity) VecRange(mod["velocity"], out vmin, out vmax);
        Vector3 a = P(vmin) * CmToM, b = P(vmax) * CmToM;
        if (mod.ContainsKey("velocityScale") && mod["velocityScale"] != null)
        {
            float k1, k2;
            ScalarRange(mod["velocityScale"], 1, out k1, out k2);
            float k = (k1 + k2) * 0.5f;
            a *= k;
            b *= k;
        }
        var vel = ps.velocityOverLifetime;
        vel.enabled = true;
        vel.space = ParticleSystemSimulationSpace.Local;
        if (drag > 0f)
        {
            float life = (lmin + lmax) * 0.5f;
            Vector3 ta = fmin / drag, tb = fmax / drag;
            vel.x = DragCurve(a.x, b.x, ta.x, tb.x, drag, life);
            vel.y = DragCurve(a.y, b.y, ta.y, tb.y, drag, life);
            vel.z = DragCurve(a.z, b.z, ta.z, tb.z, drag, life);
            log.Add("UNVERIFIED " + name + ": drag " + drag.ToString("0.###") + " applied as exponential velocity decay exp(-drag*age); Niagara's exact stateless drag formula is not confirmed");
        }
        else
        {
            vel.x = new ParticleSystem.MinMaxCurve(Mathf.Min(a.x, b.x), Mathf.Max(a.x, b.x));
            vel.y = new ParticleSystem.MinMaxCurve(Mathf.Min(a.y, b.y), Mathf.Max(a.y, b.y));
            vel.z = new ParticleSystem.MinMaxCurve(Mathf.Min(a.z, b.z), Mathf.Max(a.z, b.z));
        }
    }

    static Vector3 Triple(object o)
    {
        var t = L(o);
        return new Vector3((float)N(t[0], 0), (float)N(t[1], 0), (float)N(t[2], 0));
    }

    static void BuildMotionFit(ParticleSystem ps, Dictionary<string, object> mod, string name)
    {
        if (!mod.ContainsKey("velocityFit") || mod["velocityFit"] == null) return;
        var vf = D(mod["velocityFit"]);
        float life = Mathf.Max(0.05f, (float)N(vf.ContainsKey("life") ? vf["life"] : null, 1.0));
        if (vf.ContainsKey("speed") && vf["speed"] != null)
        {
            var sp = L(vf["speed"]);
            var c = new AnimationCurve();
            for (int i = 0; i < sp.Count; i++) c.AddKey(sp.Count > 1 ? i / (float)(sp.Count - 1) : 0f, (float)N(sp[i], 1));
            for (int i = 0; i < c.length; i++) c.SmoothTangents(i, 0f);
            var vol = ps.velocityOverLifetime;
            vol.enabled = true;
            vol.space = ParticleSystemSimulationSpace.Local;
            float frac = HeldFraction(ps, life);
            if (frac < 0.999f) c = Squeeze(c, frac, c[c.length - 1].value);
            vol.speedModifier = new ParticleSystem.MinMaxCurve(1f, c);
            log.Add("FIT " + name + ": speed over lifetime from the replay (x" + ((float)N(sp[sp.Count - 1], 1)).ToString("0.##") + " by the end of life) as Velocity over Lifetime's Speed Modifier");
        }
        bool hasAdded = vf.ContainsKey("added") && vf["added"] != null;
        bool hasSpread = vf.ContainsKey("spread") && vf["spread"] != null;
        if (hasAdded || hasSpread)
        {
            var ad = hasAdded ? L(vf["added"]) : null;
            var spr = hasSpread ? L(vf["spread"]) : null;
            int n = hasAdded ? ad.Count : spr.Count;
            if (hasAdded && hasSpread && spr.Count != n) hasSpread = false;
            if (n >= 3)
            {
                var vel = new Vector3[n];
                var wid = new Vector3[n];
                for (int i = 0; i < n; i++)
                {
                    vel[i] = hasAdded ? P(Triple(ad[i])) * CmToM : Vector3.zero;
                    wid[i] = hasSpread ? AbsVec(P(Triple(spr[i])) * CmToM) : Vector3.zero;
                }
                var cx = new AnimationCurve();
                var cy = new AnimationCurve();
                var cz = new AnimationCurve();
                var hx = new AnimationCurve();
                var hy = new AnimationCurve();
                var hz = new AnimationCurve();
                float step = 1f / (n - 1);
                for (int i = 0; i < n; i++)
                {
                    int lo = Mathf.Max(i - 1, 0), hi = Mathf.Min(i + 1, n - 1);
                    float dt = (hi - lo) * step * life;
                    Vector3 acc = (vel[hi] - vel[lo]) / dt;
                    Vector3 sacc = (wid[hi] - wid[lo]) / dt;
                    cx.AddKey(i * step, acc.x - sacc.x);
                    cy.AddKey(i * step, acc.y - sacc.y);
                    cz.AddKey(i * step, acc.z - sacc.z);
                    hx.AddKey(i * step, acc.x + sacc.x);
                    hy.AddKey(i * step, acc.y + sacc.y);
                    hz.AddKey(i * step, acc.z + sacc.z);
                }
                for (int i = 0; i < n; i++)
                {
                    cx.SmoothTangents(i, 0f); cy.SmoothTangents(i, 0f); cz.SmoothTangents(i, 0f);
                    hx.SmoothTangents(i, 0f); hy.SmoothTangents(i, 0f); hz.SmoothTangents(i, 0f);
                }
                float held = HeldFraction(ps, life);
                if (held < 0.999f)
                {
                    cx = Squeeze(cx, held, 0f); cy = Squeeze(cy, held, 0f); cz = Squeeze(cz, held, 0f);
                    hx = Squeeze(hx, held, 0f); hy = Squeeze(hy, held, 0f); hz = Squeeze(hz, held, 0f);
                }
                var f = ps.forceOverLifetime;
                f.enabled = true;
                f.space = ParticleSystemSimulationSpace.Local;
                if (hasSpread)
                {
                    f.x = new ParticleSystem.MinMaxCurve(1f, cx, hx);
                    f.y = new ParticleSystem.MinMaxCurve(1f, cy, hy);
                    f.z = new ParticleSystem.MinMaxCurve(1f, cz, hz);
                    log.Add("FIT " + name + ": each particle's own random drift from the replay (up to " + wid[n - 1].ToString("0.##") + " m/s either way, found across " + n + " points of its life) as Force over Lifetime between two curves");
                }
                else
                {
                    f.x = new ParticleSystem.MinMaxCurve(1f, cx);
                    f.y = new ParticleSystem.MinMaxCurve(1f, cy);
                    f.z = new ParticleSystem.MinMaxCurve(1f, cz);
                }
                if (hasAdded) log.Add("FIT " + name + ": gravity and other forces from the replay (the velocity every particle gains, " + vel[n - 1].ToString("0.##") + " m/s by the end of life) as Force over Lifetime");
            }
        }
    }

    static Vector3 AbsVec(Vector3 v)
    {
        return new Vector3(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
    }

    static void BuildRotationFit(ParticleSystem ps, Dictionary<string, object> mod, string name)
    {
        if (!mod.ContainsKey("rotationFit") || mod["rotationFit"] == null) return;
        var rf = D(mod["rotationFit"]);
        var delta = L(rf["delta"]);
        int n = delta.Count;
        if (n < 3) return;
        float life = Mathf.Max(0.05f, (float)N(rf.ContainsKey("life") ? rf["life"] : null, 1.0));
        var c = new AnimationCurve();
        float step = 1f / (n - 1);
        for (int i = 0; i < n; i++)
        {
            int lo = Mathf.Max(i - 1, 0), hi = Mathf.Min(i + 1, n - 1);
            float w = ((float)N(delta[hi], 0) - (float)N(delta[lo], 0)) / ((hi - lo) * step * life);
            c.AddKey(i * step, w * Mathf.Deg2Rad);
        }
        for (int i = 0; i < n; i++) c.SmoothTangents(i, 0f);
        var rol = ps.rotationOverLifetime;
        rol.enabled = true;
        rol.separateAxes = false;
        float frac = HeldFraction(ps, life);
        if (frac < 0.999f) c = Squeeze(c, frac, 0f);
        rol.z = new ParticleSystem.MinMaxCurve(1f, c);
        log.Add("FIT " + name + ": sprite rotation over its life from the replay (" + ((float)N(delta[n - 1], 0)).ToString("0.#") + " degrees turned by the end) as Rotation over Lifetime; the spin direction against Unreal's is not confirmed");
    }

    // Spin about Unreal's up axis is spin about Unity's Y, turning the other way (as for the start orientation).
    static void BuildMeshSpin(ParticleSystem ps, Dictionary<string, object> mod, string name)
    {
        if (!mod.ContainsKey("meshSpin") || mod["meshSpin"] == null) return;
        var sp = D(mod["meshSpin"]);
        var rol = ps.rotationOverLifetime;
        rol.enabled = true;
        rol.separateAxes = true;
        if (sp.ContainsKey("axes"))
        {
            // Unreal (x, y, z) is Unity (x, z, y), and swapping two axes reverses every turn
            var ax = D(sp["axes"]);
            var lo = L(ax["min"]);
            var hi = L(ax["max"]);
            var curve = new ParticleSystem.MinMaxCurve[3];
            for (int i = 0; i < 3; i++)
                curve[i] = new ParticleSystem.MinMaxCurve(-(float)N(hi[i], 0) * Mathf.Deg2Rad, -(float)N(lo[i], 0) * Mathf.Deg2Rad);
            rol.x = curve[0];
            rol.y = curve[2];
            rol.z = curve[1];
            log.Add("APPROX " + name + ": mesh tumble on all three axes, from the replay's average turn rates");
        }
        else if (sp.ContainsKey("delta"))
        {
            var delta = L(sp["delta"]);
            int n = delta.Count;
            float life = Mathf.Max(0.05f, (float)N(sp.ContainsKey("life") ? sp["life"] : null, 1.0));
            var c = new AnimationCurve();
            float step = 1f / Mathf.Max(1, n - 1);
            for (int i = 0; i < n; i++)
            {
                int lo = Mathf.Max(i - 1, 0), hi = Mathf.Min(i + 1, n - 1);
                float w = ((float)N(delta[hi], 0) - (float)N(delta[lo], 0)) / (Mathf.Max(1, hi - lo) * step * life);
                c.AddKey(i * step, -w * Mathf.Deg2Rad);
            }
            for (int i = 0; i < n; i++) c.SmoothTangents(i, 0f);
            var zero = AnimationCurve.Constant(0f, 1f, 0f);
            rol.x = new ParticleSystem.MinMaxCurve(1f, zero);
            rol.y = new ParticleSystem.MinMaxCurve(1f, c);
            rol.z = new ParticleSystem.MinMaxCurve(1f, zero);
            log.Add("FIT " + name + ": mesh spin about the up axis over its life, from the replay");
        }
        else
        {
            float a = (float)N(sp["min"], 0), b = (float)N(sp["max"], 0);
            rol.x = new ParticleSystem.MinMaxCurve(0f, 0f);
            rol.y = new ParticleSystem.MinMaxCurve(-b * Mathf.Deg2Rad, -a * Mathf.Deg2Rad);
            rol.z = new ParticleSystem.MinMaxCurve(0f, 0f);
            log.Add("FIT " + name + ": mesh spin about the up axis, " + a.ToString("0.#") + " to " + b.ToString("0.#") + " degrees a second in Unreal");
        }
    }

    static void BuildRibbonParticle(ParticleSystem ps, ParticleSystemRenderer pr, Dictionary<string, object> mod, Dictionary<string, object> r, string name)
    {
        var main = ps.main;
        main.startSize = 1f;
        pr.renderMode = ParticleSystemRenderMode.None;
        var tr = ps.trails;
        tr.enabled = true;
        tr.mode = ParticleSystemTrailMode.Ribbon;
        tr.ribbonCount = mod.ContainsKey("ribbonCount") ? Mathf.Max(1, (int)N(mod["ribbonCount"], 1)) : 1;
        tr.ratio = 1f;
        tr.lifetime = 1f;
        tr.minVertexDistance = 0.02f;
        tr.worldSpace = false;
        tr.dieWithParticles = true;
        tr.textureMode = ParticleSystemTrailTextureMode.Stretch;
        tr.sizeAffectsWidth = false;
        tr.sizeAffectsLifetime = false;
        tr.inheritParticleColor = true;
        if (mod.ContainsKey("ribbonWidth") && mod["ribbonWidth"] != null)
        {
            var w = L(mod["ribbonWidth"]);
            var c = new AnimationCurve();
            for (int i = 0; i < w.Count; i++) c.AddKey(w.Count > 1 ? i / (float)(w.Count - 1) : 0f, Mathf.Max(0f, (float)N(w[i], 10)) * CmToM);
            for (int i = 0; i < c.length; i++) c.SmoothTangents(i, 0f);
            tr.widthOverTrail = new ParticleSystem.MinMaxCurve(1f, c);
        }
        else tr.widthOverTrail = new ParticleSystem.MinMaxCurve(0.1f);
        string matName = r.ContainsKey("material") ? S(r["material"]) : "";
        var mat = FindMaterial(matName);
        if (mat == null && !string.IsNullOrEmpty(matName)) Miss("material", matName, "its converted shader");
        pr.trailMaterial = mat;
        log.Add("APPROX " + name + ": ribbon renderer built as the Trails module in Ribbon mode (" + tr.ribbonCount + " ribbon(s) joining the particles in birth order, width over the trail from the replay, stretched UVs); Niagara's ribbon IDs, UV tiling and twist are not carried");
    }

    static bool BuildTendrils(ParticleSystem ps, ParticleSystemRenderer pr, Dictionary<string, object> mod, Dictionary<string, object> r, string name)
    {
        if (!mod.ContainsKey("ribbonPaths") || mod["ribbonPaths"] == null) return false;
        var data = D(mod["ribbonPaths"]);
        var strands = L(data["strands"]);
        float period = (float)N(data["period"], 6);
        string matName = r.ContainsKey("material") ? S(r["material"]) : "";
        var source = FindMaterial(matName);
        if (source == null) return false;
        var shader = TendrilShader(source.shader);
        if (shader == null) { log.Add("APPROX " + name + ": the tendril shader could not be made from " + source.shader.name + ", so the Unity ribbon was used"); return false; }

        const int segments = 48;
        int across = segments + 1, ages = L(L(D(strands[0])["points"])[0]).Count, rows = strands.Count * across;
        var pos = new Color[ages * rows];
        var col = new Color[ages * rows];
        var dp0 = new Color[ages * rows];
        var dp1 = new Color[ages * rows];
        var verts = new List<Vector3>();
        var uv0 = new List<Vector2>();
        var uv1 = new List<Vector2>();
        var uv2 = new List<Vector2>();
        var tris = new List<int>();
        for (int s = 0; s < strands.Count; s++)
        {
            var strand = D(strands[s]);
            var points = L(strand["points"]);
            for (int a = 0; a < ages; a++)
            {
                var keys = new List<float[]>();
                foreach (var point in points)
                {
                    var row = L(L(point)[a]);
                    var k = new float[16];
                    for (int c = 0; c < 16; c++) k[c] = (float)N(row[c], 0);
                    keys.Add(k);
                }
                for (int j = 0; j < across; j++)
                {
                    float t = j / (float)segments * (keys.Count - 1);
                    int i = Mathf.Min((int)t, keys.Count - 2);
                    float f = t - i;
                    var v = new float[16];
                    for (int c = 0; c < 16; c++)
                    {
                        float p1 = keys[i][c], p2 = keys[i + 1][c];
                        float p0 = i > 0 ? keys[i - 1][c] : 2f * p1 - p2;
                        float p3 = i + 2 < keys.Count ? keys[i + 2][c] : 2f * p2 - p1;
                        v[c] = c < 3 ? 0.5f * (2f * p1 + (p2 - p0) * f + (2f * p0 - 5f * p1 + 4f * p2 - p3) * f * f + (3f * p1 - p0 - 3f * p2 + p3) * f * f * f) : Mathf.Lerp(p1, p2, f);
                    }
                    int at = (s * across + j) * ages + a;
                    pos[at] = new Color(v[0] * CmToM, v[2] * CmToM, v[1] * CmToM, v[3] * CmToM);
                    col[at] = new Color(v[4], v[5], v[6], v[7]);
                    dp0[at] = new Color(v[8], v[9], v[10], v[11]);
                    dp1[at] = new Color(v[12], v[13], v[14], v[15]);
                }
            }
            int start = verts.Count;
            for (int j = 0; j < across; j++)
            {
                for (int side = 0; side < 2; side++)
                {
                    verts.Add(Vector3.zero);
                    uv0.Add(new Vector2(j / (float)segments, side));
                    uv1.Add(new Vector2((s * across + j + 0.5f) / rows, (float)N(strand["born"], 0)));
                    uv2.Add(new Vector2((float)N(strand["life"], 1), period));
                }
                if (j == segments) continue;
                int b = start + j * 2;
                tris.AddRange(new[] { b, b + 1, b + 2, b + 2, b + 1, b + 3 });
            }
        }

        string dir = specFolder + "/Tendrils";
        Directory.CreateDirectory(dir);
        AssetDatabase.Refresh();
        var mesh = new Mesh();
        verts[0] = new Vector3(-20f, -20f, -20f);
        verts[1] = new Vector3(20f, 20f, 20f);
        mesh.SetVertices(verts);
        mesh.SetUVs(0, uv0);
        mesh.SetUVs(1, uv1);
        mesh.SetUVs(2, uv2);
        mesh.normals = new Vector3[verts.Count];
        mesh.tangents = new Vector4[verts.Count];
        mesh.SetTriangles(tris, 0);
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 40f);
        AssetDatabase.CreateAsset(mesh, AssetDatabase.GenerateUniqueAssetPath(dir + "/" + name + "_Mesh.asset"));
        var mat = new Material(source);
        mat.shader = shader;
        mat.SetTexture("_TendrilPos", TendrilTexture(pos, ages, rows, dir + "/" + name + "_Pos.asset"));
        mat.SetTexture("_TendrilColor", TendrilTexture(col, ages, rows, dir + "/" + name + "_Color.asset"));
        mat.SetTexture("_TendrilDP0", TendrilTexture(dp0, ages, rows, dir + "/" + name + "_DP0.asset"));
        mat.SetTexture("_TendrilDP1", TendrilTexture(dp1, ages, rows, dir + "/" + name + "_DP1.asset"));
        mat.SetVector("_TendrilSize", new Vector4(ages, rows, 1f / segments, 0f));
        if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);
        AssetDatabase.CreateAsset(mat, AssetDatabase.GenerateUniqueAssetPath(dir + "/" + name + ".mat"));

        ConfigureTendrilParticle(ps, pr, mesh, mat, period);
        log.Add("APPROX " + name + ": " + strands.Count + " ribbon(s) built as smooth tendril meshes held by one looping mesh particle (Mesh render mode, no scripts); the shader reads the particle's age, so Play, Stop and the loop drive the tendrils, and the curve between Unreal's points is a Catmull-Rom spline");
        log.Add("NOTE " + name + ": the report's particle counts and spread for this emitter now describe that one mesh particle, not Unreal's ribbon points; judge the tendrils by eye");
        return true;
    }

    static void ConfigureTendrilParticle(ParticleSystem ps, ParticleSystemRenderer pr, Mesh mesh, Material mat, float period)
    {
        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        var shape = ps.shape; shape.enabled = false;
        var vel = ps.velocityOverLifetime; vel.enabled = false;
        var limit = ps.limitVelocityOverLifetime; limit.enabled = false;
        var inherit = ps.inheritVelocity; inherit.enabled = false;
        var force = ps.forceOverLifetime; force.enabled = false;
        var colLife = ps.colorOverLifetime; colLife.enabled = false;
        var colSpeed = ps.colorBySpeed; colSpeed.enabled = false;
        var sizeLife = ps.sizeOverLifetime; sizeLife.enabled = false;
        var sizeSpeed = ps.sizeBySpeed; sizeSpeed.enabled = false;
        var rotLife = ps.rotationOverLifetime; rotLife.enabled = false;
        var rotSpeed = ps.rotationBySpeed; rotSpeed.enabled = false;
        var ext = ps.externalForces; ext.enabled = false;
        var noise = ps.noise; noise.enabled = false;
        var coll = ps.collision; coll.enabled = false;
        var trig = ps.trigger; trig.enabled = false;
        var subs = ps.subEmitters; subs.enabled = false;
        var sheet = ps.textureSheetAnimation; sheet.enabled = false;
        var lights = ps.lights; lights.enabled = false;
        var trails = ps.trails; trails.enabled = false;
        var data = ps.customData; data.enabled = false;
        var main = ps.main;
        main.loop = true;
        main.prewarm = false;
        main.duration = period;
        main.startDelay = 0f;
        main.startLifetime = period;
        main.startSpeed = 0f;
        main.startSize3D = false;
        main.startSize = 1f;
        main.startRotation3D = false;
        main.startRotation = 0f;
        main.startColor = Color.white;
        main.gravityModifier = 0f;
        main.simulationSpace = ParticleSystemSimulationSpace.Local;
        main.scalingMode = ParticleSystemScalingMode.Hierarchy;
        main.maxParticles = 2;
        var emission = ps.emission;
        emission.enabled = true;
        emission.rateOverTime = 0f;
        emission.rateOverDistance = 0f;
        emission.SetBursts(new[] { new ParticleSystem.Burst(0f, (short)1) });
        pr.renderMode = ParticleSystemRenderMode.Mesh;
        pr.mesh = mesh;
        pr.alignment = ParticleSystemRenderSpace.Local;
        pr.flip = Vector3.zero;
        pr.pivot = Vector3.zero;
        pr.sharedMaterial = mat;
        pr.enableGPUInstancing = false;
        pr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        pr.receiveShadows = false;
        pr.SetActiveVertexStreams(new List<ParticleSystemVertexStream>
        {
            ParticleSystemVertexStream.Position,
            ParticleSystemVertexStream.Normal,
            ParticleSystemVertexStream.UV,
            ParticleSystemVertexStream.UV2,
            ParticleSystemVertexStream.UV3,
            ParticleSystemVertexStream.AgePercent,
            ParticleSystemVertexStream.Tangent
        });
    }

    static Texture2D TendrilTexture(Color[] pixels, int width, int height, string path)
    {
        var tex = new Texture2D(width, height, TextureFormat.RGBAFloat, false, true);
        tex.filterMode = FilterMode.Bilinear;
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.SetPixels(pixels);
        tex.Apply(false, false);
        AssetDatabase.CreateAsset(tex, AssetDatabase.GenerateUniqueAssetPath(path));
        return tex;
    }

    static Shader TendrilShader(Shader source)
    {
        string from = AssetDatabase.GetAssetPath(source);
        if (string.IsNullOrEmpty(from) || !File.Exists(from)) return null;
        string text = File.ReadAllText(from);
        var head = new System.Text.RegularExpressions.Regex("Shader\\s+\"([^\"]+)\"");
        var vert = new System.Text.RegularExpressions.Regex("void vert\\(inout appdata_full v, out Input o\\)\\s*\\{\\s*UNITY_INITIALIZE_OUTPUT\\(Input, o\\);.*?\\n        \\}", System.Text.RegularExpressions.RegexOptions.Singleline);
        if (!head.IsMatch(text) || !vert.IsMatch(text)) return null;
        string body = @"sampler2D _TendrilPos, _TendrilColor, _TendrilDP0, _TendrilDP1;
        float4 _TendrilSize;

        float4 TendrilRead(sampler2D tex, float age, float row)
        {
            return tex2Dlod(tex, float4((age * (_TendrilSize.x - 1.0) + 0.5) / _TendrilSize.x, row, 0.0, 0.0));
        }

        void vert(inout appdata_full v, out Input o)
        {
            UNITY_INITIALIZE_OUTPUT(Input, o);
            float2 uv = v.texcoord.xy;
            float row = v.texcoord.z;
            float born = v.texcoord.w;
            float life = v.texcoord1.x;
            float period = max(v.texcoord1.y, 0.001);
            float clock = saturate(v.texcoord1.z) * period;
            float since = frac((clock - born) / period) * period;
            float age = since / max(life, 0.001);
            float alive = step(age, 1.0);
            age = saturate(age);
            float4 here = TendrilRead(_TendrilPos, age, row);
            float along = uv.x;
            float next = along < 0.999 ? 1.0 : -1.0;
            float3 other = TendrilRead(_TendrilPos, age, row + next / _TendrilSize.y).xyz;
            float3 tangent = (other - here.xyz) * next;
            float3 side = cross(tangent, ObjSpaceViewDir(float4(here.xyz, 1.0)));
            side /= max(length(side), 0.000001);
            v.vertex.xyz = here.xyz + side * (uv.y - 0.5) * here.w * alive;
            v.normal = normalize(ObjSpaceViewDir(float4(here.xyz, 1.0)));
            v.tangent = float4(normalize(tangent + 0.000001), 1.0);
            o.tc01 = float4(uv, uv);
            o.pcol = TendrilRead(_TendrilColor, age, row) * alive;
            o.pdp = TendrilRead(_TendrilDP0, age, row);
            o.pdp2 = TendrilRead(_TendrilDP1, age, row);
            o.objPos = v.vertex.xyz;
        }";
        text = vert.Replace(text, m => body, 1);
        // the baked path textures and size are only kept on the saved material when the shader declares them in Properties
        text = new System.Text.RegularExpressions.Regex("Properties\\s*\\{").Replace(text, m => m.Value + "\n        [NoScaleOffset] _TendrilPos (\"Tendril Pos\", 2D) = \"black\" {}\n        [NoScaleOffset] _TendrilColor (\"Tendril Color\", 2D) = \"black\" {}\n        [NoScaleOffset] _TendrilDP0 (\"Tendril DP0\", 2D) = \"black\" {}\n        [NoScaleOffset] _TendrilDP1 (\"Tendril DP1\", 2D) = \"black\" {}\n        _TendrilSize (\"Tendril Size\", Vector) = (2, 2, 0.02, 0)", 1);
        text = System.Text.RegularExpressions.Regex.Replace(text, "PorterBaked0\\(PorterDP4\\([^)]*\\), IN\\.pdp\\)", "IN.pdp");
        text = System.Text.RegularExpressions.Regex.Replace(text, "PorterBaked1\\(PorterDP4\\([^)]*\\), IN\\.pdp\\)", "IN.pdp2");
        text = text.Replace("lerp(IN.color, IN.pcol, _PorterParticleStreams)", "IN.pcol");
        text = head.Replace(text, m => "Shader \"" + m.Groups[1].Value + "_Tendril\"", 1);
        string to = from.Substring(0, from.Length - ".shader".Length) + "_Tendril.shader";
        File.WriteAllText(to, text);
        AssetDatabase.ImportAsset(to, ImportAssetOptions.ForceSynchronousImport);
        return AssetDatabase.LoadAssetAtPath<Shader>(to);
    }

    static void FaceFlatMesh(ParticleSystem ps, ParticleSystemRenderer pr, string name)
    {
        if (pr.alignment != ParticleSystemRenderSpace.Facing && pr.alignment != ParticleSystemRenderSpace.View) return;
        if (pr.mesh == null) return;
        var size = pr.mesh.bounds.size;
        if (size.y > 0.05f * Mathf.Max(size.x, size.z)) return;
        var main = ps.main;
        main.startRotation3D = true;
        main.startRotationX = Mathf.PI * 0.5f;
        main.startRotationY = 0f;
        main.startRotationZ = 0f;
        log.Add("APPROX " + name + ": the flat mesh is stood up to face the camera");
    }

    static void BuildRadialBirth(ParticleSystem ps, Dictionary<string, object> mod, string name)
    {
        if (!mod.ContainsKey("radialBirth") || mod["radialBirth"] == null) return;
        var d = D(mod["radialBirth"]);
        var radius = L(d["radius"]);
        var speed = L(d["speed"]);
        float inner = (float)N(radius[0], 0) * CmToM, outer = (float)N(radius[1], 0) * CmToM;
        var shape = ps.shape;
        shape.enabled = true;
        shape.shapeType = ParticleSystemShapeType.Sphere;
        var origin = Vector3.zero;
        if (d.ContainsKey("center") && d["center"] != null)
        {
            var c = L(d["center"]);
            origin = new Vector3((float)N(c[0], 0), (float)N(c[2], 0), (float)N(c[1], 0)) * CmToM;
        }
        shape.position = origin;
        shape.rotation = Vector3.zero;
        shape.scale = Vector3.one;
        shape.radius = outer;
        shape.radiusThickness = outer > 0f ? Mathf.Clamp01((outer - inner) / outer) : 1f;
        var velocity = ps.velocityOverLifetime;
        velocity.enabled = false;
        var main = ps.main;
        main.startSpeed = new ParticleSystem.MinMaxCurve((float)N(speed[0], 0) * CmToM, (float)N(speed[1], 0) * CmToM);
    }

    // Particles that circle the emitter: born on a ring-shaped volume and turned by Orbital velocity
    static void BuildOrbit(ParticleSystem ps, Dictionary<string, object> mod, float lmin, float lmax, string name)
    {
        if (!mod.ContainsKey("orbit") || mod["orbit"] == null) return;
        var d = D(mod["orbit"]);
        var radius = L(d["radius"]);
        var height = L(d["height"]);
        var rate = L(d["rate"]);
        var riseMin = L(d["riseMin"]);
        var riseMax = L(d["riseMax"]);
        float inner = (float)N(radius[0], 0) * CmToM, outer = (float)N(radius[1], 0) * CmToM;
        float low = (float)N(height[0], 0) * CmToM, high = (float)N(height[1], 0) * CmToM;
        var shape = ps.shape;
        shape.enabled = true;
        shape.shapeType = ParticleSystemShapeType.ConeVolume;
        shape.angle = 0f;
        shape.radius = Mathf.Max(0.0001f, outer);
        shape.radiusThickness = outer > 0f ? Mathf.Clamp01((outer - inner) / outer) : 1f;
        shape.length = Mathf.Max(0.0001f, high - low);
        shape.position = new Vector3(0f, low, 0f);
        shape.rotation = new Vector3(-90f, 0f, 0f);     // the cone's axis (+Z) points up
        shape.scale = Vector3.one;
        var main = ps.main;
        main.startSpeed = 0f;

        float life = Mathf.Max(0.05f, (lmin + lmax) * 0.5f);
        // Unity wants every curve of this module in the same mode
        var still = Pair(0f, 0f);
        var vel = ps.velocityOverLifetime;
        vel.enabled = true;
        vel.space = ParticleSystemSimulationSpace.Local;
        vel.x = still;
        vel.y = new ParticleSystem.MinMaxCurve(1f, RateCurve(riseMin, life), RateCurve(riseMax, life));
        vel.z = still;
        // Unreal's angle grows from +X to +Y (Unity +Z), which is a negative turn about Unity's up axis
        float a = -(float)N(rate[0], 0) * Mathf.Deg2Rad, b = -(float)N(rate[1], 0) * Mathf.Deg2Rad;
        vel.orbitalX = still;
        vel.orbitalY = Pair(Mathf.Min(a, b), Mathf.Max(a, b));
        vel.orbitalZ = still;
        vel.orbitalOffsetX = still;
        vel.orbitalOffsetY = still;
        vel.orbitalOffsetZ = still;
        vel.radial = still;
        vel.speedModifier = 1f;
    }

    static ParticleSystem.MinMaxCurve Pair(float min, float max)
    {
        return new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Constant(0f, 1f, min), AnimationCurve.Constant(0f, 1f, max));
    }

    // heights (cm) at even steps of age, as the speed (m/s) that moves a particle through them
    static AnimationCurve RateCurve(List<object> heights, float life)
    {
        int n = heights.Count;
        var keys = new Keyframe[n];
        for (int i = 0; i < n; i++)
        {
            int a = Mathf.Max(0, i - 1), b = Mathf.Min(n - 1, i + 1);
            float span = (b - a) / (float)(n - 1) * life;
            keys[i] = new Keyframe(i / (float)(n - 1), (float)(N(heights[b], 0) - N(heights[a], 0)) * CmToM / Mathf.Max(0.0001f, span));
        }
        return new AnimationCurve(keys);
    }

    // Particles Unreal grows with viewing distance: the shader fades them in over the same distances
    static void ApplyViewFade(ParticleSystemRenderer pr, Dictionary<string, object> mod, string name, bool ownCopies)
    {
        if (!mod.ContainsKey("viewFade") || mod["viewFade"] == null) return;
        var d = L(mod["viewFade"]);
        var fade = new Vector4((float)N(d[0], 0) * CmToM, (float)N(d[1], 0) * CmToM, 1f, 0f);
        var mats = pr.sharedMaterials;
        bool applied = false;
        for (int i = 0; i < mats.Length; i++)
        {
            if (mats[i] == null || !mats[i].HasProperty("_PorterViewFade")) continue;
            if (!ownCopies) mats[i] = StreamCopy(mats[i], name);
            mats[i].SetVector("_PorterViewFade", fade);
            EditorUtility.SetDirty(mats[i]);
            applied = true;
        }
        if (applied) pr.sharedMaterials = mats;
        else log.Add("NOT APPLIED " + name + ": its material cannot fade with viewing distance");
    }

    static float DragOf(Dictionary<string, object> mod)
    {
        if (!mod.ContainsKey("drag") || mod["drag"] == null) return 0f;
        float a, b;
        ScalarRange(mod["drag"], 0, out a, out b);
        return Mathf.Max(0f, (a + b) * 0.5f);
    }

    // gravity plus acceleration in Unity axes, m/s^2
    static bool ForceRange(Dictionary<string, object> mod, out Vector3 fmin, out Vector3 fmax)
    {
        fmin = Vector3.zero;
        fmax = Vector3.zero;
        bool any = false;
        foreach (string key in new string[] { "gravity", "acceleration" })
        {
            if (!mod.ContainsKey(key) || mod[key] == null) continue;
            Vector3 a, b;
            VecRange(mod[key], out a, out b);
            fmin += P(a) * CmToM;
            fmax += P(b) * CmToM;
            any = true;
        }
        return any;
    }

    static ParticleSystem.MinMaxCurve DragCurve(float v0a, float v0b, float ta, float tb, float drag, float life)
    {
        var ca = new AnimationCurve();
        var cb = new AnimationCurve();
        const int steps = 16;
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            float f = Mathf.Exp(-drag * life * t);
            ca.AddKey(t, (v0a - ta) * f + ta);
            cb.AddKey(t, (v0b - tb) * f + tb);
        }
        return new ParticleSystem.MinMaxCurve(1f, ca, cb);
    }

    static void BuildSpriteParticle(ParticleSystem ps, ParticleSystemRenderer pr, Dictionary<string, object> mod, Dictionary<string, object> r, string name, bool placeholder = false)
    {
        Vector3 smin = new Vector3(100, 100, 0), smax = new Vector3(100, 100, 0);
        if (mod.ContainsKey("spriteSize") && mod["spriteSize"] != null) VecRange(mod["spriteSize"], out smin, out smax);
        var main = ps.main;
        main.startSize3D = true;
        main.startSizeX = new ParticleSystem.MinMaxCurve(smin.x * CmToM, smax.x * CmToM);
        main.startSizeY = new ParticleSystem.MinMaxCurve(smin.y * CmToM, smax.y * CmToM);
        main.startSizeZ = new ParticleSystem.MinMaxCurve(CmToM);
        if (mod.ContainsKey("scaleSpriteSize") && mod["scaleSpriteSize"] != null)
        {
            var values = L(D(mod["scaleSpriteSize"])["values"]);
            var sol = ps.sizeOverLifetime;
            sol.enabled = true;
            sol.separateAxes = true;
            sol.x = new ParticleSystem.MinMaxCurve(1f, CurveFrom(values, "X"));
            sol.y = new ParticleSystem.MinMaxCurve(1f, CurveFrom(values, "Y"));
            sol.z = new ParticleSystem.MinMaxCurve(1f);
        }
        if (r == null) return;
        string matName = S(r["material"]);
        var mat = FindMaterial(matName);
        if (mat == null && !string.IsNullOrEmpty(matName)) Miss("material", matName, "its converted shader");
        pr.sharedMaterial = mat;
        string sortMode = r.ContainsKey("sortMode") ? S(r["sortMode"]) : "";
        if (sortMode == "ViewDepth" || sortMode == "ViewDistance") pr.sortMode = ParticleSystemSortMode.Distance;
        if (S(r["alignment"]) == "VelocityAligned")
        {
            pr.renderMode = ParticleSystemRenderMode.Stretch;
            float widthMid = (smin.x + smax.x) * 0.5f, heightMid = (smin.y + smax.y) * 0.5f;
            pr.lengthScale = widthMid > 1e-6f ? Mathf.Max(0.01f, heightMid / widthMid) : 1f;
            main.startSizeY = new ParticleSystem.MinMaxCurve(smin.x * CmToM, smax.x * CmToM);
            pr.velocityScale = placeholder ? 0.1f : 0f;
            log.Add("APPROX " + name + ": velocity-aligned sprite mapped to Stretched Billboard, length scale " + pr.lengthScale.ToString("0.###") + " from the sprite's height over width" + (placeholder ? ", speed scale 0.1 because its motion is a placeholder" : "") + " (check width/length visually)");
        }
        else
        {
            pr.renderMode = ParticleSystemRenderMode.Billboard;
            // UE sprites keep their own facing: a fixed plane stays a fixed plane, so parallax shaders (BumpOffset portals) show real depth.
            string sprFacing = r.ContainsKey("facing") ? S(r["facing"]) : "FaceCamera";
            if (sprFacing == "CustomFacingVector") pr.alignment = ParticleSystemRenderSpace.Local;
            else if (sprFacing == "FaceCameraPosition") pr.alignment = ParticleSystemRenderSpace.Facing;
            else pr.alignment = ParticleSystemRenderSpace.View;
            log.Add("FACING " + name + ": sprite facing " + sprFacing + " -> Unity render alignment " + pr.alignment);
        }
        var sub = L(r["subImage"]);
        int tilesX = Mathf.Max(1, Mathf.RoundToInt((float)N(sub[0], 1)));
        int tilesY = Mathf.Max(1, Mathf.RoundToInt((float)N(sub[1], 1)));
        if (tilesX > 1 || tilesY > 1)
        {
            // Without this the whole atlas shows on one quad. Frame 0 unless a SubUV module animates it over the lifetime.
            var tsa = ps.textureSheetAnimation;
            tsa.enabled = true;
            tsa.mode = ParticleSystemAnimationMode.Grid;
            tsa.numTilesX = tilesX;
            tsa.numTilesY = tilesY;
            tsa.animation = ParticleSystemAnimationType.WholeSheet;
            tsa.cycleCount = 1;
            bool animated = mod.ContainsKey("subUV") && mod["subUV"] != null;
            float sheet = tilesX * tilesY;
            float used = sheet;
            bool randomFrame = false;
            if (animated)
            {
                var su = D(mod["subUV"]);
                used = Mathf.Clamp((float)N(su.ContainsKey("frames") ? su["frames"] : null, sheet), 1f, sheet);
                randomFrame = su.ContainsKey("mode") && S(su["mode"]).IndexOf("Random", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            float span = used / sheet;
            if (animated && randomFrame)
            {
                tsa.frameOverTime = new ParticleSystem.MinMaxCurve(0f);
                tsa.startFrame = new ParticleSystem.MinMaxCurve(0f, Mathf.Max(0f, span - 1f / sheet));
            }
            else
            {
                tsa.frameOverTime = animated ? new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0f, 1f, span)) : new ParticleSystem.MinMaxCurve(0f);
                tsa.startFrame = new ParticleSystem.MinMaxCurve(0f);
            }
            log.Add("UNVERIFIED " + name + ": sub-image grid " + tilesX + "x" + tilesY + " mapped to Texture Sheet Animation, " + (!animated ? "frame 0 only" : randomFrame ? "a random frame of the first " + used + " each particle" : "the first " + used + " frames play once over the lifetime") + "; the converted material must use the particle UVs for this to show");
        }
        var pv = L(r["pivot"]);
        float pvx = (float)N(pv[0], 0.5), pvy = (float)N(pv[1], 0.5);
        if (Mathf.Abs(pvx - 0.5f) > 0.001f || Mathf.Abs(pvy - 0.5f) > 0.001f)
        {
            pr.pivot = new Vector3(pvx - 0.5f, 0.5f - pvy, 0f);
            log.Add("UNVERIFIED " + name + ": sprite pivot (" + pvx + ", " + pvy + ") set as the renderer's Pivot " + pr.pivot + "; if the sprite sits on the wrong side of its position, flip the sign of the Pivot");
        }
    }

    static void BuildMeshParticle(ParticleSystem ps, ParticleSystemRenderer pr, Dictionary<string, object> mod, Dictionary<string, object> r, string name)
    {
        string meshName = S(r["mesh"]);
        var mesh = FindMesh(meshName);
        if (mesh == null) Miss("mesh", meshName, meshWhy);
        else if (r.ContainsKey("submesh"))
        {
            int part = (int)N(r["submesh"], 0);
            var cut = SubMeshOnly(mesh, meshName, part);
            if (cut != null) { mesh = cut; meshName += "_part" + (part + 1); }
        }
        string facing = r.ContainsKey("facing") ? S(r["facing"]) : "Default";
        bool faced = facing == "CameraPosition" || facing == "CameraPlane" || facing == "Velocity";
        Vector3 ms = r.ContainsKey("meshScale") && r["meshScale"] != null ? P(V3(r["meshScale"])) : Vector3.one;
        Vector3 modScale = Vector3.one;
        bool scaleRange = false;
        Vector3 msLo = ms, msHi = ms;
        if (mod.ContainsKey("meshScale") && SafeVecMid(mod["meshScale"], out modScale, out scaleRange))
        {
            var usableScale = new Vector3(
                Mathf.Abs(modScale.x) > 1e-4f ? modScale.x : 1f,
                Mathf.Abs(modScale.y) > 1e-4f ? modScale.y : 1f,
                Mathf.Abs(modScale.z) > 1e-4f ? modScale.z : 1f);
            ms = Vector3.Scale(ms, P(usableScale));
            msLo = ms; msHi = ms;
            if (usableScale != modScale)
                log.Add("APPROX " + name + ": initial mesh scale " + modScale.ToString() + " has a zero axis, which is treated as 1 so the mesh keeps its size on that axis (a stretch the game drives with its own parameter reads 0 in the converter)");
            if (scaleRange)
            {
                // each particle's own starting size is drawn from this range in Unreal: keep the range per axis
                Vector3 ra, rb;
                VecRange(mod["meshScale"], out ra, out rb);
                Vector3 baseScale = r.ContainsKey("meshScale") && r["meshScale"] != null ? P(V3(r["meshScale"])) : Vector3.one;
                msLo = Vector3.Scale(baseScale, P(ra));
                msHi = Vector3.Scale(baseScale, P(rb));
                for (int ax = 0; ax < 3; ax++)
                    if (Mathf.Abs(msLo[ax]) < 1e-4f || Mathf.Abs(msHi[ax]) < 1e-4f) { msLo[ax] = ms[ax]; msHi[ax] = ms[ax]; }
                log.Add("APPLIED " + name + ": initial mesh scale is a random range in Unreal, each particle gets its own size per axis from " + ra.ToString("0.##") + " to " + rb.ToString("0.##") + " (Unreal axes)");
            }
        }
        var scaleValues = mod.ContainsKey("scaleMeshSize") && mod["scaleMeshSize"] != null ? L(D(mod["scaleMeshSize"])["values"]) : null;
        var axisFlip = new bool[3];
        AxisSigns(ms, scaleValues, axisFlip, name);
        ms = new Vector3(Mathf.Abs(ms.x), Mathf.Abs(ms.y), Mathf.Abs(ms.z));
        var sizeLo = new Vector3(Mathf.Min(Mathf.Abs(msLo.x), Mathf.Abs(msHi.x)), Mathf.Min(Mathf.Abs(msLo.y), Mathf.Abs(msHi.y)), Mathf.Min(Mathf.Abs(msLo.z), Mathf.Abs(msHi.z)));
        var sizeHi = new Vector3(Mathf.Max(Mathf.Abs(msLo.x), Mathf.Abs(msHi.x)), Mathf.Max(Mathf.Abs(msLo.y), Mathf.Abs(msHi.y)), Mathf.Max(Mathf.Abs(msLo.z), Mathf.Abs(msHi.z)));
        bool mirroredMeshes = false;
        bool needX = PorterBlueprintSetup.MeshArrivesMirroredX != axisFlip[0], needY = axisFlip[1], needZ = axisFlip[2];
        if (faced)
        {
            bool skipX = needX && (facing == "CameraPosition" || facing == "CameraPlane") && mesh != null && mesh.bounds.size.y <= 0.05f * Mathf.Max(mesh.bounds.size.x, mesh.bounds.size.z);
            if (skipX) log.Add("APPLIED " + name + ": Flip X left off on this flat camera-facing mesh; a mirrored mesh turned the facing fade of the material to 0 and hid the particle, and a flat symmetric mesh looks the same either way");
            pr.flip = new Vector3(needX && !skipX ? 1f : 0f, needY ? 1f : 0f, needZ ? 1f : 0f);
        }
        else if ((needX || needY || needZ) && mesh != null)
        {
            var mirrored = MirroredMesh(mesh, meshName, needX, needY, needZ);
            if (mirrored != null)
            {
                mesh = mirrored;
                mirroredMeshes = true;
            }
            else
            {
                pr.flip = new Vector3(needX ? 1f : 0f, needY ? 1f : 0f, needZ ? 1f : 0f);
                log.Add("CHECK " + name + ": could not build a mirrored copy of mesh '" + meshName + "', using the renderer's Flip instead (the mesh may draw inside out)");
            }
        }
        else if (!faced)
        {
            // no mesh to mirror (it did not export): a negative start size would be clamped to 0 and flatten whatever mesh is assigned later
            pr.flip = new Vector3(needX ? 1f : 0f, needY ? 1f : 0f, needZ ? 1f : 0f);
        }
        pr.renderMode = ParticleSystemRenderMode.Mesh;
        pr.mesh = mesh;
        var meshSet = new List<Mesh>();
        if (mesh != null) meshSet.Add(mesh);
        int wanted = meshSet.Count;
        if (r.ContainsKey("meshes") && r["meshes"] != null)
        {
            foreach (var mo in L(r["meshes"]))
            {
                string extraName = S(mo);
                if (string.IsNullOrEmpty(extraName) || extraName == meshName) continue;
                var extra = FindMesh(extraName);
                if (extra == null)
                {
                    Miss("mesh", extraName, meshWhy);
                    continue;
                }
                if (mirroredMeshes)
                {
                    var extraMirrored = MirroredMesh(extra, extraName, needX, needY, needZ);
                    if (extraMirrored != null) extra = extraMirrored;
                    else log.Add("CHECK " + name + ": could not build a mirrored copy of mesh '" + extraName + "', it may draw inside out");
                }
                if (meshSet.Contains(extra)) continue;
                wanted++;
                if (meshSet.Count < 4) meshSet.Add(extra);
            }
        }
        if (meshSet.Count > 1)
        {
            pr.SetMeshes(meshSet.ToArray());
            log.Add("APPROX " + name + ": the renderer lists " + meshSet.Count + " meshes; Unity picks one at random for each particle, Unreal picks by the particle's mesh index");
        }
        if (wanted > 4) log.Add("NOT APPLIED " + name + ": the renderer lists " + wanted + " meshes but a Unity renderer holds 4, the first 4 are used");
        var mats = L(r["materials"]);
        if (mats.Count > 0)
        {
            var arr = new Material[mats.Count];
            for (int i = 0; i < arr.Length; i++)
            {
                string mn = S(mats[i]);
                arr[i] = FindMaterial(mn);
                if (arr[i] == null && !string.IsNullOrEmpty(mn)) Miss("material", mn, "its converted shader");
            }
            pr.sharedMaterials = arr;
        }
        var rot = V3(r["meshRotation"]);
        Quaternion q = PorterBlueprintSetup.RotatorToQuaternion(rot.x, rot.y, rot.z);
        Vector3 orient = Vector3.zero;
        bool orientRange = false;
        bool hasOrient = false;
        bool randomOrient = false;
        if (mod.ContainsKey("meshOrientation"))
            hasOrient = SafeVecMid(mod["meshOrientation"], out orient, out orientRange) && orient.sqrMagnitude > 1e-6f;
        if (faced)
        {
            pr.alignment = facing == "CameraPosition" ? ParticleSystemRenderSpace.Facing : facing == "CameraPlane" ? ParticleSystemRenderSpace.View : ParticleSystemRenderSpace.Velocity;
            q = Quaternion.Euler(0f, -90f, 0f) * q;
            log.Add("UNVERIFIED " + name + ": mesh facing mode " + facing + " mapped to Unity render alignment " + pr.alignment + ", with the mesh turned -90 degrees about Y and Flip X = 1 (matches the setup that worked by hand for the Reboot logo: View, Flip X 1, rotation Y about 100)");
            if (hasOrient)
                log.Add("NOT APPLIED " + name + ": initial mesh orientation (roll, pitch, yaw) " + orient.ToString() + ", because the facing mode " + facing + " sets the orientation");
        }
        else
        {
            pr.alignment = ParticleSystemRenderSpace.Local;
            // with no renderer rotation on top, Unity can pick each particle's orientation from the range itself
            randomOrient = hasOrient && orientRange && rot.sqrMagnitude < 1e-6f;
            if (hasOrient && !randomOrient)
            {
                q = PorterBlueprintSetup.RotatorToQuaternion(orient.y, orient.z, orient.x) * q;
                log.Add("UNVERIFIED " + name + ": initial mesh orientation (roll, pitch, yaw) " + orient.ToString() + " applied before the renderer mesh rotation" + (orientRange ? "; it is a random range in Unreal, the middle of the range is used" : ""));
            }
        }
        Vector3 euler = q.eulerAngles * Mathf.Deg2Rad;
        var main = ps.main;
        main.startRotation3D = true;
        main.startRotationX = euler.x;
        main.startRotationY = euler.y;
        main.startRotationZ = euler.z;
        if (randomOrient)
        {
            // roll, pitch, yaw ranges as Unity X, Z, Y (yaw turns the other way, see RotatorToQuaternion)
            Vector3 a, b;
            VecRange(mod["meshOrientation"], out a, out b);
            bool rollZero = Mathf.Abs(a.x) < 0.01f && Mathf.Abs(b.x) < 0.01f;
            bool pitchZero = Mathf.Abs(a.y) < 0.01f && Mathf.Abs(b.y) < 0.01f;
            bool nearlyFull = Mathf.Abs(b.x - a.x) >= 270f && Mathf.Abs(b.z - a.z) >= 270f;
            if (!rollZero && !pitchZero && nearlyFull)
            {
                float fullTurn = 2f * Mathf.PI;
                main.startRotationX = new ParticleSystem.MinMaxCurve(0f, fullTurn);
                main.startRotationY = new ParticleSystem.MinMaxCurve(0f, fullTurn);
                main.startRotationZ = new ParticleSystem.MinMaxCurve(0f, fullTurn);
                log.Add("APPROX " + name + ": roll and yaw cover almost a full turn and pitch varies too, so each particle gets a random orientation about all three axes; Unity applies roll and pitch in a different order than Unreal, so the replayed range (roll, pitch, yaw) " + a.ToString("0.#") + " to " + b.ToString("0.#") + " was not used");
            }
            else
            {
                main.startRotationX = new ParticleSystem.MinMaxCurve(a.x * Mathf.Deg2Rad, b.x * Mathf.Deg2Rad);
                main.startRotationY = new ParticleSystem.MinMaxCurve(-b.z * Mathf.Deg2Rad, -a.z * Mathf.Deg2Rad);
                main.startRotationZ = new ParticleSystem.MinMaxCurve(a.y * Mathf.Deg2Rad, b.y * Mathf.Deg2Rad);
                string orderNote = rollZero || pitchZero ? "" : "; roll and pitch both vary and Unity applies them in a different order than Unreal, so the orientation can be off";
                log.Add("APPROX " + name + ": each particle gets its own orientation from the range (roll, pitch, yaw) " + a.ToString("0.#") + " to " + b.ToString("0.#") + orderNote);
            }
        }
        bool sameLo = Mathf.Abs(sizeLo.x - sizeLo.y) <= 0.005f * Mathf.Max(sizeLo.x, 1e-4f) && Mathf.Abs(sizeLo.x - sizeLo.z) <= 0.005f * Mathf.Max(sizeLo.x, 1e-4f);
        bool sameHi = Mathf.Abs(sizeHi.x - sizeHi.y) <= 0.005f * Mathf.Max(sizeHi.x, 1e-4f) && Mathf.Abs(sizeHi.x - sizeHi.z) <= 0.005f * Mathf.Max(sizeHi.x, 1e-4f);
        if (sizeHi.x - sizeLo.x > 1e-4f * Mathf.Max(sizeHi.x, 1f) && sameLo && sameHi)
        {
            // Unreal gives the particle one random scale on all three axes; Unity's separate-axis size would draw a different random number per axis and squash or stretch the mesh
            main.startSize3D = false;
            var uniform = SizeRange(sizeLo.x, sizeHi.x);
            main.startSizeX = uniform;
            main.startSizeY = uniform;
            main.startSizeZ = uniform;
            log.Add("APPLIED " + name + ": start size is one random number for all three axes (the range is the same on every axis), so the mesh keeps its proportions");
        }
        else
        {
            main.startSize3D = true;
            main.startSizeX = SizeRange(sizeLo.x, sizeHi.x);
            main.startSizeY = SizeRange(sizeLo.y, sizeHi.y);
            main.startSizeZ = SizeRange(sizeLo.z, sizeHi.z);
        }
        if (mod.ContainsKey("scaleMeshSize") && mod["scaleMeshSize"] != null)
        {
            var values = L(D(mod["scaleMeshSize"])["values"]);
            var sol = ps.sizeOverLifetime;
            sol.enabled = true;
            bool perAxis = false;
            for (int vi = 0; vi < values.Count && !perAxis; vi++)
            {
                var vd = D(values[vi]);
                if (vd.ContainsKey("Y") && vd.ContainsKey("Z") && (Math.Abs(N(vd["Y"], 1) - N(vd["X"], 1)) > 0.02 || Math.Abs(N(vd["Z"], 1) - N(vd["X"], 1)) > 0.02)) perAxis = true;
            }
            if (perAxis)
            {
                sol.separateAxes = true;
                sol.x = AxisSizeCurve(values, "X");
                sol.y = AxisSizeCurve(values, "Z");
                sol.z = AxisSizeCurve(values, "Y");
                log.Add("UNVERIFIED " + name + ": mesh scale changes differently on each axis over its life, applied as Unity's separate-axis size over lifetime with Unreal's Y and Z swapped like the other axes");
            }
            else
            {
                sol.separateAxes = false;
                sol.size = new ParticleSystem.MinMaxCurve(1f, AbsCurveFrom(values, "X"));
            }
        }
        if (r.ContainsKey("lockedAxis") && r["lockedAxis"] != null)
            log.Add("NOT APPLIED " + name + ": mesh locked axis " + V3(r["lockedAxis"]).ToString() + " (Unity has no locked axis for mesh particles)");
        if (r.ContainsKey("pivotOffset") && V3(r["pivotOffset"]).sqrMagnitude > 0.0001f)
            log.Add("NOT APPLIED " + name + ": mesh renderer pivot offset " + V3(r["pivotOffset"]).ToString());
        if (mod.ContainsKey("dynamicParams") && mod["dynamicParams"] != null && !(r.ContainsKey("streams") && r["streams"] != null && L(D(r["streams"])["dp"]).Count > 0))
            log.Add("NOT APPLIED " + name + ": dynamic material parameters (shader keeps its default values)");
        log.Add("UNVERIFIED " + name + ": mesh particle orientation uses the same axis mapping as the sky dome meshes");
    }

    static Mesh MirroredMesh(Mesh src, string meshName, bool fx, bool fy, bool fz)
    {
        try
        {
            string dir = specFolder + "/ParticleMeshes";
            if (!AssetDatabase.IsValidFolder(dir)) AssetDatabase.CreateFolder(specFolder, "ParticleMeshes");
            string tag = fx && !fy && !fz ? "" : (fx ? "X" : "") + (fy ? "Y" : "") + (fz ? "Z" : "");
            string path = dir + "/" + Safe(meshName) + "_mirrored" + tag + ".asset";
            var existing = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (src.vertexCount == 0 || src.vertices.Length == 0) return null;
            var m = existing != null ? existing : new Mesh();
            m.Clear();
            m.name = Safe(meshName) + "_mirrored" + tag;
            m.indexFormat = src.indexFormat;
            var sign = new Vector3(fx ? -1f : 1f, fy ? -1f : 1f, fz ? -1f : 1f);
            bool odd = ((fx ? 1 : 0) + (fy ? 1 : 0) + (fz ? 1 : 0)) % 2 == 1;
            var v = src.vertices;
            if (v.Length == 0 || v.Length != src.vertexCount) return null;
            for (int i = 0; i < v.Length; i++) v[i] = Vector3.Scale(v[i], sign);
            m.vertices = v;
            var n = src.normals;
            if (n.Length == v.Length)
            {
                for (int i = 0; i < n.Length; i++) n[i] = Vector3.Scale(n[i], sign);
                m.normals = n;
            }
            var t = src.tangents;
            if (t.Length == v.Length)
            {
                for (int i = 0; i < t.Length; i++) t[i] = new Vector4(t[i].x * sign.x, t[i].y * sign.y, t[i].z * sign.z, odd ? -t[i].w : t[i].w);
                m.tangents = t;
            }
            m.uv = src.uv;
            m.uv2 = src.uv2;
            var c = src.colors;
            if (c.Length == v.Length) m.colors = c;
            m.subMeshCount = src.subMeshCount;
            for (int s = 0; s < src.subMeshCount; s++)
            {
                var tris = src.GetTriangles(s);
                if (odd)
                {
                    for (int i = 0; i + 2 < tris.Length; i += 3)
                    {
                        int tmp = tris[i + 1];
                        tris[i + 1] = tris[i + 2];
                        tris[i + 2] = tmp;
                    }
                }
                m.SetTriangles(tris, s);
            }
            m.RecalculateBounds();
            if (existing == null) AssetDatabase.CreateAsset(m, path);
            else EditorUtility.SetDirty(m);
            return m;
        }
        catch (Exception)
        {
            return null;
        }
    }

    static ParticleSystem.MinMaxCurve SizeRange(float lo, float hi)
    {
        if (Mathf.Abs(hi - lo) < 1e-5f) return new ParticleSystem.MinMaxCurve(hi);
        return new ParticleSystem.MinMaxCurve(lo, hi);
    }

    static void AxisSigns(Vector3 ms, List<object> values, bool[] flip, string name)
    {
        string[] comps = { "X", "Z", "Y" };
        string[] labels = { "X", "Y", "Z" };
        for (int i = 0; i < 3; i++)
        {
            float best = ms[i];
            bool pos = ms[i] > 1e-4f, neg = ms[i] < -1e-4f;
            if (values != null && values.Count > 0)
            {
                best = 0f;
                pos = false;
                neg = false;
                foreach (var vo in values)
                {
                    var d = D(vo);
                    if (!d.ContainsKey(comps[i])) continue;
                    float e = ms[i] * (float)N(d[comps[i]], 1);
                    if (Mathf.Abs(e) > Mathf.Abs(best)) best = e;
                    if (e > 1e-4f) pos = true;
                    else if (e < -1e-4f) neg = true;
                }
            }
            flip[i] = best < 0f;
            if (flip[i]) log.Add("APPROX " + name + ": Unreal scale on axis " + labels[i] + " is negative, applied as a mirrored mesh on that axis with the size kept positive (Unity size curves cannot go negative)");
            if (pos && neg) log.Add("APPROX " + name + ": Unreal scale on axis " + labels[i] + " crosses zero over the particle's life, Unity keeps the larger side's direction and the size follows the absolute value");
        }
    }

    static string Safe(string s)
    {
        var sb = new StringBuilder();
        foreach (char ch in s) sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
        return sb.ToString();
    }

    static Color StreamCol(object o)
    {
        var d = D(o);
        return new Color((float)N(d["r"], 1), (float)N(d["g"], 1), (float)N(d["b"], 1), (float)N(d["a"], 1));
    }

    static AnimationCurve CurveOf(List<object> values, out float mid)
    {
        var c = new AnimationCurve();
        int n = values.Count;
        float sum = 0f;
        for (int i = 0; i < n; i++)
        {
            float v = (float)N(values[i], 0);
            sum += v;
            c.AddKey(new Keyframe((n > 1 ? i / (float)(n - 1) : 0f) * holdFrac, v));
        }
        if (n > 0 && holdFrac < 0.999f) c.AddKey(new Keyframe(1f, (float)N(values[n - 1], 0)));
        LinearTangents(c);
        mid = n > 0 ? sum / n : 0f;
        return c;
    }

    static ParticleSystem.MinMaxCurve DataCurve(Dictionary<string, object> c, string mode, out float mid)
    {
        if (mode == "curve")
            return new ParticleSystem.MinMaxCurve(1f, CurveOf(L(c["values"]), out mid));
        if (mode == "range")
        {
            float a = (float)N(c["min"], 0), b = (float)N(c["max"], 0);
            mid = (a + b) * 0.5f;
            return new ParticleSystem.MinMaxCurve(a, b);
        }
        float m1, m2;
        var lo = CurveOf(L(c["min"]), out m1);
        var hi = CurveOf(L(c["max"]), out m2);
        mid = (m1 + m2) * 0.5f;
        return new ParticleSystem.MinMaxCurve(1f, lo, hi);
    }

    static bool BuildColorStreams(ParticleSystem ps, ParticleSystemRenderer pr, Dictionary<string, object> mod, string name, Dictionary<string, object> rend)
    {
        var shared = pr.sharedMaterials;
        if (shared == null || shared.Length == 0) return false;
        foreach (var m in shared)
            if (m == null || !m.HasProperty("_PorterParticleStreams")) return false;
        var st = rend != null && rend.ContainsKey("streams") && rend["streams"] != null ? D(rend["streams"]) : null;
        List<object> streamColor = st != null && st.ContainsKey("color") && st["color"] != null ? L(st["color"]) : null;
        if (streamColor != null && streamColor.Count < 2) streamColor = null;

        Color cmin = Color.white, cmax = Color.white;
        if (mod.ContainsKey("color") && mod["color"] != null) ColorRange(mod["color"], out cmin, out cmax);
        Color start = (cmin + cmax) * 0.5f;
        if (Mathf.Abs(cmin.r - cmax.r) + Mathf.Abs(cmin.g - cmax.g) + Mathf.Abs(cmin.b - cmax.b) + Mathf.Abs(cmin.a - cmax.a) > 0.002f)
            log.Add("APPROX " + name + ": random start colour range averaged");
        List<object> values = mod.ContainsKey("scaleColor") && mod["scaleColor"] != null ? L(D(mod["scaleColor"])["values"]) : null;
        int n = values == null ? 0 : values.Count;
        if (streamColor != null)
        {
            n = streamColor.Count;
            start = Color.white;
        }
        var cr = new AnimationCurve();
        var cg = new AnimationCurve();
        var cb = new AnimationCurve();
        var ca = new AnimationCurve();
        int steps = n > 1 ? n : 1;
        float maxV = 0f, rawPeak = 0f;
        bool hadNegative = false;
        for (int i = 0; i < steps; i++)
        {
            float t = steps > 1 ? i / (float)(steps - 1) * holdFrac : 0f;
            Color c = streamColor != null ? StreamCol(streamColor[i]) : (n > 0 ? Col(values[i]) : Color.white);
            float vr = start.r * c.r, vg = start.g * c.g, vb = start.b * c.b;
            if (vr < 0f || vg < 0f || vb < 0f) hadNegative = true;
            vr = Mathf.Max(0f, vr);
            vg = Mathf.Max(0f, vg);
            vb = Mathf.Max(0f, vb);
            float peak = Mathf.Max(vr, Mathf.Max(vg, vb));
            rawPeak = Mathf.Max(rawPeak, peak);
            if (peak > StreamColourPeakCap)
            {
                float k = StreamColourPeakCap / peak;
                vr *= k;
                vg *= k;
                vb *= k;
            }
            cr.AddKey(new Keyframe(t, vr));
            cg.AddKey(new Keyframe(t, vg));
            cb.AddKey(new Keyframe(t, vb));
            ca.AddKey(new Keyframe(t, Mathf.Max(0f, start.a * c.a)));
            maxV = Mathf.Max(maxV, vr, vg, vb);
        }
        if (steps > 1 && holdFrac < 0.999f)
            foreach (var held in new[] { cr, cg, cb, ca }) held.AddKey(new Keyframe(1f, held[held.length - 1].value));
        if (hadNegative)
            log.Add("APPROX " + name + ": negative colour values (an averaging artefact of the replay) clamped to 0");
        if (rawPeak > StreamColourPeakCap)
            log.Add("APPROX " + name + ": colour peak " + rawPeak.ToString("0.###") + " scaled down to " + StreamColourPeakCap.ToString("0.###") + " with its hue kept, because Unreal's exposure and tone mapping tame values this large and Unity does not");
        LinearTangents(cr);
        LinearTangents(cg);
        LinearTangents(cb);
        LinearTangents(ca);

        var main = ps.main;
        main.startColor = new ParticleSystem.MinMaxGradient(Color.white);
        var col = ps.colorOverLifetime;
        col.enabled = false;
        var cd = ps.customData;
        cd.enabled = true;
        cd.SetMode(ParticleSystemCustomData.Custom1, ParticleSystemCustomDataMode.Vector);
        cd.SetVectorComponentCount(ParticleSystemCustomData.Custom1, 4);
        cd.SetVector(ParticleSystemCustomData.Custom1, 0, new ParticleSystem.MinMaxCurve(1f, cr));
        cd.SetVector(ParticleSystemCustomData.Custom1, 1, new ParticleSystem.MinMaxCurve(1f, cg));
        cd.SetVector(ParticleSystemCustomData.Custom1, 2, new ParticleSystem.MinMaxCurve(1f, cb));
        cd.SetVector(ParticleSystemCustomData.Custom1, 3, new ParticleSystem.MinMaxCurve(1f, ca));
        var dpList = st != null && st.ContainsKey("dp") && st["dp"] != null ? L(st["dp"]) : new List<object>();
        var slotCurves = new ParticleSystem.MinMaxCurve[4];
        for (int q = 0; q < 4; q++) slotCurves[q] = new ParticleSystem.MinMaxCurve(0f);
        int slot = 0;
        var dpBase = new Dictionary<int, Vector4>();
        var dpSlot = new Dictionary<int, Vector4>();
        var moving = new List<DPValue>();
        foreach (var dpo in dpList)
        {
            var dp = D(dpo);
            int idx = (int)N(dp["index"], 0);
            var comps = L(dp["comps"]);
            var bv = Vector4.zero;
            for (int k = 0; k < 4 && k < comps.Count; k++)
            {
                var cc = D(comps[k]);
                string mode = S(cc["mode"]);
                if (mode == "const")
                {
                    bv[k] = (float)N(cc["value"], 0);
                    continue;
                }
                float mid;
                var curve = DataCurve(cc, mode, out mid);
                moving.Add(new DPValue { index = idx, comp = k, mode = mode, curve = curve, mid = mid, attr = S(dp["attr"]) });
            }
            dpBase[idx] = bv;
            dpSlot[idx] = new Vector4(-1f, -1f, -1f, -1f);
        }
        bool wantAge = false, wantRand = false, wantSize = false, canBake = true;
        foreach (var sm in shared)
        {
            if (sm.HasProperty("_PorterAgeSlot")) wantAge = true;
            if (sm.HasProperty("_PorterRandSlot")) wantRand = true;
            if (sm.HasProperty("_PorterSizeRef")) wantSize = true;
            if (!sm.HasProperty("_PorterCurveAge")) canBake = false;
        }
        Vector4 sizeRef = Vector4.zero;
        if (wantSize) sizeRef = SizeReference(ps, pr);
        var sol = ps.sizeOverLifetime;
        bool sizeMoves = wantSize && sizeRef.w > 0.5f && sol.enabled;

        // Custom Data 2 only has 4 slots. A value that only follows the particle's age does not need one of its own:
        // its curve goes into the material and the shader reads it with the age, which takes a single shared slot.
        int randomValues = 0;
        foreach (var v in moving)
            if (v.mode != "curve") randomValues++;
        bool crowded = moving.Count + (wantAge ? 1 : 0) + (sizeMoves ? 1 : 0) > 4 || (sizeMoves && sol.separateAxes);
        float ageSlot = -1f, curveAge = -1f;
        if (wantAge || (canBake && crowded && randomValues < 4))
        {
            if (slot < 4)
            {
                slotCurves[slot] = new ParticleSystem.MinMaxCurve(1f, holdFrac < 0.999f ? HeldAge(holdFrac) : AnimationCurve.Linear(0f, 0f, 1f, 1f));
                ageSlot = slot;
                slot++;
            }
        }
        if (canBake) curveAge = ageSlot;

        var baked = new List<DPValue>();
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var v in moving)
            {
                // random values go first, only they need a slot of their own
                if ((v.mode == "curve") != (pass == 1)) continue;
                var sv = dpSlot[v.index];
                if (slot < 4)
                {
                    slotCurves[slot] = v.curve;
                    sv[v.comp] = slot;
                    slot++;
                }
                else if (curveAge >= 0f && v.mode != "range")
                {
                    sv[v.comp] = BakedCurveSlot;
                    baked.Add(v);
                    if (v.mode != "curve")
                        log.Add("APPROX " + name + ": " + v.attr + " component " + "xyzw"[v.comp] + " is random between particles but no Custom Data slot is free, every particle follows the average curve");
                }
                else
                {
                    var bv = dpBase[v.index];
                    bv[v.comp] = v.mid;
                    dpBase[v.index] = bv;
                    log.Add("NOT APPLIED " + name + ": " + v.attr + " component " + "xyzw"[v.comp] + " has no free Custom Data slot, held at " + v.mid.ToString("0.###"));
                }
                dpSlot[v.index] = sv;
            }
        }
        if (wantAge && ageSlot < 0f)
            log.Add("NOT APPLIED " + name + ": the shader reads the particle age (ParticleRelativeTime) but all 4 Custom Data slots are taken by dynamic parameters, so it reads 0");
        float randSlot = -1f;
        bool randStream = false;
        if (wantRand)
        {
            if (slot < 4)
            {
                slotCurves[slot] = new ParticleSystem.MinMaxCurve(0f, 1f);
                randSlot = slot;
                slot++;
            }
            else
            {
                // Custom Data 2 is full, so the random number comes from Unity's own Stable Random stream, which lands in TEXCOORD3.x:
                // slot 4 of the shader (slots 4 to 7 are read from TEXCOORD3)
                randSlot = 4f;
                randStream = true;
            }
        }
        float sizeSlot = -1f;
        if (wantSize)
        {
            if (sizeMoves)
            {
                if (!sol.separateAxes && slot < 4)
                {
                    slotCurves[slot] = sol.size;
                    sizeSlot = slot;
                    slot++;
                }
                else if (curveAge >= 0f) sizeSlot = BakedCurveSlot;
                else log.Add("APPROX " + name + ": no Custom Data slot for the size curve, so vertex animation also grows and shrinks with the particle's size over its life");
            }
            if (sizeRef.w < 0.5f) log.Add("NOT APPLIED " + name + ": vertex animation cannot follow this renderer's particle size");
            pr.enableGPUInstancing = false;
        }
        if (slot > 0 || wantSize)
        {
            cd.SetMode(ParticleSystemCustomData.Custom2, ParticleSystemCustomDataMode.Vector);
            cd.SetVectorComponentCount(ParticleSystemCustomData.Custom2, 4);
            for (int q = 0; q < 4; q++) cd.SetVector(ParticleSystemCustomData.Custom2, q, slotCurves[q]);
        }
        var streams = new List<ParticleSystemVertexStream>
        {
            ParticleSystemVertexStream.Position,
            ParticleSystemVertexStream.Normal,
            ParticleSystemVertexStream.Color,
            ParticleSystemVertexStream.UV,
            ParticleSystemVertexStream.UV2,
            ParticleSystemVertexStream.Custom1XYZW,
            ParticleSystemVertexStream.Tangent
        };
        if (slot > 0 || wantSize) streams.Insert(streams.Count - 1, ParticleSystemVertexStream.Custom2XYZW);
        if (randStream || wantSize) streams.Insert(streams.Count - 1, ParticleSystemVertexStream.StableRandomX);
        if (wantSize)
        {
            // TEXCOORD3 = random + particle centre, TEXCOORD4 = vertex position in the mesh
            streams.Insert(streams.Count - 1, ParticleSystemVertexStream.Center);
            streams.Insert(streams.Count - 1, ParticleSystemVertexStream.UV3);
            streams.Insert(streams.Count - 1, ParticleSystemVertexStream.UV4);
        }
        pr.SetActiveVertexStreams(streams);
        var copies = new Material[shared.Length];
        for (int i = 0; i < shared.Length; i++) copies[i] = StreamCopy(shared[i], name);
        foreach (var kv in dpBase)
        {
            foreach (var cm in copies)
            {
                string bp = "_DP_Dynamic_Parameter_" + kv.Key;
                string sp = "_PorterDPSlot" + kv.Key;
                if (cm.HasProperty(bp)) cm.SetVector(bp, kv.Value);
                var sv2 = dpSlot[kv.Key];
                if (cm.HasProperty(sp)) cm.SetVector(sp, sv2);
                else if (sv2.x >= 0f || sv2.y >= 0f || sv2.z >= 0f || sv2.w >= 0f)
                    log.Add("CHECK " + name + ": material " + cm.name + " has no " + sp + ", Dynamic Parameter " + kv.Key + " does nothing: the part of the Unreal material that reads it (for example refraction) was not converted");
                EditorUtility.SetDirty(cm);
            }
        }
        foreach (var cm in copies)
        {
            if (cm.HasProperty("_PorterAgeSlot")) cm.SetFloat("_PorterAgeSlot", ageSlot);
            if (cm.HasProperty("_PorterRandSlot")) cm.SetFloat("_PorterRandSlot", randSlot);
            if (cm.HasProperty("_PorterSizeRef")) cm.SetVector("_PorterSizeRef", sizeRef);
            if (cm.HasProperty("_PorterSizeSlot")) cm.SetFloat("_PorterSizeSlot", sizeSlot);
            if (cm.HasProperty("_PorterCurveAge")) cm.SetFloat("_PorterCurveAge", curveAge);
            foreach (var v in baked) SetCurveKeys(cm, "_PorterDPKey" + v.index + "_", v.comp, v.curve);
            if (sizeSlot == BakedCurveSlot)
            {
                SetCurveKeys(cm, "_PorterSizeKey", 0, sol.separateAxes ? sol.x : sol.size);
                SetCurveKeys(cm, "_PorterSizeKey", 1, sol.separateAxes ? sol.y : sol.size);
                SetCurveKeys(cm, "_PorterSizeKey", 2, sol.separateAxes ? sol.z : sol.size);
            }
            EditorUtility.SetDirty(cm);
        }
        if (slot > 0) log.Add("STREAMS " + name + ": " + slot + " per-particle value(s) sent to the shader in Custom Data 2 (dynamic parameters" + (ageSlot >= 0f ? ", particle age" : "") + (randSlot >= 0f && !randStream ? ", particle random" : "") + "), the rest set as fixed values on the material copy");
        if (randStream) log.Add("STREAMS " + name + ": the particle random number is sent in Unity's Stable Random vertex stream (slot 4), as all 4 Custom Data 2 slots hold dynamic parameters");
        pr.sharedMaterials = copies;
        if (baked.Count > 0 || sizeSlot == BakedCurveSlot)
            log.Add("STREAMS " + name + ": " + baked.Count + " Dynamic Parameter curve(s)" + (sizeSlot == BakedCurveSlot ? " and the size curve" : "") + " stored in the material and read by particle age");
        log.Add("STREAMS " + name + ": particle colour (start colour x colour scale, up to " + maxV.ToString("0.###") + ") is sent to the shader in Custom Data 1, so mesh vertex colours stay separate; materials copied per emitter with _PorterParticleStreams = 1");
        return true;
    }

    class DPValue
    {
        public int index, comp;
        public string mode, attr;
        public ParticleSystem.MinMaxCurve curve;
        public float mid;
    }

    // A slot number the shader reads as "use the curve stored in the material". Must match PORTER_CURVE_KEYS in the shader converter.
    const float BakedCurveSlot = 8f;
    const int CurveKeys = 16;

    static void SetCurveKeys(Material m, string prefix, int comp, ParticleSystem.MinMaxCurve curve)
    {
        for (int j = 0; j < CurveKeys; j++)
        {
            if (!m.HasProperty(prefix + j)) return;
            var key = m.GetVector(prefix + j);
            // held particles: the age sent to the shader reaches 1 at holdFrac, so the stored keys cover that part only
            key[comp] = curve.Evaluate(j / (CurveKeys - 1f) * (holdFrac < 0.999f ? holdFrac : 1f), 0.5f);
            m.SetVector(prefix + j, key);
        }
    }

    static void LinearTangents(AnimationCurve c)
    {
        int n = c.length;
        for (int i = 0; i < n; i++)
        {
            var k = c[i];
            float inT = i > 0 ? (k.value - c[i - 1].value) / Mathf.Max(1e-6f, k.time - c[i - 1].time) : 0f;
            float outT = i < n - 1 ? (c[i + 1].value - k.value) / Mathf.Max(1e-6f, c[i + 1].time - k.time) : 0f;
            if (i == 0) inT = outT;
            if (i == n - 1) outT = inT;
            k.inTangent = inT;
            k.outTangent = outT;
            c.MoveKey(i, k);
        }
    }

    static readonly float[] DiagTimes = { 0.1f, 0.5f, 1f, 2f, 4f };

    static void Diagnose(GameObject root)
    {
        foreach (var ps in root.GetComponentsInChildren<ParticleSystem>(true))
        {
            string n = ps.gameObject.name;
            try
            {
                DescribeSystem(ps, n);
                DescribeRenderer(ps.GetComponent<ParticleSystemRenderer>(), n);
                MeasureSystem(ps, n);
                DrawTest(ps, n);
            }
            catch (Exception ex) { log.Add("DIAG " + n + ": could not be inspected, " + ex.GetType().Name + ": " + ex.Message); }
        }
    }

    // Renders one emitter alone and counts the pixels it changes, so "it does not show up" is measured inside Unity.
    static void DrawTest(ParticleSystem ps, string n)
    {
        var pr = ps.GetComponent<ParticleSystemRenderer>();
        if (pr == null) return;
        if (pr.renderMode == ParticleSystemRenderMode.None && !ps.trails.enabled)
        {
            var lights = ps.lights;
            log.Add("DRAW " + n + ": nothing to see by itself" + (lights.enabled && lights.light != null ? ", it is a light with a range of " + (lights.light.range * lights.range.constant).ToString("0.##") + " m that only lights surfaces inside that range" : ""));
            return;
        }
        if (!ps.gameObject.activeInHierarchy || SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) return;
        foreach (var mat in pr.sharedMaterials)
        {
            if (mat == null || mat.shader == null) continue;
            foreach (var msg in ShaderUtil.GetShaderMessages(mat.shader))
                if (msg.severity.ToString() == "Error") { log.Add("DRAW " + n + ": SHADER ERROR in " + mat.shader.name + ": " + msg.message); break; }
        }
        int layer = ps.gameObject.layer;
        bool async = ShaderUtil.allowAsyncCompilation;
        var camObject = new GameObject("PorterDrawTest") { hideFlags = HideFlags.HideAndDontSave };
        var target = new RenderTexture(256, 256, 24);
        var picture = new Texture2D(256, 256, TextureFormat.RGB24, false);
        var own = pr.sharedMaterials;
        Material plain = null;
        try
        {
            ShaderUtil.allowAsyncCompilation = false;
            ps.gameObject.layer = 31;
            var cam = camObject.AddComponent<Camera>();
            cam.enabled = false;
            cam.cullingMask = 1 << 31;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.25f, 0.25f, 0.25f, 1f);
            cam.targetTexture = target;
            cam.depthTextureMode = DepthTextureMode.Depth;
            int drawn = DrawnPixels(ps, pr, cam, target, picture);
            if (drawn < 0) { log.Add("DRAW " + n + ": not tested, no particle was alive at any of the sampled times"); return; }
            string text = "DRAW " + n + ": " + drawn + " pixels drawn with its own material";
            if (drawn < 20)
            {
                plain = new Material(Shader.Find("Unlit/Color")) { color = Color.magenta };
                var swap = new Material[own.Length];
                for (int i = 0; i < swap.Length; i++) swap[i] = plain;
                pr.sharedMaterials = swap;
                int bare = DrawnPixels(ps, pr, cam, target, picture);
                text += ", " + bare + " with a plain material: " + (bare >= 20 ? "INVISIBLE because of its SHADER or colour" : "INVISIBLE because of the particle system or mesh, not the shader");
            }
            log.Add(text);
        }
        catch (Exception ex) { log.Add("DRAW " + n + ": could not be tested, " + ex.GetType().Name + ": " + ex.Message); }
        finally
        {
            pr.sharedMaterials = own;
            ps.gameObject.layer = layer;
            ShaderUtil.allowAsyncCompilation = async;
            ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
            RenderTexture.active = null;
            UnityEngine.Object.DestroyImmediate(camObject);
            UnityEngine.Object.DestroyImmediate(target);
            UnityEngine.Object.DestroyImmediate(picture);
            if (plain != null) UnityEngine.Object.DestroyImmediate(plain);
        }
    }

    // The most pixels that differ from the background, over a few times and view angles
    static int DrawnPixels(ParticleSystem ps, ParticleSystemRenderer pr, Camera cam, RenderTexture target, Texture2D picture)
    {
        int best = -1;     // stays -1 when there was never a particle to draw
        foreach (float at in new float[] { 0.1f, 0.3f, 0.5f, 1f, 2f, 4f })
        {
            ps.Simulate(at, false, true);
            if (ps.particleCount == 0) continue;
            var bounds = pr.bounds;
            float reach = Mathf.Max(0.1f, bounds.extents.magnitude);
            foreach (float yaw in new float[] { 0f, 50f })
            {
                var turn = Quaternion.Euler(20f, yaw, 0f);
                cam.transform.position = bounds.center - turn * Vector3.forward * reach * 2.5f;
                cam.transform.rotation = turn;
                cam.nearClipPlane = reach * 0.05f;
                cam.farClipPlane = reach * 10f;
                cam.Render();
                RenderTexture.active = target;
                picture.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                var pixels = picture.GetPixels32();
                var back = pixels[0];
                int count = 0;
                foreach (var p in pixels)
                    if (Mathf.Abs(p.r - back.r) + Mathf.Abs(p.g - back.g) + Mathf.Abs(p.b - back.b) > 6) count++;
                best = Mathf.Max(best, count);
            }
        }
        return best;
    }

    static string Show(ParticleSystem.MinMaxCurve c)
    {
        if (c.mode == ParticleSystemCurveMode.Constant) return c.constant.ToString("0.####");
        if (c.mode == ParticleSystemCurveMode.TwoConstants) return c.constantMin.ToString("0.####") + ".." + c.constantMax.ToString("0.####");
        var parts = new List<string>();
        for (int i = 0; i <= 4; i++)
        {
            float lo = c.Evaluate(i / 4f, 0f), hi = c.Evaluate(i / 4f, 1f);
            parts.Add(Mathf.Abs(hi - lo) < 1e-4f ? lo.ToString("0.###") : lo.ToString("0.###") + ".." + hi.ToString("0.###"));
        }
        return "curve[" + string.Join(", ", parts.ToArray()) + "]";
    }

    static string Show3(ParticleSystem.MinMaxCurve x, ParticleSystem.MinMaxCurve y, ParticleSystem.MinMaxCurve z)
    {
        return "x=" + Show(x) + " y=" + Show(y) + " z=" + Show(z);
    }

    static void DescribeSystem(ParticleSystem ps, string n)
    {
        var m = ps.main;
        log.Add("DIAG Unity " + n + ": duration " + m.duration.ToString("0.###") + ", loop " + m.loop + ", lifetime " + Show(m.startLifetime) + ", speed " + Show(m.startSpeed) + ", size " + (m.startSize3D ? Show3(m.startSizeX, m.startSizeY, m.startSizeZ) : Show(m.startSize)) + ", gravity " + Show(m.gravityModifier) + ", " + m.simulationSpace + " space, scaling " + m.scalingMode + ", max " + m.maxParticles);
        log.Add("DIAG Unity " + n + ": start rotation " + (m.startRotation3D ? Show3(m.startRotationX, m.startRotationY, m.startRotationZ) : Show(m.startRotation)) + " (radians)");
        var em = ps.emission;
        var bursts = new ParticleSystem.Burst[em.burstCount];
        em.GetBursts(bursts);
        var list = new List<string>();
        foreach (var b in bursts) list.Add(Show(b.count) + " at " + b.time.ToString("0.###") + " s");
        log.Add("DIAG Unity " + n + ": emission " + (em.enabled ? "on" : "OFF") + ", rate " + Show(em.rateOverTime) + ", bursts " + (list.Count == 0 ? "none" : string.Join(", ", list.ToArray())));
        var sh = ps.shape;
        if (sh.enabled) log.Add("DIAG Unity " + n + ": shape " + sh.shapeType + " radius " + sh.radius.ToString("0.###") + " angle " + sh.angle.ToString("0.#") + " scale " + sh.scale.ToString("0.###") + " position " + sh.position.ToString("0.###") + " rotation " + sh.rotation.ToString("0.#"));
        var v = ps.velocityOverLifetime;
        if (v.enabled) log.Add("DIAG Unity " + n + ": velocity over life " + Show3(v.x, v.y, v.z) + ", speed modifier " + Show(v.speedModifier) + ", " + v.space + " space");
        var lim = ps.limitVelocityOverLifetime;
        if (lim.enabled) log.Add("DIAG Unity " + n + ": drag " + Show(lim.drag) + ", speed limit " + Show(lim.limit) + ", dampen " + lim.dampen.ToString("0.###"));
        var f = ps.forceOverLifetime;
        if (f.enabled) log.Add("DIAG Unity " + n + ": force " + Show3(f.x, f.y, f.z));
        var s = ps.sizeOverLifetime;
        if (s.enabled) log.Add("DIAG Unity " + n + ": size over life " + (s.separateAxes ? Show3(s.x, s.y, s.z) : Show(s.size)));
        var r = ps.rotationOverLifetime;
        if (r.enabled) log.Add("DIAG Unity " + n + ": rotation over life " + Show3(r.x, r.y, r.z));
        var t = ps.textureSheetAnimation;
        if (t.enabled) log.Add("DIAG Unity " + n + ": flipbook " + t.numTilesX + " x " + t.numTilesY);
    }

    static void DescribeRenderer(ParticleSystemRenderer pr, string n)
    {
        if (pr == null) return;
        if (!pr.enabled) log.Add("DIAG Unity " + n + ": the renderer is turned OFF, nothing is drawn");
        log.Add("DIAG Unity " + n + ": draws " + pr.renderMode + ", alignment " + pr.alignment + ", pivot " + pr.pivot.ToString("0.###") + ", flip " + pr.flip.ToString("0.###") + (pr.renderMode == ParticleSystemRenderMode.Stretch ? ", length " + pr.lengthScale.ToString("0.###") + ", speed stretch " + pr.velocityScale.ToString("0.###") : ""));
        if (pr.renderMode == ParticleSystemRenderMode.Mesh)
        {
            var meshes = new Mesh[pr.meshCount];
            int count = pr.GetMeshes(meshes);
            if (count == 0) log.Add("DIAG Unity " + n + ": MISSING mesh, a mesh renderer with no mesh");
            for (int i = 0; i < count; i++)
                if (meshes[i] == null) log.Add("DIAG Unity " + n + ": MISSING mesh in slot " + i);
                else log.Add("DIAG Unity " + n + ": mesh " + AssetDatabase.GetAssetPath(meshes[i]) + " is " + meshes[i].bounds.size.ToString("0.###") + " m before particle size, " + meshes[i].vertexCount + " vertices");
        }
        foreach (var mat in pr.sharedMaterials)
        {
            if (mat == null || mat.shader == null)
            {
                log.Add("DIAG Unity " + n + ": MISSING material");
                continue;
            }
            var empty = new List<string>();
            for (int i = 0; i < ShaderUtil.GetPropertyCount(mat.shader); i++)
            {
                if (ShaderUtil.GetPropertyType(mat.shader, i) != ShaderUtil.ShaderPropertyType.TexEnv) continue;
                string prop = ShaderUtil.GetPropertyName(mat.shader, i);
                if (mat.GetTexture(prop) == null) empty.Add(prop);
            }
            log.Add("DIAG Unity " + n + ": material " + AssetDatabase.GetAssetPath(mat) + " with shader " + mat.shader.name + (empty.Count > 0 ? ", EMPTY texture slots: " + string.Join(", ", empty.ToArray()) : ""));
        }
    }

    static void MeasureSystem(ParticleSystem ps, string n)
    {
        var buffer = new ParticleSystem.Particle[Mathf.Max(1, ps.main.maxParticles)];
        foreach (float at in DiagTimes)
        {
            ps.Simulate(at, false, true);
            int count = ps.GetParticles(buffer);
            string text = "COMPARE Unity " + n + " t=" + at.ToString("0.##") + "s: " + count + " alive";
            if (count > 0)
            {
                var lo = buffer[0].position;
                var hi = lo;
                var size = Vector3.zero;
                for (int i = 0; i < count; i++)
                {
                    lo = Vector3.Min(lo, buffer[i].position);
                    hi = Vector3.Max(hi, buffer[i].position);
                    size += buffer[i].GetCurrentSize3D(ps);
                }
                var box = hi - lo;
                size /= count;
                text += ", spread " + box.x.ToString("0.00") + " x " + box.y.ToString("0.00") + " x " + box.z.ToString("0.00") + " m (x, up, z), mean size " + size.x.ToString("0.###") + " x " + size.y.ToString("0.###") + " x " + size.z.ToString("0.###");
            }
            log.Add(text);
        }
        ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
    }

    static float StartValue(ParticleSystem.MinMaxCurve c)
    {
        return c.mode == ParticleSystemCurveMode.TwoConstants ? (c.constantMin + c.constantMax) * 0.5f : c.constant;
    }

    // What the particle's size was converted as: xyz, and w = 1 for a mesh, 2 for a billboard, 0 when it cannot be measured.
    static Vector4 SizeReference(ParticleSystem ps, ParticleSystemRenderer pr)
    {
        var main = ps.main;
        var size = new Vector3(Mathf.Abs(StartValue(main.startSizeX)), Mathf.Abs(StartValue(main.startSizeY)), Mathf.Abs(StartValue(main.startSizeZ)));
        if (pr.renderMode == ParticleSystemRenderMode.Mesh)
            return BakeMeshPositions(pr) ? new Vector4(size.x, size.y, size.z, 1f) : Vector4.zero;
        if ((pr.renderMode == ParticleSystemRenderMode.Billboard || pr.renderMode == ParticleSystemRenderMode.HorizontalBillboard) && pr.pivot.sqrMagnitude < 1e-6f)
            return new Vector4(size.x, size.y, size.z, 2f);
        return Vector4.zero;
    }

    // A mesh imported from an FBX with Read/Write off (Unity's default) cannot be drawn by a Particle System once it is copied, so the copy is rebuilt from its data, which is readable.
    static Mesh ReadableCopy(Mesh src)
    {
        if (src.isReadable) return UnityEngine.Object.Instantiate(src);
        var m = new Mesh();
        m.name = src.name;
        m.indexFormat = src.indexFormat;
        m.vertices = src.vertices;
        m.normals = src.normals;
        m.tangents = src.tangents;
        m.colors32 = src.colors32;
        for (int ch = 0; ch < 8; ch++)
        {
            var uvs = new List<Vector4>();
            src.GetUVs(ch, uvs);
            if (uvs.Count > 0) m.SetUVs(ch, uvs);
        }
        m.subMeshCount = src.subMeshCount;
        for (int sm = 0; sm < src.subMeshCount; sm++) m.SetTriangles(src.GetTriangles(sm), sm);
        m.bounds = src.bounds;
        return m;
    }

    // Copies each particle mesh with every vertex's own position in UV3 and UV4, which the shader compares with where the vertex is drawn.
    static bool BakeMeshPositions(ParticleSystemRenderer pr)
    {
        var meshes = new Mesh[pr.meshCount];
        int count = pr.GetMeshes(meshes);
        if (count == 0) return false;
        string dir = specFolder + "/ParticleMeshes";
        if (!AssetDatabase.IsValidFolder(dir)) AssetDatabase.CreateFolder(specFolder, "ParticleMeshes");
        var baked = new Mesh[count];
        for (int i = 0; i < count; i++)
        {
            Mesh src = meshes[i];
            if (src == null) return false;
            if (src.name.EndsWith("_pivot"))
            {
                baked[i] = src;
                continue;
            }
            string path = dir + "/" + Safe(src.name) + "_pivot.asset";
            var copy = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            bool fresh = copy == null;
            Mesh readable = ReadableCopy(src);
            if (fresh) copy = readable;
            else
            {
                EditorUtility.CopySerialized(readable, copy);
                UnityEngine.Object.DestroyImmediate(readable);
            }
            copy.name = Safe(src.name) + "_pivot";
            var v = copy.vertices;
            var xy = new Vector2[v.Length];
            var z = new Vector2[v.Length];
            for (int k = 0; k < v.Length; k++)
            {
                xy[k] = new Vector2(v[k].x, v[k].y);
                z[k] = new Vector2(v[k].z, 0f);
            }
            copy.uv3 = xy;
            copy.uv4 = z;
            if (fresh) AssetDatabase.CreateAsset(copy, path);
            else EditorUtility.SetDirty(copy);
            baked[i] = copy;
        }
        pr.SetMeshes(baked);
        return true;
    }

    static string ScalarPropertyName(string parameter)
    {
        var sb = new StringBuilder();
        foreach (char ch in parameter) sb.Append(ch < 128 && (char.IsLetterOrDigit(ch) || ch == '_') ? ch : '_');
        string id = sb.ToString();
        if (id.Length > 0 && char.IsDigit(id[0])) id = "_" + id;
        string raw = "_S_" + id;
        var collapsed = new StringBuilder();
        for (int i = 0; i < raw.Length; i++)
            if (!(raw[i] == '_' && i > 0 && raw[i - 1] == '_')) collapsed.Append(raw[i]);
        return collapsed.ToString();
    }

    static Material ScalarCopy(Material src, string emitter)
    {
        string srcPath = AssetDatabase.GetAssetPath(src);
        string dir = string.IsNullOrEmpty(srcPath) ? specFolder : Path.GetDirectoryName(srcPath).Replace('\\', '/');
        string path = dir + "/" + Safe(src.name) + "_" + Safe(currentBlueprint) + "_" + Safe(emitter) + "_params.mat";
        var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (existing != null)
        {
            EditorUtility.CopySerialized(src, existing);
            existing.name = Path.GetFileNameWithoutExtension(path);
            return existing;
        }
        var inst = new Material(src);
        AssetDatabase.CreateAsset(inst, path);
        return inst;
    }

    static void ApplyRendererSettings(ParticleSystemRenderer pr, Dictionary<string, object> rend, string name)
    {
        if (rend == null) return;
        if (rend.ContainsKey("sortOrder") && rend["sortOrder"] != null)
        {
            int order = (int)N(rend["sortOrder"], 0);
            if (order != 0)
            {
                pr.sortingOrder = Mathf.Clamp(order, -32768, 32767);
                log.Add("APPLIED " + name + ": Unreal sort order hint " + order + " as the renderer's Order in Layer (it only orders against other transparent objects of the same sorting layer)");
            }
        }
        ApplyVectorOverrides(pr, rend, name);
        ApplyGradientOverrides(pr, rend, name);
        if (!rend.ContainsKey("materialScalars") || rend["materialScalars"] == null) return;
        var scalars = D(rend["materialScalars"]);
        if (scalars.Count == 0) return;
        var mats = pr.sharedMaterials;
        bool changed = false;
        string ownTail = "_" + Safe(currentBlueprint) + "_" + Safe(name);
        for (int i = 0; i < mats.Length; i++)
        {
            var m = mats[i];
            if (m == null) continue;
            bool own = m.name.EndsWith(ownTail) || m.name.EndsWith(ownTail + "_params");
            Material target = null;
            foreach (var kv in scalars)
            {
                string prop = ScalarPropertyName(kv.Key);
                if (!m.HasProperty(prop))
                {
                    log.Add("CHECK " + name + ": renderer material override '" + kv.Key + "' = " + N(kv.Value, 0).ToString("0.###", CultureInfo.InvariantCulture) + " has no matching property " + prop + " on " + m.name + " (that part of the Unreal material was not converted)");
                    continue;
                }
                if (target == null) target = own ? m : ScalarCopy(m, name);
                target.SetFloat(prop, (float)N(kv.Value, 0));
                log.Add("APPLIED " + name + ": renderer material override " + prop + " = " + N(kv.Value, 0).ToString("0.###", CultureInfo.InvariantCulture));
            }
            if (target != null)
            {
                EditorUtility.SetDirty(target);
                mats[i] = target;
                changed = true;
            }
        }
        if (changed) pr.sharedMaterials = mats;
    }

    static void ApplyGradientOverrides(ParticleSystemRenderer pr, Dictionary<string, object> rend, string name)
    {
        if (!rend.ContainsKey("materialGradients") || rend["materialGradients"] == null) return;
        var gradients = L(rend["materialGradients"]);
        if (gradients.Count == 0) return;
        var mats = pr.sharedMaterials;
        string ownTail = "_" + Safe(currentBlueprint) + "_" + Safe(name);
        bool changed = false;
        foreach (var entry in gradients)
        {
            var gradient = D(entry);
            string param = S(gradient["param"]);
            var colors = L(gradient["colors"]);
            bool applied = false;
            for (int i = 0; i < mats.Length; i++)
            {
                var m = mats[i];
                if (m == null) continue;
                string prop = TextureProperty(m.shader, param);
                if (prop == null || !m.HasProperty(prop)) continue;
                var target = (m.name.EndsWith(ownTail) || m.name.EndsWith(ownTail + "_params")) ? m : ScalarCopy(m, name);
                target.SetTexture(prop, GradientTexture(colors, specFolder + "/Gradients/" + Safe(currentBlueprint) + "_" + Safe(name) + "_" + Safe(param) + ".asset"));
                EditorUtility.SetDirty(target);
                mats[i] = target;
                changed = applied = true;
                log.Add("APPLIED " + name + ": colour curve baked into " + prop + " on " + target.name);
            }
            if (!applied) log.Add("CHECK " + name + ": no material has the texture parameter '" + param + "' that Unreal fills from a colour curve");
        }
        if (changed) pr.sharedMaterials = mats;
    }

    static string TextureProperty(Shader shader, string param)
    {
        string shaderPath = AssetDatabase.GetAssetPath(shader);
        if (string.IsNullOrEmpty(shaderPath)) return null;
        string manifestPath = Path.ChangeExtension(shaderPath, ".textures.json");
        if (!File.Exists(manifestPath)) return null;
        var manifest = D(PorterMiniJson.Parse(File.ReadAllText(manifestPath)));
        if (manifest == null || !manifest.ContainsKey("textureSources") || !manifest.ContainsKey("textures")) return null;
        foreach (var item in L(manifest["textureSources"]))
        {
            var source = D(item);
            if (S(source["param"]) != param) continue;
            foreach (var texture in D(manifest["textures"]))
                if (S(texture.Value) == S(source["used"])) return texture.Key;
        }
        return null;
    }

    static Texture2D GradientTexture(List<object> colors, string path)
    {
        var tex = new Texture2D(colors.Count / 4, 1, TextureFormat.RGBAHalf, false, true);
        tex.wrapMode = TextureWrapMode.Clamp;
        for (int i = 0; i < tex.width; i++)
            tex.SetPixel(i, 0, new Color((float)N(colors[i * 4], 0), (float)N(colors[i * 4 + 1], 0), (float)N(colors[i * 4 + 2], 0), (float)N(colors[i * 4 + 3], 0)));
        tex.Apply(false, false);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        AssetDatabase.Refresh();
        var existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        if (existing != null)
        {
            tex.name = existing.name;
            EditorUtility.CopySerialized(tex, existing);
            UnityEngine.Object.DestroyImmediate(tex);
            return existing;
        }
        AssetDatabase.CreateAsset(tex, path);
        return tex;
    }

    static void ApplyVectorOverrides(ParticleSystemRenderer pr, Dictionary<string, object> rend, string name)
    {
        if (!rend.ContainsKey("materialVectors") || rend["materialVectors"] == null) return;
        var vectors = D(rend["materialVectors"]);
        if (vectors.Count == 0) return;
        var mats = pr.sharedMaterials;
        string ownTail = "_" + Safe(currentBlueprint) + "_" + Safe(name);
        bool changed = false;
        for (int i = 0; i < mats.Length; i++)
        {
            var m = mats[i];
            if (m == null) continue;
            Material target = null;
            foreach (var kv in vectors)
            {
                // same naming as scalar properties, with the vector tag
                string prop = "_V_" + ScalarPropertyName(kv.Key).Substring(3);
                if (!m.HasProperty(prop))
                {
                    log.Add("CHECK " + name + ": renderer material override '" + kv.Key + "' has no matching property " + prop + " on " + m.name + " (that part of the Unreal material was not converted)");
                    continue;
                }
                var v = L(kv.Value);
                if (v.Count < 4) continue;
                if (target == null) target = (m.name.EndsWith(ownTail) || m.name.EndsWith(ownTail + "_params")) ? m : ScalarCopy(m, name);
                var value = new Color((float)N(v[0], 0), (float)N(v[1], 0), (float)N(v[2], 0), (float)N(v[3], 0));
                // Unity converts a Color property from gamma in a Linear project, so Unreal's linear value is encoded first
                int index = target.shader.FindPropertyIndex(prop);
                if (QualitySettings.activeColorSpace == ColorSpace.Linear && index >= 0 && target.shader.GetPropertyType(index) == UnityEngine.Rendering.ShaderPropertyType.Color)
                    value = value.gamma;
                target.SetVector(prop, value);
                log.Add("APPLIED " + name + ": renderer material vector override " + prop);
            }
            if (target != null)
            {
                EditorUtility.SetDirty(target);
                mats[i] = target;
                changed = true;
            }
        }
        if (changed) pr.sharedMaterials = mats;
    }

    static Material StreamCopy(Material src, string emitter)
    {
        string srcPath = AssetDatabase.GetAssetPath(src);
        string dir = string.IsNullOrEmpty(srcPath) ? specFolder : Path.GetDirectoryName(srcPath).Replace('\\', '/');
        string path = dir + "/" + Safe(src.name) + "_" + Safe(currentBlueprint) + "_" + Safe(emitter) + ".mat";
        var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
        Material inst;
        if (existing != null)
        {
            EditorUtility.CopySerialized(src, existing);
            existing.name = Path.GetFileNameWithoutExtension(path);
            inst = existing;
        }
        else
        {
            inst = new Material(src);
            AssetDatabase.CreateAsset(inst, path);
        }
        inst.SetFloat("_PorterParticleStreams", 1f);
        int scaleProperty = inst.shader.FindPropertyIndex("_PorterWpoScale");
        if (scaleProperty >= 0) inst.SetFloat("_PorterWpoScale", inst.shader.GetPropertyDefaultFloatValue(scaleProperty));
        if (inst.HasProperty("_S_Use_Vertex_Color")) inst.SetFloat("_S_Use_Vertex_Color", 1f);
        // the shader's inspector value for a Dynamic Parameter is a visible one for plain use; on a converted particle a component the
        // particle does not send goes back to the default the Unreal node has (kept in _DP_Dynamic_Parameter_<i>_UE)
        for (int dpi = 0; dpi < 4; dpi++)
        {
            string dpBaseName = "_DP_Dynamic_Parameter_" + dpi;
            string dpUeName = dpBaseName + "_UE";
            if (inst.HasProperty(dpBaseName) && inst.HasProperty(dpUeName)) inst.SetVector(dpBaseName, inst.GetVector(dpUeName));
        }
        EditorUtility.SetDirty(inst);
        return inst;
    }

    // A curve timed for Unreal's short life, moved into the first `frac` of Unity's long one; `after` is its value from then on
    static AnimationCurve Squeeze(AnimationCurve c, float frac, float after)
    {
        int n = c.length;
        var keys = new Keyframe[n + 1];
        for (int i = 0; i < n; i++)
            keys[i] = new Keyframe(c[i].time * frac, c[i].value, c[i].inTangent / frac, c[i].outTangent / frac);
        keys[n - 1].outTangent = (after - keys[n - 1].value) / (1f - keys[n - 1].time);
        float step = keys[n - 1].value - after;
        if (Mathf.Abs(step) > 1e-6f)
        {
            // drop to the held value right after the last real key instead of sliding there over the whole hour
            var end = new Keyframe(keys[n - 1].time * 1.01f, after, 0f, 0f);
            keys[n - 1].outTangent = -step / (end.time - keys[n - 1].time);
            end.inTangent = keys[n - 1].outTangent;
            var more = new Keyframe[n + 2];
            for (int i = 0; i < n; i++) more[i] = keys[i];
            more[n] = end;
            more[n + 1] = new Keyframe(1f, after, 0f, 0f);
            return new AnimationCurve(more);
        }
        keys[n] = new Keyframe(1f, after, 0f, 0f);
        return new AnimationCurve(keys);
    }

    // The share of Unity's lifetime that `seconds` of Unreal motion takes, for particles that never die
    static float HeldFraction(ParticleSystem ps, float seconds)
    {
        if (holdFrac >= 0.999f) return 1f;
        float full = ps.main.startLifetime.constantMax;
        return full > 0f && seconds < full ? seconds / full : holdFrac;
    }

    // Particle age as the shader sees it: 0 to 1 over the real life, then it stays at 1
    static AnimationCurve HeldAge(float frac)
    {
        float s = 1f / frac;
        return new AnimationCurve(new Keyframe(0f, 0f, s, s), new Keyframe(frac, 1f, s, 0f), new Keyframe(1f, 1f, 0f, 0f));
    }

    // Unity can draw nothing from a spawn shape with a side of exactly zero
    static void NoFlatShape(ParticleSystem ps)
    {
        var shape = ps.shape;
        if (!shape.enabled) return;
        Vector3 s = shape.scale;
        if (s.x == 0f) s.x = 0.001f;
        if (s.y == 0f) s.y = 0.001f;
        if (s.z == 0f) s.z = 0.001f;
        shape.scale = s;
    }

    // The stretch after the last real key (particles that never die in Unreal) must stay level; smoothed tangents make it swell
    static void FlatHold(AnimationCurve c)
    {
        int n = c.length;
        if (holdFrac >= 0.999f || n < 2) return;
        var last = c[n - 2]; last.outTangent = 0f; c.MoveKey(n - 2, last);
        var end = c[n - 1]; end.inTangent = 0f; c.MoveKey(n - 1, end);
    }

    static AnimationCurve CurveFrom(List<object> values, string comp)
    {
        var c = new AnimationCurve();
        int n = values.Count;
        for (int i = 0; i < n; i++)
        {
            float t = (n > 1 ? i / (float)(n - 1) : 0f) * holdFrac;
            c.AddKey(t, (float)N(D(values[i])[comp], 1));
        }
        if (n > 0 && holdFrac < 0.999f) c.AddKey(1f, (float)N(D(values[n - 1])[comp], 1));
        for (int i = 0; i < c.length; i++) c.SmoothTangents(i, 0f);
        FlatHold(c);
        return c;
    }

    static AnimationCurve AbsCurveFrom(List<object> values, string comp)
    {
        var c = new AnimationCurve();
        int n = values.Count;
        for (int i = 0; i < n; i++)
        {
            float t = (n > 1 ? i / (float)(n - 1) : 0f) * holdFrac;
            c.AddKey(t, Mathf.Abs((float)N(D(values[i])[comp], 1)));
        }
        if (n > 0 && holdFrac < 0.999f) c.AddKey(1f, Mathf.Abs((float)N(D(values[n - 1])[comp], 1)));
        for (int i = 0; i < c.length; i++) c.SmoothTangents(i, 0f);
        FlatHold(c);
        return c;
    }

    static ParticleSystem.MinMaxCurve AxisSizeCurve(List<object> values, string comp)
    {
        var c = AbsCurveFrom(values, comp);
        float peak = 0f;
        for (int i = 0; i < c.length; i++) peak = Mathf.Max(peak, c[i].value);
        if (peak < 1e-4f) return new ParticleSystem.MinMaxCurve(1f);
        return new ParticleSystem.MinMaxCurve(1f, c);
    }

    static List<int> GradientKeyIndices(List<object> values, int limit)
    {
        int n = values.Count;
        var picked = new List<int>();
        if (n <= limit)
        {
            for (int i = 0; i < n; i++) picked.Add(i);
            return picked;
        }
        var rgba = new float[n][];
        for (int i = 0; i < n; i++)
        {
            var c = D(values[i]);
            rgba[i] = new float[] { (float)N(c["R"], 1), (float)N(c["G"], 1), (float)N(c["B"], 1), (float)N(c.ContainsKey("A") ? c["A"] : null, 1) };
        }
        picked.Add(0);
        picked.Add(n - 1);
        while (picked.Count < limit)
        {
            int worst = -1;
            float worstErr = 1e-5f;
            for (int i = 1; i < n - 1; i++)
            {
                if (picked.Contains(i)) continue;
                int lo = 0, hi = n - 1;
                foreach (int k in picked)
                {
                    if (k < i && k > lo) lo = k;
                    if (k > i && k < hi) hi = k;
                }
                float f = (i - lo) / (float)(hi - lo);
                float err = 0f;
                for (int ch = 0; ch < 4; ch++)
                    err = Mathf.Max(err, Mathf.Abs(rgba[i][ch] - Mathf.Lerp(rgba[lo][ch], rgba[hi][ch], f)));
                if (err > worstErr)
                {
                    worstErr = err;
                    worst = i;
                }
            }
            if (worst < 0) break;
            picked.Add(worst);
        }
        picked.Sort();
        return picked;
    }

    static Gradient BuildGradient(List<object> values, out float maxScale)
    {
        int n = values.Count;
        maxScale = 0f;
        for (int i = 0; i < n; i++)
        {
            var c = D(values[i]);
            maxScale = Mathf.Max(maxScale, (float)N(c["R"], 1), (float)N(c["G"], 1), (float)N(c["B"], 1));
        }
        float norm = maxScale > 1f ? maxScale : 1f;
        bool held = holdFrac < 0.999f && n > 1;
        var picked = GradientKeyIndices(values, held ? 7 : 8);
        int m = Mathf.Max(picked.Count, 2) + (held ? 1 : 0);
        var ck = new GradientColorKey[m];
        var ak = new GradientAlphaKey[m];
        for (int i = 0; i < m; i++)
        {
            int idx = n > 1 ? picked[Mathf.Min(i, picked.Count - 1)] : 0;
            float t = n > 1 ? idx / (float)(n - 1) : (float)i / (m - 1);
            if (held)
            {
                if (i == m - 1) { idx = n - 1; t = 1f; }
                else t *= holdFrac;
            }
            var c = D(values[Mathf.Min(idx, n - 1)]);
            var col = new Color((float)N(c["R"], 1) / norm, (float)N(c["G"], 1) / norm, (float)N(c["B"], 1) / norm);
            ck[i] = new GradientColorKey(col.gamma, t);
            ak[i] = new GradientAlphaKey((float)N(c["A"], 1), t);
        }
        var g = new Gradient();
        g.SetKeys(ck, ak);
        return g;
    }

    static void ScalarRange(object dist, double def, out float mn, out float mx)
    {
        var d = dist as Dictionary<string, object>;
        mn = mx = (float)def;
        if (d == null) return;
        if (d.ContainsKey("min")) { mn = (float)N(d["min"], def); mx = (float)N(d["max"], def); }
        else if (d.ContainsKey("values"))
        {
            var v = L(d["values"]);
            if (v.Count > 0) { mn = (float)N(v[0], def); mx = (float)N(v[v.Count - 1], def); }
        }
    }

    static bool SafeVecMid(object dist, out Vector3 mid, out bool ranged)
    {
        mid = Vector3.zero;
        ranged = false;
        if (!(dist is Dictionary<string, object>)) return false;
        try
        {
            Vector3 a, b;
            VecRange(dist, out a, out b);
            mid = (a + b) * 0.5f;
            ranged = (a - b).sqrMagnitude > 1e-6f;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static void VecRange(object dist, out Vector3 mn, out Vector3 mx)
    {
        var d = D(dist);
        mn = mx = Vector3.zero;
        if (d.ContainsKey("min")) { mn = V3(d["min"]); mx = V3(d["max"]); }
        else if (d.ContainsKey("values"))
        {
            var v = L(d["values"]);
            mn = V3(v[0]);
            mx = V3(v[v.Count - 1]);
        }
    }

    static void ColorRange(object dist, out Color mn, out Color mx)
    {
        var d = D(dist);
        if (!d.ContainsKey("values") && d.ContainsKey("min"))
        {
            mn = Col(d["min"]);
            mx = Col(d.ContainsKey("max") ? d["max"] : d["min"]);
            return;
        }
        var v = L(d["values"]);
        mn = Col(v[0]);
        mx = Col(v[v.Count - 1]);
    }

    static Color Col(object o)
    {
        var d = D(o);
        return new Color((float)N(d["R"], 1), (float)N(d["G"], 1), (float)N(d["B"], 1), (float)N(d["A"], 1));
    }

    static Vector3 V3(object o)
    {
        var l = o as List<object>;
        if (l != null) return new Vector3((float)N(l[0], 0), (float)N(l[1], 0), l.Count > 2 ? (float)N(l[2], 0) : 0f);
        var d = D(o);
        return new Vector3((float)N(d.ContainsKey("X") ? d["X"] : null, 0), (float)N(d.ContainsKey("Y") ? d["Y"] : null, 0), (float)N(d.ContainsKey("Z") ? d["Z"] : null, 0));
    }

    static T FindAsset<T>(string name) where T : UnityEngine.Object
    {
        if (string.IsNullOrEmpty(name)) return null;
        string[] guids = AssetDatabase.FindAssets(name + " t:" + typeof(T).Name);
        T fallback = null;
        for (int i = 0; i < guids.Length; i++)
        {
            string path = AssetDatabase.GUIDToAssetPath(guids[i]);
            bool sameFile = Path.GetFileNameWithoutExtension(path) == name;
            var all = AssetDatabase.LoadAllAssetsAtPath(path);
            for (int j = 0; j < all.Length; j++)
            {
                var t = all[j] as T;
                if (t == null) continue;
                if (t.name == name) return t;
                if (sameFile && fallback == null) fallback = t;
            }
        }
        return fallback;
    }

    static Material FindMaterial(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        return PorterBlueprintSetup.MaterialByName(name, specFolder) ?? FindAsset<Material>(name);
    }

    static Dictionary<string, object> D(object o)
    {
        return o as Dictionary<string, object>;
    }

    static List<object> L(object o)
    {
        return o as List<object>;
    }

    static string S(object o)
    {
        return o == null ? "" : o.ToString();
    }

    static double N(object o, double def)
    {
        if (o is double) return (double)o;
        return def;
    }

    static bool B(object o, bool def)
    {
        if (o is bool) return (bool)o;
        return def;
    }
}

static class PorterMiniJson
{
    public static object Parse(string s)
    {
        int i = 0;
        return Val(s, ref i);
    }

    static void Ws(string s, ref int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
    }

    static object Val(string s, ref int i)
    {
        Ws(s, ref i);
        char c = s[i];
        if (c == '{')
        {
            var d = new Dictionary<string, object>();
            i++;
            Ws(s, ref i);
            if (s[i] == '}') { i++; return d; }
            while (true)
            {
                Ws(s, ref i);
                string k = Str(s, ref i);
                Ws(s, ref i);
                i++;
                d[k] = Val(s, ref i);
                Ws(s, ref i);
                if (s[i] == ',') { i++; continue; }
                i++;
                break;
            }
            return d;
        }
        if (c == '[')
        {
            var l = new List<object>();
            i++;
            Ws(s, ref i);
            if (s[i] == ']') { i++; return l; }
            while (true)
            {
                l.Add(Val(s, ref i));
                Ws(s, ref i);
                if (s[i] == ',') { i++; continue; }
                i++;
                break;
            }
            return l;
        }
        if (c == '"') return Str(s, ref i);
        if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
        if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
        if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
        int start = i;
        while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
        return double.Parse(s.Substring(start, i - start), CultureInfo.InvariantCulture);
    }

    static string Str(string s, ref int i)
    {
        var sb = new StringBuilder();
        i++;
        while (s[i] != '"')
        {
            if (s[i] == '\\')
            {
                i++;
                char e = s[i];
                if (e == 'n') sb.Append('\n');
                else if (e == 't') sb.Append('\t');
                else if (e == 'r') sb.Append('\r');
                else if (e == 'u') { sb.Append((char)Convert.ToInt32(s.Substring(i + 1, 4), 16)); i += 4; }
                else sb.Append(e);
            }
            else sb.Append(s[i]);
            i++;
        }
        i++;
        return sb.ToString();
    }
}
#endif
