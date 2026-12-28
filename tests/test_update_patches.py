import hashlib
import json
import os
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import Mock, patch

from app import selfupdate, update_patch, updates
from app.jobs import Cancelled
from tools import make_patches


def release(version):
    name = f"Crosspost-{version}.zip"
    experimental = "-" in version
    return {"tag_name": "experimental-123-1" if experimental else "v" + version,
            "prerelease": experimental, "assets": [{"name": name}, {"name": name + ".sha256"}]}


class Policy(unittest.TestCase):
    def test_filter_searches_beyond_newest_release(self):
        releases = [release(v) for v in ("2.0.0", "1.3.0", "1.2.10", "1.2.9")]
        with tempfile.TemporaryDirectory() as folder, patch.dict(os.environ, CROSSPOST_DATA=folder), \
                patch.object(updates, "__version__", "1.2.1"), \
                patch("requests.get", side_effect=lambda url, **kw: Mock(
                    status_code=200, json=lambda: releases[0] if url == updates.API else releases)):
            for level, version in (("patch", "1.2.10"), ("minor", "1.3.0"), ("major", "2.0.0")):
                updates.set_channel("stable", level)
                result = updates.check(force=True)
                self.assertEqual(result["latest"]["version"], version)
                self.assertEqual(result["latest"]["kind"], level)
                self.assertTrue(result["newer"])
            with self.assertRaises(ValueError):
                updates.set_channel("stable", "unknown")

    def test_only_last_three_same_channel_compatible_sources(self):
        versions = ["0.9.2", "1.2.3-experimental.9", "1.2.4", "1.2.2", "1.2.1", "1.2.3", "1.3.0"]
        self.assertEqual([v for v, *_ in make_patches.bases(map(release, versions), "1.3.0")],
                         ["1.2.4", "1.2.3", "1.2.2"])
        self.assertEqual(updates.change_kind("0.2.18-experimental.2", "0.2.18-experimental.3"), "patch")


