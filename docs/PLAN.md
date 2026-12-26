# Wiremote: plan to production

Status: **approved on 2026-12-25**. All phases are built in one go on the branch `production`, off `flutter`.
See section 10 for progress and section 11 for decisions made along the way. Things that need the owner are in
`docs/NEEDS_ME.md`.

This file is the source of truth for the work. It is updated at the end of every phase, so a new session can
continue from it.

## 1. Questions for you

The owner accepted every recommended answer except Q1: there is a **single branch, `production`**. Only that branch may
be pushed, for CI. No force-push, merge, tag, or release.

**Q1. Can I stack the phase branches?**
You asked for each phase on its own branch off `flutter`, with no merging. But Phase 2 needs the code from Phase 1.
Recommended: branch Phase 1 off `flutter`, Phase 2 off Phase 1, and so on. You merge them in order when you want.

**Q2. Can I add a small CI file in Phase 1 instead of Phase 7, and will you push the branch?**
The Windows server does not compile today (see section 2). I can compile Windows code on this PC, but I cannot run it.
Recommended: yes. Add build and test jobs for Linux and Windows now, and you push at the end of each phase. Without a
push, nothing I write for Windows gets run until Phase 7. The release workflow stays in Phase 7.

**Q3. Is it OK that a paired phone can always run commands in practice?**
The free-form switch stops the phone from using the command card. It does not stop someone holding a paired phone:
they can open a terminal with the touchpad and type into it.
Recommended: accept this and say it clearly in `SECURITY.md`. The real protection is pairing and revoking devices.

**Q4. Should a running command survive when the phone disconnects?**
The app disconnects every time it goes to the background.
Recommended: yes. The command keeps running until it ends, times out, or is cancelled. After reconnecting, the phone
shows its status and the last part of its output. It is never started again.

**Q5. Can saved commands have a "start and forget" option?**
The run-time limit would otherwise kill something like "Start Steam" after a few minutes.
Recommended: yes, `"detached": true` in the config file. Such a command has no output, time limit, or cancel. Saved
commands only, never free-form.

**Q6. What should `wiremote send` do when the phone is not connected?**
Recommended: keep the offer for 24 hours and show it when the phone connects. If the original file is changed or
deleted before that, the offer is dropped.

**Q7. Which characters must the browser UI show without internet?**
Flutter web downloads fonts from Google for characters it does not have. That is not allowed here.
Recommended: bundle Roboto, which covers Hungarian and other Latin, Greek, and Cyrillic text. A Japanese song title or
an emoji would then show as boxes in the browser. The phone app is not affected. Covering everything would add tens of
megabytes.

## 2. What I found

I read every server file, the app, its tests, `setup.sh`, the web UI, and the READMEs. Your list of problems is
right, with one correction and some additions.

**Correction**
- The app does compile for web. I built a scratch copy with `flutter build web`. `dart:io` fails when the page runs,
  not when it builds. The fix is the same: conditional imports.

**New problems**
- **The Windows server does not compile**, on `flutter` and on `main`. `Program.cs` calls `Interop.geteuid` and
  `Interop.setenv`, which exist only in `Interop.Linux.cs`. I confirmed it with a cross-compile. Those are the only
  three errors reported.
- **The installed service runs from this repo**: `bin/Release/net10.0/linux-x64/publish/Wiremote`. A normal
  `dotnet publish -c Release` in the repo root would overwrite the program you use every day.
- **Offline replay is dangerous.** The app blocks a few commands from replay and allows the rest. So `power`,
  `type_text`, and mouse clicks are resent after a reconnect.
- **A mouse button can stay pressed.** If the connection drops between `mouse_down` and `mouse_up`, nobody releases it.
- **Extra arguments can be injected.** `set_device`, `set_display`, and `set_primary_display` put text from the phone
  straight into command lines for `pactl`, `kscreen-doctor`, and `xrandr`.
- **Typing breaks on layouts with AltGr.** `TypeText` checks only the plain and Shift levels. On a Hungarian layout,
  `@` would type `v`. It also treats `ő` and `ű` as unknown keys, even when the layout has them.
