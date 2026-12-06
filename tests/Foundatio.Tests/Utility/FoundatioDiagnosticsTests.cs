using System.Data.Common;
using Moq;
using Xunit;

namespace Foundatio.Tests.Utility;

public class FoundatioDiagnosticsTests
{
    [Theory]
    [InlineData(FoundatioDiagnostics.BackgroundCommandTag + "\nSELECT 1;", true)]
    [InlineData("SELECT 1; " + FoundatioDiagnostics.BackgroundCommandTag, false)]
    [InlineData("SELECT 1;", false)]
    [InlineData("", false)]
    public void IsBackgroundCommand_WithACommandOrItsText_RecognisesTheTag(string text, bool expected)
    {
        var command = new Mock<DbCommand>();
        command.SetupGet(c => c.CommandText).Returns(text);

        Assert.Equal(expected, FoundatioDiagnostics.IsBackgroundCommand(command.Object));
        Assert.Equal(expected, FoundatioDiagnostics.IsBackgroundCommand(text));
    }

    [Fact]
    public void IsBackgroundCommand_WithNullOrAnotherType_ReturnsFalse()
    {
        Assert.False(FoundatioDiagnostics.IsBackgroundCommand(null));
        Assert.False(FoundatioDiagnostics.IsBackgroundCommand(42));
    }
}
