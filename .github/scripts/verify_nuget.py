"""Check the exact CI archive before requesting permission to publish it."""

import hashlib
import io
import json
import os
import re
import subprocess
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
import zipfile

IDS = ("Denbun", "Denbun.Emulator", "Denbun.WebUI")


def github(path):
    return subprocess.check_output(["gh", "api", f"repos/{os.environ['GITHUB_REPOSITORY']}/actions/{path}"])


def verified_artifact(run_id):
    if not re.fullmatch(r"[1-9][0-9]*", run_id):
        raise ValueError("Expected a numeric CI run ID.")
    run = json.loads(github(f"runs/{run_id}"))
    if not (run["path"] == ".github/workflows/ci.yml" and run["event"] == "push"
            and run["head_branch"] == "main" and run["conclusion"] == "success"
            and run["status"] == "completed" and run["head_repository"]["full_name"] == os.environ["GITHUB_REPOSITORY"]):
        raise ValueError("Expected a successful CI push run on main in this repository.")
    commit = run["head_sha"]
    name = f"verified-nuget-{commit}-{run['run_attempt']}"
    items = json.loads(github(f"runs/{run_id}/artifacts?name={name}"))["artifacts"]
    if len(items) != 1 or items[0]["name"] != name or items[0]["expired"]:
        raise ValueError(f"Expected one unexpired artifact named {name}.")
    artifact = items[0]
    data = github(f"artifacts/{artifact['id']}/zip")
    if artifact["digest"] != "sha256:" + hashlib.sha256(data).hexdigest():
        raise ValueError("The CI artifact digest does not match.")
    return artifact["id"], commit, data


def contents(data, package, version, commit):
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        if len(set(archive.namelist())) != len(archive.namelist()):
            raise ValueError(f"Duplicate entries in {package}.")
        metadata = ET.fromstring(archive.read(package + ".nuspec")).find("{*}metadata")
        if not (metadata.findtext("{*}id") == package and metadata.findtext("{*}version") == version
                and metadata.find("{*}repository").get("commit") == commit):
            raise ValueError(f"Unexpected package ID, version or commit in {package}.")
        # NuGet.org adds its repository signature when accepting a package.
        return {name: archive.read(name) for name in archive.namelist() if name != ".signature.p7s"}


def published_package(package, version, filename):
    path = f"{package}/{version}/{filename}".lower()
    try:
        with urllib.request.urlopen(f"https://api.nuget.org/v3-flatcontainer/{path}", timeout=30) as response:
            return response.read()
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        raise


def verify(data, version, commit):
    filenames = [f"{package}.{version}.nupkg" for package in IDS]
    pending = []
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        if sorted(archive.namelist()) != sorted(filenames):
            raise ValueError("Expected exactly three denbun packages at the requested version.")
        for package, name in zip(IDS, filenames):
            candidate = contents(archive.read(name), package, version, commit)
            existing = published_package(package, version, name)
            if existing is None:
                pending.append(name)
                print(f"{name} is ready to publish.")
            elif contents(existing, package, version, commit) != candidate:
                raise ValueError(f"{name} on NuGet.org differs from the CI package.")
            else:
                print(f"{name} is already published with matching contents.")
    return pending


def main():
    version = os.environ["VERSION"]
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?", version):
        raise ValueError("Expected a package version such as 0.4.0-preview.1.")
    artifact, commit, data = verified_artifact(os.environ["CI_RUN_ID"])
    print(f"Verified artifact {artifact} from {commit}.")
    pending = verify(data, version, commit)
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"artifact={artifact}", file=output)
        print("pending=" + " ".join(pending), file=output)


if __name__ == "__main__":
    main()
