#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:package Yarp.ReverseProxy@2.3.0
#:package Microsoft.Extensions.ServiceDiscovery.Yarp@11.1.0
#:package OpenTelemetry.Extensions.Hosting@1.22.0
#:package OpenTelemetry.Exporter.OpenTelemetryProtocol@1.22.0
#:package OpenTelemetry.Instrumentation.AspNetCore@1.21.0
#:package OpenTelemetry.Instrumentation.Http@1.21.0
#:package OpenTelemetry.Instrumentation.Runtime@1.12.0
#:package Microsoft.Extensions.ServiceDiscovery@11.1.0
#:package Microsoft.Extensions.Http.Resilience@11.1.0
#:property PublishAot=false
#:include ../shared/ServiceDefaults.cs

using Cloakroom;
using Yarp.ReverseProxy.Configuration;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 160 * 1024 * 1024);

// Everything the api serves is proxied from this origin, so cookies, OAuth and MCP all share one URL.
string[] apiPaths = ["/api/{**rest}", "/mcp", "/mcp/{**rest}", "/oauth/{**rest}", "/.well-known/{**rest}"];
builder.Services.AddReverseProxy()
    .LoadFromMemory(
        apiPaths.Select((path, i) => new RouteConfig { RouteId = $"api-{i}", ClusterId = "api", Match = new RouteMatch { Path = path } }).ToList(),
        [new ClusterConfig
        {
            ClusterId = "api",
            Destinations = new Dictionary<string, DestinationConfig> { ["api"] = new() { Address = "http://api" } },
            HttpRequest = new Yarp.ReverseProxy.Forwarder.ForwarderRequestConfig { ActivityTimeout = TimeSpan.FromMinutes(5) },
        }])
    .AddServiceDiscoveryDestinationResolver();

var app = builder.Build();

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["Referrer-Policy"] = "same-origin";
    headers["X-Frame-Options"] = "DENY";
    headers["Permissions-Policy"] = "camera=(self), geolocation=()";
    if (!context.Request.Path.StartsWithSegments("/mcp"))
        headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'; form-action 'self' https: http://localhost:* http://127.0.0.1:*; frame-ancestors 'none'; base-uri 'none'";
    await next();
});

app.MapDefaultEndpoints();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Modules revalidate on every load so an update never runs alongside stale imports.
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl =
        Path.GetExtension(ctx.File.Name) is ".html" or ".js" or ".css" ? "no-cache" : "public, max-age=86400",
});
app.MapReverseProxy();
app.MapFallbackToFile("index.html");
app.Run();
