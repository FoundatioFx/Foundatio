using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Foundatio.Utility;

internal static class PropertyDictionary
{
    public static IDictionary<string, string> Copy(IDictionary<string, string> properties)
    {
        return new Dictionary<string, string>(properties, GetKeyComparer(properties));
    }

    private static IEqualityComparer<string>? GetKeyComparer(IDictionary<string, string> properties)
    {
        return properties switch
        {
            Dictionary<string, string> dictionary => dictionary.Comparer,
            ConcurrentDictionary<string, string> dictionary => dictionary.Comparer,
            ImmutableDictionary<string, string> dictionary => dictionary.KeyComparer,
            SortedDictionary<string, string> dictionary => dictionary.Comparer as IEqualityComparer<string>,
            SortedList<string, string> dictionary => dictionary.Comparer as IEqualityComparer<string>,
            ImmutableSortedDictionary<string, string> dictionary => dictionary.KeyComparer as IEqualityComparer<string>,
            _ => null
        };
    }
}
