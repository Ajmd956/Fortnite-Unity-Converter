using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;

// A folder of loose, uncooked Unreal files (for example a UEFN export) made readable next to the game archives.
// Every package is registered once under each project name the files refer to (/MyTestMap/..., /DogPack_ZeroPointMP/...),
// so a path copied from the UEFN Files tab opens the same file whichever project name it carries.
static class LooseFolder
{
    public static string Folder = string.Empty;
    public static string[] Roots = [];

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
        }
        if (files.Count > 0) provider.Files.AddFiles(files);
        return count;
    }
}
