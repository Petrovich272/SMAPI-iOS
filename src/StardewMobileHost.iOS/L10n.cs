using Foundation;

namespace StardewMobileHost.iOS;

/// <summary>
/// Lightweight system-locale helper (English default for all non-Russian iOS locales; Russian when iOS language starts with "ru").
/// </summary>
internal static class L10n
{
    public static bool IsRu { get; } = DetectRussian();

    private static bool DetectRussian()
    {
        try
        {
            var langs = NSLocale.PreferredLanguages;
            if (langs != null && langs.Length > 0)
                return langs[0].StartsWith("ru", StringComparison.OrdinalIgnoreCase);
        }
        catch { }

        return System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
            .Equals("ru", StringComparison.OrdinalIgnoreCase);
    }

    public static string T(string en, string ru) => IsRu ? ru : en;
}
