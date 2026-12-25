#:package Aspire.Hosting.AppHost@17.0.2
#:package Aspire.Hosting.Dotnet@17.0.2
#:package Aspire.Hosting.Azure.Sql@17.0.2
#:package Aspire.Hosting.Azure.Storage@17.0.2
#:package Aspire.Hosting.Azure.AppContainers@17.0.2
// Aspire.Hosting.SqlServer pulls in 10.0.15, which has a high-severity advisory (GHSA-jhxf-6qff-p2jg).
#:package Microsoft.Bcl.Cryptography@10.0.16
#:property UserSecretsId=cloakroom-apphost

using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.Logging;
using Azure.Provisioning;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.AppContainers;
using Azure.Provisioning.OperationalInsights;
using Azure.Provisioning.Storage;

var builder = DistributedApplication.CreateBuilder(args);

// Azure Container Apps hosts api, worker and web when deployed with `aspire deploy`.
// Sized for a household: everything scales to zero when nobody's using it, and logging has a daily cap.
// The managed Aspire dashboard is off because it runs all the time. Turn it on with WithDashboard(true) while debugging.
var containerApps = builder.AddAzureContainerAppEnvironment("cloakroom-env")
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
// Basic (5 DTU, about $5 a month) instead of the free serverless offer: the free offer pauses after an hour idle and
// takes about 45 seconds to resume, which most visits from a household would hit.
var sql = builder.AddAzureSqlServer("sql")
    .RunAsContainer(c => c.WithLifetime(ContainerLifetime.Persistent).WithDataVolume())
    .ConfigureInfrastructure(infra =>
    {
        // A failed create in a region that blocks SQL leaves the default name reserved there, so use our own.
        foreach (var server in infra.GetProvisionableResources().OfType<Azure.Provisioning.Sql.SqlServer>())
            server.Name = BicepFunction.Interpolate($"cloakroom-sql-{BicepFunction.GetUniqueString(BicepFunction.GetResourceGroup().Id)}");
        foreach (var database in infra.GetProvisionableResources().OfType<Azure.Provisioning.Sql.SqlDatabase>())
        {
            database.Sku = new Azure.Provisioning.Sql.SqlSku { Name = "Basic", Tier = "Basic" };
            database.UseFreeLimit = false;
            database.FreeLimitExhaustionBehavior.ClearValue();
        }
    });
var db = sql.AddDatabase("cloakroomdb");

// Private Blob Storage for photos and Queue Storage for photo processing jobs. Azurite locally.
// Locally redundant storage: about half the price of the geo-redundant default.
// Deleted photos stay recoverable for 7 days, which costs pennies at household scale.
var storage = builder.AddAzureStorage("storage")
    .RunAsEmulator(e => e.WithLifetime(ContainerLifetime.Persistent).WithDataVolume())
    .ConfigureInfrastructure(infra =>
    {
        foreach (var account in infra.GetProvisionableResources().OfType<StorageAccount>().ToList())
        {
            account.Sku = new StorageSku { Name = StorageSkuName.StandardLrs };
            infra.Add(new BlobService("blobService")
            {
                Parent = account,
                DeleteRetentionPolicy = new DeleteRetentionPolicy { IsEnabled = true, Days = 7 },
                ContainerDeleteRetentionPolicy = new DeleteRetentionPolicy { IsEnabled = true, Days = 7 },
            });
        }
    });
var blobs = storage.AddBlobs("blobs");
var queues = storage.AddQueues("queues");

// The first account signs up with this code and becomes the household admin.
var adminInviteCode = builder.AddParameter("admin-invite-code", secret: true);
var adminEmail = builder.AddParameter("admin-email");

var api = builder.AddDotnetProject("api", "src/api/api.cs")
    .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
    .WithHttpHealthCheck("/health")
    // The Cloudflare Worker (deploy/cloudflare) sends api, MCP and OAuth requests straight here, so they never wait for
    // web to start. web still proxies the same paths for visits to its own address.
    .WithExternalHttpEndpoints()
    .WithReference(db).WaitFor(db)
    .WithReference(blobs).WaitFor(blobs)
    .WithReference(queues).WaitFor(queues)
    .WithEnvironment("Cloakroom__AdminInviteCode", adminInviteCode)
    .WithEnvironment("Cloakroom__AdminEmail", adminEmail)
    // One api replica stays running (about $12 a month idle) so opening the app doesn't wait for it to start.
    .PublishAsAzureContainerApp((_, app) => { ScaleToZero(app, 2); app.Template.Scale.MinReplicas = 1; });

