// From FortnitePorting Material Porter v4.3.10-mp.1.17.0 (kyoocreatives), GPL-3.0
#nullable disable
using CUE4Parse.Compression;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.Niagara;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.Objects.Niagara;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Shaders;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using Serilog;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System;

namespace FortnitePorting.MaterialPorter;

/// <summary>A cooked master's compiled base pass shaders (DXIL containers), for the UE bridge to translate.</summary>
public static class ShaderCode
{
    static readonly object LibLock = new();
    static IFileProvider libProvider;
    static List<(Lib Lib, string File)> libs;
    static Dictionary<string, (Lib Lib, int Index)> byHash;
    static int libSources;

    public static string Name(FHashedName n) => HashedNamesProvider.TryGetEntry(n.Hash, out var s) ? s : n.Hash.ToString("X16");

    /// <summary>A map's shader code by resource index: inline, or from the shader library its resource hash names.</summary>
    public static Func<int, byte[]> CodeOf(IFileProvider provider, FShaderMapBase map)
    {
        if (map.Code is { } inline)
        {
            return i =>
            {
                if (inline.ShaderCodeResources.Length > i) return inline.ShaderCodeResources[i].Code.Data;
                if (inline.ShaderEntries.Length <= i) return null;
                var e = inline.ShaderEntries[i];
                return e.Code.Length == e.UncompressedSize ? e.Code : Compression.Decompress(e.Code, e.UncompressedSize, CompressionMethod.Oodle);
            };
        }
        var hash = map.ResourceHash?.ToString();
        Libraries(provider);
        if (hash == null || !byHash.TryGetValue(hash[..16], out var hit)) return _ => null;
        var entry = hit.Lib.ShaderMapEntries[hit.Index];
        var groups = new Dictionary<uint, byte[]>();
        return i =>
        {
            if (i < 0 || i >= entry.NumShaders) return null;
            var se = hit.Lib.ShaderEntries[hit.Lib.ShaderIndices[entry.ShaderIndicesOffset + i]];
            if (!groups.TryGetValue(se.ShaderGroupIndex, out var group)) groups[se.ShaderGroupIndex] = group = ReadGroup(provider, hit.Lib, se.ShaderGroupIndex);
            if (group == null) return null;
            // a shader runs to the next one's start in its group
            var g = hit.Lib.ShaderGroupEntries[se.ShaderGroupIndex];
            var end = (uint) group.Length;
            for (var k = 0; k < g.NumShaders; k++)
            {
                var other = hit.Lib.ShaderEntries[hit.Lib.ShaderIndices[g.ShaderIndicesOffset + k]];
                if (other.UncompressedOffsetInGroup > se.UncompressedOffsetInGroup && other.UncompressedOffsetInGroup < end) end = (uint) other.UncompressedOffsetInGroup;
            }
            return group[(int) se.UncompressedOffsetInGroup..(int) end];
        };
    }

    /// <summary>The DXIL container ("DXBC" header, size at +24) inside a shader's code, which carries a platform header first.</summary>
    public static byte[] Container(byte[] code)
    {
        if (code == null) return null;
        var at = code.AsSpan().IndexOf("DXBC"u8);
        if (at < 0) return null;
        var size = BitConverter.ToInt32(code, at + 24);
        return size > 0 && at + size <= code.Length ? code[at..(at + size)] : null;
    }