- **The token goes into Google backups.** The Android manifest does not turn off app backup.
- **Brightness is read wrong** in the `kscreen-doctor` fallback. It reports 0 to 1, and the code expects 0 to 100.
  Your PC uses the KDE power service instead, so you don't see it.
- **"Extend" assumes every monitor is 1920 wide.**
- **The last active monitor can be turned off**, which leaves you with no picture.
- **Media polling never stops.** On Linux the server starts several `busctl` processes every two seconds, even with no
  phone connected.

**Facts about this PC that shape the plan**
- KDE Plasma 6.8 on Wayland. It supports `ext_data_control`, so clipboard watching without polling is possible.
- `kwinrc` has `XwaylandEisNoPromptApps=Wiremote`. KDE lets the server send input because of its name, so the program
  must keep the name `Wiremote`.
- Fedora Workstation's default firewall zone already allows ports 1025 to 65535. No firewall change is needed here.
- The 40 app tests pass, and `flutter analyze` is clean.

## 3. Architecture

### Repository layout

```
server/                 the C# server, still built as "Wiremote"
  Cli/                  serve, pair, devices, send, and other subcommands
  Net/                  Kestrel setup, IClientSocket, connections, static files, Origin and Host checks
  Security/             certificate, pairing, device store, rate limits, tickets
  Protocol/             message types and validation
  Features/             one handler per feature, shared by Linux and Windows
  Platform/             interfaces, plus Linux/ and Windows/ implementations
server.tests/           xUnit tests that start the real server with fake OS parts
server.testhost/        the real server with fake power and displays, used by the Dart tests
app/                    the Flutter app for Android, iOS, and web
docs/
```

- Moving the server to `server/` also changes its build folder. The old `bin/Release` is left alone, so your running
  service is safe. I never build in the repo root.
- Today each command is written twice, once per OS. After the split, a handler exists once and calls an interface such
  as `IAudio`, `IPower`, `IDisplays`, `IInput`, `IMedia`, `IBrightness`, `IClipboard`, or `IProcessRunner`.
- The project file picks OS files by target framework, not by the build machine. That lets me compile the Windows
  version on Fedora.
- Commands from the phone are handled in two lanes: input, and everything else. A slow `pactl` call can then no longer
  delay the touchpad.
- Each connection has a limited send queue. A phone that stops reading is disconnected and cannot fill up memory.

### Files on disk

| | Linux | Windows |
|---|---|---|
| Settings, saved commands | `~/.config/wiremote/` | `%APPDATA%\Wiremote\` |
| Certificate, devices | `~/.local/share/wiremote/` | `%LOCALAPPDATA%\Wiremote\` |
| Audit log | `~/.local/state/wiremote/` | `%LOCALAPPDATA%\Wiremote\` |

- On Linux, folders are 0700 and files 0600. On Windows, the user profile's own permissions apply.
- Settings are JSON with comments allowed, so no extra package is needed.
- `--config-dir`, `--data-dir`, and `--port` let tests run beside your installed copy.

### Local control channel

A .NET named pipe limited to the current user. It is a Unix socket on Linux, so one piece of code covers both systems.
The CLI uses it to talk to the running server.

## 4. Security design

**Transport.** Kestrel listens on one TLS port, 8765 by default, with TLS 1.2 or newer. The certificate is self-signed,
uses an ECDSA P-256 key, and is valid for 10 years. It is never replaced silently, because that would break pinning.

**Pinning in the app.** All app traffic goes through one HTTP client that trusts no public authority and accepts only
the saved fingerprint. Album art is loaded through it too. I tested this in Dart with a forged certificate chain that
included our real certificate, and it was rejected. That case becomes a permanent test.

**Pairing**
1. `wiremote pair` opens a two-minute window and shows a QR code and a link:
   `https://192.168.1.50:8765/#<code><fingerprint>`.
2. The code has 8 characters and works once. The fingerprint part has 20 characters, which is 100 bits. That is short
   enough to type and far too long to forge. The app checks it, then saves the full SHA-256 fingerprint.
