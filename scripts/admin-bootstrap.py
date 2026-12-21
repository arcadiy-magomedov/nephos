#!/usr/bin/env python3
"""Provision private OIDC clients and migrate mobile sign-in to passkeys."""

import json
import os
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

from admin_config import CALLBACK, CLIENT_ID, IDENTITY_PUBLIC_URL

REALM = "/admin/realms/nephos"


def configure_passkey_flow(call, token, definition):
    flows = REALM + "/authentication/flows"
    alias = definition["browserFlow"]
    flow = next(item for item in definition["authenticationFlows"] if item["alias"] == alias)
    if not any(item["alias"] == alias for item in call(flows, token=token)):
        call(flows, {key: value for key, value in flow.items() if key != "authenticationExecutions"}, token)
    path = flows + "/" + alias + "/executions"
    executions = call(path, token=token)
    (desired,) = flow["authenticationExecutions"]
    if not executions:
        call(path + "/execution", {"provider": desired["authenticator"], "priority": desired["priority"]}, token)
        executions = call(path, token=token)
    if len(executions) != 1 or executions[0]["providerId"] != desired["authenticator"]:
        raise RuntimeError("Unexpected execution in the passkey-only browser flow.")
    if executions[0]["requirement"] != "REQUIRED":
        call(path, {**executions[0], "requirement": "REQUIRED"}, token, "PUT")


def revoke_mobile_sessions(call, token, client_path):
    for collection, offline in (("user-sessions", "false"), ("offline-sessions", "true")):
        # Always fetch page one: deleting a session shifts subsequent pages.
        previous = set()
        while sessions := call(client_path + "/" + collection + "?max=100", token=token):
            ids = {item["id"] for item in sessions}
            if ids & previous:
                raise RuntimeError("Mobile session revocation could not be confirmed.")
            for session_id in ids:
                path = REALM + "/sessions/" + session_id + "?isOffline=" + offline
                try:
                    call(path, token=token, method="DELETE")
                except urllib.error.HTTPError as error:
                    if error.code != 404:
                        raise
            previous = ids


def reconcile_client_policies(call, token, definition):
    # The old executor is gone. Keycloak fails even GET /clients/{id} until
    # the obsolete policy is unbound; policy metadata itself remains readable.
    path = REALM + "/client-policies/"
    policies = call(path + "policies", token=token).get("policies", [])
    retained = [item for item in policies if item["name"] != "nephos-persistent-login"]
    if policies != retained:
        call(path + "policies", {"policies": retained}, token, "PUT")
    profiles = call(path + "profiles", token=token).get("profiles", [])
    for collection, existing, desired in (
        ("profiles", profiles, definition["clientProfiles"]["profiles"]),
        ("policies", retained, definition["clientPolicies"]["policies"]),
    ):
        names = {item["name"] for item in desired} | {"nephos-persistent-login"}
        merged = [item for item in existing if item["name"] not in names] + desired
        if merged != existing:
            call(path + collection, {collection: merged}, token, "PUT")


def configure_mobile_policy(call, token):
    definition = json.loads((Path(__file__).resolve().parents[1] / "deploy/keycloak/nephos-realm.json").read_text())
    reconcile_client_policies(call, token, definition)
    mobile = next(item for item in definition["clients"] if item["clientId"] == "nephos-ios")
    clients = call(REALM + "/clients?clientId=nephos-ios", token=token)
    if len(clients) != 1:
        raise RuntimeError("Expected exactly one Nephos iOS identity client.")
    client_path = REALM + "/clients/" + clients[0]["id"]
    client = call(client_path, token=token)
    if client.get("attributes", {}).get("nephos.passkey.version") != "2":
        call(client_path, {"enabled": False}, token, "PUT")
        revoke_mobile_sessions(call, token, client_path)
    configure_passkey_flow(call, token, definition)
    realm = call(REALM, token=token)
    listeners = [name for name in realm.get("eventsListeners", []) if name != "nephos-enrollment"]
    settings = {
        key: value
        for key, value in definition.items()
        if key.startswith("webAuthnPolicyPasswordless")
        or key
        in (
            "browserFlow",
            "registrationAllowed",
            "resetPasswordAllowed",
            "rememberMe",
            "bruteForceProtected",
            "accessTokenLifespan",
            "revokeRefreshToken",
            "offlineSessionIdleTimeout",
            "offlineSessionMaxLifespanEnabled",
            "adminEventsEnabled",
            "adminEventsDetailsEnabled",
        )
    }
    call(
        REALM,
        {
            **settings,
            "eventsListeners": list(dict.fromkeys([*listeners, *definition["eventsListeners"]])),
            "clientOfflineSessionIdleTimeout": 0,
        },
        token,
        "PUT",
    )
    # VERIFY_PROFILE should not ask an invited account owner for personal data.
    profile_path = REALM + "/users/profile"
    profile = call(profile_path, token=token)
    changed = False
    for attribute in profile["attributes"]:
        if attribute["name"] in ("email", "firstName", "lastName") and "required" in attribute:
            del attribute["required"]
            changed = True
    if changed:
        call(profile_path, profile, token, "PUT")
    scopes = {scope["name"]: scope["id"] for scope in call(REALM + "/client-scopes", token=token)}
    for kind, names in (("default", ("basic", "profile")), ("optional", ("offline_access",))):
        for name in names:
            call(client_path + "/" + kind + "-client-scopes/" + scopes[name], token=token, method="PUT")
    # Keycloak merges attributes on PUT. Omission leaves stale values in place.
    attributes = {
        "client.offline.session.idle.timeout": "",
        "client.offline.session.max.lifespan": "",
        "nephos.qr.dpop.required": "",
        "dpop.bound.access.tokens": "",
        **mobile["attributes"],
        "nephos.passkey.version": "2",
    }
    # Publish the migration marker and re-enable the client in the same update.
    changes = {key: value for key, value in mobile.items() if key not in ("protocolMappers", "attributes")}
    call(client_path, {**changes, "attributes": attributes, "authenticationFlowBindingOverrides": {}}, token, "PUT")


