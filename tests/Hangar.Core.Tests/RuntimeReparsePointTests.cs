using Hangar.Core.Runtime;

namespace Hangar.Core.Tests;

public sealed class RuntimeReparsePointTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-reparse-{Guid.NewGuid():N}");

    [Fact]
    public void JunctionThatWouldContainItselfIsRefused()
    {
        string dir = Path.Combine(_tempRoot, "app");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "app.exe"), "v1");

        Assert.Throws<IOException>(() => ReparsePointManager.CreateOrSwapJunction(Path.Combine(dir, "current"), dir));
        Assert.Throws<IOException>(() => ReparsePointManager.CreateOrSwapJunction(Path.Combine(dir, "a", "b"), dir));
        Assert.Throws<IOException>(() => ReparsePointManager.CreateOrSwapJunction(Path.Combine(dir, "self"), Path.Combine(dir, "self")));

        Assert.Equal(["app.exe"], Directory.EnumerateFileSystemEntries(dir).Select(p => Path.GetFileName(p)));
    }

    [Fact]
    public void LongPathTreeIsDeletedWithoutTouchingJunctionTargets()
    {
        string outside = Path.Combine(_tempRoot, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "mine");
        string root = Path.Combine(_tempRoot, "deep");
        string leaf = root;
        while (leaf.Length < 340)
        {
            leaf = Path.Combine(leaf, "node_modules_segment_for_length");
        }

        Directory.CreateDirectory(leaf);
        File.WriteAllText(Path.Combine(leaf, "index.js"), "x");
        string link = Path.Combine(leaf, "link");
        ReparsePointManager.CreateOrSwapJunction(link, outside);
        Assert.True(ReparsePointManager.IsReparsePoint(link));
        Assert.Equal(outside, ReparsePointManager.GetJunctionTarget(link));
        ReparsePointManager.CreateHardLink(Path.Combine(leaf, "hard.js"), Path.Combine(leaf, "index.js"));

        ReparsePointManager.SafeDeleteDirectory(root);

        Assert.False(Directory.Exists(root));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
    }

    public void Dispose()
    {
        try
        {
            ReparsePointManager.SafeDeleteDirectory(_tempRoot);
        }
        catch
        {
            // Best effort cleanup
        }
    }
}
