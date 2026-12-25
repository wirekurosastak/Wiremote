import 'dart:convert';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:wiremote/src/pairing.dart';
import 'package:wiremote/src/platform/native_io.dart';
import 'package:wiremote/src/protocol.dart';
import 'package:wiremote/src/screens.dart';

Map<String, Object?> j(String s) =>
    (jsonDecode(s) as Map).cast<String, Object?>();

void main() {
  group('PairingLink', () {
    const secret = 'K7QF-2MXD-0123-4567-89AB-CDEF-GHJK';

    test('the link the PC shows', () {
      final l = PairingLink.parse('https://192.168.1.50:8765/#$secret')!;
      expect((l.host, l.port), ('192.168.1.50', 8765));
      expect(l.code, 'K7QF2MXD');
      expect(l.shortFingerprint, '0123456789ABCDEFGHJK');
    });

    test('typed by hand: lower case, spaces, O for 0, no https', () {
      final l = PairingLink.parse(
        ' 192.168.1.50:8765/#k7qf2mxdOl234567%2089abcdefghjk ',
      )!;
      expect(l.code, 'K7QF2MXD');
      expect(
        l.shortFingerprint,
        '01234567'
        '89ABCDEFGHJK',
      );
    });

    test('rejects everything else', () {
      for (final bad in [
        '',
        'https://192.168.1.50:8765/',
        'https://192.168.1.50:8765/#$secret-X',
        'https://192.168.1.50:8765/#K7QF2MXD',
        'http://192.168.1.50:8765/#$secret',
        'https://192.168.1.50:8765/#${secret.replaceAll('K', 'U')}',
        'https:///#$secret',
        'http://192.168.1.50:8765/?token=abc',
        'my pc',
        '%',
      ]) {
        expect(PairingLink.parse(bad), isNull, reason: bad);
      }
    });

    test('fingerprint matching uses the first 100 bits, like the server', () {
      final hash = Uint8List.fromList([
        255,
        0,
        255,
        for (var i = 0; i < 29; i++) 0,
      ]);
      expect(base32(hash, 8), 'ZW0FY000');
      final link = PairingLink('h', 1, 'c', base32(hash, 20));
      expect(link.matches(hash), isTrue);
      expect(link.matches(Uint8List.fromList(hash)..[31] = 1), isTrue);
      expect(link.matches(Uint8List.fromList(hash)..[12] = 0x10), isFalse);
    });
  });

  test('magic packet', () {
    final p = magicPacket('30:56:0f:33:84:92')!;
    expect(p, hasLength(102));
    expect(p.sublist(0, 6), everyElement(255));
    expect(p.sublist(96), [0x30, 0x56, 0x0f, 0x33, 0x84, 0x92]);
    for (final bad in ['', '30:56', '30:56:0f:33:84:zz', '1:2:3:4:5:6:7']) {
      expect(magicPacket(bad), isNull);
    }
  });

  test('links in shared text', () {
    expect(findLink('https://example.com/a?b=c'), 'https://example.com/a?b=c');
    expect(findLink('A title\nhttp://example.com'), 'http://example.com');
    expect(findLink('https://a.com https://b.com'), isNull);
    expect(findLink('javascript:alert(1)'), isNull);
    expect(findLink('just text'), isNull);
  });

  test('sizes', () {
    expect([0, 999, 1000, 15400000, 2147483648].map(formatBytes), [
      '0 B', '999 B', '1.0 kB', '15 MB', '2.1 GB', //
    ]);
  });

  // Payloads below are copied from what the C# services serialize.
  group('server messages', () {
    test('volume', () {
      final v = VolumeState.fromJson(
        j('{"type":"volume","value":37,"muted":true}'),
      );
      expect(v.value, 37);
      expect(v.muted, isTrue);
    });

    test('devices and sessions', () {
      final d = parseDevices(
        j(
          '{"type":"devices","devices":[{"id":"alsa_output.pci","name":"Speakers","isDefault":true}]}',
        ),
      );
      expect(d.single.id, 'alsa_output.pci');
      expect(d.single.isDefault, isTrue);

      final s = parseSessions(
        j(
          '{"type":"sessions","sessions":[{"id":4242,"name":"Firefox","volume":80,"muted":false}]}',
        ),
      );
      expect(s.single.id, 4242);
      expect(s.single.volume, 80);
    });

    test('displays (camelCase from DisplayInfo)', () {
      final ds = DisplaysState.fromJson(
        j(
          '{"type":"displays","displays":['
          '{"id":"DP-1","name":"Dell","isActive":true,"isPrimary":true,"x":0,"y":0},'
          '{"id":"HDMI-A-1","name":"","isActive":false,"isPrimary":false,"x":0,"y":0}'
          '],"mode":"extend"}',
        ),
      );
      expect(ds.displays, hasLength(2));
      expect(ds.active.single.id, 'DP-1');
      expect(ds.displays[1].label, 'HDMI-A-1');
      expect(ds.mode, 'extend');
    });

    test('brightness', () {
      final b = BrightnessState.fromJson(
        j('{"type":"brightness","supported":false,"value":0}'),
      );
      expect(b.supported, isFalse);
    });

    test('now playing', () {
      final np = NowPlaying.fromJson(
        j(
          '{"type":"nowplaying","playing":true,"title":"Song",'
          '"artist":"Band","status":"paused","thumb":"/api/thumbnail?v=1"}',
        ),
      );
      expect(np.active, isTrue);
      expect(np.isPlaying, isFalse);
      expect(np.thumb, '/api/thumbnail?v=1');
      expect(
        NowPlaying.fromJson(j('{"type":"nowplaying","playing":false}')).active,
        isFalse,
      );
      expect(
        NowPlaying.fromJson(
          j('{"type":"nowplaying","playing":true,"title":"x","thumb":null}'),
        ).thumb,
        isNull,
      );
    });

    test('welcome', () {
      final f = PcFeatures.fromJson(
        j(
          '{"type":"welcome","features":{"clipboard":{"watchProblem":"No.","maxBytes":5},'
          '"commands":{"shell":true},"files":{"maxBytes":9,"devices":[{"id":"a","name":"Tab"}]}}}',
        ),
      );
      expect(f.clipboardProblem, isNull);
      expect(f.watchProblem, 'No.');
      expect(f.shellAllowed, isTrue);
      expect(f.otherDevices, [('a', 'Tab')]);
      // An odd answer must not crash the app.
      expect(PcFeatures.fromJson(j('{"features":[]}')).shellAllowed, isFalse);
    });

    test('long command output keeps its end', () {
      var run = CommandRun.fromJson(j('{"run":"1","name":"x"}'));
      for (var i = 0; i < 100; i++) {
        run = run.withOutput('$i ${'x' * 1000}\n');
      }
      expect(run.output.length, CommandRun.maxOutput);
      expect(run.output, contains('99 xxx'));
    });

    test('power timer', () {
      final now = DateTime(2026, 1, 1, 12);
      final t = PowerTimer.fromJson(
        j(
          '{"type":"timer","targetMs":1,"remaining":90,"action":"restart_bios"}',
        ),
        now,
      )!;
      expect(t.deadline, now.add(const Duration(seconds: 90)));
      expect(powerActionLabel(t.action), 'Restart to BIOS');
      expect(
        PowerTimer.fromJson(
          j(
            '{"type":"timer","targetMs":-1,"remaining":-1,"action":"cancelled"}',
          ),
          now,
        ),
        isNull,
      );
    });
  });
}
