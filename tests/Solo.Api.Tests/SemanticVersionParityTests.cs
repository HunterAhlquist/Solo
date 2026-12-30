using System.Text.Json;
using Solo.Extensions;
using Xunit;

namespace Solo.Api.Tests;

/// <summary>
/// <c>tests/fixtures/version-order.json</c> is how versions are read and
/// ordered, written down once for two readers. The release has to know whether
/// a server would be offered the package it is about to publish, and it asks
/// that in JavaScript (build/release-manifest.mjs), where this class cannot be
/// called. Its copy of the ordering is held to the same file by
/// build/test-release-artifacts.mjs, so the two cannot drift apart silently:
/// a rule changed here fails there until it is changed there too.
/// </summary>
public sealed class SemanticVersionParityTests
{
    private static readonly JsonElement Cases = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "version-order.json"))).RootElement;

    [Fact]
    public void Newer_is_what_the_fixture_says()
    {
        var cases = Cases.GetProperty("newer").EnumerateArray().ToList();
        Assert.NotEmpty(cases);
        foreach (var item in cases)
        {
            var candidate = item.GetProperty("candidate").GetString();
            var running = item.GetProperty("running").GetString();
            Assert.True(
                item.GetProperty("newer").GetBoolean() == SemanticVersion.IsNewer(candidate, running),
                $"IsNewer('{candidate}', '{running}') is not what the fixture says.");
        }
    }

    [Fact]
    public void What_can_be_read_is_what_the_fixture_says()
    {
        var readable = Cases.GetProperty("readable").EnumerateArray().Select(x => x.GetString()).ToList();
        var unreadable = Cases.GetProperty("unreadable").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.NotEmpty(readable);
        Assert.NotEmpty(unreadable);
        Assert.All(readable, text => Assert.True(SemanticVersion.TryParse(text, out _), $"'{text}' was not read."));
        Assert.All(unreadable, text => Assert.False(SemanticVersion.TryParse(text, out _), $"'{text}' was read."));
    }
}
