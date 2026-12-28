"""Новый пост: план «куда уйдёт» и сама публикация с прогрессом по каждому месту.

Черновик поста (draft):
  files      — id файлов из uploads
  title, text
  rating     — "sfw" | "erotic" | "explicit"
  signature  — добавлять подпись (по умолчанию да)
  exclude    — ключи мест, выключенных вручную для этого поста
"""
from contextlib import contextmanager
import uuid
import hashlib
import json
import os
import threading
import time
from datetime import datetime, timezone
from pathlib import Path

import app.publish  # noqa: F401
import core.common as core_common
from app import db
from app.jobs import Cancelled, mask_secrets
from app.paths import data_dir
from app.publish import settings as S
from app.publish import e6ai as E6
from app.publish import booru as B
from app.publish import hashtags as HT
from app.publish import delivery, prep, tg_bot, uploads
from app.publish.tg_mt import BotSessionBusy, PngUnconfirmed
from core.common import PlatformError, NotPublishedError
from core.images import load_original
from platforms import discord as D
from platforms import telegram as T
from platforms import vk as V

core_common.TOKENS_PATH = data_dir() / "tokens.json"   # токены ВК и др. — в папке данных приложения

RATING_LABEL = {"sfw": "SFW", "erotic": "Эротика", "explicit": "Откровенное"}
MAX_IMAGES = 10

db.conn().executescript("""
CREATE TABLE IF NOT EXISTS publications (
    id       INTEGER PRIMARY KEY AUTOINCREMENT,
    created  TEXT NOT NULL,
    title    TEXT, text TEXT, rating TEXT,
    files    TEXT,     -- JSON: [{id, name, kind}]
    dests    TEXT      -- JSON: состояние каждого места (ссылки, ошибки)
);
""")
try:   # черновик поста целиком — чтобы потом дослать его на другие площадки
    db.conn().execute("ALTER TABLE publications ADD COLUMN draft TEXT")
except Exception:  # noqa: BLE001 — колонка уже есть
    pass


def _pub_row(pub_id) -> dict | None:
    r = db.query("SELECT * FROM publications WHERE id=?", (int(pub_id),))
    return r[0] if r else None


def done_keys(pub_id) -> set:
    """Куда этот пост уже вышел."""
    row = _pub_row(pub_id)
    if not row:
        raise PlatformError("Публикация не найдена")
    return {d["key"] for d in B.destinations(row["dests"]) if d.get("state") == "done"}


def extend_draft(pub_id) -> dict:
    """Черновик опубликованного поста — чтобы дослать его туда, куда он не ушёл (ошибка или площадка была выключена)."""
    row = _pub_row(pub_id)
    if not row:
        raise PlatformError("Публикация не найдена")
    try:
        d = json.loads(row.get("draft") or "null")
    except Exception:  # noqa: BLE001
        d = None
    if not isinstance(d, dict):   # опубликовано до этой версии — восстанавливаем, что можем
        d = {"title": row["title"] or "", "text": row["text"] or "", "rating": row["rating"], "signature": True,
             "exclude": list(B.PLATFORMS), "hashtags": None, "e6ai_tags": {}, "e6ai_meta": {},
             "files": [f["id"] if isinstance(f, dict) else f for f in json.loads(row["files"] or "[]")]}
    files, missing = [], []
    names = {f["id"]: f.get("name", "") for f in json.loads(row["files"] or "[]") if isinstance(f, dict)}
    for uid in d.get("files") or []:
        try:
            p = uploads.path_of(uid)
            info = uploads.describe(p)
            files.append({"id": uid, "name": info["name"], "kind": info["kind"], "width": info.get("width"), "height": info.get("height"),
                          "size": info["size"], "duration": info.get("duration"), "format": info.get("format", "")})
        except Exception:  # noqa: BLE001 — оригинал уже удалён (хранится неделю после публикации)
            missing.append(names.get(uid) or uid)
    dests = B.destinations(row["dests"])
    return {"pub_id": int(pub_id), "title": row["title"] or "", "files": files, "missing": missing,
            "done": [x["name"] for x in dests if x.get("state") == "done"],
            "failed": [x["name"] for x in dests if x.get("state") == "error"],
            "draft": {k: v for k, v in d.items() if k not in ("files", "extend", "_scheduled_run")}}


def _allowed(dest_rating: str, mature: bool) -> bool:
    return core_common.allowed(dest_rating or "all", mature)


def _rating_reason(dest_rating: str) -> str:
    return {"sfw": "здесь только SFW", "nsfw": "здесь только 18+"}.get(dest_rating, "")


def _files(draft) -> list[dict]:
    out = []
    for uid in draft.get("files") or []:
        p = uploads.path_of(uid)
        info = uploads.describe(p)
        out.append(dict(info, id=uid, path=p))
    return out


VERSIONS = ("ru", "en", "clean")   # метки версий файла; без метки (или «all») файл идёт на все площадки
VERSION_NAMES = {"ru": "RU", "en": "EN", "clean": "без надписей", "all": "для всех"}
MAX_FILES_MULTI = 40               # в режиме «несколько версий» файлов в посте может быть больше десяти


def select_ids(cfg, draft, ids, platform: str) -> list:
    """id файлов, которые уходят на площадку. Без переключателя «Умное таргетирование» или без выбранных в настройках
    версий — все файлы; иначе файлы без метки и файлы с меткой из набора площадки (порядок сохраняется)."""
    ids = list(ids)
    if not draft.get("multi") or not (cfg.get("modules") or {}).get("targeting"):
        return ids
    want = {v for v in ((cfg.get("versions") or {}).get(platform) or []) if v in VERSIONS}
    if not want:
        return ids
    marks = draft.get("marks") or {}
    return [i for i in ids if marks.get(i) not in VERSIONS or marks.get(i) in want]


def _vk_scope_ok(kind: str) -> bool:
    t = core_common.load_token("vk") or {}
    scope = str(t.get("scope") or "")
    if not scope:   # ВК не сообщил разрешения — пробуем
        return True
    return ("video" in scope) if kind == "video" else ("docs" in scope)


def _kind(files) -> str:
    kinds = {f["kind"] for f in files}
    if kinds <= {"image"}:
        return "images"
    if len(files) == 1:
        return files[0]["kind"]
    return "mixed"


def e6_tags(cfg, draft, file_id: str, platform="e6ai") -> list[str]:
    """Tags and aliases belong to the destination, never to a global site selector."""
    chosen = (B.fields(cfg, draft, platform).get("tags") or {}).get(file_id) or []
    from app import e6tags
    consts = E6.clean_tags(cfg[platform].get("constant_tags") or [])
    tags = E6.clean_tags(consts + list(chosen))
    with B.tag_context(platform):
        if e6tags.ready():
            tags = E6.clean_tags([i["name"] for i in e6tags.info(tags).values()])
            tags = e6tags.drop_implied(tags, keep=consts)
    try:
        if uploads.describe(uploads.path_of(file_id))["kind"] in ("gif", "video") and "animated" not in tags:
            tags.append("animated")
    except (ValueError, OSError):
        pass
    return tags


def has_en_signature(cfg, platform: str) -> bool:
    en = ((cfg["signatures"].get("platforms") or {}).get(platform) or {}).get("en") or {}
    return bool((en.get("sfw") or "").strip() or (en.get("nsfw") or "").strip())


def signature(cfg, platform: str, rating: str | None, lang: str = "main") -> str:
    """Подпись площадки. Для английского текста — английская; если её не заполняли совсем, остаётся основная."""
    sg = (cfg["signatures"].get("platforms") or {}).get(platform) or {}
    if lang == "en" and has_en_signature(cfg, platform):
        sg = sg.get("en") or {}
    return (sg.get("nsfw" if rating and rating != "sfw" else "sfw") or "").strip()


LANGS = ("main", "en", "both")


def variant(cfg, draft, platform: str) -> tuple[str, str, str]:
    """(заголовок, текст, язык) для площадки: английский вариант, если площадка на него настроена и он заполнен, иначе основной."""
    lang = (cfg.get("text_lang") or {}).get(platform, "main") if (cfg.get("modules") or {}).get("translation") else "main"
    title, text, used = (draft.get("title") or "").strip(), (draft.get("text") or "").strip(), "main"
    if lang == "both":
        english = (draft.get("variants") or {}).get("en") or {}
        en_title, en_text = (english.get("title") or "").strip(), (english.get("text") or "").strip()
        title = " / ".join(dict.fromkeys(part for part in (title, en_title) if part))
        text = "\n\n".join(dict.fromkeys(part for part in (text, en_text) if part))
        if en_title or en_text:
            used = "both"
    elif lang == "en":
        v = (draft.get("variants") or {}).get(lang) or {}
        if (v.get("text") or "").strip() or (v.get("title") or "").strip():
            title, text, used = (v.get("title") or "").strip(), (v.get("text") or "").strip(), lang
    key = 'e6ai' if not isinstance(draft.get('booru_posts'), dict) and platform == cfg.get('legacy_booru_site', 'e6ai') else platform
    custom = (draft.get('platform_texts') or {}).get(key) or {}
    if (cfg.get('platform_texts_enabled') or {}).get(platform) is True and custom.get('enabled'):
        title, text = custom.get('title', title).strip(), custom.get('text', text).strip()
    return title, text, used


def title_for(cfg, draft, platform: str) -> str:
    return variant(cfg, draft, platform)[0]


def signed_text(cfg, draft, platform: str) -> str:
    """Текст поста + хэштеги + подпись этой площадки. Ссылки [Текст](url) каждая площадка оформит по-своему."""
    _, text, lang = variant(cfg, draft, platform)
    text = HT.apply(cfg, draft, text, platform)   # хэштеги для поиска (кроме e6ai)
    if draft.get("signature", True) and cfg["signatures"]["use"].get(platform, True):
        sig = signature(cfg, platform, draft.get("rating"), lang)
        if sig:
            text = f"{text}\n\n{sig}".strip()
    from app.publish import links
    return links.for_platform(text, platform)


# --- план -------------------------------------------------------------------------

