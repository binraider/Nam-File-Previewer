using System.IO;
using System.Windows;

namespace NamFilePreviewer.Themes;

/// <summary>UI skin: ResourceDictionary swap + persisted theme id (mirrors Loc).</summary>
public static class Theme
{
    public const string Default = "Default";
    public const string UltraRig = "UltraRig";

    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NamFilePreviewer",
        "ui-theme.txt");

    private static ResourceDictionary? _themeDict;
    private static string _current = Default;

    public static string Current => _current;

    public static event EventHandler? ThemeChanged;

    public static IReadOnlyList<(string Id, string Display)> Skins { get; } =
    [
        (Default, "Default"),
        (UltraRig, "UltraRig")
    ];

    public static void InitializeFromSavedPreference()
    {
        var id = Default;
        try
        {
            if (File.Exists(SettingsPath))
            {
                var saved = File.ReadAllText(SettingsPath).Trim();
                if (IsSupported(saved))
                    id = saved;
            }
        }
        catch
        {
            // keep default
        }

        Apply(id, persist: false, raise: false);
    }

    public static void Apply(string themeId, bool persist = true, bool raise = true)
    {
        if (!IsSupported(themeId))
            themeId = Default;

        _current = themeId;

        if (Application.Current?.Resources is ResourceDictionary root)
        {
            for (var i = root.MergedDictionaries.Count - 1; i >= 0; i--)
            {
                var existing = root.MergedDictionaries[i];
                var src = existing.Source?.OriginalString ?? "";
                if (src.Contains("/Themes/", StringComparison.OrdinalIgnoreCase)
                    || src.Contains("Themes/", StringComparison.OrdinalIgnoreCase))
                    root.MergedDictionaries.RemoveAt(i);
            }

            var file = themeId == UltraRig ? "UltraRig.xaml" : "Default.xaml";
            _themeDict = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/Themes/{file}", UriKind.Absolute)
            };
            // After strings so DynamicResource theme keys resolve; before inline styles in App.xaml.
            var insertAt = 0;
            for (var i = 0; i < root.MergedDictionaries.Count; i++)
            {
                var src = root.MergedDictionaries[i].Source?.OriginalString ?? "";
                if (src.Contains("Strings.", StringComparison.OrdinalIgnoreCase))
                    insertAt = i + 1;
            }
            root.MergedDictionaries.Insert(insertAt, _themeDict);
        }

        if (persist)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                File.WriteAllText(SettingsPath, themeId);
            }
            catch
            {
                // ignore persistence failures
            }
        }

        if (raise)
            ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public static bool IsSupported(string? id) =>
        id is Default or UltraRig;
}
