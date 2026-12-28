"""Build and stage Python updates. Reuse only verified blocks of the same local file."""
import hashlib
import json
import re
import zipfile
from pathlib import Path, PureWindowsPath

BLOCK = 16 * 1024
MAX_FILES = 6000
MAX_UNPACKED = 600 * 1024 * 1024
MAX_MANIFEST = 4 * 1024 * 1024


def filename(source, target):
    return f"Crosspost-Patch-{source}-to-{target}.zip"


def _path(name):
    parts = name.split("/")
    if (any(p in ("", ".", "..") or p.endswith((".", " ")) or PureWindowsPath(p).is_reserved()
            for p in parts) or re.search(r'[\\:*?"<>|\x00-\x1f]', name)):
        raise ValueError("Недопустимый путь в патче")
    return Path(*parts)


def _hash(data):
    return hashlib.sha256(data).hexdigest()


def _blocks(data):
    for start in range(0, len(data), BLOCK):
        yield data[start:start + BLOCK]


def _files(archive):
    entries = archive.infolist()
    if len(entries) > MAX_FILES or sum(i.file_size for i in entries) > MAX_UNPACKED:
        raise ValueError("Слишком большой выпуск")
    files = {}
    for entry in entries:
        if not entry.filename.startswith("Crosspost/") or (entry.external_attr >> 16) & 0o170000 == 0o120000:
            raise ValueError("Неверный формат выпуска")
        name = entry.filename[len("Crosspost/"):]
        _path(name)
        if name in files:
            raise ValueError("Повторяющийся файл в выпуске")
        files[name] = entry
    return files


def build(old_zip, new_zip, source, target, output):
    """A non-negative index reuses an old block. -1 reads the next literal block."""
    manifest = {"format": 1, "source": source, "target": target, "files": []}
    with zipfile.ZipFile(old_zip) as old, zipfile.ZipFile(new_zip) as new, \
            zipfile.ZipFile(output, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as patch:
        before, after = _files(old), _files(new)
        with patch.open("blocks", "w") as payload:
            for name, entry in after.items():
                data = new.read(entry)
                previous = old.read(before[name]) if name in before else b""
                lookup = {_hash(b): i for i, b in enumerate(_blocks(previous))}
                indices = []
                for block in _blocks(data):
                    index = lookup.get(_hash(block), -1)
                    indices.append(index)
                    if index == -1:
                        payload.write(block)
                manifest["files"].append([name, len(data), _hash(data), indices])
        patch.writestr("manifest.json", json.dumps(manifest, separators=(",", ":")))


def restore(archive, installed, dest, source, target, report=lambda: None):
    """Build a fresh tree, so removed files and local extras cannot enter the update."""
    installed = installed.resolve()
    dest.mkdir(parents=True, exist_ok=False)
    with zipfile.ZipFile(archive) as patch:
        if (sorted(patch.namelist()) != ["blocks", "manifest.json"]
                or patch.getinfo("manifest.json").file_size > MAX_MANIFEST
                or patch.getinfo("blocks").file_size > MAX_UNPACKED):
            raise ValueError("Неверный состав патча")
        manifest = json.loads(patch.read("manifest.json"))
        if (manifest["format"], manifest["source"], manifest["target"]) != (1, source, target):
            raise ValueError("Патч предназначен для другой версии")
        rows = manifest["files"]
        if not isinstance(rows, list) or not 0 < len(rows) <= MAX_FILES:
            raise ValueError("Неверное количество файлов в патче")
        total, seen = 0, set()
        with patch.open("blocks") as payload:
            for name, size, digest, indices in rows:
                report()
                rel = _path(name)
                if (type(size) is not int or size < 0 or size + total > MAX_UNPACKED
                        or len(indices) != (size + BLOCK - 1) // BLOCK or name.casefold() in seen):
                    raise ValueError("Повреждён список файлов патча")
                total += size
                seen.add(name.casefold())
                out = dest / rel
                out.parent.mkdir(parents=True, exist_ok=True)
                h = hashlib.sha256()
                old = None
                try:
                    with out.open("xb") as f:
                        for i, index in enumerate(indices):
                            length = min(BLOCK, size - i * BLOCK)
                            if type(index) is not int or not -1 <= index < MAX_UNPACKED // BLOCK:
                                raise ValueError("Повреждён индекс блока")
                            if index == -1:
                                block = payload.read(length)
                            else:
                                if old is None:
                                    path = installed / rel
                                    if path.resolve() != path or not path.is_file():
                                        raise ValueError("Исходный файл отсутствует или перенаправлен")
                                    old = path.open("rb")
                                old.seek(index * BLOCK)
                                block = old.read(length)
                            if len(block) != length:
                                raise ValueError("Неполный блок")
                            h.update(block)
                            f.write(block)
                finally:
                    if old:
                        old.close()
                if h.hexdigest() != digest:
                    raise ValueError("Изменён исходный файл или повреждён патч")
            if payload.read(1):
                raise ValueError("В патче есть лишние данные")
