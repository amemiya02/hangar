using System.Net;

namespace Hangar.Providers.Portable;

/// <summary>
/// A release lookup failed for a reason the user can act on; <see cref="Exception.Message"/> is written for them.
/// <see cref="HttpRequestException.StatusCode"/> is null when no request was sent (invalid repository).
/// </summary>
public sealed class ReleaseSourceException : HttpRequestException
{
    public ReleaseSourceException(string message, HttpStatusCode? statusCode = null)
        : base(message, inner: null, statusCode)
    {
    }
}
