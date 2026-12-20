using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Assets;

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

    static void Out(string line)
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

    // After the folder is mounted: tries a few of its own files and says exactly where each one stops working
    public static void Check(DefaultFileProvider provider)
    {
        if (PlainKeys.Count == 0) return;
        var keys = PlainKeys.ToArray();
        Task.Run(() =>
        {
            try
            {
                Out("[uefn-check] Unreal version " + provider.Versions.Game + ", project name '" + provider.ProjectName + "', mappings " + (provider.MappingsContainer is null ? "NONE" : "loaded") + ", " + keys.Length + " loose files, project-name aliases: " + string.Join(" ", Roots) + ", other names: " + string.Join(" ", Prefixes));
                var picks = new List<(string Label, string Key)>();
                foreach (var (label, needle) in new[] { ("texture", "/Textures/"), ("model", "/Models/"), ("material", "/Materials/"), ("sound", "/SFX/"), ("niagara", "/Niagara_Effects/") })
                {
                    var hit = keys.FirstOrDefault(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && k.Contains(needle, StringComparison.OrdinalIgnoreCase));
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
                    try
                    {
                        if (provider.TryGetGameFile(stem, out var file))
                        {
                            found = "found";
                            header = Header(file);
                            try
                            {
                                if (provider.TryLoadPackage(stem, out var package))
                                {
                                    var first = package.GetExport(0);
                                    loaded = "loaded, " + package.ExportsLazy.Length + " exports, first is " + (first?.GetType().Name ?? "none");
                                }
                                else loaded = "could not be loaded (no error given)";
                            }
                            catch (Exception e) { loaded = "FAILED " + Describe(e); }
                        }
                    }
                    catch (Exception e) { found = "lookup failed: " + Describe(e); }
                    Out("[uefn-check] " + label + " " + stem + ": " + registered + "; lookup " + found + "; header " + header + "; open " + loaded);
                }
                Out("[uefn-check] done");
            }
            catch (Exception e) { Out("[uefn-check] stopped: " + Describe(e)); }
        });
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
            try { lookup = "looked up as '" + provider.FixPath(stem) + "', " + (provider.TryGetGameFile(stem, out _) ? "file found" : "FILE NOT FOUND"); }
            catch (Exception inner) { lookup = "lookup failed: " + Describe(inner); }
            var frame = (e.StackTrace ?? string.Empty).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? string.Empty;
            Out("[uefn-error] " + kind + " '" + clean + "': " + Describe(e) + " | " + lookup + (frame.Length > 0 ? " | " + frame : string.Empty));
        }
        catch (Exception) { }
        return false;
    }
}
