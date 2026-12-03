// One Linux Web App hosting the ASP.NET Core API + the React build (wwwroot).
// Used for the shared dev environment and for every feature-branch environment.
param location string
param name string
param tags object
param planId string
@description('Not available on the Free tier.')
param alwaysOn bool = true
param identityId string
param identityClientId string
param appConfigEndpoint string
param appInsightsConnectionString string
param sqlConnectionString string
@description('Empty for feature environments: they cannot enqueue imports.')
param blobEndpoint string = ''
param queueEndpoint string = ''
param environmentName string
param branch string
@description('App Configuration label: empty for the shared env, branch slug for feature envs.')
param configLabel string = ''
param version string = 'unknown'
@description('false for feature environments: no admin endpoints and no Key Vault access for their identity.')
param adminEnabled bool = true
@description('Empty = no diagnostic setting. Linking one to a workspace needs workspaces/sharedKeys/action on it, which the feature pipeline deliberately lacks.')
param logAnalyticsWorkspaceId string = ''

resource site 'Microsoft.Web/sites@2023-12-01' = {
  name: name
  location: location
  tags: tags
  kind: 'app,linux'
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identityId}': {} }
  }
  properties: {
    serverFarmId: planId
    httpsOnly: true
    keyVaultReferenceIdentity: identityId
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|10.0'
      alwaysOn: alwaysOn
      http20Enabled: true
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      healthCheckPath: '/health/live'
      appSettings: concat([
        { name: 'AZURE_CLIENT_ID', value: identityClientId }
        { name: 'AppConfig__Endpoint', value: appConfigEndpoint }
        { name: 'AppConfig__ResolveSecrets', value: string(adminEnabled) }
        { name: 'Admin__Enabled', value: string(adminEnabled) }
        { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsightsConnectionString }
        { name: 'ConnectionStrings__Sql', value: sqlConnectionString }
        { name: 'App__Environment', value: environmentName }
        { name: 'App__Branch', value: branch }
        { name: 'App__ConfigLabel', value: configLabel }
        { name: 'App__Version', value: version }
        { name: 'OTEL_SERVICE_NAME', value: 'nladdress-api' }
        { name: 'SCM_DO_BUILD_DURING_DEPLOYMENT', value: 'false' }
      ], empty(blobEndpoint) ? [] : [
        { name: 'Storage__BlobServiceUri', value: blobEndpoint }
        { name: 'Storage__QueueServiceUri', value: queueEndpoint }
      ])
    }
  }
}

resource scmBasicAuth 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2023-12-01' = {
  parent: site
  name: 'scm'
  properties: { allow: false } // deployments go through Entra ID (pipeline service connection)
}

resource ftpBasicAuth 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2023-12-01' = {
  parent: site
  name: 'ftp'
  properties: { allow: false }
}

// Console + app logs catch startup crashes (500.30) that never reach Application Insights.
resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(logAnalyticsWorkspaceId)) {
  name: 'to-log-analytics'
  scope: site
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    logs: [
      { category: 'AppServiceConsoleLogs', enabled: true }
      { category: 'AppServiceAppLogs', enabled: true }
      { category: 'AppServicePlatformLogs', enabled: true }
    ]
  }
}

output id string = site.id
output name string = site.name
output url string = 'https://${site.properties.defaultHostName}'