3. The part after `#` is never sent in a request, so it cannot end up in a log.
4. The device sends the code and its name, and gets its own random 256-bit token. The server stores only the hash.
5. The window closes after one success, ten wrong codes, or two minutes.

The same link works in the browser. There the user accepts the certificate warning once. The browser cannot check the
fingerprint itself, so the docs explain how to compare it.

**Connecting**
- A socket must log in within 10 seconds. Until then it can send only 4 KB and receives nothing but login replies.
- Broadcasts go only to a list of logged-in connections. Other sockets are never on that list.
- Browsers must send an `Origin` that matches the address they opened. The `Host` must be an IP address or this PC's
  own name, which blocks DNS rebinding.
- Failed logins are slowed down per address. A phone with a valid token is never locked out.
- Revoking a device closes its connection and its transfers immediately.

**HTTP requests** carry the token in a header. Browser downloads cannot do that, so they use a ticket that works once
and expires after 60 seconds.

**On the phone**, the token stays in the app's private storage, and app backup is turned off.

**Logs** never contain tokens, codes, clipboard content, typed text, file contents, or command output.

## 5. Wire protocol, version 2

JSON text messages over `wss://<pc>:8765/ws`. File contents and images go over HTTPS on the same port.

**Login**

```
app -> {"type":"hello","protocol":2,"app":"1.1.0","token":"..."}
pc  -> {"type":"welcome","protocol":2,"server":"1.1.0","deviceId":"...","features":{...}}
pc  -> {"type":"denied","reason":"unauthorized"}
pc  -> {"type":"denied","reason":"update_needed","update":"app"}
```

`features` tells the app what this PC can do, for example whether clipboard watching works, and if not, why. A new
connection from the same device closes the old one.

**Requests and errors**

```
app -> {"type":"set_volume","id":17,"value":40}
pc  -> {"type":"error","id":17,"code":"bad_request","message":"value must be 0 to 100"}
```

- `id` is optional. Error codes are `bad_request`, `too_large`, `not_allowed`, `not_found`, `busy`, `unsupported`, and
  `failed`.
- Current command names and state messages stay the same where possible. Only `command` becomes `type`.
- Every field is checked for type and range. IDs for monitors and audio devices must match the current list.
- The largest message after login is 4 MB.

**Replay after reconnect** changes from a block list to an allow list: only `mute`, `media_play_pause`,
`media_previous`, and `media_next`, and only if pressed in the last two seconds.

**New messages**

| Feature | App to PC | PC to app |
|---|---|---|
| Clipboard | `clipboard_set`, `clipboard_get`, `clipboard_watch` | `clipboard` |
| Commands | `run_saved`, `run_shell`, `run_cancel`, `run_list` | `commands`, `run_started`, `run_output`, `run_ended` |
| Files | `file_offer`, `file_accept`, `file_decline`, `file_cancel` | `file_offer`, `file_ready`, `file_done`, `file_failed` |
| Extras | `key_combo`, `open_url` | |

**HTTPS paths**

| Path | Use |
|---|---|
| `GET /` | the web UI |
| `POST /api/pair` | pairing, only while the window is open |
| `GET /api/thumbnail` | album art |
| `PUT /api/files/{id}` | upload |
| `POST /api/files/{id}/finish` | SHA-256 check, then rename |
| `GET /api/files/{id}` | download |

## 6. Dependencies

**Server**

| Package | Why |
|---|---|
| ASP.NET Core (part of .NET) | Kestrel. Replaces Fleck and `HttpListener`. |
| QRCoder | Draws the QR code in the terminal. |
| xunit.v3 and the .NET test SDK | Tests only. |
| Makaretu.Dns.Multicast.New, Phase 6 | mDNS on both systems. I will check its quality before adding it. |

In a scratch test, a bare Kestrel program was 101 MB as a single file, or 52 MB compressed. The installed server is
74 MB. I plan to use compression, if startup time stays fine.

**App**

