#!/usr/bin/env python3
"""Verify release version parity across all MimiWire manifests and required license files.

Checks:
  - windows/MimiWire.App/MimiWire.App.csproj (<Version>, <AssemblyVersion>, <FileVersion>)
  - windows/MimiWire.Launcher/MimiWire.Launcher.csproj (<Version>, <AssemblyVersion>, <FileVersion>)
  - windows/MimiWire.Launcher/Launcher.rc (FILEVERSION, PRODUCTVERSION, FileVersion, ProductVersion)
  - android/app/build.gradle.kts (versionCode > 0, versionName)
  - LICENSE and THIRD_PARTY_NOTICES.txt in repository root
"""

from __future__ import annotations

import argparse
from pathlib import Path
import re
import sys


MAX_VERSION_LENGTH = 32
SEMVER_RE = re.compile(
    r"^([0-9]+)\.([0-9]+)\.([0-9]+)"
    r"(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?"
    r"(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$"
)


def check_csproj(path: Path, expected_version: str, expected_four_part: str) -> list[str]:
    errors: list[str] = []
    if not path.is_file():
        return [f"{path}: file not found"]
    text = path.read_text(encoding="utf-8")
    expectations = (
        ("Version", expected_version),
        ("AssemblyVersion", expected_four_part),
        ("FileVersion", expected_four_part),
    )
    for tag, expected in expectations:
        match = re.search(rf"<{tag}>([^<]+)</{tag}>", text)
        if not match:
            errors.append(f"{path}: missing <{tag}> (expected '{expected}')")
        else:
            actual = match.group(1).strip()
            if actual != expected:
                errors.append(f"{path}: <{tag}> is '{actual}', expected '{expected}'")
    return errors


def check_launcher_rc(
    path: Path,
    expected_version: str,
    expected_four_part_dot: str,
    expected_four_part_comma: str,
) -> list[str]:
    errors: list[str] = []
    if not path.is_file():
        return [f"{path}: file not found"]
    text = path.read_text(encoding="utf-8")

    for field in ("FILEVERSION", "PRODUCTVERSION"):
        match = re.search(rf"(?m)^\s*{field}\s+([0-9,\s]+?)\s*$", text)
        if not match:
            errors.append(f"{path}: missing {field} (expected '{expected_four_part_comma}')")
        else:
            actual = re.sub(r"\s+", "", match.group(1))
            if actual != expected_four_part_comma:
                errors.append(
                    f"{path}: {field} is '{actual}', expected '{expected_four_part_comma}'"
                )

    for key, expected in (
        ("FileVersion", expected_four_part_dot),
        ("ProductVersion", expected_version),
    ):
        match = re.search(rf'VALUE\s+"{key}"\s*,\s*"([^"]+)"', text)
        if not match:
            errors.append(f'{path}: missing VALUE "{key}" (expected \'{expected}\')')
        else:
            actual = match.group(1).strip()
            if actual != expected:
                errors.append(f'{path}: VALUE "{key}" is \'{actual}\', expected \'{expected}\'')

    return errors


def check_gradle(path: Path, expected_version: str) -> list[str]:
    errors: list[str] = []
    if not path.is_file():
        return [f"{path}: file not found"]
    text = path.read_text(encoding="utf-8")

    code_match = re.search(r"(?m)^\s*versionCode\s*=\s*(\d+)\s*$", text)
    if not code_match:
        errors.append(f"{path}: missing integer versionCode")
    elif int(code_match.group(1)) < 1:
        errors.append(f"{path}: versionCode must be >= 1, got {code_match.group(1)}")

    name_match = re.search(r'(?m)^\s*versionName\s*=\s*"([^"]+)"\s*$', text)
    if not name_match:
        errors.append(f'{path}: missing versionName (expected \'{expected_version}\')')
    else:
        actual = name_match.group(1).strip()
        if actual != expected_version:
            errors.append(f"{path}: versionName is '{actual}', expected '{expected_version}'")

    return errors


def check_compliance_files(repo_root: Path) -> list[str]:
    errors: list[str] = []
    for filename in ("LICENSE", "THIRD_PARTY_NOTICES.txt"):
        file_path = repo_root / filename
        if not file_path.is_file():
            errors.append(f"{filename}: required compliance file is missing from repository root")
    return errors


def normalize_version(raw_version: str) -> str:
    version = raw_version.strip()
    if version.startswith("v"):
        version = version[1:]
    return version


def verify_repo(repo_root: Path, expected_version: str) -> list[str]:
    version = normalize_version(expected_version)

    if not version or len(version) > MAX_VERSION_LENGTH:
        return [
            f"Invalid version '{expected_version}'. Version length must be between 1 and {MAX_VERSION_LENGTH} characters."
        ]

    match = SEMVER_RE.match(version)
    if not match:
        return [
            f"Invalid version '{expected_version}'. Expected X.Y.Z with optional -prerelease and +build metadata (max {MAX_VERSION_LENGTH} chars)."
        ]

    major, minor, patch = match.group(1), match.group(2), match.group(3)
    four_part_dot = f"{major}.{minor}.{patch}.0"
    four_part_comma = f"{major},{minor},{patch},0"

    errors: list[str] = []
    errors.extend(
        check_csproj(
            repo_root / "windows" / "MimiWire.App" / "MimiWire.App.csproj",
            version,
            four_part_dot,
        )
    )
    errors.extend(
        check_csproj(
            repo_root / "windows" / "MimiWire.Launcher" / "MimiWire.Launcher.csproj",
            version,
            four_part_dot,
        )
    )
    errors.extend(
        check_launcher_rc(
            repo_root / "windows" / "MimiWire.Launcher" / "Launcher.rc",
            version,
            four_part_dot,
            four_part_comma,
        )
    )
    errors.extend(
        check_gradle(
            repo_root / "android" / "app" / "build.gradle.kts",
            version,
        )
    )
    errors.extend(check_compliance_files(repo_root))
    return errors


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Verify version parity across MimiWire manifests and required license files."
    )
    parser.add_argument(
        "--version",
        required=True,
        help="Expected release version (e.g. 2.0.1 or v2.0.1).",
    )
    parser.add_argument(
        "--repo-root",
        type=Path,
        default=Path(__file__).resolve().parent.parent,
        help="Path to the repository root (defaults to parent of scripts/).",
    )
    args = parser.parse_args()

    errors = verify_repo(args.repo_root, args.version)
    if errors:
        print("FAIL: Release parity / compliance validation failed:", file=sys.stderr)
        for err in errors:
            print(f"  - {err}", file=sys.stderr)
        return 1

    normalized = normalize_version(args.version)
    print(
        f"PASS: All 4 manifests match version '{normalized}' and LICENSE + THIRD_PARTY_NOTICES.txt are present."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
