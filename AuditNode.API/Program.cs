using AuditNode.Application.Interfaces;
using AuditNode.Application.Services;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Identity;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Repositories;
using AuditNode.Infrastructure.Security;
using AuditNode.Infrastructure.Runtime;
using AuditNode.Infrastructure.Services;
using System.Data.Common;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Identity;

using AuditNode.Application.Validators;
using Microsoft.EntityFrameworkCore;
using FluentValidation.AspNetCore;
using FluentValidation;
using Scalar.AspNetCore;
using AuditNode.API.Security;
using AuditNode.API.Hubs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using AuditNode.API.Services;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

var builder = WebApplication.CreateBuilder(args);

// The hub reads its access token from the query string, because a WebSocket handshake cannot carry
// an Authorization header. The hosting layer writes the request line - query string included - at
// Information, so this rule caps that one category at Warning. It is registered after the
// configuration binder and drops any rule for the same category, so a deployment cannot raise the
// category back up and start writing tokens to disk.
builder.Services.Configure<LoggerFilterOptions>(filterOptions =>
{
    const string hostRequestLine = "Microsoft.AspNetCore.Hosting.Diagnostics";

    for (var index = filterOptions.Rules.Count - 1; index >= 0; index--)
    {
        if (string.Equals(filterOptions.Rules[index].CategoryName, hostRequestLine, StringComparison.Ordinal))
            filterOptions.Rules.RemoveAt(index);
    }

    filterOptions.Rules.Add(new LoggerFilterRule(
        providerName: null,
        categoryName: hostRequestLine,
        logLevel: LogLevel.Warning,
        filter: null));
});

// Add services to the container
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
builder.Services.AddSingleton(TimeProvider.System);

// The key ring must outlive the process: it decrypts the pagination cursor, so a fresh
// ring after a restart invalidates every cursor a client is holding. Persisting to a
// mounted volume also lets several instances agree on the same keys.
var dataProtectionOptions = builder.Configuration
    .GetSection(KeyRingOptions.SectionName)
    .Get<KeyRingOptions>() ?? new KeyRingOptions();
if (!dataProtectionOptions.IsValid())
    throw new InvalidOperationException(
        "DataProtection:KeysPath and DataProtection:ApplicationName must both be configured.");
// Fail fast with an actionable message instead of an opaque "Access to the path is denied"
// from deep inside Data Protection.
try
{
    Directory.CreateDirectory(dataProtectionOptions.KeysPath);
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
{
    throw new InvalidOperationException(
        $"DataProtection:KeysPath '{dataProtectionOptions.KeysPath}' is not writable. " +
        "Point it at a mounted volume inside a container, or a writable directory on this host.",
        exception);
}

builder.Services
    .AddDataProtection()
    .SetApplicationName(dataProtectionOptions.ApplicationName)
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionOptions.KeysPath));

builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer((document, context, cancellationToken) =>
    {
        document.Info.Title = "AuditNode API";
        document.Info.Version = "v1";
        document.Info.Description = "Infrastructure Audit, Port & Monitoring API Gateway";
        return Task.CompletedTask;
    });
});

// Configure JWT Bearer Authentication against locally issued tokens.
// Access tokens are signed by this API (see IdentityTokenIssuer) with the
// Identity:SigningKey symmetric key; validation uses the same options object.
builder.Services.AddOptions<IdentityRuntimeOptions>()
    .Bind(builder.Configuration.GetSection("Identity"))
    .Validate(options => options.IsValid(),
        "Identity:Issuer, Identity:Audience and a SigningKey of at least 32 bytes are required.")
    .ValidateOnStart();

