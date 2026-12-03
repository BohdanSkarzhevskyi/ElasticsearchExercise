#!/usr/bin/env bash
# Grants the *main-branch* Azure DevOps service connection (sc-nladdress-dev) what the pipeline needs beyond Contributor:
#   - Role Based Access Control Administrator on the RG (Bicep creates role assignments for the managed identities),
#     constrained to the data-plane roles the templates actually assign
#   - App Configuration Data Owner (the store has no access keys; Bicep key-value writes use the caller's identity)
#   - membership in the SQL admin Entra group (to run DbUp migrations and create the identities' DB users)
# This connection is powerful: in Azure DevOps, add a "Branch control" check on it allowing only refs/heads/main
# (Project settings → Service connections → sc-nladdress-dev → Approvals and checks). Feature branches use the
# weaker sc-nladdress-feature connection (grant-feature-pipeline.sh).
# Usage: ./infra/scripts/grant-pipeline.sh <service-principal-app-id>
set -euo pipefail
APP_ID="${1:?service principal (application) id of the service connection}"
RG="${RG:-rg-nladdress-dev}"
SQL_ADMIN_GROUP="${SQL_ADMIN_GROUP:-sg-nladdress-sql-admins}"

SP_OBJECT_ID=$(az ad sp show --id "$APP_ID" --query id -o tsv)
RG_ID=$(az group show -n "$RG" --query id -o tsv)
GROUP_ID=$(az ad group show -g "$SQL_ADMIN_GROUP" --query id -o tsv)

az role assignment create --assignee-object-id "$SP_OBJECT_ID" --assignee-principal-type ServicePrincipal \
  --role Contributor --scope "$RG_ID" -o none

# Only allow assigning the roles used in infra/modules/*.bicep.
# Blob Data Owner, Queue Data Contributor, Table Data Contributor, Key Vault Secrets User, App Configuration Data Reader,
# Queue Data Message Sender.
ROLES="b7e6dc6d-f1e8-4753-8033-0f276bb0955b,974c5e8b-45b9-4653-ba55-5f855dd0fb88,0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3,4633458b-17de-408a-b874-0445c86b69e6,516239f1-63e1-4d78-a4de-a74fb236a071,c6a89b2d-59bc-44d0-9896-0f6e12d7b80a"
az role assignment create --assignee-object-id "$SP_OBJECT_ID" --assignee-principal-type ServicePrincipal \
  --role "Role Based Access Control Administrator" --scope "$RG_ID" \
  --condition "((!(ActionMatches{'Microsoft.Authorization/roleAssignments/write'})) OR (@Request[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {$ROLES})) AND ((!(ActionMatches{'Microsoft.Authorization/roleAssignments/delete'})) OR (@Resource[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {$ROLES}))" \
  --condition-version 2.0 -o none

az role assignment create --assignee-object-id "$SP_OBJECT_ID" --assignee-principal-type ServicePrincipal \
  --role "App Configuration Data Owner" --scope "$RG_ID" -o none

if [[ "$(az ad group member check -g "$GROUP_ID" --member-id "$SP_OBJECT_ID" --query value -o tsv)" != "true" ]]; then
  az ad group member add -g "$GROUP_ID" --member-id "$SP_OBJECT_ID"
fi

echo "Granted. Create the Azure DevOps variable group 'nladdress-dev' with:"
echo "  SqlAdminGroupName     = $SQL_ADMIN_GROUP"
echo "  SqlAdminGroupObjectId = $GROUP_ID"
