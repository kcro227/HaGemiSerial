using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace HaGemiSerial.App.Services;

public static class LocalizationService
{
    private static IResourceProvider? _activeDictionary;
    public static string CurrentLanguage { get; private set; } = "zh-CN";

    public static event EventHandler<string>? LanguageChanged;

    public static void ApplyLanguage(string languageCode)
    {
        var normalized = languageCode.Equals("en-US", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-CN";
        CurrentLanguage = normalized;

        if (Application.Current is null)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyLanguage(normalized));
            return;
        }

        var uri = new Uri($"avares://HaGemiSerial.App/Localization/{normalized}.axaml");
        var loaded = (ResourceDictionary)AvaloniaXamlLoader.Load(uri);

        var merged = Application.Current.Resources.MergedDictionaries;
        if (_activeDictionary is not null)
        {
            merged.Remove(_activeDictionary);
        }

        merged.Add(loaded);
        _activeDictionary = loaded;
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
