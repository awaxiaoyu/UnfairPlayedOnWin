using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace UnfairPlayedOnWin.Core;

public sealed class CarrierIpaBuilder
{
    public async Task<CarrierBuildResult> BuildAsync(
        string templateIpa,
        string targetIpa,
        string outputIpa,
        CancellationToken cancellationToken = default)
    {
        var templatePath = Path.GetFullPath(templateIpa);
        var targetPath = Path.GetFullPath(targetIpa);
        var outputPath = Path.GetFullPath(outputIpa);

        if (!File.Exists(templatePath))
        {
            throw new CarrierBuildException("找不到未签名 Carrier IPA 模板。");
        }

        if (!File.Exists(targetPath))
        {
            throw new CarrierBuildException("找不到待嵌入的目标 IPA。");
        }

        var templateAppPath = FindMainApp(templatePath);
        var targetAppPath = FindMainApp(targetPath);

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var temporaryPath = outputPath + ".tmp";
        if (File.Exists(temporaryPath))
        {
            File.Delete(temporaryPath);
        }

        try
        {
            int replicatedSinfs;
            await using (var outputStream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1024 * 1024,
                FileOptions.Asynchronous))
            using (var archive = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                replicatedSinfs = await WriteArchiveAsync(
                    archive,
                    templatePath,
                    templateAppPath,
                    targetPath,
                    targetAppPath,
                    cancellationToken);
            }

            File.Move(temporaryPath, outputPath, overwrite: true);
            var info = new FileInfo(outputPath);
            return new CarrierBuildResult(
                outputPath,
                MainAppBundlePath: templateAppPath,
                EmbeddedAppName: GetAppName(targetAppPath),
                ReplicatedSinfPaths: replicatedSinfs,
                info.Length);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static async Task<int> WriteArchiveAsync(
        ZipArchive output,
        string templatePath,
        string templateAppPath,
        string targetPath,
        string targetAppPath,
        CancellationToken cancellationToken)
    {
        var mainSinfPath = string.Empty;
        IReadOnlyList<string> replicationPaths = [];

        using (var templateStream = File.OpenRead(templatePath))
        using (var sourceArchive = new ZipArchive(templateStream, ZipArchiveMode.Read))
        {
            foreach (var entry in sourceArchive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateArchivePath(entry.FullName);
                var cloned = output.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                cloned.ExternalAttributes = entry.ExternalAttributes;
                await using var source = entry.Open();
                await using var destination = cloned.Open();
                await source.CopyToAsync(destination, cancellationToken);
            }
        }

        using (var targetStream = File.OpenRead(targetPath))
        using (var sourceArchive = new ZipArchive(targetStream, ZipArchiveMode.Read))
        {
            var entries = sourceArchive.Entries
                .Where(IsUnderApp)
                .OrderBy(entry => entry.FullName, StringComparer.Ordinal)
                .ToArray();

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = entry.FullName[targetAppPath.Length..].TrimStart('/');
                if (relativePath.Length == 0)
                {
                    continue;
                }

                var embeddedPath = $"{templateAppPath}/EmbeddedPayload/{GetAppName(targetAppPath)}/{relativePath}";
                var cloned = output.CreateEntry(embeddedPath, CompressionLevel.Optimal);
                cloned.ExternalAttributes = entry.ExternalAttributes;
                await using var source = entry.Open();
                await using var destination = cloned.Open();
                await source.CopyToAsync(destination, cancellationToken);
            }

            var manifestEntry = entries.FirstOrDefault(entry =>
                entry.FullName.EndsWith("/SC_Info/Manifest.plist", StringComparison.OrdinalIgnoreCase));
            if (manifestEntry is not null)
            {
                (mainSinfPath, replicationPaths) = ReadSinfManifest(manifestEntry);
            }

            if (!string.IsNullOrEmpty(mainSinfPath))
            {
                var mainRelative = NormalizeRelative(mainSinfPath);
                var mainEntry = entries.FirstOrDefault(entry =>
                    NormalizeRelative(entry.FullName[targetAppPath.Length..].TrimStart('/'))
                    .Equals(mainRelative, StringComparison.Ordinal));
                if (mainEntry is null)
                {
                    throw new CarrierBuildException($"目标 IPA 缺少主 SINF：{mainSinfPath}");
                }

                var sinfBytes = await ReadAllBytesAsync(mainEntry, cancellationToken);
                foreach (var replicationPath in replicationPaths.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var normalized = NormalizeRelative(replicationPath);
                    if (normalized.StartsWith("Watch/", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var destinationPath =
                        $"{templateAppPath}/EmbeddedPayload/{GetAppName(targetAppPath)}/{normalized}";
                    var cloned = output.CreateEntry(destinationPath, CompressionLevel.Optimal);
                    await using var destination = cloned.Open();
                    await destination.WriteAsync(sinfBytes, cancellationToken);
                }
            }
        }

        return replicationPaths.Count(path =>
            !NormalizeRelative(path).StartsWith("Watch/", StringComparison.OrdinalIgnoreCase));

        bool IsUnderApp(ZipArchiveEntry entry) =>
            entry.FullName.StartsWith(targetAppPath + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static (string MainSinf, IReadOnlyList<string> ReplicationPaths) ReadSinfManifest(
        ZipArchiveEntry manifestEntry)
    {
        using var stream = manifestEntry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (TryReadXmlPlistStringArray(bytes, "SinfPaths", out var xmlSinfPaths) &&
            xmlSinfPaths.Count > 0)
        {
            TryReadXmlPlistStringArray(bytes, "SinfReplicationPaths", out var xmlReplicationPaths);
            return (xmlSinfPaths[0], xmlReplicationPaths);
        }

        if (!TryReadBinaryPlistStringArray(bytes, "SinfPaths", out var sinfPaths) ||
            sinfPaths.Count == 0)
        {
            return (string.Empty, []);
        }

        TryReadBinaryPlistStringArray(bytes, "SinfReplicationPaths", out var replicationPaths);
        return (sinfPaths[0], replicationPaths);
    }

    private static bool TryReadXmlPlistStringArray(
        byte[] bytes,
        string key,
        out IReadOnlyList<string> values)
    {
        values = [];
        var text = Encoding.UTF8.GetString(bytes);
        var keyIndex = text.IndexOf($"<key>{key}</key>", StringComparison.Ordinal);
        if (keyIndex < 0)
        {
            return false;
        }

        var arrayStart = text.IndexOf("<array>", keyIndex + key.Length + 12, StringComparison.Ordinal);
        var arrayEnd = arrayStart < 0
            ? -1
            : text.IndexOf("</array>", arrayStart, StringComparison.Ordinal);
        if (arrayStart < 0 || arrayEnd < 0)
        {
            return false;
        }

        var result = new List<string>();
        var position = arrayStart + "<array>".Length;
        while (position < arrayEnd)
        {
            var start = text.IndexOf("<string>", position, StringComparison.Ordinal);
            if (start < 0 || start >= arrayEnd)
            {
                break;
            }

            var end = text.IndexOf("</string>", start, StringComparison.Ordinal);
            if (end < 0 || end >= arrayEnd)
            {
                break;
            }

            result.Add(System.Net.WebUtility.HtmlDecode(text[(start + "<string>".Length)..end]));
            position = end + "</string>".Length;
        }

        values = result;
        return true;
    }

    private static bool TryReadBinaryPlistStringArray(
        byte[] bytes,
        string key,
        out IReadOnlyList<string> values)
    {
        values = [];
        if (bytes.Length < 40 || Encoding.ASCII.GetString(bytes, 0, 8) != "bplist00")
        {
            return false;
        }

        var offsetSize = bytes[^1];
        var objectRefSize = bytes[^2];
        var objectCount = ReadSizedUInt64(bytes, (ulong)bytes.Length - 32UL + 12UL, 8);
        var topObject = ReadSizedUInt64(bytes, (ulong)bytes.Length - 32UL + 16UL, 8);
        var offsetTableOffset = ReadSizedUInt64(bytes, (ulong)bytes.Length - 32UL + 24UL, 8);
        if (offsetSize is < 1 or > 8 || objectRefSize is < 1 or > 8 || objectCount == 0 || topObject >= objectCount ||
            offsetTableOffset + objectCount * offsetSize > (ulong)bytes.Length)
        {
            return false;
        }

        if (bytes.Length < 40)
        {
            values = [];
            return false;
        }

        var offsets = new ulong[objectCount];
        for (var index = 0; index < offsets.Length; index++)
        {
            offsets[index] = ReadSizedUInt64(bytes, offsetTableOffset + (ulong)index * offsetSize, offsetSize);
        }

        var rootPosition = (int)offsets[topObject];
        if (rootPosition >= bytes.Length || (bytes[rootPosition] & 0xF0) != 0xD0)
        {
            return false;
        }

        var rootCountMarker = bytes[rootPosition] & 0x0F;
        ulong keyRefsStart = (ulong)rootPosition + 1UL;
        var rootCount = (int)rootCountMarker;
            if (rootCountMarker == 0x0F)
            {
                var integerMarker = bytes[keyRefsStart];
                if ((integerMarker & 0xF0) != 0x10)
                {
                    values = [];
                    return false;
                }

            var integerLength = 1 << (integerMarker & 0x0F);
            rootCount = (int)ReadSizedUInt64(bytes, keyRefsStart + 1UL, integerLength);
            keyRefsStart += 1UL + (ulong)integerLength;
        }

        var valueRefsStart = keyRefsStart + (ulong)rootCount * (ulong)objectRefSize;
        for (var index = 0; index < rootCount; index++)
        {
            var keyRef = (int)ReadSizedUInt64(bytes, keyRefsStart + (ulong)index * (ulong)objectRefSize, objectRefSize);
            var keyPosition = (int)offsets[keyRef];
            if (!TryReadAsciiString(bytes, keyPosition, out var currentKey) ||
                !string.Equals(currentKey, key, StringComparison.Ordinal))
            {
                continue;
            }

            var valueRef = (int)ReadSizedUInt64(bytes, valueRefsStart + (ulong)index * (ulong)objectRefSize, objectRefSize);
            return TryReadStringArray(bytes, offsets, objectRefSize, valueRef, out values);
        }

        values = [];
        return false;
    }

    private static bool TryReadStringArray(
        byte[] bytes,
        ulong[] offsets,
        int objectRefSize,
        int objectIndex,
        out IReadOnlyList<string> values)
    {
        values = [];
        if (objectIndex < 0 || objectIndex >= offsets.Length)
        {
            return false;
        }

        var position = (int)offsets[objectIndex];
        if (position >= bytes.Length || (bytes[position] & 0xF0) != 0xA0)
        {
            return false;
        }

        var count = bytes[position] & 0x0F;
        ulong refsStart = (ulong)position + 1UL;
        var result = new List<string>();
        for (var index = 0; index < count; index++)
        {
            var reference = (int)ReadSizedUInt64(bytes, refsStart + (ulong)index * (ulong)objectRefSize, objectRefSize);
            var referencePosition = (int)offsets[reference];
            if (!TryReadAsciiString(bytes, referencePosition, out var value))
            {
                return false;
            }

            result.Add(value);
        }

        values = result;
        return true;
    }

    private static bool TryReadAsciiString(byte[] bytes, int position, out string value)
    {
        value = string.Empty;
        if (position >= bytes.Length || (bytes[position] & 0xF0) != 0x50)
        {
            return false;
        }

        var length = bytes[position] & 0x0F;
        var start = position + 1;
        if (length == 0x0F)
        {
            var markerPosition = start;
            if ((bytes[markerPosition] & 0xF0) != 0x10)
            {
                return false;
            }

            var integerLength = 1 << (bytes[markerPosition] & 0x0F);
            start = markerPosition + 1 + integerLength;
        }

        if (start > bytes.Length || start + length > bytes.Length)
        {
            return false;
        }

        value = Encoding.UTF8.GetString(bytes, start, length);
        return true;
    }

    private static async Task<byte[]> ReadAllBytesAsync(
        ZipArchiveEntry entry,
        CancellationToken cancellationToken)
    {
        await using var stream = entry.Open();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    private static string FindMainApp(string path)
    {
        using var stream = File.OpenRead(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var appBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var infoPlists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            ValidateArchivePath(entry.FullName);
            var parts = entry.FullName.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 ||
                !parts[0].Equals("Payload", StringComparison.Ordinal) ||
                !parts[1].EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            appBundles.Add($"Payload/{parts[1]}");
            if (parts.Length == 3 && parts[2].Equals("Info.plist", StringComparison.OrdinalIgnoreCase))
            {
                infoPlists.Add($"Payload/{parts[1]}");
            }
        }

        var candidates = appBundles.Intersect(infoPlists, StringComparer.OrdinalIgnoreCase).ToArray();
        if (candidates.Length != 1)
        {
            throw new CarrierBuildException(
                candidates.Length == 0
                    ? "IPA 中没有找到 Payload/<App>.app/Info.plist。"
                    : "IPA 中找到多个顶层 App，无法确定主 App。");
        }

        return candidates[0];
    }

    private static string GetAppName(string appPath) =>
        appPath[(appPath.LastIndexOf('/') + 1)..].Replace(".app", "", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeRelative(string path) => path.Replace('\\', '/').TrimStart('/');

    private static void ValidateArchivePath(string path)
    {
        if (path.Length == 0 ||
            path.StartsWith('/') ||
            path.Contains(':') ||
            path.Split('/').Any(part => part is "." or ".."))
        {
            throw new CarrierBuildException($"IPA 中包含不安全的归档路径：{path}");
        }
    }

    private static ulong ReadBigEndianUInt64(byte[] bytes, long position)
    {
        Span<byte> buffer = stackalloc byte[8];
        for (var index = 0; index < buffer.Length; index++)
        {
            buffer[index] = bytes[position + index];
        }

        return BinaryPrimitives.ReadUInt64BigEndian(buffer);
    }

    private static ulong ReadSizedUInt64(byte[] bytes, ulong position, int size)
    {
        ulong value = 0;
        for (var index = 0; index < size; index++)
        {
            value = (value << 8) | bytes[(int)position + index];
        }

        return value;
    }
}
