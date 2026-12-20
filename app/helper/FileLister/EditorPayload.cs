using System.Buffers.Binary;
using CUE4Parse.Compression;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Objects.Core.Compression;
using CUE4Parse.UE4.Readers;

namespace FortnitePorting.MaterialPorter;

// Uncooked UEFN packages keep the imported bytes in an FCompressedBuffer (Oodle or LZ4) inside the package trailer.
// CUE4Parse reads that buffer and stops. These helpers unpack it. The block table is big-endian sizes, then the blocks.
static class EditorPayload
{
    public static byte[] Unpack(FCompressedBuffer buffer)
    {
        var header = buffer.Header;
        var data = buffer.Data ?? [];
        if (header.Method == FCompressedBufferHeader.EMethod.None) return data;
        if (data.Length == 0 || header.TotalRawSize == 0) return [];
        var count = (int)header.BlockCount;
        if (count <= 0 || count > 1_000_000) throw new InvalidDataException("bad compressed-buffer block count");
        if (header.BlockSizeExponent is < 1 or > 30) throw new InvalidDataException("bad compressed-buffer block size");
        var pos = 0;
        var sizes = new int[count];
        for (var i = 0; i < count; i++)
        {
            if (pos + 4 > data.Length) throw new InvalidDataException("compressed-buffer block table is truncated");
            sizes[i] = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos, 4));
            if (sizes[i] < 0) throw new InvalidDataException("compressed-buffer block size is negative");
            pos += 4;
        }
        var raw = new byte[checked((int)header.TotalRawSize)];
        var block = 1 << header.BlockSizeExponent;
        var method = header.Method == FCompressedBufferHeader.EMethod.LZ4 ? CompressionMethod.LZ4 : CompressionMethod.Oodle;
        var outPos = 0;
        for (var i = 0; i < count; i++)
        {
            if (pos + sizes[i] > data.Length) throw new InvalidDataException("compressed-buffer block runs past the payload");
            var rawLen = Math.Min(block, raw.Length - outPos);
            if (rawLen <= 0) break;
            if (sizes[i] == rawLen)
                Buffer.BlockCopy(data, pos, raw, outPos, rawLen);
            else
                Compression.Decompress(data, pos, sizes[i], raw, outPos, rawLen, method);
            pos += sizes[i];
            outPos += rawLen;
        }
        return raw;
    }

    // The original WAV of an uncooked sound wave, when one of the trailer's buffers unpacks to a RIFF file. Null otherwise.
    public static byte[]? TryWav(IFileProvider provider, string path)
    {
        byte[]? file;
        try { file = ReadPackage(provider, path); }
        catch { return null; }
        if (file is null) return null;
        var seen = new HashSet<int>();
        if (provider is DefaultFileProvider files && LooseFolder.OpenPackage(files, path, out var package) && package is Package pkg && pkg.Trailer is { } trailer && trailer.Header.PayloadLookupTable is not null)
        {
            foreach (var entry in trailer.Header.PayloadLookupTable)
            {
                var offset = (int)trailer.FindPayloadOffsetInFile(entry.Identifier);
                if (offset < 0 || !seen.Add(offset)) continue;
                var wav = UnpackAt(file, offset);
                if (wav is not null) return wav;
            }
        }
        for (var i = 0; i + 4 <= file.Length; i++)
        {
            if (file[i] != 0xB7 || file[i + 1] != 0x75 || file[i + 2] != 0x63 || file[i + 3] != 0x62) continue;
            if (!seen.Add(i)) continue;
            var wav = UnpackAt(file, i);
            if (wav is not null) return wav;
        }
        return null;
    }

    // Every buffer in the package trailer, unpacked. A texture's source image is one of them.
    public static IEnumerable<byte[]> Payloads(IFileProvider provider, string path)
    {
        var list = new List<byte[]>();
        byte[]? file;
        try { file = ReadPackage(provider, path); }
        catch { return list; }
        if (file is null) return list;
        var offsets = new List<int>();
        if (provider is DefaultFileProvider files && LooseFolder.OpenPackage(files, path, out var package) && package is Package pkg && pkg.Trailer is { } trailer && trailer.Header.PayloadLookupTable is not null)
        {
            foreach (var entry in trailer.Header.PayloadLookupTable)
            {
                var offset = (int)trailer.FindPayloadOffsetInFile(entry.Identifier);
                if (offset >= 0 && !offsets.Contains(offset)) offsets.Add(offset);
            }
        }
        for (var i = 0; i + 4 <= file.Length; i++)
            if (file[i] == 0xB7 && file[i + 1] == 0x75 && file[i + 2] == 0x63 && file[i + 3] == 0x62 && !offsets.Contains(i))
                offsets.Add(i);
        foreach (var offset in offsets)
        {
            try
            {
                var archive = new FByteArchive("editor-payload", file);
                archive.Position = offset;
                var raw = Unpack(new FCompressedBuffer(archive));
                if (raw.Length > 0) list.Add(raw);
            }
            catch { }
        }
        return list;
    }

    public static byte[]? ReadPackage(IFileProvider provider, string path)
    {
        if (!LooseFolder.TryGetFile(provider, path, out var file)) return null;
        try
        {
            var bytes = file.Read();
            return bytes is { Length: > 0 } ? bytes : null;
        }
        catch { return null; }
    }

    public static string Describe(IFileProvider provider, string path)
    {
        byte[]? file;
        try { file = ReadPackage(provider, path); }
        catch (Exception e) { return "[sound] reading the package failed: " + e.GetType().Name + ": " + e.Message; }
        if (file is null) return "[sound] the package bytes could not be read";
        var offsets = new List<int>();
        var trailerNote = "no package trailer";
        if (provider is DefaultFileProvider files && LooseFolder.OpenPackage(files, path, out var package) && package is Package pkg && pkg.Trailer is { } trailer && trailer.Header.PayloadLookupTable is not null)
        {
            trailerNote = trailer.Header.PayloadLookupTable.Length + " trailer payloads";
            foreach (var entry in trailer.Header.PayloadLookupTable)
                offsets.Add((int)trailer.FindPayloadOffsetInFile(entry.Identifier));
        }
        for (var i = 0; i + 4 <= file.Length && offsets.Count < 8; i++)
            if (file[i] == 0xB7 && file[i + 1] == 0x75 && file[i + 2] == 0x63 && file[i + 3] == 0x62)
                offsets.Add(i);
        var parts = offsets.Distinct().Take(8).Select(offset => DescribeAt(file, offset));
        return "[sound] " + file.Length + " bytes, " + trailerNote + ": " + string.Join("; ", parts);
    }

    static string DescribeAt(byte[] file, int offset)
    {
        if (offset < 0 || offset >= file.Length) return "offset " + offset + " is outside the file";
        try
        {
            var archive = new FByteArchive("editor-payload", file);
            archive.Position = offset;
            var buffer = new FCompressedBuffer(archive);
            var header = buffer.Header;
            var summary = "@" + offset + " " + header.Method + " blocks=" + header.BlockCount + " packed=" + header.TotalCompressedSize + " raw=" + header.TotalRawSize;
            var raw = Unpack(buffer);
            return summary + " first=" + Convert.ToHexString(raw.AsSpan(0, Math.Min(16, raw.Length)));
        }
        catch (Exception e) { return "@" + offset + " " + e.GetType().Name + ": " + e.Message; }
    }

    static byte[]? UnpackAt(byte[] file, int offset)
    {
        try
        {
            if (offset < 0 || offset >= file.Length) return null;
            var archive = new FByteArchive("editor-payload", file);
            archive.Position = offset;
            var raw = Unpack(new FCompressedBuffer(archive));
            if (raw.Length >= 12 && raw[0] == (byte)'R' && raw[1] == (byte)'I' && raw[2] == (byte)'F' && raw[3] == (byte)'F'
                && raw[8] == (byte)'W' && raw[9] == (byte)'A' && raw[10] == (byte)'V' && raw[11] == (byte)'E')
                return raw;
        }
        catch { }
        return null;
    }
}
