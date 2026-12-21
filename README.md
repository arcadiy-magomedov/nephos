# Nephos

Self-hosted, S3-backed photo and video backup for intranet/Tailscale access, with a native iOS app, resumable uploads,
Live Photo support, private sharing and optional local face recognition.
Accounts are created by an administrator; there is no public registration.
Books, cinema libraries and semantic search are planned, not yet implemented.

[Specifications](specs/README.md) include the
[system and UX diagrams](specs/system-and-flows.md).
Use requires permission under the [license](LICENSE).

## Requirements

- Docker with Docker Compose v2.
- Python 3.12 or newer.
- Several GB of RAM and enough disk space for your media.
- For iOS: macOS with Xcode, an iOS 17+ device, and a trusted HTTPS server address.
- For local backend development: the .NET SDK pinned in `global.json`.

## Setup

From the repository root:

```sh
python3.12 scripts/dev-env.py
```

This creates local credentials in `.env`. For an existing installation, run
`python3.12 scripts/upgrade-dev-env.py` instead; existing credentials are kept.
Set `COMPOSE_PROFILES=""` in `.env` to omit the optional monitoring containers.

The S3 rewrite requires a coordinated backend/iOS upgrade and a fresh development
deployment. Old filesystem media is not automatically imported; preserve existing
volumes and follow the [cutover notes](specs/operations.md#development-cutover).

Keep an independent backup of your media and credentials. RAID is not a backup.

## Launch

```sh
docker compose up -d --build
```

Open the [admin console](http://localhost:18082) and sign in as `admin` using
`KEYCLOAK_ADMIN_PASSWORD` from `.env`. The local API is at
`http://localhost:18080`. Administration stays private.

For phone access on a tailnet, follow [MagicDNS and Tailscale Serve](specs/operations.md#tailscale-serve).
The first passkey upgrade signs out existing mobile sessions. Keep the hostname
stable: passkeys are scoped to it. Open **Users** in the local console, select
the known user, and choose **Create registration QR code**.

To launch the iOS app:

```sh
python3.12 ios/generate_project.py
open ios/Nephos.xcodeproj
```

Select your signing team and device in Xcode, run the app, and scan the private
registration code within five minutes. Register a passkey in the system browser,
return to Nephos and use the passkey to sign in. If the passkey is already
available on another device, scan the **reusable server QR code** instead.
Enable automatic backup in the app's settings.

Stop the stack without deleting its data:

```sh
docker compose down
```
