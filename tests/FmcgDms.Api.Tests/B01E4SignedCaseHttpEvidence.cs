using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using FmcgDms.Api.Authentication;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FmcgDms.Api.Tests;

// Real loopback Kestrel, production JWT validation and D3 route registration.
// Focused host: not full Program startup, persistent launcher, UI or Owner admission.
internal sealed class B01E4SignedCaseHttpEvidence : IAsyncDisposable
{
    private const string Prefix="/api/synthetic/app02d3/case-work";
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private readonly WebApplication app;
    private readonly HttpClient client;
    private readonly Dictionary<(string Tenant,string Actor,string Role),string> tokens;
    private readonly List<object> requests;

    private B01E4SignedCaseHttpEvidence(WebApplication app,HttpClient client,
        Dictionary<(string,string,string),string> tokens,List<object> requests)
    { this.app=app;this.client=client;this.tokens=tokens;this.requests=requests; }

    internal static async Task<B01E4SignedCaseHttpEvidence> Start(IConfiguration cfg,
        B01E4TrialCaseAdmission.Binding binding,SqlScratchFixture scratch,string tenant,Guid trip,string clock,
        List<object> issued,List<object> requests,CancellationToken ct)
    {
        string key=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string peer=tenant=="tenant-a"?"tenant-b":"tenant-a";
        SqlConnection Connect(string t)=>new(t=="tenant-a"?scratch.TenantAConnectionString:scratch.TenantBConnectionString);
        var day=App02c6Clock.Read(clock).AddHours(7).Date;
        var tokens=new Dictionary<(string,string,string),string>();
        void Sign(string t,string actor,string purpose) =>
            tokens.Add((t,actor,purpose),SqlScratchFixture.IssueSyntheticToken(t,actor,[purpose],signingKey:key));
        foreach(bool maker in new[]{true,false})
        {
            var selected=await App03TrialCaseIdentity.SelectWorkCredential(binding,tenant,trip,maker,day,Connect,ct);
            Assert.NotNull(selected);
            Assert.Equal(trip,selected.TripId);
            Assert.Equal("trial-case-"+(maker?"maker-":"checker-")+trip.ToString("N"),selected.ActorId);
            string purpose=maker?App03TrialCaseIdentity.WorkMakerPurpose:App03TrialCaseIdentity.WorkCheckerPurpose;
            Assert.Equal(App03TrialCaseIdentity.WorkRole(purpose),selected.RoleCode);
            Sign(tenant,selected.ActorId,purpose);
            issued.Add(new {tenant,trip,actorId=selected.ActorId,roleCode=selected.RoleCode,purpose});
        }
        Assert.Null(await App03TrialCaseIdentity.SelectWorkCredential(binding,peer,trip,true,day,Connect,ct));
        Assert.Null(await App03TrialCaseIdentity.SelectWorkCredential(binding,tenant,Guid.NewGuid(),false,day,Connect,ct));
        string makerActor="trial-case-maker-"+trip.ToString("N");
        // Deliberately signed negative claims, not issued work credentials.
        Sign(tenant,makerActor,App03TrialCaseIdentity.MakerPurpose);
        Sign(tenant,makerActor,"cashier_supervisor");
        Sign(peer,makerActor,App03TrialCaseIdentity.WorkMakerPurpose);

        var builder=WebApplication.CreateBuilder(new WebApplicationOptions {EnvironmentName="IntegrationTest",Args=[]});
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(cfg.AsEnumerable().Where(x=>x.Value is not null));
        builder.Configuration["SyntheticAuth:SigningKey"]=key;
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        SyntheticAuth.Configure(builder);
        builder.Services.AddSingleton<TenantConnections>();
        builder.Services.AddScoped<App01dCashierUnloadService>();
        var app=builder.Build();
        try
        {
            var connections=app.Services.GetRequiredService<TenantConnections>();
            Assert.True(connections.UsesTrialCaseWork);
            Assert.False(connections.UsesOwnerB01Warehouse);
            Assert.False(connections.UsesB01BVerifier);
            Assert.False(connections.UsesB01DVerifier);
            foreach(string t in new[]{"tenant-a","tenant-b"})
            {
                await using var db=Connect(t);
                await db.OpenAsync(ct);
                await connections.VerifyTrialBinding(db,t,ct);
            }
            app.Use(async (context,next)=>
            {
                try { await next(); }
                catch(UnauthorizedAccessException)
                {
                    if(context.Response.HasStarted) throw;
                    context.Response.StatusCode=403;
                }
            });
            app.UseAuthentication();
            app.UseAuthorization();
            App02d3Routes.Map(app,settlement:true,ownerWarehouse:false,trialCaseWork:true);
            await app.StartAsync(ct);
            var client=new HttpClient {BaseAddress=new Uri(app.Urls.Single()),Timeout=TimeSpan.FromSeconds(3)};
            return new(app,client,tokens,requests);
        }
        catch { await app.DisposeAsync();throw; }
    }

    private async Task<T?> Send<T>(ClaimsPrincipal principal,HttpMethod method,string route,
        W3CCaseWorkInput? input,CancellationToken ct) where T:class
    {
        string tenant=principal.FindFirst("tenant_id")!.Value,actor=principal.FindFirst("actor_id")!.Value,
            role=principal.FindFirst("synthetic_role")!.Value;
        using var request=new HttpRequestMessage(method,route);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",tokens[(tenant,actor,role)]);
        if(input is not null) request.Content=JsonContent.Create(input,options:Json);
        using var response=await client.SendAsync(request,ct);
        int status=(int)response.StatusCode;
        JsonElement? body=null;
        if(status is 200 or 409)
        {
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            body=json.RootElement.Clone();
        }
        requests.Add(new {tenant,actorId=actor,purpose=role,method=method.Method,route,input,status,body});
        if(status is 401 or 403)
        {
            Assert.Equal(role==App03TrialCaseIdentity.MakerPurpose?401:403,status);
            throw new UnauthorizedAccessException("Signed HTTP denial.");
        }
        if(status==404 && method==HttpMethod.Get && route!=Prefix) return null;
        Assert.True(status is 200 or 409,"Unexpected CASE HTTP status: "+status);
        return body!.Value.Deserialize<T>(Json);
    }

    internal async Task<B01E3W3CCaseWork.WorkItem[]> List(ClaimsPrincipal p,CancellationToken ct) =>
        (await Send<B01E3W3CCaseWork.WorkItem[]>(p,HttpMethod.Get,Prefix,null,ct))!;
    internal async Task<W3CCaseWorkResult> Record(ClaimsPrincipal p,W3CCaseWorkInput input,CancellationToken ct) =>
        (await Send<W3CCaseWorkResult>(p,HttpMethod.Post,Prefix+"/actions",input,ct))!;
    internal Task<W3CCaseWorkResult?> Lookup(ClaimsPrincipal p,Guid trip,Guid id,Guid cmd,CancellationToken ct) =>
        Send<W3CCaseWorkResult>(p,HttpMethod.Get,$"{Prefix}/{trip:D}/{id:D}/commands/{cmd:D}",null,ct);

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        try { await app.StopAsync(CancellationToken.None); }
        finally { await app.DisposeAsync(); }
    }
}
