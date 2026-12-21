# Passkey and native QR qualification

Use only disposable accounts, databases and simulators. Do not publish QR
images, action links, callbacks, browser storage, tokens or device keys.
The exact build commands live in [Nephos CI](../.github/workflows/ci.yml).

The Linux integration job verifies the shipped mobile client, not a more
permissive test client. `scripts/identity-production-smoke.py` checks the
closed realm, HTTPS discovery, PKCE and retired grants. `scripts/passkey-smoke.py`
uses Chromium's virtual user-verified resident authenticator against real
Keycloak, checks cancelled and consumed invitations, signs in twice, exercises
renewal after a lost response, and verifies revocation and membership denial.
`scripts/admin-ux-smoke.py` covers the operator-visible device controls.

The separate macOS job starts PostgreSQL, Keycloak with the built admin
provider, Catalog and a localhost HTTPS edge. Its throwaway CA is installed
only on the dedicated simulator. The debug qualification app decodes a real
registration PNG. A loopback-only test bridge drives Chromium for the two
interactive browser steps and returns their callbacks. The native code itself
constructs the PKCE request, exchanges the code, validates tokens, persists
and reads the Keychain, renews, calls Catalog and revokes the session. No
authorization code, passkey or access token is injected into the app.

```sh
python3 -m pip install -r scripts/native-qr-ci-requirements.txt \
  -r scripts/qr-identity-requirements.txt -r scripts/browser-requirements.txt
python3 -m playwright install chromium --only-shell
python3 scripts/native-qr-ci.py --simulator SIMULATOR_UUID \
  --keycloak-dist /path/to/keycloak-26.8.1 \
  --provider-jar deploy/keycloak/admin-provider/target/nephos-keycloak-admin-provider.jar
```

The fixture requires Xcode, the pinned .NET SDK, JDK 21 or 25, PostgreSQL 17,
OpenSSL 3 and Caddy. Delete the disposable simulator after the run. This tests
neither Apple's actual authentication sheet nor physical Face ID, camera,
Secure Enclave or iCloud passkey sync. Verify those separately on an unlocked
iPhone connected to the same tailnet.
