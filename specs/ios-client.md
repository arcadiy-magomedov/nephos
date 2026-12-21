# Nephos for iOS

The app supports **QR sign-in, a local Photos gallery, and optional automatic backup**:

- The approved light/dark mobile QR flow: Sign in, Scan, Connecting, and QR error.
- Camera scanning or Apple's Photos picker, without requesting full Photos access.
- A date-grouped, lazily paged Photos gallery with All, Photos, and Videos filters.
- Photo viewing with zoom/panning and previous/next navigation.
- Video playback, seeking, mute, and full-screen controls.
- Original-quality file sharing through the native iOS share sheet.
- Explicit local-only deletion with both Nephos and system Photos confirmation.
- Remote revocation and explicit device-only sign-out.
- System-browser passkey enrollment and automatic restoration of saved sessions.
- Durable growing upload batches with pause/resume, retries, grouped history and error details.
- All-networks, Wi-Fi-only and Disabled automatic-upload policies (Disabled by default).
- Shared Gallery/Uploads thumbnails with real byte-weighted radial progress.
- Live Photo playback and preservation of original compound resources during backup.

Uploads use the verified QR-enrolled server connection; no upload server is
hardcoded in the application or Info.plist. Shared media, Search,
and People remain unavailable. Download original is
not shown for items already in Photos, avoiding duplicate imports. The gallery
contains the permitted Photos-library assets, including iCloud-managed items;
opening/sharing those may require an iCloud download. It never substitutes
Nephos upload/backup badges for local state: the backed-up badge requires the
complete server resource-set commit.

Photos access is requested only from the gallery's explicit permission action.
Limited, denied, restricted, and changed permissions are respected; limited
access can be managed inside the app. **Delete from Photos** can propagate to
iCloud and other devices and does not guarantee immediate space reclamation.
There are no server-delete or Delete everywhere actions in this increment.
Editable designs are unchanged. iOS 17 or later is
required; the app has no third-party dependencies.

## Upload architecture

`Core/Transfers` and `Platform/Transfers/BackgroundFileUploader.swift` implement
a file-type-independent, file-backed background URLSession transport. Callers
supply a local immutable file, an HTTPS POST/PUT/PATCH request, a stable task UUID,
scope, exact byte count and opaque recovery context. The transport preserves the
request's MIME type, authentication and network policy; missing MIME types default
to `application/octet-stream`. It does not inspect extensions, decode files,
require Photos access or apply the media API's negotiated chunk / 8 GiB resource limits.
Empty files are valid at this transport layer.

```swift
let descriptor = FileUploadDescriptor(
    id: jobID, scope: "books", byteCount: fileSize, context: recoveryContext)
var request = URLRequest(url: enrolledServerUploadURL)
request.httpMethod = "PUT"
request.setValue("application/epub+zip", forHTTPHeaderField: "Content-Type")
request.setValue("Bearer \(accessToken)", forHTTPHeaderField: "Authorization")
try await uploader.enqueue(descriptor, request: request, file: bookFileURL)
```

Create one `BackgroundFileUploader` per stable session identifier, keep it alive,
and recreate it on every app launch. Its `FileUploadEventStore` durably records
HTTP outcomes before the finished-events callback; acknowledge results only
after the caller has persisted its own state. Opaque context must not contain
credentials. Keep source files unchanged and readable while transfers are active.
Authentication renewal and server-side finalization belong to the caller, not
the generic transport. Background URLSession follows redirects itself, so upload
endpoints must not redirect; a final cross-origin response is reported as an error.

`MediaUploadTransport`, `UploadCoordinator` and the Photos source are adapters
above that transport. They use `/v1/uploads` with immutable parts and a
server-negotiated, session-persisted part size (default 5 MiB),
hash originals, preserve all compound resource bytes/roles and commit the complete
manifest. The current media API retains its own media-specific validation.
A Live Photo counts once, and succeeds only after every required resource and
the manifest are committed. Sharing a Live Photo exports its original still and
paired video as separate files; it does not promise that every share destination
will reconstruct a native Live Photo.

