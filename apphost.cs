#:package Aspire.Hosting.AppHost@17.0.2
#:package Aspire.Hosting.Dotnet@17.0.2
#:package Aspire.Hosting.Azure.Sql@17.0.2
#:package Aspire.Hosting.Azure.Storage@17.0.2
#:package Aspire.Hosting.Azure.AppContainers@17.0.2
#:property UserSecretsId=cloakroom-apphost

var builder = DistributedApplication.CreateBuilder(args);

// Azure Container Apps hosts api, worker and web when deployed with `aspire deploy`.
builder.AddAzureContainerAppEnvironment("cloakroom-env");

// Azure SQL in Azure, SQL Server in a container locally.
var sql = builder.AddAzureSqlServer("sql")
    .RunAsContainer(c => c.WithLifetime(ContainerLifetime.Persistent).WithDataVolume());
var db = sql.AddDatabase("cloakroomdb");

// Private Blob Storage for photos and Queue Storage for photo processing jobs. Azurite locally.
var storage = builder.AddAzureStorage("storage")
    .RunAsEmulator(e => e.WithLifetime(ContainerLifetime.Persistent).WithDataVolume());
var blobs = storage.AddBlobs("blobs");
var queues = storage.AddQueues("queues");

// The first account signs up with this code and becomes the household admin.
var adminInviteCode = builder.AddParameter("admin-invite-code", secret: true);
var adminEmail = builder.AddParameter("admin-email");

var api = builder.AddDotnetProject("api", "src/api/api.cs")
    .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
    .WithHttpHealthCheck("/health")
    .WithReference(db).WaitFor(db)
    .WithReference(blobs).WaitFor(blobs)
    .WithReference(queues).WaitFor(queues)
    .WithEnvironment("Cloakroom__AdminInviteCode", adminInviteCode)
    .WithEnvironment("Cloakroom__AdminEmail", adminEmail);

var worker = builder.AddDotnetProject("worker", "src/worker/worker.cs")
    .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
    .WithHttpHealthCheck("/health")
    .WithReference(db).WaitFor(db)
    .WithReference(blobs).WaitFor(blobs)
    .WithReference(queues).WaitFor(queues)
    .WaitFor(api);

// Optional AI providers, wired only when configured, so the app runs fully without them.
// Set Parameters:ai-endpoint (and ai-key, ai-model) for stylist replies,
// and Parameters:image-endpoint (and image-key, image-model) for try-on previews.
if (!string.IsNullOrWhiteSpace(builder.Configuration["Parameters:ai-endpoint"]))
{
    var aiEndpoint = builder.AddParameter("ai-endpoint");
    var aiKey = builder.AddParameter("ai-key", secret: true);
    var aiModel = builder.AddParameter("ai-model");
    api.WithEnvironment("Cloakroom__Ai__Endpoint", aiEndpoint)
        .WithEnvironment("Cloakroom__Ai__Key", aiKey)
        .WithEnvironment("Cloakroom__Ai__Model", aiModel);
}
if (!string.IsNullOrWhiteSpace(builder.Configuration["Parameters:image-endpoint"]))
{
    var imageEndpoint = builder.AddParameter("image-endpoint");
    var imageKey = builder.AddParameter("image-key", secret: true);
    var imageModel = builder.AddParameter("image-model");
    foreach (var service in new[] { api, worker })
    {
        service.WithEnvironment("Cloakroom__Ai__ImageEndpoint", imageEndpoint)
            .WithEnvironment("Cloakroom__Ai__ImageKey", imageKey)
            .WithEnvironment("Cloakroom__Ai__ImageModel", imageModel);
    }
}

builder.AddDotnetProject("web", "src/web/web.cs")
    .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints()
    .WithReference(api)
    .WaitFor(api);

builder.Build().Run();
