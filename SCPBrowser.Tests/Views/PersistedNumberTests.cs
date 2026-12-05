using System.Globalization;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Views;

/// <summary>The one reader and writer of numbers a project keeps: invariant text out, either separator in.</summary>
public class PersistedNumberTests
{
    private static T Under<T>(string culture, Func<T> body)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try { return body(); }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Theory]
    [InlineData("pt-BR")]
    [InlineData("de-DE")]
    [InlineData("en-US")]
    public void ANumberIsWrittenInvariantAndReadBackExactly(string culture)
    {
        foreach (double value in new[] { 0.05, 0.75, 1e-5, 123456.789, 1.0 / 3.0 })
        {
            string text = Under(culture, () => PersistedNumber.Write(value));
            Assert.Equal(value, double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture));
            Assert.True(Under(culture, () => PersistedNumber.TryRead(text, out double read) && read == value), text);
        }
        Assert.Equal("1234", Under(culture, () => PersistedNumber.Write(1234)));
    }

    [Theory]
    [InlineData("pt-BR", "0.05", 0.05)]
    [InlineData("pt-BR", "0,05", 0.05)]
    [InlineData("de-DE", "0.05", 0.05)]
    [InlineData("de-DE", "0,05", 0.05)]
    [InlineData("en-US", "0,05", 0.05)]
    [InlineData("pt-BR", " 1,5 ", 1.5)]
    [InlineData("pt-BR", "1E-05", 1e-5)]
    [InlineData("pt-BR", "1,5E-05", 1.5e-5)]
    public void TextWrittenUnderAnyCultureReadsAsWritten(string culture, string text, double expected)
    {
        Assert.True(Under(culture, () => PersistedNumber.TryRead(text, out double value) && value == expected), text);
    }

    [Theory]
    [InlineData("1.234,5")]
    [InlineData("1,234,5")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("abc")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void TextThisProgramNeverWritesIsRefused(string text)
    {
        Assert.False(Under("pt-BR", () => PersistedNumber.TryRead(text, out double _)));
    }

    [Fact]
    public void WholeNumbersReadInvariant()
    {
        Assert.True(Under("de-DE", () => PersistedNumber.TryRead("3", out int three) && three == 3));
        Assert.False(PersistedNumber.TryRead("3.0", out int _));
    }
}
