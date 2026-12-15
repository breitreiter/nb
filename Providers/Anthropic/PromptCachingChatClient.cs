using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

namespace nb.Providers;

/// <summary>
/// Asks Anthropic to cache the prompt prefix, at two points:
///
/// - the end of the system prompt, which (tools render before system) is a read point
///   for tools + system shared by every run on the same entry, whatever its prompt, and
///   one that survives compaction rewriting the history behind it;
/// - the end of the request, placed by the API's automatic caching and moved forward
///   each round, so a tool loop re-reads its whole history instead of re-buying it.
///
/// Both use the entry's TTL. They have to: a longer-lived entry may not follow a
/// shorter-lived one. A prefix under the model's minimum (512 to 4096 tokens) is simply
/// not cached; nothing errors.
/// </summary>
internal sealed class PromptCachingChatClient(IChatClient inner, string model, CacheControlEphemeral cacheControl)
    : DelegatingChatClient(inner)
{
    // The SDK adapter's own fallback. Supplying the request object means supplying its
    // required max_tokens too, and nb sets MaxOutputTokens on every call it makes.
    private const int SdkDefaultMaxTokens = 1024;

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(MarkSystemPrompt(messages), WithAutomaticCaching(options), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(MarkSystemPrompt(messages), WithAutomaticCaching(options), cancellationToken);

    // Top-level cache_control has no ChatOptions equivalent, so it rides on the request
    // object the adapter starts from. The adapter fills everything else in over it.
    private ChatOptions WithAutomaticCaching(ChatOptions? options)
    {
        var result = options?.Clone() ?? new ChatOptions();
        result.RawRepresentationFactory = _ => new MessageCreateParams
        {
            Model = result.ModelId ?? model,
            MaxTokens = result.MaxOutputTokens ?? SdkDefaultMaxTokens,
            Messages = [],
            CacheControl = cacheControl,
        };
        return result;
    }

    // The adapter hoists every system message into the top-level system field, in order,
    // and passes a TextBlockParam through as-is. So the breakpoint goes on the last text
    // of the last one. The message is copied: the caller's history stays as it was.
    private IEnumerable<ChatMessage> MarkSystemPrompt(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        var index = list.FindLastIndex(m =>
            m.Role == ChatRole.System && m.Contents.LastOrDefault() is TextContent t && !string.IsNullOrWhiteSpace(t.Text));
        if (index < 0) return list;

        var system = list[index];
        var last = (TextContent)system.Contents[^1];
        var marked = new TextContent(last.Text)
        {
            RawRepresentation = new TextBlockParam { Text = last.Text, CacheControl = cacheControl },
        };
        list[index] = new ChatMessage(ChatRole.System, [.. system.Contents.SkipLast(1), marked]);
        return list;
    }
}
