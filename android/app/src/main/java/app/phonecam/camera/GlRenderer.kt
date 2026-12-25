package app.phonecam.camera

import android.graphics.SurfaceTexture
import android.opengl.EGL14
import android.opengl.EGLConfig
import android.opengl.EGLContext
import android.opengl.EGLDisplay
import android.opengl.EGLExt
import android.opengl.EGLSurface
import android.opengl.GLES11Ext
import android.opengl.GLES20
import android.opengl.Matrix
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.util.Log
import android.view.Surface
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.CountDownLatch

/**
 * Камера отдаёт кадры в текстуру, а отсюда они рисуются в кодер и в превью с нужным поворотом и зеркалом.
 * Матрица SurfaceTexture уже приводит кадр к вертикальному положению телефона, у фронтальной камеры — с отражением.
 */
class GlRenderer {
    /** [rotation] — поворот телефона по часовой стрелке, градусы. */
    private class Target(val surface: EGLSurface, val width: Int, val height: Int, val rotation: Int, val mirror: Boolean,
        val viewport: IntArray)

    private val thread = HandlerThread("gl").apply { start() }
    private val handler = Handler(thread.looper)
    private var display: EGLDisplay = EGL14.EGL_NO_DISPLAY
    private var context: EGLContext = EGL14.EGL_NO_CONTEXT
    private var config: EGLConfig? = null
    private var idle: EGLSurface = EGL14.EGL_NO_SURFACE
    private var program = 0
    private var texture = 0
    private var matrixLocation = 0
    private lateinit var surfaceTexture: SurfaceTexture
    private var encoder: Target? = null
    private var preview: Target? = null
    private var front = false
    private val cameraMatrix = FloatArray(16)

    /** Сюда камера пишет кадры. */
    lateinit var input: Surface
        private set

    /** Часы камеры → elapsedRealtime, нс. */
    @Volatile var timestampOffsetNs = 0L

    /** От съёмки до получения кадра приложением, мс, сглажено. */
    @Volatile var cameraMs = 0.0
        private set
    /** Сколько кадров прислала камера, вместе с лишними. */
    @Volatile var received = 0L
        private set
    @Volatile private var fastestMs = Double.MAX_VALUE
    @Volatile private var slowestMs = 0.0
    private var frameIntervalNs = 0L
    private var drawnNs = 0L

    /** Самый быстрый и самый медленный кадр с прошлого вызова: большой разброс значит, что камера отдаёт кадры пачками. */
    fun takeSpread(): Pair<Double, Double> = (minOf(fastestMs, slowestMs) to slowestMs).also {
        fastestMs = Double.MAX_VALUE
        slowestMs = 0.0
    }

    init {
        val ready = CountDownLatch(1)
        var failure: RuntimeException? = null
        handler.post {
            try {
                setup()
            } catch (e: RuntimeException) {
                failure = e
            }
            ready.countDown()
        }
        ready.await()
        failure?.let { throw it }
    }

    /** [maxFps] — лишние кадры скоростной съёмки дальше не идут; 0 — идут все. */
    fun configureInput(width: Int, height: Int, isFront: Boolean, maxFps: Int) = run {
        surfaceTexture.setDefaultBufferSize(width, height)
        frameIntervalNs = if (maxFps > 0) 1_000_000_000L / maxFps else 0
        drawnNs = 0
        cameraMs = 0.0
        front = isFront
    }

    fun setEncoder(surface: Surface?, width: Int, height: Int, rotation: Int, mirror: Boolean) = run {
        encoder = replace(encoder, surface) { Target(it, width, height, rotation, mirror, intArrayOf(0, 0, width, height)) }
    }

    /** [imageWidth]×[imageHeight] — пропорции картинки: она вписывается в превью с полями. */
    fun setPreview(surface: Surface?, width: Int, height: Int, imageWidth: Int, imageHeight: Int, rotation: Int, mirror: Boolean) = run {
        preview = replace(preview, surface) {
            val scale = minOf(width.toFloat() / imageWidth, height.toFloat() / imageHeight)
            val w = (imageWidth * scale).toInt()
            val h = (imageHeight * scale).toInt()
            Target(it, width, height, rotation, mirror, intArrayOf((width - w) / 2, (height - h) / 2, w, h))
        }
    }

    fun release() {
        run {
            replace(encoder, null) { error("не вызывается") }
            replace(preview, null) { error("не вызывается") }
            encoder = null
            preview = null
            input.release()
            surfaceTexture.release()
            EGL14.eglMakeCurrent(display, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT)
            EGL14.eglDestroySurface(display, idle)
            EGL14.eglDestroyContext(display, context)
            EGL14.eglTerminate(display)
        }
        thread.quitSafely()
    }

