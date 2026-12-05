# SPDX-License-Identifier: GPL-2.0-only
"""Unit tests for nekodrop's patched AirDrop engine."""
import gzip
import http.client
import io
import json
import os
import sys
import tempfile
import unittest
import zlib
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

if len(sys.argv) < 2:
    sys.exit('usage: test-engine-features.py <patched airdrop dir> [unittest args]')

sys.path.insert(0, sys.argv[1])
del sys.argv[1]

import engine  # noqa: E402
import receiver  # noqa: E402
import sender  # noqa: E402
import transfer  # noqa: E402


class LinkExtractionTests(unittest.TestCase):
    def test_plain_web_link(self):
        ask = {'TransferType': {'links': True}, 'Items': ['https://example.org/page']}
        self.assertEqual(transfer.extract_web_links(ask), ['https://example.org/page'])

    def test_bilibili_share_text_extracts_url(self):
        ask = {
            'TransferType': {'links': True},
            'Items': ['【实测 Windows 原生隔空投送】 https://b23.tv/abc1234）'],
        }
        self.assertEqual(transfer.extract_web_links(ask), ['https://b23.tv/abc1234'])

    def test_items_without_transfer_type_when_no_files(self):
        ask = {'Items': ['https://www.bilibili.com/video/BV1xx411c7mD']}
        self.assertEqual(
            transfer.extract_web_links(ask),
            ['https://www.bilibili.com/video/BV1xx411c7mD'],
        )

    def test_dict_item_with_url(self):
        ask = {'Items': [{'Title': 'Video', 'URL': 'https://b23.tv/xyz999'}]}
        self.assertEqual(transfer.extract_web_links(ask), ['https://b23.tv/xyz999'])

    def test_rejects_file_and_javascript_schemes(self):
        ask = {
            'TransferType': {'links': True},
            'Items': ['file:///C:/Windows/win.ini', 'javascript:alert(1)'],
        }
        self.assertEqual(transfer.extract_web_links(ask), [])

    def test_extracts_url_from_mixed_files_and_items(self):
        ask = {
            'TransferType': {'files': True},
            'Files': [{'FileName': 'cover.jpeg'}],
            'Items': ['【视频标题】 https://b23.tv/mixed123'],
        }
        self.assertEqual(transfer.extract_web_links(ask), ['https://b23.tv/mixed123'])

    def test_save_preview_icon_jpeg_and_rejects_junk(self):
        fake_jpg = b'\xff\xd8\xff\xe0' + b'\x00' * 32
        path = transfer.save_preview_icon({'FileIcon': fake_jpg}, 't1')
        self.assertTrue(path.endswith('.jpg'))
        self.assertTrue(os.path.isfile(path))
        os.unlink(path)
        self.assertEqual(transfer.save_preview_icon({'FileIcon': b'not an image at all!'}, 't2'), '')


