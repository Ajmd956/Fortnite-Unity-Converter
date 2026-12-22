using System.Text;
using System.Text.Json;

// Reader for the editor mesh description UEFN keeps inside an uncooked static mesh (the unpacked
// "StaticMeshDescriptionBulkData" block). The layout was decoded from real UEFN files:
//   int32 tableCount, then per table: name, int32 channelCount, then per channel:
//     int32 elementCount, bit mask words ((count + 31) / 32 int32s), int32 x2, int32 attributeCount, then per attribute:
//       name, int32 type, int32 x2, int32 arrayCount, per array: int32, int32 elementSize, int32 count, elementSize * count bytes
//       (string attributes hold a count and that many strings instead), then a default value and an int32 of flags
// Tables used: Vertices (Position), VertexInstances (VertexIndex, TextureCoordinate, Normal, Color), Triangles
// (VertexInstanceIndex, PolygonGroupIndex) and PolygonGroups (ImportedMaterialSlotName).
// This file depends on nothing from the app, so it can be tested on its own.
sealed class UefnMeshData
{
    public float[] Positions = Array.Empty<float>(); // x, y, z per corner, Unreal units (cm)
    public float[] Normals = Array.Empty<float>();   // x, y, z per corner
    public float[] Uvs = Array.Empty<float>();       // u, v per corner (first UV channel; zeros when there is none)
    public List<float[]> MoreUvs = new();             // the further UV channels, in order
    public float[] Colors = Array.Empty<float>();    // r, g, b, a per corner as a cooked mesh holds them; empty when all white
    public uint[] Indices = Array.Empty<uint>();     // three corners per triangle
    public int[] TriangleGroup = Array.Empty<int>(); // material slot of each triangle
    public string[] Slots = Array.Empty<string>();   // material slot names
    public string? ReadByName;                        // set when the full layout could not be read and only the needed attributes were: says where it stopped
    public int CornerCount => Positions.Length / 3;
    public int TriangleCount => Indices.Length / 3;
}

static class UefnMesh
{
    sealed class Attr
    {
        public int Type;
        public int ElementSize;
        public List<byte[]> Arrays = new();
        public List<string[]> Strings = new();
    }

    sealed class Cursor
    {
        readonly byte[] _d;
        public int Pos;
        public Cursor(byte[] d) { _d = d; }
        public int Length => _d.Length;
        public int I32()
        {
            if (Pos < 0 || Pos + 4 > _d.Length) throw new InvalidDataException("mesh data is truncated");
            var v = BitConverter.ToInt32(_d, Pos);
            Pos += 4;
            return v;
        }
        public byte[] Raw(long n)
        {
            if (n < 0 || Pos + n > _d.Length) throw new InvalidDataException("mesh data is truncated");
            var b = new byte[n];
            Buffer.BlockCopy(_d, Pos, b, 0, (int)n);
            Pos += (int)n;
            return b;
        }
        public string Str()
        {
            var n = I32();
            if (n == 0) return "";
            if (n > 0) { var b = Raw(n); return Encoding.Latin1.GetString(b, 0, Math.Max(0, n - 1)); }
            if (n == int.MinValue) throw new InvalidDataException("bad string length");
            var chars = -n;
            var u = Raw(2L * chars);
            return Encoding.Unicode.GetString(u, 0, Math.Max(0, 2 * (chars - 1)));
        }
    }

    static readonly int[] TypeSize = { 16, 12, 8, 4, 4, 1 };

