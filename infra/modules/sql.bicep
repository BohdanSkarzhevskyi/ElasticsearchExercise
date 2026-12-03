param location string
param serverName string
param databaseName string
param tags object
@description('Microsoft Entra group that administers the server (you + the pipeline service principal).')
param adminGroupName string
param adminGroupObjectId string
@description('true: serverless free offer (100k vCore-s/month). false: Basic 5 DTU (~€4.5/month), for regions where the free offer fails.')
param useFreeOffer bool = true
param logAnalyticsWorkspaceId string

resource server 'Microsoft.Sql/servers@2023-08-01' = {
  name: serverName
  location: location
  tags: tags
  properties: {
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
    administrators: {
      administratorType: 'ActiveDirectory'
      principalType: 'Group'
      login: adminGroupName
      sid: adminGroupObjectId
      tenantId: subscription().tenantId
      azureADOnlyAuthentication: true // no SQL logins / passwords at all
    }
  }
}

// Accepted risk (documented in README "Security decisions"): "Allow Azure services" admits traffic from any Azure
// IP, including other tenants. Flex Consumption has no fixed outbound IPs and private endpoints/VNet integration
// are out of budget. Mitigated by Entra-only authentication (no SQL logins) and least-privilege database users.
// Build agents get a temporary per-run rule from the pipeline.
resource allowAzure 'Microsoft.Sql/servers/firewallRules@2023-08-01' = {
  parent: server
  name: 'AllowAllWindowsAzureIps'
  properties: { startIpAddress: '0.0.0.0', endIpAddress: '0.0.0.0' }
}

// Serverless + Azure SQL free offer: 100k vCore-seconds and 32 GB per month at no cost; auto-pauses when exhausted.
resource database 'Microsoft.Sql/servers/databases@2023-08-01' = {
  parent: server
  name: databaseName
  location: location
  tags: tags
  sku: useFreeOffer
    ? { name: 'GP_S_Gen5', tier: 'GeneralPurpose', family: 'Gen5', capacity: 1 }
    : { name: 'Basic', tier: 'Basic', capacity: 5 }
  properties: useFreeOffer
    ? {
        autoPauseDelay: 60
        minCapacity: json('0.5')
        maxSizeBytes: 34359738368
        useFreeLimit: true
        freeLimitExhaustionBehavior: 'AutoPause'
        zoneRedundant: false
        requestedBackupStorageRedundancy: 'Local'
      }
    : {
        maxSizeBytes: 2147483648
        zoneRedundant: false
        requestedBackupStorageRedundancy: 'Local'
      }
}

// Errors, timeouts, deadlocks and blocks into Log Analytics (low volume, under the workspace's daily cap).
resource sqlDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'to-log-analytics'
  scope: database
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    logs: [
      { category: 'Errors', enabled: true }
      { category: 'Timeouts', enabled: true }
      { category: 'Deadlocks', enabled: true }
      { category: 'Blocks', enabled: true }
    ]
    metrics: [{ category: 'Basic', enabled: true }]
  }
}

output serverName string = server.name
output fqdn string = server.properties.fullyQualifiedDomainName
output databaseName string = database.name
