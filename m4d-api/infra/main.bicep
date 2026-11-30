// Infrastructure for one m4d-api environment (test or prod), deployed into its own resource
// group by deploy.ps1. See architecture/plans/partner-api-standalone-host.md.
//
// Not covered here: the Search Index Data Reader role on the index behind the alias. Search
// indexes aren't ARM resources, so Bicep can't scope a role assignment to one; deploy.ps1 does it.

@description('Base name for the environment, e.g. m4d-api-test')
param baseName string

@description('Storage account name (3-24 lowercase letters and digits, globally unique)')
param storageAccountName string

@description('Partner-keys Key Vault name (globally unique)')
param keyVaultName string

param location string = resourceGroup().location

@description('Search service the API reads from')
param searchServiceName string

@description('Index alias the API queries, so index cutovers are an alias repoint')
param searchIndexAlias string

@description('Web app that issues partner keys; gets Key Vault Secrets Officer on the vault, Storage Table Data Reader on the storage account for the usage pages, and Storage Queue Data Message Processor to drain the unmatched queue')
param keyWriterWebAppName string

param keyWriterWebAppResourceGroup string

@description('Comma-separated object ids of users who can add or revoke keys by hand; gets Key Vault Secrets Officer')
param keyWriterUserIds string = ''

param maximumInstanceCount int = 2

param instanceMemoryMB int = 2048

@description('Always-ready instances for the HTTP trigger group. 0 scales to zero, so a request after a quiet spell is a ~2.5 s cold start. Each always-ready instance is a fixed monthly charge with no free grant.')
@minValue(0)
param alwaysReadyHttpInstances int = 0

@description('Action group the limit alerts email (m4d-admins). Empty creates no alerts, as on test.')
param alertActionGroupName string = ''

param alertActionGroupResourceGroup string = ''

var alertActionGroupId = empty(alertActionGroupName)
  ? ''
  : resourceId(alertActionGroupResourceGroup, 'Microsoft.Insights/actionGroups', alertActionGroupName)

var deploymentContainer = 'app-package'

// Built-in role definition ids
var roles = {
  storageBlobDataOwner: 'b7e6dc6d-f1e8-4753-8033-0f276bb0955b'
  storageQueueDataContributor: '974c5e8b-45b9-4653-ba55-5f855dd0fb88'
  storageTableDataContributor: '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3'
  storageTableDataReader: '76199698-9eea-4c19-bc75-cec21354c6b6'
  storageQueueDataMessageProcessor: '8a0f0c08-91a1-4084-bc3d-661d67233fed'
  keyVaultSecretsUser: '4633458b-17de-408a-b874-0445c86b69e6'
  keyVaultSecretsOfficer: 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7'
}

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${baseName}-logs'
  location: location
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}

resource insights 'Microsoft.Insights/components@2020-02-02' = {
  name: baseName
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: logs.id
  }
}

// The function's own storage: host state, deployment packages, the usage table and the
// unmatched queue. Identity access only; no account keys.
resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: storageAccountName
  location: location
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    supportsHttpsTrafficOnly: true
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storage
  name: 'default'
}

resource packageContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: deploymentContainer
}

// Partner key hashes and per-client limits only; RBAC mode so access can be granted per identity
// without touching the site's own vault.
resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: keyVaultName
  location: location
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 90
  }
}

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: '${baseName}-plan'
  location: location
  kind: 'functionapp'
  sku: { name: 'FC1', tier: 'FlexConsumption' }
  properties: { reserved: true }
}

resource functionApp 'Microsoft.Web/sites@2024-04-01' = {
  name: baseName
  location: location
  kind: 'functionapp,linux'
  identity: { type: 'SystemAssigned' }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    siteConfig: {
      minTlsVersion: '1.2'
      appSettings: [
        { name: 'AzureWebJobsStorage__accountName', value: storage.name }
        { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: insights.properties.ConnectionString }
        { name: 'SEARCH_ENDPOINT', value: 'https://${searchServiceName}.search.windows.net' }
        { name: 'SEARCH_INDEX', value: searchIndexAlias }
        { name: 'PARTNER_KEYS_VAULT_URI', value: vault.properties.vaultUri }
      ]
    }
    functionAppConfig: {
      deployment: {
        storage: {
          type: 'blobContainer'
          value: '${storage.properties.primaryEndpoints.blob}${deploymentContainer}'
          authentication: { type: 'SystemAssignedIdentity' }
        }
      }
      scaleAndConcurrency: {
        maximumInstanceCount: maximumInstanceCount
        instanceMemoryMB: instanceMemoryMB
        alwaysReady: alwaysReadyHttpInstances > 0 ? [{ name: 'http', instanceCount: alwaysReadyHttpInstances }] : []
      }
      runtime: { name: 'dotnet-isolated', version: '10.0' }
    }
  }
}

resource functionStorageRoles 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for role in [roles.storageBlobDataOwner, roles.storageQueueDataContributor, roles.storageTableDataContributor]: {
    name: guid(storage.id, functionApp.id, role)
    scope: storage
    properties: {
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', role)
      principalId: functionApp.identity.principalId
      principalType: 'ServicePrincipal'
    }
  }
]

resource functionVaultReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(vault.id, functionApp.id, roles.keyVaultSecretsUser)
  scope: vault
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.keyVaultSecretsUser)
    principalId: functionApp.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource keyWriterWebApp 'Microsoft.Web/sites@2024-04-01' existing = {
  name: keyWriterWebAppName
  scope: resourceGroup(keyWriterWebAppResourceGroup)
}

