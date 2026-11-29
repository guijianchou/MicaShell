using System.Globalization;
using Microsoft.UI.Xaml.Markup;

namespace TerminalSsh.App;

/// <summary>The application supports English and Simplified Chinese, independent of OS language.</summary>
internal static class Localization
{
    public const string English = "en-US";
    public const string SimplifiedChinese = "zh-CN";
    public static string CurrentLanguage { get; private set; } = English;

    public static string Text(string english, string chinese) => CurrentLanguage == SimplifiedChinese ? chinese : english;

    public static void Initialize(string language)
    {
        CurrentLanguage = language == SimplifiedChinese ? SimplifiedChinese : English;
        var culture = CultureInfo.GetCultureInfo(CurrentLanguage);
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        // Unpackaged apps cannot set ApplicationLanguages.PrimaryLanguageOverride.
        // Root.Language and the CLR cultures provide the selected UI language.
    }

}

/// <summary>Evaluates once while loading XAML, including deferred flyout contents.</summary>
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed class LocalizedExtension : MarkupExtension
{
    public string English { get; set; } = "";
    public string Chinese { get; set; } = "";
    protected override object ProvideValue() => Localization.Text(English, Chinese);
}
