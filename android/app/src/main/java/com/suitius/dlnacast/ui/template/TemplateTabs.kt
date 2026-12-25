package com.suitius.dlnacast.ui.template

import android.view.animation.OvershootInterpolator
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.core.Easing
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.animation.slideInHorizontally
import androidx.compose.animation.slideOutHorizontally
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.material.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import dev.liquidglass.AnimatedGlassGlyph
import dev.liquidglass.GlassGlyph
import dev.liquidglass.GlassGlyphs
import dev.liquidglass.GlassTab
import dev.liquidglass.GlassTabBar
import dev.liquidglass.GlassTabBarDefaults
import dev.liquidglass.GlassTabBarPreset
import dev.liquidglass.backdrop.Backdrop
import dev.liquidglass.ios27.LocalIos27PageColors
import kotlin.math.roundToInt

enum class AppTab(
    val label: String,
    val title: String,
    private val glyphProvider: () -> GlassGlyph,
) {
    CAST("投送", "MiPlay Cast", { GlassGlyphs.dashboard }),
    AUDIO("音频", "音频设置", { GlassGlyphs.sliders }),
    SETTINGS("设置", "设置", { GlassGlyphs.settings }),
    ;

    fun glyph(): GlassGlyph = glyphProvider()
}

@Composable
fun TemplateTabBar(
    selectedTabIndex: Int,
    onTabSelected: (Int) -> Unit,
    onQuickAction: () -> Unit,
    backdrop: Backdrop,
    isLightTheme: Boolean,
    modifier: Modifier = Modifier,
) {
    if (LocalAppAppearance.current.native != null) {
        NativeTemplateTabBar(selectedTabIndex, onTabSelected, onQuickAction, modifier)
        return
    }
    val colors = LocalIos27PageColors.current
    val dark = !isLightTheme
    val surfaceColor = (if (dark) Color(0xFF121212) else Color.White).copy(alpha = 0.63f)
    val labels = AppTab.entries.map { it.label }
    val actionLabel = "刷新"
    GlassTabBar(
        items = labels.map { GlassTab(it) },
        selectedIndex = selectedTabIndex,
        onSelectedIndexChange = onTabSelected,
        backdrop = backdrop,
        darkTheme = dark,
        accentColor = colors.accent,
        surfaceColor = surfaceColor,
        blurRadius = 2.dp,
        lensHeight = 24.dp,
        lensAmount = 24.dp,
        modifier = modifier
            .padding(horizontal = 20.dp)
            .widthIn(max = 360.dp)
            .fillMaxWidth(),
        preset = GlassTabBarPreset.MeloX,
        layout = GlassTabBarDefaults.layout(GlassTabBarPreset.MeloX, showSearchButton = true),
        fontFamily = FontFamily.SansSerif,
        searchItem = GlassTab(actionLabel) { iconModifier, _, _ ->
            AnimatedGlassGlyph(
                GlassGlyphs.refresh,
                filled = false,
                color = colors.label,
                modifier = iconModifier.size(24.dp),
            )
        },
        onSearchClick = onQuickAction,
        itemContent = { index, color, selected ->
            val tab = AppTab.entries[index]
            val active = selected || index == selectedTabIndex || color == colors.accent
            val tint = if (active) colors.accent else colors.secondaryLabel
            Column(horizontalAlignment = Alignment.CenterHorizontally) {
                AnimatedGlassGlyph(
                    tab.glyph(),
                    filled = active,
                    color = tint,
                    modifier = Modifier.size(20.dp),
                )
                Text(
                    labels[index],
                    color = tint,
                    fontSize = 11.sp,
                    lineHeight = 14.sp,
                    fontWeight = if (active) FontWeight.SemiBold else FontWeight.Medium,
                )
            }
        },
    )
}

private val tabSettleInterpolator = OvershootInterpolator(1.1f)
private val tabSettleEasing = Easing { tabSettleInterpolator.getInterpolation(it) }

@Composable
fun TemplateTabPageTransition(
    selectedTabIndex: Int,
    modifier: Modifier = Modifier,
    content: @Composable (Int) -> Unit,
) {
    AnimatedContent(
        targetState = selectedTabIndex,
        modifier = modifier.clipToBounds(),
        transitionSpec = {
            val direction = if (targetState >= initialState) 1 else -1
            val enter = slideInHorizontally(tween(380, easing = tabSettleEasing)) {
                (direction * it * 0.12f).roundToInt()
            } + scaleIn(tween(380, easing = tabSettleEasing), initialScale = 0.985f) +
                fadeIn(tween(180))
            val exit = slideOutHorizontally(tween(380, easing = tabSettleEasing)) {
                (-direction * it * 0.06f).roundToInt()
            } + scaleOut(tween(380, easing = tabSettleEasing), targetScale = 0.992f) +
                fadeOut(tween(160))
            enter togetherWith exit
        },
        label = "TemplateTabPageTransition",
    ) { page ->
        Box(Modifier.fillMaxSize()) { content(page) }
    }
}
