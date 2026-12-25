package com.suitius.dlnacast.ui.template

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.Icon
import androidx.compose.material.Text
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Check
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.RectangleShape
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import dev.liquidglass.GlassBackdropProvider
import dev.liquidglass.GlassBottomSheet
import dev.liquidglass.GlassButton
import dev.liquidglass.GlassModal
import dev.liquidglass.GlassModalSurface
import dev.liquidglass.GlassModalTransition
import dev.liquidglass.GlassSheetSpec
import dev.liquidglass.GlassStandard
import dev.liquidglass.backdrop.Backdrop
import dev.liquidglass.backdrop.backdrops.LayerBackdrop
import dev.liquidglass.backdrop.backdrops.rememberCanvasBackdrop
import dev.liquidglass.backdrop.backdrops.rememberLayerBackdrop
import dev.liquidglass.catalog.components.LiquidButtonStyle
import dev.liquidglass.ios27.Ios27PageContent
import dev.liquidglass.ios27.Ios27Tokens
import dev.liquidglass.ios27.LocalIos27PageColors
import dev.liquidglass.ios27.ios27AndroidPane
import dev.liquidglass.rendering.rememberTransformAwareBackdrop

private const val InspectorGroupAlpha = 0.56f

@Composable
fun TemplateModalLayer(
    backdrop: Backdrop?,
    onDismissRequest: () -> Unit,
    panelModifier: Modifier,
    shape: Shape,
    scrimColor: Color,
    dark: Boolean,
    description: String,
    visible: Boolean,
    modifier: Modifier = Modifier,
    alignment: Alignment = Alignment.BottomCenter,
    exportedBackdrop: LayerBackdrop? = null,
    solidColor: Color? = null,
    exportPaintedSurface: Boolean = false,
    sheetSpec: GlassSheetSpec? = null,
    content: @Composable BoxScope.() -> Unit,
) {
    if (LocalAppAppearance.current.native != null) {
        NativeCouiBottomSheet(
            visible = visible,
            onDismissRequest = onDismissRequest,
            modifier = panelModifier,
            content = content,
        )
        return
    }
    val fallback = rememberCanvasBackdrop { drawRect(solidColor ?: Color.Transparent) }
    GlassBackdropProvider(backdrop ?: fallback) {
        if (sheetSpec != null) {
            GlassBottomSheet(
                visible = visible,
                onDismissRequest = onDismissRequest,
                modifier = modifier,
                dark = dark,
                title = description,
                scrimColor = scrimColor,
                sheetSpec = sheetSpec,
                exportedBackdrop = exportedBackdrop,
                solidColor = solidColor,
                exportPaintedSurface = exportPaintedSurface,
                panelModifier = panelModifier,
                content = content,
            )
            return@GlassBackdropProvider
        }
        GlassModal(
            visible = visible,
            dark = dark,
            title = description,
            onDismissRequest = onDismissRequest,
            modifier = modifier,
            panelModifier = panelModifier,
            alignment = alignment,
            scrimColor = scrimColor,
            transition = GlassModalTransition.BottomSheet,
            surface = {
                GlassModalSurface(
                    shape,
                    dark,
                    Modifier.matchParentSize(),
                    exportedBackdrop,
                    solidColor = solidColor,
                    exportPaintedSurface = exportPaintedSurface,
                )
            },
            content = content,
        )
    }
}

@Composable
fun TemplateInspectorSheet(
    title: String,
    visible: Boolean,
    dark: Boolean,
    backdrop: Backdrop,
    onDismiss: () -> Unit,
    content: @Composable ColumnScope.() -> Unit,
) {
    val colors = LocalIos27PageColors.current
    val glass = LocalAppAppearance.current.liquidGlass
    val native = LocalAppAppearance.current.native != null
    val doneLabel = "完成"
    val sheetBackdrop = rememberLayerBackdrop()
    BoxWithConstraints(Modifier.fillMaxSize()) {
        TemplateModalLayer(
            visible = visible,
            backdrop = if (glass) backdrop else null,
            onDismissRequest = onDismiss,
            panelModifier = Modifier
                .ios27AndroidPane(title, onDismiss)
                .widthIn(max = Ios27Tokens.ReadableWidth.dp)
                .fillMaxWidth()
                .then(if (native) Modifier.heightIn(max = (maxHeight - 16.dp).coerceAtLeast(1.dp)) else Modifier),
            sheetSpec = if (native) null else GlassSheetSpec(),
            alignment = Alignment.BottomCenter,
            shape = RectangleShape,
            scrimColor = Color.Transparent,
            dark = dark,
            exportedBackdrop = sheetBackdrop,
            solidColor = if (glass) null else colors.page,
            description = title,
        ) {
            val inspectorColors = colors.copy(group = colors.group.copy(alpha = InspectorGroupAlpha))
            CompositionLocalProvider(LocalIos27PageColors provides inspectorColors) {
                val pageContent: @Composable () -> Unit = {
                    Ios27PageContent(
                        Modifier
                            .fillMaxWidth()
                            .padding(top = 76.dp, bottom = 16.dp)
                            .verticalScroll(rememberScrollState()),
                        content = content,
                    )
                }
                if (native) {
                    pageContent()
                } else {
                    GlassBackdropProvider(sheetBackdrop) { pageContent() }
                }
            }
            if (!native) {
                Box(
                    Modifier
                        .align(Alignment.TopCenter)
                        .offset(y = 5.dp)
                        .size(58.dp, 4.dp)
                        .clip(RoundedCornerShape(100.dp))
                        .background(Color(0xFFCCCCCC)),
                )
            }
            Text(
                title,
                color = colors.label,
                style = Ios27Tokens.Type.Headline,
                modifier = Modifier.align(Alignment.TopCenter).padding(top = 29.dp),
            )
            if (native) {
                Box(
                    Modifier
                        .align(Alignment.TopEnd)
                        .offset(x = (-16).dp, y = 16.dp)
                        .size(44.dp)
                        .clip(CircleShape)
                        .background(colors.accent)
                        .clickable(onClick = onDismiss)
                        .semantics { contentDescription = doneLabel },
                    contentAlignment = Alignment.Center,
                ) {
                    Icon(
                        Icons.Rounded.Check,
                        contentDescription = null,
                        tint = Color.White,
                        modifier = Modifier.size(22.dp),
                    )
                }
            } else {
                val buttonBackdrop = rememberTransformAwareBackdrop(sheetBackdrop)
                val buttonStyle = if (LocalAppAppearance.current.material.toGlassStandard() == GlassStandard.Ios26) {
                    LiquidButtonStyle.Default.copy(preserveBackdropColors = true)
                } else {
                    LiquidButtonStyle.Default
                }
                GlassButton(
                    onClick = onDismiss,
                    backdrop = buttonBackdrop,
                    modifier = Modifier
                        .align(Alignment.TopEnd)
                        .offset(x = (-16).dp, y = 16.dp)
                        .size(44.dp)
                        .semantics { contentDescription = doneLabel },
                    tint = colors.accent,
                    style = buttonStyle,
                    height = 44.dp,
                    contentPadding = PaddingValues(0.dp),
                ) {
                    Icon(
                        Icons.Rounded.Check,
                        contentDescription = null,
                        tint = Color.White,
                        modifier = Modifier.size(22.dp),
                    )
                }
            }
        }
    }
}
