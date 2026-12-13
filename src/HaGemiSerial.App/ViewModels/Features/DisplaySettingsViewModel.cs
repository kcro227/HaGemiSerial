using CommunityToolkit.Mvvm.ComponentModel;
using HaGemiSerial.Core.Configuration;

namespace HaGemiSerial.App.ViewModels.Features;

/// <summary>
/// Owns RX display formatting options (encoding, ANSI colors, timestamps, delta-time, word-wrap,
/// TX/RX marks, ring buffer MB, and refresh FPS cap) backed by <see cref="DisplaySettingCodec"/>.
/// </summary>
public sealed partial class DisplaySettingsViewModel : ViewModelBase
{
    private readonly Action _onDisplayOptionsChanged;
    private readonly Action<bool> _onShowTimestampChanged;
    private readonly Action _onRefreshCapChanged;
    private readonly Action _onRingBufferSizeChanged;
    private bool _suppressNotifications;

    public static string[] DisplayEncodingOptions => DisplaySettingCodec.EncodingLabels;
    public static string[] TimestampFormatOptions => DisplaySettingCodec.TimestampFormatLabels;
    public static string[] RefreshCapOptions => DisplaySettingCodec.RefreshCapLabels;

    public DisplaySettingsViewModel(
        Action onDisplayOptionsChanged,
        Action<bool> onShowTimestampChanged,
        Action onRefreshCapChanged,
        Action onRingBufferSizeChanged)
    {
        _onDisplayOptionsChanged = onDisplayOptionsChanged;
        _onShowTimestampChanged = onShowTimestampChanged;
        _onRefreshCapChanged = onRefreshCapChanged;
        _onRingBufferSizeChanged = onRingBufferSizeChanged;
    }

    [ObservableProperty] private string _displayEncoding = "UTF-8";
    [ObservableProperty] private bool _enableAnsiColors = true;
    [ObservableProperty] private bool _showTimestamp = true;
    [ObservableProperty] private string _timestampFormat = "10:04:05.123";
    [ObservableProperty] private string _timestampCustomTemplate = "%h:%m:%s.%f";
    [ObservableProperty] private bool _showGapMarker = true;
    [ObservableProperty] private bool _showFramingReason = true;
    [ObservableProperty] private bool _showDeltaTime;
    [ObservableProperty] private bool _wordWrap;
    [ObservableProperty] private bool _filterOnlyMatching;
    [ObservableProperty] private bool _showTxInRx = true;
    [ObservableProperty] private string _txMark = "»";
    [ObservableProperty] private string _rxMark = "«";
    [ObservableProperty] private string _refreshCap = "无上限";
    [ObservableProperty] private int _ringBufferSizeMb = 64;

    public bool IsCustomTimestampSelected => TimestampFormat == "自定义模板…";
    public bool IsUnlimitedRefreshCap => DisplaySettingCodec.IsUnlimitedRefreshCap(RefreshCap);
    public double? GetRefreshMinIntervalMs() => DisplaySettingCodec.GetRefreshMinIntervalMs(RefreshCap);

    public void LoadFrom(AppSettings settings)
    {
        _suppressNotifications = true;
        try
        {
            DisplayEncoding = DisplaySettingCodec.EncodingKeyToLabel(settings.EncodingName);
            EnableAnsiColors = settings.EnableAnsiColors;
            ShowTimestamp = settings.ShowTimestamp;
            TimestampFormat = DisplaySettingCodec.TimestampKeyToLabel(settings.TimestampFormat);
            TimestampCustomTemplate = settings.TimestampCustomTemplate;
            ShowGapMarker = settings.ShowGapMarker;
            ShowFramingReason = settings.ShowFramingReason;
            ShowDeltaTime = settings.ShowDeltaTime;
            WordWrap = settings.WordWrap;
            FilterOnlyMatching = settings.FilterOnlyMatching;
            ShowTxInRx = settings.ShowTxInRx;
            TxMark = settings.TxMark;
            RxMark = settings.RxMark;
            RefreshCap = DisplaySettingCodec.RefreshCapValueToLabel(settings.RefreshFpsCap);
            RingBufferSizeMb = Math.Clamp(settings.RingBufferSizeMb, 1, 256);
        }
        finally
        {
            _suppressNotifications = false;
        }

        OnPropertyChanged(nameof(IsCustomTimestampSelected));
    }

    public AppSettings ApplyTo(AppSettings settings) => settings with
    {
        EncodingName = DisplaySettingCodec.EncodingLabelToKey(DisplayEncoding),
        EnableAnsiColors = EnableAnsiColors,
        ShowTimestamp = ShowTimestamp,
        TimestampFormat = DisplaySettingCodec.TimestampLabelToKey(TimestampFormat),
        TimestampCustomTemplate = TimestampCustomTemplate,
        ShowGapMarker = ShowGapMarker,
        ShowFramingReason = ShowFramingReason,
        ShowDeltaTime = ShowDeltaTime,
        WordWrap = WordWrap,
        FilterOnlyMatching = FilterOnlyMatching,
        ShowTxInRx = ShowTxInRx,
        TxMark = TxMark ?? string.Empty,
        RxMark = RxMark ?? string.Empty,
        RefreshFpsCap = DisplaySettingCodec.RefreshCapLabelToValue(RefreshCap),
        RingBufferSizeMb = RingBufferSizeMb,
    };

    private void NotifyDisplayChanged()
    {
        if (!_suppressNotifications)
        {
            _onDisplayOptionsChanged();
        }
    }

    partial void OnDisplayEncodingChanged(string value) => NotifyDisplayChanged();
    partial void OnEnableAnsiColorsChanged(bool value) => NotifyDisplayChanged();
    partial void OnShowTimestampChanged(bool value)
    {
        if (_suppressNotifications) return;
        _onShowTimestampChanged(value);
        _onDisplayOptionsChanged();
    }
    partial void OnTimestampFormatChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomTimestampSelected));
        NotifyDisplayChanged();
    }
    partial void OnTimestampCustomTemplateChanged(string value) => NotifyDisplayChanged();
    partial void OnShowGapMarkerChanged(bool value) => NotifyDisplayChanged();
    partial void OnShowFramingReasonChanged(bool value) => NotifyDisplayChanged();
    partial void OnShowDeltaTimeChanged(bool value) => NotifyDisplayChanged();
    partial void OnWordWrapChanged(bool value) => NotifyDisplayChanged();
    partial void OnFilterOnlyMatchingChanged(bool value) => NotifyDisplayChanged();
    partial void OnShowTxInRxChanged(bool value) => NotifyDisplayChanged();
    partial void OnTxMarkChanged(string value) => NotifyDisplayChanged();
    partial void OnRxMarkChanged(string value) => NotifyDisplayChanged();

    partial void OnRefreshCapChanged(string value)
    {
        if (!_suppressNotifications)
        {
            _onRefreshCapChanged();
        }
    }

    partial void OnRingBufferSizeMbChanged(int value)
    {
        var clamped = Math.Clamp(value, 1, 256);
        if (clamped != value)
        {
            RingBufferSizeMb = clamped;
            return;
        }

        if (!_suppressNotifications)
        {
            _onRingBufferSizeChanged();
        }
    }
}
