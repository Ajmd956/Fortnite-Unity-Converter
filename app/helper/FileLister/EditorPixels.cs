namespace FortnitePorting.MaterialPorter;

// Turns the raw source pixels of an uncooked texture into 8-bit pixels. The size and format come from the package when it
// states them; when the format is missing, the byte count against the size tells grey (1 per pixel) from color (4 per pixel).
// This file depends on nothing from the app, so it can be tested on its own.
static class EditorPixels
{
    public static (int Width, int Height, byte[] Pixels, bool Bgra, bool Delta)? Read(byte[] raw, string format, int width, int height, bool deltaCoded = false)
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
        if (kind is "RGBA16" or "RGBA16F" or "RGBA32F" or "R16F" or "R32F" or "BGRE8")
            return Wide(raw, kind, width, height);
        var size = kind == "G8" ? 1 : kind == "G16" ? 2 : kind is "BGRA8" or "RGBA8" ? 4 : 0;
        if (size == 0 || raw.Length < count * size) return null;
        var delta = false;
        if (size <= 4 && UndoRowDeltas(raw, width, height, size, deltaCoded) is { } plain)
        {
            raw = plain;
            delta = true;
        }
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
        return (width, height, pixels, kind == "BGRA8", delta);
    }

    static byte[]? UndoRowDeltas(byte[] raw, int width, int height, int size, bool coded)
    {
        var stride = width * size;
        var total = (long)stride * height;
        if (height < 2 || raw.Length < total) return null;
        var first = size == 2 ? 1 : 0;
        var step = size == 2 ? 2 : 1;
        long Rough(byte[] data)
        {
            long sum = 0;
            for (var y = 1; y < height; y++)
                for (int i = y * stride + first, end = (y + 1) * stride; i < end; i += step)
                    sum += Math.Abs(data[i] - data[i - stride]);
            return sum;
        }
        var stored = Rough(raw);
        var byCount = 32768 / width;
        if (coded && byCount >= height)
        {
            var whole = raw.AsSpan(0, (int)total).ToArray();
            for (var y = 1; y < height; y++)
                for (int i = y * stride, end = i + stride; i < end; i++) whole[i] += whole[i - stride];
            return whole;
        }
        var periods = new List<int> { 32 };
        foreach (var p in new[] { byCount, 16, 64, 8, 128, 256, 512, height })
            if (p >= 2 && p <= height && !periods.Contains(p)) periods.Add(p);
        byte[]? best = null;
        var bestRough = long.MaxValue;
        foreach (var period in periods)
        {
            var plain = raw.AsSpan(0, (int)total).ToArray();
            for (var y = 1; y < height; y++)
                if (y % period != 0)
                    for (int i = y * stride, end = i + stride; i < end; i++) plain[i] += plain[i - stride];
            var rough = Rough(plain);
            if (rough < bestRough)
            {
                bestRough = rough;
                best = plain;
            }
        }
        var accepted = coded ? bestRough * 3 < stored * 2 : bestRough * 3 < stored;
        return accepted ? best : null;
    }

    // The 16-bit, float and RGBE source formats, brought down to 8 bits per channel. Float values outside 0..1 are clipped
    static (int Width, int Height, byte[] Pixels, bool Bgra, bool Delta)? Wide(byte[] raw, string kind, int width, int height)
    {
        var size = kind switch { "RGBA32F" => 16, "RGBA16" or "RGBA16F" => 8, "R16F" => 2, _ => 4 };
        var count = (long)width * height;
        if (raw.Length < count * size) return null;
        var pixels = new byte[count * 4];
        static byte Unit(float v) => float.IsNaN(v) ? (byte)0 : (byte)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f);
        for (var i = 0; i < count; i++)
        {
            var from = i * size;
            var to = i * 4;
            pixels[to + 3] = 255;
            if (kind == "BGRE8")
            {
                var e = raw[from + 3];
                var scale = e == 0 ? 0f : MathF.Pow(2f, e - 136);
                for (var c = 0; c < 3; c++) pixels[to + c] = e == 0 ? (byte)0 : Unit((raw[from + 2 - c] + 0.5f) * scale);
            }
            else if (kind is "R16F" or "R32F")
            {
                var g = Unit(kind == "R16F" ? (float)BitConverter.ToHalf(raw, from) : BitConverter.ToSingle(raw, from));
                pixels[to] = pixels[to + 1] = pixels[to + 2] = g;
            }
            else
                for (var c = 0; c < 4; c++)
                    pixels[to + c] = kind == "RGBA16" ? raw[from + c * 2 + 1]
                        : Unit(kind == "RGBA16F" ? (float)BitConverter.ToHalf(raw, from + c * 2) : BitConverter.ToSingle(raw, from + c * 4));
        }
        return (width, height, pixels, false, false);
    }
}
