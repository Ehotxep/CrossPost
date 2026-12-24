import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import Mock, patch


class SettingsConcurrency(unittest.TestCase):
    def test_publish_settings_survive_parallel_process_updates(self):
        with tempfile.TemporaryDirectory() as tmp:
            script = '''
import sys, time
from app.publish import settings
original = settings.load
# Slow the read to expose overlapping read/modify/write operations.
def slow_load(*args, **kwargs):
    result = original(*args, **kwargs)
    time.sleep(0.01)
    return result
settings.load = slow_load
for i in range(12):
    settings.update('discord', {sys.argv[1] + str(i): True})
'''
            env = dict(os.environ, CROSSPOST_DATA=tmp)
            children = [subprocess.Popen([sys.executable, '-c', script, prefix], env=env,
                                         stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
                        for prefix in ('a', 'b', 'c')]
            try:
                for child in children:
                    out, err = child.communicate(timeout=30)
                    self.assertEqual(child.returncode, 0, out + err)
            finally:
                for child in children:
                    if child.poll() is None:
                        child.kill()
                        child.communicate()
            cfg = json.loads((Path(tmp) / 'publish.json').read_text(encoding='utf-8'))
            for prefix in ('a', 'b', 'c'):
                for i in range(12):
                    self.assertTrue(cfg['discord'][prefix + str(i)])

    def test_general_settings_survive_parallel_thread_updates(self):
        from app import settings
        with tempfile.TemporaryDirectory() as tmp, patch.dict(os.environ, CROSSPOST_DATA=tmp):
            original = settings.load
            errors = []

            def slow_load():
                result = original()
                time.sleep(0.005)
                return result

            def write(prefix):
                try:
                    for i in range(12):
                        settings.save({prefix + str(i): True})
                except Exception as e:
                    errors.append(e)

            with patch.object(settings, 'load', side_effect=slow_load):
                threads = [threading.Thread(target=write, args=(p,)) for p in ('a', 'b')]
                for t in threads:
                    t.start()
                for t in threads:
                    t.join(timeout=15)
                    self.assertFalse(t.is_alive())
            self.assertFalse(errors)
            cfg = settings.load()
            for prefix in ('a', 'b'):
                for i in range(12):
                    self.assertTrue(cfg[prefix + str(i)])


class PublicationSafety(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.env = patch.dict(os.environ, CROSSPOST_DATA=cls.tmp.name)
        cls.env.start()
        from app import db
        from app.publish import runner, schedule, pipeline
        cls.db, cls.runner, cls.schedule, cls.pipeline = db, runner, schedule, pipeline
        db.reset_for_tests()
        # Modules create tables at import. Recreate them in this class's isolated database.
        import importlib
        importlib.reload(schedule)
        importlib.reload(runner)

    @classmethod
    def tearDownClass(cls):
        cls.db.reset_for_tests()
        cls.env.stop()
        cls.tmp.cleanup()

    def setUp(self):
        with self.db.tx() as c:
            c.execute('DELETE FROM scheduled')
            c.execute('DELETE FROM publications')
        self.state_patch = patch.object(self.runner, '_state', {})
        self.state_patch.start()
        self.addCleanup(self.state_patch.stop)

    def test_one_post_reaches_each_enabled_platform_with_its_own_result(self):
        from app.publish import e6check, social_web, vk_web
        from platforms import bluesky, deviantart
        from PIL import Image

        r = self.runner
        cfg = r.S.load()
        for platform in r.S.PLATFORM_MODULES:
            cfg['modules'][platform] = cfg[platform]['enabled'] = True
        cfg['telegram'].update(bot_token='fixture', channels=[dict(id='@fixture', rating='sfw', originals='none')])
        cfg['discord']['webhooks'] = [dict(url='https://example.invalid/hook', rating='sfw')]
        cfg['vk'].update(method='browser', group_id='123', browser_ok=True)
        cfg['reddit'].update(browser_ok=True, communities={'example': True, 'second': True})
        cfg['joyreactor'].update(browser_ok=True, ai_tags=['fixture'])
        cfg['x']['browser_ok'] = True
        uid = '0123456789abcdef'
        path = Path(self.tmp.name) / 'landscape.png'
        Image.new('RGB', (96, 64), 'blue').save(path)
        file = dict(id=uid, path=path, name=path.name, kind='image', size=path.stat().st_size)
        draft = dict(files=[uid], title='Landscape', text='Sky', rating='sfw', signature=False,
                     hashtags=[], tagger=False, booru_posts={})
        for site in r.B.PLATFORMS:
            cfg[site].update(username='fixture', api_key='fixture', constant_tags=[site + '_artist'])
            tags = ['zero_pictured', 'sky', 'blue_sky', 'landscape']
            meta = {'nocont': True}
            meta['ok'] = e6check.signature(tags + cfg[site]['constant_tags'], 'sfw', meta)
            draft['booru_posts'][site] = dict(tags={uid: tags}, meta={uid: meta})

        def board(options, path, tags, rating, sources, description, parent):
            return dict(url=options['base'] + '/posts/123', post_id=123, duplicate=False)

        tokens = {'bluesky': {'accessJwt': 'fixture'}, 'deviantart': {'access_token': 'fixture'}}
        telegram = dict(link='https://t.me/fixture/1', chat_id=123, message_ids=[1], note='')
        with patch.object(r.S, 'load', return_value=cfg), \
             patch.object(r.core_common, 'load_token', side_effect=tokens.get), \
             patch.object(r, '_files', return_value=[file]), patch.object(r, '_prepare_history'), \
             patch.object(r.prep, 'get_light', return_value=Mock(data=b'jpeg')), \
             patch.object(r.tg_bot, 'publish_channel', return_value=telegram) as tg, \
             patch.object(r.D, 'post') as dc, \
             patch.object(vk_web, 'post', return_value={'link': 'https://vk.com/wall-123_1'}) as vk, \
             patch.object(bluesky, 'post', return_value={'link': 'https://bsky.app/profile/example/post/1', 'uri': 'at://fixture'}) as bs, \
             patch.object(deviantart, 'publish', return_value=[{'url': 'https://www.deviantart.com/example/art/1', 'id': '1'}]) as da, \
             patch.object(social_web, 'post', return_value={'link': 'https://example.invalid/post'}) as social, \
             patch.object(r.E6, 'upload', side_effect=board) as upload:
            r.start(draft, Mock())
        state = r.state()
        self.assertFalse(state['running'])
        self.assertFalse(state['skipped'])
        self.assertEqual({d['platform'] for d in state['dests']}, set(r.S.PLATFORM_MODULES))
        self.assertEqual([d for d in state['dests'] if d['state'] != 'done'], [])
        for sender in (tg, dc, vk, bs, da):
            sender.assert_called_once()
        self.assertCountEqual([c.args[0] for c in social.call_args_list], ['reddit', 'reddit', 'joyreactor', 'x'])
        self.assertCountEqual([c.kwargs['community'] for c in social.call_args_list if c.args[0] == 'reddit'],
                              ['example', 'second'])
        self.assertCountEqual([c.args[0]['site_name'] for c in upload.call_args_list], r.B.PLATFORMS)
        for call in upload.call_args_list:
            self.assertIn(call.args[0]['site_name'] + '_artist', call.args[2])
            self.assertIn(telegram['link'], call.args[4])
        saved = json.loads(r._pub_row(state['pub_id'])['dests'])
        self.assertCountEqual([d['key'] for d in saved], [d['key'] for d in state['dests']])

    def test_ambiguous_creation_request_is_never_repeated_automatically(self):
        import requests
        from core import retry
        from core.common import PublicationUnknown
        for failure in (requests.ReadTimeout('response lost'), requests.ConnectionError('reset')):
            with self.subTest(failure=failure), patch.object(retry.requests, 'request', side_effect=failure) as request:
                with self.assertRaises(PublicationUnknown):
                    retry.post('https://example.invalid/create', idempotent=False)
                self.assertEqual(request.call_count, 1)
        response = Mock(status_code=503)
        with patch.object(retry.requests, 'request', return_value=response) as request:
            with self.assertRaises(PublicationUnknown):
                retry.post('https://example.invalid/create', idempotent=False)
            self.assertEqual(request.call_count, 1)

    def test_booru_cancellation_distinguishes_known_unsent_from_partial_or_unknown(self):
        from app.jobs import Cancelled

        runner = self.runner
        cfg = runner.S.load()
        for key in ("e6ai", "floofgens"):
            cfg[key].update(enabled=True, username="test", api_key="test")
        draft = {"rating": "sfw", "signature": False}
        files = [
            {"id": str(i), "path": Path(self.tmp.name) / f"{i}.png", "name": f"{i}.png", "kind": "image"}
            for i in range(2)
        ]
        confirmed = {"post_id": 1, "url": "https://example.invalid/posts/1", "duplicate": True}
        for responses, expected, message in (
            ([runner.E6.UploadCancelled()], "not_sent", "Отменено — не отправлено"),
            ([Cancelled()], "unknown", "Отменено — результат отправки неизвестен"),
            ([confirmed, runner.E6.UploadCancelled()], "unknown", "Отменено — часть файлов уже опубликована"),
        ):
            with self.subTest(message=message):
                cancel = threading.Event()

                def upload(*args, **kwargs):
                    result = next(response)
                    if isinstance(result, BaseException):
                        cancel.set()
                        raise result
                    return result

                def report(progress=None, message=None):
                    if cancel.is_set() and progress != 1.0:
                        raise Cancelled()

                response = iter(responses)
                runner._state.update(dests=[
                    dict(key=key, platform=key, name=key, state="queued") for key in ("e6ai", "floofgens")
                ], draft=draft, running=True)
                with patch.object(runner.S, "load", return_value=cfg), \
                     patch.object(runner, "_files", return_value=files), \
                     patch.object(runner, "e6_tags", return_value=[]), \
                     patch.object(runner, "_save_pub"), \
                     patch.object(runner.E6, "upload", side_effect=upload) as send:
                    runner._run(draft, report, only=None)
                first, next_dest = runner.state()["dests"]
                self.assertEqual(first["message"], message)
                self.assertEqual(first["outcome"], expected)
                self.assertEqual(next_dest["outcome"], "not_sent")
                self.assertEqual(next_dest["message"], "Отменено — не отправлено")
                self.assertEqual(send.call_count, len(responses))
                if confirmed in responses:
                    self.assertEqual(first["link"], confirmed["url"])

    def test_telegram_post_releases_floofgens_before_png_and_cancel_is_local(self):
        from types import SimpleNamespace
        runner = self.runner
        cfg = runner.S.load()
        cfg["telegram"].update(channels=[{"id":"-1001", "originals":"reply"}], originals_first=False)
        cfg["floofgens"].update(enabled=True, username="test", api_key="test", with_sources=True,
                                source_platforms={"telegram":True})
        draft = {"rating":"sfw", "signature":False}
        runner._state.update(created="2026-01-01", title="", text="", rating="sfw", files=[], draft=draft, running=True,
                             dests=[dict(key=k, platform=k.split(":")[0], name=k, state="queued")
                                    for k in ("telegram:0", "floofgens")])
        runner._save_pub()
        pid = runner.state()["pub_id"]
        file = dict(id="fixture", path=Path("art.png"), name="art.png", kind="image")
        ready = threading.Event()
        observations = []
        def publish(*args):
            args[-1](dict(chat_id="-1001", link="https://t.me/fixture/42", message_ids=[42]))
            observations.append(ready.wait(3))
            from core.retry import check_cancel
            check_cancel()
            return {}
        def upload(*args):
            observations.append(args[4])
            observations.append(runner.cancel_destination(pid+1, "telegram:0"))
            observations.append(runner.cancel_destination(pid, "telegram:0"))
            ready.set()
            return dict(url="https://floofgens.net/posts/123", post_id=123, duplicate=True)
        with patch.object(runner.S, "load", return_value=cfg), patch.object(runner, "_files", return_value=[file]), \
             patch.object(runner.prep, "get_light", return_value=SimpleNamespace()), \
             patch.object(runner, "load_original", return_value=SimpleNamespace(data=b"png")), \
             patch.object(runner.tg_bot, "publish_channel", side_effect=publish), \
             patch.object(runner, "e6_tags", return_value=[]), patch.object(runner.E6, "upload", side_effect=upload):
            runner._run(draft, Mock(), None)
        self.assertEqual(observations, [["https://t.me/fixture/42"],False,True,True])
        tg, fg = runner.state()["dests"]
        self.assertTrue(tg["originals_pending"])
        self.assertEqual((tg["state"],fg["state"]), ("done","done"))

    def test_stalled_check_runs_once_and_verified_file_blocks_retry_after_restart(self):
        runner = self.runner
        runner._state.update(created="2026-01-01", title="", text="", rating="sfw", files=[], draft={"rating":"sfw"},
                             running=True, dests=[dict(key="floofgens",name="FG",state="running",attempt="abc",
                                                       activity_at=time.time()-90,file_ids=["foo"],booru_hashes={"0":"a"*32})])
        runner._save_pub()
        pid = runner.state()["pub_id"]
        stop = Mock()
        stop.wait.side_effect = [False,False,True]
        cfg = runner.S.load()
        cfg["modules"]["floofgens"] = True
        cfg["floofgens"].update(enabled=True, username="test", api_key="secret")
        with patch.object(runner.S, "load", return_value=cfg), \
             patch.object(runner.E6, "_find_uploaded_file", return_value={"post_id":111}) as search:
            runner._watch_delivery(pid,stop)
        search.assert_called_once()
        runner._state.clear()
        with runner._exclusive(pid):
            runner.recover_interrupted()
            self.assertEqual(json.loads(runner._pub_row(pid)["dests"])[0]["state"],"running")
        runner.recover_interrupted()
        from app.publish import journal
        saved = journal.detail(pid)
        self.assertTrue(saved["checks"]["floofgens"]["verified"])
        self.assertEqual(saved["dests"][0]["outcome"],"unknown")
        self.assertNotIn("secret",json.dumps(saved))
        with patch.object(runner, "_run") as send, self.assertRaises(runner.PlatformError):
            runner.retry(Mock(), confirm_unknown=True, pub_id=pid)
        send.assert_not_called()

    def test_booru_retry_continues_after_last_confirmed_file(self):
        runner = self.runner
        cfg = runner.S.load()
        cfg["floofgens"].update(enabled=True, username="test", api_key="test")
        draft = dict(rating="sfw", signature=False)
        files = [dict(id=str(i),path=Path(str(i)+".png"),name=str(i)+".png",kind="image") for i in range(2)]
        runner._state.update(created="2026-01-01", title="", text="", rating="sfw", files=[], draft=draft,
                             dests=[dict(key="floofgens",name="FG",state="error",outcome="unknown",file_ids=["0","1"],
                                         post_refs=[dict(post_id=123,url="https://floofgens.net/posts/123")])])
        runner._save_pub()
        with patch.object(runner.S, "load", return_value=cfg), patch.object(runner, "_files", return_value=files), \
             patch.object(runner,"e6_tags", return_value=[]), patch.object(runner.E6, "upload",
                 return_value=dict(url="https://floofgens.net/posts/124",post_id=124,duplicate=True)) as upload:
            runner.retry(Mock(),confirm_unknown=True)
        self.assertEqual(upload.call_count,1)
        self.assertEqual((upload.call_args.args[1], upload.call_args.args[6]),("1.png",123))
        self.assertEqual([r["post_id"] for r in runner.state()["dests"][0]["post_refs"]],[123,124])

    def test_read_only_checks_match_exact_receipts_and_do_not_store_secrets(self):
        from app.publish import delivery
        from platforms import discord
        from types import SimpleNamespace
        cfg = self.runner.S.load()
        hook = "https://discord.com/api/webhooks/55/private_token"
        cfg["discord"]["webhooks"] = [{"url":hook}]
        receipt = {}
        msg = dict(id="123",channel_id="88",webhook_id="55",attachments=[dict(id="77")])
        image = SimpleNamespace(name="file.png",data=b"png",mime="image/png")
        with patch("core.retry.post", return_value=Mock(status_code=200)), patch.object(discord,"check_json",return_value=msg):
            discord.post(dict(webhook_urls=[hook], _receipt=receipt), [image], SimpleNamespace(title="",text="t",mature=False))
        self.assertNotIn("private_token",json.dumps(receipt))
        dest = dict(key="discord:0",discord_receipt=receipt)
        uri="at://did:plc:fixture/app.bsky.feed.post/123"
        cfg["vk"].update(method="api",access_token="test")
        with patch.object(delivery,"_get") as get, patch("platforms.deviantart._token",return_value="test"):
            get.return_value=msg
            self.assertTrue(delivery.probe(cfg,dest)["confirmed"])
            get.return_value=dict(msg,attachments=[])
            self.assertFalse(delivery.probe(cfg,dest)["confirmed"])
            get.return_value={"posts":[{"uri":uri+"4"}]}
            self.assertFalse(delivery.probe(cfg,dict(key="bluesky",uri=uri))["confirmed"])
            get.return_value={"posts":[{"uri":uri}]}
            self.assertTrue(delivery.probe(cfg,dict(key="bluesky",uri=uri))["confirmed"])
            get.return_value={"response":{"items":[{"id":123,"owner_id":-10}]}}
            self.assertTrue(delivery.probe(cfg,dict(key="vk",link="https://vk.com/wall-10_123"))["confirmed"])
            get.return_value={"metadata":[{"deviationid":"abc"}]}
            self.assertFalse(delivery.probe(cfg,dict(key="deviantart",deviation_ids=["abc","def"]))["confirmed"])
            self.assertEqual(delivery.probe(cfg,dict(key="deviantart",outcome="prepared")),{"error":"draft"})
            for site in ("e6ai", "floofgens", "e621"):
                cfg["modules"][site]=True
                legacy = dict(key=site, state="error", post_refs=[{"post_id":123}])
                self.assertFalse(delivery.probe(cfg, legacy).get("confirmed"))
                get.return_value={"post":{"id":123,"flags":{"deleted":True}}}
                self.assertFalse(delivery.probe(cfg,dict(key=site,state="done",post_refs=[{"post_id":123}]))["confirmed"])
                get.return_value={"post":{"id":123}}
                self.assertTrue(delivery.probe(cfg,dict(key=site,state="done",post_refs=[{"post_id":123}]))["confirmed"])

    def test_delivery_snapshot_does_not_publish_or_switch_jobs(self):
        runner, tg = self.runner, Mock()
        tg.keys.return_value = None
        runner._state.update(created="2026-01-01", title="", text="hidden", rating="sfw", files=[],
                             running=True, dests=[
                                 dict(key="telegram:0", name="Channel", state="running", originals_pending=True,
                                      edit_text="hidden", chat_id="-1001000000001", message_ids=[42]),
                                 dict(key="floofgens", name="FG", state="queued")])
        runner._set("telegram:0", message="PNG", progress=.21)
        stamp = runner.state()["dests"][0]["activity_at"]
        runner._set("telegram:0", progress=.21)
        runner._save_pub()
        before = runner.state()
        pub_id = before["pub_id"]
        saved = runner._pub_row(pub_id)
        result = runner.delivery_status(pub_id, tg)
        post, waiting = result["items"]
        self.assertEqual((post["progress"], post["activity_at"], post["sending"]), (.21, stamp, True))
        self.assertTrue(post["receipt"])
        self.assertEqual(post["check"], {"error": "login"})
        self.assertEqual(waiting["state"], "queued")
        self.assertNotIn("hidden", json.dumps(result))
        self.assertNotIn("message_ids", post)
        tg.verify_delivery.assert_not_called()
        self.assertEqual(before, runner.state())
        self.assertEqual(saved, runner._pub_row(pub_id))
        runner._set(pub_id=pub_id+1)
        tg.keys.return_value = True
        tg.verify_delivery.side_effect = ValueError("sensitive")
        post = runner.delivery_status(pub_id, tg)["items"][0]
        self.assertEqual(post["state"], "done")
        self.assertNotIn("sending", post)
        self.assertEqual(post["check"], {"error": "unavailable"})
        self.assertEqual(runner.state()["pub_id"], pub_id+1)

    def test_delivery_legacy_pending_uses_original_files_or_leaves_unknown(self):
        from types import SimpleNamespace
        runner, tg = self.runner, Mock()
        runner._state.update(created="2026-01-01", title="", text="", rating="sfw", files=[dict(id="old")],
                             running=False, dests=[dict(key="telegram:0", state="done", originals_pending=True,
                                                        chat_id="-1001000000001", message_ids=[42])])
        runner._save_pub()
        pub_id = runner.state()["pub_id"]
        tg.verify_delivery.return_value = {"telegram:0": {"post": True, "expected": 1, "matched": 1}}
        with patch.object(runner.uploads, "path_of", return_value=Path("old")), \
             patch.object(runner, "load_original", return_value=SimpleNamespace(data=b"png")):
            post = runner.delivery_status(pub_id, tg)["items"][0]
        self.assertEqual(tg.verify_delivery.call_args.args[0][0]["hashes"], [runner._fingerprint(b"png")])
        self.assertEqual(post["check"]["matched"], 1)
        self.assertTrue(post["originals_pending"])
        tg.verify_delivery.return_value = {"telegram:0": {"post": True}}
        post = runner.delivery_status(pub_id, tg)["items"][0]
        self.assertEqual(tg.verify_delivery.call_args.args[0][0]["hashes"], [])
        self.assertEqual(post["check"], {"post": True, "error": "missing_originals"})

    def test_telegram_delivery_requires_parent_author_and_exact_bytes(self):
        import asyncio
        from types import SimpleNamespace
        from unittest.mock import AsyncMock
        from app.telegram.backend import TelethonBackend
        from telethon.tl.types import InputPeerChannel

        backend = object.__new__(TelethonBackend)
        backend.is_authorized = AsyncMock(return_value=True)
        channel, group = -1001000000001, -1001000000002
        post = dict(key="tg", ids=[42, 43], text_id=41, chat=channel, mode="comments",
                    bot="99", hashes=[self.runner._fingerprint(b"png")]*2)

        def msg(mid, chat=channel, reply=42, sender=99, data=b"png"):
            return SimpleNamespace(chat_id=chat, id=mid, reply_to_msg_id=reply, sender_id=sender, post=False,
                                   document=SimpleNamespace(size=len(data)), data=data)

        async def replies(peer, **kwargs):
            if peer.channel_id == 1000000001:
                for item in (msg(44, reply=43), msg(45, sender=55), msg(46, chat=group),
                             msg(47, data=b"larger"), msg(48, data=b"bad"), msg(49)):
                    yield item
            else:
                yield msg(51, chat=group, reply=50)

        client = backend.client = Mock()
        client.get_input_entity = AsyncMock(return_value=InputPeerChannel(1000000001, 0))
        client.get_messages = AsyncMock(return_value=[msg(41), msg(42), msg(43)])
        client.iter_messages = replies
        client._get_comment_data = AsyncMock(return_value=(InputPeerChannel(1000000002, 0), 50))
        client.download_media = AsyncMock(side_effect=lambda m, file: m.data)
        result = asyncio.run(backend.verify_delivery([post]))["tg"]
        self.assertEqual(result, {"post": True, "matched": 2, "expected": 2})
        self.assertEqual([call.args[0].id for call in client.download_media.call_args_list], [48, 49, 51])
        result = asyncio.run(backend.verify_delivery([dict(post, mode="reply")]))["tg"]
        self.assertEqual(result["matched"], 1)
        limited = {}
        client.download_media.reset_mock()
        asyncio.run(backend._check_originals(InputPeerChannel(1000000001, 0), post, limited, {"remaining": 2}))
        self.assertEqual(limited, {"limited": True, "matched": 0, "expected": 2})
        client.download_media.assert_not_called()
        client.get_messages.return_value = [msg(41, chat=group), msg(42), msg(43)]
        self.assertEqual(asyncio.run(backend.verify_delivery([post]))["tg"], {"post": False})
        client.send_file.assert_not_called()
        client.send_message.assert_not_called()

    def test_delivery_timeout_preserves_post_without_claiming_png(self):
        import asyncio
        from types import SimpleNamespace
        from unittest.mock import AsyncMock
        from app.telegram.backend import TelethonBackend

        backend = object.__new__(TelethonBackend)
        backend.is_authorized = AsyncMock(return_value=True)
        backend.client = SimpleNamespace(get_input_entity=AsyncMock(return_value=1),
                                         get_messages=AsyncMock(return_value=[SimpleNamespace(chat_id=1, id=42)]))

        async def stall(*args):
            await asyncio.sleep(20)

        backend._check_originals = stall
        post = dict(key="tg", chat=1, ids=[42], text_id=None, hashes=[[1, "hash"]])
        result = asyncio.run(backend.verify_delivery([post], timeout=.05))
        self.assertEqual(result["tg"], {"post": True, "error": "timeout"})

    def test_confirmed_telegram_post_is_saved_before_png_upload(self):
        from types import SimpleNamespace

        runner = self.runner
        cfg = runner.S.load()
        cfg["telegram"]["channels"] = [{"id": "-1001", "originals": "comments"}]
        draft = {"rating": "sfw", "signature": False}
        file = {"id": "fixture", "path": Path(self.tmp.name) / "image.png", "name": "image.png", "kind": "image"}
        runner._state.update(created="2026-01-01T00:00:00+00:00", title="", text="", rating="sfw",
                             files=[], draft=draft, running=True,
                             dests=[dict(key="telegram:0", platform="telegram", name="Telegram", state="queued")])
        runner._save_pub()
        pub_id = runner.state()["pub_id"]
        confirmed = {"chat_id": "-1001", "link": "https://t.me/c/1/42", "message_ids": [42], "note": ""}

        def publish(*args):
            args[-1](confirmed)
            saved = json.loads(runner._pub_row(pub_id)["dests"])[0]
            self.assertEqual(saved["state"], "done")
            self.assertEqual(saved["message_ids"], [42])
            self.assertTrue(saved["originals_pending"])
            self.assertEqual(saved["original_hashes"], [runner._fingerprint(b"png")])
            self.assertEqual(saved["original_mode"], "comments")
            return confirmed

        with patch.object(runner.S, "load", return_value=cfg), \
             patch.object(runner, "_files", return_value=[file]), \
             patch.object(runner.prep, "get_light", return_value=SimpleNamespace()), \
             patch.object(runner, "load_original", return_value=SimpleNamespace(data=b"png")), \
             patch.object(runner.tg_bot, "publish_channel", side_effect=publish):
            runner._run(draft, Mock(), only=None)
        saved = json.loads(runner._pub_row(pub_id)["dests"])[0]
        self.assertEqual(saved["state"], "done")
        self.assertFalse(saved["originals_pending"])

    def test_png_session_conflict_stops_retry_and_preserves_post(self):
        runner = self.runner
        sent = {"link": "https://t.me/c/1/42", "chat_id": "-1001", "message_ids": [42], "originals_failed": True}
        dest = {"key": "telegram:0", "name": "Telegram", **sent}
        runner._state.update(dests=[dest])
        refusal = {"ok": False, "note": "Файл сессии занят", "stop_retry": True}
        with patch.object(runner.time, "sleep"), \
             patch.object(runner.tg_bot, "send_originals_only", return_value=refusal) as send:
            result = runner._retry_originals(dest["key"], dest, {}, {}, {}, sent, Mock())
        send.assert_called_once()
        self.assertTrue(result["originals_failed"])
        self.assertEqual(result["message_ids"], [42])
        self.assertEqual(result["note"], refusal["note"])

    def test_booru_adapter_cancellation_after_rate_limit_is_known_unsent(self):
        from app.jobs import Cancelled
        from core import retry

        adapter = self.runner.E6
        image = Path(self.tmp.name) / "rate-limit.png"
        image.write_bytes(b"fixture")
        cfg = {"username": "test", "api_key": "test", "base": "https://example.invalid"}
        response = Mock(status_code=429, headers={}, json=Mock(return_value={}))
        cancel = Mock(side_effect=[None, Cancelled()])
        retry.set_cancel_check(cancel)
        try:
            with patch.object(retry.requests, "request", return_value=response) as request:
                with self.assertRaises(adapter.UploadCancelled):
                    adapter.upload(cfg, image, [], "sfw")
            request.assert_called_once()
        finally:
            retry.set_cancel_check(None)

    def test_cancel_stalled_png_retry_preserves_post_and_skips_floofgens(self):
        import asyncio
        from types import SimpleNamespace
        from unittest.mock import AsyncMock
        from app.jobs import Jobs
        from app.publish.tg_mt import MtBot
        from app.telegram.service import TgService

        runner = self.runner
        cfg = runner.S.load()
        cfg["telegram"].update(transport="mtproto", bot_token="test", originals_first=False,
                               channels=[{"id": "-1001", "originals": "reply"}])
        draft = {"rating": "sfw", "signature": False}
        file = {"id": "fixture", "path": Path(self.tmp.name) / "image.png", "name": "image.png", "kind": "image"}
        runner._state.update(created="2026-01-01T00:00:00+00:00", title="", text="", rating="sfw",
                             files=[], draft=draft, running=True,
                             dests=[dict(key=k, platform=k.split(":")[0], name=k, state="queued")
                                    for k in ("telegram:0", "floofgens")])
        runner._save_pub()
        confirmed = {"chat_id": "-1001", "link": "https://t.me/c/1/42", "message_ids": [42], "note": ""}
        started, stopped = threading.Event(), threading.Event()

        def publish(*args):
            args[-1](confirmed)
            return dict(confirmed, originals_failed=True)

        async def upload(file, file_name, progress_callback):
            progress_callback(1, 3)
            started.set()
            try:
                await asyncio.sleep(60)
            finally:
                stopped.set()

        client = Mock(get_input_entity=AsyncMock(return_value="peer"), upload_file=AsyncMock(side_effect=upload),
                      send_file=AsyncMock())
        jobs = Jobs()
        service = TgService.__new__(TgService)
        service._loop = asyncio.new_event_loop()
        thread = threading.Thread(target=service._loop.run_forever, daemon=True)
        thread.start()
        bot = MtBot(service, "test")
        try:
            with patch.object(runner.S, "load", return_value=cfg), \
                 patch.object(runner, "_files", return_value=[file]), \
                 patch.object(runner.prep, "get_light", return_value=SimpleNamespace()), \
                 patch.object(runner, "load_original", return_value=SimpleNamespace(data=b"png", name="a.png")), \
                 patch.object(runner.tg_bot, "publish_channel", side_effect=publish) as send, \
                 patch.object(runner.tg_bot, "_mt", return_value=bot), \
                 patch.object(bot, "_client", AsyncMock(return_value=client)), \
                 patch.object(runner.E6, "upload") as floof:
                self.assertTrue(jobs.start("publish", lambda report: runner._run(draft, report, None)))
                self.assertTrue(started.wait(6))
                self.assertAlmostEqual(runner.state()["dests"][0]["progress"], 0.73)
                self.assertTrue(jobs.cancel("publish"))
                self.assertTrue(stopped.wait(2), "Telethon upload still running")
                deadline = time.monotonic() + 2
                while jobs.get("publish")["state"] == "running" and time.monotonic() < deadline:
                    time.sleep(0.01)
                self.assertEqual(jobs.get("publish")["state"], "cancelled")
                self.assertFalse(runner.state()["running"])
                post, queued = json.loads(runner._pub_row(runner.state()["pub_id"])["dests"])
                self.assertEqual((post["state"], post["message_ids"], post["originals_pending"]), ("done", [42], True))
                self.assertEqual(queued["outcome"], "not_sent")
                floof.assert_not_called()
                send.assert_called_once()
                client.upload_file.assert_awaited_once()
                client.send_file.assert_not_awaited()
        finally:
            jobs.cancel("publish")
            service._loop.call_soon_threadsafe(service._loop.stop)
            thread.join(2)
            service._loop.close()

    def test_png_stall_does_not_repeat_unconfirmed_send(self):
        import asyncio
        from types import SimpleNamespace
        from unittest.mock import AsyncMock
        from app.publish import tg_mt

        async def no_response(*args, **kwargs):
            await asyncio.sleep(60)

        client = Mock(get_input_entity=AsyncMock(return_value="peer"), send_file=AsyncMock(side_effect=no_response))
        service = Mock()
        service._run.side_effect = lambda coroutine, *args, **kwargs: asyncio.run(coroutine)
        bot = tg_mt.MtBot(service, "test")
        with patch.object(tg_mt, "PNG_IDLE_SECONDS", 0.05), \
             patch.object(bot, "_client", AsyncMock(return_value=client)), \
             patch.object(bot, "_upload_resumable", AsyncMock(return_value="file")):
            result = bot.send_originals({}, "reply", [SimpleNamespace(data=b"png", name="a.png")],
                                        "-1001", 42, [], Mock())
        self.assertTrue(result["stop_retry"])
        self.assertFalse(result["ok"])
        self.assertIn("Проверьте Telegram", result["note"])
        client.send_file.assert_awaited_once()

    def test_png_deadline_extends_only_on_progress(self):
        import asyncio
        from types import SimpleNamespace
        from unittest.mock import AsyncMock
        from app.publish import tg_mt

        async def upload(file, file_name, progress_callback):
            for n in range(1, 6):
                await asyncio.sleep(0.04)
                progress_callback(n, 5)
            return "file"

        client = Mock(get_input_entity=AsyncMock(return_value="peer"), upload_file=AsyncMock(side_effect=upload),
                      send_file=AsyncMock())
        service = Mock()
        service._run.side_effect = lambda coroutine, *args, **kwargs: asyncio.run(coroutine)
        bot = tg_mt.MtBot(service, "test")
        progress = []
        with patch.object(tg_mt, "PNG_IDLE_SECONDS", 0.15), patch.object(bot, "_client", AsyncMock(return_value=client)):
            result = bot.send_originals({}, "reply", [SimpleNamespace(data=b"12345", name="a.png")],
                                        "-1001", 42, [], Mock(), progress=progress.append)
        self.assertTrue(result["ok"])
        self.assertEqual(progress, [0.2, 0.4, 0.6, 0.8, 1.0])
        client.send_file.assert_awaited_once()

    def test_initial_png_timeout_happens_after_post_confirmation(self):
        import asyncio
        from types import SimpleNamespace
        from unittest.mock import AsyncMock
        from app.publish import tg_mt

        async def no_response(*args, **kwargs):
            await asyncio.sleep(60)

        client = AsyncMock()
        client.get_input_entity.return_value = "peer"
        client.get_entity.return_value = SimpleNamespace(username=None)
        client._file_to_media.return_value = (None, SimpleNamespace(), None)
        client.send_file.side_effect = no_response
        service = Mock()
        service._run.side_effect = lambda coroutine, *args, **kwargs: asyncio.run(coroutine)
        bot = tg_mt.MtBot(service, "test")
        file = SimpleNamespace(data=b"png", name="a.png")
        media = dict(kind="images", photos=[file], originals=[file])
        posted = Mock()
        message = SimpleNamespace(id=42, peer_id=SimpleNamespace(channel_id=1))
        with patch.object(tg_mt, "PNG_IDLE_SECONDS", 0.05), \
             patch.object(bot, "_messages_from", return_value=[message]), \
             patch.object(bot, "_client", AsyncMock(return_value=client)):
            with self.assertRaises(tg_mt.PngUnconfirmed):
                bot.send_to_channel({}, {"id": "-1001"}, media, "", False, Mock(), on_posted=posted)
        self.assertEqual(posted.call_args.args[0]["message_ids"], [42])
        client.send_file.assert_awaited_once()

    def test_cancelling_one_waiter_does_not_cancel_shared_preupload(self):
        import asyncio
        import concurrent.futures
        from app.publish.tg_mt import MtBot

        async def scenario():
            bot = MtBot(Mock(), "test")
            future = concurrent.futures.Future()
            bot.pre["image"] = dict(fut=future, at=time.time(), size=3, frac=0.62)
            waiter = asyncio.create_task(bot._pre_file("image", 3, Mock()))
            await asyncio.sleep(0)
            waiter.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await waiter
            self.assertFalse(future.cancelled())
            future.set_result("file")
            self.assertEqual(await bot._pre_file("image", 3, Mock()), "file")

        asyncio.run(scenario())

    def test_png_comment_send_lock_does_not_fall_back_to_channel(self):
        import asyncio
        from sqlite3 import OperationalError
        from types import SimpleNamespace
        from unittest.mock import AsyncMock
        from app.publish.tg_mt import MtBot

        client = Mock()
        client.get_input_entity = AsyncMock(return_value="channel")
        client._get_comment_data = AsyncMock(return_value=("discussion", 17))
        client.send_file = AsyncMock(side_effect=OperationalError("database is locked"))
        service = Mock()
        service._run.side_effect = lambda coroutine, *args, **kwargs: asyncio.run(coroutine)
        bot = MtBot(service, "123:test")
        with patch.object(bot, "_client", AsyncMock(return_value=client)), \
             patch.object(bot, "_upload_resumable", AsyncMock(return_value="file")):
            result = bot.send_originals({}, "comments", [SimpleNamespace(data=b"png", name="a.png")],
                                        "-1001", 42, [], Mock())
        self.assertFalse(result["ok"])
        self.assertTrue(result["stop_retry"])
        client.send_file.assert_awaited_once_with("discussion", ["file"], force_document=True,
                                                  silent=True, reply_to=17)

    def test_manual_retry_requires_confirmation_for_unknown_and_legacy_errors(self):
        dests = [dict(key=key, state='error', **extra) for key, extra in (
            ('discord:0', {'outcome': 'not_sent'}),
            ('discord:1', {'outcome': 'unknown'}),
            ('discord:2', {}),
        )]
        self.runner._state.update(dests=dests, draft={'rating': 'sfw'})
        with patch.object(self.runner, '_run') as run:
            self.runner.retry(Mock())
            self.assertEqual(run.call_args.kwargs['only'], {'discord:0'})
            self.runner.retry(Mock(), confirm_unknown=True)
            self.assertEqual(run.call_args.kwargs['only'], {'discord:1', 'discord:2'})

    def test_sender_persists_refusal_and_unknown_outcomes(self):
        import copy
        from core.common import NotPublishedError, PublicationUnknown
        cfg = copy.deepcopy(self.runner.S.DEFAULTS)
        cfg['discord']['webhooks'] = [{'url': 'https://example.invalid/webhook'}]
        draft = {'rating': 'sfw', 'text': 'test', 'signature': False}
        file = {'id': '0123456789abcdef', 'path': Path(self.tmp.name) / 'image.png',
                'name': 'image.png', 'kind': 'image'}
        for error, expected in ((NotPublishedError('HTTP 403'), 'not_sent'),
                                (PublicationUnknown('response lost'), 'unknown')):
            with self.subTest(expected=expected):
                self.runner._state.clear()
                self.runner._state.update(dests=[{'key': 'discord:0', 'platform': 'discord',
                                                 'name': 'Discord', 'state': 'queued'}], draft=draft)
                with patch.object(self.runner.S, 'load', return_value=cfg), \
                     patch.object(self.runner, '_files', return_value=[file]), \
                     patch.object(self.runner.prep, 'get_light', return_value=Mock()), \
                     patch.object(self.runner.D, 'post', side_effect=error), \
                     patch.object(self.runner, '_save_pub') as save:
                    self.runner._run(draft, Mock(), only=None)
                dest = self.runner.state()['dests'][0]
                self.assertEqual(dest['state'], 'error')
                self.assertEqual(dest['outcome'], expected)
                self.assertEqual(self.runner.needs_verification(dest), expected == 'unknown')
                self.assertTrue(save.called)

    def test_deviantart_image_preparation_reaches_publisher(self):
        import copy
        from platforms import deviantart
        cfg = copy.deepcopy(self.runner.S.DEFAULTS)
        draft = {'rating':'sfw', 'title':'Artwork', 'text':'Description', 'signature':False, 'hashtags':[]}
        path = Path(self.tmp.name) / 'art.png'
        path.write_bytes(b'original-image')
        file = {'id':'0123456789abcdef', 'path':path, 'name':'art.png', 'kind':'image', 'size':path.stat().st_size}
        self.runner._state.update(dests=[{'key':'deviantart', 'platform':'deviantart', 'name':'DeviantArt', 'state':'queued'}], draft=draft)
        result = [{'url':'https://www.deviantart.com/example/art/123', 'id':'123'}]
        with patch.object(self.runner.S, 'load', return_value=cfg), \
             patch.object(self.runner, '_files', return_value=[file]), \
             patch.object(self.runner, '_save_pub'), \
             patch.object(deviantart, 'publish', return_value=result) as publish:
            self.runner._run(draft, Mock(), only=None)
        self.assertEqual(self.runner.state()['dests'][0]['state'], 'done')
        self.assertEqual(publish.call_args.args[1], [('art.png', b'original-image', 'image/png')])

    def test_booru_animation_records_the_correct_site(self):
        import copy
        from app.insights import e6learn
        from app.publish import media
        for site, host, label, recorded in [('e6ai', 'blep.art', 'blep.art', 'blep'),
                                            ('floofgens', 'floofgens.net', 'floofgens.net', 'floofgens')]:
            with self.subTest(site=site):
                cfg = copy.deepcopy(self.runner.S.DEFAULTS)
                cfg['e6ai'].update(enabled=True, username='artist', api_key='test-key', with_sources=False, site_name=site)
                draft = {'rating':'sfw', 'title':'Artwork', 'text':'', 'signature':False, 'hashtags':[]}
                path = Path(self.tmp.name) / 'animation.gif'
                path.write_bytes(b'gif-data')
                file = {'id':'0123456789abcdef', 'path':path, 'name':'animation.gif', 'kind':'gif', 'size':path.stat().st_size}
                self.runner._state.update(pub_id=1, dests=[{'key':'e6ai', 'platform':'e6ai', 'name':label, 'state':'queued'}], draft=draft)
                result = {'url':f'https://{host}/posts/123', 'post_id':123, 'duplicate':False}
                with patch.object(self.runner.S, 'load', return_value=cfg), \
                     patch.object(self.runner, '_files', return_value=[file]), \
                     patch.object(self.runner, '_save_pub'), \
                     patch.object(self.runner, 'e6_tags', return_value=['animated']), \
                     patch.object(media, 'need_for', return_value=''), \
                     patch.object(self.runner.E6, 'upload', return_value=result) as upload, \
                     patch.object(e6learn, 'record') as record:
                    self.runner._run(draft, Mock(), only=None)
                self.assertEqual(self.runner.state()['dests'][0]['state'], 'done')
                self.assertEqual(upload.call_args.args[-1], 'animation.gif')
                self.assertEqual(record.call_args.args[-1], recorded)

    def test_telegram_media_rejection_after_text_is_not_a_total_refusal(self):
        from core.common import NotPublishedError, PublicationUnknown
        bot = self.runner.tg_bot
        media = {'kind': 'images', 'photos': []}
        with patch.object(bot, 'call') as send_text, \
             patch.object(bot.T, '_send_photos', side_effect=NotPublishedError('photo rejected')):
            with self.assertRaises(PublicationUnknown):
                bot.send_to_channel('unused', {}, {'id': '@mychannel'}, media,
                                    'x' * 1100, '', False, Mock())
            self.assertEqual(send_text.call_count, 1)
            with self.assertRaises(NotPublishedError):
                bot.send_to_channel('unused', {}, {'id': '@mychannel'}, media,
                                    'short', '', False, Mock())
            self.assertEqual(send_text.call_count, 1)

    def test_auto_retry_requires_confirmed_total_refusal_and_reuses_publication(self):
        now = self.schedule._now().isoformat()
        variants = {
            'refused': [{'state': 'error', 'outcome': 'not_sent'}],
            'unknown': [{'state': 'error', 'outcome': 'unknown'}],
            'legacy': [{'state': 'error'}],
            'partial': [{'state': 'done'}, {'state': 'error', 'outcome': 'not_sent'}],
            'empty': [],
        }
        with self.db.tx() as c:
            for title, dests in variants.items():
                pub = c.execute('INSERT INTO publications(created,dests,draft) VALUES (?,?,?)',
                                (now, json.dumps(dests), '{}')).lastrowid
                c.execute("INSERT INTO scheduled(run_at,created,title,draft,state,queue,pub_id,done_at) VALUES (?,?,?,?,'failed',1,?,?)",
                          (now, now, title, '{}', pub, now))
            for title, safe in (('crashed_without_id', 0), ('preflight', 1)):
                c.execute("INSERT INTO scheduled(run_at,created,title,draft,state,queue,done_at,retry_safe) VALUES (?,?,?,?,'failed',1,?,?)",
                          (now, now, title, '{}', now, safe))
        cfg = {'enabled': True, 'per_day': 2, 'min_gap_h': 4, 'explore': 0.2, 'horizon_days': 14}
        with patch.object(self.pipeline, 'cfg', return_value=cfg):
            self.pipeline.maintain(force=True)
        rows = {r['title']: r for r in self.db.query('SELECT * FROM scheduled')}
        self.assertEqual(rows['refused']['state'], 'pending')
        self.assertEqual(rows['refused']['tries'], 1)
        self.assertEqual(json.loads(rows['refused']['draft'])['extend'], rows['refused']['pub_id'])
        self.assertEqual(rows['preflight']['state'], 'pending')
        for title in ('unknown', 'legacy', 'partial', 'empty', 'crashed_without_id'):
            self.assertEqual(rows[title]['state'], 'failed')
            self.assertEqual(rows[title]['tries'], 0)

    def test_publication_is_linked_to_schedule_before_sending(self):
        now = self.schedule._now().isoformat()
        with self.db.tx() as c:
            sid = c.execute("INSERT INTO scheduled(run_at,created,draft,state,queue) VALUES (?,?,?,'running',1)",
                            (now, now, '{}')).lastrowid
        draft = {'rating': 'sfw', '_schedule_id': sid}
        plan = {'errors': [], 'kind': 'images', 'dests': [{'key': 'discord:0', 'will': True}]}
        with patch.object(self.runner, 'plan', return_value=plan), \
             patch.object(self.runner, '_files', return_value=[]), \
             patch('app.publish.storage.make_pub_thumb'), \
             patch('app.insights.forecast.for_draft', return_value={'items': []}), \
             patch('app.insights.post_stats.save_forecasts'), \
             patch.object(self.runner, '_run', side_effect=RuntimeError('process interrupted')):
            with self.assertRaisesRegex(RuntimeError, 'interrupted'):
                self.runner.start(draft, Mock())
        row = self.db.query('SELECT pub_id FROM scheduled WHERE id=?', (sid,))[0]
        self.assertIsNotNone(row['pub_id'])
        self.assertEqual(row['pub_id'], self.runner.state()['pub_id'])

    def test_historical_unknown_result_can_be_retried_only_after_confirmation(self):
        draft = {'rating': 'sfw', 'files': []}
        with self.db.tx() as c:
            pub_id = c.execute('INSERT INTO publications(created,files,dests,draft) VALUES (?,?,?,?)',
                               (self.schedule._now().isoformat(), '[]',
                                json.dumps([{'key': 'discord:0', 'state': 'error', 'outcome': 'unknown'}]),
                                json.dumps(draft))).lastrowid
        with patch.object(self.runner, '_run') as run:
            from core.common import PlatformError
            with self.assertRaises(PlatformError):
                self.runner.retry(Mock(), pub_id=pub_id)
            run.assert_not_called()
            self.runner.retry(Mock(), pub_id=pub_id, confirm_unknown=True)
            self.assertEqual(run.call_args.kwargs['only'], {'discord:0'})
            self.assertEqual(self.runner.state()['pub_id'], pub_id)
