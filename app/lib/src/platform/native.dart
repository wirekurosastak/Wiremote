import 'dart:typed_data';

export 'native_io.dart' if (dart.library.js_interop) 'native_web.dart';

/// Text from the clipboard. [sensitive] marks passwords, which are never sent.
class ClipboardText {
  const ClipboardText(this.text, {this.sensitive = false});
  final String text;
  final bool sensitive;
}

/// A picture from the clipboard, always as PNG.
class ClipboardPicture {
  const ClipboardPicture(this.png, {this.sensitive = false});
  final Uint8List png;
  final bool sensitive;
}

/// A PC found on the local network. [id] is the start of its fingerprint.
class FoundPc {
  const FoundPc(this.id, this.name, this.host, this.port);
  final String id;
  final String name;
  final String host;
  final int port;
}
