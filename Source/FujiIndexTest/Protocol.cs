using System.Buffers.Binary;

namespace FujiIndexTest;

// iMus03 Device Specification 20260701, pp. 7-8.
record Sample(uint Index, uint Adc1, uint Adc2, uint Page, int Block, int Slot);
record Packet(uint Page, string Endian, List<Sample> Samples, int Empty, int Initial);

static class Protocol
{
    public static Packet Decode(byte[] bytes, int length)
    {
        if (length != 1024 || bytes.Length < length)
            throw new InvalidDataException($"Short/invalid response: {length} bytes (expected 1024).");
        bool le;
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 0x10020000) le = true;
        else if (BinaryPrimitives.ReadUInt32BigEndian(bytes) == 0x10020000) le = false;
        else throw new InvalidDataException("Invalid packet header; retained in raw log.");
        uint U(int offset) => le ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
        if (U(8) is not (0xA5A5A5A5 or 0xA5A5FFFF))
            throw new InvalidDataException($"Unsupported packet marker=0x{U(8):X8}; page=0x{U(4):X8}; block0=0x{U(64):X8}; endian={(le ? "LE" : "BE")}. Raw response retained; not measurement data.");
        // A5A5FFFF means the WHOLE response has no buffered data (manual p.8).
        // Real firmware zero-fills the payload and also puts this sentinel in Page.
        // Those zeros are not block headers and must not be parsed as measurements.
        if (U(8) == 0xA5A5FFFF)
            return new(U(4), le ? "LE" : "BE", [], 45, 0);
        var samples = new List<Sample>();
        int empty = 0, initial = 0;
        // 64-byte header + 15 blocks. Each block: 16-byte header + THREE 16-byte samples.
        // Do not mistake block headers for sample indices.
        for (int block = 0; block < 15; block++)
        {
            int p = 64 + block * 64;
            if (U(p) != 0x00020000 || U(p + 8) is not (0x12345678 or 0xA5A5A5A5))
                throw new InvalidDataException($"Invalid block {block} at offset 0x{p:X3}: cmd=0x{U(p):X8}, marker=0x{U(p + 8):X8}, endian={(le ? "LE" : "BE")}.");
            for (int slot = 0; slot < 3; slot++)
            {
                int s = p + 16 + slot * 16;
                uint index = U(s), a = U(s + 4), b = U(s + 8);
                if (index == 0 && a == 0 && b == 0) { empty++; continue; }
                if (index == uint.MaxValue && a == uint.MaxValue && b == uint.MaxValue)
                { initial++; continue; }
                // The empty-block marker explicitly says these slots contain no buffered data.
                if (U(p + 8) == 0xA5A5A5A5) { empty++; continue; }
                samples.Add(new(index, a, b, U(p + 4), block, slot));
            }
        }
        return new(U(4), le ? "LE" : "BE", samples, empty, initial);
    }
}

sealed class IndexTracker
{
    public uint? Previous;
    public int Segment;
    public (string Status, long Delta) Next(uint value)
    {
        if (Previous is not uint old) { Previous = value; return ("first", 0); }
        uint delta = unchecked(value - old);
        Previous = value;
        if (delta == 0) return ("duplicate", 0);
        if (delta >= 0x80000000) { Segment++; return ("backward_or_reset", (long)value - old); }
        if (value < old) { Segment++; return ("wrap", delta); }
        return (delta == 1 ? "ok" : "gap", delta);
    }
}

record Channel(string Serial, int Id, string Label, double[] Coefficients)
{
    // Raw CSV keeps the 32-bit bit patterns. Fuji stores Adc*Raw as Int32 and
    // converts each signed value to double BEFORE subtracting (avoid Int32 overflow).
    public double Voltage(uint a, uint b) => ((double)unchecked((int)a) - unchecked((int)b)) * 4.0 / 4294967296.0;
    public double Mag(uint a, uint b)
    {
        double v = Voltage(a, b), result = 0;
        foreach (double c in Coefficients) result = result * v + c;
        return result;
    }
    public static List<Channel> Load(string directory)
    {
        var coefficients = new Dictionary<int, double[]>();
        foreach (string line in File.ReadLines(Path.Combine(directory, "sensitivity.csv")))
        {
            var c = line.Split(',');
            if (c.Length >= 8 && int.TryParse(c[0], out int id))
                coefficients[id] = c.Skip(1).Take(7).Select(s => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        }
        return File.ReadLines(Path.Combine(directory, "channels.csv")).Skip(1).Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(line => line.Split(',')).Select(c => new Channel(c[0], int.Parse(c[1]), c[2], coefficients[int.Parse(c[1])])).ToList();
    }
}
