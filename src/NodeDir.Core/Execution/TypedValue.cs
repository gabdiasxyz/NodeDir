using System.Globalization;

namespace NodeDir.Core;

internal static class TypedValue
{
    public static bool TryNumber(string text, out decimal value) =>
        decimal.TryParse(text.AsSpan(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && !text.Contains('\0');

    public static bool TryIndex(string text, out int index)
    {
        index = 0;
        if (!TryNumber(text, out var number) || number < 0 || number > int.MaxValue || number != decimal.Truncate(number))
            return false;
        index = decimal.ToInt32(number);
        return true;
    }

    public static IComparable Parse(string text, PortType type) => type switch
    {
        PortType.String => text,
        PortType.Number when TryNumber(text, out var number) => number,
        PortType.Boolean when bool.TryParse(text, out var flag) => flag,
        _ => throw new FormatException($"Enter a valid {type.ToString().ToLowerInvariant()} value.")
    };

    public static string Format(IComparable value) => value switch
    {
        decimal number => number.ToString("G29", CultureInfo.InvariantCulture),
        bool flag => flag ? "true" : "false",
        DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
}