class UploadCompletionTests(unittest.TestCase):
    archive = b''.join(transfer.cpio.write_archive([('./sample.txt', 0o100644, 5, 0, [b'hello'])]))

    def test_complete_codec_and_cpio_across_split_writes(self):
        compressed = zlib.compress(self.archive)
        bodies = [gzip.compress(self.archive),
                  len(compressed).to_bytes(4, 'big') + compressed,
                  (0x80000000 | len(self.archive)).to_bytes(4, 'big') + self.archive]
        for body in bodies:
            with self.subTest(prefix=body[:4]):
                watched = transfer.EndWatchingFile(io.BytesIO(), lambda: None)
                for byte in body[:-1]:
                    watched.write(bytes([byte]))
                    self.assertFalse(watched.at_stream_end)
                watched.write(body[-1:])
                self.assertTrue(watched.at_stream_end)
                watched.write(b'\x80')
                self.assertFalse(watched.at_stream_end)

    def receive(self, payload, tail, dest):
        # End-of-input models a silent, still-connected sender. Record which
        # timeout is active at the exact read that stalled.
        deadline = transfer.ReadDeadline()
        request = mock.Mock()
        request.timeout = deadline.idle_seconds
        request.settimeout.side_effect = lambda value: setattr(request, 'timeout', value)

        class Input(io.BytesIO):
            def read(self, size):
                data = super().read(size)
                if not data:
                    self.stalled_timeout = request.timeout
                    raise TimeoutError(request.timeout)
                return data

            def readline(self, size):
                data = super().readline(size)
                if not data.endswith(b'\n'):
                    raise TimeoutError(request.timeout)
                return data

        body = b'%x\r\n' % len(payload) + payload + b'\r\n' + tail
        handler = SimpleNamespace(request=request, rfile=Input(body), headers={},
                                  server=SimpleNamespace(settings=SimpleNamespace(dest=dest)))
        with tempfile.TemporaryFile() as raw:
            result = receiver.Handler.receive_archive(handler, raw, transfer.ReceiveBudget(dest, 30),
                                                      ('chunked', None), deadline, 'test', None)
        if not result[1]:
            self.assertEqual(handler.rfile.stalled_timeout, transfer.COMPLETE_CHUNK_WAIT_SECONDS)
        self.assertEqual(request.timeout, deadline.idle_seconds)
        return result

    def test_missing_and_explicit_terminators_store_identical_files(self):
        for tail in (b'', b'0\r\n\r\n'):
            with self.subTest(tail=tail), tempfile.TemporaryDirectory() as dest:
                names, ended = self.receive(gzip.compress(self.archive), tail, dest)
                self.assertEqual(names, ['sample.txt'])
                self.assertEqual(ended, bool(tail))
                self.assertEqual((Path(dest) / names[0]).read_bytes(), b'hello')

    def test_silent_partial_header_and_invalid_archives_do_not_publish(self):
        full = gzip.compress(self.archive)
        stored = (0x80000000 | len(self.archive)).to_bytes(4, 'big') + self.archive
        cut_block = zlib.compress(self.archive)[:-1]
        incomplete_then_stored = len(cut_block).to_bytes(4, 'big') + cut_block + stored
        for payload, tail in ((full, b'0'), (incomplete_then_stored, b''), (full[:-4], b''), (full + b'x', b''),
                              (stored + b'\x80', b''), (gzip.compress(self.archive[:32]), b'')):
            with self.subTest(length=len(payload), tail=tail), tempfile.TemporaryDirectory() as dest:
                with self.assertRaises(TimeoutError) as stall:
                    self.receive(payload, tail, dest)
                self.assertEqual(stall.exception.args, (transfer.READ_IDLE_TIMEOUT_SECONDS,))
                self.assertEqual(list(Path(dest).iterdir()), [])


class MediaCapabilitiesTests(unittest.TestCase):
    def tearDown(self):
        os.environ.pop('NEKODROP_MEDIA_MODE', None)

    def test_default_is_compatible_v1(self):
        os.environ.pop('NEKODROP_MEDIA_MODE', None)
        caps = json.loads(receiver._media_capabilities().decode())
        self.assertEqual(caps, {'Version': 1})

    def test_original_mode_advertises_heic_and_hevc(self):
        os.environ['NEKODROP_MEDIA_MODE'] = 'original'
        caps = json.loads(receiver._media_capabilities().decode())
        self.assertEqual(caps['Version'], 1)
        self.assertIn('hvc1', caps['Codecs'])
        self.assertIn('public.heic', caps['ContainerFormats'])


