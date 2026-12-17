"""Choose the version of the next release.

Usage: release_version.py <latest tag or ""> <requested version or ""> <comma separated PR labels or "">

- No release yet: 1.0.0 (or the requested version).
- A requested version (workflow_dispatch) must be higher than the latest release.
- Otherwise a patch bump; the label release:minor or release:major bumps more. Major wins over minor.
"""
import re
import sys


def parts(value):
    if not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:[.](?:0|[1-9][0-9]*)){2}", value):
        raise ValueError("Expected a stable version like 1.2.3")
    return tuple(map(int, value.split(".")))


def select_version(tag, requested, labels=""):
    requested = (requested or "").strip()
    if not tag:
        return requested if requested else "1.0.0"
    if not tag.startswith("v"):
        raise ValueError("Unexpected release tag")
    current = parts(tag[1:])
    if requested:
        if parts(requested) <= current:
            raise ValueError("Version must increase")
        return requested
    names = {label.strip() for label in (labels or "").split(",") if label.strip()}
    major, minor, patch = current
    if "release:major" in names:
        return f"{major + 1}.0.0"
    if "release:minor" in names:
        return f"{major}.{minor + 1}.0"
    return f"{major}.{minor}.{patch + 1}"


if __name__ == "__main__":
    args = sys.argv[1:] + [""] * (3 - len(sys.argv[1:]))
    print(select_version(*args[:3]))
