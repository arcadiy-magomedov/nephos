#!/usr/bin/env python3
"""Check the deployed production-mode provider and the public HTTPS route boundary."""

import urllib.parse

import smoke


def main():
    issuer = smoke.request(smoke.API + "/v1/config")["issuer"]
    assert issuer.startswith("https://") and issuer.endswith("/realms/nephos")
    discovery = smoke.request(issuer + "/.well-known/openid-configuration")
    assert discovery["issuer"] == issuer
    assert "S256" in discovery["code_challenge_methods_supported"]
    for field in ("authorization_endpoint", "token_endpoint", "revocation_endpoint", "jwks_uri", "userinfo_endpoint"):
        assert discovery[field].startswith(issuer + "/protocol/openid-connect/")
    admin = smoke.admin_token()
    base = smoke.IDENTITY + "/admin/realms/nephos"
    realm = smoke.request(base, token=admin)
    assert not realm["registrationAllowed"] and not realm["resetPasswordAllowed"]
    assert realm["browserFlow"] == "nephos-passkeys-v2"
    assert realm["webAuthnPolicyPasswordlessUserVerificationRequirement"] == "required"
    assert realm["offlineSessionIdleTimeout"] == 180 * 24 * 60 * 60 and not realm["offlineSessionMaxLifespanEnabled"]
    (client,) = smoke.request(base + "/clients?clientId=nephos-ios", token=admin)
    assert client["publicClient"] and client["standardFlowEnabled"] and not client["directAccessGrantsEnabled"]
    assert set(client["redirectUris"]) == {"nephos://oauth/callback", "nephos://oauth/enrolled"}
    assert client["attributes"]["pkce.code.challenge.method"] == "S256"
    for grant in ("qr", "login-pin"):
        response = smoke.request(
            discovery["token_endpoint"],
            data=urllib.parse.urlencode(
                {"client_id": "nephos-ios", "grant_type": "urn:nephos:params:oauth:grant-type:" + grant}
            ).encode(),
            headers={"Content-Type": "application/x-www-form-urlencoded"},
            expected=400,
        )
        assert response["error"] == "unsupported_grant_type"
    for path in ("users", "identities", "request-pin", "enrollment/config"):
        smoke.request(issuer + "/nephos-admin/" + path, expected=404)
    smoke.request(smoke.IDENTITY + "/realms/nephos/nephos-admin/users", expected=401)
    print("PASS: closed passkey realm, private administration, standard mobile OIDC and retired QR/PIN grants")


if __name__ == "__main__":
    main()
