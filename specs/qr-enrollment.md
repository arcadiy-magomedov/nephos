# Passkey enrollment and device sign-in

Only an operator can provision a known user and personal library. Users cannot
self-register, request a PIN, or redeem a QR for OAuth credentials. The private
console offers two QR codes:

- **Registration** authorizes the first passkey for one enabled user. Verify the
  recipient in person. The five-minute link is sensitive: never publish it,
  put it in a support ticket or share a screenshot. Cancel an unused code if
  delivery is uncertain. Replacement invalidates the previous link.
- **Server** contains only the canonical origin. It can be reused by anyone
  with an existing passkey, including a synced passkey on another device. It
  cannot create a user, register a credential or grant access.

## Wire contract

The server QR is `{"version":2,"server":"https://machine.tailnet.ts.net"}`.
Registration adds `enrollment`, an absolute URL on that exact origin under
`/realms/nephos/login-actions/action-token` with only a Keycloak `key` and
`client_id=nephos-ios`. No application credentials, arbitrary redirects, or
separate upload destination are accepted. Use a stable, trusted HTTPS DNS
hostname on the default port. See [Tailscale Serve](operations.md#tailscale-serve).

The console calls the service-key-protected `POST /realms/nephos/nephos-admin/users/{subject}/invitations`
on the private identity network. Keycloak signs an execute-actions token for
`webauthn-register-passwordless`. The latest invitation's cancellation key is
stored, not a replayable copy of the registration link. List and cancel via
`GET .../invitations` and `DELETE .../invitations/{inviteId}`. These endpoints
are not routed through the tailnet edge. Do not treat cancellation of an
unused link as revocation of a credential that was already registered.

The app obtains `/v1/config`, checks the canonical issuer and client, then
validates OIDC discovery endpoints against that origin. Registration runs in
the system browser. Select **Register**, approve creation of the passkey,
then return to the application using `nephos://oauth/enrolled`. That return
is not a sign-in. If interrupted after registration, use the server QR.

Both paths now start a fresh OIDC authorization code request with S256 PKCE,
state and nonce, `openid offline_access`, and `nephos://oauth/callback`.
Keycloak requires a discoverable passkey and user verification. The private
passkey and biometric data never go to Nephos. The app verifies the callback
and token signatures, issuer, client, nonce, subject and lifetime. It saves
credentials in the device-local Keychain. No native Associated Domains
entitlement is needed for the browser ceremony.

## Persistent sessions

WebAuthn authenticates the user; the independent per-installation P-256 key
binds **refresh** credentials using DPoP (RFC 9449). The Keycloak client
condition scopes the stock refresh-only binding policy to mobile token
requests, renewals and revocation. Five-minute bearer access tokens still
require live introspection and Catalog authorization. Silent renewal extends
the 180-day idle window; single-use rotation is disabled so a lost refresh
response does not require another login. An interrupted *initial* code
exchange instead requires a new passkey login, not an enrollment receipt.
The app must not treat a temporary outage as revocation.

Device revocation removes the corresponding online and offline sessions,
not the user's passkey. Disable the account to block new login. If the last
passkey is lost, verify the owner's identity, revoke sessions and remove the
lost WebAuthn credential in private Keycloak administration before authorizing
new registration. Never enable self-registration or a password fallback.

## Configuration and migration

This is a breaking upgrade. Back up identity and Catalog databases and keep
ingress closed until the upgrade succeeds. Keep the legacy enrollment table
available for the provider's one-time identity revision/epoch migration.
Build `deploy/keycloak/admin-provider` and deploy Keycloak, `admin-init`, the
console and the new app together. The public Keycloak hostname and console's
`NEPHOS_PUBLIC_ORIGIN` must agree. Master-realm administration stays local.

`admin-init` removes legacy policy references, reconciles the browser flow
and mobile client, and revokes previous mobile sessions once before setting
the client marker `nephos.passkey.version=2`. Further normal starts must not
sign out new devices. Old QR payloads, PINs, session receipts and mobile
credentials are not migrated. Account, membership, media and local upload
identity are not login credentials and are retained. Retire the old binaries;
do not roll them back against an upgraded identity database.

See [qualification](native-qr-ci.md) for verification boundaries.