    /// <summary>
    /// Every mounted shader library, parsed once per provider (an island mounts its own): the named .ushaderbytecode files
    /// (Global, Chunk0, UEFN, islands) and the unnamed ShaderCodeLibrary chunks every game container carries (pakchunk20...).
    /// </summary>
    public static List<(Lib Lib, string File)> Libraries(IFileProvider provider, Action<string, Lib, Exception> each = null)
    {
        lock (LibLock)
        {
            var files = provider.Files.Where(f => f.Key.EndsWith(".ushaderbytecode", StringComparison.OrdinalIgnoreCase)).ToList();
            var readers = ((global::CUE4Parse.FileProvider.Vfs.AbstractVfsFileProvider) provider).MountedVfs.OfType<IoStoreReader>().ToList();
            if (libProvider == provider && libs != null && libSources == files.Count + readers.Count && each == null) return libs;
            var parsed = new List<(Lib, string)>();
            void Add(string name, Func<byte[]> read)
            {
                try
                {
                    var data = read();
                    var lib = new Lib(new FByteArchive(name, data, provider.Versions) { Position = 4 }, BitConverter.ToUInt32(data, 0));
                    parsed.Add((lib, name));
                    each?.Invoke(name, lib, null);
                }
                catch (Exception e) { each?.Invoke(name, null, e); }
            }
            foreach (var f in files) Add(f.Key, () => f.Value.Read());
            foreach (var reader in readers)
                foreach (var id in reader.TocResource.ChunkIds)
                    if (id.ChunkType == (byte) EIoChunkType5.ShaderCodeLibrary)
                        Add($"{reader.Name}#{id.ChunkId:X16}", () => reader.Read(id));
            var index = new Dictionary<string, (Lib, int)>();
            foreach (var (lib, _) in parsed)
                for (var i = 0; i < lib.ShaderMapHashes.Length; i++)
                    index.TryAdd(lib.ShaderMapHashes[i], (lib, i));
            (libProvider, libs, byHash, libSources) = (provider, parsed, index, files.Count + readers.Count);
            return parsed;
        }
    }

    // a group's chunk can be listed by more than one container (an on-demand copy without its data): the first that reads wins
    static byte[] ReadGroup(IFileProvider provider, Lib lib, uint groupIndex)
    {
        var id = lib.ShaderGroupIoHashes[groupIndex];
        var g = lib.ShaderGroupEntries[groupIndex];
        foreach (var reader in ((global::CUE4Parse.FileProvider.Vfs.AbstractVfsFileProvider) provider).MountedVfs.OfType<IoStoreReader>())
        {
            if (!reader.DoesChunkExist(id)) continue;
            try
            {
                var raw = reader.Read(id);
                if (g.CompressedSize == g.UncompressedSize) return raw;
                return Compression.Decompress(raw, 0, (int) g.CompressedSize, (int) g.UncompressedSize, CompressionMethod.Oodle);
            }
            catch (Exception)
            {
                // SM6 groups of game containers use another compression (header 0C 06): not read yet
            }
        }
        return null;
    }
}

// The IoStore shader library header. Fortnite 44.00 writes version 3: UE 5.8's version 1 with 8-byte hashes and
// a fifth (so far always 0) field in each group entry.
public sealed class Lib
{
    public readonly string[] ShaderMapHashes;
    public readonly int ShaderHashCount;
    public readonly FIoChunkId[] ShaderGroupIoHashes;
    public readonly FIoStoreShaderMapEntry[] ShaderMapEntries;
    public readonly FIoStoreShaderCodeEntry[] ShaderEntries;
    public readonly Group[] ShaderGroupEntries;
    public readonly uint[] ShaderIndices;

    public readonly record struct Group(uint ShaderIndicesOffset, uint NumShaders, uint UncompressedSize, uint CompressedSize);

    public Lib(FArchive Ar, uint version)
    {
        ShaderMapHashes = Ar.ReadArray(() => Convert.ToHexString(Ar.ReadBytes(8)));
        ShaderHashCount = Ar.ReadArray(() => Ar.ReadBytes(8)).Length;
        ShaderGroupIoHashes = Ar.ReadArray<FIoChunkId>();
        ShaderMapEntries = Ar.ReadArray<FIoStoreShaderMapEntry>();
        ShaderEntries = Ar.ReadArray<FIoStoreShaderCodeEntry>();
        ShaderGroupEntries = Ar.ReadArray(() =>
        {
            var g = new Group(Ar.Read<uint>(), Ar.Read<uint>(), Ar.Read<uint>(), Ar.Read<uint>());
            if (version >= 3) Ar.Read<uint>();
            return g;
        });
        ShaderIndices = Ar.ReadArray<uint>();
    }
}

/// <summary>
/// A GPU emitter's compiled compute shader, for the plugin to run (material_porter/niagara): the SM5 DXBC container of each
/// permutation and its parameter bindings, read from the script's cooked shader map and the shader library holding it.
/// </summary>
public static class NiagaraGpu
{
    // SM5 first: plain DXBC, and the SM6 groups of game containers use a compression not read yet (ES3_1 is the same code)
    static readonly string[] Platforms = ["SP_PCD3D_SM5", "SP_PCD3D_ES3_1", "SP_PCD3D_SM6"];

