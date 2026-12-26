# 安卓版 LiquidGlass 移植

主界面和设置页已接入 `tianyinwallpaper` 的 LiquidGlass 组件。原组件代码位于
`android/app/src/main/java/com/suitius/dlnacast/liquidglass`，应用适配位于
`android/app/src/main/java/com/suitius/dlnacast/ui/liquid/GlassComponents.kt`。
来源、版本和必要修改记录在组件目录的 `README.md`。

## 验证记录（2026-09-05）

- `:app:compileDebugKotlin`、`:app:assembleDebug` 通过。
- `:app:testDebugUnitTest`：88 项通过，0 失败、0 错误、0 跳过。
- Android 16 / API 36 手机，1272 × 2800，覆盖安装后通过主界面入口打开设置。
- 检查主界面、设备列表、设置页、音频来源菜单和确认弹窗；浅色、深色均能正常显示。
- 设置页缓冲滑块连续拖动到 500、1500、500 ms，每次松手后等待 UI 空闲并读回
  `system_ui_cast.xml`，数值一致。最初紧接手势读取文件可能早于 `SharedPreferences.apply()` 落盘，
  因此最终记录以 UI 空闲后的读回为准。
- 从滑块区域纵向滑动页面，缓冲值保持不变；点击轨道起点可以回到 0 ms。
- 开关关闭、开启分别保存 `enabled=false/true`；分段选择保存 `LeftAsMono`，再恢复 `Stereo`。
- 按住并拖动滑块时截图，确认滑块出现透明背景采样、折射、色散和形变。
- 确认弹窗显示和取消正常；日志检查未发现本次运行的 `AndroidRuntime` 崩溃。
- 测试后主界面设置恢复为 MiPlay、1000 ms、Stereo、未选择音箱；系统面板设置恢复为
  启用、0 ms、Stereo。系统深浅色恢复原来的自动模式。

截图和 UI 树保存在本地 `android/artifacts/liquidglass/`，包括 `main-light.png`、
`settings-dark.png`、`settings-light.png`、`slider-pressed.png`、`dialog-light.png` 和
`menu-light.png`。此记录验证界面和设置交互；未覆盖 API 29–32 设备、平板及实际投送中的音量操作。

## 持续拖动修复（2026-09-05）

首次验证只截取了按压初期，遗漏了持续拖动时玻璃效果提前消失的问题。
原因是点击识别的 `tryAwaitRelease()` 在横向拖动接管时返回取消，原代码仍执行 `release()`，
与拖动识别的 `press()` 竞争。修复后点击识别取消不再控制释放；新一次按压还会取消之前的延迟释放任务。

真机验证：按住移动后停留 2 秒，再反向移动并保持到 4 秒，滑块始终保持透明折射；松手后恢复白色。
对应截图为 `slider-fix-held-2s.png`、`slider-fix-held-4s.png`、`slider-fix-released.png`。
点击后立即重新拖动也保持玻璃状态（`slider-fix-repress.png`）。Kotlin 编译、APK 构建和 88 项单元测试通过。
