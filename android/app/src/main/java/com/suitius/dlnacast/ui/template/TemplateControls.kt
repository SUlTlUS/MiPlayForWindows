package com.suitius.dlnacast.ui.template

import android.view.View
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.material.Icon
import androidx.compose.material.Text
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.KeyboardArrowRight
import androidx.compose.runtime.Composable
import androidx.compose.runtime.key
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.RectangleShape
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.boundsInWindow
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import dev.liquidglass.GlassBackdropProvider
import dev.liquidglass.GlassDialog
import dev.liquidglass.GlassDialogAction
import dev.liquidglass.GlassSlider
import dev.liquidglass.GlassSwitch
import dev.liquidglass.backdrop.Backdrop
import dev.liquidglass.backdrop.backdrops.rememberCanvasBackdrop
import dev.liquidglass.coui.CouiAlertDialog
import dev.liquidglass.ios27.Ios27IndicatorGlyph
import dev.liquidglass.ios27.Ios27IndicatorVariant
import dev.liquidglass.ios27.Ios27ListRow
import dev.liquidglass.ios27.Ios27ListRows
import dev.liquidglass.ios27.Ios27Tokens
import dev.liquidglass.ios27.LocalIos27PageColors
import dev.liquidglass.ios27.ios27PressedClickable
import kotlin.math.roundToInt

@Composable
fun <T> TemplateListRows(
    items: List<T>,
    showSeparator: (Int) -> Boolean = { true },
    row: @Composable (T) -> Unit,
) {
    val separator = LocalIos27PageColors.current.separator
    Ios27ListRows(items.withIndex().toList(), showSeparator = { false }) { (index, item) ->
        Box(
            Modifier.fillMaxWidth().drawWithContent {
                drawContent()
                if (index > 0 && showSeparator(index)) {
                    val inset = Ios27Tokens.SeparatorInset.dp.toPx()
                    val thickness = Ios27Tokens.SeparatorRenderHeight.dp.toPx()
                    drawRect(
                        separator,
                        topLeft = Offset(inset, -thickness / 2f),
                        size = Size((size.width - 2f * inset).coerceAtLeast(0f), thickness),
                    )
                }
            },
        ) {
            row(item)
        }
    }
}

@Composable
fun TemplateSwitchRow(
    title: String,
    checked: Boolean,
    enabled: Boolean = true,
    onCheckedChange: (Boolean) -> Unit,
) {
    if (LocalAppAppearance.current.native != null) {
        Ios27ListRow(
            title = title,
            onClick = if (enabled) ({ onCheckedChange(!checked) }) else null,
            disclosure = false,
            trailing = { NativeTemplateSwitch(title, checked, onCheckedChange, enabled = enabled) },
        )
        return
    }
    val colors = LocalIos27PageColors.current
    val backdrop = if (colors.group.alpha < 1f) null else rememberCanvasBackdrop { drawRect(colors.group) }
    val light = colors.page != Ios27Tokens.PageDark
    Ios27ListRow(
        title,
        modifier = Modifier.alpha(if (enabled) 1f else 0.45f),
        trailing = {
            GlassSwitch(
                checked = checked,
                onCheckedChange = { if (enabled) onCheckedChange(it) },
                backdrop = backdrop,
                darkTheme = !light,
                modifier = Modifier.semantics { contentDescription = title },
            )
        },
    )
}

@Composable
fun TemplateSwitchDetailRow(
    title: String,
    checked: Boolean,
    onCheckedChange: (Boolean) -> Unit,
    onClick: () -> Unit,
) {
    val colors = LocalIos27PageColors.current
    val native = LocalAppAppearance.current.native != null
    val backdrop = if (native || colors.group.alpha < 1f) null else rememberCanvasBackdrop { drawRect(colors.group) }
    val light = colors.page != Ios27Tokens.PageDark
    Ios27ListRow(
        title = title,
        onClick = onClick,
        disclosure = false,
        trailing = {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(10.dp),
            ) {
                Icon(
                    imageVector = Icons.AutoMirrored.Rounded.KeyboardArrowRight,
                    contentDescription = null,
                    tint = colors.secondaryLabel,
                    modifier = Modifier.size(20.dp),
                )
                Box(
                    modifier = Modifier
                        .width(1.dp)
                        .height(22.dp)
                        .background(colors.separator),
                )
                if (native) {
                    NativeTemplateSwitch(title, checked, onCheckedChange)
                } else {
                    GlassSwitch(
                        checked = checked,
                        onCheckedChange = onCheckedChange,
                        backdrop = backdrop,
                        darkTheme = !light,
                        modifier = Modifier.semantics { contentDescription = title },
                    )
                }
            }
        },
    )
}

