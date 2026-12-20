#!/usr/bin/env python3
"""Back up Catalog, identity, optional Faces, and S3 originals; restore only into new volumes."""

import argparse
import hashlib
import json
import os
import re
import secrets
import subprocess
import tarfile
import tempfile
import time
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
VOLUMES = ("postgres", "objects")
DATABASES = ("library", "keycloak")
KEY = re.compile(r"objects/[0-9a-f]{32}")
HASH = re.compile(r"[0-9a-f]{64}")
LIVE_BLOBS_SQL = "SELECT object_key,sha256,size FROM catalog_blobs WHERE NOT deleting ORDER BY object_key"
LIBRARY_INTEGRITY_SQL = """
SELECT
  (SELECT count(*) FROM resource_sets),
  (SELECT count(*) FROM gallery_snapshots),
  (SELECT count(*) FROM resource_sets s
   CROSS JOIN LATERAL jsonb_array_elements(s.manifest->'resources') r
   LEFT JOIN assets a ON a.id=(r->>'assetId')::uuid
   WHERE a.id IS NULL OR a.library_id<>s.library_id OR a.uploaded_by<>s.subject
     OR a.resource_set_id IS DISTINCT FROM s.id
     OR a.sha256 IS DISTINCT FROM r->>'sha256' OR a.size<>(r->>'size')::bigint
     OR a.file_name IS DISTINCT FROM r->>'fileName' OR a.hidden<>(a.id<>s.primary_asset_id)),
  (SELECT count(*) FROM gallery_snapshots s JOIN principals p ON p.subject=s.subject
   WHERE p.enabled AND s.access_generation=p.access_generation+p.share_generation
     AND can_read_library(s.subject,s.library_id) AND s.total_count<>(
       SELECT count(*) FROM gallery_versions v WHERE v.library_id=s.library_id AND v.visible
         AND can_read_asset(s.subject,v.asset_id) AND v.from_revision<=s.revision
         AND (v.to_revision IS NULL OR v.to_revision>s.revision)));
"""
ONLINE_RESTORE_RECONCILE_SQL = """
WITH interrupted AS (
  UPDATE catalog_uploads SET state='failed',error='Interrupted by restore; retry upload.',
    multipart_id=NULL,verify_lease_id=NULL,verify_lease_until=NULL,updated_at=now()
  WHERE state IN ('creating','uploading','verifying') RETURNING id
)
DELETE FROM catalog_upload_parts WHERE upload_id IN (SELECT id FROM interrupted);
UPDATE catalog_blobs SET preview_lease_id=NULL,preview_lease_until=NULL;
UPDATE face_publications SET delivered_at=NULL,lease_id=NULL,lease_until=NULL,next_attempt_at=now();
"""


def run(*args, env=None):
    return subprocess.check_output(args, cwd=ROOT, env=env, text=True, stderr=subprocess.PIPE).strip()


def stream_to_private_file(command, destination):
    with destination.open("xb") as output:
        os.fchmod(output.fileno(), 0o600)
        subprocess.run(command, cwd=ROOT, stdout=output, stderr=subprocess.PIPE, check=True)
        output.flush()
        os.fsync(output.fileno())


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def write_private(path, data):
    with path.open("xb") as output:
        os.fchmod(output.fileno(), 0o600)
        output.write(data)
        output.flush()
        os.fsync(output.fileno())


