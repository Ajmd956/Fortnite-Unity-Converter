using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;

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

    static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { "uasset", "umap", "uexp", "ubulk", "uptnl" };

    public static int Mount(DefaultFileProvider provider)
    {
        if (Folder.Length == 0 || !Directory.Exists(Folder)) return 0;
        var dir = new DirectoryInfo(Folder);
        var parent = dir.Parent ?? dir;
        var files = new Dictionary<string, GameFile>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var info in dir.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (!Extensions.Contains(info.Extension.TrimStart('.'))) continue;
            count++;
            var bare = new OsGameFile(parent, info, string.Empty, provider.Versions);
            files[bare.Path] = bare;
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
}