def plan(draft: dict) -> dict:
    from app.publish.templates import effective
    cfg = effective(S.load(), draft)
    errors, notes = [], []
    all_files = files = _files(draft)
    multi = bool(draft.get("multi")) and bool(cfg["modules"].get("targeting"))   # «Умное таргетирование»: у каждой площадки свой набор файлов
    problems = {}
    rating = draft.get("rating")
    if not files:
        errors.append("Добавьте картинки, GIF или видео")
    if rating not in S.RATINGS:
        errors.append("Выберите рейтинг поста")
    kind = _kind(files) if files else "images"
    if kind == "mixed" and not multi:
        errors.append("GIF и видео публикуются по одному, отдельным постом — без картинок рядом")
    n_img = len(files) if kind == "images" else 0
    if n_img > MAX_IMAGES and not multi:
        errors.append(f"Не больше {MAX_IMAGES} картинок в одном посте")
    if multi and len(files) > MAX_FILES_MULTI:
        errors.append(f"Не больше {MAX_FILES_MULTI} файлов в одном посте")
    from app.publish import media as M
    anim = files[0] if kind in ("gif", "video") else None
    ainfo = (uploads.probe_cached(anim["path"]) if anim and anim["kind"] == "video" else {}) if anim else {}

    def setup(fl):
        nonlocal files, kind, n_img, anim, ainfo, what_anim
        files = fl
        kind = _kind(fl) if fl else "images"
        n_img = len(fl) if kind == "images" else 0
        anim = fl[0] if kind in ("gif", "video") else None
        ainfo = (uploads.probe_cached(anim["path"]) if anim and anim["kind"] == "video" else {}) if anim else {}
        what_anim = ("GIF" if kind == "gif" else "видео") + (f" {round(ainfo['duration'])} с" if ainfo.get("duration") else "")

    def use(platform):
        """Режим «Умное таргетирование»: дальше план считается по файлам, которые идут на эту площадку."""
        if not multi:
            return
        keep = set(select_ids(cfg, draft, [f["id"] for f in all_files], platform))
        setup([f for f in all_files if f["id"] in keep])
        if not all_files:
            return
        if not files:
            problems[platform] = "нет файлов с подходящей меткой версии — отметьте файлы или смените набор версий в «Настройки» → «Файлы» → «Умное таргетирование»"
        elif kind == "mixed":
            problems[platform] = "GIF и видео публикуются по одному, без картинок рядом"
        elif kind == "images" and n_img > MAX_IMAGES:
            problems[platform] = f"в этой версии {n_img} файлов, а в один пост помещается {MAX_IMAGES}"

    def media_need(platform, limit=None):
        """(можно ли, пояснение): файл как есть, переделка (нужен ffmpeg) или нельзя."""
        why = M.need_for(platform, anim, ainfo, limit)
        if why and not M.ready():
            return False, f"нужен ffmpeg ({why}) — «Настройки» → «Видео и GIF»"
        return True, why or ""
    what_anim = ("GIF" if kind == "gif" else "видео") + (f" {round(ainfo['duration'])} с" if ainfo.get("duration") else "")
    mature = rating in ("erotic", "explicit")
    off = B.excludes(cfg, draft)
    done = set()
    uncertain = set()
    if draft.get("extend"):   # досылка к уже опубликованному посту: где он уже вышел — не трогаем
        done = done_keys(draft["extend"])
        row = _pub_row(int(draft["extend"]))
        uncertain = {d["key"] for d in B.destinations(row["dests"]) if needs_verification(d)} if row else set()
        off |= done
        off |= uncertain
    dests = []

    def add(key, platform, name, will, reason="", details=None, toggle=True, need=None):
        user_off = key in off
        if not files:
            details = []   # без файлов «0 фото» только путает
        want = (cfg.get("text_lang") or {}).get("telegram" if platform == "telegram" else platform, "main")
        if will and multi and all_files and platform in S.PLATFORM_MODULES:
            vs = [VERSION_NAMES[v] for v in ((cfg.get("versions") or {}).get(platform) or []) if v in VERSION_NAMES]
            details = list(details or []) + [f"{len(files)} из {len(all_files)} файлов" + (f" · версии: {', '.join(vs)}" if vs else "")]
        if will and want != "main":   # площадка настроена на английский текст
            _, _, got = variant(cfg, draft, platform)
            details = list(details or []) + (["текст: RU + EN" if got == "both" else "текст: English"] if got != "main" else ["⚠ английский текст не заполнен — уйдёт основной"])
            if (got == "en" and draft.get("signature", True) and cfg["signatures"]["use"].get(platform, True)
                    and signature(cfg, platform, rating) and not has_en_signature(cfg, platform)):
                details.append("подпись: основная (английской нет)")
        dests.append({"key": key, "platform": platform, "name": name, "will": will and not user_off,
                      "reason": "выключено для этого поста" if (will and user_off) else reason,
                      "details": details or [], "can_toggle": toggle and (will or bool(need)), "off": user_off,
                      "need": need or []})

    def what_tg():   # по файлам, которые идут в Telegram (в режиме «Умное таргетирование» они свои)
        return {"images": f"{n_img} фото JPEG" if n_img != 1 else "фото JPEG", "gif": what_anim, "video": what_anim}.get(kind, "") if files else ""
    tg_limit = None if cfg["telegram"].get("transport") == "mtproto" else tg_bot.VIDEO_LIMIT

    # Telegram
    use("telegram")
    tg = cfg["telegram"]
    configured = []
    group_has_topic = False
    if tg["enabled"] and tg["bot_token"] and (tg["channels"] or tg["group"].get("id")):
        configured.append("telegram")
        spoiler = mature and tg.get("spoiler_nsfw", True)
        published_src = []
        for i, ch in enumerate(tg["channels"]):
            key = f"telegram:{i}"
            name = f"Telegram · {ch.get('title') or ch['id']}"
            if not _allowed(ch.get("rating"), mature):
                add(key, "telegram", name, False, _rating_reason(ch.get("rating")), toggle=False)
                continue
            det = [what_tg() + (" под спойлером" if spoiler else "")]
            if anim:
                ok, why = media_need("telegram", tg_limit)
                if not ok:
                    add(key, "telegram", name, False, why, toggle=False)
                    continue
                if why:
                    det.append(why)
            if kind == "images" and ch.get("originals", "reply") != "none":
                det.append(f"{n_img} PNG-оригинал{'а' if 1 < n_img < 5 else 'ов' if n_img >= 5 else ''} "
                           + ("в комментарии" if ch.get("originals") == "comments" else "ответом на пост"))
            add(key, "telegram", name, True, details=det)
            if key not in off:
                published_src.append((key, ch))
        g = tg["group"]
        if g.get("id"):
            topic = g.get("nsfw_topic") if mature else g.get("sfw_topic")
            group_has_topic = bool(topic)
            ttitle = (g.get("nsfw_topic_title") if mature else g.get("sfw_topic_title")) or (f"тема {topic}" if topic else "")
            name = f"Telegram · {g.get('title') or 'группа'}" + (f" → «{ttitle}»" if ttitle else "")
            want = "nsfw" if mature else "sfw"
            src = next((x for x in published_src if x[1].get("rating") == want), published_src[0] if published_src else None)
            if not topic:
                add("telegram:group", "telegram", name, False, f"тема для {'18+' if mature else 'SFW'} не указана", toggle=False)
            elif not src:
                add("telegram:group", "telegram", name, False, "не из чего пересылать — ни один канал не публикуется", toggle=False)
            else:
                add("telegram:group", "telegram", name, True,
                    details=[f"пересылка из «{src[1].get('title') or src[1]['id']}» без оригиналов"])
                dests[-1]["src"] = src[0]

    # Discord
    use("discord")
    dc = cfg["discord"]
    if dc["enabled"] and dc["webhooks"]:
        configured.append("discord")
        for i, w in enumerate(dc["webhooks"]):
            key = f"discord:{i}"
            name = f"Discord · {w.get('name') or 'вебхук ' + str(i + 1)}"
            if not _allowed(w.get("rating"), mature):
                add(key, "discord", name, False, _rating_reason(w.get("rating")), toggle=False)
            elif anim:
                ok, why = media_need("discord", int(dc.get("max_file_mb") or 10) * 1024 * 1024)
                if not ok:
                    add(key, "discord", name, False, why, toggle=False)
                else:
                    add(key, "discord", name, True, details=[what_anim + (" под спойлером" if mature and dc.get("blur_nsfw") else "")] + ([why] if why else []))
            else:
                add(key, "discord", name, True,
                    details=[f"{n_img} JPEG-превью" + (" под спойлером" if mature and dc.get("blur_nsfw") else "")])

    # ВКонтакте
    use("vk")
    vk = cfg["vk"]
    if vk["enabled"] and vk.get("group_id"):
        configured.append("vk")
        name = f"ВКонтакте · {vk.get('group_name') or 'группа ' + str(vk['group_id'])}"
        via_browser = vk.get("method") == "browser"
        if mature:
            add("vk", "vk", name, False, "ВК — только SFW", toggle=False)
        elif anim and via_browser and not vk.get("browser_ok"):
            add("vk", "vk", name, False, "не выполнен вход в браузере — «Настройки» → ВКонтакте", toggle=False)
        elif anim and via_browser:
            add("vk", "vk", name, True, details=[what_anim + (" (видеозаписью)" if kind == "video" else " (документом)") + " · через браузер"])
        elif anim and not vk.get("access_token") and not _vk_scope_ok(kind):
            add("vk", "vk", name, False, f"войдите во ВК заново — нужен доступ к {'видео' if kind == 'video' else 'документам (GIF)'}", toggle=False)
        elif anim and not (vk.get("access_token") or core_common.load_token("vk")):
            add("vk", "vk", name, False, "не выполнен вход — «Настройки» → ВКонтакте", toggle=False)
        elif anim:
            add("vk", "vk", name, True, details=[what_anim + (" (как видеозапись группы)" if kind == "video" else " (как документ — проигрывается в ленте)")])
        elif via_browser and not vk.get("browser_ok"):
            add("vk", "vk", name, False, "не выполнен вход в браузере — «Настройки» → ВКонтакте", toggle=False)
        elif not via_browser and not (vk.get("access_token") or core_common.load_token("vk")):
            add("vk", "vk", name, False, "не выполнен вход — «Настройки» → ВКонтакте", toggle=False)
        else:
            add("vk", "vk", name, True, details=[f"{n_img} JPEG-превью" + (" · через браузер" if via_browser else "")])

    # Experimental browser destinations: each subreddit has its own result/retry key.
    from app.publish import browser_targets as BT
    for platform in ('reddit', 'joyreactor', 'x'):
        use(platform)
        options = cfg[platform]
        if not options['enabled']:
            continue
        configured.append(platform)
        communities = [n for n, enabled in options['communities'].items() if enabled and BT.valid_community(n)] if platform == 'reddit' else ['']
        if not communities:
            add("reddit", "reddit", "Reddit", False, "выберите хотя бы одно сообщество в настройках Reddit", toggle=False)
        for community in communities:
            key = f'reddit:{community}' if community else platform
            name = f'Reddit · r/{community}' if community else ('X' if platform=='x' else 'JoyReactor')
            details, reason, flair, tags = [], '', '', []
            try:
                if not options.get('browser_ok'):
                    raise ValueError('не выполнен вход через браузер — откройте настройки площадки')
                if kind != 'images':
                    raise ValueError('пока поддерживаются только изображения')
                if n_img > (10 if platform == 'reddit' else 4 if platform=='x' else 1):
                    raise ValueError('Reddit: до 10 изображений; X: до 4; JoyReactor: пока одно изображение')
                ids = [f['id'] for f in files]
                if platform == 'reddit':
                    title = title_for(cfg, draft, platform)
                    if not title.strip() or len(title) > 300:
                        raise ValueError('заголовок Reddit должен содержать от 1 до 300 символов')
                    flair = BT.reddit_flair(cfg, draft, community, ids)
                    details = [f'flair: {flair or "без flair"}', 'NSFW' if mature else 'SFW']
                elif platform=='x':
                    if mature:raise ValueError('X: пока поддерживаются только SFW-публикации')
                    content='\n\n'.join(part for part in (title_for(cfg,draft,'x') if options.get('include_title',True) else '',signed_text(cfg,draft,'x')) if part)
                    length=BT.x_length(content)
                    if not content.strip() or length>280:raise ValueError(f'X: текст {length}/280 символов; сократите текст')
                    details=[f'{n_img} JPEG-превью',f'текст {length}/280', 'SFW']
                else:
                    tags = BT.joy_tags(cfg, draft, ids)
                    details = ['теги: ' + ', '.join(tags)]
                details.append('через браузер · экспериментально')
            except (ValueError, core_common.PlatformError) as error:
                reason = str(error)
            add(key, platform, name, not reason, reason, details, toggle=not reason)
            dests[-1].update(flair=flair, tags=tags)

    # Bluesky
    use("bluesky")
    from platforms import bluesky as BS, deviantart as DA
    bs = cfg["bluesky"]
    bs_sess = core_common.load_token("bluesky") or {}
    if bs.get("enabled") and bs_sess.get("accessJwt"):
        configured.append("bluesky")
        name = f"Bluesky · @{bs_sess.get('handle') or bs.get('handle')}"
        if not _allowed(bs.get("rating"), mature):
            add("bluesky", "bluesky", name, False, _rating_reason(bs.get("rating")), toggle=False)
        elif anim:
            dur = ainfo.get("duration") or 0
            ok, why = media_need("bluesky", BS.VIDEO_MAX_BYTES)
            if kind == "video" and dur > BS.VIDEO_MAX_SECONDS:
                add("bluesky", "bluesky", name, False, "видео длиннее 3 минут — Bluesky такое не принимает", toggle=False)
            elif not ok:
                add("bluesky", "bluesky", name, False, why, toggle=False)
            else:
                add("bluesky", "bluesky", name, True, details=[what_anim + (" · 18+" if mature else "")] + ([why] if why else []))
        else:
            det = [f"{min(n_img, BS.MAX_IMAGES)} JPEG-превью" + (" · пометка 18+" if mature else "")]
            if n_img > BS.MAX_IMAGES:
                det.append(f"ещё {n_img - BS.MAX_IMAGES} не влезут — у Bluesky до 4 картинок")
            if files and BS._graphemes(BS.build_text(signed_text(cfg, draft, "bluesky"), 10 ** 6)[0]) > BS.TEXT_LIMIT:
                det.append("текст обрежется до 300 символов")
            add("bluesky", "bluesky", name, True, details=det)

    # DeviantArt
    use("deviantart")
    da = cfg["deviantart"]
    from app.publish.da_access import requested
    da_tok = core_common.load_token("deviantart") or {}
    if da.get("enabled") and da_tok.get("access_token"):
        configured.append("deviantart")
        name = "DeviantArt · черновики Sta.sh" if requested(da) else f"DeviantArt · {da_tok.get('username') or 'аккаунт'}"
        if rating == "explicit":
            add("deviantart", "deviantart", name, False, "откровенное запрещено правилами DeviantArt", toggle=False)
        elif not _allowed(da.get("rating"), mature):
            add("deviantart", "deviantart", name, False, _rating_reason(da.get("rating")), toggle=False)
        elif kind == "video":
            add("deviantart", "deviantart", name, False, "DeviantArt не принимает видео", toggle=False)
        elif kind == "gif" and anim["size"] > DA.FILE_MAX_BYTES:
            add("deviantart", "deviantart", name, False, "GIF больше 30 МБ — DeviantArt не примет", toggle=False)
        else:
            n = len(files)
            what = "GIF" if kind == "gif" else (f"{n} работ{'а' if n == 1 else 'ы' if n < 5 else ''}" + (" PNG-оригиналами" if da.get("originals", True) else " JPEG-превью"))
            if requested(da):
                media = "JPEG-превью" if kind == "images" and da.get("premium_download") else "файлы работ"
                what = f"{n} · {media} в Sta.sh, публикация вручную"
            access = ""
            if da.get("premium_download") and da.get("premium_price_usd"):
                access += f" · цена вручную: {da['premium_price_usd']} USD"
            if da.get("subscriber_only") and da.get("subscriber_tiers"):
                access += " · тиры вручную: " + ", ".join(da["subscriber_tiers"])
            add("deviantart", "deviantart", name, True, details=[what + (" · Mature" if mature else "") + (" · отмечено как ИИ" if da.get("is_ai_generated", True) else "") + access])
            if requested(da):
                dests[-1]["stash_options"] = {field: da.get(field) for field in
                    ("premium_download", "subscriber_only", "premium_price_usd", "subscriber_tiers")}


    # Each booru is an independent target. Its tags are validated against its own database.
    for platform in B.PLATFORMS:
        with B.tag_context(platform):
            use(platform)
            e6 = cfg[platform]
            if e6.get("enabled") and e6.get("username") and e6.get("api_key"):
                configured.append(platform)
                name = f"{E6.name(e6)} · {e6['username']}"
                ok6, why6 = media_need(platform) if anim else (True, "")
                if platform in problems:
                    add(platform, platform, name, False, problems[platform], toggle=False)
                elif not ok6:
                    add(platform, platform, name, False, why6, toggle=False)
                elif files:
                    from app.publish import e6check
                    per = [e6_tags(cfg, draft, f["id"], platform) for f in files]
                    metas = B.fields(cfg, draft, platform).get("meta") or {}
                    checks = [e6check.check((B.fields(cfg, draft, platform).get("tags") or {}).get(f["id"]) or [],
                                            list(cfg[platform].get("constant_tags") or []) + (["animated"] if f["kind"] in ("gif", "video") else []),
                                            metas.get(f["id"]), rating) for f in files]
                    few = [f["name"] for f, t in zip(files, per) if len(t) < E6.MIN_TAGS]
                    need = []
                    legacy = "e6ai_meta" not in draft and "booru_posts" not in draft   # запланировано до появления проверки — как раньше
                    for f, c in zip(files, checks):
                        for b in ([] if legacy else e6check.blockers(c)):
                            label = b + (f" ({f['name']})" if len(files) > 1 else "")
                            if label not in need:
                                need.append(label)
                    if few and not need:
                        need.append(f"хотя бы {E6.MIN_TAGS} тега")
                    if need:
                        short = need if len(need) <= 4 else need[:4] + [f"ещё {len(need) - 4}"]
                        add(platform, platform, name, False, "нужно: " + ", ".join(short), need=need)
                        if platform not in off and not draft.get("_scheduled_run"):   # в запланированном — просто пропустим e6ai
                            errors.append(f"{E6.name(e6)}: теги не готовы — нужно: " + ", ".join(short) + f". Заполните форму тегов или выключите {E6.name(e6)} для этого поста")
                    else:
                        n = len(files)
                        add(platform, platform, name, True, details=[
                            (what_anim + (f" · {why6}" if why6 else " как есть") if anim else
                             f"{n} оригинал{'' if n == 1 else 'а' if n < 5 else 'ов'} без сжатия" + (", связаны как родитель/дети" if n > 1 else "")),
                            f"рейтинг {E6.RATING.get(rating, '?')}", f"тегов: {min(c['total'] for c in checks)}" + (f"–{max(c['total'] for c in checks)}" if n > 1 else "")])
                else:
                    add(platform, platform, name, True)

    missing = [n for k, n in (("telegram", "Telegram"), ("discord", "Discord"), ("vk", "ВКонтакте"), ("bluesky", "Bluesky"),
                              ("deviantart", "DeviantArt"), ("e6ai", "blep.art"), ("e621", "e621"), ("floofgens", "floofgens.net"), ("reddit", "Reddit"), ("joyreactor", "JoyReactor"), ("x", "X"))
               if k not in configured and cfg["modules"].get(k, True)]
    if not configured:
        errors.append("Ни одна площадка не настроена — откройте «Настройки» → «Публикация»")
    order = S.platform_order(cfg)   # площадки — в порядке, который выбрал пользователь (внутри площадки — как были)
    dests.sort(key=lambda d: order.index(d["platform"]) if d["platform"] in order else len(order))
    for d in dests:
        if d["can_toggle"] and d["platform"] in problems:
            d.update(will=False, reason=problems[d["platform"]], can_toggle=False, need=[])
    for d in dests:
        if d["key"] in uncertain:
            d.update(will=False, can_toggle=False, reason="возможно, опубликовано — проверьте площадку; повтор доступен на экране публикации после подтверждения")
        if d["key"] in done:
            d.update(will=False, off=False, can_toggle=False, need=[], done=True, reason="черновики уже подготовлены" if d.get("stash_options") else "уже опубликовано")
    will = [d for d in dests if d["will"]]
    if files and rating in S.RATINGS and configured and not will and not errors:
        errors.append("Новых мест нет — включите площадку, куда дослать пост" if done else
                      "Нет доступных получателей. Проверьте выбор площадок и ограничения поста.")
    # A group can become available when the same action re-enables its source channel.
    selectable = [d["key"] for d in dests if d["can_toggle"]]
    if (group_has_topic and "telegram:group" not in (done | uncertain)
            and "telegram:group" not in selectable and any(k.startswith("telegram:") for k in selectable)):
        selectable.append("telegram:group")
    return {"kind": _kind(all_files) if all_files else "images", "mature": mature, "rating": rating, "dests": dests, "errors": errors,
            "not_configured": missing, "configured": configured, "selectable": selectable, "notes": notes,
            "texts": {p: signed_text(cfg, draft, p) for p in tuple(p for p in S.PLATFORM_MODULES if p not in B.PLATFORMS)},
            # заголовок и язык текста каждой площадки: предпросмотр показывает ровно то, что уйдёт
            "titles": {p: title_for(cfg, draft, p) for p in S.PLATFORM_MODULES},
            "base_texts": {p: variant(cfg, draft, p)[1] for p in S.PLATFORM_MODULES},
            "langs": {p: variant(cfg, draft, p)[2] for p in S.PLATFORM_MODULES},
            "hashtags": HT.final(cfg, draft), "hashtags_suggested": HT.suggest(cfg, draft),
            "hashtags_on": bool(cfg["hashtags"].get("enabled", True))}


