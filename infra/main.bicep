// Shared environment for the NL Address pet project.
//   az deployment group create -g rg-nladdress-dev -f infra/main.bicep -p infra/main.dev.bicepparam
// main.dev.bicepparam is the single source of truth for SKUs, used by both bootstrap.sh and the pipeline,
// so a pipeline run can never silently change a tier chosen at bootstrap.
targetScope = 'resourceGroup'

@description('Short environment name, e.g. dev.')
param environmentName string = 'dev'
param location string = resourceGroup().location
@description('Azure SQL region. Defaults to the main location; override if that region refuses new SQL servers.')
param sqlLocation string = location
@description('App Service plan SKU of the dev web app. F1 is free (60 CPU-min/day, no Always On); B1 adds Always On.')
@allowed(['F1', 'B1', 'B2', 'S1', 'P0v3'])
param appServiceSku string = 'F1'
@description('Azure SQL free offer (serverless). It returned InternalServerError in swedencentral (Dec 2026); Basic 5 DTU is the default.')
param sqlUseFreeOffer bool = false

@description('Optional: object id of the human deployer, granted Key Vault Secrets Officer + App Configuration Data Owner.')
param deployerPrincipalId string = ''
param baseName string = 'nladdr'

@description('Entra group that becomes the Azure SQL admin (contains you and the pipeline service principal).')
param sqlAdminGroupName string
param sqlAdminGroupObjectId string

@secure()
@description('Initial admin API key; leave empty on subsequent deployments to keep the current Key Vault secret.')
param adminApiKey string = ''

@description('Optional Elasticsearch endpoint. Empty → the app falls back to Azure SQL search in Azure.')
param elasticsearchUri string = ''

param postcodeAreas array = ['3511', '3512', '3513', '1011', '1012', '1015', '1016', '1017']
param appVersion string = 'unknown'

@description('Email for alerts (5xx, function failures, poison queue, log cap). Empty → no alert rules (they cost a little per month).')
param alertEmail string = ''
@description('Standard availability test on /health/ready every 15 min (~€3/month). Requires alertEmail.')
param enableAvailabilityTest bool = false
@description('Key Vault purge protection. IRREVERSIBLE once enabled: the vault name stays reserved for the retention period after deletion.')
param keyVaultPurgeProtection bool = false
@description('Cap on Function App instances. SQL Basic allows 30 concurrent workers; each instance runs ≤2 imports.')
param functionMaxInstances int = 2

@description('Bump to get fresh globally unique names (Key Vault, App Configuration, storage, SQL, sites) when recreating the RG and the old names are still reserved. Must match feature-app.bicep.')
param nameGeneration string = 'g2'

var suffix = take(uniqueString(resourceGroup().id, nameGeneration), 6)
var name = '${baseName}-${environmentName}'
var tags = { project: 'nladdress', environment: environmentName, 'managed-by': 'bicep' }

// One identity per trust level (see CLAUDE.md "Identities"):
//   web     → dev Web App: SQL read, enqueue imports, App Configuration read, the admin key secret
//   func    → Function App: SQL read/write, host + data storage, App Configuration read (no secrets)
//   feature → feature-branch Web Apps (unreviewed code): SQL read, App Configuration read, nothing else
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-${name}'
  location: location
  tags: tags
}

resource funcIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-${name}-func'
  location: location
  tags: tags
}

resource featureIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-${name}-feature'
  location: location
  tags: tags
}

module monitoring 'modules/monitoring.bicep' = {
  name: 'monitoring'
  params: { location: location, name: name, tags: tags }
}

module storage 'modules/storage.bicep' = {
  name: 'storage'
  params: {
    location: location
    name: take('st${baseName}${environmentName}${suffix}', 24)
    tags: tags
    webPrincipalId: identity.properties.principalId
    funcPrincipalId: funcIdentity.properties.principalId
  }
}

module keyVault 'modules/keyvault.bicep' = {
  name: 'keyvault'
  params: {
    location: location
    name: 'kv-${name}-${suffix}'
    tags: tags
    identityPrincipalId: identity.properties.principalId
    adminApiKey: adminApiKey
    deployerPrincipalId: deployerPrincipalId
    enablePurgeProtection: keyVaultPurgeProtection
  }
}

