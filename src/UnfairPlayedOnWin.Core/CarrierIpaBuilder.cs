using System.IO.Compression;

namespace UnfairPlayedOnWin.Core;

public sealed class CarrierIpaBuilder
{
    public Task<CarrierBuildResult> BuildAsync(string templateIpa, string targetIpa, string outputIpa,
        CancellationToken cancellationToken = default) =>
        BuildAsync(templateIpa, targetIpa, outputIpa, keepExtensions: true, cancellationToken);

    public async Task<CarrierBuildResult> BuildAsync(string templateIpa, string targetIpa, string outputIpa,
        bool keepExtensions, CancellationToken cancellationToken = default)
    {
        var templatePath = Path.GetFullPath(templateIpa);
        var targetPath = Path.GetFullPath(targetIpa);
        var outputPath = Path.GetFullPath(outputIpa);
        if (new[] { templatePath, targetPath }.Contains(outputPath, StringComparer.OrdinalIgnoreCase))
            throw new CarrierBuildException("输出不能覆盖模板或目标 IPA。");
        var inspector = new IpaInspector();
        var templateInfo = await inspector.InspectAsync(templatePath, cancellationToken);
        var targetInfo = await inspector.InspectAsync(targetPath, cancellationToken);
        var appName = Path.GetFileName(targetInfo.MainAppBundlePath)[..^4];
        var prefix = $"{templateInfo.MainAppBundlePath}/EmbeddedPayload/{appName}/";
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var temporaryPath = outputPath + ".tmp";
        try
        {
            var replicated = 0;
            using (var template = ZipFile.OpenRead(templatePath))
            using (var target = ZipFile.OpenRead(targetPath))
            {
                if (target.Entries.Any(entry => entry.FullName.StartsWith(targetInfo.MainAppBundlePath + "/EmbeddedPayload/", StringComparison.Ordinal)))
                    throw new CarrierBuildException("所选文件已经是 Carrier，请导入原始目标 IPA。");
                await using var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None,
                    1024 * 1024, FileOptions.Asynchronous);
                using var output = new ZipArchive(stream, ZipArchiveMode.Create);
                var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in template.Entries)
                {
                    if (entry.FullName.StartsWith(templateInfo.MainAppBundlePath + "/EmbeddedPayload/", StringComparison.Ordinal))
                        continue;
                    await CopyAsync(entry, entry.FullName);
                }
                foreach (var entry in target.Entries.Where(entry => entry.FullName.StartsWith(targetInfo.MainAppBundlePath + "/", StringComparison.Ordinal)))
                {
                    var relative = entry.FullName[(targetInfo.MainAppBundlePath.Length + 1)..];
                    if (Include(relative))
                        await CopyAsync(entry, prefix + relative);
                }
                var manifest = target.GetEntry(targetInfo.MainAppBundlePath + "/SC_Info/Manifest.plist");
                if (manifest is not null)
                {
                    await using var source = manifest.Open();
                    using var buffer = new MemoryStream();
                    await source.CopyToAsync(buffer, cancellationToken);
                    var arrays = PlistReader.StringArrays(buffer.ToArray());
                    if (arrays.TryGetValue("SinfPaths", out var sinfs) && sinfs.Count > 0 &&
                        arrays.TryGetValue("SinfReplicationPaths", out var paths))
                    {
                        ValidateRelative(sinfs[0]);
                        var mainSinf = target.GetEntry(targetInfo.MainAppBundlePath + "/" + sinfs[0])
                            ?? throw new CarrierBuildException("目标 IPA 缺少主 SINF：" + sinfs[0]);
                        foreach (var relative in paths.Distinct(StringComparer.OrdinalIgnoreCase))
                        {
                            ValidateRelative(relative);
                            if (Include(relative) && !written.Contains(prefix + relative))
                            {
                                await CopyAsync(mainSinf, prefix + relative);
                                replicated++;
                            }
                        }
                    }
                }

                async Task CopyAsync(ZipArchiveEntry entry, string destination)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!written.Add(destination))
                        throw new CarrierBuildException("输出路径重复：" + destination);
                    var clone = output.CreateEntry(destination, CompressionLevel.Optimal);
                    clone.ExternalAttributes = entry.ExternalAttributes;
                    await using var input = entry.Open();
                    await using var content = clone.Open();
                    await input.CopyToAsync(content, cancellationToken);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, outputPath, overwrite: true);
            return new CarrierBuildResult(outputPath, templateInfo.MainAppBundlePath, appName, replicated, new FileInfo(outputPath).Length);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }

        bool Include(string relative) => relative.Length > 0 &&
            !relative.StartsWith("Watch/", StringComparison.OrdinalIgnoreCase) &&
            (keepExtensions || !relative.Split('/').Any(part => part.EndsWith(".appex", StringComparison.OrdinalIgnoreCase)));
    }

    private static void ValidateRelative(string path)
    {
        if (path.Length == 0 || path.Contains('\\') || path.Contains(':') || path.StartsWith('/') ||
            path.Split('/').Any(part => part is "" or "." or ".."))
            throw new CarrierBuildException("SINF manifest 包含无效路径：" + path);
    }
}
