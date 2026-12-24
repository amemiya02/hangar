using Hangar.App.Services;

namespace Hangar.App.Tests;

public sealed class ErrorLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hangar-app-test-{Guid.NewGuid():N}");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ErrorsAreLoggedInTheRoot()
    {
        string? path = ErrorLog.Write(_root, "first");
        ErrorLog.Write(_root, "second");

        Assert.Equal(Path.Combine(_root, "logs", "ui-unhandled.log"), path);
        string log = File.ReadAllText(path!);
        Assert.Contains("first", log, StringComparison.Ordinal);
        Assert.Contains("second", log, StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorsAreLoggedInTheTempFolderWhenTheRootIsUnavailable()
    {
        Directory.CreateDirectory(_root);
        string notAFolder = Path.Combine(_root, "file");
        File.WriteAllText(notAFolder, string.Empty);
        string marker = Guid.NewGuid().ToString("N");

        string? path = ErrorLog.Write(notAFolder, marker);

        Assert.NotNull(path);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), Path.GetDirectoryName(path), ignoreCase: true);
        Assert.Contains(marker, File.ReadAllText(path), StringComparison.Ordinal);
    }
}
