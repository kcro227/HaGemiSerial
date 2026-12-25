using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Protocols.Escaping;
using HaGemiSerial.Protocols.Parsing;

namespace HaGemiSerial.App.ViewModels.Features;

public sealed partial class ProtocolsViewModel
{
    private readonly IDialogService _dialogs;
    private const int ExtensionSizeLimit = 65536;
    private int _previewRevision;
    public ObservableCollection<ProtocolRuleConfig> Rules { get; } = [];

    [ObservableProperty] private string _extensionJson = string.Empty;
    [ObservableProperty] private string _sampleHex = string.Empty;
    [ObservableProperty] private string _preview = string.Empty;
    [ObservableProperty] private bool _invalidExtension;
    [ObservableProperty] private bool _duplicateHeader;
    [ObservableProperty] private bool _fileError;
    [ObservableProperty] private bool _sampleMismatch;
    [ObservableProperty] private bool _installed;
    [ObservableProperty] private bool _exported;

    partial void OnExtensionJsonChanged(string value) => ResetPreview();
    partial void OnSampleHexChanged(string value) => ResetPreview();

    private void ResetPreview()
    {
        _previewRevision++;
        PendingRemoval = null;
        InvalidExtension = DuplicateHeader = FileError = SampleMismatch = Installed = Exported = false;
        Preview = string.Empty;
    }

    [RelayCommand]
    private void LoadExample()
    {
        ExtensionJson = JsonSerializer.Serialize(new ProtocolRuleConfig
        {
            Id = "example-a5", IsEnabled = false, Name = "Sensor A5", HeaderHex = "A5", MinFrameLength = 3, ChecksumMode = "None",
            LengthFieldSize = 0, LengthFieldOffset = 0,
            Fields = [new ProtocolFieldConfig { Name = "Voltage", ByteOffset = 1, Scale = 0.001, Unit = "V" }],
        }, AppJsonSerializerContext.Default.ProtocolRuleConfig);
        SampleHex = "A5 E4 0C";
        TestExtension();
    }

    [RelayCommand]
    private async Task ImportExtensionAsync()
    {
        ResetPreview();
        var revision = _previewRevision;
        try
        {
            var path = await _dialogs.PickOpenFileAsync("Protocol JSON", [new FileFilterOption("JSON", ["*.json"])]);
            if (path is null || revision != _previewRevision) return;
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            if (file.Length > ExtensionSizeLimit)
            {
                ExtensionJson = string.Empty;
                InvalidExtension = true;
                return;
            }
            using var reader = new StreamReader(file);
            var json = await reader.ReadToEndAsync();
            if (revision != _previewRevision) return;
            ExtensionJson = json;
            SampleHex = string.Empty;
            ReadExtension();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (revision == _previewRevision) FileError = true;
        }
    }

    [RelayCommand]
    private async Task ExportExtensionAsync(ProtocolRuleConfig? rule)
    {
        if (rule is null || !Rules.Contains(rule)) return;
        ResetPreview();
        var revision = _previewRevision;
        try
        {
            var path = await _dialogs.PickSaveFileAsync("Protocol JSON", "protocol.json", "json");
            if (path is null || revision != _previewRevision) return;
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(rule, AppJsonSerializerContext.Default.ProtocolRuleConfig));
            if (revision == _previewRevision) Exported = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (revision == _previewRevision) FileError = true;
        }
    }

    private ProtocolRuleConfig? ReadExtension()
    {
        ResetPreview();
        try
        {
            if (Encoding.UTF8.GetByteCount(ExtensionJson) <= ExtensionSizeLimit &&
                JsonSerializer.Deserialize(ExtensionJson, AppJsonSerializerContext.Default.ProtocolRuleConfig) is { } rule &&
                ProtocolParserEngine.IsValidExtension(rule))
                return rule with { HeaderHex = PayloadCodec.ToSpacedHex(PayloadCodec.ParseHex(rule.HeaderHex)) };
        }
        catch (JsonException) { }
        InvalidExtension = true;
        return null;
    }

    [RelayCommand]
    private void TestExtension()
    {
        if (ReadExtension() is not { } rule) return;
        var parser = new ProtocolParserEngine();
        parser.UpdateRules([rule with { IsEnabled = true }]);
        try
        {
            if (parser.TryParse(PayloadCodec.ParseHex(SampleHex), out var parsed) && parsed is not null)
            {
                Preview = string.Join(Environment.NewLine, parsed.Fields.Select(f => $"{f.Name}   {f.DisplayValue} {f.Unit}"));
                SampleMismatch = !parsed.ChecksumValid;
                return;
            }
        }
        catch (FormatException) { }
        SampleMismatch = true;
    }

    [RelayCommand]
    private void InstallExtension()
    {
        if (ReadExtension() is not { } rule) return;
        if (Rules.Any(other => Conflicts(other.HeaderHex, rule.HeaderHex)))
        {
            DuplicateHeader = true;
            return;
        }

        Rules.Add(rule with { Id = Guid.NewGuid().ToString("N"), IsEnabled = false });
        UpdateParser();
        Installed = true;
    }

    private static bool Conflicts(string? existing, string header)
    {
        try
        {
            var a = PayloadCodec.ParseHex(existing);
            var b = PayloadCodec.ParseHex(header);
            if (a.Length == 0 || b.Length == 0) return false;
            return a.AsSpan().StartsWith(b) || b.AsSpan().StartsWith(a);
        }
        catch (FormatException) { return false; }
    }

    [RelayCommand]
    private void ToggleExtension(ProtocolRuleConfig? rule)
    {
        if (rule is null) return;
        var index = Rules.IndexOf(rule);
        if (index < 0) return;
        Rules[index] = rule with { IsEnabled = !rule.IsEnabled };
        UpdateParser();
    }

    [ObservableProperty] private ProtocolRuleConfig? _pendingRemoval;

    [RelayCommand]
    private void RequestRemoval(ProtocolRuleConfig? rule) => PendingRemoval = rule;

    [RelayCommand]
    private void RemoveExtension()
    {
        var rule = PendingRemoval;
        if (rule is null || rule.IsEnabled || !Rules.Remove(rule)) return;
        UpdateParser();
    }

    private void UpdateParser()
    {
        ResetPreview();
        _protocolParser.UpdateRules(Rules);
        _saveSettings();
    }
}
