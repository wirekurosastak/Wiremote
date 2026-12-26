# What needs you

Everything that could be built and tested without you is done. This is the rest.

## 1. Before the first release: a signing key for the Android app

Until then, the APK is signed with the debug key of the machine that built it.

1. Create the key once, outside the repository, and keep a backup. Without it you can never update the installed app.

   ```sh
   keytool -genkeypair -v -keystore ~/wiremote-release.jks -alias wiremote -keyalg RSA -keysize 4096 -validity 10000
   base64 -w0 ~/wiremote-release.jks
   ```

2. On GitHub, under Settings, "Secrets and variables", "Actions", create exactly these four repository secrets:

   | Secret | Value |
   |---|---|
   | `ANDROID_KEYSTORE_BASE64` | the output of the `base64` command |
   | `ANDROID_KEYSTORE_PASSWORD` | the password of the keystore |
   | `ANDROID_KEY_ALIAS` | `wiremote` |
   | `ANDROID_KEY_PASSWORD` | the password of the key (the same one, unless you chose another) |

3. To sign local builds too, create `app/android/key.properties`. Git ignores it.

   ```properties
   storeFile=/home/you/wiremote-release.jks
   storePassword=...
   keyAlias=wiremote
   keyPassword=...
   ```

An app signed with another key cannot be updated in place. Android asks you to uninstall the old one first.

## 2. Releasing

The release workflow has never run, because it needs a tag and the secrets. After merging `production`:

```sh
git tag v1.1.0 && git push origin v1.1.0
```

It runs all tests, builds, checks that nothing is signed with the debug key, and publishes the files.
`install.sh update` and `install.ps1 update` work only once a release exists.

## 3. Hand tests

### On your phone
- [ ] Scan the QR code. The camera could not be tested.
- [ ] Haptic feedback on L and M, the touchpad gestures, and the keyboard you normally use, with autocorrect and swiping.
- [ ] "Keep screen awake", in the app and in the browser.
- [ ] Turn on "Stay connected in the background", lock the phone for half an hour, then copy something on the PC. Some
      manufacturers stop such services; then exclude Wiremote from battery optimisation.
- [ ] "Copy from PC" with a picture, then paste it in a chat app. Copy a photo (JPEG) on the phone, then "Send to PC".
- [ ] Share a photo and a large video from the gallery.
- [ ] Switch between Wi-Fi and mobile data and back while a file is on its way.
- [ ] Wake the PC. Turn on Wake-on-LAN in the BIOS and for the network card first.
- [ ] Give the PC another address in the router, and check that the app finds it.

### On Fedora
- [ ] Touchpad and typing in a native Wayland window, e.g. Kate, and in an X11 window. Try `@`, `ő` and `€`.
- [ ] Lock, sleep, restart and shut down from the app. These were only tested with a fake.
- [ ] Turning monitors off and on, primary monitor, extend and clone. Also only tested with a fake.
- [ ] Restart the PC and control it before logging in.
- [ ] `sudo` in a free-form command cannot ask for a password. Check that your saved commands do not need it.

### On Windows
- [ ] `install.ps1 install` as a normal user: one administrator prompt, no window, still there after logging in again.
- [ ] Mouse, keyboard, media keys, volume mixer, brightness on a laptop, monitors, sleep.
- [ ] Press Print Screen, then "Copy from PC". Send a picture to the PC and paste it into Paint and a browser.
- [ ] The clipboard with a password manager: the password must not arrive on the phone.
- [ ] SmartScreen warns about the program, because it is not signed.

### Not tested at all
- iOS. It needs a Mac. There is no file transfer and no background connection there.
- GNOME and other Wayland desktops than KDE. X11 input and clipboard were tested through Xwayland only.
