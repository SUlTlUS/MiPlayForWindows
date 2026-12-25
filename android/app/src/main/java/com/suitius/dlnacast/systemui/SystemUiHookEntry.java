package com.suitius.dlnacast.systemui;

import android.content.ComponentName;
import android.content.ContentResolver;
import android.content.Context;
import android.content.Intent;
import android.content.ServiceConnection;
import android.content.res.ColorStateList;
import android.database.Cursor;
import android.database.ContentObserver;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.os.Bundle;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.SystemClock;
import android.view.MotionEvent;
import android.view.View;
import android.widget.FrameLayout;
import android.widget.ImageView;
import android.widget.ProgressBar;
import android.widget.TextView;

import java.lang.ref.WeakReference;
import java.lang.reflect.Field;
import java.lang.reflect.Constructor;
import java.lang.reflect.Method;
import java.lang.reflect.Proxy;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Iterator;
import java.util.List;
import java.util.Locale;
import java.util.Optional;
import java.util.Map;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.Objects;
import java.util.WeakHashMap;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.UUID;

import io.github.libxposed.api.XposedInterface;
import io.github.libxposed.api.XposedModule;
import io.github.libxposed.api.XposedModuleInterface;

public final class SystemUiHookEntry extends XposedModule {
    private static final String TAG = "MiPlaySystemUI";
    private static final String SYSTEM_UI_PACKAGE = "com.android.systemui";
    private static final String APP_PACKAGE = "com.suitius.dlnacast";
    private static final String APP_ACTIVITY = "com.suitius.dlnacast.MainActivity";
    private static final String BRIDGE_SERVICE =
            "com.suitius.dlnacast.systemui.SystemUiBridgeService";
    private static final String ACTION_SELECTION =
            "com.suitius.dlnacast.action.SYSTEM_UI_SELECTION";
    private static final String EXTRA_NONCE = "system_ui_selection_nonce";
    private static final String EXTRA_RENDERER_ID = "system_ui_renderer_id";
    private static final String EXTRA_RENDERER_NAME = "system_ui_renderer_name";
    private static final String EXTRA_RENDERER_HOST = "system_ui_renderer_host";
    private static final String CONTROL_RECEIVER =
            "com.suitius.dlnacast.systemui.SystemUiControlReceiver";
    private static final String ACTION_ADD_RENDERER =
            "com.suitius.dlnacast.action.SYSTEM_UI_ADD_RENDERER";
    private static final String ACTION_ROOT_START =
            "com.suitius.dlnacast.action.SYSTEM_UI_ROOT_START";
    private static final String ACTION_REMOVE_RENDERER =
            "com.suitius.dlnacast.action.SYSTEM_UI_REMOVE_RENDERER";
    private static final String ACTION_SET_VOLUME =
            "com.suitius.dlnacast.action.SYSTEM_UI_SET_VOLUME";
    private static final String ACTION_STOP =
            "com.suitius.dlnacast.action.SYSTEM_UI_STOP";
    private static final String EXTRA_VOLUME = "system_ui_volume";
    private static final String EXTRA_REQUEST_ID = "request_id";
    private static final int OPLUS_VOLUME_SCALE = 1_000;
    private static final Uri SPEAKERS_URI =
            Uri.parse("content://com.suitius.dlnacast.systemui/speakers");
    private static final String METHOD_PREPARE_SELECTION = "prepareSelection";
    private static final String METHOD_STATUS = "status";
    private static final String METHOD_STOP = "stop";
    private static final String KEY_NONCE = "nonce";
    private static final String KEY_ERROR = "error";
    private static final String KEY_STATE = "state";
    private static final String KEY_ENABLED = "enabled";
    private static final String KEY_RENDERER_IDS = "rendererIds";
    private static final String KEY_RENDERER_HOSTS = "rendererHosts";
    private static final String KEY_RENDERER_STATES = "rendererStates";
    private static final String KEY_RENDERER_VOLUMES = "rendererVolumes";
    private static final String KEY_RENDERER_PENDING_VOLUMES = "rendererPendingVolumes";
    private static final String KEY_REVISION = "revision";
    private static final String KEY_EPOCH = "epoch";
    private static final String KEY_SESSION_ID = "sessionId";

    private static final Handler MAIN_HANDLER = new Handler(Looper.getMainLooper());
    private static final ExecutorService DISCOVERY_EXECUTOR = Executors.newSingleThreadExecutor();
    private static final ExecutorService STATUS_EXECUTOR = Executors.newSingleThreadExecutor();
    private static final int DISCOVERY_RETRY_LIMIT = 3;
    private static final long DISCOVERY_RETRY_DELAY_MILLISECONDS = 1_200L;
    private static final long PREPARING_REFRESH_DELAY_MILLISECONDS = 1_000L;
    private static final long PREPARING_TIMEOUT_MILLISECONDS = 20_000L;
    private static final int MAX_MIPLAY_RECEIVERS = 63;
    private static final AtomicBoolean PREPARING_REFRESH_SCHEDULED = new AtomicBoolean();
    private static final AtomicBoolean SPEAKER_REFRESH_IN_FLIGHT = new AtomicBoolean();
    private static final AtomicBoolean STATUS_REFRESH_QUEUED = new AtomicBoolean();
    private static final AtomicBoolean VOLUME_DRAGGING = new AtomicBoolean();
    private static volatile String draggingSpeakerId;
    private static volatile String lastAppliedSessionId;
    private static volatile long lastAppliedRevision = -1L;
    private static long lastAppliedEpoch = Long.MIN_VALUE;
    private static final CastUiSync.RevisionGate STATUS_GATE = new CastUiSync.RevisionGate();
    private static Bundle latestStatus;
    private static final Map<String, CastUiSync.VolumeEdit> VOLUME_EDITS = new HashMap<>();
    private static final Map<String, CastUiSync.SelectionEdit> SELECTION_EDITS = new HashMap<>();
    private static final Map<String, Integer> GROUP_DRAG_BASELINE = new LinkedHashMap<>();
    private static volatile long preparingDeadlineElapsedRealtime;
    private static final CopyOnWriteArrayList<WeakReference<Object>> ADAPTERS =
            new CopyOnWriteArrayList<>();
    private static final CopyOnWriteArrayList<String> SELECTED_ORDER =
            new CopyOnWriteArrayList<>();
    private static volatile List<Speaker> speakers = Collections.emptyList();
    private static volatile boolean systemUiEnabled = true;
    private static volatile SystemUiHookEntry instance;
    private static volatile boolean itemCountLogged;
    private static volatile Drawable.ConstantState phoneItemBackgroundState;
    private static volatile Drawable.ConstantState phoneIconBackgroundState;
    private static volatile ColorStateList phoneTitleColors;
    private static volatile WeakReference<Object> visibleOutputPage = new WeakReference<>(null);
    private static Context bridgeBoundContext;
    private static ServiceConnection bridgeConnection;
    private static ContentObserver statusObserver;
    // Holder-local state: never share the real phone row's visibility animation.
    private static final Map<Object, Object> NATIVE_ROW_ANIMATIONS = new WeakHashMap<>();
    private boolean installed;

    @Override
    public void onModuleLoaded(XposedModuleInterface.ModuleLoadedParam param) {
        instance = this;
        log("module loaded in " + param.getProcessName() + ", API " + getApiVersion());
    }

    @Override
    public synchronized void onPackageReady(XposedModuleInterface.PackageReadyParam param) {
        if (installed || !SYSTEM_UI_PACKAGE.equals(param.getPackageName())) return;
        try {
            install(param.getClassLoader());
            installed = true;
            log("installed for Android " + android.os.Build.VERSION.RELEASE + " media output dialog");
        } catch (Throwable error) {
            log("installation failed: " + error);
        }
    }