def deployment(env_file=None, project=None, has_faces=None):
    source = Path(env_file or os.environ.get("NEPHOS_ENV_FILE", ROOT / ".env")).resolve()
    faces = (
        source.parent / ".env.faces" if env_file else Path(os.environ.get("NEPHOS_FACES_ENV_FILE", ROOT / ".env.faces"))
    )
    files = os.environ.get("COMPOSE_FILE", "compose.yaml").split(os.pathsep)
    command = ["docker", "compose", "--env-file", str(source)]
    if faces.is_file():
        command.extend(["--env-file", str(faces)])
    if project:
        command.extend(["--project-name", project])
    if has_faces and "compose.faces.yaml" not in files:
        files.append("compose.faces.yaml")
    for file in files:
        command.extend(["-f", file])
    config = json.loads(run(*command, "--profile", "tools", "config", "--format", "json"))
    if has_faces is None and "faces-postgres" not in config["services"]:
        actual = run(
            "docker",
            "ps",
            "--filter",
            f"label=com.docker.compose.project={config['name']}",
            "--format",
            '{{.Label "com.docker.compose.service"}}',
        ).splitlines()
        if "faces-postgres" in actual:
            if not faces.is_file():
                raise RuntimeError("Running Faces data requires its credential file in this backup.")
            command.extend(["-f", "compose.faces.yaml"])
            config = json.loads(run(*command, "--profile", "tools", "config", "--format", "json"))
    return command, config, source, faces


def credentials(config):
    values = config["services"]["library-api"]["environment"]
    return {
        "endpoint": values["ObjectStorage__Endpoint"],
        "bucket": values["ObjectStorage__Bucket"],
        "region": values.get("ObjectStorage__Region", "us-east-1"),
        "access": values["ObjectStorage__AccessKey"],
        "secret": values["ObjectStorage__SecretKey"],
    }


def rclone(image, network, settings, directory, *args):
    values = {
        "RCLONE_CONFIG_BACKUP_TYPE": "s3",
        "RCLONE_CONFIG_BACKUP_PROVIDER": "Other",
        "RCLONE_CONFIG_BACKUP_ENDPOINT": settings["endpoint"],
        "RCLONE_CONFIG_BACKUP_REGION": settings["region"],
        "RCLONE_CONFIG_BACKUP_ACCESS_KEY_ID": settings["access"],
        "RCLONE_CONFIG_BACKUP_SECRET_ACCESS_KEY": settings["secret"],
        "RCLONE_CONFIG_BACKUP_FORCE_PATH_STYLE": "true",
    }
    command = [
        "docker",
        "run",
        "--rm",
        "--network",
        network,
        "--user",
        f"{os.getuid()}:{os.getgid()}",
        "--read-only",
        "--tmpfs",
        "/tmp",
        "-v",
        f"{directory}:/transfer",
    ]
    for name in values:
        command.extend(["-e", name])
    return run(
        *command,
        image,
        *args,
        "--config",
        "/tmp/rclone.conf",
        "--stats",
        "0",
        "--log-level",
        "ERROR",
        env={**os.environ, **values},
    )


def parse_blob_records(text):
    result = []
    seen = set()
    for line in text.splitlines():
        key, sha, size = line.split("|")
        if not KEY.fullmatch(key) or not HASH.fullmatch(sha) or int(size) <= 0 or key in seen:
            raise ValueError("Invalid object identity in Catalog.")
        seen.add(key)
        result.append((key, sha, int(size)))
    return result


def verify_object_files(records, directory):
    for key, sha, size in records:
        path = directory / key
        if not path.is_file() or path.is_symlink() or path.stat().st_size != size or digest(path) != sha:
            raise RuntimeError(f"Original failed backup verification: {key}")


def export_objects(image, network, settings, records, destination):
    with tempfile.TemporaryDirectory(prefix=".object-export-", dir=destination.parent) as temporary:
        work = Path(temporary)
        write_private(work / "keys", "".join(key + "\n" for key, _, _ in records).encode())
        rclone(image, network, settings, work, "lsf", f"backup:{settings['bucket']}", "--max-depth", "1")
        rclone(
            image,
            network,
            settings,
            work,
            "copy",
            f"backup:{settings['bucket']}",
            "/transfer/data",
            "--files-from",
            "/transfer/keys",
            "--no-traverse",
            "--transfers",
            "2",
            "--checkers",
            "2",
        )
        verify_object_files(records, work / "data")
        with destination.open("xb") as output:
            os.fchmod(output.fileno(), 0o600)
            with tarfile.open(fileobj=output, mode="w") as archive:
                for key, _, _ in records:
                    archive.add(work / "data" / key, arcname=key, recursive=False)
            output.flush()
            os.fsync(output.fileno())


