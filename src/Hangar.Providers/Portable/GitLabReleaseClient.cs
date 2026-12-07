using System.Net;
using System.Text.Json;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Core.Security;

namespace Hangar.Providers.Portable;

/// <summary>
/// GitLab Releases API v4 client supporting gitlab.com and self-hosted GitLab instances
/// with persistent ETag / If-None-Match caching and Windows Credential Manager PRIVATE-TOKEN auth.
/// </summary>
public sealed class GitLabReleaseClient(
    HttpClient httpClient,
    HangarRepository repository,
    CredentialVaultService credentialVault)
{
    public static (string BaseUrl, string ProjectPath) ParseGitLabTarget(string repositoryOrUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryOrUrl);
        string input = repositoryOrUrl.Trim().TrimEnd('/');

        if (input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(input, UriKind.Absolute);
            string baseUrl = $"{uri.Scheme}://{uri.Authority}";
            string projectPath = uri.AbsolutePath.Trim('/');
            int dashIdx = projectPath.IndexOf("/-/", StringComparison.Ordinal);
            if (dashIdx > 0)
            {
                projectPath = projectPath[..dashIdx];
            }

            if (projectPath.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            {
                projectPath = projectPath[..^4];
            }

            if (string.IsNullOrWhiteSpace(projectPath))
            {
                throw new FormatException($"Unable to determine GitLab project path from '{repositoryOrUrl}'.");
            }

            return (baseUrl, projectPath);
        }

        return ("https://gitlab.com", input.Trim('/'));
    }

    public async Task<ReleaseDescriptor> GetLatestReleaseAsync(
        string repositoryOrUrl,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, projectPath) = ParseGitLabTarget(repositoryOrUrl);
        string encodedProject = Uri.EscapeDataString(projectPath);
        string url = $"{baseUrl}/api/v4/projects/{encodedProject}/releases?per_page=10";
        string cacheKey = $"gitlab:{baseUrl.ToLowerInvariant()}:{projectPath.ToLowerInvariant()}:releases";

        var (json, fromCache) = await FetchWithETagAsync(url, cacheKey, baseUrl, cancellationToken);
        var releases = JsonSerializer.Deserialize(json, ReleaseApiJsonContext.Default.ListGitLabReleaseDto)
                       ?? throw new InvalidDataException($"Empty GitLab release list for '{projectPath}'.");

        var latest = releases.FirstOrDefault()
                     ?? throw new InvalidOperationException($"GitLab project '{projectPath}' has no published releases.");
        return MapRelease(projectPath, latest, fromCache);
    }

    public async Task<ReleaseDescriptor> GetReleaseByTagAsync(
        string repositoryOrUrl,
        string tag,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, projectPath) = ParseGitLabTarget(repositoryOrUrl);
        string encodedProject = Uri.EscapeDataString(projectPath);
        string encodedTag = Uri.EscapeDataString(tag.Trim());
        string url = $"{baseUrl}/api/v4/projects/{encodedProject}/releases/{encodedTag}";
        string cacheKey = $"gitlab:{baseUrl.ToLowerInvariant()}:{projectPath.ToLowerInvariant()}:tag:{tag.Trim().ToLowerInvariant()}";

        var (json, fromCache) = await FetchWithETagAsync(url, cacheKey, baseUrl, cancellationToken);
        var dto = JsonSerializer.Deserialize(json, ReleaseApiJsonContext.Default.GitLabReleaseDto)
                  ?? throw new InvalidDataException($"Empty GitLab release payload for '{projectPath}' tag '{tag}'.");
        return MapRelease(projectPath, dto, fromCache);
    }

    private async Task<(string Json, bool FromNotModifiedCache)> FetchWithETagAsync(
        string url,
        string cacheKey,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        var cached = await repository.GetETagCacheAsync(cacheKey, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        string host = new Uri(baseUrl, UriKind.Absolute).Host;
        string? token = credentialVault.ReadSecret(CredentialVaultService.GetTargetNameForProvider(host))
                        ?? credentialVault.ReadSecret(CredentialVaultService.GitLabTargetName);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", token.Trim());
        }

        if (cached is not null && !string.IsNullOrWhiteSpace(cached.ETag))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
        {
            await repository.TouchETagCacheAsync(cacheKey, DateTimeOffset.UtcNow, cancellationToken);
            return (cached.ResponseJson, true);
        }

        response.EnsureSuccessStatusCode();
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        string? etag = response.Headers.ETag?.ToString();

        if (!string.IsNullOrWhiteSpace(etag))
        {
            await repository.UpsertETagCacheAsync(new ETagCacheEntry
            {
                CacheKey = cacheKey,
                ETag = etag,
                ResponseJson = body,
                LastCheckedUtc = DateTimeOffset.UtcNow,
                LastModifiedUtc = response.Content.Headers.LastModified
            }, cancellationToken);
        }

        return (body, false);
    }

    private static ReleaseDescriptor MapRelease(string projectPath, GitLabReleaseDto dto, bool fromCache)
    {
        string tag = dto.TagName ?? "0.0.0";
        string version = tag.StartsWith('v') && tag.Length > 1 && char.IsDigit(tag[1]) ? tag[1..] : tag;

        var assets = (dto.Assets?.Links ?? [])
            .Select(l =>
            {
                string? dlUrl = !string.IsNullOrWhiteSpace(l.DirectAssetUrl) ? l.DirectAssetUrl : l.Url;
                string name = !string.IsNullOrWhiteSpace(l.Name)
                    ? l.Name!
                    : (Uri.TryCreate(dlUrl, UriKind.Absolute, out var u) ? Path.GetFileName(u.AbsolutePath) : "asset");
                return (Name: name, Url: dlUrl);
            })
            .Where(a => !string.IsNullOrWhiteSpace(a.Url))
            .Select(a => new ReleaseAsset(a.Name, a.Url!))
            .ToList();

        return new ReleaseDescriptor(
            Repository: projectPath,
            TagName: tag,
            Version: version,
            Name: dto.Name,
            HtmlUrl: dto.Links?.Self,
            IsPrerelease: false,
            PublishedAtUtc: dto.ReleasedAt,
            Assets: assets,
            Body: dto.Description,
            FromNotModifiedCache: fromCache);
    }
}
