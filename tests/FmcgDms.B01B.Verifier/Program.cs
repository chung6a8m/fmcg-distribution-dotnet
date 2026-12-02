using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using FmcgDms.Api.Authentication;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;

// Test executable ONLY. The production/DEV API Program does not reference
// this assembly or map these three verifier routes. No launcher, seed,
// migration, reset, arbitrary URL/connection string or production identity.
if (!OperatingSystem.IsWindows() || args.Length != 2 ||
    !Guid.TryParseExact(args[0], "N", out Guid run) || run.ToString("N") != args[0] ||
    !int.TryParse(args[1], out int port) || port is < 1024 or > 65535 ||
    Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") != "IntegrationTest" ||
    Environment.GetEnvironmentVariable("B01B_VERIFIER_KEY") is not { Length: 64 } key ||
    !key.All(Uri.IsHexDigit))
    throw new InvalidOperationException("Requires Windows nonce-owned B01B verifier launch.");

string nonce = run.ToString("N");
string clock = Path.GetFullPath(Path.Combine(Path.GetTempPath(), nonce, "clock.utc"));
if (!File.Exists(clock))
    throw new InvalidOperationException("Missing owned test clock.");
string url = $"http://127.0.0.1:{port}";
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = [], EnvironmentName = "IntegrationTest", ContentRootPath = AppContext.BaseDirectory
});
// Fixed configuration only; do not inherit appsettings, env tenant routing,
// external worker configuration, Kestrel endpoints or connection overrides.
builder.Configuration.Sources.Clear();
var settings = new Dictionary<string, string?>
{
    ["urls"] = url,
    ["AllowedHosts"] = "127.0.0.1;localhost",
    ["SyntheticAuth:Enabled"] = "true",
    ["SyntheticAuth:SigningKey"] = key,
    ["SyntheticAuth:Issuer"] = "fmcg-synthetic-app00",
    ["SyntheticAuth:Audience"] = "fmcg-synthetic-app00",
    ["App02C1:Nonce"] = nonce,
    ["App02C2:DedicatedRuntime"] = "true",
    ["App02C6:ClockFile"] = clock,
    ["App02Worker:Enabled"] = "false",
    ["App03:Profile"] = App03A1Profile.SuccessorName,
    ["App03:DayBootstrap"] = App03A1Profile.DayBootstrapVersion,
    ["App03:Workspace"] = "true",
    ["App03:B01BVerifier"] = "true",
    ["App02D4:Profile"] = "D4-v0.1",
    ["App02D4:Nonce"] = nonce,
    ["App02D4:PartnerKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
    ["App02D4:Origin"] = url
};
foreach (int i in Enumerable.Range(1, 5)) settings[$"App02C{i}:Enabled"] = "true";
foreach (int i in Enumerable.Range(1, 4)) settings[$"App02D{i}:Enabled"] = "true";
foreach (int i in Enumerable.Range(1, 8)) settings[$"DevF{i:00}:Enabled"] = "true";
foreach (var (tenant, slot) in new[] { ("tenant-a", "A"), ("tenant-b", "B") })
    settings[$"TenantDatabases:{tenant}"] = new SqlConnectionStringBuilder
    {
        DataSource = @"(localdb)\MSSQLLocalDB",
        InitialCatalog = $"Fmcg_App00_{nonce}_{slot}",
        IntegratedSecurity = true,
        Encrypt = false,
        TrustServerCertificate = true,
        Pooling = false
    }.ConnectionString;
builder.Configuration.AddInMemoryCollection(settings);
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
SyntheticAuth.Configure(builder);
builder.Services.AddSingleton<TenantConnections>();
builder.Services.AddScoped<App01a2CommandService>();
builder.Services.AddScoped<App01dCashierUnloadService>();

var app = builder.Build();
var connections = app.Services.GetRequiredService<TenantConnections>();
if (!App03A1Profile.Enabled(app.Configuration, app.Environment) ||
    !connections.UsesB01BVerifier || !connections.UsesApp05Successor ||
    !App02d2Runtime.Enabled(app.Configuration, app.Environment) ||
    !App02d3Runtime.Enabled(app.Configuration, app.Environment) ||
    !App02d4Runtime.Enabled(app.Configuration, app.Environment))
    throw new InvalidOperationException("Unsupported verifier profile.");
// Same server startup ownership/schema checks as the API. Read-only: this
// executable can only open existing, exact nonce/tenant-bound databases.
await App03A1Profile.VerifyTenantCatalog(connections, nonce, CancellationToken.None);
await App02d2Runtime.VerifyTenantCatalog(connections, CancellationToken.None);
await App02d3Runtime.VerifyTenantCatalog(connections, CancellationToken.None);
await new App02d4Runtime(connections, app.Configuration, app.Environment).Verify(CancellationToken.None);

app.Use(async (context, next) =>
{
    if (context.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip) ||
        context.Connection.LocalPort != port || context.Request.Headers.ContainsKey("X-Tenant-Id"))
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    try { await next(); }
    catch (UnauthorizedAccessException) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = 403;
    }
});
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { scope = "B01B_TEST_PROCESS_ONLY", nonce, pid = Environment.ProcessId }));
// Reuse the exact existing D1 grant/load lookup, C3 readiness, legacy
// commands and D3 route mappings. No D2 sale or finance provider is mapped.
App02d1GrantRoutes.Map(app, credit: false);
App02d1LoadRoutes.Map(app);
App02c3Routes.Map(app);
App02d3Routes.Map(app, settlement: true);
var verifier = app.MapGroup("/__b01b-verifier").RequireAuthorization("SyntheticWarehouse");
verifier.MapPost("/quota", async (GrantBQuotaCommand input, ClaimsPrincipal user,
    App01a2CommandService service, CancellationToken ct) =>
    App02c2Routes.Response(await service.GrantB01BQuota(user, input, ct)));
verifier.MapPost("/open", async (B01BOpenVehicleInput input, ClaimsPrincipal user,
    App01a2CommandService service, CancellationToken ct) =>
    App02c2Routes.Response(await service.OpenB01BVehicle(user, input, ct)));
verifier.MapPost("/load", async (C3LoadInput input, ClaimsPrincipal user,
    App01a2CommandService service, CancellationToken ct) =>
    App02c2Routes.Response(await service.LoadB01B(user, input, ct)));
await app.RunAsync();