    public static JObject Program(UObject script)
    {
        if (script is not UNiagaraScript { RawScriptResources: { } raw } || script.Owner is not { } package) return null;
        try
        {
            // the package's name map resolves the shader maps' names, as when the script was read
            var ar = new FAssetArchive(new FByteArchive("niagara shader scripts", raw, package.Provider.Versions), package);
            var resources = ar.ReadArray(() => new FNiagaraShaderScript(ar));
            var maps = resources.Select(r => r.RenderingThreadShaderMap).Where(m => m?.Content != null).ToList();
            foreach (var platform in Platforms)
            {
                var map = maps.FirstOrDefault(m => m.ShaderPlatform.ToString() == platform);
                if (map == null) continue;
                var code = ShaderCode.CodeOf(package.Provider, map);
                var shaders = new JArray();
                foreach (var shader in map.Content.Shaders.Where(s => s != null).OrderBy(s => s.ResourceIndex))
                {
                    var dxbc = ShaderCode.Container(code(shader.ResourceIndex));
                    if (dxbc == null) { shaders = null; break; }
                    shaders.Add(new JObject
                    {
                        ["type"] = ShaderCode.Name(shader.Type),
                        ["permutation"] = shaders.Count,
                        ["dxbc"] = Convert.ToBase64String(dxbc),
                        ["bindings"] = Bindings(shader.ParameterMapInfo),
                        // each parameter's offset in the engine's C++ struct (named after it, UE's FNiagaraShader::FParameters) and in cb0
                        ["parameters"] = shader.Bindings == null ? null : JObject.FromObject(shader.Bindings),
                        ["interfaces"] = shader.NiagaraDataInterfaceOffsets == null ? null : new JArray(shader.NiagaraDataInterfaceOffsets),
                    });
                }
                if (shaders is not { Count: > 0 }) continue;
                return new JObject { ["platform"] = platform, ["shaders"] = shaders };
            }
            Log.Information("[Material Porter] {Script}: no GPU shader code found in the mounted libraries", script.GetPathName());
        }
        catch (Exception e)
        {
            Log.Warning("[Material Porter] {Script}: GPU shader not read ({Error})", script.GetPathName(), e.Message);
        }
        return null;
    }

    // where the shader expects its constants and buffers: loose parameters (cb0) by byte offset, then SRV/UAV/sampler slots
    static JObject Bindings(FShaderParameterMapInfo info)
    {
        if (info == null) return null;
        var j = JObject.FromObject(info);
        j.Remove("Hash");
        return j;
    }
}

/// <summary>Adds what a GPU emitter needs to a Niagara package's JSON dump: MPGpu and MPEmitterDataSets.</summary>
public static class NiagaraDump
{
    const string Mark = "\"MPDump\":1";

    // a dump made before this export existed is read again
    public static bool Stale(string file)
    {
        var text = File.ReadAllText(file);
        return text.Contains("\"NiagaraSystem\"") && !text.Contains(Mark);
    }

    public static string Json(UObject[] exports, JsonSerializerSettings settings)
    {
        var plain = JsonConvert.SerializeObject(exports, Formatting.None, settings);
        if (!exports.Any(e => e is UNiagaraSystem)) return plain;
        var array = JArray.Parse(plain);
        var serializer = JsonSerializer.Create(settings);
        for (var i = 0; i < exports.Length && i < array.Count; i++)
        {
            if (array[i] is not JObject entry) continue;
            if (entry["Properties"] is not JObject props) entry["Properties"] = props = new JObject();
            try
            {
                if (exports[i] is UNiagaraScript && NiagaraGpu.Program(exports[i]) is { } shader) props["MPGpu"] = shader;
                if (exports[i] is UNiagaraSystem system)
                {
                    props["MPDump"] = 1;
                    if (system.NiagaraEmitterCompiledDataStructs is { Count: > 0 } compiled)
                        props["MPEmitterDataSets"] = new JArray(compiled.Select(c => c.TryGetValue(out FStructFallback data, "DataSetCompiledData")
                            ? JToken.FromObject(data, serializer) : JValue.CreateNull()));
                }
            }
            catch (Exception e)
            {
                Log.Warning("GPU data not exported for {Name}: {Error}", exports[i].Name, e.Message);
            }
        }
        return array.ToString(Formatting.None);
    }
}
