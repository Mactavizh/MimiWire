package com.mimiwire.app.ui

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.ImageFormat
import android.graphics.Matrix
import android.graphics.SurfaceTexture
import android.hardware.camera2.*
import android.media.ImageReader
import android.os.Handler
import android.os.HandlerThread
import android.util.Size
import android.view.Surface
import android.view.TextureView
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import com.google.zxing.*
import com.google.zxing.common.HybridBinarizer
import com.mimiwire.app.ui.screens.HealthItem
import com.mimiwire.app.ui.theme.cardShape
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun QrPairingSheet(onDismiss: () -> Unit, onQr: (String) -> Boolean, onRead: () -> Unit, cameraPermission: HealthItem) {
    var cameraMode by rememberSaveable { mutableStateOf(true) }
    var text by remember { mutableStateOf("") }
    var message by remember { mutableStateOf<String?>(null) }
    var accepted by remember { mutableStateOf(false) }
    val started = isStarted()
    val sheet = rememberModalBottomSheetState(skipPartiallyExpanded = true)
    fun accept(value: String) {
        if (accepted) return
        if (onQr(value)) {
            accepted = true
            text = ""
            onRead()
        } else message = "无法读取配对码，请在电脑上重新生成。"
    }
    ModalBottomSheet(onDismissRequest = onDismiss, sheetState = sheet) {
        Column(Modifier.fillMaxWidth().imePadding().verticalScroll(rememberScrollState())
            .padding(horizontal = 24.dp).padding(bottom = 24.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Text("扫码配对", style = MaterialTheme.typography.titleLarge)
            if (cameraMode && !accepted) {
                Text("扫描电脑上的配对二维码")
                if (cameraPermission.ok) {
                    if (started) CameraPreview(onResult = { accept(it) }, onError = { message = it })
                } else Button(onClick = cameraPermission.action) { Text(cameraPermission.actionLabel) }
                TextButton(onClick = { cameraMode = false; message = null }) { Text("无法扫码？粘贴配对码") }
            } else if (!cameraMode && !accepted) {
                OutlinedTextField(
                    value = text, onValueChange = { text = it; message = null }, label = { Text("电脑上的配对码") },
                    modifier = Modifier.fillMaxWidth(), maxLines = 3, keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                )
                Button(onClick = { accept(text.trim()) }, enabled = text.isNotBlank()) { Text("确认配对码") }
                TextButton(onClick = { cameraMode = true; text = ""; message = null }) { Text("返回扫码") }
            }
            message?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall) }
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
            fun start(view: QrTextureView, texture: SurfaceTexture) {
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
                        val characteristics = manager.getCameraCharacteristics(id)
                        val streams = characteristics.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
                        val scanSizes = streams?.getOutputSizes(ImageFormat.YUV_420_888)
                        val previewSizes = streams?.getOutputSizes(SurfaceTexture::class.java)
                        if (scanSizes.isNullOrEmpty() || previewSizes.isNullOrEmpty()) {
                            main.post { if (!closed.get() && surfaceGen.get() == gen) error("相机不支持预览流，请使用粘贴方式") }
                            return@post
                        }
                        val scanSize = preferredQrSize(scanSizes)
                        val previewSize = if (scanSize in previewSizes) scanSize else preferredQrSize(previewSizes)
                        val sensorOrientation = characteristics.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 0
                        texture.setDefaultBufferSize(previewSize.width, previewSize.height)
                        main.post {
                            if (!closed.get() && surfaceGen.get() == gen && view.surfaceTexture === texture) {
                                view.configure(previewSize, sensorOrientation)
                            }
                        }
                        val surface = Surface(texture); preview = surface
                        val imageReader = ImageReader.newInstance(scanSize.width, scanSize.height, ImageFormat.YUV_420_888, 2)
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
    Box(Modifier.fillMaxWidth().aspectRatio(4f / 3f).clip(cardShape())) {
        AndroidView(modifier = Modifier.matchParentSize(), factory = { ctx ->
            QrTextureView(ctx).apply {
                surfaceTextureListener = object : TextureView.SurfaceTextureListener {
                    override fun onSurfaceTextureAvailable(surface: SurfaceTexture, width: Int, height: Int) {
                        scanner.start(this@apply, surface)
                    }

                    override fun onSurfaceTextureSizeChanged(surface: SurfaceTexture, width: Int, height: Int) {
                        updatePreviewTransform(force = true)
                    }

                    override fun onSurfaceTextureDestroyed(surface: SurfaceTexture): Boolean {
                        scanner.stopPreview()
                        return true
                    }

                    override fun onSurfaceTextureUpdated(surface: SurfaceTexture) {
                        updatePreviewTransform()
                    }
                }
            }
        })
        val guideColor = MaterialTheme.colorScheme.primaryContainer.copy(alpha = .86f)
        Canvas(Modifier.matchParentSize()) {
            val halfSide = size.minDimension * .33f
            val arm = 18.dp.toPx()
            val stroke = 2.dp.toPx()
            for (x in listOf(-1, 1)) for (y in listOf(-1, 1)) {
                val corner = center + Offset(x * halfSide, y * halfSide)
                drawLine(guideColor, corner, corner - Offset(x * arm, 0f), stroke, StrokeCap.Round)
                drawLine(guideColor, corner, corner - Offset(0f, y * arm), stroke, StrokeCap.Round)
            }
        }
    }
}

private fun preferredQrSize(sizes: Array<Size>): Size =
    sizes.filter { it.width <= 1280 && it.height <= 720 }
        .maxByOrNull { it.width * it.height } ?: sizes.minBy { it.width * it.height }

private class QrTextureView(context: Context) : TextureView(context) {
    private var previewSize: Size? = null
    private var sensorOrientation = 0
    private var previousRotation = -1

    fun configure(size: Size, orientation: Int) {
        previewSize = size
        sensorOrientation = orientation
        updatePreviewTransform(force = true)
    }

    fun updatePreviewTransform(force: Boolean = false) {
        val stream = previewSize ?: return
        val rotation = display?.rotation ?: Surface.ROTATION_0
        if (width == 0 || height == 0 || (!force && previousRotation == rotation)) return
        previousRotation = rotation

        // TextureView already applies the sensor rotation and stretches the frame to its bounds.
        val sensorQuarterTurn = sensorOrientation % 180 != 0
        val naturalWidth = if (sensorQuarterTurn) stream.height else stream.width
        val naturalHeight = if (sensorQuarterTurn) stream.width else stream.height
        val displayQuarterTurn = rotation == Surface.ROTATION_90 || rotation == Surface.ROTATION_270
        val rotatedWidth = if (displayQuarterTurn) naturalHeight else naturalWidth
        val rotatedHeight = if (displayQuarterTurn) naturalWidth else naturalHeight
        val cropScale = maxOf(width.toFloat() / rotatedWidth, height.toFloat() / rotatedHeight)
        val centerX = width / 2f
        val centerY = height / 2f
        setTransform(Matrix().apply {
            setScale(naturalWidth * cropScale / width, naturalHeight * cropScale / height, centerX, centerY)
            postRotate(-rotation * 90f, centerX, centerY)
        })
    }
}
