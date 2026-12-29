using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Foundatio.Utility;
using Xunit;

namespace Foundatio.Tests.Utility;

public class PropertyDictionaryTests
{
    [Theory]
    [InlineData("SortedDictionary")]
    [InlineData("SortedList")]
    [InlineData("ImmutableSortedDictionary")]
    public void Copy_WithOrderingComparer_KeepsKeyLookup(string type)
    {
        // Arrange
        // Comparer<T>.Create only orders keys, it does not implement IEqualityComparer<T>.
        var comparer = Comparer<string>.Create(StringComparer.OrdinalIgnoreCase.Compare);
        IDictionary<string, string> properties = type switch
        {
            "SortedDictionary" => new SortedDictionary<string, string>(comparer) { ["Order"] = "42" },
            "SortedList" => new SortedList<string, string>(comparer) { ["Order"] = "42" },
            _ => ImmutableSortedDictionary.Create<string, string>(comparer).Add("Order", "42")
        };

        // Act
        var copy = PropertyDictionary.Copy(properties);
        copy["added"] = "value";

        // Assert
        Assert.Equal("42", copy["order"]);
        Assert.False(properties.ContainsKey("added"));
    }
}
