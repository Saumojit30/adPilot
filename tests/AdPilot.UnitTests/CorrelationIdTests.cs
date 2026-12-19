using AdPilot.Api.Diagnostics;
using Xunit;

namespace AdPilot.UnitTests;

public sealed class CorrelationIdTests
{
    [Fact]
    public void Supplied_valid_id_is_echoed_unchanged()
    {
        Assert.Equal("req-123_abc.def", CorrelationId.Resolve("req-123_abc.def"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has spaces and/slashes")]
    [InlineData("line\nbreak")]
    public void Missing_or_unsafe_id_is_replaced(string? supplied)
    {
        var resolved = CorrelationId.Resolve(supplied);
        Assert.True(CorrelationId.IsValid(resolved));
        Assert.NotEqual(supplied, resolved);
    }

    [Fact]
    public void Overlong_id_is_replaced()
    {
        var supplied = new string('a', CorrelationId.MaxLength + 1);
        Assert.NotEqual(supplied, CorrelationId.Resolve(supplied));
    }
}
