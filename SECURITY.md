# Security

## Reporting a problem

Please use "Report a vulnerability" on the repository's Security tab, not a public issue.

## What Wiremote protects against

Someone on the same network, for example on your Wi-Fi, who

- **listens**: all traffic uses TLS 1.2 or newer. There is no unencrypted port.
- **sits in between**: the app accepts only the certificate it saw while pairing. The pairing link carries the first
  100 bits of its fingerprint, so a false PC is noticed before anything is sent to it.
- **connects**: nothing works without pairing. A pairing code works once, for two minutes, and the window closes after
  ten wrong tries. Each device has its own random 256-bit token. The PC stores only its hash.
- **waits**: a connection that has not logged in receives nothing and is closed after ten seconds.
- **floods**: connections, message sizes, queues and failed logins are limited. A paired device cannot be locked out.
  Wiremote does not try to withstand a real denial-of-service attack.

A **hostile web page** in your browser: requests from other origins are refused, and so are requests under a foreign
host name (DNS rebinding).

A **malicious app** on the phone: what other apps hand to Wiremote is shown first and sent only after you confirm.

A **hostile file name or message** from a paired device: names are cleaned, existing files are never replaced, every
message is checked, and ids are compared with what the PC itself reported before they reach a system tool.

## What it does not protect against

- **A paired device in the wrong hands.** It controls the mouse and keyboard, so it can open a terminal and do whatever
  you can. "Free-form commands" being off is a convenience, not a barrier. If you lose a phone, run
  `wiremote devices revoke <device>`; it is disconnected at once.
- **Programs running as you on the PC.** They can read Wiremote's files and use its command line, as they can with
  everything else of yours.
- **A browser that ignores the certificate warning.** A browser cannot check the fingerprint by itself. Compare it when
  you accept the certificate, or use the app.
- **A rooted phone.** The tokens are in the app's private storage, unencrypted. They are left out of backups.
- **Clipboard content that nobody marked.** Passwords are recognised only if the password manager marks them.

## Details

- Files of the server are readable only by you: 0600 in 0700 folders on Linux, your profile's permissions on Windows.
- The command line talks to the server through a Unix socket or named pipe that only your user can open.
- Free-form commands can be allowed only there, never from a device. Commands never run when the server runs as root or
  Administrator, are never repeated after a lost connection, and are stopped with all their children.
- `commands.log` records time, device, command id and result. It never contains output or the text of free-form
  commands. The server log never contains tokens, codes, clipboard content, typed text or output.
- The systemd service is only lightly sandboxed. Commands inherit its limits, so stronger ones would break `sudo`,
  graphical programs, or access to your files.
- mDNS announces the PC's name, address and the start of its public fingerprint. Turn it off with
  `"discovery": false`.
- Release programs are not signed with a Windows certificate. Check them with `SHA256SUMS`.
