# Android S1 and S3 spike

Build from this directory after loading the workspace environment.

```powershell
. E:\Others\Workplace\Codex\MimiWire\scripts\env.ps1
.\gradlew.bat assembleDebug
adb install -r .\app\build\outputs\apk\debug\app-debug.apk
```

The app defaults to including its 440 Hz media tone in capture. For an external app test, select **Exclude MimiWire tone** before starting capture. Grant microphone permission and approve the system MediaProjection prompt. Capture samples and projection callbacks share the `MW_SPIKE` tag and the app's external files directory.

```powershell
adb shell am start -n com.mimiwire.spike/.MainActivity --es action tone_start
adb shell am start -n com.mimiwire.spike/.MainActivity --es action capture_start --ez exclude_self false
adb logcat -s MW_SPIKE:I
adb pull /sdcard/Android/data/com.mimiwire.spike/files/s1_capture.jsonl
```

The same commands work through the explicit shell broadcast. Use `--allow-background-activity-starts` to open the activity from the receiver when it is in the background.

```powershell
adb shell am broadcast --allow-background-activity-starts -n com.mimiwire.spike/.CommandReceiver -a com.mimiwire.spike.ACTION_CMD --es action bt_start --ei seconds 60
```

Actions are `tone_start`, `tone_stop`, `capture_start`, `capture_stop`, `bt_start`, `bt_stop`, and `root_probe`. Bluetooth requires the Nearby Devices grant. The server handles one connection per start and streams for 60 seconds by default after accepting it. `--ei seconds N` sets 1–3,600 seconds for Bluetooth or 1–300 seconds for Root. The app's **Run 10-second probe** button uses the installed `su` manager. To launch the same entrypoint independently from PowerShell, with an already installed APK, run:

```powershell
adb shell 'APK=$(pm path com.mimiwire.spike | cut -d: -f2 | head -n1); su -c "CLASSPATH=$APK /system/bin/app_process / com.mimiwire.spike.RootSubmixProbe --seconds 10"'
```

The Root summary reports initialization, recording state, frame counts and any Android exception. A null RMS represents silence or an empty sample window. Run the Root and MediaProjection probes separately to isolate their routing.

The RFCOMM service UUID is `7b5c9f10-4d3a-4e82-9a1b-6c8f3e2d1a09`. Each message starts with a two-byte little-endian payload length. A 280-byte test payload starts with a little-endian unsigned 32-bit sequence number and unsigned 64-bit sender monotonic timestamp in microseconds. Sequences start at zero and advance even for expired frames. Other nonzero payload lengths count as control traffic. Each side has its own monotonic clock. The Android summary reports the largest interval between successful writes as `max_gap_ms` and the largest interval between received test frames as `rx_max_gap_ms`.
