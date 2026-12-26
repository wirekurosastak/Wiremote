import 'dart:convert';

import 'package:crypto/crypto.dart';

import 'client.dart';
import 'platform/native.dart';
import 'platform/transport.dart';
import 'settings.dart';

/// Keeps the two clipboards in step, as far as the phone's system allows.
/// Pictures are copied only by button: a screenshot must not leave by itself.
class ClipboardSync {
  ClipboardSync(this.client, this.native) {
    client.onClipboard = _onFromPc;
    client.status.addListener(_onStatus);
    // The PC's clipboard may become available later, e.g. after a login there.
    client.features.addListener(onSettings);
  }

  final WiremoteClient client;
  final Native native;

  Settings get _settings => client.settings;

  /// The app is in front; only then may it read the clipboard.
  bool _focused = false;

  /// Text that is on its way, so that one change is not sent twice.
  String? _sending;

  /// Line endings differ between systems, so they do not count as a change.
  static String hashOf(String text) =>
      sha256.convert(utf8.encode(text.replaceAll('\r\n', '\n'))).toString();

  void onFocus(bool focused) {
    _focused = focused;
    if (focused && client.isOnline) _sync();
  }

  /// A direction was switched on or off.
  void onSettings() {
    if (client.isOnline) _sync();
  }

  void _onStatus() {
    _watching = false;
    if (client.isOnline) _sync();
  }

  bool _watching = false;

  /// First what was copied here, then the PC's side. The other way round, an
  /// older text from the PC would replace what the user just copied.
  Future<void> _sync() async {
    if (_settings.clipboardToPc && _focused && native.canSyncClipboard) {
      await _pushIfNew();
    }
    final watch =
        _settings.clipboardFromPc &&
        native.canSyncClipboard &&
        client.features.value.watchProblem == null;
    if (watch != _watching && client.isOnline) {
      _watching = watch;
      client.command('clipboard_watch', {'on': watch});
    }
  }

  Future<void> _pushIfNew() async {
    try {
      final clip = await native.readClipboard();
      if (clip == null || clip.sensitive) return;
      final hash = hashOf(clip.text);
      if (hash == _settings.clipboardHash || hash == _sending) return;
      _sending = hash;
      try {
        await _send(clip.text);
      } finally {
        _sending = null;
      }
    } on ServerException catch (e) {
      // While offline, the next connection tries again.
      if (e.code != 'offline' && e.code != 'timeout') {
        client.notices.add(e.message);
      }
    }
  }

  Future<void> _send(String text) async {
    if (utf8.encode(text).length > client.features.value.clipboardMaxBytes) {
      // Remember it, or the same text would complain at every start.
      _settings.clipboardHash = hashOf(text);
      throw const ServerException(
        'too_large',
        'The clipboard text is too long to send.',
      );
    }
    await client.request('clipboard_set', {'text': text});
    _settings.clipboardHash = hashOf(text);
  }

  Future<void> _onFromPc(String text) async {
    if (!_settings.clipboardFromPc) return;
    // Before writing: Android reports our own change like any other.
    _settings.clipboardHash = hashOf(text);
    await native.writeClipboard(text);
  }

  /// "Send to PC". Returns what to tell the user.
  Future<String> sendToPc() async {
    final clip = await native.readClipboard();
    if (clip == null) return _sendPicture();
    if (clip.sensitive) {
      return 'This is marked as a password, so it is not sent.';
    }
    await _send(clip.text);
    return 'Sent to the PC.';
  }

  static const _picturePath = '/api/clipboard/image';

  Future<String> _sendPicture() async {
    final limit = client.features.value.pictureMaxBytes;
    if (!native.canCopyPictures || limit == 0) {
      return 'There is no text on the clipboard.';
    }
    final picture = await native.readClipboardPicture(limit);
    if (picture == null) {
      return 'There is no text or picture on the clipboard.';
    }
    if (picture.sensitive) {
      return 'This is marked as a password, so it is not sent.';
    }
    if (picture.png.length > limit) {
      return 'The picture is too large for the clipboard. Send it as a file.';
    }
    await client.put(_picturePath, picture.png);
    return 'Picture sent to the PC.';
  }

  Future<void> sendText(String text) => _send(text);

  /// "Copy from PC".
  Future<String> copyFromPc() async {
    final answer = await client.request('clipboard_get', {
      if (native.canCopyPictures) 'images': true,
    });
    if (answer['image'] == true) {
      final limit = client.features.value.pictureMaxBytes;
      final png = await client.fetch(_picturePath, maxBytes: limit);
      await native.writeClipboardPicture(png);
      return 'Picture copied from the PC.';
    }
    final text = '${answer['text']}';
    _settings.clipboardHash = hashOf(text);
    await native.writeClipboard(text);
    return 'Copied from the PC.';
  }

  void dispose() {
    client.onClipboard = null;
    client.status.removeListener(_onStatus);
    client.features.removeListener(onSettings);
  }
}