    static Dictionary<string, List<Dictionary<string, Attr>>> ParseTables(byte[] data)
    {
        var r = new Cursor(data);
        var at = "the header";
        try
        {
        var tables = new Dictionary<string, List<Dictionary<string, Attr>>>();
        var count = r.I32();
        if (count < 1 || count > 64) throw new InvalidDataException("not a mesh description");
        for (var t = 0; t < count; t++)
        {
            var name = r.Str();
            at = "table " + name;
            var channels = r.I32();
            if (channels < 0 || channels > 64) throw new InvalidDataException("bad channel count");
            var list = new List<Dictionary<string, Attr>>();
            for (var c = 0; c < channels; c++)
            {
                var n = r.I32();
                if (n < 0) throw new InvalidDataException("bad element count");
                r.Raw(4L * ((n + 31L) / 32L));
                r.I32(); r.I32();
                var attrCount = r.I32();
                if (attrCount < 0 || attrCount > 256) throw new InvalidDataException("bad attribute count");
                var attrs = new Dictionary<string, Attr>();
                for (var a = 0; a < attrCount; a++)
                {
                    var an = r.Str().Trim();
                    at = "table " + name + ", attribute " + an;
                    var a1 = new Attr { Type = r.I32() };
                    r.I32(); r.I32();
                    var arrays = r.I32();
                    if (arrays < 0 || arrays > 64) throw new InvalidDataException("bad array count");
                    for (var k = 0; k < arrays; k++)
                    {
                        r.I32();
                        if (a1.Type == 6)
                        {
                            // element count of the attribute, then the number of strings stored, which can be smaller
                            var num = r.I32();
                            var sc = r.I32();
                            if (sc < 0 || sc > num || num > 1_000_000) throw new InvalidDataException("bad string count");
                            var items = new string[sc];
                            for (var s = 0; s < sc; s++) items[s] = r.Str();
                            a1.Strings.Add(items);
                        }
                        else
                        {
                            a1.ElementSize = r.I32();
                            var cnt = r.I32();
                            if (a1.ElementSize < 0 || cnt < 0) throw new InvalidDataException("bad array size");
                            a1.Arrays.Add(r.Raw((long)a1.ElementSize * cnt));
                        }
                    }
                    if (a1.Type == 6) r.Str();
                    else
                    {
                        if (a1.Type < 0 || a1.Type >= TypeSize.Length) throw new InvalidDataException("unknown attribute type " + a1.Type);
                        r.Raw(a1.Type == 5 ? 4 : TypeSize[a1.Type]);
                    }
                    r.I32();
                    attrs[an] = a1;
                }
                list.Add(attrs);
            }
            tables[name] = list;
        }
        // some meshes carry extra bytes after the last table; the tables themselves are complete
        return tables;
        }
        catch (InvalidDataException e)
        {
            throw new InvalidDataException(e.Message + " in " + at + " at byte " + r.Pos + " of " + r.Length);
        }
    }

    // Finds one attribute by its stored name and reads only its value arrays, so an attribute the mesh does not need
    // (one laid out in a way this reader does not know) cannot stop the geometry from loading. Null when not found.
    static Attr? Find(byte[] data, string name, int type, int elementSize, int count = -1)
    {
        var key = Encoding.Latin1.GetBytes(name);
        for (var from = 4; from + key.Length < data.Length;)
        {
            var at = data.AsSpan(from).IndexOf(key);
            if (at < 0) break;
            at += from;
            from = at + 1;
            try
            {
                var r = new Cursor(data) { Pos = at - 4 };
                var stored = r.Str();
                if (stored.Trim() != name || r.I32() != type) continue;
                r.I32(); r.I32();
                var arrays = r.I32();
                if (arrays < 1 || arrays > 64) continue;
                var attr = new Attr { Type = type, ElementSize = elementSize };
                for (var k = 0; k < arrays; k++)
                {
                    r.I32();
                    if (type == 6)
                    {
                        var num = r.I32();
                        var sc = r.I32();
                        if (sc < 0 || sc > num || num > 1_000_000) throw new InvalidDataException("bad string count");
                        var items = new string[sc];
                        for (var s = 0; s < sc; s++) items[s] = r.Str();
                        attr.Strings.Add(items);
                    }
                    else
                    {
                        var size = r.I32();
                        var n = r.I32();
                        if (size != elementSize || n < 0) throw new InvalidDataException("bad array size");
                        attr.Arrays.Add(r.Raw((long)size * n));
                    }
                }
                if (count >= 0 && (attr.Arrays.Count == 0 || attr.Arrays[0].Length != (long)count * elementSize)) continue;
                return attr;
            }
            catch (InvalidDataException) { /* the same bytes inside other data, keep looking */ }
        }
        return null;
    }

