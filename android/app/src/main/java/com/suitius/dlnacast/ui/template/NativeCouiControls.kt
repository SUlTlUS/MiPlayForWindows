package com.suitius.dlnacast.ui.template

import android.content.Context
import android.content.ContextWrapper
import android.content.res.Resources
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.PorterDuff
import android.graphics.PorterDuffXfermode
import android.graphics.drawable.BitmapDrawable
import android.graphics.drawable.Drawable
import android.util.Log
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.CompoundButton
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.wrapContentHeight
import androidx.compose.foundation.layout.wrapContentSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.key
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCompositionContext
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asAndroidPath
import androidx.compose.ui.platform.ComposeView
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalResources
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.setViewTreeLifecycleOwner
import androidx.lifecycle.setViewTreeViewModelStoreOwner
import androidx.savedstate.setViewTreeSavedStateRegistryOwner
import dev.liquidglass.GlassGlyph
import dev.liquidglass.GlassGlyphRole
import dev.liquidglass.GlassGlyphs
import dev.liquidglass.coloros17.ColorOs17NavigationItem
import dev.liquidglass.coloros17.ColorOs17SettingsComponents
import dev.liquidglass.coui.CouiBottomSheet
import dev.liquidglass.coui.CouiMenuItem
import dev.liquidglass.coui.CouiPopupListWindow
import dev.liquidglass.ios27.Ios27Tokens
import kotlin.math.roundToInt

/** Hosts foreign COUI Views or displays an explicit unavailable message. */
@Composable
private fun NativeControlHost(
    session: ColorOs17SettingsComponents,
    modifier: Modifier = Modifier,
    create: () -> Result<View>,
    update: (View) -> Result<Unit> = { Result.success(Unit) },
) {
    key(session) {
        AndroidView(
            modifier = modifier,
            factory = { host ->
                FrameLayout(host).apply {
                    clipChildren = false
                    clipToPadding = false
                    create().onSuccess { view ->
                        tag = view
                        addView(
                            view,
                            FrameLayout.LayoutParams(
                                ViewGroup.LayoutParams.MATCH_PARENT,
                                ViewGroup.LayoutParams.WRAP_CONTENT,
                                Gravity.CENTER,
                            ),
                        )
                    }.onFailure { showNativeFailure(it) }
                }
            },
            update = { root ->
                (root.tag as? View)?.let { view ->
                    update(view).onFailure { root.showNativeFailure(it) }
                }
            },
            onRelease = { it.removeAllViews() },
        )
    }
}

private fun FrameLayout.showNativeFailure(error: Throwable) {
    tag = null
    removeAllViews()
    addView(TextView(context).apply {
        text = "原组件不可用：${ColorOs17SettingsComponents.failure(error)}"
    })
}

@Composable
fun NativeTemplateSwitch(
    title: String,
    checked: Boolean,
    onChange: (Boolean) -> Unit,
    enabled: Boolean = true,
) {
    val session = LocalAppAppearance.current.native!!
    val callback = rememberUpdatedState(onChange)
    NativeControlHost(
        session = session,
        modifier = Modifier.wrapContentSize(),
        create = {
            session.createSwitch(checked) { callback.value(it) }.onSuccess {
                it.contentDescription = title
                it.isEnabled = enabled
            }
        },
        update = { view ->
            (view as CompoundButton).apply {
                isEnabled = enabled
                setOnCheckedChangeListener(null)
                isChecked = checked
                setOnCheckedChangeListener { _, value -> callback.value(value) }
            }
            Result.success(Unit)
        },
    )
}

@Composable
fun NativeTemplateSlider(
    title: String,
    value: Float,
    onChange: (Float) -> Unit,
    onFinished: () -> Unit,
    enabled: Boolean = true,
) {
    val session = LocalAppAppearance.current.native!!
    val change = rememberUpdatedState(onChange)
    val finished = rememberUpdatedState(onFinished)
    val progress = (value * 1000).roundToInt().coerceIn(0, 1000)
    NativeControlHost(
        session = session,
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = Ios27Tokens.RowPadding.dp)
            .heightIn(min = 52.dp),
        create = {
            session.createSlider(1000, progress, { change.value(it / 1000f) }, { finished.value() })
                .onSuccess {
                    it.contentDescription = title
                    it.isEnabled = enabled
                }
        },
        update = {
            it.isEnabled = enabled
            session.updateSlider(it, progress)
        },
    )
}

