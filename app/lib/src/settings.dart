import 'dart:convert';
import 'dart:math';

import 'package:flutter/foundation.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'pairing.dart';

typedef _Persist = Future<void> Function(String key, Object? value);

enum BorderVisibility { off, animated, full }

enum BorderSpeed { slow, normal, fast }

/// User preferences, persisted on the device.
class Settings extends ChangeNotifier {
  Settings._(this._values, this._persist);

  /// In-memory settings, for tests.
  factory Settings.memory([Map<String, Object?> initial = const {}]) =>
      Settings._({...initial}, (_, _) async {});

  static Future<Settings> load() async {
    final prefs = await SharedPreferencesWithCache.create(
      cacheOptions: const SharedPreferencesWithCacheOptions(),
    );
    final values = {for (final k in prefs.keys) k: prefs.get(k)};
    return Settings._(values, (key, value) async {
      switch (value) {
        case null:
          await prefs.remove(key);
        case final String v:
          await prefs.setString(key, v);
        case final bool v:
          await prefs.setBool(key, v);
        case final int v:
          await prefs.setInt(key, v);
        case final double v:
          await prefs.setDouble(key, v);
      }
    });
  }

  /// The brand accent, #b0914f, as HSL.
  static const defaultHue = 41;
  static const defaultSat = 38;
  static const defaultLight = 50;

  final Map<String, Object?> _values;
  final _Persist _persist;

  T? _get<T>(String key) {
    final v = _values[key];
    return v is T ? v : null;
  }

  void _set(String key, Object? value) {
    if (_values[key] == value) return;
    if (value == null) {
      _values.remove(key);
    } else {
      _values[key] = value;
    }
    _persist(key, value);
    notifyListeners();
  }

  // Connection. The tokens stay in the app's private storage; Android backups
  // are turned off in the manifest.
  List<SavedPc>? _pcs;
  List<SavedPc> get pcs => _pcs ??= _readPcs();

  List<SavedPc> _readPcs() {
    try {
      final list = jsonDecode(_get<String>('pcs') ?? '[]');
      return List.unmodifiable(
        (list as List).map(SavedPc.fromJson).whereType<SavedPc>(),
      );
    } catch (_) {
      return const [];
    }
  }

  void _writePcs(List<SavedPc> pcs) {
    _pcs = List.unmodifiable(pcs);
    _set('pcs', jsonEncode([for (final p in pcs) p.toJson()]));
  }

  /// The PC in use, or null when none is paired.
  SavedPc? get pc {
    final current = _get<String>('currentPc');
    return pcs.where((p) => p.fingerprint == current).firstOrNull ??
        pcs.firstOrNull;
  }

  /// Adds a PC, or replaces the entry of the same PC, and switches to it.
  void addPc(SavedPc pc) {
    _values['currentPc'] = pc.fingerprint;
    _persist('currentPc', pc.fingerprint);
    _writePcs([...pcs.where((p) => p.fingerprint != pc.fingerprint), pc]);
  }

  void selectPc(SavedPc pc) => _set('currentPc', pc.fingerprint);

  /// Changes the saved address or name of a known PC.
  void updatePc(SavedPc pc) => _writePcs([
    for (final p in pcs) p.fingerprint == pc.fingerprint ? pc : p,
  ]);

  void removePc(SavedPc pc) =>
      _writePcs([...pcs.where((p) => p.fingerprint != pc.fingerprint)]);

  /// Random id of this installation, so pairing again replaces the old entry.
  String get installId {
    final existing = _get<String>('installId');
    if (existing != null) return existing;
    final random = Random.secure();
    final id = [
      for (var i = 0; i < 16; i++)
        random.nextInt(256).toRadixString(16).padLeft(2, '0'),
    ].join();
    _set('installId', id);
    return id;
  }

  // Clipboard. Both directions start turned off.
  bool get clipboardToPc => _get<bool>('clipboardToPc') ?? false;
  set clipboardToPc(bool v) => _set('clipboardToPc', v);

  bool get clipboardFromPc => _get<bool>('clipboardFromPc') ?? false;
  set clipboardFromPc(bool v) => _set('clipboardFromPc', v);

  /// Stay connected in the background, with a notification (Android).
  bool get stayConnected => _get<bool>('stayConnected') ?? false;
  set stayConnected(bool v) => _set('stayConnected', v);

  /// Hash of the clipboard text last exchanged with the PC. Kept, so opening
  /// the app again does not send the same text twice.
  String? get clipboardHash => _get<String>('clipboardHash');
  set clipboardHash(String? v) => _set('clipboardHash', v);

  // Appearance
  bool get lightTheme => _get<bool>('lightTheme') ?? false;
  set lightTheme(bool v) => _set('lightTheme', v);

  BorderVisibility get borderVisibility =>
      BorderVisibility.values.asNameMap()[_get<String>('borderVisibility')] ??
      BorderVisibility.animated;
  set borderVisibility(BorderVisibility v) => _set('borderVisibility', v.name);

  BorderSpeed get borderSpeed =>
      BorderSpeed.values.asNameMap()[_get<String>('borderSpeed')] ??
      BorderSpeed.slow;
  set borderSpeed(BorderSpeed v) => _set('borderSpeed', v.name);

  bool get rainbow => _get<bool>('rainbow') ?? false;
  set rainbow(bool v) => _set('rainbow', v);

  int get hue => _get<int>('hue') ?? defaultHue;
  set hue(int v) => _set('hue', v);

  int get saturation => _get<int>('saturation') ?? defaultSat;
  set saturation(int v) => _set('saturation', v);

  int get lightness => _get<int>('lightness') ?? defaultLight;
  set lightness(int v) => _set('lightness', v);

  void resetAccent() {
    for (final k in const ['hue', 'saturation', 'lightness']) {
      _values.remove(k);
      _persist(k, null);
    }
    notifyListeners();
  }

  // Behaviour
  bool get keepScreenAwake => _get<bool>('keepScreenAwake') ?? true;
  set keepScreenAwake(bool v) => _set('keepScreenAwake', v);

  double get sensitivity => _get<double>('sensitivity') ?? 5.0;
  set sensitivity(double v) => _set('sensitivity', v);
}
