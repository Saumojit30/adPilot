using System.Text;
using System.Text.Json;
using AdPilot.Api.Diagnostics;
using AdPilot.Api.Identity;
using AdPilot.Api.Tenancy;
using AdPilot.Application.Identity;
using AdPilot.Application.Tenancy;
using Microsoft.AspNetCore.Authorization;
using AdPilot.Infrastructure.HealthChecks;
using AdPilot.Infrastructure.Identity;
using AdPilot.Infrastructure.MembershipAccess;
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
await app.Services.ApplyMigrationsIfEnabledAsync(
    app.Configuration,
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AdPilot.Api.Migrations"));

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
