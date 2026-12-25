package com.suitius.dlnacast.service

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class CastStateStoreTest {
    @Test
    fun snapshotsAreVersionedAndOldSessionUpdatesAreIgnored() {
        val firstSession = "test-first-session"
        val secondSession = "test-second-session"
        val control = ReceiverControlState(
            name = "speaker",
            paused = false,
            volume = 24,
            rendererId = "miplay://speaker",
            rendererHost = "192.0.2.10",
        )

        CastStateStore.beginSession(
            firstSession,
            CastStatus.Preparing("connecting", listOf(control)),
        )
        val firstRevision = CastStateStore.status.value.revision

        CastStateStore.updateForSession(
            firstSession,
            CastStatus.Streaming(
                rendererName = "speaker",
                detail = "ready",
                receiverControls = listOf(control),
            ),
        )
        val streamingRevision = CastStateStore.status.value.revision
        assertTrue(streamingRevision > firstRevision)

        CastStateStore.beginSession(secondSession, CastStatus.Preparing("new session"))
        val secondRevision = CastStateStore.status.value.revision
        CastStateStore.updateForSession(
            firstSession,
            CastStatus.Streaming("old", "stale"),
        )
        assertEquals(secondRevision, CastStateStore.status.value.revision)
        assertEquals(secondSession, CastStateStore.status.value.sessionId)

        CastStateStore.finishSession(secondSession)
        assertTrue(CastStateStore.status.value is CastStatus.Idle)
        assertTrue(CastStateStore.status.value.revision > secondRevision)
    }

    @Test
    fun rendererControlsUseStableIdentityAndPendingVolume() {
        val status = CastStatus.Streaming(
            rendererName = "speaker",
            detail = "ready",
            receiverControls = listOf(
                ReceiverControlState(
                    name = "same display name",
                    paused = false,
                    volume = 20,
                    rendererId = "id-a",
                    rendererHost = "192.0.2.11",
                    pendingVolume = 67,
                ),
            ),
        )

        assertEquals(listOf("id-a"), status.activeRendererIds())
        assertEquals(67, status.controlFor("id-a")?.displayVolume)
        assertEquals(67, status.controlFor("different-id", "192.0.2.11")?.displayVolume)
    }

    @Test
    fun rejectsStateRegressionsWithinSameSession() {
        val sessionId = "test-transition-session"
        CastStateStore.beginSession(sessionId, CastStatus.Preparing("connecting"))
        CastStateStore.updateForSession(sessionId, CastStatus.Streaming("speaker", "streaming"))
        val streamingRevision = CastStateStore.status.value.revision

        // Late preparing callback must not regress Streaming -> Preparing.
        CastStateStore.updateForSession(sessionId, CastStatus.Preparing("late phase"))
        assertTrue(CastStateStore.status.value is CastStatus.Streaming)
        assertEquals(streamingRevision, CastStateStore.status.value.revision)

        // Error state must not be overwritten by late Streaming or Preparing updates.
        CastStateStore.updateForSession(sessionId, CastStatus.Error("capture lost"))
        val errorRevision = CastStateStore.status.value.revision
        assertTrue(CastStateStore.status.value is CastStatus.Error)

        CastStateStore.updateForSession(sessionId, CastStatus.Streaming("speaker", "late streaming"))
        CastStateStore.updateForSession(sessionId, CastStatus.Preparing("late preparing"))
        assertTrue(CastStateStore.status.value is CastStatus.Error)
        assertEquals(errorRevision, CastStateStore.status.value.revision)

        CastStateStore.finishSession(sessionId)
        assertTrue(CastStateStore.status.value is CastStatus.Idle)
    }
}
