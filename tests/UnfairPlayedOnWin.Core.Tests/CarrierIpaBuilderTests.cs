using System.IO.Compression;
using System.Text;

namespace UnfairPlayedOnWin.Core.Tests;

public sealed class CarrierIpaBuilderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BinaryManifestHandlesExtendedLengthsUnicodeAndExistingSinf(bool existingSinf)
    {
        var root = Path.Combine(Path.GetTempPath(), "unfairplayed-binary-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var template = Path.Combine(root, "template.ipa");
            var target = Path.Combine(root, "target.ipa");
            var output = Path.Combine(root, "output.ipa");
            var manifest = Convert.FromBase64String("YnBsaXN0MDDSAQIDBVlTaW5mUGF0aHNfEBRTaW5mUmVwbGljYXRpb25QYXRoc6EEXxATU0NfSW5mby9UYXJnZXQuc2luZq8QEAYGBgYGBgYGBgYGBgYGBgZvECcARgByAGEAbQBlAHcAbwByAGsAcwAvTi1lhwAuAGYAcgBhAG0AZQB3AG8AcgBrAC8AUwBDAF8ASQBuAGYAbwAvTi1lhwAuAHMAaQBuAGYIDRcuMEZZAAAAAAAAAQEAAAAAAAAABwAAAAAAAAAAAAAAAAAAAKo=");
            await CreateIpaAsync(template, "Carrier.app", entries => entries["Payload/Carrier.app/Info.plist"] = "<plist/>"u8.ToArray());
            await CreateIpaAsync(target, "Target.app", entries =>
            {
                entries["Payload/Target.app/Info.plist"] = "<plist/>"u8.ToArray();
                entries["Payload/Target.app/SC_Info/Manifest.plist"] = manifest;
                entries["Payload/Target.app/SC_Info/Target.sinf"] = [1, 2, 3];
                if (existingSinf)
                    entries["Payload/Target.app/Frameworks/中文.framework/SC_Info/中文.sinf"] = [8, 9];
                entries["Payload/Target.app/Watch/Watch.app/Watch"] = [4];
                entries["Payload/Target.app/PlugIns/Widget.appex/Widget"] = [5];
            });
            var result = await new CarrierIpaBuilder().BuildAsync(template, target, output, keepExtensions: false);
            Assert.Equal(existingSinf ? 0 : 1, result.ReplicatedSinfPaths);
            using var archive = ZipFile.OpenRead(output);
            Assert.NotNull(archive.GetEntry("Payload/Carrier.app/EmbeddedPayload/Target/Frameworks/中文.framework/SC_Info/中文.sinf"));
            Assert.DoesNotContain(archive.Entries, entry => entry.FullName.Contains("Watch/") || entry.FullName.Contains(".appex/"));
            Assert.Equal(archive.Entries.Count, archive.Entries.Select(entry => entry.FullName).Distinct().Count());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task CannotOverwriteInput()
    {
        await Assert.ThrowsAsync<CarrierBuildException>(() => new CarrierIpaBuilder().BuildAsync("template.ipa", "target.ipa", "target.ipa"));
    }

    [Fact]
    public async Task BuildAsync_EmbedsTargetAppAndCopiesSinfReplicationPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "unfairplayed-builder-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var template = Path.Combine(root, "template.ipa");
            var target = Path.Combine(root, "target.ipa");
            var output = Path.Combine(root, "output.ipa");

            await CreateIpaAsync(template, "Unfairplayed.app", entries =>
            {
                entries["Payload/Unfairplayed.app/Info.plist"] = Encoding.UTF8.GetBytes("<plist/>");
                entries["Payload/Unfairplayed.app/embedded.mobileprovision"] = new byte[] { 1, 2, 3 };
            });

            await CreateIpaAsync(target, "Target.app", entries =>
            {
                entries["Payload/Target.app/Info.plist"] = Encoding.UTF8.GetBytes("<plist/>");
                entries["Payload/Target.app/Target"] = new byte[] { 4, 5, 6 };
                entries["Payload/Target.app/SC_Info/Target.sinf"] = new byte[] { 7, 8, 9 };
                entries["Payload/Target.app/SC_Info/Manifest.plist"] = BuildXmlManifest();
            });

            var result = await new CarrierIpaBuilder().BuildAsync(template, target, output);

            Assert.Equal("Target", result.EmbeddedAppName);
            Assert.Equal(1, result.ReplicatedSinfPaths);
            using var archive = ZipFile.OpenRead(output);
            Assert.NotNull(archive.GetEntry("Payload/Unfairplayed.app/embedded.mobileprovision"));
            Assert.NotNull(archive.GetEntry("Payload/Unfairplayed.app/EmbeddedPayload/Target/Target"));
            Assert.NotNull(archive.GetEntry(
                "Payload/Unfairplayed.app/EmbeddedPayload/Target/Frameworks/Fw.framework/SC_Info/Fw.sinf"));
            Assert.Null(archive.GetEntry(
                "Payload/Unfairplayed.app/EmbeddedPayload/Target/Watch/Watch.app/SC_Info/Watch.sinf"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CreateIpaAsync(
        string path,
        string appName,
        Action<Dictionary<string, byte[]>> populate)
    {
        var entries = new Dictionary<string, byte[]>();
        populate(entries);
        await using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            var item = archive.CreateEntry(entry.Key);
            await using var destination = item.Open();
            await destination.WriteAsync(entry.Value);
        }
    }

    private static byte[] BuildXmlManifest() => Encoding.UTF8.GetBytes("""
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>SinfPaths</key>
  <array><string>SC_Info/Target.sinf</string></array>
  <key>SinfReplicationPaths</key>
  <array>
    <string>Frameworks/Fw.framework/SC_Info/Fw.sinf</string>
    <string>Watch/Watch.app/SC_Info/Watch.sinf</string>
  </array>
</dict>
</plist>
""");
}