The persistent batch includes the entire discovered eligible inventory, not just
dispatched URLSession tasks. New Photos assets join the current batch; failed
items keep it open. Counters reset only after a reconciliation finds the batch
fully successful. Per-item progress uses resource bytes, while the Library bar
uses successfully committed items divided by the growing batch total.

Background URLSession continues queued transfers while iOS suspends the app.
Photos discovery and staging run during foreground use and opportunistic
BGAppRefresh/BGProcessing opportunities, not a guaranteed polling interval.
Force-quitting cancels URLSession background transfers and prevents automatic
relaunch until the user opens the app again. This implementation deliberately
does not use the PhotoKit upload extension: Apple's documented
`BackgroundUploadURLBase` configuration has no documented runtime override for
arbitrary QR-selected self-hosted servers in the installed SDK.

## Run and check

```sh
python3 ios/generate_project.py
open ios/Nephos.xcodeproj
swift test --package-path ios
xcrun swift-format lint --strict --recursive ios/Nephos ios/Tests ios/Qualification
xcodebuild -quiet -project ios/Nephos.xcodeproj -scheme Nephos \
  -configuration Debug -sdk iphonesimulator \
  -destination 'generic/platform=iOS Simulator' CODE_SIGNING_ALLOWED=NO build
```

Select your signing team for a physical device. Codes must reference a canonical
HTTPS server with a trusted certificate. Neither Debug nor Release bypasses TLS.
The only required device permissions are camera access and local network access
when the chosen server is on the LAN.

Run native Keychain, QR-error, camera-fallback, and adaptive-layout checks in an
isolated test application:

```sh
python3 ios/qr_qualification.py --simulator SIMULATOR_UUID
```

Include the local gallery's native permission, photo/video, share, deletion,
and adaptive-layout checks on a **disposable simulator**:

```sh
python3 ios/qr_qualification.py --simulator SIMULATOR_UUID --local-gallery
```

These checks add generated Photos fixtures and delete only a recorded fixture
identifier, never an arbitrary item from the device's library.

Verify the generic file transport on a **disposable simulator**:

```sh
python3 ios/file_upload_qualification.py --simulator SIMULATOR_UUID
```

This uses synthetic PDF/EPUB/custom-file payloads, a private loopback HTTPS
receiver and certificate trusted only in that simulator. It stops only the
fixture app's process, verifies transfers still finish with exact bytes and MIME
types, then resumes it and checks persisted completion results. No Photos access,
personal files or live Nephos deployment are involved.

[Real-service qualification](native-qr-ci.md) supplies a real registration QR
and drives a virtual browser authenticator. Use a disposable simulator only.
The production app uses the system browser and the user's own passkey.

## Persistent session contract

On cold launch the app restores the account from the device Keychain and shows
the local gallery without waiting for the network. Until the Keychain read
finishes, it shows only the app background, not a session-refresh screen.
On foreground return it keeps the current gallery/viewer in place and validates
the saved server identity and authenticated Library API silently, reusing the
same renewal coordinator. Temporary failures keep local Photos usable and
display a retryable connection notice. Definitive revocation returns to sign-in.
This does not grant offline access to protected APIs: every server request still
requires authentication and server-side authorization.
Mutable upload limits are not part of server identity.

Access tokens last five minutes in the repository's Keycloak realm. The next
request renews a token with fewer than sixty seconds remaining; there is no
background timer or requirement to keep iOS running. Concurrent renewals share
one operation. Replacement credentials are persisted before they become active.

The checked-in Keycloak realm config sets offline-session inactivity to **180
days** (`15552000` seconds) and disables the absolute offline-session maximum.
Successful renewal extends the inactivity window. If the device cannot renew
for 180 days, the user must sign in again. The app renews when access is needed;
iOS background execution is opportunistic, not a guaranteed keepalive.

The [passkey cutover](qr-enrollment.md) discards old account sessions and
pending enrollment credentials while preserving the installation identifier.
Sign in again using the registration QR the first time, then the server-only QR
when the passkey is available. Biometric approval happens in the system browser.
The app uses an independent, device-local DPoP key for protected refresh and
revocation. A synced passkey does not sync the device session. Sign-out on this
device alone is not confirmation of remote revocation.
