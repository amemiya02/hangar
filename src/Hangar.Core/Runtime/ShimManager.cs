using System.Reflection;
using System.Text;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;

namespace Hangar.Core.Runtime;

/// <summary>
/// Deploys native C++23 shim launchers (hangar-shim-cli.exe / hangar-shim-gui.exe)
/// alongside UTF-8 .shim manifests inside %LocalAppData%\Hangar\shims\ and syncs SQLite shim_registry.
/// </summary>
public sealed class ShimManager(
    HangarPaths paths,
    HangarRepository repository,
    string? customShimTemplatesDirectory = null)
{
    private const string CliTemplateName = "hangar-shim-cli.exe";
    private const string GuiTemplateName = "hangar-shim-gui.exe";
    private const string CliResourceName = "Hangar.Core.Shims.hangar-shim-cli.exe";
    private const string GuiResourceName = "Hangar.Core.Shims.hangar-shim-gui.exe";
    private const string SupersededSuffix = ".old-";

    public Task<ShimRegistrationRecord> CreateOrUpdateShimAsync(
        string installedPackageId,
        string appId,
        ShimDefinition definition,
        CancellationToken cancellationToken = default) =>
        CreateOrUpdateShimAsync(installedPackageId, appId, definition, targetBaseDirectoryOverride: null, cancellationToken);

    public async Task<ShimRegistrationRecord> CreateOrUpdateShimAsync(
        string installedPackageId,
        string appId,
        ShimDefinition definition,
        string? targetBaseDirectoryOverride,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installedPackageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        ArgumentNullException.ThrowIfNull(definition);

        paths.EnsureDirectoriesExist();
        string normalizedName = HangarPaths.NormalizeShimName(definition.Name);
        string sanitizedAppId = PackageKey.SanitizePortableAppId(appId);
        string cleanedRelTarget = definition.TargetRelativePath.Trim().Replace('/', '\\').TrimStart('\\');

        string shimExePath = paths.GetShimExePath(normalizedName);
        string shimManifestPath = paths.GetShimManifestPath(normalizedName);

        await DeployShimTemplateBinaryAsync(definition.Subsystem, shimExePath, cancellationToken);

        // Compute path from shims\ to target executable: stays relative ("..\apps\<id>\current\<target>")
        // under default layout and cleanly uses absolute paths across volumes (e.g. E:\Tools\pdf-x\pdf-x.exe).
        string targetBaseDir = string.IsNullOrWhiteSpace(targetBaseDirectoryOverride)
            ? paths.GetAppCurrentJunction(sanitizedAppId)
            : Path.GetFullPath(targetBaseDirectoryOverride);
        string fullTargetExe = Path.Combine(targetBaseDir, cleanedRelTarget);
        string manifestTargetPath = Path.GetRelativePath(paths.ShimsDirectory, fullTargetExe);

        var sb = new StringBuilder();
        sb.Append("path = ");
        sb.AppendLine(manifestTargetPath);
        if (!string.IsNullOrWhiteSpace(definition.DefaultArgs))
        {
            sb.Append("args = ");
            sb.AppendLine(definition.DefaultArgs.Trim());
        }

        await File.WriteAllTextAsync(
            shimManifestPath,
            sb.ToString(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            cancellationToken);

        var record = new ShimRegistrationRecord
        {
            ShimName = normalizedName,
            InstalledPackageId = installedPackageId,
            TargetRelativePath = cleanedRelTarget,
            DefaultArgs = string.IsNullOrWhiteSpace(definition.DefaultArgs) ? null : definition.DefaultArgs.Trim(),
            Subsystem = definition.Subsystem,
            ShimExePath = shimExePath,
            ShimManifestPath = shimManifestPath,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        await repository.UpsertShimAsync(record, cancellationToken);
        return record;
    }

    public async Task RemoveShimsForPackageAsync(
        string installedPackageId,
        CancellationToken cancellationToken = default)
    {
        var shims = await repository.GetShimsAsync(installedPackageId, cancellationToken);
        foreach (var shim in shims)
        {
            TryDeleteFile(shim.ShimExePath);
            DeleteSupersededBinaries(paths.GetShimExePath(shim.ShimName));
            TryDeleteFile(shim.ShimManifestPath);
            await repository.DeleteShimAsync(shim.ShimName, cancellationToken);
        }
    }

    public async Task RemoveShimAsync(string shimName, CancellationToken cancellationToken = default)
    {
        string normalized = HangarPaths.NormalizeShimName(shimName);
        TryDeleteFile(paths.GetShimExePath(normalized));
        TryDeleteFile(paths.GetShimManifestPath(normalized));
        await repository.DeleteShimAsync(normalized, cancellationToken);
    }

    private async Task DeployShimTemplateBinaryAsync(
        ShimSubsystem subsystem,
        string destinationExePath,
        CancellationToken cancellationToken)
    {
        string fileName = subsystem == ShimSubsystem.Gui ? GuiTemplateName : CliTemplateName;
        string resourceName = subsystem == ShimSubsystem.Gui ? GuiResourceName : CliResourceName;

        // 1. Check explicit template override directory or app base directory first.
        foreach (string candidateDir in GetTemplateSearchDirectories())
        {
            string candidate = Path.Combine(candidateDir, fileName);
            if (File.Exists(candidate))
            {
                byte[] bytes = await File.ReadAllBytesAsync(candidate, cancellationToken);
                await AtomicWriteBinaryAsync(destinationExePath, bytes, cancellationToken);
                return;
            }
        }

        // 2. Fallback to embedded C++23 compiled binary resource inside Hangar.Core.dll.
        var assembly = Assembly.GetExecutingAssembly();
        await using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is not null)
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, cancellationToken);
            await AtomicWriteBinaryAsync(destinationExePath, ms.ToArray(), cancellationToken);
            return;
        }

        throw new FileNotFoundException(
            $"Native C++23 shim template '{fileName}' was not found. Build src/Hangar.Shim first.",
            fileName);
    }

    private IEnumerable<string> GetTemplateSearchDirectories()
    {
        if (!string.IsNullOrWhiteSpace(customShimTemplatesDirectory))
        {
            yield return customShimTemplatesDirectory;
        }

        yield return Path.Combine(AppContext.BaseDirectory, "shims-templates");
        yield return AppContext.BaseDirectory;
    }

    private static async Task AtomicWriteBinaryAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        DeleteSupersededBinaries(path);

        // A shim stays mapped for as long as the app it launched runs, so an identical launcher must not be rewritten.
        if (File.Exists(path))
        {
            byte[] existing = await File.ReadAllBytesAsync(path, cancellationToken);
            if (existing.AsSpan().SequenceEqual(bytes))
            {
                return;
            }
        }

        string temp = path + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
            try
            {
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(path))
            {
                // Windows refuses to overwrite a running image but allows renaming it.
                string superseded = $"{path}{SupersededSuffix}{Guid.NewGuid():N}";
                File.Move(path, superseded);
                try
                {
                    File.Move(temp, path);
                }
                catch
                {
                    File.Move(superseded, path);
                    throw;
                }
            }
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    private static void DeleteSupersededBinaries(string path)
    {
        if (!Directory.Exists(Path.GetDirectoryName(path)))
        {
            return;
        }

        foreach (string superseded in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + SupersededSuffix + "*"))
        {
            TryDeleteFile(superseded);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore locked or already deleted files
        }
    }
}