    static Dictionary<string, List<Dictionary<string, Attr>>> FindTables(byte[] data)
    {
        var tables = new Dictionary<string, List<Dictionary<string, Attr>>>();
        void Put(string table, string name, Attr? attr)
        {
            if (attr is null) return;
            if (!tables.TryGetValue(table, out var channels)) tables[table] = channels = new() { new Dictionary<string, Attr>() };
            channels[0][name] = attr;
        }
        // tables are stored in the order Vertices, VertexInstances, ..., Triangles, so the first match of a name is the right table's
        var normal = Find(data, "Normal", 1, 12);
        var corners = normal is { Arrays.Count: > 0 } ? normal.Arrays[0].Length / 12 : -1;
        Put("Vertices", "Position", Find(data, "Position", 1, 12));
        Put("VertexInstances", "Normal", normal);
        Put("VertexInstances", "VertexIndex", Find(data, "VertexIndex", 4, 4, corners));
        Put("VertexInstances", "TextureCoordinate", Find(data, "TextureCoordinate", 2, 8, corners));
        Put("VertexInstances", "Color", Find(data, "Color", 0, 16, corners));
        Put("Triangles", "VertexInstanceIndex", Find(data, "VertexInstanceIndex", 4, 4));
        Put("Triangles", "PolygonGroupIndex", Find(data, "PolygonGroupIndex", 4, 4));
        Put("PolygonGroups", "ImportedMaterialSlotName", Find(data, "ImportedMaterialSlotName", 6, 0));
        return tables;
    }

    static float[] Floats(byte[] b)
    {
        var f = new float[b.Length / 4];
        Buffer.BlockCopy(b, 0, f, 0, f.Length * 4);
        return f;
    }

    static int[] Ints(byte[] b)
    {
        var f = new int[b.Length / 4];
        Buffer.BlockCopy(b, 0, f, 0, f.Length * 4);
        return f;
    }

    static Attr Need(Dictionary<string, List<Dictionary<string, Attr>>> tables, string table, string name)
    {
        if (tables.TryGetValue(table, out var channels) && channels.Count > 0 && channels[0].TryGetValue(name, out var a) && (a.Arrays.Count > 0 || a.Strings.Count > 0)) return a;
        throw new InvalidDataException("mesh data has no " + table + "." + name);
    }

