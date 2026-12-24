#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:package Aspire.Microsoft.EntityFrameworkCore.SqlServer@17.0.2
#:package Aspire.Azure.Storage.Blobs@17.0.2
#:package Aspire.Azure.Storage.Queues@17.0.2
#:package Azure.Communication.Email@1.1.0
#:package Microsoft.AspNetCore.DataProtection.EntityFrameworkCore@11.0.1
#:package SkiaSharp@4.153.1
#:package SkiaSharp.NativeAssets.Linux.NoDependencies@4.153.1
#:package OpenTelemetry.Extensions.Hosting@1.22.0
#:package OpenTelemetry.Exporter.OpenTelemetryProtocol@1.22.0
#:package OpenTelemetry.Instrumentation.AspNetCore@1.21.0
#:package OpenTelemetry.Instrumentation.Http@1.21.0
#:package OpenTelemetry.Instrumentation.Runtime@1.12.0
#:package Microsoft.Extensions.ServiceDiscovery@11.1.0
#:package Microsoft.Extensions.Http.Resilience@11.1.0
#:package Microsoft.Bcl.Cryptography@11.0.1
#:property PublishAot=false
#:include ../shared/*.cs
#:include processing/*.cs

using Cloakroom;
using Cloakroom.Worker;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.AddDbContext<CloakroomDb>(o => o.UseSqlServer(
    builder.Configuration.GetConnectionString("cloakroomdb"),
    sql => sql.EnableRetryOnFailure()));
builder.EnrichSqlServerDbContext<CloakroomDb>();
builder.AddAzureBlobServiceClient("blobs");
builder.AddAzureQueueServiceClient("queues");
// Image edits are slow and paid, so no automatic retries and a longer timeout than the defaults.
#pragma warning disable EXTEXP0001
builder.Services.AddHttpClient("images", c => c.Timeout = TimeSpan.FromMinutes(3)).RemoveAllResilienceHandlers();
// Shop pages, the Wayback Machine and the optional web search: short timeout, one try, private addresses refused.
builder.Services.AddHttpClient(ListingFetcher.ClientName, c =>
{
    c.Timeout = TimeSpan.FromSeconds(15);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; Cloakroom/1.0; +private family wardrobe)");
    c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.8");
}).ConfigurePrimaryHttpMessageHandler(SafeFetch.CreateHandler).RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
builder.Services.AddScoped<ListingFetcher>();
builder.Services.Configure<WebIqOptions>(builder.Configuration.GetSection("Cloakroom:WebIq"));
builder.Services.AddScoped<JobProcessor>();
builder.Services.AddAiBudget();
builder.Services.AddHostedService<QueueWorker>();
// Optional email reminders and digests: ticks wait in their own queue until they're due.
builder.Services.AddHttpClient("weather", c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddCloakroomEmail(builder.Configuration, builder.Environment);
builder.Services.AddReminderCore();
builder.Services.AddHostedService<ReminderQueueWorker>();

var app = builder.Build();
app.MapDefaultEndpoints();
app.Run();
