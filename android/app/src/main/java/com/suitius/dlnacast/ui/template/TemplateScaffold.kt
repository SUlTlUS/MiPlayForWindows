package com.suitius.dlnacast.ui.template

import androidx.compose.foundation.ScrollState
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.asPaddingValues
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.material.Icon
import androidx.compose.material.Text
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.KeyboardArrowLeft
import androidx.compose.runtime.Composable
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.RectangleShape
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import dev.liquidglass.GlassButton
import dev.liquidglass.backdrop.Backdrop
import dev.liquidglass.backdrop.backdrops.layerBackdrop
import dev.liquidglass.backdrop.backdrops.rememberCanvasBackdrop
import dev.liquidglass.backdrop.backdrops.rememberLayerBackdrop
import dev.liquidglass.backdrop.drawPlainBackdrop
import dev.liquidglass.backdrop.effects.blur
import dev.liquidglass.backdrop.effects.runtimeShaderEffect
import dev.liquidglass.coui.CouiToolbar
import dev.liquidglass.ios27.Ios27AndroidDesignBehavior
import dev.liquidglass.ios27.Ios27Tokens
import dev.liquidglass.ios27.LocalIos27PageColors
import dev.liquidglass.ui.common.ProgressiveBlurContent

/**
 * Primary page chrome: the large title scrolls with content below a 54dp gap,
 * while the progressive top blur, floating tab bar, and modals live in sibling layers
 * outside the backdrop recorder to avoid recursive sampling.
 */
@Composable
fun TemplatePageScaffold(
    scrollState: ScrollState,
    dark: Boolean,
    selectedTabIndex: Int,
    onTabSelected: (Int) -> Unit,
    onQuickAction: () -> Unit,
    modalContent: @Composable (Backdrop) -> Unit,
    content: @Composable BoxScope.(topPadding: Dp) -> Unit,
) {
    val colors = LocalIos27PageColors.current
    val native = LocalAppAppearance.current.native != null
    val backdrop: Backdrop
    val source: Modifier
    if (native) {
        backdrop = rememberCanvasBackdrop { drawRect(colors.page) }
        source = Modifier
    } else {
        val layerBackdrop = rememberLayerBackdrop {
            drawRect(colors.page)
            drawContent()
        }
        backdrop = layerBackdrop
        source = Modifier.layerBackdrop(layerBackdrop)
    }
    val systemDensity = LocalDensity.current
    val topInset = WindowInsets.safeDrawing.asPaddingValues().calculateTopPadding()
    Box(
        Modifier
            .fillMaxSize()
            .background(colors.page)
            .windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Horizontal + WindowInsetsSides.Bottom)),
    ) {
        Ios27AndroidDesignBehavior(systemDensity) {
            Box(Modifier.fillMaxSize()) {
                Box(Modifier.fillMaxSize().background(colors.page).then(source)) {
                    content(topInset + Ios27Tokens.CompactHeaderHeight.dp)
                }
                TopProgressiveBlur(
                    modifier = Modifier.align(Alignment.TopCenter).fillMaxWidth(),
                    backdrop = if (native) null else backdrop,
                    scrollState = scrollState,
                    isLightTheme = !dark,
                    surfaceColor = colors.page,
                    appBarHeight = topInset,
                )
                TemplateTabBar(
                    selectedTabIndex = selectedTabIndex,
                    onTabSelected = onTabSelected,
                    onQuickAction = onQuickAction,
                    backdrop = backdrop,
                    isLightTheme = !dark,
                    modifier = Modifier
                        .align(Alignment.BottomCenter)
                        .padding(bottom = if (native) 0.dp else 12.dp),
                )
                modalContent(backdrop)
            }
        }
    }
}

/**
 * Secondary Activity scaffold with progressive top blur and either a native CouiToolbar
 * or a floating GlassButton back control paired with a centered title.
 */
