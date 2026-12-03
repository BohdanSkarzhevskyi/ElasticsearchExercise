// Ephemeral environment for a feature branch, deployed into its OWN resource group (rg-nladdress-dev-features)
// with its own free F1 plan. The feature-branch service connection (which runs unreviewed branch YAML) only has
// write access there, so it cannot touch the dev Web App, the Function App, role assignments or SQL admin rights.
//
// The app reads the shared dev backing services as the read-only 'feature' identity: SQL db_datareader,
// App Configuration reader, no storage, no Key Vault, admin endpoints disabled.
// Branch-label App Configuration overrides are written by the pipeline (data plane), not here.
//
//   az deployment group create -g rg-nladdress-dev-features -f infra/feature-app.bicep \
//     -p sharedResourceGroup=rg-nladdress-dev branchName=feature/x branchSlug=x-1a2b3c
targetScope = 'resourceGroup'

param environmentName string = 'dev'
param location string = resourceGroup().location
param baseName string = 'nladdr'
@description('Resource group of the shared dev environment (identity, App Configuration, SQL, App Insights).')
param sharedResourceGroup string
@description('Full git branch name, e.g. feature/fuzzy-search. Only used as a tag and display value.')
@maxLength(200)
param branchName string
@description('DNS-safe slug ([a-z0-9-], max 20 chars), computed by the pipeline.')
@minLength(1)
@maxLength(20)
param branchSlug string
param appVersion string = 'unknown'
@description('Must match main.bicep nameGeneration (part of the shared resources\' name suffix).')
param nameGeneration string = 'g2'

var name = '${baseName}-${environmentName}'
var sharedRg = resourceGroup(sharedResourceGroup)
// Same value as main.bicep's take(uniqueString(resourceGroup().id, nameGeneration), 6), computed for the shared RG.
var suffix = take(uniqueString('/subscriptions/${subscription().subscriptionId}/resourceGroups/${sharedResourceGroup}', nameGeneration), 6)

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = { name: 'id-${name}-feature', scope: sharedRg }
resource appInsights 'Microsoft.Insights/components@2020-02-02' existing = { name: 'appi-${name}', scope: sharedRg }
resource appConfig 'Microsoft.AppConfiguration/configurationStores@2024-05-01' existing = { name: 'appcfg-${name}-${suffix}', scope: sharedRg }
resource sqlServer 'Microsoft.Sql/servers@2023-08-01' existing = { name: 'sql-${name}-${suffix}', scope: sharedRg }

// Free plan for all feature apps (up to 10 apps per F1 plan). Separate from the dev plan by design.
resource plan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: 'asp-${name}-features'
  location: location
  tags: { project: 'nladdress', environment: environmentName, 'nladdress-purpose': 'feature-plan' }
  kind: 'linux'
  sku: { name: 'F1' }
  properties: { reserved: true }
}

module web 'modules/webapp.bicep' = {
  name: 'webapp-${branchSlug}'
  params: {
    location: location
    name: 'app-${name}-${suffix}-${branchSlug}'
    tags: { project: 'nladdress', environment: environmentName, 'nladdress-purpose': 'feature-env', 'nladdress-branch': branchName, 'nladdress-slug': branchSlug }
    planId: plan.id
    alwaysOn: false
    identityId: identity.id
    identityClientId: identity.properties.clientId
    appConfigEndpoint: appConfig.properties.endpoint
    appInsightsConnectionString: appInsights.properties.ConnectionString
    sqlConnectionString: 'Server=tcp:${sqlServer.properties.fullyQualifiedDomainName},1433;Database=sqldb-${name};Authentication=Active Directory Managed Identity;User Id=${identity.properties.clientId};Encrypt=True;Connect Timeout=30;ConnectRetryCount=3;ConnectRetryInterval=10'
    environmentName: '${environmentName}-feature'
    branch: branchName
    configLabel: branchSlug
    version: appVersion
    adminEnabled: false
    // No diagnostic setting: it would need the shared workspace's keys (sharedKeys/action), which the feature
    // service connection must not have. Telemetry still reaches App Insights; use the log stream for startup crashes.
  }
}

output webAppName string = web.outputs.name
output webAppUrl string = web.outputs.url
output appConfigName string = appConfig.name
