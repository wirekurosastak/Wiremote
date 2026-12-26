import 'dart:async';
import 'dart:typed_data';

import '../pairing.dart';

export 'transport_io.dart' if (dart.library.js_interop) 'transport_web.dart';

/// The PC answered, but refused. [message] can be shown to the user.
class ServerException implements Exception {
  const ServerException(this.code, this.message);
  final String code;
  final String message;

  @override
  String toString() => message;
}

/// The other end has a certificate we do not know. Either this is another PC,
/// or someone is in between.
class CertificateMismatch implements Exception {
  const CertificateMismatch();

  @override
  String toString() =>
      'This is not the PC you paired with: its certificate is different.';
}

/// A connected message socket.
abstract interface class MessageSocket {
  /// Text messages. Ends when the connection closes.
  Stream<String> get messages;
  void send(String text);
  void close();
}

/// Lets a transfer be stopped from outside.
class CancelSignal {
  bool _cancelled = false;
  void Function()? _onCancel;

  bool get isCancelled => _cancelled;

  set onCancel(void Function()? callback) {
    _onCancel = callback;
    if (_cancelled) callback?.call();
  }

  void cancel() {
    if (_cancelled) return;
    _cancelled = true;
    _onCancel?.call();
  }
}

class CancelledException implements Exception {
  const CancelledException();

  @override
  String toString() => 'Cancelled';
}

/// Calls [onStall] when nothing has happened for [limit].
class StallTimer {
  StallTimer(this.limit, this.onStall) {
    touch();
  }

  final Duration limit;
  final void Function() onStall;
  Timer? _timer;

  void touch() {
    _timer?.cancel();
    _timer = Timer(limit, onStall);
  }

  void stop() => _timer?.cancel();
}

const defaultMaxAnswer = 8 * 1024 * 1024;

/// Enough for an album cover at once, and for a large picture on weak Wi-Fi.
Duration timeLimit(int bytes) =>
    Duration(seconds: 15 + (bytes > defaultMaxAnswer ? 45 : 0));

typedef Progress = void Function(int bytes);

/// A file the user chose to send.
abstract class OutgoingFile {
  String get name;
  int get size;
}

/// All traffic to the PC. Every connection checks the pinned certificate; in a
/// browser, the browser itself does that after the user accepted it once.
abstract interface class Transport {
  Future<MessageSocket> connect(SavedPc pc);

  /// Pairs with the one-time code and returns the PC with our own token.
  Future<SavedPc> pair(
    PairingLink link, {
    required String deviceName,
    required String installId,
  });

  Future<Uint8List> getBytes(SavedPc pc, String path, {int maxBytes});

  /// Sends something small enough to be held in memory.
  Future<void> putBytes(SavedPc pc, String path, Uint8List bytes);

  /// Sends the file's content for a transfer the PC has accepted, and returns
  /// the name it got there.
  Future<String> upload(
    SavedPc pc,
    String transfer,
    OutgoingFile file,
    Progress onProgress,
    CancelSignal cancel,
  );

  /// Fetches a file from the PC into the Downloads folder and returns its name.
  Future<String> download(
    SavedPc pc,
    String transfer,
    String ticket,
    String name,
    int size,
    Progress onProgress,
    CancelSignal cancel,
  );
}
