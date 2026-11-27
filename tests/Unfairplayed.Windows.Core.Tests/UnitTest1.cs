using System.IO.Compression;
using System.Security.Cryptography;
using Unfairplayed.Windows.Core;

namespace Unfairplayed.Windows.Core.Tests;

public sealed class IpaInspectorTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "Unfairplayed.Tests", Guid.NewGuid().ToString("N"));
    private readonly IpaInspector _inspector = new();

    [Fact]
    public async Task InspectAsync_ReturnsMainAppAndSha256()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "demo.ipa");
        CreateArchive(path, "Payload/Demo.app/Info.plist", [1, 2, 3]);

        var result = await _inspector.InspectAsync(path);

        Assert.Equal("Payload/Demo.app", result.MainAppBundlePath);
        Assert.Equal(new FileInfo(path).Length, result.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))), result.Sha256);
    }

    [Fact]
    public async Task InspectAsync_RejectsArchiveWithoutMainApp()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "no-app.ipa");
        CreateArchive(path, "Payload/Readme.txt", [1]);

        var error = await Assert.ThrowsAsync<IpaInspectionException>(() => _inspector.InspectAsync(path));

        Assert.Contains("Info.plist", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InspectAsync_RejectsUnsafeArchivePath()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "unsafe.ipa");
        CreateArchive(path, "Payload/../Outside.app/Info.plist", [1]);

        await Assert.ThrowsAsync<IpaInspectionException>(() => _inspector.InspectAsync(path));
    }

    [Fact]
    public async Task InspectAsync_RejectsMultipleTopLevelApps()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "multiple.ipa");
        using (var stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            AddEntry(archive, "Payload/One.app/Info.plist", [1]);
            AddEntry(archive, "Payload/Two.app/Info.plist", [2]);
        }

        var error = await Assert.ThrowsAsync<IpaInspectionException>(() => _inspector.InspectAsync(path));
        Assert.Contains("多个顶层 App", error.Message);
    }

    [Fact]
    public async Task InspectAsync_RejectsInvalidZip()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "bad.ipa");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);

        await Assert.ThrowsAsync<IpaInspectionException>(() => _inspector.InspectAsync(path));
    }

    [Fact]
    public async Task InspectAsync_RejectsNonIpaFile()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "demo.zip");
        await File.WriteAllBytesAsync(path, [1]);

        await Assert.ThrowsAsync<IpaInspectionException>(() => _inspector.InspectAsync(path));
    }

    private static void CreateArchive(string path, string entryName, byte[] content)
    {
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        AddEntry(archive, entryName, content);
    }

    private static void AddEntry(ZipArchive archive, string name, byte[] content)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
