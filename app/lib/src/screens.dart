import 'dart:async';
import 'dart:ui' show ImageFilter;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'client.dart';
import 'pairing.dart';
import 'platform/native.dart';
import 'platform/scanner.dart';
import 'platform/transport.dart';
import 'sections/audio_display.dart';
import 'sections/clipboard.dart';
import 'sections/commands.dart';
import 'sections/controls.dart';
import 'sections/files.dart';
import 'sections/media.dart';
import 'sections/misc.dart';
import 'sections/power.dart';
import 'theme.dart';
import 'widgets.dart';

SystemUiOverlayStyle _overlayStyle(Palette p) =>
    p.light ? SystemUiOverlayStyle.dark : SystemUiOverlayStyle.light;

class HomeScreen extends StatefulWidget {
  const HomeScreen({super.key});

  @override
  State<HomeScreen> createState() => _HomeScreenState();
}

class _HomeScreenState extends State<HomeScreen> {
  // Keys, so a card keeps its state when it moves to another column.
  final _media = const MediaSection(key: GlobalObjectKey('media'));
  final _audio = const AudioDisplaySection(key: GlobalObjectKey('audio'));
  final _controls = const ControlsSection(key: GlobalObjectKey('controls'));
  final _clipboard = const ClipboardSection(key: GlobalObjectKey('clipboard'));
  final _commands = const CommandsSection(key: GlobalObjectKey('commands'));
  final _files = const FilesSection(key: GlobalObjectKey('files'));
  final _power = const PowerSection(key: GlobalObjectKey('power'));
  final _misc = const MiscSection(key: GlobalObjectKey('misc'));

  StreamSubscription<String>? _notices;

  @override
  void initState() {
    super.initState();
    final scope = AppScope.read(context);
    _notices = scope.client.notices.stream.listen((text) {
      if (mounted) showNotice(ScaffoldMessenger.of(context), text);
    });
    scope.native.onIncoming = _takeIncoming;
    WidgetsBinding.instance.addPostFrameCallback((_) => _takeIncoming());
  }

  @override
  void dispose() {
    _notices?.cancel();
    super.dispose();
  }

  /// Something was shared to the app, or the Quick Settings tile was tapped.
  Future<void> _takeIncoming() async {
    final scope = AppScope.read(context);
    final messenger = ScaffoldMessenger.of(context);
    final Incoming? incoming;
    try {
      incoming = await scope.native.takeIncoming();
    } catch (_) {
      showNotice(messenger, 'What was shared could not be opened.');
      return;
    }
    if (incoming == null || !mounted) return;
    if (incoming.action == 'files' && incoming.files.isEmpty) {
      showNotice(messenger, 'The shared files could not be opened.');
      return;
    }
    if (!await scope.client.waitOnline(const Duration(seconds: 10))) {
      showNotice(messenger, 'The PC is not connected, so nothing was sent.');
      return;
    }
    if (!mounted) return;
    try {
      switch (incoming.action) {
        case 'send_clipboard':
          await _waitFocus();
          showNotice(messenger, await scope.clipboard.sendToPc());
        case 'files':
          await sendFiles(context, incoming.files, ask: true);
        case 'send_text' || 'text':
          await _shareText(scope, messenger, incoming.text!);
      }
    } catch (e) {
      showNotice(messenger, '$e');
    }
  }

  /// Android allows reading the clipboard only with focus, which comes a moment
  /// after the app was opened.
  static Future<void> _waitFocus() async {
    for (var i = 0; i < 30; i++) {
      final state = WidgetsBinding.instance.lifecycleState;
      if (state == null || state == AppLifecycleState.resumed) return;
      await Future<void>.delayed(const Duration(milliseconds: 100));
    }
  }

