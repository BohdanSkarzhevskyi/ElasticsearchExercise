#!/usr/bin/env bash
# Installs an Azure Pipelines self-hosted agent on this Linux machine as a systemd service (idempotent).
# Run with sudo from your normal user (whose `az login` is used once to register the agent):
#
#   sudo ADO_ORG=boleskarg ./infra/scripts/install-selfhosted-agent.sh
#   sudo ADO_ORG=boleskarg ADO_PAT_FILE=~/.config/nladdress/ado-pat ./infra/scripts/install-selfhosted-agent.sh
#     (PAT with "Agent Pools: read & manage"; needed when the org does not accept the az login token)
#
# Isolation: jobs run as a dedicated system user 'azdevops' (home /var/lib/azdevops), so pipeline code cannot read
# your home directory, az login, SSH keys or GitHub token. It is in the 'docker' group because the integration tests
# use Testcontainers; note that Docker access is root-equivalent on this host. Mitigations: only this project's
# pipelines may use the pool, and PR builds from forks are disabled on the pipeline (the repository is public).
#
# Uninstall: cd /opt/azdevops-agent && sudo ./svc.sh stop && sudo ./svc.sh uninstall &&
#            sudo -u azdevops ./config.sh remove --auth pat --token "$(az account get-access-token \
#              --resource 499b84ac-1321-427f-aa17-267ca6975798 --query accessToken -o tsv)"
set -euo pipefail

ORG="${ADO_ORG:?Azure DevOps organization, e.g. ADO_ORG=boleskarg}"
POOL="${AGENT_POOL:-nladdress-local}"
AGENT_NAME="${AGENT_NAME:-$(hostname)}"
AGENT_USER="${AGENT_USER:-azdevops}"
AGENT_DIR="${AGENT_DIR:-/opt/azdevops-agent}"
AGENT_HOME="/var/lib/$AGENT_USER"

[[ $EUID -eq 0 ]] || { echo "Run with sudo." >&2; exit 1; }
CALLER="${SUDO_USER:?run via sudo from the user that is logged in with az}"
for c in curl tar docker az git zip unzip jq python3; do command -v "$c" >/dev/null || { echo "Missing: $c" >&2; exit 1; }; done

echo "==> User $AGENT_USER (docker group, no sudo)"
id "$AGENT_USER" &>/dev/null || useradd --system --create-home --home-dir "$AGENT_HOME" --shell /bin/bash "$AGENT_USER"
usermod -aG docker "$AGENT_USER"

if [[ ! -f "$AGENT_DIR/.agent" ]]; then
  echo "==> Downloading the agent"
  VERSION=$(curl -fsSL https://api.github.com/repos/microsoft/azure-pipelines-agent/releases/latest \
    | python3 -c "import sys,json;print(json.load(sys.stdin)['tag_name'].lstrip('v'))")
  mkdir -p "$AGENT_DIR"
  curl -fsSL "https://download.agent.dev.azure.com/agent/$VERSION/vsts-agent-linux-x64-$VERSION.tar.gz" | tar -xz -C "$AGENT_DIR"
  chown -R "$AGENT_USER:$AGENT_USER" "$AGENT_DIR"
  "$AGENT_DIR/bin/installdependencies.sh" > /dev/null

  echo "==> Registering agent $AGENT_NAME in pool $POOL (version $VERSION)"
  # A PAT or an Entra access token works as the registration credential; the agent then uses its own key pair.
  if [[ -n "${ADO_PAT_FILE:-}" ]]; then
    TOKEN=$(tr -d '[:space:]' < "$ADO_PAT_FILE")
  else
    TOKEN=$(sudo -u "$CALLER" az account get-access-token --resource 499b84ac-1321-427f-aa17-267ca6975798 --query accessToken -o tsv)
  fi
  (cd "$AGENT_DIR" && sudo -u "$AGENT_USER" ./config.sh --unattended --acceptTeeEula \
    --url "https://dev.azure.com/$ORG" --auth pat --token "$TOKEN" \
    --pool "$POOL" --agent "$AGENT_NAME" --replace --work "$AGENT_HOME/_work")
fi

echo "==> systemd service"
cd "$AGENT_DIR"
if ! ./svc.sh status &>/dev/null || ./svc.sh status 2>&1 | grep -q "not installed"; then
  ./svc.sh install "$AGENT_USER"
fi
./svc.sh start || true
./svc.sh status | grep -E "Active:|Loaded:" || true
echo "Done. Agent '$AGENT_NAME' in pool '$POOL' runs as $AGENT_USER."
