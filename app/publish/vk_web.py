"""ВКонтакте через браузер: запись на стене группы от вашего имени как админа (без API и бизнес-профиля).

Шаги как у человека: открыть группу → поле «Напишите что-нибудь» → текст → прикрепить фото →
дождаться загрузки → «Опубликовать» → взять ссылку на новую запись.
ВК иногда меняет вёрстку, поэтому на каждый шаг есть несколько вариантов поиска элемента,
а при неудаче сохраняется снимок экрана (папка browser_debug).
"""
import os
import re
import time

from core.retry import check_cancel
from app.publish import browser as B
from core.common import PlatformError

BASE = os.environ.get("CROSSPOST_VK_BASE", "https://vk.com")
LOGIN_COOKIES = ("remixsid", "remixnsid")


def _logged(ctx) -> bool:
    try:
        return any(c["name"] in LOGIN_COOKIES and c["value"] and c["value"] != "DELETED" for c in ctx.cookies())
    except Exception:
        return False


def login(report, timeout: int = 600) -> bool:
    """Открывает окно браузера и ждёт, пока вы войдёте во ВК (до 10 минут)."""
    with B.session(platform="vk", headless=False) as (ctx, page):
        page.goto(BASE + "/", wait_until="domcontentloaded")
        if _logged(ctx):
            B.save_cookies(ctx)
            report(progress=1.0, message="Вход уже выполнен")
            return True
        report(progress=0.3, message="Войдите во ВКонтакте в открывшемся окне браузера — после входа окно закроется само")
        deadline = time.time() + timeout
        while time.time() < deadline:
            try:
                if _logged(ctx):
                    time.sleep(2)   # дать сайту дописать куки
                    B.save_cookies(ctx)
                    report(progress=1.0, message="Вход выполнен")
                    return True
                if not ctx.pages:
                    raise PlatformError("Окно браузера закрыто до входа")
            except PlatformError:
                raise
            except Exception:
                raise PlatformError("Окно браузера закрыто до входа")
            time.sleep(1)
        raise PlatformError("Вход не завершён за 10 минут")


def check() -> bool:
    """Есть ли сохранённый вход (без открытия окна)."""
    with B.session(platform="vk", headless=True) as (ctx, page):
        return _logged(ctx)


def _group_url(group_id: str) -> str:
    g = str(group_id).strip()
    m = re.search(r"vk\.com/([\w.]+)", g)
    if m:
        g = m.group(1)
    if g.lstrip("-").isdigit():
        return f"{BASE}/club{g.lstrip('-')}"
    return f"{BASE}/{g}"


FIELD = [
    "#post_field",
    lambda p: p.get_by_role("textbox", name=re.compile(r"Напишите что-нибудь|Что у вас нового|Write something|What's new", re.I)),
    lambda p: p.get_by_text(re.compile(r"^\s*(Напишите что-нибудь|Что у вас нового\??|Write something|What's new\??)", re.I)),
    lambda p: p.get_by_role("button", name=re.compile(r"^\s*((Создать|Новая|Новый|Написать) (запись|пост)|Create post|New post)\s*$", re.I)),
    lambda p: p.get_by_text(re.compile(r"^\s*(Создать запись|Создать пост|Новая запись|Новый пост|Написать пост|Create post|New post)\s*$", re.I)),
    "[data-testid*='posting'] [contenteditable='true']",
    "[data-testid*='posting'], [data-testid*='create_post'], [data-testid*='post_create']",
    "[placeholder*='Напишите'], [placeholder*='нового']",
    "#page_block_submit_post, .submit_post_field, .post_field_wrap",
]
CREATE = [
    "[data-testid='group_publish_create_button']",
    lambda p: p.get_by_role("button", name=re.compile(r"^\s*[+＋]?\s*(Создать|Создать публикацию|Create|Create publication)\s*$", re.I)),
    lambda p: p.get_by_role("link", name=re.compile(r"^\s*[+＋]?\s*(Создать пост|Создать запись|Новый пост|Create post|New post)\s*$", re.I)),
] + FIELD

