package app.phonecam.ui

import android.content.Context
import android.view.SurfaceView
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.gestures.detectTransformGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Bedtime
import androidx.compose.material.icons.filled.Camera
import androidx.compose.material.icons.filled.ExpandLess
import androidx.compose.material.icons.filled.ExpandMore
import androidx.compose.material.icons.filled.FlashOff
import androidx.compose.material.icons.filled.FlashOn
import androidx.compose.material.icons.filled.Tune
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.FilledTonalIconButton
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Slider
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import app.phonecam.Engine
import app.phonecam.UiState
import app.phonecam.protocol.CameraSettings
import app.phonecam.protocol.CaptureOrientation
import app.phonecam.protocol.Protocol
import app.phonecam.protocol.Resolution
import kotlinx.coroutines.delay
import java.util.Locale
import kotlin.math.roundToInt

private val Panel = Color(0xCC1B1D22)

@Composable
fun MainScreen(state: UiState, engine: Engine, createPreview: (Context) -> SurfaceView, openSystemSettings: () -> Unit) {
    var showSettings by remember { mutableStateOf(false) }
    val latest by rememberUpdatedState(state)

    Box(Modifier.fillMaxSize().background(Color.Black)) {
        if (state.cameraGranted) {
            AndroidView(
                factory = createPreview,
                modifier = Modifier.fillMaxSize()
                    .pointerInput(Unit) {
                        detectTapGestures { tap ->
                            imagePoint(tap.x, tap.y, size.width, size.height, latest)?.let { (x, y) -> engine.focusPreview(x, y) }
                        }
                    }
                    .pointerInput(Unit) {
                        detectTransformGestures { _, _, zoom, _ ->
                            if (zoom != 1f) engine.changeSettings { it.copy(zoom = it.zoom * zoom) }
                        }
                    })
        } else {
            NoCamera(openSystemSettings)
        }

        Column(Modifier.fillMaxSize().safeDrawingPadding().padding(16.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            StatusPanel(state)
            if (state.status.camera == "interrupted") {
                Text("Камеру заняло другое приложение. Видео вернётся само.", color = Color.White,
                    modifier = Modifier.background(Panel, RoundedCornerShape(12.dp)).padding(12.dp))
            }
            Spacer(Modifier.weight(1f))
            if (state.cameraGranted) Controls(state, engine) { showSettings = true }
        }

        if (state.settings.dimScreen) DimOverlay { engine.changeSettings { it.copy(dimScreen = false) } }
    }

    if (showSettings) SettingsSheet(state, engine) { showSettings = false }
    state.pending?.let { client ->
        AlertDialog(
            onDismissRequest = { engine.resolvePending(client, false) },
            title = { Text("Подключить компьютер?") },
            text = { Text("«${client.name}» хочет получать видео с этого телефона. Телефон запомнит выбор.") },
            confirmButton = { TextButton({ engine.resolvePending(client, true) }) { Text("Разрешить") } },
            dismissButton = { TextButton({ engine.resolvePending(client, false) }) { Text("Отклонить") } })
    }
}

/** Точка экрана → точка картинки, которая вписана в превью с полями. null — коснулись поля. */
private fun imagePoint(x: Float, y: Float, width: Int, height: Int, state: UiState): Pair<Float, Float>? {
    val r = state.settings.resolution
    val (iw, ih) = if (width > height) r.width to r.height else r.height to r.width
    val scale = minOf(width.toFloat() / iw, height.toFloat() / ih)
    val u = (x - (width - iw * scale) / 2) / (iw * scale)
    val v = (y - (height - ih * scale) / 2) / (ih * scale)
    return if (u in 0f..1f && v in 0f..1f) u to v else null
}

@Composable
private fun NoCamera(openSystemSettings: () -> Unit) {
    Column(Modifier.fillMaxSize().padding(32.dp), Arrangement.Center, Alignment.CenterHorizontally) {
        Text("Нужен доступ к камере", color = Color.White, style = MaterialTheme.typography.titleLarge)
        Text("Без него телефон не сможет стать веб-камерой.", color = Color.LightGray, textAlign = TextAlign.Center,
            modifier = Modifier.padding(vertical = 12.dp))
        Button(openSystemSettings) { Text("Открыть настройки") }
    }
}

@Composable
private fun StatusPanel(state: UiState) {
    val client = state.client
    Row(Modifier.fillMaxWidth().background(Panel, RoundedCornerShape(16.dp)).padding(14.dp), verticalAlignment = Alignment.CenterVertically) {
        Box(Modifier.size(10.dp).background(when {
            state.serverError != null -> Color(0xFFFF6B6B)
            client != null -> Color(0xFF4CD471)
            else -> Color(0xFFFFB84D)
        }, CircleShape))
        Column(Modifier.weight(1f).padding(horizontal = 12.dp)) {
            Text(state.serverError ?: client?.let { "${if (it.isUsb) "USB" else "Wi-Fi"}: ${it.name}" } ?: "Ожидание компьютера",
                color = Color.White, style = MaterialTheme.typography.titleSmall)
            Text(state.address?.let { "$it:${Protocol.PORT}" } ?: "Нет Wi-Fi, доступно подключение по USB",
                color = Color.LightGray, style = MaterialTheme.typography.bodySmall)
        }
        Text("${state.capture.title} · ${state.settings.fps} к/с", color = Color.White, style = MaterialTheme.typography.bodySmall)
    }
}

@Composable
private fun Controls(state: UiState, engine: Engine, openSettings: () -> Unit) {
    var lensMenu by remember { mutableStateOf(false) }
    Row(Modifier.fillMaxWidth(), Arrangement.spacedBy(10.dp), Alignment.CenterVertically) {
        Box {
            FilledTonalButton({ lensMenu = true }) {
                Icon(Icons.Default.Camera, null, Modifier.size(18.dp))
                Text(String.format(Locale.getDefault(), "  %s · %.1f×", state.settings.lens.title, state.settings.zoom))
            }
            DropdownMenu(lensMenu, { lensMenu = false }) {
                state.lenses.forEach { item ->
                    DropdownMenuItem({ Text(item.lens.title) }, {
                        lensMenu = false
                        engine.changeSettings { it.copy(lens = item.lens) }
                    })
                }
            }
        }
        Spacer(Modifier.weight(1f))
        if (state.lens?.hasTorch == true) {
            val on = state.settings.torch > 0
            RoundButton(if (on) Icons.Default.FlashOn else Icons.Default.FlashOff, "Фонарик") {
                engine.changeSettings { it.copy(torch = if (on) 0.0 else 1.0) }
            }
        }
        RoundButton(Icons.Default.Bedtime, "Погасить экран") { engine.changeSettings { it.copy(dimScreen = true) } }
        RoundButton(Icons.Default.Tune, "Настройки", openSettings)
    }
}

@Composable
private fun RoundButton(icon: ImageVector, label: String, onClick: () -> Unit) =
    FilledTonalIconButton(onClick, Modifier.size(48.dp)) { Icon(icon, label) }

@Composable
private fun DimOverlay(wake: () -> Unit) {
    Box(Modifier.fillMaxSize().background(Color.Black).pointerInput(Unit) { detectTapGestures { wake() } }, Alignment.Center) {
        Text("Коснитесь, чтобы включить экран.\nЭкран можно и выключить кнопкой: видео продолжит идти.",
            color = Color(0xFF404040), textAlign = TextAlign.Center)
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun SettingsSheet(state: UiState, engine: Engine, close: () -> Unit) {
    val s = state.settings
    val lens = state.lens
    val change: ((CameraSettings) -> CameraSettings) -> Unit = engine::changeSettings
    ModalBottomSheet(close, sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)) {
        Column(Modifier.verticalScroll(rememberScrollState()).padding(horizontal = 20.dp).padding(bottom = 32.dp)) {
            Title("Съёмка")
            Choice("Объектив", state.lenses.map { it.lens }, s.lens, { it.title }) { v -> change { it.copy(lens = v) } }
            // Скоростной режим снимает только в 720p, поэтому выбирать нечего.
            Choice("Разрешение", if (state.highSpeed) listOf(state.capture) else lens?.formats.orEmpty().map { it.resolution },
                if (state.highSpeed) state.capture else s.resolution, { it.title }) { v -> change { it.copy(resolution = v) } }
            val maxFps = lens?.formats?.firstOrNull { it.resolution == s.resolution }?.maxFps ?: 30
            Choice("Кадров в секунду", if (maxFps >= 60) listOf(30, 60) else listOf(30), s.fps, { "$it" }) { v -> change { it.copy(fps = v) } }
            if (engine.canHighSpeed(s.lens)) {
                Toggle("Скоростной 720p", state.highSpeed, "Меньше задержка, но картинка темнее и менее чёткая, а телефон греется сильнее", engine::setHighSpeed)
            }
            if (state.highSpeedFailed) Text("Телефон не включил скоростной режим, съёмка идёт как обычно.", color = MaterialTheme.colorScheme.error)
            Choice("Ориентация", CaptureOrientation.entries, s.orientation, { it.title }) { v -> change { it.copy(orientation = v) } }
            Toggle("Зеркально", s.mirror) { v -> change { it.copy(mirror = v) } }
            Toggle("Передавать микрофон", s.audio) { v -> change { it.copy(audio = v) } }

            Title("Изображение")
            Value("Зум", String.format(Locale.getDefault(), "%.1f×", s.zoom), s.zoom.toFloat(), 1f..maxOf(lens?.maxZoom?.toFloat() ?: 1f, 1.1f)) { v -> change { it.copy(zoom = v.toDouble()) } }
            if (lens != null && lens.maxExposureBias > lens.minExposureBias) {
                Value("Экспозиция", String.format(Locale.getDefault(), "%+.1f EV", s.exposureBias), s.exposureBias.toFloat(),
                    lens.minExposureBias.toFloat()..lens.maxExposureBias.toFloat()) { v -> change { it.copy(exposureBias = v.toDouble()) } }
            }

            Title("Подключение")
            OutlinedTextField(state.deviceName, { engine.rename(it.take(40)) }, Modifier.fillMaxWidth(), label = { Text("Имя телефона") }, singleLine = true)
            Text("Адрес: ${state.address ?: "нет Wi-Fi"}, порт ${Protocol.PORT}", Modifier.padding(vertical = 12.dp))

            Spacer(Modifier.height(12.dp))
            More("Дополнительно") {
                Value("Битрейт", "${s.bitrateKbps / 1000} Мбит/с", s.bitrateKbps / 1000f, 1f..50f) { v -> change { it.copy(bitrateKbps = v.roundToInt() * 1000) } }
                Choice("Ключевой кадр", listOf(1, 2), s.keyframeInterval, { "раз в $it с" }) { v -> change { it.copy(keyframeInterval = v) } }
                lens?.stabilization?.takeIf { it.size > 1 }?.let { modes ->
                    Choice("Стабилизация", modes, s.stabilization, { it.title }) { v -> change { it.copy(stabilization = v) } }
                }
                Toggle("Зафиксировать экспозицию", s.aeLock) { v -> change { it.copy(aeLock = v) } }
                Toggle("Зафиксировать фокус", s.afLock) { v -> change { it.copy(afLock = v) } }
                Toggle("Зафиксировать баланс белого", s.wbLock) { v -> change { it.copy(wbLock = v) } }
                Action("Забыть разрешённые компьютеры") { engine.forgetComputers() }

                Title("Диагностика")
                val timings by produceState("") {
                    while (true) {
                        value = engine.timings()
                        delay(1000)
                    }
                }
                Text("Задержка в телефоне: $timings", Modifier.padding(vertical = 4.dp))
                var modes by remember { mutableStateOf<String?>(null) }
                Action("Режимы камеры") { modes = engine.cameraModes() }
                if (lens?.formats?.any { it.resolution == Resolution.HD1080 && it.maxFps < 60 } == true)
                    Action("Проверить 1080p 60 к/с", engine::probeFullHd60)
                state.probe?.let { Text(it) }
                modes?.let { CameraModes(it) { modes = null } }
            }
        }
    }
}

@Composable
private fun CameraModes(text: String, close: () -> Unit) {
    val clipboard = LocalClipboardManager.current
    AlertDialog(close,
        title = { Text("Режимы камеры") },
        text = { Text(text, Modifier.verticalScroll(rememberScrollState()), style = MaterialTheme.typography.bodySmall) },
        confirmButton = { TextButton({ clipboard.setText(AnnotatedString(text)) }) { Text("Скопировать") } },
        dismissButton = { TextButton(close) { Text("Закрыть") } })
}

@Composable
private fun Title(text: String) = Text(text, Modifier.padding(top = 20.dp, bottom = 4.dp), color = MaterialTheme.colorScheme.primary,
    style = MaterialTheme.typography.titleMedium)

/** Редкие настройки, свёрнутые до одной строки. */
@Composable
private fun More(label: String, content: @Composable () -> Unit) {
    var open by rememberSaveable { mutableStateOf(false) }
    Row(Modifier.fillMaxWidth().heightIn(min = 52.dp).clickable(role = Role.Button) { open = !open }
        .semantics { stateDescription = if (open) "Развёрнуто" else "Свёрнуто" }, verticalAlignment = Alignment.CenterVertically) {
        Text(label, Modifier.weight(1f), color = MaterialTheme.colorScheme.primary, style = MaterialTheme.typography.titleMedium)
        Icon(if (open) Icons.Default.ExpandLess else Icons.Default.ExpandMore, null)
    }
    if (open) content()
}

/** Кнопка вровень с подписями настроек. */
@Composable
private fun Action(label: String, onClick: () -> Unit) =
    TextButton(onClick, contentPadding = PaddingValues(0.dp)) { Text(label) }

/** Переключается касанием в любом месте строки. */
@Composable
private fun Toggle(label: String, value: Boolean, hint: String? = null, onChange: (Boolean) -> Unit) {
    Row(Modifier.fillMaxWidth().heightIn(min = 52.dp).toggleable(value, role = Role.Switch, onValueChange = onChange), verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f).padding(end = 12.dp)) {
            Text(label)
            if (hint != null) Text(hint, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        Switch(value, null)
    }
}

@Composable
private fun Value(label: String, text: String, value: Float, range: ClosedFloatingPointRange<Float>, onChange: (Float) -> Unit) {
    Column(Modifier.padding(vertical = 4.dp)) {
        Row {
            Text(label, Modifier.weight(1f))
            Text(text, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        Slider(value.coerceIn(range.start, range.endInclusive), onChange, Modifier.semantics { contentDescription = label }, valueRange = range)
    }
}

@Composable
private fun <T> Choice(label: String, options: List<T>, selected: T, title: (T) -> String, onSelect: (T) -> Unit) {
    var open by remember { mutableStateOf(false) }
    Row(Modifier.fillMaxWidth().height(52.dp), verticalAlignment = Alignment.CenterVertically) {
        Text(label, Modifier.weight(1f))
        // Когда вариант один, выбирать нечего: просто показываем его.
        if (options.size < 2) Text(title(selected), Modifier.padding(horizontal = 14.dp), color = MaterialTheme.colorScheme.onSurfaceVariant)
        else Box {
            Surface({ open = true }, shape = RoundedCornerShape(10.dp), tonalElevation = 6.dp) {
                Text(title(selected), Modifier.padding(horizontal = 14.dp, vertical = 9.dp))
            }
            DropdownMenu(open, { open = false }) {
                options.forEach { option ->
                    DropdownMenuItem({ Text(title(option)) }, {
                        open = false
                        onSelect(option)
                    })
                }
            }
        }
    }
}
