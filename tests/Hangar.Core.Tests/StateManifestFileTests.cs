using Hangar.Core.Declarative;

namespace Hangar.Core.Tests;

public sealed class StateManifestFileTests : IDisposable
{
    private const string HandWritten =
        """
        # my workstation
        [settings]
        require_checksum_verification = true
        max_concurrency = 2

        [[winget]]
        id = "Old.App"
        override_args = "/quiet"

        [[dsc]]
        name = "baseline"
        configuration_file = "configs/base.dsc.yaml"
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"hangar-manifest-test-{Guid.NewGuid():N}");
    private readonly string _manifestPath;

    public StateManifestFileTests()
    {
        Directory.CreateDirectory(_dir);
        _manifestPath = Path.Combine(_dir, "hangar.toml");
    }

    [Fact]
    public async Task ExportOverHandWrittenManifestKeepsSettingsAndDscAndBacksUpTheOriginal()
    {
        await File.WriteAllTextAsync(_manifestPath, HandWritten);

        await HangarTomlSerializer.WriteFileAsync(_manifestPath, Export("New.App"));

        var written = await HangarTomlSerializer.ParseFileAsync(_manifestPath);
        Assert.True(written.Settings.RequireChecksumVerification);
        Assert.Equal(2, written.Settings.MaxConcurrency);
        Assert.Equal("configs/base.dsc.yaml", Assert.Single(written.Dsc).ConfigurationFile);
        Assert.Equal("New.App", Assert.Single(written.WinGet).Id);
        Assert.Equal(HandWritten, await File.ReadAllTextAsync(_manifestPath + ".bak"));
        Assert.Equal(["hangar.toml", "hangar.toml.bak"], FileNames());
    }

    [Fact]
    public async Task RepeatedExportNeverReplacesTheFirstBackupAndSkipsUnchangedContent()
    {
        await File.WriteAllTextAsync(_manifestPath, HandWritten);
        await HangarTomlSerializer.WriteFileAsync(_manifestPath, Export("New.App"));
        await HangarTomlSerializer.WriteFileAsync(_manifestPath, Export("New.App"));
        Assert.Equal(2, FileNames().Length);

        string secondVersion = await File.ReadAllTextAsync(_manifestPath);
        await HangarTomlSerializer.WriteFileAsync(_manifestPath, Export("Newer.App"));

        Assert.Equal(HandWritten, await File.ReadAllTextAsync(_manifestPath + ".bak"));
        string extraBackup = Assert.Single(FileNames(), n => n is not ("hangar.toml" or "hangar.toml.bak"));
        Assert.EndsWith(".bak", extraBackup, StringComparison.Ordinal);
        Assert.Equal(secondVersion, await File.ReadAllTextAsync(Path.Combine(_dir, extraBackup)));
    }

    [Theory]
    [InlineData("[settings\nbroken")]
    [InlineData("schema_version = 99")]
    public async Task ManifestThatCannotBeReadIsNotOverwritten(string content)
    {
        await File.WriteAllTextAsync(_manifestPath, content);

        var ex = await Assert.ThrowsAsync<FormatException>(() => HangarTomlSerializer.WriteFileAsync(_manifestPath, Export("New.App")));

        Assert.Contains(_manifestPath, ex.Message, StringComparison.Ordinal);
        Assert.Equal(content, await File.ReadAllTextAsync(_manifestPath));
        Assert.Equal(["hangar.toml"], FileNames());
    }

    [Fact]
    public async Task SettingsAndDscGivenByTheCallerWinOverTheExistingFile()
    {
        await File.WriteAllTextAsync(_manifestPath, HandWritten);

        await HangarTomlSerializer.WriteFileAsync(_manifestPath, Export("New.App") with
        {
            Settings = new HangarManifestSettings { MaxConcurrency = 8 },
            Dsc = [new DscConfigurationEntry { Name = "other", ConfigurationFile = "other.yaml" }]
        });

        var written = await HangarTomlSerializer.ParseFileAsync(_manifestPath);
        Assert.Equal(8, written.Settings.MaxConcurrency);
        Assert.False(written.Settings.RequireChecksumVerification);
        Assert.Equal("other", Assert.Single(written.Dsc).Name);
    }

    [Fact]
    public async Task ExportThroughASymbolicLinkUpdatesTheLinkedFile()
    {
        string realDir = Path.Combine(_dir, "dotfiles");
        Directory.CreateDirectory(realDir);
        string realPath = Path.Combine(realDir, "hangar.toml");
        await File.WriteAllTextAsync(realPath, HandWritten);
        try
        {
            File.CreateSymbolicLink(_manifestPath, realPath);
        }
        catch (IOException)
        {
            return; // Creating links needs Developer Mode or elevation.
        }

        await HangarTomlSerializer.WriteFileAsync(_manifestPath, Export("New.App"));

        Assert.Equal(realPath, new FileInfo(_manifestPath).LinkTarget);
        Assert.Contains("New.App", await File.ReadAllTextAsync(realPath), StringComparison.Ordinal);
        Assert.Equal(HandWritten, await File.ReadAllTextAsync(realPath + ".bak"));
    }

    [Fact]
    public async Task ParsedFileRemembersItsDirectory()
    {
        await File.WriteAllTextAsync(_manifestPath, HandWritten);

        Assert.Equal(_dir, (await HangarTomlSerializer.ParseFileAsync(_manifestPath)).BaseDirectory);
    }

    private static HangarManifest Export(string wingetId) => new()
    {
        MachineName = "PC",
        WinGet = [new WinGetManifestPackage { Id = wingetId }]
    };

    private string[] FileNames() =>
        Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray();

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
