using System.Text.RegularExpressions;
using PhoneNumbers;

namespace Wasla.Domain.Common;

public sealed record NormalizedPhone(string National, string E164);

public static partial class PhoneNumberPolicy
{
    public const string DefaultRegion = "EG";

    [GeneratedRegex(@"\A\+?(?:[0-9]+|\([0-9]+\))(?:[ .-]?(?:[0-9]+|\([0-9]+\)))*\z", RegexOptions.NonBacktracking)]
    private static partial Regex PhoneSyntax();

    public static NormalizedPhone? Normalize(string? input, string? region = DefaultRegion, bool allowLandline = false)
    {
        var value = input?.Trim(' ');
        if (value is not { Length: >= 5 and <= 40 } || !PhoneSyntax().IsMatch(value)) return null;
        var digits = string.Concat(value.Where(char.IsAsciiDigit));
        var international = value.StartsWith('+') || digits.StartsWith("00", StringComparison.Ordinal);
        if (!international && region is null) return null;
        var candidate = value.StartsWith('+') ? "+" + digits : international ? "+" + digits[2..] : digits;

        var metadata = PhoneNumberUtil.GetInstance();
        try
        {
            var parsed = metadata.Parse(candidate, international ? null : region);
            if (!metadata.IsValidNumber(parsed) || region is not null && !metadata.IsValidNumberForRegion(parsed, region)) return null;
            var type = metadata.GetNumberType(parsed);
            if (region is not null && type != PhoneNumberType.MOBILE &&
                !(allowLandline && type is PhoneNumberType.FIXED_LINE or PhoneNumberType.FIXED_LINE_OR_MOBILE)) return null;
            var e164 = metadata.Format(parsed, PhoneNumberFormat.E164);
            var national = string.Concat(metadata.Format(parsed, PhoneNumberFormat.NATIONAL).Where(char.IsAsciiDigit));
            if (international ? e164 != candidate : national != candidate) return null;
            return new(national, e164);
        }
        catch (NumberParseException) { return null; }
    }

    public static bool TryOptional(string? input, out string? national, bool allowLandline = false, string? existing = null)
    {
        var value = string.IsNullOrWhiteSpace(input) ? null : input.Trim();
        national = Normalize(value, allowLandline: allowLandline)?.National;
        if (national is not null || value is null) return true;
        if (input != existing && value != existing) return false;
        national = existing;
        return true;
    }

    public static bool Equivalent(string? first, string? second)
    {
        if (string.Equals(first, second, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(first) && string.IsNullOrWhiteSpace(second)) return true;
        var a = Normalize(first, allowLandline: true) ?? Normalize(first, region: null);
        var b = Normalize(second, allowLandline: true) ?? Normalize(second, region: null);
        return a is not null && a.E164 == b?.E164;
    }

    public static string[] EgyptianRepresentations(string? input) => Normalize(input, allowLandline: true) is { } phone
        ? [phone.National, phone.E164, "00" + phone.E164[1..]] : [];
}