@Composable
fun TemplateSlider(
    title: String,
    value: Float,
    valueRange: ClosedFloatingPointRange<Float> = 0f..1f,
    steps: Int = 0,
    enabled: Boolean = true,
    defaultValue: Float? = null,
    valueLabel: String? = null,
    onValueChange: (Float) -> Unit,
    onValueChangeFinished: () -> Unit = {},
    onReset: (() -> Unit)? = null,
) {
    val colors = LocalIos27PageColors.current
    val span = (valueRange.endInclusive - valueRange.start).coerceAtLeast(0.0001f)
    fun snap(raw: Float): Float {
        val bounded = raw.coerceIn(valueRange)
        if (steps <= 0) return bounded
        val interval = span / (steps + 1)
        return (valueRange.start + ((bounded - valueRange.start) / interval).roundToInt() * interval)
            .coerceIn(valueRange)
    }
    val canReset = enabled && onReset != null && defaultValue != null && value != defaultValue
    Column(verticalArrangement = Arrangement.spacedBy((-8).dp)) {
        Ios27ListRow(
            title = title,
            trailing = {
                if (onReset != null && defaultValue != null) {
                    Text(
                        text = if (!canReset) (valueLabel ?: "默认") else "重置",
                        style = Ios27Tokens.Type.Body,
                        color = if (!canReset) colors.secondaryLabel else colors.accent,
                        modifier = Modifier.ios27PressedClickable(
                            shape = RectangleShape,
                            enabled = canReset,
                            onClick = onReset,
                        ),
                    )
                } else if (valueLabel != null) {
                    Text(
                        text = valueLabel,
                        style = Ios27Tokens.Type.Body,
                        color = colors.secondaryLabel,
                    )
                }
            },
        )
        val normalized = ((value.coerceIn(valueRange) - valueRange.start) / span).coerceIn(0f, 1f)
        if (LocalAppAppearance.current.native != null) {
            NativeTemplateSlider(
                title = title,
                value = normalized,
                onChange = { if (enabled) onValueChange(snap(valueRange.start + it * span)) },
                onFinished = { if (enabled) onValueChangeFinished() },
                enabled = enabled,
            )
        } else {
            val backdrop = if (colors.group.alpha < 1f) null else rememberCanvasBackdrop { drawRect(colors.group) }
            GlassSlider(
                value = value.coerceIn(valueRange),
                valueRange = valueRange,
                backdrop = backdrop,
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = Ios27Tokens.RowPadding.dp)
                    .heightIn(min = Ios27Tokens.RowHeight.dp)
                    .alpha(if (enabled) 1f else 0.45f)
                    .semantics { contentDescription = title },
                onValueChange = { if (enabled) onValueChange(snap(it)) },
                onValueChangeFinished = { if (enabled) onValueChangeFinished() },
            )
        }
    }
}

@Composable
fun OptionPopupValue(text: String, color: Color, modifier: Modifier = Modifier) {
    Row(
        modifier = modifier,
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(6.dp),
    ) {
        Text(
            text = text,
            style = Ios27Tokens.Type.Body,
            color = color,
            maxLines = 1,
            softWrap = false,
        )
        Ios27IndicatorGlyph(
            variant = Ios27IndicatorVariant.PopupMenu,
            color = color,
        )
    }
}

@Composable
fun OptionPopupRow(
    title: String,
    valueText: String,
    hideValue: Boolean = false,
    onAnchorRect: (Rect) -> Unit,
    onAnchorView: (View) -> Unit,
    onAnchorViewRelease: (View) -> Unit,
    onClick: () -> Unit,
) {
    val colors = LocalIos27PageColors.current
    val nativeSession = LocalAppAppearance.current.native
    Ios27ListRow(
        title = title,
        disclosure = false,
        onClick = onClick,
        trailing = {
            Box(
                modifier = Modifier.onGloballyPositioned { onAnchorRect(it.boundsInWindow()) },
                contentAlignment = Alignment.Center,
            ) {
                key(nativeSession) {
                    AndroidView(
                        factory = { View(nativeSession?.context ?: it) },
                        modifier = Modifier.matchParentSize(),
                        update = onAnchorView,
                        onRelease = onAnchorViewRelease,
                    )
                }
                OptionPopupValue(
                    text = valueText,
                    color = colors.secondaryLabel,
                    modifier = Modifier.graphicsLayer { alpha = if (hideValue) 0f else 1f },
                )
            }
        },
    )
}

@Composable
fun TemplateConfirmDialog(
    visible: Boolean,
    title: String,
    message: String,
    confirmText: String,
    destructive: Boolean = false,
    dark: Boolean,
    backdrop: Backdrop,
    showCancel: Boolean = true,
    onDismiss: () -> Unit,
    onConfirm: () -> Unit,
) {
    val cancelText = "取消"
    if (LocalAppAppearance.current.native != null) {
        CouiAlertDialog(
            visible = visible,
            title = title,
            message = message,
            onDismissRequest = onDismiss,
            positiveText = confirmText,
            onPositiveClick = {
                onDismiss()
                onConfirm()
            },
            negativeText = if (showCancel) cancelText else null,
            onNegativeClick = onDismiss,
            blurBackground = true,
        )
        return
    }
    val colors = LocalIos27PageColors.current
    val actions = buildList {
        if (showCancel) add(GlassDialogAction(cancelText, onClick = onDismiss))
        add(
            GlassDialogAction(confirmText, onClick = {
                onDismiss()
                onConfirm()
            }),
        )
    }
    GlassBackdropProvider(backdrop) {
        GlassDialog(
            visible = visible,
            dark = dark,
            title = title,
            onDismissRequest = onDismiss,
            destructive = destructive,
            actions = actions,
        ) {
            Text(
                text = message,
                style = Ios27Tokens.Type.Body,
                color = colors.secondaryLabel,
            )
        }
    }
}