# --- публикация ----------------------------------------------------------------------

_state_lock = threading.Lock()
_state: dict = {}   # текущая/последняя публикация — её показывает экран «Публикация»


def state() -> dict | None:
    with _state_lock:
        return json.loads(json.dumps(_state)) if _state else None


def _set(key=None, *, journal_event=True, **kw):
    event = None
    with _state_lock:
        if key is None:
            _state.update(kw)
        else:
            for d in _state["dests"]:
                if d["key"] == key:
                    if journal_event and any(k in kw and kw[k] != d.get(k) for k in ("state", "message", "note")):
                        event = (_state.get("pub_id"), key, kw.get("state", d.get("state")),
                                 kw.get("message") or kw.get("note") or kw.get("state") or "")
                    if any(k in kw and kw[k] != d.get(k) for k in ("state", "message", "progress")):
                        d["activity_at"] = time.time()
                    d.update(kw)
    if event:
        try:
            from app.publish import journal
            journal.record(*event)
        except Exception:
            from app.applog import log
            log("публикация: не удалось записать этап в журнал")


def _save_pub():
    with db.tx() as c:
        with _state_lock:
            st = json.loads(json.dumps(_state))
        for d in st["dests"]:
            if d.get("state") == "running" and d["key"].startswith("telegram:") and d.get("message_ids"):
                # The post is confirmed even if the process stops while sending originals.
                d.update(state="done", outcome="sent", message="")
        if st.get("pub_id"):
            c.execute("UPDATE publications SET dests=? WHERE id=?", (json.dumps(st["dests"], ensure_ascii=False), st["pub_id"]))
            if st.get("extend_draft"):   # досылка: запоминаем черновик с новыми площадками
                c.execute("UPDATE publications SET draft=? WHERE id=?", (json.dumps(st["extend_draft"], ensure_ascii=False), st["pub_id"]))
        else:
            cur = c.execute("INSERT INTO publications (created, title, text, rating, files, dests, draft) VALUES (?,?,?,?,?,?,?)",
                            (st["created"], st["title"], st["text"], st["rating"],
                             json.dumps(st["files"], ensure_ascii=False), json.dumps(st["dests"], ensure_ascii=False),
                             json.dumps(st.get("draft") or {}, ensure_ascii=False)))
            with _state_lock:
                _state["pub_id"] = cur.lastrowid
            c.execute("INSERT INTO publication_events(pub_id,at,dest,state,message) VALUES (?,?,?,?,?)",
                      (cur.lastrowid, st["created"], "", "created", "Публикация создана"))
            sid = (st.get("draft") or {}).get("_schedule_id")
            if sid is not None:
                # Связь фиксируется до первой отправки: после падения процесса отсутствие
                # результата нельзя принять за гарантированный отказ и повторить пост.
                c.execute("UPDATE scheduled SET pub_id=? WHERE id=?", (cur.lastrowid, sid))