  Future<void> _shareText(
    AppScope scope,
    ScaffoldMessengerState messenger,
    String text,
  ) async {
    // Always ask: another app can send text here without the user's doing, and
    // what is on the PC's clipboard gets pasted without a second look.
    final link = findLink(text);
    final preview = text.length > 200 ? '${text.substring(0, 200)}…' : text;
    final action = await choose(context, preview, [
      if (link != null) ('open', 'Open on the PC'),
      ('copy', 'Copy to the PC clipboard'),
    ]);
    if (action == null) return;
    if (action == 'open') {
      await scope.client.request('open_url', {'url': link});
      showNotice(messenger, 'Opened on the PC.');
    } else {
      await scope.clipboard.sendText(text);
      showNotice(messenger, 'Sent to the PC.');
    }
  }

  List<List<Widget>> _columns(double width) {
    if (width >= 1240) {
      return [
        [_media, _audio, _power],
        [_controls],
        [_clipboard, _commands, _files, _misc],
      ];
    }
    if (width >= wideLayout) {
      return [
        [_media, _audio, _clipboard, _power, _misc],
        [_controls, _commands, _files],
      ];
    }
    return [
      [_media, _audio, _controls, _clipboard, _commands, _files, _power, _misc],
    ];
  }

  @override
  Widget build(BuildContext context) {
    final scope = context.scope;
    return AnnotatedRegion(
      value: _overlayStyle(scope.palette),
      child: Scaffold(
        body: Stack(
          children: [
            SafeArea(
              child: LayoutBuilder(
                builder: (context, constraints) {
                  final columns = _columns(constraints.maxWidth);
                  return SingleChildScrollView(
                    padding: const EdgeInsets.fromLTRB(20, 24, 20, 60),
                    child: Center(
                      child: ConstrainedBox(
                        constraints: BoxConstraints(
                          maxWidth:
                              columns.length * 430 + (columns.length - 1) * 20,
                        ),
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.stretch,
                          spacing: 20,
                          children: [
                            const _Header(),
                            Row(
                              crossAxisAlignment: CrossAxisAlignment.start,
                              spacing: 20,
                              children: [
                                for (final column in columns)
                                  Expanded(
                                    child: Column(
                                      crossAxisAlignment:
                                          CrossAxisAlignment.stretch,
                                      spacing: 20,
                                      children: column,
                                    ),
                                  ),
                              ],
                            ),
                          ],
                        ),
                      ),
                    ),
                  );
                },
              ),
            ),
            ValueListenableBuilder(
              valueListenable: scope.client.refusal,
              builder: (context, refusal, _) => refusal == null
                  ? const SizedBox.shrink()
                  : RefusalOverlay(refusal, scope.client.refusalMessage),
            ),
          ],
        ),
      ),
    );
  }
}

/// The http(s) link in a shared text: browsers often add the page's title.
String? findLink(String text) {
  final links = RegExp(r'https?://\S+').allMatches(text).toList();
  if (links.length != 1) return null;
  final uri = Uri.tryParse(links.single.group(0)!);
  return uri != null && uri.host.isNotEmpty ? uri.toString() : null;
}

class _Header extends StatelessWidget {
  const _Header();

  @override
  Widget build(BuildContext context) {
    final scope = context.scope;
    final p = scope.palette;
    return Padding(
      padding: const EdgeInsets.only(bottom: 5),
      child: Row(
        children: [
          const Expanded(
            child: Text(
              'Wiremote',
              style: TextStyle(
                fontSize: 24,
                fontWeight: FontWeight.w600,
                letterSpacing: -0.5,
              ),
            ),
          ),
          GestureDetector(
            onTap: () => showPcDialog(context),
            child: ListenableBuilder(
              listenable: Listenable.merge([
                scope.client.status,
                scope.settings,
              ]),
              builder: (context, _) {
                final online = scope.client.isOnline;
                final name = scope.settings.pcs.length > 1
                    ? '${scope.settings.pc?.name}: '
                    : '';
                return Container(
                  constraints: const BoxConstraints(maxWidth: 240),
                  padding: const EdgeInsets.symmetric(
                    horizontal: 12,
                    vertical: 6,
                  ),
                  decoration: BoxDecoration(
                    color: p.surface2,
                    borderRadius: BorderRadius.circular(20),
                  ),
                  child: Row(
                    mainAxisSize: MainAxisSize.min,
                    spacing: 6,
                    children: [
                      Container(
                        width: 8,
                        height: 8,
                        decoration: BoxDecoration(
                          shape: BoxShape.circle,
                          color: online ? p.success : Palette.danger,
                        ),
                      ),
                      Flexible(
                        child: Text(
                          '$name${online ? 'Online' : 'Offline'}',
                          maxLines: 1,
                          overflow: TextOverflow.ellipsis,
                          style: const TextStyle(
                            fontSize: 13,
                            fontWeight: FontWeight.w600,
                          ),
                        ),
                      ),
                    ],
                  ),
                );
              },
            ),
          ),
        ],
      ),
    );
  }
}

