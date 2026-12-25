using DLNACast.Core.Localization;

namespace DLNACast.App.Localization;

public sealed class UiText
{
    public string PageHeading => SystemLanguage.Select("投送 Windows 音频", "Cast Windows audio");
    public string PageSubtitle => SystemLanguage.Select(
        "选择协议、播放设备与音频来源，然后开始投送。",
        "Choose a protocol, playback devices, and an audio source to start casting.");
    public string CastStatus => SystemLanguage.Select("投送状态", "Cast status");
    public string CastStatusSubtitle => SystemLanguage.Select(
        "实时连接与传输信息",
        "Live connection and transport details");
    public string CastDuration => SystemLanguage.Select("投送时间", "Casting duration");
    public string Transport => SystemLanguage.Select("传输方式", "Transport");
    public string TransportHint => SystemLanguage.Select("根据目标设备选择兼容协议", "Choose a compatible protocol for the target device");
    public string DlnaDescription => SystemLanguage.Select("兼容多数网络音箱", "Compatible with most network speakers");
    public string MiPlay => SystemLanguage.Select("小米妙播", "MiPlay");
    public string MiPlayDescription => SystemLanguage.Select("适配小米音箱", "Low-latency AAC audio");
    public string MiPlayTimeOffset => SystemLanguage.Select("TIME_OFFSET 播放预留", "TIME_OFFSET playback lead");
    public string MiPlayTimeOffsetUnit => SystemLanguage.Select("毫秒", "ms");
    public string MiPlayTimeOffsetHint => SystemLanguage.Select(
        "允许设为 0；建议 800–1000 毫秒。低于 600 毫秒可能无声或不同步，重新投送后生效。",
        "Zero is allowed; 800–1000 ms is recommended. Values below 600 ms may cause silence or desynchronization. Applies to the next cast.");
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
}