def archive_records(path, extract_to=None):
    result = []
    seen = set()
    with tarfile.open(path, "r") as archive:
        for entry in archive:
            if not entry.isfile() or not KEY.fullmatch(entry.name) or entry.name in seen:
                raise ValueError("Object archive contains an unsafe or duplicate entry.")
            seen.add(entry.name)
            source = archive.extractfile(entry)
            if source is None:
                raise ValueError("Object archive entry is unreadable.")
            with source:
                hasher = hashlib.sha256()
                count = 0
                destination = None
                try:
                    if extract_to is not None:
                        target = extract_to / entry.name
                        target.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
                        destination = target.open("xb")
                        os.fchmod(destination.fileno(), 0o600)
                    while block := source.read(1024 * 1024):
                        hasher.update(block)
                        count += len(block)
                        if destination is not None:
                            destination.write(block)
                finally:
                    if destination is not None:
                        destination.close()
                if count != entry.size:
                    raise ValueError("Truncated object archive entry.")
                result.append((entry.name, hasher.hexdigest(), count))
    return result


def verify_blobs_in_archive(records, path):
    archived = {key: (sha, size) for key, sha, size in archive_records(path)}
    if any(archived.get(key) != (sha, size) for key, sha, size in records):
        raise RuntimeError("Referenced originals are missing or invalid in the object archive.")


def _entry(path, filename):
    return {"file": filename, "sha256": digest(path / filename)}


def verify_manifest(path):
    manifest = json.loads((path / "manifest.json").read_text())
    if not isinstance(manifest, dict) or manifest.get("format") != 3:
        raise ValueError("Unsupported backup format. Restore legacy backups using their matching release.")
    if manifest.get("mode") not in ("cold", "online") or not isinstance(manifest.get("hasFaces"), bool):
        raise ValueError("Invalid backup mode or Faces state.")
    images = manifest.get("images")
    expected_images = {"postgres", "objects", "tools"} | ({"faces-postgres"} if manifest["hasFaces"] else set())
    if (
        not isinstance(images, dict)
        or set(images) != expected_images
        or any(not isinstance(value, str) or not value for value in images.values())
    ):
        raise ValueError("Incomplete image metadata.")
    files = manifest.get("files")
    required = {".env"}
    if manifest["hasFaces"]:
        required.add(".env.faces")
    if manifest["mode"] == "cold":
        required.update(name + ".tar" for name in VOLUMES)
        if manifest["hasFaces"]:
            required.add("faces-postgres.tar")
    else:
        required.update({"globals.sql", "library.dump", "keycloak.dump", "objects.tar"})
        if manifest["hasFaces"]:
            required.update({"faces-globals.sql", "faces.dump"})
    if not isinstance(files, dict) or set(files) != required:
        raise ValueError("Incomplete backup files.")
    for name, entry in files.items():
        if not isinstance(entry, dict) or entry.get("file") != name or Path(name).name != name:
            raise ValueError("Unsafe backup filename.")
        target = path / name
        if not target.is_file() or target.is_symlink() or digest(target) != entry.get("sha256"):
            raise ValueError(f"Backup checksum mismatch: {name}")
    return manifest


