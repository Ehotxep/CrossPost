"""Create direct patches from up to three earlier releases in the same Python channel."""
import hashlib
import json
import re
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from app import update_patch, updates
from tools.make_release import version


def bases(releases, target):
    channel = updates.version_channel(target)
    options = {}
    for release in releases:
        try:
            source = updates.release_version(release, channel)
        except (TypeError, ValueError):
            continue
        if (not re.fullmatch(r"\d+\.\d+\.\d+(?:-experimental\.\d+)?", source)
                or not updates.eligible(target, channel, source)
                or updates.change_kind(source, target) == "major"):
            continue
        names = {asset["name"]: asset for asset in release["assets"]}
        name = f"Crosspost-{source}.zip"
        if name in names and name + ".sha256" in names:
            options.setdefault(source, (release["tag_name"], names[name].get("digest")))
    for source in sorted(options, key=updates.version_key, reverse=True)[:3]:
        yield source, *options[source]


def make(old, new, source, target, output):
    with tempfile.TemporaryDirectory() as directory:
        tmp = Path(directory)
        original, rebuilt = tmp / "original", tmp / "rebuilt"
        patch = tmp / update_patch.filename(source, target)
        update_patch.build(old, new, source, target, patch)
        with zipfile.ZipFile(old) as archive:
            archive.extractall(original)  # build() has already validated every path
        update_patch.restore(patch, original / "Crosspost", rebuilt, source, target)
        with zipfile.ZipFile(new) as archive:
            files = {f.relative_to(rebuilt).as_posix() for f in rebuilt.rglob("*") if f.is_file()}
            if (len(files) != len(archive.namelist()) or
                    any((rebuilt / f).read_bytes() != archive.read("Crosspost/" + f) for f in files)):
                raise ValueError("Восстановленная сборка отличается от полной")
        if patch.stat().st_size >= new.stat().st_size:
            print(f"No size benefit for {source}")
            return
        data = patch.read_bytes()
        (output / patch.name).write_bytes(data)
        (output / (patch.name + ".sha256")).write_text(
            f"{hashlib.sha256(data).hexdigest()}  {patch.name}\n", encoding="ascii")
        print(f"Verified {patch.name}: {len(data)} bytes vs {new.stat().st_size}")


def main():
    target = version()
    output = ROOT / "dist"
    full = output / f"Crosspost-{target}.zip"
    if not full.is_file():
        raise SystemExit("Run tools/make_release.py first")
    releases = []
    for page in range(1, 11):
        batch = json.loads(subprocess.check_output([
            "gh", "api", f"repos/{updates.REPO}/releases?per_page=100&page={page}"]))
        releases.extend(batch)
        if len(batch) < 100:
            break
    for source, tag, digest in bases(releases, target):
        with tempfile.TemporaryDirectory() as directory:
            old = Path(directory) / f"Crosspost-{source}.zip"
            subprocess.run(["gh", "release", "download", tag, "--repo", updates.REPO,
                            "-p", old.name, "-p", old.name + ".sha256", "-D", directory], check=True)
            expected = Path(str(old) + ".sha256").read_text().split()[0].lower()
            if hashlib.sha256(old.read_bytes()).hexdigest() != expected or (digest and digest != "sha256:" + expected):
                raise ValueError(f"Checksum mismatch for {source}")
            make(old, full, source, target, output)


if __name__ == "__main__":
    main()
