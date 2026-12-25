package com.suitius.dlnacast.service

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ReceiverVolumeCoordinatorTest {
    @Test
    fun groupUsesMaximumConfirmedVolumeAndPreservesRatio() {
        assertEquals(
            mapOf("left" to 15, "right" to 40),
            ReceiverVolumeMath.scaleGroup(
                requestedVolume = 40,
                confirmedVolumes = mapOf("left" to 30, "right" to 80),
            ),
        )
        assertEquals(80, ReceiverVolumeMath.groupMax(listOf(30, null, 80)))
    }

    @Test
    fun zeroMaximumSendsRequestedVolumeToEveryKnownReceiver() {
        assertEquals(
            mapOf("left" to 35, "right" to 35),
            ReceiverVolumeMath.scaleGroup(
                requestedVolume = 35,
                confirmedVolumes = mapOf("left" to 0, "right" to 0),
            ),
        )
    }

    @Test
    fun groupPendingIsAtomicAndUsesDesiredBaselineForRapidRequests() {
        val coordinator = connectedCoordinator()

        val first = coordinator.requestGroup(40)
        assertEquals(mapOf("left" to 10, "right" to 40), first.associate { it.rendererId to it.volume })

        val second = coordinator.requestGroup(60)
        assertTrue(second.isEmpty())
        assertEquals(15, coordinator.snapshot("left")?.pendingVolume)
        assertEquals(60, coordinator.snapshot("right")?.pendingVolume)
        assertEquals(20, coordinator.snapshot("left")?.confirmedVolume)
        assertEquals(80, coordinator.snapshot("right")?.confirmedVolume)
    }

    @Test
    fun groupUsesInFlightDesiredRatioWhenOnlyOneReceiverHasAcked() {
        val coordinator = ReceiverVolumeCoordinator("session")
        coordinator.register("left", "192.0.2.1", confirmedVolume = 20)
        coordinator.register("right", "192.0.2.2", confirmedVolume = 40)
        coordinator.setConnected("left", true)
        coordinator.setConnected("right", true)

        val first = coordinator.requestGroup(80)
        val leftFirst = first.single { it.rendererId == "left" }
        val rightFirst = first.single { it.rendererId == "right" }
        assertEquals(40, leftFirst.volume)
        assertEquals(80, rightFirst.volume)

        assertTrue(coordinator.acknowledge(leftFirst, 40).isEmpty())

        val second = coordinator.requestGroup(60)
        assertEquals(30, second.single { it.rendererId == "left" }.volume)
        assertEquals(60, coordinator.snapshot("right")?.pendingVolume)
        assertEquals(80, coordinator.snapshot("right")?.inFlightVolume)
        assertEquals(40, coordinator.snapshot("right")?.confirmedVolume)
        val rightNext = coordinator.acknowledge(rightFirst, 80).single()
        assertEquals(60, rightNext.volume)
        assertEquals(30, coordinator.snapshot("left")?.pendingVolume)
    }

    @Test
    fun acknowledgementsMayArriveInEitherDeviceOrder() {
        val coordinator = connectedCoordinator()
        val dispatches = coordinator.requestGroup(50)
        val left = dispatches.single { it.rendererId == "left" }
        val right = dispatches.single { it.rendererId == "right" }

        coordinator.acknowledge(right, 50)
        assertEquals(50, coordinator.snapshot("right")?.confirmedVolume)
        assertEquals(20, coordinator.snapshot("left")?.confirmedVolume)

        coordinator.acknowledge(left, 13)
        assertEquals(13, coordinator.snapshot("left")?.confirmedVolume)
        assertEquals(50, coordinator.snapshot("right")?.confirmedVolume)
        assertEquals(null, coordinator.snapshot("left")?.pendingVolume)
        assertEquals(null, coordinator.snapshot("right")?.pendingVolume)
    }

    @Test
    fun oldAcknowledgementCannotClearNewerPendingRequest() {
        val coordinator = connectedCoordinator()
        val first = coordinator.requestDevice("left", 31).single()
        coordinator.requestDevice("left", 53)

        val next = coordinator.acknowledge(first, 31).single()
        assertEquals(53, next.volume)
        assertEquals(53, coordinator.snapshot("left")?.pendingVolume)

        assertTrue(coordinator.acknowledge(first, 31).isEmpty())
        assertEquals(53, coordinator.snapshot("left")?.pendingVolume)
    }

    @Test
    fun oneReceiverFailureDoesNotCancelOtherReceiverAck() {
        val coordinator = connectedCoordinator()
        val dispatches = coordinator.requestGroup(50)
        val left = dispatches.single { it.rendererId == "left" }
        val right = dispatches.single { it.rendererId == "right" }

        coordinator.fail(left, "left timeout")
        coordinator.acknowledge(right, 50)

        assertEquals("left timeout", coordinator.snapshot("left")?.error)
        assertEquals(50, coordinator.snapshot("right")?.confirmedVolume)
        assertFalse(coordinator.snapshot("right")?.connected == false)
    }

    @Test
    fun disconnectedReceiverAndWrongSessionCannotBeControlled() {
        val coordinator = ReceiverVolumeCoordinator("session-a")
        coordinator.register("left", "192.0.2.1", confirmedVolume = 20)
        assertTrue(runCatching { coordinator.requestDevice("left", 31) }.isFailure)

        coordinator.setConnected("left", true)
        val dispatch = coordinator.requestDevice("left", 31).single()
        val stale = dispatch.copy(sessionId = "session-old")
        assertTrue(coordinator.acknowledge(stale, 31).isEmpty())
        assertEquals(31, coordinator.snapshot("left")?.pendingVolume)
    }

    private fun connectedCoordinator(): ReceiverVolumeCoordinator {
        val coordinator = ReceiverVolumeCoordinator("session")
        coordinator.register("left", "192.0.2.1", confirmedVolume = 20)
        coordinator.register("right", "192.0.2.2", confirmedVolume = 80)
        coordinator.setConnected("left", true)
        coordinator.setConnected("right", true)
        return coordinator
    }
}
