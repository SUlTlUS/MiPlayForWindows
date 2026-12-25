package com.suitius.dlnacast.service

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

sealed interface CastStatus {
    data class Idle(
        override val sessionId: String? = null,
        override val revision: Long = 0L,
    ) : CastStatus
    data class Preparing(
        val message: String,
        val receiverControls: List<ReceiverControlState> = emptyList(),
        override val sessionId: String? = null,
        override val revision: Long = 0L,
    ) : CastStatus
    data class Streaming(
        val rendererName: String,
        val detail: String,
        val supportsPlaybackControl: Boolean = false,
        val receiverPaused: Boolean = false,
        val receiverVolume: Int? = null,
        val receiverControls: List<ReceiverControlState> = emptyList(),
        val supportsCaptureSwitch: Boolean = false,
        val operationError: String? = null,
        val lastRequestId: String? = null,
        override val sessionId: String? = null,
        override val revision: Long = 0L,
    ) : CastStatus
    data class Error(
        val message: String,
        val receiverControls: List<ReceiverControlState> = emptyList(),
        override val sessionId: String? = null,
        override val revision: Long = 0L,
    ) : CastStatus

    val sessionId: String?
        get() = null

    val revision: Long
        get() = 0L
}

object CastStateStore {
    private val mutableStatus = MutableStateFlow<CastStatus>(CastStatus.Idle())
    val status: StateFlow<CastStatus> = mutableStatus.asStateFlow()
    private var nextRevision = 0L
    private var activeSessionId: String? = null

    @Synchronized
    fun beginSession(sessionId: String, status: CastStatus) {
        activeSessionId = sessionId
        publish(status.withSession(sessionId))
    }

    @Synchronized
    fun updateForSession(sessionId: String, status: CastStatus) {
        if (activeSessionId != sessionId) return
        if (!isValidTransition(mutableStatus.value, status)) return
        publish(status.withSession(sessionId))
    }

    internal fun isValidTransition(current: CastStatus, next: CastStatus): Boolean = when (current) {
        is CastStatus.Idle -> next is CastStatus.Idle || next is CastStatus.Preparing || next is CastStatus.Error
        is CastStatus.Preparing -> true
        is CastStatus.Streaming -> next is CastStatus.Streaming || next is CastStatus.Error || next is CastStatus.Idle
        is CastStatus.Error -> next is CastStatus.Error || next is CastStatus.Idle
    }

    @Synchronized
    fun finishSession(sessionId: String, status: CastStatus = CastStatus.Idle()) {
        if (activeSessionId != sessionId) return
        activeSessionId = null
        publish(status.withSession(null))
    }

    @Synchronized
    fun update(status: CastStatus) {
        publish(status.withSession(status.sessionId ?: activeSessionId))
    }

    private fun publish(status: CastStatus) {
        val normalized = status.withRevision(0L)
        if (mutableStatus.value.withRevision(0L) == normalized) return
        nextRevision += 1
        mutableStatus.value = normalized.withRevision(nextRevision)
    }

    private fun CastStatus.withSession(sessionId: String?): CastStatus = when (this) {
        is CastStatus.Idle -> copy(sessionId = sessionId)
        is CastStatus.Preparing -> copy(sessionId = sessionId)
        is CastStatus.Streaming -> copy(sessionId = sessionId)
        is CastStatus.Error -> copy(sessionId = sessionId)
    }

    private fun CastStatus.withRevision(revision: Long): CastStatus = when (this) {
        is CastStatus.Idle -> copy(revision = revision)
        is CastStatus.Preparing -> copy(revision = revision)
        is CastStatus.Streaming -> copy(revision = revision)
        is CastStatus.Error -> copy(revision = revision)
    }
}

object ReceiverConnectionState {
    const val CONNECTING = "connecting"
    const val CONNECTED = "connected"
    const val ERROR = "error"
    const val DISCONNECTED = "disconnected"
}

fun CastStatus.receiverControls(): List<ReceiverControlState> = when (this) {
    is CastStatus.Idle -> emptyList()
    is CastStatus.Preparing -> receiverControls
    is CastStatus.Streaming -> receiverControls
    is CastStatus.Error -> receiverControls
}

fun CastStatus.activeRendererIds(): List<String> = receiverControls()
    .filter { it.connectionState != ReceiverConnectionState.DISCONNECTED }
    .mapNotNull { it.rendererId.takeIf(String::isNotBlank) }

fun CastStatus.controlFor(rendererId: String, rendererHost: String = ""): ReceiverControlState? =
    receiverControls().firstOrNull {
        it.rendererId == rendererId ||
            (rendererHost.isNotBlank() && it.rendererHost == rendererHost)
    }

val ReceiverControlState.displayVolume: Int?
    get() = pendingVolume ?: volume
