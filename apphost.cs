#:package Aspire.Hosting.AppHost@17.0.2
#:package Aspire.Hosting.Dotnet@17.0.2
#:package Aspire.Hosting.Azure.Sql@17.0.2
#:package Aspire.Hosting.Azure.Storage@17.0.2
#:package Aspire.Hosting.Azure.AppContainers@17.0.2
#:property UserSecretsId=cloakroom-apphost

using Aspire.Hosting.Azure;
using Azure.Provisioning;
using Azure.Provisioning.Expressions;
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
    .RunAsContainer(c => c.WithLifetime(ContainerLifetime.Persistent).WithDataVolume())
    .ConfigureInfrastructure(infra =>
    {
        // A failed create in a region that blocks SQL leaves the default name reserved there, so use our own.
        foreach (var server in infra.GetProvisionableResources().OfType<Azure.Provisioning.Sql.SqlServer>())
            server.Name = BicepFunction.Interpolate($"cloakroom-sql-{BicepFunction.GetUniqueString(BicepFunction.GetResourceGroup().Id)}");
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
        // The worker only runs while photo jobs or due reminder ticks are waiting in their queues.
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
if (IsSet("ai-endpoint"))
{
    var aiEndpoint = builder.AddParameter("ai-endpoint");
    var aiKey = builder.AddParameter("ai-key", secret: true);
    var aiModel = builder.AddParameter("ai-model");
    foreach (var service in new[] { api, worker })
    {
        service.WithEnvironment("Cloakroom__Ai__Endpoint", aiEndpoint)
            .WithEnvironment("Cloakroom__Ai__Key", aiKey)
            .WithEnvironment("Cloakroom__Ai__Model", aiModel);
    }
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

// Optional password reset, reminder and digest emails through Azure Communication Services, from a free Azure-managed domain.
// No monthly charge: each email costs a fraction of a penny. Deploy with Parameters:email-enabled=true to set it up.
// Without it, the household admin makes reset links in Settings instead, and reminders can't be turned on.
if (builder.ExecutionContext.IsPublishMode && IsTrue("email-enabled"))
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

// The free SQL offer pauses the database for the rest of the month once its 100,000 vCore seconds run out.
// Email the admin when 80% is used, so a runaway loop doesn't take the app down without warning.
if (builder.ExecutionContext.IsPublishMode)
{
    builder.AddBicepTemplateString("alerts", Alerts.Bicep)
        .WithParameter("sqlServerName", sql.Resource.NameOutputReference)
        .WithParameter("databaseName", "cloakroomdb")
        .WithParameter("adminEmail", adminEmail);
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

bool IsTrue(string name) =>
    bool.TryParse(builder.Configuration[$"Parameters:{name}"] ?? builder.Configuration[$"Parameters:{name.Replace('-', '_')}"], out var value) && value;

static void ScaleToZero(ContainerApp app, int maxReplicas)
{
    app.Template.Scale.MinReplicas = 0;
    app.Template.Scale.MaxReplicas = maxReplicas;
}

// Communication Services, an email service with an Azure-managed domain (DoNotReply@<guid>.azurecomm.net), and the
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

        var suffix = uniqueString(resourceGroup().id)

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

        resource communication 'Microsoft.Communication/communicationServices@2023-04-01' = {
          name: 'cloakroom-comms-${suffix}'
          location: 'global'
          properties: {
            dataLocation: 'United States'
            linkedDomains: [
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
        output sender string = 'DoNotReply@${domain.properties.mailFromSenderDomain}'
        """;
}

// An email action group (free) and one metric alert on the free offer's remaining vCore seconds (about $0.10 a month).
static class Alerts
{
    public const string Bicep = """
        #disable-next-line no-unused-params
        param location string = resourceGroup().location
        param sqlServerName string
        param databaseName string
        param adminEmail string

        resource server 'Microsoft.Sql/servers@2023-08-01' existing = {
          name: sqlServerName
        }

        resource database 'Microsoft.Sql/servers/databases@2023-08-01' existing = {
          parent: server
          name: databaseName
        }

        resource admin 'Microsoft.Insights/actionGroups@2023-01-01' = {
          name: 'cloakroom-admin'
          location: 'global'
          properties: {
            groupShortName: 'cloakroom'
            enabled: true
            emailReceivers: [
              {
                name: 'admin'
                emailAddress: adminEmail
                useCommonAlertSchema: true
              }
            ]
          }
        }

        resource freeLimit 'Microsoft.Insights/metricAlerts@2018-03-01' = {
          name: 'cloakroom-sql-free-limit'
          location: 'global'
          properties: {
            description: 'Cloakroom has used 80% of this month\'s free Azure SQL allowance. The database pauses when it runs out and resumes next month.'
            severity: 2
            enabled: true
            scopes: [
              database.id
            ]
            evaluationFrequency: 'PT1H'
            windowSize: 'PT1H'
            criteria: {
              'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
              allOf: [
                {
                  criterionType: 'StaticThresholdCriterion'
                  name: 'freeRemaining'
                  metricNamespace: 'Microsoft.Sql/servers/databases'
                  metricName: 'free_amount_remaining'
                  operator: 'LessThan'
                  threshold: 20000
                  timeAggregation: 'Minimum'
                }
              ]
            }
            autoMitigate: true
            actions: [
              {
                actionGroupId: admin.id
              }
            ]
          }
        }
        """;
}