EDITOR = ["#post_field[contenteditable='true']", "[data-testid*='posting'] [contenteditable='true']",
          "[contenteditable='true'][role='textbox']", "[contenteditable='true']"]
PHOTO_BTN = [
    lambda p: p.get_by_role("button", name=re.compile(r"^\s*(Фото|Фотография|Photo|Фото/Видео|Фото и видео)\s*$", re.I)),
    "[aria-label='Фото'], [aria-label='Фотография'], [aria-label='Photo']",
    "[data-testid*='attach_photo'], [data-testid*='photo']",
    ".ms_item_photo",
    lambda p: p.get_by_text(re.compile(r"^\s*(Фото|Фотография)\s*$")),
]
UPLOAD_ITEM = [lambda p: p.get_by_text(re.compile(r"Загрузить (фото|с компьютера)|Upload (photo|from computer)", re.I))]
PUBLISH = [
    lambda p: p.get_by_role("button", name=re.compile(r"^\s*(Опубликовать( сейчас)?|Publish( now)?|Далее|Next)\s*$", re.I)),
    "#send_post",
    lambda p: p.get_by_text(re.compile(r"^\s*Опубликовать\s*$")),
]


VIDEO_BTN = [
    lambda p: p.get_by_role("button", name=re.compile(r"^\s*(Видео|Видеозапись|Video|Фото/Видео|Фото и видео)\s*$", re.I)),
    "[aria-label='Видео'], [aria-label='Видеозапись'], [aria-label='Video']",
    "[data-testid*='attach_video'], [data-testid*='video']",
    ".ms_item_video",
]
DOC_BTN = [
    lambda p: p.get_by_role("button", name=re.compile(r"^\s*(Документ|Файл|Document|File)\s*$", re.I)),
    "[aria-label='Документ'], [aria-label='Файл'], [aria-label='Document']",
    "[data-testid*='attach_doc'], [data-testid*='doc']",
    ".ms_item_doc",
]
MORE_BTN = [
    lambda p: p.get_by_role("button", name=re.compile(r"^\s*(Ещё|Еще|More)\s*$", re.I)),
    "[aria-label='Ещё'], [aria-label='Еще'], [aria-label='More']",
]
UPLOAD_ANY = [lambda p: p.get_by_text(re.compile(r"Загрузить (видео|файл|новый файл|документ|с компьютера)|Выбрать файл|"
                                                 r"Upload (video|file|new file|from computer)|Choose file", re.I))]
DIALOG = "[role='dialog'], [aria-modal='true']"
POST_LABEL = re.compile(r"^\s*(Пост|Запись|Новый пост|Новая запись|Post)\s*$", re.I)
MENU_POST = [
    lambda p: p.get_by_role("menuitem", name=POST_LABEL),
    lambda p: p.get_by_role("option", name=POST_LABEL),
    lambda p: p.locator("[role='menu'], [role='listbox'], [data-testid*='dropdown']").get_by_text(POST_LABEL),
]


class _NoDialog:
    """Пустая «область»: окна записи нет — значит, ничего не найдено (никаких поисков по всей странице,
    иначе можно попасть в поле комментария)."""
    def locator(self, *a, **k):
        raise LookupError("окно записи не открыто")

    get_by_role = get_by_text = locator


NO_DIALOG = _NoDialog()


def _scope(page):
    """Окно новой записи. Ищем ТОЛЬКО внутри него: на стене есть поля и кнопки комментариев,
    с которыми его нельзя путать."""
    d = page.locator(DIALOG)
    try:
        n = d.count()
    except Exception:
        return NO_DIALOG
    for i in range(n - 1, -1, -1):
        el = d.nth(i)
        try:
            if el.is_visible() and el.locator("[contenteditable='true']").count():
                return el
        except Exception:
            continue
    for i in range(n - 1, -1, -1):   # второй шаг окна («Далее» → настройки) — уже без поля текста
        el = d.nth(i)
        try:
            if el.is_visible() and el.get_by_role("button", name=re.compile(r"Опубликовать|Publish|Назад|Back|Редактировать|Запланировать", re.I)).count():
                return el
        except Exception:
            continue
    return NO_DIALOG


