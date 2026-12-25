# Wiremote app

The Flutter app for Android and the browser. See the [main README](../README.md) for setup, building and tests.

- `lib/main.dart`: startup and lifecycle: connect while visible, find a PC whose address changed.
- `lib/src/client.dart`: the connection, the PC's state, requests, and what may be repeated after a reconnect.
- `lib/src/pairing.dart`: the pairing link and the saved PCs.
- `lib/src/clipboard_sync.dart`, `transfers.dart`: clipboard and files.
- `lib/src/platform/`: what differs between phone and browser. `transport_io.dart` pins the certificate.
- `lib/src/sections/`: the cards. `widgets.dart` and `theme.dart` hold the look.
- `android/app/src/main/kotlin/`: share sheet, tile, background service, files, discovery.
