#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

public class PorterShaderGUI : ShaderGUI
{
    const string IconBase64 = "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";

    static readonly Color BannerFill = new Color32(0x26, 0x26, 0x26, 0xFF);
    static readonly Color CardFill = new Color32(0x30, 0x30, 0x30, 0xFF);
    static readonly Color PillFill = new Color32(0x4A, 0x4A, 0x4A, 0xFF);
    static readonly Color Accent = new Color32(0x4A, 0x4A, 0x4A, 0xFF);
    static readonly Color Muted = new Color(0.75f, 0.75f, 0.75f);
    static readonly Color Soft = Color.white;

    static Texture2D icon, bannerTex, cardTex, pillTex, tagTex;
    static GUIStyle bannerStyle, cardStyle, pillStyle, tagStyle, titleStyle, subStyle, headStyle;
    static readonly Dictionary<string, bool> openState = new Dictionary<string, bool>();

    string search = "";

    class Section
    {
        public string name;
        public List<MaterialProperty> props = new List<MaterialProperty>();
    }

    public override void OnGUI(MaterialEditor editor, MaterialProperty[] properties)
    {
        Material material = editor.target as Material;
        if (material == null)
            return;

        Prepare();
        List<Section> sections = BuildSections(material.shader, properties);

        int total = 0;
        foreach (Section s in sections)
            total += s.props.Count;

        DrawBanner(material.shader.name, total);
        GUILayout.Space(6);
        search = EditorGUILayout.TextField(search ?? "", EditorStyles.toolbarSearchField);
        GUILayout.Space(8);

        string query = (search ?? "").Trim();
        bool searching = query.Length > 0;
        bool first = true;

        foreach (Section s in sections)
        {
            List<MaterialProperty> shown = new List<MaterialProperty>();
            foreach (MaterialProperty p in s.props)
                if (!searching || Matches(p, query))
                    shown.Add(p);

            if (shown.Count == 0)
            {
                first = false;
                continue;
            }

            bool isOpen = searching || IsOpen(s.name, first);
            EditorGUILayout.BeginVertical(cardStyle);
            if (DrawHeader(editor, s.name, shown.Count, isOpen) && !searching)
            {
                isOpen = !isOpen;
                openState[s.name] = isOpen;
            }
            if (isOpen)
            {
                GUILayout.Space(4);
                foreach (MaterialProperty p in shown)
                    DrawProperty(editor, material.shader, p);
                GUILayout.Space(4);
            }
            EditorGUILayout.EndVertical();
            first = false;
        }

        if (!searching)
        {
            bool isOpen = IsOpen("Advanced", false);
            EditorGUILayout.BeginVertical(cardStyle);
            if (DrawHeader(editor, "Advanced", 3, isOpen))
            {
                isOpen = !isOpen;
                openState["Advanced"] = isOpen;
            }
            if (isOpen)
            {
                GUILayout.Space(4);
                editor.RenderQueueField();
                editor.EnableInstancingField();
                editor.DoubleSidedGIField();
                GUILayout.Space(4);
            }
            EditorGUILayout.EndVertical();
        }
    }

    static List<Section> BuildSections(Shader shader, MaterialProperty[] properties)
    {
        List<Section> list = new List<Section>();
        Dictionary<string, Section> byName = new Dictionary<string, Section>();
        Section current = null;

        foreach (MaterialProperty p in properties)
        {
            int index = shader.FindPropertyIndex(p.name);
            if (index >= 0)
            {
                foreach (string a in shader.GetPropertyAttributes(index))
                {
                    if (a.StartsWith("Header(", StringComparison.Ordinal) && a.EndsWith(")", StringComparison.Ordinal))
                    {
                        string title = a.Substring(7, a.Length - 8).Trim();
                        if (!byName.TryGetValue(title, out current))
                        {
                            current = new Section { name = title };
                            byName[title] = current;
                            list.Add(current);
                        }
                    }
                }
            }

            if ((p.flags & MaterialProperty.PropFlags.HideInInspector) != 0)
                continue;

            if (current == null)
            {
                current = new Section { name = "General" };
                byName["General"] = current;
                list.Add(current);
            }
            current.props.Add(p);
        }
        return list;
    }

