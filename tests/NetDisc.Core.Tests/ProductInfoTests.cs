// SPDX-License-Identifier: Apache-2.0

using NetDisc.Core;

namespace NetDisc.Core.Tests;

public sealed class ProductInfoTests
{
    [Theory]
    [InlineData("0.1.0-beta", "0.1.0-beta")]
    [InlineData("0.1.0-beta+abc1234", "0.1.0-beta")]
    [InlineData("0.1.0-beta+abc1234-dirty", "0.1.0-beta-dirty")]
    [InlineData("0.1.0-dirty", "0.1.0-dirty")]
    [InlineData("  0.1.0-beta+abc1234  ", "0.1.0-beta")]
    public void FormatVersionDropsTheCommitAndKeepsTheDirtyMarker(string input, string expected)
    {
        Assert.Equal(expected, ProductInfo.FormatVersion(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("+abc1234")]
    [InlineData("-dirty")]
    public void FormatVersionReturnsEmptyWhenNoVersionIsPresent(string? input)
    {
        Assert.Equal(string.Empty, ProductInfo.FormatVersion(input));
    }

    [Fact]
    public void RepositoryUrlIsHttps()
    {
        Assert.StartsWith("https://github.com/", ProductInfo.RepositoryUrl, StringComparison.Ordinal);
    }
}