// Runtime probing is off until RuntimeProbe:AllowedRanges lists addresses or networks. The
// interval, timeout, concurrency and history defaults live in RuntimeProbeOptions, so a later
// decision about them is a configuration change.
builder.Services.AddSingleton<IValidateOptions<RuntimeProbeOptions>, RuntimeProbeOptionsValidator>();
builder.Services.AddOptions<RuntimeProbeOptions>()
    .Bind(builder.Configuration.GetSection(RuntimeProbeOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
{
    // Each probe carries its own deadline, so the client never cancels a check early.
    Timeout = System.Threading.Timeout.InfiniteTimeSpan
});
builder.Services.AddSingleton<PortProber>();
builder.Services.AddSingleton(provider => new ProbeAddressAllowList(
    provider.GetRequiredService<IOptions<RuntimeProbeOptions>>().Value));
builder.Services.AddScoped<RuntimeProbeRound>();
builder.Services.AddHostedService<RuntimeProbeService>();

// The live channel: the prober publishes through this interface, so a probe round can be
// exercised without a hub. A connection is registered per user so a push can be filtered.
builder.Services.AddSignalR();
builder.Services.AddSingleton<ProbeStatusConnections>();
builder.Services.AddScoped<IProbeStatusChangePublisher, SignalRProbeStatusPublisher>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<Microsoft.Extensions.Options.IOptions<IdentityRuntimeOptions>>((jwt, identity) =>
    {
        var key = identity.Value.SigningKey;
        if (string.IsNullOrWhiteSpace(key)) return; // validated at startup

        jwt.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = identity.Value.Issuer,
            ValidAudience = identity.Value.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
            // Pin the algorithm. Without this a token signed with any algorithm the key material
            // happens to satisfy is considered acceptable, which widens the attack surface for no
            // benefit: this issuer only ever signs HMAC-SHA256.
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ClockSkew = TimeSpan.FromSeconds(30),
            RoleClaimType = ClaimTypes.Role,
            NameClaimType = ClaimTypes.Name,
        };
        jwt.Events = new JwtBearerEvents
        {
            // A browser cannot set a header on a WebSocket handshake, so a hub client presents its
            // token as `access_token` in the query. Only the hub route reads it; every other
            // request stays on the Authorization header.
            OnMessageReceived = context =>
            {
                if (context.HttpContext.Request.Path.StartsWithSegments(ProbeStatusHub.Route))
                {
                    var queryToken = context.Request.Query["access_token"];
                    if (!string.IsNullOrEmpty(queryToken)) context.Token = queryToken;
                }

                return Task.CompletedTask;
            },
            // Runs on every authenticated request. A JWT alone cannot express "this session was
            // revoked", so the state that matters is re-read from the database: the session row
            // must still exist and be live, the account must still be enabled, and the security
            // stamp must match the one baked into the token. Nothing is cached at this stage;
            // correctness first, and the cost is one indexed lookup per request.
            OnTokenValidated = async context =>
            {
                var principal = context.Principal;
                if (principal is null) { context.Fail("Missing principal."); return; }

                var services = context.HttpContext.RequestServices;
                var userManager = services.GetRequiredService<UserManager<AppUser>>();
                var tokenStore = services.GetRequiredService<IRefreshTokenStore>();

                var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
                var sessionClaim = principal.FindFirstValue(IdentityTokenIssuer.SessionIdClaim);
                var stampClaim = principal.FindFirstValue(IdentityTokenIssuer.SecurityStampClaim);

                if (string.IsNullOrWhiteSpace(userId) ||
                    string.IsNullOrWhiteSpace(sessionClaim) ||
                    string.IsNullOrWhiteSpace(stampClaim))
                {
                    // Tokens minted before sessions existed carry no sid/sst. Rejecting them is
                    // deliberate: they cannot be revoked, so honouring them would leave a
                    // permanent hole. The user refreshes or signs in again.
                    context.Fail("Token is not bound to a session.");
                    return;
                }

                if (!Guid.TryParse(sessionClaim, out var sessionId))
                {
                    context.Fail("Session claim is malformed.");
                    return;
                }

                var user = await userManager.FindByIdAsync(userId);
                if (user is null) { context.Fail("User no longer exists."); return; }

                if (!string.Equals(user.SecurityStamp ?? string.Empty, stampClaim, StringComparison.Ordinal))
                {
                    context.Fail("Security stamp changed.");
                    return;
                }

                // Administrative disablement, not LockoutEnd. Identity writes LockoutEnd when it
                // throttles failed passwords, and that is something anyone who knows a username
                // can trigger — honouring it here would let a stranger end the real user's session
                // by guessing wrong ten times.
                if (user.IsDisabled)
                {
                    context.Fail("User is disabled.");
                    return;
                }

                if (!await tokenStore.HasActiveInFamilyAsync(sessionId, context.HttpContext.RequestAborted))
                    context.Fail("Session has no live refresh token.");
            },
            OnAuthenticationFailed = context => {
                context.HttpContext.RequestServices
                    .GetRequiredService<ILoggerFactory>()
                    .CreateLogger("AuditNode.Security.JwtBearer")
                    .LogWarning(context.Exception, "Token validation failed for {Path}", context.Request.Path);
                return Task.CompletedTask;
            },
            OnChallenge = context => {
                context.HttpContext.RequestServices
                    .GetRequiredService<ILoggerFactory>()
                    .CreateLogger("AuditNode.Security.JwtBearer")
                    .LogInformation(
                        "Rejected {Path} with {StatusCode}: {Error} {Description}",
                        context.Request.Path,
                        StatusCodes.Status401Unauthorized,
                        context.Error,
                        context.ErrorDescription);
                return Task.CompletedTask;
            }
        };
    });

