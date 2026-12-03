#!/usr/bin/env bash
# Idempotent clean-up after splitting the single app identity into web / func / feature identities.
# Removing a role assignment from Bicep does not delete it in Azure, so the web identity would otherwise keep
# Storage Blob Data Owner (it could overwrite the Function App's deployment package), Queue/Table Data Contributor.
# Run by bootstrap.sh and by the pipeline after every infra deployment.
#   ./infra/scripts/remove-legacy-roles.sh <resource-group> <web-identity-name> <storage-account-name>
set -euo pipefail
RG="$1"; WEB_IDENTITY="$2"; STORAGE="$3"

PRINCIPAL=$(az identity show -g "$RG" -n "$WEB_IDENTITY" --query principalId -o tsv)
SCOPE=$(az storage account show -g "$RG" -n "$STORAGE" --query id -o tsv)
for role in b7e6dc6d-f1e8-4753-8033-0f276bb0955b 974c5e8b-45b9-4653-ba55-5f855dd0fb88 0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3; do
  ids=$(az role assignment list --assignee "$PRINCIPAL" --scope "$SCOPE" --role "$role" --query "[?scope=='$SCOPE'].id" -o tsv)
  if [[ -n "$ids" ]]; then
    echo "Removing legacy storage role $role from $WEB_IDENTITY"
    az role assignment delete --ids $ids -o none
  fi
done
