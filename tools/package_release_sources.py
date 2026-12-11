"""Assemble the source and license companions to a validated Windows x64 MSIX."""
import argparse
import hashlib
import json
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path, PurePosixPath
from urllib.request import urlopen
from zipfile import ZIP_DEFLATED, ZIP_STORED, ZipFile

# Both published archives carry the matching sing-box, Go and libcronet sources and notices.
BASE = "https://github.com/vserdobintsev/FlowVPN/releases/download/v1.6.2/"
BASE_ARCHIVES = {
    "sources": "1c17031954e178c53728ac0044a154ebe2b7c720b128c1bc88a9b1ad522ab004",
    "licenses": "811e43ecaee6d555061dd4f6b5ba8e6bcaa2557c1e64b2ab449855b2c0f89ba5",
}
ENGINE = {
    "sing-box.exe": "FC8CCBF26EA9D351EC3D7484E6420427513ACA2B3D9520B5D68F23EFA2F7D419",
    "libcronet.dll": "605AF9EFEB8DAEAB3926F6C3F34E0F075EDF31645E2952BE2E2A5DCA13A97FC2",
}
NOTICE = re.compile(r"^(licen[sc]e|copying|unlicense|notices?|third[-_. ]?party[-_. ]?(?:notice|license)s?)(?:[-_. ].*)?$", re.I)
LOCK = "src/FlowVPN.WinUI/packages.lock.json"


def download(url, path):
    if not path.is_file():
        with urlopen(url, timeout=120) as source, path.open("xb") as dest:
            shutil.copyfileobj(source, dest)


def obtain(url, path, expected_hash):
    download(url, path)
    with path.open("rb") as source:
        if hashlib.file_digest(source, "sha256").hexdigest() != expected_hash.lower():
            raise ValueError(f"Digest mismatch for {path.name}")
    return path


def copy_entry(source, output, name, destination=None):
    with source.open(name) as reader, output.open(destination or name, "w") as writer:
        shutil.copyfileobj(reader, writer)


def source_bundle(previous, app, output, commit, version):
    app_name = f"FlowVPN-{version}-source.zip"
    with ZipFile(previous) as baseline, ZipFile(output, "x", ZIP_STORED) as bundle:
        # All skipped entries describe the old client. Retain the complete verified engine kit.
        for entry in baseline.namelist():
            if entry not in {"FlowVPN-1.6.2-source.zip", "ПРОЧИТАТЬ.md", "SHA256SUMS.txt"}:
                copy_entry(baseline, bundle, entry)
        bundle.write(app, app_name)
        old = baseline.read("ПРОЧИТАТЬ.md").decode("utf-8-sig")
        engine_notes = old[old.index("## Исходники движка"):]
        readme = (f"# Исходники FlowVPN {version}\n\n"
                  f"{app_name} содержит исходники коммита {commit}. Порядок сборки описан в docs/DEVELOPMENT.md.\n\n"
                  + engine_notes).encode()
        bundle.writestr("ПРОЧИТАТЬ.md", readme)
        manifest = baseline.read("SHA256SUMS.txt").decode("utf-8-sig").splitlines()
        existing = [line for line in manifest if line.split(maxsplit=1)[-1] not in
                    {"FlowVPN-1.6.2-source.zip", "ПРОЧИТАТЬ.md"}]
        with app.open("rb") as stream:
            existing.append(f"{hashlib.file_digest(stream, 'sha256').hexdigest()}  {app_name}")
        existing.append(f"{hashlib.sha256(readme).hexdigest()}  ПРОЧИТАТЬ.md")
        bundle.writestr("SHA256SUMS.txt", "\n".join(existing) + "\n")


def packages(lock):
    return {(name.lower(), package["resolved"]): package["contentHash"]
            for group in lock["dependencies"].values() for name, package in group.items()
            if "contentHash" in package}


