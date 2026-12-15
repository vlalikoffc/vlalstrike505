#!/usr/bin/env bash
# Android APK build for bs505 (vlalStrike 5.0.5).
#
# Usage:
#   tools/build.sh            # full Android build (IL2CPP, ARMv7 + ARM64)
#   tools/build.sh check      # BSBuild.Check only: target support, no writes
#   tools/build.sh configure  # write PlayerSettings via API, no build
#   BS505_OFFLINE_ENTRY=logo-tutorial tools/build.sh offline-scene
#                             # play-mode proof of one offline entry (tutorial/range)
#   BS505_ONLINE_PORT=14895 BS505_ONLINE_SHOTS=10 tools/build.sh online-scene
#                             # play-mode client against a running server (F5.4 B-11)
#
# Signing: the owner key must exist outside the repository:
#   ~/.keys/byvlal.jks   (private key, chmod 600)
#   ~/.keys/byvlal.pass  (store/key password, chmod 600)
# Without both files this script refuses to start. There is no debug-key fallback.

set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/client"
UNITY="$HOME/unity/2021.3.45f2/Editor/Unity"
KEYSTORE="$HOME/.keys/byvlal.jks"
PASSFILE="$HOME/.keys/byvlal.pass"
APK="$ROOT/build/android/vlalStrike-0.0.1.apk"
LOG_DIR="$ROOT/docs/logs"
BT="$HOME/android/sdk/build-tools/34.0.0"
CERT_DOC="$ROOT/docs/build.md"

MODE="${1:-build}"

mkdir -p "$LOG_DIR" "$ROOT/tmp"
export TMPDIR="$ROOT/tmp"
export LD_LIBRARY_PATH="/home/vlal/libssl11/root/usr/lib/x86_64-linux-gnu${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export LD_PRELOAD="$HOME/bee-stdin-fix.so"

TS="$(date +%Y%m%d-%H%M%S)"
case "$MODE" in
  check)     METHOD="BSBuild.Check";           LOG="$LOG_DIR/build-check-$TS.log" ;;
  configure) METHOD="BSBuild.ConfigureAndroid"; LOG="$LOG_DIR/build-configure-$TS.log" ;;
  build)     METHOD="BSBuild.BuildAndroid";     LOG="$LOG_DIR/build-android-$TS.log" ;;
  offline-check) METHOD="BSOfflineFacade.Run"; LOG="$LOG_DIR/offline-check-$TS.log" ;;
  offline-scene) METHOD="BSOfflineScene.Run"; LOG="$LOG_DIR/offline-${BS505_OFFLINE_ENTRY:-logo-tutorial}-$TS.log" ;;
  online-scene)  METHOD="BSOnlineScene.Run";  LOG="$LOG_DIR/online-scene-$TS.log" ;;
  *) echo "unknown mode: $MODE (use: check | configure | build | offline-check | offline-scene | online-scene)" >&2; exit 64 ;;
esac

echo "== mode=$MODE method=$METHOD log=$LOG"

if [ "$MODE" != "check" ] && [ "$MODE" != "offline-check" ] && [ "$MODE" != "offline-scene" ] && [ "$MODE" != "online-scene" ]; then
  missing=0
  [ -f "$KEYSTORE" ] || { echo "MISSING keystore: $KEYSTORE" >&2; missing=1; }
  [ -f "$PASSFILE" ] || { echo "MISSING password file: $PASSFILE" >&2; missing=1; }
  if [ "$missing" -ne 0 ]; then
    cat >&2 <<EOF
Refusing to build: signing key not found.
  keystore : $KEYSTORE
  password : $PASSFILE
Create them once (see docs/build.md, "Подпись"), then rerun.
There is no fallback to the Android debug key: an APK signed with an
unintended key could never be updated in place.
EOF
    exit 3
  fi
  perms="$(stat -c '%a' "$KEYSTORE")"; [ "$perms" = "600" ] || echo "WARN keystore perms $perms (expected 600)" >&2
  perms="$(stat -c '%a' "$PASSFILE")"; [ "$perms" = "600" ] || echo "WARN password perms $perms (expected 600)" >&2
  export BS505_KEYSTORE="$KEYSTORE"
  BS505_KEY_PASS="$(cat "$PASSFILE")"
  export BS505_KEY_PASS
