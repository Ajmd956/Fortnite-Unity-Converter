using CUE4Parse.FileProvider;

// The part that needs the app: finds the unpacked mesh description among the package's data blocks.
static class UefnMeshFile
{
    /// <summary>Why each data block was not read as a mesh description, for the log.</summary>
    public static string Why(IFileProvider provider, string path)
    {
        try
        {
            var reasons = new List<string>();
            var n = 0;
            foreach (var block in FortnitePorting.MaterialPorter.EditorPayload.Payloads(provider, path))
            {
                try { if (block.Length >= 64) { UefnMesh.Parse(block); reasons.Add("#" + n + " reads fine"); } }
                catch (Exception e) { reasons.Add("#" + n + " " + e.GetType().Name + ": " + e.Message); }
                if (++n >= 6) break;
            }
            return reasons.Count == 0 ? "no data blocks" : string.Join("; ", reasons);
        }
        catch (Exception e) { return e.GetType().Name + ": " + e.Message; }
    }

    /// <summary>The geometry of an uncooked static mesh, or null when none of its data blocks is a mesh description.</summary>
    public static UefnMeshData? TryLoad(IFileProvider provider, string path)
    {
        try
        {
            foreach (var block in FortnitePorting.MaterialPorter.EditorPayload.Payloads(provider, path))
            {
                if (block.Length < 64) continue;
                try
                {
                    var mesh = UefnMesh.Parse(block);
                    if (mesh.ReadByName is { } stopped)
                        LooseFolder.Out("[uefn-mesh] " + System.IO.Path.GetFileName(path) + ": loaded by attribute name, the full layout reader stopped: " + stopped);
                    return mesh;
                }
                catch (Exception) { /* not the mesh description, try the next block */ }
            }
        }
        catch (Exception) { }
        return null;
    }
}
