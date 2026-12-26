#!/usr/bin/env python3
"""Uses the installed app on an emulator against the test host: pairing, clipboard, sharing, files, background.

Usage: tools/test-android.py emulator-5580 dist/Wiremote-android.apk [part ...]
Parts: clipboard picture sharing files background, and on images with a system bar and a file picker also: picker tile.
Run background and tile last or alone; they leave "Stay connected" turned on.
Refuses to touch anything but an emulator. Screenshots end up in TestResults/android/.
"""
import base64, hashlib, json, os, re, shlex, shutil, subprocess, sys, tempfile, threading, time
import xml.etree.ElementTree as ET

serial, apk = sys.argv[1:3]
parts = sys.argv[3:]
if not re.fullmatch(r"emulator-\d+", serial): sys.exit("Only an emulator, never a real phone.")
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
HOST = os.path.join(ROOT, "server.testhost/bin/Debug/net10.0/Wiremote.TestHost")
SHOTS = os.path.join(ROOT, "TestResults", "android")
os.makedirs(SHOTS, exist_ok=True)
ADB = [os.environ.get("ADB", os.path.expanduser("~/Android/Sdk/platform-tools/adb")), "-s", serial]
PKG = "io.github.wirekurosastak.wiremote"
PORT = 18766
log = []


def adb(*args, check=True, binary=False):
    r = subprocess.run([*ADB, *args], capture_output=True, timeout=60)
    if check and r.returncode: sys.exit(f"adb {args}: {r.stderr.decode()}{r.stdout.decode()[-800:]}")
    return r.stdout if binary else r.stdout.decode(errors="replace")


def shell(*args, **kw): return adb("shell", shlex.join(args), **kw)