| Package | Why |
|---|---|
| crypto | SHA-256 for the fingerprint and file checks. From the Dart team. |
| web | Browser WebSocket, upload, and download. From the Dart team. |
| mobile_scanner | Reads the QR code. Its web version loads a script from a CDN, so the browser build never uses it. |
| file_selector, Phase 5 | File picker on iOS only. |

**Written by us in Kotlin**, because it is small and avoids several plugins: share target, text-selection action, Quick
Settings tile, foreground service, sensitive-clipboard check, file picker, saving to Downloads, and finding PCs with
Android's own mDNS. A native file picker also avoids copying a large file into the app's cache first.

**System tools on Linux**: `wl-clipboard` for the Wayland clipboard. If it is missing, the UI says so.

## 7. Phases

Rules for every phase: small commits, tests first where practical, warnings treated as errors, and a short report at
the end.

### Phase 1: secure foundation

1. Move the server to `server/` and fix the Windows build. Add the test project and CI (Q2).
2. Put the OS parts behind interfaces and merge the duplicated handlers.
3. Add state files, certificate, device store, and pairing.
4. Switch to Kestrel and protocol version 2. Remove Fleck and `HttpListener`.
5. Add the control channel and `wiremote serve`, `pair`, `devices`, and `devices revoke`.
6. Update the app: pinning, QR scanning, pairing screen, "update needed" message, and allow-list replay. Store PCs as
   a list from the start, so Phase 6 needs no data change.
7. Fix the problems from section 2 that belong here: argument injection, stuck mouse button, last monitor, extend
   width, brightness scale, endless media polling, and Android backup.

The old web UI does not speak the new protocol, so this branch has no web UI until Phase 2. Your installed copy keeps
its own. The old files stay in the repo until the parity check.

**Done when** the seven rejection cases pass, each with and without another device connected: no token, wrong token,
revoked token, expired code, reused code, foreign `Origin`, and a silent socket waiting for broadcasts. The Dart client
also passes its tests against the real server.

### Phase 2: one Flutter UI

1. Split the platform code: connection, images, and storage.
2. Build with `--no-web-resources-cdn` and bundled fonts. Add a strict content policy, so an outside request fails.
3. Embed only the files the UI needs, already compressed. The raw web build is 41 MB, mostly debug symbols and
   renderers we don't use.
4. Serve nested paths with correct types. `index.html` is always checked for updates, and other files use an ETag.
5. Add the wide layout: one column on phones, two or three on larger screens. Add mouse and physical keyboard support.
6. Write the parity checklist in `docs/`, then delete `wwwroot/`.

**Done when** the checklist is complete, and Firefox loads the UI from the published program inside a network
namespace with no outside access. I check screenshots at phone and desktop widths.

### Phase 3: clipboard

1. **Wayland**: watch and read with `wl-paste --watch`. This works on KDE and wlroots desktops. On GNOME I detect
   support when the server runs.
2. **X11**: use XFixes events through the X11 library the server already loads.
3. **Windows**: use `AddClipboardFormatListener` with a hidden window.
4. **Echo prevention**: remember a hash of what came from the other side and never send it back. Fast changes are
   grouped, and the last one wins.
5. **Sensitive content**: respect the KDE password hint, the Windows exclusion formats, and Android's sensitive flag.
   Such content is never sent, not even manually, and the UI says why.
6. **Limit**: 1 MB of text by default. Images were added later, see section 11.
7. **Typing**: look up every level of the layout, including AltGr. For characters with no key, use KDE's own input
   protocol, which accepts any character from version 6. This PC has version 6. On X11, borrow an unused key for a
   moment. If neither works, skip the character and tell the app. The clipboard is never touched.
8. **Android**: sync when the app opens, plus share target, selection action, tile, and the opt-in background service.

Most tests run in a separate, hidden KDE session with its own clipboard. The final round trip uses your real session,
and I save and restore your clipboard around it.

### Phase 4: commands

1. Saved commands live in `commands.json`. The phone sees the ID and name, never the command line.
2. `wiremote devices allow-shell <device>` turns on free-form commands. There is no message that can do this.
3. On Linux, each command runs in its own systemd scope, so cancel also kills children that moved to the background.
   Without systemd, I use a process group. On Windows, I use a job object.
