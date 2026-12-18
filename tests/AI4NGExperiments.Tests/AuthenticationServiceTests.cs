using System.Security.Claims;
using AI4NGExperimentManagement.Shared;
using ExperimentAuthenticationService = AI4NGExperimentManagement.Shared.AuthenticationService;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AI4NGExperiments.Tests;

public class AuthenticationServiceTests
{
    private const string GatewayIdentity = "AuthorizerIdentity";
    private const string GroupClaim = "cognito:groups";

    [Theory]
    [InlineData("Researcher", true, true)]
    [InlineData("Admin", false, false)]
    [InlineData("Participant", false, true)]
    [InlineData("[Researcher]", true, true)]
    [InlineData("[Researcher Admin]", true, true)]
    [InlineData("[Admin Researcher]", true, true)]
    [InlineData("[Participant Admin]", false, true)]
    [InlineData("[Admin]", false, false)]
    [InlineData("[\"Admin\",\"Researcher\"]", false, false)]
    [InlineData("[\"Researcher\",\"Admin\"]", false, false)]
    [InlineData("[\"Participant\",\"Admin\"]", false, false)]
    [InlineData("[]", false, false)]
    [InlineData("", false, false)]
    [InlineData("researcher", false, false)]
    [InlineData("SeniorResearcher", false, false)]
    [InlineData("[NotResearcher Admin]", false, false)]
    [InlineData("[Researcher,Admin]", false, false)]
    [InlineData("[Researcher, Admin]", false, false)]
    [InlineData("[\"Researcher\"]", false, false)]
    [InlineData("[[\"Researcher\"]]", false, false)]
    [InlineData("[null,\"Researcher\"]", false, false)]
    [InlineData("[\"Researcher\" invalid]", false, false)]
    [InlineData("[Researcher", false, false)]
    public void GatewayGroupsUseExactMatching(string value, bool researcher, bool participant)
    {
        var identity = new ClaimsIdentity(new[] { new Claim(GroupClaim, value) }, GatewayIdentity);
        AssertPermissions(new ClaimsPrincipal(identity), researcher, participant);
    }

