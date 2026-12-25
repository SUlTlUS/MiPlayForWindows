package com.suitius.dlnacast

import android.content.Intent
import android.os.Build
import android.os.Bundle
import android.os.SystemClock
import android.view.HapticFeedbackConstants
import android.view.View
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material.CircularProgressIndicator
import androidx.compose.material.Icon
import androidx.compose.material.Text
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Check
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInWindow
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.suitius.dlnacast.audio.AudioChannelRoute
import com.suitius.dlnacast.audio.CaptureSourceCatalog
import com.suitius.dlnacast.model.DlnaRenderer
import com.suitius.dlnacast.network.SsdpDiscovery
import com.suitius.dlnacast.service.CastPreferences
import com.suitius.dlnacast.service.CastProtocol
import com.suitius.dlnacast.service.CastService
import com.suitius.dlnacast.service.CastStateStore
import com.suitius.dlnacast.service.CastStatus
import com.suitius.dlnacast.service.activeRendererIds
import com.suitius.dlnacast.service.controlFor
import com.suitius.dlnacast.service.displayVolume
import com.suitius.dlnacast.service.receiverControls
import com.suitius.dlnacast.systemui.CastUiSync
import com.suitius.dlnacast.systemui.SystemUiBridgeProvider
import com.suitius.dlnacast.systemui.SystemUiCastPreferences
import com.suitius.dlnacast.systemui.stableRendererOrder
import com.suitius.dlnacast.systemui.systemUiRenderers
import com.suitius.dlnacast.systemui.systemUiStartIntent
import com.suitius.dlnacast.ui.template.AppAppearanceHost
import com.suitius.dlnacast.ui.template.AppListTypography
import com.suitius.dlnacast.ui.template.AppPageTheme
import com.suitius.dlnacast.ui.template.AppTab
import com.suitius.dlnacast.ui.template.ConfigureSystemBars
import com.suitius.dlnacast.ui.template.LocalAppAppearance
import com.suitius.dlnacast.ui.template.MaterialStyle
import com.suitius.dlnacast.ui.template.NativeOptionPopupMenu
import com.suitius.dlnacast.ui.template.OptionPopupRow
import com.suitius.dlnacast.ui.template.OptionPopupValue
import com.suitius.dlnacast.ui.template.TemplateInspectorSheet
import com.suitius.dlnacast.ui.template.TemplateListRows
import com.suitius.dlnacast.ui.template.TemplatePageScaffold
import com.suitius.dlnacast.ui.template.TemplateSlider
import com.suitius.dlnacast.ui.template.TemplateSwitchRow
import com.suitius.dlnacast.ui.template.TemplateTabPageTransition
import dev.liquidglass.GlassBackdropProvider
import dev.liquidglass.GlassMenuAction
import dev.liquidglass.GlassMenuMaterialScope
import dev.liquidglass.GlassMorphMenu
import dev.liquidglass.currentGlassHighlight
import dev.liquidglass.ios27.Ios27ListRow
import dev.liquidglass.ios27.Ios27ListSection
import dev.liquidglass.ios27.Ios27PageContent
import dev.liquidglass.ios27.Ios27PageHeader
import dev.liquidglass.ios27.Ios27Tokens
import dev.liquidglass.ios27.LocalIos27ListTypography
import dev.liquidglass.ios27.LocalIos27PageColors
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.decorView.isForceDarkAllowed = false
        setContent {
            AppAppearanceHost(this) {
                CompositionLocalProvider(LocalIos27ListTypography provides AppListTypography) {
                    CastMainScreen(
                        activity = this,
                        onStartCast = ::requestCastPermissions,
                        onStopCast = { startService(CastService.stopIntent(this)) },
                        onPauseCast = { startService(CastService.pauseIntent(this)) },
                        onResumeCast = { startService(CastService.resumeIntent(this)) },
                        onSetVolume = { volume, rendererId ->
                            startService(CastService.setVolumeIntent(this, volume, rendererId))
                        },
                        onAddRenderer = { renderer ->
                            startService(CastService.addRendererIntent(this, renderer))
                        },
                        onRemoveRenderer = { rendererId ->
                            startService(CastService.removeRendererIntent(this, rendererId))
                        },
                        onSetCaptureUid = { uid ->
                            startService(CastService.setCaptureUidIntent(this, uid))
                        },
                        onOpenSettings = {
                            startActivity(Intent(this, SystemUiSettingsActivity::class.java))
                        },
                    )
                }
            }
        }
        handleSystemUiSelection(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleSystemUiSelection(intent)
    }

    private fun handleSystemUiSelection(intent: Intent?) {
        if (intent?.action != SystemUiBridgeProvider.ACTION_SYSTEM_UI_SELECTION) return
        val renderer = SystemUiBridgeProvider.consumePendingSelection(
            intent.getStringExtra(SystemUiBridgeProvider.EXTRA_NONCE),
        ) ?: rendererFromSystemUiIntent(intent) ?: return
        val serviceIntent = systemUiStartIntent(this, renderer) ?: return
        ContextCompat.startForegroundService(this, serviceIntent)
    }

    private fun rendererFromSystemUiIntent(intent: Intent): DlnaRenderer? {
        val id = intent.getStringExtra(SystemUiBridgeProvider.EXTRA_RENDERER_ID) ?: return null
        val name = intent.getStringExtra(SystemUiBridgeProvider.EXTRA_RENDERER_NAME) ?: return null
        val host = intent.getStringExtra(SystemUiBridgeProvider.EXTRA_RENDERER_HOST) ?: return null
        return DlnaRenderer(
            id = id,
            name = name,
            descriptionUrl = "miplay://$host",
            host = host,
            avTransportControlUrl = "",
            renderingControlUrl = null,
            connectionManagerControlUrl = null,
        )
    }

    private fun requestCastPermissions(
        renderers: List<DlnaRenderer>,
        protocol: CastProtocol,
        captureUid: Int?,
        channelRoutes: List<AudioChannelRoute>,
        playbackDelayMicroseconds: Int,
    ) {
        ContextCompat.startForegroundService(
            this,
            CastService.rootStartIntent(
                context = this,
                renderers = renderers,
                protocol = protocol,
                channelRoutes = channelRoutes,
                playbackDelayMicroseconds = playbackDelayMicroseconds,
            ),
        )
    }
}

