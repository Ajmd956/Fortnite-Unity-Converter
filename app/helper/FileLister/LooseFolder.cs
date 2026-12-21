using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;

// A folder of loose, uncooked Unreal files (for example a UEFN export) made readable next to the game archives.
// Every package is registered once under each project name the files refer to (/MyTestMap/..., /DogPack_ZeroPointMP/...),
// so a path copied from the UEFN Files tab opens the same file whichever project name it carries.
static class LooseFolder
{
    public static string Folder = string.Empty;
    public static string[] Roots = [];
    // Names the folder's own files are referred to by in other projects, for example DogPack_RiftMP/DogPack_RiftMP or MyTestMap/UEFN_Stuff2.
    // A file at <folder>/Props/X is also registered as /<prefix>/Props/X, so a reference written that way opens the same file.
    public static string[] Prefixes = [];

    static readonly List<string> PlainKeys = new();

    static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { "uasset", "umap", "uexp", "ubulk", "uptnl" };

    public static int Mount(DefaultFileProvider provider)
    {
        if (Folder.Length == 0 || !Directory.Exists(Folder)) return 0;
        var dir = new DirectoryInfo(Folder);
        var parent = dir.Parent ?? dir;
        var files = new Dictionary<string, GameFile>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        PlainKeys.Clear();
        foreach (var info in dir.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (!Extensions.Contains(info.Extension.TrimStart('.'))) continue;
            count++;
            var bare = new OsGameFile(parent, info, string.Empty, provider.Versions);
            files[bare.Path] = bare;
            PlainKeys.Add(bare.Path);
            foreach (var root in Roots)
            {
                if (root.Length == 0 || root.Equals(dir.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var aliased = new OsGameFile(parent, info, root + "/", provider.Versions);
                files[aliased.Path] = aliased;
            }
            foreach (var prefix in Prefixes)
            {
                var name = prefix.Trim('/', '\\');
                if (name.Length == 0) continue;
                var viaPrefix = new OsGameFile(dir, info, name + "/", provider.Versions);
                files[viaPrefix.Path] = viaPrefix;
            }
        }
        // With a Fortnite install mounted, the provider rewrites a path whose first folder is not Game, Engine or the project name
        // into FortniteGame/Plugins/GameFeatures/<folder>/Content/..., so a lookup never reaches the plain keys above. Each file is
        // therefore also registered under the exact key the provider's own FixPath gives for it.
        var rewritten = new Dictionary<string, GameFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in files)
        {
            string fixedKey;
            try { fixedKey = provider.FixPath(entry.Key); }
            catch (Exception) { continue; }
            if (fixedKey.Length == 0 || files.ContainsKey(fixedKey)) continue;
            rewritten[fixedKey] = entry.Value;
        }
        foreach (var entry in rewritten) files[entry.Key] = entry.Value;
        if (files.Count > 0) provider.Files.AddFiles(files);
        return count;
    }

    // ---- Diagnostics: written to the app's Console so a file that will not open can be explained ----

    public static void Out(string line)
    {
        Console.WriteLine("log: " + line);
        Console.Out.Flush();
    }

    static string Describe(Exception e)
    {
        var parts = new List<string>();
        for (var x = e; x is not null && parts.Count < 3; x = x.InnerException)
        {
            var first = (x.Message ?? string.Empty).Split('\n')[0].Trim();
            parts.Add(x.GetType().Name + ": " + (first.Length > 240 ? first[..240] : first));
        }
        return string.Join(" <- ", parts);
    }

    // The first bytes of a package say which Unreal version saved it (a cooked game file says 0 / 0)
    static string Header(GameFile file)
    {
        if (file is not OsGameFile os) return "n/a";
        try
        {
            using var stream = os.ActualFile.OpenRead();
            using var reader = new BinaryReader(stream);
            var tag = reader.ReadUInt32();
            if (tag != 0x9E2A83C1u) return "not a package (first bytes 0x" + tag.ToString("X8") + ")";
            var legacy = reader.ReadInt32();
            if (legacy != -4) reader.ReadInt32();
            var ue4 = reader.ReadInt32();
            var ue5 = legacy <= -8 ? reader.ReadInt32() : 0;
            var licensee = reader.ReadInt32();
            return "legacy " + legacy + ", UE4 " + ue4 + ", UE5 " + ue5 + ", licensee " + licensee + (ue4 == 0 && ue5 == 0 ? " (no version stored)" : string.Empty);
        }
        catch (Exception e) { return "could not read: " + Describe(e); }
    }

    // After the folder is mounted and the API's path lookup is ready: tries a few of its own files and says exactly where each one stops working.
    public static void Check(DefaultFileProvider provider)
    {
        if (PlainKeys.Count == 0) return;
        var keys = PlainKeys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) || k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (keys.Length == 0) { Out("[uefn-check] no .uasset or .umap files were mounted"); return; }
        try
        {
            Out("[uefn-check] Unreal version " + provider.Versions.Game + ", project name '" + provider.ProjectName + "', mappings " + (provider.MappingsContainer is null ? "NONE" : "loaded") + ", " + PlainKeys.Count + " loose files, project-name aliases: " + string.Join(" ", Roots) + ", other names: " + string.Join(" ", Prefixes));
            var picks = new List<(string Label, string Key)>();
            foreach (var label in new[] { "texture", "model", "material", "sound", "niagara" })
            {
                var hit = Pick(keys, label);
                if (hit is not null && !picks.Any(p => p.Key == hit)) picks.Add((label, hit));
            }
            if (picks.Count == 0) picks.Add(("first", keys[0]));
            foreach (var (label, key) in picks)
            {
                var stem = key.Contains('.') ? key[..key.LastIndexOf('.')] : key;
                string registered;
                try { registered = "plain key " + (provider.Files.ContainsKey(key) ? "yes" : "NO") + ", looked-up key " + (provider.Files.ContainsKey(provider.FixPath(key)) ? "yes" : "NO"); }
                catch (Exception e) { registered = "key check failed: " + Describe(e); }
                string found = "not found";
                string loaded = "not tried";
                string header = "n/a";
                string resolved = "";
                try
                {
                    if (OpenPackage(provider, stem, out var package))
                    {
                        found = "found";
                        if (provider.TryGetGameFile(stem, out var lookedUp) || provider.TryGetGameFile(key, out lookedUp))
                            header = Header(lookedUp);
                        var first = package.GetExport(0);
                        loaded = "loaded, " + package.ExportsLazy.Length + " exports, first is " + (first?.GetType().Name ?? "none");
                    }
                    else
                    {
                        loaded = "FAILED file not found under the name the viewer uses";
                        if (AssetExport.Materials is { } materials)
                        {
                            var keyTried = materials.ResolveKey("/" + stem, ".uasset");
                            resolved = keyTried is null ? " ResolveKey found nothing" : " ResolveKey returned '" + keyTried + "'";
                        }
                    }
                }
                catch (Exception e) { loaded = "FAILED " + Describe(e); }
                Out("[uefn-check] " + label + " " + stem + ": " + registered + "; lookup " + found + "; header " + header + "; open " + loaded + resolved);
            }
            Out("[uefn-check] done");
        }
        catch (Exception e) { Out("[uefn-check] stopped: " + Describe(e)); }
    }

