#!/usr/bin/env python3
"""Run every .NET test against fresh Catalog/Faces databases and a real S3 provider.

From the repository root: python3.12 tests/run_backend_integration.py
Requires Docker and the .NET 10 SDK. No development credentials are read.
The deliberately paused real-inference qualification remains opted out.
"""

import argparse
import http.client
import os
import secrets
import shutil
import subprocess
import time
import urllib.error
import urllib.request
from pathlib import Path

DOMAINS = ("library", "faces")
S3_IMAGE = "chrislusf/seaweedfs:4.58@sha256:f26673b1a6c7545d8b68f70513ebe07b71d2c5d1173357039e5b679bcb5ea168"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.parse_args()
    if not Path("Nephos.slnx").is_file():
        parser.error("Run this command from the repository root.")

    run("dotnet", "restore", "--locked-mode", "--nologo")
    run("dotnet", "format", "Nephos.slnx", "--no-restore", "--verify-no-changes", "--verbosity", "quiet")
    run("dotnet", "build", "--no-restore", "--nologo", "-v:minimal")

    name = "nephos-backend-audit-" + secrets.token_hex(6)
    password = secrets.token_hex(24)
    work = Path("artifacts", name)
    work.mkdir(parents=True, exist_ok=False)
    started = False
    objects_started = False
    try:
        run(
            "docker",
            "run",
            "--detach",
            "--name",
            name,
            "--publish",
            "127.0.0.1::5432",
            "--env",
            "POSTGRES_PASSWORD=" + password,
            "postgres:18-alpine@sha256:898c60cb390d1085bc97bdd6a1ae968757421df394b071848b52b1c09c89d6a5",
            stdout=subprocess.DEVNULL,
        )
        started = True
        for _attempt in range(60):
            ready = subprocess.run(
                ["docker", "exec", name, "pg_isready", "-h", "127.0.0.1", "-U", "postgres"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )
            if ready.returncode == 0:
                break
            time.sleep(1)
        else:
            raise RuntimeError("Audit PostgreSQL did not become ready.")

        sql = "".join(
            f"CREATE ROLE {domain}_app LOGIN PASSWORD '{password}'; CREATE DATABASE {domain}_audit;"
            for domain in DOMAINS
        )
        run(
            "docker",
            "exec",
            "-i",
            name,
            "psql",
            "-h",
            "127.0.0.1",
            "-v",
            "ON_ERROR_STOP=1",
            "-U",
            "postgres",
            input=sql,
            text=True,
            stdout=subprocess.DEVNULL,
        )
        port = subprocess.check_output(["docker", "port", name, "5432/tcp"], text=True).strip().rsplit(":", 1)[1]
        env = {**os.environ, "TMPDIR": str(work.resolve()), "OTEL_SDK_DISABLED": "true"}
        connections = {}
        for domain in DOMAINS:
            connection = f"Host=127.0.0.1;Port={port};Database={domain}_audit;Username=postgres;Password={password}"
            connections[domain] = connection
            migration_env = {**env, "MIGRATION_CONNECTION": connection}
            for _application in range(2):
                run(
                    "dotnet", "run", "--no-build", "--project", "src/Nephos.Migrations", "--", domain, env=migration_env
                )

        env["LIBRARY_TEST_CONNECTION"] = connections["library"]
        objects = name + "-objects"
        run(
            "docker",
            "run",
            "--detach",
            "--name",
            objects,
            "--publish",
            "127.0.0.1::8333",
            "--memory",
            "512m",
            "--env",
            "AWS_ACCESS_KEY_ID=test-only-s3-key",
            "--env",
            "AWS_SECRET_ACCESS_KEY=test-only-s3-secret-not-for-production",
            "--env",
            "S3_BUCKET=nephos-tests",
            S3_IMAGE,
            "mini",
            "-dir=/data",
            "-admin.ui=false",
            "-webdav=false",
            "-s3.port.iceberg=0",
            "-s3.port.lance=0",
            stdout=subprocess.DEVNULL,
        )
        objects_started = True
        endpoint = "http://" + subprocess.check_output(["docker", "port", objects, "8333/tcp"], text=True).strip()
        for _attempt in range(90):
            try:
                with urllib.request.urlopen(endpoint, timeout=2):
                    raise RuntimeError("The S3 fixture must require authentication.")
            except urllib.error.HTTPError as error:
                if error.code == 403:
                    break
            except (OSError, http.client.HTTPException):
                pass
            time.sleep(1)
        else:
            raise RuntimeError("Audit object store did not become ready.")
        env["S3_TEST_ENDPOINT"] = endpoint
        env["FACES_TEST_CONNECTION"] = connections["faces"].replace("Username=postgres", "Username=faces_app")
        env["FACES_PROJECT_ROOT"] = str(Path.cwd())
        env.pop("FACES_REAL_INFERENCE", None)
        run("dotnet", "test", "--no-build", "--nologo", "-v:minimal", env=env)
    finally:
        try:
            try:
                if objects_started:
                    run("docker", "rm", "--force", "--volumes", name + "-objects", stdout=subprocess.DEVNULL)
            finally:
                if started:
                    run("docker", "rm", "--force", "--volumes", name, stdout=subprocess.DEVNULL)
        finally:
            shutil.rmtree(work)


if __name__ == "__main__":
    main()
