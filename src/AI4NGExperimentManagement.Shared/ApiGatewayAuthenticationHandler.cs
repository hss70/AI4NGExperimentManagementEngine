using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AI4NGExperimentManagement.Shared;

// Only registered for the deployed Lambda runtime. Trust is rooted in the
// API Gateway JWT authorizer and its restricted Lambda invoke permission,
// not in headers or a client-supplied JWT payload.
public sealed class ApiGatewayAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "ApiGatewayJwt";
    internal const string AuthorizerIdentityType = "AuthorizerIdentity";

    public ApiGatewayAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Amazon.Lambda.AspNetCoreServer's HTTP API v2 adapter sets this
        // authentication type when it marshals the authorizer JWT claims.
        var identities = Context.User.Identities.Where(candidate =>
            candidate.IsAuthenticated &&
            candidate.AuthenticationType == AuthorizerIdentityType).Take(2).ToArray();

        if (identities.Length != 1 ||
            !HasClaimValue(identities[0], "sub") ||
            !HasClaimValue(identities[0], "iss"))
        {
            return Task.FromResult(AuthenticateResult.Fail(
                "An authenticated API Gateway identity is required."));
        }

        var identity = identities[0];
        var tokenUse = identity.FindFirst("token_use")?.Value;
        var hasAudience = tokenUse switch
        {
            "id" => HasClaimValue(identity, "aud"),
            "access" => HasClaimValue(identity, "client_id"),
            _ => false
        };

        if (!hasAudience)
        {
            return Task.FromResult(AuthenticateResult.Fail(
                "The API Gateway identity is missing Cognito token claims."));
        }

        // Keep only the identity provided by the authorizer. API Gateway
        // has already validated issuer/audience for the selected route.
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(principal, Scheme.Name)));
    }

    private static bool HasClaimValue(ClaimsIdentity identity, string type) =>
        !string.IsNullOrWhiteSpace(identity.FindFirst(type)?.Value);
}
