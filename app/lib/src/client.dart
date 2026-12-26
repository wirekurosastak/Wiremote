import 'dart:async';
import 'dart:convert';
import 'dart:math' as math;

import 'package:flutter/foundation.dart';

import 'pairing.dart';
import 'platform/transport.dart';
import 'protocol.dart';
import 'settings.dart';

enum ConnectionStatus { offline, connecting, online }

/// Why the app does not connect until the user does something.
enum Refusal { unauthorized, updateNeeded, replaced, certificate }

/// The only messages that are sent again after a reconnect: harmless button
/// presses. Everything else, above all power, typing and commands, is lost
/// rather than carried out at a moment the user does not expect.
const _replayable = {
  'mute',
  'media_play_pause',
  'media_previous',
  'media_next',
};

/// No notice when these get lost: they repeat all the time or only clean up.
const _silent = {
  'mouse_move',
  'mouse_scroll',
  'mouse_up',
  'set_volume',
  'set_session_volume',
  'set_brightness',
  'clipboard_watch',
  'file_cancel',
};

class _Queued {
  _Queued(this.message) : at = DateTime.now();
  final Map<String, Object?> message;
  final DateTime at;
}

/// The connection to the PC in use, plus the state that PC reports.
class WiremoteClient {
  WiremoteClient(
    this.settings, {
    Transport? transport,
    this.loginTimeout = const Duration(seconds: 10),
  }) : transport = transport ?? createTransport();

  static const appVersion = '1.1.0';

  final Settings settings;
  final Duration loginTimeout;
  final Transport transport;

  final status = ValueNotifier(ConnectionStatus.offline);
  final refusal = ValueNotifier<Refusal?>(null);

  /// Text for [refusal].
  String refusalMessage = '';

  final features = ValueNotifier(const PcFeatures());
  final volume = ValueNotifier<VolumeState?>(null);
  final devices = ValueNotifier<List<AudioDevice>?>(null);
  final sessions = ValueNotifier<List<AudioSession>>(const []);
  final displays = ValueNotifier<DisplaysState?>(null);
  final brightness = ValueNotifier<BrightnessState?>(null);
  final nowPlaying = ValueNotifier<NowPlaying>(NowPlaying.none);
  final timer = ValueNotifier<PowerTimer?>(null);
  final commands = ValueNotifier<CommandList?>(null);
  final runs = ValueNotifier<List<CommandRun>>(const []);
  final offers = ValueNotifier<List<FileOffer>>(const []);

  /// Short messages for the user, e.g. errors from the PC.
  final notices = StreamController<String>.broadcast();

  /// Called for clipboard text the PC sent by itself.
  void Function(String text)? onClipboard;

  /// Called with the transfer's id when the PC gave up on it.
  void Function(String transfer, String message)? onTransferFailed;

  /// An address the PC may have moved to. Saved only once that PC answered
  /// with the right certificate, because anyone can announce an address.
  SavedPc? _candidate;
  final _wrongAddresses = <String>{};

  MessageSocket? _socket;
  SavedPc? _pc;
  bool _connecting = false;
  bool _active = false;
  int _generation = 0;
  int _failures = 0;
  int _nextId = 1;
  Timer? _reconnectTimer;
  Timer? _loginTimer;

  /// Wall-clock time, because other clocks stop while the phone sleeps.
  DateTime _welcomedAt = DateTime.now();
  Timer? _pingTimer;
  Timer? _pongWatchdog;
  final List<_Queued> _queue = [];
  final Map<int, Completer<Map<String, Object?>>> _pending = {};

  bool get isOnline => status.value == ConnectionStatus.online;

  /// Start (or keep) connecting. Called when the app comes to the foreground.
  void start() {
    _active = true;
    if (refusal.value == Refusal.replaced) refusal.value = null;
    _connect();
  }