    /** Выполняет на потоке GL и ждёт: после возврата старую поверхность можно освобождать. */
    private fun run(action: () -> Unit) {
        val done = CountDownLatch(1)
        val posted = handler.post {
            try {
                action()
            } catch (e: RuntimeException) {
                Log.e("PhoneCam", "GL", e)
            } finally {
                done.countDown()
            }
        }
        if (posted) done.await()
    }

    private fun replace(old: Target?, surface: Surface?, create: (EGLSurface) -> Target): Target? {
        if (old != null) {
            EGL14.eglMakeCurrent(display, idle, idle, context)
            EGL14.eglDestroySurface(display, old.surface)
        }
        if (surface == null || !surface.isValid) return null
        val created = EGL14.eglCreateWindowSurface(display, config, surface, intArrayOf(EGL14.EGL_NONE), 0)
        if (created == null || created == EGL14.EGL_NO_SURFACE) {
            Log.e("PhoneCam", "eglCreateWindowSurface: ${EGL14.eglGetError()}")
            return null
        }
        return create(created)
    }

    private fun setup() {
        display = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY)
        val version = IntArray(2)
        check(EGL14.eglInitialize(display, version, 0, version, 1)) { "eglInitialize" }
        val attributes = intArrayOf(
            EGL14.EGL_RED_SIZE, 8, EGL14.EGL_GREEN_SIZE, 8, EGL14.EGL_BLUE_SIZE, 8, EGL14.EGL_ALPHA_SIZE, 8,
            EGL14.EGL_RENDERABLE_TYPE, EGL14.EGL_OPENGL_ES2_BIT,
            EGL14.EGL_SURFACE_TYPE, EGL14.EGL_WINDOW_BIT or EGL14.EGL_PBUFFER_BIT,
            EGLExt.EGL_RECORDABLE_ANDROID, 1, EGL14.EGL_NONE)
        val configs = arrayOfNulls<EGLConfig>(1)
        val count = IntArray(1)
        check(EGL14.eglChooseConfig(display, attributes, 0, configs, 0, 1, count, 0) && count[0] > 0) { "eglChooseConfig" }
        config = configs[0]
        context = EGL14.eglCreateContext(display, config, EGL14.EGL_NO_CONTEXT,
            intArrayOf(EGL14.EGL_CONTEXT_CLIENT_VERSION, 2, EGL14.EGL_NONE), 0)
        idle = EGL14.eglCreatePbufferSurface(display, config, intArrayOf(EGL14.EGL_WIDTH, 1, EGL14.EGL_HEIGHT, 1, EGL14.EGL_NONE), 0)
        check(EGL14.eglMakeCurrent(display, idle, idle, context)) { "eglMakeCurrent" }

