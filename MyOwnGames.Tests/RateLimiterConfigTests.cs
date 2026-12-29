using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.Extensions.Configuration;
using MyOwnGames.Services;
using Xunit;

public class RateLimiterConfigTests
{
    private static bool InvokeTryParseDouble(string value, out double result)
    {
        var method = typeof(RateLimiterService).GetMethod(
            "TryParseDouble", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var args = new object?[] { value, 0d };
        var ok = (bool)method!.Invoke(null, args)!;
        result = (double)args[1]!;
        return ok;
    }

    private static bool InvokeTryParseInt(string value, out int result)
    {
        var method = typeof(RateLimiterService).GetMethod(
            "TryParseInt", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var args = new object?[] { value, 0 };
        var ok = (bool)method!.Invoke(null, args)!;
        result = (int)args[1]!;
        return ok;
    }

    /// <summary>
    /// appsettings.json is always invariant-formatted. Under a culture that uses '.' as the
    /// group separator, culture-sensitive parsing turns "5.5" into 55 — a tenfold increase in
    /// every Steam throttle delay, with no error anywhere.
    /// </summary>
    [Theory]
    [InlineData("de-DE")]
    [InlineData("es-ES")]
    [InlineData("it-IT")]
    [InlineData("pt-BR")]
    [InlineData("fr-FR")]
    public void ParsesInvariantDecimalsRegardlessOfCurrentCulture(string cultureName)
    {
        var prior = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo(cultureName);

            Assert.True(InvokeTryParseDouble("5.5", out var jitterMin));
            Assert.Equal(5.5, jitterMin);

            Assert.True(InvokeTryParseDouble("8.0", out var jitterMax));
            Assert.Equal(8.0, jitterMax);

            Assert.True(InvokeTryParseInt("15", out var maxCalls));
            Assert.Equal(15, maxCalls);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = prior;
        }
    }

    [Fact]
    public void RejectsUnparseableValuesSoDefaultsSurvive()
    {
        Assert.False(InvokeTryParseDouble("not-a-number", out _));
        Assert.False(InvokeTryParseInt("", out _));
    }

    private static RateLimiterOptions Read(string settings)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{ \"RateLimiter\": {" + settings + "} }"));
        return RateLimiterService.ReadOptions(
            new ConfigurationBuilder().AddJsonStream(stream).Build().GetSection("RateLimiter"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("\"many\"")]
    public void UnusableCallLimits_KeepTheirDefaults(string value)
    {
        var options = Read($"\"MaxCallsPerMinute\": {value}, \"SteamMaxCallsPerMinute\": {value}, \"SteamJitterMinSeconds\": 7");

        Assert.Equal(30, options.MaxCallsPerMinute);
        Assert.Equal(12, options.SteamMaxCallsPerMinute);
        Assert.Equal(7, options.SteamJitterMinSeconds);
        using var limiter = new RateLimiterService(options); // throws for limits below 1
    }

    [Theory]
    [InlineData("\"NaN\"")]
    [InlineData("\"Infinity\"")]
    [InlineData("1e300")]
    public void UnusableDelays_KeepTheirDefaults(string value)
    {
        var options = Read($"\"JitterMinSeconds\": {value}, \"JitterMaxSeconds\": {value}, \"SteamJitterMinSeconds\": {value}, \"SteamJitterMaxSeconds\": {value}");

        Assert.Equal(1.5, options.JitterMinSeconds);
        Assert.Equal(3, options.JitterMaxSeconds);
        Assert.Equal(5.5, options.SteamJitterMinSeconds);
        Assert.Equal(8, options.SteamJitterMaxSeconds);
    }

    [Fact]
    public void BindsSteamSpecificValues()
    {
        var json = """
        {
          "RateLimiter": {
            "SteamMaxCallsPerMinute": 15,
            "SteamJitterMinSeconds": 6.5,
            "SteamJitterMaxSeconds": 8
          }
        }
        """;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var config = new ConfigurationBuilder()
            .AddJsonStream(stream)
            .Build();

        var options = new RateLimiterOptions();
        config.GetSection("RateLimiter").Bind(options);

        Assert.Equal(15, options.SteamMaxCallsPerMinute);
        Assert.Equal(6.5, options.SteamJitterMinSeconds);
        Assert.Equal(8, options.SteamJitterMaxSeconds);
    }

    /// <summary>
    /// The template replaces a missing or broken appsettings.json. It once carried a section with
    /// other key names, which left the user nothing that worked to edit.
    /// </summary>
    [Fact]
    public void DefaultTemplateHasEveryRateLimiterSettingAtItsCodeDefault()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(CommonUtilities.DefaultConfigurations.MyOwnGames));
        var config = new ConfigurationBuilder().AddJsonStream(stream).Build();

        var top = Assert.Single(config.GetChildren());
        Assert.Equal("RateLimiter", top.Key);

        var defaults = new RateLimiterOptions();
        foreach (var property in typeof(RateLimiterOptions).GetProperties())
        {
            var text = top[property.Name];
            Assert.NotNull(text);
            Assert.Equal(
                Convert.ToDouble(property.GetValue(defaults), CultureInfo.InvariantCulture),
                double.Parse(text!, NumberStyles.Float, CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void DefaultTemplateMatchesTheShippedFile()
    {
        var shipped = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "shipped-appsettings.json"));

        Assert.Equal(CommonUtilities.DefaultConfigurations.MyOwnGames, shipped, ignoreLineEndingDifferences: true);
    }
}