class BeaconCoordinationTests(unittest.TestCase):
    def setUp(self):
        sender.Beacon._owner = None
        sender.Beacon._refs = 0
        sender.Beacon._looking_refs = 0

    def tearDown(self):
        sender.Beacon._owner = None
        sender.Beacon._refs = 0
        sender.Beacon._looking_refs = 0

    def test_single_publisher_with_rising_edge_when_looking_joins_standby(self):
        started = []

        class FakeProc:
            def __init__(self, env):
                self.env = env
                self.stdout = mock.Mock()
                self.stdout.readline.return_value = sender.BEACON_READY + '\n'
                self.terminated = False

            def poll(self):
                return 0 if self.terminated else None

            def terminate(self):
                self.terminated = True

            def wait(self):
                return 0

        def fake_popen(cmd, **kwargs):
            proc = FakeProc(kwargs.get('env', {}))
            started.append(proc)
            return proc

        def read_text(path):
            with open(path, encoding='ascii') as handle:
                return handle.read().strip()

        with mock.patch.object(sender.subprocess, 'Popen', side_effect=fake_popen):
            with sender.Beacon(standby_pulse=60, role='standby') as standby:
                self.assertEqual(len(started), 1)
                mode_file = started[0].env['NEKODROP_BEACON_MODE']
                pulse_file = started[0].env['NEKODROP_BEACON_PULSE']
                self.assertEqual(read_text(mode_file), 'standby')
                self.assertFalse(os.path.exists(pulse_file))
                with sender.Beacon(role='looking') as looking:
                    # Must NOT spawn a second WinRT BLE publisher, MUST switch mode to
                    # looking, and MUST trigger a fresh 2.5 s rising-edge repulse.
                    self.assertEqual(len(started), 1)
                    self.assertTrue(looking.on)
                    self.assertEqual(read_text(mode_file), 'looking')
                    self.assertTrue(os.path.exists(pulse_file))
                # Exiting looking restores standby mode without killing standby publisher.
                self.assertFalse(started[0].terminated)
                self.assertEqual(read_text(mode_file), 'standby')
            self.assertTrue(started[0].terminated)

    def test_idle_peer_gone_does_not_repulse_ble(self):
        engine_path = os.path.join(os.path.dirname(sender.__file__), 'engine.py')
        with open(engine_path, encoding='utf-8') as handle:
            src = handle.read()
        self.assertNotIn("repulse_beacon('peer_gone')", src)
        self.assertNotIn('standby_pulse=60', src)
        self.assertIn("repulse_beacon('post_send')", src)
        self.assertIn("repulse_beacon('send_refused')", src)


