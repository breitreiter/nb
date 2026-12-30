using System.ClientModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using OpenAI;
using OpenAI.Responses;

namespace nb.Providers;

internal enum OpenAIApiMode
{
    Chat,
    Responses,
}

internal static class OpenAIProviderOptions
{
    public static IChatClient BuildChatClient(
        string model,
        ApiKeyCredential credential,
        OpenAIClientOptions options,
        IConfiguration config)
    {
        var api = ParseApi(config);
        var effort = ParseReasoningEffort(config);

        IChatClient client = api == OpenAIApiMode.Responses
            ? new OpenAIClient(credential, options).GetResponsesClient().AsIChatClient(model)
            : new OpenAI.Chat.ChatClient(model, credential, options).AsIChatClient();

        return effort is not null
            ? new ReasoningEffortChatClient(client, api, effort)
            : client;
    }

    internal static OpenAIApiMode ParseApi(IConfiguration config)
    {
        var raw = config["Api"];
        if (string.IsNullOrWhiteSpace(raw))
            return OpenAIApiMode.Chat;

        return raw.Trim().ToLowerInvariant() switch
        {
            "chat" => OpenAIApiMode.Chat,
            "responses" => OpenAIApiMode.Responses,
            var other => throw new InvalidOperationException(
                $"Api must be \"chat\" or \"responses\", not \"{other}\""),
        };
    }

    internal static string? ParseReasoningEffort(IConfiguration config)
    {
        var raw = config["ReasoningEffort"];
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        return raw.Trim().ToLowerInvariant() switch
        {
            "none" or "minimal" or "low" or "medium" or "high" or "xhigh" => raw.Trim().ToLowerInvariant(),
            var other => throw new InvalidOperationException(
                $"ReasoningEffort must be \"none\", \"minimal\", \"low\", \"medium\", \"high\" or \"xhigh\", not \"{other}\""),
        };
    }
}

/// <summary>
/// Stamps an entry's configured <c>ReasoningEffort</c> onto every outgoing
/// OpenAI SDK request — <c>reasoning_effort</c> for Chat Completions and
/// <c>reasoning.effort</c> for the Responses API — via <see cref="ChatOptions.RawRepresentationFactory"/>.
/// </summary>
internal sealed class ReasoningEffortChatClient(
    IChatClient inner,
    OpenAIApiMode api,
    string effort)
    : DelegatingChatClient(inner)
{
    private readonly OpenAI.Chat.ChatReasoningEffortLevel _chatEffort = effort switch
    {
        "none" => OpenAI.Chat.ChatReasoningEffortLevel.None,
        "minimal" => OpenAI.Chat.ChatReasoningEffortLevel.Minimal,
        "low" => OpenAI.Chat.ChatReasoningEffortLevel.Low,
        "medium" => OpenAI.Chat.ChatReasoningEffortLevel.Medium,
        "high" => OpenAI.Chat.ChatReasoningEffortLevel.High,
        _ => new OpenAI.Chat.ChatReasoningEffortLevel(effort),
    };

    private readonly ResponseReasoningEffortLevel _responseEffort = effort switch
    {
        "none" => ResponseReasoningEffortLevel.None,
        "minimal" => ResponseReasoningEffortLevel.Minimal,
        "low" => ResponseReasoningEffortLevel.Low,
        "medium" => ResponseReasoningEffortLevel.Medium,
        "high" => ResponseReasoningEffortLevel.High,
        _ => new ResponseReasoningEffortLevel(effort),
    };

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(messages, WithReasoningEffort(options), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(messages, WithReasoningEffort(options), cancellationToken);

    private ChatOptions WithReasoningEffort(ChatOptions? options)
    {
        var result = options?.Clone() ?? new ChatOptions();
        var prior = result.RawRepresentationFactory;
        result.RawRepresentationFactory = api == OpenAIApiMode.Responses
            ? client =>
            {
                var raw = prior?.Invoke(client) as CreateResponseOptions ?? new CreateResponseOptions();
                raw.ReasoningOptions ??= new ResponseReasoningOptions();
                raw.ReasoningOptions.ReasoningEffortLevel = _responseEffort;
                return raw;
            }
            : client =>
            {
                var raw = prior?.Invoke(client) as OpenAI.Chat.ChatCompletionOptions ?? new OpenAI.Chat.ChatCompletionOptions();
                raw.ReasoningEffortLevel = _chatEffort;
                return raw;
            };
        return result;
    }
}
