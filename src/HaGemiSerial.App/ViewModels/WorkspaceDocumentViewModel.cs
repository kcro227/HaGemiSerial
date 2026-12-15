using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace HaGemiSerial.App.ViewModels;

/// <summary>
/// Common base class for peer workspace documents hosted in <see cref="EditorGroupViewModel"/> tabs
/// (serial sessions and independent waveform plotters).
/// </summary>
public abstract partial class WorkspaceDocumentViewModel : ViewModelBase
{
    protected static readonly IBrush BrushStatusDisconnected = new SolidColorBrush(Color.Parse("#6E7781")).ToImmutable();

    [ObservableProperty] private bool _isActiveTab;
    [ObservableProperty] private IBrush _statusDotBrush = BrushStatusDisconnected;

    public abstract string Id { get; }
    public abstract string TabDisplayLabel { get; }

    public virtual bool IsSession => false;
    public virtual bool IsWaveform => false;
    public virtual bool IsDraftDocument => false;
    public virtual bool HasTerminalDocument => false;
}
