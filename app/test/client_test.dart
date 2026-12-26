import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:crypto/crypto.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:wiremote/src/client.dart';
import 'package:wiremote/src/clipboard_sync.dart';
import 'package:wiremote/src/pairing.dart';
import 'package:wiremote/src/platform/native.dart';
import 'package:wiremote/src/platform/transport.dart';
import 'package:wiremote/src/settings.dart';
import 'package:wiremote/src/transfers.dart';

import 'pc.dart';

/// The app's networking against the real server.
void main() {
  late TestPc pc;
  late MemoryFiles files;

  setUp(() async {
    pc = await TestPc.start();
    files = MemoryFiles();
  });
  tearDown(() => pc.dispose());

  test('pairs, connects, and receives the PC state', () async {
    final client = await connectedClient(pc, files);
    expect(client.settings.pc!.name, isNotEmpty);
    expect(client.settings.pc!.fingerprint, hasLength(64));
    await until(() => client.nowPlaying.value.active);
    await until(() => client.volume.value != null);
    expect(client.volume.value!.value, 42);
    await until(() => client.displays.value != null);
    expect(client.displays.value!.active, hasLength(2));
    final art = await client.fetch(client.nowPlaying.value.thumb!);
    expect(art.sublist(1, 4), 'PNG'.codeUnits);
    client.command('set_volume', {'value': 12});
    await until(() => client.volume.value!.value == 12);
    expect(pc.calls, contains('volume 12'));
  });

  test(
    'refuses a PC with another certificate, for every kind of request',
    () async {
      final client = await connectedClient(pc, files);
      final real = client.settings.pc!;
      final impostor = await TestPc.start();
      addTearDown(impostor.dispose);
      final wrong = real.copyWith(port: impostor.port);
      final transport = client.transport;
      final mismatch = throwsA(isA<CertificateMismatch>());
      await expectLater(transport.connect(wrong), mismatch);
      await expectLater(transport.getBytes(wrong, '/api/thumbnail'), mismatch);
      await expectLater(
        transport.upload(
          wrong,
          'x',
          files.add('a', [1]),
          (_) {},
          CancelSignal(),
        ),
        mismatch,
      );
      await expectLater(
        transport.download(wrong, 'x', '', 'a', 1, (_) {}, CancelSignal()),
        mismatch,
      );
      // The link of one PC does not pair with another.
      final link = PairingLink.parse(await impostor.pairingLink())!;
      await expectLater(
        transport.pair(
          PairingLink(link.host, pc.port, link.code, link.shortFingerprint),
          deviceName: 'x',
          installId: 'x',
        ),
        mismatch,
      );
      // The app says so instead of trying forever.
      client.settings.updatePc(wrong);
      client.reconnect();
      await until(() => client.refusal.value == Refusal.certificate);
    },
  );

  test('a forged certificate that includes the real one is refused', () async {
    // The attacker sends their own certificate first and ours after it.
    final real = await connectedClient(pc, files);
    final dir = Directory.systemTemp.createTempSync('wiremote-forged-');
    addTearDown(() => dir.deleteSync(recursive: true));
    final socket = await SecureSocket.connect(
      '127.0.0.1',
      pc.port,
      onBadCertificate: (_) => true,
    );
    final ours = socket.peerCertificate!.pem;
    socket.destroy();
    Future<void> openssl(List<String> args) async {
      final r = await Process.run('openssl', args, workingDirectory: dir.path);
      expect(r.exitCode, 0, reason: '${r.stderr}');
    }

    const ec = [
      '-newkey',
      'ec',
      '-pkeyopt',
      'ec_paramgen_curve:P-256',
      '-nodes',
    ];
    await openssl([
      'req',
      '-x509',
      ...ec,
      '-keyout',
      'ca.key',
      '-out',
      'ca.crt',
      '-days',
      '5',
      '-subj',
      '/CN=Wiremote',
    ]);
    await openssl([
      'req',
      ...ec,
      '-keyout',
      'leaf.key',
      '-out',
      'leaf.csr',
      '-subj',
      '/CN=Wiremote',
    ]);
    await openssl([
      'x509',
      '-req',
      '-in',
      'leaf.csr',
      '-CA',
      'ca.crt',
      '-CAkey',
      'ca.key',
      '-CAcreateserial',
      '-out',
      'leaf.crt',
      '-days',
      '5',
    ]);
    final chain = File('${dir.path}/chain.pem')
      ..writeAsStringSync(
        '${File('${dir.path}/leaf.crt').readAsStringSync()}$ours',
      );
    final evil = await HttpServer.bindSecure(
      '127.0.0.1',
      0,
      SecurityContext()
        ..useCertificateChain(chain.path)
        ..usePrivateKey('${dir.path}/leaf.key'),
    );
    var requests = 0;
    evil.listen((r) => requests++, onError: (_) {});
    addTearDown(() => evil.close(force: true));
    final wrong = real.settings.pc!.copyWith(port: evil.port);
    await expectLater(
      real.transport.connect(wrong),
      throwsA(isA<CertificateMismatch>()),
    );
    await expectLater(
      real.transport.getBytes(wrong, '/'),
      throwsA(isA<CertificateMismatch>()),
    );
    expect(requests, 0, reason: 'the token must never leave the phone');
  });

  test(
    'a new address is saved only after the right PC answered there',
    () async {
      final client = await connectedClient(pc, files);
      final (dir, oldPort) = (pc.dir, pc.port);
      final impostor = await TestPc.start();
      addTearDown(impostor.dispose);
      await pc.kill();
      await until(() => !client.isOnline);
      // Somebody else claims to be our PC.
      client.tryAddress('127.0.0.1', impostor.port);
      await Future<void>.delayed(const Duration(milliseconds: 500));
      expect(client.settings.pc!.port, oldPort);
      expect(client.refusal.value, isNull);
      pc = await TestPc.start(dir: dir);
      expect(pc.port, isNot(oldPort));
      client.tryAddress('127.0.0.1', pc.port);
      await until(() => client.isOnline);
      expect(client.settings.pc!.port, pc.port);
    },
  );

  test('a used code is refused with a clear message', () async {
    final transport = IoTransport(files: files);
    final link = PairingLink.parse(await pc.pairingLink())!;
    Future<SavedPc> pair() =>
        transport.pair(link, deviceName: 'x', installId: 'x');
    await pair();
    await expectLater(
      pair(),
      throwsA(
        isA<ServerException>().having(
          (e) => e.message,
          'message',
          contains('already used'),
        ),
      ),
    );
  });

  test('a revoked phone stops trying and asks to pair again', () async {
    final client = await connectedClient(pc, files);
    await pc.cli(['devices', 'revoke', 'Test']);
    await until(() => client.refusal.value == Refusal.unauthorized);
    client.settings.addPc(await pc.pair(client.transport as IoTransport));
    client.reconnect();
    await until(() => client.isOnline);
    expect(client.refusal.value, isNull);
  });

  test(
    'a second connection of the same device does not start a fight',
    () async {
      final first = await connectedClient(pc, files);
      final second = WiremoteClient(first.settings, transport: first.transport)
        ..start();
      addTearDown(second.dispose);
      await until(() => second.isOnline);
      await until(() => first.refusal.value == Refusal.replaced);
      await Future<void>.delayed(const Duration(milliseconds: 600));
      expect(second.isOnline, isTrue);
    },
  );

  test('reconnects after the PC restarts, repeating only media buttons', () async {
    final client = await connectedClient(pc, files);
    final (port, dir) = (pc.port, pc.dir);
    await pc.kill();
    await until(() => !client.isOnline);

    final restarting = TestPc.start(dir: dir, port: port);
    // Pressed again and again while offline, so some are surely recent enough.
    final presses = Timer.periodic(const Duration(milliseconds: 100), (_) {
      if (client.isOnline) return;
      client.command('mute');
      client.command('set_volume', {'value': 99});
      client.command('power', {'action': 'shutdown', 'seconds': 0});
      client.command('type_text', {'text': 'secret'});
      client.command('key_press', {'key': 'enter'});
      client.command('mouse_click', {'button': 'left'});
      client.command('run_cancel', {'run': 'x'});
    });
    // Requests, such as commands, fail at once and are not kept.
    for (final type in [
      'run_saved',
      'run_shell',
      'open_url',
      'clipboard_set',
      'file_offer',
    ]) {
      await expectLater(
        client.request(type, {'command': 'x', 'line': 'x'}),
        throwsA(
          isA<ServerException>().having((e) => e.code, 'code', 'offline'),
        ),
      );
    }
    pc = await restarting;
    await until(() => client.isOnline);
    presses.cancel();
    await until(() => pc.calls.contains('mute'));
    await Future<void>.delayed(const Duration(milliseconds: 500));
    expect(pc.calls.toSet(), {'mute'});
  });

  test('what is pressed while Wi-Fi is away does not happen later', () async {
    final wifi = await FlakyNetwork.to(pc.port);
    addTearDown(wifi.close);
    final client = await connectedClient(pc, files, through: wifi.port);
    wifi.goDown();
    // The app cannot know yet, and still says "Online".
    expect(client.isOnline, isTrue);
    final answer = client.request('power', {'action': 'shutdown'});
    client.command('type_text', {'text': 'secret'});
    client.command('mouse_click', {'button': 'left'});
    final refused = expectLater(answer, throwsA(isA<ServerException>()));
    await Future<void>.delayed(const Duration(milliseconds: 6500));
    wifi.comeBack();
    await refused;
    await Future<void>.delayed(const Duration(milliseconds: 500));
    expect(pc.calls, isEmpty);
    // It recovers by itself and works again.
    await until(() => client.isOnline);
    client.command('set_volume', {'value': 7});
    await until(() => pc.calls.contains('volume 7'));
  });

  test('a cut during the handshake is not a wrong certificate', () async {
    final client = await connectedClient(pc, files);
    var attempts = 0;
    final cutting = await ServerSocket.bind('127.0.0.1', 0);
    addTearDown(cutting.close);
    cutting.listen((s) {
      attempts++;
      s.destroy();
    });
    client.settings.updatePc(client.settings.pc!.copyWith(port: cutting.port));
    client.reconnect();
    await until(() => attempts >= 3);
    expect(client.refusal.value, isNull);
  });

  test('a PC that accepts but never answers is tried again', () async {
    final silent = await ServerSocket.bind('127.0.0.1', 0);
    addTearDown(silent.close);
    var attempts = 0;
    silent.listen((s) => attempts++);
    final paired = await connectedClient(pc, files);
    paired.stop();
    final settings = Settings.memory()
      ..addPc(paired.settings.pc!.copyWith(port: silent.port));
    final client = WiremoteClient(
      settings,
      transport: paired.transport,
      loginTimeout: const Duration(milliseconds: 300),
    )..start();
    addTearDown(client.dispose);
    await until(() => attempts >= 3);
  });

  test('stop drops the connection and does not come back', () async {
    final client = await connectedClient(pc, files);
    client.stop();
    await until(() => pc.log.any((l) => l.contains('disconnected')));
    await Future<void>.delayed(const Duration(milliseconds: 600));
    expect(client.status.value, ConnectionStatus.offline);
    client.start();
    await until(() => client.isOnline);
  });

  test('a request that is cut off fails instead of waiting', () async {
    final client = await connectedClient(pc, files);
    final answer = client.request('clipboard_get');
    client.stop();
    await expectLater(answer, throwsA(isA<ServerException>()));
  });

  group('commands', () {
    test('saved and free-form, with output and cancel', () async {
      File('${pc.dir.path}/commands.json').writeAsStringSync(
        '[{"id":"hi","name":"Say hi","program":"echo","args":["hello"]}]',
      );
      final client = await connectedClient(pc, files);
      await until(() => client.commands.value?.commands.length == 1);
      await client.request('run_saved', {'command': 'hi'});
      await until(
        () => client.runs.value.isNotEmpty && !client.runs.value.last.isRunning,
      );
      expect(client.runs.value.last.output, 'hello\n');
      expect(client.runs.value.last.exitCode, 0);

      await expectLater(
        client.request('run_shell', {'line': 'echo x'}),
        throwsA(isA<ServerException>()),
      );
      expect(client.features.value.shellAllowed, isFalse);
      await pc.cli(['devices', 'allow-shell', 'Test']);
      await until(() => client.features.value.shellAllowed);
      await client.request('run_shell', {'line': 'echo go; sleep 60'});
      await until(() => client.runs.value.last.output.contains('go'));
      client.command('run_cancel', {'run': client.runs.value.last.id});
      await until(() => client.runs.value.last.outcome == 'cancelled');
    }, skip: Platform.isWindows ? 'uses Unix commands' : null);
  });

  group('clipboard', () {
    late WiremoteClient client;
    late FakeNative phone;
    late ClipboardSync sync;

    Future<void> set({bool toPc = false, bool fromPc = false}) async {
      client = await connectedClient(pc, files);
      phone = FakeNative();
      client.settings
        ..clipboardToPc = toPc
        ..clipboardFromPc = fromPc;
      sync = ClipboardSync(client, phone);
      addTearDown(sync.dispose);
      sync.onFocus(true);
      sync.onSettings();
      await Future<void>.delayed(const Duration(milliseconds: 200));
    }

    Iterable<String> sentToPc() =>
        pc.calls.where((c) => c.startsWith('clipboard '));

    test('nothing happens by itself while both switches are off', () async {
      await set();
      phone.clipboard = const ClipboardText('mine');
      sync.onFocus(false);
      sync.onFocus(true);
      pc.tell('copy "theirs"');
      await Future<void>.delayed(const Duration(milliseconds: 500));
      expect(sentToPc(), isEmpty);
      expect(phone.written, isEmpty);
      expect(await sync.sendToPc(), 'Sent to the PC.');
      expect(sentToPc(), ['clipboard mine']);
      expect(await sync.copyFromPc(), 'Copied from the PC.');
      expect(phone.written, ['mine']);
    });

    test('text goes both ways without echoes', () async {
      await set(toPc: true, fromPc: true);
      phone.clipboard = const ClipboardText('from the phone\nárvíz 😀');
      sync.onFocus(true);
      await until(() => sentToPc().isNotEmpty);
      pc.tell(r'copy "from the PC\r\nline"');
      await until(() => phone.written.isNotEmpty);
      expect(phone.written, ['from the PC\r\nline']);
      // Android may hand the text back with other line endings.
      phone.clipboard = const ClipboardText('from the PC\nline');
      for (var i = 0; i < 3; i++) {
        sync.onFocus(false);
        sync.onFocus(true);
      }
      await Future<void>.delayed(const Duration(milliseconds: 500));
      expect(sentToPc(), hasLength(1));
      expect(phone.written, hasLength(1));
    });

    test('after a break, the newer side wins', () async {
      await set(toPc: true, fromPc: true);
      pc.tell('copy "one"');
      await until(() => phone.written.length == 1);
      client.stop();
      sync.onFocus(false);
      pc.tell('copy "two"');
      await Future<void>.delayed(const Duration(milliseconds: 300));
      client.start();
      sync.onFocus(true);
      await until(() => phone.written.length == 2);
      expect(phone.written.last, 'two');
      // Copied on the phone while away: that must not be overwritten.
      client.stop();
      sync.onFocus(false);
      pc.tell('copy "old from PC"');
      await Future<void>.delayed(const Duration(milliseconds: 300));
      phone.clipboard = const ClipboardText('new on phone');
      client.start();
      sync.onFocus(true);
      await until(() => sentToPc().contains('clipboard new on phone'));
      await Future<void>.delayed(const Duration(milliseconds: 400));
      expect(phone.clipboard!.text, 'new on phone');
    });

    test('passwords and huge texts stay on the phone', () async {
      await set(toPc: true);
      final notices = <String>[];
      client.notices.stream.listen(notices.add);
      phone.clipboard = const ClipboardText('hunter2', sensitive: true);
      sync.onFocus(true);
      expect(await sync.sendToPc(), contains('password'));
      phone.clipboard = ClipboardText('x' * (1024 * 1024 + 1));
      sync.onFocus(true);
      await until(() => notices.isNotEmpty);
      sync.onFocus(true);
      await Future<void>.delayed(const Duration(milliseconds: 300));
      expect(notices, ['The clipboard text is too long to send.']);
      expect(sentToPc(), isEmpty);
    });

    // The smallest thing the PC takes for a picture.
    final png = base64Decode(
      'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGA'
      'WjR9awAAAABJRU5ErkJggg==',
    );

    test('pictures go both ways, but only by button', () async {
      await set(toPc: true, fromPc: true);
      pc.tell('copy_image ${base64Encode(png)}');
      phone.picture = ClipboardPicture(Uint8List.fromList([...png, 1]));
      sync.onFocus(false);
      sync.onFocus(true);
      await Future<void>.delayed(const Duration(milliseconds: 500));
      expect(sentToPc(), isEmpty);
      expect(phone.picture!.png, hasLength(png.length + 1));

      expect(await sync.copyFromPc(), 'Picture copied from the PC.');
      expect(phone.picture!.png, png);
      pc.tell('copy "x"');
      expect(await sync.sendToPc(), 'Picture sent to the PC.');
      expect(sentToPc(), ['clipboard image ${sha256.convert(png)}']);
      // Text is preferred when there is some.
      phone.clipboard = const ClipboardText('words');
      expect(await sync.sendToPc(), 'Sent to the PC.');
      expect(sentToPc().last, 'clipboard words');
    });

    test('a large picture arrives whole, a damaged one is refused', () async {
      await set();
      // Above what an ordinary answer may have.
      final large = Uint8List(12 * 1024 * 1024)..setAll(0, png);
      phone.picture = ClipboardPicture(large);
      expect(await sync.sendToPc(), 'Picture sent to the PC.');
      phone.picture = null;
      expect(await sync.copyFromPc(), 'Picture copied from the PC.');
      expect(sha256.convert(phone.picture!.png), sha256.convert(large));

      phone.picture = ClipboardPicture(Uint8List(100));
      await expectLater(sync.sendToPc(), throwsA(isA<ServerException>()));
      phone.picture = ClipboardPicture(Uint8List(33 * 1024 * 1024));
      expect(await sync.sendToPc(), contains('Send it as a file'));
      phone.picture = ClipboardPicture(Uint8List(0), sensitive: true);
      expect(await sync.sendToPc(), contains('password'));
      phone.picture = null;
      expect(await sync.sendToPc(), contains('no text or picture'));
      expect(sentToPc(), hasLength(1));
    });
  });

  group('files', () {
    late WiremoteClient client;
    late Transfers transfers;

    setUp(() async {
      client = await connectedClient(pc, files);
      transfers = Transfers(client);
      addTearDown(transfers.dispose);
    });

    Directory received() => Directory('${pc.dir.path}/files');
    List<int> data(int n) => List.generate(n, (i) => i * 7 % 256);

    test('several files arrive on the PC', () async {
      transfers.send([
        files.add('../a.txt', 'hi'.codeUnits),
        files.add('empty', []),
        files.add('big.bin', data(3000000)),
      ]);
      await until(() => !transfers.isBusy);
      expect(transfers.items.map((t) => t.state).toSet(), {TransferState.done});
      expect(File('${received().path}/a.txt').readAsStringSync(), 'hi');
      expect(File('${received().path}/empty').lengthSync(), 0);
      expect(
        File('${received().path}/big.bin').readAsBytesSync(),
        data(3000000),
      );
    });

    test('cancel stops an upload and leaves nothing behind', () async {
      final more = Completer<void>();
      files.sources['slow'] = () async* {
        yield data(300000);
        await more.future;
        yield data(700000);
      };
      transfers.send([
        const PickedFile('slow', 'slow', 1000000),
        files.add('next', [1]),
      ]);
      await until(() => transfers.items.last.bytes > 0);
      transfers.items.last.cancel();
      more.complete();
      await until(() => !transfers.isBusy);
      expect(transfers.items.last.message, 'Cancelled');
      expect(transfers.items.first.state, TransferState.done);
      await until(() => received().listSync().length == 1);
    });

    test('an offered file is saved, checked, and can be declined', () async {
      final source = File('${pc.dir.path}/doc.pdf')
        ..writeAsBytesSync(data(500000));
      await pc.cli(['send', source.path]);
      await until(() => client.offers.value.length == 1);
      expect(client.offers.value.single.size, 500000);
      transfers.accept(client.offers.value.single);
      await until(() => !transfers.isBusy);
      expect(
        transfers.items.single.state,
        TransferState.done,
        reason: transfers.items.single.message,
      );
      expect(files.saved['doc.pdf'], data(500000));
      expect(files.open, 0);
      expect(client.offers.value, isEmpty);

      await pc.cli(['send', source.path]);
      await until(() => client.offers.value.length == 1);
      transfers.decline(client.offers.value.single);
      client.reconnect();
      await until(() => client.isOnline);
      await Future<void>.delayed(const Duration(milliseconds: 200));
      expect(client.offers.value, isEmpty);
    });

    test('a download that stands still ends and can be tried again', () async {
      final wifi = await FlakyNetwork.to(pc.port);
      addTearDown(wifi.close);
      await pc.cli(['devices', 'revoke', 'Test']);
      final client = await connectedClient(
        pc,
        files,
        through: wifi.port,
        stallLimit: const Duration(seconds: 1),
      );
      final transfers = Transfers(client);
      addTearDown(transfers.dispose);
      final source = File('${pc.dir.path}/doc.pdf')
        ..writeAsBytesSync(data(40000000));
      await pc.cli(['send', source.path]);
      await until(() => client.offers.value.length == 1);
      transfers.accept(client.offers.value.single);
      await until(() => transfers.items.single.bytes > 0);
      wifi.goDown();
      await until(() => !transfers.isBusy);
      expect(files.open, 0);
      wifi.comeBack();
      await until(() => client.offers.value.length == 1);
      transfers.accept(client.offers.value.single);
      await until(() => !transfers.isBusy);
      expect(files.saved['doc.pdf']!.length, 40000000);
    });

    test('a short gap does not fail the files still in line', () async {
      transfers.send([
        for (var i = 0; i < 6; i++) files.add('f$i', data(1000)),
      ]);
      client.reconnect();
      await until(() => !transfers.isBusy);
      final states = transfers.items.map((t) => t.state).toList();
      // At most the one that was on its way when the connection broke.
      expect(
        states.where((s) => s == TransferState.failed).length,
        lessThan(2),
      );
    });

    test('cancelling a waiting file shows at once', () async {
      final more = Completer<void>();
      files.sources['slow'] = () async* {
        await more.future;
        yield data(10);
      };
      transfers.send([
        const PickedFile('slow', 'slow', 10),
        files.add('next', [1]),
      ]);
      transfers.items.first.cancel();
      expect(transfers.items.first.message, 'Cancelled');
      more.complete();
      await until(() => !transfers.isBusy);
      expect(File('${received().path}/next').existsSync(), isFalse);
    });

    test('a file that changed on the PC is reported', () async {
      final source = File('${pc.dir.path}/doc.pdf')..writeAsBytesSync([1]);
      await pc.cli(['send', source.path]);
      await until(() => client.offers.value.length == 1);
      source.writeAsBytesSync([1, 2]);
      transfers.accept(client.offers.value.single);
      await until(() => !transfers.isBusy);
      expect(transfers.items.single.message, contains('changed or deleted'));
      expect(files.open, 0);
    });

    test('losing the PC in the middle fails cleanly', () async {
      files.sources['slow'] = () async* {
        yield data(300000);
        await Future<void>.delayed(const Duration(milliseconds: 700));
        yield data(700000);
      };
      transfers.send([const PickedFile('slow', 'slow', 1000000)]);
      await until(() => transfers.items.single.bytes > 0);
      final dir = pc.dir;
      await pc.kill();
      await until(() => !transfers.isBusy);
      expect(transfers.items.single.state, TransferState.failed);
      pc = await TestPc.start(dir: dir);
      await until(() => received().listSync().isEmpty);
    });
  });

  test('settings keep several PCs apart', () {
    final settings = Settings.memory();
    SavedPc make(String id) =>
        SavedPc(name: id, host: 'h', port: 1, fingerprint: id, token: 't$id');
    settings
      ..addPc(make('a'))
      ..addPc(make('b'));
    expect(settings.pc!.name, 'b');
    settings.selectPc(settings.pcs.first);
    expect(settings.pc!.token, 'ta');
    settings.updatePc(settings.pc!.copyWith(host: 'new'));
    expect(settings.pcs.map((p) => p.host), ['new', 'h']);
    settings.removePc(settings.pc!);
    expect(settings.pc!.name, 'b');
    settings.removePc(settings.pc!);
    expect(settings.pc, isNull);
  });
}