4. Default limits: 10 minutes, 1 MB of output, and 4 commands at once. All can be changed in the settings. After the
   output limit, the command keeps running and the rest of its output is dropped with a notice.
5. "Ask before running" is checked by the server too, not only by the app.
6. The audit log has time, device, command ID or "free-form", exit code, and duration. It is rotated at 1 MB.

### Phase 5: files

1. Uploads go to a temporary file in the target folder. After the size and SHA-256 checks, the file is renamed without
   ever replacing another one: `photo.jpg`, then `photo (1).jpg`.
2. Leftover temporary files are removed on cancel, on a dropped connection, and at startup.
3. The upload button in the web UI asks where to send the file: this PC, or one of the paired devices.
4. Default size limit: 10 GB. The server checks free space before and during the transfer.
5. Browsers cannot check a SHA-256 on large files without loading them. There I check the size and rely on TLS.

The test for large files sends more than 2 GB of generated data and watches memory use. A second test measures touchpad
delay during a transfer.

### Phase 6: everyday polish

1. Full keyboard with modifiers. All held keys are released if the connection drops.
2. mDNS search and a PC switcher. mDNS only finds the address. Trust still comes from the saved fingerprint.
3. Wake-on-LAN, using the network addresses saved while pairing. The docs explain the BIOS and network card settings.
4. "Open link on PC", for `http` and `https` only.
5. Test input in native Wayland windows, first in a separate KDE session. KDE passes XTest on through its own input
   system, so it may already work. If not, I bring you the options: KDE's input protocol, the desktop portal, or
   `/dev/uinput`, which your user can already write to.

### Phase 7: release

1. Release workflow on version tags: Linux and Windows programs, signed APKs, and checksums.
2. Linux script with install, update, and uninstall, without the .NET SDK. It replaces `setup.sh` and handles the old
   service, but only when you run it.
3. Hardening for the systemd service. Commands you start inherit these limits, so I use only ones that don't break
   normal programs. For example, blocking new privileges would break `sudo`.
4. Windows install that starts at login without a console window. Only the firewall rule asks for administrator rights.
5. README, `SECURITY.md`, changelog, and the list of GitHub secrets you need to create.

The first release APK has a new signing key. Android will ask you to uninstall the current app once.

### Final review

A subagent with no earlier context reviews the full diff, first as an attacker on the same Wi-Fi and then as a user
with a flaky connection. I fix what it finds and give you the hand-test list.

## 8. How testing stays safe on this PC

- Tests use random ports and a temporary folder. Ports 8765 and 8766 and the `wiremote` service are never touched.
- Tests never load the real power and display code. The fakes only record what was asked.
- When I run the server with real audio or input, power and displays are still fake.
- I ask before anything that needs `sudo`, the firewall, system packages, or `setup.sh`.

## 9. What I cannot verify

- Anything on a real phone: camera, tile, share sheet, background service, and wake-up.
- Windows at run time, except through CI after you push.
- iOS. It is not built or tested.
- GNOME and other desktops, beyond the separate KDE and X11 sessions I can start here.

## 10. Progress

- [x] Plan approved
- [x] Phase 1: secure foundation
- [x] Phase 2: one Flutter UI
- [x] Phase 3: clipboard
- [x] Phase 4: commands
- [x] Phase 5: files
- [x] Phase 6: everyday polish
- [x] Phase 7: release
- [x] Final review: 7 findings as an attacker, 17 as a user with a flaky connection; all fixed, see section 12

## 11. Decisions made while building

The simplest secure option was chosen each time. Where this section differs from the plan above, this section counts.

**Server**
- Both frameworks (`net10.0` and the Windows one) are built on every machine, so Linux work cannot break Windows
  unnoticed again.
- HTTP/1.1 only. WebSockets, uploads and downloads need nothing newer.
- Delayed power actions use one timer in the server on both systems. Windows' own shutdown timer is no longer used, so
  a restart of the server forgets a pending timer.
