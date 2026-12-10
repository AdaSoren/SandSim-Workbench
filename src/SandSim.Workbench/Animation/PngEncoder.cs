using System;
using System.IO;
using System.IO.Compression;

namespace SandSim.Workbench.Animation;

/// <summary>
/// RGBA8 PNG encoder for exported frames (BCL only). Same format as the runner's PngWriter, with a selectable
/// compression level and the Sub filter (smaller files for UI-like images, still fast).
/// </summary>
public static class PngEncoder
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static void Write(string path, ReadOnlySpan<byte> rgba, int width, int height, CompressionLevel level = CompressionLevel.Fastest)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        Write(fs, rgba, width, height, level);
    }

    public static void Write(Stream output, ReadOnlySpan<byte> rgba, int width, int height, CompressionLevel level = CompressionLevel.Fastest)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (rgba.Length < width * height * 4) throw new ArgumentException("Pixel buffer too small.", nameof(rgba));
        output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, (uint)width);
        WriteBE(ihdr, 4, (uint)height);
        ihdr[8] = 8; ihdr[9] = 6; // 8-bit RGBA
        WriteChunk(output, "IHDR", ihdr);
        using var raw = new MemoryStream(width * height + height);
        using (var z = new ZLibStream(raw, level, leaveOpen: true))
        {
            int stride = width * 4;
            var line = new byte[stride + 1];
            for (int y = 0; y < height; y++)
            {
                var row = rgba.Slice(y * stride, stride);
                line[0] = 1; // Sub
                for (int i = 0; i < stride; i++)
                    line[i + 1] = (byte)(row[i] - (i >= 4 ? row[i - 4] : 0));
                z.Write(line);
            }
        }
        WriteChunk(output, "IDAT", raw.GetBuffer().AsSpan(0, (int)raw.Length));
        WriteChunk(output, "IEND", ReadOnlySpan<byte>.Empty);
    }

    private static void WriteChunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        var len = new byte[4];
        WriteBE(len, 0, (uint)data.Length);
        s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        uint crc = Update(0xFFFFFFFFu, t);
        crc = Update(crc, data);
        var c = new byte[4];
        WriteBE(c, 0, crc ^ 0xFFFFFFFFu);
        s.Write(c);
    }

    private static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static void WriteBE(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
