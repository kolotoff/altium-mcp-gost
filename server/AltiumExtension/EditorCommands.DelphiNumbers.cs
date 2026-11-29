using System.Globalization;
using System.Text.Json;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static readonly double[] DelphiSmallPowersOfTen =
        [1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15,
         1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22, 1e23, 1e24, 1e25, 1e26, 1e27, 1e28, 1e29, 1e30, 1e31];
    private static readonly double[] DelphiLargePowersOfTen = [1e0, 1e32, 1e64, 1e96, 1e128, 1e160, 1e192, 1e224];

    // Match Win64 Delphi FloatToStr (ffGeneral, 15 significant digits). The
    // intermediate scaling and rounding affect some values close to a decimal
    // midpoint, so even an exact conversion of the original double is different.
    private static string FormatDelphiFloat(double value)
    {
        if (!double.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value), "Expected a finite Altium number.");
        if (value == 0)
            return "0";

        // The RTL estimates the decimal point position from the binary exponent
        // using a fixed-point approximation to log10(2), then corrects overflow.
        double magnitude = Math.Abs(value);
        int decimalPoint = ((Math.ILogB(magnitude) * 0x4D10) >> 16) + 1;
        double scaled = Math.Round(ScaleDelphiPowerOfTen(magnitude, 18 - decimalPoint));
        if (scaled >= 1e18)
        {
            scaled /= 10;
            decimalPoint++;
        }

        // Convert the rounded 18-digit integer to a 15-digit decimal. The RTL
        // rounds the decimal digit at this stage away from zero.
        long rounded = ((long)Math.Round(scaled) + 500) / 1000;
        if (rounded == 1_000_000_000_000_000L)
        {
            rounded /= 10;
            decimalPoint++;
        }

        string digits = rounded.ToString("D15", CultureInfo.InvariantCulture).TrimEnd('0');
        string sign = value < 0 ? "-" : "";
        if (decimalPoint is < -3 or > 15)
        {
            string mantissa = digits.Length == 1 ? digits : digits.Insert(1, ".");
            return sign + mantissa + "E" + (decimalPoint - 1).ToString(CultureInfo.InvariantCulture);
        }
        if (decimalPoint <= 0)
            return sign + "0." + new string('0', -decimalPoint) + digits;
        return sign + (digits.Length <= decimalPoint ? digits.PadRight(decimalPoint, '0') : digits.Insert(decimalPoint, "."));
    }

    private static double ScaleDelphiPowerOfTen(double value, int exponent)
    {
        int power = Math.Abs(exponent);
        double small = DelphiSmallPowersOfTen[power % 32];
        double large = DelphiLargePowersOfTen[power / 32 % DelphiLargePowersOfTen.Length];
        double scaled = exponent >= 0 ? value * small * large : value / small / large;
        if (power >= 256)
            scaled *= exponent >= 0 ? 1e256 : 1e-256;
        return scaled;
    }

    private static JsonElement ExactDelphiNumber(double value)
    {
        using var number = JsonDocument.Parse(FormatDelphiFloat(value));
        return number.RootElement.Clone();
    }
}