module appConfig 'modules/appconfig.bicep' = {
  name: 'appconfig'
  params: {
    location: location
    name: 'appcfg-${name}-${suffix}'
    tags: tags
    readerPrincipalIds: [identity.properties.principalId, funcIdentity.properties.principalId, featureIdentity.properties.principalId]
    keyVaultUri: keyVault.outputs.uri
    elasticsearchUri: elasticsearchUri
    postcodeAreas: postcodeAreas
    deployerPrincipalId: deployerPrincipalId
  }
}

module sql 'modules/sql.bicep' = {
  name: 'sql'
  params: {
    location: sqlLocation
    serverName: 'sql-${name}-${suffix}'
    databaseName: 'sqldb-${name}'
    tags: tags
    adminGroupName: sqlAdminGroupName
    adminGroupObjectId: sqlAdminGroupObjectId
    useFreeOffer: sqlUseFreeOffer
    logAnalyticsWorkspaceId: monitoring.outputs.workspaceId
  }
}

resource plan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: 'asp-${name}'
  location: location
  tags: tags
  kind: 'linux'
  sku: { name: appServiceSku }
  properties: { reserved: true }
}

// ConnectRetryCount/Interval: idle-connection resiliency for Azure SQL reconfigurations; the app adds command retries.
func sqlConnectionString(fqdn string, db string, clientId string) string =>
  'Server=tcp:${fqdn},1433;Database=${db};Authentication=Active Directory Managed Identity;User Id=${clientId};Encrypt=True;Connect Timeout=30;ConnectRetryCount=3;ConnectRetryInterval=10'

module web 'modules/webapp.bicep' = {
  name: 'webapp'
  params: {
    location: location
    name: 'app-${name}-${suffix}'
    tags: union(tags, { 'nladdress-branch': 'main' })
    planId: plan.id
    alwaysOn: appServiceSku != 'F1'
    identityId: identity.id
    identityClientId: identity.properties.clientId
    appConfigEndpoint: appConfig.outputs.endpoint
    appInsightsConnectionString: monitoring.outputs.connectionString
    sqlConnectionString: sqlConnectionString(sql.outputs.fqdn, sql.outputs.databaseName, identity.properties.clientId)
    blobEndpoint: storage.outputs.blobEndpoint
    queueEndpoint: storage.outputs.queueEndpoint
    environmentName: environmentName
    branch: 'main'
    version: appVersion
    logAnalyticsWorkspaceId: monitoring.outputs.workspaceId
  }
}

module functions 'modules/functionapp.bicep' = {
  name: 'functionapp'
  params: {
    location: location
    name: 'func-${name}-${suffix}'
    tags: tags
    identityId: funcIdentity.id
    identityClientId: funcIdentity.properties.clientId
    storageAccountName: storage.outputs.name
    deploymentContainerUrl: storage.outputs.deploymentContainerUrl
    blobEndpoint: storage.outputs.blobEndpoint
    queueEndpoint: storage.outputs.queueEndpoint
    appConfigEndpoint: appConfig.outputs.endpoint
    appInsightsConnectionString: monitoring.outputs.connectionString
    sqlConnectionString: sqlConnectionString(sql.outputs.fqdn, sql.outputs.databaseName, funcIdentity.properties.clientId)
    maximumInstanceCount: functionMaxInstances
    logAnalyticsWorkspaceId: monitoring.outputs.workspaceId
  }
}

module alerts 'modules/alerts.bicep' = if (!empty(alertEmail)) {
  name: 'alerts'
  params: {
    location: location
    name: name
    tags: tags
    alertEmail: alertEmail
    appInsightsId: monitoring.outputs.appInsightsId
    workspaceId: monitoring.outputs.workspaceId
    webAppId: web.outputs.id
    webAppUrl: web.outputs.url
    functionAppName: functions.outputs.name
    enableAvailabilityTest: enableAvailabilityTest
  }
}

output identityName string = identity.name
output funcIdentityName string = funcIdentity.name
output featureIdentityName string = featureIdentity.name
output webAppName string = web.outputs.name
output webAppUrl string = web.outputs.url
output functionAppName string = functions.outputs.name
output sqlServerName string = sql.outputs.serverName
output sqlServerFqdn string = sql.outputs.fqdn
output sqlDatabaseName string = sql.outputs.databaseName
output keyVaultName string = keyVault.outputs.name
output appConfigName string = appConfig.outputs.name
output storageAccountName string = storage.outputs.name
output appInsightsName string = monitoring.outputs.appInsightsName