- `key_press` got an optional `mods` list; there is no separate `key_combo` message. Declining an offer is
  `file_cancel`. `GET /api/files/{id}/hash` was added for the checksum of a download.
- The mDNS responder is about 200 lines of our own instead of a package. It works next to Avahi.
- systemd replaces `$NAME` in arguments of `systemd-run`; it is told not to. A test found this.
- .NET's "do not overwrite" move is not atomic on Linux. The name is reserved first. A test found this too.
- The executables are not compressed: 115 MB instead of 56 MB on disk, but 9 MB instead of 41 MB of private memory.
- With nobody connected, nothing is polled. Idle CPU use was measured as zero.
- Commands that leave children behind when they end have those children stopped as well. Use `detached` to keep them.

**Input on KDE**
- KDE's own input protocol is tried first, then XTest. Both reached native Wayland and X11 windows in KDE 6.8.
- KDE 6.8 applies modifiers one key late, and loses characters that are not on the layout, when asked for a character
  directly. So the layout is read from the compositor and real keys are pressed, with a 20 ms pause around modifiers.
- Characters that no key can type are skipped and reported. On a plain X11 session a spare key stands in for them.
- `/dev/uinput` and the desktop portal are not used.

**App**
- Android 10 is the oldest supported version. Saving to Downloads would otherwise need a storage permission.
- Kotlin code replaces plugins for files, sharing, the tile, the service and discovery. `mobile_scanner` is the only
  new plugin.
- Text, links and files from other apps are sent only after a confirmation, because apps can start the share target by
  themselves.
- iOS has no file transfer and no background connection.
- A browser with two tabs: the newer tab wins, and the older one says so instead of fighting back.
- Automatic clipboard sync does not exist in browsers; the buttons do.
- Pictures (added on 2026-12-26) are always PNG and go through `GET` and `PUT /api/clipboard/image`, up to 32 MB. The
  device adds `"images": true` to `clipboard_get`, and the answer says `"image": true` instead of carrying text. They are
  never sent automatically, so a screenshot cannot leave a device unnoticed. Text wins when there is both.

**Tests**
- `tools/test-session.sh` starts a hidden KDE session in a sandbox with its own `/tmp`, runtime folder, D-Bus and no
  network. All input and clipboard tests run there. One clipboard round trip also ran in the real session, with the
  clipboard saved and restored.
- `tools/test-web.py` uses Firefox in a sandbox without network. `tools/test-android.py` uses an emulator.
- CI runs the server tests on Linux and Windows, the app tests, all builds, and both installers.

## 12. Final review

Two reviewers without earlier context read the full diff. What changed because of them:

**As an attacker on the same Wi-Fi.** No way past pairing or tokens was found.
- A revoked device that stopped reading its connection could keep controlling the PC. It is now cut off after two
  seconds at the latest, and nothing it sends is carried out from the moment it is revoked.
- One machine could occupy all pending logins, and one paired device could bury another in file offers. Both are
  limited per machine or device.
- Other apps on the phone could send text and files to the PC without a tap. The app now asks.
- A false mDNS answer could replace the saved address. A new address is saved only after the PC proved itself there.
- systemd wrote the text of commands into the journal, and the log file on Windows had no upper limit.

**As a user with a flaky connection**
- What was pressed during a Wi-Fi gap happened when the network came back. Messages now carry their age, and the PC
  refuses what is more than five seconds late, except what only stops something.
- What was still waiting in the PC's queue was carried out after a disconnect. It is dropped now.
- Some delayed power actions never fired, and one that was due during a suspend would have fired after waking up. The
  first cannot happen any more; the second is dropped after one minute.
- A connection cut during the handshake looked like a wrong certificate and stopped the app from reconnecting.
- Picking files failed because the file picker interrupts the connection. The app now waits for it.
- Stalled logins and transfers had no time limit, one gap failed a whole batch of files, and the app could show an old
  volume after a reconnect.
- Not changed: file offers live in memory only, so a restart of the server loses them. The README says so.