@Composable
fun NativeTemplateTabBar(
    selected: Int,
    onSelected: (Int) -> Unit,
    onQuickAction: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val session = LocalAppAppearance.current.native!!
    val resources = LocalResources.current
    val select = rememberUpdatedState(onSelected)
    val quickAction = rememberUpdatedState(onQuickAction)
    val outlined = remember(resources) {
        AppTab.entries.map { BitmapDrawable(resources, renderGlassGlyphBitmap(resources, it.glyph(), filled = false)) }
    }
    val filled = remember(resources) {
        AppTab.entries.map { BitmapDrawable(resources, renderGlassGlyphBitmap(resources, it.glyph(), filled = true)) }
    }
    val actionIcon = remember(resources) {
        BitmapDrawable(resources, renderGlassGlyphBitmap(resources, GlassGlyphs.refresh, filled = false, tint = Color.WHITE))
    }
    val labels = AppTab.entries.map { it.label }
    val actionLabel = "刷新"
    Row(
        modifier
            .widthIn(max = Ios27Tokens.ReadableWidth.dp)
            .fillMaxWidth()
            .padding(end = Ios27Tokens.RowPadding.dp),
        horizontalArrangement = Arrangement.spacedBy(8.dp, Alignment.CenterHorizontally),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        NativeControlHost(
            session = session,
            modifier = Modifier.weight(1f, fill = false).wrapContentHeight(),
            create = {
                session.createNavigation(
                    AppTab.entries.mapIndexed { index, _ ->
                        ColorOs17NavigationItem(
                            index + 1,
                            labels[index],
                            if (index == selected) filled[index] else outlined[index],
                        )
                    },
                    selected + 1,
                ) { select.value(it - 1) }
            },
            update = { view ->
                session.updateNavigation(view, selected + 1).map {
                    tintNativeNavigationIcons(view, selected, labels, outlined, filled)
                }
            },
        )
        NativeControlHost(
            session = session,
            modifier = Modifier.size(62.dp),
            create = {
                session.createFloatingActionButton(actionLabel, actionIcon) { quickAction.value() }
            },
        )
    }
}

private fun tintNativeNavigationIcons(
    navigation: View,
    selected: Int,
    labels: List<String>,
    outlined: List<Drawable>,
    filled: List<Drawable>,
) {
    fun descendants(view: View): Sequence<View> = sequence {
        yield(view)
        if (view is ViewGroup) repeat(view.childCount) { yieldAll(descendants(view.getChildAt(it))) }
    }
    labels.forEachIndexed { index, label ->
        val item = navigation.findViewById<View>(index + 1) ?: return@forEachIndexed
        val views = descendants(item).toList()
        val title = views.filterIsInstance<TextView>().firstOrNull { it.text.toString() == label }
            ?: return@forEachIndexed
        val icon = views.filterIsInstance<ImageView>().firstOrNull() ?: return@forEachIndexed
        icon.setImageDrawable(if (index == selected) filled[index] else outlined[index])
        icon.imageTintList = title.textColors
    }
}

