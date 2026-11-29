using System.Globalization;

namespace TerminalSsh.Core;

public static class CoreText
{
    public static string Get(string english, string chinese) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? chinese : english;
}