    [Fact]
    public void LocalJwtSupportsRepeatedGroupClaims()
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(GroupClaim, "Admin"),
            new Claim(GroupClaim, "Researcher")
        }, "Bearer", "cognito:username", GroupClaim);

        AssertPermissions(new ClaimsPrincipal(identity), researcher: true, participant: true);
    }

    [Fact]
    public void LocalGroupWithBracketsIsNotTreatedAsAnArray()
    {
        var identity = new ClaimsIdentity(new[] { new Claim(GroupClaim, "[Researcher]") },
            "Bearer", "cognito:username", GroupClaim);

        AssertPermissions(new ClaimsPrincipal(identity), researcher: false, participant: false);
    }

    [Fact]
    public void MissingGroupsDoNotGrantEitherPermission()
    {
        var identity = new ClaimsIdentity(new[] { new Claim("sub", "test-user") }, GatewayIdentity);
        AssertPermissions(new ClaimsPrincipal(identity), researcher: false, participant: false);
    }

    [Fact]
    public void UnauthenticatedGroupClaimsDoNotGrantPermissions()
    {
        var identity = new ClaimsIdentity(new[] { new Claim(GroupClaim, "Researcher") });
        AssertPermissions(new ClaimsPrincipal(identity), researcher: false, participant: false);
    }

    [Fact]
    public void ResearcherInSeparateUnauthenticatedIdentityDoesNotGrantResearcherPermission()
    {
        var participant = new ClaimsIdentity(new[] { new Claim(GroupClaim, "Participant") }, GatewayIdentity);
        var researcher = new ClaimsIdentity(new[] { new Claim(GroupClaim, "Researcher") });
        AssertPermissions(new ClaimsPrincipal(new[] { participant, researcher }),
            researcher: false, participant: true);
    }

    [Theory]
    [InlineData("id", "aud")]
    [InlineData("access", "client_id")]
    public async Task GatewaySchemeAcceptsAuthorizerIdentity(string tokenUse, string audienceClaim)
    {
        var claims = ValidGatewayClaims(tokenUse, audienceClaim);
        claims.Add(new Claim(GroupClaim, "[Admin Researcher]"));

        var identity = new ClaimsIdentity(claims, GatewayIdentity);
        var result = await AuthenticateGatewayAsync(new ClaimsPrincipal(identity));

        Assert.True(result.Succeeded);
        AssertPermissions(result.Principal!, researcher: true, participant: true);
    }

    [Theory]
    [InlineData("sub")]
    [InlineData("iss")]
    [InlineData("token_use")]
    [InlineData("aud")]
    public async Task GatewaySchemeRejectsMissingRequiredClaims(string missingClaim)
    {
        var claims = ValidGatewayClaims("id", "aud").Where(claim => claim.Type != missingClaim);
        var identity = new ClaimsIdentity(claims, GatewayIdentity);

        var result = await AuthenticateGatewayAsync(new ClaimsPrincipal(identity));

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task GatewaySchemeRejectsIdentityFromAnotherAuthenticationScheme()
    {
        var identity = new ClaimsIdentity(ValidGatewayClaims("id", "aud"), "Bearer");
        var result = await AuthenticateGatewayAsync(new ClaimsPrincipal(identity));

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task GatewaySchemeRejectsAnonymousRequestEvenWithAuthorizationHeader()
    {
        var result = await AuthenticateGatewayAsync(new ClaimsPrincipal(new ClaimsIdentity()),
            authorizationHeader: "Bearer unvalidated-token");

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task GatewaySchemeRejectsMultipleAuthorizerIdentities()
    {
        var identities = new[]
        {
            new ClaimsIdentity(ValidGatewayClaims("id", "aud"), GatewayIdentity),
            new ClaimsIdentity(ValidGatewayClaims("id", "aud"), GatewayIdentity)
        };

        var result = await AuthenticateGatewayAsync(new ClaimsPrincipal(identities));

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task GatewaySchemeDoesNotCarryThroughAdditionalIdentity()
    {
        var identity = new ClaimsIdentity(ValidGatewayClaims("id", "aud")
            .Append(new Claim(GroupClaim, "Participant")), GatewayIdentity);
        var other = new ClaimsIdentity(new[] { new Claim(GroupClaim, "Researcher") }, "Bearer");

        var result = await AuthenticateGatewayAsync(new ClaimsPrincipal(new[] { identity, other }));

        Assert.True(result.Succeeded);
        Assert.Single(result.Principal!.Identities);
        AssertPermissions(result.Principal, researcher: false, participant: true);
    }

    private static List<Claim> ValidGatewayClaims(string tokenUse, string audienceClaim) => new()
    {
        new Claim("sub", "synthetic-user"),
        new Claim("iss", "https://cognito-idp.example.invalid/test-pool"),
        new Claim("token_use", tokenUse),
        new Claim(audienceClaim, "synthetic-client")
    };

    private static void AssertPermissions(ClaimsPrincipal user, bool researcher, bool participant)
    {
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = user } };
        try
        {
            var service = new ExperimentAuthenticationService(accessor);
            Assert.Equal(researcher, service.IsResearcher());
            Assert.Equal(participant, service.IsParticipant());
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static async Task<AuthenticateResult> AuthenticateGatewayAsync(
        ClaimsPrincipal user, string? authorizationHeader = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthentication(ApiGatewayAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApiGatewayAuthenticationHandler>(
                ApiGatewayAuthenticationHandler.SchemeName, _ => { });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var context = new DefaultHttpContext
        {
            User = user,
            RequestServices = scope.ServiceProvider
        };
        if (authorizationHeader != null)
            context.Request.Headers["Authorization"] = authorizationHeader;

        return await context.AuthenticateAsync(ApiGatewayAuthenticationHandler.SchemeName);
    }
}
