package com.suitius.dlnacast.service

import kotlin.math.roundToInt

/**
 * The volume shown by a MiPlay group is the maximum confirmed receiver volume.
 * Keep this policy independent from Android and from the socket implementation so
 * both the service and its tests use the same absolute per-receiver targets.
 */
object ReceiverVolumeMath {
    fun groupMax(confirmedVolumes: Iterable<Int?>): Int? = confirmedVolumes
        .filterNotNull()
        .filter { it in 0..100 }
        .maxOrNull()

    fun scaleGroup(
        requestedVolume: Int,
        confirmedVolumes: Map<String, Int?>,
    ): Map<String, Int> {
        require(requestedVolume in 0..100) { "音量必须在 0 到 100 之间" }
        val known = confirmedVolumes
            .filterValues { it != null && it in 0..100 }
            .mapValues { (_, value) -> value!! }
        val oldMax = groupMax(known.values) ?: return emptyMap()
        return known.mapValues { (_, oldVolume) ->
            if (oldMax == 0) {
                requestedVolume
            } else {
                (oldVolume * requestedVolume.toDouble() / oldMax)
                    .roundToInt()
                    .coerceIn(0, 100)
            }
        }
    }
}

data class ReceiverVolumeDispatch(
    val sessionId: String,
    val rendererId: String,
    val volume: Int,
    val generation: Long,
)

data class ReceiverVolumeSnapshot(
    val rendererId: String,
    val rendererHost: String,
    val connected: Boolean,
    val confirmedVolume: Int?,
    val pendingVolume: Int?,
    val inFlightVolume: Int?,
    val error: String?,
)

/**
 * Per-session, per-receiver latest-wins queue.
 *
 * A socket can have only one command awaiting its ACK. A newer request therefore
 * replaces only the queued value; the in-flight command is never cancelled or
 * overwritten. ACK/failure callbacks carry the generation that was sent, so a
 * late callback cannot clear a newer queued request.
 */