    // Folder names from a real UEFN project (Assets/VFX, Meshes, ...) and the file-name prefixes the Files tab uses.
    static string? Pick(string[] keys, string label)
    {
        string[] needles = label switch
        {
            "texture" => ["/textures/", "/texture/"],
            "model" => ["/models/", "/meshes/", "/mesh/", "/staticmeshes/"],
            "material" => ["/materials/", "/material/"],
            "sound" => ["/sfx/", "/audio/", "/sounds/", "/sound/"],
            "niagara" => ["/niagara", "/vfx/", "/particles/", "/emitters/"],
            _ => []
        };
        string[] prefixes = label switch
        {
            "texture" => ["/t_"],
            "model" => ["/sm_", "/skm_", "/sk_"],
            "material" => ["/mi_", "/m_", "/mf_"],
            "sound" => ["/sw_", "/sc_"],
            "niagara" => ["/ns_", "/ne_"],
            _ => []
        };
        foreach (var key in keys)
        {
            var low = key.ToLowerInvariant();
            if (needles.Any(n => low.Contains(n, StringComparison.Ordinal)) || prefixes.Any(p => low.Contains(p, StringComparison.Ordinal))) return key;
        }
        return null;
    }

    // A reference may carry another project's name (/DogPack_ZeroPointMP/UEFN_Stuff/...). Drop leading folders until
    // exactly one file in the loose folder ends with what is left; at least three parts must remain.
    public static string? PlainKeyByTail(string path, string ext)
    {
        if (Folder.Length == 0) return null;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0].Equals("Game", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("Engine", StringComparison.OrdinalIgnoreCase)) return null;
        for (var skip = 1; skip <= parts.Length - 3; skip++)
        {
            var tail = string.Join('/', parts.Skip(skip)) + ext;
            var hits = PlainKeys.Where(k => k.Equals(tail, StringComparison.OrdinalIgnoreCase) || k.EndsWith("/" + tail, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            if (hits.Count > 0) return hits.Count == 1 ? hits[0] : null;
        }
        return null;
    }

    // The same lookup the material service uses, then the plain path. TryLoadPackage on the path the Files tab shows
    // misses a loose file whose key was rewritten to FortniteGame/Plugins/GameFeatures/... .
    static List<string> Candidates(string path)
    {
        var found = new List<string>();
        var clean = path.Trim().Replace('\\', '/').TrimStart('/');
        if (clean.Length == 0) return found;
        var slash = clean.LastIndexOf('/');
        var dot = clean.IndexOf('.', slash + 1);
        var stem = dot >= 0 ? clean[..dot] : clean;
        var tries = new List<string>();
        if (AssetExport.Materials is { } materials)
        {
            foreach (var guess in new[] { "/" + stem, "/" + clean, stem })
            {
                try
                {
                    var key = materials.ResolveKey(guess, ".uasset") ?? materials.ResolveKey(guess, ".umap");
                    if (!string.IsNullOrEmpty(key)) tries.Add(key);
                }
                catch (Exception) { }
            }
        }
        tries.Add(stem);
        tries.Add(clean);
        if (PlainKeyByTail(stem, ".uasset") is { } byTail) tries.Add(byTail);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tries)
            if (seen.Add(t)) found.Add(t);
        return found;
    }

