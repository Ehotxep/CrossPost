"""Protocol used by the Windows queue to run the existing browser adapters."""
import json
import os
import re
import sys
import tempfile
from contextlib import contextmanager
from pathlib import Path
from urllib.parse import urlsplit


def event(kind, **values):
    print('CROSSPOST_BROWSER=' + json.dumps(dict(kind=kind, **values)), flush=True)


def main():
    request = json.loads(sys.stdin.readline())
    platform = request['platform']
    site = 'vk' if platform == 'vk-browser' else platform
    if site not in ('vk', 'reddit', 'joyreactor', 'x'):
        event('result', state='refused', message='Неизвестная площадка.')
        return
    from app.publish import browser, social_web, vk_web
    from core.common import NotPublishedError, PlatformError, PublicationUnknown

    # Browser diagnostics can include private page data. Use the queue journal instead.
    browser.dump = lambda *_args: ''
    target = request['target']
    login = request['action'] == 'login'
    armed = False
    clicked = False
    vk_confirmation = ''
    previous_vk_links = set()

    def command_boundary(page=None):
        nonlocal armed
        if armed:
            raise NotPublishedError('Повторный запуск отправки остановлен.')
        if page is not None and not vk_group(page):
            raise NotPublishedError('ВКонтакте: не подтверждена стена выбранного сообщества.')
        if page is not None:
            previous_vk_links.update(vk_links(page))
        event('commit')
        if sys.stdin.readline().strip() != 'commit':
            raise NotPublishedError('Очередь не подтвердила отправку.')
        armed = True

    def vk_group(page):
        url = urlsplit(page.url)
        if url.scheme != 'https' or url.hostname not in ('vk.com', 'vk.ru'):
            return False
        if url.path.rstrip('/') in (f'/club{target}', f'/public{target}', f'/event{target}'):
            return True
        return page.locator(f'main [data-owner-id="-{target}"], main[data-owner-id="-{target}"]').count() > 0

    def require_empty_vk(page, editor):
        if not vk_group(page):
            raise NotPublishedError('ВКонтакте: не подтверждена стена выбранного сообщества.')
        scope = vk_web._scope(page)
        if scope is vk_web.NO_DIALOG or vk_web._in_comments(editor):
            raise NotPublishedError('ВКонтакте: редактор новой записи не найден однозначно.')
        if editor.evaluate('el => String(el.value ?? el.innerText ?? "").trim()') or scope.locator(vk_web.REMOVE_ATTACH).filter(visible=True).count():
            raise NotPublishedError('В редакторе ВКонтакте уже есть черновик. Сохраните его или очистите вручную.')
        social_web._assert_empty_composer(scope, 'vk')

    def vk_links(page):
        notices = page.locator('[role="status"], [data-testid="post-success"], [data-testid="snackbar"]')
        confirmed = notices.filter(has_text=re.compile(r'Запись опубликована|Пост опубликован|Post published|Post was published', re.I))
        addresses = confirmed.locator('a[href]').evaluate_all('nodes => nodes.map(node => node.href)')
        verified = set()
        for address in [page.url, *addresses]:
            parsed = urlsplit(address)
            if parsed.scheme == 'https' and parsed.hostname in ('vk.com', 'vk.ru') and re.fullmatch(rf'/wall-{target}_[1-9][0-9]*/?', parsed.path):
                verified.add(f'https://{parsed.hostname}{parsed.path.rstrip("/")}')
        return verified

    session = browser.session
    browser_page = None

    @contextmanager
    def observe_session(**kwargs):
        nonlocal browser_page, vk_confirmation
        with session(**kwargs) as (context, page):
            browser_page = page
            yield context, page
            if site == 'vk' and armed:
                verified = vk_links(page) - previous_vk_links
                if len(verified) == 1:
                    vk_confirmation = verified.pop()

    def progress(value):
        if site == 'x' and value == .8 and not armed:
            if browser_page is None or urlsplit(browser_page.url).hostname != 'x.com':
                raise NotPublishedError('X изменил адрес редактора.')
            command_boundary()

    def log(message):
        if message == 'публикую':
            if browser_page is None:
                raise NotPublishedError('Не найдено окно редактора.')
            if site != 'vk' and not social_web._site_host_ok(site, browser_page.url):
                raise NotPublishedError('Сайт изменил адрес редактора.')
            command_boundary(browser_page if site == 'vk' else None)

    def guard_submit():
        from playwright.sync_api import Locator
        original = Locator.click

        def click(locator, *args, **kwargs):
            nonlocal clicked
            label, control, element_id = locator.evaluate('el => [String(el.innerText || el.value || "").trim(), el.getAttribute("data-testid"), el.id]')
            submit = control in ('tweetButton', 'tweetButtonInline') or element_id == 'send_post' or re.fullmatch(
                r'(?i)Publish(?: now)?|Опубликовать(?: сейчас)?|Отправить', label) or (site != 'vk' and label.lower() == 'post')
            if submit:
                if not armed or clicked:
                    raise NotPublishedError('Очередь не разрешила нажатие кнопки публикации.')
                if (site == 'vk' and not vk_group(browser_page)) or (site != 'vk' and not social_web._site_host_ok(site, browser_page.url)):
                    raise NotPublishedError('Адрес редактора изменился перед публикацией.')
                if site == 'reddit' and urlsplit(browser_page.url).path.rstrip('/').lower() != f'/r/{target.lower()}/submit':
                    raise NotPublishedError('Редактор Reddit перешёл в другое сообщество.')
                clicked = True
            return original(locator, *args, **kwargs)

        Locator.click = click
        return lambda: setattr(Locator, 'click', original)

    try:
        if login:
            if site == 'vk':
                vk_web.login(lambda **_: None)
            else:
                # The login helper's default Reddit community is only a sample.
                # Use the actual selected community to check access to its form.
                url_for = social_web._url
                if site == 'reddit':
                    social_web._url = lambda name, community=target: url_for(name, community)
                social_web.login(site, lambda **_: None)
            event('result', state='signed-in')
            return

        browser.session = observe_session
        unguard = guard_submit()
        try:
            files = request['files']
            title, text = request['title'], request['text']
            if site == 'vk':
                vk_web._clear_draft = require_empty_vk
                kind = {'gif': 'gif', 'mp4': 'video'}.get(Path(files[0]).suffix.lstrip('.').lower(), 'images') if files else 'images'
                vk_web.post(target, files, '\n\n'.join(filter(None, (title, text))), log=log, kind=kind)
                link = vk_confirmation
            else:
                with tempfile.TemporaryDirectory(prefix='crosspost-images-') as directory:
                    paths = prepare_jpeg(files, directory, limit=5 * 1024 * 1024 if site == 'x' else None)
                    result = social_web.post(site, paths, title, text, community=target if site == 'reddit' else 'FurAI',
                                             flair=request['flair'], nsfw=request['mature'], tags=request['tags'], progress=progress, log=log)
                    link = result.get('link', '')
            event('result', state='sent' if clicked and link else 'unknown', link=link)
        finally:
            unguard()
    except PublicationUnknown:
        event('result', state='unknown')
    except (NotPublishedError, PlatformError) as error:
        event('result', state='unknown' if armed else 'refused', message=str(error)[:400])
    except Exception:
        event('result', state='unknown' if armed else 'refused',
              message='Не удалось подготовить браузер или вложения. Проверьте вход и форму площадки.')


def prepare_jpeg(files, directory, limit):
    from PIL import Image, ImageOps
    paths = []
    for index, filename in enumerate(files):
        output = Path(directory) / f'{index}.jpg'
        with Image.open(filename) as source:
            image = ImageOps.exif_transpose(source).convert('RGBA')
            background = Image.new('RGB', image.size, 'white')
            background.paste(image, mask=image.getchannel('A'))
            for quality in (92, 80, 65):
                background.save(output, 'JPEG', quality=quality, optimize=True)
                if limit is None or output.stat().st_size <= limit:
                    break
            else:
                from core.common import NotPublishedError
                raise NotPublishedError('X: подготовьте JPEG до 5 MiB или уменьшите размер изображения.')
        paths.append(str(output))
    return paths


if __name__ == '__main__':
    main()
