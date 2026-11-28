package com.mimiwire.app.ui

import android.Manifest
import android.annotation.SuppressLint
import android.content.pm.PackageManager
import android.graphics.ImageFormat
import android.graphics.SurfaceTexture
import android.hardware.camera2.*
import android.media.ImageReader
import android.os.Handler
import android.os.HandlerThread
import android.view.Surface
import android.view.TextureView
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import com.google.zxing.*
import com.google.zxing.common.HybridBinarizer
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun QrPairingSheet(onDismiss: () -> Unit, onQr: (String) -> Boolean) {
    val context = LocalContext.current
    var cameraMode by remember { mutableStateOf(true) }
    var granted by remember { mutableStateOf(context.checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) }
    var text by remember { mutableStateOf("") }
    var message by remember { mutableStateOf<String?>(null) }
    var accepted by remember { mutableStateOf(false) }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted = it }
    fun accept(value: String) {
        if (accepted) return
        if (onQr(value)) {
            accepted = true
            message = "已接收电脑配对码，请在电脑端点击「二维码连接」（2 分钟有效）"
        } else message = "配对码无效或已过期，请检查 JSON 或重新生成二维码。"
    }
    ModalBottomSheet(onDismissRequest = onDismiss) {
        Column(Modifier.fillMaxWidth().padding(horizontal = 24.dp).padding(bottom = 32.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Text("二维码配对", style = MaterialTheme.typography.titleLarge)
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                FilterChip(selected = cameraMode, onClick = { cameraMode = true }, label = { Text("相机扫码") })
                FilterChip(selected = !cameraMode, onClick = { cameraMode = false }, label = { Text("手动粘贴 JSON") })
            }
            if (cameraMode && !accepted) {
                if (granted) CameraPreview(onResult = { accept(it) }, onError = { message = it })
                else Button(onClick = { permission.launch(Manifest.permission.CAMERA) }) { Text("授予相机权限") }
            } else if (!cameraMode && !accepted) {
                OutlinedTextField(value = text, onValueChange = { text = it }, label = { Text("电脑端二维码 JSON") }, modifier = Modifier.fillMaxWidth(), minLines = 3)
                Button(onClick = { accept(text.trim()) }, enabled = text.isNotBlank()) { Text("接受配对二维码") }
            }
            message?.let { Text(it, color = if (accepted) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.error) }
        }
    }
}

