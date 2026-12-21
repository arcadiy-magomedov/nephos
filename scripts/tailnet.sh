#!/bin/sh
# Use the same Compose overlays for start, status, logs, upgrades and shutdown.
set -eu
cd "$(dirname "$0")/.."
PUBLIC_HOST="$(tailscale status --json | python3 -c '
import json, re, sys
status = json.load(sys.stdin)
host = status["Self"]["DNSName"].rstrip(".")
if (status["BackendState"] != "Running" or not re.fullmatch(r"[a-z0-9-]+\.[a-z0-9-]+\.ts\.net", host)
        or host not in status.get("CertDomains", [])):
    sys.exit("Enable Tailscale, MagicDNS and HTTPS certificates for this machine first.")
print(host)
')"
export PUBLIC_HOST
exec docker compose -f compose.yaml -f compose.tls.yaml -f compose.tailscale.yaml "$@"
