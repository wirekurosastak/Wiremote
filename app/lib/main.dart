import 'dart:typed_data';

import 'package:flutter/material.dart';
import 'package:wakelock_plus/wakelock_plus.dart';

import 'src/client.dart';
import 'src/clipboard_sync.dart';
import 'src/pairing.dart';
import 'src/platform/native.dart';
import 'src/protocol.dart';
import 'src/screens.dart';
import 'src/settings.dart';
import 'src/theme.dart';
import 'src/transfers.dart';

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  final settings = await Settings.load();
  runApp(WiremoteApp(settings: settings));
}

class WiremoteApp extends StatefulWidget {
  const WiremoteApp({
    super.key,
    required this.settings,
    this.client,
    this.native,
  });

  final Settings settings;

  /// Test hooks.
  final WiremoteClient? client;
  final Native? native;

  @override
  State<WiremoteApp> createState() => _WiremoteAppState();
}

class _WiremoteAppState extends State<WiremoteApp> {
  Settings get _settings => widget.settings;
  late final WiremoteClient _client =
      widget.client ?? WiremoteClient(_settings);
  late final Native _native = widget.native ?? Native();
  late final ClipboardSync _clipboard = ClipboardSync(_client, _native);
  late final Transfers _transfers = Transfers(_client);
  late final Visuals _visuals = Visuals(_settings);
  late final AppLifecycleListener _lifecycle;
  late bool _light = _settings.lightTheme;
  late bool _paired = _settings.pc != null;
  bool? _keepAwake;

  @override
  void initState() {
    super.initState();
    _lifecycle = AppLifecycleListener(
      onShow: _onShow,
      onHide: _onHide,
      // Reading the clipboard needs focus, which comes after "shown".
      onResume: () => _clipboard.onFocus(true),
      onInactive: () => _clipboard.onFocus(false),
    );
    _settings.addListener(_onSettings);
    _client.status.addListener(_onStatus);
    _transfers.addListener(_onTransfers);
    _native.onFound = _onFound;
    _native.onServiceStopped = () {
      _settings.stayConnected = false;
      if (!_visible) _client.stop();
    };
    _clipboard.onFocus(true);
    _client.start();
    if (_settings.stayConnected) _native.startService().ignore();
    _syncWakelock();
  }

  @override
  void dispose() {
    _lifecycle.dispose();
    _settings.removeListener(_onSettings);
    _client.status.removeListener(_onStatus);
    _clipboard.dispose();
    _transfers.dispose();
    _client.dispose();
    _visuals.dispose();
    super.dispose();
  }

  /// A file kept the connection open while the app was hidden; now it is done.
  void _onTransfers() {
    if (!_visible && !_transfers.isBusy && !_settings.stayConnected) {
      _client.stop();
    }
  }

  bool _visible = true;
  bool _searching = false;

  void _onShow() {
    _visible = true;
    _client.start();
  }

  void _onHide() {
    _visible = false;
    _search(false);
    // Connected only while visible, unless the user chose otherwise or a file
    // is on its way.
    if (!_settings.stayConnected && !_transfers.isBusy) _client.stop();
  }

  /// While the PC is away, look for it: its address may have changed.
  void _onStatus() {
    final offline = _client.status.value == ConnectionStatus.offline;
    _search(offline && _visible && _paired);
  }

  void _search(bool on) {
    if (on == _searching || !_native.canDiscover) return;
    _searching = on;
    if (on) {
      _native.onFound = _onFound;
      _native.startDiscovery().ignore();
    } else {
      _native.stopDiscovery().ignore();
    }
  }

  /// A saved PC announced itself. Anyone can claim to be it, so the address is
  /// only tried; the certificate decides.
  void _onFound(FoundPc found) {
    final pc = _settings.pc;
    if (pc == null ||
        (pc.host == found.host && pc.port == found.port) ||
        base32(Uint8List.fromList(unhex(pc.fingerprint)), 20) != found.id) {
      return;
    }
    _client.tryAddress(found.host, found.port);
  }

  void _onSettings() {
    _syncWakelock();
    final light = _settings.lightTheme;
    final paired = _settings.pc != null;
    if (light != _light || paired != _paired) {
      setState(() {
        _light = light;
        _paired = paired;
      });
    }
  }

  void _syncWakelock() {
    final on = _settings.keepScreenAwake;
    if (on == _keepAwake) return;
    _keepAwake = on;
    // Keeps the screen on only while the app is in front.
    WakelockPlus.toggle(enable: on).catchError((Object _) {});
  }

  @override
  Widget build(BuildContext context) {
    final palette = _light ? Palette.lightPalette : Palette.dark;
    return AppScope(
      settings: _settings,
      client: _client,
      visuals: _visuals,
      palette: palette,
      native: _native,
      clipboard: _clipboard,
      transfers: _transfers,
      child: AccentScope(
        visuals: _visuals,
        child: MaterialApp(
          title: 'Wiremote',
          debugShowCheckedModeBanner: false,
          theme: buildTheme(palette),
          home: _paired ? const HomeScreen() : const PairScreen(),
        ),
      ),
    );
  }
}