def create(path, online=False):
    os.umask(0o077)
    path.mkdir(mode=0o700, parents=True, exist_ok=False)
    command, config, env_file, faces_env = deployment()
    active = run(*command, "ps", "--services", "--filter", "status=running").splitlines()
    if "postgres" not in active or "objects" not in active:
        raise RuntimeError("Catalog database and object store must be running before backup.")
    has_faces = "faces-postgres" in active
    images = {name: config["services"][name]["image"] for name in VOLUMES}
    images["tools"] = config["services"]["backup-tools"]["image"]
    if has_faces:
        images["faces-postgres"] = config["services"]["faces-postgres"]["image"]
    manifest = {
        "format": 3,
        "mode": "online" if online else "cold",
        "sourceProject": config["name"],
        "hasFaces": has_faces,
        "images": images,
        "files": {},
    }
    stopped = [name for name in active if not online or name == "cleanup"]
    try:
        if stopped:
            run(*command, "stop", *stopped)
        if online:
            for service, prefix, databases in ([("faces-postgres", "faces-", ("faces",))] if has_faces else []) + [
                ("postgres", "", DATABASES)
            ]:
                globals_name = prefix + "globals.sql"
                stream_to_private_file(
                    [*command, "exec", "-T", service, "pg_dumpall", "-U", "postgres", "--globals-only"],
                    path / globals_name,
                )
                manifest["files"][globals_name] = _entry(path, globals_name)
                for database in databases:
                    name = database + ".dump"
                    stream_to_private_file(
                        [
                            *command,
                            "exec",
                            "-T",
                            service,
                            "pg_dump",
                            "-U",
                            "postgres",
                            "--format=custom",
                            "--create",
                            "-d",
                            database,
                        ],
                        path / name,
                    )
                    manifest["files"][name] = _entry(path, name)
            records = parse_blob_records(
                run(
                    *command,
                    "exec",
                    "-T",
                    "postgres",
                    "psql",
                    "-U",
                    "postgres",
                    "-d",
                    "library",
                    "-Atc",
                    LIVE_BLOBS_SQL,
                )
            )
            export_objects(
                images["tools"],
                config["networks"]["object-private"]["name"],
                credentials(config),
                records,
                path / "objects.tar",
            )
            manifest["files"]["objects.tar"] = _entry(path, "objects.tar")
        else:
            for name in (*VOLUMES, *(("faces-postgres",) if has_faces else ())):
                stream_to_private_file(
                    [
                        "docker",
                        "run",
                        "--rm",
                        "--network",
                        "none",
                        "-v",
                        config["volumes"][name]["name"] + ":/source:ro",
                        "alpine:3.23",
                        "tar",
                        "-cf",
                        "-",
                        "-C",
                        "/source",
                        ".",
                    ],
                    path / (name + ".tar"),
                )
                manifest["files"][name + ".tar"] = _entry(path, name + ".tar")
        for source, name in [(env_file, ".env"), *([(faces_env, ".env.faces")] if has_faces else [])]:
            write_private(path / name, source.read_bytes())
            manifest["files"][name] = _entry(path, name)
        write_private(path / "manifest.json", json.dumps(manifest, indent=2).encode())
    finally:
        if stopped:
            run(*command, "start", *stopped)
    print("Backup created at", path, "(plaintext credentials/media; use encrypted private storage).")


def wait_ready(command, timeout=90):
    deadline = time.monotonic() + timeout
    while True:
        try:
            run(*command)
            return
        except subprocess.CalledProcessError as error:
            if time.monotonic() >= deadline:
                raise RuntimeError("Restore helper did not become ready.") from error
            time.sleep(1)


def sql(container, database, statement):
    return run(
        "docker",
        "exec",
        container,
        "psql",
        "-U",
        "postgres",
        "-d",
        database,
        "-v",
        "ON_ERROR_STOP=1",
        "-Atc",
        statement,
    )


def restore_postgres(container, path, databases, globals_name):
    text = (path / globals_name).read_text()
    filtered = "\n".join(
        line for line in text.splitlines() if not re.fullmatch(r'CREATE ROLE "?postgres"?;', line.strip())
    )
    subprocess.run(
        ["docker", "exec", "-i", container, "psql", "-U", "postgres", "-d", "postgres", "-v", "ON_ERROR_STOP=1"],
        input=filtered.encode(),
        capture_output=True,
        check=True,
    )
    for database in databases:
        with (path / (database + ".dump")).open("rb") as source:
            subprocess.run(
                [
                    "docker",
                    "exec",
                    "-i",
                    container,
                    "pg_restore",
                    "-U",
                    "postgres",
                    "--create",
                    "--exit-on-error",
                    "-d",
                    "postgres",
                ],
                stdin=source,
                capture_output=True,
                check=True,
            )


