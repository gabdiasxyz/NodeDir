using System.Numerics;

namespace NodeDir.Core;

internal static class AggregateNode
{
    private enum Operation { Sum, Min, Max, Average, Median }
    private static readonly NodeParameter Choice = new("operation", "OPERATION", PortType.Number, "0",
        Choices: ["Sum", "Min", "Max", "Average", "Median"]);
    private static readonly BigInteger[] PowersOfTen = Enumerable.Range(0, 29).Select(i => BigInteger.Pow(10, i)).ToArray();
    private static readonly BigInteger MaxMantissa = (BigInteger)decimal.MaxValue;

    public static NodeDefinition Definition { get; } = new("aggregate", "Aggregate", "Reduce numbers to one value, ignoring missing rows",
        null, PortType.Number, [ValueOperation.Operand("value", "VALUES", PortType.Number), Choice], Evaluate);

    private static NodeResult Evaluate(NodeContext context)
    {
        var choice = Choice.ChoiceIndex(context.Value(Choice.Id));
        if (choice < 0)
            return new([], "Choose an Aggregate operation.");
        if (context.ReadSeries("value") is not { } series)
            return new([], Scalar: TypedValue.Format(context.ReadValue("value")));

        var operation = (Operation)choice;
        var sorted = operation == Operation.Median ? new List<decimal>() : null;
        var total = BigInteger.Zero;
        var extreme = operation == Operation.Min ? decimal.MaxValue : decimal.MinValue;
        var count = 0;
        foreach (var row in series.Rows)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (row.Value is null)
                continue;
            var number = (decimal)row.Value;
            count++;
            switch (operation)
            {
                case Operation.Sum or Operation.Average: total += ExactUnits(number); break;
                case Operation.Min: extreme = Math.Min(extreme, number); break;
                case Operation.Max: extreme = Math.Max(extreme, number); break;
                case Operation.Median: sorted!.Add(number); break;
            }
        }
        if (count == 0)
            return new([], "Aggregate has no numeric values.");
        var result = operation switch
        {
            Operation.Sum => ToNumber(total, 1),
            Operation.Average => ToNumber(total, count),
            Operation.Median => Median(sorted!, context.CancellationToken),
            _ => extreme
        };
        return new([], Scalar: TypedValue.Format(result));
    }

    private static decimal Median(List<decimal> numbers, CancellationToken token)
    {
        numbers.Sort();
        token.ThrowIfCancellationRequested();
        var middle = numbers.Count / 2;
        return numbers.Count % 2 != 0 ? numbers[middle] :
            ToNumber(ExactUnits(numbers[middle - 1]) + ExactUnits(numbers[middle]), 2);
    }

    // All decimals are integer multiples of 10^-28. Accumulate those units exactly so cancellation,
    // division and even medians don't overflow or round before the final result is known.
    private static BigInteger ExactUnits(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        var magnitude = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        var units = magnitude * PowersOfTen[28 - ((bits[3] >> 16) & 0xff)];
        return bits[3] < 0 ? -units : units;
    }

    private static decimal ToNumber(BigInteger units, int divisor)
    {
        var numerator = BigInteger.Abs(units);
        if (numerator > MaxMantissa * PowersOfTen[28] * divisor)
            throw new OverflowException("Aggregate result is outside the supported Number range.");
        // Round the exact rational directly at the highest scale that fits the 96-bit mantissa.
        for (var scale = 28; scale >= 0; scale--)
        {
            var denominator = divisor * PowersOfTen[28 - scale];
            var mantissa = BigInteger.DivRem(numerator, denominator, out var remainder);
            var twice = remainder * 2;
            if (twice > denominator || (twice == denominator && !mantissa.IsEven))
                mantissa++;
            if (mantissa <= MaxMantissa)
                return new decimal((int)(uint)(mantissa & uint.MaxValue), (int)(uint)((mantissa >> 32) & uint.MaxValue),
                    (int)(uint)(mantissa >> 64), units.Sign < 0, (byte)scale);
        }
        throw new OverflowException("Aggregate result is outside the supported Number range.");
    }
}
