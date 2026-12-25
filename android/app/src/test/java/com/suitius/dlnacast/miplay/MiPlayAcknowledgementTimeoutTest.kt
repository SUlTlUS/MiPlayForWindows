package com.suitius.dlnacast.miplay

import com.suitius.dlnacast.service.ReceiverVolumeCoordinator
import java.util.concurrent.TimeoutException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.*
import org.junit.Test

class MiPlayAcknowledgementTimeoutTest {
    @Test
    fun missingFirstAckIsAnOperationFailureAndReleasesTheNextVolume() = runBlocking {
        val coordinator = ReceiverVolumeCoordinator("session")
        coordinator.register("speaker", "192.0.2.1", 20)
        coordinator.setConnected("speaker", true)
        val first = coordinator.requestDevice("speaker", 30).single()
        coordinator.requestDevice("speaker", 45)

        val failure = runCatching {
            awaitMiPlayAcknowledgement(CompletableDeferred(), 20)
        }.exceptionOrNull()!!
        assertTrue("A command deadline must not cancel its receiver worker: $failure", failure is TimeoutException)
        assertFalse(failure is CancellationException)

        // Same failure path as executeVolumeDispatch; a cancellation would bypass this.
        val next = coordinator.fail(first, failure.message!!).single()
        assertEquals(45, next.volume)
        coordinator.acknowledge(next, 45)
        assertNull(coordinator.snapshot("speaker")!!.pendingVolume)
        assertEquals(45, coordinator.snapshot("speaker")!!.confirmedVolume)
        assertEquals(35, coordinator.requestDevice("speaker", 35).single().volume)
    }

    @Test
    fun actualSessionCancellationIsNotConvertedIntoAnOperationTimeout() = runBlocking {
        val failure = runCatching {
            withTimeout(20) { awaitMiPlayAcknowledgement(CompletableDeferred(), 2_000) }
        }.exceptionOrNull()
        assertTrue(failure is CancellationException)
        assertFalse(failure is TimeoutException)
    }

    @Test
    fun aLateAckCannotSatisfyTheNextCommandsWaiter() = runBlocking {
        val first = CompletableDeferred<MiPlayCommandFrame>()
        assertTrue(runCatching { awaitMiPlayAcknowledgement(first, 20) }.isFailure)
        val late = MiPlayCommandFrame(MiPlayCommands.SET_VOLUME_ACK, 16, encodeRawVolume(30))
        first.complete(late)
        val next = MiPlayCommandFrame(MiPlayCommands.SET_VOLUME_ACK, 17, encodeRawVolume(45))
        assertSame(next, awaitMiPlayAcknowledgement(CompletableDeferred(next), 2_000))
    }
}