def _da_paid_checkpoint(key, items):
    # Persist each confirmed work before starting another file in the batch.
    _set(key, paid_confirmed=items,
         link=next((r['url'] for r in items.values() if r.get('url')), ''))
    _save_pub()


UNATTENDED_WAIT = 45 * 60   # публикация по расписанию без человека: повторы загрузки PNG не дольше 45 минут


NETFAIL = "Нет связи с api.telegram.org"
NETFAIL_TEXT = ("Публикация в Telegram не прошла: нет связи с api.telegram.org (проблема с соединением). "
                "Включите связь через MTProto или запас прокси в «Настройки» → «Дополнительно» → «Прокси и соединение».")


def net_failed(dests=None) -> bool:
    """Хоть одно место Telegram не опубликовано из-за недоступности api.telegram.org."""
    if dests is None:
        dests = (state() or {}).get("dests") or []
    return any(d.get("state") == "error" and NETFAIL in (d.get("message") or "") for d in dests)


def _notify_netfail():
    st = state() or {}
    if not net_failed(st.get("dests")):
        return
    try:
        from app.insights import news
        news._add(f"netfail:{st.get('pub_id')}", st.get("pub_id"), "telegram", "alert", NETFAIL_TEXT, level=3)
    except Exception:  # noqa: BLE001
        pass


def start(draft: dict, report) -> None:
    """Публикует черновик (запускается в фоне через Jobs)."""
    if draft.get("extend"):
        return extend(draft, report)
    p = plan(draft)
    if p["errors"]:
        raise PlatformError(p["errors"][0])
    files = _files(draft)
    dests = [dict(d, state="queued", message="", link="", note="") for d in p["dests"] if d["will"]]
    with _state_lock:
        _state.clear()
        _state.update({"pub_id": None, "created": datetime.now(timezone.utc).isoformat(timespec="seconds"),
                       "title": draft.get("title") or "", "text": draft.get("text") or "", "rating": draft["rating"],
                       "files": [{"id": f["id"], "name": f["name"], "kind": f["kind"]} for f in files],
                       "draft": draft, "dests": dests, "skipped": [d for d in p["dests"] if not d["will"]],
                       "running": True, "kind": p["kind"]})
    _save_pub()
    with _exclusive(state()["pub_id"]):
        _prepare_history(draft, files)
        _run(draft, report, only=None)


def _prepare_history(draft, files):
    try:   # постоянная миниатюра — история не зависит от того, где лежат файлы
        from app.publish import storage
        storage.make_pub_thumb(state()["pub_id"], files)
    except Exception:
        from app.applog import log
        log("публикация: не удалось сохранить миниатюру")
    try:   # запоминаем прогноз — через неделю сравним с тем, что вышло
        from app.insights import forecast as FC, post_stats
        post_stats.save_forecasts(state()["pub_id"], FC.for_draft(draft)["items"])
    except Exception:
        from app.applog import log
        log("публикация: не удалось сохранить прогноз")


def extend(draft: dict, report) -> None:
    """Дослать опубликованный пост на площадки, куда он не ушёл. Остаётся ОДНА публикация: в истории и календаре —
    одна запись, у которой просто прибавились места."""
    pub_id = int(draft["extend"])
    with _exclusive(pub_id):
        return _extend(draft, report, pub_id)


def _extend(draft, report, pub_id):
    row = _pub_row(pub_id)
    if not row:
        raise PlatformError("Публикация не найдена")
    draft = dict(draft, rating=row["rating"])   # рейтинг у поста один на всех площадках
    p = plan(draft)
    if p["errors"]:
        raise PlatformError(p["errors"][0])
    new = [dict(d, state="queued", message="", link="", note="") for d in p["dests"] if d["will"]]
    keys = {d["key"] for d in new}
    old = [d for d in B.destinations(row["dests"]) if d["key"] not in keys]   # прежние ошибки на этих местах заменятся
    clean = {k: v for k, v in draft.items() if k != "extend"}
    with _state_lock:
        _state.clear()
        _state.update({"pub_id": pub_id, "created": row["created"], "title": row["title"] or "", "text": row["text"] or "",
                       "rating": row["rating"], "files": json.loads(row["files"] or "[]"), "draft": clean, "extend_draft": clean,
                       "dests": old + new, "skipped": [d for d in p["dests"] if not d["will"] and not d.get("done")],
                       "running": True, "kind": p["kind"], "extended": True})
    _save_pub()
    _run(clean, report, only=keys)


def _posted_but_failed(key: str, err) -> bool:
    """Пост в канал Telegram уже вышел (есть message_ids), а упало что-то после — например, загрузка PNG при обрыве связи.
    Место НЕ считается ошибкой: повторная публикация дала бы дубль. Остаётся «дослать PNG»."""
    if not key.startswith("telegram:") or key == "telegram:group":
        return False
    st = state() or {}
    d = next((x for x in st.get("dests", []) if x["key"] == key), None)
    if not d or not d.get("message_ids"):
        return False
    _set(key, state="done", outcome="sent", message="", progress=1.0, originals_pending=True,
         note=mask_secrets(f"⚠ Пост вышел. Отправка PNG не подтверждена ({err}). Проверьте Telegram перед досылкой PNG."))
    return True


def _retry_originals(key, d, tg, ch, media, res, report, max_wait=None, progress=None) -> dict:
    """Пост вышел, а PNG не дошли (обрыв, прокси): пробуем снова, сколько потребуется (пауза 2…60 с).
    При отмене, неподтверждённой досылке или занятой сессии остаётся кнопка «Дослать PNG»."""
    originals, ids = media.get("originals") or [], media.get("original_ids") or []
    attempt, t0 = 0, time.time()
    last_note, same = "", 0
    if res.get("note"):
        _set(key, message=mask_secrets(res["note"]))
    while True:
        if max_wait and time.time() - t0 > max_wait:   # без человека (по расписанию) очередь не держим вечно: PNG остаются «к досылке»
            return dict(res, originals_failed=True, note=(res.get("note") or "") + " — повторы остановлены, PNG можно дослать кнопкой «Дослать PNG»")
        attempt += 1
        pause = min(60, 2 ** min(attempt, 6))
        for left in range(pause, 0, -1):   # report каждую секунду — через него приходит «Отмена»
            _set(key, message=f"обрыв при загрузке PNG — попытка {attempt + 1} через {left} с…",
                 journal_event=left == pause)
            report(message=f"{d['name']}: ждём перед повтором…")
            time.sleep(1)
        live = state() or {}
        evidence = delivery.saved(live.get("pub_id"), live.get("dests", [])).get(key, {})
        if evidence.get("verified"):
            return dict(res, originals_failed=False, note="Все оригиналы найдены. Досылка не нужна")
        if evidence.get("check", {}).get("matched"):
            return dict(res, originals_failed=True, note="Часть PNG уже найдена. Автоматический повтор остановлен.")
        report(message=f"{d['name']}: догружаю PNG…")
        _set(key, message=f"догружаю PNG-оригиналы (попытка {attempt + 1})…", progress=0.6)
        try:
            r = tg_bot.send_originals_only(tg, ch, originals, res["chat_id"], int(res["message_ids"][0]),
                                           lambda m, _k=key: _set(_k, message=m + "…"), ids, progress=progress)
        except Exception as e:  # noqa: BLE001
            r = {"ok": False, "note": mask_secrets(f"⚠ PNG не отправлены: {e}")}
        if r["ok"]:
            return dict(res, note=r["note"], originals_failed=False)
        note = mask_secrets(r["note"])
        res = dict(res, note=note)
        if r.get("stop_retry"):
            return dict(res, originals_failed=True)
        _set(key, note=note)
        same = same + 1 if (note == last_note and not tg_bot.is_network_error(note)) else 1
        last_note = note
        if same >= tg_bot.PERMANENT_AFTER:   # одна и та же не сетевая ошибка: Telegram отказывает, повтор не поможет
            return dict(res, originals_failed=True, note=note + " — это не обрыв связи, повторы остановлены; исправьте причину и нажмите «Дослать PNG»")


def _load_pub(pub_id: int) -> None:
    """Загружает опубликованный пост из истории в текущее состояние (после перезапуска программы)."""
    row = _pub_row(pub_id)
    if not row:
        raise PlatformError("Публикация не найдена")
    try:
        draft = json.loads(row.get("draft") or "null")
    except Exception:  # noqa: BLE001
        draft = None
    with _state_lock:
        _state.clear()
        _state.update({"pub_id": int(pub_id), "created": row["created"], "title": row["title"] or "", "text": row["text"] or "",
                       "rating": row["rating"], "files": json.loads(row["files"] or "[]"), "draft": draft or {},
                       "dests": B.destinations(row["dests"]), "skipped": [], "running": False, "kind": ""})


def cancel_destination(pub_id, key):
    """Cancel only the selected target of the current job, never a later publication."""
    with _state_lock:
        if not _state.get("running") or _state.get("pub_id") != pub_id:
            return False
        for d in _state["dests"]:
            if d["key"] != key:
                continue
            if d["state"] not in ("queued", "running") and not d.get("resending"):
                return False
            d["cancel_requested"] = True
            return True
    return False


class _TargetCancelled(Cancelled):
    pass


def _check_target(key):
    with _state_lock:
        if any(d["key"] == key and d.get("cancel_requested") for d in _state["dests"]):
            raise _TargetCancelled()


def _publication_lock(pub_id):
    from app.telegram.backend import SessionLock
    return SessionLock(data_dir() / f"publication-{int(pub_id)}.lock")


@contextmanager
def _exclusive(pub_id):
    if not pub_id:
        yield
        return
    lock = _publication_lock(pub_id)
    if not lock.try_acquire():
        raise PlatformError("Публикация ещё выполняется в другом окне или фоновом процессе")
    try:
        yield
    finally:
        lock.release()


def recover_interrupted():
    """Only recover abandoned sends. A separate worker can still own the publication."""
    for row in db.query("""SELECT id,dests FROM publications WHERE
                           EXISTS (SELECT 1 FROM json_each(CASE WHEN json_valid(dests) THEN dests ELSE '[]' END)
                           WHERE json_extract(value,'$.state') IN ('queued','running')
                              OR json_extract(value,'$.resending')=1)"""):
        lock = _publication_lock(row["id"])
        if not lock.try_acquire():
            continue
        try:
            dests = json.loads(row["dests"])
            for d in dests:
                if not isinstance(d, dict) or not d.get("key"):
                    continue
                if d.get("state") not in ("running", "queued") and not d.get("resending"):
                    continue
                d.pop("cancel_requested", None)
                d.pop("resending", None)
                if d.get("message_ids") and d["key"].startswith("telegram:"):
                    d.update(state="done", outcome="sent", message="")
                elif d["state"] == "queued" and d.get("attempt") and not (d.get("post_refs") or d.get("da_works")):
                    d.update(state="error", outcome="not_sent", message="Отправка прервана до запуска")
                else:
                    # Old builds did not always checkpoint before the first network request.
                    d.update(state="error", outcome="unknown", message="Отправка прервана. Проверьте площадку перед повтором.")
            with db.tx() as c:
                c.execute("UPDATE publications SET dests=? WHERE id=? AND dests=?",
                          (json.dumps(dests, ensure_ascii=False), row["id"], row["dests"]))
        finally:
            lock.release()


