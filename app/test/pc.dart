import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:wiremote/src/client.dart';
import 'package:wiremote/src/pairing.dart';
import 'package:wiremote/src/platform/native.dart';
import 'package:wiremote/src/platform/transport_io.dart';
import 'package:wiremote/src/settings.dart';

/// The real server with a fake operating system, started as its own process.
class TestPc {
  TestPc._(this._process, this.dir);

  static File get _program {
    final suffix = Platform.isWindows
        ? 'net10.0-windows10.0.19041.0/Wiremote.TestHost.exe'
        : 'net10.0/Wiremote.TestHost';
    final file = File('../server.testhost/bin/Debug/$suffix');
    if (!file.existsSync()) {
      fail('Build the test server first: dotnet build server.testhost');
    }
    return file.absolute;
  }

  static Future<TestPc> start({Directory? dir, int port = 0}) async {
    dir ??= Directory.systemTemp.createTempSync('wiremote-app-test-');
    final process = await Process.start(_program.path, [
      '--data-dir',
      dir.path,
      '--port',
      '$port',
    ]);
    final pc = TestPc._(process, dir);
    pc._lines = process.stdout
        .transform(utf8.decoder)
        .transform(const LineSplitter())
        .listen(pc._onLine);
    process.stderr.transform(utf8.decoder).listen((t) => pc.log.add(t));
    await until(() => pc.port != 0, () => 'no start:\n${pc.log.join('\n')}');
    return pc;
  }

  final Process _process;
  final Directory dir;
  late StreamSubscription<String> _lines;
  final log = <String>[];

  /// What the fake system was asked to do.
  final calls = <String>[];
  int port = 0;

  void _onLine(String line) {
    log.add(line);
    if (line.startsWith('call ')) {
      calls.add(jsonDecode(line.substring(5)) as String);
    }
    final m = RegExp(r'running on port (\d+)').firstMatch(line);
    if (m != null) port = int.parse(m.group(1)!);
  }

  Future<String> cli(List<String> args) async {
    final r = await Process.run(_program.path, [
      'cli',
      ...args,
      '--data-dir',
      dir.path,
    ], stdoutEncoding: utf8);
    return '${r.stdout}${r.stderr}';
  }

  /// Runs `wiremote pair` and returns the link it shows.
  Future<String> pairingLink() async {
    final p = await Process.start(_program.path, [
      'cli',
      'pair',
      '--data-dir',
      dir.path,
    ]);
    final link = Completer<String>();
    p.stdout.transform(utf8.decoder).transform(const LineSplitter()).listen((
      line,
    ) {
      final m = RegExp(r'https://\S+#\S+').firstMatch(line);
      if (m != null && !link.isCompleted) link.complete(m.group(0));
    });
    addTearDown(p.kill);
    return link.future.timeout(const Duration(seconds: 10));
  }

  Future<SavedPc> pair(IoTransport transport, {String name = 'Test'}) async =>
      transport.pair(
        PairingLink.parse(await pairingLink())!,
        deviceName: name,
        installId: 'install-$name',
      );

  /// Something happens on the PC, e.g. `copy "text"` or `volume 5`.
  void tell(String command) => _process.stdin.writeln(command);

  /// Ends the server like a power cut.
  Future<void> kill() async {
    _process.kill(ProcessSignal.sigkill);
    await _process.exitCode;
    await _lines.cancel();
  }

  Future<void> dispose() async {
    await kill();
    dir.deleteSync(recursive: true);
  }
}

/// A network between the app and the PC that can go away for a while, as Wi-Fi
/// does: nothing is lost, it only arrives later.
class FlakyNetwork {
  FlakyNetwork._(this._server);

  static Future<FlakyNetwork> to(int port) async {
    final n = FlakyNetwork._(await ServerSocket.bind('127.0.0.1', 0));
    n._server.listen((app) async {
      final pc = await Socket.connect('127.0.0.1', port);
      n._sockets.addAll([app, pc]);
      for (final (from, to) in [(app, pc), (pc, app)]) {
        final s = from.listen(
          to.add,
          onDone: to.destroy,
          onError: (Object _) => to.destroy(),
        );
        to.done.ignore();
        n._flows.add(s);
        if (n._down) s.pause();
      }
    });
    return n;
  }

