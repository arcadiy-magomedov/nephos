"""Backup integrity, private exports, non-overwriting restore, and cleanup recovery."""

import hashlib
import io
import json
import os
import stat
import tarfile
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import backup

OBJECT_KEY = "objects/" + "a" * 32
PAYLOAD = b"fixture-original"


def archive_bytes(entries):
    output = io.BytesIO()
    with tarfile.open(fileobj=output, mode="w") as archive:
        for name, data in entries:
            entry = tarfile.TarInfo(name)
            entry.size = len(data)
            archive.addfile(entry, io.BytesIO(data))
    return output.getvalue()


def fixture(path, faces=False):
    files = {
        ".env": b"S3_SECRET_KEY=test-only-backup-secret\n",
        "globals.sql": b"CREATE ROLE postgres;\nCREATE ROLE library_owner;\n",
        "library.dump": b"fixture-library",
        "keycloak.dump": b"fixture-identity",
        "objects.tar": archive_bytes([(OBJECT_KEY, PAYLOAD)]),
    }
    images = {"postgres": "postgres:test", "objects": "seaweedfs:test", "tools": "rclone:test"}
    if faces:
        files.update(
            {".env.faces": b"test-only-face-credentials", "faces-globals.sql": b"roles", "faces.dump": b"faces"}
        )
        images["faces-postgres"] = "postgres:test"
    for name, data in files.items():
        backup.write_private(path / name, data)
    manifest = {
        "format": 3,
        "mode": "online",
        "hasFaces": faces,
        "images": images,
        "files": {name: {"file": name, "sha256": backup.digest(path / name)} for name in files},
    }
    backup.write_private(path / "manifest.json", json.dumps(manifest).encode())
    return manifest


