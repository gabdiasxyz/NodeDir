namespace NodeDir.Core;

internal enum SetOperation { Append, Union, Intersection, LeftDifference, RightDifference }

internal static class OrderedSetOperation
{
    // The order of these labels is also the persisted and wire-level index contract.
    public static NodeParameter Parameter { get; } = new("operation", "Operation", PortType.Number, "0",
        Choices: Array.AsReadOnly(new[] { "Append", "Union", "Intersection", "A - B", "B - A" }), Optional: true);

    public static SetOperation Read(NodeContext context) => (SetOperation)Parameter.ChoiceIndex(context.Value(Parameter.Id));

    // Return each side separately so callers can retain the metadata of the winning entries.
    public static (IReadOnlyList<T> A, IReadOnlyList<T> B) Select<T>(SetOperation operation, IReadOnlyList<T> a,
        IReadOnlyList<T> b, Func<T, string> key, StringComparer comparer, CancellationToken token)
    {
        return operation switch
        {
            SetOperation.Append => (a, b),
            SetOperation.Union => Union(),
            SetOperation.Intersection => (SelectFrom(a, Keys(b), includeMatches: true), []),
            SetOperation.LeftDifference => (SelectFrom(a, Keys(b)), []),
            SetOperation.RightDifference => ([], SelectFrom(b, Keys(a))),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        (IReadOnlyList<T>, IReadOnlyList<T>) Union()
        {
            var seen = new HashSet<string>(comparer);
            return (SelectFrom(a, seen), SelectFrom(b, seen));
        }

        HashSet<string> Keys(IReadOnlyList<T> items)
        {
            var keys = new HashSet<string>(comparer);
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                keys.Add(key(item));
            }
            return keys;
        }

        List<T> SelectFrom(IReadOnlyList<T> source, HashSet<string> seen, bool includeMatches = false)
        {
            var selected = new List<T>();
            foreach (var item in source)
            {
                token.ThrowIfCancellationRequested();
                var identity = key(item);
                if (includeMatches ? seen.Remove(identity) : seen.Add(identity))
                    selected.Add(item);
            }
            return selected;
        }
    }
}
