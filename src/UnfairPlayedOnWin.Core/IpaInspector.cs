using System.IO.Compression;
using System.Security.Cryptography;

namespace UnfairPlayedOnWin.Core;

/// <summary>
/// Performs a non-extracting structural check of an IPA and fingerprints the original file.
/// It deliberately does not infer encryption state from the archive name.
/// </summary>
public sealed class IpaInspector
{
    public async Task<IpaInspectionResult> InspectAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        var file = new FileInfo(fullPath);
        if (!file.Exists)
        {
            throw new IpaInspectionException("找不到所选 IPA 文件。");
        }

        if (!string.Equals(file.Extension, ".ipa", StringComparison.OrdinalIgnoreCase))
        {
            throw new IpaInspectionException("所选文件扩展名不是 .ipa。");
        }

        if (file.Length == 0)
        {
            throw new IpaInspectionException("IPA 文件为空。");
        }

        string mainAppBundlePath;
        try
        {
            await using var archiveStream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);
            mainAppBundlePath = FindMainApp(archive);
        }
        catch (IpaInspectionException)
        {
            throw;
        }
        catch (InvalidDataException exception)
        {
            throw new IpaInspectionException("IPA 不是有效的 ZIP 归档，或归档目录已损坏。", exception);
        }
        catch (IOException exception)
        {
            throw new IpaInspectionException("读取 IPA 归档失败。", exception);
        }

        await using var hashStream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = await SHA256.HashDataAsync(hashStream, cancellationToken);

        return new IpaInspectionResult(
            fullPath,
            mainAppBundlePath,
            file.Length,
            Convert.ToHexString(digest));
    }

    private static string FindMainApp(ZipArchive archive)
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var appBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var appInfoPlists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Contains('\\') || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new IpaInspectionException($"IPA 包含反斜杠路径或符号链接：{entry.FullName}");
            var normalizedPath = entry.FullName.Replace('\\', '/');
            ValidateArchivePath(normalizedPath);

            if (!seenPaths.Add(normalizedPath))
            {
                throw new IpaInspectionException($"IPA 中存在重复路径：{normalizedPath}");
            }

            if (!normalizedPath.StartsWith("Payload/", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 ||
                !parts[0].Equals("Payload", StringComparison.Ordinal) ||
                !parts[1].EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            appBundles.Add(parts[1]);
            if (parts.Length == 3 &&
                parts[2].Equals("Info.plist", StringComparison.OrdinalIgnoreCase))
            {
                appInfoPlists.Add(parts[1]);
                if (entry.Length == 0)
                {
                    throw new IpaInspectionException($"主 App 的 Info.plist 为空：{parts[1]}");
                }
            }
        }

        var mainApps = appBundles.Intersect(appInfoPlists, StringComparer.OrdinalIgnoreCase).ToArray();
        if (mainApps.Length != 1)
        {
            throw new IpaInspectionException(
                mainApps.Length == 0
                    ? "IPA 中没有找到 Payload/<App>.app/Info.plist。"
                    : "IPA 中找到多个顶层 App，无法确定主 App。");
        }

        return $"Payload/{mainApps[0]}";
    }

    private static void ValidateArchivePath(string path)
    {
        if (path.Length == 0 ||
            path.StartsWith("/", StringComparison.Ordinal) ||
            path.Contains(':') ||
            path.Split('/').Any(part => part is "." or ".."))
        {
            throw new IpaInspectionException($"IPA 中包含不安全的归档路径：{path}");
        }
    }
}
