using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace HaGemiSerial.App.ViewModels;

public enum ToastKind
{
    Info = 0,
    Success = 1,
    Warn = 2,
    Error = 3,
}

public sealed class ToastNotificationItem(string message, ToastKind kind)
{
    private static readonly IBrush SuccessBrush = new SolidColorBrush(Color.Parse("#89D185")).ToImmutable();
    private static readonly IBrush WarnBrush = new SolidColorBrush(Color.Parse("#CCA700")).ToImmutable();
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#F14C4C")).ToImmutable();
    private static readonly IBrush InfoBrush = new SolidColorBrush(Color.Parse("#007ACC")).ToImmutable();

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Message { get; } = message;
    public ToastKind Kind { get; } = kind;
    public IBrush AccentBrush { get; } = kind switch
    {
        ToastKind.Success => SuccessBrush,
        ToastKind.Warn => WarnBrush,
        ToastKind.Error => ErrorBrush,
        _ => InfoBrush,
    };
}

public interface IToastService : IDisposable
{
    ObservableCollection<ToastNotificationItem> Toasts { get; }
    string LatestMessage { get; }
    bool IsVisible { get; }
    void Show(string message, ToastKind kind = ToastKind.Info);
    void Dismiss(ToastNotificationItem? item);
}

/// <summary>
/// Centralized toast notification manager with bounded queue (max 5) and cancellable auto-dismiss timers.
/// </summary>
public sealed partial class ToastService : ViewModelBase, IToastService
{
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public ObservableCollection<ToastNotificationItem> Toasts { get; } = [];

    [ObservableProperty] private string _latestMessage = string.Empty;
    [ObservableProperty] private bool _isVisible;

    public void Show(string message, ToastKind kind = ToastKind.Info)
    {
        if (string.IsNullOrWhiteSpace(message) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        void Enqueue()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var item = new ToastNotificationItem(message, kind);
            using (_sync.EnterScope())
            {
                while (Toasts.Count >= 5)
                {
                    Toasts.RemoveAt(0);
                }

                Toasts.Add(item);
                LatestMessage = message;
                IsVisible = true;
            }

            var delayMs = kind == ToastKind.Error ? 6000 : 3200;
            CancellationToken ct;
            try
            {
                ct = _disposeCts.Token;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested)
                    {
                        if (Avalonia.Application.Current is null)
                        {
                            Dismiss(item);
                        }
                        else
                        {
                            Dispatcher.UIThread.Post(() => Dismiss(item));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Normal shutdown cancellation
                }
            }, CancellationToken.None);
        }

        if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            Enqueue();
        }
        else
        {
            Dispatcher.UIThread.Post(Enqueue);
        }
    }

    [RelayCommand]
    public void Dismiss(ToastNotificationItem? item)
    {
        using (_sync.EnterScope())
        {
            if (item is not null)
            {
                Toasts.Remove(item);
            }

            IsVisible = Toasts.Count > 0;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _disposeCts.Dispose();
    }
}
