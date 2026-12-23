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

builder.AddDotnetProject("worker", "src/worker/worker.cs")
    .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
    .WithHttpHealthCheck("/health")
    .WithReference(db).WaitFor(db)
    .WithReference(blobs).WaitFor(blobs)
    .WithReference(queues).WaitFor(queues)
    .WaitFor(api);

builder.AddDotnetProject("web", "src/web/web.cs")
    .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints()
    .WithReference(api)
    .WaitFor(api);

builder.Build().Run();