    public static bool OpenPackage(IFileProvider provider, string path, out IPackage package)
    {
        package = null!;
        foreach (var t in Candidates(path))
        {
            try
            {
                if (provider.TryLoadPackage(t, out var found) && found is not null)
                {
                    package = found;
                    return true;
                }
            }
            catch (Exception) { }
        }
        return false;
    }

    public static bool TryGetFile(IFileProvider provider, string path, out GameFile file)
    {
        file = null!;
        foreach (var t in Candidates(path))
        {
            try
            {
                if (provider.TryGetGameFile(t, out var found) && found is not null)
                {
                    file = found;
                    return true;
                }
            }
            catch (Exception) { }
        }
        return false;
    }

    public static IPackage LoadPackage(IFileProvider provider, string path)
    {
        if (Folder.Length == 0) return provider.LoadPackage(path);
        if (!OpenPackage(provider, path, out var package))
            throw new KeyNotFoundException("There is no game file with the path \"" + path + "\"");
        return package;
    }

    public static UObject LoadObject(IFileProvider provider, string path)
    {
        if (Folder.Length == 0) return provider.LoadPackageObject(path);
        var package = LoadPackage(provider, path);
        var clean = path.Trim().Replace('\\', '/').TrimStart('/');
        var slash = clean.LastIndexOf('/');
        var dot = clean.IndexOf('.', slash + 1);
        var name = dot >= 0 ? clean[(slash + 1)..dot] : clean[(slash + 1)..];
        var wanted = dot >= 0 ? clean[(dot + 1)..] : name;
        var export = package.GetExportOrNull(wanted, StringComparison.OrdinalIgnoreCase)
            ?? package.GetExportOrNull(name, StringComparison.OrdinalIgnoreCase)
            ?? package.GetExports().FirstOrDefault(e => !e.GetType().Name.EndsWith("ImportData", StringComparison.Ordinal));
        return export ?? throw new KeyNotFoundException("There is no object in the file \"" + path + "\"");
    }

    // Used as an exception filter on a preview or export: writes why it failed and always returns false, so the error carries on as before
    public static bool LogFailure(DefaultFileProvider provider, string kind, string path, Exception e)
    {
        try
        {
            if (Folder.Length == 0) return false;
            var clean = path.Trim().Replace('\\', '/').TrimStart('/');
            var stem = clean.Contains('.') && clean.LastIndexOf('.') > clean.LastIndexOf('/') ? clean[..clean.LastIndexOf('.')] : clean;
            string lookup;
            try { lookup = "looked up as '" + provider.FixPath(stem) + "', " + (TryGetFile(provider, stem, out _) ? "file found" : "FILE NOT FOUND"); }
            catch (Exception inner) { lookup = "lookup failed: " + Describe(inner); }
            var frame = (e.StackTrace ?? string.Empty).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? string.Empty;
            Out("[uefn-error] " + kind + " '" + clean + "': " + Describe(e) + " | " + lookup + (frame.Length > 0 ? " | " + frame : string.Empty));
        }
        catch (Exception) { }
        return false;
    }
}
