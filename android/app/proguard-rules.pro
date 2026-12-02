# JNI resolves these names from the native library.
-keep class com.mimiwire.app.audio.NativeCore { *; }

# Components instantiated by Android.
-keep class com.mimiwire.app.service.MimiWireService { *; }
-keep class com.mimiwire.app.service.MimiWireTileService { *; }
-keep class com.mimiwire.app.ui.MainActivity { *; }

# app_process loads this entry point by name from the APK.
-keep class com.mimiwire.app.audio.RootSubmixDaemon { public static void main(java.lang.String[]); }

# Protocol parsing and QR decoding. Compose supplies its own consumer rules.
-keep class com.mimiwire.app.crypto.ProtocolCrypto { *; }
-keep class com.google.gson.stream.JsonReader { *; }
-keep class com.google.zxing.MultiFormatReader { *; }
