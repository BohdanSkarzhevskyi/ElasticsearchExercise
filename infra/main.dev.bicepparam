// Parameters of the shared dev environment: the single source of truth for SKUs and options.
// Used by infra/scripts/bootstrap.sh AND pipelines/azure-pipelines.yml, so a pipeline run deploys exactly the
// tiers chosen here (previously it silently reset the App Service plan to F1).
// Values that differ per caller (group ids, the deployer, the build number, a first-run secret) come from
// environment variables.
using 'main.bicep'

param environmentName = 'dev'

// F1 is free but has a 60 CPU-minute/day quota and no Always On; B1 (~€12/month) removes both.
param appServiceSku = 'F1'
// The free serverless offer failed in swedencentral (Dec 2026); Basic 5 DTU (~€4.5/month) is used instead.
param sqlUseFreeOffer = false
param functionMaxInstances = 2

// Alerts are created only when an email is set (log alert rules cost ~€1.50/month each).
param alertEmail = readEnvironmentVariable('NLADDRESS_ALERT_EMAIL', '')
param enableAvailabilityTest = false
// Irreversible once enabled; see keyvault.bicep.
param keyVaultPurgeProtection = false

param sqlAdminGroupName = readEnvironmentVariable('SQL_ADMIN_GROUP_NAME', 'sg-nladdress-sql-admins')
param sqlAdminGroupObjectId = readEnvironmentVariable('SQL_ADMIN_GROUP_OBJECT_ID')
param deployerPrincipalId = readEnvironmentVariable('DEPLOYER_PRINCIPAL_ID', '')
param adminApiKey = readEnvironmentVariable('ADMIN_API_KEY', '')
param appVersion = readEnvironmentVariable('APP_VERSION', 'unknown')
