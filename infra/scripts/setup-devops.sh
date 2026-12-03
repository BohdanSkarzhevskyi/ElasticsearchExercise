#!/usr/bin/env bash
# One-time (idempotent) Azure DevOps setup for the pipeline, run after bootstrap.sh. Creates:
#   - the project (if missing)
#   - Entra app registrations + service principals for both service connections
#   - Azure Resource Manager service connections with workload identity federation (no secrets):
#       sc-nladdress-dev      → grant-pipeline.sh          (main branch only: Branch control check below)
#       sc-nladdress-feature  → grant-feature-pipeline.sh  (feature branches + nightly cleanup)
#   - the variable group 'nladdress-dev' (SqlAdminGroupName, SqlAdminGroupObjectId)
#   - the environments 'nladdress-dev' and 'nladdress-feature'
# Uses the az CLI login for Entra/ARM. For Azure DevOps (REST, no azure-devops extension needed) it uses ADO_PAT if set
# (needed when the organization is backed by a personal Microsoft account rather than the Entra directory), otherwise
# the az login token. PAT scopes: Project and Team (read, write & manage), Service Connections (read, query & manage),
# Variable Groups (read, create & manage), Environment (read & manage), Agent Pools (read & manage).
# ADO_PAT_FILE=<path> reads the PAT from a file instead of the environment.
# Not done here: the GitHub connection and pipeline definitions (they need the YAML on GitHub and a GitHub
# authorization). The first run of each pipeline asks you to permit it to use the service connections.
#
#   ADO_ORG=my-org ./infra/scripts/setup-devops.sh
#   read -rs ADO_PAT && export ADO_PAT && ADO_ORG=my-org ./infra/scripts/setup-devops.sh
set -euo pipefail

ORG="${ADO_ORG:?Azure DevOps organization name, e.g. ADO_ORG=my-org}"
PROJECT="${ADO_PROJECT:-nladdress}"
RG="${RG:-rg-nladdress-dev}"
SQL_ADMIN_GROUP="${SQL_ADMIN_GROUP:-sg-nladdress-sql-admins}"
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
BASE="https://dev.azure.com/$ORG"

[[ -z "${ADO_PAT:-}" && -n "${ADO_PAT_FILE:-}" ]] && ADO_PAT=$(tr -d '[:space:]' < "$ADO_PAT_FILE")
if [[ -n "${ADO_PAT:-}" ]]; then
  ADO_AUTH="Authorization: Basic $(printf ':%s' "$ADO_PAT" | base64 -w0)"
else
  ADO_AUTH="Authorization: Bearer $(az account get-access-token --resource 499b84ac-1321-427f-aa17-267ca6975798 --query accessToken -o tsv)"
fi
TENANT_ID=$(az account show --query tenantId -o tsv)
SUB_ID=$(az account show --query id -o tsv)
SUB_NAME=$(az account show --query name -o tsv)

# ado METHOD PATH [JSON] → response body; fails on HTTP errors with the body printed.
ado() {
  local method="$1" path="$2" body="${3:-}" out code
  out=$(mktemp)
  code=$(curl -sS -o "$out" -w '%{http_code}' -X "$method" "$BASE/$path" \
    "-H" "$ADO_AUTH" -H "Content-Type: application/json" ${body:+--data "$body"})
  # 3xx = redirect to a sign-in page: the credential is not accepted by this organization.
  if [[ "$code" -ge 300 ]]; then echo "ADO $method $path → HTTP $code: $(head -c 500 "$out")" >&2; rm -f "$out"; return 1; fi
  cat "$out"; rm -f "$out"
}
jqr() { python3 -c "import sys,json;d=json.load(sys.stdin);print(eval(sys.argv[1]))" "$1"; }

echo "==> Project $PROJECT in $ORG"
if ! PROJECT_ID=$(ado GET "_apis/projects/$PROJECT?api-version=7.1" 2>/dev/null | jqr "d['id']" 2>/dev/null); then
  PROCESS_ID=$(ado GET "_apis/process/processes?api-version=7.1" | jqr "[p['id'] for p in d['value'] if p['isDefault']][0]")
  ado POST "_apis/projects?api-version=7.1" "$(python3 -c "import json,sys;print(json.dumps({'name':sys.argv[1],
    'description':'NL Address search: CI/CD for the GitHub repo','visibility':'private',
    'capabilities':{'versioncontrol':{'sourceControlType':'Git'},'processTemplate':{'templateTypeId':sys.argv[2]}}}))" \
    "$PROJECT" "$PROCESS_ID")" > /dev/null
  for _ in $(seq 1 30); do
    PROJECT_ID=$(ado GET "_apis/projects/$PROJECT?api-version=7.1" 2>/dev/null | jqr "d['id'] if d.get('state')=='wellFormed' else ''" 2>/dev/null || true)
    [[ -n "$PROJECT_ID" ]] && break; sleep 2
  done
  [[ -n "$PROJECT_ID" ]] || { echo "Project creation did not finish" >&2; exit 1; }
