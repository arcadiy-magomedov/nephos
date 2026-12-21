"""Disposable browser fixture for the shipped public OIDC client. Never print action links or tokens."""

import base64
import hashlib
import re
import secrets
import urllib.parse

from cryptography import x509
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec
from dpop_proof import b64, claims, proof, thumbprint

CLIENT = "nephos-ios"
CALLBACK = "nephos://oauth/callback"


def browser_args(cert_path=None):
    # Chromium does not use SSL_CERT_FILE. Pin only the disposable localhost leaf.
    from pathlib import Path

    cert = x509.load_pem_x509_certificate((cert_path or Path("artifacts/admin-tls/tls.crt")).read_bytes())
    public = cert.public_key().public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)
    return ["--ignore-certificate-errors-spki-list=" + base64.b64encode(hashlib.sha256(public).digest()).decode()]


def authenticator(page):
    session = page.context.new_cdp_session(page)
    session.send("WebAuthn.enable")
    device = session.send(
        "WebAuthn.addVirtualAuthenticator",
        {
            "options": {
                "protocol": "ctap2",
                "transport": "internal",
                "hasResidentKey": True,
                "hasUserVerification": True,
                "isUserVerified": True,
                "automaticPresenceSimulation": True,
            }
        },
    )["authenticatorId"]
    page.on("dialog", lambda dialog: dialog.accept("Nephos test passkey"))
    return session, device


def register(page, enrollment_url):
    page.goto(enrollment_url)
    proceed = page.get_by_role("link", name=re.compile("proceed", re.I))
    if proceed.count():
        proceed.click()
    assert not page.locator("#firstName, #email").count(), "Passkey registration must not require a profile form."
    page.get_by_role("button", name=re.compile("^Register", re.I)).click()
    link = page.locator('a[href^="nephos://oauth/enrolled"]')
    link.wait_for()
    return link.get_attribute("href")


def token_request(issuer, key, form, expected=200):
    import smoke

    endpoint = issuer + "/protocol/openid-connect/token"
    return smoke.request(
        endpoint,
        data=urllib.parse.urlencode({"client_id": CLIENT, **form}).encode(),
        headers={"Content-Type": "application/x-www-form-urlencoded", "DPoP": proof(key, endpoint)},
        expected=expected,
    )


def refresh(issuer, key, refresh_token, expected=200):
    return token_request(issuer, key, {"grant_type": "refresh_token", "refresh_token": refresh_token}, expected)


def authorize(page, url):
    page.context.clear_cookies()
    with page.expect_response(
        lambda response: response.headers.get("location", "").startswith(CALLBACK + "?")
    ) as result:
        page.goto(url)
        authenticate = page.get_by_role("button", name=re.compile("Sign in with Passkey", re.I))
        if authenticate.count():
            authenticate.click()
    return result.value.headers["location"]


def sign_in(page, issuer):
    verifier = secrets.token_urlsafe(48)
    state = secrets.token_urlsafe(24)
    nonce = secrets.token_urlsafe(24)
    query = urllib.parse.urlencode(
        {
            "client_id": CLIENT,
            "redirect_uri": CALLBACK,
            "response_type": "code",
            "scope": "openid offline_access",
            "state": state,
            "nonce": nonce,
            "code_challenge": b64(hashlib.sha256(verifier.encode()).digest()),
            "code_challenge_method": "S256",
        }
    )
    callback = authorize(page, issuer + "/protocol/openid-connect/auth?" + query)
    returned = urllib.parse.parse_qs(urllib.parse.urlsplit(callback).query)
    assert returned["state"] == [state] and returned["iss"] == [issuer] and len(returned["code"]) == 1
    key = ec.generate_private_key(ec.SECP256R1())
    tokens = token_request(
        issuer,
        key,
        {
            "grant_type": "authorization_code",
            "redirect_uri": CALLBACK,
            "code": returned["code"][0],
            "code_verifier": verifier,
        },
    )
    assert claims(tokens["id_token"])["nonce"] == nonce
    assert tokens["token_type"].lower() == "bearer"
    offline = claims(tokens["refresh_token"])
    assert offline["typ"] == "Offline" and offline["cnf"]["jkt"] == thumbprint(key)
    assert offline["iss"] == issuer and offline["azp"] == CLIENT
    return key, tokens
