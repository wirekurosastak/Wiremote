# Changelog

## 1.1.0

A new foundation. **Pair every device again**: the old app and token do not work with this version, and this app does
not work with the old server.

### New
- Pairing with a QR code or link, several devices at once, and `wiremote devices` to list and revoke them.
- Clipboard for text in both directions, by button or automatically, with a share target, a text-selection action, a
  Quick Settings tile and an optional background connection on Android.
- Pictures on the clipboard, in both directions, by button.
- Saved commands, and free-form commands for devices you allow, with live output and cancel.
- Files in both directions, from the app, the share sheet, the browser and `wiremote send`.
- All special keys, shortcuts, and real keyboards in the browser.
- Several PCs, found again when their address changes, and Wake-on-LAN.
- Open a shared link on the PC.
- Installers for Linux and Windows that need no SDK, and releases built by CI.

### Changed
- The browser shows the same app as the phone, also on wide screens. The old web page is gone.
- One port (8765) with TLS. Port 8766 is no longer used.
- Settings and state are in the standard folders of each system.
- Android 10 or newer is needed.

### Fixed
- Anyone on the network could take control while no phone was connected.
- The Windows server did not compile.
- Power buttons and typed text were repeated after a reconnect.
- A lost connection could leave a mouse button pressed.
- Typing used the clipboard for some characters and typed wrong ones on layouts with AltGr.
- "Extend" assumed that every monitor is 1920 pixels wide, and the last active monitor could be turned off.
- Linux kept asking for the current song with no phone connected.