fi

if [ ! -x "$UNITY" ]; then echo "Unity not found: $UNITY" >&2; exit 4; fi
if [ -e "$PROJECT/Temp/UnityLockfile" ]; then
  echo "Another Unity instance is running (client/Temp/UnityLockfile exists). Aborting." >&2
  exit 5
fi

start=$(date +%s)
xvfb-run -a -s "-screen 0 1280x720x24" "$UNITY" -batchmode \
  -projectPath "$PROJECT" -executeMethod "$METHOD" -logFile "$LOG"
code=$?
end=$(date +%s)

echo "== unity exit=$code elapsed=$((end - start))s log=$LOG"
grep -E "BSCONFIG|BSSIGN|BSCHECK|BSOFFLINE|OFFSCENE|BSBUILD (target|result|apk)" "$LOG" | tail -60

if [ "$code" -ne 0 ]; then echo "BUILD FAILED (unity exit $code), see $LOG" >&2; exit "$code"; fi
if [ "$MODE" != "build" ]; then exit 0; fi

# Post-build gates: the APK must exist, be signed by the owner certificate,
# and ProjectSettings must not contain the keystore password.
[ -f "$APK" ] || { echo "FAILED: APK missing: $APK" >&2; exit 6; }

if grep -qE "error CS[0-9]+" "$LOG"; then
  echo "FAILED: compiler errors in log" >&2; grep -E "error CS[0-9]+" "$LOG" | head -5 >&2; exit 7
fi
if grep -qE "Shader error" "$LOG"; then
  echo "FAILED: shader errors in log" >&2; grep -E "Shader error" "$LOG" | head -5 >&2; exit 7
fi

pass_gate="$(grep -cE "AndroidKeystorePass: .+|AndroidKeyaliasPass: .+" "$PROJECT/ProjectSettings/ProjectSettings.asset")"
if [ "$pass_gate" -ne 0 ]; then
  echo "FAILED: keystore password serialized into ProjectSettings.asset" >&2
  grep -nE "AndroidKeystorePass: .+|AndroidKeyaliasPass: .+" "$PROJECT/ProjectSettings/ProjectSettings.asset" >&2
  exit 8
fi

echo "== apksigner verify"
"$BT/apksigner" verify --verbose --print-certs "$APK" 2>&1 | head -25
"$BT/apksigner" verify "$APK" >/dev/null 2>&1; sig_code=$?
[ "$sig_code" -eq 0 ] || { echo "FAILED: apksigner verify exit $sig_code" >&2; exit 9; }

actual="$("$BT/apksigner" verify --print-certs "$APK" 2>/dev/null | grep -m1 "SHA-256 digest" | sed 's/.*: *//' | tr -d ':' | tr 'A-F' 'a-f')"
recorded="$(grep -m1 -oE 'cert-sha256: *[0-9a-fA-F:]+' "$CERT_DOC" 2>/dev/null | sed 's/.*cert-sha256: *//' | tr -d ':' | tr 'A-F' 'a-f')"
echo "== cert sha256 actual=$actual"
echo "== cert sha256 docs  =$recorded"
if [ -z "$recorded" ]; then
  echo "FAILED: docs/build.md has no 'cert-sha256:' line to compare against" >&2
  exit 10
fi
if [ "$actual" != "$recorded" ]; then
  echo "FAILED: signing certificate does not match docs/build.md" >&2
  exit 11
fi

echo "== aapt badging"
"$BT/aapt" dump badging "$APK" | grep -E "^package:|sdkVersion:|targetSdkVersion:|native-code:|application-label:"
echo "== native libs"
unzip -l "$APK" | grep -E "lib/(arm64-v8a|armeabi-v7a)/libil2cpp.so"
echo "== size / hash"
ls -lh "$APK"
sha256sum "$APK"
echo "== OK signed apk: $APK"
