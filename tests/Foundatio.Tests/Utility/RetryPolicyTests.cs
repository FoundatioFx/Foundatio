using System;
using Foundatio.Resilience;
using Xunit;

namespace Foundatio.Tests.Utility;

public class RetryPolicyTests
{
    [Fact]
    public void Fixed_WithADelayAndAttempts_IsAPolicyEqualToTheOneBuiltFromItsDelay()
    {
        // Act
        var policy = RetryPolicy.Fixed(TimeSpan.FromSeconds(30), maxAttempts: 3);

        // Assert
        Assert.Equal(new RetryPolicy { MaxAttempts = 3, Delay = RetryPolicy.FixedDelay(TimeSpan.FromSeconds(30)) }, policy);
        Assert.Equal(TimeSpan.FromSeconds(30), policy.Delay(2));
        Assert.Equal(5, RetryPolicy.Fixed(TimeSpan.FromSeconds(1)).MaxAttempts);
    }

    [Fact]
    public void Exponential_WithTheDefaultDelays_EqualsTheDefaultPolicy()
    {
        // Act
        var policy = RetryPolicy.Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10));

        // Assert
        Assert.Equal(RetryPolicy.Default, policy);
        Assert.Equal(RetryPolicy.ExponentialDelay(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(10)), policy.Delay);
    }
}
