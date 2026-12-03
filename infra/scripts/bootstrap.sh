#!/usr/bin/env bash
# One-time (idempotent) bootstrap of the shared Azure environment from a developer machine.
# Requires: az CLI logged in, .NET 10 SDK. Afterwards the Azure DevOps pipeline takes over.
# SKUs and options live in infra/main.dev.bicepparam (shared with the pipeline).
#
#   ./infra/scripts/bootstrap.sh                 # uses defaults below
#   RG=rg-nladdress-dev LOCATION=westus3 ./infra/scripts/bootstrap.sh
#   NLADDRESS_ALERT_EMAIL=you@example.com ./infra/scripts/bootstrap.sh   # also create alert rules
set -euo pipefail

RG="${RG:-rg-nladdress-dev}"
FEATURE_RG="${FEATURE_RG:-$RG-features}"
LOCATION="${LOCATION:-westus3}"  # Dec 2026: EU regions refused SQL/App Service; eastus/eastus2/westus2 restrict SQL; centralus/southcentralus have 0 App Service quota
SQL_ADMIN_GROUP="${SQL_ADMIN_GROUP:-sg-nladdress-sql-admins}"
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"

echo "==> Resource groups $RG and $FEATURE_RG ($LOCATION)"
az group create -n "$RG" -l "$LOCATION" --tags project=nladdress environment=dev -o none
az group create -n "$FEATURE_RG" -l "$LOCATION" --tags project=nladdress environment=dev purpose=feature-envs -o none

echo "==> Entra group $SQL_ADMIN_GROUP (Azure SQL administrators)"
GROUP_ID=$(az ad group list --display-name "$SQL_ADMIN_GROUP" --query "[0].id" -o tsv)
if [[ -z "$GROUP_ID" ]]; then
  GROUP_ID=$(az ad group create --display-name "$SQL_ADMIN_GROUP" --mail-nickname "$SQL_ADMIN_GROUP" --query id -o tsv)
fi
ME=$(az ad signed-in-user show --query id -o tsv)
if [[ "$(az ad group member check -g "$GROUP_ID" --member-id "$ME" --query value -o tsv)" != "true" ]]; then
  az ad group member add -g "$GROUP_ID" --member-id "$ME"
fi

# App Configuration runs without access keys (disableLocalAuth); Bicep key-value writes are passed through to the
# data plane with *your* identity, so you need App Configuration Data Owner before the deployment.
# On a brand-new subscription the assignment can take a few minutes to apply: re-run if the deployment gets 403.
RG_ID=$(az group show -n "$RG" --query id -o tsv)
az role assignment create --assignee-object-id "$ME" --assignee-principal-type User \
  --role "App Configuration Data Owner" --scope "$RG_ID" -o none

export SQL_ADMIN_GROUP_NAME="$SQL_ADMIN_GROUP" SQL_ADMIN_GROUP_OBJECT_ID="$GROUP_ID" DEPLOYER_PRINCIPAL_ID="$ME"
export APP_VERSION="bootstrap-$(date +%Y%m%d%H%M%S)"

# Seed the admin API key only if Key Vault doesn't have one yet (first run).
# Checked via the control plane (ARM), which works before any data-plane role exists.
KV=$(az keyvault list -g "$RG" --query "[0].name" -o tsv 2>/dev/null || true)
if [[ -z "$KV" ]] || ! az resource show -g "$RG" --namespace Microsoft.KeyVault --parent "vaults/$KV" \
     --resource-type secrets -n Admin--ApiKey -o none 2>/dev/null; then
  export ADMIN_API_KEY=$(openssl rand -base64 32 | tr -d '/+=' | head -c 40)
  echo "==> Generated a new admin API key (stored in Key Vault as Admin--ApiKey)"
fi

echo "==> Deploying infra/main.bicep with infra/main.dev.bicepparam"
OUT=$(az deployment group create -g "$RG" -n "main-$(date +%Y%m%d%H%M%S)" \
  -f "$ROOT/infra/main.bicep" -p "$ROOT/infra/main.dev.bicepparam" -p location="$LOCATION" \
  --query properties.outputs -o json)
unset ADMIN_API_KEY
o() { echo "$OUT" | python3 -c "import sys,json;print(json.load(sys.stdin)['$1']['value'])"; }
SQL_SERVER=$(o sqlServerName); SQL_FQDN=$(o sqlServerFqdn); SQL_DB=$(o sqlDatabaseName)
WEB_ID=$(o identityName); FUNC_ID=$(o funcIdentityName); FEATURE_ID=$(o featureIdentityName)
STORAGE=$(o storageAccountName)

"$ROOT/infra/scripts/remove-legacy-roles.sh" "$RG" "$WEB_ID" "$STORAGE"

echo "==> Running database migrations as $(az account show --query user.name -o tsv) (Entra auth)"
MY_IP=$(curl -fsS https://api.ipify.org)
az sql server firewall-rule create -g "$RG" -s "$SQL_SERVER" -n "bootstrap-client" --start-ip-address "$MY_IP" --end-ip-address "$MY_IP" -o none
trap 'az sql server firewall-rule delete -g "$RG" -s "$SQL_SERVER" -n bootstrap-client -o none || true' EXIT
dotnet run --project "$ROOT/src/NlAddress.DbMigrator" -c Release -- \
  --connection-string "Server=tcp:$SQL_FQDN,1433;Database=$SQL_DB;Authentication=Active Directory Default;Encrypt=True;Connect Timeout=120" \
  --writer-identity "$FUNC_ID" --reader-identity "$WEB_ID" --reader-identity "$FEATURE_ID"

echo
echo "Done. Outputs:"
echo "$OUT" | python3 -c "import sys,json;[print(f'  {k}: {v[\"value\"]}') for k,v in json.load(sys.stdin).items()]"
