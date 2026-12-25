package com.suitius.dlnacast.systemui;

import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import org.junit.Test;
import static org.junit.Assert.*;

public class CastUiSyncTest {
    @Test public void connectionBroadcastGapDoesNotFlickerSelectionOrAcceptAnotherToggle() {
        CastUiSync.SelectionEdit add = new CastUiSync.SelectionEdit(true, 4, 0);
        assertTrue(add.resolve(false, 4, 100));
        assertTrue(add.resolve(false, 5, 150));
        assertFalse(add.isSettled());
        assertTrue(add.resolve(true, 6, 200));
        assertTrue(add.isSettled());
        CastUiSync.SelectionEdit remove = new CastUiSync.SelectionEdit(false, 6, 200);
        assertFalse(remove.resolve(true, 6, 300));
        assertFalse(remove.resolve(false, 7, 400));
        assertTrue(remove.isSettled());
        assertFalse(new CastUiSync.SelectionEdit(true, 1, 0).resolve(false, 1, 20_001));
    }
    @Test public void reversedDiscoveryDoesNotMoveExistingSpeakersAndNewDevicesAppend() {
        List<String> result = CastUiSync.stableOrder(Arrays.asList("7503", "6333"),
                Arrays.asList("6333", "5000", "7503"), s -> s, (old, fresh) -> fresh, s -> false);
        assertEquals(Arrays.asList("7503", "6333", "5000"), result);
    }

    @Test public void retainedConnectedSpeakerAndDuplicateDiscoveryKeepOneRow() {
        assertEquals(Arrays.asList("7503", "6333"), CastUiSync.stableOrder(
                Arrays.asList("7503", "6333"), Arrays.asList("6333", "6333"),
                s -> s, (old, fresh) -> fresh, s -> s.equals("7503")));
        assertEquals(Collections.emptyList(), CastUiSync.stableOrder(
                Arrays.asList("7503"), Collections.<String>emptyList(), s -> s,
                (old, fresh) -> fresh, s -> false));
    }

    @Test public void oldSessionOrProcessCannotResetTheRevisionGate() {
        CastUiSync.RevisionGate gate = new CastUiSync.RevisionGate();
        assertTrue(gate.accept(100, 12));
        assertFalse(gate.accept(100, 11)); // an old session snapshot arriving after the new one
        assertTrue(gate.accept(101, 0)); // legitimate provider restart
        assertFalse(gate.accept(100, 999));
        assertTrue(gate.accept(101, 0)); // metadata refresh may reapply the current snapshot
    }

    @Test public void dragAndBroadcastGapKeepTheLocalTargetUntilItsAcknowledgement() {
        CastUiSync.VolumeEdit edit = new CastUiSync.VolumeEdit();
        edit.preview(62);
        assertEquals(62, edit.resolve(20, -1, 4, 100));
        edit.commit(4, 100);
        assertEquals(62, edit.resolve(20, -1, 5, 110));
        assertEquals(62, edit.resolve(20, 62, 6, 120));
        assertEquals(62, edit.resolve(62, -1, 7, 130));
        assertEquals(55, edit.resolve(55, -1, 8, 140)); // physical speaker control remains live
    }

    @Test public void anOlderAckCannotClearANewerDragOnTheSameSpeaker() {
        CastUiSync.VolumeEdit edit = new CastUiSync.VolumeEdit();
        edit.preview(40);
        edit.commit(1, 0);
        edit.preview(70);
        edit.commit(2, 20);
        assertEquals(70, edit.resolve(40, -1, 3, 30));
        assertEquals(70, edit.resolve(40, 40, 4, 40));
        assertEquals(70, edit.resolve(70, -1, 5, 50));
    }

    @Test public void twoSpeakerAcksInEitherOrderDoNotBounceTheMaster() {
        for (boolean firstLoud : new boolean[]{false, true}) {
            CastUiSync.VolumeEdit quiet = new CastUiSync.VolumeEdit();
            CastUiSync.VolumeEdit loud = new CastUiSync.VolumeEdit();
            quiet.preview(CastUiSync.scaledVolume(20, 40, 80));
            loud.preview(CastUiSync.scaledVolume(40, 40, 80));
            quiet.commit(1, 0);
            loud.commit(1, 0);
            int q = quiet.resolve(firstLoud ? 20 : 40, -1, 2, 100);
            int l = loud.resolve(firstLoud ? 80 : 40, -1, 2, 100);
            assertEquals(40, q);
            assertEquals(80, l);
            assertEquals(80, Math.max(q, l));
            assertEquals(40, quiet.resolve(40, -1, 3, 200));
            assertEquals(80, loud.resolve(80, -1, 3, 200));
        }
    }

    @Test public void timeoutAndCancelRestoreAuthoritativeValuesInsteadOfFreezingForever() {
        CastUiSync.VolumeEdit edit = new CastUiSync.VolumeEdit();
        edit.preview(80);
        edit.commit(1, 100);
        assertEquals(20, edit.resolve(20, -1, 1, 100 + CastUiSync.VolumeEdit.ACK_TIMEOUT_MS));
        edit.preview(60);
        edit.cancel();
        assertEquals(25, edit.resolve(25, -1, 2, 7_000));
    }

    @Test public void zeroMasterUnmutesBothSpeakersAndScalingUsesTheFixedDragBaseline() {
        assertEquals(30, CastUiSync.scaledVolume(0, 0, 30));
        assertEquals(10, CastUiSync.scaledVolume(20, 40, 20));
        assertEquals(40, CastUiSync.scaledVolume(20, 40, 80));
        assertEquals(0, CastUiSync.scaledVolume(20, 40, 0));
        assertEquals(20, CastUiSync.scaledVolume(20, 40, 40));
    }
}
