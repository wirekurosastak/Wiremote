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
  IoTransport({
    this.files = const NativeFiles(),
    this.stallLimit = const Duration(seconds: 45),
  });

  /// How long a transfer may stand still.
  final Duration stallLimit;

  final NativeFiles files;

  /// A client that accepts exactly the certificates [accept] approves. It
  /// trusts no public authority, so there is no other way in.
  static _PinnedClient _client(bool Function(Uint8List sha256) accept) {
    final pinned = _PinnedClient();
    final client = pinned.http
      ..connectionTimeout = const Duration(seconds: 4)
      ..findProxy = (_) => 'DIRECT';
    client.badCertificateCallback = (certificate, _, _) =>
        accept(Uint8List.fromList(sha256.convert(certificate.der).bytes)) ||
        !(pinned.rejected = true);
    return pinned;
  }

  static _PinnedClient _pinned(SavedPc pc) =>
      _client((hash) => hex(hash) == pc.fingerprint);

  /// Only a certificate that was really seen and refused is a wrong one. A
  /// connection that breaks during the handshake throws the same exception.
  static Never _translate(
    _PinnedClient client,
    Object error,
    StackTrace stack,
  ) {
    Error.throwWithStackTrace(
      client.rejected ? const CertificateMismatch() : error,
      stack,
    );
  }

  @override
  Future<MessageSocket> connect(SavedPc pc) async {
    final pinned = _pinned(pc);
    final client = pinned.http;
    try {
      final uri = Uri(scheme: 'wss', host: pc.host, port: pc.port, path: '/ws');
      return _IoSocket(
        await WebSocket.connect(uri.toString(), customClient: client),
      );
    } catch (e, s) {
      _translate(pinned, e, s);
    } finally {
      client.close();
    }
  }

  @override
  Future<SavedPc> pair(
    PairingLink link, {
    required String deviceName,
    required String installId,
  }) => _pair(link, deviceName, installId).timeout(const Duration(seconds: 15));

  Future<SavedPc> _pair(
    PairingLink link,
    String deviceName,
    String installId,
  ) async {
    Uint8List? seen;
    final pinned = _client((hash) {
      if (!link.matches(hash)) return false;
      seen = hash;
      return true;
    });
    final client = pinned.http;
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
      _translate(pinned, e, s);
    } finally {
      client.close(force: true);
    }
  }

  static Future<Uint8List> _read(
    HttpClientResponse response, [
    int maxBytes = defaultMaxAnswer,
  ]) async {
    final bytes = BytesBuilder(copy: false);
    await for (final chunk in response) {
      bytes.add(chunk);
      if (bytes.length > maxBytes) {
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
  Future<Uint8List> getBytes(
    SavedPc pc,
    String path, {
    int maxBytes = defaultMaxAnswer,
  }) => _withClient(pc, timeLimit(maxBytes), (client) async {
    final request = await client.getUrl(pc.uri(path));
    _authorize(request, pc);
    final response = await request.close();
    if (response.statusCode != 200) await _json(response);
    return await _read(response, maxBytes);
  });

  @override
  Future<void> putBytes(SavedPc pc, String path, Uint8List bytes) =>
      _withClient(pc, const Duration(seconds: 60), (client) async {
        final request = await client.putUrl(pc.uri(path));
        _authorize(request, pc);
        request.contentLength = bytes.length;
        request.add(bytes);
        await _json(await request.close());
      });

  /// Closes the connection when the time is up, so nothing arrives later.
  static Future<T> _withClient<T>(
    SavedPc pc,
    Duration limit,
    Future<T> Function(HttpClient client) work,
  ) async {
    final pinned = _pinned(pc);
    try {
      return await work(pinned.http).timeout(limit);
    } catch (e, s) {
      _translate(pinned, e, s);
    } finally {
      pinned.http.close(force: true);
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
    final pinned = _pinned(pc);
    final client = pinned.http;
    cancel.onCancel = () => client.close(force: true);
    // A receiver never notices by itself that the other side is gone.
    final stall = StallTimer(stallLimit, () => client.close(force: true));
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
          stall.touch();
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
      _translate(pinned, e, s);
    } finally {
      stall.stop();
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
    final pinned = _pinned(pc);
    final client = pinned.http;
    cancel.onCancel = () => client.close(force: true);
    // A receiver never notices by itself that the other side is gone.
    final stall = StallTimer(stallLimit, () => client.close(force: true));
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
        stall.touch();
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
      _translate(pinned, e, s);
    } finally {
      stall.stop();
      cancel.onCancel = null;
      // Leaves no partial file behind.
      await target?.discard();
      client.close(force: true);
    }
  }
}

class _PinnedClient {
  final http = HttpClient(context: SecurityContext(withTrustedRoots: false));
  bool rejected = false;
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
