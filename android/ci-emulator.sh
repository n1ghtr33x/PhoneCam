#!/usr/bin/env bash
# Запускается внутри android-emulator-runner: тесты, снимки экрана и журнал.
mkdir -p emulator-out
# Без видеокарты система тормозит и закрывает приложение окнами «не отвечает».
adb shell settings put global hide_error_dialogs 1
adb shell input keyevent KEYCODE_WAKEUP
adb shell wm dismiss-keyguard
adb logcat -c
adb install -r app/build/outputs/apk/debug/app-debug.apk
adb install -r app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk
adb shell am instrument -w app.phonecam.test/androidx.test.runner.AndroidJUnitRunner | tee emulator-out/tests.txt
adb pull /sdcard/Android/data/app.phonecam/files emulator-out/screens
adb logcat -d > emulator-out/logcat.txt
# am instrument всегда возвращает 0, поэтому результат читаем из вывода.
if ! grep -q '^OK (' emulator-out/tests.txt; then
  echo "::group::logcat"
  grep -E ' (PhoneCam|CameraService|Camera3-Device|MediaCodec|TestRunner|ActivityManager)' emulator-out/logcat.txt \
    | grep -E 'phonecam|PhoneCam|Error|error|fail|ANR|started:|finished:' | grep -v 'TestRunner: .at ' | tail -90
  echo "::endgroup::"
  exit 1
fi
