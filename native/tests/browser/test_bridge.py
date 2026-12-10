"""Run the Windows bridge against isolated HTML using the Python CrossPost checkout."""
import importlib.util
import io
import json
import os
from contextlib import contextmanager
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

from PIL import Image
from playwright.sync_api import sync_playwright

SOURCE = Path(os.environ['CROSSPOST_PYTHON_SOURCE']).resolve()
sys.path[:0] = [str(SOURCE), str(SOURCE / 'tests' / 'browser')]
from test_social_web import JOY, REDDIT, X_FORM
from app.publish import browser, social_web, vk_web

SCRIPT = Path(__file__).resolve().parents[2] / 'src' / 'CrossPost.Core' / 'BrowserBridge.py'
spec = importlib.util.spec_from_file_location('bridge', SCRIPT)
bridge = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bridge)

VK = '''<button id="create">Создать</button>
<div role="menu" id="menu" hidden><button role="menuitem" id="post">Пост</button><button>Клип</button></div>
<div role="dialog" id="composer" hidden>
<div contenteditable="true" role="textbox" id="text"></div>
<input type="file" accept="image/*" multiple><div id="photos"></div>
<button onclick="window.submits++;location.href='/wall-42_10'">Опубликовать</button></div>
<script>
window.submits=0;
document.querySelector('#create').onclick=()=>menu.hidden=false;
document.querySelector('#post').onclick=()=>{menu.hidden=true; composer.hidden=false;};
document.querySelector('input[type=file]').onchange=e=>{
 for(const file of e.target.files){const img=new Image();img.src=URL.createObjectURL(file);photos.append(img);}
};</script>'''


class BrowserBridge(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.playwright = sync_playwright().start()
        cls.chromium = cls.playwright.chromium.launch(headless=True, executable_path=os.environ.get('PLAYWRIGHT_CHROMIUM_EXECUTABLE'))
        cls.folder = tempfile.TemporaryDirectory()
        cls.photo = str(Path(cls.folder.name) / 'fixture.png')
        Image.new('RGB', (24, 24), 'blue').save(cls.photo)

    @classmethod
    def tearDownClass(cls):
        cls.chromium.close()
        cls.playwright.stop()
        cls.folder.cleanup()

    @contextmanager
    def fixture(self, platform, html, grant=True):
        ctx = self.chromium.new_context()
        page = ctx.new_page()
        navigations = []
        form_path = {'vk-browser': '/club42', 'reddit': '/r/furai/submit', 'joyreactor': '/post/add', 'x': '/compose/post'}[platform]

        def route(request):
            from urllib.parse import urlsplit
            path = urlsplit(request.request.url).path.rstrip('/').lower()
            navigations.append(path)
            body = html if path == form_path else '<p>Local fixture</p>'
            if path == '/wall-42_10':
                body = '<a href="/wall-42_10">Direct post</a>'
            request.fulfill(content_type='text/html; charset=utf-8', body=body)

        ctx.route('**/*', route)

        @contextmanager
        def session(**kwargs):
            self.assertEqual(kwargs['platform'], 'vk' if platform == 'vk-browser' else platform)
            yield ctx, page

        options = dict(action='publish', platform=platform, target={'vk-browser': '42', 'reddit': 'furai', 'x': 'x.com', 'joyreactor': 'joyreactor.cc'}[platform],
                       title='Title', text='Body', files=[self.photo], flair='', mature=False, tags=['ai art'])
        messages = []
        try:
            with patch.object(browser, 'session', session), patch.object(browser, 'dump'), patch.object(browser, 'save_cookies'), \
                 patch.object(vk_web, '_clear_draft', vk_web._clear_draft), patch.object(vk_web, '_logged', return_value=True), \
                 patch.object(vk_web, 'BASE', 'https://vk.com'), \
                 patch.object(sys, 'stdin', io.StringIO(json.dumps(options) + '\n' + ('commit\n' if grant else 'stop\n'))), \
                 patch.object(bridge, 'event', lambda kind, **details: messages.append(dict(kind=kind, **details))):
                yield page, navigations, messages
        finally:
            ctx.close()

    def test_all_publish_through_real_adapters_once(self):
        x = X_FORM.replace('window.submits++', "window.submits++;notice.innerHTML='Your post was sent <a href=https://x.com/fixture/status/123456>View</a>'") + '<div id="notice" data-testid="toast"></div>'
        for platform, form, expected in (
            ('vk-browser', VK, 'https://vk.com/wall-42_10'),
            ('reddit', REDDIT, 'https://www.reddit.com/r/FurAI/comments/abc123/art/'),
            ('joyreactor', JOY, 'https://joyreactor.cc/post/12345'),
            ('x', x, 'https://x.com/fixture/status/123456'),
        ):
            with self.subTest(platform=platform), self.fixture(platform, form) as (page, navigations, messages):
                bridge.main()
                self.assertEqual(messages, [dict(kind='commit'), dict(kind='result', state='sent', link=expected)])
                if platform == 'x':
                    self.assertEqual(page.evaluate('window.submits'), 1)
                else:
                    from urllib.parse import urlsplit
                    self.assertEqual(navigations.count(urlsplit(expected).path.rstrip('/').lower()), 1)

    def test_review_rejects_vk_restored_draft_and_preserves_text(self):
        existing = VK.replace('id="text"></div>', 'id="text">User draft</div>')
        with self.fixture('vk-browser', existing) as (page, _, messages):
            bridge.main()
            self.assertEqual([m['kind'] for m in messages], ['result'])
            self.assertEqual(messages[0]['state'], 'refused')
            self.assertEqual(page.locator('#text').inner_text(), 'User draft')
            self.assertEqual(page.evaluate('window.submits'), 0)

    def test_missing_grant_blocks_submit(self):
        with self.fixture('x', X_FORM, grant=False) as (page, _, messages):
            bridge.main()
            self.assertEqual([m['kind'] for m in messages], ['commit', 'result'])
            self.assertEqual(messages[-1]['state'], 'refused')
            self.assertEqual(page.evaluate('window.submits'), 0)

    def test_vk_does_not_confirm_an_unrelated_feed_link(self):
        feed = VK.replace("location.href='/wall-42_10'", "document.body.insertAdjacentHTML('beforeend','<a href=/wall-42_10>Updated feed</a>')")
        with self.fixture('vk-browser', feed) as (page, _, messages):
            bridge.main()
            self.assertEqual(messages, [dict(kind='commit'), dict(kind='result', state='unknown', link='')])
            self.assertEqual(page.evaluate('window.submits'), 1)


if __name__ == '__main__':
    unittest.main()
