using System;
using System.Reflection;
using System.Threading.Tasks;
using Foundatio.Messaging.Transport;
using Xunit;

namespace Foundatio.AWS.Tests.Messaging;

public class SqsMessageTransportOptionsTests
{
    [Theory]
    [InlineData("SecretKey")]
    [InlineData("secret key")]
    [InlineData("SecretAccessKey")]
    [InlineData(" Secret Access Key ")]
    [InlineData("Secret")]
    public void ToString_WithASecretInTheConnectionString_RedactsOnlyTheSecret(string secretName)
    {
        // Arrange
        var options = new SqsMessageTransportOptions
        {
            ConnectionString = $"ServiceUrl=http://localhost:4566;AccessKey=AKIDEXAMPLE;{secretName}=wJalrXUtnFEMI/K7MDENG;Region=us-east-1",
            Prefix = "dev-"
        };

        // Act
        string text = options.ToString();

        // Assert
        Assert.DoesNotContain("wJalrXUtnFEMI", text);
        Assert.Contains($"{secretName}=***", text);
        Assert.Contains("ServiceUrl=http://localhost:4566;AccessKey=AKIDEXAMPLE;", text);
        Assert.Contains(";Region=us-east-1", text);
        foreach (var property in typeof(SqsMessageTransportOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            Assert.Contains($"{property.Name} = ", text);
    }

    [Fact]
    public void ToString_WithoutAConnectionString_PrintsTheOtherOptions()
    {
        // Arrange
        var options = new SqsMessageTransportOptions { Prefix = "dev-", Fifo = true };

        // Act
        string text = options.ToString();

        // Assert
        Assert.Contains("Prefix = dev-", text);
        Assert.Contains("Fifo = True", text);
    }

    [Fact]
    public void ConnectionString_SharedWithS3FileStorage_IgnoresTheStorageOptions()
    {
        // Arrange
        const string connectionString = "ServiceUrl=http://localhost:4566;AccessKey=xxx;SecretKey=xxx;Bucket=storage;UseChunkEncoding=false;CannedACL=private";

        // Act
        var builder = new SqsMessageTransportConnectionStringBuilder(connectionString);

        // Assert
        Assert.Equal("http://localhost:4566", builder.ServiceUrl);
        Assert.Equal("xxx", builder.AccessKey);
        Assert.Equal("xxx", builder.SecretKey);
    }

    [Fact]
    public async Task Constructor_WithAConnectionStringSharedWithS3FileStorage_CreatesTheTransport()
    {
        // Act
        await using var transport = new SqsMessageTransport(new SqsMessageTransportOptions { ConnectionString = "ServiceUrl=http://localhost:4566;AccessKey=xxx;SecretKey=xxx;Bucket=storage" });

        // Assert
        Assert.NotNull(transport.Capabilities);
    }

    [Fact]
    public void ConnectionString_WithAnUnknownOption_Throws()
    {
        var exception = Assert.Throws<ArgumentException>(() => new SqsMessageTransportConnectionStringBuilder("ServiceUrl=http://localhost:4566;Queue=orders"));
        Assert.Contains("'Queue'", exception.Message);
    }
}