class SendAskRetryTests(unittest.TestCase):
    def _make_sending(self, peer):
        events = mock.Mock()
        settings = SimpleNamespace(name='TestPC')
        looking = mock.Mock()
        looking.peer.return_value = peer
        looking.find.return_value = None
        sending = engine.Sending(events, settings, looking, context=None)
        watch = engine.SendWatch(events, 's1', 100)
        watch.peer_key = 'peer1'
        sending._watches['s1'] = watch
        return sending, watch, events, looking

    def test_timeout_identifies_stage_of_selected_send(self):
        peer = SimpleNamespace(address='fe80::1', port=8770, name='iPhone')
        ask_stages = ('tcp', 'tls', 'ask_send', 'ask_wait', 'ask_read')
        upload_stages = ('upload_send', 'upload_wait', 'upload_read')
        for urls in (None, ['https://example.org/']):
            files = [] if urls else sender.outgoing([__file__])
            for stage in ask_stages + (() if urls else upload_stages):
                with self.subTest(stage=stage, urls=bool(urls)):
                    sending, watch, events, _ = self._make_sending(peer)
                    sending.context = mock.Mock()
                    sock = mock.Mock()
                    ok = SimpleNamespace(status=200, read=lambda: b'')
                    timeout = TimeoutError('simulated network timeout')
                    read_timeout = SimpleNamespace(status=200, read=mock.Mock(side_effect=timeout))
                    if stage == 'tcp':
                        sock.connect.side_effect = timeout
                    elif stage == 'tls':
                        sending.context.wrap_socket.side_effect = timeout
                    # Keep Connection.connect, post_plist and both delivery paths real.
                    # Only replace I/O at the socket and HTTP boundaries.
                    request = mock.Mock(side_effect=[
                        timeout if stage == 'ask_send' else None,
                        timeout if stage == 'upload_send' else None,
                    ])
                    response = mock.Mock(side_effect=[
                        {'ask_wait': timeout, 'ask_read': read_timeout}.get(stage, ok),
                        {'upload_wait': timeout, 'upload_read': read_timeout}.get(stage, ok),
                    ])
                    with mock.patch.object(sender.socket, 'socket', return_value=sock), \
                            mock.patch.object(sender.Connection, 'request', request), \
                            mock.patch.object(sender.Connection, 'getresponse', response):
                        sending._run(watch, peer, files, 1, urls=urls)

                    reason = 'stalled' if stage in upload_stages else 'no_answer'
                    events.say.assert_any_call('send', id='s1', state='failed', total=100,
                                               reason=reason, stage=stage)
                    self.assertEqual(watch.was_accepted, stage in upload_stages)
                    sock.connect.assert_called_once_with((peer.address, peer.port, 0, 1))
                    paths = [call.args[1] for call in request.call_args_list]
                    expected_paths = [] if stage in ('tcp', 'tls') else ['/Ask']
                    if stage in upload_stages:
                        expected_paths.append('/Upload')
                    self.assertEqual(paths, expected_paths)

    def test_retries_remote_disconnected_before_ask_accepted(self):
        peer = SimpleNamespace(address='fe80::1', port=8770, name='iPhone')
        sending, watch, events, looking = self._make_sending(peer)
        calls = []

        def fake_deliver(addr, port, scope, ctx, name, files, w):
            calls.append(port)
            if len(calls) == 1:
                raise ConnectionRefusedError('refused')
            if len(calls) == 2:
                w.connected(SimpleNamespace(sock=None))
                raise http.client.RemoteDisconnected('Remote end closed connection without response')
            w.connected(SimpleNamespace(sock=None))
            w.accepted(100)
            return engine.sender.SENT

        with mock.patch.object(engine.sender, 'deliver', side_effect=fake_deliver), \
                mock.patch.object(engine.time, 'sleep'):
            sending._run(watch, peer, [], 1)

        self.assertEqual(len(calls), 3)
        looking.repulse_beacon.assert_any_call('send_refused')
        looking.repulse_beacon.assert_any_call('post_send')
        events.say.assert_any_call('send', id='s1', state=engine.sender.SENT, total=100, done=100)

    def test_does_not_retry_remote_disconnected_after_accepted(self):
        peer = SimpleNamespace(address='fe80::1', port=8770, name='iPhone')
        sending, watch, events, _ = self._make_sending(peer)
        calls = []

        def fake_deliver(addr, port, scope, ctx, name, files, w):
            calls.append(port)
            w.connected(SimpleNamespace(sock=None))
            w.accepted(100)
            raise http.client.RemoteDisconnected('Remote end closed connection without response')

        with mock.patch.object(engine.sender, 'deliver', side_effect=fake_deliver), \
                mock.patch.object(engine.time, 'sleep'):
            sending._run(watch, peer, [], 1)

        self.assertEqual(len(calls), 1)
        events.say.assert_any_call(
            'send', id='s1', state='failed', total=100, reason='broken',
            detail='Remote end closed connection without response',
        )

    def test_caps_ask_drop_retries_and_reports_broken(self):
        peer = SimpleNamespace(address='fe80::1', port=8770, name='iPhone')
        sending, watch, events, _ = self._make_sending(peer)
        calls = []

        def fake_deliver(addr, port, scope, ctx, name, files, w):
            calls.append(port)
            w.connected(SimpleNamespace(sock=None))
            raise http.client.RemoteDisconnected('Remote end closed connection without response')

        with mock.patch.object(engine.sender, 'deliver', side_effect=fake_deliver), \
                mock.patch.object(engine.time, 'sleep'):
            sending._run(watch, peer, [], 1)

        self.assertEqual(len(calls), 4)
        events.say.assert_any_call(
            'send', id='s1', state='failed', total=100, reason='broken',
            detail='Remote end closed connection without response',
        )

    def test_clears_reached_so_refused_after_ask_drop_still_retries(self):
        peer1 = SimpleNamespace(address='fe80::1', port=8770, name='iPhone')
        peer2 = SimpleNamespace(address='fe80::1', port=51234, name='iPhone')
        sending, watch, events, looking = self._make_sending(peer1)
        looking.peer.side_effect = [peer1, peer2]
        calls = []

        def fake_deliver(addr, port, scope, ctx, name, files, w):
            calls.append(port)
            if len(calls) == 1:
                w.connected(SimpleNamespace(sock=None))
                raise http.client.RemoteDisconnected('Remote end closed connection without response')
            if len(calls) == 2:
                raise ConnectionRefusedError('refused')
            w.connected(SimpleNamespace(sock=None))
            w.accepted(100)
            return engine.sender.SENT

        with mock.patch.object(engine.sender, 'deliver', side_effect=fake_deliver), \
                mock.patch.object(engine.time, 'sleep'):
            sending._run(watch, peer1, [], 1)

        self.assertEqual(calls, [8770, 8770, 51234])
        events.say.assert_any_call('send', id='s1', state=engine.sender.SENT, total=100, done=100)


