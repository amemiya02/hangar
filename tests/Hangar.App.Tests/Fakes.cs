using System.Collections.Concurrent;
using System.Net;
using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Hangar.Core.Runtime;

namespace Hangar.App.Tests;

public class FakeProvider(PackageProviderKind kind) : IPackageProvider
{
    public bool Available { get; set; } = true;
    public string? Error { get; set; }
    public IReadOnlyList<PackageSearchResult> Found { get; set; } = [];
    public IReadOnlyList<PackageUpdateInfo> Updates { get; set; } = [];
    public IReadOnlyList<ProviderFailure> UpdateFailures { get; set; } = [];
    public Dictionary<string, InstalledPackageRecord> Installed { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Func<PackageInstallRequest, CancellationToken, Task<PackageOperationResult>>? OnInstall { get; set; }
    public Func<PackageUpgradeRequest, CancellationToken, Task<PackageOperationResult>>? OnUpgrade { get; set; }

    public ConcurrentQueue<PackageInstallRequest> InstallRequests { get; } = new();
    public ConcurrentQueue<PackageUpgradeRequest> UpgradeRequests { get; } = new();
    public ConcurrentQueue<PackageUninstallRequest> UninstallRequests { get; } = new();
    public int GetInstalledCalls { get; private set; }

    /// <summary>Threads on which the provider was called.</summary>
    public ConcurrentQueue<int> CallThreads { get; } = new();

    public PackageProviderKind Kind => kind;
    public string Name => $"Fake {kind}";
    public bool UnavailableIsFailure => kind == PackageProviderKind.WinGet;

    public void Install(string id, string version = "1.0") => Installed[id] = Record(kind, id, version);

    public static InstalledPackageRecord Record(PackageProviderKind kind, string id, string version = "1.0") => new()
    {
        Id = PackageKey.Create(kind, id, "main"),
        Provider = kind,
        PackageId = id,
        DisplayName = id,
        Source = "main",
        CurrentVersion = version
    };

    public static PackageUpdateInfo Update(PackageProviderKind kind, string id, bool pinned = false) =>
        new(kind, id, id, "main", "1.0", "2.0", pinned);

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(Available);

    public Task<IReadOnlyList<PackageSearchResult>> SearchAsync(string query, int limit = 25, CancellationToken cancellationToken = default) =>
        Answer(Found);

    public Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(CancellationToken cancellationToken = default)
    {
        GetInstalledCalls++;
        return Answer<InstalledPackageRecord>([.. Installed.Values]);
    }

    public Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(CancellationToken cancellationToken = default) => Answer(Updates);

    public async Task<ProviderUpdateCheck> CheckUpdatesDetailedAsync(CancellationToken cancellationToken = default) =>
        new(await CheckUpdatesAsync(cancellationToken), UpdateFailures);

    public Task<PackageOperationResult> InstallAsync(PackageInstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        CallThreads.Enqueue(Environment.CurrentManagedThreadId);
        InstallRequests.Enqueue(request);
        return OnInstall?.Invoke(request, cancellationToken) ?? Done(request.PackageId, "2.0");
    }

    public Task<PackageOperationResult> UpgradeAsync(PackageUpgradeRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        CallThreads.Enqueue(Environment.CurrentManagedThreadId);
        UpgradeRequests.Enqueue(request);
        return OnUpgrade?.Invoke(request, cancellationToken) ?? Done(request.PackageId, "2.0");
    }

    public Task<PackageOperationResult> UninstallAsync(PackageUninstallRequest request, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        CallThreads.Enqueue(Environment.CurrentManagedThreadId);
        UninstallRequests.Enqueue(request);
        Installed.Remove(request.PackageId);
        return Task.FromResult(new PackageOperationResult(true, request.PackageId, kind));
    }

    private Task<PackageOperationResult> Done(string id, string version)
    {
        Install(id, version);
        return Task.FromResult(new PackageOperationResult(true, id, kind, version));
    }

    private Task<IReadOnlyList<T>> Answer<T>(IReadOnlyList<T> items)
    {
        CallThreads.Enqueue(Environment.CurrentManagedThreadId);
        return Error is null ? Task.FromResult(items) : Task.FromException<IReadOnlyList<T>>(new InvalidOperationException(Error));
    }
}

public sealed class FakePortableProvider() : FakeProvider(PackageProviderKind.Portable), IPortableReleaseProvider
{
    public IReadOnlyList<string> AssetNames { get; set; } = ["tool-x86_64-pc-windows-msvc.zip", "tool-linux-x64.tar.gz"];

