using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace UnfairPlayedOnWin.Core;

internal static class PlistReader
{
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> StringArrays(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith("bplist00"u8))
            return ReadBinary(bytes);
        using var stream = new MemoryStream(bytes);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        var document = XDocument.Load(reader);
        var nodes = document.Root?.Element("dict")?.Elements().ToArray() ?? throw new InvalidDataException("Manifest plist 缺少 dict。");
        var result = new Dictionary<string, IReadOnlyList<string>>();
        for (var index = 0; index + 1 < nodes.Length; index += 2)
        {
            if (nodes[index].Name != "key")
                throw new InvalidDataException("Manifest plist key 无效。");
            if (nodes[index + 1].Name == "array")
                result[nodes[index].Value] = nodes[index + 1].Elements("string").Select(element => element.Value).ToArray();
        }
        return result;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> ReadBinary(byte[] bytes)
    {
        if (bytes.Length < 40)
            throw new InvalidDataException("Binary plist 被截断。");
        var trailer = bytes.Length - 32;
        var offsetSize = bytes[trailer + 6];
        var referenceSize = bytes[trailer + 7];
        var count = Number(trailer + 8, 8);
        var top = Number(trailer + 16, 8);
        var table = Number(trailer + 24, 8);
        if (offsetSize is < 1 or > 8 || referenceSize is < 1 or > 8 || count == 0 || count > (ulong)bytes.Length || top >= count ||
            table < 8 || table > (ulong)trailer || count > ((ulong)trailer - table) / offsetSize)
            throw new InvalidDataException("Binary plist offset table 无效。");
        var offsets = Enumerable.Range(0, (int)count).Select(index => checked((int)Number(checked((int)table + index * offsetSize), offsetSize))).ToArray();
        if (offsets.Any(offset => offset < 8 || offset >= (int)table))
            throw new InvalidDataException("Binary plist object offset 无效。");
        var root = offsets[(int)top];
        if (bytes[root] >> 4 != 13)
            throw new InvalidDataException("Manifest plist root 不是 dict。");
        var (length, start) = Length(root);
        Require(start, checked(length * referenceSize * 2), (int)table);
        var result = new Dictionary<string, IReadOnlyList<string>>();
        for (var index = 0; index < length; index++)
        {
            var key = ReadString(Reference(start + index * referenceSize));
            var value = Reference(start + (length + index) * referenceSize);
            if (bytes[value] >> 4 != 10)
                continue;
            var (arrayLength, arrayStart) = Length(value);
            Require(arrayStart, checked(arrayLength * referenceSize), (int)table);
            var strings = new List<string>();
            for (var item = 0; item < arrayLength; item++)
                strings.Add(ReadString(Reference(arrayStart + item * referenceSize)));
            result[key] = strings;
        }
        return result;

        ulong Number(int start, int size)
        {
            Require(start, size, bytes.Length);
            ulong value = 0;
            for (var index = 0; index < size; index++)
                value = (value << 8) | bytes[start + index];
            return value;
        }

        int Reference(int start)
        {
            var reference = Number(start, referenceSize);
            if (reference >= count)
                throw new InvalidDataException("Binary plist reference 越界。");
            return offsets[(int)reference];
        }

        (int Length, int Start) Length(int position)
        {
            var length = bytes[position] & 15;
            var start = position + 1;
            if (length != 15)
                return (length, start);
            Require(start, 1, (int)table);
            var marker = bytes[start];
            if (marker >> 4 != 1 || (marker & 15) > 3)
                throw new InvalidDataException("Binary plist length 无效。");
            var size = 1 << (marker & 15);
            var value = Number(start + 1, size);
            if (value > (ulong)bytes.Length)
                throw new InvalidDataException("Binary plist length 越界。");
            return ((int)value, start + 1 + size);
        }

        string ReadString(int position)
        {
            var type = bytes[position] >> 4;
            if (type is not (5 or 6))
                throw new InvalidDataException("Manifest plist array 不是 string array。");
            var (length, start) = Length(position);
            var size = checked(length * (type == 6 ? 2 : 1));
            Require(start, size, (int)table);
            return (type == 6 ? Encoding.BigEndianUnicode : Encoding.ASCII).GetString(bytes, start, size);
        }
    }

    private static void Require(int start, int length, int limit)
    {
        if (start < 0 || length < 0 || start > limit || length > limit - start)
            throw new InvalidDataException("Plist 数据范围无效。");
    }
}
