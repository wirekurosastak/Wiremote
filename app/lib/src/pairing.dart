import 'dart:typed_data';

const _alphabet = '0123456789ABCDEFGHJKMNPQRSTVWXYZ';
const _codeLength = 8;
const _fingerprintLength = 20;

/// Crockford base32 of the first `chars * 5` bits, as in the server's Base32.cs.
String base32(Uint8List data, int chars) {
  final out = StringBuffer();
  for (var i = 0; i < chars; i++) {
    var value = 0;
    for (var bit = i * 5; bit < i * 5 + 5; bit++) {
      value = value << 1 | data[bit ~/ 8] >> (7 - bit % 8) & 1;
    }
    out.write(_alphabet[value]);
  }
  return out.toString();
}

String _normalize(String s) => s
    .toUpperCase()
    .replaceAll(RegExp(r'[-\s]'), '')
    .replaceAll('O', '0')
    .replaceAll(RegExp('[IL]'), '1');

/// What `wiremote pair` shows: the PC's address, a one-time code, and the first
/// 100 bits of the certificate's fingerprint.
class PairingLink {
  const PairingLink(this.host, this.port, this.code, this.shortFingerprint);

  final String host;
  final int port;
  final String code;
  final String shortFingerprint;

  /// Null when [raw] is not a complete pairing link.
  static PairingLink? parse(String raw) {
    final text = raw.trim();
    final uri = Uri.tryParse(text.contains('://') ? text : 'https://$text');
    if (uri == null || uri.scheme != 'https' || uri.host.isEmpty) return null;
    final String secret;
    try {
      secret = _normalize(Uri.decodeComponent(uri.fragment));
    } on ArgumentError {
      return null;
    }
    if (secret.length != _codeLength + _fingerprintLength ||
        secret.split('').any((c) => !_alphabet.contains(c))) {
      return null;
    }
    return PairingLink(
      uri.host,
      uri.hasPort ? uri.port : 443,
      secret.substring(0, _codeLength),
      secret.substring(_codeLength),
    );
  }

  bool matches(Uint8List sha256) =>
      base32(sha256, _fingerprintLength) == shortFingerprint;
}

/// A PC this device is paired with.
class SavedPc {
  const SavedPc({
    required this.name,
    required this.host,
    required this.port,
    required this.fingerprint,
    required this.token,
    this.macs = const [],
  });

  static SavedPc? fromJson(Object? json) {
    if (json is! Map) return null;
    final {
      'name': Object? name,
      'host': Object? host,
      'port': Object? port,
      'fingerprint': Object? fingerprint,
      'token': Object? token,
    } = {
      'name': json['name'],
      'host': json['host'],
      'port': json['port'],
      'fingerprint': json['fingerprint'],
      'token': json['token'],
    };
    if (name is! String ||
        host is! String ||
        port is! int ||
        fingerprint is! String ||
        token is! String) {
      return null;
    }
    final macs = json['macs'];
    return SavedPc(
      name: name,
      host: host,
      port: port,
      fingerprint: fingerprint,
      token: token,
      macs: macs is List ? macs.whereType<String>().toList() : const [],
    );
  }

  final String name;
  final String host;
  final int port;

  /// SHA-256 of the PC's certificate, in hex. It also identifies the PC.
  /// Empty in a browser, which cannot see the certificate.
  final String fingerprint;
  final String token;

  /// Hardware addresses, for Wake-on-LAN.
  final List<String> macs;

  Map<String, Object?> toJson() => {
    'name': name,
    'host': host,
    'port': port,
    'fingerprint': fingerprint,
    'token': token,
    'macs': macs,
  };

  SavedPc copyWith({
    String? name,
    String? host,
    int? port,
    List<String>? macs,
  }) => SavedPc(
    name: name ?? this.name,
    host: host ?? this.host,
    port: port ?? this.port,
    fingerprint: fingerprint,
    token: token,
    macs: macs ?? this.macs,
  );

  Uri uri(String path) =>
      Uri(scheme: 'https', host: host, port: port).resolve(path);
}
