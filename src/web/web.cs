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
#:include ../shared/PublicOrigin.cs

using Cloakroom;
using Microsoft.AspNetCore.HttpOverrides;
using Yarp.ReverseProxy.Configuration;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 160 * 1024 * 1024);
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    // Container Apps ingress terminates TLS and keeps the public Host. Take the scheme and client address it forwards,
    // so YARP passes https and the real client on to the api for OAuth metadata, links, secure cookies and rate limits.
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

// Everything the api serves is proxied from this origin, so cookies, OAuth and MCP all share one URL.
string[] apiPaths = ["/api/{**rest}", "/media/{**rest}", "/mcp", "/mcp/{**rest}", "/oauth/{**rest}", "/.well-known/{**rest}"];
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

app.UseForwardedHeaders();
// With a public origin set, pages opened on any other host (like the Container Apps address) move to it, so people,
// cookies and OAuth all settle on one address. The api paths stay put so clients still using this address keep working.
if (PublicOrigin.From(app.Configuration) is { } publicOrigin)
{
    var publicHost = new Uri(publicOrigin).Authority;
    string[] stayPut = ["/api", "/media", "/mcp", "/oauth", "/.well-known", "/health", "/alive"];
    app.Use((context, next) =>
    {
        var request = context.Request;
        if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            && !string.Equals(request.Host.Value, publicHost, StringComparison.OrdinalIgnoreCase)
            && !stayPut.Any(p => request.Path.StartsWithSegments(p)))
        {
            context.Response.Redirect(publicOrigin + request.PathBase + request.Path + request.QueryString, permanent: true);
            return Task.CompletedTask;
        }
        return next(context);
    });
}
app.Use(async (context, next) =>
{
    // Set at the last moment so these replace anything copied from a proxied response.
    context.Response.OnStarting(() =>
    {
        var response = context.Response;
        var headers = response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        headers.XFrameOptions = "DENY";
        headers["Permissions-Policy"] = "camera=(self), geolocation=()";
        if (context.Request.Path.StartsWithSegments("/api/media") || context.Request.Path.StartsWithSegments("/media"))
            MediaPolicy.Apply(response, response.ContentType);
        else if (!context.Request.Path.StartsWithSegments("/mcp"))
            headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'; form-action 'self' https: http://localhost:* http://127.0.0.1:*; frame-ancestors 'none'; base-uri 'none'";
        return Task.CompletedTask;
    });
    await next();
});

app.MapDefaultEndpoints();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Modules and the manifest revalidate on every load so an update never runs alongside stale imports.
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl =
        Path.GetExtension(ctx.File.Name) is ".html" or ".js" or ".css" or ".webmanifest" ? "no-cache" : "public, max-age=86400",
});
app.MapReverseProxy();
app.MapFallbackToFile("index.html");
app.Run();
