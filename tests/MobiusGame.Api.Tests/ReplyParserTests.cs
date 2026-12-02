using MobiusGame.Api.Narrative;

namespace MobiusGame.Api.Tests;

public class ReplyParserTests
{
    [Fact]
    public void Plain_json_is_parsed()
    {
        var ok = ReplyParser.TryParse("""{"text":"你好","cited_facts":["F_A"],"intents":[]}""", out var reply, out _);

        Assert.True(ok);
        Assert.Equal("你好", reply!.Text);
        Assert.Equal(["F_A"], reply.CitedFacts);
        Assert.Empty(reply.Intents);
    }

    [Fact]
    public void Json_wrapped_in_prose_and_code_fence_is_parsed()
    {
        var raw = "好的！\n```json\n{\"text\":\"嗨\",\"cited_facts\":[],\"intents\":[{\"type\":\"locate\",\"target\":\"ledger\"}]}\n```";

        var ok = ReplyParser.TryParse(raw, out var reply, out _);

        Assert.True(ok);
        Assert.Equal("locate", reply!.Intents.Single().Type);
        Assert.Equal("ledger", reply.Intents.Single().Target);
    }

    [Fact]
    public void Missing_arrays_default_to_empty()
    {
        var ok = ReplyParser.TryParse("""{"text":"嗨"}""", out var reply, out _);

        Assert.True(ok);
        Assert.Empty(reply!.CitedFacts);
        Assert.Empty(reply.Intents);
    }

    [Theory]
    [InlineData("I am sorry, as a language model I cannot help with that.", "model did not return a JSON object")]
    [InlineData("{ not json }", "model returned malformed JSON")]
    [InlineData("""{"cited_facts":[]}""", "text missing")]
    [InlineData("""{"text":1}""", "text missing")]
    [InlineData("""{"text":"a","cited_facts":"F_A"}""", "cited_facts must be an array of strings")]
    [InlineData("""{"text":"a","cited_facts":[1]}""", "cited_facts must be an array of strings")]
    [InlineData("""{"text":"a","intents":[{"target":"x"}]}""", "malformed intent")]
    [InlineData("""{"text":"a","intents":[{"type":"operate","target":5}]}""", "malformed intent")]
    public void Bad_replies_are_rejected_with_reason(string raw, string expected)
    {
        var ok = ReplyParser.TryParse(raw, out _, out var error);

        Assert.False(ok);
        Assert.Equal(expected, error);
    }
}