private const val MAX_MIPLAY_RECEIVERS = 63

@Composable
private fun CastMainScreen(
    activity: MainActivity,
    onStartCast: (List<DlnaRenderer>, CastProtocol, Int?, List<AudioChannelRoute>, Int) -> Unit,
    onStopCast: () -> Unit,
    onPauseCast: () -> Unit,
    onResumeCast: () -> Unit,
    onSetVolume: (Int, String?) -> Unit,
    onAddRenderer: (DlnaRenderer) -> Unit,
    onRemoveRenderer: (String) -> Unit,
    onSetCaptureUid: (Int?) -> Unit,
    onOpenSettings: () -> Unit,
) {
    val context = LocalContext.current
    val dark = isSystemInDarkTheme()
    val appearance = LocalAppAppearance.current
    val scope = rememberCoroutineScope()
    val discovery = remember(context) { SsdpDiscovery(context) }
    val preferences = remember(context) { CastPreferences(context) }
    val systemUiPrefs = remember(context) { SystemUiCastPreferences(context) }
    val castStatus by CastStateStore.status.collectAsStateWithLifecycle()

    var renderers by remember { mutableStateOf<List<DlnaRenderer>>(emptyList()) }
    var selectedRendererIds by rememberSaveable {
        mutableStateOf(
            if (CastStateStore.status.value is CastStatus.Streaming ||
                CastStateStore.status.value is CastStatus.Preparing
            ) {
                preferences.rendererIds
            } else {
                emptyList()
            },
        )
    }
    var scanning by remember { mutableStateOf(false) }
    var discoveryError by remember { mutableStateOf<String?>(null) }
    var protocol by rememberSaveable { mutableStateOf(preferences.protocol) }
    val captureSources = remember(context) { CaptureSourceCatalog.load(context) }
    var selectedCaptureUid by rememberSaveable { mutableStateOf(preferences.captureUid) }
    var channelRoute by rememberSaveable { mutableStateOf(preferences.channelRoute) }
    var stereoSplit by rememberSaveable { mutableStateOf(preferences.stereoSplit) }
    var playbackDelayMilliseconds by rememberSaveable {
        mutableFloatStateOf(preferences.playbackDelayMilliseconds)
    }

    var tab by rememberSaveable { mutableIntStateOf(0) }
    val activeTab = tab.coerceIn(0, AppTab.entries.lastIndex)

    var captureSheetVisible by rememberSaveable { mutableStateOf(false) }
    var materialMenuOpen by remember { mutableStateOf(false) }
    var materialMenuMounted by remember { mutableStateOf(false) }
    var anchorRect by remember { mutableStateOf(Rect.Zero) }
    var anchorView by remember { mutableStateOf<View?>(null) }
    var modalOrigin by remember { mutableStateOf(Offset.Zero) }

    val castScroll = rememberScrollState()
    val audioScroll = rememberScrollState()
    val settingsScroll = rememberScrollState()

    val selectTab = rememberUpdatedState<(Int) -> Unit> { index ->
        materialMenuOpen = false
        materialMenuMounted = false
        if (index != tab) {
            tab = index
            activity.window.decorView.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
        }
    }
    val onTabSelected = remember { { index: Int -> selectTab.value(index) } }

    fun discover() {
        if (scanning) return
        scanning = true
        discoveryError = null
        scope.launch {
            runCatching { discovery.discover() }
                .onSuccess { found ->
                    renderers = stableRendererOrder(
                        renderers,
                        systemUiRenderers(
                            found,
                            castStatus,
                            castStatus.activeRendererIds().toSet(),
                            true,
                        ),
                    )
                }
                .onFailure { discoveryError = it.message ?: "搜索失败，请确认手机已连接 Wi-Fi" }
            if (renderers.isEmpty() && discoveryError == null) discoveryError = discovery.lastDiagnostics
            scanning = false
        }
    }

    LaunchedEffect(Unit) { discover() }
    LaunchedEffect(captureSources) {
        if (captureSources.none { it.uid == selectedCaptureUid }) selectedCaptureUid = null
    }
    LaunchedEffect(appearance.native) {
        if (appearance.native != null) materialMenuMounted = false
    }
    LaunchedEffect(castStatus, renderers) {
        if (castStatus is CastStatus.Idle) {
            selectedRendererIds = emptyList()
        } else {
            val activeIds = castStatus.activeRendererIds()
            if (activeIds.isNotEmpty()) {
                selectedRendererIds = activeIds.map { id ->
                    val host = castStatus.receiverControls().firstOrNull { it.rendererId == id }?.rendererHost
                    renderers.firstOrNull { it.id == id || (!host.isNullOrBlank() && it.host == host) }?.id ?: id
                }
            } else if (castStatus is CastStatus.Error) {
                selectedRendererIds = emptyList()
            }
        }
    }
    LaunchedEffect(
        protocol,
        selectedCaptureUid,
        channelRoute,
        playbackDelayMilliseconds,
        selectedRendererIds,
        stereoSplit,
    ) {
        preferences.save(
            protocol,
            selectedCaptureUid,
            channelRoute,
            playbackDelayMilliseconds.toInt(),
            selectedRendererIds,
            stereoSplit,
        )
    }

    fun startSelection(rendererIds: List<String>) {
        val selected = rendererIds.mapNotNull { id -> renderers.firstOrNull { it.id == id } }
        if (selected.isEmpty()) {
            onStopCast()
            return
        }
        onStartCast(
            selected,
            protocol,
            selectedCaptureUid,
            if (stereoSplit && selected.size == 2) {
                listOf(AudioChannelRoute.LeftAsMono, AudioChannelRoute.RightAsMono)
            } else {
                List(selected.size) { channelRoute }
            },
            playbackDelayMilliseconds.toInt() * 1_000,
        )
    }

    fun toggleRenderer(renderer: DlnaRenderer) {
        if (castStatus is CastStatus.Preparing) return
        val selected = renderer.id in selectedRendererIds
        if (castStatus is CastStatus.Streaming && protocol == CastProtocol.MIPLAY) {
            if (selected) {
                if (selectedRendererIds.size <= 1) {
                    selectedRendererIds = emptyList()
                    onStopCast()
                } else {
                    selectedRendererIds = selectedRendererIds - renderer.id
                    onRemoveRenderer(castStatus.controlFor(renderer.id, renderer.host)?.rendererId ?: renderer.id)
                }
            } else {
                selectedRendererIds += renderer.id
                onAddRenderer(renderer)
            }
            return
        }
        val updated = when {
            selected -> selectedRendererIds - renderer.id
            protocol == CastProtocol.DLNA -> listOf(renderer.id)
            selectedRendererIds.size < MAX_MIPLAY_RECEIVERS -> selectedRendererIds + renderer.id
            else -> selectedRendererIds.drop(1) + renderer.id
        }
        selectedRendererIds = updated
        startSelection(updated)
    }

    val selectedSource = captureSources.firstOrNull { it.uid == selectedCaptureUid }
        ?: CaptureSourceCatalog.systemWide
    val sessionActive = castStatus is CastStatus.Streaming || castStatus is CastStatus.Preparing

    AppPageTheme(dark) {
        ConfigureSystemBars(activity, dark)
        TemplatePageScaffold(
            scrollState = when (activeTab) {
                0 -> castScroll
                1 -> audioScroll
                else -> settingsScroll
            },
            dark = dark,
            selectedTabIndex = activeTab,
            onTabSelected = onTabSelected,
            onQuickAction = ::discover,
            modalContent = { backdrop ->
                TemplateInspectorSheet(
                    title = "音频来源",
                    visible = captureSheetVisible,
                    dark = dark,
                    backdrop = backdrop,
                    onDismiss = { captureSheetVisible = false },
                ) {
                    val colors = LocalIos27PageColors.current
                    Ios27ListSection {
                        TemplateListRows(captureSources) { source ->
                            val checked = source.uid == selectedCaptureUid
                            Ios27ListRow(
                                title = source.label,
                                detail = source.packageName,
                                modifier = Modifier.semantics { selected = checked },
                                disclosure = false,
                                onClick = {
                                    selectedCaptureUid = source.uid
                                    if ((castStatus as? CastStatus.Streaming)?.supportsCaptureSwitch == true) {
                                        onSetCaptureUid(source.uid)
                                    }
                                    captureSheetVisible = false
                                },
                                trailing = {
                                    if (checked) {
                                        Icon(
                                            Icons.Rounded.Check,
                                            contentDescription = "已选择",
                                            tint = colors.accent,
                                            modifier = Modifier.size(22.dp),
                                        )
                                    }
                                },
                            )
                        }
                    }
                }

                Box(Modifier.fillMaxSize().onGloballyPositioned { modalOrigin = it.positionInWindow() }) {
                    val currentMaterial = appearance.material
                    val onSelectMaterial: (MaterialStyle) -> Unit = { style ->
                        appearance.onMaterialChange(style)
                    }
                    if (appearance.native != null) {
                        NativeOptionPopupMenu(
                            expanded = materialMenuOpen,
                            anchorView = anchorView,
                            options = MaterialStyle.entries.map { it.title },
                            selectedIndex = MaterialStyle.entries.indexOf(currentMaterial),
                            onSelect = { id -> MaterialStyle.entries.getOrNull(id)?.let(onSelectMaterial) },
                            onDismissRequest = { materialMenuOpen = false },
                        )
                    } else {
                        val colors = LocalIos27PageColors.current
                        val actions = MaterialStyle.entries.map { candidate ->
                            GlassMenuAction(
                                text = candidate.title,
                                selected = candidate == currentMaterial,
                                onClick = {
                                    onSelectMaterial(candidate)
                                    materialMenuOpen = false
                                },
                            )
                        }
                        GlassBackdropProvider(backdrop) {
                            GlassMenuMaterialScope {
                                GlassMorphMenu(
                                    expanded = materialMenuOpen && anchorRect != Rect.Zero,
                                    anchor = anchorRect.translate(-modalOrigin),
                                    actions = actions,
                                    dark = dark,
                                    onDismiss = { materialMenuOpen = false },
                                    onReturnComplete = { if (!materialMenuOpen) materialMenuMounted = false },
                                    highlightStyle = currentGlassHighlight(),
                                    sourceSurface = { OptionPopupValue(currentMaterial.title, colors.secondaryLabel) },
                                    sourceContent = { OptionPopupValue(currentMaterial.title, colors.secondaryLabel) },
                                )
                            }
                        }
                    }
                }
            },
        ) { topPadding ->
            TemplateTabPageTransition(activeTab, Modifier.fillMaxSize()) { page ->
                Ios27PageContent(
                    modifier = Modifier
                        .fillMaxSize()
                        .verticalScroll(
                            when (page) {
                                0 -> castScroll
                                1 -> audioScroll
                                else -> settingsScroll
                            },
                        )
                        .padding(top = topPadding, bottom = 108.dp),
                ) {
                    Ios27PageHeader(AppTab.entries[page].title, compact = false)
                    when (page) {
                        0 -> CastTabContent(
                            castStatus = castStatus,
                            protocol = protocol,
                            renderers = renderers,
                            selectedRendererIds = selectedRendererIds,
                            stereoSplit = stereoSplit,
                            scanning = scanning,
                            discoveryError = discoveryError,
                            onRefresh = ::discover,
                            onToggleRenderer = ::toggleRenderer,
                            onPauseCast = onPauseCast,
                            onResumeCast = onResumeCast,
                            onStopCast = onStopCast,
                            onSetVolume = onSetVolume,
                        )
                        1 -> AudioTabContent(
                            protocol = protocol,
                            sessionActive = sessionActive,
                            playbackDelayMilliseconds = playbackDelayMilliseconds,
                            stereoSplit = stereoSplit,
                            channelRoute = channelRoute,
                            selectedSourceLabel = selectedSource.label,
                            onProtocolChange = {
                                protocol = it
                                selectedRendererIds = emptyList()
                            },
                            onDelayChange = { playbackDelayMilliseconds = it },
                            onStereoSplitChange = { stereoSplit = it },
                            onChannelRouteChange = { channelRoute = it },
                            onOpenCaptureSheet = { captureSheetVisible = true },
                        )
                        else -> SettingsTabContent(
                            material = appearance.material,
                            sysUiEnabled = systemUiPrefs.load().enabled,
                            hideMaterialValue = appearance.native == null && materialMenuMounted,
                            onAnchorRect = { anchorRect = it },
                            onAnchorView = { anchorView = it },
                            onAnchorViewRelease = { if (anchorView === it) anchorView = null },
                            onOpenMaterialMenu = {
                                if (appearance.native == null && anchorRect != Rect.Zero) {
                                    materialMenuMounted = true
                                }
                                materialMenuOpen = true
                            },
                            onOpenSystemUiSettings = onOpenSettings,
                        )
                    }
                }
            }
        }
    }
}

