#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:package Aspire.Microsoft.EntityFrameworkCore.SqlServer@17.0.2
#:package Aspire.Azure.Storage.Blobs@17.0.2
#:package Aspire.Azure.Storage.Queues@17.0.2
#:package Azure.Communication.Email@1.1.0
#:package Microsoft.AspNetCore.DataProtection.EntityFrameworkCore@11.0.1
#:package ModelContextProtocol.AspNetCore@2.4.1
#:package OpenTelemetry.Extensions.Hosting@1.22.0
#:package OpenTelemetry.Exporter.OpenTelemetryProtocol@1.22.0
#:package OpenTelemetry.Instrumentation.AspNetCore@1.21.0
#:package OpenTelemetry.Instrumentation.Http@1.21.0
#:package OpenTelemetry.Instrumentation.Runtime@1.12.0
#:package Microsoft.Extensions.ServiceDiscovery@11.1.0
#:package Microsoft.Extensions.Http.Resilience@11.1.0
#:package Microsoft.Bcl.Cryptography@11.0.1
#:package SkiaSharp@4.153.1
#:package SkiaSharp.NativeAssets.Linux.NoDependencies@4.153.1
#:property PublishAot=false
#:property UserSecretsId=cloakroom-api
#:include ../shared/*.cs
#:include features/*.cs

using Cloakroom;
using Cloakroom.Api;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

builder.Services.AddDbContext<CloakroomDb>(o => o.UseSqlServer(
    builder.Configuration.GetConnectionString("cloakroomdb"),
    // EF's defaults: 6 retries with waits of about 0, 1, 3, 7, 15 and 30 seconds, so a query rides out most of a serverless
    // resume. Even with 15-second connect timeouts on every attempt that's under 3 minutes, inside the 240-second
    // Container Apps ingress timeout. When it still fails, UseWakingResponses tells the client to try again.
    sql => sql.EnableRetryOnFailure()));
builder.EnrichSqlServerDbContext<CloakroomDb>();
builder.AddAzureBlobServiceClient("blobs");
builder.AddAzureQueueServiceClient("queues");

builder.Services.AddDataProtection().PersistKeysToDbContext<CloakroomDb>().SetApplicationName("cloakroom");
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    // Requests come through web's proxy, or from the Cloudflare Worker through Container Apps ingress, which both set
    // these. Links and OAuth metadata use Cloakroom:PublicOrigin when it's set, so a forged host can't change them.
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase));
    o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.Configure<CloakroomOptions>(builder.Configuration.GetSection("Cloakroom"));
builder.Services.AddCloakroomAuth();
builder.Services.AddHttpClient("weather", c => c.Timeout = TimeSpan.FromSeconds(10));
// One try per link: the default retries would multiply outbound calls to shops.
#pragma warning disable EXTEXP0001
builder.Services.AddHttpClient("fetch", c =>
{
    c.Timeout = TimeSpan.FromSeconds(8);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Cloakroom/1.0 (+private family wardrobe)");
}).ConfigurePrimaryHttpMessageHandler(SafeFetch.CreateHandler).RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001

builder.Services.AddScoped<CurrentAccount>();
builder.Services.AddScoped<MediaStore>();
builder.Services.AddScoped<JobQueue>();
builder.Services.AddScoped<GarmentService>();
builder.Services.AddScoped<CatalogRedoService>();
builder.Services.AddScoped<ListingService>();
builder.Services.Configure<WebIqOptions>(builder.Configuration.GetSection("Cloakroom:WebIq"));
builder.Services.AddScoped<OutfitService>();
builder.Services.AddScoped<LookRanker>();
builder.Services.AddScoped<GarmentLooksService>();
builder.Services.AddSingleton<PlaceCache>();
builder.Services.AddScoped<PlaceSearch>();
builder.Services.AddScoped<WeatherService>();
builder.Services.AddScoped<TodayService>();
builder.Services.AddScoped<TripService>();
builder.Services.AddScoped<StylistService>();
builder.Services.AddScoped<SizingService>();
builder.Services.AddScoped<VisualizerService>();
builder.Services.AddScoped<MockupService>();
builder.Services.AddSingleton<MockupCache>();
builder.Services.AddScoped<ShareService>();
builder.Services.AddRecentlyDeleted();
builder.Services.AddScoped<LinkBuilder>();
builder.Services.AddScoped<ReceiptService>();
builder.Services.AddAiBudget();
builder.Services.AddPasswordResets(builder.Configuration, builder.Environment);
builder.Services.AddReminders(builder.Configuration, builder.Environment);
builder.Services.AddCloakroomMcp();

builder.Services.AddSingleton<StartupGate>();
var app = builder.Build();

// The database can take most of a minute to resume, so the api listens straight away and requests wait for it (see StartupGate).
_ = app.Services.GetRequiredService<StartupGate>().EnsureAsync();

app.UseForwardedHeaders();
app.Use((context, next) =>
{
    // From the Cloudflare Worker the nearest hop is a Cloudflare address, and the Worker forwards the visitor's address
    // just before it. Take that one so rate limits count visitors, not Cloudflare data centers.
    if (Cloudflare.ClientBehind(context.Connection.RemoteIpAddress, context.Request.Headers["X-Forwarded-For"]) is { } client)
        context.Connection.RemoteIpAddress = client;
    return next(context);
});
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (ServiceException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = ex.Status;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
});
app.UseWakingResponses();
app.UseStartupGate();
app.UseAuthentication();
app.UseMiddleware<AccountScopeMiddleware>();
app.UseRecentlyDeletedPurge();
app.UseAuthorization();

app.MapDefaultEndpoints();
app.MapWakeEndpoint();
app.MapAuthEndpoints();
app.MapGarmentEndpoints();
app.MapCatalogRedoEndpoints();
app.MapListingEndpoints();
app.MapOutfitEndpoints();
app.MapGarmentLookEndpoints();
app.MapTodayEndpoints();
app.MapTripEndpoints();
app.MapPlaceEndpoints();
app.MapStylistEndpoints();
app.MapSizingEndpoints();
app.MapVisualizerEndpoints();
app.MapMockupEndpoints();
app.MapShareEndpoints();
app.MapReminderEndpoints();
app.MapReceiptEndpoints();
app.MapAiUsageEndpoints();
app.MapRecentlyDeletedEndpoints();
app.MapOAuthEndpoints();
app.MapCloakroomMcp();

app.Run();
