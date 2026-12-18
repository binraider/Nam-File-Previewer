using System.Globalization;
using System.IO;
using System.Windows;

namespace NamFilePreviewer.Localization;

/// <summary>UI language: ResourceDictionary swap + persisted culture code.</summary>
public static class Loc
{
    public const string English = "en";
    public const string Spanish = "es";
    public const string PortugueseBrazil = "pt-BR";

    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NamFilePreviewer",
        "ui-language.txt");

    private static ResourceDictionary? _stringsDict;
    private static string _current = English;

    public static string Current => _current;

    public static event EventHandler? LanguageChanged;

    public static IReadOnlyList<(string Code, string Display)> Languages { get; } =
    [
        (English, "English"),
        (Spanish, "Español"),
        (PortugueseBrazil, "Português (Brasil)")
    ];

    public static void InitializeFromSavedPreference()
    {
        var code = English;
        try
        {
            if (File.Exists(SettingsPath))
            {
                var saved = File.ReadAllText(SettingsPath).Trim();
                if (IsSupported(saved))
                    code = saved;
            }
        }
        catch
        {
            // keep default
        }

        Apply(code, persist: false, raise: false);
    }

    public static void Apply(string cultureCode, bool persist = true, bool raise = true)
    {
        if (!IsSupported(cultureCode))
            cultureCode = English;

        _current = cultureCode;
        var culture = cultureCode switch
        {
            Spanish => new CultureInfo("es"),
            PortugueseBrazil => new CultureInfo("pt-BR"),
            _ => CultureInfo.GetCultureInfo("en")
        };
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;

        if (Application.Current?.Resources is ResourceDictionary root)
        {
            for (var i = root.MergedDictionaries.Count - 1; i >= 0; i--)
            {
                var existing = root.MergedDictionaries[i];
                var src = existing.Source?.OriginalString ?? "";
                if (src.Contains("Strings.", StringComparison.OrdinalIgnoreCase))
                    root.MergedDictionaries.RemoveAt(i);
            }

            var file = cultureCode switch
            {
                Spanish => "Strings.es.xaml",
                PortugueseBrazil => "Strings.pt-BR.xaml",
                _ => "Strings.en.xaml"
            };
            _stringsDict = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/Resources/{file}", UriKind.Absolute)
            };
            root.MergedDictionaries.Insert(0, _stringsDict);
        }

        if (persist)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                File.WriteAllText(SettingsPath, cultureCode);
            }
            catch
            {
                // ignore persistence failures
            }
        }

        if (raise)
            LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string Get(string key)
    {
        if (Application.Current?.TryFindResource(key) is string s && !string.IsNullOrEmpty(s))
            return s;
        return key;
    }

    public static string Format(string key, params object?[] args)
    {
        var template = Get(key);
        try
        {
            return string.Format(CultureInfo.CurrentUICulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    public static bool IsSupported(string? code) =>
        code is English or Spanish or PortugueseBrazil;
}
