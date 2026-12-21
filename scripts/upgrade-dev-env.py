#!/usr/bin/env python3
"""Append new development settings without rotating existing credentials."""

import os
import secrets
from pathlib import Path

path = Path(__file__).resolve().parents[1] / ".env"
existing = {line.split("=", 1)[0] for line in path.read_text().splitlines() if "=" in line}
with path.open("a") as output:
    for name in (
        "ADMIN_OIDC_CLIENT_SECRET",
        "ADMIN_SESSION_SECRET",
        "ADMIN_SESSION_STORE_PASSWORD",
        "SERVICE_KEY",
        "SERVER_ID",
        "ADMIN_SERVICE_KEY",
        "IDENTITY_ADMIN_SERVICE_KEY",
        "API_INTROSPECTION_CLIENT_SECRET",
        "S3_ACCESS_KEY",
        "S3_SECRET_KEY",
    ):
        if name not in existing:
            output.write(f"{name}={secrets.token_hex(24)}\n")
    output.flush()
    if "COMPOSE_PROFILES" not in existing:
        output.write("COMPOSE_PROFILES=observability\n")
    output.flush()
    os.fsync(output.fileno())
os.chmod(path, 0o600)
print("Development settings upgraded; existing credentials unchanged.")