def create_volumes(project, names, created):
    if not re.fullmatch(r"[a-z0-9][a-z0-9_-]{2,48}", project):
        raise ValueError("Invalid restore project name.")
    targets = {name: project + "_" + name for name in names}
    existing = set(run("docker", "volume", "ls", "--format", "{{.Name}}").splitlines())
    if existing.intersection(targets.values()):
        raise RuntimeError("Refusing to overwrite an existing restore volume.")
    for name, target in targets.items():
        run(
            "docker",
            "volume",
            "create",
            "--label",
            "com.docker.compose.project=" + project,
            "--label",
            "com.docker.compose.volume=" + name,
            target,
        )
        created.append(target)
    return targets


def restore_volumes(path, project, created=None, expected_sets=0, expected_snapshots=0, expected_pending=0):
    manifest = verify_manifest(path)
    created = [] if created is None else created
    names = [*VOLUMES, *(("faces-postgres",) if manifest["hasFaces"] else ())]
    targets = create_volumes(project, names, created)
    _, config, _, _ = deployment(path / ".env", project, manifest["hasFaces"])
    settings = credentials(config) | {"endpoint": "http://objects:8333"}
    helpers = []
    network = project + "-restore-" + uuid.uuid4().hex[:8]
    network_created = False
    try:
        if manifest["mode"] == "cold":
            for name in names:
                run(
                    "docker",
                    "run",
                    "--rm",
                    "--network",
                    "none",
                    "--read-only",
                    "-v",
                    targets[name] + ":/target",
                    "-v",
                    str(path) + ":/backup:ro",
                    "alpine:3.23",
                    "tar",
                    "-xf",
                    "/backup/" + name + ".tar",
                    "-C",
                    "/target",
                )
        databases = {}
        for service in ("postgres", *(("faces-postgres",) if manifest["hasFaces"] else ())):
            container = project + "-" + service + "-" + uuid.uuid4().hex[:8]
            run(
                "docker",
                "run",
                "-d",
                "--name",
                container,
                "--network",
                "none",
                "-e",
                "POSTGRES_PASSWORD=" + secrets.token_hex(24),
                "-v",
                targets[service] + ":/var/lib/postgresql",
                manifest["images"][service],
            )
            helpers.append(container)
            wait_ready(["docker", "exec", container, "pg_isready", "-h", "127.0.0.1", "-U", "postgres"])
            databases[service] = container
            if manifest["mode"] == "online":
                restore_postgres(
                    container,
                    path,
                    DATABASES if service == "postgres" else ("faces",),
                    "globals.sql" if service == "postgres" else "faces-globals.sql",
                )
        catalog = databases["postgres"]
        if manifest["mode"] == "online":
            sql(catalog, "library", ONLINE_RESTORE_RECONCILE_SQL)
        integrity = tuple(map(int, sql(catalog, "library", LIBRARY_INTEGRITY_SQL).split("|")))
        if integrity[0] < expected_sets or integrity[1] < expected_snapshots or any(integrity[2:]):
            raise RuntimeError("Restored resource sets or gallery snapshots failed integrity checks.")
        records = parse_blob_records(sql(catalog, "library", LIVE_BLOBS_SQL))
        if "faces-postgres" in databases:
            sql(databases["faces-postgres"], "faces", "SELECT count(*) FROM corrections")

        run("docker", "network", "create", "--internal", network)
        network_created = True
        objects = project + "-objects-" + uuid.uuid4().hex[:8]
        values = {
            "AWS_ACCESS_KEY_ID": settings["access"],
            "AWS_SECRET_ACCESS_KEY": settings["secret"],
            "S3_BUCKET": settings["bucket"],
        }
        run(
            "docker",
            "run",
            "-d",
            "--name",
            objects,
            "--network",
            network,
            "--network-alias",
            "objects",
            "-e",
            "AWS_ACCESS_KEY_ID",
            "-e",
            "AWS_SECRET_ACCESS_KEY",
            "-e",
            "S3_BUCKET",
            "-v",
            targets["objects"] + ":/data",
            manifest["images"]["objects"],
            "mini",
            "-dir=/data",
            "-admin.ui=false",
            "-webdav=false",
            "-s3.port.iceberg=0",
            "-s3.port.lance=0",
            env={**os.environ, **values},
        )
        helpers.append(objects)
        wait_ready(["docker", "exec", objects, "wget", "-q", "-O", "/dev/null", "http://127.0.0.1:9333/cluster/status"])
        with tempfile.TemporaryDirectory(prefix="nephos-restore-objects-") as temporary:
            work = Path(temporary)
            pending = sql(
                catalog,
                "library",
                """
                SELECT object_key,sha256,size,multipart_id FROM catalog_uploads
                WHERE state IN ('uploading','verifying') AND multipart_id IS NOT NULL
                """,
            ).splitlines()
            if len(pending) < expected_pending:
                raise RuntimeError("Pending upload sessions did not survive the cold backup.")
            if pending:
                listed = json.loads(
                    rclone(
                        manifest["images"]["tools"],
                        network,
                        settings,
                        work,
                        "backend",
                        "list-multipart-uploads",
                        f"backup:{settings['bucket']}",
                    )
                )
                active = {(item["Key"], item["UploadId"]) for item in listed.get(settings["bucket"], [])}
                for row in pending:
                    key, sha, size, upload_id = row.split("|")
                    if (key, upload_id) not in active:
                        records.extend(parse_blob_records(f"{key}|{sha}|{size}"))
            if manifest["mode"] == "online":
                verify_blobs_in_archive(records, path / "objects.tar")
                archive_records(path / "objects.tar", work / "input")
                if records:
                    rclone(
                        manifest["images"]["tools"],
                        network,
                        settings,
                        work,
                        "copy",
                        "/transfer/input",
                        f"backup:{settings['bucket']}",
                        "--transfers",
                        "2",
                    )
            export_objects(manifest["images"]["tools"], network, settings, records, work / "verified.tar")
            verify_blobs_in_archive(records, work / "verified.tar")
        print(
            f"Restored and verified {len(records)} originals, "
            f"{integrity[0]} resource sets and {integrity[1]} snapshots."
        )
    finally:
        for container in reversed(helpers):
            run("docker", "stop", container)
            run("docker", "rm", container)
        if network_created:
            run("docker", "network", "rm", network)
    return manifest, targets