@Composable
fun SecondaryPageScaffold(
    title: String,
    scrollState: ScrollState,
    dark: Boolean,
    onBack: () -> Unit,
    modalContent: @Composable (Backdrop) -> Unit = {},
    content: @Composable BoxScope.(topPadding: Dp) -> Unit,
) {
    val colors = LocalIos27PageColors.current
    val native = LocalAppAppearance.current.native != null
    val systemDensity = LocalDensity.current
    val topInset = WindowInsets.safeDrawing.asPaddingValues().calculateTopPadding()
    val pageBackdrop: Backdrop
    val source: Modifier
    if (native) {
        pageBackdrop = rememberCanvasBackdrop { drawRect(colors.page) }
        source = Modifier
    } else {
        val layerBackdrop = rememberLayerBackdrop {
            drawRect(colors.page)
            drawContent()
        }
        pageBackdrop = layerBackdrop
        source = Modifier.layerBackdrop(layerBackdrop)
    }

    Box(
        Modifier
            .fillMaxSize()
            .background(colors.page)
            .windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Horizontal + WindowInsetsSides.Bottom)),
    ) {
        Ios27AndroidDesignBehavior(systemDensity) {
            Box(Modifier.fillMaxSize()) {
                Box(Modifier.fillMaxSize().background(colors.page).then(source)) {
                    content(topInset + 64.dp)
                }
                TopProgressiveBlur(
                    modifier = Modifier.align(Alignment.TopCenter).fillMaxWidth(),
                    backdrop = if (native) null else pageBackdrop,
                    scrollState = scrollState,
                    isLightTheme = !dark,
                    surfaceColor = colors.page,
                    appBarHeight = topInset,
                )
                if (native) {
                    CouiToolbar(
                        title = title,
                        onNavigationClick = onBack,
                        modifier = Modifier
                            .align(Alignment.TopCenter)
                            .fillMaxWidth()
                            .padding(top = topInset),
                    )
                } else {
                    Box(
                        Modifier
                            .align(Alignment.TopCenter)
                            .fillMaxWidth()
                            .padding(top = topInset + 6.dp, start = 16.dp, end = 16.dp)
                            .height(44.dp),
                    ) {
                        GlassButton(
                            onClick = onBack,
                            backdrop = pageBackdrop,
                            modifier = Modifier
                                .align(Alignment.CenterStart)
                                .size(44.dp)
                                .semantics { contentDescription = "返回" },
                            height = 44.dp,
                            contentPadding = PaddingValues(0.dp),
                        ) {
                            Icon(
                                Icons.AutoMirrored.Rounded.KeyboardArrowLeft,
                                contentDescription = null,
                                tint = colors.label,
                                modifier = Modifier.size(28.dp),
                            )
                        }
                        Text(
                            text = title,
                            color = colors.label,
                            style = Ios27Tokens.Type.Headline,
                            fontWeight = FontWeight.SemiBold,
                            modifier = Modifier.align(Alignment.Center),
                        )
                    }
                }
                modalContent(pageBackdrop)
            }
        }
    }
}

private const val SoftwareProgressiveBlurMaskShader = """
uniform shader content;
uniform float2 size;
uniform float solidEnd;

half4 main(float2 coord) {
    float edge = clamp(coord.y / max(size.y, 1.0), 0.0, 1.0);
    float alpha = 1.0 - smoothstep(solidEnd, 1.0, edge);
    return content.eval(coord) * alpha;
}
"""

@Composable
fun TopProgressiveBlur(
    backdrop: Backdrop?,
    scrollState: ScrollState,
    isLightTheme: Boolean,
    surfaceColor: Color,
    appBarHeight: Dp,
    modifier: Modifier = Modifier,
) {
    val fadeDistancePx = with(LocalDensity.current) { 30.dp.toPx() }
    if (LocalAppAppearance.current.native != null) {
        val visibility by remember(scrollState, fadeDistancePx) {
            derivedStateOf { (scrollState.value / fadeDistancePx).coerceIn(0f, 1f) }
        }
        ProgressiveBlurContent(
            modifier = modifier,
            backdrop = backdrop,
            isLightTheme = isLightTheme,
            strength = 1f,
            visibility = visibility,
            surfaceColor = surfaceColor,
            appBarHeight = appBarHeight + 16.dp,
            scrollDriven = true,
        )
        return
    }
    if (backdrop == null) return
    val totalHeight = appBarHeight + 64.dp
    val solidFraction = (appBarHeight / totalHeight).coerceIn(0.25f, 0.55f) * 0.8f
    val topScrim = if (isLightTheme) 0.55f else 0.45f
    val midScrim = if (isLightTheme) 0.22f else 0.16f
    Box(
        modifier = modifier
            .graphicsLayer {
                alpha = (scrollState.value / fadeDistancePx).coerceIn(0f, 1f)
            }
            .drawPlainBackdrop(
                backdrop = backdrop,
                shape = { RectangleShape },
                effects = {
                    blur(20.dp.toPx())
                    runtimeShaderEffect(
                        key = "AlphaMask",
                        shaderString = SoftwareProgressiveBlurMaskShader,
                        uniformShaderName = "content",
                    ) {
                        setFloatUniform("size", size.width, size.height)
                        setFloatUniform("solidEnd", solidFraction)
                    }
                },
            )
            .background(
                Brush.verticalGradient(
                    0.0f to surfaceColor.copy(alpha = topScrim),
                    0.55f to surfaceColor.copy(alpha = midScrim),
                    1.0f to Color.Transparent,
                ),
            )
            .height(totalHeight)
            .fillMaxWidth(),
    )
}
