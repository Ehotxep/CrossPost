"""Локальный HTTP-сервер: отдаёт интерфейс и принимает вызовы API.

Слушает только 127.0.0.1. Каждый запуск получает случайный токен: без него API не ответит,
поэтому посторонние сайты в браузере не смогут дёрнуть приложение.
"""
import html
import json
import mimetypes
import time

mimetypes.add_type("font/woff", ".woff")
import secrets
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from app import __version__, web_assets

WEB = Path(__file__).resolve().parent / "web"


def make_server(api, port: int = 0):
    token = secrets.token_urlsafe(24)

    MAX_JSON = 64 * 1024 * 1024   # тело вызова API (черновики, списки id) — килобайты; больше — ошибка клиента, не повод читать всё в память

    class Handler(BaseHTTPRequestHandler):
        timeout = 600   # соединение, из которого ничего не приходит 10 минут, закрываем — иначе поток висит вечно

        def log_message(self, *args):
            pass

        def _send(self, code, body: bytes, ctype="application/json; charset=utf-8"):
            self.send_response(code)
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)

        def _send_file(self, f, ctype):
            """Файл с поддержкой Range — без неё <video> не умеет перематывать."""
            size = f.stat().st_size
            start, end, code = 0, size - 1, 200
            rng = self.headers.get("Range") or ""
            if rng.startswith("bytes="):
                a, _, b = rng[6:].partition("-")
                try:
                    if a:
                        start = int(a)
                        end = int(b) if b else size - 1
                    else:
                        start = max(0, size - int(b))
                    end = min(end, size - 1)
                    code = 206
                except ValueError:
                    start, end, code = 0, size - 1, 200
            if start > end or start >= size:
                self.send_response(416)
                self.send_header("Content-Range", f"bytes */{size}")
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            self.send_response(code)
            self.send_header("Content-Type", ctype)
            self.send_header("Accept-Ranges", "bytes")
            self.send_header("Content-Length", str(end - start + 1))
            if code == 206:
                self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            try:
                with open(f, "rb") as fh:
                    fh.seek(start)
                    left = end - start + 1
                    while left > 0:
                        chunk = fh.read(min(left, 1 << 20))
                        if not chunk:
                            break
                        self.wfile.write(chunk)
                        left -= len(chunk)
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                pass   # окно перемотало или закрыло видео на полпути

        def _host_ok(self):
            """Принимаем только обращения по 127.0.0.1 / localhost: чужой сайт с подменой DNS не должен достать до страницы с токеном."""
            import re as _re
            if _re.fullmatch(r"(127\.0\.0\.1|localhost)(:\d+)?", self.headers.get("Host") or ""):
                return True
            self._send(403, b'{"ok":false,"error":"forbidden host"}')
            return False

        def do_GET(self):
            if not self._host_ok():
                return
            path = self.path.split("?", 1)[0]
            if path.startswith('/backup/'):
                from urllib.parse import parse_qs, urlsplit
                if parse_qs(urlsplit(self.path).query).get('t', [''])[0] != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                try:
                    from app import backups
                    return self._send_file(backups.archive_path(path[len('/backup/'):]), 'application/zip')
                except (ValueError, OSError):
                    return self._send(404, b'{"ok":false,"error":"not found"}')
            if path in ("/", "/index.html"):
                page, missing = web_assets.read_page(WEB)
                if missing:
                    from app import applog
                    detail = "\n".join(f"app/web/{name}" for name in missing)
                    applog.log(f"Отсутствуют файлы интерфейса:\n{detail}", exc=False)
                    page = f"""<!doctype html>
<html lang="ru">
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>CrossPost</title>
<main role="alert">
<h1>Не удалось загрузить интерфейс</h1>
<p>CrossPost {html.escape(__version__)}. Отсутствуют файлы:</p>
<pre>{html.escape(detail)}</pre>
<p>Если ошибка повторяется, пришлите этот текст. При восстановлении приложения сохраните папку данных.</p>
<form method="get"><button>Перезагрузить интерфейс</button></form>
</main>
</html>"""
                else:
                    from app import ui_state
                    page = web_assets.ASSET_URL.sub(
                        lambda match: match[0][:-1] + f'?v={__version__}"', page)
                    page = page.replace("__TOKEN__", token).replace("__UI_STATE__", ui_state.inline_js())
                return self._send(200, page.encode("utf-8"), "text/html; charset=utf-8")
            if path.startswith("/media/"):  # превью постов; токен в адресе, т.к. <img> не шлёт заголовки
                from urllib.parse import parse_qs, urlsplit
                from app.paths import sub
                if parse_qs(urlsplit(self.path).query).get("t", [""])[0] != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                base = sub("previews").resolve()
                f = (base / path[len("/media/"):]).resolve()
                if base in f.parents and f.is_file():
                    return self._send(200, f.read_bytes(), "image/jpeg")
                return self._send(404, b'{"ok":false,"error":"not found"}')
            if path.startswith("/bdebug/"):  # снимки экрана браузерной публикации
                from urllib.parse import parse_qs, urlsplit
                from app.paths import sub
                if parse_qs(urlsplit(self.path).query).get("t", [""])[0] != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                base = sub("browser_debug").resolve()
                f = (base / path[len("/bdebug/"):]).resolve()
                if base in f.parents and f.is_file() and f.suffix == ".png":
                    return self._send(200, f.read_bytes(), "image/png")
                return self._send(404, b'{"ok":false,"error":"not found"}')
            if path.startswith("/pbig/"):  # крупное превью публикации
                from urllib.parse import parse_qs, urlsplit
                if parse_qs(urlsplit(self.path).query).get("t", [""])[0] != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                try:
                    from app.publish import storage
                    return self._send(200, storage.big_for(int(path[len("/pbig/"):])).read_bytes(), "image/jpeg")
                except Exception:
                    return self._send(404, b'{"ok":false,"error":"not found"}')
            if path.startswith(("/pthumb/", "/mthumb/")):  # постоянная миниатюра публикации / уменьшенное превью поста
                from urllib.parse import parse_qs, urlsplit
                from app.paths import sub
                if parse_qs(urlsplit(self.path).query).get("t", [""])[0] != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                name = path[len("/pthumb/"):]
                try:
                    if path.startswith("/pthumb/"):
                        from app.publish import storage
                        f = storage.thumb_for(int(name))
                    else:
                        base = sub("previews").resolve()
                        src = (base / name).resolve()
                        if base not in src.parents or not src.is_file():
                            raise FileNotFoundError
                        f = sub("previews", "_s") / src.name
                        if not f.exists():
                            from app.publish import storage
                            storage._thumb_from(src, f, 300)
                    return self._send(200, f.read_bytes(), "image/jpeg")
                except Exception:
                    return self._send(404, b'{"ok":false,"error":"not found"}')
            if path.startswith("/ubig/"):  # крупный просмотр файла нового поста
                from urllib.parse import parse_qs, urlsplit
                if parse_qs(urlsplit(self.path).query).get("t", [""])[0] != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                try:
                    from app.publish import uploads
                    return self._send(200, uploads.big(path[len("/ubig/"):]), "image/jpeg")
                except Exception:
                    return self._send(404, b'{"ok":false,"error":"not found"}')
            if path.startswith("/uthumb/"):  # миниатюра файла нового поста
                from urllib.parse import parse_qs, urlsplit
                if parse_qs(urlsplit(self.path).query).get("t", [""])[0] != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                try:
                    from app.publish import uploads
                    return self._send(200, uploads.thumb(path[len("/uthumb/"):]), "image/jpeg")
                except Exception:
                    return self._send(404, b'{"ok":false,"error":"not found"}')
            if path.startswith("/uloop/"):   # просмотр петли из окна правки
                from urllib.parse import parse_qs, urlsplit
                if parse_qs(urlsplit(self.path).query).get("t", [""])[0] != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                try:
                    from app.publish import uploads
                    from app.paths import sub
                    uid = path[len("/uloop/"):]
                    uploads.path_of(uid)
                    return self._send_file(sub("uploads") / f"{uid}.looprev.webm", "video/webm")
                except Exception:
                    return self._send(404, b'{"ok":false,"error":"not found"}')
            if path.startswith(("/uvideo/", "/ustrip/")):   # видео для окна правки (с перемоткой) и лента кадров
                from urllib.parse import parse_qs, urlsplit
                if parse_qs(urlsplit(self.path).query).get("t", [""])[0] != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                try:
                    from app.publish import media, uploads
                    from app.paths import sub
                    uid = path.split("/", 2)[2]
                    src = uploads.path_of(uid)
                    if path.startswith("/ustrip/"):
                        return self._send(200, (sub("uploads") / f"{uid}.strip.jpg").read_bytes(), "image/jpeg")
                    f = media.preview(uid, src)
                    return self._send_file(f, mimetypes.guess_type(f.name)[0] or "video/mp4")
                except Exception:
                    return self._send(404, b'{"ok":false,"error":"not found"}')
            if path == "/appicon.ico":   # значок для вкладки: свой, если выбран
                from app import icon
                return self._send(200, icon.active_ico().read_bytes(), "image/x-icon")
            if path.startswith("/static/"):
                f = (WEB / path[len("/static/"):]).resolve()
                if WEB in f.parents and f.is_file():
                    ctype = {".js": "text/javascript", ".css": "text/css", ".html": "text/html"}.get(f.suffix.lower()) or mimetypes.guess_type(f.name)[0] or "application/octet-stream"
                    if ctype.startswith("text/") or ctype.endswith("javascript"):
                        ctype += "; charset=utf-8"
                    return self._send(200, f.read_bytes(), ctype)
            self._send(404, b'{"ok":false,"error":"not found"}')

        def do_POST(self):
            if not self._host_ok():
                return
            if self.path == '/backup-upload':
                if self.headers.get('X-Token') != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                try:
                    from app import backups
                    if backups.pending():
                        raise ValueError('Перезапустите приложение для завершения восстановления')
                    result = backups.receive(self.rfile, int(self.headers.get('Content-Length') or 0))
                    body = {'ok': True, 'result': result}
                except Exception as e:
                    from app.jobs import mask_secrets
                    body = {'ok': False, 'error': mask_secrets(str(e))}
                return self._send(200, json.dumps(body, ensure_ascii=False).encode('utf-8'))
            if self.path.startswith("/upload"):   # файл для нового поста: тело запроса — сами байты
                from urllib.parse import parse_qs, unquote, urlsplit
                if self.headers.get("X-Token") != token:
                    return self._send(403, b'{"ok":false,"error":"forbidden"}')
                try:
                    from app import backups
                    if backups.pending():
                        raise ValueError('Перезапустите приложение для завершения восстановления')
                    from app.publish import uploads
                    name = unquote(parse_qs(urlsplit(self.path).query).get("name", ["file"])[0])
                    length = int(self.headers.get("Content-Length") or 0)
                    if length <= 0:
                        raise ValueError("пустой файл")
                    info = uploads.save_stream(name, self.rfile, length)
                    body = json.dumps({"ok": True, "result": info}, ensure_ascii=False)
                except Exception as e:
                    body = json.dumps({"ok": False, "error": str(e) or type(e).__name__}, ensure_ascii=False)
                return self._send(200, body.encode("utf-8"))
            if not self.path.startswith("/api/"):
                return self._send(404, b'{"ok":false,"error":"not found"}')
            if self.headers.get("X-Token") != token:
                return self._send(403, b'{"ok":false,"error":"forbidden"}')
            name = self.path[len("/api/"):].split("?", 1)[0]
            try:
                length = int(self.headers.get("Content-Length") or 0)
                if length < 0 or length > MAX_JSON:
                    raise ValueError("слишком большой запрос")
                args = json.loads(self.rfile.read(length) or b"{}") if length else {}
                from app import diagnostics
                started = time.perf_counter()
                succeeded = False
                try:
                    result = api.call(name, args)
                    succeeded = True
                finally:
                    if not name.startswith('_') and name != 'call' and callable(getattr(api, name, None)):
                        diagnostics.record('server_api', name, (time.perf_counter()-started)*1000,
                                           succeeded, self.headers.get('X-Perf-ID'))
                from app.cache import clean
                started = time.perf_counter()
                body = json.dumps({"ok": True, "result": clean(result)}, ensure_ascii=False, default=str)
                diagnostics.record('serialize', name, (time.perf_counter()-started)*1000,
                                   request_id=self.headers.get('X-Perf-ID'))
                self._send(200, body.encode("utf-8"))
            except Exception as e:
                from app.jobs import mask_secrets
                body = json.dumps({"ok": False, "error": mask_secrets(str(e) or type(e).__name__)}, ensure_ascii=False)
                self._send(200, body.encode("utf-8"))

    server = ThreadingHTTPServer(("127.0.0.1", port), Handler)
    server.daemon_threads = True
    server.cp_token = token   # для второго запуска: «разверни окно» (app.instance)
    return server, token


def serve_in_background(api, port: int = 0):
    server, token = make_server(api, port)
    threading.Thread(target=server.serve_forever, daemon=True, name="http").start()
    host, port = server.server_address
    return server, f"http://{host}:{port}/"