@Composable
private fun CastTabContent(
    castStatus: CastStatus,
    protocol: CastProtocol,
    renderers: List<DlnaRenderer>,
    selectedRendererIds: List<String>,
    stereoSplit: Boolean,
    scanning: Boolean,
    discoveryError: String?,
    onRefresh: () -> Unit,
    onToggleRenderer: (DlnaRenderer) -> Unit,
    onPauseCast: () -> Unit,
    onResumeCast: () -> Unit,
    onStopCast: () -> Unit,
    onSetVolume: (Int, String?) -> Unit,
) {
    val colors = LocalIos27PageColors.current
    val streaming = castStatus as? CastStatus.Streaming
    val (statusTitle, statusDetail) = when (castStatus) {
        is CastStatus.Idle -> "等待投送" to "勾选一台音箱即可开始"
        is CastStatus.Preparing -> "正在连接" to castStatus.message
        is CastStatus.Streaming -> "正在投送到 ${castStatus.rendererName}" to castStatus.detail
        is CastStatus.Error -> "投送未启动" to castStatus.message
    }

    Ios27ListSection(title = "投送状态") {
        val statusItems = buildList {
            add(0)
            if (streaming != null) {
                if (streaming.supportsPlaybackControl) add(1)
                add(2)
                if (streaming.receiverVolume != null && streaming.receiverControls.size > 1) add(3)
            } else if (castStatus is CastStatus.Preparing) {
                add(2)
            }
        }
        TemplateListRows(statusItems) { item ->
            when (item) {
                0 -> Ios27ListRow(
                    title = statusTitle,
                    detail = statusDetail,
                    disclosure = false,
                    trailing = {
                        Text(
                            if (protocol == CastProtocol.MIPLAY) "MiPlay" else "DLNA",
                            style = Ios27Tokens.Type.Body,
                            color = if (castStatus is CastStatus.Error) {
                                Color(if (isSystemInDarkTheme()) 0xFFFF453A else 0xFFFF3B30)
                            } else colors.secondaryLabel,
                        )
                    },
                )
                1 -> Ios27ListRow(
                    title = if (streaming?.receiverPaused == true) "继续播放" else "暂停音箱",
                    disclosure = false,
                    onClick = if (streaming?.receiverPaused == true) onResumeCast else onPauseCast,
                )
                2 -> Ios27ListRow(
                    title = if (castStatus is CastStatus.Preparing) "取消连接" else "停止投送",
                    disclosure = false,
                    onClick = onStopCast,
                )
                3 -> if (streaming != null) {
                    ReceiverVolumeRow(
                        volume = streaming.receiverControls.mapNotNull { it.volume }.maxOrNull() ?: 0,
                        pending = if (streaming.receiverControls.any { it.pendingVolume != null }) {
                            streaming.receiverControls.mapNotNull { it.displayVolume }.maxOrNull()
                        } else null,
                        revision = streaming.revision,
                        sessionId = streaming.sessionId,
                        label = "全部音箱音量",
                        enabled = streaming.receiverControls.all {
                            it.connectionState == "connected" && it.volume != null
                        },
                        onSetVolume = { volume -> onSetVolume(volume, null) },
                    )
                }
            }
        }
    }

    val visibleRenderers = if (protocol == CastProtocol.MIPLAY) {
        systemUiRenderers(renderers, castStatus, castStatus.activeRendererIds().toSet(), true)
    } else {
        renderers.filter { it.avTransportControlUrl.isNotBlank() }
    }

    Ios27ListSection(
        title = "播放设备",
        footer = if (castStatus is CastStatus.Streaming) {
            if (protocol == CastProtocol.MIPLAY) {
                "MiPlay 播放中更改勾选会在当前会话加入或移除音箱。"
            } else {
                "更改勾选会重新请求 Android 音频捕获授权，并按新设备组合重启投送。"
            }
        } else {
            "把手机正在播放的声音投到同一 Wi-Fi 下的小爱音箱；点击右下角刷新按钮可重新搜索。"
        },
    ) {
        if (visibleRenderers.isEmpty()) {
            TemplateListRows(listOf(0, 1)) { row ->
                when (row) {
                    0 -> Ios27ListRow(
                        title = when {
                            scanning -> "正在搜索音箱…"
                            discoveryError != null -> discoveryError
                            else -> "没有找到音箱，请确认在同一 Wi-Fi"
                        },
                        disclosure = false,
                        trailing = if (scanning) {
                            {
                                CircularProgressIndicator(
                                    modifier = Modifier.size(18.dp),
                                    strokeWidth = 2.dp,
                                    color = colors.accent,
                                )
                            }
                        } else null,
                    )
                    1 -> Ios27ListRow(
                        title = "刷新设备列表",
                        disclosure = false,
                        onClick = onRefresh,
                    )
                }
            }
        } else {
            TemplateListRows(visibleRenderers) { renderer ->
                val isSelected = renderer.id in selectedRendererIds
                val selectedIndex = streaming?.receiverControls?.indexOfFirst {
                    it.rendererId == renderer.id ||
                        (it.rendererHost.isNotBlank() && it.rendererHost == renderer.host)
                } ?: -1
                val receiver = castStatus.controlFor(renderer.id, renderer.host)
                val channelLabel = if (stereoSplit && selectedIndex >= 0) {
                    if (selectedIndex == 0) "左声道" else "右声道"
                } else null
                val canControlVolume = receiver?.displayVolume != null &&
                    receiver.volume != null &&
                    receiver.connectionState == "connected"

                Column(Modifier.fillMaxWidth()) {
                    Ios27ListRow(
                        title = renderer.name,
                        detail = listOfNotNull(channelLabel, renderer.host).joinToString(" · "),
                        disclosure = false,
                        modifier = Modifier.semantics { selected = isSelected },
                        onClick = { onToggleRenderer(renderer) },
                        trailing = {
                            if (isSelected) {
                                Icon(
                                    Icons.Rounded.Check,
                                    contentDescription = "已选择",
                                    tint = colors.accent,
                                    modifier = Modifier.size(22.dp),
                                )
                            }
                        },
                    )
                    if (canControlVolume) {
                        ReceiverVolumeRow(
                            volume = receiver.volume!!,
                            pending = receiver.pendingVolume,
                            revision = castStatus.revision,
                            sessionId = castStatus.sessionId,
                            label = "音量",
                            enabled = castStatus !is CastStatus.Preparing && isSelected,
                            onSetVolume = { volume ->
                                onSetVolume(volume, receiver.rendererId.ifBlank { renderer.id })
                            },
                        )
                    }
                }
            }
        }
    }
}