def _find_in(page, cands, timeout_ms: int = 8000):
    """Как first_visible, но сначала внутри окна редактора."""
    deadline = time.time() + timeout_ms / 1000
    while True:
        scope = _scope(page)
        for c in (cands if scope is not NO_DIALOG else []):
            try:
                loc = c(scope) if callable(c) else scope.locator(c)
                for i in range(min(loc.count(), 5)):
                    el = loc.nth(i)
                    if el.is_visible() and not el.evaluate("e => !!e.closest('[data-testid*=comment]')"):
                        return el
            except Exception:
                continue
        if time.time() > deadline:
            return None
        page.wait_for_timeout(300)


REMOVE_ATTACH = ("[aria-label*='Удалить' i], [aria-label*='Убрать' i], [aria-label*='Remove' i], [aria-label*='Delete' i], "
                 "[data-testid*='remove' i], [data-testid*='delete' i], "
                 "[class*='remove' i][role='button'], button[class*='remove' i], button[class*='delete' i], button[class*='dismiss' i]")


COMMENT_AREA = "[data-testid*='comment' i], [class*='comment' i], [id*='comment' i], [data-testid*='reply' i], [class*='reply' i]"
COMPOSER_BTN = re.compile(r"Опубликовать|Далее|Запланировать|Publish|Next|Schedule", re.I)


def _in_comments(el) -> bool:
    """Элемент — часть комментариев? При любой неясности считаем, что да: лучше не нажать, чем удалить чужое."""
    try:
        return bool(el.evaluate("(e, s) => !!e.closest(s)", COMMENT_AREA))
    except Exception:
        return True


def _composer_like(scope) -> bool:
    """Это точно окно новой записи (есть кнопка публикации), а не просмотр поста/фото с комментариями."""
    if scope is NO_DIALOG:
        return False
    try:
        return scope.get_by_role("button", name=COMPOSER_BTN).count() > 0
    except Exception:
        return False


def _clear_draft(page, editor):
    """ВК хранит черновик: при открытии окна там может остаться текст и фото прошлой попытки.
    Стираем текст и убираем прикреплённые фото, прежде чем вставлять своё."""
    # Всё, что стирает или убирает, — только внутри окна новой записи. Нет такого окна, или поле лежит среди
    # комментариев — ничего не трогаем (на стене группы стирать и «убирать» можно только чужое).
    scope0 = _scope(page)
    if not _composer_like(scope0) or _in_comments(editor):
        return
    try:
        editor.click()
        page.keyboard.press("Control+A")
        page.keyboard.press("Delete")
    except Exception:
        pass
    for _ in range(20):
        scope = _scope(page)
        if not _composer_like(scope):
            break
        btns = scope.locator(REMOVE_ATTACH)
        target = None
        for i in range(btns.count()):
            b = btns.nth(i)
            try:
                label = (b.get_attribute("aria-label") or "").lower()
                if b.is_visible() and "закрыть" not in label and "close" not in label and not _in_comments(b):
                    target = b
                    break
            except Exception:
                continue
        if target is None:
            break
        try:
            target.click()
            page.wait_for_timeout(400)
        except Exception:
            break


def _close_draft(page, editor):
    """После пробного прогона: стереть текст и закрыть окно, не публикуя."""
    try:
        back = _find_in(page, [lambda p: p.get_by_role("button", name=re.compile(r"^\s*(Назад|Back|Редактировать|Edit)\s*$", re.I))], 1000)
        if back and not _in_comments(back):
            back.click()
            page.wait_for_timeout(600)
        ed = _find_in(page, ["[contenteditable='true']"], 1500) or editor
        _clear_draft(page, ed)
    except Exception:
        pass
    # Закрываем окно записи по Escape. Если ВК спросит про черновик — отвечаем «не сохранять», но ТОЛЬКО внутри
    # окна с вопросом про черновик. Кнопки «Удалить»/«Закрыть» по всей странице не ищем: на стене группы это
    # могут быть комментарии и записи, их трогать нельзя.
    for _ in range(3):
        try:
            if _scope(page) is NO_DIALOG:
                break
            page.keyboard.press("Escape")
            page.wait_for_timeout(500)
            ask = page.locator("[role='dialog'], [role='alertdialog'], [aria-modal='true']").filter(
                has_text=re.compile(r"черновик|draft", re.I))
            for i in range(min(ask.count(), 3)):
                box = ask.nth(i)
                if not box.is_visible():
                    continue
                ok = box.get_by_role("button", name=re.compile(r"^\s*(Не сохранять|Удалить черновик|Discard|Don.t save)\s*$", re.I))
                if ok.count() and ok.first.is_visible():
                    ok.first.click()
                    page.wait_for_timeout(400)
                    break
        except Exception:
            break