def licenses(previous, app, msix, output, temp, nuget_cache):
    with ZipFile(previous) as baseline, ZipFile(output, "x", ZIP_DEFLATED) as bundle:
        copy_entry(app, bundle, "LICENSE", "FlowVPN/LICENSE")
        copy_entry(app, bundle, "THIRD-PARTY-NOTICES.md", "FlowVPN/THIRD-PARTY-NOTICES.md")
        for name in msix.namelist():
            if name.startswith("licenses/") or NOTICE.fullmatch(PurePosixPath(name).name):
                copy_entry(msix, bundle, name, f"MSIX/{name}")
        for name in baseline.namelist():
            if name.startswith("sources/"):
                copy_entry(baseline, bundle, name)
        copy_entry(app, bundle, LOCK, "NuGet/packages.lock.json")
        previous_packages = packages(json.loads(baseline.read("NuGet/packages.lock.json")))
        runtime = json.loads(msix.read("FlowVPN.runtimeconfig.json").decode("utf-8-sig"))
        runtime_lock = json.loads(app.read("tools/dotnet-runtime.lock.json"))
        frameworks = {f["name"]: f["version"] for f in runtime["runtimeOptions"]["includedFrameworks"]}
        if frameworks != dict.fromkeys(runtime_lock["frameworks"], runtime_lock["version"]):
            raise ValueError("Bundled runtime and redistribution notices must match")
        for name, version in frameworks.items():
            package = name.lower() + ".runtime.win-x64"
            file = f"{package}.{version}.nupkg"
            url = f"https://api.nuget.org/v3-flatcontainer/{package}/{version}/{file}"
            cached = nuget_cache / package / version / file if nuget_cache else None
            path = obtain(url, cached if cached and cached.is_file() else temp / file,
                          runtime_lock["frameworks"][name]["packageSha256"])
            with ZipFile(path) as archive:
                for entry in archive.namelist():
                    if entry.endswith(".nuspec") or NOTICE.fullmatch(PurePosixPath(entry).name):
                        copy_entry(archive, bundle, entry, f"NuGet/{package}/{version}/{entry}")
        for (package, version), digest in packages(json.loads(app.read(LOCK))).items():
            if not re.fullmatch(r"[a-z0-9][a-z0-9.-]*", package) or not re.fullmatch(r"[a-zA-Z0-9.+-]+", version):
                raise ValueError("Invalid locked NuGet identity")
            prefix = f"NuGet/{package}/{version}/"
            retained = [n for n in baseline.namelist() if n.startswith(prefix)]
            if retained and previous_packages.get((package, version)) == digest:
                for name in retained:
                    copy_entry(baseline, bundle, name)
                continue
            file = f"{package}.{version}.nupkg"
            cached = nuget_cache / package / version / file if nuget_cache else None
            path = cached if cached and cached.is_file() else temp / file
            download(f"https://api.nuget.org/v3-flatcontainer/{package}/{version}/{file}", path)
            verifier = Path(__file__).with_name("Test-NuGetArchiveHash.ps1")
            subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-File", str(verifier),
                            "-Path", str(path), "-Expected", digest], check=True)
            with ZipFile(path) as nupkg:
                for name in nupkg.namelist():
                    if name.endswith(".nuspec") or NOTICE.fullmatch(PurePosixPath(name).name):
                        copy_entry(nupkg, bundle, name, prefix + name)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--release-dir", required=True, type=Path)
    parser.add_argument("--baseline-dir", type=Path, help="Optional verified local copies of the 1.6.2 release archives")
    parser.add_argument("--nuget-cache", type=Path)
    args = parser.parse_args()
    if not re.fullmatch(r"[a-f0-9]{40}", args.commit) or not re.fullmatch(r"\d+\.\d+\.\d+", args.version):
        raise ValueError("Expected a full commit SHA and three-part version")
    stem = f"FlowVPN-{args.version}"
    with tempfile.TemporaryDirectory() as directory:
        temp = Path(directory)
        archive = temp / "app.zip"
        subprocess.run(["git", "archive", "--format=zip", f"--output={archive}", args.commit], check=True)
        with ZipFile(archive) as app, ZipFile(args.release_dir / f"{stem}-x64.msix") as msix:
            identity = ET.fromstring(msix.read("AppxManifest.xml")).find("{*}Identity")
            version = ET.fromstring(app.read("src/FlowVPN.WinUI/FlowVPN.WinUI.csproj")).findtext("PropertyGroup/Version")
            if version != args.version or identity is None or identity.get("Version") != version + ".0":
                raise ValueError("Source version and MSIX identity must match the release")
            if json.loads(app.read("src/FlowVPN.WinUI/engine.lock.json"))["Files"] != ENGINE:
                raise ValueError("The engine changed. Supply corresponding sources for the new binary pins.")
            for name, digest in ENGINE.items():
                with msix.open("core/" + name) as stream:
                    if hashlib.file_digest(stream, "sha256").hexdigest().upper() != digest:
                        raise ValueError(f"Mismatched engine file {name}")
            previous = {}
            for kind, digest in BASE_ARCHIVES.items():
                name = f"FlowVPN-1.6.2-{kind}.zip"
                previous[kind] = obtain(BASE + name, (args.baseline_dir or temp) / name, digest)
            source_bundle(previous["sources"], archive, temp / "sources.zip", args.commit, args.version)
            licenses(previous["licenses"], app, msix, temp / "licenses.zip", temp, args.nuget_cache)
            for kind in previous:
                with (temp / f"{kind}.zip").open("rb") as source, (args.release_dir / f"{stem}-{kind}.zip").open("xb") as dest:
                    shutil.copyfileobj(source, dest)


if __name__ == "__main__":
    main()
