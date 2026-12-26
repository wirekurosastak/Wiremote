#!/usr/bin/env python3
"""Opens the embedded web UI in a real Firefox, without any network access, and uses it.

Usage: tools/test-web.py <server command...>
The server command gets "--data-dir DIR --port N" appended. With the test host, every click is also checked against
what the fake system was asked to do. Screenshots end up in TestResults/web/.
"""
import base64, hashlib, json, os, re, shutil, socket, subprocess, sys, tempfile, threading, time

INNER = "WIREMOTE_WEB_TEST"
if os.environ.get(INNER) != "1":
    # Own network namespace: only the loopback device exists, so nothing can be fetched from outside.
    os.environ[INNER] = "1"
    os.execvp("bwrap", ["bwrap", "--dev-bind", "/", "/", "--unshare-net", "--unshare-pid", "--proc", "/proc",
                        "--die-with-parent", sys.executable, *sys.argv])

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SHOTS = os.path.join(ROOT, "TestResults", "web")
os.makedirs(SHOTS, exist_ok=True)
work = tempfile.mkdtemp(prefix="wiremote-web-")
server_cmd = sys.argv[1:]
fake = "TestHost" in server_cmd[0]


class Browser:
    """Just enough of Firefox's Marionette protocol."""

    def __init__(self):
        profile = os.path.join(work, "firefox")
        os.makedirs(profile)
        with open(os.path.join(profile, "user.js"), "w") as f:
            f.write('user_pref("marionette.port", 2828);\nuser_pref("remote.prefs.recommended", true);\n'
                    'user_pref("browser.download.dir", "%s");\nuser_pref("browser.download.folderList", 2);\n'
                    'user_pref("browser.download.useDownloadDir", true);\n' % work)
        self.process = subprocess.Popen(["firefox", "--headless", "--marionette", "--no-remote", "--profile", profile],
                                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                        env={**os.environ, "HOME": work, "MOZ_HEADLESS": "1"})
        for _ in range(200):
            try:
                self.s = socket.create_connection(("127.0.0.1", 2828)); break
            except OSError: time.sleep(0.1)
        self.n = 0
        self._read()
        self("WebDriver:NewSession", acceptInsecureCerts=True)

    def _read(self):
        length = b""
        while (c := self.s.recv(1)) != b":": length += c
        data = b""
        while len(data) < int(length): data += self.s.recv(int(length) - len(data))
        return json.loads(data)

    def __call__(self, command, **args):
        self.n += 1
        raw = json.dumps([0, self.n, command, args]).encode()
        self.s.sendall(b"%d:%s" % (len(raw), raw))
        _, _, error, result = self._read()
        if error: raise RuntimeError(f"{command}: {error['error']}: {error['message']} at {self.url()}")
        return result

    def url(self):
        self.n += 1
        raw = json.dumps([0, self.n, 'WebDriver:GetCurrentURL', {}]).encode()
        self.s.sendall(b'%d:%s' % (len(raw), raw))
        return self._read()[3]

    def js(self, script, *args):
        return self("WebDriver:ExecuteScript", script=script, args=list(args))["value"]

    def size(self, w, h):
        self("WebDriver:SetWindowRect", width=w, height=h)
        dw, dh = self.js("return [window.outerWidth - window.innerWidth, window.outerHeight - window.innerHeight]")
        self("WebDriver:SetWindowRect", width=w + dw, height=h + dh)
        time.sleep(0.8)

    def shot(self, name):
        data = self("WebDriver:TakeScreenshot", full=False)["value"]
        with open(os.path.join(SHOTS, name + ".png"), "wb") as f: f.write(base64.b64decode(data))


FIND = """
const wanted = arguments[0];
const all = [...document.querySelectorAll('flt-semantics')].filter(e => {
  const own = e.getAttribute('aria-label') || [...e.childNodes].filter(n => n.nodeType === 3 || n.localName === 'span').map(n => n.textContent).join('');
  return own.trim() === wanted || own.split('\\n').includes(wanted);
});
const e = all[arguments[1] || 0];
if (!e) return null;
const r = e.getBoundingClientRect();
return [r.x + r.width / 2, r.y + r.height / 2];
"""


def until(what, condition, seconds=15):
    end = time.time() + seconds
    while True:
        value = condition()
        if value: return value
        if time.time() > end:
            browser.shot("failure")
            sys.exit(f"FAILED: {what}\nVisible: {texts()}\nServer log:\n" + "\n".join(log[-30:]))
        time.sleep(0.1)


def texts():
    return browser.js("return [...document.querySelectorAll('flt-semantics')].map(e => [e.getAttribute('aria-label') || '', "
                      "...[...e.childNodes].filter(n => n.nodeType === 3 || n.localName === 'span').map(n => n.textContent)].join('')).filter(Boolean).join(' | ')")