def _dialog_editor(page):
    scope = _scope(page)
    if scope is NO_DIALOG or not _composer_like(scope):
        return None, None
    loc = scope.locator("[contenteditable='true']")
    for i in range(min(loc.count(), 5)):
        el = loc.nth(i)
        if el.is_visible() and not _in_comments(el):
            return el, scope
    return None, None


def _composer_control(page, candidates):
    """Use only an unambiguous visible control, never a comment or a wall post."""
    for candidate in candidates:
        try:
            loc = candidate(page) if callable(candidate) else page.locator(candidate)
            visible = []
            count = loc.count()
            if count > 30:
                continue
            for i in range(count):
                el = loc.nth(i)
                if (el.is_visible() and el.is_enabled() and not _in_comments(el)
                        and not el.evaluate("e => !!e.closest('article, [data-testid=post]')")):
                    visible.append(el)
            if len(visible) == 1:
                return visible[0]
        except Exception:
            continue
    return None



def _plain_post_menu(page):
    """VK's Create popup can consist of ordinary div/span rows, without ARIA.

    Recognise a bounded popup by its creation options, never by 'Пост' alone:
    the wall, navigation and post bodies also contain that word.
    """
    targets=page.get_by_text(POST_LABEL)
    visible=[]
    for i in range(min(targets.count(),40)):
        item=targets.nth(i)
        try:
            if not item.is_visible() or not item.is_enabled() or _in_comments(item):continue
            belongs=item.evaluate(r"""e=>{
              if(e.closest('article,[data-testid="post"],.post,.wall_item,[data-post-id]'))return false;
              const option=/^(Пост в канал|История|Клип|Трансляция|Статья|Post to channel|Story|Clip|Live|Live stream|Article)$/i;
              const text=x=>(x.innerText||x.textContent||'').trim().replace(/\s+/g,' ');
              for(let node=e.parentElement,depth=0;node&&depth<6;node=node.parentElement,depth++){
                if(node.matches('body,html,main,article,header'))break;
                const children=node.querySelectorAll('*');
                if(children.length>150)break;
                const labels=new Set([...children].filter(x=>x.getClientRects().length&&getComputedStyle(x).visibility!=='hidden').map(text));
                if([...labels].some(t=>/^[+＋]?\s*(Создать|Create)$/i.test(t)))break;
                if([...labels].filter(t=>option.test(t)).length>=2)return true;
              }
              return false;
            }""")
            if belongs:visible.append(item)
        except Exception:
            continue
    return (visible[0] if len(visible)==1 else None),bool(visible)

