package com.suitius.dlnacast.systemui;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.function.BiFunction;
import java.util.function.Function;
import java.util.function.Predicate;

/** Pure state rules shared by the app and the injected SystemUI, owned by their UI thread. */
public final class CastUiSync {
    private CastUiSync() {}

    public static int scaledVolume(int initial, int master, int requested) {
        return Math.max(0, Math.min(100, master <= 0 ? requested :
                (int) Math.round(initial * (double) requested / master)));
    }

    public static <T> List<T> stableOrder(List<T> previous, List<T> discovered,
            Function<T, String> identity, BiFunction<T, T, T> refresh,
            Predicate<T> retainMissing) {
        Map<String, T> remaining = new LinkedHashMap<>();
        discovered.stream().sorted((a, b) -> identity.apply(a).compareTo(identity.apply(b)))
                .forEach(item -> remaining.putIfAbsent(identity.apply(item), item));
        List<T> result = new ArrayList<>();
        for (T old : previous) {
            T fresh = remaining.remove(identity.apply(old));
            if (fresh != null) result.add(refresh.apply(old, fresh));
            else if (retainMissing.test(old)) result.add(old);
        }
        result.addAll(remaining.values());
        return result;
    }

    public static final class RevisionGate {
        private long epoch = Long.MIN_VALUE;
        private long revision = -1;

        public boolean accept(long nextEpoch, long nextRevision) {
            if (nextEpoch < epoch || (nextEpoch == epoch && nextRevision < revision)) return false;
            epoch = nextEpoch;
            revision = nextRevision;
            return true;
        }
    }

    public static final class SelectionEdit {
        private final boolean target;
        private final long sentRevision;
        private final long deadline;
        private boolean settled;

        public SelectionEdit(boolean target, long revision, long now) {
            this.target = target;
            sentRevision = revision;
            deadline = now + 20_000;
        }

        public boolean resolve(boolean connected, long revision, long now) {
            settled |= now >= deadline || (revision > sentRevision && connected == target);
            return settled ? connected : target;
        }

        public boolean isSettled() { return settled; }
    }

    public static final class VolumeEdit {
        public static final long ACK_TIMEOUT_MS = 6_000;
        private int target = -1;
        private boolean dragging;
        private long sentRevision;
        private long deadline;

        public void preview(int value) {
            target = Math.max(0, Math.min(100, value));
            dragging = true;
        }

        public void commit(long revision, long now) {
            dragging = false;
            sentRevision = revision;
            deadline = now + ACK_TIMEOUT_MS;
        }

        public void cancel() {
            target = -1;
            dragging = false;
        }

        public int resolve(int confirmed, int pending, long revision, long now) {
            if (target >= 0 && !dragging && (now >= deadline ||
                    (revision > sentRevision && pending < 0 && confirmed == target))) {
                target = -1;
            }
            return target >= 0 ? target : pending >= 0 ? pending : confirmed;
        }
    }
}
