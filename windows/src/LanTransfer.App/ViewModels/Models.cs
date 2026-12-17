using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LanTransfer.Domain;
using LanTransfer.Engine;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.App.ViewModels;

public enum NavPage
{
    Overview,
    Conversation,
    History,
    Settings,
}

public sealed partial class DeviceListItemVm : ObservableObject
{
    public required DeviceId DeviceId { get; init; }

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    private DeviceType _deviceType;

    [ObservableProperty]
    private string _ipText = string.Empty;

    [ObservableProperty]
    private bool _isTrusted;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isOnline;

    [ObservableProperty]
    private bool _isSelected;

    public string DeviceTypeLabel => UiTextMapper.DeviceTypeLabel(DeviceType);

    public string StatusBadgeText => IsConnected
        ? UiText.LabelConnectedBadge
        : IsTrusted
            ? UiText.LabelTrustedBadge
            : UiText.LabelUntrustedBadge;

    // 设备项随推送就地更新，派生属性需随之通知
    partial void OnDeviceTypeChanged(DeviceType value) => OnPropertyChanged(nameof(DeviceTypeLabel));

    partial void OnIsTrustedChanged(bool value) => OnPropertyChanged(nameof(StatusBadgeText));

    partial void OnIsConnectedChanged(bool value) => OnPropertyChanged(nameof(StatusBadgeText));
}

public sealed partial class TextBubbleVm : ObservableObject
{
    public required TextKey Key { get; init; }

    public required Direction Direction { get; init; }

    public required string RawText { get; init; }

    public required DisplayText FullDisplay { get; init; }

    public required DisplayText? CollapsedDisplay { get; init; }

    public required string TimeText { get; init; }

    [ObservableProperty]
    private TextStatus _status;

    [ObservableProperty]
    private bool _isExpanded;

    public bool IsOutgoing => Direction == Direction.Send;

    public bool IsCollapsible => CollapsedDisplay is not null;

    public DisplayText ActiveDisplay => (!IsExpanded && CollapsedDisplay is not null) ? CollapsedDisplay : FullDisplay;

    public string VisibleText => ActiveDisplay.Display;

    public string ExpandButtonText => IsExpanded ? UiText.BtnCollapse : UiText.BtnExpand;

    public string StatusText => UiTextMapper.TextStatusLabel(Status);

    public bool ShowRetry => Direction == Direction.Send && Status == TextStatus.Failed;

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ActiveDisplay));
        OnPropertyChanged(nameof(VisibleText));
        OnPropertyChanged(nameof(ExpandButtonText));
    }

    partial void OnStatusChanged(TextStatus value)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ShowRetry));
    }
}

/// <summary>传输卡片中的一行文件；随引擎推送就地更新，避免每次推送重建界面元素。</summary>
public sealed partial class TransferFileRowVm : ObservableObject
{
    public required int Index { get; init; }

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _sizeText = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private int _percent;

    [ObservableProperty]
    private bool _canOpen;

    [ObservableProperty]
    private StoredFileRef? _storedRef;

    [ObservableProperty]
    private string _mime = "application/octet-stream";

    [ObservableProperty]
    private string? _fullPath;
}

/// <summary>文件传输任务卡片；按 TransferId 复用，随引擎推送就地更新。</summary>
public sealed partial class TransferTaskCardVm : ObservableObject
{
    public required TransferId Id { get; init; }

    public required Direction Direction { get; init; }

    [ObservableProperty]
    private TaskState _state;

    [ObservableProperty]
    private string _headerText = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _progressSummary = string.Empty;

    [ObservableProperty]
    private string _speedEtaText = string.Empty;

    [ObservableProperty]
    private int _percent;

    [ObservableProperty]
    private bool _canCancel;

    [ObservableProperty]
    private bool _canResume;

    public ObservableCollection<TransferFileRowVm> Files { get; } = [];

    /// <summary>最近一次应用到本卡片的引擎快照；与新快照相同时跳过更新。</summary>
    internal TransferTaskView? LastView { get; set; }
}

public sealed class PendingFileVm
{
    public required SourceRef Ref { get; init; }

    public required string Name { get; init; }

    public required string SizeText { get; init; }
}

public sealed class HistoryItemVm
{
    public required bool IsText { get; init; }

    public RecordId? TextRecordId { get; init; }

    public TextKey? TextKey { get; init; }

    public TransferId? TransferId { get; init; }

    public int FileIndex { get; init; }

    public required string TimeText { get; init; }

    public required string PeerName { get; init; }

    public required string DirectionText { get; init; }

    public required string StatusText { get; init; }

    public required string TitleText { get; init; }

    public string? FullText { get; init; }

    /// <summary>文字较长、FullText 只是正文前缀时为完整正文的字节数（RV-M4）：复制时再读出完整原文，搜索时再查完整正文。</summary>
    public long? TextTruncatedFrom { get; init; }

    public string? SizeText { get; init; }

    public string? FullPath { get; init; }

    public StoredFileRef? StoredRef { get; init; }

    public string Mime { get; init; } = "application/octet-stream";

    public required bool CanOpenFile { get; init; }

    public required bool CanDelete { get; init; }

    public required bool IsInterruptedTask { get; init; }

    public required bool IsReceivedCompleted { get; init; }
}

public sealed partial class TrustedDeviceItemVm : ObservableObject
{
    public required DeviceId DeviceId { get; init; }

    public required string DisplayName { get; init; }

    public required DeviceType DeviceType { get; init; }

    [ObservableProperty]
    private bool _autoAccept;

    public string DeviceTypeLabel => UiTextMapper.DeviceTypeLabel(DeviceType);
}