    private void install(ClassLoader classLoader) throws ClassNotFoundException {
        Class<?> adapterBase = Class.forName(
                "com.android.systemui.media.dialog.MediaOutputAdapterBase",
                false,
                classLoader);
        Class<?> oplusAdapter = Class.forName(
                "com.oplus.systemui.media.output.OplusMediaOutputAdapter",
                false,
                classLoader);
        Class<?> oplusSwitchingPage = Class.forName(
                "com.oplus.systemui.media.output.OplusMediaOutputSwitchingPage",
                false,
                classLoader);
        Class<?> holderBase = Class.forName(
                "com.android.systemui.media.dialog.MediaOutputAdapterBase$MediaDeviceViewHolderBase",
                false,
                classLoader);
        hookAllMethods(holderBase, "renderItem", chain -> {
            // onBindDevice initializes the view-bound blur/progress drawable before renderItem.
            // Skip only route binding for this holder, preserving all genuine system rows.
            if (NativeRowBindingScope.isInitializing(chain.getThisObject())) return null;
            return chain.proceed();
        });

        hookAllMethods(adapterBase, "getItemCount", chain -> {
            Object result = chain.proceed();
            try {
                if (isOplusAdapter(chain.getThisObject()) && result instanceof Integer) {
                    rememberAdapter(chain.getThisObject());
                    int extraCount = speakerSnapshot().size();
                    if (!itemCountLogged) {
                        itemCountLogged = true;
                        log("ColorOS adapter count " + result + " + " + extraCount + " MiPlay");
                    }
                    return ((Integer) result) + extraCount;
                }
            } catch (Throwable error) {
                log("getItemCount hook failed: " + error);
            }
            return result;
        });

        hookAllMethods(adapterBase, "getItemViewType", chain -> {
            try {
                Object adapter = chain.getThisObject();
                int position = (Integer) chain.getArg(0);
                if (isOplusAdapter(adapter) && position >= baseItemCount(adapter)) return 0;
            } catch (Throwable error) {
                log("getItemViewType hook failed: " + error);
            }
            return chain.proceed();
        });

        hookAllMethods(oplusAdapter, "onBindViewHolder", chain -> {
            Object adapter = chain.getThisObject();
            Object holder = chain.getArg(0);
            int position = (Integer) chain.getArg(1);
            int baseCount;
            try {
                baseCount = baseItemCount(adapter);
                if (position >= baseCount) {
                    List<Speaker> snapshot = speakerSnapshot();
                    int speakerIndex = position - baseCount;
                    if (speakerIndex >= 0 && speakerIndex < snapshot.size()) {
                        initializeOplusRowVisuals(adapter, holder);
                        bindOplusSpeakerRow(holder, snapshot.get(speakerIndex));
                        log("bound ColorOS MiPlay row " + speakerIndex + ": "
                                + snapshot.get(speakerIndex).name);
                    }
                    return null;
                }
            } catch (Throwable error) {
                log("speaker row bind failed: " + error);
                return null;
            }
            Object result = chain.proceed();
            try {
                // The native row is bound before the appended MiPlay rows. Capture its
                // actual drawable immediately so the custom rows use the same colors on
                // their very first frame instead of waiting for media-device detection.
                if (isPhoneMediaItem(adapter, position)) {
                    captureOplusPhoneRowStyle(holder);
                    if (hasSelectedSpeaker()) bindOplusPhoneReturnRow(holder);
                }
            } catch (Throwable error) {
                log("phone row hook failed: " + error);
            }
            return result;
        });

        hookAllMethods(oplusSwitchingPage, "onShow", chain -> {
            Object result = chain.proceed();
            try {
                Object page = chain.getThisObject();
                Context context = (Context) invokeNoArgs(page, "getContext");
                Object adapter = findFieldValue(page, "adapter");
                rememberAdapter(adapter);
                visibleOutputPage = new WeakReference<>(page);
                configureTopVolume(page, context);
                bindOutputBridge(context);
            } catch (Throwable error) {
                log("ColorOS output page hook failed: " + error);
            }
            return result;
        });

        hookAllMethods(oplusSwitchingPage, "onDismiss", chain -> {
            try {
                return chain.proceed();
            } finally {
                if (visibleOutputPage.get() == chain.getThisObject()) {
                    if (VOLUME_DRAGGING.getAndSet(false)) {
                        for (CastUiSync.VolumeEdit edit : VOLUME_EDITS.values()) edit.cancel();
                    }
                    draggingSpeakerId = null;
                    GROUP_DRAG_BASELINE.clear();
                    visibleOutputPage.clear();
                    unbindOutputBridge();
                    ADAPTERS.clear();
                }
            }
        });
    }

    private static void bindOutputBridge(Context context) {
        Context appContext = context.getApplicationContext();
        if (appContext == null) appContext = context;
        final Context bindingContext = appContext;
        if (bridgeConnection != null) {
            refreshSpeakers(bindingContext);
            return;
        }
        ServiceConnection connection = new ServiceConnection() {
            @Override
            public void onServiceConnected(ComponentName name, IBinder service) {
                if (bridgeConnection != this || visibleOutputPage.get() == null) return;
                log("output bridge connected; querying live MiPlay speakers");
                observeCastStatus(bindingContext);
                refreshSpeakers(bindingContext);
            }

            @Override
            public void onServiceDisconnected(ComponentName name) {
                log("output bridge disconnected; waiting for service reconnection");
            }

            @Override
            public void onBindingDied(ComponentName name) {
                if (bridgeConnection != this) return;
                log("output bridge binding died");
                unbindOutputBridge();
            }

            @Override
            public void onNullBinding(ComponentName name) {
                if (bridgeConnection != this) return;
                log("output bridge returned no binder");
                unbindOutputBridge();
            }
        };
        bridgeConnection = connection;
        bridgeBoundContext = bindingContext;
        try {
            boolean bound = bindingContext.bindService(
                    new Intent().setComponent(new ComponentName(APP_PACKAGE, BRIDGE_SERVICE)),
                    connection,
                    Context.BIND_AUTO_CREATE | Context.BIND_IMPORTANT);
            log("output bridge bind requested: " + bound);
            if (!bound) {
                unbindOutputBridge();
                refreshSpeakers(bindingContext);
            }
        } catch (Throwable error) {
            log("output bridge bind failed: " + error);
            unbindOutputBridge();
            refreshSpeakers(bindingContext);
        }
    }

    private static void unbindOutputBridge() {
        ServiceConnection connection = bridgeConnection;
        Context context = bridgeBoundContext;
        bridgeConnection = null;
        bridgeBoundContext = null;
        ContentObserver observer = statusObserver;
        statusObserver = null;
        if (observer != null && context != null) {
            context.getContentResolver().unregisterContentObserver(observer);
        }
        if (connection == null || context == null) return;
        try {
            context.unbindService(connection);
            log("output bridge released");
        } catch (IllegalArgumentException ignored) {
            // A failed bind has no connection to release.
        }
    }

    private static void observeCastStatus(Context context) {
        if (statusObserver != null) return;
        ContentObserver observer = new ContentObserver(MAIN_HANDLER) {
            @Override
            public void onChange(boolean selfChange) {
                if (statusObserver == this) refreshSpeakerStatus(context);
            }
        };
        try {
            context.getContentResolver().registerContentObserver(SPEAKERS_URI, false, observer);
            statusObserver = observer;
            log("observing live cast selection changes");
        } catch (Throwable error) {
            log("cast state observer failed: " + error);
        }
    }

    private static void refreshSpeakerStatus(Context context) {
        if (visibleOutputPage.get() == null || !STATUS_REFRESH_QUEUED.compareAndSet(false, true)) return;
        STATUS_EXECUTOR.execute(() -> {
            STATUS_REFRESH_QUEUED.set(false);
            if (visibleOutputPage.get() == null) return;
            Bundle status = readProviderStatus(context);
            MAIN_HANDLER.post(() -> {
                boolean wasEnabled = systemUiEnabled;
                boolean changed = applyProviderStatus(status);
                if (changed) notifyAdapters();
                refreshVisibleTopVolume(context);
                if (!wasEnabled && systemUiEnabled) refreshSpeakers(context);
                updatePreparingRefresh(context);
            });
        });
    }

