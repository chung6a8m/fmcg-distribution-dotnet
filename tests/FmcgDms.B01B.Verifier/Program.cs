using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using FmcgDms.Api.Authentication;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.FileProviders;

// Test executable ONLY. The production/DEV API Program does not reference
// this assembly or map these three verifier routes. No launcher, seed,
// migration, reset, arbitrary URL/connection string or production identity.
bool b01e = args.Length == 3 && args[2] == "b01e";
bool b01d = b01e || (args.Length == 3 && args[2] == "b01d");
bool browser = b01d && Environment.GetEnvironmentVariable("B01D_VERIFIER_BROWSER") == "1";
if (!OperatingSystem.IsWindows() || (args.Length != 2 && !b01d) ||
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
    ["App03:B01DVerifier"] = b01d ? "true" : "false",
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
if (b01d)
{
    builder.Services.AddScoped<App01c2BPostingService>();
    builder.Services.AddScoped<App02c1Service>();
    builder.Services.AddSingleton<App02d4Runtime>();
}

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
if (browser)
{
    // Only serve the fixed, built application in the nonce-owned, loopback
    // test host; no configurable directory and no API catch-all fallback.
    string? root = AppContext.BaseDirectory;
    while (root is not null && !File.Exists(Path.Combine(root, "FmcgDms.slnx")))
        root = Directory.GetParent(root)?.FullName;
    if (root is null) throw new InvalidOperationException("Cannot locate solution root.");
    string dist = Path.Combine(root, "web", "dist");
    string index = Path.Combine(dist, "index.html");
    if (!File.Exists(index)) throw new InvalidOperationException("B01D browser requires the built web app.");
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(dist) });
    app.MapGet("/work/b-sale", () => Results.File(index, "text/html"));
    if (b01e)
    {
        foreach (string route in new[] { "customers", "commercial-b", "settlement", "finance",
            "trip-close", "load", "delivery", "owner" })
            app.MapGet("/work/" + route, () => Results.File(index, "text/html"));
        app.MapGet("/qualification/b01e3", () => Results.Content(B01E3QualificationPage.Html, "text/html"));
    }
}
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health/live", () => b01d
    ? Results.Ok(new { status = "live", scope = "APP-00A", businessWrites = false,
        workspaceProfile = App03A1Profile.SuccessorName, verifierScope = b01e ? "B01E_TEST_PROCESS_ONLY" : "B01D_TEST_PROCESS_ONLY", nonce, pid = Environment.ProcessId })
    : Results.Ok(new { scope = "B01B_TEST_PROCESS_ONLY", nonce, pid = Environment.ProcessId }));
if (b01d)
{
    App02d2Routes.Map(app, isolatedVerifier: true);
    App02c1Routes.Map(app, visits: true);
    if (browser || b01e) App03WorkspaceRoutes.Map(app, clock, field: true, settlement: true, finance: true);
}
if (b01e)
{
    App05CloseReadiness.Map(app);
    B01E3WitnessRoutes.Map(app);
    App02c4Routes.Map(app); // Existing C4 authority; isolated B01E verifier only.
    // LoadWorkspace and DeliveryWorkspace use the real C2 session on
    // connect. Register only the authenticated read, not C2 write routes.
    App02c2Routes.MapSession(app.MapGroup("/api/synthetic/app02c2").RequireAuthorization(),
        visits: true, app03A1: true);
    app.Services.GetRequiredService<App02d4Runtime>().Map(app);
}
// Reuse the exact existing D1 grant/load lookup, C3 readiness, legacy
// commands and D3 route mappings. D2 is mapped only for explicit B01D/B01E;
// B01E also admits the existing synthetic D4 loopback stub and APP-05.
// No real finance provider or non-loopback listener is mapped.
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
