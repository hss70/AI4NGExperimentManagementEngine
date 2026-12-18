using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace AI4NGExperimentManagement.Shared;

public class AuthenticationService : IAuthenticationService
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    private ClaimsPrincipal GetUser() =>
        _httpContextAccessor.HttpContext?.User
        ?? throw new InvalidOperationException("User context not available");

    public AuthenticationService(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public string GetUserSubFromRequest()
    {
        var user = GetUser();

        // ✅ For local testing
        if (Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL") != null)
            return "testuser-sub";

        var sub = user.FindFirst("sub")?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (string.IsNullOrEmpty(sub))
            throw new UnauthorizedAccessException("Authenticated user has no sub claim");

        return sub;
    }
    public string GetUsernameFromRequest()
    {
        var user = GetUser();

        // ✅ For local testing
        if (Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL") != null)
            return "testuser";

        var username = user.FindFirst("cognito:username")?.Value
                    ?? user.FindFirst("username")?.Value
                    ?? user.FindFirst("sub")?.Value;

        if (string.IsNullOrEmpty(username))
            throw new UnauthorizedAccessException("Authenticated user has no username claim");

        return username;
    }

    public bool IsResearcher() => HasGroup(GetUser(), "Researcher");

    public bool IsParticipant()
    {
        var user = GetUser();

        // Retain the existing participant-service permission for researchers.
        return HasGroup(user, "Participant") ||
               HasCognitoGroup(user, "Researcher");
    }

    internal static bool HasGroup(ClaimsPrincipal user, string group) =>
        user.Identities.Any(identity =>
            identity.IsAuthenticated &&
            identity.HasClaim(identity.RoleClaimType, group)) ||
        HasCognitoGroup(user, group);

    private static bool HasCognitoGroup(ClaimsPrincipal user, string group) =>
        user.Identities.Where(identity => identity.IsAuthenticated).Any(identity =>
            identity.FindAll("cognito:groups").Any(claim =>
                MatchesGroup(claim.Value, group,
                    identity.AuthenticationType == ApiGatewayAuthenticationHandler.AuthorizerIdentityType)));

    private static bool MatchesGroup(string value, string group, bool fromApiGateway)
    {
        if (string.Equals(value, group, StringComparison.Ordinal))
            return true;

        // Local JWT validation exposes individual group claims. Only interpret
        // flattened arrays for the identity supplied by the HTTP API adapter.
        if (!fromApiGateway || !value.StartsWith('[') || !value.EndsWith(']'))
            return false;

        // HTTP API v2 serializes the Cognito group array as [Admin Researcher].
        // Do not interpret JSON punctuation (quotes/commas) as delimiters:
        // punctuation may itself be part of a valid Cognito group name.
        var inner = value[1..^1];
        if (inner.IndexOfAny(new[] { '[', ']', '"', '\\' }) >= 0)
            return false;

        return inner.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(item => string.Equals(item, group, StringComparison.Ordinal));
    }
}
