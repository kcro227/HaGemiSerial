using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Protocols.FileTransfer;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class SessionDocumentViewModel
{
    private CancellationTokenSource? _transferCts;

    [ObservableProperty] private FileTransferProtocol _transferProtocol = FileTransferProtocol.XModem1K;
    [ObservableProperty] private string _transferFilePath = string.Empty;
    [ObservableProperty] private bool _isTransferring;
    [ObservableProperty] private double _transferPercent;
    [ObservableProperty] private string _transferStatusText = string.Empty;

    [RelayCommand]
    public async Task BrowseTransferFileAsync()
    {
        try
        {
            var path = await _deps.DialogService.PickOpenFileAsync("选择串口传输文件");
            if (!string.IsNullOrEmpty(path))
            {
                TransferFilePath = path;
            }
        }
        catch (Exception ex)
        {
            TransferStatusText = $"选择传输文件失败: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task StartFileTransferAsync()
    {
        if (IsTransferring)
        {
            return;
        }

        if (!IsConnected)
        {
            TransferStatusText = LocalizationService.IsChinese ? "请先打开串口" : "Open port first";
            return;
        }

        if (string.IsNullOrWhiteSpace(TransferFilePath) || !File.Exists(TransferFilePath))
        {
            TransferStatusText = LocalizationService.IsChinese ? "请选择有效文件" : "Select a valid file";
            return;
        }

        var filePath = TransferFilePath;
        var protocol = TransferProtocol;
        StopLoopSend();
        IsTransferring = true;
        TransferPercent = 0;
        TransferStatusText = LocalizationService.IsChinese ? "正在传输..." : "Transferring...";
        var cts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _transferCts, cts);
        prevCts?.Cancel();
        prevCts?.Dispose();

        var progress = new Progress<FileTransferProgress>(p =>
        {
            if (!ReferenceEquals(Volatile.Read(ref _transferCts), cts) || cts.IsCancellationRequested) return;
            TransferPercent = p.Percent;
            TransferStatusText = $"{p.StatusText} ({p.Percent:F1}% · {DisplayFormatters.FormatRate(p.BytesPerSecond)} · Retries:{p.Retries})";
        });

        try
        {
            await Session.RunExclusiveTransportAsync(
                (transport, ct) => SerialFileTransferEngine.SendFileAsync(
                    transport,
                    filePath,
                    protocol,
                    progress,
                    ct),
                cts.Token);
            TransferPercent = 100;
            TransferStatusText = LocalizationService.IsChinese ? "传输完成" : "Transfer complete";
        }
        catch (OperationCanceledException)
        {
            TransferStatusText = LocalizationService.IsChinese ? "已取消传输" : "Transfer canceled";
        }
        catch (Exception ex)
        {
            TransferStatusText = $"Error: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _transferCts, null, cts), cts))
            {
                cts.Dispose();
            }
            IsTransferring = false;
        }
    }

    [RelayCommand]
    public void CancelFileTransfer()
    {
        var cts = Volatile.Read(ref _transferCts);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}
