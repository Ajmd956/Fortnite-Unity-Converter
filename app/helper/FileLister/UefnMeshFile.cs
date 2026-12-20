using CUE4Parse.FileProvider;

// The part that needs the app: finds the unpacked mesh description among the package's data blocks.
static class UefnMeshFile
{
    /// <summary>The geometry of an uncooked static mesh, or null when none of its data blocks is a mesh description.</summary>
    public static UefnMeshData? TryLoad(IFileProvider provider, string path)
    {
        try
        {
            foreach (var block in FortnitePorting.MaterialPorter.EditorPayload.Payloads(provider, path))
            {
                if (block.Length < 64) continue;
                try { return UefnMesh.Parse(block); }
                catch (Exception) { /* not the mesh description, try the next block */ }
            }
        }
        catch (Exception) { }
        return null;
    }
}
