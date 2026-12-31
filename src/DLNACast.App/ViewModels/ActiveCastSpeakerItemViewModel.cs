using System.ComponentModel;
using System.Runtime.CompilerServices;
using DLNACast.Core.Audio;
using DLNACast.Core.Engine;
using DLNACast.Core.Localization;
using Microsoft.UI.Xaml;

namespace DLNACast.App.ViewModels;

public sealed class ActiveCastSpeakerItemViewModel : INotifyPropertyChanged
{
    private string _friendlyName = string.Empty;
    private string _channelBadgeText = string.Empty;
    private string _stateText = string.Empty;
    private string _protocolSummaryText = string.Empty;
    private string _metricsText = string.Empty;
    private string _errorMessage = string.Empty;
    private CastSpeakerDisplayState _displayState;

    public ActiveCastSpeakerItemViewModel(ActiveCastSpeakerStatus status)
    {
        Udn = status.Udn;
        Update(status);
    }

    public string Udn { get; }

    public string FriendlyName
    {
        get => _friendlyName;
        private set => SetField(ref _friendlyName, value);
    }

    public string ChannelBadgeText
    {
        get => _channelBadgeText;
        private set
        {
            if (!SetField(ref _channelBadgeText, value)) return;
            OnPropertyChanged(nameof(ChannelBadgeVisibility));
        }
    }

    public Visibility ChannelBadgeVisibility =>
        string.IsNullOrWhiteSpace(ChannelBadgeText) ? Visibility.Collapsed : Visibility.Visible;

    public string StateText
    {
        get => _stateText;
        private set => SetField(ref _stateText, value);
    }

    public Visibility SuccessStateVisibility =>
        _displayState == CastSpeakerDisplayState.Streaming ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ErrorStateVisibility =>
        _displayState == CastSpeakerDisplayState.Error ? Visibility.Visible : Visibility.Collapsed;

    public Visibility WarningStateVisibility =>
        _displayState is not (CastSpeakerDisplayState.Streaming or CastSpeakerDisplayState.Error)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string ProtocolSummaryText
    {
        get => _protocolSummaryText;
        private set => SetField(ref _protocolSummaryText, value);
    }

    public string MetricsText
    {
        get => _metricsText;
        private set => SetField(ref _metricsText, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (!SetField(ref _errorMessage, value)) return;
            OnPropertyChanged(nameof(ErrorVisibility));
        }
    }

    public Visibility ErrorVisibility =>
        string.IsNullOrWhiteSpace(ErrorMessage) ? Visibility.Collapsed : Visibility.Visible;

    public void Update(ActiveCastSpeakerStatus status)
    {
        FriendlyName = status.FriendlyName;
        ChannelBadgeText = status.ChannelRoute switch
        {
            AudioChannelRoute.LeftAsMono => SystemLanguage.Select("左声道", "Left"),
            AudioChannelRoute.RightAsMono => SystemLanguage.Select("右声道", "Right"),
            _ => string.Empty,
        };

        if (_displayState != status.DisplayState)
        {
            _displayState = status.DisplayState;
            OnPropertyChanged(nameof(SuccessStateVisibility));
            OnPropertyChanged(nameof(WarningStateVisibility));
            OnPropertyChanged(nameof(ErrorStateVisibility));
        }

        StateText = status.DisplayState switch
        {
            CastSpeakerDisplayState.Streaming => SystemLanguage.Select("播放中", "Playing"),
            CastSpeakerDisplayState.Paused => SystemLanguage.Select("已暂停", "Paused"),
            CastSpeakerDisplayState.AwaitingReceiver => SystemLanguage.Select("等待音箱", "Waiting"),
            CastSpeakerDisplayState.Connecting => SystemLanguage.Select("连接中", "Connecting"),
            CastSpeakerDisplayState.Recovering => SystemLanguage.Select("重连中", "Recovering"),
            CastSpeakerDisplayState.Stopping => SystemLanguage.Select("停止中", "Stopping"),
            CastSpeakerDisplayState.Error => SystemLanguage.Select("错误", "Error"),
            _ => SystemLanguage.Select("准备中", "Preparing"),
        };

        ProtocolSummaryText = status.BitrateKbps is int kbps && kbps > 0 && status.Protocol == CastProtocol.MiPlay
            ? $"{status.ProtocolSummary} · {kbps} kbps"
            : status.ProtocolSummary;

        MetricsText = FormatMetricsText(status);
        ErrorMessage = status.LastError ?? string.Empty;
    }

    public static string FormatMetricsText(ActiveCastSpeakerStatus status)
    {
        if (status.Protocol == CastProtocol.LocalSpeaker)
        {
            return SystemLanguage.Select("原生直出 · 0 毫秒额外延迟", "Native direct · 0 ms extra latency");
        }

        if (status.Protocol == CastProtocol.MiPlay)
        {
            var latencyPart = status.ReceiverLatencyMilliseconds is int lat
                ? SystemLanguage.Select($" · 延迟 {lat} ms", $" · Lat {lat} ms")
                : string.Empty;
            return SystemLanguage.Select(
                $"缓冲 {status.BufferedMilliseconds} ms{latencyPart} · AU {status.AccessUnits} · RTP {status.RtpFrames} · 溢 {status.Overruns} / 欠 {status.Underruns}",
                $"Buf {status.BufferedMilliseconds} ms{latencyPart} · AU {status.AccessUnits} · RTP {status.RtpFrames} · O/U {status.Overruns}/{status.Underruns}");
        }

        return SystemLanguage.Select(
            $"缓冲 {status.BufferedMilliseconds} ms · 溢 {status.Overruns} / 欠 {status.Underruns}",
            $"Buf {status.BufferedMilliseconds} ms · O/U {status.Overruns}/{status.Underruns}");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