STALL_SECONDS = 60


def _watch_delivery(pub_id, stop):
    seen = {}
    while not stop.wait(2):
        st = state() or {}
        if st.get("pub_id") != pub_id or not st.get("running"):
            return
        for d in st.get("dests", []):
            at, key = d.get("activity_at"), d["key"]
            if not at or not (d["state"] == "running" or d.get("resending")):
                continue
            if time.time() - at < STALL_SECONDS or seen.get(key) == at:
                continue
            seen[key] = at
            try:
                delivery_status(pub_id, tg_bot.TG_SERVICE, key, automatic=True)
            except Exception:
                from app.applog import log
                log("Не удалось проверить задержавшуюся отправку")


@contextmanager
def _watching(pub_id):
    stop = threading.Event()
    if pub_id:
        threading.Thread(target=_watch_delivery, args=(pub_id, stop), daemon=True, name="check-stalled").start()
    try:
        yield
    finally:
        stop.set()


def _fingerprint(data):
    return [len(data), hashlib.sha256(data).hexdigest()]


def _legacy_originals(row):
    """Older releases saved no hashes. Never guess a subset from today's targeting rules."""
    draft = json.loads(row.get("draft") or "null") or {}
    if draft.get("multi"):
        return []
    files = draft.get("files") or json.loads(row.get("files") or "[]")
    ids = [f["id"] if isinstance(f, dict) else f for f in files]
    try:
        return [_fingerprint(load_original(uploads.path_of(uid), T.BOT_FILE_LIMIT).data) for uid in ids]
    except (OSError, ValueError, PlatformError):
        return []  # At least one of the originals has expired.


def delivery_status(pub_id, tg, key=None, automatic=False):
    """Read-only snapshot. Never load history into the running publisher or start a retry."""
    row = _pub_row(pub_id)
    if not row:
        raise PlatformError("Публикация не найдена")
    live = state() or {}
    active = live.get("pub_id") == pub_id and live.get("running")
    if automatic and not active:
        return None
    dests = live["dests"] if active else B.destinations(row["dests"])
    if key is not None:
        dests = [d for d in dests if d["key"] == key]
        if not dests:
            raise PlatformError("Получатель не найден")
    checked_at = time.time()
    items, posts = [], []
    legacy = None
    for d in dests:
        key = d["key"]
        item = {k: d[k] for k in ("key", "name", "state", "outcome", "originals_pending", "attempt") if k in d}
        items.append(item)
        if active and (d["state"] == "running" or (d.get("originals_pending") and d.get("message"))):
            item.update(sending=True, progress=d.get("progress", 0), message=mask_secrets(d.get("message") or ""),
                        activity_at=d.get("activity_at"))
        if key.startswith("telegram:") and d.get("message_ids") and d.get("chat_id"):
            item["receipt"] = True
            posts.append(d)

    other = [d for d in dests if not d["key"].startswith("telegram:") and d["state"] != "queued"
             and d.get("outcome") != "not_sent"]
    checks = delivery.check_many(other)
    if posts:
        try:
            configured = bool(tg and tg.keys())
            requests = []
            for d in posts:
                hashes = d.get("original_hashes")
                if configured and d.get("originals_pending") and not hashes:
                    if legacy is None:
                        legacy = _legacy_originals(row)
                    hashes = legacy
                requests.append(dict(key=d["key"], chat=int(d["chat_id"]), ids=d["message_ids"],
                                     text_id=d.get("edit_message_id"), bot=d.get("edit_bot_id"),
                                     mode=d.get("original_mode"), hashes=hashes or []))
            results = tg.verify_delivery(requests) if configured else None
        except Exception:
            # A failed check cannot invalidate a receipt or expose a network exception.
            results = {}
        for item in items:
            if item.get("receipt"):
                item["check"] = ({"error": "login"} if results is None else
                                 results.get(item["key"], {"error": "unavailable"}))
                if item.get("originals_pending") and legacy == [] and item["check"].get("post") and not item["check"].get("expected"):
                    item["check"]["error"] = "missing_originals"
    for item, dest in zip(items, dests):
        if item["key"] in checks:
            item["check"] = checks[item["key"]]
        if automatic and "check" not in item:
            item["check"] = {"error": "no_receipt"}
        if item.get("check"):
            delivery.save(pub_id, item["key"], dest.get("attempt", ""), checked_at, item["check"])
        if automatic:
            from app.publish import journal
            check = item.get("check", {})
            msg = "Автопроверка после минуты без изменений. "
            msg += ("Публикация найдена" if check.get("confirmed") or check.get("post")
                    else "Результат не подтверждён. Повтор не запускался")
            journal.record(pub_id, item["key"], "check", msg)
    receipts = delivery.saved(pub_id, dests)
    for item in items:
        if receipts.get(item["key"], {}).get("verified"):
            item["verified"] = True
    return {"pub_id": pub_id, "at": checked_at, "items": items}


def resend_originals(pub_id: int, report) -> None:
    """Дослать PNG-оригиналы к уже вышедшим постам Telegram. Новых постов не создаёт."""
    with _exclusive(pub_id), _watching(pub_id):
        _resend(pub_id, report)


def _resend(pub_id, report):
    _load_pub(pub_id)
    st = state()
    cfg = S.load()
    tg = cfg["telegram"]
    checks = delivery.saved(pub_id, st["dests"])
    todo = [d for d in st["dests"] if d.get("originals_pending") and d.get("message_ids")
            and not checks.get(d["key"], {}).get("verified")]
    if not todo:
        raise PlatformError("Досылать нечего — все PNG уже отправлены")
    draft = st.get("draft") or {}
    ids = [f["id"] if isinstance(f, dict) else f for f in (draft.get("files") or st.get("files") or [])]
    ids = select_ids(cfg, draft, ids, "telegram")   # в режиме «Умное таргетирование» PNG только тех файлов, что ушли в Telegram
    originals, oids, lost = [], [], []
    for uid in ids:
        try:
            originals.append(load_original(uploads.path_of(uid), T.BOT_FILE_LIMIT))
            oids.append(uid)
        except Exception:  # noqa: BLE001 — оригинал уже удалён (хранится неделю)
            lost.append(uid)
    if not originals:
        raise PlatformError("Файлы поста уже удалены (они хранятся неделю после публикации) — PNG придётся добавить вручную")
    from core import retry as network_retry
    _set(running=True)
    def poll():
        _check_target(key)
        report()

    network_retry.set_cancel_check(poll)
    try:
        for i, d in enumerate(todo):
            key = d["key"]
            _set(key, message="догружаю PNG-оригиналы…", progress=0.0, resending=True, cancel_requested=False)
            _save_pub()
            try:
                report(message=f"{d['name']}: PNG…", progress=i / len(todo))
                chs = tg["channels"]
                ch = chs[int(key.split(":")[1])]

                def png_progress(frac):
                    _set(key, progress=frac)
                    report(progress=(i + 0.99 * frac) / len(todo))

                res = tg_bot.send_originals_only(tg, ch, originals, d["chat_id"], int(d["message_ids"][0]),
                                                 lambda m, _k=key: _set(_k, message=m + "…"), oids, progress=png_progress)
            except _TargetCancelled:
                _set(key, message="", note="Досылка отменена. Проверьте Telegram перед досылкой PNG.")
                continue
            except Cancelled:
                _set(key, message="", note="Досылка отменена. Проверьте Telegram перед досылкой PNG.")
                raise
            except Exception as e:  # noqa: BLE001
                res = {"ok": False, "note": mask_secrets(f"⚠ PNG не отправлены: {e}")}
            finally:
                _set(key, resending=False, cancel_requested=False)
            if res["ok"]:
                note = res["note"] + (f" · {len(lost)} файл(ов) уже удалено, их PNG нет" if lost else "")
                _set(key, message="", originals_pending=False, note=note, progress=1.0)
            else:
                _set(key, message="", note=mask_secrets(res["note"]))
            _save_pub()
    finally:
        network_retry.set_cancel_check(None)
        _set(running=False)
        _save_pub()
    pending = sum(bool(d.get("originals_pending")) for d in state()["dests"])
    report(progress=1.0, message=f"PNG ещё не досланы: {pending}" if pending else "PNG досланы")


def needs_verification(dest: dict) -> bool:
    # Старые записи не содержат outcome: отсутствие доказательства отказа не делает повтор безопасным.
    return dest.get("state") == "error" and dest.get("outcome") != "not_sent"


def retry(report, confirm_unknown: bool = False, pub_id: int | None = None) -> None:
    pid = int(pub_id) if pub_id is not None else (state() or {}).get("pub_id")
    with _exclusive(pid):
        return _retry(report, confirm_unknown, pid)


def _retry(report, confirm_unknown, pub_id):
    if pub_id is not None:
        row = _pub_row(int(pub_id))
        if not row:
            raise PlatformError("Публикация не найдена")
        draft = json.loads(row.get("draft") or "null")
        if not isinstance(draft, dict):
            raise PlatformError("Черновик публикации не сохранён — автоматический повтор недоступен")
        dests = B.destinations(row["dests"])
        with _state_lock:
            _state.clear()
            _state.update(dict(row, pub_id=row["id"], draft=draft, dests=dests,
                               files=json.loads(row["files"] or "[]"), running=False, skipped=[]))
    st = state()
    if not st:
        raise PlatformError("Нечего повторять")
    for d in st["dests"]:   # пост уже вышел — повторять пост нельзя, только PNG
        if d["state"] == "error" and d.get("message_ids") and d["key"].startswith("telegram:") and d["key"] != "telegram:group":
            _set(d["key"], state="done", message="", originals_pending=True)
    st = state()
    checks = delivery.saved(pub_id, st["dests"])
    failed = [d["key"] for d in st["dests"] if d["state"] == "error"
              and not checks.get(d["key"], {}).get("verified") and (confirm_unknown or not needs_verification(d))]
    if not failed:
        if any(d["state"] == "error" and checks.get(d["key"], {}).get("verified") for d in st["dests"]):
            raise PlatformError("Публикация уже найдена. Повтор остановлен.")
        if any(d.get("originals_pending") for d in st["dests"]):
            with _watching(st["pub_id"]):
                return _resend(st["pub_id"], report)
        raise PlatformError("Нет мест для безопасного повтора. Проверьте площадки: возможно, пост уже опубликован.")
    for k in failed:
        if k in B.PLATFORMS:
            target = next(d for d in st["dests"] if d["key"] == k)
            refs = list(target.get("post_refs") or [])
            recovered = checks.get(k, {}).get("check", {}).get("recovered", {})
            while str(len(refs)) in recovered:
                pid = int(recovered[str(len(refs))])
                refs.append(dict(post_id=pid, url=f"{S.BOORU[k]}/posts/{pid}", duplicate=True,
                                 sent_at=st["created"]))
            _set(k, post_refs=refs)
        _set(k, state="queued", message="", note="", outcome=None, cancel_requested=False)
    _set(running=True)
    _run(st["draft"], report, only=set(failed))


def _run(draft, report, only):
    pid = (state() or {}).get("pub_id")
    with _watching(pid):
        _send(draft, report, only)


