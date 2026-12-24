"""Read-only destination probes. A missing or inaccessible post is never proof of failure."""
import json
import re
from concurrent.futures import ThreadPoolExecutor, wait
from urllib.parse import urlsplit

import requests

from app import db
from app.publish import booru, settings
from core.common import load_token

_POOL = ThreadPoolExecutor(max_workers=5, thread_name_prefix="delivery")
_BROWSER = ThreadPoolExecutor(max_workers=1, thread_name_prefix="delivery-web")


def _get(url, **kw):
    response = requests.get(url, timeout=(4, 8), allow_redirects=False, **kw)
    if response.status_code != 200:
        raise ValueError("unavailable")
    return response.json()


def _count(n, total):
    return {"found": n, "total": total, "confirmed": bool(total and n == total)}


def _discord(cfg, d):
    saved = d.get("discord_receipt")
    if not saved:
        return {"error": "no_receipt"}
    for hook in cfg.get("webhooks", []):
        url = urlsplit(hook.get("url", ""))
        match = re.fullmatch(r"/api(?:/v\d+)?/webhooks/(\d+)/([\w.-]+)/?", url.path)
        if not match or url.scheme != "https" or url.hostname not in ("discord.com", "discordapp.com",
                                                                       "canary.discord.com", "ptb.discord.com"):
            continue
        if match[1] != saved["webhook"] or not saved["id"].isdigit():
            continue
        msg = _get(f"https://discord.com/api/v10/webhooks/{match[1]}/{match[2]}/messages/{saved['id']}")
        if any(str(msg.get(field)) != saved[key] for field, key in
               (("id", "id"), ("webhook_id", "webhook"), ("channel_id", "channel"))):
            return _count(0, 1)
        actual = {str(a["id"]) for a in msg.get("attachments", [])}
        wanted = set(saved["attachments"])
        ok = len(wanted) == saved["expected"] and wanted <= actual
        return dict(_count(int(ok), 1), attachments=len(wanted & actual), expected_files=saved["expected"])
    return {"error": "access"}


def _booru(site, cfg, d):
    from app.publish import e6ai
    base = settings.BOORU[site]
    if e6ai.base(cfg) != base:
        return {"error": "access"}
    refs = d.get("post_refs") or []
    if not refs and d.get("link", "").startswith(base + "/posts/"):
        refs = [{"post_id": d["link"].split("/")[-1]}]
    hashes = d.get("booru_hashes") or {}
    # Legacy interrupted albums do not say how many files were expected.
    partial = d.get("state") != "done" and not d.get("file_ids")
    total = len(d.get("file_ids") or []) or len(refs)
    if not total:
        return {"error": "no_receipt"}
    auth = (cfg["username"], cfg["api_key"]) if cfg.get("username") and cfg.get("api_key") else None
    found, recovered = set(), {}
    # Never report the same remote post as proof for two different files.
    for i in range(total):
        digest = hashes.get(str(i))
        try:
            if i < len(refs):
                pid = int(refs[i]["post_id"])
                data = _get(f"{base}/posts/{pid}.json", headers=e6ai._ua(cfg), auth=auth)
                post = data.get("post", data)
                if post.get("id") != pid or (post.get("flags") or {}).get("deleted"):
                    continue
                if digest and (post.get("file") or {}).get("md5") != digest:
                    continue
            elif digest and auth:
                hit = e6ai._find_uploaded_file(cfg, digest)
                if not hit:
                    continue
                pid = hit["post_id"]
                if pid not in found:
                    recovered[str(i)] = pid
            else:
                continue
            found.add(pid)
        except (ValueError, requests.RequestException):
            continue
    result = dict(_count(len(found), total), recovered=recovered)
    if partial:
        result["confirmed"] = False
    return result


def _browser(site, link):
    """Open only known permalink forms. Require matching post DOM, not a 200/login page."""
    from app.publish import browser
    url = urlsplit(link)
    if url.scheme != "https" or url.username or url.password or url.port:
        return False
    domains, pattern, selector = {
        "vk": ({"vk.com", "vk.ru"}, r"/wall(-?\d+_\d+)", '#post{0}, [data-post-id="{0}"]'),
        "reddit": ({"reddit.com", "www.reddit.com"}, r"/r/\w+/comments/([a-z0-9]+)(?:/[^/?#]*)?/?",
                   'shreddit-post[id="t3_{0}"]:not([removed]), #thing_t3_{0}:not(.deleted)'),
        "joyreactor": ({"joyreactor.cc", "reactor.cc"}, r"/post/(\d+)/?", '#postContainer{0}, #post{0}'),
        "x": ({"x.com", "twitter.com"}, r"/\w{1,15}/status/(\d+)/?",
              'article[data-testid="tweet"] a[href$="/status/{0}"] time'),
    }[site]
    target = re.fullmatch(pattern, url.path, re.I)
    if url.hostname not in domains or not target:
        return False
    with browser.session(platform=site, headless=True, wait=1) as (_, page):
        page.goto(f"https://{url.hostname}{url.path}", wait_until="domcontentloaded", timeout=12000)
        page.locator(selector.format(target[1])).first.wait_for(state="visible", timeout=5000)
        current = urlsplit(page.url)
        match = re.fullmatch(pattern, current.path, re.I)
        return bool(current.scheme == "https" and current.hostname in domains and match and match[1] == target[1])


