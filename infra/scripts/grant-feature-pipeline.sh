#!/usr/bin/env bash
# Grants the *feature-branch* Azure DevOps service connection (sc-nladdress-feature) the minimum it needs.
# Feature branches run unreviewed YAML, so this connection must not be able to touch the dev environment:
#   - Contributor on the features resource group only (feature Web Apps + their free plan)
#   - Reader on the shared RG (the template references the identity, App Insights, SQL, App Configuration)
#   - Managed Identity Operator on the read-only 'feature' identity only (to attach it to feature Web Apps)
#   - App Configuration Data Owner on the store (writes the branch label's overrides; also used by cleanup)
# Not granted: role assignments, SQL admin, Key Vault, storage, the dev Web App or the Function App, or the Log
# Analytics workspace keys (so feature Web Apps get no diagnostic setting; they still report to App Insights).
# Residual risk: Data Owner on the store also allows editing shared (null-label) keys; App Configuration has no
# label-scoped RBAC. Run after bootstrap.sh (the RG, identity and store must exist).
# Usage: ./infra/scripts/grant-feature-pipeline.sh <service-principal-app-id>
set -euo pipefail
APP_ID="${1:?service principal (application) id of the feature service connection}"
RG="${RG:-rg-nladdress-dev}"
FEATURE_RG="${FEATURE_RG:-$RG-features}"

SP=$(az ad sp show --id "$APP_ID" --query id -o tsv)
assign() { az role assignment create --assignee-object-id "$SP" --assignee-principal-type ServicePrincipal --role "$1" --scope "$2" -o none; }

assign Contributor "$(az group show -n "$FEATURE_RG" --query id -o tsv)"
assign Reader "$(az group show -n "$RG" --query id -o tsv)"
assign "Managed Identity Operator" "$(az identity show -g "$RG" -n id-nladdr-dev-feature --query id -o tsv)"
assign "App Configuration Data Owner" "$(az appconfig list -g "$RG" --query '[0].id' -o tsv)"
echo "Granted. Create the Azure DevOps service connection 'sc-nladdress-feature' for this principal (scope: $FEATURE_RG)."
