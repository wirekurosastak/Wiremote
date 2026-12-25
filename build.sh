#!/usr/bin/env bash
# Builds Wiremote into dist/. Usage: ./build.sh [web] [linux] [windows] [apk]   (default: everything)
set -euo pipefail
cd "$(dirname "$0")"
targets=("$@")
[ ${#targets[@]} -gt 0 ] || targets=(web linux windows apk)
wants() { [[ " ${targets[*]} " == *" $1 "* ]]; }
mkdir -p dist

if wants web; then
    echo "== Web UI"
    (cd app && flutter build web --release --no-web-resources-cdn --csp --no-wasm-dry-run)
    rm -rf server/webroot
    mkdir -p server/webroot/canvaskit/chromium
    # Only what the page uses. Other renderers and debug symbols would triple the size.
    (cd app/build/web && cp -r index.html flutter_bootstrap.js main.dart.js manifest.json favicon.png version.json icons assets ../../../server/webroot/ \
        && cp canvaskit/canvaskit.{js,wasm} ../../../server/webroot/canvaskit/ && cp canvaskit/chromium/canvaskit.{js,wasm} ../../../server/webroot/canvaskit/chromium/)
fi

publish() { # framework, runtime, file in the publish folder, name in dist
    # The output is separate from the normal build folders, so nothing that runs from there is touched.
    dotnet publish server/Wiremote.csproj -c Release -f "$1" -r "$2" -o "server/obj/publish/$2" -nologo -v quiet
    # Replace the file instead of writing into it, in case it is running.
    cp "server/obj/publish/$2/$3" "dist/.$4.new" && mv -f "dist/.$4.new" "dist/$4"
}
if wants linux; then echo "== Linux server"; publish net10.0 linux-x64 Wiremote Wiremote-linux-x64; fi
if wants windows; then echo "== Windows server"; publish net10.0-windows10.0.19041.0 win-x64 Wiremote.exe Wiremote-windows-x64.exe; fi

if wants apk; then
    echo "== Android app"
    [ -f app/android/key.properties ] || echo "   No app/android/key.properties: signing with the debug key."
    (cd app && flutter build apk --release)
    cp app/build/app/outputs/flutter-apk/app-release.apk dist/Wiremote-android.apk
fi
ls -lh dist