def probe(cfg, d):
    site = d["key"].split(":")[0]
    if not cfg.get("modules", {}).get(site, True):
        return {"error": "disabled"}
    if d.get("outcome") == "prepared" or d.get("stash_options"):
        return {"error": "draft"}
    if site in booru.PLATFORMS:
        return _booru(site, cfg[site], d)
    if site == "discord":
        return _discord(cfg[site], d)
    if site == "bluesky" and d.get("uri"):
        uri = d["uri"]
        data = _get("https://public.api.bsky.app/xrpc/app.bsky.feed.getPosts", params={"uris": uri})
        return _count(int(any(p.get("uri") == uri for p in data.get("posts", []))), 1)
    if site == "deviantart" and d.get("deviation_ids"):
        from platforms import deviantart as da
        ids = d["deviation_ids"]
        data = _get(f"{da.API}/deviation/metadata", params=[("deviationids[]", i) for i in ids],
                    headers={"Authorization": f"Bearer {da._token(cfg[site])}"})
        actual = {str(m.get("deviationid", "")).lower() for m in data.get("metadata", []) if not m.get("is_deleted")}
        return _count(len(actual & {i.lower() for i in ids}), len(d.get("file_ids") or ids))
    link = d.get("link")
    if site == "vk" and link and cfg["vk"].get("method") != "browser":
        from platforms import vk
        match = re.fullmatch(r"https://vk\.(?:com|ru)/wall(-?\d+)_(\d+)", link)
        if match:
            token = cfg["vk"].get("access_token") or (load_token("vk") or {}).get("access_token")
            if not token:
                return {"error": "access"}
            rows = _get(vk.API + "wall.getById", params={"posts": "_".join(match.groups()), "v": vk.V},
                        headers={"Authorization": f"Bearer {token}"}).get("response", [])
            if isinstance(rows, dict):
                rows = rows.get("items", [])
            return _count(int(any(str(r.get("owner_id")) == match[1] and str(r.get("id")) == match[2]
                                  and not r.get("is_deleted") for r in rows)), 1)
    if link and site in ("vk", "x", "joyreactor", "reddit"):
        return _count(int(_browser(site, link)), 1)
    return {"error": "no_receipt"}


def check_many(dests):
    if not dests:
        return {}
    cfg = settings.load()
    futures = {}
    for d in dests:
        site = d["key"].split(":")[0]
        browser = site in ("joyreactor", "reddit", "x") or (site == "vk" and cfg["vk"].get("method") == "browser")
        futures[d["key"]] = (_BROWSER if browser else _POOL).submit(probe, cfg, d)
    done, _ = wait(futures.values(), timeout=25)
    results = {}
    for key, future in futures.items():
        if future not in done:
            future.cancel()
            results[key] = {"error": "timeout"}
            continue
        try:
            results[key] = future.result()
        except Exception:
            results[key] = {"error": "unavailable"}
    return results


def save(pub_id, key, attempt, checked, result):
    # Keep positive evidence even when a later read fails. Never store tokens or raw responses.
    proof = result.get("confirmed") or (result.get("post") and result.get("expected")
                                        and result.get("matched") == result.get("expected"))
    with db.tx() as c:
        if key in booru.PLATFORMS:
            previous = c.execute("SELECT result FROM publication_checks WHERE pub_id=? AND dest=? AND attempt=?",
                                 (pub_id, key, attempt)).fetchone()
            if previous:
                known = json.loads(previous["result"]).get("recovered", {})
                if known:
                    result = dict(result, recovered={**known, **result.get("recovered", {})})
        c.execute("""INSERT INTO publication_checks(pub_id,dest,attempt,at,result,verified)
                     VALUES (?,?,?,?,?,?) ON CONFLICT(pub_id,dest,attempt) DO UPDATE SET
                     at=excluded.at,result=excluded.result,verified=max(verified,excluded.verified)
                     WHERE excluded.at>=at OR (excluded.verified=1 AND verified=0)""",
                  (pub_id, key, attempt, checked, json.dumps(result), int(bool(proof))))


def unpack(row):
    return {"at": row["at"], "check": json.loads(row["result"]), "verified": bool(row["verified"])}


def saved(pub_id, dests):
    if not pub_id:
        return {}
    attempts = {d["key"]: d.get("attempt", "") for d in dests}
    return {r["dest"]: unpack(r)
            for r in db.query("SELECT * FROM publication_checks WHERE pub_id=?", (pub_id,))
            if attempts.get(r["dest"]) == r["attempt"]}