def _send(draft, report, only):
    from app.publish.templates import effective
    cfg = effective(S.load(), draft)
    st = state()
    mature = draft["rating"] != "sfw"
    all_files = _files(draft)

    def _sel(platform):
        """Файлы и их вид (images/gif/video) для площадки — с учётом меток версий («Умное таргетирование»)."""
        keep = set(select_ids(cfg, draft, [f["id"] for f in all_files], platform))
        fl = [f for f in all_files if f["id"] in keep]
        return fl, (_kind(fl) if fl else "images")
    todo = [d for d in st["dests"] if only is None or d["key"] in only]
    for dest in todo:
        _set(dest["key"], attempt=uuid.uuid4().hex)
    _save_pub()
    total = max(len(todo), 1)
    media_cache = {}

    media_lock = threading.Lock()

    def media_for(platform, log=lambda m: None):
        with media_lock:
            return _media_for(platform, log)

    def anim_file(platform, limit=None, log=lambda m: None):
        """GIF/видео для площадки: как есть или переделанный (только если иначе не примет)."""
        from app.publish import media as M
        f = _sel(platform)[0][0]
        info = uploads.probe_cached(f["path"]) if f["kind"] == "video" else {}
        if not M.need_for(platform, f, info, limit):
            return f["path"], f["kind"], info
        if platform in B.PLATFORMS:
            return M.to_webm(f["id"], f["path"], log), "video", info
        big = limit and f["size"] > limit
        out = M.to_mp4(f["id"], f["path"], limit if big else None, log)
        return out, "video", M.probe(out) or info

    def _media_for(platform, log):
        if platform in media_cache:
            return media_cache[platform]
        files, kind = _sel(platform)
        light = cfg["light"]
        if platform == "telegram" and kind != "images":
            lim = None if cfg["telegram"].get("transport") == "mtproto" else tg_bot.VIDEO_LIMIT
            path, k, info = anim_file("telegram", lim, log)
            m = {"kind": k, "file": path, "info": info, "name": Path(files[0]["name"]).stem + path.suffix}
        elif platform == "discord" and kind != "images":
            path, k, info = anim_file("discord", int(cfg["discord"].get("max_file_mb") or 10) * 1024 * 1024, log)
            m = [_Blob(Path(files[0]["name"]).stem + path.suffix, path.read_bytes(), "image/gif" if path.suffix.lower() == ".gif" else
                       "video/webm" if path.suffix.lower() == ".webm" else "video/mp4")]
        elif platform == "bluesky":
            from platforms import bluesky as BS
            m = [prep.get_light(f["id"], f["path"], light, max_bytes=BS.IMAGE_MAX_BYTES) for f in files[:BS.MAX_IMAGES]]
        elif platform == "x":
            m = [prep.get_light(f["id"], f["path"], light, max_bytes=5*1024*1024) for f in files]
        elif platform == "telegram":
            if kind == "images":
                m = {"kind": "images",
                     "photos": [prep.get_light(f["id"], f["path"], light, max_bytes=T.PHOTO_MAX_BYTES, max_sum=T.PHOTO_MAX_SUM) for f in files]}
                if any(ch.get("originals", "reply") != "none" for ch in cfg["telegram"]["channels"]):
                    m["originals"] = [load_original(f["path"], T.BOT_FILE_LIMIT) for f in files]
                    m["original_hashes"] = [_fingerprint(o.data) for o in m["originals"]]
                    m["original_ids"] = [f["id"] for f in files]   # по ним найдутся залитые заранее (MTProto)
            else:
                m = {"kind": kind, "file": files[0]["path"]}
        elif platform == "discord":
            mb = int(cfg["discord"].get("max_file_mb") or 10)
            m = [prep.get_light(f["id"], f["path"], light, max_bytes=mb * 1024 * 1024) for f in files]
        else:  # vk
            m = [prep.get_light(f["id"], f["path"], light, max_bytes=50 * 1024 * 1024, max_sum=14000) for f in files]
        media_cache[platform] = m
        return m

    overall_report = report

    def one(n, d):
            key = d["key"]

            def report(**kw):
                _check_target(key)
                overall_report(**kw)

            files, kind = _sel(d.get("platform") or key.split(":")[0])
            started = False
            booru_uploading = False

            def prog(frac, _key=key):
                frac = max(0.0, min(1.0, float(frac)))
                _set(_key, progress=frac)
                cur = state()["dests"]
                try:
                    if frac >= 1:
                        return  # Persist a successful submit even if cancellation just arrived.
                    report(progress=sum((1.0 if x["state"] in ("done", "error") else float(x.get("progress") or 0)) for x in cur if x["key"] in keys) / total)
                except Cancelled:   # прогресс зовут из потоков загрузки (asyncio): туда BaseException пускать нельзя
                    raise _Stop("отменено")

            def log(msg, _key=key):   # шаги публикации в Telegram → и текст, и примерный прогресс
                _set(_key, message=msg + "…")
                for word, frac in (("отправляю", 0.1), ("жду копию", 0.65), ("кладу PNG", 0.7)):
                    if msg.startswith(word):
                        prog(frac)
            from core import retry as _retry
            _retry.set_cancel_check(lambda: report())   # повторы загрузок внутри площадок останавливает «Отмена»
            try:
                report(message=f"{d['name']}…")   # здесь же останавливает «Отмена», пока место ещё не началось
                started = True
                _set(key, state="running", message="готовлю файлы…", progress=0.0, outcome="unknown")
                _save_pub()  # Crash after this point must never be treated as a queued, safe retry.
                if not files:
                    raise PlatformError("для этой площадки нет файлов с подходящей меткой версии")
                if kind == "mixed":
                    raise PlatformError("GIF и видео публикуются по одному, без картинок рядом")
                _check_target(key)
                if key.startswith("telegram:") and key != "telegram:group":
                    tg = cfg["telegram"]
                    ch = tg["channels"][int(key.split(":")[1])]
                    media = media_for("telegram", lambda m: _set(key, message=m + "…"))
                    originals_pending = bool(media.get("originals") and ch.get("originals", "reply") != "none")

                    def on_posted(out, _key=key):
                        _set(_key, link=out["link"], chat_id=out["chat_id"], message_ids=out["message_ids"],
                             **{k: v for k, v in out.items() if k.startswith("edit_")},
                             originals_pending=originals_pending,
                             original_mode=ch.get("originals", "reply") if originals_pending else None,
                             original_hashes=media.get("original_hashes") if originals_pending else None,
                             message="пост вышел, догружаю PNG-оригиналы…" if originals_pending else "пост вышел")
                        try:
                            _save_pub()
                        except Exception:
                            from app.applog import log as app_log
                            app_log("Telegram: не удалось сохранить подтверждение отправки")
                        finally:
                            posted[_key].set()
                    try:
                        res = tg_bot.publish_channel(tg, ch, media, signed_text(cfg, draft, "telegram"),
                                                     title_for(cfg, draft, "telegram"), mature, log, prog, on_posted)
                    except (Cancelled, _Stop, BotSessionBusy, PngUnconfirmed):
                        raise
                    except Exception as e:  # noqa: BLE001 — пост уже вышел, упали оригиналы: не ошибка, а «досылаем»
                        cur = next((x for x in state()["dests"] if x["key"] == key), {})
                        if not cur.get("message_ids"):
                            raise
                        res = {"link": cur["link"], "chat_id": cur["chat_id"], "message_ids": cur["message_ids"],
                               "note": mask_secrets(f"⚠ пост вышел, но PNG не отправлены: {e}"), "originals_failed": True}
                    if res.get("originals_failed"):
                        report()
                        res = _retry_originals(key, d, tg, ch, media, res, report,
                                               max_wait=UNATTENDED_WAIT if draft.get("_scheduled_run") else None,
                                               progress=lambda frac: prog(0.6 + 0.39 * frac))
                    _set(key, state="done", message="", link=res["link"], note=res["note"],
                         chat_id=res["chat_id"], message_ids=res["message_ids"],
                         **{k: v for k, v in res.items() if k.startswith("edit_")},
                         originals_pending=bool(res.get("originals_failed")))
                elif key == "telegram:group":
                    started = False
                    if d.get("src") in posted:   # ждём только сам пост в канале, не оригиналы
                        _set(key, message="жду пост в канале…")
                        until = time.monotonic() + 1800
                        while not posted[d["src"]].wait(0.25):
                            report()
                            if time.monotonic() >= until:
                                break
                    cur = state()
                    src = next((x for x in cur["dests"] if x["key"] == d.get("src")), None)
                    if not src or not src.get("message_ids"):
                        raise PlatformError("пост в канал-источник не вышел — пересылать нечего")
                    g = cfg["telegram"]["group"]
                    topic = g.get("nsfw_topic") if mature else g.get("sfw_topic")
                    _set(key, message="пересылаю…"); prog(0.5)
                    started = True
                    link = tg_bot.forward(cfg["telegram"], g["id"], int(topic), src["chat_id"], src["message_ids"])
                    _set(key, state="done", message="", link=link)
                elif key.startswith("discord:"):
                    dc = cfg["discord"]
                    w = dc["webhooks"][int(key.split(":")[1])]
                    post = core_common.Post(text=signed_text(cfg, draft, "discord"), title=title_for(cfg, draft, "discord"), mature=mature)
                    media = media_for("discord", lambda m: _set(key, message=m + "…"))
                    _set(key, message="отправляю…"); prog(0.3)
                    receipt = {}
                    D.post(dict(dc, webhook_urls=[w["url"]], _receipt=receipt), media, post)
                    _set(key, discord_receipt=receipt)
                    _set(key, state="done", message="", note="отправлено в канал")
                elif key in B.PLATFORMS:
                    e6 = dict(cfg[key])
                    if not e6.get("enabled") or not e6.get("username") or not e6.get("api_key"):
                        if not d.get("post_refs"):
                            _set(key, state="error", outcome="not_sent", message="Площадка выключена или не подключена")
                            raise _Done()
                        raise NotPublishedError(f"{E6.name(e6)}: площадка выключена или не подключена")
                    cur = state()
                    sources = B.sources_for(cfg, key, cur["dests"])
                    desc = ""
                    if e6.get("with_description", True):
                        e_title, t, _ = variant(cfg, draft, key)
                        desc = ((f"[b]{e_title}[/b]\n" if e_title else "") + t).strip()
                    parent, first, dup, recovered = None, None, 0, 0
                    post_refs = list(d.get("post_refs") or [])
                    ids = [f["id"] for f in files]
                    if post_refs and d.get("file_ids") != ids:
                        raise PlatformError("Состав файлов изменился. Проверьте уже опубликованные работы.")
                    _set(key, file_ids=ids)
                    hashes = dict(d.get("booru_hashes") or {})

                    def checkpoint_hash(digest):
                        hashes[str(i)] = digest
                        _set(key, booru_hashes=dict(hashes))
                        _save_pub()

                    e6["_on_digest"] = checkpoint_hash
                    for i, f in enumerate(files):
                        if i < len(post_refs):
                            parent = parent or post_refs[i]["post_id"]
                            first = first or post_refs[i]["url"]
                            continue
                        _set(key, message=f"загружаю оригинал {i + 1} из {len(files)}…")
                        tags6 = e6_tags(cfg, draft, f["id"], key)
                        if kind in ("gif", "video"):
                            path, _, _ = anim_file(key, log=lambda m: _set(key, message=m + "…"))
                            _set(key, message=f"загружаю на {E6.name(e6)}…")
                            try:
                                booru_uploading = True
                                res = E6.upload(e6, str(path), tags6, draft["rating"], sources, desc, parent, Path(f["name"]).stem + path.suffix)
                            except PlatformError as err:   # e6ai не принял формат — пробуем WebM
                                from app.publish import media as M
                                if not (E6.bad_format(str(err)) and path.suffix.lower() != ".webm" and M.ready()):
                                    raise
                                booru_uploading = False
                                path = M.to_webm(f["id"], f["path"], lambda m: _set(key, message=m + "…"))
                                _set(key, message=f"загружаю WebM на {E6.name(e6)}…")
                                booru_uploading = True
                                res = E6.upload(e6, str(path), tags6, draft["rating"], sources, desc, parent, Path(f["name"]).stem + ".webm")
                        else:
                            booru_uploading = True
                            res = E6.upload(e6, str(f["path"]), tags6, draft["rating"], sources, desc, parent)
                        if not res.get("duplicate"):   # через сутки сверим с правками модераторов
                            try:
                                from app.insights import e6learn
                                e6learn.record(state()["pub_id"], res["post_id"], tags6 if kind in ("gif", "video") else e6_tags(cfg, draft, f["id"], key),
                                               E6.history_site(e6))
                            except Exception:
                                from app.applog import log
                                log("e6ai: не удалось запомнить загрузку для сверки правок")
                        post_refs.append({'post_id':res['post_id'], 'url':res['url'], 'sent_at':datetime.now(timezone.utc).isoformat(), 'duplicate':bool(res.get('duplicate'))})
                        _set(key, post_refs=list(post_refs))
                        _save_pub()   # Keep confirmed remote IDs even if a later image fails.
                        booru_uploading = False
                        parent = parent or res["post_id"]
                        first = first or res["url"]
                        dup += res["duplicate"]
                        recovered += bool(res.get("recovered"))
                        if i + 1 < len(files):
                            report()
                            prog((i + 1) / len(files))
                    _set(key, state="done", message="", link=first or "",
                         note=(f"{len(files)} {'поста' if len(files) < 5 else 'постов'}, связаны как родитель/дети" if len(files) > 1 else "") + (f"; уже присутствуют на {E6.name(e6)}: {dup}" if dup else "") +
                              (f"; после обрыва найдены по хешу файла: {recovered}; проверьте теги, описание и родительский пост" if recovered else ""))
                elif key == "bluesky":
                    from platforms import bluesky as BS
                    bs = cfg["bluesky"]
                    text = signed_text(cfg, draft, "bluesky")
                    if title_for(cfg, draft, "bluesky") and bs.get("include_title", True):
                        text = f"{title_for(cfg, draft, 'bluesky')}\n\n{text}".strip()
                    alt = title_for(cfg, draft, "bluesky") if bs.get("alt_from_title", True) else ""
                    if kind == "images":
                        imgs = media_for("bluesky")
                        _set(key, message="загружаю картинки…"); prog(0.3)
                        alts = [(draft.get('alts') or {}).get(f['id']) or alt for f in files[:BS.MAX_IMAGES]]
                        res = BS.post(bs, text, draft["rating"], images=imgs, alt=alt, alts=alts, langs=bs.get("langs"))
                    else:
                        path, _, info = anim_file("bluesky", BS.VIDEO_MAX_BYTES, lambda m: _set(key, message=m + "…"))
                        _set(key, message="загружаю видео…"); prog(0.4)
                        res = BS.post(bs, text, draft["rating"], video={"data": path.read_bytes(), "width": info.get("width"),
                                                                       "height": info.get("height")}, alt=(draft.get('alts') or {}).get(files[0]['id']) or alt, langs=bs.get("langs"))
                    _set(key, state="done", message="", link=res["link"], uri=res["uri"],
                         note="Bluesky обрабатывает видео — в ленте оно появится через минуту" if kind != "images" else "")
                elif key == "deviantart":
                    from platforms import deviantart as DA
                    da = cfg["deviantart"]
                    from app.publish.da_access import requested
                    current = next(x for x in state()["dests"] if x["key"] == key)
                    if current.get("stash_options"):
                        da = dict(da, **current["stash_options"])
                    paid = requested(da)
                    if current.get("paid_confirmed"):
                        raise NotPublishedError("Часть работ уже опубликована старым способом. Проверьте DeviantArt перед новой отправкой")
                    if paid:
                        _set(key, stash_options={field: da.get(field) for field in
                             ("premium_download", "subscriber_only", "premium_price_usd", "subscriber_tiers")})
                        _save_pub()
                    up = []
                    for f in files:
                        if kind == "images" and (
                                (paid and da.get("premium_download")) or f["size"] > DA.FILE_MAX_BYTES
                                or (not paid and not da.get("originals", True))):
                            im = prep.get_light(f["id"], f["path"], cfg["light"], max_bytes=DA.FILE_MAX_BYTES)
                            up.append((Path(f["name"]).stem + ".jpg", im.data, im.mime))
                        else:
                            ext = Path(f["name"]).suffix.lower()
                            up.append((f["name"], Path(f["path"]).read_bytes(),
                                       {".png": "image/png", ".gif": "image/gif", ".webp": "image/webp"}.get(ext, "image/jpeg")))
                    tags = HT.final(cfg, draft) if da.get("tags_from", "hashtags") == "hashtags" else []
                    tags = [t for t in tags if t.lower() not in ("sfw", "nsfw")]
                    _set(key, message="загружаю на DeviantArt…"); prog(0.1)
                    def checkpoint(items):
                        _set(key, stash_drafts=items)
                        _save_pub()

                    ids = [f["id"] for f in files]
                    if (current.get("da_works") or current.get("stash_drafts")) and current.get("file_ids", ids) != ids:
                        raise PlatformError("Состав файлов изменился. Проверьте DeviantArt.")
                    _set(key, file_ids=ids)

                    def published(items):
                        _set(key, da_works=items, deviation_ids=[x["id"] for x in items.values() if x["id"]])
                        _save_pub()

                    kwargs = {"already": current.get("stash_drafts" if paid else "da_works", {}),
                              "confirmed": checkpoint if paid else published}
                    urls = DA.publish(da, up, title_for(cfg, draft, "deviantart"), signed_text(cfg, draft, "deviantart"), tags,
                                      draft["rating"], progress=prog, **kwargs)
                    if paid:
                        _set(key, state="done", outcome="prepared", message="", link="",
                             note="Черновики в Sta.sh. Проверьте рейтинг и настройки работы, задайте цену или тиры и опубликуйте вручную.")
                    else:
                        _set(key, state="done", message="", link=next((u["url"] for u in urls if u["url"]), ""),
                             deviation_ids=[u["id"] for u in urls if u["id"]],
                             note=f"Работ опубликовано: {len(urls)}" if len(urls) > 1 else "")

                elif key.startswith('reddit:') or key in ('joyreactor','x'):
                    from app.publish import social_web
                    from app.paths import sub
                    import tempfile
                    platform = d['platform']
                    with tempfile.TemporaryDirectory(prefix=platform + '-', dir=sub('tmp')) as folder:
                        paths = []
                        for i, image in enumerate(media_for(platform)):
                            path = Path(folder) / f'{i}.jpg'
                            path.write_bytes(image.data)
                            paths.append(str(path))
                        result = social_web.post(platform, paths, (title_for(cfg, draft, platform) if platform!='x' or cfg['x'].get('include_title',True) else ''), signed_text(cfg, draft, platform),
                                                 community=key.split(':', 1)[1] if platform == 'reddit' else 'FurAI',
                                                 flair=d.get('flair', ''), nsfw=draft['rating'] != 'sfw', tags=d.get('tags', []),
                                                 headless=not cfg[platform].get('show_window', True), progress=prog, log=log)
                    _set(key, state='done', outcome='sent', message='', link=result['link'], note=result.get('note', ''))
                elif key == "vk":
                    vk = cfg["vk"]
                    post = core_common.Post(text=signed_text(cfg, draft, "vk"), title=title_for(cfg, draft, "vk"), mature=False)
                    if kind in ("gif", "video") and vk.get("method") == "browser":
                        from app.publish import vk_web
                        text = post.text
                        if post.title and vk.get("include_title", True):
                            text = f"{post.title}\n\n{text}".strip()
                        res = vk_web.post(vk["group_id"], [str(files[0]["path"])], text, headless=not vk.get("show_window", True),
                                          progress=prog, log=lambda m: _set(key, message=m + "…"), kind=kind)
                        _set(key, state="done", message="", link=res.get("link", ""), note=res.get("note", ""))
                        raise _Done()
                    if kind in ("gif", "video"):
                        _set(key, message="загружаю " + ("видео" if kind == "video" else "GIF") + "…")
                        links = V.post_media(dict(vk), files[0]["path"], kind, post, progress=prog)
                        _set(key, state="done", message="", link=links[0] if links else "",
                             note="ВК ещё обрабатывает видео — в ленте оно появится через пару минут" if kind == "video" else "")
                        raise _Done()
                    media = media_for("vk")
                    if vk.get("method") == "browser":
                        from app.publish import vk_web
                        from app.paths import sub
                        paths = []
                        for i, m in enumerate(media):
                            fp = sub("tmp") / f"vk_{int(time.time())}_{i}.jpg"
                            fp.write_bytes(m.data)
                            paths.append(str(fp))
                        text = post.text
                        if post.title and vk.get("include_title", True):
                            text = f"{post.title}\n\n{text}".strip()
                        try:
                            res = vk_web.post(vk["group_id"], paths, text, headless=not vk.get("show_window", True),
                                              progress=prog, log=lambda m: _set(key, message=m + "…"))
                        finally:
                            for fp in paths:
                                try:
                                    os.remove(fp)
                                except OSError:
                                    pass
                        _set(key, state="done", message="", link=res.get("link", ""), note=res.get("note", ""))
                    else:
                        _set(key, message="загружаю фото…")
                        links = V.post(dict(vk), media, post, progress=prog)
                        _set(key, state="done", message="", link=links[0] if links else "")
            except _Done:
                _set(key, progress=1.0)
            except NotPublishedError as e:
                if not _posted_but_failed(key, e):
                    # Эти адаптеры создают одну запись на место. Для многошаговых
                    # площадок отказ последнего шага не исключает частичный успех.
                    safe = key.startswith(("telegram:", "discord:", "reddit:")) or key in ("bluesky", "joyreactor", "x") or (key=='deviantart' and bool(cfg['deviantart'].get('premium_download') or cfg['deviantart'].get('subscriber_only')))
                    _set(key, state="error", outcome="not_sent" if safe else "unknown", message=mask_secrets(str(e)))
            except (Cancelled, _Stop) as e:
                if not _posted_but_failed(key, "отменено"):
                    current = next(x for x in state()["dests"] if x["key"] == key)
                    if current.get("post_refs"):
                        _set(key, state="error", outcome="unknown", message="Отменено — часть файлов уже опубликована",
                             link=current.get("link") or current["post_refs"][0]["url"])
                    elif current.get("da_works"):
                        _set(key, state="error", outcome="unknown", message="Отменено — часть работ уже опубликована")
                    elif not started or isinstance(e, E6.UploadCancelled) or (key in B.PLATFORMS and not booru_uploading):
                        _set(key, state="error", outcome="not_sent", message="Отменено — не отправлено")
                    else:
                        _set(key, state="error", outcome="unknown", message="Отменено — результат отправки неизвестен")
            except (PlatformError, ValueError, OSError, RuntimeError) as e:
                if not _posted_but_failed(key, e):
                    _set(key, state="error", message=_friendly(key, mask_secrets(str(e))))
            except Exception as e:  # noqa: BLE001 — сеть и т.п.: не роняем остальные места
                if not _posted_but_failed(key, e):
                    _set(key, state="error", message=mask_secrets(f"{type(e).__name__}: {e}"))
            else:
                _set(key, progress=1.0)
            finally:
                _retry.set_cancel_check(None)
            current = next(x for x in state()["dests"] if x["key"] == key)
            if needs_verification(current) and not current.get("post_refs"):
                _set(key, note="⚠ Возможно, опубликовано. Проверьте площадку перед повтором.")
            _set(key, cancel_requested=False)
            if key in posted:
                posted[key].set()   # и при ошибке — чтобы пересылка в группу не ждала вечно
            _save_pub()

    # Режим «публиковать после загрузки оригиналов»: сначала PNG уходят на сервер Telegram, и только потом — всё остальное
    tgc = cfg["telegram"]
    if (tgc.get("originals_first") and tgc.get("transport") == "mtproto" and _sel("telegram")[1] == "images"
            and any(d["key"].startswith("telegram:") and d["key"] != "telegram:group" for d in todo)
            and any(c.get("originals", "reply") != "none" for c in tgc["channels"])):
        for d in todo:
            _set(d["key"], message="жду, пока загрузятся PNG-оригиналы…")
        try:
            med = media_for("telegram")
            report(message="Загружаю PNG-оригиналы в Telegram…")
            def on_preupload(f, msg):
                if not any(d["key"].startswith("telegram:") and d["key"] != "telegram:group"
                           and not d.get("cancel_requested") and d["state"] == "queued" for d in state()["dests"]):
                    raise PlatformError("Отправка в Telegram отменена до публикации")
                report(progress=0.5 * f, message=msg)

            tg_bot.wait_originals(tgc, med["originals"], med["original_ids"],
                                  UNATTENDED_WAIT if draft.get("_scheduled_run") else None, on_preupload)
        except PlatformError as e:   # без оригиналов пост в Telegram не выходит; остальные площадки идут как обычно
            for d in list(todo):
                if d["key"].startswith("telegram:"):
                    _set(d["key"], state="error", outcome="not_sent", message=mask_secrets(str(e)))
                    todo.remove(d)
            _save_pub()
        except Cancelled:
            for d in todo:
                _set(d["key"], state="error", outcome="not_sent", message="Отменено — не отправлено")
            _set(running=False)
            _save_pub()
            raise
        for d in todo:
            _set(d["key"], message="")

    # Booru sources need the public post URL, not completion of its PNG replies.
    from concurrent.futures import ThreadPoolExecutor, wait
    keys = {d["key"] for d in todo}
    posted = {d["key"]: threading.Event() for d in todo if d["key"].startswith("telegram:") and d["key"] != "telegram:group"}
    first_wave = [(n, d) for n, d in enumerate(todo) if d["key"] not in B.PLATFORMS]
    last = [(n, d) for n, d in enumerate(todo) if d["key"] in B.PLATFORMS]

    def after_sources(n, d, earlier):
        # Only depend on earlier sites to avoid cycles when two boards cite each other.
        options = cfg[d["key"]]
        selected = options.get("source_platforms") or {}
        if options.get("with_sources", True):
            for source, future in earlier.items():
                platform = source.split(":")[0]
                if source == "telegram:group" or platform == "discord" or not selected.get(platform, True):
                    continue
                while not future.done():
                    try:
                        _check_target(d["key"])
                        overall_report()
                    except Cancelled:
                        return one(n, d)  # Normalise cancellation with the other targets.
                    if source in posted:
                        if posted[source].wait(.2):
                            break
                    else:
                        wait([future], timeout=.2)
        one(n, d)

    with ThreadPoolExecutor(max_workers=max(1, len(todo)), thread_name_prefix="publish") as ex:
        futures = {d["key"]: ex.submit(one, n, d) for n, d in first_wave}
        for n, d in last:
            futures[d["key"]] = ex.submit(after_sources, n, d, dict(futures))
        for future in futures.values():
            future.result()
    _set(running=False)
    _save_pub()
    st = state()
    prepared = sum(d.get("outcome") == "prepared" for d in st["dests"])
    ok = sum(d["state"] == "done" and d.get("outcome") != "prepared" for d in st["dests"])
    bad = sum(1 for d in st["dests"] if d["state"] == "error")
    _notify_netfail()
    report(progress=1.0, message=f"опубликовано: {ok}" + (f", подготовлено: {prepared}" if prepared else "") + (f", ошибок: {bad}" if bad else "") + (" — нет связи с api.telegram.org" if net_failed(st["dests"]) else ""))