    public Task<ReleaseDescriptor> GetLatestReleaseAsync(string repositoryOrUrl, bool includePrerelease = false, CancellationToken cancellationToken = default)
    {
        CallThreads.Enqueue(Environment.CurrentManagedThreadId);
        return Error is null
            ? Task.FromResult(new ReleaseDescriptor(
                repositoryOrUrl, "v2.0", "2.0", null, null, false, null, [.. AssetNames.Select(n => new ReleaseAsset(n, $"https://example.com/{n}"))]))
            : Task.FromException<ReleaseDescriptor>(new HttpRequestException(Error));
    }

    public Task<ReleaseDescriptor> GetReleaseByTagAsync(string repositoryOrUrl, string tag, CancellationToken cancellationToken = default) =>
        GetLatestReleaseAsync(repositoryOrUrl, false, cancellationToken);

    public Task<PackageOperationResult> RollbackAsync(string appId, string targetVersion, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

/// <summary>Answers no unless told otherwise, and remembers which questions were asked.</summary>
public sealed class FakeDialogs : IDialogService
{
    public bool Answer { get; set; }
    public BatchElevationChoice ElevationChoice { get; set; } = BatchElevationChoice.ContinueStandard;
    public Action? OnAsked { get; set; }
    public List<string> Asked { get; } = [];
    public string LastDetails { get; private set; } = string.Empty;

    public Task<bool> ConfirmMotwRemovalAsync(string packageName, string? sourceDescription = null) => Ask("install", packageName);

    public Task<bool> ConfirmCloseLockingProcessesAsync(string appName, IReadOnlyList<string> processes) => Ask("close", appName);

    public Task<bool> ConfirmInteractiveWinGetRetryAsync(string packageName, string errorDetails) => Ask("retry", packageName);

    public Task<bool> ConfirmUninstallAsync(string packageName, string consequence)
    {
        LastDetails = consequence;
        return Ask("uninstall", packageName);
    }

    public Task<bool> ConfirmApplyPlanAsync(string changes, int removalCount)
    {
        LastDetails = changes;
        return Ask("apply", removalCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public Task<bool> ConfirmOverwriteAsync(string path, string consequence)
    {
        LastDetails = consequence;
        return Ask("overwrite", path);
    }

    public Task<BatchElevationChoice> ConfirmElevateForWinGetUpdatesAsync(int winGetUpdateCount)
    {
        Asked.Add($"elevate:{winGetUpdateCount}");
        return Task.FromResult(ElevationChoice);
    }

    private Task<bool> Ask(string question, string subject)
    {
        Asked.Add($"{question}:{subject}");
        OnAsked?.Invoke();
        return Task.FromResult(Answer);
    }
}

public sealed class FakeShell : IShellService
{
    public bool IsElevated { get; set; }
    public ElevationLaunchResult? LaunchResult { get; set; } = new(ElevationLaunchOutcome.Launched);
    public List<string> Restarts { get; } = [];
    public bool PathChanged { get; set; } = true;

    public ElevationLaunchResult? RestartAsAdministrator(string pageTag, bool autoUpgradeWinGet)
    {
        Restarts.Add($"{pageTag}:{autoUpgradeWinGet}");
        return LaunchResult;
    }

    public void RestartForSelfUpdate() => Restarts.Add("self-update");

    public bool EnsureShimsInUserPath() => PathChanged;
}

public sealed class FakeTokens : ITokenStore
{
    public Dictionary<string, string> Stored { get; } = [];
    public Exception? Error { get; set; }

    public bool Contains(string targetName) => Stored.ContainsKey(targetName);

    public void Store(string targetName, string token)
    {
        if (Error is not null)
        {
            throw Error;
        }

        Stored[targetName] = token;
    }

    public void Delete(string targetName) => Stored.Remove(targetName);
}

internal sealed class StubHttp : HttpMessageHandler
{
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Respond(request));
}