class PeerAddressTests(unittest.TestCase):
    """An ask must name the sender's address, not only its display name."""

    class Recorder:
        def __init__(self):
            self.events = []

        def say(self, event, **fields):
            self.events.append({'event': event, **fields})

    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.heard = self.Recorder()
        settings = SimpleNamespace(ask=False, dest=self.folder.name)
        self.incoming = engine.Incoming(self.heard, settings)

    @staticmethod
    def ask(name, files=1):
        return {
            'SenderComputerName': name,
            'SenderModelName': 'iPhone',
            'Files': [{'FileName': f'item{number}.jpg', 'FileSize': 10,
                       'FileType': 'public.jpeg'} for number in range(files)],
        }

    def test_asked_incoming_and_stored_carry_the_sender_address(self):
        address = 'fe80::807e:34ff:fe56:c1c9'
        accepted = self.incoming.asked(self.ask('doubao-iPhobos'), address, lambda: False)
        self.assertIsNotNone(accepted)
        self.incoming.upload_started(accepted, 'upload-1', 10)
        self.incoming.upload_progress(accepted, 5)
        self.incoming.stored(accepted, ['item0.jpg'])
        for event in self.heard.events:
            if event['event'] in ('asked', 'answered', 'incoming', 'stored'):
                self.assertEqual((event['peer'], event['address']), (address, address),
                                 f"{event['event']} lost the sender address")

    def test_two_senders_with_one_name_keep_their_own_address(self):
        first, second = 'fe80::1', 'fe80::2'
        self.incoming.asked(self.ask('doubao-iPhobos'), first, lambda: False)
        self.incoming.asked(self.ask('doubao-iPhobos'), second, lambda: False)
        asked = [event for event in self.heard.events if event['event'] == 'asked']
        self.assertEqual([event['address'] for event in asked], [first, second])

    def test_upload_without_an_ask_still_carries_its_address(self):
        address = 'fe80::3'
        self.incoming.upload_started(None, 'upload-2', 10, address=address)
        for event in self.heard.events:
            self.assertEqual((event['peer'], event['address']), (address, address))

    def test_peer_event_reports_its_address(self):
        heard = self.Recorder()
        looking = engine.Looking(heard, None, None)
        key = 'fe80::807e:34ff:fe56:c1c9'
        peer = engine.Peer(key, 8770)
        looking._peers[key] = peer
        with mock.patch.object(sender, 'receiver_identity', return_value=('doubao-iPhobos', 'iPhone')):
            looking._probe(key, peer, None, engine.threading.Event())
        peer_event = next(event for event in heard.events if event['event'] == 'peer')
        self.assertEqual((peer_event['id'], peer_event['address']), (key, key))


