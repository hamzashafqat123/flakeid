using System.Diagnostics.CodeAnalysis;

namespace FlakeId.Core;

/// <summary>
/// A short text form: always 11 characters from 0-9, A-Z, a-z. The digits are in ASCII order and the length is
/// fixed, so comparing two texts byte by byte gives the same answer as comparing the numbers.
/// </summary>
public static class Base62
{
    public const int Length = 11; // 62^11 is a little more than 2^65

    private const string Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    public static string Encode(long id)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(id);
        return string.Create(Length, id, static (text, rest) =>
        {
            for (var i = text.Length - 1; i >= 0; i--)
            {
                (rest, var digit) = Math.DivRem(rest, 62);
                text[i] = Digits[(int)digit];
            }
        });
    }

    /// <summary>Accepts only what <see cref="Encode"/> can produce, so one ID never has two spellings.</summary>
    public static bool TryDecode([NotNullWhen(true)] string? text, out long id)
    {
        id = 0;
        if (text is null || text.Length != Length)
        {
            return false;
        }

        var value = 0L;
        foreach (var c in text)
        {
            var digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'A' and <= 'Z' => c - 'A' + 10,
                >= 'a' and <= 'z' => c - 'a' + 36,
                _ => -1,
            };
            if (digit < 0 || value > (long.MaxValue - digit) / 62)
            {
                return false;
            }

            value = (value * 62) + digit;
        }

        id = value;
        return true;
    }
}
