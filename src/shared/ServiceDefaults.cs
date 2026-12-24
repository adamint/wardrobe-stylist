using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Cloakroom;

public static class ServiceDefaults
{
    public const string ActivitySourceName = "Cloakroom";
    public static readonly System.Diagnostics.ActivitySource Activity = new(ActivitySourceName);

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddFilter("Azure.Core", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
        // "Request starting" and YARP's "Proxying to" lines include the full query string, which can carry OAuth parameters.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("Yarp.ReverseProxy.Forwarder", LogLevel.Warning);
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation())
            .WithTracing(tracing => tracing
                .AddSource(ActivitySourceName)
                .AddSource("Azure.*")
                .AddAspNetCoreInstrumentation(o =>
                {
                    o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health") && !ctx.Request.Path.StartsWithSegments("/alive");
                    // Query strings can carry OAuth codes, so never export them.
                    o.EnrichWithHttpRequest = (activity, _) => activity.SetTag("url.query", null);
                })
                .AddHttpClientInstrumentation(o => o.EnrichWithHttpRequestMessage = (activity, _) => activity.SetTag("url.full", null)));

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        builder.Services.AddHealthChecks().AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);
        builder.Services.AddServiceDiscovery();
        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            http.AddStandardResilienceHandler();
            http.AddServiceDiscovery();
        });

        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        app.MapHealthChecks("/health");
        app.MapHealthChecks("/alive", new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") });
        return app;
    }
}

// Stored media types can come from an imported export, so they aren't trusted. Only raster images render at the app
// origin. Everything else downloads as opaque bytes, and the sandbox policy stops any document from running script.
public static class MediaPolicy
{
    public const string ContentSecurityPolicy = "default-src 'none'; img-src 'self' data:; sandbox";

    // Formats ChatGPT and every browser can show.
    private static readonly string[] WebImages = ["image/jpeg", "image/png", "image/webp", "image/gif"];
    // HEIC can't carry script, and Safari shows it inline.
    private static readonly string[] InlineImages = [.. WebImages, "image/heic", "image/heif"];

    public static bool IsWebImage(string? contentType) => WebImages.Contains(Normalize(contentType));

    public static bool IsInline(string? contentType) => InlineImages.Contains(Normalize(contentType));

    public static string SafeContentType(string? contentType) => IsInline(contentType) ? Normalize(contentType) : "application/octet-stream";

    public static void Apply(Microsoft.AspNetCore.Http.HttpResponse response, string? contentType)
    {
        var headers = response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        if (!IsInline(contentType)) headers.ContentDisposition = "attachment";
        response.ContentType = SafeContentType(contentType);
    }

    private static string Normalize(string? contentType) => (contentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
}