def _open_composer(page, timeout_ms: int = 30000, log=lambda message: None):
    """Open either the Create → Post menu or the direct editor; no networkidle wait."""
    deadline = time.monotonic() + timeout_ms / 1000
    next_create = next_choice = 0
    creates = choices = 0
    menu_seen = False
    while time.monotonic() < deadline:
        editor, scope = _dialog_editor(page)
        if editor is not None:
            return editor, scope
        item = _composer_control(page, MENU_POST)
        plain, popup_open = _plain_post_menu(page)
        if item is None:item=plain
        if popup_open and not menu_seen:
            log('меню «Создать» открыто; ищу пункт «Пост»')
            menu_seen=True
        if item is not None and choices < 3 and time.monotonic() >= next_choice:
            menu_seen = True
            try:
                item.click(timeout=min(1500, max(1, int((deadline-time.monotonic())*1000))))
                choices += 1
                log('выбран пункт «Пост»; ожидаю редактор')
                next_create = next_choice = time.monotonic() + 4
            except Exception:
                next_choice = time.monotonic() + .5
        elif item is None and not popup_open and creates < 3 and time.monotonic() >= next_create:
            button = _composer_control(page, CREATE)
            if button is not None:
                try:
                    button.click(timeout=min(1500, max(1, int((deadline-time.monotonic())*1000))))
                    creates += 1
                    next_create = time.monotonic() + 2
                except Exception:
                    next_create = time.monotonic() + .5
        page.wait_for_timeout(min(200, max(1, int((deadline-time.monotonic())*1000))))
    if not creates and not menu_seen:
        raise PlatformError("Не найдена однозначная кнопка создания поста ВК. Проверьте вход и права администратора; возможно, ВК изменил форму.")
    if menu_seen and not choices:
        raise PlatformError('Меню «Создать» ВК открыто, но пункт «Пост» не найден однозначно; редактор не открыт')
    raise PlatformError("Окно нового поста ВК не открылось" + (" после выбора «Пост»" if choices else " после нажатия кнопки создания"))


def _attach(page, files):
    """Прикрепить фото: сначала через скрытое поле файла, если оно есть, иначе через кнопку «Фото»."""
    scope = _scope(page)
    if scope is NO_DIALOG:
        raise PlatformError("окно записи закрылось до прикрепления фото")
    inp = scope.locator("input[type='file']")
    for i in range(inp.count()):
        acc = (inp.nth(i).get_attribute("accept") or "").lower()
        if "image" in acc or ".jpg" in acc or "jpeg" in acc:
            inp.nth(i).set_input_files(files)
            return
    btn = None
    for c in PHOTO_BTN:   # кнопку ищем внутри окна редактора — на странице есть ещё «фото» у комментариев
        try:
            loc = c(scope) if callable(c) else scope.locator(c)
            for i in range(min(loc.count(), 5)):
                el = loc.nth(i)
                if el.is_visible() and not el.evaluate("e => !!e.closest('[data-testid*=comment]')"):
                    btn = el
                    break
        except Exception:
            continue
        if btn is not None:
            break
    if not btn:
        raise PlatformError("не нашла кнопку «Фото» в окне новой записи")
    try:
        with page.expect_file_chooser(timeout=5000) as fc:
            btn.click()
        fc.value.set_files(files)
        return
    except Exception:
        pass
    item = B.first_visible(page, UPLOAD_ITEM, 5000)   # кнопка открыла меню — выбираем «Загрузить с компьютера»
    if not item:
        raise PlatformError("после кнопки «Фото» не появилось окно выбора файла")
    with page.expect_file_chooser(timeout=8000) as fc:
        item.click()
    fc.value.set_files(files)


def _find_btn(scope, cands):
    for c in cands:
        try:
            loc = c(scope) if callable(c) else scope.locator(c)
            for i in range(min(loc.count(), 5)):
                el = loc.nth(i)
                if el.is_visible() and not el.evaluate("e => !!e.closest('[data-testid*=comment]')"):
                    return el
        except Exception:
            continue
    return None


def _choose_file(page, btn, path: str):
    """Нажать кнопку и отдать файл: сразу окно выбора файла или меню/окно с «Загрузить…»."""
    try:
        with page.expect_file_chooser(timeout=5000) as fc:
            btn.click()
        fc.value.set_files([path])
        return
    except Exception:
        pass
    for _ in range(2):   # бывает окно со списком загруженного раньше и кнопкой «Загрузить новый»
        inp = page.locator(f"{DIALOG} input[type='file']")
        if inp.count():
            inp.last.set_input_files([path])
            return
        item = B.first_visible(page, UPLOAD_ANY, 5000)
        if not item:
            break
        try:
            with page.expect_file_chooser(timeout=6000) as fc:
                item.click()
            fc.value.set_files([path])
            return
        except Exception:
            page.wait_for_timeout(800)
    raise PlatformError("не появилось окно выбора файла")