def main():
    identity = os.environ["IDENTITY_URL"].rstrip("/")

    def call(path, data=None, token=None, method=None):
        headers = {}
        if isinstance(data, (dict, list)):
            data = json.dumps(data).encode()
            headers["Content-Type"] = "application/json"
        elif data is not None:
            headers["Content-Type"] = "application/x-www-form-urlencoded"
        if token:
            headers["Authorization"] = "Bearer " + token
        req = urllib.request.Request(identity + path, data=data, headers=headers, method=method)
        with urllib.request.urlopen(req, timeout=10) as response:
            body = response.read()
            return json.loads(body) if body else None

    for attempt in range(60):
        try:
            token = call(
                "/realms/master/protocol/openid-connect/token",
                urllib.parse.urlencode(
                    {
                        "client_id": "admin-cli",
                        "grant_type": "password",
                        "username": "admin",
                        "password": os.environ["ADMIN_PASSWORD"],
                    }
                ).encode(),
            )["access_token"]
            break
        except urllib.error.HTTPError as error:
            if error.code < 500:
                raise SystemExit(f"Operator bootstrap rejected by identity provider (HTTP {error.code}).") from None
        except (urllib.error.URLError, ConnectionError, TimeoutError):
            pass
        if attempt == 59:
            raise SystemExit("Identity provider unavailable; operator bootstrap was not completed.")
        time.sleep(2)

    realm = call("/admin/realms/master", token=token)
    attributes = {**realm.get("attributes", {}), "frontendUrl": IDENTITY_PUBLIC_URL}
    call(
        "/admin/realms/master",
        {"attributes": attributes, "bruteForceProtected": True},
        token,
        "PUT",
    )
    # Changing the private master issuer invalidates the bootstrap token's issuer.
    token = call(
        "/realms/master/protocol/openid-connect/token",
        urllib.parse.urlencode(
            {
                "client_id": "admin-cli",
                "grant_type": "password",
                "username": "admin",
                "password": os.environ["ADMIN_PASSWORD"],
            }
        ).encode(),
    )["access_token"]
    definition = {
        "clientId": CLIENT_ID,
        "name": "Nephos administration",
        "enabled": True,
        "protocol": "openid-connect",
        "publicClient": False,
        "secret": os.environ["ADMIN_OIDC_CLIENT_SECRET"],
        "standardFlowEnabled": True,
        "implicitFlowEnabled": False,
        "directAccessGrantsEnabled": False,
        "serviceAccountsEnabled": False,
        "fullScopeAllowed": False,
        "redirectUris": [CALLBACK],
        "webOrigins": [],
        "defaultClientScopes": ["profile", "roles"],
        "attributes": {"pkce.code.challenge.method": "S256"},
        "protocolMappers": [
            {
                "name": "operator-roles",
                "protocol": "openid-connect",
                "protocolMapper": "oidc-usermodel-realm-role-mapper",
                "config": {
                    "claim.name": "realm_access.roles",
                    "jsonType.label": "String",
                    "multivalued": "true",
                    "id.token.claim": "true",
                    "access.token.claim": "true",
                    "userinfo.token.claim": "false",
                },
            }
        ],
    }
    path = "/admin/realms/master/clients"
    clients = call(path + "?clientId=" + CLIENT_ID, token=token)
    if clients:
        client_id = clients[0]["id"]
        call(path + "/" + client_id, definition, token, "PUT")
    else:
        call(path, definition, token)
        client_id = call(path + "?clientId=" + CLIENT_ID, token=token)[0]["id"]
    role = call("/admin/realms/master/roles/admin", token=token)
    call(path + "/" + client_id + "/scope-mappings/realm", [role], token)
    api_client_id = "nephos-api-introspection"
    api_definition = {
        "clientId": api_client_id,
        "name": "Nephos API token introspection",
        "enabled": True,
        "protocol": "openid-connect",
        "publicClient": False,
        "secret": os.environ["API_INTROSPECTION_CLIENT_SECRET"],
        "standardFlowEnabled": False,
        "implicitFlowEnabled": False,
        "directAccessGrantsEnabled": False,
        "serviceAccountsEnabled": False,
    }
    api_path = "/admin/realms/nephos/clients"
    configure_mobile_policy(call, token)
    api_clients = call(api_path + "?clientId=" + api_client_id, token=token)
    if api_clients:
        call(api_path + "/" + api_clients[0]["id"], api_definition, token, "PUT")
    else:
        call(api_path, api_definition, token)
    print("Private operator and API introspection clients configured; end-user credentials unchanged.")


if __name__ == "__main__":
    main()
