#:package Aspire.Hosting.AppHost@17.0.2
#:package Aspire.Hosting.Dotnet@17.0.2
#:package Aspire.Hosting.Azure.Sql@17.0.2
#:package Aspire.Hosting.Azure.Storage@17.0.2
#:package Aspire.Hosting.Azure.AppContainers@17.0.2
#:property UserSecretsId=cloakroom-apphost

using Azure.Provisioning;
using Azure.Provisioning.AppContainers;
using Azure.Provisioning.OperationalInsights;
using Azure.Provisioning.Storage;

var builder = DistributedApplication.CreateBuilder(args);

// Azure Container Apps hosts api, worker and web when deployed with `aspire deploy`.
// Sized for a household: everything scales to zero when nobody's using it, and logging has a daily cap.
// The managed Aspire dashboard is off because it runs all the time. Turn it on with WithDashboard(true) while debugging.
builder.AddAzureContainerAppEnvironment("cloakroom-env")
    .WithDashboard(false)
    .ConfigureInfrastructure(infra =>
    {
        foreach (var workspace in infra.GetProvisionableResources().OfType<OperationalInsightsWorkspace>())
        {
            workspace.RetentionInDays = 30;
            // 0.15 GB a day stays inside the 5 GB a month that Log Analytics doesn't charge for.
            workspace.WorkspaceCapping = new OperationalInsightsWorkspaceCapping { DailyQuotaInGB = 0.15 };
        }
    });

// Azure SQL in Azure, SQL Server in a container locally.
var sql = builder.AddAzureSqlServer("sql")
    .RunAsContainer(c => c.WithLifetime(ContainerLifetime.Persistent).WithDataVolume());
var db = sql.AddDatabase("cloakroomdb");

// Private Blob Storage for photos and Queue Storage for photo processing jobs. Azurite locally.
// Locally redundant storage: about half the price of the geo-redundant default.
var storage = builder.AddAzureStorage("storage")
    .RunAsEmulator(e => e.WithLifetime(ContainerLifetime.Persistent).WithDataVolume())
    .ConfigureInfrastructure(infra =>
    {
        foreach (var account in infra.GetProvisionableResources().OfType<StorageAccount>())
            account.Sku = new StorageSku { Name = StorageSkuName.StandardLrs };
    });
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
    .WithEnvironment("Cloakroom__AdminEmail", adminEmail)
    .PublishAsAzureContainerApp((_, app) => ScaleToZero(app, 2));

var worker = builder.AddDotnetProject("worker", "src/worker/worker.cs")
    .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
    .WithHttpHealthCheck("/health")
    .WithReference(db).WaitFor(db)
    .WithReference(blobs).WaitFor(blobs)
    .WithReference(queues).WaitFor(queues)
    .WaitFor(api)
    .PublishAsAzureContainerApp((infra, app) =>
    {
        // The worker only runs while photo jobs are waiting in the queue.
        ScaleToZero(app, 1);
        var identity = infra.GetProvisionableResources().OfType<ProvisioningParameter>()
            .Single(p => p.BicepIdentifier == "worker_identity_outputs_id");
        app.Template.Scale.Rules.Add(new ContainerAppScaleRule
        {
            Name = "photo-jobs",
            AzureQueue = new ContainerAppQueueScaleRule
            {
                AccountName = storage.Resource.NameOutputReference.AsProvisioningParameter(infra),
                QueueName = "jobs",
                QueueLength = 5,
                Identity = identity,
            },
        });
    });

// Optional AI providers, wired only when configured, so the app runs fully without them.
// Set Parameters:ai-endpoint (and ai-key, ai-model) for stylist replies,
// and Parameters:image-endpoint (and image-key, image-model) for try-on previews.
if (IsSet("ai-endpoint"))
{
    var aiEndpoint = builder.AddParameter("ai-endpoint");
    var aiKey = builder.AddParameter("ai-key", secret: true);
    var aiModel = builder.AddParameter("ai-model");
    api.WithEnvironment("Cloakroom__Ai__Endpoint", aiEndpoint)
        .WithEnvironment("Cloakroom__Ai__Key", aiKey)
        .WithEnvironment("Cloakroom__Ai__Model", aiModel);
}
if (IsSet("image-endpoint"))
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

// Optional Microsoft Web IQ web search, a capped last resort for finding product listings.
if (IsSet("webiq-key"))
{
    var webIqKey = builder.AddParameter("webiq-key", secret: true);
    foreach (var service in new[] { api, worker })
        service.WithEnvironment("Cloakroom__WebIq__Key", webIqKey);
}

builder.AddDotnetProject("web", "src/web/web.cs")
    .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints()
    .WithReference(api)
    .WaitFor(api)
    .PublishAsAzureContainerApp((_, app) =>
    {
        ScaleToZero(app, 2);
        // web only serves static files and proxies to api, so it gets the smallest container size.
        app.Template.Containers.Single().Value!.Resources = new AppContainerResources { Cpu = 0.25, Memory = "0.5Gi" };
    });

builder.Build().Run();

// Deploys pass parameters as Parameters__ai_endpoint, so accept the underscore spelling as well as the dashed one.
bool IsSet(string name) =>
    !string.IsNullOrWhiteSpace(builder.Configuration[$"Parameters:{name}"] ?? builder.Configuration[$"Parameters:{name.Replace('-', '_')}"]);

static void ScaleToZero(ContainerApp app, int maxReplicas)
{
    app.Template.Scale.MinReplicas = 0;
    app.Template.Scale.MaxReplicas = maxReplicas;
}