    private void hookAllMethods(
            Class<?> type,
            String methodName,
            XposedInterface.Hooker hooker) {
        int hooked = 0;
        for (Method method : type.getDeclaredMethods()) {
            if (!methodName.equals(method.getName())) continue;
            method.setAccessible(true);
            hook(method)
                    .setExceptionMode(XposedInterface.ExceptionMode.PROTECTIVE)
                    .intercept(hooker);
            hooked++;
        }
        log("hooked " + type.getSimpleName() + "." + methodName + " x" + hooked);
    }

    private static void initializeOplusRowVisuals(Object adapter, Object holder)
            throws ReflectiveOperationException {
        List<?> items = mediaItemList(adapter);
        if (items.isEmpty()) return;
        int templatePosition = -1;
        int firstDevicePosition = -1;
        for (int index = 0; index < items.size(); index++) {
            if (isPhoneMediaItem(adapter, index)) {
                templatePosition = index;
                break;
            }
            if (firstDevicePosition < 0 && extractMediaDevice(items.get(index)) != null) {
                firstDevicePosition = index;
            }
        }
        if (templatePosition < 0) templatePosition = firstDevicePosition >= 0 ? firstDevicePosition : 0;
        Object template = items.get(templatePosition);
        Method bind = findMethodWithFirstArg(holder.getClass(), "onBindDevice", template.getClass());
        bind.setAccessible(true);
        Object animator = findFieldValue(holder, "itemBgAnimator");
        Object previousAnimation = invokeNoArgs(animator, "getAnimationHolder");
        // A normal snapshot refresh must not restart the native row's alpha/progress animation.
        if (previousAnimation != null && NATIVE_ROW_ANIMATIONS.get(holder) == previousAnimation) return;
        // Recycled native holders may still have an alpha animation which would hide our bar.
        invokeNoArgs(invokeNoArgs(animator, "getSeekBarSpringAnimator"), "cancel");
        int position = templatePosition;
        Object boundAnimation = null;
        try {
            NativeRowBindingScope.initialize(holder, () -> bind.invoke(holder, template, position));
            boundAnimation = invokeNoArgs(animator, "getAnimationHolder");
        } finally {
            if (previousAnimation != null) {
                invokeOneArg(animator, "setAnimationHolder", previousAnimation);
            }
        }
        Object animation = NATIVE_ROW_ANIMATIONS.get(holder);
        if (animation == null) {
            Object sampleAnimation = previousAnimation != null ? previousAnimation : boundAnimation;
            if (sampleAnimation == null) {
                throw new IllegalStateException("SystemUI did not populate native seekbar animation holder");
            }
            for (Constructor<?> constructor : sampleAnimation.getClass().getDeclaredConstructors()) {
                Class<?>[] types = constructor.getParameterTypes();
                if (types.length == 5 && types[0] == int.class
                        && types[1] == float.class && types[2] == boolean.class) {
                    constructor.setAccessible(true);
                    animation = constructor.newInstance(0, 0f, false, null, null);
                    break;
                }
            }
            if (animation == null) throw new NoSuchMethodException("Native seekbar animation holder");
            NATIVE_ROW_ANIMATIONS.put(holder, animation);
        }
        invokeOneArg(animator, "setAnimationHolder", animation);
    }

    private static void bindOplusSpeakerRow(Object holder, Speaker speaker)
            throws ReflectiveOperationException {
        Context context = (Context) findFieldValue(holder, "context");
        FrameLayout container = (FrameLayout) findFieldValue(holder, "mainContent");
        View root = (View) findFieldValue(holder, "view");
        TextView title = (TextView) findFieldValue(holder, "titleText");
        TextView subtitle = (TextView) findFieldValue(holder, "subTitleText");
        ImageView titleIcon = (ImageView) findFieldValue(holder, "titleIcon");
        View iconArea = (View) findFieldValue(holder, "iconAreaLayout");
        View progress = (View) findFieldValue(holder, "progressBarParent");
        FrameLayout checkBoxFrame = (FrameLayout) findFieldValue(holder, "checkBoxFrame");
        ImageView checkBox = (ImageView) findFieldValue(holder, "checkBox");
        Object seekBarValue = findFieldValue(holder, "seekBar");
        View vendorSeekBar = seekBarValue instanceof View ? (View) seekBarValue : null;

        root.setVisibility(View.VISIBLE);
        clearViewBackground(root);
        Object itemViewValue = findFieldValue(holder, "itemView");
        if (itemViewValue instanceof View) clearViewBackground((View) itemViewValue);
        title.setVisibility(View.VISIBLE);
        title.setText(speaker.name);
        subtitle.setVisibility(View.GONE);
        // Keep the text and icon colors from the real SystemUI row. In particular, do not
        // derive a white/black palette from a custom selected background.
        ColorStateList nativeTextColors = phoneTitleColors != null
                ? phoneTitleColors
                : title.getTextColors();
        title.setTextColor(nativeTextColors);

        boolean connecting = "preparing".equals(speaker.state)
                || "connecting".equals(speaker.state);
        progress.setVisibility(connecting ? View.VISIBLE : View.GONE);
        titleIcon.setVisibility(View.VISIBLE);
        int iconId = context.getResources().getIdentifier(
                "ic_media_speaker_device",
                "drawable",
                SYSTEM_UI_PACKAGE);
        if (iconId != 0) titleIcon.setImageResource(iconId);
        titleIcon.setImageTintList(nativeTextColors);

        checkBoxFrame.setVisibility(connecting ? View.GONE : View.VISIBLE);
        try {
            // ColorOS 17 uses EffectiveAnimationView (Lottie) for checkBox; stop any recycled animation.
            invokeNoArgs(checkBox, "cancelAnimation");
        } catch (Throwable ignored) {
        }
        int checkDrawable = context.getResources().getIdentifier(
                speaker.selected
                        ? "qs_media_output_item_check_box_connected"
                        : "qs_media_output_item_check_box",
                "drawable",
                SYSTEM_UI_PACKAGE);
        if (checkDrawable != 0) checkBox.setImageResource(checkDrawable);
        checkBox.setSelected(speaker.selected);
        checkBox.setActivated(speaker.selected);
        checkBox.setVisibility(View.VISIBLE);

        // Missing volume is a temporary disabled state, not a reason to remove the native bar.
        boolean showVolumeBar = speaker.selected;
        configureSpeakerVolume(
                holder, context, container, root, vendorSeekBar, speaker, showVolumeBar);
        configureOplusTouchRouter(container, vendorSeekBar, iconArea, checkBoxFrame);
        applyPhoneRowStyle(
                holder,
                context,
                container,
                iconArea);
        iconArea.setVisibility(View.VISIBLE);
        iconArea.setOnClickListener(null);
        container.setClipToOutline(true);
        container.setTag(speaker.selected ? "connected" : null);
        container.setContentDescription(speaker.name + ", " + speakerSubtitle(speaker));
        if (showVolumeBar) {
            container.setFocusable(false);
            container.setEnabled(true);
            container.setClickable(true);
            container.setOnClickListener(null);
            iconArea.setClickable(false);
            checkBoxFrame.setClickable(true);
            checkBoxFrame.setOnClickListener(view -> toggleSpeaker(context, speaker));
        } else {
            container.setFocusable(true);
            container.setClickable(true);
            container.setOnClickListener(view -> toggleSpeaker(context, speaker));
            iconArea.setClickable(false);
            checkBoxFrame.setClickable(false);
            checkBoxFrame.setOnClickListener(null);
        }
    }

