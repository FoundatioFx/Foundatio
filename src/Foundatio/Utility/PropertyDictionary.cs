using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Foundatio.Utility;

internal static class PropertyDictionary
{
    /// <summary>
    /// Copies message properties so that a key found in the caller's dictionary is also found in the copy.
    /// </summary>
    public static IDictionary<string, string> Copy(IDictionary<string, string> properties)
    {
        // A sorted dictionary decides which keys are equal by order, and an ordering comparer can't be used by a hash table.
        return properties switch
        {
            SortedDictionary<string, string> dictionary => new SortedDictionary<string, string>(dictionary, dictionary.Comparer),
            SortedList<string, string> dictionary => new SortedDictionary<string, string>(dictionary, dictionary.Comparer),
            ImmutableSortedDictionary<string, string> dictionary => new SortedDictionary<string, string>(dictionary, dictionary.KeyComparer),
            _ => new Dictionary<string, string>(properties, GetKeyComparer(properties))
        };
    }

    private static IEqualityComparer<string>? GetKeyComparer(IDictionary<string, string> properties)
    {
        return properties switch
        {
            Dictionary<string, string> dictionary => dictionary.Comparer,
            ConcurrentDictionary<string, string> dictionary => dictionary.Comparer,
            ImmutableDictionary<string, string> dictionary => dictionary.KeyComparer,
            _ => null
        };
    }
}