        program = GLES20.glCreateProgram().also { p ->
            GLES20.glAttachShader(p, shader(GLES20.GL_VERTEX_SHADER, VERTEX))
            GLES20.glAttachShader(p, shader(GLES20.GL_FRAGMENT_SHADER, FRAGMENT))
            GLES20.glBindAttribLocation(p, 0, "aPosition") // действует только до сборки программы
            GLES20.glLinkProgram(p)
            val status = IntArray(1)
            GLES20.glGetProgramiv(p, GLES20.GL_LINK_STATUS, status, 0)
            check(status[0] != 0) { GLES20.glGetProgramInfoLog(p) }
        }
        matrixLocation = GLES20.glGetUniformLocation(program, "uTexture")
        val names = IntArray(1)
        GLES20.glGenTextures(1, names, 0)
        texture = names[0]
        GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, texture)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MIN_FILTER, GLES20.GL_LINEAR)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MAG_FILTER, GLES20.GL_LINEAR)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_S, GLES20.GL_CLAMP_TO_EDGE)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_T, GLES20.GL_CLAMP_TO_EDGE)

        surfaceTexture = SurfaceTexture(texture)
        surfaceTexture.setOnFrameAvailableListener({ drawFrame() }, handler)
        input = Surface(surfaceTexture)
    }

    private fun shader(type: Int, source: String): Int = GLES20.glCreateShader(type).also { s ->
        GLES20.glShaderSource(s, source)
        GLES20.glCompileShader(s)
        val status = IntArray(1)
        GLES20.glGetShaderiv(s, GLES20.GL_COMPILE_STATUS, status, 0)
        check(status[0] != 0) { GLES20.glGetShaderInfoLog(s) }
    }

    private fun drawFrame() {
        EGL14.eglMakeCurrent(display, idle, idle, context)
        surfaceTexture.updateTexImage()
        surfaceTexture.getTransformMatrix(cameraMatrix)
        received++
        val age = (SystemClock.elapsedRealtimeNanos() - surfaceTexture.timestamp - timestampOffsetNs) / 1e6
        fastestMs = minOf(fastestMs, age)
        slowestMs = maxOf(slowestMs, age)
        if (!isDue(surfaceTexture.timestamp, drawnNs, frameIntervalNs)) return
        drawnNs = surfaceTexture.timestamp
        cameraMs += (age - cameraMs) * if (cameraMs == 0.0) 1.0 else 0.1
        encoder?.let {
            if (!draw(it, surfaceTexture.timestamp + timestampOffsetNs)) encoder = null
        }
        preview?.let {
            if (!draw(it, null)) preview = null
        }
    }

    private fun draw(target: Target, timestampNs: Long?): Boolean {
        if (!EGL14.eglMakeCurrent(display, target.surface, target.surface, context)) return false
        if (timestampNs == null) EGL14.eglSwapInterval(display, 0) // превью не должно тормозить кодер
        GLES20.glViewport(0, 0, target.width, target.height)
        GLES20.glClearColor(0f, 0f, 0f, 1f)
        GLES20.glClear(GLES20.GL_COLOR_BUFFER_BIT)
        val v = target.viewport
        GLES20.glViewport(v[0], v[1], v[2], v[3])
        GLES20.glUseProgram(program)
        GLES20.glActiveTexture(GLES20.GL_TEXTURE0)
        GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, texture)
        GLES20.glUniformMatrix4fv(matrixLocation, 1, false, textureMatrix(cameraMatrix, target.rotation, target.mirror, front), 0)
        GLES20.glEnableVertexAttribArray(0)
        GLES20.glVertexAttribPointer(0, 2, GLES20.GL_FLOAT, false, 0, QUAD)
        GLES20.glDrawArrays(GLES20.GL_TRIANGLE_STRIP, 0, 4)
        timestampNs?.let { EGLExt.eglPresentationTimeANDROID(display, target.surface, it) }
        return EGL14.eglSwapBuffers(display, target.surface)
    }

    companion object {
        private const val VERTEX = """
            attribute vec2 aPosition;
            uniform mat4 uTexture;
            varying vec2 vTexture;
            void main() {
                gl_Position = vec4(aPosition, 0.0, 1.0);
                vTexture = (uTexture * vec4(aPosition * 0.5 + 0.5, 0.0, 1.0)).xy;
            }"""
        private const val FRAGMENT = """
            #extension GL_OES_EGL_image_external : require
            precision mediump float;
            uniform samplerExternalOES sTexture;
            varying vec2 vTexture;
            void main() { gl_FragColor = texture2D(sTexture, vTexture); }"""

        /** Пора ли рисовать кадр. Запас в 1/8 — на неровные метки времени камеры. */
        fun isDue(timestampNs: Long, drawnNs: Long, intervalNs: Long) = timestampNs < drawnNs || timestampNs - drawnNs >= intervalNs * 7 / 8

        private val QUAD = ByteBuffer.allocateDirect(32).order(ByteOrder.nativeOrder()).asFloatBuffer().apply {
            put(floatArrayOf(-1f, -1f, 1f, -1f, -1f, 1f, 1f, 1f))
            position(0)
        }

        /**
         * Точка выхода → точка текстуры. Картинка задней камеры доворачивается по часовой стрелке на поворот телефона,
         * фронтальной — против, после отмены её собственного отражения.
         */
        fun textureMatrix(camera: FloatArray, rotation: Int, mirror: Boolean, front: Boolean): FloatArray {
            val m = FloatArray(16)
            Matrix.setIdentityM(m, 0)
            Matrix.translateM(m, 0, 0.5f, 0.5f, 0f)
            if (front) Matrix.scaleM(m, 0, -1f, 1f, 1f)
            Matrix.rotateM(m, 0, (if (front) -rotation else rotation).toFloat(), 0f, 0f, 1f)
            if (mirror) Matrix.scaleM(m, 0, -1f, 1f, 1f)
            Matrix.translateM(m, 0, -0.5f, -0.5f, 0f)
            return FloatArray(16).also { Matrix.multiplyMM(it, 0, camera, 0, m, 0) }
        }
    }
}
