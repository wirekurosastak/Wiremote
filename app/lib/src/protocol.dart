// Message models for the Wiremote protocol, version 2.
//
// JSON over a WebSocket. The app sends `{"type": ..., "id": ...}`, the PC
// pushes state and answers with the same id. See docs/PLAN.md, section 5.

import 'dart:convert';

import 'platform/transport.dart';

/// Must match `Wire.Version` on the server.
const int protocolVersion = 2;

String hex(List<int> bytes) =>
    bytes.map((b) => b.toRadixString(16).padLeft(2, '0')).join();

List<int> unhex(String s) => [
  for (var i = 0; i + 1 < s.length; i += 2)
    int.parse(s.substring(i, i + 2), radix: 16),
];

/// Reads the JSON answer to an HTTP request, or throws what the PC says.
Map<String, Object?> parseReply(int status, String body) {
  Map<String, Object?> json;
  try {
    json = (jsonDecode(body) as Map).cast<String, Object?>();
  } catch (_) {
    json = const {};
  }
  if (status == 200) return json;
  final code = _str(json['code']);
  throw ServerException(code, switch (code) {
    'update_needed' => updateMessage(_str(json['message'])),
    'unauthorized' => 'This device is not paired with the PC.',
    'too_many_attempts' => 'Too many attempts. Wait a minute and try again.',
    _ when _str(json['message']).isNotEmpty => _str(json['message']),
    _ => 'The PC refused the request ($status).',
  });
}

/// [update] is `app` or `server`: the side that is too old.
String updateMessage(String update) => update == 'app'
    ? 'Update needed: this app is older than Wiremote on the PC.'
    : 'Update needed: Wiremote on the PC is older than this app.';

int _int(Object? v, [int fallback = 0]) => v is num ? v.toInt() : fallback;
bool _bool(Object? v) => v == true;
String _str(Object? v) => v == null ? '' : v.toString();

class VolumeState {
  const VolumeState(this.value, this.muted);
  factory VolumeState.fromJson(Map<String, Object?> j) =>
      VolumeState(_int(j['value']).clamp(0, 100), _bool(j['muted']));

  final int value;
  final bool muted;
}

class AudioDevice {
  const AudioDevice(this.id, this.name, this.isDefault);
  factory AudioDevice.fromJson(Map<String, Object?> j) =>
      AudioDevice(_str(j['id']), _str(j['name']), _bool(j['isDefault']));

  final String id;
  final String name;
  final bool isDefault;
}

/// One app in the volume mixer.
class AudioSession {
  const AudioSession(this.id, this.name, this.volume, this.muted);
  factory AudioSession.fromJson(Map<String, Object?> j) => AudioSession(
    _int(j['id']),
    _str(j['name']),
    _int(j['volume']).clamp(0, 100),
    _bool(j['muted']),
  );

  final int id;
  final String name;
  final int volume;
  final bool muted;
}

class DisplayInfo {
  const DisplayInfo(this.id, this.name, this.isActive, this.isPrimary);
  factory DisplayInfo.fromJson(Map<String, Object?> j) => DisplayInfo(
    _str(j['id']),
    _str(j['name']),
    _bool(j['isActive']),
    _bool(j['isPrimary']),
  );

  final String id;
  final String name;
  final bool isActive;
  final bool isPrimary;

  String get label => name.isEmpty ? id : name;
}

class DisplaysState {
  const DisplaysState(this.displays, this.mode);
  factory DisplaysState.fromJson(Map<String, Object?> j) => DisplaysState(
    _list(j['displays']).map(DisplayInfo.fromJson).toList(),
    j['mode'] is String ? j['mode'] as String : null,
  );

  final List<DisplayInfo> displays;

  /// `extend` or `clone`, when the server can tell.
  final String? mode;

  List<DisplayInfo> get active => displays.where((d) => d.isActive).toList();
}

class BrightnessState {
  const BrightnessState(this.supported, this.value);
  factory BrightnessState.fromJson(Map<String, Object?> j) => BrightnessState(
    _bool(j['supported']),
    _int(j['value'], 100).clamp(0, 100),
  );

  final bool supported;
  final int value;
}

class NowPlaying {
  const NowPlaying({
    required this.active,
    this.title = '',
    this.artist = '',
    this.isPlaying = false,
    this.thumb,
  });
  factory NowPlaying.fromJson(Map<String, Object?> j) => _bool(j['playing'])
      ? NowPlaying(
          active: true,
          title: _str(j['title']),
          artist: _str(j['artist']),
          isPlaying: j['status'] == 'playing',
          thumb: j['thumb'] is String && (j['thumb'] as String).isNotEmpty
              ? j['thumb'] as String
              : null,
        )
      : none;

  static const none = NowPlaying(active: false);

  /// Something is loaded in a player (playing or paused).
  final bool active;
  final String title;
  final String artist;
  final bool isPlaying;

  /// Server-relative art path, e.g. `/api/thumbnail?v=123`.
  final String? thumb;
}

/// A pending delayed power action.
class PowerTimer {
  const PowerTimer(this.action, this.deadline);

  /// Returns null when no timer runs (the server sends `remaining: -1`).
  static PowerTimer? fromJson(Map<String, Object?> j, DateTime now) {
    final remaining = _int(j['remaining'], -1);
    if (remaining < 0) return null;
    return PowerTimer(_str(j['action']), now.add(Duration(seconds: remaining)));
  }

  final String action;
  final DateTime deadline;
}

Iterable<Map<String, Object?>> _list(Object? v) => v is List
    ? v.whereType<Map>().map((m) => m.cast<String, Object?>())
    : const [];

