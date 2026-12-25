package com.suitius.dlnacast

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.CircularProgressIndicator
import androidx.compose.material.Icon
import androidx.compose.material.Text
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Check
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.suitius.dlnacast.audio.AudioChannelRoute
import com.suitius.dlnacast.service.CastStateStore
import com.suitius.dlnacast.service.CastStatus
import com.suitius.dlnacast.systemui.RootSystemUiController
import com.suitius.dlnacast.systemui.SystemUiCastConfig
import com.suitius.dlnacast.systemui.SystemUiCastPreferences
import com.suitius.dlnacast.ui.template.AppAppearanceHost
import com.suitius.dlnacast.ui.template.AppListTypography
import com.suitius.dlnacast.ui.template.AppPageTheme
import com.suitius.dlnacast.ui.template.ConfigureSystemBars
import com.suitius.dlnacast.ui.template.SecondaryPageScaffold
import com.suitius.dlnacast.ui.template.TemplateConfirmDialog
import com.suitius.dlnacast.ui.template.TemplateListRows
import com.suitius.dlnacast.ui.template.TemplateSlider
import com.suitius.dlnacast.ui.template.TemplateSwitchRow
import dev.liquidglass.ios27.Ios27ListRow
import dev.liquidglass.ios27.Ios27ListSection
import dev.liquidglass.ios27.Ios27PageContent
import dev.liquidglass.ios27.Ios27Tokens
import dev.liquidglass.ios27.LocalIos27ListTypography
import dev.liquidglass.ios27.LocalIos27PageColors
import kotlin.math.roundToInt
import kotlinx.coroutines.launch

class SystemUiSettingsActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.decorView.isForceDarkAllowed = false
        setContent {
            AppAppearanceHost(this) {
                CompositionLocalProvider(LocalIos27ListTypography provides AppListTypography) {
                    SystemUiSettingsScreen(activity = this, onBack = ::finish)
                }
            }
        }
    }
}

