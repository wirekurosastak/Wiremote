# Web UI parity checklist

The hand-written UI in `wwwroot/` was compared with the Flutter app, function by function, before it was deleted. The
old files are in the git history: `git show flutter:wwwroot/app.js`.

"Tested" names what proves it: **W** widget test, **C** client test against the real server, **U** unit test,
**B** `tools/test-web.py` in a real browser, **L** looked at in a screenshot.

| Old web UI | Flutter app | Tested |
|---|---|---|
| Token from the link, then removed from the address bar | Pairing code from the link, removed the same way | B |
| Token prompt when rejected | "Not paired" overlay with the pairing form | W, C |
| Online/offline badge | Same; also opens the PC list | W, B |
| Now playing: title, artist, status, cover, empty state | Same; the cover needs a token now | W, C, L |
| Scrolling text for long names | `Marquee` | W |
| Previous, play/pause, next | Same | W |
| Seek 15 s, repeating while held | Same | B |
| Master volume, throttled; mute on the number | Same | W |
| No jumping while a slider is dragged | Same | W |
| Output device list | Same | W |
| Mixer with volume and mute per app | Same | C |
| Brightness, greyed out when unsupported | Same | U |
| Monitors on/off, primary, mode | Same; the last active monitor stays on | U, C |
| Touchpad: move, tap, two-finger scroll and right click, three-finger middle click | Same, plus a real mouse wheel | U, W |
| L held for dragging, M as click or scroll, R | Same | U, W |
| Sensitivity slider | Same; now remembered | W |
| Phone keyboard, Enter, Backspace | Same, plus special keys, shortcuts and real keyboards | W, B |
| Power buttons with delay, countdown, cancel, locked while running | Same | W |
| Dark and light theme | Same | W |
| Keep screen awake | Same; browsers allow it only over HTTPS, so it now works there | |
| Border: off, animated, full; speed | Same | L |
| Accent color, rainbow, default | Same | L |
| Reconnect on wake-up, ping, offline button buffer | Same; the buffer now holds only mute and media buttons | C |

**Differences on purpose**
- Settings saved by the old page are not carried over, because the address changed from `http` to `https`.
- Characters outside Latin, Greek and Cyrillic show as boxes in the browser, because no font is downloaded.
- "Keep screen awake" was not tested automatically. It is on the hand-test list.
