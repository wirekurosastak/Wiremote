import 'package:flutter/foundation.dart';

import 'client.dart';
import 'pairing.dart';
import 'platform/transport.dart';
import 'protocol.dart';

enum TransferState { waiting, running, done, failed }

/// One file on its way, as shown in the list.
class FileTransfer extends ChangeNotifier {
  FileTransfer(this.name, this.size, {required this.incoming});

  /// Shows at once, also while other files are still ahead of this one.
  void cancel() {
    cancelSignal.cancel();
    if (isOpen) _set(TransferState.failed, 'Cancelled');
  }

  final String name;
  final int size;
  final bool incoming;
  final cancelSignal = CancelSignal();

  /// The PC's id for this transfer, once it has one.
  String? id;
  TransferState state = TransferState.waiting;
  int bytes = 0;

  /// The final name, or what went wrong.
  String message = '';
  DateTime _lastShown = DateTime(0);

  double get progress => size == 0 ? 0 : (bytes / size).clamp(0, 1);
  bool get isOpen =>
      state == TransferState.waiting || state == TransferState.running;

  void _progress(int value) {
    bytes = value;
    // Thousands of small steps per second would only cost battery.
    final now = DateTime.now();
    if (now.difference(_lastShown) < const Duration(milliseconds: 100)) return;
    _lastShown = now;
    notifyListeners();
  }

  void _set(TransferState s, [String text = '']) {
    state = s;
    message = text;
    notifyListeners();
  }
}

/// Sends and receives files, one after the other.
class Transfers extends ChangeNotifier {
  Transfers(this.client) {
    client.onTransferFailed = (id, message) {
      for (final t in items) {
        if (t.id != id || !t.isOpen) continue;
        t._set(TransferState.failed, message);
        t.cancelSignal.cancel();
      }
    };
  }

  final WiremoteClient client;
  final List<FileTransfer> items = [];
  Future<void> _last = Future.value();

  bool get isBusy => items.any((t) => t.isOpen);

  Future<void> _enqueue(
    FileTransfer t,
    Future<String> Function(SavedPc pc) work,
  ) {
    items.insert(0, t);
    notifyListeners();
    // The PC in use when the user started it, even if they switch meanwhile.
    final pc = client.settings.pc!;
    return _last = _last.then((_) async {
      if (t.cancelSignal.isCancelled) {
        notifyListeners();
        return;
      }
      try {
        t._set(TransferState.running);
        // A short gap must not fail everything that is still in line.
        await client.waitOnline(const Duration(seconds: 30));
        if (client.settings.pc?.fingerprint != pc.fingerprint) {
          throw const ServerException('failed', 'Another PC was chosen.');
        }
        if (t.cancelSignal.isCancelled) throw const CancelledException();
        final name = await work(pc);
        if (t.isOpen) t._set(TransferState.done, name);
      } catch (e) {
        final reason = switch (e) {
          CancelledException() => 'Cancelled',
          ServerException() || CertificateMismatch() => '$e',
          _ => 'The connection was lost.',
        };
        // The PC forgets the transfer and removes its partial file.
        // An offer that only the network interrupted stays, to be tried again.
        final giveUp =
            !t.incoming || t.cancelSignal.isCancelled || e is ServerException;
        if (t.id != null && giveUp && client.isOnline) {
          client.command('file_cancel', {'transfer': t.id});
        }
        if (t.isOpen) t._set(TransferState.failed, reason);
      }
      notifyListeners();
    });
  }

  /// [to] is another paired device, or null for the PC itself.
  void send(List<OutgoingFile> files, {String? to}) {
    for (final file in files) {
      final t = FileTransfer(file.name, file.size, incoming: false);
      _enqueue(t, (pc) async {
        final ready = await client.request('file_offer', {
          'name': file.name,
          'size': file.size,
          'to': ?to,
        });
        t.id = '${ready['transfer']}';
        return client.transport.upload(
          pc,
          t.id!,
          file,
          t._progress,
          t.cancelSignal,
        );
      });
    }
  }

  void accept(FileOffer offer) {
    client.dropOffer(offer.transfer);
    final t = FileTransfer(offer.name, offer.size, incoming: true)
      ..id = offer.transfer;
    _enqueue(t, (pc) async {
      final ready = await client.request('file_accept', {
        'transfer': offer.transfer,
      });
      return client.transport.download(
        pc,
        offer.transfer,
        '${ready['ticket']}',
        offer.name,
        offer.size,
        t._progress,
        t.cancelSignal,
      );
    });
  }

  void decline(FileOffer offer) {
    client.command('file_cancel', {'transfer': offer.transfer});
    client.dropOffer(offer.transfer);
  }

  void clearFinished() {
    items.removeWhere((t) => !t.isOpen);
    notifyListeners();
  }

  @override
  void dispose() {
    client.onTransferFailed = null;
    super.dispose();
  }
}