def click(text, index=0):
    x, y = until(f'"{text}" to click', lambda: browser.js(FIND, text, index))
    browser("WebDriver:PerformActions", actions=[{"type": "pointer", "id": "m", "parameters": {"pointerType": "mouse"}, "actions": [
        {"type": "pointerMove", "x": int(x), "y": int(y), "duration": 0}, {"type": "pointerDown", "button": 0},
        {"type": "pause", "duration": 40}, {"type": "pointerUp", "button": 0}]}])
    time.sleep(0.3)


def keys(*ks):
    browser("WebDriver:PerformActions", actions=[{"type": "key", "id": "k", "actions": [
        {"type": t, "value": k} for k in ks for t in ("keyDown", "keyUp")]}])


def called(call):
    if fake: until(f'the PC to be asked: {call}', lambda: any(l == "call " + json.dumps(call, ensure_ascii=False) or l == "call " + json.dumps(call) for l in log))


log = []
server = subprocess.Popen([*server_cmd, "--data-dir", work, "--port", "18765"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT, text=True)
threading.Thread(target=lambda: [log.append(l.rstrip()) for l in server.stdout], daemon=True).start()
browser = None
try:
    browser = Browser()
    until("the server to start", lambda: any("running on port" in l for l in log))
    cli = [*server_cmd[:1], *(["cli"] if fake else []), "pair", "--data-dir", work]
    pair = subprocess.Popen(cli, stdout=subprocess.PIPE, text=True)
    link = None
    while not link:
        link = re.search(r"https://\S+#\S+", pair.stdout.readline())
    # The published server shows its network address, which does not exist in here.
    link = re.sub(r"https://[^:/]+", "https://127.0.0.1", link.group(0))
    browser.size(1440, 900)
    began = time.time()
    browser("WebDriver:Navigate", url=link)
    until("the page to pair", lambda: pair.poll() is not None, 40)
    assert pair.returncode == 0
    print(f"ok  loads without network access and pairs from the link ({time.time() - began:.1f} s)")
    assert browser.js("return location.href") == "https://127.0.0.1:18765/", "the code must leave the address bar"
    browser.js("document.querySelector('flt-semantics-placeholder')?.click()")
    until("the connection", lambda: "Online" in texts())
    time.sleep(1.5)
    browser.shot("desktop-1440")
    for w, h, name in ((1000, 900, "tablet-1000"), (500, 915, "phone-500")):
        browser.size(w, h); browser.shot(name)
    outside = browser.js("return performance.getEntriesByType('resource').map(e => e.name).filter(n => !n.startsWith(location.origin))")
    assert outside == [], outside
    print("ok  asked for nothing outside:", len(browser.js("return performance.getEntriesByType('resource').map(e => e.name)")), "requests")

    browser.size(1440, 900)
    if fake:
        until("the song", lambda: "Song" in texts())
        click("+15s"); called("seek 15")
        print("ok  shows the player, and buttons reach the PC")
        click("Keyboard"); keys("H", "i", "\ue013", "\ue004"); called("type H"); called("type i"); called("up up"); called("tab up")
        browser("WebDriver:PerformActions", actions=[{"type": "key", "id": "k", "actions": [
            {"type": "keyDown", "value": "\ue009"}, {"type": "keyDown", "value": "z"}, {"type": "keyUp", "value": "z"}, {"type": "keyUp", "value": "\ue009"}]}])
        called("z down"); called("ctrl up")
        print("ok  a real keyboard types and sends shortcuts")
        # A headless browser has no clipboard for pictures, so the page gets one that only remembers.
        browser.js("let kept = []; navigator.clipboard.write = async i => { kept = i; }; navigator.clipboard.read = async () => kept; navigator.clipboard.readText = async () => '';")
        png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="
        server.stdin.write("copy_image " + png + "\n"); server.stdin.flush(); time.sleep(0.3)
        click("Copy from PC"); until("the picture", lambda: "Picture copied from the PC." in texts())
        click("Send to PC"); called("clipboard image " + hashlib.sha256(base64.b64decode(png)).hexdigest())
        print("ok  copies a picture in both directions")
        path = os.path.join(work, "from pc.txt")
        with open(path, "w") as f: f.write("content " * 1000)
        subprocess.run([server_cmd[0], "cli", "send", path, "--data-dir", work], check=True, stdout=subprocess.DEVNULL)
        until("the offer", lambda: "from pc.txt" in texts())
        browser.shot("offer")
        click("Save")
        got = os.path.join(work, "from pc(1).txt")
        until("the download", lambda: os.path.exists(got) and open(got).read() == "content " * 1000)
        print("ok  downloads a file the PC offers")
    browser("WebDriver:Refresh")
    browser.js("document.querySelector('flt-semantics-placeholder')?.click()")
    time.sleep(1)
    browser.js("document.querySelector('flt-semantics-placeholder')?.click()")
    until("the page to reconnect after a reload", lambda: "Online" in texts(), 20)
    print("ok  stays paired after a reload")
finally:
    if browser: browser.process.kill()
    server.terminate()
    try: server.wait(10)
    except subprocess.TimeoutExpired: server.kill()
    shutil.rmtree(work, ignore_errors=True)
