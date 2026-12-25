package com.suitius.dlnacast.systemui

import com.suitius.dlnacast.service.CastStatus
import com.suitius.dlnacast.service.ReceiverControlState
import com.suitius.dlnacast.service.activeRendererIds
import com.suitius.dlnacast.model.DlnaRenderer
import com.suitius.dlnacast.service.ReceiverVolumeMath
import com.suitius.dlnacast.service.ReceiverVolumeCoordinator
import org.junit.Assert.assertEquals
import org.junit.Test

class SystemUiBridgeStateTest {
    @Test
    fun interleavedBackendAcksKeepTheLatestUiTargetOnEachSpeaker() {
        val backend = ReceiverVolumeCoordinator("session")
        listOf("7503", "6333").forEach {
            backend.register(it, "host-$it", 20)
            backend.setConnected(it, true, 20)
        }
        val first = backend.requestDevice("7503", 40).single()
        val firstEdit = CastUiSync.VolumeEdit().apply { preview(40); commit(1, 0) }
        backend.requestDevice("7503", 75)
        firstEdit.preview(75)
        firstEdit.commit(2, 10)
        val peer = backend.requestDevice("6333", 60).single()
        val peerEdit = CastUiSync.VolumeEdit().apply { preview(60); commit(2, 10) }
        backend.acknowledge(peer, 60)
        val next = backend.acknowledge(first, 40).single()
        val intermediate = backend.snapshot("7503")!!
        assertEquals(75, firstEdit.resolve(intermediate.confirmedVolume!!, intermediate.pendingVolume ?: -1, 3, 100))
        val peerSnapshot = backend.snapshot("6333")!!
        assertEquals(60, peerEdit.resolve(peerSnapshot.confirmedVolume!!, peerSnapshot.pendingVolume ?: -1, 3, 100))
        backend.acknowledge(next, 75)
        val settled = backend.snapshot("7503")!!
        assertEquals(75, firstEdit.resolve(settled.confirmedVolume!!, settled.pendingVolume ?: -1, 4, 200))
    }

    @Test
    fun appGroupTargetsAndSystemUiDragTargetsUseTheSameWindowsVolumeRule() {
        listOf(0 to 0, 20 to 40, 39 to 51, 1 to 100).forEach { (first, second) ->
            listOf(0, 1, 25, 80, 100).forEach { requested ->
                val targets = ReceiverVolumeMath.scaleGroup(requested, linkedMapOf("7503" to first, "6333" to second))
                val master = maxOf(first, second)
                assertEquals(targets["7503"], CastUiSync.scaledVolume(first, master, requested))
                assertEquals(targets["6333"], CastUiSync.scaledVolume(second, master, requested))
            }
        }
    }

    @Test
    fun discoveryRefreshPreservesRowsAndIdentityAcrossMdnsAliases() {
        val first = DlnaRenderer("old-id", "7503", "miplay://192.0.2.5", "192.0.2.5", "", null, null)
        val second = first.copy(id = "second", name = "6333", host = "192.0.2.6")
        val refreshed = first.copy(id = "new-mdns-id", name = "7503 refreshed")
        val result = stableRendererOrder(listOf(first, second), listOf(second, refreshed, refreshed))
        assertEquals(listOf("old-id", "second"), result.map { it.id })
        assertEquals("7503 refreshed", result.first().name)
        assertEquals(listOf("192.0.2.5", "192.0.2.6"), result.map { it.host })
    }

    @Test
    fun preparingOnlyAppliesToReportedConnectingSpeaker() {
        val status = CastStatus.Preparing(
            "connecting",
            listOf(ReceiverControlState("speaker", false, null, "7503")),
        )
        val activeIds = status.activeRendererIds().toSet()
        assertEquals("preparing", status.bridgeStateForRenderer("7503", activeIds))
        assertEquals("idle", status.bridgeStateForRenderer("6333", activeIds))
    }

    @Test
    fun terminalStatesClearSavedSelectionWithoutDiscovery() {
        listOf(CastStatus.Idle(), CastStatus.Error("connection failed")).forEach { status ->
            val activeIds = status.activeRendererIds().toSet()
            assertEquals(emptySet<String>(), activeIds)
            assertEquals("idle", status.bridgeStateForRenderer("7503", activeIds))
        }
    }

    @Test
    fun streamingClearsPreparingForBothActiveSpeakers() {
        val status = streaming("7503", "6333")
        val activeIds = status.activeRendererIds().toSet()
        assertEquals("streaming", status.bridgeStateForRenderer("7503", activeIds))
        assertEquals("streaming", status.bridgeStateForRenderer("6333", activeIds))
    }

    @Test
    fun pausedRemainsSelectedWithoutPreparing() {
        val status = streaming("7503").copy(receiverPaused = true)
        val activeIds = status.activeRendererIds().toSet()
        assertEquals(setOf("7503"), activeIds)
        assertEquals("paused", status.bridgeStateForRenderer("7503", activeIds))
    }

    @Test
    fun runningConnectionStaysSelectedWhenSavedSelectionIsEmpty() {
        val status = streaming("7503")
        val activeIds = status.activeRendererIds().toSet()
        assertEquals(setOf("7503"), activeIds)
        assertEquals("streaming", status.bridgeStateForRenderer("7503", activeIds))
    }

    @Test
    fun unreportedSpeakerIsNotChecked() {
        val status = streaming("7503")
        val activeIds = status.activeRendererIds().toSet()
        assertEquals("idle", status.bridgeStateForRenderer("6333", activeIds))
    }

    @Test
    fun dlnaAndMdnsIdsForSameHostMatchTheActualConnection() {
        val status = CastStatus.Streaming(
            "speaker", "streaming",
            receiverControls = listOf(
                ReceiverControlState("speaker", false, 40, "uuid:7503", "192.168.10.5"),
            ),
        )
        val activeIds = status.activeRendererIds().toSet()
        assertEquals("streaming", status.bridgeStateForRenderer(
            "miplay://7503._mi-connect._udp.local", activeIds, "192.168.10.5",
        ))
        assertEquals("idle", status.bridgeStateForRenderer(
            "miplay://6333._mi-connect._udp.local", activeIds, "192.168.10.6",
        ))
    }

    @Test
    fun selectionOrderComesFromConnectionsNotSavedPreferences() {
        val status = streaming("6333", "7503")
        assertEquals(listOf("6333", "7503"),
            status.activeRendererIds())
    }

    @Test
    fun connectingAndDisconnectedStatesArePerRenderer() {
        val status = CastStatus.Streaming(
            "speakers", "streaming",
            receiverControls = listOf(
                ReceiverControlState(
                    "connecting", false, null, "connecting", "192.0.2.20",
                    connectionState = "connecting",
                ),
                ReceiverControlState(
                    "disconnected", false, 30, "disconnected", "192.0.2.21",
                    connectionState = "disconnected",
                ),
            ),
        )
        val activeIds = status.activeRendererIds().toSet()

        assertEquals("connecting", status.bridgeStateForRenderer("connecting", activeIds))
        assertEquals("idle", status.bridgeStateForRenderer("disconnected", activeIds))
    }

    private fun streaming(vararg rendererIds: String) = CastStatus.Streaming(
        "speakers", "streaming",
        receiverControls = rendererIds.map { ReceiverControlState(it, false, 40, it) },
    )
}
