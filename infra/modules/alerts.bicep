// Alerting for the dev environment. Only deployed when main.bicep gets an alertEmail (rules cost cents per month;
// the availability test ~€3/month and is opt-in separately).
param location string
param name string
param tags object
param alertEmail string
param appInsightsId string
param workspaceId string
param webAppId string
param webAppUrl string
param functionAppName string
param enableAvailabilityTest bool = false

resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = {
  name: 'ag-${name}'
  location: 'global'
  tags: tags
  properties: {
    groupShortName: take('nladdr', 12)
    enabled: true
    emailReceivers: [{ name: 'owner', emailAddress: alertEmail, useCommonAlertSchema: true }]
  }
}

// Server errors on the dev web app.
resource http5xx 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'alert-${name}-web-5xx'
  location: 'global'
  tags: tags
  properties: {
    description: 'Dev Web App returned 5xx responses.'
    severity: 2
    enabled: true
    scopes: [webAppId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [{ name: 'http5xx', criterionType: 'StaticThresholdCriterion', metricName: 'Http5xx', operator: 'GreaterThan', threshold: 5, timeAggregation: 'Total' }]
    }
    actions: [{ actionGroupId: actionGroup.id }]
  }
}

// Scheduled query rules: (name, description, query on App Insights or the workspace).
var logAlerts = [
  {
    key: 'poison-queue'
    description: 'An import message exhausted its retries and moved to import-requests-poison.'
    scope: appInsightsId
    query: 'traces | where message has "import-requests-poison" or message has "MaxDequeueCount"'
  }
  {
    key: 'function-failures'
    description: 'Function executions failed (imports, schedule, rebuild). Failed imports are also in dbo.ImportRuns.'
    scope: appInsightsId
    query: 'requests | where cloud_RoleName =~ "${functionAppName}" and success == false'
  }
  {
    key: 'log-cap'
    description: 'The Log Analytics daily cap was reached: telemetry is being dropped until UTC midnight.'
    scope: workspaceId
    query: '_LogOperation | where Category == "Ingestion" and Operation has "Data collection"'
  }
]

resource logAlertRules 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = [for a in logAlerts: {
  name: 'alert-${name}-${a.key}'
  location: location
  tags: tags
  properties: {
    description: a.description
    severity: 2
    enabled: true
    scopes: [a.scope]
    evaluationFrequency: 'PT15M'
    windowSize: 'PT15M'
    criteria: {
      allOf: [{ query: a.query, timeAggregation: 'Count', operator: 'GreaterThan', threshold: 0, failingPeriods: { numberOfEvaluationPeriods: 1, minFailingPeriodsToAlert: 1 } }]
    }
    autoMitigate: true
    actions: { actionGroups: [actionGroup.id] }
  }
}]

resource availability 'Microsoft.Insights/webtests@2022-06-15' = if (enableAvailabilityTest) {
  name: 'avail-${name}-ready'
  location: location
  tags: union(tags, { 'hidden-link:${appInsightsId}': 'Resource' })
  kind: 'standard'
  properties: {
    SyntheticMonitorId: 'avail-${name}-ready'
    Name: 'dev /health/ready'
    Enabled: true
    Frequency: 900
    Timeout: 30
    Kind: 'standard'
    RetryEnabled: true
    Locations: [{ Id: 'emea-se-sto-edge' }, { Id: 'emea-nl-ams-azr' }]
    Request: { RequestUrl: '${webAppUrl}/health/ready', HttpVerb: 'GET', ParseDependentRequests: false }
    ValidationRules: { ExpectedHttpStatusCode: 200, SSLCheck: true, SSLCertRemainingLifetimeCheck: 7 }
  }
}

resource availabilityAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = if (enableAvailabilityTest) {
  name: 'alert-${name}-availability'
  location: 'global'
  tags: tags
  properties: {
    description: 'Dev /health/ready failed from both test locations.'
    severity: 1
    enabled: true
    scopes: [availability.id, appInsightsId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.WebtestLocationAvailabilityCriteria'
      webTestId: availability.id
      componentId: appInsightsId
      failedLocationCount: 2
    }
    actions: [{ actionGroupId: actionGroup.id }]
  }
}