    static void DrawProperty(MaterialEditor editor, Shader shader, MaterialProperty p)
    {
        GUIContent label = new GUIContent(p.displayName, Tooltip(p.name));
        if (p.type == MaterialProperty.PropType.Texture)
        {
            editor.TexturePropertySingleLine(label, p);
            editor.TextureCompatibilityWarning(p);
            return;
        }
        if (!HasHeader(shader, p.name))
        {
            editor.ShaderProperty(p, label);
            return;
        }

        // The card already shows the section title, so clip off the [Header] that Unity draws above the property.
        float full = editor.GetPropertyHeight(p, label.text);
        float skip = Mathf.Max(0f, full - MaterialEditor.GetDefaultPropertyHeight(p));
        Rect r = EditorGUILayout.GetControlRect(true, full - skip);
        // Unity draws the title 8px lower than the space it reserves, so also push its text out of view while drawing.
        GUIStyle headerText = EditorStyles.boldLabel;
        Vector2 offset = headerText.contentOffset;
        headerText.contentOffset = new Vector2(0f, -1000f);
        GUI.BeginGroup(r);
        try
        {
            editor.ShaderProperty(new Rect(0f, -skip, r.width, full), p, label);
        }
        finally
        {
            GUI.EndGroup();
            headerText.contentOffset = offset;
        }
    }

    static bool HasHeader(Shader shader, string name)
    {
        int index = shader.FindPropertyIndex(name);
        if (index < 0)
            return false;
        foreach (string a in shader.GetPropertyAttributes(index))
            if (a.StartsWith("Header(", StringComparison.Ordinal))
                return true;
        return false;
    }

    static string UnrealName(string name)
    {
        if (name.Length > 3 && name[0] == '_' && name[2] == '_' && (name[1] == 'S' || name[1] == 'V' || name[1] == 'C'))
            return name.Substring(3);
        return "";
    }

    static string Tooltip(string name)
    {
        string ue = UnrealName(name);
        return ue.Length > 0 ? "Unreal parameter: " + ue : "";
    }

    static bool Matches(MaterialProperty p, string query)
    {
        return p.displayName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
            || p.name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    static bool IsOpen(string name, bool defaultOpen)
    {
        bool v;
        return openState.TryGetValue(name, out v) ? v : defaultOpen;
    }

    static Texture2D Rounded(Color fill, int size, int radius)
    {
        Texture2D t = new Texture2D(size, size, TextureFormat.RGBA32, false);
        t.hideFlags = HideFlags.HideAndDontSave;
        t.filterMode = FilterMode.Bilinear;
        t.wrapMode = TextureWrapMode.Clamp;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float px = x + 0.5f;
                float py = y + 0.5f;
                float cx = Mathf.Clamp(px, radius, size - radius);
                float cy = Mathf.Clamp(py, radius, size - radius);
                float d = Mathf.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
                float a = Mathf.Clamp01(radius - d + 0.5f);
                t.SetPixel(x, y, new Color(fill.r, fill.g, fill.b, fill.a * a));
            }
        }
        t.Apply();
        return t;
    }

    static GUIStyle Box(Texture2D tex, int radius, RectOffset padding, RectOffset margin)
    {
        GUIStyle s = new GUIStyle();
        s.normal.background = tex;
        s.border = new RectOffset(radius, radius, radius, radius);
        s.padding = padding;
        s.margin = margin;
        return s;
    }

    static void Prepare()
    {
        if (bannerTex == null || cardTex == null || pillTex == null || tagTex == null)
        {
            bannerTex = Rounded(BannerFill, 32, 10);
            cardTex = Rounded(CardFill, 32, 10);
            pillTex = Rounded(PillFill, 32, 8);
            tagTex = Rounded(Accent, 32, 8);
            bannerStyle = cardStyle = pillStyle = tagStyle = null;
        }
        if (bannerStyle == null)
            bannerStyle = Box(bannerTex, 10, new RectOffset(0, 0, 0, 0), new RectOffset(0, 0, 0, 0));
        if (cardStyle == null)
            cardStyle = Box(cardTex, 10, new RectOffset(10, 10, 2, 6), new RectOffset(0, 0, 0, 6));
        if (pillStyle == null)
        {
            pillStyle = Box(pillTex, 8, new RectOffset(0, 0, 0, 0), new RectOffset(0, 0, 0, 0));
            pillStyle.alignment = TextAnchor.MiddleCenter;
            pillStyle.fontSize = 10;
            pillStyle.normal.textColor = Color.white;
        }
        if (tagStyle == null)
        {
            tagStyle = Box(tagTex, 8, new RectOffset(0, 0, 0, 0), new RectOffset(0, 0, 0, 0));
            tagStyle.alignment = TextAnchor.MiddleCenter;
            tagStyle.fontSize = 9;
            tagStyle.normal.textColor = Color.white;
        }
        if (titleStyle == null)
        {
            titleStyle = new GUIStyle(EditorStyles.boldLabel);
            titleStyle.fontSize = 14;
            titleStyle.normal.textColor = Color.white;
            titleStyle.clipping = TextClipping.Clip;
        }
        if (subStyle == null)
        {
            subStyle = new GUIStyle(EditorStyles.label);
            subStyle.fontSize = 9;
            subStyle.normal.textColor = Muted;
            subStyle.clipping = TextClipping.Clip;
        }
        if (headStyle == null)
        {
            headStyle = new GUIStyle(EditorStyles.boldLabel);
            headStyle.normal.textColor = Soft;
            headStyle.alignment = TextAnchor.MiddleLeft;
        }
        if (icon == null)
        {
            icon = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            icon.hideFlags = HideFlags.HideAndDontSave;
            icon.filterMode = FilterMode.Bilinear;
            icon.LoadImage(Convert.FromBase64String(IconBase64));
        }
    }

    static void DrawBanner(string shaderName, int count)
    {
        Rect r = GUILayoutUtility.GetRect(0, 64, GUILayout.ExpandWidth(true));
        GUI.Box(r, GUIContent.none, bannerStyle);
        GUI.DrawTexture(new Rect(r.x + 14, r.y + 12, 40, 40), icon, ScaleMode.ScaleToFit, true);

        string title = shaderName.StartsWith("UEPort/", StringComparison.Ordinal) ? shaderName.Substring(7) : shaderName;
        GUI.Label(new Rect(r.x + 64, r.y + 12, r.width - 150, 22), title, titleStyle);
        GUI.Label(new Rect(r.x + 64, r.y + 35, r.width - 150, 16), "Unreal Engine material  \u2022  " + count + " parameters", subStyle);
        GUI.Box(new Rect(r.xMax - 74, r.y + 12, 60, 18), "UE PORT", tagStyle);
    }

    static bool DrawHeader(MaterialEditor editor, string title, int count, bool isOpen)
    {
        Rect r = GUILayoutUtility.GetRect(0, 28, GUILayout.ExpandWidth(true));
        EditorGUIUtility.AddCursorRect(r, MouseCursor.Link);
        if (Event.current.type == EventType.Repaint)
            EditorStyles.foldout.Draw(new Rect(r.x, r.y + 6, 16, 16), GUIContent.none, false, false, isOpen, false);
        GUI.Label(new Rect(r.x + 18, r.y, r.width - 70, r.height), title, headStyle);
        GUI.Box(new Rect(r.xMax - 30, r.y + 5, 28, 18), count.ToString(), pillStyle);

        Event e = Event.current;
        if (e.type == EventType.MouseDown && e.button == 0 && r.Contains(e.mousePosition))
        {
            e.Use();
            editor.Repaint();
            return true;
        }
        return false;
    }
}