@Composable
private fun ReceiverVolumeRow(
    volume: Int,
    pending: Int?,
    revision: Long,
    sessionId: String?,
    label: String,
    enabled: Boolean,
    onSetVolume: (Int) -> Unit,
) {
    val edit = remember(sessionId) { CastUiSync.VolumeEdit() }
    var displayed by remember(sessionId) { mutableFloatStateOf((pending ?: volume).toFloat()) }
    var submission by remember(sessionId) { mutableIntStateOf(0) }
    LaunchedEffect(volume, pending, revision, submission, sessionId) {
        displayed = edit.resolve(volume, pending ?: -1, revision, SystemClock.elapsedRealtime()).toFloat()
        delay(CastUiSync.VolumeEdit.ACK_TIMEOUT_MS + 50)
        displayed = edit.resolve(volume, pending ?: -1, revision, SystemClock.elapsedRealtime()).toFloat()
    }
    TemplateSlider(
        title = "$label · ${displayed.toInt()}",
        value = displayed,
        valueRange = 0f..100f,
        steps = 99,
        enabled = enabled,
        onValueChange = {
            displayed = it
            edit.preview(it.toInt())
        },
        onValueChangeFinished = {
            edit.commit(revision, SystemClock.elapsedRealtime())
            submission++
            onSetVolume(displayed.toInt())
        },
    )
}

