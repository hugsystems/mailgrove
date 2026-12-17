"""Write the winget manifest (version, installer, default locale) for one release.

Usage: make_manifest.py <version> <setup.exe> <output dir> <release date YYYY-MM-DD>

The installer URL points to the Setup.exe of the GitHub release v<version>. Setup.exe installs per user and takes --silent.
"""
import hashlib
import pathlib
import sys

IDENTIFIER = "HugSystems.Mailgrove"
REPOSITORY = "https://github.com/hugsystems/mailgrove"
SCHEMA = "1.9.0"


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for block in iter(lambda: handle.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest().upper()


def manifests(version, setup, date):
    url = f"{REPOSITORY}/releases/download/v{version}/Mailgrove-win-Setup.exe"
    header = "# yaml-language-server: $schema=https://aka.ms/winget-manifest.{kind}.{schema}.schema.json\n"
    version_file = header.format(kind="version", schema=SCHEMA) + f"""PackageIdentifier: {IDENTIFIER}
PackageVersion: {version}
DefaultLocale: en-US
ManifestType: version
ManifestVersion: {SCHEMA}
"""
    installer_file = header.format(kind="installer", schema=SCHEMA) + f"""PackageIdentifier: {IDENTIFIER}
PackageVersion: {version}
InstallerType: exe
Scope: user
InstallModes:
- interactive
- silent
InstallerSwitches:
  Silent: --silent
  SilentWithProgress: --silent
UpgradeBehavior: install
ReleaseDate: {date}
Installers:
- Architecture: x64
  InstallerUrl: {url}
  InstallerSha256: {sha256(setup)}
ManifestType: installer
ManifestVersion: {SCHEMA}
"""
    locale_file = header.format(kind="defaultLocale", schema=SCHEMA) + f"""PackageIdentifier: {IDENTIFIER}
PackageVersion: {version}
PackageLocale: en-US
Publisher: Hug Systems
PublisherUrl: https://github.com/hugsystems
PublisherSupportUrl: {REPOSITORY}/issues
PackageName: Mailgrove
PackageUrl: {REPOSITORY}
License: MIT
LicenseUrl: {REPOSITORY}/blob/main/LICENSE
ShortDescription: Open-source email archive for Windows and Outlook.
Moniker: mailgrove
Tags:
- email
- archive
- outlook
- imap
- pst
ReleaseNotesUrl: {REPOSITORY}/releases/tag/v{version}
ManifestType: defaultLocale
ManifestVersion: {SCHEMA}
"""
    return {
        f"{IDENTIFIER}.yaml": version_file,
        f"{IDENTIFIER}.installer.yaml": installer_file,
        f"{IDENTIFIER}.locale.en-US.yaml": locale_file,
    }


if __name__ == "__main__":
    version, setup, out, date = sys.argv[1:5]
    folder = pathlib.Path(out)
    folder.mkdir(parents=True, exist_ok=True)
    for name, text in manifests(version, setup, date).items():
        (folder / name).write_text(text, encoding="utf-8", newline="\n")
        print(folder / name)
