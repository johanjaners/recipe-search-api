using Azure.AI.OpenAI;
using OpenAI.Chat;
using System.ClientModel;
using System.ClientModel.Primitives;

namespace RecipeSearch.Infrastructure.AI;

public class AzureChatClient : IChatClient
{
    private readonly ChatClient _chatClient;
    private readonly IAiAttemptQuota _quota;

    public AzureChatClient(
        string endpoint,
        string apiKey,
        string deploymentName,
        IAiAttemptQuota quota,
        AzureOpenAIClientOptions? options = null)
    {
        options ??= new AzureOpenAIClientOptions();
        options.RetryPolicy = new ClientRetryPolicy(0);
        var client = new AzureOpenAIClient(
            new Uri(endpoint),
            new ApiKeyCredential(apiKey),
            options);

        _chatClient = client.GetChatClient(deploymentName);
        _quota = quota;
    }

    public async Task<string> GetCompletionAsync(
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));

        var messages = new List<ChatMessage>
        {
            new SystemChatMessage(systemPrompt),
            new UserChatMessage(userPrompt)
        };

        var options = new ChatCompletionOptions
        {
            ResponseFormat = ChatResponseFormat.CreateJsonObjectFormat(),
            Temperature = 0.2f,
            MaxOutputTokenCount = 150
        };

        try
        {
            // Cancellation cleanup can outlive the deadline; a late reservation must not start a model call.
            if (!await _quota.TryAcquireAsync(deadline.Token).WaitAsync(deadline.Token))
            {
                throw new AiQuotaExceededException();
            }

            var completion = await _chatClient.CompleteChatAsync(messages, options, deadline.Token)
                .WaitAsync(deadline.Token);
            return completion.Value.Content[0].Text;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The AI interpretation deadline elapsed.", ex);
        }
    }
}