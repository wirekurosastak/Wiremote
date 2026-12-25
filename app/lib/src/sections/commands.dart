import 'package:flutter/material.dart';

import '../protocol.dart';
import '../theme.dart';
import '../widgets.dart';

class CommandsSection extends StatefulWidget {
  const CommandsSection({super.key});

  @override
  State<CommandsSection> createState() => _CommandsSectionState();
}

class _CommandsSectionState extends State<CommandsSection> {
  final _line = TextEditingController();

  @override
  void dispose() {
    _line.dispose();
    super.dispose();
  }

  /// Sent once. If the connection drops now, the user decides what to do.
  Future<void> _request(String type, Map<String, Object?> args) async {
    final messenger = ScaffoldMessenger.of(context);
    try {
      final answer = await AppScope.read(context).client.request(type, args);
      if (answer['type'] == 'done') showNotice(messenger, 'Started.');
    } catch (e) {
      showNotice(messenger, '$e');
    }
  }

  Future<void> _runSaved(SavedCommand c) async {
    if (c.confirm) {
      final ok = await confirm(context, 'Run "${c.name}" on the PC?', 'Run');
      if (!ok) return;
    }
    await _request('run_saved', {
      'command': c.id,
      if (c.confirm) 'confirmed': true,
    });
  }

  void _runLine() {
    final line = _line.text.trim();
    if (line.isEmpty) return;
    _line.clear();
    _request('run_shell', {'line': line});
  }

  @override
  Widget build(BuildContext context) {
    final client = context.scope.client;
    return SectionCard(
      header: const SectionTitle('Commands'),
      child: ListenableBuilder(
        listenable: Listenable.merge([
          client.commands,
          client.features,
          client.runs,
        ]),
        builder: (context, _) {
          final problem =
              client.features.value.commandsProblem ??
              client.commands.value?.problem;
          final saved =
              client.commands.value?.commands ?? const <SavedCommand>[];
          final shell = client.features.value.shellAllowed;
          return Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            spacing: 10,
            children: [
              if (problem != null)
                Hint(problem)
              else if (saved.isEmpty && !shell)
                const Hint(
                  'Add commands to commands.json on the PC to see them here.',
                ),
              for (var i = 0; i < saved.length; i += 2)
                Row(
                  spacing: 10,
                  children: [
                    for (final c in saved.skip(i).take(2))
                      Expanded(
                        child: WmButton(
                          height: 52,
                          fontSize: 15,
                          onTap: () => _runSaved(c),
                          child: Padding(
                            padding: const EdgeInsets.symmetric(horizontal: 10),
                            child: Text(
                              c.name,
                              maxLines: 2,
                              overflow: TextOverflow.ellipsis,
                            ),
                          ),
                        ),
                      ),
                    if (i + 1 >= saved.length)
                      const Expanded(child: SizedBox()),
                  ],
                ),
              if (shell && problem == null)
                Row(
                  spacing: 10,
                  children: [
                    Expanded(
                      child: TextField(
                        controller: _line,
                        autocorrect: false,
                        enableSuggestions: false,
                        style: _mono(context),
                        decoration: fieldDecoration(context, 'Command'),
                        onSubmitted: (_) => _runLine(),
                      ),
                    ),
                    SizedBox(
                      width: 52,
                      child: WmButton(
                        accent: true,
                        height: 48,
                        onTap: _runLine,
                        child: const Icon(
                          Icons.play_arrow,
                          semanticLabel: 'Run',
                        ),
                      ),
                    ),
                  ],
                ),
              for (final run in client.runs.value.reversed.take(10))
                _RunView(
                  run,
                  key: ValueKey(run.id),
                  onCancel: () => client.command('run_cancel', {'run': run.id}),
                ),
            ],
          );
        },
      ),
    );
  }
}

TextStyle _mono(BuildContext context) => TextStyle(
  fontFamily: 'LiberationMono',
  fontSize: 13,
  height: 1.35,
  color: context.palette.text,
);

class _RunView extends StatelessWidget {
  const _RunView(this.run, {super.key, required this.onCancel});
  final CommandRun run;
  final VoidCallback onCancel;

  String get _status {
    final seconds = (run.duration.inMilliseconds / 1000).toStringAsFixed(1);
    return switch (run.outcome) {
      null => 'Running',
      'exited' => 'Exit code ${run.exitCode} after $seconds s',
      'cancelled' => 'Cancelled after $seconds s',
      'timeout' => 'Stopped: it ran longer than allowed ($seconds s)',
      final other => '${other[0].toUpperCase()}${other.substring(1)}',
    };
  }

  @override
  Widget build(BuildContext context) {
    final p = context.palette;
    final failed = !run.isRunning && run.exitCode != 0;
    return Container(
      padding: const EdgeInsets.all(12),
      decoration: BoxDecoration(
        color: p.surface2,
        borderRadius: BorderRadius.circular(12),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        spacing: 8,
        children: [
          Row(
            children: [
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      run.name,
                      maxLines: 2,
                      overflow: TextOverflow.ellipsis,
                      style: const TextStyle(
                        fontSize: 14,
                        fontWeight: FontWeight.w600,
                      ),
                    ),
                    Text(
                      _status,
                      style: TextStyle(
                        fontSize: 12,
                        color: failed ? Palette.danger : p.secondary,
                      ),
                    ),
                  ],
                ),
              ),
              if (run.isRunning)
                WmButton(
                  height: 36,
                  fontSize: 13,
                  background: p.surface,
                  foreground: Palette.danger,
                  onTap: onCancel,
                  child: const Padding(
                    padding: EdgeInsets.symmetric(horizontal: 12),
                    child: Text('Cancel'),
                  ),
                ),
            ],
          ),
          if (run.output.isNotEmpty)
            Container(
              constraints: const BoxConstraints(maxHeight: 260),
              padding: const EdgeInsets.all(10),
              decoration: BoxDecoration(
                color: p.bg,
                borderRadius: BorderRadius.circular(8),
              ),
              // Starts at the end and stays there while output arrives.
              child: SingleChildScrollView(
                reverse: true,
                child: SelectableText(
                  run.output.trimRight(),
                  style: _mono(context),
                ),
              ),
            ),
        ],
      ),
    );
  }
}
