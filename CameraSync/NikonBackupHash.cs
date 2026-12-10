using System.Buffers.Binary;
using System.Security.Cryptography;

namespace CameraSync;

// ExifTool Nikon FileInfo tag 0x00b8, version 0100:
// MemoryCardNumber is uint16 at byte offset 4. Never modify the original file.
internal static class NikonBackupHash
{
    private const int MaxBytes = 128 * 1024 * 1024;

    public static string? Compute(string path, string extension)
    {
        if (!extension.Equals(".nef", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)) return null;
        using var stream = File.OpenRead(path);
        if (stream.Length < 8 || stream.Length > MaxBytes) return null;
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return Compute(bytes, extension);
    }

    internal static string? Compute(byte[] bytes, string extension)
    {
        if (bytes.Length < 8 || bytes.Length > MaxBytes) return null;
        try
        {
            int offset = FindCardNumber(bytes, extension);
            if (offset < 0) return null;
            // Hash the full original byte sequence except for this two-byte field.
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            sha.AppendData(bytes.AsSpan(0, offset));
            sha.AppendData(new byte[2]);
            sha.AppendData(bytes.AsSpan(offset + 2));
            return Convert.ToHexString(sha.GetHashAndReset());
        }
        catch (InvalidDataException) { return null; }
        catch (OverflowException) { return null; }
    }

    private static int FindCardNumber(byte[] data, string extension)
    {
        int start = 0, end = data.Length;
        if (extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            if (data[0] != 0xff || data[1] != 0xd8) return -1;
            int pos = 2;
            bool found = false;
            while (pos < end)
            {
                if (data[pos++] != 0xff) return -1;
                while (pos < end && data[pos] == 0xff) pos++;
                if (pos >= end) return -1;
                int marker = data[pos++];
                if (marker is 0xda or 0xd9) break;
                if (marker == 0x01 || marker is >= 0xd0 and <= 0xd7) continue;
                if (pos > end - 2) return -1;
                int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                if (length < 2 || length > end - pos) return -1;
                if (marker == 0xe1 && length >= 8 && data.AsSpan(pos + 2, 6).SequenceEqual("Exif\0\0"u8))
                {
                    if (found) return -1;
                    start = pos + 8;
                    // Keep parsing JPEG segments with the original file bound.
                    found = true;
                    int segmentEnd = pos + length;
                    return FindInTiff(data, start, segmentEnd);
                }
                pos += length;
            }
            return -1;
        }
        if (!extension.Equals(".nef", StringComparison.OrdinalIgnoreCase)) return -1;
        return FindInTiff(data, start, end);
    }

    private static int FindInTiff(byte[] data, int start, int end)
    {
        var tiff = new Tiff(data, start, end);
        var root = tiff.First;
        var make = tiff.Find(root, 0x010f);
        var model = tiff.Find(root, 0x0110);
        if (make.Type != 2 || model.Type != 2 ||
            !tiff.Bytes(make).SequenceEqual("NIKON CORPORATION\0"u8) ||
            !tiff.Bytes(model).SequenceEqual("NIKON Z 5\0"u8)) return -1;
        var exif = tiff.Find(root, 0x8769);
        if (exif.Type != 4 || exif.Count != 1) return -1;
        var note = tiff.Find(tiff.Offset(tiff.U32(exif.Position)), 0x927c);
        if (note.Type != 7 || note.Length < 18 ||
            !data.AsSpan(note.Position, 10).SequenceEqual("Nikon\0\u0002\u0011\0\0"u8)) return -1;
        var maker = new Tiff(data, note.Position + 10, checked(note.Position + note.Length));
        var info = maker.Find(maker.First, 0x00b8);
        if (info.Type != 7 || info.Length < 10 || !data.AsSpan(info.Position, 4).SequenceEqual("0100"u8)) return -1;
        int cardOffset = info.Position + 4;
        // Limit equivalence to the two observed slot values (0 and 1).
        if (maker.U16(cardOffset) > 1) return -1;
        return cardOffset;
    }

    private readonly record struct Entry(ushort Type, uint Count, int Position, int Length);
    private sealed class Tiff
    {
        private readonly byte[] data;
        private readonly int start, end;
        private readonly bool little;
        public int First { get; }

        public Tiff(byte[] data, int start, int end)
        {
            this.data = data; this.start = start; this.end = end;
            if (start < 0 || end > data.Length || end - start < 8) throw new InvalidDataException();
            little = data[start] == (byte)'I' && data[start + 1] == (byte)'I';
            if (!little && !(data[start] == (byte)'M' && data[start + 1] == (byte)'M')) throw new InvalidDataException();
            if (U16(start + 2) != 42) throw new InvalidDataException();
            First = Offset(U32(start + 4));
        }
        private void Check(int pos, int count)
        {
            if (pos < start || count < 0 || pos > end || count > end - pos) throw new InvalidDataException();
        }
        public ushort U16(int pos)
        {
            Check(pos, 2);
            return little ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos, 2)) :
                BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
        }
        public uint U32(int pos)
        {
            Check(pos, 4);
            return little ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4)) :
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
        }
        public int Offset(uint value)
        {
            int result = checked(start + (int)value);
            Check(result, 0);
            return result;
        }
        public ReadOnlySpan<byte> Bytes(Entry entry)
        {
            Check(entry.Position, entry.Length);
            return data.AsSpan(entry.Position, entry.Length);
        }
        public Entry Find(int ifd, ushort tag)
        {
            int count = U16(ifd);
            Check(ifd, checked(2 + count * 12 + 4));
            Entry? found = null;
            for (int i = 0; i < count; i++)
            {
                int pos = ifd + 2 + i * 12;
                if (U16(pos) != tag) continue;
                if (found.HasValue) throw new InvalidDataException();
                ushort type = U16(pos + 2);
                uint items = U32(pos + 4);
                int unit = type switch { 1 or 2 or 7 => 1, 4 => 4, _ => throw new InvalidDataException() };
                int length = checked((int)items * unit);
                int value = length <= 4 ? pos + 8 : Offset(U32(pos + 8));
                Check(value, length);
                found = new Entry(type, items, value, length);
            }
            return found ?? throw new InvalidDataException();
        }
    }
}
