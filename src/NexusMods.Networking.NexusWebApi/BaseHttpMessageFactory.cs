using System.Net.Http.Headers;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Sdk;

namespace NexusMods.Networking.NexusWebApi;

/// <inheritdoc/>
public class BaseHttpMessageFactory : IHttpMessageFactory
{
    // https://help.nexusmods.com/article/114-api-acceptable-use-policy
    internal const string HeaderApplicationVersion = "Application-Version";
    internal const string HeaderApplicationName = "Application-Name";

    /// <inheritdoc/>
    public virtual ValueTask<HttpRequestMessage> Create(HttpMethod method, Uri uri)
    {
        var result = new HttpRequestMessage(method, uri);
        result.Headers.Add(HeaderApplicationName, ApplicationConstants.UserAgent.ApplicationName);
        result.Headers.Add(HeaderApplicationVersion, ApplicationConstants.UserAgent.ApplicationVersion);

        return ValueTask.FromResult(result);
    }

    /// <inheritdoc/>
    public virtual AuthenticationHeaderValue? GetAuthenticationHeaderValue() => null;

    /// <inheritdoc/>
    public virtual ValueTask<bool> IsAuthenticated() => ValueTask.FromResult(false);

    /// <summary>
    /// Afterburn: adds the current sign-in to a request just before it is sent (used for GraphQL), removing any it
    /// already carries. Adds nothing when signed out.
    /// </summary>
    public virtual ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = null;
        return ValueTask.CompletedTask;
    }
}
