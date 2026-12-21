namespace FortnitePorting.MaterialPorter;

// Turns the raw source pixels of an uncooked texture into 8-bit pixels. The size and format come from the package when it
// states them; when the format is missing, the byte count against the size tells grey (1 per pixel) from color (4 per pixel).
// This file depends on nothing from the app, so it can be tested on its own.
static class EditorPixels
{
    public static (int Width, int Height, byte[] Pixels, bool Bgra)? Read(byte[] raw, string format, int width, int height)
    {
        if (raw is null || raw.Length < 16) return null;
        var at = format.LastIndexOf("TSF_", StringComparison.OrdinalIgnoreCase);
        var kind = (at >= 0 ? format[(at + 4)..] : format).Trim().ToUpperInvariant();
        if (width <= 0 || height <= 0)
        {
            var bytes = kind == "G8" ? 1 : kind == "G16" ? 2 : kind is "" or "BGRA8" or "RGBA8" ? 4 : 0;
            if (bytes == 0 || raw.Length % bytes != 0) return null;
            var texels = raw.Length / bytes;
            // the power-of-two size closest to square
            for (var w = 1; w <= 16384 && width <= 0; w *= 2)
                if (texels % w == 0 && texels / w is var h && (h & (h - 1)) == 0 && w >= h) { width = w; height = h; }
            if (width <= 0) return null;
        }
        var count = (long)width * height;
        if (count > 16384L * 16384L / 4) return null;
        if (kind.Length == 0)
        {
            // only a whole image, with or without its smaller mips, says what one pixel takes
            var chain = 0L;
            for (int w = width, h = height; ; w = Math.Max(1, w / 2), h = Math.Max(1, h / 2))
            {
                chain += (long)w * h;
                if (w == 1 && h == 1) break;
            }
            if (raw.Length == count * 4 || raw.Length == chain * 4) kind = "BGRA8";
            else if (raw.Length == count || raw.Length == chain) kind = "G8";
            else if (raw.Length > count * 4) kind = "BGRA8";
        }
        var size = kind == "G8" ? 1 : kind == "G16" ? 2 : kind is "BGRA8" or "RGBA8" ? 4 : 0;
        if (size == 0 || raw.Length < count * size) return null;
        var pixels = new byte[count * 4];
        if (size == 4) Buffer.BlockCopy(raw, 0, pixels, 0, pixels.Length);
        else
            for (var i = 0; i < count; i++)
            {
                // a 16-bit grey keeps its high byte
                var g = raw[i * size + size - 1];
                pixels[i * 4] = g;
                pixels[i * 4 + 1] = g;
                pixels[i * 4 + 2] = g;
                pixels[i * 4 + 3] = 255;
            }
        return (width, height, pixels, kind == "BGRA8");
    }
}
