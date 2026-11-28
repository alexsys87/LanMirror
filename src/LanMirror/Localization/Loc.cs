using System.Globalization;
using System.Windows;
using LanMirror.Core.Services;

namespace LanMirror.Localization;

/// <summary>
/// Runtime-switchable localization. Strings live in Strings.en.xaml (base) and Strings.ru.xaml (overlay);
/// XAML uses {DynamicResource Key}, code uses <see cref="T"/> (thread-safe snapshot).
/// </summary>
public static class Loc
{
    public static readonly string[] Supported = ["en", "ru"];

    private static Dictionary<string, string> _strings = new();
    private static ResourceDictionary? _overlay;

    public static string Language { get; private set; } = "en";

    public static event EventHandler? LanguageChanged;

    public static string DefaultLanguage =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is "ru" or "be" or "uk" or "kk" ? "ru" : "en";

    public static void Apply(string? language)
    {
        language = language is not null && Supported.Contains(language) ? language : "en";
        var resources = Application.Current.Resources.MergedDictionaries;

        var english = resources.FirstOrDefault(d => d.Source?.OriginalString.EndsWith("Strings.en.xaml", StringComparison.OrdinalIgnoreCase) == true);
        if (english is null)
        {
            english = new ResourceDictionary { Source = new Uri("pack://application:,,,/Localization/Strings.en.xaml") };
            resources.Add(english);
        }

        if (_overlay is not null)
        {
            resources.Remove(_overlay);
            _overlay = null;
        }

        var map = english.Keys.OfType<string>().ToDictionary(k => k, k => english[k] as string ?? k);

        if (language != "en")
        {
            _overlay = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Localization/Strings.{language}.xaml") };
            resources.Add(_overlay);
            foreach (var key in _overlay.Keys.OfType<string>())
            {
                if (_overlay[key] is string s) map[key] = s;
            }
        }

        _strings = map;
        Language = language;
        WebText.Language = language;

        var culture = CultureInfo.GetCultureInfo(language == "ru" ? "ru-RU" : "en-US");
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;

        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string T(string key) => _strings.TryGetValue(key, out var v) ? v : key;

    public static string F(string key, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(key), args);
}