@Composable
private fun AudioTabContent(
    protocol: CastProtocol,
    sessionActive: Boolean,
    playbackDelayMilliseconds: Float,
    stereoSplit: Boolean,
    channelRoute: AudioChannelRoute,
    selectedSourceLabel: String,
    onProtocolChange: (CastProtocol) -> Unit,
    onDelayChange: (Float) -> Unit,
    onStereoSplitChange: (Boolean) -> Unit,
    onChannelRouteChange: (AudioChannelRoute) -> Unit,
    onOpenCaptureSheet: () -> Unit,
) {
    val colors = LocalIos27PageColors.current
    Ios27ListSection(
        title = "传输方式",
        footer = if (protocol == CastProtocol.MIPLAY) {
            "小米原生 8899 + WFD 音频链路；默认提前量 1000 ms，双音箱使用同一时间基准。"
        } else {
            "UPnP PCM/WAV 兼容链路。"
        },
    ) {
        val protocolItems = buildList {
            add(CastProtocol.MIPLAY)
            add(CastProtocol.DLNA)
            if (protocol == CastProtocol.MIPLAY) add(null)
        }
        TemplateListRows(protocolItems) { item ->
            if (item != null) {
                val checked = protocol == item
                Ios27ListRow(
                    title = if (item == CastProtocol.MIPLAY) "MiPlay" else "DLNA",
                    disclosure = false,
                    modifier = Modifier.semantics { selected = checked },
                    onClick = if (!sessionActive) ({ onProtocolChange(item) }) else null,
                    trailing = {
                        if (checked) {
                            Icon(
                                Icons.Rounded.Check,
                                contentDescription = "已选择",
                                tint = colors.accent,
                                modifier = Modifier.size(22.dp),
                            )
                        }
                    },
                )
            } else {
                TemplateSlider(
                    title = "MiPlay 播放提前量 · ${playbackDelayMilliseconds.toInt()} ms",
                    value = playbackDelayMilliseconds,
                    valueRange = 0f..2_000f,
                    steps = 39,
                    enabled = !sessionActive,
                    defaultValue = 1_000f,
                    onValueChange = onDelayChange,
                    onReset = { onDelayChange(1_000f) },
                )
            }
        }
    }

    if (protocol == CastProtocol.MIPLAY) {
        Ios27ListSection(title = "声道设置") {
            val channelItems = buildList<AudioChannelRoute?> {
                add(null)
                if (!stereoSplit) {
                    add(AudioChannelRoute.Stereo)
                    add(AudioChannelRoute.LeftAsMono)
                    add(AudioChannelRoute.RightAsMono)
                }
            }
            TemplateListRows(channelItems) { route ->
                if (route == null) {
                    TemplateSwitchRow(
                        title = "立体声拆分",
                        checked = stereoSplit,
                        enabled = !sessionActive,
                        onCheckedChange = onStereoSplitChange,
                    )
                } else {
                    val checked = channelRoute == route
                    val label = when (route) {
                        AudioChannelRoute.Stereo -> "立体声"
                        AudioChannelRoute.LeftAsMono -> "左声道"
                        AudioChannelRoute.RightAsMono -> "右声道"
                    }
                    Ios27ListRow(
                        title = label,
                        disclosure = false,
                        modifier = Modifier.semantics { selected = checked },
                        onClick = if (!sessionActive) ({ onChannelRouteChange(route) }) else null,
                        trailing = {
                            if (checked) {
                                Icon(
                                    Icons.Rounded.Check,
                                    contentDescription = "已选择",
                                    tint = colors.accent,
                                    modifier = Modifier.size(22.dp),
                                )
                            }
                        },
                    )
                }
            }
        }
    }

    Ios27ListSection(
        title = "音频来源",
        footer = "Android 只允许捕获同意被录制的媒体/游戏音频；DRM 内容、通话和部分应用会保持静音。",
    ) {
        Ios27ListRow(
            title = "捕获来源",
            detail = selectedSourceLabel,
            disclosure = true,
            onClick = onOpenCaptureSheet,
        )
    }
}