var worker = builder.AddDotnetProject("worker", "src/worker/worker.cs")
    .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
    .WithHttpHealthCheck("/health")
    .WithReference(db).WaitFor(db)
    .WithReference(blobs).WaitFor(blobs)
    .WithReference(queues).WaitFor(queues)
    .WaitFor(api)
    .PublishAsAzureContainerApp((infra, app) =>
    {
        // The worker only runs while photo jobs or due reminder ticks are waiting in their queues.
        ScaleToZero(app, 1);
        // KEDA checks the queues every 30 s by default, which a new photo waits out before the worker even wakes.
        app.Template.Scale.PollingInterval = 5;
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
        app.Template.Scale.Rules.Add(new ContainerAppScaleRule
        {
            Name = "background-jobs",
            AzureQueue = new ContainerAppQueueScaleRule
            {
                AccountName = storage.Resource.NameOutputReference.AsProvisioningParameter(infra),
                QueueName = "jobs-background",
                QueueLength = 5,
                Identity = identity,
            },
        });
        // Reminder ticks sit invisible in their queue until they're due. KEDA counts invisible messages by default,
        // which would keep the worker awake all week, so this rule counts only visible ones.
        app.Template.Scale.Rules.Add(new ContainerAppScaleRule
        {
            Name = "reminder-ticks",
            Custom = new ContainerAppCustomScaleRule
            {
                CustomScaleRuleType = "azure-queue",
                Metadata =
                {
                    ["accountName"] = storage.Resource.NameOutputReference.AsProvisioningParameter(infra),
                    ["queueName"] = "reminders",
                    ["queueLength"] = "1",
                    ["queueLengthStrategy"] = "visibleonly",
                },
                Identity = identity,
            },
        });
    });

// Optional AI providers, wired only when configured, so the app runs fully without them.
// Set Parameters:ai-endpoint (and ai-key, ai-model) for stylist replies and intake labelling,
// and Parameters:image-endpoint (and image-key, image-model) for try-on previews.
if (OptionalParameter("ai-endpoint") is { } aiEndpoint)
{
    var aiKey = builder.AddParameter("ai-key", secret: true);
    var aiModel = builder.AddParameter("ai-model");
    foreach (var service in new[] { api, worker })
    {
        service.WithEnvironment("Cloakroom__Ai__Endpoint", aiEndpoint)
            .WithEnvironment("Cloakroom__Ai__Key", aiKey)
            .WithEnvironment("Cloakroom__Ai__Model", aiModel);
    }
}
if (OptionalParameter("image-endpoint") is { } imageEndpoint)
{
    var imageKey = builder.AddParameter("image-key", secret: true);
    var imageModel = builder.AddParameter("image-model");
    foreach (var service in new[] { api, worker })
    {
        service.WithEnvironment("Cloakroom__Ai__ImageEndpoint", imageEndpoint)
            .WithEnvironment("Cloakroom__Ai__ImageKey", imageKey)
            .WithEnvironment("Cloakroom__Ai__ImageModel", imageModel);
    }
    // A separate, higher-fidelity model for try-on previews, like gpt-image-1.5. Without it, try-ons use image-model.
    if (OptionalParameter("tryon-model") is { } tryOnModel)
        worker.WithEnvironment("Cloakroom__Ai__TryOnModel", tryOnModel);
}
// Optional MAI-Image deployment (mai-endpoint, mai-key, mai-model) that draws try-ons for less. The image endpoint above
// stays the fallback when a MAI draw fails.
if (OptionalParameter("mai-endpoint") is { } maiEndpoint && OptionalParameter("mai-key", secret: true) is { } maiKey
    && OptionalParameter("mai-model") is { } maiModel)
{
    worker.WithEnvironment("Cloakroom__Ai__MaiEndpoint", maiEndpoint)
        .WithEnvironment("Cloakroom__Ai__MaiKey", maiKey)
        .WithEnvironment("Cloakroom__Ai__MaiModel", maiModel);
}

// Optional Microsoft Web IQ web search, a capped last resort for finding product listings.
if (OptionalParameter("webiq-key", secret: true) is { } webIqKey)
{
    foreach (var service in new[] { api, worker })
        service.WithEnvironment("Cloakroom__WebIq__Key", webIqKey);
}

