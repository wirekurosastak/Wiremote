import 'dart:async';
import 'dart:js_interop';
import 'dart:typed_data';

import 'package:web/web.dart' as web;

import '../pairing.dart';
import 'native.dart';
import 'transport.dart';

class PickedFile implements OutgoingFile {
  const PickedFile(this.blob);
  final web.File blob;
  @override
  String get name => blob.name;
  @override
  int get size => blob.size;
}

/// A browser has no background service, camera scan, or local network search.
class Native {
  bool get isWeb => true;
  bool get canScan => false;
  bool get canPickFiles => true;
  bool get canReceiveFiles => true;
  bool get canStayConnected => false;
  bool get canDiscover => false;
  bool get canWake => false;
  bool get canSyncClipboard => false;
  bool get canCopyPictures => true;

  String get deviceKind => 'Browser';

  void Function()? onIncoming;
  void Function(FoundPc pc)? onFound;
  void Function()? onServiceStopped;

  Future<String> deviceName() async {
    final agent = web.window.navigator.userAgent;
    final browser = switch (agent) {
      _ when agent.contains('Firefox') => 'Firefox',
      _ when agent.contains('Edg/') => 'Edge',
      _ when agent.contains('Chrome') => 'Chrome',
      _ when agent.contains('Safari') => 'Safari',
      _ => 'Browser',
    };
    final system = switch (agent) {
      _ when agent.contains('Android') => 'Android',
      _ when agent.contains('iPhone') || agent.contains('iPad') => 'iOS',
      _ when agent.contains('Windows') => 'Windows',
      _ when agent.contains('Mac') => 'Mac',
      _ when agent.contains('Linux') => 'Linux',
      _ => '',
    };
    return system.isEmpty ? browser : '$browser on $system';
  }

  /// Works only right after a click, and the browser may ask the user.
  Future<ClipboardText?> readClipboard() async {
    final text =
        (await web.window.navigator.clipboard.readText().toDart).toDart;
    return text.isEmpty ? null : ClipboardText(text);
  }

  Future<void> writeClipboard(String text) =>
      web.window.navigator.clipboard.writeText(text).toDart;

  Future<ClipboardPicture?> readClipboardPicture(int maxBytes) async {
    final items = (await web.window.navigator.clipboard.read().toDart).toDart;
    for (final item in items) {
      if (!item.types.toDart.any((t) => t.toDart == 'image/png')) continue;
      final blob = await item.getType('image/png').toDart;
      final bytes = (await blob.arrayBuffer().toDart).toDart.asUint8List();
      return ClipboardPicture(bytes);
    }
    return null;
  }

  Future<void> writeClipboardPicture(Uint8List png) {
    final blob = web.Blob(
      [png.toJS].toJS,
      web.BlobPropertyBag(type: 'image/png'),
    );
    final item = web.ClipboardItem({'image/png': blob}.jsify()! as JSObject);
    return web.window.navigator.clipboard.write([item].toJS).toDart;
  }

  Future<List<PickedFile>> pickFiles() {
    final result = Completer<List<PickedFile>>();
    final input = web.HTMLInputElement()
      ..type = 'file'
      ..multiple = true;
    input.onchange = ((web.Event _) {
      final files = input.files;
      result.complete([
        for (var i = 0; i < (files?.length ?? 0); i++)
          PickedFile(files!.item(i)!),
      ]);
    }).toJS;
    input.oncancel = ((web.Event _) => result.complete([])).toJS;
    input.click();
    return result.future;
  }

  Future<Incoming?> takeIncoming() async => null;
  Future<bool> startService() async => false;
  Future<void> stopService() async {}
  Future<void> startDiscovery() async {}
  Future<void> stopDiscovery() async {}
  Future<void> wake(SavedPc pc) async {}
}

class Incoming {
  const Incoming(this.action, this.text, this.files);
  final String action;
  final String? text;
  final List<PickedFile> files;
}

/// The pairing link the page was opened with. Removes it from the address bar
/// and the history, so the code is not left lying around.
String? takePairingFragment() {
  final location = web.window.location;
  if (location.hash.length < 2) return null;
  final link = location.href;
  web.window.history.replaceState(null, '', location.pathname);
  return link;
}
