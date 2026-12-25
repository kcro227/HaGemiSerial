using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;

namespace HaGemiSerial.App.Services;

public static class LocalizationService
{
    private static IResourceProvider? _activeDictionary;
    private static string? _loadedLanguage;
    public static string CurrentLanguage { get; private set; } = "zh-CN";

    public static event EventHandler<string>? LanguageChanged;

    public static void ApplyLanguage(string languageCode)
    {
        var normalized = languageCode.Equals("en-US", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-CN";

        if (Application.Current is null)
        {
            var prevNoApp = CurrentLanguage;
            CurrentLanguage = normalized;
            if (!string.Equals(prevNoApp, normalized, StringComparison.OrdinalIgnoreCase))
            {
                LanguageChanged?.Invoke(null, normalized);
            }

            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyLanguage(normalized));
            return;
        }

        var previous = CurrentLanguage;
        CurrentLanguage = normalized;

        var merged = Application.Current.Resources.MergedDictionaries;
        if (_activeDictionary is null)
        {
            for (var i = 0; i < merged.Count; i++)
            {
                if (merged[i] is ResourceInclude include
                    && include.Source?.OriginalString is { } src
                    && src.Contains("/Localization/", StringComparison.OrdinalIgnoreCase))
                {
                    _activeDictionary = include;
                    _loadedLanguage = src.Contains("en-US", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-CN";
                    break;
                }
            }
        }

        if (_activeDictionary is not null
            && string.Equals(_loadedLanguage, normalized, StringComparison.OrdinalIgnoreCase)
            && merged.Contains(_activeDictionary))
        {
            if (!string.Equals(previous, normalized, StringComparison.OrdinalIgnoreCase))
            {
                LanguageChanged?.Invoke(null, normalized);
            }

            return;
        }

        var uri = new Uri($"avares://HaGemiSerial.App/Localization/{normalized}.axaml");
        var loaded = (ResourceDictionary)AvaloniaXamlLoader.Load(uri);

        if (_activeDictionary is not null)
        {
            merged.Remove(_activeDictionary);
        }

        merged.Add(loaded);
        _activeDictionary = loaded;
        _loadedLanguage = normalized;
        LanguageChanged?.Invoke(null, normalized);
    }

    public static string ToggleLanguage()
    {
        var next = CurrentLanguage == "zh-CN" ? "en-US" : "zh-CN";
        ApplyLanguage(next);
        return next;
    }

    public static bool IsChinese => CurrentLanguage == "zh-CN";
}
