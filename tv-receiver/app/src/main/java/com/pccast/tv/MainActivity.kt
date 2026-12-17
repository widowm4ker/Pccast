package com.pccast.tv

import android.app.Activity
import android.content.Context
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.View
import android.view.WindowManager
import android.widget.TextView
import androidx.annotation.OptIn
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.DataSource
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import androidx.media3.extractor.DefaultExtractorsFactory
import androidx.media3.ui.PlayerView
import java.net.Inet4Address
import java.net.NetworkInterface
import java.util.Collections

@OptIn(UnstableApi::class)
class MainActivity : Activity(), CastReceiver.Listener {

    private lateinit var playerView: PlayerView
    private lateinit var overlay: View
    private lateinit var pinBlock: View
    private lateinit var statusView: TextView
    private lateinit var pinView: TextView
    private lateinit var nameView: TextView
    private lateinit var addrView: TextView

    private var receiver: CastReceiver? = null
    private var multicastLock: WifiManager.MulticastLock? = null
    private var player: ExoPlayer? = null
    private var session: CastSession? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        setContentView(R.layout.activity_main)
        playerView = findViewById(R.id.playerView)
        overlay = findViewById(R.id.overlay)
        pinBlock = findViewById(R.id.pinBlock)
        statusView = findViewById(R.id.statusView)
        pinView = findViewById(R.id.pinView)
        nameView = findViewById(R.id.nameView)
        addrView = findViewById(R.id.addrView)
    }

    override fun onStart() {
        super.onStart()
        val wifi = applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        multicastLock = wifi?.createMulticastLock("pccast")?.apply {
            setReferenceCounted(false)
            acquire()
        }
        val name = deviceName()
        val r = CastReceiver(applicationContext, name, this)
        receiver = r
        r.start()
        nameView.text = name
        pinView.text = formatPin(r.pin)
        addrView.text = "Адрес ТВ в сети: " + localAddresses()
        showIdle(null)
    }

    override fun onStop() {
        super.onStop()
        stopPlayback(null)
        receiver?.stop()
        receiver = null
        multicastLock?.let { if (it.isHeld) it.release() }
        multicastLock = null
    }

    @Suppress("DEPRECATION")
    override fun onBackPressed() {
        if (session != null) stopPlayback("Отключено") else super.onBackPressed()
    }

    // --- CastReceiver.Listener (вызывается из фоновых потоков) ---

    override fun onSessionStarted(session: CastSession) {
        runOnUiThread { startPlayback(session) }
    }

    override fun onSessionEnded(session: CastSession) {
        runOnUiThread { if (this.session === session) stopPlayback("ПК отключился") }
    }

    override fun onPinChanged(pin: String) {
        runOnUiThread { pinView.text = formatPin(pin) }
    }

    // --- Воспроизведение ---

    private fun startPlayback(s: CastSession) {
        releasePlayer()
        session = s
        statusView.text = "Подключение к «${s.pcName}»…"
        pinBlock.visibility = View.GONE
        overlay.visibility = View.VISIBLE

        val loadControl = DefaultLoadControl.Builder()
            .setBufferDurationsMs(1500, 5000, 700, 1000)
            .build()
        val p = ExoPlayer.Builder(this).setLoadControl(loadControl).build()
        p.addListener(object : Player.Listener {
            override fun onRenderedFirstFrame() {
                overlay.visibility = View.GONE
            }

            override fun onPlaybackStateChanged(playbackState: Int) {
                if (playbackState == Player.STATE_ENDED) stopPlayback("Трансляция завершена")
            }

            override fun onPlayerError(error: PlaybackException) {
                stopPlayback("Ошибка воспроизведения (${error.errorCodeName})")
            }
        })
        playerView.player = p

        val factory = DataSource.Factory { SocketDataSource(s) }
        val source = ProgressiveMediaSource.Factory(factory, DefaultExtractorsFactory())
            .createMediaSource(MediaItem.fromUri("pccast://stream/live.ts"))
        p.setMediaSource(source)
        p.prepare()
        p.playWhenReady = true
        player = p
    }

    private fun stopPlayback(message: String?) {
        releasePlayer()
        val s = session
        session = null
        if (s != null) receiver?.endSession(s)
        showIdle(message)
    }

    private fun releasePlayer() {
        playerView.player = null
        player?.release()
        player = null
    }

    private fun showIdle(message: String?) {
        overlay.visibility = View.VISIBLE
        pinBlock.visibility = View.VISIBLE
        statusView.text = message ?: "Ожидание подключения ПК"
    }

    // --- Вспомогательное ---

    private fun formatPin(pin: String): String = pin.toCharArray().joinToString(" ")

    private fun deviceName(): String =
        Settings.Global.getString(contentResolver, "device_name")?.takeIf { it.isNotBlank() }
            ?: Build.MODEL

    private fun localAddresses(): String {
        val result = mutableListOf<String>()
        try {
            val interfaces = NetworkInterface.getNetworkInterfaces() ?: return "—"
            for (ni in Collections.list(interfaces)) {
                if (!ni.isUp || ni.isLoopback) continue
                for (a in Collections.list(ni.inetAddresses)) {
                    if (a is Inet4Address && !a.isLoopbackAddress) {
                        a.hostAddress?.let { result.add(it) }
                    }
                }
            }
        } catch (ignored: Exception) {
        }
        return if (result.isEmpty()) "—" else result.joinToString(", ")
    }
}
