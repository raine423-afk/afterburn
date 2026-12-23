using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.NexusWebApi;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Afterburn: signs every GraphQL request just before it is sent, with the sign-in as it is at that moment. The
/// header used to be set once when the client was created, so an expired or signed-out session kept sending it.
/// </summary>
public sealed class NexusAuthenticationHandler(IServiceProvider serviceProvider) : DelegatingHandler
{
    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Resolved per request (not in the constructor) so it is the factory in use right now.
        var factory = serviceProvider.GetRequiredService<IHttpMessageFactory>();
        await factory.AuthenticateAsync(request, cancellationToken);
        return await base.SendAsync(request, cancellationToken);
    }
}
