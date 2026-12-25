package com.suitius.dlnacast.ui.template

import dev.liquidglass.GlassStandard
import org.junit.Assert.assertEquals
import org.junit.Test

class MaterialStyleTest {
    @Test
    fun fromKeyResolvesKnownValuesAndDefaultsToIos27() {
        assertEquals(MaterialStyle.COLOR_OS_17, MaterialStyle.fromKey("coloros17"))
        assertEquals(MaterialStyle.IOS_26, MaterialStyle.fromKey("ios26"))
        assertEquals(MaterialStyle.IOS_27, MaterialStyle.fromKey("ios27"))
        assertEquals(MaterialStyle.IOS_27, MaterialStyle.fromKey(null))
        assertEquals(MaterialStyle.IOS_27, MaterialStyle.fromKey("unknown"))
    }

    @Test
    fun toGlassStandardMapsEachMaterialStyle() {
        assertEquals(GlassStandard.Ios26, MaterialStyle.IOS_26.toGlassStandard())
        assertEquals(GlassStandard.Ios27, MaterialStyle.IOS_27.toGlassStandard())
        assertEquals(GlassStandard.Ios27, MaterialStyle.COLOR_OS_17.toGlassStandard())
    }
}
