using System.Globalization;
using System.IO;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private sealed class RoutingFloatValues(Dictionary<RoutingFloatKey, string>? baseline = null)
    {
        private const string FileName = "routing-float-values.tsv";
        private const string LegacyMarker = "baseline-no-float-witness.txt";
        private const string Header = "value\ttext";
        private readonly Dictionary<RoutingFloatKey, string> values = baseline ?? [];

        internal static RoutingFloatValues Read(string directory)
        {
            string witness = Path.Combine(directory, "baseline-" + FileName);
            string legacy = Path.Combine(directory, LegacyMarker);
            if (!File.Exists(witness) && File.Exists(legacy) && File.ReadAllText(legacy) == "legacy\n")
                return new RoutingFloatValues();

            using var reader = new StreamReader(witness, RoutingUtf8);
            if (reader.ReadLine() != Header)
                throw new RoutingBatchRejected("The staged PCB floating-point values have an invalid header");

            var values = new Dictionary<RoutingFloatKey, string>();
            while (reader.ReadLine() is { } line)
            {
                string[] fields = line.Split('\t');
                if (fields.Length != 2 || !RoutingFloatKey.TryParse(fields[0], out var key) ||
                    fields[1] != fields[1].Trim() ||
                    !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ||
                    !double.IsFinite(number) || !values.TryAdd(key, fields[1]))
                    throw new RoutingBatchRejected("The staged PCB floating-point values are malformed");
            }
            return new RoutingFloatValues(values);
        }

        internal string Format(double value)
        {
            if (!double.IsFinite(value))
                throw new MissingRoutingFloatValue();
            var key = RoutingFloatKey.FromDouble(value);
            if (values.TryGetValue(key, out string? text))
                return text;
            if (baseline is not null)
                throw new MissingRoutingFloatValue();
            text = FormatDelphiFloat(value);
            values.Add(key, text);
            return text;
        }

        internal void Write(string directory)
        {
            var rows = values.Select(pair => RoutingFormat($"{pair.Key.High},{pair.Key.Low},{pair.Key.Exponent}\t{pair.Value}")).ToList();
            rows.Sort(CompareRoutingRows);
            rows.Insert(0, Header);
            File.WriteAllLines(Path.Combine(directory, FileName), rows);
        }
    }

    private sealed class MissingRoutingFloatValue() : Exception("A PCB floating-point value differs from the baseline inventory");

    private readonly record struct RoutingFloatKey(int High, int Low, int Exponent)
    {
        private const int LowBits = 24;
        private const int LowMask = (1 << LowBits) - 1;
        private const int MinHigh = 1 << (52 - LowBits);
        private const int MaxHigh = 2 * MinHigh - 1;

        internal static RoutingFloatKey FromDouble(double value)
        {
            if (value == 0)
                return default;
            int exponent = Math.ILogB(value);
            // Scaling by a power of two is exact, including for subnormal values.
            long mantissa = (long)(Math.ScaleB(Math.Abs(value), -exponent) * (1L << 52));
            int high = (int)(mantissa >> LowBits);
            return new RoutingFloatKey(value < 0 ? -high : high, (int)(mantissa & LowMask), exponent);
        }

        internal static bool TryParse(string text, out RoutingFloatKey key)
        {
            key = default;
            string[] fields = text.Split(',');
            if (fields.Length != 3 ||
                !int.TryParse(fields[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int high) ||
                !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int low) ||
                !int.TryParse(fields[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int exponent))
                return false;
            if (high == 0)
                return low == 0 && exponent == 0;
            if (high is < -MaxHigh or > MaxHigh || high is > -MinHigh and < MinHigh ||
                low is < 0 or > LowMask || exponent is < -1074 or > 1023)
                return false;
            key = new RoutingFloatKey(high, low, exponent);
            return true;
        }
    }
}