def verify_restore(path, expected_sets=0, expected_snapshots=0, expected_pending=0):
    created = []
    try:
        restore_volumes(
            path, "nephos-check-" + uuid.uuid4().hex[:12], created, expected_sets, expected_snapshots, expected_pending
        )
    finally:
        for volume in created:
            run("docker", "volume", "rm", volume)


def parse_args(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=("create", "verify", "restore"))
    parser.add_argument("path", type=Path)
    parser.add_argument("project_positional", nargs="?")
    parser.add_argument(
        "--online", action="store_true", help="Keep normal writers running; pause cleanup during export."
    )
    parser.add_argument("--project", help="New Compose project for non-overwriting restore.")
    args = parser.parse_args(argv)
    if args.online and args.operation != "create":
        parser.error("--online is only valid with create")
    if args.operation == "restore":
        if args.project and args.project_positional and args.project != args.project_positional:
            parser.error("Conflicting restore project names.")
        args.project = args.project or args.project_positional
        if not args.project:
            parser.error("A new restore project name is required.")
    elif args.project or args.project_positional:
        parser.error("Project names apply only to restore.")
    return parser, args


def main(argv=None):
    parser, args = parse_args(argv)
    path = args.path.resolve()
    if args.operation == "create":
        if path.is_relative_to(ROOT) and not path.is_relative_to(ROOT / "artifacts"):
            parser.error("Keep backups outside the repository or in ignored artifacts/.")
        create(path, online=args.online)
    elif args.operation == "verify":
        verify_restore(path)
    else:
        restore_volumes(path, args.project)
        print(
            "Restored into new volumes. Before starting matching code and overlays, rotate QR/session recovery state."
        )
        print("Use project", args.project, "and the private credential files from", path)


if __name__ == "__main__":
    main()
