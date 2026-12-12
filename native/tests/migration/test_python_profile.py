"""Exercise native migration against a disposable profile written by CrossPost Python."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

native = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(os.environ.get("CROSSPOST_PYTHON_SOURCE", native.parent)).resolve()))


def make_profile(source):
    os.environ["CROSSPOST_DATA"] = str(source)
    from app import db
    from app.publish import drafts, schedule, templates, uploads  # schedule installs its real schema
    from PIL import Image

    config = {
        "modules": {"translation": True},
        "telegram": {"enabled": True, "channels": [{"id": "-100777", "title": "Demo"}]},
        "platform_texts_enabled": {"vk": True, "reddit": True},
        "text_lang": {"vk": "en", "reddit": "both"},
        "unknown": "fixture-private-field",
    }
    (source / "publish.json").write_text(json.dumps(config), encoding="utf-8")
    files = []
    for color in ("red", "blue"):
        uid, path = uploads.new_slot(f"{color}.png")
        Image.new("RGB", (24, 18), color).save(path)
        (path.parent.parent / f"{uid}.sha256").write_text(hashlib.sha256(path.read_bytes()).hexdigest(), encoding="ascii")
        files.append(uid)
    post = dict(title="Альбом", text="Текст", rating="sfw", files=files,
                alts=dict(zip(files, ("Первый", "Второй"))),
                variants={"en": {"title": "Album", "text": "English"}},
                exclude=["telegram:0"],
                platform_texts={"vk": {"enabled": True, "title": "VK title"},
                                "reddit": {"enabled": True, "text": "Combined"}})
    template = templates.save("Template", post)
    post["profile"] = template["draft"]["profile"]
    (source / "ui.json").write_text(json.dumps({"draft": post}), encoding="utf-8")
    with db.tx() as connection:
        connection.execute("PRAGMA wal_checkpoint(TRUNCATE)")
        connection.execute("PRAGMA wal_autocheckpoint=0")
    drafts.save("Saved", post, status="ready")
    date = "2026-01-02T03:04:05+00:00"
    with db.tx() as connection:
        connection.execute("""INSERT INTO posts(platform,chat_id,msg_id,msg_ids,date_utc,text,views,updated_at)
                              VALUES('telegram','-100777',42,'42,43',?,'Album',100,?)""", (date, date))
        connection.execute("INSERT INTO snapshots(post_id,taken_at,views) VALUES(1,?,90)", ("2026-01-02T03:03:00Z",))
        for state in ("pending", "running", "done", "cancelled", "partial", "missed"):
            connection.execute("INSERT INTO scheduled(run_at,created,draft,state) VALUES(?,?,?,?)",
                               (date, date, json.dumps(post), state))
    # Take a cold copy before the last connection closes and checkpoints the new rows.
    snapshot = source.parent / "offline"
    shutil.copytree(source, snapshot, ignore=shutil.ignore_patterns("posts.db-shm"))
    db.reset_for_tests()
    assert (snapshot / "posts.db-wal").stat().st_size > 32
    return snapshot


def fingerprint(folder):
    return {path.relative_to(folder): hashlib.sha256(path.read_bytes()).digest()
            for path in folder.rglob("*") if path.is_file()}


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as temp:
        snapshot = make_profile(Path(temp) / "source")
        original = fingerprint(snapshot)
        subprocess.run(["dotnet", "run", "--project", "tests/CrossPost.SmokeTests", "-c", "Release",
                        "--no-build", "--", "--python-profile", str(snapshot)], cwd=native, check=True)
        assert original == fingerprint(snapshot), "Source files changed during migration"
    print("PASS Python profile migration including WAL and original file hashes")