    private static void configureSpeakerVolume(
            Object holder,
            Context context,
            View container,
            View root,
            View vendorSeekBar,
            Speaker speaker,
            boolean visible) throws ReflectiveOperationException {
        if (vendorSeekBar == null) return;
        // The holder is the actual ColorOS SystemUI holder. Let its own layout and drawable
        // decide the row height instead of replacing them with a fixed custom 48dp row.
        setNativeSeekBarListener(vendorSeekBar, null);
        vendorSeekBar.setOnTouchListener(null);
        Object animator = findFieldValue(holder, "itemBgAnimator");
        invokeOneArg(animator, "updateSeekbarVisibility", visible);
        if (!visible) {
            container.requestLayout();
            root.requestLayout();
            return;
        }
        boolean volumeKnown = speaker.volume >= 0 && ("streaming".equals(speaker.state)
                || "paused".equals(speaker.state) || "connected".equals(speaker.state));
        vendorSeekBar.setEnabled(volumeKnown);
        vendorSeekBar.setClickable(volumeKnown);
        if (vendorSeekBar instanceof ProgressBar
                && ((ProgressBar) vendorSeekBar).getProgressDrawable() == null) {
            throw new IllegalStateException("SystemUI did not initialize the native volume drawable");
        }
        if (!volumeKnown) {
            // Clear a recycled value without sending an invented volume to the receiver.
            setNativeVolume(vendorSeekBar, 0);
            vendorSeekBar.setStateDescription("正在读取音量");
            return;
        }
        configureNativeSeekBar(vendorSeekBar, normalizedVolume(speaker), new VolumeListener() {
            @Override
            public void onChanged(int volume) {
                updateSpeakerVolume(speaker.id, volume);
            }

            @Override
            public void onStopped(int volume) {
                sendVolume(context, volume, speaker.id);
            }
        });
        installDirectVolumeTouchHandler(context, vendorSeekBar, speaker.id, false);
        vendorSeekBar.post(() -> {
            Drawable drawable = vendorSeekBar instanceof ProgressBar
                    ? ((ProgressBar) vendorSeekBar).getProgressDrawable() : null;
            log("native row volume " + speaker.name
                    + " value=" + speaker.volume + " visible=" + vendorSeekBar.getVisibility()
                    + " alpha=" + vendorSeekBar.getAlpha()
                    + " size=" + vendorSeekBar.getWidth() + "x" + vendorSeekBar.getHeight()
                    + " drawable=" + (drawable == null ? "missing" : drawable.getClass().getSimpleName()));
        });
        vendorSeekBar.requestLayout();
        container.requestLayout();
        root.requestLayout();
    }

    private static void configureOplusTouchRouter(
            View container,
            View vendorSeekBar,
            View iconArea,
            FrameLayout checkBoxFrame) throws ReflectiveOperationException {
        if (vendorSeekBar == null
                || !"com.oplus.systemui.media.output.OplusMediaOutputItemLayout"
                .equals(container.getClass().getName())) {
            return;
        }
        setFieldValue(container, "seekBar", vendorSeekBar);
        setFieldValue(container, "iconView", iconArea);
        setFieldValue(container, "checkBox", checkBoxFrame);
        setFieldValue(container, "isDragging", false);
        setFieldValue(container, "isDownOnSeekbar", false);
        try {
            setFieldValue(container, "isDownOnCheckBox", false);
        } catch (NoSuchFieldException ignored) {
        }
        try {
            setFieldValue(vendorSeekBar, "isEventCancel", false);
        } catch (NoSuchFieldException ignored) {
        }
    }

    private static void configureTopVolume(Object page, Context context)
            throws ReflectiveOperationException {
        if (selectedSpeakerCount() == 0) return;
        Object value = findFieldValue(page, "volumeSeekbar");
        if (!(value instanceof View)) return;
        View seekBar = (View) value;
        seekBar.setVisibility(View.VISIBLE);
        seekBar.setEnabled(selectedMasterVolume() >= 0);
        seekBar.requestLayout();
        configureNativeSeekBar(value, selectedMasterVolume(), new VolumeListener() {
            @Override
            public void onChanged(int volume) {
                updateSelectedVolumes(volume);
            }

            @Override
            public void onStopped(int volume) {
                sendVolume(context, volume, null);
            }
        });
        if (value instanceof View) {
            installDirectVolumeTouchHandler(context, (View) value, null, true);
        }
    }

    private static void refreshVisibleTopVolume(Context context) {
        Object page = visibleOutputPage.get();
        if (page == null || selectedSpeakerCount() == 0 || VOLUME_DRAGGING.get()) return;
        try {
            configureTopVolume(page, context);
        } catch (Throwable error) {
            log("refresh SystemUI volume seekbar failed: " + error);
        }
    }

    private static void configureNativeSeekBar(
            Object seekBar,
            int volume,
            VolumeListener listener) throws ReflectiveOperationException {
        try {
            invokeOneIntArg(seekBar, "setMaxVolume", 100);
        } catch (NoSuchMethodException ignored) {
            invokeOneIntArg(seekBar, "setMax", 100 * OPLUS_VOLUME_SCALE);
        }
        if (volume >= 0 && readNativeVolume(seekBar) != volume) {
            try {
                invokeOneIntArg(seekBar, "setVolume", volume);
            } catch (NoSuchMethodException ignored) {
                invokeOneIntArg(seekBar, "setProgress", volume * OPLUS_VOLUME_SCALE);
            }
        }
        setNativeSeekBarListener(seekBar, listener);
    }

