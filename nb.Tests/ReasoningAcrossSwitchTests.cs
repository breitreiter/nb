using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using nb.Harness;
using nb.MCP;
using nb.Shell;
using nb.Transcript;

namespace nb.Tests;

/// <summary>
/// Found while fixing issue #14. A provider that returns encrypted reasoning wants it back
/// on the next request, and refuses anyone else's: after a <c>provider</c> directive OpenAI
/// answered 400 ("encrypted content could not be verified") to Claude's, and Anthropic
/// ("Invalid `data` in `redacted_thinking`") to OpenAI's. Only a round that calls a tool
/// carries its reasoning into the history, so every run here makes one call.
/// </summary>
public class ReasoningAcrossSwitchTests
{
    [Fact]
    public async Task TheSameClient_GetsItsReasoningBack()
    {
        var client = new ReasoningClient();
        var conversation = Conversation(client);

        await conversation.RunAsync("one");
        await conversation.RunAsync("two");

        Assert.Equal(["sealed", "sealed"], Reasoning(client.LastRequest).Select(r => r.ProtectedData));
    }

    [Fact]
    public async Task AnotherClient_GetsTheAnswerWithoutTheReasoning()
    {
        var conversation = Conversation(new ReasoningClient());
        await conversation.RunAsync("one");

        var other = new ReasoningClient("sealed-by-other");
        conversation.SwitchProvider(other, "other", null);
        await conversation.RunAsync("two");

        Assert.Equal("sealed-by-other", Assert.Single(Reasoning(other.LastRequest)).ProtectedData);
        Assert.DoesNotContain(other.LastRequest, m => m.Contents.Count == 0);
        Assert.Equal(2, other.LastRequest.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Count());
        Assert.Equal(["one", "answer", "two"], other.LastRequest.Select(m => m.Text).Where(t => t.Length > 0));
        // The record is of what happened, so it keeps what the next model is not shown.
        Assert.Equal(2, conversation.Journal.Events.OfType<ThinkingEvent>().Count(t => t.Text == "weighing"));
    }

    private static IEnumerable<TextReasoningContent> Reasoning(IEnumerable<ChatMessage> messages) =>
        messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>();

    private static ConversationManager Conversation(IChatClient client) =>
        new(client, new McpManager(), new FakeToolManager(), new NbHarness(),
            new ApprovalPolicy(trust: false, new ApprovalPatterns(), _ => false));

    /// <summary>Each run: reasoning in a message of its own and a tool call, then the answer.</summary>
    private sealed class ReasoningClient(string seal = "sealed") : IChatClient
    {
        public List<ChatMessage> LastRequest { get; private set; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastRequest = messages.ToList();
            return Task.FromResult(LastRequest[^1].Role == ChatRole.Tool
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, "answer"))
                : new ChatResponse([
                    new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("weighing") { ProtectedData = seal }]),
                    new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), "no_such_tool")])]));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
