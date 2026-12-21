#!/usr/bin/env python3
"""Passkey registration and actual mobile-client OIDC on an isolated Compose deployment."""

import urllib.parse
import uuid

import smoke
from dpop_proof import claims, proof
from passkey_fixture import CLIENT, authenticator, browser_args, refresh, register, sign_in
from playwright.sync_api import sync_playwright


def main():
    issuer = smoke.request(smoke.API + "/v1/config")["issuer"]
    assert urllib.parse.urlsplit(issuer).hostname == "localhost", "Use a disposable localhost stack only."
    origin = issuer.removesuffix("/realms/nephos")
    private = smoke.IDENTITY + "/realms/nephos/nephos-admin/users/"
    headers = {"X-Nephos-Identity-Service-Key": smoke.ENV["IDENTITY_ADMIN_SERVICE_KEY"]}
    admin_url = smoke.IDENTITY + "/admin/realms/nephos"
    username = "passkey-smoke-" + uuid.uuid4().hex
    with smoke.AdminSession() as admin, sync_playwright() as runtime:
        admin.submit({"action": "create", "username": username, "email": username + "@example.test"})
        subject = smoke.request(admin_url + "/users?exact=true&username=" + username, token=smoke.admin_token())[0][
            "id"
        ]
        endpoint = private + subject

        def invite():
            issued = smoke.request(endpoint + "/invitations", headers=headers, method="POST")
            qr = issued["qr"]
            assert set(qr) == {"version", "server", "enrollment"} and qr["version"] == 2 and qr["server"] == origin
            assert qr["enrollment"].startswith(issuer + "/login-actions/action-token?key=")
            return issued

        try:
            browser = runtime.chromium.launch(headless=True, args=browser_args())
            page = browser.new_page()
            page.set_default_timeout(15000)
            session, device = authenticator(page)
            cancelled = invite()
            smoke.request(endpoint + "/invitations/" + cancelled["inviteId"], headers=headers, method="DELETE")
            assert page.goto(cancelled["qr"]["enrollment"]).status == 400
            page.context.clear_cookies()
            invitation = invite()["qr"]["enrollment"]
            assert register(page, invitation) == "nephos://oauth/enrolled"
            credentials = session.send("WebAuthn.getCredentials", {"authenticatorId": device})["credentials"]
            assert len(credentials) == 1 and credentials[0]["isResidentCredential"]
            assert credentials[0]["rpId"] == "localhost"
            smoke.request(endpoint + "/invitations", headers=headers, method="POST", expected=409)
            page.context.clear_cookies()
            assert page.goto(invitation).status == 400
            print("PASS: single-use, cancellable WebAuthn registration for an administrator-provisioned account")
            key, tokens = sign_in(page, issuer)
            token = tokens["access_token"]
            assert claims(token)["sub"] == subject
            assert smoke.request(issuer + "/protocol/openid-connect/userinfo", token=token)["sub"] == subject
            assert len(smoke.request(smoke.API + "/v1/libraries", token=token)["items"]) == 1
            original = tokens["refresh_token"]
            refresh(issuer, key, original)
            renewed = refresh(issuer, key, original)
            assert claims(renewed["refresh_token"])["cnf"] == claims(original)["cnf"]
            print("PASS: passkey login, S256 PKCE, bearer API access and same-key recovery after lost renewal")
            other_key, other = sign_in(page, issuer)
            assert claims(other["access_token"])["sid"] != claims(token)["sid"]
            revoke = issuer + "/protocol/openid-connect/revoke"
            smoke.request(
                revoke,
                data=urllib.parse.urlencode({"client_id": CLIENT, "token": other["refresh_token"]}).encode(),
                headers={"Content-Type": "application/x-www-form-urlencoded", "DPoP": proof(other_key, revoke)},
            )
            refresh(issuer, other_key, other["refresh_token"], expected=400)
            refresh(issuer, key, original)
            smoke.sql(
                "UPDATE principals SET enabled=false,administration_denied=true WHERE subject=:'subject';",
                subject=subject,
            )
            smoke.request(smoke.API + "/v1/libraries", token=token, expected=403)
            assert "Completed" in admin.submit({"action": "access", "subject": subject})
            smoke.request(smoke.API + "/v1/libraries", token=token, expected=401)
            refresh(issuer, key, original, expected=400)
            browser.close()
            print("PASS: independent mobile sessions, revocation, membership denial and administrator disablement")
        finally:
            smoke.sql(
                """
                CREATE TEMP TABLE fixture_libraries AS SELECT library_id FROM library_members WHERE subject=:'subject';
                DELETE FROM administration_events WHERE operation_id IN(
                    SELECT id FROM administration_operations WHERE subject=:'subject');
                DELETE FROM administration_operations WHERE subject=:'subject';
                DELETE FROM library_members WHERE subject=:'subject';
                DELETE FROM principals WHERE subject=:'subject';
                DELETE FROM libraries WHERE id IN (SELECT library_id FROM fixture_libraries);
                """,
                subject=subject,
            )
            smoke.request(admin_url + "/users/" + subject, method="DELETE", token=smoke.admin_token(), expected=204)


if __name__ == "__main__":
    main()
