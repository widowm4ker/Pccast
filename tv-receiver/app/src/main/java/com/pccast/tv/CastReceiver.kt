package com.pccast.tv

import android.content.Context
import org.json.JSONObject
import java.io.BufferedReader
import java.io.Closeable
import java.io.IOException
import java.io.InputStreamReader
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketAddress
import java.security.SecureRandom
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.concurrent.thread

fun closeQuietly(c: Closeable?) {
    try {
        c?.close()
    } catch (ignored: Exception) {
    }
}

/** Одна сессия трансляции: управляющее соединение с ПК + сокет, на который ПК присылает MPEG-TS. */
class CastSession(
    val pcName: String,
    private val streamServer: ServerSocket,
    private val control: Socket,
) {
    private val closed = AtomicBoolean(false)
    private val accepted = AtomicBoolean(false)

    @Volatile
    private var stream: Socket? = null

    /** Ждёт, пока ПК (ffmpeg) подключится к потоковому порту. Вызывается один раз из загрузчика плеера. */
    fun accept(): Socket {
        if (!accepted.compareAndSet(false, true)) throw IOException("Поток уже был принят")
        val s = streamServer.accept()
        s.tcpNoDelay = true
        s.soTimeout = 10_000
        stream = s
        if (closed.get()) {
            closeQuietly(s)
            throw IOException("Сессия закрыта")
        }
        closeQuietly(streamServer)
        return s
    }

    /** true, если именно этот вызов закрыл сессию. */
    fun close(): Boolean {
        if (!closed.compareAndSet(false, true)) return false
        closeQuietly(streamServer)
        closeQuietly(stream)
        closeQuietly(control)
        return true
    }
}

/**
 * Принимает ПК в локальной сети:
 *  - UDP 48899: отвечает на широковещательный поиск;
 *  - TCP 48900: управляющее соединение (PIN, запуск/остановка сессии);
 *  - для каждой сессии открывает отдельный порт, на который ПК присылает видео.
 */
class CastReceiver(
    context: Context,
    private val deviceName: String,
    private val listener: Listener,
) {
    interface Listener {
        fun onSessionStarted(session: CastSession)
        fun onSessionEnded(session: CastSession)
        fun onPinChanged(pin: String)
    }

    companion object {
        const val DISCOVERY_PORT = 48899
        const val CONTROL_PORT = 48900
        private const val MAX_PIN_FAILS = 5
    }

    private val prefs = context.getSharedPreferences("trusted_pcs", Context.MODE_PRIVATE)
    private val random = SecureRandom()

    @Volatile
    var pin: String = newPin()
        private set

    @Volatile private var running = false
    @Volatile private var udp: DatagramSocket? = null
    @Volatile private var controlServer: ServerSocket? = null
    @Volatile private var current: CastSession? = null
    @Volatile private var pinFails = 0
    private val lock = Any()

    private fun newPin(): String = String.format("%04d", random.nextInt(10000))

    fun start() {
        running = true
        thread(name = "pccast-discovery", isDaemon = true) { discoveryLoop() }
        thread(name = "pccast-control", isDaemon = true) { controlLoop() }
    }

    fun stop() {
        running = false
        closeQuietly(udp)
        closeQuietly(controlServer)
        synchronized(lock) {
            current?.close()
            current = null
        }
    }

    /** Завершает сессию по инициативе ТВ (ошибка, кнопка «Назад»). */
    fun endSession(s: CastSession) {
        s.close()
        synchronized(lock) { if (current === s) current = null }
    }

    private fun discoveryLoop() {
        val socket = try {
            DatagramSocket(null as SocketAddress?).apply {
                reuseAddress = true
                broadcast = true
                bind(InetSocketAddress(DISCOVERY_PORT))
            }
        } catch (e: Exception) {
            return
        }
        udp = socket
        val buf = ByteArray(256)
        while (running) {
            val packet = DatagramPacket(buf, buf.size)
            try {
                socket.receive(packet)
            } catch (e: IOException) {
                break
            }
            val text = String(packet.data, 0, packet.length, Charsets.UTF_8).trim()
            if (text != "PCCAST_DISCOVER") continue
            val reply = JSONObject()
                .put("app", "pccast")
                .put("name", deviceName)
                .put("port", CONTROL_PORT)
                .toString()
                .toByteArray(Charsets.UTF_8)
            try {
                socket.send(DatagramPacket(reply, reply.size, packet.address, packet.port))
            } catch (ignored: IOException) {
            }
        }
        closeQuietly(socket)
    }

    private fun controlLoop() {
        val server = try {
            ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress(CONTROL_PORT))
            }
        } catch (e: Exception) {
            return
        }
        controlServer = server
        while (running) {
            val client = try {
                server.accept()
            } catch (e: IOException) {
                break
            }
            thread(name = "pccast-client", isDaemon = true) { handleClient(client) }
        }
        closeQuietly(server)
    }

    private fun handleClient(client: Socket) {
        var session: CastSession? = null
        try {
            client.soTimeout = 5000
            client.tcpNoDelay = true
            val reader = BufferedReader(InputStreamReader(client.getInputStream(), Charsets.UTF_8))
            val out = client.getOutputStream()
            val line = reader.readLine() ?: return
            val req = JSONObject(line)
            if (req.optString("cmd") != "start") {
                reply(out, false, "bad_request")
                return
            }
            val id = req.optString("id")
            val pcName = req.optString("name").ifBlank { "ПК" }
            val trusted = id.isNotEmpty() && prefs.getBoolean("t_$id", false)
            if (!trusted && req.optString("pin") != pin) {
                pinFails++
                if (pinFails >= MAX_PIN_FAILS) {
                    pinFails = 0
                    pin = newPin()
                    listener.onPinChanged(pin)
                }
                reply(out, false, "pin")
                return
            }
            pinFails = 0
            if (id.isNotEmpty()) prefs.edit().putBoolean("t_$id", true).apply()

            val server = ServerSocket().apply {
                reuseAddress = true
                soTimeout = 30_000
                bind(InetSocketAddress(0))
            }
            val s = CastSession(pcName, server, client)
            synchronized(lock) {
                current?.close()
                current = s
            }
            session = s
            reply(out, true, port = server.localPort)
            client.soTimeout = 0
            listener.onSessionStarted(s)

            // Ждём, пока ПК не закроет управляющее соединение.
            val input = client.getInputStream()
            while (input.read() >= 0) {
                // данные не ожидаются
            }
        } catch (ignored: Exception) {
        } finally {
            val s = session
            if (s != null) {
                synchronized(lock) { if (current === s) current = null }
                if (s.close()) listener.onSessionEnded(s)
            }
            closeQuietly(client)
        }
    }

    private fun reply(out: OutputStream, ok: Boolean, error: String? = null, port: Int = 0) {
        val o = JSONObject().put("ok", ok)
        if (error != null) o.put("error", error)
        if (ok) o.put("port", port)
        out.write((o.toString() + "\n").toByteArray(Charsets.UTF_8))
        out.flush()
    }
}
