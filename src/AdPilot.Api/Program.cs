using System.Text;
using System.Text.Json;
using AdPilot.Api.Diagnostics;
using AdPilot.Api.Identity;
using AdPilot.Api.Tenancy;
using AdPilot.Application.Identity;
using AdPilot.Application.Seed;
using AdPilot.Application.Tenancy;
using Microsoft.AspNetCore.Authorization;
using AdPilot.Infrastructure.Analytics;
using AdPilot.Infrastructure.Anomalies;
using AdPilot.Infrastructure.Connectors;
using AdPilot.Infrastructure.HealthChecks;
using AdPilot.Infrastructure.Seed;
using AdPilot.Infrastructure.Identity;
using AdPilot.Infrastructure.Ingestion;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Infrastructure.Reports;
using AdPilot.Infrastructure.Simulations;
using AdPilot.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

// Structured JSON logs to console; every line carries ServiceName and,
// inside a request, CorrelationId (architecture.md section 3, FR-9.1/NFR-8).
builder.Host.UseSerilog((_, _, config) => config
    .MinimumLevel.Information()
    // Framework request logs embed the raw path, which for invitation
    // accept carries a bearer token (T4): suppress below Warning.
    // Serilog request logging below redacts the path instead.
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .Enrich.With<RequestPathRedactionEnricher>()
    .Enrich.WithProperty("ServiceName", "AdPilot.Api")
    .WriteTo.Console(new CompactJsonFormatter()));

// EF Core context (app login). Registration opens no connection, so the
// host still starts with the database absent (T0 behaviour preserved).
builder.Services.AddAdPilotPersistence(builder.Configuration);
builder.Services.AddAdPilotApplication();
builder.Services.AddAdPilotMembershipAccess();
builder.Services.AddAdPilotIngestion(builder.Configuration);
// T7 analytics API + Redis aggregate cache (fail-open); replaces
// the T6 no-op sync-completion hook with cache invalidation.
builder.Services.AddAdPilotAnalytics(builder.Configuration);
// T10 anomaly detector + alerts API; composite sync hook (cache
// invalidation then evaluation) replaces the cache-only hook.
builder.Services.AddAdPilotAnomalies(builder.Configuration);
// T14 reports API: store + queue/read use cases only. The Api never
// calls the ai-service and never holds Mcp:SigningKey — the Worker
// is the sole minter + sole ai-service client (design §1/§3).
builder.Services.AddAdPilotReports(builder.Configuration);
// T16 budget simulator: Api calls only the ai-service math endpoints
// with a dedicated service token; it still never holds
// Mcp:SigningKey and never calls /generate (design §9).
builder.Services.AddAdPilotSimulations(
    builder.Configuration, builder.Environment.IsDevelopment());
// T5 connectors + credential encryption (fail-fast key outside
// Development) and the production-guarded demo seeder.
var credentialOptions = builder.Services.AddAdPilotConnectors(
    builder.Configuration, builder.Environment.IsDevelopment());
var seedOptions = builder.Services.AddAdPilotSeed(
    builder.Configuration, builder.Environment.IsDevelopment());
var authOptions = builder.Services.AddAdPilotIdentity(
    builder.Configuration, builder.Environment.IsDevelopment());

// JWT bearer validation (ADR-005): signature, issuer, audience and
// lifetime (small clock skew). Anonymous only on register/login/
// refresh/health, declared per endpoint; expired/invalid -> 401
// problem details, never a bare challenge body.
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = authOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = authOptions.Audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(60),
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(authOptions.SigningKey)),
            NameClaimType = "sub",
            RoleClaimType = "role",
        };
        options.Events = new JwtBearerEvents
        {
            OnChallenge = async context =>
            {
                context.HandleResponse();
                await ProblemResults.WriteAsync(
                    context.HttpContext,
                    StatusCodes.Status401Unauthorized,
                    "auth.unauthorized",
                    "Unauthorized",
                    "A valid access token is required.");
            },
            OnForbidden = async context =>
            {
                // Decision 5: a valid token with no active organization
                // is 403 tenant.forbidden (not 401 — the caller IS
                // authenticated); insufficient role is auth.forbidden.
                var tenant = context.HttpContext.RequestServices
                    .GetService<ITenantContext>();
                var noTenant = tenant is { HasTenant: false }
                               && context.HttpContext.User.Identity?.IsAuthenticated == true;
                await ProblemResults.WriteAsync(
                    context.HttpContext,
                    StatusCodes.Status403Forbidden,
                    noTenant ? "tenant.forbidden" : "auth.forbidden",
                    noTenant ? "No active organization" : "Forbidden",
                    noTenant
                        ? "This endpoint requires an active organization."
                        : "The caller does not have permission for this resource.");
            },
        };
    });
