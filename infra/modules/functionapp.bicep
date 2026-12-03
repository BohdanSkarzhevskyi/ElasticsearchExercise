// Function App on the Flex Consumption plan (pay-per-execution, scales to zero).
// Host storage, deployment package storage and app storage all use the user-assigned identity — no keys.
param location string
param name string
param tags object
param identityId string
param identityClientId string
param storageAccountName string
param deploymentContainerUrl string
param blobEndpoint string
param queueEndpoint string
param appConfigEndpoint string
param appInsightsConnectionString string
param sqlConnectionString string
param importSchedule string = '0 0 3 * * *'
@description('Keep low: every instance opens SQL connections (Basic = 30 workers) and calls the public PDOK API.')
@minValue(1)
param maximumInstanceCount int = 2
param logAnalyticsWorkspaceId string

resource plan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: 'plan-${name}'
  location: location
  tags: tags
  kind: 'functionapp'
  sku: { name: 'FC1', tier: 'FlexConsumption' }
  properties: { reserved: true }
}

resource site 'Microsoft.Web/sites@2023-12-01' = {
  name: name
  location: location
  tags: tags
  kind: 'functionapp,linux'
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identityId}': {} }
  }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    keyVaultReferenceIdentity: identityId
    functionAppConfig: {
      deployment: {
        storage: {
          type: 'blobContainer'
          value: deploymentContainerUrl
          authentication: { type: 'UserAssignedIdentity', userAssignedIdentityResourceId: identityId }
        }
      }
      scaleAndConcurrency: { maximumInstanceCount: maximumInstanceCount, instanceMemoryMB: 2048 }
      runtime: { name: 'dotnet-isolated', version: '10.0' }
    }
    siteConfig: {
      minTlsVersion: '1.2'
      ftpsState: 'Disabled'
      appSettings: [
        { name: 'AzureWebJobsStorage__accountName', value: storageAccountName }
        { name: 'AzureWebJobsStorage__credential', value: 'managedidentity' }
        { name: 'AzureWebJobsStorage__clientId', value: identityClientId }
        { name: 'AZURE_CLIENT_ID', value: identityClientId }
        { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsightsConnectionString }
        { name: 'AppConfig__Endpoint', value: appConfigEndpoint }
        { name: 'AppConfig__ResolveSecrets', value: 'false' } // the importer needs no secrets; no Key Vault role
        { name: 'ConnectionStrings__Sql', value: sqlConnectionString }
        { name: 'Storage__BlobServiceUri', value: blobEndpoint }
        { name: 'Storage__QueueServiceUri', value: queueEndpoint }
        { name: 'Import__Schedule', value: importSchedule }
      ]
    }
  }
}

resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'to-log-analytics'
  scope: site
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    logs: [{ category: 'FunctionAppLogs', enabled: true }]
  }
}

output name string = site.name
output hostName string = site.properties.defaultHostName