fi
echo "    id $PROJECT_ID"

# ensure_connection <service connection name> <app registration name> → prints the SC id; sets APP_ID.
ensure_connection() {
  local name="$1" app_name="$2" sc issuer subject
  APP_ID=$(az ad app list --display-name "$app_name" --query "[0].appId" -o tsv)
  if [[ -z "$APP_ID" ]]; then
    APP_ID=$(az ad app create --display-name "$app_name" --sign-in-audience AzureADMyOrg --query appId -o tsv)
  fi
  az ad sp show --id "$APP_ID" -o none 2>/dev/null || az ad sp create --id "$APP_ID" -o none

  sc=$(ado GET "$PROJECT/_apis/serviceendpoint/endpoints?endpointNames=$name&api-version=7.1")
  if [[ "$(echo "$sc" | jqr "d['count']")" == "0" ]]; then
    sc=$(ado POST "_apis/serviceendpoint/endpoints?api-version=7.1" "$(python3 -c "import json,sys;n,a,t,s,sn,pid,p=sys.argv[1:];print(json.dumps({
      'name':n,'type':'azurerm','url':'https://management.azure.com/','isShared':False,
      'description':'Managed by infra/scripts/setup-devops.sh (workload identity federation)',
      'authorization':{'scheme':'WorkloadIdentityFederation','parameters':{'tenantid':t,'serviceprincipalid':a}},
      'data':{'environment':'AzureCloud','scopeLevel':'Subscription','subscriptionId':s,'subscriptionName':sn,'creationMode':'Manual'},
      'serviceEndpointProjectReferences':[{'projectReference':{'id':pid,'name':p},'name':n}]}))" \
      "$name" "$APP_ID" "$TENANT_ID" "$SUB_ID" "$SUB_NAME" "$PROJECT_ID" "$PROJECT")")
  else
    sc=$(echo "$sc" | python3 -c "import sys,json;print(json.dumps(json.load(sys.stdin)['value'][0]))")
  fi
  SC_ID=$(echo "$sc" | jqr "d['id']")
  issuer=$(echo "$sc" | jqr "d['authorization']['parameters']['workloadIdentityFederationIssuer']")
  subject=$(echo "$sc" | jqr "d['authorization']['parameters']['workloadIdentityFederationSubject']")

  if [[ -z "$(az ad app federated-credential list --id "$APP_ID" --query "[?subject=='$subject'].name" -o tsv)" ]]; then
    az ad app federated-credential create --id "$APP_ID" -o none --parameters "$(python3 -c "import json,sys;print(json.dumps({
      'name':sys.argv[1],'issuer':sys.argv[2],'subject':sys.argv[3],'audiences':['api://AzureADTokenExchange'],
      'description':'Azure DevOps service connection'}))" "$name" "$issuer" "$subject")"
  fi
  echo "    $name: app $APP_ID, connection $SC_ID"
}

echo "==> Service connection sc-nladdress-dev (main branch)"
ensure_connection sc-nladdress-dev sp-nladdress-ado-dev
DEV_SC_ID="$SC_ID"
"$ROOT/infra/scripts/grant-pipeline.sh" "$APP_ID" > /dev/null

echo "==> Service connection sc-nladdress-feature (feature branches)"
ensure_connection sc-nladdress-feature sp-nladdress-ado-feature
"$ROOT/infra/scripts/grant-feature-pipeline.sh" "$APP_ID" > /dev/null

