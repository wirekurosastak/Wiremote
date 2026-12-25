"""Test window: prints the input it receives. Used by DesktopInputTests."""
import gi
gi.require_version("Gtk", "4.0")
from gi.repository import Gdk, GLib, Gtk


def say(*words):
    print(*words, flush=True)


def activate(app):
    window = Gtk.ApplicationWindow(application=app, title="wiremote input test")
    entry = Gtk.Entry()
    window.set_child(entry)
    window.fullscreen()

    keys = Gtk.EventControllerKey(propagation_phase=Gtk.PropagationPhase.CAPTURE)
    keys.connect("key-pressed", lambda _, key, code, state: say(
        "key", Gdk.keyval_name(key), "ctrl" if state & Gdk.ModifierType.CONTROL_MASK else ""))
    window.add_controller(keys)

    motion = Gtk.EventControllerMotion()
    motion.connect("motion", lambda *_: say("motion"))
    window.add_controller(motion)

    # Claim the click, or the text field opens its context menu, which swallows everything after it.
    click = Gtk.GestureClick(button=0, propagation_phase=Gtk.PropagationPhase.CAPTURE)
    click.connect("pressed", lambda g, *_: (say("button", g.get_current_button()), g.set_state(Gtk.EventSequenceState.CLAIMED)))
    window.add_controller(click)

    scroll = Gtk.EventControllerScroll(flags=Gtk.EventControllerScrollFlags.VERTICAL, propagation_phase=Gtk.PropagationPhase.CAPTURE)
    scroll.connect("scroll", lambda _, dx, dy: say("scroll", "down" if dy > 0 else "up"))
    window.add_controller(scroll)

    entry.connect("changed", lambda e: say("text", e.get_text()))
    window.connect("notify::is-active", lambda w, _: w.is_active() and GLib.timeout_add(300, lambda: say("focus")))
    window.present()
    entry.grab_focus()


app = Gtk.Application()
app.connect("activate", activate)
app.run()
