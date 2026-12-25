import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:crypto/crypto.dart';

import '../pairing.dart';
import '../protocol.dart';
import 'native_io.dart';
import 'transport.dart';

Transport createTransport() => IoTransport();

/// Phones: dart:io with a pinned certificate.
class IoTransport implements Transport {
  IoTransport({this.files = const NativeFiles()});

  final NativeFiles files;

  /// A client that accepts exactly the certificates [accept] approves. It
  /// trusts no public authority, so there is no other way in.
  static HttpClient _client(bool Function(Uint8List sha256) accept) {
    final client = HttpClient(context: SecurityContext(withTrustedRoots: false))
      ..connectionTimeout = const Duration(seconds: 4)
      ..findProxy = (_) => 'DIRECT';
    client.badCertificateCallback = (certificate, _, _) =>
        accept(Uint8List.fromList(sha256.convert(certificate.der).bytes));
    return client;
  }

  static HttpClient _pinned(SavedPc pc) =>
      _client((hash) => hex(hash) == pc.fingerprint);

  static Never _translate(Object error, StackTrace stack) {
    if (error is HandshakeException || error is TlsException) {
      Error.throwWithStackTrace(const CertificateMismatch(), stack);
    }
    Error.throwWithStackTrace(error, stack);
  }

  @override
  Future<MessageSocket> connect(SavedPc pc) async {
    final client = _pinned(pc);
    try {
      final uri = Uri(scheme: 'wss', host: pc.host, port: pc.port, path: '/ws');
      return _IoSocket(
        await WebSocket.connect(uri.toString(), customClient: client),
      );
    } catch (e, s) {
      _translate(e, s);
    } finally {
      client.close();
    }
  }

  @override
  Future<SavedPc> pair(
    PairingLink link, {
    required String deviceName,
    required String installId,
  }) async {
    Uint8List? seen;
    final client = _client((hash) {
      if (!link.matches(hash)) return false;
      seen = hash;
      return true;
    });
    try {
      final request = await client.postUrl(
        Uri(
          scheme: 'https',
          host: link.host,
          port: link.port,
          path: '/api/pair',
        ),
      );
      final body = utf8.encode(
        jsonEncode({
          'type': 'pair',
          'protocol': protocolVersion,
          'code': link.code,
          'name': deviceName,
          'install': installId,
        }),
      );
      request.contentLength = body.length;
      request.add(body);
      final json = await _json(await request.close());
      return SavedPc(
        name: json['name'] as String,
        host: link.host,
        port: link.port,
        fingerprint: hex(seen!),
        token: json['token'] as String,
        macs: (json['macs'] as List? ?? const []).whereType<String>().toList(),
      );
    } catch (e, s) {
      _translate(e, s);
    } finally {
      client.close(force: true);
    }
  }

  static Future<Uint8List> _read(HttpClientResponse response) async {
    final bytes = BytesBuilder(copy: false);
    await for (final chunk in response) {
      bytes.add(chunk);
      if (bytes.length > 8 * 1024 * 1024) {
        throw const ServerException('failed', 'The answer is too large.');
      }
    }
    return bytes.takeBytes();
  }

  static Future<Map<String, Object?>> _json(HttpClientResponse response) async {
    final body = await _read(response);
    return parseReply(response.statusCode, utf8.decode(body));
  }

  static void _authorize(HttpClientRequest request, SavedPc pc) {
    request
      ..followRedirects = false
      ..headers.set(HttpHeaders.authorizationHeader, 'Bearer ${pc.token}');
  }

  @override
  Future<Uint8List> getBytes(SavedPc pc, String path) async {
    final client = _pinned(pc);
    try {
      final request = await client.getUrl(pc.uri(path));
      _authorize(request, pc);
      final response = await request.close();
      if (response.statusCode != 200) await _json(response);
      return await _read(response);
    } catch (e, s) {
      _translate(e, s);
    } finally {
      client.close(force: true);
    }
  }

  @override
  Future<String> upload(
    SavedPc pc,
    String transfer,
    OutgoingFile file,
    Progress onProgress,
    CancelSignal cancel,
  ) async {
    final client = _pinned(pc);
    cancel.onCancel = () => client.close(force: true);
    final digest = _DigestSink();
    final hash = sha256.startChunkedConversion(digest);
    try {
      final put = await client.putUrl(pc.uri('/api/files/$transfer'));
      _authorize(put, pc);
      put.contentLength = file.size;
      var sent = 0;
      // addStream waits for the network, so the file is never held in memory.
      await put.addStream(
        files.read(file as PickedFile).map((chunk) {
          if (cancel.isCancelled) throw const CancelledException();
          hash.add(chunk);
          onProgress(sent += chunk.length);
          return chunk;
        }),
      );
      await _json(await put.close());
      hash.close();
      final finish = await client.postUrl(
        pc.uri('/api/files/$transfer/finish?sha256=${digest.value}'),
      );
      _authorize(finish, pc);
      finish.contentLength = 0;
      final done = await _json(await finish.close());
      return done['name'] as String;
    } catch (e, s) {
      if (cancel.isCancelled) throw const CancelledException();
      _translate(e, s);
    } finally {
      cancel.onCancel = null;
      client.close(force: true);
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
    final client = _pinned(pc);
    cancel.onCancel = () => client.close(force: true);
    NewDownload? target;
    try {
      final request = await client.getUrl(pc.uri('/api/files/$transfer'));
      _authorize(request, pc);
      final response = await request.close();
      if (response.statusCode != 200) await _json(response);
      if (response.contentLength != size) {
        throw const ServerException('failed', 'The size does not match.');
      }
      target = await files.create(name);
      final digest = _DigestSink();
      final hash = sha256.startChunkedConversion(digest);
      var received = 0;
      // "await for" pauses the connection while a piece is being written.
      await for (final chunk in response) {
        if (cancel.isCancelled) throw const CancelledException();
        final bytes = chunk is Uint8List ? chunk : Uint8List.fromList(chunk);
        hash.add(bytes);
        await target.write(bytes);
        onProgress(received += bytes.length);
      }
      hash.close();
      if (received != size) {
        throw const ServerException('failed', 'The connection was lost.');
      }
      final check = await client.getUrl(pc.uri('/api/files/$transfer/hash'));
      _authorize(check, pc);
      final expected = (await _json(await check.close()))['sha256'];
      if (expected != digest.value) {
        throw const ServerException(
          'failed',
          'The checksum does not match. Try again.',
        );
      }
      final saved = await target.finish();
      target = null;
      return saved;
    } catch (e, s) {
      if (cancel.isCancelled) throw const CancelledException();
      _translate(e, s);
    } finally {
      cancel.onCancel = null;
      // Leaves no partial file behind.
      await target?.discard();
      client.close(force: true);
    }
  }
}

class _DigestSink implements Sink<Digest> {
  late final String value;

  @override
  void add(Digest data) => value = data.toString();

  @override
  void close() {}
}

class _IoSocket implements MessageSocket {
  _IoSocket(this._ws);
  final WebSocket _ws;

  @override
  Stream<String> get messages => _ws.where((m) => m is String).cast<String>();

  @override
  void send(String text) => _ws.add(text);

  @override
  void close() => _ws.close().ignore();
}