// Attaches the inspector above to every converted "UEPort/..." shader: those already in the project and any imported later.
// Shaders still pointing at the older hand-imported UEPortShaderGUI are moved over to this one.
class PorterColorDrawer : MaterialPropertyDrawer
{
    public override void OnGUI(Rect position, MaterialProperty prop, GUIContent label, MaterialEditor editor)
    {
        Vector4 v = prop.vectorValue;
        bool mixed = EditorGUI.showMixedValue;
        EditorGUI.showMixedValue = prop.hasMixedValue;
        EditorGUI.BeginChangeCheck();
        Color c = EditorGUI.ColorField(position, label, new Color(v.x, v.y, v.z, v.w), true, true, true);
        if (EditorGUI.EndChangeCheck())
            prop.vectorValue = new Vector4(c.r, c.g, c.b, c.a);
        EditorGUI.showMixedValue = mixed;
    }
}

class PorterShaderGUIApplier : AssetPostprocessor
{
    const string EditorLine = "    CustomEditor \"PorterShaderGUI\"";
    const string OldName = "CustomEditor \"UEPort.UEPortShaderGUI\"";

    [InitializeOnLoadMethod]
    static void ApplyToExisting()
    {
        EditorApplication.delayCall += () =>
        {
            List<string> paths = new List<string>();
            foreach (string guid in AssetDatabase.FindAssets("t:Shader", new[] { "Assets" }))
                paths.Add(AssetDatabase.GUIDToAssetPath(guid));
            Apply(paths);
        };
    }

    static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
    {
        List<string> paths = new List<string>(imported);
        EditorApplication.delayCall += () => Apply(paths);
    }

    static void Apply(List<string> paths)
    {
        foreach (string path in paths)
        {
            if (!path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                continue;
            try
            {
                string text = File.ReadAllText(path);
                if (!Regex.IsMatch(text, "^\\s*Shader\\s+\"UEPort/", RegexOptions.Multiline))
                    continue;
                if (text.Contains(OldName))
                    text = text.Replace(OldName, EditorLine.Trim());
                else
                {
                    int end = text.LastIndexOf('}');
                    if (end < 0 || Regex.IsMatch(text, "\\bCustomEditor\\b"))
                        continue;
                    string newline = text.Contains("\r\n") ? "\r\n" : "\n";
                    text = text.Insert(end, EditorLine + newline);
                }
                File.WriteAllText(path, text);
                AssetDatabase.ImportAsset(path);
            }
            catch (Exception e)
            {
                Debug.LogWarning("UEPort: could not add the inspector to " + path + ": " + e.Message);
            }
        }
    }
}
#endif
