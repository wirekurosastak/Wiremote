import 'dart:async';
import 'dart:io';

import 'package:flutter/services.dart';

import '../pairing.dart';
import 'native.dart';
import 'transport.dart';

const _channel = MethodChannel('wiremote/native');

/// A file picked or shared on the phone. Android hands out a reference, not a
/// path, and it is read piece by piece.
class PickedFile implements OutgoingFile {
  const PickedFile(this.uri, this.name, this.size);
  final String uri;
  @override
  final String name;
  @override
  final int size;
}

/// A new file in Downloads. It stays hidden until [finish].
class NewDownload {
  NewDownload(this._handle);
  final int _handle;

  Future<void> write(Uint8List bytes) => _channel.invokeMethod<void>(
    'writeDownload',
    {'handle': _handle, 'bytes': bytes},
  );
  Future<String> finish() async => (await _channel.invokeMethod<String>(
    'finishDownload',
    {'handle': _handle},
  ))!;
  Future<void> discard() =>
      _channel.invokeMethod<void>('discardDownload', {'handle': _handle});
}

class NativeFiles {
  const NativeFiles();

  Stream<List<int>> read(PickedFile file) async* {
    final handle = (await _channel.invokeMethod<int>('openRead', {
      'uri': file.uri,
    }))!;
    try {
      while (true) {
        final chunk = await _channel.invokeMethod<Uint8List>('read', {
          'handle': handle,
        });
        if (chunk == null) return;
        yield chunk;
      }
    } finally {
      await _channel.invokeMethod<void>('closeRead', {'handle': handle});
    }
  }

  Future<NewDownload> create(String name) async => NewDownload(
    (await _channel.invokeMethod<int>('createDownload', {'name': name}))!,
  );
}

/// Everything the phone's operating system does for us.
class Native {
  Native() {
    if (_android) _channel.setMethodCallHandler(_onCall);
  }

  static bool get _android => Platform.isAndroid;

  bool get isWeb => false;
  bool get canScan => Platform.isAndroid || Platform.isIOS;
  bool get canPickFiles => _android;
  bool get canReceiveFiles => _android;
  bool get canStayConnected => _android;
  bool get canDiscover => _android;
  bool get canCopyPictures => _android;
  bool get canWake => true;

  /// Phones allow this only while the app is in front.
  bool get canSyncClipboard => true;

  String get deviceKind => Platform.isIOS ? 'iPhone' : 'Phone';

  /// Called when Android passes something to the app: `text`, `send_text`,
  /// `send_clipboard`, or `files`.
  void Function()? onIncoming;
  void Function(FoundPc pc)? onFound;
  void Function()? onServiceStopped;

  Future<Object?> _onCall(MethodCall call) async {
    switch (call.method) {
      case 'incoming':
        onIncoming?.call();
      case 'found':
        final a = (call.arguments as Map).cast<String, Object?>();
        onFound?.call(
          FoundPc(
            a['id']! as String,
            a['name']! as String,
            a['host']! as String,
            a['port']! as int,
          ),
        );
      case 'serviceStopped':
        onServiceStopped?.call();
    }
    return null;
  }

  Future<String> deviceName() async =>
      (_android ? await _channel.invokeMethod<String>('deviceName') : null) ??
      deviceKind;

  Future<ClipboardText?> readClipboard() async {
    if (_android) {
      final r = await _channel.invokeMapMethod<String, Object?>(
        'readClipboard',
      );
      final text = r?['text'];
      return text is String && text.isNotEmpty
          ? ClipboardText(text, sensitive: r!['sensitive'] == true)
          : null;
    }
    final text = (await Clipboard.getData(Clipboard.kTextPlain))?.text;
    return text == null || text.isEmpty ? null : ClipboardText(text);
  }

  Future<void> writeClipboard(String text) =>
      Clipboard.setData(ClipboardData(text: text));

  /// Null when there is no picture. Fails when it is larger than [maxBytes].
  Future<ClipboardPicture?> readClipboardPicture(int maxBytes) async {
    if (!_android) return null;
    final r = await _channel.invokeMapMethod<String, Object?>(
      'readClipboardPicture',
      {'maxBytes': maxBytes},
    );
    if (r == null) return null;
    if (r['sensitive'] == true) {
      return ClipboardPicture(Uint8List(0), sensitive: true);
    }
    return ClipboardPicture(r['png']! as Uint8List);
  }

  Future<void> writeClipboardPicture(Uint8List png) =>
      _channel.invokeMethod<void>('writeClipboardPicture', {'png': png});

  static List<PickedFile> _files(Object? list) => [
    for (final f in (list as List? ?? const []).cast<Map<Object?, Object?>>())
      PickedFile(f['uri']! as String, f['name']! as String, f['size']! as int),
  ];

  Future<List<PickedFile>> pickFiles() async =>
      _files(await _channel.invokeMethod<Object?>('pickFiles'));

  /// What was shared to the app since the last call.
  Future<Incoming?> takeIncoming() async {
    if (!_android) return null;
    final r = await _channel.invokeMapMethod<String, Object?>('takeIncoming');
    if (r == null) return null;
    return Incoming(
      r['action']! as String,
      r['text'] as String?,
      _files(r['files']),
    );
  }

  /// False when the user did not allow the notification.
  Future<bool> startService() async =>
      await _channel.invokeMethod<bool>('startService') ?? false;
  Future<void> stopService() => _channel.invokeMethod<void>('stopService');

  Future<void> startDiscovery() async {
    if (_android) await _channel.invokeMethod<void>('startDiscovery');
  }

  Future<void> stopDiscovery() async {
    if (_android) await _channel.invokeMethod<void>('stopDiscovery');
  }

  /// Sends a Wake-on-LAN packet to every known address of the PC.
  Future<void> wake(SavedPc pc) async {
    final socket = await RawDatagramSocket.bind(InternetAddress.anyIPv4, 0);
    try {
      socket.broadcastEnabled = true;
      final targets = {InternetAddress('255.255.255.255')};
      final own = InternetAddress.tryParse(pc.host);
      if (own != null && own.type == InternetAddressType.IPv4) {
        // Some routers drop the general broadcast but pass the network's own.
        final b = own.rawAddress;
        targets.add(InternetAddress('${b[0]}.${b[1]}.${b[2]}.255'));
      }
      for (var round = 0; round < 3; round++) {
        for (final mac in pc.macs) {
          final packet = magicPacket(mac);
          if (packet == null) continue;
          for (final target in targets) {
            for (final port in const [9, 7]) {
              socket.send(packet, target, port);
            }
          }
        }
        await Future<void>.delayed(const Duration(milliseconds: 100));
      }
    } finally {
      socket.close();
    }
  }
}

class Incoming {
  const Incoming(this.action, this.text, this.files);
  final String action;
  final String? text;
  final List<PickedFile> files;
}

/// Six bytes of 0xFF, then the address sixteen times. Null for a bad address.
Uint8List? magicPacket(String mac) {
  final parts = mac
      .split(RegExp('[:-]'))
      .map((p) => int.tryParse(p, radix: 16));
  if (parts.length != 6 || parts.any((p) => p == null || p < 0 || p > 255)) {
    return null;
  }
  return Uint8List.fromList([
    for (var i = 0; i < 6; i++) 0xFF,
    for (var i = 0; i < 16; i++) ...parts.cast<int>(),
  ]);
}

/// Only browsers have an address bar.
String? takePairingFragment() => null;