    /// <summary>Reads one unpacked data block. Throws when the block is not a mesh description.</summary>
    public static UefnMeshData Parse(byte[] data)
    {
        Dictionary<string, List<Dictionary<string, Attr>>> tables;
        string? stopped = null;
        try { tables = ParseTables(data); }
        catch (InvalidDataException e) { stopped = e.Message; tables = FindTables(data); }
        if (stopped is not null && !(tables.ContainsKey("Vertices") && tables.ContainsKey("VertexInstances") && tables.ContainsKey("Triangles")))
            throw new InvalidDataException(stopped);
        var pos = Floats(Need(tables, "Vertices", "Position").Arrays[0]);
        var vertexOfCorner = Ints(Need(tables, "VertexInstances", "VertexIndex").Arrays[0]);
        var normals = Floats(Need(tables, "VertexInstances", "Normal").Arrays[0]);
        var triCorners = Ints(Need(tables, "Triangles", "VertexInstanceIndex").Arrays[0]);
        var triGroup = Ints(Need(tables, "Triangles", "PolygonGroupIndex").Arrays[0]);
        var uvAttr = tables["VertexInstances"][0].TryGetValue("TextureCoordinate", out var u) && u.Arrays.Count > 0 ? Floats(u.Arrays[0]) : Array.Empty<float>();
        var slots = tables.TryGetValue("PolygonGroups", out var pg) && pg.Count > 0 && pg[0].TryGetValue("ImportedMaterialSlotName", out var sn) && sn.Strings.Count > 0 ? sn.Strings[0] : Array.Empty<string>();

        var corners = vertexOfCorner.Length;
        var vertexCount = pos.Length / 3;
        if (corners == 0 || triCorners.Length < 3 || triCorners.Length % 3 != 0) throw new InvalidDataException("mesh has no triangles");
        if (normals.Length < corners * 3) throw new InvalidDataException("mesh normals are shorter than its corners");
        var m = new UefnMeshData
        {
            Positions = new float[corners * 3],
            Normals = new float[corners * 3],
            Uvs = new float[corners * 2],
            Indices = new uint[triCorners.Length],
            TriangleGroup = new int[triCorners.Length / 3],
            Slots = slots,
            ReadByName = stopped,
        };
        for (var i = 0; i < corners; i++)
        {
            var v = vertexOfCorner[i];
            if (v < 0 || v >= vertexCount) throw new InvalidDataException("a corner points at a missing vertex");
            m.Positions[i * 3] = pos[v * 3]; m.Positions[i * 3 + 1] = pos[v * 3 + 1]; m.Positions[i * 3 + 2] = pos[v * 3 + 2];
            m.Normals[i * 3] = normals[i * 3]; m.Normals[i * 3 + 1] = normals[i * 3 + 1]; m.Normals[i * 3 + 2] = normals[i * 3 + 2];
            if (uvAttr.Length >= (i + 1) * 2) { m.Uvs[i * 2] = uvAttr[i * 2]; m.Uvs[i * 2 + 1] = uvAttr[i * 2 + 1]; }
        }
        // further UV channels, without the empty ones at the end
        if (u is not null)
        {
            for (var channel = 1; channel < u.Arrays.Count; channel++)
            {
                var values = Floats(u.Arrays[channel]);
                if (values.Length != corners * 2) break;
                m.MoreUvs.Add(values);
            }
            while (m.MoreUvs.Count > 0 && m.MoreUvs[^1].All(v => v == 0)) m.MoreUvs.RemoveAt(m.MoreUvs.Count - 1);
        }
        // the editor keeps linear colors; a cooked mesh holds them sRGB-encoded (alpha stays linear)
        if (tables["VertexInstances"][0].TryGetValue("Color", out var color) && color.Arrays.Count > 0)
        {
            var values = Floats(color.Arrays[0]);
            if (values.Length == corners * 4 && values.Any(v => v != 1))
            {
                for (var i = 0; i < values.Length; i++)
                {
                    var v = Math.Clamp(values[i], 0f, 1f);
                    if (i % 4 != 3) v = v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1f / 2.4f) - 0.055f;
                    values[i] = v;
                }
                m.Colors = values;
            }
        }
        for (var i = 0; i < triCorners.Length; i++)
        {
            if (triCorners[i] < 0 || triCorners[i] >= corners) throw new InvalidDataException("a triangle points at a missing corner");
            m.Indices[i] = (uint)triCorners[i];
        }
        for (var t = 0; t < m.TriangleGroup.Length; t++) m.TriangleGroup[t] = t < triGroup.Length ? triGroup[t] : 0;
        return m;
    }

    /// <summary>The same small file the Files tab icons use: counts, then position and normal per corner, then the indices.</summary>
    public static void WriteThumb(string file, UefnMeshData m)
    {
        using var stream = File.Create(file);
        using var w = new BinaryWriter(stream);
        w.Write(m.CornerCount);
        w.Write(m.Indices.Length);
        for (var i = 0; i < m.CornerCount; i++)
        {
            w.Write(m.Positions[i * 3]); w.Write(m.Positions[i * 3 + 1]); w.Write(m.Positions[i * 3 + 2]);
            w.Write(m.Normals[i * 3]); w.Write(m.Normals[i * 3 + 1]); w.Write(m.Normals[i * 3 + 2]);
        }
        foreach (var index in m.Indices) w.Write(index);
    }

    /// <summary>A binary glTF in metres and Y-up, built the way the game-file models are (x, z, y of the Unreal position).</summary>
    public static byte[] BuildGlb(UefnMeshData m)
    {
        var nv = m.CornerCount;
        var bin = new MemoryStream();
        var bw = new BinaryWriter(bin);
        var min = new[] { float.MaxValue, float.MaxValue, float.MaxValue };
        var max = new[] { float.MinValue, float.MinValue, float.MinValue };
        for (var i = 0; i < nv; i++)
        {
            var c = new[] { m.Positions[i * 3] * 0.01f, m.Positions[i * 3 + 2] * 0.01f, m.Positions[i * 3 + 1] * 0.01f };
            for (var k = 0; k < 3; k++)
            {
                bw.Write(c[k]);
                if (c[k] < min[k]) min[k] = c[k];
                if (c[k] > max[k]) max[k] = c[k];
            }
        }
        var normalsStart = (int)bin.Position;
        for (var i = 0; i < nv; i++)
        {
            float x = m.Normals[i * 3], y = m.Normals[i * 3 + 2], z = m.Normals[i * 3 + 1];
            var len = MathF.Sqrt(x * x + y * y + z * z);
            if (len < 1e-8f) { x = 0; y = 1; z = 0; len = 1; }
            bw.Write(x / len); bw.Write(y / len); bw.Write(z / len);
        }
        var uvStart = (int)bin.Position;
        for (var i = 0; i < nv; i++) { bw.Write(m.Uvs[i * 2]); bw.Write(m.Uvs[i * 2 + 1]); }
        // further UV channels and vertex colors follow, each in its own view
        var extras = new List<(string Name, string Type, int Start, int Length)>();
        void Extra(string name, string type, float[] values)
        {
            var start = (int)bin.Position;
            foreach (var v in values) bw.Write(v);
            extras.Add((name, type, start, values.Length * 4));
        }
        for (var i = 0; i < m.MoreUvs.Count; i++) Extra("TEXCOORD_" + (i + 1), "VEC2", m.MoreUvs[i]);
        if (m.Colors.Length > 0) Extra("COLOR_0", "VEC4", m.Colors);
        var indexStart = (int)bin.Position;

        // one primitive per material slot, triangles in file order within each
        var groups = m.TriangleGroup.Distinct().OrderBy(g => g).ToList();
        var prims = new List<(int Group, int Start, int Count)>();
        foreach (var g in groups)
        {
            var start = (int)bin.Position;
            var count = 0;
            for (var t = 0; t < m.TriangleGroup.Length; t++)
            {
                if (m.TriangleGroup[t] != g) continue;
                bw.Write(m.Indices[t * 3]); bw.Write(m.Indices[t * 3 + 1]); bw.Write(m.Indices[t * 3 + 2]);
                count += 3;
            }
            if (count > 0) prims.Add((g, start, count));
        }
        if (prims.Count == 0) throw new InvalidDataException("mesh has no triangles");
        bw.Flush();

        string SlotName(int g) => g >= 0 && g < m.Slots.Length && m.Slots[g].Length > 0 ? m.Slots[g] : "Material_" + g;

        using var js = new MemoryStream();
        using (var j = new Utf8JsonWriter(js))
        {
            j.WriteStartObject();
            j.WriteStartObject("asset"); j.WriteString("version", "2.0"); j.WriteString("generator", "Fortnite Unity Converter"); j.WriteEndObject();
            j.WriteNumber("scene", 0);
            j.WriteStartArray("scenes"); j.WriteStartObject(); j.WriteStartArray("nodes"); j.WriteNumberValue(0); j.WriteEndArray(); j.WriteEndObject(); j.WriteEndArray();
            j.WriteStartArray("nodes"); j.WriteStartObject(); j.WriteNumber("mesh", 0); j.WriteEndObject(); j.WriteEndArray();
            j.WriteStartArray("meshes"); j.WriteStartObject(); j.WriteStartArray("primitives");
            for (var i = 0; i < prims.Count; i++)
            {
                j.WriteStartObject();
                j.WriteStartObject("attributes"); j.WriteNumber("POSITION", 0); j.WriteNumber("NORMAL", 1); j.WriteNumber("TEXCOORD_0", 2);
                for (var e = 0; e < extras.Count; e++) j.WriteNumber(extras[e].Name, 3 + e);
                j.WriteEndObject();
                j.WriteNumber("indices", 3 + extras.Count + i);
                j.WriteNumber("material", i);
                j.WriteNumber("mode", 4);
                j.WriteEndObject();
            }
            j.WriteEndArray(); j.WriteEndObject(); j.WriteEndArray();
            j.WriteStartArray("materials");
            foreach (var p in prims) { j.WriteStartObject(); j.WriteString("name", SlotName(p.Group)); j.WriteEndObject(); }
            j.WriteEndArray();
            j.WriteStartArray("accessors");
            j.WriteStartObject(); j.WriteNumber("bufferView", 0); j.WriteNumber("componentType", 5126); j.WriteNumber("count", nv); j.WriteString("type", "VEC3");
            j.WriteStartArray("min"); foreach (var v in min) j.WriteNumberValue(v); j.WriteEndArray();
            j.WriteStartArray("max"); foreach (var v in max) j.WriteNumberValue(v); j.WriteEndArray(); j.WriteEndObject();
            j.WriteStartObject(); j.WriteNumber("bufferView", 1); j.WriteNumber("componentType", 5126); j.WriteNumber("count", nv); j.WriteString("type", "VEC3"); j.WriteEndObject();
            j.WriteStartObject(); j.WriteNumber("bufferView", 2); j.WriteNumber("componentType", 5126); j.WriteNumber("count", nv); j.WriteString("type", "VEC2"); j.WriteEndObject();
            for (var e = 0; e < extras.Count; e++)
            {
                j.WriteStartObject(); j.WriteNumber("bufferView", 3 + e); j.WriteNumber("componentType", 5126); j.WriteNumber("count", nv); j.WriteString("type", extras[e].Type); j.WriteEndObject();
            }
            for (var i = 0; i < prims.Count; i++)
            {
                j.WriteStartObject(); j.WriteNumber("bufferView", 3 + extras.Count + i); j.WriteNumber("componentType", 5125); j.WriteNumber("count", prims[i].Count); j.WriteString("type", "SCALAR"); j.WriteEndObject();
            }
            j.WriteEndArray();
            j.WriteStartArray("bufferViews");
            void View(int offset, int length, int target)
            {
                j.WriteStartObject(); j.WriteNumber("buffer", 0); j.WriteNumber("byteOffset", offset); j.WriteNumber("byteLength", length); j.WriteNumber("target", target); j.WriteEndObject();
            }
            View(0, normalsStart, 34962);
            View(normalsStart, uvStart - normalsStart, 34962);
            View(uvStart, nv * 8, 34962);
            foreach (var e in extras) View(e.Start, e.Length, 34962);
            foreach (var p in prims) View(p.Start, p.Count * 4, 34963);
            j.WriteEndArray();
            j.WriteStartArray("buffers"); j.WriteStartObject(); j.WriteNumber("byteLength", (int)bin.Length); j.WriteEndObject(); j.WriteEndArray();
            j.WriteEndObject();
        }
        var json = js.ToArray();
        var jsonPad = (4 - json.Length % 4) % 4;
        var binBytes = bin.ToArray();
        var binPad = (4 - binBytes.Length % 4) % 4;
        using var outStream = new MemoryStream();
        using var o = new BinaryWriter(outStream);
        o.Write(0x46546C67u); o.Write(2u);
        o.Write((uint)(12 + 8 + json.Length + jsonPad + 8 + binBytes.Length + binPad));
        o.Write((uint)(json.Length + jsonPad)); o.Write(0x4E4F534Au); o.Write(json); for (var i = 0; i < jsonPad; i++) o.Write((byte)0x20);
        o.Write((uint)(binBytes.Length + binPad)); o.Write(0x004E4942u); o.Write(binBytes); for (var i = 0; i < binPad; i++) o.Write((byte)0);
        o.Flush();
        return outStream.ToArray();
    }
}
