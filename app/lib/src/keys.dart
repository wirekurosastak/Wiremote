import 'package:flutter/services.dart';

/// A key as the PC knows it, with the modifiers held down.
class KeyPress {
  const KeyPress(this.key, this.mods);
  final String key;
  final Set<String> mods;
}

final Map<LogicalKeyboardKey, String> _special = {
  LogicalKeyboardKey.enter: 'enter',
  LogicalKeyboardKey.numpadEnter: 'enter',
  LogicalKeyboardKey.backspace: 'backspace',
  LogicalKeyboardKey.escape: 'escape',
  LogicalKeyboardKey.tab: 'tab',
  LogicalKeyboardKey.delete: 'delete',
  LogicalKeyboardKey.insert: 'insert',
  LogicalKeyboardKey.home: 'home',
  LogicalKeyboardKey.end: 'end',
  LogicalKeyboardKey.pageUp: 'page_up',
  LogicalKeyboardKey.pageDown: 'page_down',
  LogicalKeyboardKey.arrowLeft: 'left',
  LogicalKeyboardKey.arrowRight: 'right',
  LogicalKeyboardKey.arrowUp: 'up',
  LogicalKeyboardKey.arrowDown: 'down',
  LogicalKeyboardKey.contextMenu: 'menu',
  LogicalKeyboardKey.f1: 'f1',
  LogicalKeyboardKey.f2: 'f2',
  LogicalKeyboardKey.f3: 'f3',
  LogicalKeyboardKey.f4: 'f4',
  LogicalKeyboardKey.f5: 'f5',
  LogicalKeyboardKey.f6: 'f6',
  LogicalKeyboardKey.f7: 'f7',
  LogicalKeyboardKey.f8: 'f8',
  LogicalKeyboardKey.f9: 'f9',
  LogicalKeyboardKey.f10: 'f10',
  LogicalKeyboardKey.f11: 'f11',
  LogicalKeyboardKey.f12: 'f12',
};

bool isShortcutKey(String text) => RegExp(r'^[a-zA-Z0-9]$').hasMatch(text);

/// What to send for a key on a real keyboard, or null when it types text.
KeyPress? hardwareKey(LogicalKeyboardKey key, HardwareKeyboard keyboard) {
  // AltGr types characters. Some systems report it as Ctrl+Alt.
  final altGr = keyboard.logicalKeysPressed.contains(
    LogicalKeyboardKey.altGraph,
  );
  final mods = {
    if (keyboard.isControlPressed && !altGr) 'ctrl',
    if (keyboard.isAltPressed && !altGr) 'alt',
    if (keyboard.isShiftPressed) 'shift',
    if (keyboard.isMetaPressed) 'super',
  };
  final special = _special[key];
  if (special != null) return KeyPress(special, mods);
  final shortcut = mods.any((m) => m != 'shift');
  final label = key.keyLabel;
  return shortcut && isShortcutKey(label)
      ? KeyPress(label.toLowerCase(), mods)
      : null;
}
