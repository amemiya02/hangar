using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Core.Security;

namespace Hangar.Providers.Portable;

/// <summary>
/// GitLab Releases API v4 client supporting gitlab.com and self-hosted GitLab instances
/// with persistent ETag / If-None-Match caching. Access tokens come from Windows Credential Manager and are sent as
/// "Authorization: Bearer" (dropped by HttpClient on redirects), only over https and only to the host they were stored for.
/// </summary>
public sealed class GitLabReleaseClient(
    HttpClient httpClient,
    HangarRepository repository,
    Func<string, string?> readSecret)
{
    private const string GitLabHost = "gitlab.com";

    public GitLabReleaseClient(HttpClient httpClient, HangarRepository repository, CredentialVaultService credentialVault)
        : this(httpClient, repository, credentialVault.ReadSecret)
    {
    }

    public static (string BaseUrl, string ProjectPath) ParseGitLabTarget(string repositoryOrUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryOrUrl);
        string input = repositoryOrUrl.Trim().TrimEnd('/');
        if (input.StartsWith("gitlab.com/", StringComparison.OrdinalIgnoreCase))
        {
            input = "https://" + input;
        }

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
                throw new ReleaseSourceException($"Unable to determine GitLab project path from '{repositoryOrUrl}'.");
            }

            return (baseUrl, projectPath);
        }

        return ("https://gitlab.com", input.Trim('/'));
    }

    /// <summary>
    /// Credential name whose token may be sent to <paramref name="baseUri"/>, or null when none may be.
    /// The generic GitLab token belongs to gitlab.com alone.
    /// </summary>
    public static string? ResolveTokenTarget(Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (baseUri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        string target = CredentialVaultService.GetTargetNameForProvider(baseUri.Host);
        bool isShared = target is CredentialVaultService.GitLabTargetName or CredentialVaultService.GitHubTargetName;
        return !isShared || string.Equals(baseUri.Host, GitLabHost, StringComparison.OrdinalIgnoreCase) ? target : null;
    }

    public async Task<ReleaseDescriptor> GetLatestReleaseAsync(
        string repositoryOrUrl,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, projectPath) = ParseGitLabTarget(repositoryOrUrl);
        string encodedProject = Uri.EscapeDataString(projectPath);
        string url = $"{baseUrl}/api/v4/projects/{encodedProject}/releases?per_page=10";
        string cacheKey = $"gitlab:{baseUrl.ToLowerInvariant()}:{projectPath.ToLowerInvariant()}:releases";

        var (json, fromCache) = await FetchWithETagAsync(url, cacheKey, baseUrl, $"releases of '{projectPath}'", cancellationToken);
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

        var (json, fromCache) = await FetchWithETagAsync(url, cacheKey, baseUrl, $"release '{tag.Trim()}' of '{projectPath}'", cancellationToken);
        var dto = JsonSerializer.Deserialize(json, ReleaseApiJsonContext.Default.GitLabReleaseDto)
                  ?? throw new InvalidDataException($"Empty GitLab release payload for '{projectPath}' tag '{tag}'.");
        return MapRelease(projectPath, dto, fromCache);
    }

    private async Task<(string Json, bool FromNotModifiedCache)> FetchWithETagAsync(
        string url,
        string cacheKey,
        string baseUrl,
        string description,
        CancellationToken cancellationToken)
    {
        var cached = await repository.GetETagCacheAsync(cacheKey, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);

        var baseUri = new Uri(baseUrl, UriKind.Absolute);
        string? token = ResolveTokenTarget(baseUri) is { } target ? readSecret(target) : null;
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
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

        if (!response.IsSuccessStatusCode)
        {
            throw CreateError(response.StatusCode, baseUri, description, hasToken: !string.IsNullOrWhiteSpace(token));
        }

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

    private static ReleaseSourceException CreateError(HttpStatusCode status, Uri baseUri, string description, bool hasToken)
    {
        string host = baseUri.Host;
        string message = status switch
        {
            HttpStatusCode.NotFound => $"{host} has no {description}, or they are private.",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => $"{host} denied access to the {description}.",
            HttpStatusCode.TooManyRequests => $"{host} is rate limiting requests. Try again later.",
            _ => $"{host} answered HTTP {(int)status} for the {description}."
        };

        if (status is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            message += baseUri.Scheme != Uri.UriSchemeHttps
                ? " Hangar sends access tokens only over https."
                : hasToken
                    ? $" Check the stored token: hangar token status {host}"
                    : $" If they need an access token, store one with: hangar token set {host}";
        }

        return new ReleaseSourceException(message, status);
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
