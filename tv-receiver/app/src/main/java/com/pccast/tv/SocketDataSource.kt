package com.pccast.tv

import android.net.Uri
import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.BaseDataSource
import androidx.media3.datasource.DataSpec
import java.io.IOException
import java.io.InputStream
import java.net.Socket
import java.net.SocketTimeoutException

/** Источник данных для ExoPlayer: читает MPEG-TS из сокета, на который подключился ПК. */
@OptIn(UnstableApi::class)
class SocketDataSource(private val session: CastSession) : BaseDataSource(/* isNetwork= */ true) {

    private var socket: Socket? = null
    private var input: InputStream? = null
    private var uri: Uri? = null
    private var started = false

    override fun open(dataSpec: DataSpec): Long {
        uri = dataSpec.uri
        transferInitializing(dataSpec)
        val s = session.accept()
        socket = s
        input = s.getInputStream()
        started = true
        transferStarted(dataSpec)
        return C.LENGTH_UNSET.toLong()
    }

    override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
        if (length == 0) return 0
        val stream = input ?: throw IOException("Источник не открыт")
        val n = try {
            stream.read(buffer, offset, length)
        } catch (e: SocketTimeoutException) {
            throw IOException("Нет данных от ПК", e)
        }
        if (n < 0) return C.RESULT_END_OF_INPUT
        bytesTransferred(n)
        return n
    }

    override fun getUri(): Uri? = uri

    override fun close() {
        uri = null
        try {
            socket?.close()
        } catch (ignored: IOException) {
        }
        socket = null
        input = null
        if (started) {
            started = false
            transferEnded()
        }
    }
}