// Optional password reset, reminder and digest emails through Azure Communication Services, from a free Azure-managed domain.
// No monthly charge: each email costs a fraction of a penny. Deploy with Parameters:email-enabled=true to set it up.
// Without it, the household admin makes reset links in Settings instead, and reminders can't be turned on.
if (builder.ExecutionContext.IsPublishMode && bool.TryParse(OptionalParameter("email-enabled")?.Resource.Value, out var emailEnabled) && emailEnabled)
{
    // The same identity Aspire would make for api by itself, declared here so the email module can grant it access.
    var apiIdentity = builder.AddAzureUserAssignedIdentity("api-identity");
    api.WithAzureUserAssignedIdentity(apiIdentity);
    // The worker sends reminders and digests.
    var workerIdentity = builder.AddAzureUserAssignedIdentity("worker-identity");
    worker.WithAzureUserAssignedIdentity(workerIdentity);
    var email = builder.AddBicepTemplateString("email", Email.Bicep)
        .WithParameter("apiPrincipalId", apiIdentity.GetOutput("principalId"))
        .WithParameter("workerPrincipalId", workerIdentity.GetOutput("principalId"));
    // Optional: send from no-reply@<email-domain> instead of the Azure-managed domain. See "Email" in README.md for the
    // DNS records and one-time verification the domain needs before the first deploy that sets this.
    if (OptionalParameter("email-domain") is { } emailDomain)
        email.WithParameter("emailDomain", emailDomain);
    foreach (var service in new[] { api, worker })
    {
        service.WithEnvironment("Cloakroom__Email__Endpoint", email.GetOutput("endpoint"))
            .WithEnvironment("Cloakroom__Email__Sender", email.GetOutput("sender"));
    }
}
else if (builder.ExecutionContext.IsRunMode)
{
    // Running locally, api and worker write emails (reset links, reminders) to their logs instead of sending them.
    foreach (var service in new[] { api, worker })
        service.WithEnvironment("Cloakroom__Email__LogLinks", "true");
}

var web = builder.AddDotnetProject("web", "src/web/web.cs")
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

// The address people use, like https://cloakroom.example.com, when the app sits behind a custom domain (see
// deploy/cloudflare). Links, emails and OAuth metadata use it, and web sends pages opened on the Container Apps address
// there. Unset, everything takes the address each request came in on, which is what local runs want.
if (OptionalParameter("public-origin") is { } publicOrigin)
{
    foreach (var service in new[] { api, worker, web })
        service.WithEnvironment("Cloakroom__PublicOrigin", publicOrigin);
}

// `aspire deploy` publishes the Cloudflare Worker (deploy/cloudflare) that serves the public origin, once api has its
// Container Apps address. It needs a Cloudflare API token; without one the Worker isn't touched.
if (builder.ExecutionContext.IsPublishMode && OptionalParameter("cloudflare-api-token", secret: true) is { } cloudflareToken)
{
    builder.Pipeline.AddStep("deploy-cloudflare-worker", async context =>
    {
        var ct = context.CancellationToken;
        // api has external ingress, so Container Apps gives it https://api.<environment domain>.
        var domain = await containerApps.GetOutput("AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN").GetValueAsync(ct)
            ?? throw new InvalidOperationException("The Container Apps environment has no domain yet.");
        var origin = $"https://{api.Resource.Name}.{domain}";
        var token = await cloudflareToken.Resource.GetValueAsync(ct);
        var folder = Path.Combine(builder.AppHostDirectory, "deploy", "cloudflare");

        // The Worker serves web's static files from Cloudflare's edge.
        var dist = Path.Combine(folder, "dist");
        if (Directory.Exists(dist)) Directory.Delete(dist, recursive: true);
        CopyDirectory(Path.Combine(builder.AppHostDirectory, "src", "web", "wwwroot"), dist);
        File.Copy(Path.Combine(folder, "_headers"), Path.Combine(dist, "_headers"));

        var start = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsWindows() ? "npx.cmd" : "npx") { WorkingDirectory = folder };
        foreach (var arg in new[] { "--yes", "wrangler@4", "deploy", "--var", $"ORIGIN:{origin}" }) start.ArgumentList.Add(arg);
        start.Environment["CLOUDFLARE_API_TOKEN"] = token;
        context.Logger.LogInformation("Publishing the Cloudflare Worker in front of {Origin}.", origin);
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0) throw new InvalidOperationException($"wrangler deploy exited with {process.ExitCode}.");
    }, requiredBy: WellKnownPipelineSteps.Deploy);

    // Azure adds its steps while the pipeline resolves, so the dependency on api's step goes in here.
    builder.Pipeline.AddPipelineConfiguration(context =>
    {
        var worker = context.Steps.Single(s => s.Name == "deploy-cloudflare-worker");
        if (context.Steps.SingleOrDefault(s => s.Name == "provision-api-containerapp") is { } provisionApi)
            worker.DependsOn(provisionApi);
        return Task.CompletedTask;
    });
}