// The role claim in a JWT is a snapshot from issue time, so a demoted administrator keeps the
// claim until the token expires. This policy reads the role from the database instead, which
// makes a demotion take effect on the next request rather than on the next login.
builder.Services.AddAuthorization(options => options.AddPolicy("SystemAdminOnly", policy => policy
    .RequireAuthenticatedUser()
    .AddRequirements(new SystemAdminRequirement())));
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = context =>
        context.ProblemDetails.Extensions["correlationId"] = context.HttpContext.TraceIdentifier;
});

// Full-stack E2E signs in as six actors from one address, so the login budget has to
// be configurable. Absent configuration the production value of 20 applies.
var authPermitLimit = builder.Configuration.GetValue("RateLimiting:AuthPermitLimit", 20);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = (context, _) =>
    {
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("AuditNode.Security.RateLimit");
        logger.LogWarning(
            "Rate limit rejected request {Path} for actor {ActorId}; correlation {CorrelationId}",
            context.HttpContext.Request.Path,
            ActorClaim.ActorId(context.HttpContext.User) ?? "anonymous",
            context.HttpContext.TraceIdentifier);
        return ValueTask.CompletedTask;
    };
    options.AddPolicy("auth", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                // Overridable so a full-stack suite that signs in as several actors from
                // one address does not exhaust the budget mid-run. Production keeps 20.
                PermitLimit = authPermitLimit,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("inventory-import", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            ActorClaim.ActorId(httpContext.User)
                ?? httpContext.Connection.RemoteIpAddress?.ToString()
                ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                // Import parses and writes a whole workbook, so the budget is far tighter than a
                // read. Five a minute is more than an operator correcting a sheet needs and far
                // less than a loop hammering the parser.
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("share-options", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            ActorClaim.ActorId(httpContext.User)
                ?? httpContext.Connection.RemoteIpAddress?.ToString()
                ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("share-link-create", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            ActorClaim.ActorId(httpContext.User)
                ?? httpContext.Connection.RemoteIpAddress?.ToString()
                ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("share-link-resolve", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("share-link-browse", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});

builder.Services.AddIdentityCore<AppUser>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 8;
        options.Password.RequireNonAlphanumeric = false;

        // Account-level lockout is deliberately off. It is the wrong shape of defence: it triggers
        // on failures from anywhere, so knowing a username is enough to lock its owner out, and it
        // does nothing about a distributed guess because the attacker simply waits it out. Failed
        // attempts are budgeted per (address, username) in SignInThrottle instead, where an
        // attacker can only spend their own budget.
        options.Lockout.AllowedForNewUsers = false;
        options.Lockout.MaxFailedAccessAttempts = int.MaxValue;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<AuditDbContext>()
    .AddDefaultTokenProviders();

// Singleton: the counter has to survive between requests, and it holds no scoped state.
builder.Services.AddSingleton<SignInThrottle>();
builder.Services.AddScoped<ISystemAdminMutationLock, PostgresSystemAdminMutationLock>();
builder.Services.AddScoped<IIdentityTokenIssuer, IdentityTokenIssuer>();
builder.Services.AddScoped<IRefreshTokenStore, RefreshTokenStore>();
builder.Services.AddOptions<RefreshTokenCleanupOptions>()
    .Bind(builder.Configuration.GetSection(RefreshTokenCleanupOptions.SectionName))
    .Validate(cleanup => cleanup.Interval > TimeSpan.Zero, "Identity:RefreshTokenCleanup:Interval must be positive.")
    .Validate(cleanup => cleanup.Retention >= TimeSpan.Zero, "Identity:RefreshTokenCleanup:Retention must not be negative.")
    .ValidateOnStart();
builder.Services.AddHostedService<RefreshTokenCleanupService>();
builder.Services.AddScoped<IdentityAuthService>();
builder.Services.AddScoped<IIdentityAuthService>(provider => provider.GetRequiredService<IdentityAuthService>());
builder.Services.AddScoped<IIdentityAdminService>(provider => provider.GetRequiredService<IdentityAuthService>());

// Register DbContext with PostgreSQL provider
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddDbContext<AuditDbContext>(options =>
    options.UseNpgsql(connectionString));
builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
    .AddCheck<DatabaseReadyHealthCheck>("database", tags: ["ready"]);

// Register Repositories
builder.Services.AddScoped<IServerRepository, ServerRepository>();
builder.Services.AddScoped<IApplicationRepository, ApplicationRepository>();
builder.Services.AddScoped<IAnalyticsRepository, AnalyticsRepository>();
builder.Services.AddScoped<ITopologyRepository, TopologyRepository>();
builder.Services.AddScoped<IDatacenterRepository, DatacenterRepository>();
builder.Services.AddScoped<IGlobalCatalogRepository, GlobalCatalogRepository>();
builder.Services.AddScoped<IProbeStatusRepository, ProbeStatusRepository>();
builder.Services.AddScoped<IOwnerLabelService, OwnerLabelService>();
builder.Services.AddSingleton<ICatalogCursorProtector, DataProtectionCatalogCursorProtector>();
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, SystemAdminRequirementHandler>();
builder.Services.AddSingleton<ICatalogCursorCodec, CatalogCursorCodec>();

// Register Services
builder.Services.AddScoped<IApplicationService, AuditNode.Infrastructure.Services.ApplicationService>();
builder.Services.AddScoped<IServerService, AuditNode.Infrastructure.Services.ServerService>();
builder.Services.AddScoped<IDatacenterService, AuditNode.Infrastructure.Services.DatacenterService>();
builder.Services.AddScoped<IDependencyService, AuditNode.Infrastructure.Services.DependencyService>();
builder.Services.AddScoped<IExternalServiceService, ExternalServiceService>();
builder.Services.AddScoped<ITopologyCommandService, TopologyCommandService>();
builder.Services.AddScoped<IInventoryImportService, AuditNode.Infrastructure.Services.InventoryImportService>();
builder.Services.AddScoped<IInventorySearchService, AuditNode.Infrastructure.Services.InventorySearchService>();
builder.Services.AddScoped<ILabelCatalogService, LabelCatalogService>();
builder.Services.AddScoped<IShareCatalogService, ShareCatalogService>();
builder.Services.AddScoped<IInfrastructureService, AuditNode.Infrastructure.Services.InfrastructureService>();
builder.Services.AddScoped<ILabelAccessService, LabelAccessService>();
builder.Services.AddScoped<IProbeStatusService, ProbeStatusService>();
builder.Services.AddScoped<IOwnerGraphAccessService, OwnerGraphAccessService>();
builder.Services.AddScoped<ILabelMutationCoordinator, LabelMutationCoordinator>();
builder.Services.AddScoped<ILabelGrantService, LabelGrantService>();
builder.Services.AddScoped<IAdminCatalogService, AdminCatalogService>();
builder.Services.AddScoped<IShareTokenService, ShareTokenService>();
builder.Services.AddScoped<ILabelShareOptionsService, LabelShareOptionsService>();
builder.Services.AddScoped<IAnalyticsService, AuditNode.Application.Services.AnalyticsService>();
builder.Services.AddScoped<ITopologyQueryService, AuditNode.Application.Services.TopologyQueryService>();

// Register FluentValidation
builder.Services.AddFluentValidationAutoValidation();
builder.Services.AddValidatorsFromAssemblyContaining<CreateServerDtoValidator>();

// Add CORS policy
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173", "http://localhost:3000"];
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowReact", policyBuilder =>
    {
        policyBuilder
            .WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

// Add controllers
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    });

var app = builder.Build();

// AllowedHosts is the host header allow-list, and it is validated here rather than earlier
// because the value may come from any configuration source, including ones a host adds before
// Build. An empty value or a wildcard does not merely loosen the filter: ASP.NET treats empty as
// "permit everything", and the shipped default is '*'. A host-header filter that is quietly open
// is indistinguishable from one that works, so a non-Development instance refuses to start
// instead. appsettings.json never reaches a container image (.dockerignore excludes it), which is
// why this must be set through the environment there.
if (!app.Environment.IsDevelopment())
{
    var allowedHosts = app.Configuration["AllowedHosts"];
    var entries = (allowedHosts ?? string.Empty)
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    if (entries.Length == 0 || entries.Any(entry => entry == "*"))
    {
        throw new InvalidOperationException(
            "AllowedHosts must be configured for a non-Development environment. Set the " +
            "AllowedHosts environment variable to a semicolon-separated list of the host names " +
            "this API answers on, including any name a health probe or reverse proxy uses. " +
            "An empty value or '*' is refused because it disables host filtering entirely.");
    }
}

await using (var startupScope = app.Services.CreateAsyncScope())
{
    var database = startupScope.ServiceProvider.GetRequiredService<AuditDbContext>();

    if (args.Contains("--migrate-only", StringComparer.Ordinal))
    {
        await database.Database.MigrateAsync();
        return;
    }

    // The bootstrap administrator is a first-run convenience: it only exists when
    // explicit credentials are configured. In that case the schema is created too,
    // because otherwise the seeder has no tables to write to.
    var hasBootstrapAdmin =
        !string.IsNullOrWhiteSpace(app.Configuration[IdentitySeeder.UsernameKey]) &&
        !string.IsNullOrWhiteSpace(app.Configuration[IdentitySeeder.PasswordKey]);

    if (hasBootstrapAdmin)
    {
        await database.Database.MigrateAsync();

        await IdentitySeeder.SeedAsync(
            startupScope.ServiceProvider,
            app.Configuration,
            startupScope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("AuditNode.Identity"));
    }

    // Migrations stay a manual step (some are destructive, see docs/DATABASE.md), so a schema
    // behind the code is refused rather than served. Only relational providers carry migrations.
    if (database.Database.IsRelational())
    {
        var startupLogger = startupScope.ServiceProvider.GetRequiredService<ILoggerFactory>()
            .CreateLogger("AuditNode.Startup");
        try
        {
            var pending = (await database.Database.GetPendingMigrationsAsync()).ToList();
            if (pending.Count > 0)
            {
                var message =
                    $"The database schema is behind the code: {pending.Count} migration(s) pending. " +
                    "Run `dotnet AuditNode.API.dll --migrate-only` (or `docker run ... --migrate-only`) " +
                    "before starting the API.";
                startupLogger.LogError("{Message}", message);
                throw new InvalidOperationException(message);
            }
        }
        catch (DbException exception)
        {
            // An unreachable database is a readiness matter: the schema cannot be read, and
            // /health/ready reports the outage instead of the process refusing to start.
            startupLogger.LogWarning(exception, "Could not read pending migrations at startup.");
        }
    }
}

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(options =>
    {
        options.WithTitle("AuditNode API Reference")
               .WithTheme(ScalarTheme.Moon)
               .WithDefaultHttpClient(ScalarTarget.CSharp, ScalarClient.HttpClient);
    });
}

// Forwarded headers come first: everything downstream (rate limiting, redirect URIs, logs) keys on
// the address and scheme this establishes, so a proxy that is not trusted here is a proxy whose
// claims are ignored rather than believed.
var trustedProxies = builder.Configuration.GetSection("ReverseProxy:TrustedProxies").Get<string[]>() ?? [];
if (trustedProxies.Length > 0)
{
    var forwarded = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    };
    forwarded.KnownProxies.Clear();
    forwarded.KnownIPNetworks.Clear();
    foreach (var proxy in trustedProxies)
    {
        // Proxy pools are usually configured as a range; IPAddress.TryParse does not accept those.
        if (proxy.Contains('/', StringComparison.Ordinal))
        {
            if (!System.Net.IPNetwork.TryParse(proxy, out var network))
            {
                throw new InvalidOperationException(
                    $"ReverseProxy:TrustedProxies entry '{proxy}' is not a valid CIDR range. " +
                    "Use an address (10.0.0.5) or a network (10.0.0.0/24), separated by ';'. " +
                    "A range with host bits set is read as its network: 172.18.0.1/16 means 172.18.0.0/16.");
            }

            forwarded.KnownIPNetworks.Add(network);
        }
        else if (System.Net.IPAddress.TryParse(proxy, out var address))
        {
            forwarded.KnownProxies.Add(address);
        }
        else
        {
            throw new InvalidOperationException(
                $"ReverseProxy:TrustedProxies entry '{proxy}' is not a valid IP address or CIDR range.");
        }
    }

    app.UseForwardedHeaders(forwarded);
}

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Correlation-ID"] = context.TraceIdentifier;

    // The API only ever returns JSON. Declaring that stops a browser from reinterpreting a response
    // as HTML on the strength of its content, which is how a reflected value becomes script.
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";

    // Nothing under /api is cacheable: every response is either scoped to the caller or a share
    // token. A shared cache holding one is a disclosure that outlives the request.
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["Pragma"] = "no-cache";
    }

    await next();
});
app.UseExceptionHandler();