def _attach_media(page, path: str, kind: str):
    """GIF — документом (ВК проигрывает его в ленте), видео — видеозаписью. Только кнопки окна новой записи."""
    scope = _scope(page)
    if scope is NO_DIALOG:
        raise PlatformError("окно записи закрылось до прикрепления файла")
    inp = scope.locator("input[type='file']")
    for i in range(inp.count()):   # поле, которое само принимает видео, — как у фото
        acc = (inp.nth(i).get_attribute("accept") or "").lower()
        if kind == "video" and ("video" in acc or ".mp4" in acc):
            inp.nth(i).set_input_files([path])
            return
        if kind == "gif" and ".gif" in acc and "image/*" not in acc:
            inp.nth(i).set_input_files([path])
            return
    btn = _find_btn(scope, VIDEO_BTN if kind == "video" else DOC_BTN)
    if not btn:   # «Документ»/«Видео» может прятаться в меню «Ещё»
        more = _find_btn(scope, MORE_BTN)
        if more:
            more.click()
            page.wait_for_timeout(600)
            btn = _find_btn(page, VIDEO_BTN if kind == "video" else DOC_BTN)
    if not btn:
        raise PlatformError(f"не нашла кнопку «{'Видео' if kind == 'video' else 'Документ'}» в окне новой записи")
    _choose_file(page, btn, path)


def _wait_media(page, kind: str, timeout: int):
    """Ждём, пока ВК загрузит видео/GIF: появится вложение и пропадут индикаторы загрузки."""
    deadline = time.time() + timeout
    seen = False
    while time.time() < deadline:
        scope = _scope(page)
        if scope is NO_DIALOG:
            raise PlatformError("окно записи закрылось во время загрузки")
        try:
            busy = scope.locator("[class*='progress' i]:visible, [class*='Spinner' i]:visible, [class*='loading' i]:visible, "
                                 "[class*='upload' i][class*='percent' i]:visible").count()
            att = scope.locator("video, [class*='video' i] img, [class*='doc' i], [class*='Attach' i] img, [class*='attach' i] img").count()
            seen = seen or busy > 0 or att > 0
            if att > 0 and busy == 0:
                page.wait_for_timeout(1200)
                return
        except Exception:
            pass
        page.wait_for_timeout(1000)
    raise PlatformError(("видео" if kind == "video" else "GIF") + f" не загрузил{'ось' if kind == 'video' else 'ся'} за {timeout // 60} мин")


def _wait_uploaded(page, n: int, timeout: int = 180, before: int = 0):
    """Ждём, пока фото загрузятся: в окне записи прибавится n картинок и пропадут индикаторы загрузки."""
    deadline = time.time() + timeout
    scope = _scope(page)
    if scope is not NO_DIALOG:
        while time.time() < deadline:
            try:
                imgs = scope.locator("img").count()
                busy = scope.locator("[class*='progress' i]:visible, [class*='Spinner' i]:visible, [class*='loading' i]:visible").count()
                if imgs >= before + n and busy == 0:
                    page.wait_for_timeout(800)
                    return
            except Exception:
                pass
            page.wait_for_timeout(500)
        raise PlatformError("фото не загрузились за 3 минуты")
    raise PlatformError("окно записи закрылось во время загрузки фото")