@SuppressLint("MissingPermission")
@Composable
private fun CameraPreview(onResult: (String) -> Unit, onError: (String) -> Unit) {
    val context = LocalContext.current
    val result by rememberUpdatedState(onResult)
    val error by rememberUpdatedState(onError)
    val main = remember { Handler(context.mainLooper) }
    val scanner = remember {
        object {
            val thread = HandlerThread("mimiwire-qr").apply { start() }
            val handler = Handler(thread.looper)
            val closed = AtomicBoolean(false)
            val delivered = AtomicBoolean(false)
            val surfaceGen = AtomicLong(0)
            val decoder = MultiFormatReader().apply {
                setHints(mapOf(DecodeHintType.POSSIBLE_FORMATS to listOf(BarcodeFormat.QR_CODE)))
            }
            var lumaBuffer = ByteArray(0)
            var lastDecodeNs = 0L
            var device: CameraDevice? = null
            var session: CameraCaptureSession? = null
            var reader: ImageReader? = null
            var preview: Surface? = null
            private fun releaseResources() {
                runCatching { session?.close() }
                runCatching { device?.close() }
                runCatching { reader?.close() }
                runCatching { preview?.release() }
                session = null; device = null; reader = null; preview = null
            }
            fun stopPreview() {
                surfaceGen.incrementAndGet()
                if (closed.get()) return
                handler.post { releaseResources() }
            }
            fun close() {
                surfaceGen.incrementAndGet()
                if (!closed.compareAndSet(false, true)) return
                handler.post {
                    releaseResources()
                    thread.quitSafely()
                }
            }
            fun start(texture: SurfaceTexture) {
                if (closed.get()) return
                val gen = surfaceGen.incrementAndGet()
                handler.post {
                    if (closed.get() || surfaceGen.get() != gen) return@post
                    releaseResources()
                    try {
                        val manager = context.getSystemService(CameraManager::class.java)
                        val cameras = manager.cameraIdList
                        if (cameras.isEmpty()) {
                            main.post { if (!closed.get() && surfaceGen.get() == gen) error("未检测到可用相机，请使用粘贴方式") }
                            return@post
                        }
                        val id = cameras.firstOrNull {
                            manager.getCameraCharacteristics(it).get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_BACK
                        } ?: cameras.first()
                        val sizes = manager.getCameraCharacteristics(id)
                            .get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
                            ?.getOutputSizes(ImageFormat.YUV_420_888)
                        if (sizes.isNullOrEmpty()) {
                            main.post { if (!closed.get() && surfaceGen.get() == gen) error("相机不支持预览流，请使用粘贴方式") }
                            return@post
                        }
                        val size = sizes.filter { it.width <= 1280 && it.height <= 720 }
                            .maxByOrNull { it.width * it.height } ?: sizes.first()
                        texture.setDefaultBufferSize(size.width, size.height)
                        val surface = Surface(texture); preview = surface
                        val imageReader = ImageReader.newInstance(size.width, size.height, ImageFormat.YUV_420_888, 2)
                        reader = imageReader
                        imageReader.setOnImageAvailableListener({ source ->
                            val image = try { source.acquireLatestImage() } catch (_: Exception) { null }
                            if (image != null) try {
                                val nowNs = System.nanoTime()
                                if (!closed.get() && surfaceGen.get() == gen && !delivered.get() && nowNs - lastDecodeNs >= 150_000_000L) {
                                    lastDecodeNs = nowNs
                                    val w = image.width; val h = image.height
                                    if (lumaBuffer.size != w * h) lumaBuffer = ByteArray(w * h)
                                    val plane = image.planes[0]; val buffer = plane.buffer
                                    val rowStride = plane.rowStride; val pixelStride = plane.pixelStride
                                    if (pixelStride == 1 && rowStride == w) {
                                        buffer.position(0)
                                        buffer.get(lumaBuffer, 0, w * h)
                                    } else if (pixelStride == 1) {
                                        for (y in 0 until h) {
                                            buffer.position(y * rowStride)
                                            buffer.get(lumaBuffer, y * w, w)
                                        }
                                    } else {
                                        for (y in 0 until h) for (x in 0 until w) {
                                            lumaBuffer[y * w + x] = buffer.get(y * rowStride + x * pixelStride)
                                        }
                                    }
                                    val luminance = PlanarYUVLuminanceSource(lumaBuffer, w, h, 0, 0, w, h, false)
                                    val value = try {
                                        decoder.decodeWithState(BinaryBitmap(HybridBinarizer(luminance))).text
                                    } catch (_: NotFoundException) {
                                        null
                                    } finally {
                                        decoder.reset()
                                    }
                                    if (value != null && delivered.compareAndSet(false, true)) {
                                        main.post {
                                            try {
                                                if (!closed.get() && surfaceGen.get() == gen) result(value)
                                            } finally {
                                                delivered.set(false)
                                            }
                                        }
                                    }
                                }
                            } catch (_: Exception) { } finally { image.close() }
                        }, handler)
                        manager.openCamera(id, object : CameraDevice.StateCallback() {
                            override fun onOpened(camera: CameraDevice) {
                                if (closed.get() || surfaceGen.get() != gen) { camera.close(); return }
                                device = camera
                                try {
                                    @Suppress("DEPRECATION")
                                    camera.createCaptureSession(listOf(surface, imageReader.surface), object : CameraCaptureSession.StateCallback() {
                                        override fun onConfigured(capture: CameraCaptureSession) {
                                            if (closed.get() || surfaceGen.get() != gen) { capture.close(); return }
                                            session = capture
                                            try {
                                                capture.setRepeatingRequest(
                                                    camera.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW).apply {
                                                        addTarget(surface); addTarget(imageReader.surface)
                                                    }.build(), null, handler,
                                                )
                                            } catch (_: Exception) { main.post { if (!closed.get() && surfaceGen.get() == gen) error("无法启动相机预览") } }
                                        }
                                        override fun onConfigureFailed(capture: CameraCaptureSession) {
                                            capture.close()
                                            main.post { if (!closed.get() && surfaceGen.get() == gen) error("无法配置相机") }
                                        }
                                    }, handler)
                                } catch (_: Exception) { main.post { if (!closed.get() && surfaceGen.get() == gen) error("无法启动相机") } }
                            }
                            override fun onDisconnected(camera: CameraDevice) { camera.close(); if (device === camera) device = null }
                            override fun onError(camera: CameraDevice, code: Int) {
                                camera.close(); if (device === camera) device = null
                                main.post { if (!closed.get() && surfaceGen.get() == gen) error("相机不可用，请使用粘贴方式") }
                            }
                        }, handler)
                    } catch (_: Exception) { main.post { if (!closed.get() && surfaceGen.get() == gen) error("相机不可用，请使用粘贴方式") } }
                }
            }
        }
    }
    DisposableEffect(scanner) { onDispose { scanner.close() } }
    AndroidView(modifier = Modifier.fillMaxWidth().height(260.dp), factory = { ctx ->
        TextureView(ctx).apply {
            surfaceTextureListener = object : TextureView.SurfaceTextureListener {
                override fun onSurfaceTextureAvailable(surface: SurfaceTexture, width: Int, height: Int) { scanner.start(surface) }
                override fun onSurfaceTextureSizeChanged(surface: SurfaceTexture, width: Int, height: Int) {}
                override fun onSurfaceTextureDestroyed(surface: SurfaceTexture): Boolean { scanner.stopPreview(); return true }
                override fun onSurfaceTextureUpdated(surface: SurfaceTexture) {}
            }
        }
    })
}
