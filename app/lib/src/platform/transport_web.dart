import 'dart:async';
import 'dart:convert';
import 'dart:js_interop';
import 'dart:typed_data';

import 'package:web/web.dart' as web;

import '../pairing.dart';
import '../protocol.dart';
import 'native_web.dart';
import 'transport.dart';

Transport createTransport() => WebTransport();

/// Browsers: the page comes from the PC itself, so its own address is used and
/// the browser checks the certificate.
class WebTransport implements Transport {
  static String get _host => web.window.location.host;

  static web.Headers _auth(SavedPc pc) =>
      web.Headers()..set('Authorization', 'Bearer ${pc.token}');

  static Future<Map<String, Object?>> _json(web.Response r) async =>
      parseReply(r.status, (await r.text().toDart).toDart);

  @override
  Future<MessageSocket> connect(SavedPc pc) async {
    final ws = web.WebSocket('wss://$_host/ws');
    final opened = Completer<void>();
    final socket = _WebSocket(ws);
    ws.onopen = ((web.Event _) => opened.complete()).toJS;
    ws.onclose = ((web.Event _) {
      if (!opened.isCompleted) opened.completeError(Exception('no connection'));
      socket.closed();
    }).toJS;
    await opened.future.timeout(
      const Duration(seconds: 6),
      onTimeout: () {
        ws.close();
        throw TimeoutException('no answer');
      },
    );
    return socket;
  }

  @override
  Future<SavedPc> pair(
    PairingLink link, {
    required String deviceName,
    required String installId,
  }) async {
    final response = await web.window
        .fetch(
          '/api/pair'.toJS,
          web.RequestInit(
            method: 'POST',
            body: jsonEncode({
              'type': 'pair',
              'protocol': protocolVersion,
              'code': link.code,
              'name': deviceName,
              'install': installId,
            }).toJS,
          ),
        )
        .toDart;
    final json = await _json(response);
    final location = web.window.location;
    return SavedPc(
      name: json['name'] as String,
      host: location.hostname,
      port: int.tryParse(location.port) ?? 443,
      fingerprint: '',
      token: json['token'] as String,
    );
  }

  @override
  Future<Uint8List> getBytes(
    SavedPc pc,
    String path, {
    int maxBytes = defaultMaxAnswer,
  }) async {
    final response = await web.window
        .fetch(path.toJS, web.RequestInit(headers: _auth(pc)))
        .toDart;
    if (!response.ok) await _json(response);
    return (await response.arrayBuffer().toDart).toDart.asUint8List();
  }

  @override
  Future<void> putBytes(SavedPc pc, String path, Uint8List bytes) async {
    final response = await web.window
        .fetch(
          path.toJS,
          web.RequestInit(
            method: 'PUT',
            headers: _auth(pc),
            body: bytes.toJS,
            signal: web.AbortSignal.timeout(60 * 1000),
          ),
        )
        .toDart;
    await _json(response);
  }

  @override
  Future<String> upload(
    SavedPc pc,
    String transfer,
    OutgoingFile file,
    Progress onProgress,
    CancelSignal cancel,
  ) async {
    // XMLHttpRequest streams the file from disk and reports progress; fetch
    // cannot do the latter.
    final xhr = web.XMLHttpRequest();
    final done = Completer<void>();
    final stall = StallTimer(const Duration(seconds: 45), () => xhr.abort());
    xhr.open('PUT', '/api/files/$transfer');
    xhr.setRequestHeader('Authorization', 'Bearer ${pc.token}');
    xhr.upload.onprogress = ((web.ProgressEvent e) {
      stall.touch();
      onProgress(e.loaded.toInt());
    }).toJS;
    xhr.onload = ((web.Event _) => done.complete()).toJS;
    xhr.onerror = ((web.Event _) => done.completeError(
      const ServerException('failed', 'The connection was lost.'),
    )).toJS;
    xhr.onabort = ((web.Event _) => done.completeError(
      cancel.isCancelled
          ? const CancelledException()
          : const ServerException('failed', 'The connection was lost.'),
    )).toJS;
    cancel.onCancel = () => xhr.abort();
    try {
      xhr.send((file as PickedFile).blob);
      await done.future;
      parseReply(xhr.status, xhr.responseText);
      // No checksum: a browser would have to load the whole file for it. Size
      // and TLS vouch for the content.
      final response = await web.window
          .fetch(
            '/api/files/$transfer/finish'.toJS,
            web.RequestInit(method: 'POST', headers: _auth(pc)),
          )
          .toDart;
      return (await _json(response))['name'] as String;
    } finally {
      stall.stop();
      cancel.onCancel = null;
    }
  }

  @override
  Future<String> download(
    SavedPc pc,
    String transfer,
    String ticket,
    String name,
    int size,
    Progress onProgress,
    CancelSignal cancel,
  ) async {
    // An ordinary download: the browser shows the progress and saves the file.
    web.HTMLAnchorElement()
      ..href = '/api/files/$transfer?ticket=$ticket'
      ..download = name
      ..click();
    onProgress(size);
    return name;
  }
}

class _WebSocket implements MessageSocket {
  _WebSocket(this._ws) {
    _ws.onmessage = ((web.MessageEvent e) {
      final data = e.data;
      if (data.isA<JSString>()) _messages.add((data as JSString).toDart);
    }).toJS;
  }

  final web.WebSocket _ws;
  final _messages = StreamController<String>();

  void closed() => _messages.close();

  @override
  Stream<String> get messages => _messages.stream;

  @override
  void send(String text) => _ws.send(text.toJS);

  @override
  void close() => _ws.close();
}
