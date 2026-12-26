import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:wiremote/main.dart';
import 'package:wiremote/src/client.dart';
import 'package:wiremote/src/pairing.dart';
import 'package:wiremote/src/platform/native.dart';
import 'package:wiremote/src/platform/transport.dart';
import 'package:wiremote/src/protocol.dart';
import 'package:wiremote/src/settings.dart';

import 'pc.dart';

const _pc = SavedPc(
  name: 'Desk',
  host: '10.0.0.2',
  port: 8765,
  fingerprint: 'aa',
  token: 't',
  macs: ['30:56:0f:33:84:92'],
);

/// Pairs with anything; nothing else works.
class FakeTransport implements Transport {
  PairingLink? link;
  String? error;

  @override
  Future<SavedPc> pair(
    PairingLink link, {
    required String deviceName,
    required String installId,
  }) async {
    this.link = link;
    if (error != null) throw ServerException('pairing_failed', error!);
    return _pc;
  }

  @override
  dynamic noSuchMethod(Invocation i) => throw UnimplementedError();
}

/// Records messages instead of opening a socket.
class FakeClient extends WiremoteClient {
  FakeClient(super.settings, FakeTransport transport)
    : super(transport: transport);

  final sent = <List<Object?>>[];
  int reconnects = 0;
  Object? answer;

  @override
  void start() {}
  @override
  void stop() {}
  @override
  void reconnect() => reconnects++;
  @override
  void command(String type, [Map<String, Object?> args = const {}]) =>
      sent.add([type, args]);
  @override
  Future<Map<String, Object?>> request(
    String type, [
    Map<String, Object?> args = const {},
  ]) async {
    sent.add([type, args]);
    final a = answer;
    if (a is Exception) throw a;
    return {'type': 'done'};
  }

  @override
  Future<Uint8List> fetch(String path, {int maxBytes = 0}) async =>
      throw const ServerException('x', 'x');
}