fun renderGlassGlyphBitmap(
    resources: Resources,
    glyph: GlassGlyph,
    filled: Boolean,
    tint: Int = Color.BLACK,
): Bitmap {
    val sizePx = (24f * resources.displayMetrics.density).roundToInt().coerceAtLeast(24)
    val bitmap = Bitmap.createBitmap(resources.displayMetrics, sizePx, sizePx, Bitmap.Config.ARGB_8888)
    val canvas = Canvas(bitmap)
    canvas.scale(sizePx / 24f, sizePx / 24f)
    val lineWidth = if (filled) 2.2f else 1.8f

    fun strokePaint(width: Float, clear: Boolean = false) = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = width
        strokeCap = Paint.Cap.ROUND
        strokeJoin = Paint.Join.ROUND
        if (clear) xfermode = PorterDuffXfermode(PorterDuff.Mode.CLEAR) else color = tint
    }

    fun fillPaint(clear: Boolean = false) = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.FILL
        if (clear) xfermode = PorterDuffXfermode(PorterDuff.Mode.CLEAR) else color = tint
    }

    val solidFill = fillPaint()
    if (filled) {
        for (shape in glyph.shapes) {
            if (shape.role == GlassGlyphRole.Body) {
                canvas.drawPath(shape.path.asAndroidPath(), solidFill)
            }
        }
    }
    val detailFill = fillPaint(clear = filled)
    val detailStroke = strokePaint(1.8f, clear = filled)
    for (shape in glyph.shapes) {
        if (shape.role != GlassGlyphRole.Detail) continue
        canvas.drawPath(shape.path.asAndroidPath(), if (shape.solid) detailFill else detailStroke)
    }
    val bodyStroke = strokePaint(1.8f)
    val lineStroke = strokePaint(lineWidth)
    for (shape in glyph.shapes) {
        if (shape.role == GlassGlyphRole.Detail) continue
        val path = shape.path.asAndroidPath()
        if (shape.solid && shape.role == GlassGlyphRole.Line) {
            val center = shape.path.getBounds().center
            canvas.save()
            canvas.scale(lineWidth / 1.8f, lineWidth / 1.8f, center.x, center.y)
            canvas.drawPath(path, solidFill)
            canvas.restore()
        } else {
            canvas.drawPath(
                path,
                when {
                    shape.solid -> solidFill
                    shape.role == GlassGlyphRole.Line -> lineStroke
                    else -> bodyStroke
                },
            )
        }
    }
    return bitmap
}

@Composable
fun NativeCouiBottomSheet(
    visible: Boolean,
    onDismissRequest: () -> Unit,
    modifier: Modifier = Modifier,
    content: @Composable BoxScope.() -> Unit,
) {
    val hostActivity = findComponentActivity(LocalContext.current)
    val parentComposition = rememberCompositionContext()
    val latestContent = rememberUpdatedState(content)
    val latestModifier = rememberUpdatedState(modifier)
    CouiBottomSheet(
        visible = visible,
        onDismissRequest = onDismissRequest,
        blurBackground = true,
        isShowInMaxHeight = false,
        contentViewFactory = {
            Result.success(
                ComposeView(hostActivity).apply {
                    layoutParams = ViewGroup.LayoutParams(
                        ViewGroup.LayoutParams.MATCH_PARENT,
                        ViewGroup.LayoutParams.WRAP_CONTENT,
                    )
                    setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnDetachedFromWindow)
                    setParentCompositionContext(parentComposition)
                    setViewTreeLifecycleOwner(hostActivity)
                    setViewTreeViewModelStoreOwner(hostActivity)
                    setViewTreeSavedStateRegistryOwner(hostActivity)
                    setContent {
                        Box(latestModifier.value, content = latestContent.value)
                    }
                },
            )
        },
    )
}

@Composable
fun NativeOptionPopupMenu(
    expanded: Boolean,
    anchorView: View?,
    options: List<String>,
    selectedIndex: Int,
    onSelect: (Int) -> Unit,
    onDismissRequest: () -> Unit,
) {
    val items = remember(options, selectedIndex) {
        options.mapIndexed { index, title ->
            CouiMenuItem(
                id = index,
                title = title,
                checkable = true,
                checked = index == selectedIndex,
            )
        }
    }
    CouiPopupListWindow(
        expanded = expanded && anchorView != null && anchorView.isAttachedToWindow,
        anchorView = anchorView,
        items = items,
        onItemClick = { id ->
            if (id in options.indices) onSelect(id)
            onDismissRequest()
        },
        onDismissRequest = onDismissRequest,
        onError = { error ->
            Log.w("MiPlayCast", "COUI popup failed", error)
            onDismissRequest()
        },
    )
}

private tailrec fun findComponentActivity(context: Context): ComponentActivity = when (context) {
    is ComponentActivity -> context
    is ContextWrapper -> findComponentActivity(context.baseContext)
    else -> error("ComponentActivity host is required")
}
