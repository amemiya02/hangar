using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Core.Security;

namespace Hangar.Providers.Portable;

/// <summary>
/// GitHub REST API v3 Release client with persistent HTTP ETag / If-None-Match caching
/// (304 Not Modified consumes ZERO rate-limit quota) and Windows Credential Manager PAT auth.
/// </summary>
public sealed class GitHubReleaseClient(
    HttpClient httpClient,
    HangarRepository repository,
    CredentialVaultService credentialVault)
{
    public static (string Owner, string Repo) ParseOwnerRepo(string repositoryOrUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryOrUrl);
        string input = repositoryOrUrl.Trim().TrimEnd('/');

        if (input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(input, UriKind.Absolute);
            string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2)
            {
                return (segments[0], StripGitSuffix(segments[1]));
            }
        }

        string[] parts = input.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2)
        {
            return (parts[0], StripGitSuffix(parts[1]));
        }

        throw new FormatException($"Expected GitHub repository as 'owner/repo' or GitHub URL, got '{repositoryOrUrl}'.");
    }

    public async Task<ReleaseDescriptor> GetLatestReleaseAsync(
        string repositoryOrUrl,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default)
    {
        var (owner, repo) = ParseOwnerRepo(repositoryOrUrl);
        string slug = $"{owner}/{repo}";

        if (!includePrerelease)
        {
            string url = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";
            string cacheKey = $"github:{slug.ToLowerInvariant()}:latest";
            var (json, fromCache) = await FetchWithETagAsync(url, cacheKey, cancellationToken);
            var dto = JsonSerializer.Deserialize(json, ReleaseApiJsonContext.Default.GitHubReleaseDto)
                      ?? throw new InvalidDataException($"Empty GitHub release payload for '{slug}'.");
            return MapRelease(slug, dto, fromCache);
        }
        else
        {
            string url = $"https://api.github.com/repos/{owner}/{repo}/releases?per_page=10";
            string cacheKey = $"github:{slug.ToLowerInvariant()}:releases";
            var (json, fromCache) = await FetchWithETagAsync(url, cacheKey, cancellationToken);
            var list = JsonSerializer.Deserialize(json, ReleaseApiJsonContext.Default.ListGitHubReleaseDto)
                       ?? throw new InvalidDataException($"Empty GitHub releases list for '{slug}'.");
            var first = list.FirstOrDefault(r => !r.Draft)
                        ?? throw new InvalidOperationException($"Repository '{slug}' has no published releases.");
            return MapRelease(slug, first, fromCache);
        }
    }

    public async Task<ReleaseDescriptor> GetReleaseByTagAsync(
        string repositoryOrUrl,
        string tag,
        CancellationToken cancellationToken = default)
    {
        var (owner, repo) = ParseOwnerRepo(repositoryOrUrl);
        string slug = $"{owner}/{repo}";
        string encodedTag = Uri.EscapeDataString(tag.Trim());
        string url = $"https://api.github.com/repos/{owner}/{repo}/releases/tags/{encodedTag}";
        string cacheKey = $"github:{slug.ToLowerInvariant()}:tag:{tag.Trim().ToLowerInvariant()}";

        var (json, fromCache) = await FetchWithETagAsync(url, cacheKey, cancellationToken);
        var dto = JsonSerializer.Deserialize(json, ReleaseApiJsonContext.Default.GitHubReleaseDto)
                  ?? throw new InvalidDataException($"Empty GitHub release payload for '{slug}' tag '{tag}'.");
        return MapRelease(slug, dto, fromCache);
    }

    public async Task<IReadOnlyList<PackageSearchResult>> SearchRepositoriesAsync(
        string query,
        int limit = 15,
        CancellationToken cancellationToken = default)
    {
        string url = $"https://api.github.com/search/repositories?q={Uri.EscapeDataString(query.Trim())}&per_page={Math.Clamp(limit, 1, 30)}";
        using var req = CreateRequest(url);
        using var resp = await httpClient.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();

        string json = await resp.Content.ReadAsStringAsync(cancellationToken);
        var searchDto = JsonSerializer.Deserialize(json, ReleaseApiJsonContext.Default.GitHubRepoSearchDto);
        if (searchDto?.Items is null)
        {
            return [];
        }

        return searchDto.Items.Select(item => new PackageSearchResult(
            Provider: PackageProviderKind.Portable,
            PackageId: item.FullName ?? string.Empty,
            DisplayName: item.Name ?? item.FullName ?? string.Empty,
            Source: "github",
            LatestVersion: null,
            Description: item.Description,
            HomepageUrl: item.HtmlUrl,
            Publisher: item.Owner?.Login)).ToList();
    }

    private async Task<(string Json, bool FromNotModifiedCache)> FetchWithETagAsync(
        string url,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        var cached = await repository.GetETagCacheAsync(cacheKey, cancellationToken);
        using var request = CreateRequest(url);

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

    private HttpRequestMessage CreateRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        // Read optional PAT exclusively from Windows Credential Manager (never plaintext config).
        string? token = credentialVault.ReadSecret(CredentialVaultService.GitHubTargetName);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        }

        return request;
    }

    private static ReleaseDescriptor MapRelease(string slug, GitHubReleaseDto dto, bool fromCache)
    {
        string tag = dto.TagName ?? "0.0.0";
        string version = tag.StartsWith('v') && tag.Length > 1 && char.IsDigit(tag[1]) ? tag[1..] : tag;

        var assets = (dto.Assets ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a.Name) && !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl))
            .Select(a => new ReleaseAsset(
                Name: a.Name!,
                DownloadUrl: a.BrowserDownloadUrl!,
                SizeBytes: a.Size,
                ContentType: a.ContentType,
                Digest: a.Digest))
            .ToList();

        return new ReleaseDescriptor(
            Repository: slug,
            TagName: tag,
            Version: version,
            Name: dto.Name,
            HtmlUrl: dto.HtmlUrl,
            IsPrerelease: dto.Prerelease,
            PublishedAtUtc: dto.PublishedAt,
            Assets: assets,
            Body: dto.Body,
            FromNotModifiedCache: fromCache);
    }

    private static string StripGitSuffix(string name) =>
        name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
}

public sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")] public string? TagName { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }
    [JsonPropertyName("assets")] public List<GitHubAssetDto>? Assets { get; set; }
}

public sealed class GitHubAssetDto
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("content_type")] public string? ContentType { get; set; }
    [JsonPropertyName("digest")] public string? Digest { get; set; }
}

public sealed class GitHubRepoSearchDto
{
    [JsonPropertyName("items")] public List<GitHubRepoItemDto>? Items { get; set; }
}

public sealed class GitHubRepoItemDto
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("full_name")] public string? FullName { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("owner")] public GitHubRepoOwnerDto? Owner { get; set; }
}

public sealed class GitHubRepoOwnerDto
{
    [JsonPropertyName("login")] public string? Login { get; set; }
}

public sealed class GitLabReleaseDto
{
    [JsonPropertyName("tag_name")] public string? TagName { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("released_at")] public DateTimeOffset? ReleasedAt { get; set; }
    [JsonPropertyName("_links")] public GitLabReleaseLinksDto? Links { get; set; }
    [JsonPropertyName("assets")] public GitLabAssetsDto? Assets { get; set; }
}

public sealed class GitLabReleaseLinksDto
{
    [JsonPropertyName("self")] public string? Self { get; set; }
}

public sealed class GitLabAssetsDto
{
    [JsonPropertyName("links")] public List<GitLabAssetLinkDto>? Links { get; set; }
}

public sealed class GitLabAssetLinkDto
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("direct_asset_url")] public string? DirectAssetUrl { get; set; }
    [JsonPropertyName("link_type")] public string? LinkType { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(List<GitHubReleaseDto>))]
[JsonSerializable(typeof(GitHubRepoSearchDto))]
[JsonSerializable(typeof(GitLabReleaseDto))]
[JsonSerializable(typeof(List<GitLabReleaseDto>))]
public sealed partial class ReleaseApiJsonContext : JsonSerializerContext;