  final ServerSocket _server;
  final _sockets = <Socket>[];
  final _flows = <StreamSubscription<Uint8List>>[];
  bool _down = false;
  int get port => _server.port;

  void goDown() {
    _down = true;
    for (final f in _flows) {
      f.pause();
    }
  }

  void comeBack() {
    _down = false;
    for (final f in _flows) {
      if (f.isPaused) f.resume();
    }
  }

  Future<void> close() async {
    await _server.close();
    for (final s in _sockets) {
      s.destroy();
    }
  }
}

Future<void> until(
  bool Function() condition, [
  String Function()? message,
  Duration timeout = const Duration(seconds: 10),
]) async {
  final end = DateTime.now().add(timeout);
  while (!condition()) {
    if (DateTime.now().isAfter(end)) fail(message?.call() ?? 'timed out');
    await Future<void>.delayed(const Duration(milliseconds: 10));
  }
}

/// Files in memory instead of Android's file access.
class MemoryFiles extends NativeFiles {
  final sources = <String, Stream<List<int>> Function()>{};
  final saved = <String, Uint8List>{};
  int open = 0;

  PickedFile add(String name, List<int> content) {
    sources[name] = () => Stream.value(content);
    return PickedFile(name, name, content.length);
  }

  @override
  Stream<List<int>> read(PickedFile file) => sources[file.uri]!();

  @override
  Future<NewDownload> create(String name) async {
    open++;
    return _MemoryDownload(this, name);
  }
}

class _MemoryDownload extends NewDownload {
  _MemoryDownload(this._files, this._name) : super(0);
  final MemoryFiles _files;
  final String _name;
  final _bytes = BytesBuilder();

  @override
  Future<void> write(Uint8List bytes) async => _bytes.add(bytes);

  @override
  Future<String> finish() async {
    _files.open--;
    _files.saved[_name] = _bytes.takeBytes();
    return _name;
  }

  @override
  Future<void> discard() async => _files.open--;
}

/// A phone with its own clipboard.
class FakeNative extends Native {
  ClipboardText? clipboard;
  ClipboardPicture? picture;
  final written = <String>[];
  Incoming? incoming;
  List<PickedFile> picked = [];
  bool allowService = true;
  bool serviceRunning = false;

  @override
  bool get canPickFiles => true;
  @override
  bool get canReceiveFiles => true;
  @override
  bool get canStayConnected => true;
  @override
  Future<String> deviceName() async => 'Fake phone';
  @override
  Future<ClipboardText?> readClipboard() async => clipboard;
  @override
  Future<void> writeClipboard(String text) async {
    written.add(text);
    clipboard = ClipboardText(text);
  }

  @override
  bool get canCopyPictures => true;
  @override
  Future<ClipboardPicture?> readClipboardPicture(int maxBytes) async => picture;
  @override
  Future<void> writeClipboardPicture(Uint8List png) async {
    clipboard = null;
    picture = ClipboardPicture(png);
  }

  @override
  Future<List<PickedFile>> pickFiles() async => picked;
  @override
  Future<Incoming?> takeIncoming() async {
    final i = incoming;
    incoming = null;
    return i;
  }

  @override
  Future<bool> startService() async => serviceRunning = allowService;
  @override
  Future<void> stopService() async => serviceRunning = false;
}

Future<WiremoteClient> connectedClient(
  TestPc pc,
  MemoryFiles files, {
  int? through,
  Duration stallLimit = const Duration(seconds: 45),
}) async {
  final transport = IoTransport(files: files, stallLimit: stallLimit);
  final settings = Settings.memory()..addPc(await pc.pair(transport));
  if (through != null) {
    settings.updatePc(settings.pc!.copyWith(port: through));
  }
  final client = WiremoteClient(settings, transport: transport)..start();
  addTearDown(client.dispose);
  await until(
    () => client.isOnline,
    () => '${client.refusalMessage} ${pc.log}',
  );
  return client;
}