void main() {
  late Settings settings;
  late FakeClient client;
  late FakeTransport transport;
  late FakeNative native;

  Future<void> pumpApp(
    WidgetTester tester, {
    bool paired = true,
    Size size = const Size(430, 932),
  }) async {
    tester.view.physicalSize = size * 3;
    tester.view.devicePixelRatio = 3;
    addTearDown(tester.view.reset);
    // No animated border: keeps the frame clock idle so pumpAndSettle can end.
    settings = Settings.memory({'borderVisibility': 'off'});
    if (paired) settings.addPc(_pc);
    transport = FakeTransport();
    client = FakeClient(settings, transport);
    native = FakeNative();
    await tester.pumpWidget(
      WiremoteApp(settings: settings, client: client, native: native),
    );
    await tester.pump();
  }

  Future<void> open(WidgetTester tester, String card) async {
    await tester.ensureVisible(find.text(card));
    await tester.pumpAndSettle();
    await tester.tap(find.text(card));
    await tester.pumpAndSettle();
  }

  Future<void> press(WidgetTester tester, Finder what) async {
    await tester.ensureVisible(what);
    await tester.pumpAndSettle();
    await tester.tap(what);
    await tester.pump(const Duration(milliseconds: 200));
  }

  testWidgets('first run pairs with a pasted link', (tester) async {
    await pumpApp(tester, paired: false);
    await tester.enterText(find.byType(TextField), 'my pc');
    await tester.tap(find.text('Pair'));
    await tester.pump();
    expect(find.textContaining('not a complete pairing link'), findsOneWidget);
    expect(transport.link, isNull);

    const link = 'https://10.0.0.2:8765/#K7QF-2MXD-0123-4567-89AB-CDEF-GHJK';
    transport.error = 'The code is wrong.';
    await tester.enterText(find.byType(TextField), link);
    await tester.tap(find.text('Pair'));
    await tester.pumpAndSettle();
    expect(find.text('The code is wrong.'), findsOneWidget);
    expect(settings.pc, isNull);

    transport.error = null;
    await tester.tap(find.text('Pair'));
    await tester.pumpAndSettle();
    expect(settings.pc!.name, 'Desk');
    expect(client.reconnects, 1);
    expect(find.text('MEDIA'), findsOneWidget);
  });

  testWidgets('shows PC state and sends media and volume commands', (
    tester,
  ) async {
    await pumpApp(tester);
    expect(find.text('Offline'), findsOneWidget);
    expect(find.text('Nothing there...'), findsOneWidget);

    client.status.value = ConnectionStatus.online;
    client.volume.value = const VolumeState(42, false);
    client.nowPlaying.value = const NowPlaying(
      active: true,
      title: 'Song',
      artist: 'Band',
      isPlaying: true,
      thumb: '/api/thumbnail?v=1',
    );
    client.devices.value = const [
      AudioDevice('a', 'Speakers', true),
      AudioDevice('b', 'Headset', false),
    ];
    await tester.pump();

    expect(find.text('Online'), findsOneWidget);
    expect(find.text('42%'), findsOneWidget);
    expect(find.text('Song'), findsOneWidget);
    expect(find.text('Playing'), findsOneWidget);

    await tester.tap(find.byIcon(Icons.pause));
    await tester.tap(find.byIcon(Icons.skip_next));
    await tester.tap(find.text('42%'));
    await tester.pump(const Duration(milliseconds: 200));
    expect(client.sent, [
      ['media_play_pause', <String, Object?>{}],
      ['media_next', <String, Object?>{}],
      ['mute', <String, Object?>{}],
    ]);

    // Output list: tapping the inactive device switches to it.
    client.sent.clear();
    await tester.tap(find.text('OUTPUT').first);
    await tester.pumpAndSettle();
    await tester.tap(find.text('Headset'));
    await tester.tap(find.text('Speakers'));
    await tester.pump(const Duration(milliseconds: 200));
    expect(client.sent, [
      [
        'set_device',
        {'id': 'b'},
      ],
    ]);
  });

  testWidgets('dragging the master slider sends throttled set_volume', (
    tester,
  ) async {
    await pumpApp(tester);
    client.volume.value = const VolumeState(50, false);
    await tester.pump();

    final slider = find.byType(Slider).first;
    await tester.drag(slider, const Offset(-400, 0));
    await tester.pump(const Duration(milliseconds: 200));
    final volumes = client.sent.where((c) => c[0] == 'set_volume').toList();
    expect(volumes, isNotEmpty);
    expect(volumes.last, [
      'set_volume',
      {'value': 0},
    ]);
    expect(find.text('0%'), findsOneWidget);

    // The PC echoes the new value back; the label follows it.
    client.volume.value = const VolumeState(0, false);
    await tester.pump(const Duration(seconds: 2));
    expect(find.text('0%'), findsOneWidget);
  });

  testWidgets('touchpad tap clicks and drag moves the cursor', (tester) async {
    await pumpApp(tester);
    await open(tester, 'CONTROLS');
    await tester.ensureVisible(find.text('TOUCHPAD'));
    await tester.pumpAndSettle();

    final pad = tester.getCenter(find.text('TOUCHPAD'));
    await tester.tapAt(pad);
    await tester.pump();
    expect(client.sent.last, [
      'mouse_click',
      {'button': 'left'},
    ]);

    client.sent.clear();
    final gesture = await tester.startGesture(pad);
    await gesture.moveBy(const Offset(10, 0));
    await gesture.moveBy(const Offset(10, 4));
    await gesture.up();
    await tester.pump();
    // Default sensitivity is 5x. No click after a drag.
    expect(client.sent, [
      [
        'mouse_move',
        {'dx': 50.0, 'dy': 0.0},
      ],
      [
        'mouse_move',
        {'dx': 50.0, 'dy': 20.0},
      ],
    ]);

    client.sent.clear();
    await tester.tap(find.text('R'));
    await tester.pump();
    expect(client.sent, [
      [
        'mouse_click',
        {'button': 'right'},
      ],
    ]);
  });

  testWidgets('keys: buttons, one-time modifiers, typing and a real keyboard', (
    tester,
  ) async {
    await pumpApp(tester);
    await open(tester, 'CONTROLS');
    await open(tester, 'KEYS');
    await press(tester, find.text('Esc'));
    await press(tester, find.text('Ctrl'));
    await press(tester, find.text('Alt'));
    await press(tester, find.text('F4'));
    await press(tester, find.text('F5'));
    expect(client.sent, [
      [
        'key_press',
        {'key': 'escape'},
      ],
      [
        'key_press',
        {
          'key': 'f4',
          'mods': ['ctrl', 'alt'],
        },
      ],
      [
        'key_press',
        {'key': 'f5'},
      ],
    ]);

    client.sent.clear();
    await press(tester, find.text('Keyboard'));
    final field = find
        .descendant(
          of: find.byType(Focus),
          matching: find.byWidgetPredicate(
            (w) => w is TextField && w.decoration?.hintText == '',
          ),
        )
        .first;
    await tester.enterText(field, ' Hé');
    await press(tester, find.text('Ctrl'));
    await tester.enterText(field, ' c');
    await tester.enterText(field, ' c');
    await tester.enterText(field, '');
    expect(client.sent, [
      [
        'type_text',
        {'text': 'Hé'},
      ],
      [
        'key_press',
        {
          'key': 'c',
          'mods': ['ctrl'],
        },
      ],
      [
        'type_text',
        {'text': 'c'},
      ],
      [
        'key_press',
        {'key': 'backspace'},
      ],
    ]);

    client.sent.clear();
    await tester.showKeyboard(field);
    await tester.sendKeyEvent(LogicalKeyboardKey.arrowUp);
    await tester.sendKeyDownEvent(LogicalKeyboardKey.controlLeft);
    await tester.sendKeyEvent(LogicalKeyboardKey.keyZ);
    await tester.sendKeyUpEvent(LogicalKeyboardKey.controlLeft);
    expect(client.sent, [
      [
        'key_press',
        {'key': 'up'},
      ],
      [
        'key_press',
        {
          'key': 'z',
          'mods': ['ctrl'],
        },
      ],
    ]);
  });

  testWidgets('power buttons send the delay, and lock while a timer runs', (
    tester,
  ) async {
    await pumpApp(tester);
    await open(tester, 'POWER');

    final fields = find.byType(TextField);
    final minutes = find.descendant(
      of: find
          .ancestor(of: find.text('Minutes'), matching: find.byType(Column))
          .first,
      matching: fields,
    );
    await tester.enterText(minutes.first, '2');
    await press(tester, find.text('Restart'));
    expect(client.sent.last, [
      'power',
      {'action': 'restart', 'seconds': 120},
    ]);

    client.timer.value = PowerTimer(
      'restart',
      DateTime.now().add(const Duration(seconds: 120)),
    );
    await tester.pump();
    expect(find.textContaining('Restart in 00:0'), findsOneWidget);

    client.sent.clear();
    await tester.tap(find.text('Sleep'));
    await tester.ensureVisible(find.text('Cancel'));
    await tester.tap(find.text('Cancel'));
    await tester.pump(const Duration(milliseconds: 200));
    expect(client.sent, [
      [
        'power',
        {'action': 'cancel', 'seconds': 0},
      ],
    ]);

    client.timer.value = null;
    await tester.pump();
  });

  testWidgets('clipboard: buttons, switches, and why something is off', (
    tester,
  ) async {
    await pumpApp(tester);
    client.status.value = ConnectionStatus.online;
    await tester.pump();
    await open(tester, 'CLIPBOARD');
    native.clipboard = const ClipboardText('note');
    await press(tester, find.text('Send to PC'));
    expect(client.sent.last, [
      'clipboard_set',
      {'text': 'note'},
    ]);
    await tester.pump();
    expect(find.text('Sent to the PC.'), findsOneWidget);

    expect(settings.clipboardFromPc, isFalse);
    expect(settings.clipboardToPc, isFalse);
    Finder toggle(String label) => find.descendant(
      of: find.ancestor(of: find.text(label), matching: find.byType(Row)).first,
      matching: find.byWidgetPredicate((w) => '${w.runtimeType}' == 'WmToggle'),
    );
    await press(tester, toggle('Receive automatically'));
    expect(settings.clipboardFromPc, isTrue);
    expect(client.sent.last, [
      'clipboard_watch',
      {'on': true},
    ]);

    native.allowService = false;
    await press(tester, toggle('Stay connected in the background'));
    await tester.pump();
    await tester.pumpAndSettle();
    expect(settings.stayConnected, isFalse);
    expect(find.textContaining('Allow notifications'), findsOneWidget);
    native.allowService = true;
    await press(tester, toggle('Stay connected in the background'));
    expect(settings.stayConnected, isTrue);

    client.features.value = const PcFeatures(
      watchProblem: 'Not on this desktop.',
    );
    await tester.pump();
    expect(find.text('Not on this desktop.'), findsOneWidget);
    await tester.pump(const Duration(seconds: 5));
  });

  testWidgets('commands: run, confirm, free-form only when allowed', (
    tester,
  ) async {
    await pumpApp(tester);
    client.status.value = ConnectionStatus.online;
    client.commands.value = const CommandList([
      SavedCommand('a', 'Lights'),
      SavedCommand('b', 'Clean up', confirm: true),
    ]);
    await tester.pump();
    await open(tester, 'COMMANDS');
    await press(tester, find.text('Lights'));
    await press(tester, find.text('Clean up'));
    expect(client.sent, [
      [
        'run_saved',
        {'command': 'a'},
      ],
    ]);
    await tester.pumpAndSettle();
    await tester.tap(find.text('Run'));
    await tester.pumpAndSettle();
    expect(client.sent.last, [
      'run_saved',
      {'command': 'b', 'confirmed': true},
    ]);

    expect(find.byType(TextField).hitTestable(), findsNothing);
    client.features.value = const PcFeatures(shellAllowed: true);
    client.runs.value = const [
      CommandRun(
        '1',
        'ls',
        output: 'file.txt\n',
        outcome: 'exited',
        exitCode: 2,
      ),
      CommandRun('2', 'sleep 9', output: 'zzz'),
    ];
    await tester.pumpAndSettle();
    expect(find.textContaining('Exit code 2'), findsOneWidget);
    expect(find.text('Running'), findsOneWidget);
    await press(tester, find.text('Cancel'));
    expect(client.sent.last, [
      'run_cancel',
      {'run': '2'},
    ]);
    await tester.enterText(find.widgetWithText(TextField, 'Command'), 'uptime');
    await tester.testTextInput.receiveAction(TextInputAction.done);
    await tester.pump();
    expect(client.sent.last, [
      'run_shell',
      {'line': 'uptime'},
    ]);
    await tester.pump(const Duration(seconds: 5));
  });

  testWidgets('files: offers can be saved or declined, sending asks where to', (
    tester,
  ) async {
    await pumpApp(tester);
    client.status.value = ConnectionStatus.online;
    client.features.value = const PcFeatures(
      maxFileBytes: 1000,
      otherDevices: [('x', 'Tablet')],
    );
    client.offers.value = const [FileOffer('t1', 'doc.pdf', 2500000, 'Desk')];
    await tester.pump();
    await open(tester, 'FILES');
    expect(find.text('2.5 MB from Desk'), findsOneWidget);
    await press(tester, find.byTooltip('Decline'));
    expect(client.sent.last, [
      'file_cancel',
      {'transfer': 't1'},
    ]);
    expect(client.offers.value, isEmpty);

    native.picked = [const PickedFile('u', 'big', 1001)];
    await press(tester, find.text('Send files'));
    await tester.pump();
    expect(find.textContaining('larger than 1.0 kB'), findsOneWidget);
    native.picked = [const PickedFile('u', 'ok', 10)];
    client.answer = const ServerException('failed', 'The disk is full.');
    await press(tester, find.text('Send files'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Tablet'));
    await tester.pumpAndSettle();
    expect(client.sent.last, [
      'file_offer',
      {'name': 'ok', 'size': 10, 'to': 'x'},
    ]);
    expect(find.text('The disk is full.'), findsOneWidget);
    await tester.pump(const Duration(seconds: 5));
  });

  testWidgets('whatever other apps hand over is sent only after a tap', (
    tester,
  ) async {
    await pumpApp(tester);
    client.status.value = ConnectionStatus.online;
    native.incoming = const Incoming('text', 'Look https://example.com/x', []);
    native.onIncoming!();
    await tester.pumpAndSettle();
    await tester.tap(find.text('Open on the PC'));
    await tester.pumpAndSettle();
    expect(client.sent.last, [
      'open_url',
      {'url': 'https://example.com/x'},
    ]);
    native.incoming = const Incoming('send_text', 'selected', []);
    native.onIncoming!();
    await tester.pumpAndSettle();
    // Another app could have sent this by itself, so nothing goes out yet.
    expect(client.sent.last[0], 'open_url');
    await tester.tap(find.text('Copy to the PC clipboard'));
    await tester.pumpAndSettle();
    expect(client.sent.last, [
      'clipboard_set',
      {'text': 'selected'},
    ]);
    await tester.pump(const Duration(seconds: 5));
  });

  testWidgets('a refusal explains itself and offers a way out', (tester) async {
    await pumpApp(tester);
    client.refusalMessage = 'Update needed: this app is older.';
    client.refusal.value = Refusal.updateNeeded;
    await tester.pumpAndSettle();
    expect(find.text('Update needed: this app is older.'), findsOneWidget);
    expect(find.text('Pair'), findsNothing);
    await tester.tap(find.text('Try again'));
    expect(client.reconnects, 1);
    client.refusal.value = Refusal.unauthorized;
    await tester.pumpAndSettle();
    expect(find.text('Pair'), findsOneWidget);
  });

  testWidgets('several PCs: switch, and wake the one that is off', (
    tester,
  ) async {
    await pumpApp(tester);
    settings.addPc(
      const SavedPc(
        name: 'Laptop',
        host: 'h',
        port: 1,
        fingerprint: 'bb',
        token: 't',
      ),
    );
    await tester.pumpAndSettle();
    await tester.tap(find.text('Laptop: Offline'));
    await tester.pumpAndSettle();
    // Only a PC with a known hardware address can be woken.
    expect(find.byTooltip('Wake'), findsOneWidget);
    await tester.tap(find.text('Desk'));
    await tester.pumpAndSettle();
    expect(settings.pc!.name, 'Desk');
    expect(client.reconnects, 1);
  });

  testWidgets('theme and accent settings apply and persist', (tester) async {
    await pumpApp(tester);
    await open(tester, 'MISCELLANEOUS');
    await open(tester, 'THEME');
    await tester.tap(find.text('Dark'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Light').last);
    await tester.pumpAndSettle();
    expect(settings.lightTheme, isTrue);
    expect(
      tester.widget<Scaffold>(find.byType(Scaffold)).backgroundColor ??
          Theme.of(tester.element(find.byType(Scaffold)))
              .scaffoldBackgroundColor,
      const Color(0xFFCBCFD8),
    );
  });

  for (final (width, columns) in [
    (360.0, 1),
    (430.0, 1),
    (900.0, 2),
    (1440.0, 3),
  ]) {
    testWidgets('layout at ${width.round()} px has $columns column(s)', (
      tester,
    ) async {
      await pumpApp(tester, size: Size(width, 900));
      client.features.value = const PcFeatures(shellAllowed: true);
      await tester.pumpAndSettle();
      final lefts = {
        for (final t in [
          'MEDIA',
          'CONTROLS',
          'CLIPBOARD',
          'COMMANDS',
          'FILES',
          'POWER',
          'MISCELLANEOUS',
        ])
          tester.getTopLeft(find.text(t)).dx.round(),
      };
      expect(lefts, hasLength(columns));
      expect(tester.takeException(), isNull);
      // The shutdown button is never one careless click away.
      expect(find.text('Shutdown').hitTestable(), findsNothing);
    });
  }
}