class _ErrorBox extends StatelessWidget {
  const _ErrorBox(this.text);
  final String text;

  @override
  Widget build(BuildContext context) => Container(
    padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
    decoration: BoxDecoration(
      color: Palette.danger.withValues(alpha: 0.12),
      borderRadius: BorderRadius.circular(8),
    ),
    child: Text(
      text,
      textAlign: TextAlign.center,
      style: const TextStyle(fontSize: 13.5, color: Palette.danger),
    ),
  );
}

/// Pairs with a scanned, pasted or typed link.
class PairForm extends StatefulWidget {
  const PairForm({super.key, this.onDone});
  final VoidCallback? onDone;

  @override
  State<PairForm> createState() => _PairFormState();
}

class _PairFormState extends State<PairForm> {
  final _link = TextEditingController();
  String? _error;
  bool _busy = false;

  @override
  void initState() {
    super.initState();
    // A browser that was opened with the link pairs right away.
    final opened = takePairingFragment();
    if (opened != null) {
      WidgetsBinding.instance.addPostFrameCallback((_) => _pair(opened));
    }
  }

  @override
  void dispose() {
    _link.dispose();
    super.dispose();
  }

  Future<void> _scan() async {
    final link = await scanPairingCode(context);
    if (link != null && mounted) await _pair(link);
  }

  Future<void> _pair(String text) async {
    if (_busy) return;
    final link = PairingLink.parse(text);
    if (link == null) {
      setState(
        () => _error =
            'This is not a complete pairing link. Run "wiremote pair" on the '
            'PC to get one.',
      );
      return;
    }
    setState(() {
      _busy = true;
      _error = null;
    });
    final scope = AppScope.read(context);
    try {
      final name = await scope.native.deviceName();
      final pc = await scope.client.transport.pair(
        link,
        deviceName: name.length > 60 ? name.substring(0, 60) : name,
        installId: scope.settings.installId,
      );
      scope.settings.addPc(pc);
      scope.client.reconnect();
      widget.onDone?.call();
    } catch (e) {
      if (!mounted) return;
      setState(
        () => _error = e is ServerException || e is CertificateMismatch
            ? '$e'
            : 'The PC did not answer. Are both on the same network?',
      );
    } finally {
      if (mounted) setState(() => _busy = false);
    }
  }

  @override
  Widget build(BuildContext context) {
    final native = context.scope.native;
    return Column(
      mainAxisSize: MainAxisSize.min,
      crossAxisAlignment: CrossAxisAlignment.stretch,
      spacing: 12,
      children: [
        if (native.canScan)
          panelButton('Scan QR code', _busy ? () {} : _scan, accent: true),
        TextField(
          controller: _link,
          keyboardType: TextInputType.url,
          autocorrect: false,
          enableSuggestions: false,
          decoration: fieldDecoration(
            context,
            native.canScan ? 'Or paste the link' : 'Paste the link',
          ),
          onChanged: (_) {
            if (_error != null) setState(() => _error = null);
          },
          onSubmitted: _pair,
        ),
        panelButton(
          _busy ? 'Pairing…' : 'Pair',
          () => _pair(_link.text),
          accent: !native.canScan,
        ),
        if (_error != null) _ErrorBox(_error!),
      ],
    );
  }
}

