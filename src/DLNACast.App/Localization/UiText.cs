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
    public string VirtualDriverDialogTitle => SystemLanguage.Select(
        "安装虚拟音频驱动",
        "Install virtual audio driver");
    public string VirtualDriverDialogMessage => SystemLanguage.Select(
        "单独投送应用（特别是开启“仅音箱播放”让电脑静音、仅音箱发声）需要安装 DLNA Cast Virtual Speaker 虚拟音频驱动。\n\n应用已内置驱动安装包：点击“立即安装”将以管理员身份运行安装程序（测试签名驱动可能需要关闭安全启动并重启 Windows），也可以点击“打开安装包”手动查看或使用安装包。",
        "Casting a single app (especially with \"Speakers only\" enabled so your PC stays silent) requires installing the DLNA Cast Virtual Speaker driver.\n\nA driver installer package is bundled with the app: click \"Install now\" to run the installer as administrator (test-signed drivers may require disabling Secure Boot and restarting Windows), or click \"Open installer\" to inspect or run the package manually.");
    public string VirtualDriverPackageMissingMessage => SystemLanguage.Select(
        "未在应用目录中找到内置虚拟驱动安装包，请先构建或打包驱动安装包。",
        "The bundled virtual audio driver installer package was not found. Build or package the driver installer first.");
    public string InstallVirtualDriver => SystemLanguage.Select("立即安装", "Install now");
    public string OpenVirtualDriverPackage => SystemLanguage.Select("打开安装包", "Open installer");
    public string Later => SystemLanguage.Select("稍后再说", "Later");
    public string VirtualDriverBannerMessage => SystemLanguage.Select(
        "未检测到虚拟音频驱动，单应用“仅音箱播放”需要安装驱动。",
        "Virtual audio driver not detected. Single-app speaker-only playback requires installing the driver.");
    public string InstallDriverShort => SystemLanguage.Select("安装驱动", "Install driver");
    public string DriverPackageShort => SystemLanguage.Select("安装包", "Installer");
}
