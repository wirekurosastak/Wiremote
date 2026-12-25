import 'package:flutter/material.dart';

import '../platform/transport.dart';
import '../protocol.dart';
import '../theme.dart';
import '../transfers.dart';
import '../widgets.dart';

class FilesSection extends StatelessWidget {
  const FilesSection({super.key});

  Future<void> _pick(BuildContext context) async {
    final scope = AppScope.read(context);
    final messenger = ScaffoldMessenger.of(context);
    try {
      final files = await scope.native.pickFiles();
      if (files.isEmpty || !context.mounted) return;
      await sendFiles(context, files);
    } catch (_) {
      showNotice(messenger, 'The files could not be opened.');
    }
  }

  @override
  Widget build(BuildContext context) {
    final scope = context.scope;
    final transfers = scope.transfers;
    return ListenableBuilder(
      listenable: Listenable.merge([scope.client.offers, transfers]),
      builder: (context, _) {
        final offers = scope.client.offers.value;
        return SectionCard(
          header: Row(
            spacing: 8,
            children: [
              const SectionTitle('Files'),
              if (offers.isNotEmpty) _Badge(offers.length),
            ],
          ),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            spacing: 10,
            children: [
              if (scope.native.canPickFiles)
                WmButton(
                  accent: true,
                  height: 52,
                  fontSize: 15,
                  fontWeight: FontWeight.w600,
                  onTap: () => _pick(context),
                  child: const Text('Send files'),
                )
              else
                const Hint('Files are not available on this system yet.'),
              if (scope.native.canReceiveFiles)
                for (final offer in offers) _OfferView(offer),
              for (final t in transfers.items)
                _TransferView(t, key: ObjectKey(t)),
              if (transfers.items.any((t) => !t.isOpen))
                WmButton(
                  height: 40,
                  fontSize: 13,
                  onTap: transfers.clearFinished,
                  child: const Text('Clear list'),
                ),
            ],
          ),
        );
      },
    );
  }
}

/// Sends files to the PC, or asks where to when other devices are paired.
/// [ask] always asks, for files that another app handed over.
Future<void> sendFiles(
  BuildContext context,
  List<OutgoingFile> files, {
  bool ask = false,
}) async {
  final scope = AppScope.read(context);
  final messenger = ScaffoldMessenger.of(context);
  // The file picker covered the app, so the connection is only coming back.
  if (!await scope.client.waitOnline(const Duration(seconds: 10))) {
    showNotice(messenger, 'The PC is not connected, so nothing was sent.');
    return;
  }
  if (!context.mounted) return;
  final features = scope.client.features.value;
  final tooLarge = files.where((f) => f.size > features.maxFileBytes);
  if (tooLarge.isNotEmpty) {
    showNotice(
      messenger,
      '${tooLarge.first.name} is larger than ${formatBytes(features.maxFileBytes)}.',
    );
    return;
  }
  String? to;
  if (ask || features.otherDevices.isNotEmpty) {
    final choice = await choose(
      context,
      files.length == 1
          ? 'Send ${files.single.name} to'
          : 'Send ${files.length} files to',
      [('', scope.settings.pc?.name ?? 'PC'), ...features.otherDevices],
    );
    if (choice == null) return;
    to = choice.isEmpty ? null : choice;
  }
  scope.transfers.send(files, to: to);
}

class _Badge extends StatelessWidget {
  const _Badge(this.count);
  final int count;

  @override
  Widget build(BuildContext context) => AccentBox(
    borderRadius: BorderRadius.circular(10),
    child: Padding(
      padding: const EdgeInsets.symmetric(horizontal: 7, vertical: 1),
      child: Text(
        '$count',
        style: TextStyle(
          fontSize: 12,
          fontWeight: FontWeight.w700,
          color: context.palette.onAccent,
        ),
      ),
    ),
  );
}

class _Tile extends StatelessWidget {
  const _Tile({
    required this.icon,
    required this.title,
    required this.detail,
    this.progress,
    this.actions = const [],
  });
  final IconData icon;
  final String title;
  final String detail;
  final double? progress;
  final List<Widget> actions;

  @override
  Widget build(BuildContext context) {
    final p = context.palette;
    return Container(
      padding: const EdgeInsets.all(12),
      decoration: BoxDecoration(
        color: p.surface2,
        borderRadius: BorderRadius.circular(12),
      ),
      child: Column(
        spacing: 8,
        children: [
          Row(
            spacing: 10,
            children: [
              Icon(icon, size: 20, color: context.accent),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      title,
                      maxLines: 2,
                      overflow: TextOverflow.ellipsis,
                      style: const TextStyle(
                        fontSize: 14,
                        fontWeight: FontWeight.w600,
                      ),
                    ),
                    Text(
                      detail,
                      style: TextStyle(fontSize: 12, color: p.secondary),
                    ),
                  ],
                ),
              ),
              ...actions,
            ],
          ),
          if (progress != null)
            ClipRRect(
              borderRadius: BorderRadius.circular(3),
              child: LinearProgressIndicator(
                value: progress,
                minHeight: 6,
                color: context.accent,
                backgroundColor: p.surface3,
              ),
            ),
        ],
      ),
    );
  }
}

Widget _iconButton(IconData icon, String label, VoidCallback onTap) =>
    IconButton(
      icon: Icon(icon, size: 20),
      tooltip: label,
      visualDensity: VisualDensity.compact,
      onPressed: onTap,
    );

class _OfferView extends StatelessWidget {
  const _OfferView(this.offer);
  final FileOffer offer;

  @override
  Widget build(BuildContext context) {
    final transfers = context.scope.transfers;
    return _Tile(
      icon: Icons.file_present_outlined,
      title: offer.name,
      detail: '${formatBytes(offer.size)} from ${offer.from}',
      actions: [
        _iconButton(Icons.close, 'Decline', () => transfers.decline(offer)),
        _iconButton(Icons.download, 'Save', () => transfers.accept(offer)),
      ],
    );
  }
}

class _TransferView extends StatelessWidget {
  const _TransferView(this.transfer, {super.key});
  final FileTransfer transfer;

  @override
  Widget build(BuildContext context) => ListenableBuilder(
    listenable: transfer,
    builder: (context, _) {
      final t = transfer;
      final web = context.scope.native.isWeb;
      return _Tile(
        icon: t.incoming ? Icons.download : Icons.upload,
        title: t.state == TransferState.done ? t.message : t.name,
        detail: switch (t.state) {
          TransferState.waiting => 'Waiting',
          TransferState.running =>
            '${formatBytes(t.bytes)} of ${formatBytes(t.size)}',
          TransferState.done when t.incoming && web => 'Handed to the browser',
          TransferState.done when t.incoming => 'Saved to Downloads',
          TransferState.done => 'Sent',
          TransferState.failed => t.message,
        },
        progress: t.isOpen ? t.progress : null,
        actions: [if (t.isOpen) _iconButton(Icons.close, 'Cancel', t.cancel)],
      );
    },
  );
}