/// The saved PCs, the ones found nearby, and pairing with a new one.
Future<void> showPcDialog(BuildContext context) {
  final web = AppScope.read(context).native.isWeb;
  return showPanel<void>(
    context,
    web ? 'Pairing' : 'Your PCs',
    (context) => [web ? const _WebPairing() : const _PcList()],
  );
}

class _WebPairing extends StatelessWidget {
  const _WebPairing();

  @override
  Widget build(BuildContext context) {
    final scope = context.scope;
    final pc = scope.settings.pc;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      spacing: 12,
      children: [
        Text(
          pc == null
              ? 'This browser is not paired.'
              : 'This browser is paired with ${pc.name}.',
          textAlign: TextAlign.center,
        ),
        if (pc != null)
          panelButton('Forget this PC', () {
            scope.settings.removePc(pc);
            scope.client.reconnect();
            Navigator.pop(context);
          }),
      ],
    );
  }
}

class _PcList extends StatefulWidget {
  const _PcList();

  @override
  State<_PcList> createState() => _PcListState();
}

class _PcListState extends State<_PcList> {
  bool _adding = false;

  Future<void> _wake(SavedPc pc) async {
    final native = AppScope.read(context).native;
    final messenger = ScaffoldMessenger.of(context);
    try {
      await native.wake(pc);
      showNotice(messenger, 'Wake signal sent to ${pc.name}.');
    } catch (_) {
      showNotice(messenger, 'The wake signal could not be sent.');
    }
  }

  Future<void> _remove(SavedPc pc) async {
    final scope = AppScope.read(context);
    final navigator = Navigator.of(context);
    if (!await confirm(context, 'Remove ${pc.name}?', 'Remove')) return;
    final current = scope.settings.pc?.fingerprint == pc.fingerprint;
    if (scope.settings.pcs.length == 1) navigator.pop();
    scope.settings.removePc(pc);
    if (current) scope.client.reconnect();
  }

  @override
  Widget build(BuildContext context) {
    final scope = context.scope;
    final p = scope.palette;
    return ListenableBuilder(
      listenable: Listenable.merge([scope.settings, scope.client.status]),
      builder: (context, _) {
        final current = scope.settings.pc?.fingerprint;
        return Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          spacing: 10,
          children: [
            for (final pc in scope.settings.pcs)
              Row(
                children: [
                  Expanded(
                    child: DeviceButton(
                      label: pc.name,
                      active: pc.fingerprint == current,
                      onTap: () {
                        if (pc.fingerprint != current) {
                          scope.settings.selectPc(pc);
                          scope.client.reconnect();
                        }
                        Navigator.pop(context);
                      },
                    ),
                  ),
                  if (pc.macs.isNotEmpty &&
                      !(pc.fingerprint == current && scope.client.isOnline))
                    IconButton(
                      tooltip: 'Wake',
                      icon: const Icon(Icons.power_settings_new, size: 20),
                      onPressed: () => _wake(pc),
                    ),
                  IconButton(
                    tooltip: 'Remove',
                    icon: Icon(
                      Icons.delete_outline,
                      size: 20,
                      color: p.secondary,
                    ),
                    onPressed: () => _remove(pc),
                  ),
                ],
              ),
            if (_adding)
              PairForm(onDone: () => Navigator.of(context).pop())
            else
              panelButton('Add a PC', () => setState(() => _adding = true)),
          ],
        );
      },
    );
  }
}

/// First run: no PC paired yet.
class PairScreen extends StatefulWidget {
  const PairScreen({super.key});

  @override
  State<PairScreen> createState() => _PairScreenState();
}

class _PairScreenState extends State<PairScreen> {
  final List<FoundPc> _found = [];
  Native? _native;