class ManifestTests(unittest.TestCase):
    def test_optional_faces_are_verified_with_their_credentials_and_database(self):
        for faces in (False, True):
            with self.subTest(faces=faces), tempfile.TemporaryDirectory() as directory:
                path = Path(directory)
                expected = fixture(path, faces)
                self.assertEqual(expected, backup.verify_manifest(path))

    def test_corruption_missing_files_and_symlinks_are_not_accepted(self):
        for name in ("library.dump", "objects.tar", ".env", ".env.faces", "faces.dump"):
            with self.subTest(name=name), tempfile.TemporaryDirectory() as directory:
                path = Path(directory)
                fixture(path, True)
                (path / name).write_bytes(b"corrupt")
                with self.assertRaisesRegex(ValueError, "checksum mismatch"):
                    backup.verify_manifest(path)
                (path / name).unlink()
                with self.assertRaises(ValueError):
                    backup.verify_manifest(path)
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            fixture(path)
            original = (path / ".env").read_bytes()
            (path / ".env").unlink()
            (path / "other").write_bytes(original)
            (path / ".env").symlink_to(path / "other")
            with self.assertRaises(ValueError):
                backup.verify_manifest(path)

    def test_unsafe_paths_and_legacy_formats_are_explicit_errors(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            manifest = fixture(path)
            manifest["files"]["library.dump"]["file"] = "../library.dump"
            (path / "manifest.json").write_text(json.dumps(manifest))
            with self.assertRaisesRegex(ValueError, "Unsafe"):
                backup.verify_manifest(path)
            manifest["format"] = 2
            (path / "manifest.json").write_text(json.dumps(manifest))
            with self.assertRaisesRegex(ValueError, "legacy"):
                backup.verify_manifest(path)


class OriginalIntegrityTests(unittest.TestCase):
    def test_archived_originals_are_bound_to_catalog_key_hash_and_size(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "objects.tar"
            path.write_bytes(archive_bytes([(OBJECT_KEY, PAYLOAD)]))
            records = [(OBJECT_KEY, hashlib.sha256(PAYLOAD).hexdigest(), len(PAYLOAD))]
            backup.verify_blobs_in_archive(records, path)
            with self.assertRaises(RuntimeError):
                backup.verify_blobs_in_archive([(OBJECT_KEY, "0" * 64, len(PAYLOAD))], path)
            with self.assertRaises(RuntimeError):
                backup.verify_blobs_in_archive([(OBJECT_KEY, records[0][1], 999)], path)
            with self.assertRaises(RuntimeError):
                backup.verify_blobs_in_archive([("objects/" + "b" * 32, records[0][1], len(PAYLOAD))], path)

    def test_unsafe_duplicate_and_nonregular_archive_entries_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "objects.tar"
            for name in ("../escape", "/objects/" + "a" * 32, "previews/one.jpg", "objects/../escape"):
                path.write_bytes(archive_bytes([(name, PAYLOAD)]))
                with self.subTest(name=name), self.assertRaises(ValueError):
                    backup.archive_records(path)
            path.write_bytes(archive_bytes([(OBJECT_KEY, PAYLOAD), (OBJECT_KEY, PAYLOAD)]))
            with self.assertRaises(ValueError):
                backup.archive_records(path)
            with tarfile.open(path, "w") as archive:
                entry = tarfile.TarInfo(OBJECT_KEY)
                entry.type = tarfile.SYMTYPE
                entry.linkname = "/etc/passwd"
                archive.addfile(entry)
            with self.assertRaises(ValueError):
                backup.archive_records(path)

    def test_export_uses_selected_keys_and_verifies_provider_bytes(self):
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory) / "objects.tar"
            records = [(OBJECT_KEY, hashlib.sha256(PAYLOAD).hexdigest(), len(PAYLOAD))]

            def download(_image, _network, _settings, work, *args):
                if args[0] == "copy":
                    self.assertIn("--files-from", args)
                    self.assertEqual(OBJECT_KEY + "\n", (work / "keys").read_text())
                    file = work / "data" / OBJECT_KEY
                    file.parent.mkdir(parents=True)
                    file.write_bytes(PAYLOAD)

            with patch.object(backup, "rclone", side_effect=download):
                backup.export_objects("rclone:test", "fixture-net", {"bucket": "fixture"}, records, target)
            backup.verify_blobs_in_archive(records, target)
            self.assertEqual(0o600, stat.S_IMODE(target.stat().st_mode))
            with self.assertRaises(FileExistsError), patch.object(backup, "rclone", side_effect=download):
                backup.export_objects("rclone:test", "fixture-net", {"bucket": "fixture"}, records, target)

    def test_invalid_catalog_keys_are_rejected_before_object_access(self):
        for row in ("../escape|" + "a" * 64 + "|4", OBJECT_KEY + "|invalid|4", OBJECT_KEY + "|" + "a" * 64 + "|0"):
            with self.subTest(row=row), self.assertRaises(ValueError):
                backup.parse_blob_records(row)


class BackupFlowTests(unittest.TestCase):
    def test_online_snapshot_pauses_only_cleanup_and_restarts_it_even_if_export_fails(self):
        for fails in (False, True):
            with self.subTest(fails=fails), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                env = root / ".env"
                env.write_text("test-only-private-credentials")
                command = ["docker", "compose", "--env-file", str(env)]
                config = {
                    "name": "fixture",
                    "services": {
                        "postgres": {"image": "postgres:test"},
                        "objects": {"image": "seaweedfs:test"},
                        "backup-tools": {"image": "rclone:test"},
                        "library-api": {
                            "environment": {
                                "ObjectStorage__Endpoint": "http://objects:8333",
                                "ObjectStorage__Bucket": "fixture",
                                "ObjectStorage__AccessKey": "test-only-key",
                                "ObjectStorage__SecretKey": "test-only-secret",
                            }
                        },
                    },
                    "networks": {"object-private": {"name": "fixture-net"}},
                }
                calls = []

                def run(*args, calls=calls):
                    calls.append(args)
                    if "ps" in args:
                        return "postgres\nobjects\nlibrary-api\nlibrary-worker\ncleanup"
                    if "psql" in args:
                        return f"{OBJECT_KEY}|{hashlib.sha256(PAYLOAD).hexdigest()}|{len(PAYLOAD)}"
                    return ""

                def export(_image, _network, _settings, _records, destination, *, fails=fails):
                    if fails:
                        raise RuntimeError("Provider unavailable")
                    backup.write_private(destination, archive_bytes([(OBJECT_KEY, PAYLOAD)]))

                destination = root / "backup"
                with (
                    patch.object(backup, "deployment", return_value=(command, config, env, root / "absent")),
                    patch.object(backup, "run", side_effect=run),
                    patch.object(
                        backup,
                        "stream_to_private_file",
                        side_effect=lambda _cmd, path: backup.write_private(path, b"dump"),
                    ),
                    patch.object(backup, "export_objects", side_effect=export),
                ):
                    if fails:
                        with self.assertRaisesRegex(RuntimeError, "Provider unavailable"):
                            backup.create(destination, online=True)
                    else:
                        backup.create(destination, online=True)
                self.assertEqual(
                    [(*command, "stop", "cleanup"), (*command, "start", "cleanup")],
                    [call for call in calls if "stop" in call or "start" in call],
                )
                self.assertEqual(not fails, (destination / "manifest.json").exists())
                if not fails:
                    self.assertEqual("online", backup.verify_manifest(destination)["mode"])

    def test_streamed_files_are_private_and_never_overwritten(self):
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory) / "dump"

            def write(_command, **kwargs):
                self.assertTrue(kwargs["check"])
                self.assertEqual(0o600, stat.S_IMODE(os.fstat(kwargs["stdout"].fileno()).st_mode))
                kwargs["stdout"].write(b"fixture")

            with patch.object(backup.subprocess, "run", side_effect=write):
                backup.stream_to_private_file(["fixture"], target)
            with patch.object(backup.subprocess, "run") as process, self.assertRaises(FileExistsError):
                backup.stream_to_private_file(["fixture"], target)
            process.assert_not_called()

    def test_credentials_are_passed_as_environment_not_command_arguments(self):
        settings = {
            "endpoint": "http://objects:8333",
            "region": "fixture",
            "bucket": "fixture",
            "access": "test-only-access",
            "secret": "test-only-secret",
        }
        with patch.object(backup, "run") as run:
            backup.rclone("rclone:test", "private", settings, Path("/fixture"), "lsf", "backup:fixture")
        self.assertNotIn(settings["secret"], run.call_args.args)
        self.assertEqual(settings["secret"], run.call_args.kwargs["env"]["RCLONE_CONFIG_BACKUP_SECRET_ACCESS_KEY"])

    def test_restore_refuses_existing_volumes_before_creating_anything(self):
        created = []
        with patch.object(backup, "run", return_value="fixture_postgres") as run, self.assertRaises(RuntimeError):
            backup.create_volumes("fixture", ["postgres", "objects"], created)
        self.assertEqual([], created)
        self.assertEqual(1, run.call_count)

    def test_restore_filters_only_bootstrap_postgres_creation(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            (path / "globals.sql").write_text(
                "CREATE ROLE postgres;\nALTER ROLE postgres WITH SUPERUSER;\nCREATE ROLE library_app;\n"
            )
            (path / "library.dump").write_bytes(b"dump")
            with patch.object(backup.subprocess, "run") as run:
                backup.restore_postgres("fixture", path, ("library",), "globals.sql")
            sql = run.call_args_list[0].kwargs["input"].decode()
            self.assertNotIn("CREATE ROLE postgres;", sql)
            self.assertIn("ALTER ROLE postgres", sql)
            self.assertIn("CREATE ROLE library_app;", sql)


if __name__ == "__main__":
    unittest.main()