echo "==> Branch control on sc-nladdress-dev: refs/heads/main only"
# Needs the PAT scope "Pipeline Resources: use & manage"; without it, warn and continue (add the check in the UI).
add_branch_control() {
  local checks
  checks=$(ado GET "$PROJECT/_apis/pipelines/checks/configurations?resourceType=endpoint&resourceId=$DEV_SC_ID&\$expand=settings&api-version=7.1-preview.1") || return 1
if [[ "$(echo "$checks" | jqr "sum(1 for c in d['value'] if c.get('settings',{}).get('definitionRef',{}).get('name')=='evaluatebranchProtection')")" == "0" ]]; then
  ado POST "$PROJECT/_apis/pipelines/checks/configurations?api-version=7.1-preview.1" "$(python3 -c "import json,sys;print(json.dumps({
    'type':{'id':'fe1de3ee-a436-41b4-bb20-f6eb4cb879a7','name':'Task Check'},
    'settings':{'definitionRef':{'id':'86b05a0c-73e6-4f7d-b3cf-e38f3b39a75b','name':'evaluatebranchProtection','version':'0.0.1'},
      'displayName':'Branch control','inputs':{'allowedBranches':'refs/heads/main','ensureProtectionOfBranch':'false','allowUnknownStatusBranch':'false'},
      'retryInterval':5},
    'resource':{'type':'endpoint','id':sys.argv[1],'name':'sc-nladdress-dev'},'timeout':1440}))" "$DEV_SC_ID")" > /dev/null || return 1
fi
}
add_branch_control || echo "    WARNING: could not add the Branch control check; add it in the UI (sc-nladdress-dev → Approvals and checks)." >&2

echo "==> Variable group nladdress-dev"
GROUP_ID=$(az ad group show -g "$SQL_ADMIN_GROUP" --query id -o tsv)
vg=$(ado GET "$PROJECT/_apis/distributedtask/variablegroups?groupName=nladdress-dev&api-version=7.1")
if [[ "$(echo "$vg" | jqr "d['count']")" == "0" ]]; then
  ado POST "_apis/distributedtask/variablegroups?api-version=7.1" "$(python3 -c "import json,sys;print(json.dumps({
    'name':'nladdress-dev','type':'Vsts','description':'Non-secret values for pipelines/azure-pipelines.yml',
    'variables':{'SqlAdminGroupName':{'value':sys.argv[1]},'SqlAdminGroupObjectId':{'value':sys.argv[2]}},
    'variableGroupProjectReferences':[{'projectReference':{'id':sys.argv[3],'name':sys.argv[4]},'name':'nladdress-dev'}]}))" \
    "$SQL_ADMIN_GROUP" "$GROUP_ID" "$PROJECT_ID" "$PROJECT")" > /dev/null
fi

echo "==> Environments"
existing=$(ado GET "$PROJECT/_apis/distributedtask/environments?api-version=7.1" | jqr "' '.join(e['name'] for e in d['value'])")
for env in nladdress-dev nladdress-feature; do
  [[ " $existing " == *" $env "* ]] || ado POST "$PROJECT/_apis/distributedtask/environments?api-version=7.1" \
    "{\"name\":\"$env\",\"description\":\"Deployment target used by pipelines/azure-pipelines.yml\"}" > /dev/null
done

AGENT_POOL="${AGENT_POOL:-nladdress-local}"
echo "==> Self-hosted agent pool $AGENT_POOL (this project only; agents: install-selfhosted-agent.sh)"
POOL_ID=$(ado GET "_apis/distributedtask/pools?poolName=$AGENT_POOL&api-version=7.1" | jqr "d['value'][0]['id'] if d['count'] else ''")
if [[ -z "$POOL_ID" ]]; then
  POOL_ID=$(ado POST "_apis/distributedtask/pools?api-version=7.1" \
    "{\"name\":\"$AGENT_POOL\",\"autoProvision\":false,\"autoUpdate\":true,\"isHosted\":false}" | jqr "d['id']")
fi
if [[ "$(ado GET "$PROJECT/_apis/distributedtask/queues?queueName=$AGENT_POOL&api-version=7.1-preview.1" | jqr "d['count']")" == "0" ]]; then
  ado POST "$PROJECT/_apis/distributedtask/queues?authorizePipelines=false&api-version=7.1-preview.1" \
    "{\"name\":\"$AGENT_POOL\",\"pool\":{\"id\":$POOL_ID}}" > /dev/null
fi

echo
echo "Done: $BASE/$PROJECT/_settings/adminservices"
echo "Next: connect GitHub and create the pipelines from pipelines/azure-pipelines.yml and pipelines/cleanup-feature-envs.yml."