class _Stop(Exception):
    """Отмена, пришедшая изнутри загрузки (обычное исключение — asyncio его переживает)."""


class _Done(Exception):
    """Место отработало раньше конца своей ветки."""


class _Blob:
    def __init__(self, name, data, mime):
        self.name, self.data, self.mime = name, data, mime


def _friendly(key: str, msg: str) -> str:
    if key == "vk" and ("scope" in msg or "no access to call this method" in msg):
        return ("У ключа ВК нет разрешения на фото и стену. В кабинете VK ID откройте ваше приложение → «Доступы» и включите "
                "«Фотографии», «Стена» и «Сообщества». Потом в Crosspost: «Настройки» → ВКонтакте → «Выйти» и войдите заново.")
    if key.startswith("telegram") and "Нет связи с api.telegram.org" in msg:
        return msg + " — переключите связь с Telegram на MTProto в «Настройках» (как у Telegram Desktop)."
    if key.startswith("discord:"):
        if "HTTP 404" in msg:
            return "Вебхук не найден — его удалили в Discord. Создайте новый и замените в «Настройках»."
        if "HTTP 413" in msg or "Request entity too large" in msg:
            return "Файл слишком большой для этого сервера Discord — уменьшите лимит размера в «Настройках»."
        if "HTTP 403" in msg:
            return "Discord отказал в доступе: проверьте, что вебхук не отключён и у него есть права на канал."
    return msg