def nodes():
    shell("uiautomator", "dump", "/data/local/tmp/ui.xml", check=False)
    try: root = ET.fromstring(adb("exec-out", "cat", "/data/local/tmp/ui.xml", binary=True))
    except ET.ParseError: return []
    out = []
    for n in root.iter("node"):
        text = n.get("text") or n.get("content-desc") or n.get("hint") or ""
        x1, y1, x2, y2 = map(int, re.findall(r"\d+", n.get("bounds")))
        out.append((text, (x1 + x2) // 2, (y1 + y2) // 2, n.get("class", "")))
    return out


def shot(name):
    with open(os.path.join(SHOTS, name + ".png"), "wb") as f: f.write(adb("exec-out", "screencap", "-p", binary=True))


def fail(message):
    shot("failure")
    sys.exit(f"FAILED: {message}\nOn screen: {[n[0] for n in nodes() if n[0]]}\nServer:\n" + "\n".join(log[-15:]))


def until(what, condition, seconds=20):
    end = time.time() + seconds
    while True:
        value = condition()
        if value: return value
        if time.time() > end: fail(what)
        time.sleep(0.2)


def find(text):
    for n in nodes():
        if text == n[0] or text in n[0].split("\n"): return n
    return None


def tap(text, scroll=True):
    def look():
        n = find(text)
        if n and 150 < n[2] < 2250: return n
        if scroll: shell("input", "swipe", "40", "1700", "40", "1100", "200")
        return None
    n = until(f'"{text}" to tap', look, 40)
    shell("input", "tap", str(n[1]), str(n[2]))
    time.sleep(0.4)


def tell(command):
    server.stdin.write(command + "\n"); server.stdin.flush()


def called(call, since=0):
    until(f"the PC to be asked: {call}", lambda: any(l.startswith("call ") and json.loads(l[5:]) == call for l in log[since:]))


def cli(*args): return subprocess.run([HOST, "cli", *args, "--data-dir", work], capture_output=True, text=True).stdout


def connected(yes=True): until("connected" if yes else "disconnected", lambda: ("nobody" not in cli("status")) == yes)


def intent(*args): shell("am", "start", "-W", *args, "-n", f"{PKG}/.MainActivity")


def top():
    shell("am", "force-stop", PKG); shell("am", "start", "-W", "-n", f"{PKG}/.MainActivity"); connected()


work = tempfile.mkdtemp(prefix="wiremote-android-")
server = subprocess.Popen([HOST, "--data-dir", work, "--port", str(PORT)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
threading.Thread(target=lambda: [log.append(l.rstrip()) for l in server.stdout], daemon=True).start()


def pairing():
    shell("am", "start", "-W", "-n", f"{PKG}/.MainActivity")
    pair = subprocess.Popen([HOST, "cli", "pair", "--data-dir", work], stdout=subprocess.PIPE, text=True)
    link = None
    while not link: link = re.search(r"https://\S+#\S+", pair.stdout.readline())
    field = until("the link field", lambda: next((n for n in nodes() if "EditText" in n[3]), None), 40)
    shot("pairing")
    shell("input", "tap", str(field[1]), str(field[2])); time.sleep(0.8)
    shell("input", "text", link.group(0)); shell("input", "keyevent", "66")
    connected(); pair.wait(10)
    until("the home screen", lambda: find("Online")); time.sleep(1); shot("home")
    print("ok  pairs by link and connects")


def clipboard():
    top(); tap("CLIPBOARD")
    tell('copy "from the PC árvíz"'); tap("Copy from PC"); time.sleep(1)
    tell('copy "something else"'); start = len(log); tap("Send to PC"); called("clipboard from the PC árvíz", start)
    shot("clipboard")
    print("ok  copies in both directions, through Android's clipboard")
    shell("input", "keyevent", "3"); connected(False)
    print("ok  disconnects in the background by default")


def picture():
    png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="
    top(); tap("CLIPBOARD")
    tell("copy_image " + png); tap("Copy from PC"); until("the picture", lambda: any("Picture copied" in n[0] for n in nodes()))
    tell('copy "something else"'); start = len(log); tap("Send to PC")
    called("clipboard image " + hashlib.sha256(base64.b64decode(png)).hexdigest(), start)
    print("ok  copies a picture in both directions, through Android's clipboard")


def tile():
    """Needs an image with a system bar; the slim "atd" images have none."""
    top(); tap("CLIPBOARD")
    tell('copy "tile text"'); tap("Copy from PC"); time.sleep(1); tell('copy "x"'); start = len(log)
    shell("input", "keyevent", "3"); connected(False)
    tile = f"{PKG}/.SendClipboardTile"
    shell("cmd", "statusbar", "add-tile", tile); shell("cmd", "statusbar", "expand-settings"); time.sleep(2)
    shell("cmd", "statusbar", "click-tile", tile); called("clipboard tile text", start)
    print("ok  the Quick Settings tile sends the clipboard")
    shell("cmd", "statusbar", "collapse"); shell("pm", "grant", PKG, "android.permission.POST_NOTIFICATIONS")
    top(); tap("CLIPBOARD"); switch("Stay connected in the background")
    tell('copy "tile again"'); tap("Copy from PC"); time.sleep(1); tell('copy "y"'); start = len(log)
    shell("input", "keyevent", "3"); time.sleep(2); connected()
    shell("cmd", "statusbar", "expand-settings"); time.sleep(2)
    shell("cmd", "statusbar", "click-tile", tile); called("clipboard tile again", start)
    print("ok  also when the app is already connected")


def picker():
    """Needs an image with Android's file picker."""
    with open(os.path.join(work, "picked.txt"), "w") as f: f.write("picked " * 1000)
    adb("push", os.path.join(work, "picked.txt"), "/sdcard/Download/picked.txt")
    shell("content", "call", "--uri", "content://media", "--method", "scan_file", "--arg", "/sdcard/Download/picked.txt")
    top(); tap("FILES"); tap("Send files"); connected(False)
    tap("picked.txt", scroll=False)
    if find("Select") or find("Open"): tap("Select" if find("Select") else "Open", scroll=False)
    target = os.path.join(work, "files", "picked.txt")
    until("the picked file on the PC", lambda: os.path.exists(target) and open(target).read() == "picked " * 1000)
    print("ok  sends a picked file, although the picker interrupted the connection")


def sharing():
    top(); start = len(log)
    intent("-a", "android.intent.action.PROCESS_TEXT", "-t", "text/plain", "--es", "android.intent.extra.PROCESS_TEXT", "selected words")
    tap("Copy to the PC clipboard", scroll=False); called("clipboard selected words", start)
    intent("-a", "android.intent.action.SEND", "-t", "text/plain", "--es", "android.intent.extra.TEXT", "shared words")
    tap("Copy to the PC clipboard", scroll=False); called("clipboard shared words", start)
    intent("-a", "android.intent.action.SEND", "-t", "text/plain", "--es", "android.intent.extra.TEXT", "Title https://example.com/a?b=1")
    tap("Open on the PC", scroll=False); called("open https://example.com/a?b=1", start)
    print("ok  selected text, shared text and shared links reach the PC")
    # A path instead of a reference could be one of the app's own files, with the tokens in them.
    intent("-a", "android.intent.action.SEND", "-t", "text/xml", "--eu", "android.intent.extra.STREAM", f"file:///data/data/{PKG}/shared_prefs/FlutterSharedPreferences.xml")
    time.sleep(2); assert not os.path.exists(os.path.join(work, "files")), "a private file was sent"
    print("ok  does not hand out its own files")


def files():
    top()
    data = os.urandom(20_000_000); local = os.path.join(work, "big.bin")
    with open(local, "wb") as f: f.write(data)
    shell("sh", "-c", "rm -f /sdcard/Download/big*.bin /sdcard/Download/up.bin")
    tap("FILES")
    for expected in ("big.bin", "big (1).bin"):
        cli("send", local); tap("Save")
        until(f"{expected} to be saved", lambda: hashlib.sha256(data).hexdigest() in shell("sha256sum", f"/sdcard/Download/{expected}", check=False), 40)
    shot("files")
    print("ok  saves files from the PC to Downloads and keeps an existing one")
    def share(name):
        row = until("the media entry", lambda: re.search(r"_id=(\d+)", shell("content", "query", "--uri", "content://media/external/downloads", "--projection", "_id", "--where", f"_display_name='{name}'")))
        intent("-a", "android.intent.action.SEND", "-t", "application/octet-stream", "--eu", "android.intent.extra.STREAM", f"content://media/external/downloads/{row.group(1)}")
    # Android lets the app read the files it saved itself.
    share("big (1).bin"); tap("Test PC" if find("Test PC") else os.uname().nodename, scroll=False)
    target = os.path.join(work, "files", "big (1).bin")
    until("the shared file on the PC", lambda: os.path.exists(target) and os.path.getsize(target) == len(data), 40)
    assert open(target, "rb").read() == data
    print("ok  sends a shared file to the PC, unchanged")
    # This one belongs to somebody else, and no permission came with it.
    adb("push", local, "/sdcard/Download/up.bin")
    shell("content", "call", "--uri", "content://media", "--method", "scan_file", "--arg", "/sdcard/Download/up.bin")
    share("up.bin")
    until("an explanation", lambda: any("could not be opened" in n[0] for n in nodes()))
    print("ok  says so when a shared file cannot be read")


def switch(label):
    def look():
        n = next((n for n in nodes() if label in n[0]), None)
        if n and 300 < n[2] < 2150: return n
        shell("input", "swipe", "40", "1700", "40", "1300", "200")
    n = until(label, look, 30)
    shell("input", "tap", str(n[1]), str(n[2])); time.sleep(0.8)


def background():
    shell("pm", "grant", PKG, "android.permission.POST_NOTIFICATIONS")
    top(); tap("CLIPBOARD")
    switch("Receive automatically"); switch("Stay connected in the background"); shot("background")
    until("the service", lambda: "ConnectionService" in shell("dumpsys", "activity", "services", PKG))
    shell("input", "keyevent", "3"); time.sleep(3)
    connected(); tell('copy "while away"'); time.sleep(2)
    # Back from the launcher: the text must be on the phone already, even though the PC has moved on.
    start = len(log); shell("am", "start", "-W", "-n", f"{PKG}/.MainActivity"); time.sleep(1); tap("Send to PC")
    until("the text back", lambda: any("Sent" in n[0] for n in nodes()))
    # Had the phone held any other text, the PC would have been asked to take it.
    assert not any(l.startswith('call "clipboard') for l in log[start:]), log[start:]
    print("ok  stays connected in the background and receives the clipboard there")
    shell("input", "keyevent", "3"); time.sleep(1)
    shell("am", "stop-service", f"{PKG}/.ConnectionService", check=False)


try:
    until("the server", lambda: any("running on port" in l for l in log))
    adb("reverse", f"tcp:{PORT}", f"tcp:{PORT}")
    adb("install", "-r", "-g", apk); shell("pm", "clear", PKG); shell("pm", "grant", PKG, "android.permission.CAMERA")
    pairing()
    for part in parts or ["clipboard", "picture", "sharing", "files", "background"]: globals()[part]()
    crashes = shell("logcat", "-d", "-b", "crash")
    assert PKG not in crashes, crashes[-3000:]
    print("ok  no crash")
finally:
    server.kill()
    shutil.rmtree(work, ignore_errors=True)
