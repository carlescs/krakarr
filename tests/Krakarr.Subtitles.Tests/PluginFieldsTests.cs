using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;

namespace Krakarr.Subtitles.Tests;

public sealed class PluginFieldsTests
{
    private static readonly PluginField[] Fields =
    [
        new() { Key = "url", Label = "Address", Type = PluginFieldType.Url },
        new() { Key = "token", Label = "Token", Type = PluginFieldType.Secret },
        new() { Key = "topic", Label = "Topic" },
        new() { Key = "count", Label = "Count", Type = PluginFieldType.Number },
        new() { Key = "fast", Label = "Fast", Type = PluginFieldType.Switch },
        new() { Key = "mode", Label = "Mode", Type = PluginFieldType.Choice, Options = [new("a", "A"), new("b", "B")] },
        new() { Key = "paths", Label = "Paths", Type = PluginFieldType.PathMappings },
    ];

    private static PluginValues Values(string json) => JsonSerializer.Deserialize<PluginValues>(json)!;

    [Fact]
    public void Values_are_cleaned_and_read_by_type()
    {
        var v = PluginFields.Restore(Fields, Values("""
            {"url":" https://a ","token":" t ","topic":"  ","count":2.5,"fast":true,"mode":"b","paths":[{"from":"/a","to":"/b"}],"other":"x"}
            """), null)!;

        Assert.Null(PluginFields.Problem(Fields, v));
        Assert.Equal("https://a", v.Text("url"));
        Assert.Equal(" t ", v.Text("token")); // a secret may have spaces
        Assert.Null(v.Text("topic"));
        Assert.Equal(2.5, v.Number("count"));
        Assert.True(v.Switch("fast"));
        Assert.Equal("b", v.Text("mode"));
        Assert.Equal(new PathMapping { From = "/a", To = "/b" }, Assert.Single(v.PathMappings("paths")));
        Assert.False(v.ContainsKey("other"));
    }

    [Theory]
    [InlineData("""{"url":"ftp://a"}""", "Address must be an absolute http(s) URL")]
    [InlineData("""{"topic":1}""", "Topic must be a text")]
    [InlineData("""{"token":{"a":1}}""", "Token must be a text")]
    [InlineData("""{"count":"2"}""", "Count must be a number")]
    [InlineData("""{"fast":"yes"}""", "Fast must be on or off")]
    [InlineData("""{"mode":"c"}""", "Mode must be one of the options")]
    [InlineData("""{"paths":"/a"}""", "Paths must be a list of path mappings")]
    [InlineData("""{"paths":[null]}""", "Each path mapping needs both paths")]
    [InlineData("""{"paths":[{"from":"/a"}]}""", "Each path mapping needs both paths")]
    public void Values_that_do_not_fit_are_refused(string json, string problem) =>
        Assert.Equal(problem, PluginFields.Problem(Fields, PluginFields.Restore(Fields, Values(json), null)));

    [Fact]
    public void Secrets_are_masked_and_only_restored_for_the_same_address()
    {
        var stored = Values("""{"url":"https://a","token":"secret","topic":"news"}""");
        var shown = PluginFields.Hide(Fields, stored)!;
        Assert.Equal((Secrets.Mask, "news"), (shown.Text("token"), shown.Text("topic")));
        Assert.Equal("secret", PluginFields.Restore(Fields, shown, stored)!.Text("token"));

        shown["url"] = JsonSerializer.SerializeToElement("https://b");
        Assert.Contains("Enter the Token again", PluginFields.Problem(Fields, PluginFields.Restore(Fields, shown, stored)));
        shown["token"] = JsonSerializer.SerializeToElement("new");
        Assert.Equal("new", PluginFields.Restore(Fields, shown, stored)!.Text("token"));
    }

    [Fact]
    public void An_empty_field_takes_its_default_and_null_counts_as_empty()
    {
        PluginField[] fields = [new() { Key = "url", Label = "Address", Type = PluginFieldType.Url, Default = "https://a" }, new() { Key = "token", Label = "Token", Type = PluginFieldType.Secret }];
        var stored = PluginFields.Restore(fields, Values("""{"url":null,"token":"secret"}"""), null);
        Assert.Equal("https://a", stored!.Text("url"));
        Assert.Equal("secret", PluginFields.Restore(fields, Values("""{"url":" ","token":"********"}"""), stored)!.Text("token"));
        Assert.Equal("https://a", PluginFields.Restore(fields, null, null)!.Text("url"));

        var nulls = Values("""{"url":null,"token":null}""");
        Assert.Null(PluginFields.Problem(fields, nulls));
        Assert.Empty(PluginFields.Hide(fields, nulls)!);
    }

    [Fact]
    public void Without_its_plugin_nothing_is_shown_or_changed()
    {
        var stored = Values("""{"url":"https://a","token":"secret","count":1}""");
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(PluginFields.Hide(null, stored)));
        Assert.DoesNotContain("https://a", JsonSerializer.Serialize(PluginFields.Hide(null, stored)));
        Assert.Same(stored, PluginFields.Restore(null, Values("""{"url":"https://b"}"""), stored));
    }

    [Fact]
    public void Declarations_that_cannot_work_are_refused()
    {
        Assert.Null(PluginFields.DeclarationProblem(Fields));
        Assert.Contains("needs a key", PluginFields.DeclarationProblem([new() { Key = "a b", Label = "" }]));
        Assert.Contains("twice", PluginFields.DeclarationProblem([new() { Key = "a", Label = "" }, new() { Key = "a", Label = "" }]));
        Assert.Contains("unknown type", PluginFields.DeclarationProblem([new() { Key = "a", Label = "", Type = (PluginFieldType)(-1) }]));
        Assert.Contains("no options", PluginFields.DeclarationProblem([new() { Key = "a", Label = "", Type = PluginFieldType.Choice }]));
    }
}