class PatchDownload(unittest.TestCase):
    source, target = "1.2.1", "1.2.2"

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.tmp = Path(tmp.name)
        self.installed = self.tmp / "Crosspost"
        self.downloads = []
        for change in (patch.dict(os.environ, CROSSPOST_DATA=tmp.name),
                       patch.object(updates, "__version__", self.source),
                       patch.object(selfupdate, "__version__", self.source),
                       patch.object(selfupdate, "app_dir", return_value=self.installed),
                       patch.object(selfupdate, "_download", side_effect=self.download)):
            change.start()
            self.addCleanup(change.stop)
        files = {name: b"" for name in ("app/main.py", "app/api.py", "app/apply_update.py",
                                        "app/selfupdate.py", "Crosspost.bat", "requirements-app.txt")}
        block = os.urandom(update_patch.BLOCK)
        files.update({"app/large.bin": block * 3, "deleted": b"old"})
        old = self.archive(self.source, files)
        with zipfile.ZipFile(old) as z:
            z.extractall(self.tmp)
        del files["deleted"]
        files.update({"app/large.bin": block + os.urandom(len(block)) + block, "added": b"new"})
        self.new = self.archive(self.target, files)
        self.delta = update_patch.filename(self.source, self.target)
        make_patches.make(old, self.new, self.source, self.target, self.tmp)
        self.release = self.assets(self.target, [self.new.name, self.delta])

    def archive(self, version, files):
        path = self.tmp / f"Crosspost-{version}.zip"
        with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
            z.writestr("Crosspost/app/__init__.py", f'__version__ = "{version}"')
            for name, data in files.items():
                z.writestr("Crosspost/" + name, data)
        (self.tmp / (path.name + ".sha256")).write_text(selfupdate._sha256(path))
        return path

    def assets(self, version, names):
        rel = release(version)
        rel["assets"] = [{"name": p.name, "browser_download_url": selfupdate.DL_PREFIX + "tag/" + p.name,
                          "size": p.stat().st_size, "digest": "sha256:" + selfupdate._sha256(p)}
                         for name in names for p in (self.tmp / name, self.tmp / (name + ".sha256"))]
        return rel

    def download(self, url, path, report, label, limit):
        self.downloads.append(path.name)
        path.write_bytes((self.tmp / path.name).read_bytes())

    def test_reuse_blocks_and_verify_staged_files(self):
        with zipfile.ZipFile(self.tmp / self.delta) as z:
            self.assertLess(len(z.read("blocks")), 2 * update_patch.BLOCK)
        selfupdate.prepare(Mock(), self.release)
        self.assertEqual(self.downloads, [self.delta + ".sha256", self.delta])
        ready = selfupdate.ready()
        self.assertTrue(ready["patch"])
        root = Path(ready["root"])
        self.assertFalse((root / "deleted").exists())
        self.assertEqual((root / "added").read_bytes(), b"new")
        self.assertTrue((self.installed / "deleted").exists())
        (root / "app/main.py").write_text("changed = True")
        with self.assertRaisesRegex(ValueError, "изменились"):
            selfupdate.apply(stop_worker=False)

    def test_modified_base_or_corrupt_patch_falls_back(self):
        (self.installed / "app/large.bin").write_bytes(b"bad")
        selfupdate.prepare(Mock(), self.release)
        self.assertTrue(selfupdate.ready()["fallback"])
        self.assertEqual(self.downloads[-1], self.new.name)
        (self.tmp / self.delta).write_bytes(b"bad")
        selfupdate.prepare(Mock(), self.release)
        self.assertTrue(selfupdate.ready()["fallback"])
        self.new.write_bytes(b"bad")
        with self.assertRaisesRegex(ValueError, "Контрольная сумма"):
            selfupdate.prepare(Mock(), self.release)
        self.assertIsNone(selfupdate.ready())

    def test_cancel_does_not_start_full_download(self):
        def report(*args):
            if not args:
                raise Cancelled()
        with self.assertRaises(Cancelled):
            selfupdate.prepare(report, self.release)
        self.assertNotIn(self.new.name, self.downloads)
        self.assertIsNone(selfupdate.ready())

    def test_reject_untrusted_or_oversized_delta(self):
        delta = self.release["assets"][2]
        for key, value in (("size", self.new.stat().st_size), ("digest", None)):
            with patch.dict(delta, {key: value}):
                self.assertFalse(updates.package(self.release, self.target)["patch_size"])
        with self.assertRaisesRegex(ValueError, "изменился"):
            selfupdate.prepare(Mock(), self.release, "1.2.4")
        self.assertFalse(self.downloads)

    def test_major_needs_exact_confirmation_and_full_download(self):
        target = "2.0.0"
        major = self.archive(target, {p.relative_to(self.installed).as_posix(): p.read_bytes()
                                     for p in self.installed.rglob("*") if p.is_file() and p.name != "__init__.py"})
        rel = self.assets(target, [major.name, self.delta])
        for asset in rel["assets"]:
            asset["name"] = asset["name"].replace(self.delta, update_patch.filename(self.source, target))
        selfupdate.prepare(Mock(), rel)
        self.assertEqual(self.downloads, [major.name + ".sha256", major.name])
        with self.assertRaisesRegex(ValueError, "Подтвердите"):
            selfupdate.apply(stop_worker=False, confirmed_version="2.0.1")
        updates.set_channel("stable", "minor")
        self.assertIsNone(selfupdate.ready())

    def test_reject_wrong_base_and_unsafe_paths(self):
        with self.assertRaisesRegex(ValueError, "другой версии"):
            update_patch.restore(self.tmp / self.delta, self.installed, self.tmp / "wrong", "1.2.0", self.target)
        for i, name in enumerate(("../escape", "/outside", "C:/outside", "folder\\file", "file:stream", "NUL")):
            malicious = self.tmp / "bad.zip"
            with zipfile.ZipFile(malicious, "w") as z:
                z.writestr("blocks", b"")
                z.writestr("manifest.json", json.dumps({"format": 1, "source": self.source, "target": self.target,
                            "files": [[name, 0, hashlib.sha256(b"").hexdigest(), []]]}))
            with self.assertRaises(ValueError):
                update_patch.restore(malicious, self.installed, self.tmp / str(i), self.source, self.target)
        self.assertFalse((self.tmp / "escape").exists())
