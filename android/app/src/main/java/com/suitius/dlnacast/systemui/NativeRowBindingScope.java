package com.suitius.dlnacast.systemui;

/** Allows the system holder to initialize its visuals without binding a real audio route. */
final class NativeRowBindingScope {
    private static final ThreadLocal<Object> INITIALIZING_HOLDER = new ThreadLocal<>();

    private NativeRowBindingScope() {}

    static boolean isInitializing(Object holder) {
        return holder != null && INITIALIZING_HOLDER.get() == holder;
    }

    static void initialize(Object holder, Initializer initializer)
            throws ReflectiveOperationException {
        Object previous = INITIALIZING_HOLDER.get();
        INITIALIZING_HOLDER.set(holder);
        try {
            initializer.run();
        } finally {
            if (previous == null) INITIALIZING_HOLDER.remove();
            else INITIALIZING_HOLDER.set(previous);
        }
    }

    interface Initializer {
        void run() throws ReflectiveOperationException;
    }
}