def history(limit: int = 50) -> list[dict]:
    rows = db.query("SELECT * FROM publications ORDER BY id DESC LIMIT ?", (limit,))
    checks = {}
    for entry in db.query("SELECT * FROM publication_checks WHERE pub_id IN (SELECT id FROM publications ORDER BY id DESC LIMIT ?)", (limit,)):
        checks.setdefault(entry["pub_id"], {})[(entry["dest"], entry["attempt"])] = entry
    for r in rows:
        r["files"] = json.loads(r["files"] or "[]")
        r["dests"] = B.destinations(r["dests"])
        for d in r["dests"]:
            entry = checks.get(r["id"], {}).get((d["key"], d.get("attempt", "")))
            if entry:
                r.setdefault("checks", {})[d["key"]] = delivery.unpack(entry)
                if entry["verified"]:
                    d["verified"] = True
        r.pop("draft", None)
    return rows


def _history_matches(dests, state):
    errors = [d for d in dests if d.get("state") == "error" and not d.get("verified")]
    sent = [d for d in dests if (d.get("state") == "done" or d.get("verified")) and d.get("outcome") != "prepared"]
    pending = any(d.get("originals_pending") and not d.get("verified") for d in sent)
    if state == "unknown":
        return any(d.get("outcome") != "not_sent" for d in errors)
    if state == "error":
        return bool(errors)
    if state == "partial":
        return pending or bool(sent and errors)
    return bool(sent) and len(sent) == len(dests) and not pending


def search_history(q='', platform='', state='', date_from='', date_to='', offset=0, limit=30):
    from datetime import timedelta
    limit, offset = max(1, min(int(limit), 100)), max(0, int(offset))
    where, args = [], []
    if q.strip():
        where.append("instr(casefold(COALESCE(title,'') || ' ' || COALESCE(text,'') || ' ' || COALESCE(files,'') || ' ' || "
                     "COALESCE(json_extract(CASE WHEN json_valid(draft) THEN draft ELSE '{}' END,'$.hashtags'),'') || ' ' || "
                     "COALESCE(json_extract(CASE WHEN json_valid(draft) THEN draft ELSE '{}' END,'$.e6ai_tags'),'') || ' ' || "
                     "COALESCE(json_extract(CASE WHEN json_valid(draft) THEN draft ELSE '{}' END,'$.platform_texts'),'')), ?) > 0")
        args.append(q.strip().lstrip('#').casefold())
    if platform and platform not in S.PLATFORM_MODULES:
        raise ValueError('Неизвестная площадка')
    if state and state not in ('done', 'error', 'unknown', 'partial'):
        raise ValueError('Неизвестный результат отправки')
    for value, op, upper in ((date_from, '>=', False), (date_to, '<', True)):
        if value:
            try:
                dt = datetime.fromisoformat(value)
                if upper:
                    dt += timedelta(days=1)
                value = dt.astimezone(timezone.utc).isoformat(timespec='seconds')
            except (ValueError, TypeError):
                raise ValueError('Неверная дата фильтра')
            where.append('created ' + op + ' ?')
            args.append(value)
    clause = ' WHERE ' + ' AND '.join(where) if where else ''
    from app.insights import calendar
    raw = {r["id"]: r for r in history(limit=1000000)}
    candidates = {r["id"] for r in db.query('SELECT id FROM publications' + clause, args)} if where else raw.keys()
    works = calendar.month(datetime.now().strftime("%Y-%m"), all_history=True)
    grouped = []
    for work in sorted((it for day in works["days"].values() for it in day), key=lambda it: -it["ts"]):
        ids = work.get("pub_ids") or []
        imported_matches = any(
            not member.get("pub_id")
            and (not q.strip() or q.strip().casefold() in member["text"].casefold())
            and (not platform or member["platform"] in (platform, {"bluesky":"bsky", "deviantart":"da"}.get(platform)))
            and (not date_from or member["day"] >= date_from[:10])
            and (not date_to or member["day"] <= date_to[:10])
            for member in work.get("search_members", [])
        )
        # A merged row has one outcome across all recipients on the selected
        # platform, even when the search text matches only one of its posts.
        scoped = [(pid, d) for pid in ids for d in raw.get(pid, {}).get("dests", [])
                  if not platform or (d.get("platform") or d["key"].split(":")[0]) == platform]
        local_matches = any(pid in candidates for pid, _ in scoped) if platform else any(pid in candidates for pid in ids)
        if not local_matches and not imported_matches:
            continue
        if state:
            outcomes = [d for _, d in scoped]
            if imported_matches:
                outcomes.append({"state": "done"})
            if not _history_matches(outcomes, state):
                continue
        if ids:
            latest_id = max(ids, key=lambda pid: (raw.get(pid, {}).get("created", ""), pid))
            source = raw.get(latest_id, {})
            row = dict(source, id=latest_id, merge_ids=ids, atoms=work["atoms"])
            row["dests"] = [dict(d, source_pub_id=pid) for pid in ids for d in raw.get(pid, {}).get("dests", [])]
            row["files"] = [f for pid in ids for f in raw.get(pid, {}).get("files", [])]
        else:
            row = dict(id=work["key"], title=work["text"], text=work["text"], rating=work.get("rating"),
                       created=datetime.fromtimestamp(work["ts"], timezone.utc).isoformat(), files=[], dests=[], atoms=work["atoms"])
        row["work"] = work
        row["preview"] = work.get("preview")
        grouped.append(row)
    total = len(grouped)
    rows = grouped[offset:offset + limit]
    return dict(items=rows, total=total, offset=offset, limit=limit,
                next_offset=offset + len(rows) if offset + len(rows) < total else None)
