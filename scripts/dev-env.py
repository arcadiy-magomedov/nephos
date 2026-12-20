#!/usr/bin/env python3
"""Generate local-only credentials without putting them in command output."""

import base64
import os
import secrets
from pathlib import Path

root = Path(__file__).resolve().parents[1]
path = Path(os.environ.get("NEPHOS_ENV_FILE", root / ".env"))
path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
names = [
    "POSTGRES_PASSWORD",
    "LIBRARY_OWNER_PASSWORD",
    "LIBRARY_APP_PASSWORD",
    "S3_ACCESS_KEY",
    "S3_SECRET_KEY",
    "KEYCLOAK_DB_PASSWORD",
    "KEYCLOAK_ADMIN_PASSWORD",
    "ADMIN_OIDC_CLIENT_SECRET",
    "ADMIN_SESSION_SECRET",
    "ADMIN_SESSION_STORE_PASSWORD",
    "GRAFANA_PASSWORD",
    "SERVICE_KEY",
    "SERVER_ID",
    "ADMIN_SERVICE_KEY",
    "IDENTITY_ADMIN_SERVICE_KEY",
    "NEPHOS_PIN_PEPPER",
    "API_INTROSPECTION_CLIENT_SECRET",
]
fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
with os.fdopen(fd, "w") as output:
    for name in names:
        output.write(f"{name}={secrets.token_hex(24)}\n")
    output.write(f"NEPHOS_QR_DELIVERY_KEY={base64.b64encode(secrets.token_bytes(32)).decode()}\n")
    output.write("NEPHOS_QR_KEY_VERSION=1\n")
    output.write("COMPOSE_PROFILES=observability\n")
print("Created ignored .env with owner-only permissions. Existing files are never overwritten.")