  /// Try another address for the PC in use, e.g. one found on the network.
  void tryAddress(String host, int port) {
    final pc = settings.pc;
    if (!_active ||
        pc == null ||
        isOnline ||
        _wrongAddresses.contains('$host:$port') ||
        (refusal.value != null && refusal.value != Refusal.certificate)) {
      return;
    }
    _reconnectTimer?.cancel();
    _teardown();
    refusal.value = null;
    _candidate = pc.copyWith(host: host, port: port);
    _connect();
  }

  /// Drop the connection and stop reconnecting. Called when the app is hidden.
  void stop() {
    _active = false;
    _reconnectTimer?.cancel();
    _teardown();
  }

  /// Reconnect now, e.g. after another PC was chosen.
  void reconnect() {
    _reconnectTimer?.cancel();
    _teardown();
    _failures = 0;
    refusal.value = null;
    _queue.clear();
    _candidate = null;
    _wrongAddresses.clear();
    if (settings.pc?.fingerprint != _pc?.fingerprint) _forgetState();
    if (_active) _connect();
  }

  void dispose() {
    stop();
    notices.close();
  }

  /// What another PC reported means nothing for the new one.
  void _forgetState() {
    features.value = const PcFeatures();
    volume.value = null;
    devices.value = null;
    sessions.value = const [];
    displays.value = null;
    brightness.value = null;
    nowPlaying.value = NowPlaying.none;
    timer.value = null;
    commands.value = null;
    runs.value = const [];
    offers.value = const [];
  }

  SavedPc get _paired =>
      settings.pc ??
      (throw const ServerException('failed', 'No PC is paired.'));

  Future<Uint8List> fetch(String path, {int maxBytes = defaultMaxAnswer}) =>
      transport.getBytes(_paired, path, maxBytes: maxBytes);

  Future<void> put(String path, Uint8List bytes) =>
      transport.putBytes(_paired, path, bytes);

  /// Send a message that needs no answer. While offline, media buttons are
  /// kept for two seconds; everything else is dropped.
  void command(String type, [Map<String, Object?> args = const {}]) {
    final message = <String, Object?>{'type': type, ...args};
    if (isOnline) {
      _send(message);
      return;
    }
    if (_replayable.contains(type)) {
      _queue.add(_Queued(message));
      if (_queue.length > 5) _queue.removeAt(0);
    } else if (!_silent.contains(type)) {
      notices.add('Not done: the PC is not connected.');
    }
    if (_active && _socket == null && !_connecting) {
      _reconnectTimer?.cancel();
      _connect();
    }
  }

  /// Send a message and wait for the PC's answer. Never kept while offline and
  /// never sent again: when the connection drops, the future fails and it is
  /// unknown whether the PC did it.
  Future<Map<String, Object?>> request(
    String type, [
    Map<String, Object?> args = const {},
  ]) {
    if (!isOnline) {
      return Future.error(
        const ServerException('offline', 'The PC is not connected.'),
      );
    }
    final id = _nextId++;
    final answer = Completer<Map<String, Object?>>();
    _pending[id] = answer;
    _send({'type': type, 'id': id, ...args});
    return answer.future
        .timeout(
          const Duration(seconds: 15),
          onTimeout: () =>
              throw const ServerException('timeout', 'The PC did not answer.'),
        )
        .whenComplete(() => _pending.remove(id));
  }

  /// `t` is the time since the welcome. Data sent into a Wi-Fi gap arrives when
  /// the network is back; the PC sees from `t` that it is late and drops it.
  void _send(Map<String, Object?> message) {
    try {
      final t = DateTime.now().difference(_welcomedAt).inMilliseconds;
      _socket!.send(jsonEncode({...message, if (isOnline) 't': t}));
    } catch (_) {
      // The close event follows and starts the reconnect.
    }
  }

