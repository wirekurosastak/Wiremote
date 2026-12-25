import 'package:flutter/widgets.dart';

/// Browsers open the link itself, so there is nothing to scan. The scanner
/// package stays out of the web build because it loads code from elsewhere.
Future<String?> scanPairingCode(BuildContext context) async => null;