    /**
     * ColorOS sometimes routes the injected holder's touch events through the parent item and
     * never calls the vendor seek bar listener. Keep the vendor view and drawable, but provide a
     * small input bridge so the real bar still changes and the command is sent to the stable row.
     */
    private static void installDirectVolumeTouchHandler(
            Context context,
            View seekBar,
            String rendererId,
            boolean group) {
        seekBar.setOnTouchListener((view, event) -> {
            if (!view.isEnabled()) return false;
            int action = event.getActionMasked();
            if (action == MotionEvent.ACTION_DOWN) {
                VOLUME_DRAGGING.set(true);
                draggingSpeakerId = rendererId;
                log("volume touch down " + (group ? "group" : rendererId));
            }
            if (action != MotionEvent.ACTION_DOWN
                    && action != MotionEvent.ACTION_MOVE
                    && action != MotionEvent.ACTION_UP
                    && action != MotionEvent.ACTION_CANCEL) {
                return false;
            }
            if (action != MotionEvent.ACTION_CANCEL) {
                int volume = directVolumeFromTouch(view, event);
                if (volume >= 0 && setNativeVolume(view, volume)) {
                    if (group) updateSelectedVolumes(volume);
                    else updateSpeakerVolume(rendererId, volume);
                    if (action == MotionEvent.ACTION_UP) {
                        view.performClick();
                        log("volume touch up " + volume + " " + (group ? "group" : rendererId));
                        sendVolume(context, volume, group ? null : rendererId);
                    }
                    if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL) {
                        VOLUME_DRAGGING.set(false);
                        draggingSpeakerId = null;
                        GROUP_DRAG_BASELINE.clear();
                        MAIN_HANDLER.post(() -> {
                            notifyAdapters();
                            refreshVisibleTopVolume(context);
                        });
                    }
                    return true;
                }
            }
            if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL) {
                VOLUME_DRAGGING.set(false);
                draggingSpeakerId = null;
                for (Speaker speaker : speakers) {
                    if (group || speaker.id.equals(rendererId)) volumeEdit(speaker).cancel();
                }
                GROUP_DRAG_BASELINE.clear();
                applyProviderStatus(latestStatus);
                MAIN_HANDLER.post(() -> {
                    notifyAdapters();
                    refreshVisibleTopVolume(context);
                });
            }
            return false;
        });
    }

    private static int directVolumeFromTouch(View view, MotionEvent event) {
        int width = view.getWidth() - view.getPaddingLeft() - view.getPaddingRight();
        if (width <= 0) return -1;
        float fraction = (event.getX() - view.getPaddingLeft()) / (float) width;
        fraction = Math.max(0f, Math.min(1f, fraction));
        if (view.getLayoutDirection() == View.LAYOUT_DIRECTION_RTL) fraction = 1f - fraction;
        return clampVolume(Math.round(fraction * 100f));
    }

    private static boolean setNativeVolume(View seekBar, int volume) {
        try {
            invokeOneIntArg(seekBar, "setVolume", volume);
            return true;
        } catch (NoSuchMethodException ignored) {
            try {
                invokeOneIntArg(seekBar, "setProgress", volume * OPLUS_VOLUME_SCALE);
                return true;
            } catch (Throwable error) {
                log("direct native volume setter failed: " + error);
                return false;
            }
        } catch (Throwable error) {
            log("direct native volume setter failed: " + error);
            return false;
        }
    }

    private static void setNativeSeekBarListener(Object seekBar, VolumeListener listener)
            throws ReflectiveOperationException {
        Method setter = findOneArgMethod(seekBar.getClass(), "setOnSeekBarChangeListener");
        setter.setAccessible(true);
        if (listener == null) {
            setter.invoke(seekBar, new Object[]{null});
            return;
        }
        Class<?> listenerType = setter.getParameterTypes()[0];
        Object proxy = Proxy.newProxyInstance(
                listenerType.getClassLoader(),
                new Class<?>[]{listenerType},
                (ignoredProxy, method, args) -> {
                    String name = method.getName();
                    if ("onProgressChanged".equals(name)
                            && args != null
                            && args.length >= 3
                            && args[1] instanceof Integer
                            && Boolean.TRUE.equals(args[2])) {
                        log("native volume callback progress=" + args[1]);
                        listener.onChanged(nativeProgressToVolume(seekBar, (Integer) args[1]));
                    } else if ("onStopTrackingTouch".equals(name)) {
                        log("native volume callback stop");
                        int volume = readNativeVolume(seekBar);
                        if (volume >= 0) listener.onStopped(volume);
                    } else if ("toString".equals(name)) {
                        return "MiPlayVolumeListener";
                    } else if ("hashCode".equals(name)) {
                        return System.identityHashCode(ignoredProxy);
                    } else if ("equals".equals(name)) {
                        return args != null && args.length == 1 && ignoredProxy == args[0];
                    }
                    return null;
                });
        setter.invoke(seekBar, proxy);
    }

    private static int readNativeVolume(Object seekBar) {
        try {
            Object value = invokeNoArgs(seekBar, "getVolume");
            if (value instanceof Integer) return clampVolume((Integer) value);
        } catch (Throwable ignored) {
        }
        try {
            Object value = invokeNoArgs(seekBar, "getProgress");
            if (value instanceof Integer) return nativeProgressToVolume(seekBar, (Integer) value);
        } catch (Throwable ignored) {
        }
        return -1;
    }

    private static int nativeProgressToVolume(Object seekBar, int progress) {
        try {
            Object maxVolume = invokeNoArgs(seekBar, "getMaxVolume");
            if (maxVolume instanceof Integer && (Integer) maxVolume > 0) {
                return clampVolume(Math.round(progress * 100f / (Integer) maxVolume));
            }
        } catch (Throwable ignored) {
        }
        try {
            Object max = invokeNoArgs(seekBar, "getMax");
            if (max instanceof Integer && (Integer) max > 0) {
                return clampVolume(Math.round(progress * 100f / (Integer) max));
            }
        } catch (Throwable ignored) {
        }
        return clampVolume(Math.round(progress / (float) OPLUS_VOLUME_SCALE));
    }

    private static int clampVolume(int volume) {
        return Math.max(0, Math.min(100, volume));
    }

    private static void bindOplusPhoneReturnRow(Object holder)
            throws ReflectiveOperationException {
        Context context = (Context) findFieldValue(holder, "context");
        View container = (View) findFieldValue(holder, "mainContent");
        TextView subtitle = (TextView) findFieldValue(holder, "subTitleText");
        subtitle.setText("点按停止 MiPlay 并返回本机");
        subtitle.setVisibility(View.VISIBLE);
        hideHolderView(holder, "seekBar");
        container.setOnClickListener(view -> stopMiPlay(context));
    }

    private static void captureOplusPhoneRowStyle(Object holder)
            throws ReflectiveOperationException {
        View container = (View) findFieldValue(holder, "mainContent");
        View iconArea = (View) findFieldValue(holder, "iconAreaLayout");
        TextView title = (TextView) findFieldValue(holder, "titleText");
        capturePhoneRowStyle(container, iconArea, title);
    }

    private static void capturePhoneRowStyle(View container, View iconArea, TextView title) {
        Drawable itemBackground = container.getBackground();
        Drawable iconBackground = iconArea.getBackground();
        if (itemBackground != null && itemBackground.getConstantState() != null) {
            phoneItemBackgroundState = itemBackground.getConstantState();
        }
        if (iconBackground != null && iconBackground.getConstantState() != null) {
            phoneIconBackgroundState = iconBackground.getConstantState();
        }
        phoneTitleColors = title.getTextColors();
    }

    private static void clearViewBackground(View view) {
        view.setBackground(null);
        view.setBackgroundTintList(null);
    }

    private static void applyPhoneRowStyle(
            Object holder,
            Context context,
            View container,
            View iconArea) {
        Drawable itemBackground = newDrawable(context, phoneItemBackgroundState);
        if (itemBackground != null) {
            container.setBackground(itemBackground);
        } else if (!applyOplusStaticBackground(holder, container)) {
            // A recycled holder must not retain the selected background from a native row.
            clearViewBackground(container);
        }

        Drawable iconBackground = newDrawable(context, phoneIconBackgroundState);
        if (iconBackground != null) {
            iconArea.setBackground(iconBackground);
        } else {
            clearViewBackground(iconArea);
        }
    }

    private static boolean applyOplusStaticBackground(
            Object holder,
            View container) {
        try {
            Method method = holder.getClass().getDeclaredMethod("getBackgroundRes", boolean.class);
            method.setAccessible(true);
            // Despite its name, the native method returns a resolved theme color, not a res id.
            Object value = method.invoke(holder, false);
            if (!(value instanceof Integer)) return false;
            Context context = container.getContext();
            int backgroundId = context.getResources().getIdentifier(
                    "oplus_media_smooth_corners_gradient_drawable", "drawable", SYSTEM_UI_PACKAGE);
            if (backgroundId == 0) return false;
            Drawable background = context.getDrawable(backgroundId).mutate();
            if (!(background instanceof GradientDrawable)) return false;
            ((GradientDrawable) background).setColor((Integer) value);
            container.setBackgroundTintList(null);
            container.setBackground(background);
            return true;
        } catch (Throwable error) {
            log("apply ColorOS static row background failed: " + error);
            return false;
        }
    }

    private static Drawable newDrawable(Context context, Drawable.ConstantState state) {
        return state == null ? null : state.newDrawable(context.getResources()).mutate();
    }

    private static void refreshSpeakers(Context context) {
        refreshSpeakers(context, 0);
    }

    private static void refreshSpeakers(Context context, int attempt) {
        if (visibleOutputPage.get() == null) return;
        if (!SPEAKER_REFRESH_IN_FLIGHT.compareAndSet(false, true)) return;
        DISCOVERY_EXECUTOR.execute(() -> {
            List<Speaker> loaded = new ArrayList<>();
            try (Cursor cursor = context.getContentResolver().query(
                    SPEAKERS_URI,
                    null,
                    null,
                    null,
                    null)) {
                if (cursor != null) {
                    int id = cursor.getColumnIndexOrThrow("id");
                    int name = cursor.getColumnIndexOrThrow("name");
                    int host = cursor.getColumnIndexOrThrow("host");
                    while (cursor.moveToNext()) {
                        loaded.add(new Speaker(
                                cursor.getString(id),
                                cursor.getString(name),
                                cursor.getString(host),
                                false, "idle", -1));
                    }
                }
                log("discovered " + loaded.size() + " MiPlay speakers");
            } catch (Throwable error) {
                log("speaker query failed: " + error);
            } finally {
                SPEAKER_REFRESH_IN_FLIGHT.set(false);
            }
            Bundle status = readProviderStatus(context);
            MAIN_HANDLER.post(() -> {
                // Discovery owns names/addresses only. All live state comes from a versioned
                // snapshot and all writes are serialized on the same thread as touch events.
                if (!loaded.isEmpty()) {
                    speakers = Collections.unmodifiableList(CastUiSync.stableOrder(
                            speakers, loaded, SystemUiHookEntry::speakerKey,
                            (old, fresh) -> new Speaker(old.id, fresh.name, fresh.host,
                                    old.selected, old.state, old.volume),
                            old -> old.selected));
                }
                applyProviderStatus(status);
                // A newer fast snapshot may have won while discovery was running.
                applyProviderStatus(latestStatus);
                notifyAdapters();
                refreshVisibleTopVolume(context);
                updatePreparingRefresh(context);
            });
            if (systemUiEnabled && loaded.isEmpty() && attempt < DISCOVERY_RETRY_LIMIT) {
                int nextAttempt = attempt + 1;
                log("MiPlay discovery empty, retry " + nextAttempt + "/"
                        + DISCOVERY_RETRY_LIMIT);
                MAIN_HANDLER.postDelayed(
                        () -> refreshSpeakers(context, nextAttempt),
                        DISCOVERY_RETRY_DELAY_MILLISECONDS);
            }
        });
    }

    private static Bundle readProviderStatus(Context context) {
        try {
            return context.getContentResolver().call(SPEAKERS_URI, METHOD_STATUS, null, null);
        } catch (Throwable error) {
            log("provider status query failed: " + error);
            return null;
        }
    }

    private static boolean applyProviderStatus(Bundle status) {
        try {
            if (status == null) return false;
            long revision = status.getLong(KEY_REVISION, 0L);
            long epoch = status.getLong(KEY_EPOCH, 0L);
            String sessionId = status.getString(KEY_SESSION_ID);
            if (!STATUS_GATE.accept(epoch, revision)) {
                log("ignored stale cast status revision " + revision + " < " + lastAppliedRevision);
                return false;
            }
            if (epoch != lastAppliedEpoch || !Objects.equals(lastAppliedSessionId, sessionId)) {
                VOLUME_EDITS.clear();
                GROUP_DRAG_BASELINE.clear();
            }
            if (lastAppliedEpoch != Long.MIN_VALUE && epoch != lastAppliedEpoch) SELECTION_EDITS.clear();
            latestStatus = status;
            boolean enabled = status.getBoolean(KEY_ENABLED, true);
            String state = status.getString(KEY_STATE, "idle");
            ArrayList<String> activeIds = status.getStringArrayList(KEY_RENDERER_IDS);
            if (activeIds == null) activeIds = new ArrayList<>();
            ArrayList<String> activeHosts = status.getStringArrayList(KEY_RENDERER_HOSTS);
            if (activeHosts == null) activeHosts = new ArrayList<>();
            ArrayList<String> activeStates = status.getStringArrayList(KEY_RENDERER_STATES);
            if (activeStates == null) activeStates = new ArrayList<>();
            ArrayList<Integer> activeVolumes = status.getIntegerArrayList(KEY_RENDERER_VOLUMES);
            if (activeVolumes == null) activeVolumes = new ArrayList<>();
            ArrayList<Integer> pendingVolumes = status.getIntegerArrayList(KEY_RENDERER_PENDING_VOLUMES);
            if (pendingVolumes == null) pendingVolumes = new ArrayList<>();
            List<Speaker> updated = new ArrayList<>();
            List<String> selectedOrder = new ArrayList<>();
            boolean changed = enabled != systemUiEnabled;
            systemUiEnabled = enabled;
            for (Speaker speaker : speakers) {
                int activeIndex = activeIndex(speaker, activeIds, activeHosts);
                boolean selected = activeIndex >= 0;
                CastUiSync.SelectionEdit selectionEdit = SELECTION_EDITS.get(speakerKey(speaker));
                if (selectionEdit != null) {
                    selected = selectionEdit.resolve(selected, revision, SystemClock.elapsedRealtime());
                    if (selectionEdit.isSettled()) SELECTION_EDITS.remove(speakerKey(speaker));
                }
                String speakerState = selected
                        ? valueAt(activeStates, activeIndex, "connecting")
                        : "idle";
                int confirmedVolume = valueAt(activeVolumes, activeIndex, -1);
                int pendingVolume = valueAt(pendingVolumes, activeIndex, -1);
                if (!selected) VOLUME_EDITS.remove(speakerKey(speaker));
                int volume = selected ? volumeEdit(speaker).resolve(confirmedVolume,
                        pendingVolume, revision, SystemClock.elapsedRealtime()) : -1;
                changed |= selected != speaker.selected || !speakerState.equals(speaker.state)
                        || volume != speaker.volume;
                updated.add(speaker.withState(
                        selected,
                        speakerState,
                        volume));
            }
            for (String activeId : activeIds) {
                if (!activeId.isEmpty() && !selectedOrder.contains(activeId)) {
                    selectedOrder.add(activeId);
                }
            }
            speakers = Collections.unmodifiableList(updated);
            if (!SELECTED_ORDER.equals(selectedOrder)) {
                changed = true;
                SELECTED_ORDER.clear();
                SELECTED_ORDER.addAll(selectedOrder);
            }
            if (changed) log("applied live cast status " + state + " to " + selectedOrder.size()
                    + " MiPlay speaker(s)");
            lastAppliedSessionId = sessionId;
            lastAppliedRevision = revision;
            lastAppliedEpoch = epoch;
            return changed;
        } catch (Throwable error) {
            log("provider status query failed: " + error);
            return false;
        }
    }

    private static int activeIndex(
            Speaker speaker,
            List<String> activeIds,
            List<String> activeHosts) {
        for (int index = 0; index < activeIds.size(); index++) {
            if (speaker.id.equals(activeIds.get(index))) return index;
        }
        for (int index = 0; index < activeHosts.size(); index++) {
            if (!speaker.host.isEmpty() && speaker.host.equals(activeHosts.get(index))) return index;
        }
        return -1;
    }

    private static String valueAt(List<String> values, int index, String fallback) {
        return index >= 0 && index < values.size() && values.get(index) != null
                ? values.get(index) : fallback;
    }

    private static int valueAt(List<Integer> values, int index, int fallback) {
        return index >= 0 && index < values.size() && values.get(index) != null
                ? values.get(index) : fallback;
    }

    private static void updatePreparingRefresh(Context context) {
        boolean preparing = false;
        for (Speaker speaker : speakerSnapshot()) {
            if ("preparing".equals(speaker.state) || "connecting".equals(speaker.state)) {
                preparing = true;
                break;
            }
        }
        if (!preparing) {
            preparingDeadlineElapsedRealtime = 0L;
            return;
        }

        long now = SystemClock.elapsedRealtime();
        if (preparingDeadlineElapsedRealtime == 0L) {
            preparingDeadlineElapsedRealtime = now + PREPARING_TIMEOUT_MILLISECONDS;
        }
        if (now >= preparingDeadlineElapsedRealtime) {
            preparingDeadlineElapsedRealtime = 0L;
            log("MiPlay connection state did not settle before local UI timeout");
            return;
        }
        if (!PREPARING_REFRESH_SCHEDULED.compareAndSet(false, true)) return;
        MAIN_HANDLER.postDelayed(() -> {
            PREPARING_REFRESH_SCHEDULED.set(false);
            refreshSpeakerStatus(context);
        }, PREPARING_REFRESH_DELAY_MILLISECONDS);
    }

    private static void launchSelection(Context context, Speaker speaker) {
        try {
            Intent intent = new Intent(ACTION_SELECTION)
                    .setComponent(new ComponentName(APP_PACKAGE, APP_ACTIVITY))
                    .putExtra(EXTRA_RENDERER_ID, speaker.id)
                    .putExtra(EXTRA_RENDERER_NAME, speaker.name)
                    .putExtra(EXTRA_RENDERER_HOST, speaker.host)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK
                            | Intent.FLAG_ACTIVITY_SINGLE_TOP
                            | Intent.FLAG_ACTIVITY_CLEAR_TOP);
            context.startActivity(intent);
            log("selection requested for " + speaker.name);
        } catch (Throwable error) {
            log("selection launch failed: " + error);
        }
    }

    private static void toggleSpeaker(Context context, Speaker speaker) {
        if (SELECTION_EDITS.containsKey(speakerKey(speaker))) return;
        if ("preparing".equals(speaker.state) || "connecting".equals(speaker.state)) return;
        if (speaker.selected) {
            if (selectedSpeakerCount() <= 1) {
                stopMiPlay(context);
            } else {
                rememberSelection(context, speaker, false);
                SELECTED_ORDER.remove(speaker.id);
                updateSpeaker(speaker.id, false, "idle", speaker.volume);
                sendRendererControl(context, ACTION_REMOVE_RENDERER, speaker);
                notifyAdapters();
            }
            return;
        }
        if (!systemUiEnabled || selectedSpeakerCount() >= MAX_MIPLAY_RECEIVERS) return;

        boolean firstSelection = selectedSpeakerCount() == 0;
        rememberSelection(context, speaker, true);
        if (firstSelection) SELECTED_ORDER.clear();
        if (!SELECTED_ORDER.contains(speaker.id)) SELECTED_ORDER.add(speaker.id);
        preparingDeadlineElapsedRealtime =
                SystemClock.elapsedRealtime() + PREPARING_TIMEOUT_MILLISECONDS;
        updateSpeaker(speaker.id, true, "connecting", normalizedVolume(speaker));
        notifyAdapters();
        if (firstSelection) {
            sendRendererControl(context, ACTION_ROOT_START, speaker);
        } else {
            sendRendererControl(context, ACTION_ADD_RENDERER, speaker);
        }
        MAIN_HANDLER.postDelayed(() -> {
            refreshSpeakers(context);
        }, 1_800L);
    }

    private static void stopMiPlay(Context context) {
        try {
            sendControlBroadcast(context, new Intent(ACTION_STOP));
            preparingDeadlineElapsedRealtime = 0L;
            SELECTED_ORDER.clear();
            List<Speaker> updated = new ArrayList<>();
            for (Speaker speaker : speakerSnapshot()) {
                if (speaker.selected) rememberSelection(context, speaker, false);
                updated.add(speaker.withSelected(false, "idle"));
            }
            speakers = Collections.unmodifiableList(updated);
            notifyAdapters();
        } catch (Throwable error) {
            log("stop request failed: " + error);
        }
    }

    private static void sendRendererControl(Context context, String action, Speaker speaker) {
        Intent intent = new Intent(action)
                .putExtra(EXTRA_RENDERER_ID, ACTION_REMOVE_RENDERER.equals(action)
                        ? controlRendererId(speaker) : speaker.id)
                .putExtra(EXTRA_RENDERER_NAME, speaker.name)
                .putExtra(EXTRA_RENDERER_HOST, speaker.host)
                .putExtra(EXTRA_REQUEST_ID, UUID.randomUUID().toString());
        sendControlBroadcast(context, intent);
    }

    private static void rememberSelection(Context context, Speaker speaker, boolean selected) {
        SELECTION_EDITS.put(speakerKey(speaker), new CastUiSync.SelectionEdit(
                selected, lastAppliedRevision, SystemClock.elapsedRealtime()));
        MAIN_HANDLER.postDelayed(() -> refreshSpeakerStatus(context), PREPARING_TIMEOUT_MILLISECONDS + 50);
    }

    private static void sendVolume(Context context, int volume, String rendererId) {
        // Resolve the group once, using the drag-start balance, then send absolute per-device
        // targets. A slow ACK from one receiver cannot retarget or rescale the other receiver.
        if (rendererId == null) {
            if (GROUP_DRAG_BASELINE.isEmpty()) updateSelectedVolumes(volume);
            for (Speaker speaker : new ArrayList<>(speakers)) {
                if (speaker.selected && GROUP_DRAG_BASELINE.containsKey(speakerKey(speaker))) {
                    sendVolume(context, speaker.volume, speaker.id);
                }
            }
            GROUP_DRAG_BASELINE.clear();
            return;
        }
        Speaker speaker = findSpeaker(rendererId);
        if (speaker == null || !speaker.selected || volume < 0) return;
        CastUiSync.VolumeEdit edit = volumeEdit(speaker);
        edit.preview(volume);
        edit.commit(lastAppliedRevision, SystemClock.elapsedRealtime());
        Intent intent = new Intent(ACTION_SET_VOLUME)
                .putExtra(EXTRA_VOLUME, Math.max(0, Math.min(100, volume)))
                .putExtra(EXTRA_REQUEST_ID, UUID.randomUUID().toString())
                .putExtra(EXTRA_RENDERER_ID, controlRendererId(speaker));
        sendControlBroadcast(context, intent);
        MAIN_HANDLER.postDelayed(() -> refreshSpeakerStatus(context), 150);
        MAIN_HANDLER.postDelayed(() -> refreshSpeakerStatus(context),
                CastUiSync.VolumeEdit.ACK_TIMEOUT_MS + 50);
    }

    private static void sendControlBroadcast(Context context, Intent intent) {
        try {
            intent.setComponent(new ComponentName(APP_PACKAGE, CONTROL_RECEIVER));
            context.sendBroadcast(intent);
        } catch (Throwable error) {
            log("SystemUI control broadcast failed: " + error);
        }
    }

    private static Object extractMediaDevice(Object mediaItem) {
        if (mediaItem == null) return null;
        try {
            Object value = invokeNoArgs(mediaItem, "getMediaDevice");
            // Android 16 returns Optional<MediaDevice>; Android 17 DeviceMediaItem returns MediaDevice directly.
            return value instanceof Optional ? ((Optional<?>) value).orElse(null) : value;
        } catch (Throwable ignored) {
            return null;
        }
    }

    private static boolean isPhoneMediaItem(Object adapter, int position) {
        try {
            List<?> mediaItems = mediaItemList(adapter);
            if (position < 0 || position >= mediaItems.size()) return false;
            Object device = extractMediaDevice(mediaItems.get(position));
            if (device == null) return false;
            String className = device.getClass().getName().toLowerCase(Locale.ROOT);
            return className.contains("phonemediadevice")
                    || className.contains("builtin")
                    || className.contains("wiredmediadevice");
        } catch (Throwable ignored) {
            return false;
        }
    }

    private static void rememberAdapter(Object adapter) {
        if (adapter == null) return;
        for (WeakReference<Object> reference : ADAPTERS) {
            if (reference.get() == adapter) return;
        }
        ADAPTERS.add(new WeakReference<>(adapter));
    }

    private static void notifyAdapters() {
        if (VOLUME_DRAGGING.get()) {
            log("skipped adapter rebind while volume is being dragged");
            return;
        }
        View recycler = null;
        Object page = visibleOutputPage.get();
        if (page != null) {
            try {
                Object value = findFieldValue(page, "devicesRecyclerView");
                if (value instanceof View) {
                    recycler = (View) value;
                    rememberAdapter(invokeNoArgs(value, "getAdapter"));
                }
            } catch (Throwable error) {
                log("output recycler lookup failed: " + error);
            }
        }
        Iterator<WeakReference<Object>> iterator = ADAPTERS.iterator();
        while (iterator.hasNext()) {
            WeakReference<Object> reference = iterator.next();
            Object adapter = reference.get();
            if (adapter == null) {
                ADAPTERS.remove(reference);
                continue;
            }
            try {
                Method notify = adapter.getClass().getMethod("notifyDataSetChanged");
                notify.invoke(adapter);
            } catch (Throwable error) {
                log("adapter refresh failed: " + error);
            }
        }
        if (recycler != null) recycler.requestLayout();
        log("refreshed " + ADAPTERS.size() + " output adapter(s), "
                + speakers.size() + " MiPlay speaker(s)");
    }

    private static boolean hasSelectedSpeaker() {
        for (Speaker speaker : speakerSnapshot()) {
            if (speaker.selected) return true;
        }
        return false;
    }

    private static int selectedSpeakerCount() {
        int count = 0;
        for (Speaker speaker : speakerSnapshot()) {
            if (speaker.selected) count++;
        }
        return count;
    }

    private static int normalizedVolume(Speaker speaker) {
        return speaker.volume >= 0 ? Math.max(0, Math.min(100, speaker.volume)) : -1;
    }

    private static int selectedMasterVolume() {
        int maximum = -1;
        for (Speaker speaker : speakerSnapshot()) {
            if (!speaker.selected) continue;
            int volume = normalizedVolume(speaker);
            if (volume < 0 || "connecting".equals(speaker.state)
                    || "preparing".equals(speaker.state) || "error".equals(speaker.state)) return -1;
            maximum = Math.max(maximum, volume);
        }
        return maximum;
    }

    private static Speaker findSpeaker(String id) {
        for (Speaker speaker : speakerSnapshot()) {
            if (speaker.id.equals(id)) return speaker;
        }
        return null;
    }

    private static void updateSpeaker(String id, boolean selected, String state, int volume) {
        List<Speaker> updated = new ArrayList<>();
        for (Speaker speaker : speakerSnapshot()) {
            updated.add(speaker.id.equals(id)
                    ? speaker.withState(selected, state, volume)
                    : speaker);
        }
        speakers = Collections.unmodifiableList(updated);
    }

    private static void updateSpeakerVolume(String id, int volume) {
        Speaker speaker = findSpeaker(id);
        if (speaker == null) return;
        volumeEdit(speaker).preview(volume);
        updateSpeaker(id, speaker.selected, speaker.state, volume);
    }

    private static void updateSelectedVolumes(int volume) {
        if (GROUP_DRAG_BASELINE.isEmpty()) {
            for (Speaker speaker : speakers) {
                if (speaker.selected && speaker.volume >= 0) {
                    GROUP_DRAG_BASELINE.put(speakerKey(speaker), speaker.volume);
                }
            }
        }
        int master = 0;
        for (int initial : GROUP_DRAG_BASELINE.values()) master = Math.max(master, initial);
        List<Speaker> updated = new ArrayList<>();
        for (Speaker speaker : speakerSnapshot()) {
            Integer initial = GROUP_DRAG_BASELINE.get(speakerKey(speaker));
            if (speaker.selected && initial != null) {
                int target = CastUiSync.scaledVolume(initial, master, volume);
                volumeEdit(speaker).preview(target);
                updated.add(speaker.withState(true, speaker.state, target));
            } else updated.add(speaker);
        }
        speakers = Collections.unmodifiableList(updated);
    }

    private static String speakerKey(Speaker speaker) {
        return speaker.host.isEmpty() ? speaker.id : speaker.host;
    }

    private static CastUiSync.VolumeEdit volumeEdit(Speaker speaker) {
        return VOLUME_EDITS.computeIfAbsent(speakerKey(speaker), ignored -> new CastUiSync.VolumeEdit());
    }

    private static String controlRendererId(Speaker speaker) {
        if (latestStatus != null) {
            ArrayList<String> ids = latestStatus.getStringArrayList(KEY_RENDERER_IDS);
            ArrayList<String> hosts = latestStatus.getStringArrayList(KEY_RENDERER_HOSTS);
            if (ids != null && hosts != null) {
                return valueAt(ids, activeIndex(speaker, ids, hosts), speaker.id);
            }
        }
        return speaker.id;
    }

    private static String speakerSubtitle(Speaker speaker) {
        if ("preparing".equals(speaker.state) || "connecting".equals(speaker.state)) {
            return "正在连接 · " + speaker.host;
        }
        if ("streaming".equals(speaker.state)) return "正在投送 · " + speaker.host;
        if ("paused".equals(speaker.state)) return "已暂停 · " + speaker.host;
        if ("error".equals(speaker.state)) return "连接异常 · " + speaker.host;
        if (speaker.selected) return "MiPlay 已选择 · " + speaker.host;
        return "MiPlay · " + speaker.host;
    }

    private static int baseItemCount(Object adapter) throws ReflectiveOperationException {
        return mediaItemList(adapter).size();
    }

    private static List<?> mediaItemList(Object adapter) throws ReflectiveOperationException {
        Object value = findFieldValue(adapter, "mMediaItemList");
        return value instanceof List ? (List<?>) value : Collections.emptyList();
    }

    private static boolean isOplusAdapter(Object adapter) {
        return adapter != null
                && "com.oplus.systemui.media.output.OplusMediaOutputAdapter"
                .equals(adapter.getClass().getName());
    }

    private static List<Speaker> speakerSnapshot() {
        List<Speaker> current = speakers;
        if (systemUiEnabled) return current;
        List<Speaker> active = new ArrayList<>();
        for (Speaker speaker : current) {
            if (speaker.selected || "preparing".equals(speaker.state)
                    || "connecting".equals(speaker.state)) active.add(speaker);
        }
        return active;
    }

    private static void hideHolderView(Object holder, String fieldName)
            throws ReflectiveOperationException {
        Object value = findFieldValue(holder, fieldName);
        if (value instanceof View) ((View) value).setVisibility(View.GONE);
    }

    private static Object findFieldValue(Object target, String fieldName)
            throws ReflectiveOperationException {
        Field field = findField(target.getClass(), fieldName);
        field.setAccessible(true);
        return field.get(target);
    }

    private static void setFieldValue(Object target, String fieldName, Object value)
            throws ReflectiveOperationException {
        Field field = findField(target.getClass(), fieldName);
        field.setAccessible(true);
        field.set(target, value);
    }

    private static Field findField(Class<?> type, String name) throws NoSuchFieldException {
        Class<?> cursor = type;
        while (cursor != null) {
            try {
                return cursor.getDeclaredField(name);
            } catch (NoSuchFieldException ignored) {
                cursor = cursor.getSuperclass();
            }
        }
        throw new NoSuchFieldException(type.getName() + "." + name);
    }

    private static Object invokeNoArgs(Object target, String methodName)
            throws ReflectiveOperationException {
        Method method = findMethod(target.getClass(), methodName);
        method.setAccessible(true);
        return method.invoke(target);
    }

    private static Object invokeOneIntArg(Object target, String methodName, int value)
            throws ReflectiveOperationException {
        Method method = findOneArgMethod(target.getClass(), methodName);
        method.setAccessible(true);
        return method.invoke(target, value);
    }

    private static Object invokeOneArg(Object target, String methodName, Object value)
            throws ReflectiveOperationException {
        Method method = findOneArgMethod(target.getClass(), methodName);
        method.setAccessible(true);
        return method.invoke(target, value);
    }

    private static Method findMethodWithFirstArg(Class<?> type, String name, Class<?> firstArgType)
            throws NoSuchMethodException {
        Class<?> cursor = type;
        while (cursor != null) {
            for (Method method : cursor.getDeclaredMethods()) {
                Class<?>[] params = method.getParameterTypes();
                if (method.getName().equals(name)
                        && params.length == 2
                        && params[0].isAssignableFrom(firstArgType)
                        && params[1] == int.class) {
                    return method;
                }
            }
            cursor = cursor.getSuperclass();
        }
        throw new NoSuchMethodException(type.getName() + "." + name + "(" + firstArgType.getName() + ", int)");
    }

    private static Method findMethod(Class<?> type, String name) throws NoSuchMethodException {
        Class<?> cursor = type;
        while (cursor != null) {
            for (Method method : cursor.getDeclaredMethods()) {
                if (method.getName().equals(name) && method.getParameterCount() == 0) return method;
            }
            cursor = cursor.getSuperclass();
        }
        throw new NoSuchMethodException(type.getName() + "." + name);
    }

    private static Method findOneArgMethod(Class<?> type, String name)
            throws NoSuchMethodException {
        Class<?> cursor = type;
        while (cursor != null) {
            for (Method method : cursor.getDeclaredMethods()) {
                if (method.getName().equals(name) && method.getParameterCount() == 1) {
                    return method;
                }
            }
            cursor = cursor.getSuperclass();
        }
        throw new NoSuchMethodException(type.getName() + "." + name);
    }

    private static void log(String message) {
        SystemUiHookEntry current = instance;
        if (current != null) {
            current.log(android.util.Log.INFO, TAG, message);
        } else {
            android.util.Log.i(TAG, message);
        }
    }

    private interface VolumeListener {
        void onChanged(int volume);

        void onStopped(int volume);
    }

    private static final class Speaker {
        final String id;
        final String name;
        final String host;
        final boolean selected;
        final String state;
        final int volume;

        Speaker(String id, String name, String host, boolean selected, String state, int volume) {
            this.id = id;
            this.name = name;
            this.host = host;
            this.selected = selected;
            this.state = state;
            this.volume = volume;
        }

        Speaker withSelected(boolean newSelected, String newState) {
            return new Speaker(id, name, host, newSelected, newState, volume);
        }

        Speaker withState(boolean newSelected, String newState, int newVolume) {
            return new Speaker(id, name, host, newSelected, newState, newVolume);
        }
    }
}
