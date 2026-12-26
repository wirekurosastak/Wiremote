# Wiremote

Control your PC from your phone: media, volume, monitors, mouse and keyboard, power, clipboard, commands and files. A
small server runs on the PC (Linux or Windows). You use it from the Android app or from any browser.

Everything stays on your own network. There is no cloud service, no account and no telemetry.

## Features

- **Media**: play, pause, skip, seek, with title and cover.
- **Audio**: volume, mute, output device, and a mixer for each app.
- **Displays**: brightness, monitors on and off, primary monitor, extend or clone.
- **Touchpad and keyboard**: gestures, all special keys, and shortcuts such as Ctrl+Alt+T.
- **Clipboard**: text in both directions, by button or automatically. Pictures by button.
- **Commands**: buttons for commands you define, and a terminal-style card you can allow for a device.
- **Files**: in both directions, with progress and checksum.
- **Power**: shut down, restart, sleep and hibernate, now or later. Wake-on-LAN from the app.
- **Links**: share a link from the phone to open it on the PC.

## Install on Linux

Download `Wiremote-linux-x64`, `install.sh` and `SHA256SUMS` from the
[releases](https://github.com/wirekurosastak/Wiremote/releases) into one folder. Then run:

```sh
bash install.sh install
```

This needs no root and no .NET. It installs a systemd user service that starts at boot. Later, use `install.sh update`
or `install.sh uninstall`.

You also need `pactl` for volume (package `pulseaudio-utils`) and, on Wayland, `wl-clipboard` for the clipboard. Fedora
KDE has both. Fedora Workstation's firewall already lets the app in. The script tells you if yours may not.

## Install on Windows

Download `Wiremote-windows-x64.exe`, `install.ps1` and `SHA256SUMS` into one folder. Open PowerShell there and run:

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1 install
```

Wiremote then starts when you log in, as your normal user. Windows asks for an administrator once, for the firewall
rule. The rule covers only networks marked as **private**, so check that yours is.

The program is not signed, so SmartScreen may warn about it.

## Pair a device

Run this on the PC:

```sh
wiremote pair
```

It shows a QR code and a link, valid for two minutes and for one device.

- **Android app**: install the APK for your phone (`arm64-v8a` for almost every phone), then tap **Scan QR code**. You
  can also paste the link.
- **Browser**: open the link. The browser warns about the certificate, because your PC made it itself. This happens once.
  To be sure that you reached your PC, compare the certificate's SHA-256 fingerprint with the one `wiremote pair` shows.
  Then accept it.

Manage devices with `wiremote devices` and `wiremote devices revoke <device>`.

## Commands

| | |
|---|---|
| `wiremote pair` | Pair a phone or browser |
| `wiremote devices` | List devices |
| `wiremote devices revoke <device>` | Remove a device at once |
| `wiremote devices allow-shell <device>` | Let a device run any command it types |
| `wiremote devices deny-shell <device>` | Take that away again |
| `wiremote send [--to <device>] <file>...` | Offer files to a phone; kept for 24 hours, or until the server restarts |
| `wiremote status` | Address, fingerprint, who is connected |

### Saved commands

Put them in `commands.json` in the settings folder. That is `~/.config/wiremote/` on Linux and `%APPDATA%\Wiremote\` on
Windows. The phone sees only the names.

```json
[
  { "id": "update", "name": "Check for updates", "program": "dnf", "args": ["check-update"] },
  { "id": "backup", "name": "Back up", "program": "~/bin/backup.sh", "cwd": "~", "confirm": true, "timeoutSeconds": 3600 },
  { "id": "steam", "name": "Start Steam", "program": "steam", "detached": true }
]
```

- `confirm` asks on the phone before running.
- `detached` starts a program and leaves it alone: no output, no time limit, no cancel.
- Arguments are passed as they are, without a shell. Programs that ask questions do not work.

### Settings

`config.json` in the same folder. Every entry is optional; these are the defaults:

```json
{
  "port": 8765,
  "name": "computer name",
  "discovery": true,
  "filesDir": "Downloads/Wiremote",
  "maxFileBytes": 10737418240,
  "clipboardMaxBytes": 1048576,
  "clipboardImageMaxBytes": 33554432,
  "commandTimeoutSeconds": 600,
  "commandMaxOutputBytes": 1048576,
  "commandMaxConcurrent": 4,
  "allowedHosts": []
}
```

`filesDir` must be a full path or start with `~/`. `allowedHosts` is for opening the web UI under a name from your own
DNS server. Restart Wiremote after a change.

## Good to know

- **Clipboard**: Android lets an app read the clipboard only while it is open. So sending happens when you open the app,
  share or select text, or tap the Quick Settings tile "Clipboard to PC". Receiving in the background is possible with
  "Stay connected in the background". Passwords marked by a password manager are never sent.
- **Pictures** on the clipboard are sent only when you tap a button, so a screenshot never leaves by itself. For very
  large photos, use Files.
- **Typing**: the PC types with its own keyboard layout. Characters that are not on it, such as emoji, are skipped and
  the app says so. Send them through the clipboard instead.
- **GNOME** and some other Wayland desktops limit input and clipboard access. The app says what does not work.
- **Wake-on-LAN** must be turned on in the BIOS and for the network card. On Linux:
  `nmcli connection modify <name> 802-3-ethernet.wake-on-lan magic`.
- **iOS**: the project is kept building in principle, but nobody has tested it. There is no file transfer there.

## Build it yourself

You need the .NET SDK 10, Flutter 3.47, JDK 17 or newer, and the Android SDK. On Linux:

```sh
./build.sh                # everything, into dist/
./build.sh web linux      # only the Linux server, with the web UI
./install.sh install      # installs what is in dist/
```

Without `app/android/key.properties`, the APK is signed with the debug key.

### Tests

```sh
tools/test-server.sh                                          # server, in parallel
dotnet build server.testhost && (cd app && flutter test)      # app, also against the real server
tools/test-desktop.sh                                         # real input and clipboard, in a hidden KDE session
tools/test-web.py server.testhost/bin/Debug/net10.0/Wiremote.TestHost   # web UI in Firefox, without network
tools/test-android.py emulator-5554 dist/Wiremote-android.apk # app on an emulator
tools/test-install.sh                                         # installer, in a temporary home folder
```

None of them touches your desktop, your clipboard or an installed Wiremote. Power and display actions are always fake.

How it works inside is described in [docs/PLAN.md](docs/PLAN.md), and the security model in [SECURITY.md](SECURITY.md).

## License

MIT. See [LICENSE](LICENSE). The bundled Roboto font is under the Apache License 2.0 and Liberation Mono under the SIL
Open Font License.
