using DLNACast.Core.Localization;

namespace DLNACast.App.Localization;

public sealed class UiText
{
    public string PageHeading => SystemLanguage.Select("投送 Windows 音频", "Cast Windows audio");
    public string PageSubtitle => SystemLanguage.Select(
        "选择播放设备与音频来源，然后开始投送。",
        "Choose playback devices and an audio source to start casting.");
    public string CastStatus => SystemLanguage.Select("投送状态", "Cast status");
    public string CastStatusSubtitle => SystemLanguage.Select(
        "实时连接与传输信息",
        "Live connection and transport details");
    public string CastDuration => SystemLanguage.Select("投送时间", "Casting duration");
    public string MiPlay => SystemLanguage.Select("小米妙播", "MiPlay");
    public string AudioSource => SystemLanguage.Select("音频来源", "Audio source");
    public string AudioSourceHint => SystemLanguage.Select("选择整个输出设备或单个应用", "Choose an entire output device or a single app");
    public string AllOutputAudio => SystemLanguage.Select("输出设备全部声音", "All output device audio");
    public string AllOutputAudioDescription => SystemLanguage.Select(
        "投送当前输出设备的所有声音",
        "Cast all audio from the current output device");
    public string AppAndChildren => SystemLanguage.Select("应用及其子进程", "App and child processes");
    public string AppAndChildrenDescription => SystemLanguage.Select(
        "仅投送所选应用及其子进程",
        "Cast only the selected app and its child processes");
    public string SpeakersOnly => SystemLanguage.Select("仅音箱播放", "Speakers only");
    public string SpeakersOnlyTooltip => SystemLanguage.Select(
        "开启后电脑不出声、仅所选音箱播放。已安装虚拟音频驱动时自动切换虚拟扬声器；未安装驱动时仅全局模式支持，单应用模式需安装驱动",
        "Play only on the selected speakers with no PC sound. Uses the virtual speaker when installed; without the driver, only all-output mode is supported and single-app mode requires the driver");
    public string NoAudioSources => SystemLanguage.Select("未找到可用音频来源", "No audio sources found");
    public string Refresh => SystemLanguage.Select("刷新", "Refresh");
    public string RefreshAudioSources => SystemLanguage.Select("刷新音频来源", "Refresh audio sources");
    public string PlaybackDevices => SystemLanguage.Select("播放设备", "Playback devices");
    public string StereoSplit => SystemLanguage.Select("立体声", "Stereo");
    public string StereoSplitTooltip => SystemLanguage.Select(
        "左、右声道可分别选择多台音箱；同一台音箱只能分配到一个声道",
        "Assign multiple speakers to either channel; each speaker can belong to only one channel");
    public string RefreshPlaybackDevices => SystemLanguage.Select("刷新播放设备", "Refresh playback devices");
    public string NoPlaybackDevices => SystemLanguage.Select(
        "未发现播放设备，请确认音箱和电脑位于同一局域网。",
        "No playback devices found. Make sure the speakers and PC are on the same local network.");
    public string TrayHint => SystemLanguage.Select(
        "关闭窗口后，应用仍会在系统托盘运行。",
        "The app keeps running in the system tray after the window is closed.");
    public string LaunchAtStartup => SystemLanguage.Select(
        "开机自动启动（后台托盘）",
        "Launch at Windows startup (minimized to tray)");
    public string LaunchAtStartupTooltip => SystemLanguage.Select(
        "登录 Windows 时自动在系统托盘静默启动 MiPlay Cast",
        "Automatically start MiPlay Cast silently in the system tray when signing in to Windows");
    public string VirtualDriverDialogTitle => SystemLanguage.Select(
        "配置单应用静默输出",
        "Set up single-app silent output");
    public string VirtualDriverDialogMessage => SystemLanguage.Select(
        "单独投送应用并开启“仅音箱播放”（电脑静音、仅音箱发声）需要一个无声输出设备。\n\n请选择以下任意一种免关安全启动的方案：\n1. 安装免费且微软正式签名的 VB-Cable 虚拟声卡（安装后点击“刷新”即可自动识别）。\n2. 在“静默输出设备”下拉框中选择电脑上空闲的输出口（如未接音箱的显示器 HDMI/DP 音频）。",
        "Single-app \"Speakers only\" playback (PC muted, sound on speakers only) needs a silent output endpoint.\n\nChoose either Secure-Boot-friendly option:\n1. Install the free Microsoft-signed VB-Cable virtual audio device (click Refresh after installing).\n2. Choose an unused PC audio output (such as an unused monitor HDMI/DP output) in the \"Silent output endpoint\" dropdown.");
    public string DownloadVbCable => SystemLanguage.Select("下载 VB-Cable（推荐）", "Download VB-Cable");
    public string DownloadVbCableShort => SystemLanguage.Select("下载 VB-Cable", "VB-Cable");
    public string Later => SystemLanguage.Select("稍后再说", "Later");
    public string VirtualDriverBannerMessage => SystemLanguage.Select(
        "未检测到虚拟声卡（如 VB-Cable），可在上方选择空闲输出口，或下载安装 VB-Cable（微软签名、免关安全启动）。",
        "No virtual audio device (such as VB-Cable) detected. Pick an unused output above or install Microsoft-signed VB-Cable.");
    public string SilentOutputLabel => SystemLanguage.Select("静默输出设备（单应用仅音箱播放）", "Silent output endpoint (single-app speakers only)");
    public string SilentOutputAutoOption => SystemLanguage.Select("自动检测虚拟声卡（VB-Cable 等）", "Auto-detect virtual audio device (VB-Cable, etc.)");
    public string MiPlayTimeOffsetLabel => SystemLanguage.Select("同步缓冲延迟 (TIME_OFFSET)", "Sync buffer delay (TIME_OFFSET)");
    public string MiPlayTimeOffsetHint => SystemLanguage.Select(
        "关闭时为 0 ms 极低延迟直通（推荐单音箱）；开启后启用时钟同步并可调节缓冲（100–1000 ms，多音箱/立体声建议 150–250 ms）。",
        "Off uses 0 ms ultra-low-latency pass-through (best for a single speaker); turn on for clock sync and buffer adjustment (100–1000 ms, 150–250 ms recommended for multi-speaker or stereo).");
    public string MetricSpeakers => SystemLanguage.Select("活跃音箱", "Speakers");
    public string MetricBuffer => SystemLanguage.Select("缓冲", "Buffer");
    public string MetricLatency => SystemLanguage.Select("设备延迟", "Latency");
    public string MetricDrops => SystemLanguage.Select("溢出 / 欠载", "Over / Under");
    public string SpeakerStatusListTitle => SystemLanguage.Select("音箱实时状态", "Live speaker status");
    public string CheckForUpdates => SystemLanguage.Select("检查更新", "Check for updates");
    public string CheckingForUpdates => SystemLanguage.Select("正在检查…", "Checking…");
    public string DownloadUpdate => SystemLanguage.Select("下载更新", "Download update");
    public string DownloadingUpdate => SystemLanguage.Select("正在下载更新…", "Downloading update…");
    public string RestartToUpdate => SystemLanguage.Select("重启并更新", "Restart to update");
    public string UpdateUpToDate => SystemLanguage.Select("当前已是最新版本", "You're up to date");
    public string UpdateDevBuildHint => SystemLanguage.Select(
        "当前为便携/开发版，仅通过安装程序安装的版本支持应用内自动更新。",
        "In-app updates are only available for installed builds.");
    public string Dismiss => SystemLanguage.Select("关闭", "Dismiss");
    public string ExportLogs => SystemLanguage.Select("导出日志", "Export logs");
    public string ExportLogsTooltip => SystemLanguage.Select(
        "将运行日志、启动日志与当前配置打包导出为 ZIP，便于排查问题",
        "Export runtime logs, startup log, and settings as a ZIP archive for troubleshooting");
}
