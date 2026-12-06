// Azure infrastructure for the pothole detection platform.
//
//   az group create -n rg-pothole-dev -l canadacentral
//   az deployment group create -g rg-pothole-dev -f infra/main.bicep \
//       -p environmentName=dev postgresAdminPassword=<secret> adminApiKey=<secret>
//
// Resources: Log Analytics + App Insights, Container Registry, Container Apps environment + API app
// (user-assigned managed identity), PostgreSQL Flexible Server with PostGIS, Storage account
// for images (no public blob access, identity-based access only), and Key Vault for secrets.

targetScope = 'resourceGroup'

@description('Short environment name, e.g. dev, test, prod.')
@maxLength(8)
param environmentName string

param location string = resourceGroup().location

@description('Container image for the API. First deploy can use the placeholder; CI updates it.')
param apiImage string = 'mcr.microsoft.com/k8se/quickstart:latest'

@secure()
param postgresAdminPassword string

@secure()
@description('Bootstrap operator key. Move operators to Entra ID for production.')
param adminApiKey string

@description('Allow unauthenticated dashboard reads. Keep false outside demos.')
param allowAnonymousRead bool = false

var suffix = uniqueString(resourceGroup().id, environmentName)
var tags = { app: 'pothole-detection', env: environmentName }
var pgAdmin = 'potholeadmin'
var dbName = 'potholes'

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: 'log-pothole-${environmentName}-${suffix}'
  location: location
  tags: tags
  properties: { sku: { name: 'PerGB2018' }, retentionInDays: 30 }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: 'appi-pothole-${environmentName}'
  location: location
  tags: tags
  kind: 'web'
  properties: { Application_Type: 'web', WorkspaceResourceId: logs.id }
}

resource acr 'Microsoft.ContainerRegistry/registries@2023-07-01' = {
  name: 'acrpothole${suffix}'
  location: location
  tags: tags
  sku: { name: 'Basic' }
  properties: { adminUserEnabled: false }
}

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: 'stpothole${suffix}'
  location: location
  tags: tags
  kind: 'StorageV2'
  sku: { name: 'Standard_ZRS' }
  properties: {
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storage
  name: 'default'
  properties: { deleteRetentionPolicy: { enabled: true, days: 14 } }
}

resource imagesContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'pothole-images'
  properties: { publicAccess: 'None' }
}

resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2023-12-01-preview' = {
  name: 'psql-pothole-${environmentName}-${suffix}'
  location: location
  tags: tags
  sku: { name: 'Standard_B1ms', tier: 'Burstable' }
  properties: {
    version: '16'
    administratorLogin: pgAdmin
    administratorLoginPassword: postgresAdminPassword
    storage: { storageSizeGB: 32, autoGrow: 'Enabled' }
    backup: { backupRetentionDays: 14, geoRedundantBackup: 'Disabled' }
    highAvailability: { mode: 'Disabled' } // use 'ZoneRedundant' with a General Purpose SKU in prod
  }
}

// PostGIS must be allow-listed before `CREATE EXTENSION postgis` (run by EF migrations) works.
resource pgExtensions 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2023-12-01-preview' = {
  parent: postgres
  name: 'azure.extensions'
  properties: { value: 'POSTGIS', source: 'user-override' }
}

resource pgDb 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2023-12-01-preview' = {
  parent: postgres
  name: dbName
  dependsOn: [ pgExtensions ]
}

// Allows Azure services (Container Apps) to reach the server. For production, use VNet
// integration + private endpoint instead and remove this rule.
resource pgFirewallAzure 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2023-12-01-preview' = {
  parent: postgres
  name: 'AllowAzureServices'
  properties: { startIpAddress: '0.0.0.0', endIpAddress: '0.0.0.0' }
}

resource kv 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: 'kv-pothole-${take(suffix, 10)}'
  location: location
  tags: tags
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 30
    enablePurgeProtection: true
  }
}

resource kvDbSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'db-connection'
  properties: {
    value: 'Host=${postgres.properties.fullyQualifiedDomainName};Database=${dbName};Username=${pgAdmin};Password=${postgresAdminPassword};SSL Mode=Require'
  }
}

resource kvAdminSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: kv
  name: 'admin-api-key'
  properties: { value: adminApiKey }
}

// User-assigned identity: created (and granted roles) BEFORE the container app, so the first
// revision can already pull from ACR and read Key Vault.
resource apiIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-pothole-api-${environmentName}'
  location: location
  tags: tags
}

resource cae 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: 'cae-pothole-${environmentName}'
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logs.properties.customerId
        sharedKey: logs.listKeys().primarySharedKey
      }
    }
  }
}

resource api 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'ca-pothole-api-${environmentName}'
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${apiIdentity.id}': {} } }
  dependsOn: [ acrPullRole, blobRole, kvRole ]
  properties: {
    managedEnvironmentId: cae.id
    configuration: {
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
      registries: [ { server: acr.properties.loginServer, identity: apiIdentity.id } ]
      secrets: [
        { name: 'db-connection', keyVaultUrl: kvDbSecret.properties.secretUri, identity: apiIdentity.id }
        { name: 'admin-api-key', keyVaultUrl: kvAdminSecret.properties.secretUri, identity: apiIdentity.id }
      ]
    }
    template: {
      containers: [
        {
          name: 'api'
          image: apiImage
          resources: { cpu: json('0.5'), memory: '1Gi' }
          env: [
            { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
            { name: 'ConnectionStrings__Potholes', secretRef: 'db-connection' }
            { name: 'Auth__AdminApiKey', secretRef: 'admin-api-key' }
            { name: 'Auth__AllowAnonymousRead', value: string(allowAnonymousRead) }
            { name: 'Database__MigrateOnStartup', value: 'true' }
            { name: 'Storage__Provider', value: 'AzureBlob' }
            { name: 'Storage__AzureServiceUri', value: storage.properties.primaryEndpoints.blob }
            { name: 'Storage__AzureContainer', value: imagesContainer.name }
            { name: 'AZURE_CLIENT_ID', value: apiIdentity.properties.clientId }
            { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
          ]
          probes: [
            { type: 'Liveness', httpGet: { path: '/health/live', port: 8080 }, periodSeconds: 15 }
            { type: 'Readiness', httpGet: { path: '/health/ready', port: 8080 }, periodSeconds: 10 }
          ]
        }
      ]
      scale: {
        minReplicas: 1
        maxReplicas: 5
        rules: [ { name: 'http', http: { metadata: { concurrentRequests: '50' } } } ]
      }
    }
  }
}

// ---- RBAC for the API's managed identity -------------------------------------------
var roles = {
  acrPull: '7f951dda-4ed3-4680-a7ca-43fe172d538d'
  blobDataContributor: 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
  kvSecretsUser: '4633458b-17de-408a-b874-0445c86b69e6'
}

resource acrPullRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: acr
  name: guid(acr.id, apiIdentity.id, roles.acrPull)
  properties: {
    principalId: apiIdentity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.acrPull)
  }
}

resource blobRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: storage
  name: guid(storage.id, apiIdentity.id, roles.blobDataContributor)
  properties: {
    principalId: apiIdentity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.blobDataContributor)
  }
}

resource kvRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: kv
  name: guid(kv.id, apiIdentity.id, roles.kvSecretsUser)
  properties: {
    principalId: apiIdentity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.kvSecretsUser)
  }
}

output apiUrl string = 'https://${api.properties.configuration.ingress.fqdn}'
output acrLoginServer string = acr.properties.loginServer
output containerAppName string = api.name