@Composable
private fun SettingsTabContent(
    material: MaterialStyle,
    sysUiEnabled: Boolean,
    hideMaterialValue: Boolean,
    onAnchorRect: (Rect) -> Unit,
    onAnchorView: (View) -> Unit,
    onAnchorViewRelease: (View) -> Unit,
    onOpenMaterialMenu: () -> Unit,
    onOpenSystemUiSettings: () -> Unit,
) {
    val colors = LocalIos27PageColors.current
    Ios27ListSection(title = "外观") {
        OptionPopupRow(
            title = "界面材质",
            valueText = material.title,
            hideValue = hideMaterialValue,
            onAnchorRect = onAnchorRect,
            onAnchorView = onAnchorView,
            onAnchorViewRelease = onAnchorViewRelease,
            onClick = onOpenMaterialMenu,
        )
    }

    Ios27ListSection(
        title = "SystemUI 投送",
        footer = "在系统媒体输出面板显示并直接控制小爱音箱；需要 LSPosed 激活并勾选系统界面。",
    ) {
        Ios27ListRow(
            title = "SystemUI 模块设置",
            detail = if (sysUiEnabled) "已开启" else "已关闭",
            disclosure = true,
            onClick = onOpenSystemUiSettings,
        )
    }

    Ios27ListSection(title = "关于") {
        TemplateListRows(listOf(0, 1)) { row ->
            when (row) {
                0 -> Ios27ListRow(
                    title = "版本",
                    disclosure = false,
                    trailing = {
                        Text(
                            BuildConfig.VERSION_NAME,
                            style = Ios27Tokens.Type.Body,
                            color = colors.secondaryLabel,
                        )
                    },
                )
                1 -> Ios27ListRow(
                    title = "Android SDK",
                    disclosure = false,
                    trailing = {
                        Text(
                            "${Build.VERSION.RELEASE} (API ${Build.VERSION.SDK_INT})",
                            style = Ios27Tokens.Type.Body,
                            color = colors.secondaryLabel,
                        )
                    },
                )
            }
        }
    }
}