// Permission policies (FR-1.5; T4 completes the matrix): controllers
// declare a permission, never a role; the handler reads the role
// from ITenantContext (validated claims only). Every permission in
// Permissions.All gets a policy; the ungated-endpoint scan fails the
// build if an action declares neither a policy nor an allow-list marker.
builder.Services.AddSingleton<IAuthorizationHandler, PermissionAuthorizationHandler>();
builder.Services.AddAuthorization(options =>
{
    foreach (var permission in Permissions.All)
    {
        options.AddPolicy(permission, policy =>
            policy.Requirements.Add(new PermissionRequirement(permission)));
    }
});
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks()
    .AddCheck<SqlServerHealthCheck>(SqlServerHealthCheck.Name, tags: ["ready"])
    .AddCheck<RedisHealthCheck>(RedisHealthCheck.Name, tags: ["ready"]);

var app = builder.Build();

// Opt-in only (Database:ApplyMigrationsOnStartup + migrator connection
// string); failure logs and startup continues, readiness reports 503.
var migrationLogger = app.Services.GetRequiredService<ILoggerFactory>()
    .CreateLogger("AdPilot.Api.Migrations");
await app.Services.ApplyMigrationsIfEnabledAsync(
    app.Configuration, migrationLogger);

if (credentialOptions.IsEphemeral)
{
    app.Logger.LogWarning(
        "No credential encryption key configured: using an ephemeral " +
        "Development key. Connected ad-account credentials will NOT " +
        "survive a restart. Set ADPILOT_CREDENTIAL_ENCRYPTION_KEY " +
        "(base64 32 bytes) to persist them.");
}

// Seed invocation (T5 design §6): explicit only — `--seed` seeds and
// exits; Seed:Enabled=true seeds then serves (Compose demo). Never
// implicit. The seeder itself refuses non-Development without an
// explicit override, loudly.
if (args.Contains("--seed") || seedOptions.Enabled)
{
    // Bounded retry on transient SQL failure (CI run 50667019942):
    // a timed-out/failed first-boot migration must not kill the
    // process before app.Run. Fresh scope per attempt; migrations
    // re-applied before each retry; exhausting retries throws —
    // seed was explicitly enabled, never serve unseeded silently.
    var report = await SeedStartupRetry.RunAsync(
        async ct =>
        {
            using var seedScope = app.Services.CreateScope();
            var seeder = seedScope.ServiceProvider
                .GetRequiredService<ISeedService>();
            return await seeder.RunAsync(ct);
        },
        ct => app.Services.ApplyMigrationsIfEnabledAsync(
            app.Configuration, migrationLogger, ct),
        app.Logger,
        cancellationToken: CancellationToken.None);
    app.Logger.LogInformation(
        "Seed complete: orgs +{OrgsCreated}/{OrgsExisting} existing, " +
        "users +{UsersCreated}/{UsersExisting}, memberships " +
        "+{MembershipsCreated}/{MembershipsExisting}, ad accounts " +
        "+{AccountsCreated}/{AccountsExisting}.",
        report.OrganizationsCreated, report.OrganizationsExisting,
        report.UsersCreated, report.UsersExisting,
        report.MembershipsCreated, report.MembershipsExisting,
        report.AdAccountsCreated, report.AdAccountsExisting);
    if (args.Contains("--seed"))
    {
        return;
    }
}

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<ProblemDetailsExceptionMiddleware>();
app.UseMiddleware<LoginRateLimitMiddleware>();
app.UseSerilogRequestLogging();
app.UseAuthentication();
// Claims -> ambient tenant scope before authorization/endpoints, so
// the EF filter, SaveChanges rules and session-context interceptor
// all read the same tenant (T3 design §1/§5 ordering rule).
app.UseMiddleware<TenantMiddleware>();
app.UseAuthorization();
app.MapControllers();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Liveness: process is up; no dependency checks.
app.MapHealthChecks("/api/v1/health/live", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = WriteHealthResponse,
});

// Readiness: SQL Server and Redis reachable; 503 naming the failed dependency.
app.MapHealthChecks("/api/v1/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = WriteHealthResponse,
});

app.Run();

static async Task WriteHealthResponse(HttpContext context, HealthReport report)
{
    context.Response.ContentType = "application/json";
    var payload = new
    {
        status = report.Status.ToString(),
        checks = report.Entries.Select(entry => new
        {
            name = entry.Key,
            status = entry.Value.Status.ToString(),
            description = entry.Value.Description,
        }),
    };
    await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
}

// Exposed so integration/spec tests can host the API in-process later.
public partial class Program;