class SendNativeUrlTests(unittest.TestCase):
    def test_outgoing_urls_validates_schemes(self):
        self.assertEqual(
            sender.outgoing_urls([' https://www.apple.com ', 'http://example.org/a?b=1']),
            ['https://www.apple.com', 'http://example.org/a?b=1'],
        )
        for bad in ([], ['file:///C:/Windows/win.ini'], ['javascript:alert(1)'], ['https://example.com has space']):
            with self.subTest(bad=bad):
                with self.assertRaises(sender.Unsendable) as ctx:
                    sender.outgoing_urls(bad)
                self.assertEqual(ctx.exception.kind, 'not_a_link')

    def test_link_ask_body_matches_apple_links_format(self):
        body = sender.link_ask_body('TestPC', ['https://www.apple.com'], 'TID-1')
        self.assertEqual(body['TransferID'], {'id': 'TID-1'})
        self.assertEqual(body['TransferType'], {'links': {}})
        self.assertEqual(body['BundleID'], 'com.apple.mobilesafari')
        self.assertEqual(body['SenderComputerName'], 'TestPC')
        self.assertEqual(body['Items'], ['https://www.apple.com'])
        self.assertEqual(body['Files'], [])
        self.assertFalse(body['ConvertMediaFormats'])

    def test_deliver_urls_completes_on_ask_200_without_upload(self):
        watch = mock.Mock()
        fake_conn = mock.Mock()
        with mock.patch.object(sender, 'Connection', return_value=fake_conn), \
                mock.patch.object(sender, 'post_plist', return_value=(200, b'')) as post:
            outcome = sender.deliver_urls('fe80::1', 8770, 1, None, 'TestPC', ['https://www.apple.com'], watch)
        self.assertEqual(outcome, sender.SENT)
        post.assert_called_once()
        self.assertEqual(post.call_args.args[1], '/Ask')
        self.assertEqual(post.call_args.args[2]['Items'], ['https://www.apple.com'])
        self.assertEqual(post.call_args.args[2]['TransferType'], {'links': {}})
        fake_conn.request.assert_not_called()
        watch.accepted.assert_called_once_with(0)
        fake_conn.close.assert_called_once()

    def test_deliver_urls_returns_declined_on_non_200(self):
        watch = mock.Mock()
        fake_conn = mock.Mock()
        with mock.patch.object(sender, 'Connection', return_value=fake_conn), \
                mock.patch.object(sender, 'post_plist', return_value=(417, b'')):
            outcome = sender.deliver_urls('fe80::1', 8770, 1, None, 'TestPC', ['https://www.apple.com'], watch)
        self.assertEqual(outcome, sender.DECLINED)
        watch.accepted.assert_not_called()
        fake_conn.close.assert_called_once()

    def test_sending_run_routes_urls_to_deliver_urls_with_retry(self):
        peer = SimpleNamespace(address='fe80::1', port=8770, name='iPad')
        events = mock.Mock()
        settings = SimpleNamespace(name='TestPC')
        looking = mock.Mock()
        looking.peer.return_value = peer
        looking.find.return_value = None
        sending = engine.Sending(events, settings, looking, context=None)
        watch = engine.SendWatch(events, 'u1', 0)
        watch.peer_key = 'peer1'
        sending._watches['u1'] = watch

        calls = []

        def fake_deliver_urls(addr, port, scope, ctx, name, urls, w):
            calls.append(urls)
            w.connected(SimpleNamespace(sock=None))
            if len(calls) == 1:
                raise http.client.RemoteDisconnected('closed before /Ask')
            w.accepted(0)
            return engine.sender.SENT

        with mock.patch.object(engine.sender, 'deliver_urls', side_effect=fake_deliver_urls), \
                mock.patch.object(engine.time, 'sleep'):
            sending._run(watch, peer, [], 1, urls=['https://www.apple.com'])

        self.assertEqual(len(calls), 2)
        self.assertEqual(calls[0], ['https://www.apple.com'])
        events.say.assert_any_call('send', id='u1', state=engine.sender.SENT, total=0, done=0)


if __name__ == '__main__':
    unittest.main()
