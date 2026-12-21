using System.Buffers.Binary;

namespace FortnitePorting.MaterialPorter;

static class WavFile
{
    sealed class Part
    {
        public int Tag;
        public int Channels;
        public int Rate;
        public int Bits;
        public byte[] Data = [];
    }

    public static byte[] Normalize(byte[] raw, out string note)
    {
        var parts = Parse(raw, out var failure);
        var head = Convert.ToHexString(raw.AsSpan(0, Math.Min(48, raw.Length)));
        var shape = string.Join(" + ", parts.Select(p => "tag" + p.Tag + "/" + p.Channels + "ch/" + p.Rate + "Hz/" + p.Bits + "bit/" + p.Data.Length + "B"));
        note = raw.Length + " bytes, " + parts.Count + " RIFF: " + (shape.Length > 0 ? shape : "none") + (failure.Length > 0 ? ", " + failure : "") + ", head " + head;
        if (parts.Count == 0) return raw;
        var first = parts[0];
        if (first.Tag is not (1 or 3) || first.Channels < 1 || first.Bits < 8 || first.Rate < 1)
        {
            note += ", kept as is";
            return raw;
        }
        var same = parts.Count > 1 && parts.All(p => p.Tag == first.Tag && p.Channels == 1 && p.Rate == first.Rate && p.Bits == first.Bits);
        if (same)
        {
            var width = first.Bits / 8;
            var frames = parts.Min(p => p.Data.Length / width);
            var mixed = new byte[frames * width * parts.Count];
            for (var f = 0; f < frames; f++)
                for (var c = 0; c < parts.Count; c++)
                    Buffer.BlockCopy(parts[c].Data, f * width, mixed, (f * parts.Count + c) * width, width);
            note += ", joined into " + parts.Count + " channels";
            return Build(first.Tag, parts.Count, first.Rate, first.Bits, mixed);
        }
        return Build(first.Tag, first.Channels, first.Rate, first.Bits, first.Data);
    }

    static byte[] Build(int tag, int channels, int rate, int bits, byte[] data)
    {
        var block = channels * ((bits + 7) / 8);
        var length = data.Length - data.Length % block;
        var wav = new byte[44 + length];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + length);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), (short)tag);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), rate * block);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), (short)block);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), (short)bits);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), length);
        Buffer.BlockCopy(data, 0, wav, 44, length);
        return wav;
    }

    // UEFN keeps an imported 16-bit wave scaled by 32768/32767 (the import divides by 32767 where it should divide by 32768) and
    // rounded to 16 bits in 32-bit float. Multiplying by 32767/32768 and rounding to even, in 32-bit float like the import,
    // gives back the exact sample of the original WAV: checked on a 22.9 s stereo file, all 2,195,198 samples identical.
    // The one thing this cannot tell apart is a sample at full scale, which the import clamps.
    static readonly float Unscale = 32767f / 32768f;

    static short UndoImportScale(short stored)
    {
        var sample = MathF.Round((float)stored * Unscale, MidpointRounding.ToEven);
        return (short)Math.Clamp(sample, short.MinValue, short.MaxValue);
    }

    // A 16-bit wave tagged 65535 holds, for every frame, each channel's change from its previous sample, plus 128, as a 16-bit
    // value (wrapping). All the low bytes come first, then all the high bytes. Each channel's previous sample starts at 128.
    static byte[] UndoDeltaPlanes16(byte[] data, int channels)
    {
        if (channels < 1) return data;
        var half = data.Length / 2;
        var samples = half - half % channels;
        var previous = new int[channels];
        Array.Fill(previous, 128);
        var pcm = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var channel = i % channels;
            var delta = data[i] | data[half + i] << 8;
            previous[channel] = (previous[channel] + delta - 128) & 0xFFFF;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), UndoImportScale((short)previous[channel]));
        }
        return pcm;
    }

    static List<Part> Parse(byte[] raw, out string failure)
    {
        failure = string.Empty;
        var parts = new List<Part>();
        var pos = 0;
        while (pos + 12 <= raw.Length && raw[pos] == 'R' && raw[pos + 1] == 'I' && raw[pos + 2] == 'F' && raw[pos + 3] == 'F'
               && raw[pos + 8] == 'W' && raw[pos + 9] == 'A' && raw[pos + 10] == 'V' && raw[pos + 11] == 'E')
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pos + 4));
            var end = size >= 4 && pos + 8L + size <= raw.Length ? pos + 8 + (int)size : raw.Length;
            var part = new Part();
            var hasFormat = false;
            var hasData = false;
            var packed = false;
            var p = pos + 12;
            while (p + 8 <= end)
            {
                var id = System.Text.Encoding.ASCII.GetString(raw, p, 4);
                var chunk = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(p + 4));
                var body = p + 8;
                var room = end - body;
                var length = chunk > room ? room : (int)chunk;
                if (id == "fmt " && length >= 16)
                {
                    part.Tag = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(body));
                    part.Channels = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(body + 2));
                    part.Rate = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(body + 4));
                    part.Bits = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(body + 14));
                    if (part.Tag == 0xFFFE) part.Tag = length >= 26 ? BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(body + 24)) : 1;
                    // UEFN waves carry tag 0xFFFF with a plain 16-byte format chunk. The 16-bit ones are stored delta-coded and split
                    // into byte planes (see UndoDeltaPlanes16); the others are passed through as PCM (32-bit as float)
                    packed = part.Tag == 0xFFFF && part.Bits == 16;
                    if (part.Tag == 0xFFFF) part.Tag = part.Bits == 32 ? 3 : 1;
                    hasFormat = true;
                }
                else if (id == "data")
                {
                    part.Data = raw.AsSpan(body, length).ToArray();
                    hasData = true;
                }
                p = body + length + (length & 1);
            }
            if (packed && hasData) part.Data = UndoDeltaPlanes16(part.Data, part.Channels);
            if (hasFormat && hasData) parts.Add(part);
            else failure += (failure.Length > 0 ? "; " : "") + "RIFF at " + pos + " has " + (hasFormat ? "" : "no fmt ") + (hasData ? "" : "no data");
            pos = end + (end & 1);
        }
        if (parts.Count == 0 && failure.Length == 0) failure = raw.Length >= 4 ? "does not start with RIFF/WAVE" : "too short";
        return parts;
    }
}