def post(group_id: str, files: list[str], text: str, dry_run: bool = False, headless: bool = False,
         progress=lambda f: None, log=lambda m: None, kind: str = "images") -> dict:
    sent = {"v": False}   # «Опубликовать» уже нажато: что бы ни случилось дальше, запись могла выйти — повторять вслепую нельзя
    with B.session(platform="vk", headless=headless) as (ctx, page):
        try:
            log("открываю группу")
            page.goto(_group_url(group_id), wait_until="domcontentloaded")
            if not _logged(ctx) or "/login" in page.url:
                raise PlatformError("в браузере не выполнен вход во ВК — «Настройки» → ВКонтакте → «Войти в браузере»")
            title = re.sub(r"\s*\|\s*(ВКонтакте|VK)\s*$", "", page.title() or "").strip()
            progress(0.1)
            log("открываю редактор новой записи")
            editor, scope = _open_composer(page, log=log)
            _clear_draft(page, editor)   # остатки прошлого черновика (ВК их сохраняет)
            editor.click()
            log("пишу текст")
            for i, line in enumerate((text or "").split("\n")):
                if i:
                    page.keyboard.press("Shift+Enter")
                if line:
                    page.keyboard.insert_text(line)
            progress(0.2)
            if files and kind in ("gif", "video"):
                log("загружаю " + ("видео" if kind == "video" else "GIF"))
                _attach_media(page, files[0], kind)
                _wait_media(page, kind, 1200 if kind == "video" else 300)
            elif files:
                log("загружаю фото")
                imgs_before = _scope(page).locator("img").count() if _scope(page) is not NO_DIALOG else 0
                _attach(page, files)
                _wait_uploaded(page, len(files), before=imgs_before)
            progress(0.75)
            if dry_run:
                shot = B.dump(page, "vk-dry")
                shot2 = ""
                nxt = _find_in(page, [lambda p: p.get_by_role("button", name=re.compile(r"^\s*(Далее|Next)\s*$", re.I))], 2000)
                if nxt:   # заглянем на второй шаг (настройки публикации), но «Опубликовать» не нажимаем
                    nxt.click()
                    page.wait_for_timeout(1500)
                    shot2 = B.dump(page, "vk-dry-step2")
                _close_draft(page, editor)
                return {"shot": shot, "shot2": shot2, "title": title}
            before = set(page.locator(f"a[href*='wall-{str(group_id).lstrip('-')}_']").evaluate_all("els => els.map(e => e.getAttribute('href'))")) \
                if str(group_id).lstrip("-").isdigit() else set()
            btn = _find_in(page, PUBLISH)
            if not btn:
                raise PlatformError("не нашла кнопку «Опубликовать»")
            log("публикую")
            check_cancel()
            first_label = (btn.inner_text() or "").strip().lower()
            btn.click()
            sent["v"] = not first_label.startswith("далее")
            page.wait_for_timeout(800)
            if first_label.startswith("далее"):   # бывает два шага: «Далее» → «Опубликовать»
                nxt = _find_in(page, PUBLISH[:1], 5000)
                if nxt:
                    check_cancel()
                    nxt.click()
                    sent["v"] = True
            progress(0.85)
            link = ""
            deadline = time.time() + 60   # если ВК спросит капчу — в окне браузера её можно ввести
            gid = str(group_id).lstrip("-")
            while time.time() < deadline and gid.isdigit():
                hrefs = page.locator(f"a[href*='wall-{gid}_']").evaluate_all("els => els.map(e => e.getAttribute('href'))")
                new = [h for h in hrefs if h not in before]
                if new:
                    m = re.search(r"wall-\d+_\d+", new[0])
                    link = f"{BASE}/{m.group(0)}" if m else ""
                    break
                page.wait_for_timeout(700)
            if not link:
                shot = B.dump(page, "vk-after")
                return {"link": "", "title": title, "note": f"запись, скорее всего, вышла, но ссылку найти не удалось (снимок {shot})"}
            B.save_cookies(ctx)
            return {"link": link, "title": title, "note": ""}
        except Exception as e:  # noqa: BLE001
            if sent["v"]:   # после нажатия «Опубликовать» ошибка не значит «не вышло»: не роняем место, а просим проверить стену
                try:
                    shot = B.dump(page, "vk-after-error")
                except Exception:  # noqa: BLE001
                    shot = ""
                return {"link": "", "title": locals().get("title", ""), "note": f"⚠ после нажатия «Опубликовать» связь с браузером прервалась "
                        f"({type(e).__name__}): запись, возможно, вышла — проверьте стену группы, второй раз не публикуйте"
                        + (f" (снимок экрана: {shot})" if shot else "")}
            shot = B.dump(page, "vk-error")
            what = str(e) if isinstance(e, PlatformError) else f"{type(e).__name__}: {str(e).splitlines()[0] if str(e) else ''}"
            raise PlatformError(f"ВК в браузере: {what}" + (f" (снимок экрана: {shot})" if shot else ""))
