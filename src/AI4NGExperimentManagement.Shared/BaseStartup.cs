using Amazon.DynamoDBv2;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using System.Security.Claims;

namespace AI4NGExperimentManagement.Shared;

public abstract class BaseStartup
{
    public virtual void ConfigureServices(IServiceCollection services)
    {
        services.AddControllers(
            options => options.Filters.Add<ApiExceptionFilter>()
        );
        services.AddHttpContextAccessor();
        services.AddScoped<IAuthenticationService, AuthenticationService>();

        var endpointUrl = Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL");
        if (!string.IsNullOrEmpty(endpointUrl))
        {
            var config = new AmazonDynamoDBConfig { ServiceURL = endpointUrl };
            services.AddSingleton<IAmazonDynamoDB>(new AmazonDynamoDBClient(config));
        }
        else
        {
            services.AddSingleton<IAmazonDynamoDB, AmazonDynamoDBClient>();
        }

        // The HTTP API has already validated the signature, issuer, audience
        // and expiry. Its Lambda adapter populates HttpContext.User from the
        // authorizer context. Do not attempt a second JWT validation against
        // the old pool's embedded signing keys inside the private VPC.
        var useGatewayIdentity =
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME")) &&
            !string.Equals(Environment.GetEnvironmentVariable("AWS_SAM_LOCAL"), "true",
                StringComparison.OrdinalIgnoreCase);

        var scheme = useGatewayIdentity
            ? ApiGatewayAuthenticationHandler.SchemeName
            : JwtBearerDefaults.AuthenticationScheme;

        var authentication = services.AddAuthentication(scheme);
        if (useGatewayIdentity)
        {
            authentication.AddScheme<AuthenticationSchemeOptions, ApiGatewayAuthenticationHandler>(
                scheme, _ => { });
        }
        else
        {
            // For real local HTTP requests, configure the pool and app client
            // for the environment under test. Retrieve signing keys using OIDC
            // discovery instead of bundling keys from one AWS account.
            var issuer = Environment.GetEnvironmentVariable("COGNITO_JWT_ISSUER");
            var audience = Environment.GetEnvironmentVariable("COGNITO_JWT_AUDIENCE");
            var configured = !string.IsNullOrWhiteSpace(issuer) &&
                             !string.IsNullOrWhiteSpace(audience);

            authentication.AddJwtBearer(scheme, options =>
            {
                if (configured)
                    options.Authority = issuer;

                options.RequireHttpsMetadata = true;
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = issuer,
                    ValidateAudience = true,
                    ValidAudience = audience,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    RequireSignedTokens = true,
                    RequireExpirationTime = true,
                    NameClaimType = "cognito:username",
                    RoleClaimType = "cognito:groups"
                };

                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        if (!configured)
                            context.Fail("Local Cognito JWT authentication is not configured.");
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = context =>
                    {
                        var identity = context.Principal?.Identity as ClaimsIdentity;

                        // Local validation is for Cognito ID tokens: the
                        // configured app client is checked against aud.
                        if (identity?.FindFirst("token_use")?.Value != "id" ||
                            string.IsNullOrWhiteSpace(identity.FindFirst("sub")?.Value))
                        {
                            context.Fail("A valid Cognito ID token is required.");
                            return Task.CompletedTask;
                        }

                        var usernameClaim = identity.FindFirst("cognito:username") ??
                                            identity.FindFirst("username");
                        if (usernameClaim != null)
                            identity.AddClaim(new Claim(ClaimTypes.Name, usernameClaim.Value));

                        return Task.CompletedTask;
                    }
                };
            });
        }

        services.AddAuthorization(options =>
        {
            // Explicitly use the selected scheme so an unverified principal
            // cannot satisfy the policy when authentication fails. Require
            // authentication even for controllers without [Authorize].
            options.DefaultPolicy = new AuthorizationPolicyBuilder(scheme)
                .RequireAuthenticatedUser().Build();
            options.FallbackPolicy = options.DefaultPolicy;

            options.AddPolicy("ResearcherPolicy", policy =>
            {
                policy.AddAuthenticationSchemes(scheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context =>
                    AuthenticationService.HasGroup(context.User, "Researcher"));
            });

            options.AddPolicy("ParticipantPolicy", policy =>
            {
                policy.AddAuthenticationSchemes(scheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context =>
                    AuthenticationService.HasGroup(context.User, "Participant"));
            });
        });

        ConfigureApplicationServices(services);
    }

    public virtual void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }

        // Basic exception logging for Lambda to aid diagnostics
        app.Use(async (context, next) =>
        {
            try
            {
                await next();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ERROR] {context.Request.Method} {context.Request.Path}: {ex}");
                throw;
            }
        });

        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();

        app.UseEndpoints(endpoints =>
        {
            endpoints.MapControllers();
        });
    }

    protected abstract void ConfigureApplicationServices(IServiceCollection services);
}