resource webAppVaultWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(vault.id, keyWriterWebApp.id, roles.keyVaultSecretsOfficer)
  scope: vault
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.keyVaultSecretsOfficer)
    principalId: keyWriterWebApp.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// The usage pages read the usage table; the web app never writes it
resource webAppUsageReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage.id, keyWriterWebApp.id, roles.storageTableDataReader)
  scope: storage
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.storageTableDataReader)
    principalId: keyWriterWebApp.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// The web app drains the unmatched queue into its review table: peek, read and delete messages,
// never send them
resource webAppQueueDrainer 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage.id, keyWriterWebApp.id, roles.storageQueueDataMessageProcessor)
  scope: storage
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.storageQueueDataMessageProcessor)
    principalId: keyWriterWebApp.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// Limit alerts: each warning is logged once per client per day on an instance (and never sampled
// out, see SampleBelowWarnings.cs), so any occurrence in the window fires. One alert per client,
// by the client id in the message. They're events, not states: one email per episode, no
// "resolved" email.
var limitClient = ' | extend Client = extract("Client ([^ ]+) ", 1, message)'

// Health alerts: Resolve requests only (the deploy script's /v1/health checks are cold starts).
// Both need enough traffic that one cold start (2-3 s, see the plan's spike results) or one
// failed lookup can't fire them alone. They're states, so they resolve themselves and say so.
var resolveRequests = 'requests | where name == "Resolve" | summarize Total = sum(itemCount), '

// Log alerts are billed per rule and evaluation frequency: about $1.50 a month for each 5-minute
// rule and $0.50 for each 15-minute one
var alerts = [
  {
    name: 'soft-limit'
    displayName: '${baseName}: client passed its soft daily limit'
    description: 'A partner client passed its soft daily limit. Nothing is refused; talk to the partner about volume before it nears the daily cap.'
    severity: 3
    query: 'traces | where severityLevel >= 2 and message has "passed its soft daily limit"${limitClient}'
    dimensions: [{ name: 'Client', operator: 'Include', values: ['*'] }]
    frequency: 'PT15M'
    window: 'PT15M'
    autoMitigate: false
  }
  {
    name: 'daily-cap'
    displayName: '${baseName}: client reached its daily cap'
    description: 'A partner client reached its daily cap and gets 429 until UTC midnight.'
    severity: 2
    query: 'traces | where severityLevel >= 2 and message has "reached its daily cap"${limitClient}'
    dimensions: [{ name: 'Client', operator: 'Include', values: ['*'] }]
    frequency: 'PT15M'
    window: 'PT15M'
    autoMitigate: false
  }
  {
    name: 'server-errors'
    displayName: '${baseName}: lookups are failing'
    description: 'At least 3 Resolve requests, and 5% or more of them, returned 5xx in the last 15 minutes. 503 is usually Search (throttled, or the alias or its role); 500 is a bug. See the exceptions and warnings in Application Insights.'
    severity: 1
    query: '${resolveRequests}Failed = sumif(itemCount, toint(resultCode) >= 500) | where Failed >= 3 and Failed * 100.0 / Total >= 5'
    dimensions: []
    frequency: 'PT5M'
    window: 'PT15M'
    autoMitigate: true
  }
  {
    name: 'slow-lookups'
    displayName: '${baseName}: lookups are slow'
    description: 'The 95th percentile Resolve time was over 1 second across at least 50 requests in the last 30 minutes (normally under 100 ms). Usually Search is slow or throttled; check its metrics and the Search dependency times.'
    severity: 2
    query: '${resolveRequests}P95 = percentile(duration, 95) | where Total >= 50 and P95 > 1000'
    dimensions: []
    frequency: 'PT15M'
    window: 'PT30M'
    autoMitigate: true
  }
]

resource alertRules 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = [
  for alert in (empty(alertActionGroupId) ? [] : alerts): {
    name: '${baseName}-${alert.name}'
    location: location
    properties: {
      displayName: alert.displayName
      description: alert.description
      severity: alert.severity
      enabled: true
      scopes: [insights.id]
      evaluationFrequency: alert.frequency
      windowSize: alert.window
      criteria: {
        allOf: [
          {
            query: alert.query
            timeAggregation: 'Count'
            dimensions: alert.dimensions
            operator: 'GreaterThan'
            threshold: 0
            failingPeriods: { numberOfEvaluationPeriods: 1, minFailingPeriodsToAlert: 1 }
          }
        ]
      }
      autoMitigate: alert.autoMitigate
      actions: { actionGroups: [alertActionGroupId] }
    }
  }
]

resource userVaultWriters 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for userId in (empty(keyWriterUserIds) ? [] : split(keyWriterUserIds, ',')): {
    name: guid(vault.id, userId, roles.keyVaultSecretsOfficer)
    scope: vault
    properties: {
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.keyVaultSecretsOfficer)
      principalId: userId
      principalType: 'User'
    }
  }
]

output functionAppName string = functionApp.name
output functionPrincipalId string = functionApp.identity.principalId
output defaultHostName string = functionApp.properties.defaultHostName
output vaultUri string = vault.properties.vaultUri
output usageTableUri string = storage.properties.primaryEndpoints.table
output unmatchedQueueUri string = storage.properties.primaryEndpoints.queue