@Composable
private fun SystemUiSettingsScreen(activity: ComponentActivity, onBack: () -> Unit) {
    val context = LocalContext.current
    val dark = isSystemInDarkTheme()
    val preferences = remember(context) { SystemUiCastPreferences(context) }
    var config by remember { mutableStateOf(preferences.load()) }
    var delayDraft by remember(config.playbackDelayMilliseconds) {
        mutableFloatStateOf(config.playbackDelayMilliseconds.toFloat())
    }
    val status by CastStateStore.status.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    val scrollState = rememberScrollState()
    var confirmRestart by rememberSaveable { mutableStateOf(false) }
    var restarting by remember { mutableStateOf(false) }
    var restartMessage by rememberSaveable { mutableStateOf<String?>(null) }
    var restartFailed by rememberSaveable { mutableStateOf(false) }

    fun save(updated: SystemUiCastConfig) {
        preferences.save(updated)
        config = updated
    }

    AppPageTheme(dark) {
        ConfigureSystemBars(activity, dark)
        val colors = LocalIos27PageColors.current
        SecondaryPageScaffold(
            title = "SystemUI 设置",
            scrollState = scrollState,
            dark = dark,
            onBack = onBack,
            modalContent = { backdrop ->
                TemplateConfirmDialog(
                    visible = confirmRestart,
                    title = "重启系统界面？",
                    message = "状态栏和媒体输出面板会短暂消失后重新加载，不会重启手机。Root 管理器可能会请求授权。",
                    confirmText = "重启",
                    destructive = true,
                    dark = dark,
                    backdrop = backdrop,
                    onDismiss = { confirmRestart = false },
                    onConfirm = {
                        restarting = true
                        restartFailed = false
                        restartMessage = "正在请求 Root 权限…"
                        scope.launch {
                            RootSystemUiController.restartSystemUi()
                                .onSuccess {
                                    restartMessage = "已发送重启命令，请重新打开系统媒体输出面板验证。"
                                }
                                .onFailure {
                                    restartFailed = true
                                    restartMessage = it.message ?: "重启失败"
                                }
                            restarting = false
                        }
                    },
                )
            },
        ) { topPadding ->
            Ios27PageContent(
                modifier = Modifier
                    .fillMaxSize()
                    .verticalScroll(scrollState)
                    .padding(top = topPadding, bottom = 32.dp),
            ) {
                Ios27ListSection(
                    title = "SystemUI 投送",
                    footer = "仅用于从系统媒体输出面板发起的 MiPlay 投送，关闭后不再搜索或连接新音箱，不会中断当前投送。",
                ) {
                    TemplateSwitchRow(
                        title = "在系统面板显示音箱",
                        checked = config.enabled,
                        onCheckedChange = { save(config.copy(enabled = it)) },
                    )
                }

                Ios27ListSection(
                    title = "音频",
                    footer = "直接采集系统混音，不弹出系统录屏授权框。延迟和声道在下次新建投送时生效。",
                ) {
                    val rows = listOf(0, 1, 2, 3, 4)
                    TemplateListRows(rows) { row ->
                        when (row) {
                            0 -> TemplateSlider(
                                title = "缓冲延迟 · ${delayDraft.roundToInt()} ms",
                                value = delayDraft,
                                valueRange = 0f..2_000f,
                                steps = 39,
                                defaultValue = 1_000f,
                                onValueChange = { delayDraft = (it / 50f).roundToInt() * 50f },
                                onValueChangeFinished = {
                                    save(config.copy(playbackDelayMilliseconds = delayDraft.roundToInt()))
                                },
                                onReset = {
                                    delayDraft = 1_000f
                                    save(config.copy(playbackDelayMilliseconds = 1_000))
                                },
                            )
                            1 -> ChannelRouteRow(
                                label = "原始立体声",
                                checked = config.channelRoute == AudioChannelRoute.Stereo,
                                onClick = { save(config.copy(channelRoute = AudioChannelRoute.Stereo)) },
                            )
                            2 -> ChannelRouteRow(
                                label = "仅左声道",
                                checked = config.channelRoute == AudioChannelRoute.LeftAsMono,
                                onClick = { save(config.copy(channelRoute = AudioChannelRoute.LeftAsMono)) },
                            )
                            3 -> ChannelRouteRow(
                                label = "仅右声道",
                                checked = config.channelRoute == AudioChannelRoute.RightAsMono,
                                onClick = { save(config.copy(channelRoute = AudioChannelRoute.RightAsMono)) },
                            )
                            4 -> Ios27ListRow(
                                title = "恢复默认音频参数",
                                disclosure = false,
                                onClick = {
                                    delayDraft = 1_000f
                                    save(
                                        config.copy(
                                            playbackDelayMilliseconds = 1_000,
                                            channelRoute = AudioChannelRoute.Stereo,
                                        ),
                                    )
                                },
                            )
                        }
                    }
                }

                Ios27ListSection(
                    title = "模块与 Root",
                    footer = restartMessage
                        ?: "在 LSPosed 中启用 MiPlay Cast，作用域选择“系统界面”（com.android.systemui）。更新 APK 后重启 SystemUI 加载新代码。",
                ) {
                    val statusText = when (val current = status) {
                        is CastStatus.Idle -> "当前未投送"
                        is CastStatus.Preparing -> "当前正在连接音箱"
                        is CastStatus.Streaming -> if (current.receiverPaused) "当前投送已暂停" else "当前正在投送"
                        is CastStatus.Error -> "上次投送失败：${current.message}"
                    }
                    TemplateListRows(listOf(0, 1)) { row ->
                        when (row) {
                            0 -> Ios27ListRow(
                                title = "投送状态",
                                disclosure = false,
                                trailing = {
                                    Text(
                                        statusText,
                                        style = Ios27Tokens.Type.Body,
                                        color = if (restartFailed) {
                                            Color(if (dark) 0xFFFF453A else 0xFFFF3B30)
                                        } else colors.secondaryLabel,
                                    )
                                },
                            )
                            1 -> Ios27ListRow(
                                title = if (restarting) "正在重启…" else "请求 Root 并重启 SystemUI",
                                disclosure = false,
                                onClick = if (!restarting) ({ confirmRestart = true }) else null,
                                trailing = if (restarting) {
                                    {
                                        CircularProgressIndicator(
                                            modifier = Modifier.size(18.dp),
                                            strokeWidth = 2.dp,
                                            color = colors.accent,
                                        )
                                    }
                                } else null,
                            )
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun ChannelRouteRow(
    label: String,
    checked: Boolean,
    onClick: () -> Unit,
) {
    val colors = LocalIos27PageColors.current
    Ios27ListRow(
        title = label,
        disclosure = false,
        modifier = Modifier.semantics { selected = checked },
        onClick = onClick,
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