  Future<void> _connect() async {
    _reconnectTimer?.cancel();
    final candidate = _candidate;
    _candidate = null;
    final pc = candidate ?? settings.pc;
    if (!_active ||
        pc == null ||
        _socket != null ||
        _connecting ||
        refusal.value != null) {
      return;
    }
    _connecting = true;
    _pc = pc;
    final gen = ++_generation;
    status.value = ConnectionStatus.connecting;
    // Covers everything up to the welcome; no other limit does.
    _loginTimer = Timer(loginTimeout, () => _onClosed(gen));
    try {
      final socket = await transport.connect(pc);
      if (gen != _generation || !_active) {
        socket.close();
        return;
      }
      _connecting = false;
      _socket = socket;
      socket.messages.listen(
        (text) => _onMessage(gen, text),
        onDone: () => _onClosed(gen),
        onError: (Object _) => _onClosed(gen),
        cancelOnError: true,
      );
      _send({
        'type': 'hello',
        'protocol': protocolVersion,
        'app': appVersion,
        'token': pc.token,
      });
    } catch (e) {
      if (gen != _generation) return;
      _connecting = false;
      _loginTimer?.cancel();
      status.value = ConnectionStatus.offline;
      if (e is CertificateMismatch && candidate != null) {
        _wrongAddresses.add('${pc.host}:${pc.port}');
        _scheduleReconnect();
      } else if (e is CertificateMismatch) {
        _refuse(Refusal.certificate, e.toString());
      } else {
        _scheduleReconnect();
      }
    }
  }

  void _refuse(Refusal reason, String message) {
    refusalMessage = message;
    _teardown();
    refusal.value = reason;
  }

  void _onClosed(int gen) {
    if (gen != _generation) return;
    _teardown();
    _scheduleReconnect();
  }

  /// Forget the current socket. Late events from it are ignored via
  /// [_generation].
  void _teardown() {
    _generation++;
    _connecting = false;
    _loginTimer?.cancel();
    _pingTimer?.cancel();
    _pongWatchdog?.cancel();
    final s = _socket;
    _socket = null;
    s?.close();
    status.value = ConnectionStatus.offline;
    for (final p in [..._pending.values]) {
      if (!p.isCompleted) {
        p.completeError(
          const ServerException('offline', 'The connection was lost.'),
        );
      }
    }
    _pending.clear();
  }

  void _scheduleReconnect() {
    _reconnectTimer?.cancel();
    if (!_active || refusal.value != null) return;
    // 250 ms first (instant reconnect after a blip), backing off to 2 s, and
    // to 15 s when the PC has been away for a while, to save the battery.
    final ms = _failures > 30
        ? 15000
        : math.min(2000, 250 * (1 << math.min(_failures, 3)));
    _failures++;
    _reconnectTimer = Timer(Duration(milliseconds: ms), _connect);
  }

  void _startPing(int gen) {
    _pingTimer?.cancel();
    _pingTimer = Timer.periodic(const Duration(seconds: 10), (_) {
      if (gen != _generation || _socket == null) return;
      _send({'type': 'ping'});
      _pongWatchdog?.cancel();
      _pongWatchdog = Timer(const Duration(seconds: 5), () {
        // Half-open socket (Wi-Fi dropped, PC asleep): reconnect.
        if (gen == _generation) _onClosed(gen);
      });
    });
  }