builder.Build().Run();

static void CopyDirectory(string from, string to)
{
    foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
    Directory.CreateDirectory(to);
    foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
}

// An optional parameter, or null when it has no value so the feature it turns on stays off.
IResourceBuilder<ParameterResource>? OptionalParameter(string name, bool secret = false)
{
    var parameter = builder.AddParameter(name, secret: secret).AsOptional();
    return parameter.Resource.TryGetCurrentValue(out var value) && !string.IsNullOrWhiteSpace(value) ? parameter : null;
}

static void ScaleToZero(ContainerApp app, int maxReplicas)
{
    app.Template.Scale.MinReplicas = 0;
    app.Template.Scale.MaxReplicas = maxReplicas;
}

// Communication Services, an email service with an Azure-managed domain (DoNotReply@<guid>.azurecomm.net) and optionally a
// verified custom domain (no-reply@<email-domain>), and the
// least access api and worker need to send from it. The built-in Communication and Email Service Owner role could also delete
// the resources, so api and worker get a custom role with just the actions EmailClient checks.
static class Email
{
    public const string Bicep = """
        // Aspire passes every module the deployment location. Communication Services resources are global.
        #disable-next-line no-unused-params
        param location string
        param apiPrincipalId string
        param workerPrincipalId string
        @description('A verified custom domain to send from as no-reply@<domain>. Empty sends from the Azure-managed domain.')
        param emailDomain string = ''

        var suffix = uniqueString(resourceGroup().id)
        var useCustomDomain = !empty(emailDomain)

        resource emailService 'Microsoft.Communication/emailServices@2023-04-01' = {
          name: 'cloakroom-email-${suffix}'
          location: 'global'
          properties: {
            dataLocation: 'United States'
          }
        }

        resource domain 'Microsoft.Communication/emailServices/domains@2023-04-01' = {
          parent: emailService
          name: 'AzureManagedDomain'
          location: 'global'
          properties: {
            domainManagement: 'AzureManaged'
            userEngagementTracking: 'Disabled'
          }
        }

        // Customer-managed, so its verification records live in the domain's own DNS. Linking fails until they're verified.
        resource customDomain 'Microsoft.Communication/emailServices/domains@2023-04-01' = if (useCustomDomain) {
          parent: emailService
          name: useCustomDomain ? emailDomain : 'unused'
          location: 'global'
          properties: {
            domainManagement: 'CustomerManaged'
            userEngagementTracking: 'Disabled'
          }
        }

        resource noReply 'Microsoft.Communication/emailServices/domains/senderUsernames@2023-04-01' = if (useCustomDomain) {
          parent: customDomain
          name: 'no-reply'
          properties: {
            username: 'no-reply'
            displayName: 'Cloakroom'
          }
        }

        resource communication 'Microsoft.Communication/communicationServices@2023-04-01' = {
          name: 'cloakroom-comms-${suffix}'
          location: 'global'
          properties: {
            dataLocation: 'United States'
            linkedDomains: useCustomDomain ? [
              domain.id
              customDomain.id
            ] : [
              domain.id
            ]
          }
        }

        resource sender 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
          name: guid(resourceGroup().id, 'cloakroom-email-sender')
          properties: {
            roleName: 'Cloakroom email sender ${suffix}'
            description: 'Send email through Azure Communication Services, and nothing else.'
            type: 'CustomRole'
            permissions: [
              {
                actions: [
                  'Microsoft.Communication/CommunicationServices/Read'
                  'Microsoft.Communication/CommunicationServices/Write'
                  'Microsoft.Communication/EmailServices/write'
                ]
                notActions: []
              }
            ]
            assignableScopes: [
              resourceGroup().id
            ]
          }
        }

        resource canSend 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
          name: guid(communication.id, apiPrincipalId, sender.id)
          scope: communication
          properties: {
            principalId: apiPrincipalId
            roleDefinitionId: sender.id
            principalType: 'ServicePrincipal'
          }
        }

        resource workerCanSend 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
          name: guid(communication.id, workerPrincipalId, sender.id)
          scope: communication
          properties: {
            principalId: workerPrincipalId
            roleDefinitionId: sender.id
            principalType: 'ServicePrincipal'
          }
        }

        output endpoint string = 'https://${communication.properties.hostName}'
        output sender string = useCustomDomain ? 'no-reply@${emailDomain}' : 'DoNotReply@${domain.properties.mailFromSenderDomain}'
        """;
}