  @override
  void initState() {
    super.initState();
    final native = AppScope.read(context).native;
    if (!native.canDiscover) return;
    _native = native;
    native.onFound = (pc) {
      if (!mounted || _found.any((f) => f.id == pc.id)) return;
      setState(() => _found.add(pc));
    };
    native.startDiscovery().ignore();
  }

  @override
  void dispose() {
    _native?.stopDiscovery().ignore();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final p = context.palette;
    final style = TextStyle(fontSize: 14, height: 1.45, color: p.secondary);
    return AnnotatedRegion(
      value: _overlayStyle(p),
      child: Scaffold(
        body: SafeArea(
          child: Center(
            child: SingleChildScrollView(
              padding: const EdgeInsets.all(20),
              child: Panel(
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    const Text(
                      'Wiremote',
                      textAlign: TextAlign.center,
                      style: TextStyle(
                        fontSize: 24,
                        fontWeight: FontWeight.w600,
                        letterSpacing: -0.5,
                      ),
                    ),
                    const SizedBox(height: 10),
                    Text(
                      context.scope.native.canScan
                          ? 'Run "wiremote pair" on your PC and scan the code '
                                'it shows.'
                          : 'Run "wiremote pair" on your PC and open or paste '
                                'the link it shows.',
                      textAlign: TextAlign.center,
                      style: style,
                    ),
                    if (_found.isNotEmpty) ...[
                      const SizedBox(height: 10),
                      Text(
                        'Found nearby: ${_found.map((f) => f.name).join(', ')}',
                        textAlign: TextAlign.center,
                        style: style,
                      ),
                    ],
                    const SizedBox(height: 20),
                    const PairForm(),
                  ],
                ),
              ),
            ),
          ),
        ),
      ),
    );
  }
}

/// Covers the screen when the PC, or the app itself, refused to connect.
class RefusalOverlay extends StatelessWidget {
  const RefusalOverlay(this.refusal, this.message, {super.key});
  final Refusal refusal;
  final String message;

  @override
  Widget build(BuildContext context) {
    final scope = context.scope;
    final p = scope.palette;
    final (icon, title) = switch (refusal) {
      Refusal.unauthorized => (Icons.lock_outline, 'Not paired'),
      Refusal.updateNeeded => (Icons.system_update, 'Update needed'),
      Refusal.replaced => (Icons.devices, 'Open somewhere else'),
      Refusal.certificate => (Icons.gpp_bad_outlined, 'Unknown PC'),
    };
    final pairAgain =
        refusal == Refusal.unauthorized || refusal == Refusal.certificate;
    return Positioned.fill(
      child: BackdropFilter(
        filter: ImageFilter.blur(sigmaX: 8, sigmaY: 8),
        child: ColoredBox(
          color: p.light ? const Color(0xBFC8CDD7) : const Color(0xD1000000),
          child: SafeArea(
            child: Center(
              child: SingleChildScrollView(
                padding: const EdgeInsets.all(20),
                child: Panel(
                  child: Column(
                    mainAxisSize: MainAxisSize.min,
                    crossAxisAlignment: CrossAxisAlignment.stretch,
                    spacing: 12,
                    children: [
                      Icon(icon, size: 40, color: context.accent),
                      Text(
                        title,
                        textAlign: TextAlign.center,
                        style: const TextStyle(
                          fontSize: 21,
                          fontWeight: FontWeight.w700,
                        ),
                      ),
                      Text(
                        message,
                        textAlign: TextAlign.center,
                        style: TextStyle(
                          fontSize: 14,
                          height: 1.45,
                          color: p.secondary,
                        ),
                      ),
                      if (pairAgain) const PairForm(),
                      panelButton(
                        'Try again',
                        scope.client.reconnect,
                        accent: !pairAgain,
                      ),
                      if (!scope.native.isWeb)
                        panelButton('Your PCs', () => showPcDialog(context)),
                    ],
                  ),
                ),
              ),
            ),
          ),
        ),
      ),
    );
  }
}