  void _onMessage(int gen, String text) {
    if (gen != _generation) return;
    final Map<String, Object?> msg;
    try {
      msg = (jsonDecode(text) as Map).cast<String, Object?>();
    } catch (_) {
      return;
    }

    // An answer to a request goes to whoever asked.
    final id = msg['id'];
    final waiting = id is int ? _pending.remove(id) : null;
    if (waiting != null) {
      if (msg['type'] == 'error') {
        if (msg['code'] == 'late') _onLate(gen);
        waiting.completeError(
          ServerException('${msg['code']}', _sentence('${msg['message']}')),
        );
        return;
      }
      waiting.complete(msg);
    }

    switch (msg['type']) {
      case 'pong':
        _pongWatchdog?.cancel();
      case 'welcome':
        _onWelcome(gen, msg);
      case 'denied':
        _onDenied(msg);
      case 'error':
        if (msg['code'] == 'late') _onLate(gen);
        if (waiting == null) notices.add(_sentence('${msg['message']}'));
      case 'volume':
        volume.value = VolumeState.fromJson(msg);
      case 'devices':
        devices.value = parseDevices(msg);
      case 'sessions':
        sessions.value = parseSessions(msg);
      case 'displays':
        displays.value = DisplaysState.fromJson(msg);
      case 'brightness':
        brightness.value = BrightnessState.fromJson(msg);
      case 'nowplaying':
        nowPlaying.value = NowPlaying.fromJson(msg);
      case 'timer':
        timer.value = PowerTimer.fromJson(msg, DateTime.now());
      case 'commands':
        commands.value = CommandList.fromJson(msg);
      case 'runs':
        runs.value = parseRuns(msg);
      case 'run_started':
        runs.value = [...runs.value, parseRun(msg)];
      case 'run_output':
        _updateRun(msg, (r) => r.withOutput('${msg['text']}'));
      case 'run_ended':
        _updateRun(msg, (r) => r.ended(msg));
      case 'clipboard':
        if (waiting == null) onClipboard?.call('${msg['text']}');
      case 'file_offer':
        final offer = FileOffer.fromJson(msg);
        offers.value = [
          ...offers.value.where((o) => o.transfer != offer.transfer),
          offer,
        ];
      case 'file_failed':
        final transfer = '${msg['transfer']}';
        dropOffer(transfer);
        onTransferFailed?.call(transfer, _sentence('${msg['message']}'));
    }
  }

  /// If the connection is fine but the clocks jumped, starting over fixes it.
  void _onLate(int gen) => scheduleMicrotask(() => _onClosed(gen));

  /// Waits for the connection, e.g. after the app was in the background.
  Future<bool> waitOnline(Duration limit) async {
    final end = DateTime.now().add(limit);
    while (!isOnline && refusal.value == null && DateTime.now().isBefore(end)) {
      await Future<void>.delayed(const Duration(milliseconds: 100));
    }
    return isOnline;
  }

  static String _sentence(String s) => s.isEmpty
      ? s
      : '${s[0].toUpperCase()}${s.substring(1)}.'.replaceAll(
          RegExp(r'\.+$'),
          '.',
        );

  void _updateRun(Map<String, Object?> msg, CommandRun Function(CommandRun) f) {
    runs.value = [for (final r in runs.value) r.id == msg['run'] ? f(r) : r];
  }

  void dropOffer(String transfer) =>
      offers.value = [...offers.value.where((o) => o.transfer != transfer)];

  void _onWelcome(int gen, Map<String, Object?> msg) {
    features.value = PcFeatures.fromJson(msg);
    if (isOnline) return; // only the permissions changed
    _loginTimer?.cancel();
    _welcomedAt = DateTime.now();
    // The PC offers again whatever is still waiting.
    offers.value = const [];
    _failures = 0;
    status.value = ConnectionStatus.online;
    _startPing(gen);
    final now = DateTime.now();
    final recent = _queue
        .where((q) => now.difference(q.at) < const Duration(seconds: 2))
        .toList();
    _queue.clear();
    for (final q in recent) {
      _send(q.message);
    }
    _wrongAddresses.clear();
    final pc = _pc;
    final macs = msg['macs'];
    if (pc != null &&
        macs is List &&
        pc.fingerprint == settings.pc?.fingerprint) {
      final list = macs.whereType<String>().toList();
      final name = msg['name'] is String ? msg['name'] as String : pc.name;
      if (pc.host != settings.pc!.host ||
          pc.port != settings.pc!.port ||
          name != pc.name ||
          (list.isNotEmpty && !listEquals(list, pc.macs))) {
        settings.updatePc(
          pc.copyWith(name: name, macs: list.isEmpty ? null : list),
        );
      }
    }
  }

  void _onDenied(Map<String, Object?> msg) {
    switch (msg['reason']) {
      case 'update_needed':
        _refuse(Refusal.updateNeeded, updateMessage('${msg['update']}'));
      case 'replaced':
        _refuse(Refusal.replaced, 'Wiremote was opened somewhere else.');
      default:
        _refuse(
          Refusal.unauthorized,
          'The PC does not know this device. Pair it again.',
        );
    }
  }
}
