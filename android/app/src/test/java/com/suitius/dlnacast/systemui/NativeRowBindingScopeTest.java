package com.suitius.dlnacast.systemui;

import org.junit.Test;
import static org.junit.Assert.*;

public class NativeRowBindingScopeTest {
    @Test public void nativeVisualInitializationSkipsOnlyTheInjectedHoldersRouteBinding()
            throws Exception {
        Object injected = new Object();
        Object phone = new Object();
        assertFalse(NativeRowBindingScope.isInitializing(injected));
        NativeRowBindingScope.initialize(injected, () -> {
            assertTrue(NativeRowBindingScope.isInitializing(injected));
            assertFalse(NativeRowBindingScope.isInitializing(phone));
        });
        assertFalse(NativeRowBindingScope.isInitializing(injected));
        assertFalse(NativeRowBindingScope.isInitializing(null));
    }

    @Test public void failedVisualInitializationRestoresNormalSystemBinding() {
        Object injected = new Object();
        assertThrows(ReflectiveOperationException.class, () ->
                NativeRowBindingScope.initialize(injected, () -> {
                    throw new ReflectiveOperationException("vendor binder failed");
                }));
        assertFalse(NativeRowBindingScope.isInitializing(injected));
    }

    @Test public void nestedInitializationRestoresTheOuterHolder() throws Exception {
        Object outer = new Object();
        Object inner = new Object();
        NativeRowBindingScope.initialize(outer, () -> {
            NativeRowBindingScope.initialize(inner, () -> {
                assertTrue(NativeRowBindingScope.isInitializing(inner));
                assertFalse(NativeRowBindingScope.isInitializing(outer));
            });
            assertTrue(NativeRowBindingScope.isInitializing(outer));
        });
        assertFalse(NativeRowBindingScope.isInitializing(outer));
    }
}
