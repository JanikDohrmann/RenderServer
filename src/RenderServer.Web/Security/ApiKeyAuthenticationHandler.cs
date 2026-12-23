using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;

namespace RenderServer.Web.Security;

public static class AuthSchemes
{
    public const string DashboardCookie = "DashboardCookie";
    public const string ApiKey = "ApiKey";
    public const string NodeToken = "NodeToken";
}

public static class AuthPolicies
{
    public const string ApiKeyOnly = "ApiKeyOnly";
    public const string DashboardOnly = "DashboardOnly";
    public const string NodeOnly = "NodeOnly";
}

public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ISecretStore secretStore)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string HeaderName = "X-Api-Key";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HeaderName, out var values))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var rawKey = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return Task.FromResult(AuthenticateResult.Fail("Leerer API-Key."));
        }

        var (isValid, keyId, clientName) = secretStore.ValidateApiKey(rawKey);
        if (!isValid || keyId is null)
        {
            return Task.FromResult(AuthenticateResult.Fail("Ungültiger oder widerrufener API-Key."));
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, keyId),
            new Claim(ClaimTypes.Name, clientName ?? "ApiClient"),
            new Claim("auth_scheme", AuthSchemes.ApiKey)
        };

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

public sealed class NodeTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ISecretStore secretStore)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string HeaderName = "X-Node-Token";
    public const string NodeIdClaimType = "node_id";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HeaderName, out var values))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var rawToken = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return Task.FromResult(AuthenticateResult.Fail("Leeres Node-Token."));
        }

        var (isValid, tokenId, nodeId, nodeName) = secretStore.ValidateNodeToken(rawToken);
        if (!isValid || tokenId is null || nodeId == Guid.Empty)
        {
            return Task.FromResult(AuthenticateResult.Fail("Ungültiges oder widerrufenes Node-Token."));
        }

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, tokenId),
            new Claim(NodeIdClaimType, nodeId.ToString("D")),
            new Claim(ClaimTypes.Name, nodeName ?? "RenderNode"),
            new Claim("auth_scheme", AuthSchemes.NodeToken)
        };

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
