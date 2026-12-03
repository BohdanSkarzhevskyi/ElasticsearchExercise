param location string
param name string
param tags object
@description('Identities that read configuration (data plane).')
param readerPrincipalIds array
param keyVaultUri string
param elasticsearchUri string
param postcodeAreas array
param deployerPrincipalId string = ''

resource store 'Microsoft.AppConfiguration/configurationStores@2024-05-01' = {
  name: name
  location: location
  tags: tags
  // Free tier: ~1,000 requests/day for the whole store. Apps refresh every 15 min (AppConfiguration.cs) and start
  // without it if throttled. Upgrade to 'developer'/'standard' if more environments share the store.
  sku: { name: 'free' }
  properties: {
    // No access keys at all. ARM key-value writes below are proxied to the data plane with the caller's identity,
    // so the deploying principal needs App Configuration Data Owner (bootstrap.sh / grant-pipeline.sh grant it).
    disableLocalAuth: true
    dataPlaneProxy: {
      authenticationMode: 'Pass-through'
      privateLinkDelegation: 'Disabled'
    }
  }
}

var plainValues = union({
  'App:Sentinel': '1'
  'App:Banner': ''
  'Search:Provider': 'Auto'
  'Elasticsearch:IndexAlias': 'addresses'
}, empty(elasticsearchUri) ? {} : { 'Elasticsearch:Uri': elasticsearchUri })

resource values 'Microsoft.AppConfiguration/configurationStores/keyValues@2024-05-01' = [for kv in items(plainValues): {
  parent: store
  name: replace(kv.key, '/', '~2F')
  properties: { value: kv.value }
}]

resource areas 'Microsoft.AppConfiguration/configurationStores/keyValues@2024-05-01' = [for (area, i) in postcodeAreas: {
  parent: store
  name: 'Import:PostcodeAreas:${i}'
  properties: { value: area }
}]

// Secret surfaced through App Configuration as a Key Vault reference; resolved by the app's managed identity.
resource adminKeyRef 'Microsoft.AppConfiguration/configurationStores/keyValues@2024-05-01' = {
  parent: store
  name: 'Admin:ApiKey'
  properties: {
    contentType: 'application/vnd.microsoft.appconfig.keyvaultref+json;charset=utf-8'
    value: string({ uri: '${keyVaultUri}secrets/Admin--ApiKey' })
  }
}

var flags = [
  { id: 'NearbySearch', enabled: true, description: 'Click-on-map geo_distance search' }
  { id: 'ShowRelevanceScore', enabled: false, description: 'Show Elasticsearch _score in results (enabled per feature branch)' }
]

resource featureFlags 'Microsoft.AppConfiguration/configurationStores/keyValues@2024-05-01' = [for f in flags: {
  parent: store
  name: '.appconfig.featureflag~2F${f.id}'
  properties: {
    contentType: 'application/vnd.microsoft.appconfig.ff+json;charset=utf-8'
    value: string({ id: f.id, description: f.description, enabled: f.enabled, conditions: { client_filters: [] } })
  }
}]

resource dataReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for principalId in readerPrincipalIds: {
  name: guid(store.id, principalId, '516239f1-63e1-4d78-a4de-a74fb236a071')
  scope: store
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '516239f1-63e1-4d78-a4de-a74fb236a071')
  }
}]

// Lets the human deployer edit keys/flags in the portal with Entra ID.
resource deployerDataOwner 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(deployerPrincipalId)) {
  name: guid(store.id, deployerPrincipalId, '5ae67dd6-50cb-40e7-96ff-dc2bfa4b606b')
  scope: store
  properties: {
    principalId: deployerPrincipalId
    principalType: 'User'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '5ae67dd6-50cb-40e7-96ff-dc2bfa4b606b')
  }
}

output name string = store.name
output endpoint string = store.properties.endpoint
output id string = store.id
