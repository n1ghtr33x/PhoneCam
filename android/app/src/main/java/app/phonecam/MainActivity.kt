package app.phonecam

import android.Manifest
import android.content.Context
import android.content.Intent
import android.hardware.display.DisplayManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.Surface
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.WindowManager
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.ui.graphics.Color
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import app.phonecam.ui.MainScreen

class MainActivity : ComponentActivity(), SurfaceHolder.Callback, DisplayManager.DisplayListener {
    private lateinit var engine: Engine
    private var surface: Triple<Surface, Int, Int>? = null

    private val permissions = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { engine.permissionsChanged() }
    private val microphone = registerForActivityResult(ActivityResultContracts.RequestPermission()) { engine.microphoneAnswered(it) }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        engine = Engine.get(this)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        setContent {
            val state by engine.state.collectAsStateWithLifecycle()
            LaunchedEffect(state.settings.dimScreen) { dim(state.settings.dimScreen) }
            LaunchedEffect(state.askMicrophone) { if (state.askMicrophone) microphone.launch(Manifest.permission.RECORD_AUDIO) }
            MaterialTheme(colorScheme = darkColorScheme(primary = Color(0xFF9CC8FF), secondary = Color(0xFF9CC8FF))) {
                MainScreen(state, engine, createPreview = ::createPreview, openSystemSettings = ::openSystemSettings)
            }
        }
        val needed = buildList {
            add(Manifest.permission.CAMERA)
            if (Build.VERSION.SDK_INT >= 33) add(Manifest.permission.POST_NOTIFICATIONS)
        }
        if (savedInstanceState == null) permissions.launch(needed.toTypedArray())
    }

    override fun onStart() {
        super.onStart()
        (getSystemService(Context.DISPLAY_SERVICE) as DisplayManager).registerDisplayListener(this, null)
        engine.permissionsChanged() // доступ могли выдать в настройках системы
        engine.setVisible(true)
    }

    override fun onStop() {
        (getSystemService(Context.DISPLAY_SERVICE) as DisplayManager).unregisterDisplayListener(this)
        engine.setVisible(false)
        super.onStop()
    }

    private fun createPreview(context: Context) = SurfaceView(context).also { it.holder.addCallback(this) }

    override fun surfaceCreated(holder: SurfaceHolder) = Unit

    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {
        surface = Triple(holder.surface, width, height)
        updatePreview()
    }

    override fun surfaceDestroyed(holder: SurfaceHolder) {
        surface = null
        updatePreview() // возвращается, когда GL отпустил поверхность
    }

    private fun updatePreview() {
        @Suppress("DEPRECATION") val rotation = windowManager.defaultDisplay.rotation
        val s = surface
        engine.setPreview(s?.first, s?.second ?: 0, s?.third ?: 0, rotation)
    }

    // Переворот на 180° не меняет размеров, и surfaceChanged при нём не приходит.
    override fun onDisplayChanged(displayId: Int) = updatePreview()
    override fun onDisplayAdded(displayId: Int) = Unit
    override fun onDisplayRemoved(displayId: Int) = Unit

    private fun dim(on: Boolean) {
        window.attributes = window.attributes.apply {
            screenBrightness = if (on) 0.01f else WindowManager.LayoutParams.BRIGHTNESS_OVERRIDE_NONE
        }
        WindowCompat.getInsetsController(window, window.decorView).apply {
            systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            if (on) hide(WindowInsetsCompat.Type.systemBars()) else show(WindowInsetsCompat.Type.systemBars())
        }
    }

    private fun openSystemSettings() =
        startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.fromParts("package", packageName, null)))
}