List<AudioDevice> parseDevices(Map<String, Object?> j) =>
    _list(j['devices']).map(AudioDevice.fromJson).toList();

List<AudioSession> parseSessions(Map<String, Object?> j) =>
    _list(j['sessions']).map(AudioSession.fromJson).toList();

/// Human label for a power action id.
String powerActionLabel(String action) => switch (action) {
  'shutdown' => 'Shutdown',
  'restart' => 'Restart',
  'sleep' => 'Sleep',
  'hibernate' => 'Hibernate',
  'restart_bios' => 'Restart to BIOS',
  _ => action.isEmpty ? action : action[0].toUpperCase() + action.substring(1),
};

/// What this PC can do and what this device may do, from the welcome message.
class PcFeatures {
  const PcFeatures({
    this.clipboardProblem,
    this.watchProblem,
    this.clipboardMaxBytes = 1024 * 1024,
    this.pictureMaxBytes = 0,
    this.commandsProblem,
    this.shellAllowed = false,
    this.maxFileBytes = 0,
    this.otherDevices = const [],
  });

  factory PcFeatures.fromJson(Map<String, Object?> welcome) {
    Map<String, Object?> part(String name) {
      final f = welcome['features'];
      final p = f is Map ? f[name] : null;
      return p is Map ? p.cast<String, Object?>() : const {};
    }

    final clipboard = part('clipboard');
    final commands = part('commands');
    final files = part('files');
    return PcFeatures(
      clipboardProblem: _text(clipboard['problem']),
      watchProblem: _text(clipboard['watchProblem']),
      clipboardMaxBytes: _int(clipboard['maxBytes'], 1024 * 1024),
      pictureMaxBytes: _int(clipboard['imageMaxBytes']),
      commandsProblem: _text(commands['problem']),
      shellAllowed: _bool(commands['shell']),
      maxFileBytes: _int(files['maxBytes']),
      otherDevices: [
        for (final d in _list(files['devices']))
          (_str(d['id']), _str(d['name'])),
      ],
    );
  }

  final String? clipboardProblem;
  final String? watchProblem;
  final int clipboardMaxBytes;

  /// 0 when the PC cannot take pictures.
  final int pictureMaxBytes;
  final String? commandsProblem;
  final bool shellAllowed;
  final int maxFileBytes;

  /// Id and name of the other paired devices, which can also be sent files.
  final List<(String, String)> otherDevices;
}

String? _text(Object? v) => v is String && v.isNotEmpty ? v : null;

class SavedCommand {
  const SavedCommand(
    this.id,
    this.name, {
    this.confirm = false,
    this.detached = false,
  });
  factory SavedCommand.fromJson(Map<String, Object?> j) => SavedCommand(
    _str(j['id']),
    _str(j['name']),
    confirm: _bool(j['confirm']),
    detached: _bool(j['detached']),
  );

  final String id;
  final String name;

  /// The PC wants the user to confirm first.
  final bool confirm;

  /// Start and forget: there is no output.
  final bool detached;
}

class CommandList {
  const CommandList(this.commands, [this.problem]);
  factory CommandList.fromJson(Map<String, Object?> j) => CommandList(
    _list(j['commands']).map(SavedCommand.fromJson).toList(),
    _text(j['problem']),
  );

  final List<SavedCommand> commands;
  final String? problem;
}

/// A command that is running or has ended.
class CommandRun {
  const CommandRun(
    this.id,
    this.name, {
    this.output = '',
    this.outcome,
    this.exitCode,
    this.duration = Duration.zero,
  });
  factory CommandRun.fromJson(Map<String, Object?> j) => CommandRun(
    _str(j['run']),
    _str(j['name']),
    output: _str(j['output']),
    outcome: _text(j['outcome']),
    exitCode: j['exitCode'] is int ? j['exitCode'] as int : null,
    duration: Duration(milliseconds: _int(j['durationMs'])),
  );

  /// The phone keeps only the end of a long output.
  static const maxOutput = 64 * 1024;

  final String id;
  final String name;
  final String output;

  /// Null while it runs; then `exited`, `cancelled`, `timeout`, ...
  final String? outcome;
  final int? exitCode;
  final Duration duration;

  bool get isRunning => outcome == null;

  CommandRun withOutput(String text) {
    var all = output + text;
    if (all.length > maxOutput) all = all.substring(all.length - maxOutput);
    return CommandRun(id, name, output: all, duration: duration);
  }

  CommandRun ended(Map<String, Object?> j) => CommandRun(
    id,
    name,
    output: output,
    outcome: _str(j['outcome']),
    exitCode: j['exitCode'] is int ? j['exitCode'] as int : null,
    duration: Duration(milliseconds: _int(j['durationMs'])),
  );
}

CommandRun parseRun(Map<String, Object?> j) => CommandRun.fromJson(j);
List<CommandRun> parseRuns(Map<String, Object?> j) =>
    _list(j['runs']).map(CommandRun.fromJson).toList();

/// A file the PC, or another device, wants to give us.
class FileOffer {
  const FileOffer(this.transfer, this.name, this.size, this.from);
  factory FileOffer.fromJson(Map<String, Object?> j) => FileOffer(
    _str(j['transfer']),
    _str(j['name']),
    _int(j['size']),
    _str(j['from']),
  );

  final String transfer;
  final String name;
  final int size;
  final String from;
}

String formatBytes(int bytes) {
  if (bytes < 1000) return '$bytes B';
  var value = bytes / 1000;
  for (final unit in const ['kB', 'MB', 'GB']) {
    if (value < 1000 || unit == 'GB') {
      return '${value.toStringAsFixed(value < 10 ? 1 : 0)} $unit';
    }
    value /= 1000;
  }
  return '';
}
