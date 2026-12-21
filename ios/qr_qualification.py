#!/usr/bin/env python3
"""Isolated native onboarding and Keychain checks, optionally with a trusted localhost passkey fixture."""

import argparse
import json
import plistlib
import re
import shutil
import subprocess
import tempfile
from pathlib import Path

from onboarding_qualification import BUNDLE, IOS, project

IMAGE_TEST = "OnboardingUITests/QREnrollmentUITests/testRealImageEnrollmentAndPKCE"
PASSKEY_TEST = "OnboardingUITests/QREnrollmentUITests/testPasskeyFixture"


def fixture_origin(value):
    match = re.fullmatch(r"https://localhost:([1-9][0-9]{0,4})", value)
    if not match or int(match[1]) > 65535:
        raise argparse.ArgumentTypeError("Expected a canonical HTTPS localhost origin with a port.")
    return value


def configure_fixture(runfile, origin):
    run = plistlib.loads(runfile.read_bytes())
    targets = (
        [target for configuration in run["TestConfigurations"] for target in configuration["TestTargets"]]
        if "TestConfigurations" in run
        else [target for target in run.values() if isinstance(target, dict) and "TestBundlePath" in target]
    )
    if len(targets) != 1:
        raise RuntimeError("Expected one isolated UI test target.")
    targets[0].setdefault("EnvironmentVariables", {})["NEPHOS_PASSKEY_FIXTURE"] = fixture_origin(origin)
    runfile.write_bytes(plistlib.dumps(run))


def stage_image(workspace, source):
    # Only the temporary path reaches the isolated simulator app, never the payload or original filename.
    image = workspace / "invitation.png"
    shutil.copyfile(source, image)
    image.chmod(0o600)
    info = workspace / "Info.plist"
    properties = plistlib.loads(info.read_bytes())
    properties["QualificationImagePath"] = str(image)
    info.write_bytes(plistlib.dumps(properties))


def failure_summary(result_bundle):
    result = subprocess.run(
        ["xcrun", "xcresulttool", "get", "test-results", "tests", "--path", str(result_bundle), "--compact"],
        capture_output=True,
        text=True,
        check=False,
    )
    if result.returncode:
        print("QR qualification diagnostics unavailable.", flush=True)
        return set()

    passed = set()

    def visit(node):
        if node.get("nodeType") == "Test Case" and node.get("result") == "Passed":
            passed.add(node.get("nodeIdentifier", "").removesuffix("()"))
        if node.get("nodeType") == "Failure Message":
            message = node.get("name", "")
            location = re.search(r"QREnrollmentUITests\.swift:\d+", message)
            stage = re.search(r"QR_STAGE=[a-z-]+", message)
            error = re.search(r"QR_ERROR=[a-zA-Z0-9_.:-]+", message)
            print(
                "QR qualification failure: " + " ".join(match.group(0) for match in [location, stage, error] if match),
                flush=True,
            )
        for child in node.get("children", []):
            visit(child)

    try:
        for node in json.loads(result.stdout).get("testNodes", []):
            visit(node)
    except (ValueError, TypeError):
        print("QR qualification diagnostics could not be decoded.", flush=True)
    return passed


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--simulator", required=True)
    inputs = parser.add_mutually_exclusive_group()
    inputs.add_argument("--qr-image", type=Path, help="Check an enrollment PNG without consuming the invitation.")
    inputs.add_argument("--passkey-fixture", type=fixture_origin, help="HTTPS localhost Chromium fixture origin.")
    parser.add_argument("--only-testing", action="append", default=[], help="Run a specific XCTest identifier.")
    parser.add_argument(
        "--local-gallery",
        action="store_true",
        help=(
            "Also test the local gallery. Adds Photos fixtures and deletes only its own fixture; "
            "use a disposable simulator."
        ),
    )
    args = parser.parse_args()
    if args.passkey_fixture and args.only_testing and PASSKEY_TEST not in args.only_testing:
        args.only_testing.append(PASSKEY_TEST)
    if args.qr_image:
        if not args.qr_image.is_file() or args.qr_image.stat().st_size > 32 * 1024 * 1024:
            parser.error("--qr-image requires a PNG up to 32 MiB.")
        if args.only_testing and IMAGE_TEST not in args.only_testing:
            args.only_testing.append(IMAGE_TEST)
    scratch = IOS / ".test-work"
    scratch.mkdir(exist_ok=True)
    logs = IOS / ".logs"
    logs.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="qr-native-", dir=scratch) as directory:
        workspace = Path(directory)
        test_sources = [IOS / "Qualification/QREnrollmentUITests.swift"]
        if args.local_gallery:
            test_sources.append(IOS / "Qualification/LocalGalleryUITests.swift")
        destination = project(workspace, test_sources=test_sources)
        if args.qr_image:
            stage_image(workspace, args.qr_image)
        private = bool(args.qr_image or args.passkey_fixture)
        result_bundle = (workspace if private else logs) / (workspace.name + ".xcresult")
        common = [
            "xcodebuild",
            "-quiet",
            "-project",
            str(destination),
            "-scheme",
            "Onboarding",
            "-sdk",
            "iphonesimulator",
            "-destination",
            "id=" + args.simulator,
            "-derivedDataPath",
            str(workspace / "DerivedData"),
        ]
        try:
            subprocess.run([*common, "build-for-testing"], check=True)
            subprocess.run(
                [
                    "codesign",
                    "--force",
                    "--sign",
                    "-",
                    "--identifier",
                    BUNDLE,
                    str(workspace / "DerivedData/Build/Products/Debug-iphonesimulator/NephosUIQualification.app"),
                ],
                check=True,
            )
            runfile = next((workspace / "DerivedData/Build/Products").glob("*.xctestrun"))
            if args.passkey_fixture:
                configure_fixture(runfile, args.passkey_fixture)
            subprocess.run(
                [
                    "xcodebuild",
                    "-quiet",
                    "test-without-building",
                    "-xctestrun",
                    str(runfile),
                    "-destination",
                    "id=" + args.simulator,
                    "-parallel-testing-enabled",
                    "NO",
                    "-resultBundlePath",
                    str(result_bundle),
                    *([] if args.qr_image else ["-skip-testing:" + IMAGE_TEST]),
                    *([] if args.passkey_fixture else ["-skip-testing:" + PASSKEY_TEST]),
                    *["-only-testing:" + identifier for identifier in args.only_testing],
                ],
                capture_output=private,
                check=True,
            )
        finally:
            passed = failure_summary(result_bundle) if result_bundle.exists() else set()
            for bundle in (BUNDLE, BUNDLE + ".uitests.xctrunner"):
                subprocess.run(
                    ["xcrun", "simctl", "uninstall", args.simulator, bundle], capture_output=True, check=False
                )
        if private:
            required = PASSKEY_TEST if args.passkey_fixture else IMAGE_TEST
            if required.split("/", 1)[1] not in passed:
                raise SystemExit("The requested native fixture test did not pass.")
            print("Native fixture test passed.", flush=True)


if __name__ == "__main__":
    main()
