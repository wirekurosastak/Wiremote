import 'package:flutter/material.dart';

import '../platform/native.dart';
import '../theme.dart';
import '../widgets.dart';

class ClipboardSection extends StatelessWidget {
  const ClipboardSection({super.key});

  Future<void> _run(
    BuildContext context,
    Future<String> Function() action,
  ) async {
    final messenger = ScaffoldMessenger.of(context);
    String message;
    try {
      message = await action();
    } catch (e) {
      message =
          context.mounted &&
              AppScope.read(context).native.isWeb &&
              '$e'.contains('NotAllowed')
          ? 'The browser did not allow access to its clipboard.'
          : '$e';
    }
    showNotice(messenger, message);
  }

  @override
  Widget build(BuildContext context) {
    final scope = context.scope;
    final sync = scope.clipboard;
    final settings = scope.settings;
    final native = scope.native;
    return SectionCard(
      header: const SectionTitle('Clipboard'),
      child: ListenableBuilder(
        listenable: Listenable.merge([settings, scope.client.features]),
        builder: (context, _) {
          final features = scope.client.features.value;
          final problem = features.clipboardProblem;
          final watchProblem = features.watchProblem;
          return Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            spacing: 10,
            children: [
              if (problem != null) Hint(problem),
              Row(
                spacing: 10,
                children: [
                  Expanded(
                    child: WmButton(
                      accent: true,
                      height: 52,
                      fontSize: 15,
                      fontWeight: FontWeight.w600,
                      enabled: problem == null,
                      onTap: () => _run(context, sync.sendToPc),
                      child: const Text('Send to PC'),
                    ),
                  ),
                  Expanded(
                    child: WmButton(
                      height: 52,
                      fontSize: 15,
                      fontWeight: FontWeight.w600,
                      enabled: problem == null,
                      onTap: () => _run(context, sync.copyFromPc),
                      child: const Text('Copy from PC'),
                    ),
                  ),
                ],
              ),
              if (native.canSyncClipboard) ...[
                MiscRow(
                  label: 'Send automatically',
                  note:
                      'Phones let an app read the clipboard only while it is '
                      'open, so this happens when you open Wiremote.',
                  child: WmToggle(
                    value: settings.clipboardToPc,
                    onChanged: (v) {
                      settings.clipboardToPc = v;
                      sync.onSettings();
                    },
                  ),
                ),
                MiscRow(
                  label: 'Receive automatically',
                  note:
                      watchProblem ??
                      (settings.stayConnected
                          ? 'Also works in the background.'
                          : 'Works while Wiremote is open.'),
                  child: WmToggle(
                    value: settings.clipboardFromPc && watchProblem == null,
                    onChanged: (v) {
                      if (watchProblem != null) return;
                      settings.clipboardFromPc = v;
                      sync.onSettings();
                    },
                  ),
                ),
              ] else
                const Hint(
                  'Browsers do not allow automatic sync. Use the buttons.',
                ),
              if (native.canStayConnected)
                MiscRow(
                  label: 'Stay connected in the background',
                  note:
                      'Shows a notification and uses some battery. Also lets '
                      'file offers arrive.',
                  child: WmToggle(
                    value: settings.stayConnected,
                    onChanged: (v) => _setStayConnected(context, native, v),
                  ),
                ),
            ],
          );
        },
      ),
    );
  }

  Future<void> _setStayConnected(
    BuildContext context,
    Native native,
    bool on,
  ) async {
    final settings = AppScope.read(context).settings;
    final messenger = ScaffoldMessenger.of(context);
    if (!on) {
      settings.stayConnected = false;
      await native.stopService();
    } else if (await native.startService()) {
      settings.stayConnected = true;
    } else {
      showNotice(messenger, 'Allow notifications for Wiremote to use this.');
    }
  }
}