class ReceiverVolumeCoordinator(
    private val sessionId: String,
) {
    private data class InFlight(
        val volume: Int,
        val generation: Long,
    )

    private data class Device(
        val rendererId: String,
        val rendererHost: String,
        var connected: Boolean = false,
        var confirmedVolume: Int? = null,
        var pendingVolume: Int? = null,
        var inFlight: InFlight? = null,
        var error: String? = null,
    )

    private val devices = LinkedHashMap<String, Device>()
    private var nextGeneration = 0L

    @Synchronized
    fun register(rendererId: String, rendererHost: String, confirmedVolume: Int? = null) {
        require(rendererId.isNotBlank()) { "MiPlay 音箱必须有稳定 rendererId" }
        val device = devices[rendererId]
        if (device == null) {
            devices[rendererId] = Device(
                rendererId = rendererId,
                rendererHost = rendererHost,
                confirmedVolume = confirmedVolume.validVolumeOrNull(),
            )
        } else {
            device.confirmedVolume = confirmedVolume.validVolumeOrNull() ?: device.confirmedVolume
        }
    }

    @Synchronized
    fun unregister(rendererId: String) {
        devices.remove(rendererId)
    }

    @Synchronized
    fun setConnected(rendererId: String, connected: Boolean, confirmedVolume: Int? = null) {
        val device = devices[rendererId] ?: return
        device.connected = connected
        confirmedVolume.validVolumeOrNull()?.let { device.confirmedVolume = it }
        if (connected) {
            device.error = null
        } else {
            device.pendingVolume = null
            device.inFlight = null
        }
    }

    /** Updates confirmed state without touching an in-flight or queued request. */
    @Synchronized
    fun observeConfirmed(rendererId: String, confirmedVolume: Int?) {
        val device = devices[rendererId] ?: return
        device.confirmedVolume = confirmedVolume.validVolumeOrNull() ?: return
        device.error = null
    }

    /** Enqueues one explicit, absolute target and returns work that may be sent now. */
    @Synchronized
    fun requestDevice(rendererId: String, volume: Int): List<ReceiverVolumeDispatch> {
        require(volume in 0..100) { "音量必须在 0 到 100 之间" }
        val device = devices[rendererId]
            ?: error("找不到目标 MiPlay 音箱：$rendererId")
        check(device.connected) { "目标 MiPlay 音箱尚未 CONNECTED" }
        return requestTargetLocked(device, volume)?.let(::listOf).orEmpty()
    }

    /**
     * Enqueues a group request atomically. Unknown confirmed volumes are omitted;
     * inventing a fallback value would make the group slider lie about its scale.
     */
    @Synchronized
    fun requestGroup(requestedVolume: Int): List<ReceiverVolumeDispatch> {
        // Take one effective-desired snapshot before mutating any queue. A target already
        // expressed by the user remains part of the ratio even when its ACK is still flying.
        // This is also what lets a group request preserve A40:B80 after only A has ACKed.
        val effectiveDesired = devices.values
            .filter { it.connected }
            .associate { it.rendererId to it.effectiveDesiredVolume() }
        return ReceiverVolumeMath.scaleGroup(requestedVolume, effectiveDesired)
            .flatMap { (rendererId, volume) ->
                requestTargetLocked(devices.getValue(rendererId), volume)?.let(::listOf).orEmpty()
            }
    }

    /** Applies an ACK only to the exact command that was sent. */
    @Synchronized
    fun acknowledge(
        dispatch: ReceiverVolumeDispatch,
        confirmedVolume: Int,
    ): List<ReceiverVolumeDispatch> {
        require(confirmedVolume in 0..100) { "音量 ACK 超出 0 到 100" }
        val device = devices[dispatch.rendererId] ?: return emptyList()
        val inFlight = device.inFlight ?: return emptyList()
        if (dispatch.sessionId != sessionId
            || inFlight.generation != dispatch.generation
            || inFlight.volume != dispatch.volume
        ) {
            return emptyList()
        }
        device.inFlight = null
        device.confirmedVolume = confirmedVolume
        if (device.pendingVolume == confirmedVolume) device.pendingVolume = null
        device.error = null
        return startNextLocked(device)?.let(::listOf).orEmpty()
    }

    /**
     * Records one device failure. A newer queued value is allowed one subsequent
     * send; failures on other devices never enter this device's state machine.
     */
    @Synchronized
    fun fail(
        dispatch: ReceiverVolumeDispatch,
        message: String,
    ): List<ReceiverVolumeDispatch> {
        val device = devices[dispatch.rendererId] ?: return emptyList()
        val inFlight = device.inFlight ?: return emptyList()
        if (dispatch.sessionId != sessionId
            || inFlight.generation != dispatch.generation
            || inFlight.volume != dispatch.volume
        ) {
            return emptyList()
        }
        device.inFlight = null
        device.error = message
        return startNextLocked(device)?.let(::listOf).orEmpty()
    }

    @Synchronized
    fun snapshot(rendererId: String): ReceiverVolumeSnapshot? = devices[rendererId]?.toSnapshot()

    @Synchronized
    fun snapshots(): List<ReceiverVolumeSnapshot> = devices.values.map { it.toSnapshot() }

    private fun requestTargetLocked(device: Device, volume: Int): ReceiverVolumeDispatch? {
        device.error = null
        val inFlight = device.inFlight
        if (inFlight != null) {
            device.pendingVolume = volume.takeUnless { it == inFlight.volume }
            return null
        }
        if (device.confirmedVolume == volume) {
            device.pendingVolume = null
            return null
        }
        device.pendingVolume = volume
        return startNextLocked(device)
    }

    private fun startNextLocked(device: Device): ReceiverVolumeDispatch? {
        if (!device.connected || device.inFlight != null) return null
        val volume = device.pendingVolume ?: return null
        device.pendingVolume = null
        nextGeneration += 1
        val inFlight = InFlight(volume, nextGeneration)
        device.inFlight = inFlight
        device.error = null
        return ReceiverVolumeDispatch(sessionId, device.rendererId, volume, inFlight.generation)
    }

    private fun Device.toSnapshot() = ReceiverVolumeSnapshot(
        rendererId = rendererId,
        rendererHost = rendererHost,
        connected = connected,
        confirmedVolume = confirmedVolume,
        pendingVolume = pendingVolume ?: inFlight?.volume,
        inFlightVolume = inFlight?.volume,
        error = error,
    )

    private fun Device.effectiveDesiredVolume(): Int? =
        pendingVolume ?: inFlight?.volume ?: confirmedVolume
}

private fun Int?.validVolumeOrNull(): Int? = this?.takeIf { it in 0..100 }