app.UseHttpsRedirection();

app.UseRouting();

// Enable CORS early in the pipeline
app.UseCors("AllowReact");

// Authentication MUST run before Authorization
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

// Deliberately anonymous: probes expose only process/dependency availability.
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains("live")
}).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains("ready")
}).AllowAnonymous();

// Map controllers
app.MapControllers();

// The hub sits under the same /api prefix and the same token as the REST API. A connection
// outlives the request that opened it, so the session checks that ran when it connected are not
// repeated; closing it when the token expires bounds that window to one token lifetime.
app.MapHub<ProbeStatusHub>(ProbeStatusHub.Route, options => options.CloseOnAuthenticationExpiration = true);

app.Run();

public sealed class DatabaseReadyHealthCheck(AuditDbContext database) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (!await database.Database.CanConnectAsync(cancellationToken))
            return HealthCheckResult.Unhealthy("Database is unavailable.");

        var requiredViews = await database.Database.SqlQueryRaw<string>(
                """
                SELECT viewname AS "Value"
                FROM pg_catalog.pg_views
                WHERE schemaname = 'public'
                  AND viewname IN ('v_topology_map', 'v_dependency_graph')
                """)
            .ToListAsync(cancellationToken);

        return requiredViews.Count == 2
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("Required database views are unavailable.");
    }
}

/// <summary>
/// The authenticated user's id, read under the name the pipeline actually uses.
///
/// JwtBearer maps `sub` to <see cref="System.Security.Claims.ClaimTypes.NameIdentifier"/> unless
/// MapInboundClaims is turned off, so a lookup by the literal name returns null under the default
/// configuration. Both names are read here so the helper works either way.
/// </summary>
internal static class ActorClaim
{
    internal static string? ActorId(System.Security.Claims.ClaimsPrincipal user) =>
        user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
        ?? user.FindFirst("sub")?.Value;
}

public partial class Program;
