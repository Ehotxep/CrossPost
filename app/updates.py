"""Поиск выпусков Python в выбранном канале GitHub с учётом разрешённого уровня обновлений."""
import json
import re
import threading
import time

from app import __version__, update_patch
from app.paths import data_dir

LEVELS = ("patch", "minor", "major")
REPO = "Ehotxep/CrossPost"
API = f"https://api.github.com/repos/{REPO}/releases/latest"
_lock = threading.Lock()
_busy = False
_asked = False   # при запуске спрашиваем один раз; дальше — только кнопкой «Проверить сейчас»


def _path():
    return data_dir() / "updates.json"


def _load() -> dict:
    try:
        d = json.loads(_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        d = {}
    return {"check": d.get("check", True), "skip": d.get("skip", ""), "last": d.get("last", 0),
            "latest": d.get("latest"), "error": d.get("error", ""),
            "level": d.get("level") if d.get("level") in LEVELS else "major",
            "channel": d.get("channel") if d.get("channel") in ("stable", "experimental") else "stable"}


def _save(d: dict):
    try:
        _path().write_text(json.dumps(d, ensure_ascii=False), encoding="utf-8")
    except OSError:
        pass


def parse(v: str) -> tuple:
    """'v0.2.1' → (0, 2, 1); всё нечисловое отбрасываем."""
    nums = re.findall(r"\d+", str(v or "").split("-")[0])
    return tuple(int(x) for x in nums[:4]) or (0,)


def newer(latest: str, current: str = __version__) -> bool:
    a, b = parse(latest), parse(current)
    n = max(len(a), len(b))
    return a + (0,) * (n - len(a)) > b + (0,) * (n - len(b))


def version_channel(version: str) -> str:
    return "experimental" if re.fullmatch(r"\d+(?:\.\d+)*-experimental\.\d+", str(version)) else "stable"


def eligible(version: str, channel: str, current: str | None = None) -> bool:
    current = __version__ if current is None else current
    if channel not in ("stable", "experimental") or version_channel(version) != channel:
        return False
    if version_channel(current) != channel:
        return True  # Explicit channel switch, including a return to an older stable build.
    if channel == "experimental":
        def order(value):
            base, build = value.split("-experimental.", 1)
            return (parse(base), int(build))
        return order(version) > order(current)
    return newer(version, current)


def release_version(release: dict, channel: str) -> str:
    if channel == "stable":
        if release.get("draft") or release.get("prerelease"):
            raise ValueError("Ожидался стабильный выпуск")
        version = str(release.get("tag_name") or "").lstrip("vV")
        if not re.fullmatch(r"\d+(?:\.\d+)*", version):
            raise ValueError("Неверная версия стабильного выпуска")
        return version
    tag = str(release.get("tag_name") or "")
    if release.get("draft") or not release.get("prerelease") or not re.fullmatch(r"experimental-\d+-\d+", tag):
        raise ValueError("Ожидалась экспериментальная сборка Crosspost")
    versions = [m.group(1) for asset in release.get("assets") or []
                if (m := re.fullmatch(r"Crosspost-(\d+(?:\.\d+)*-experimental\.\d+)\.zip", str(asset.get("name") or "")))]
    if len(versions) != 1:
        raise ValueError("В экспериментальном выпуске нет единственного архива Crosspost")
    return versions[0]


def change_kind(source, target):
    a, b = parse(source) + (0,), parse(target) + (0,)
    return "major" if a[0] != b[0] else "minor" if a[1] != b[1] else "patch"


def allowed(version, channel, level):
    return (eligible(version, channel) and
            LEVELS.index(change_kind(__version__, version)) <= LEVELS.index(level))


def version_key(version):
    return parse(version), int(version.split("-experimental.")[1]) if "-" in version else 0


def package(release, version):
    assets = {a["name"]: a for a in release.get("assets", []) if a.get("name")}
    full = f"Crosspost-{version}.zip"
    delta = update_patch.filename(__version__, version)
    kind = change_kind(__version__, version)
    size = assets.get(full, {}).get("size", 0)
    patch = assets.get(delta, {})
    use = (kind != "major" and version_channel(version) == version_channel(__version__)
           and 0 < patch.get("size", 0) < size and delta + ".sha256" in assets
           and re.fullmatch(r"sha256:[0-9a-f]{64}", patch.get("digest") or ""))
    return {"kind": kind, "full_size": size, "patch_size": patch["size"] if use else 0}


def fetch_release(channel: str, level=None) -> dict | None:
    import requests
    level = level or _load()["level"]
    headers = {"Accept": "application/vnd.github+json", "User-Agent": f"Crosspost/{__version__}"}
    latest_only = channel == "stable" and level == "major"
    candidates = []
    # A newer major version must not hide a compatible patch in the release list.
    for page in range(1, 11):
        url = API if latest_only else f"https://api.github.com/repos/{REPO}/releases?per_page=100&page={page}"
        r = requests.get(url, timeout=15, headers=headers)
        if r.status_code == 404:
            raise ValueError("выпусков пока нет или репозиторий закрыт")
        if r.status_code in (403, 429):
            raise ValueError("GitHub временно ограничил запросы — попробуйте позже")
        r.raise_for_status()
        releases = r.json()
        if latest_only:
            release_version(releases, channel)
            return releases
        for release in releases:
            try:
                version = release_version(release, channel)
            except (ValueError, TypeError):
                continue
            if LEVELS.index(change_kind(__version__, version)) <= LEVELS.index(level):
                candidates.append((version_key(version), release))
        if len(releases) < 100:
            break
    return max(candidates, key=lambda item: item[0])[1] if candidates else None


def _fetch(channel: str = "stable") -> dict | None:
    j = fetch_release(channel)
    if not j:
        return None
    version = release_version(j, channel)
    url = str(j.get("html_url") or "")
    if not url.startswith(f"https://github.com/{REPO}/"):
        url = f"https://github.com/{REPO}/releases"
    return {"version": version, **package(j, version), "name": j.get("name") or "", "url": url,
            "notes": (j.get("body") or "").strip()[:800], "date": (j.get("published_at") or "")[:10]}


def check(force: bool = False) -> dict:
    """Спросить GitHub (при запуске, если проверка включена, или по кнопке — force). Ошибки сети — в поле error, не исключением."""
    global _busy
    with _lock:
        d = _load()
        if not force and not d["check"]:
            return status()
        if _busy:
            return status()
        _busy = True
    try:
        try:
            d["latest"], d["error"] = _fetch(d["channel"]), ""
        except Exception as e:  # noqa: BLE001
            d["error"] = (str(e) if isinstance(e, ValueError) else "не удалось связаться с GitHub")[:160]
        d["last"] = time.time()
        current = _load()
        if (current["channel"], current["level"]) == (d["channel"], d["level"]):
            current.update(latest=d["latest"], error=d["error"], last=d["last"])
            _save(current)
    finally:
        _busy = False
    return status()


def check_async():
    """Вызывается при каждом обращении окна, но спрашивает GitHub только раз за запуск программы."""
    global _asked
    if _asked or _busy:
        return
    _asked = True
    if _load()["check"]:
        threading.Thread(target=check, daemon=True, name="updates").start()


def status() -> dict:
    d = _load()
    lt = d["latest"] or {}
    if lt.get("version"):
        lt["kind"] = change_kind(__version__, lt["version"])
    has = bool(lt.get("version")) and allowed(lt["version"], d["channel"], d["level"])
    return {"current": __version__, "level": d["level"], "check": d["check"], "last": d["last"], "error": d["error"], "checking": _busy,
            "channel": d["channel"], "current_channel": version_channel(__version__), "latest": lt or None, "newer": has, "show": has and d["skip"] != lt.get("version"), "repo": REPO}


def set_check(on: bool) -> dict:
    d = _load()
    d["check"] = bool(on)
    _save(d)
    return status()


def skip(version: str) -> dict:
    d = _load()
    d["skip"] = str(version or "")
    _save(d)
    return status()


def set_channel(channel: str, level=None) -> dict:
    if level is not None and level not in LEVELS:
        raise ValueError("Неизвестный тип обновлений")
    if channel not in ("stable", "experimental"):
        raise ValueError("Неизвестный канал обновлений")
    with _lock:
        if _busy:
            raise ValueError("Дождитесь завершения проверки обновлений")
        d = _load()
        if d["channel"] != channel or (level and d["level"] != level):
            d.update(channel=channel, level=level or d["level"], latest=None, error="", last=0, skip="")
            _save(d)
    return status()
