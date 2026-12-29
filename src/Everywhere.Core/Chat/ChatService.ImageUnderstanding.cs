using System.Diagnostics;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.Harness;
using Everywhere.Statistics;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Chat;

partial class ChatService
{
    private const string DefaultImageAnalysisPrompt =
        "Describe the image(s) in detail, including visible text, layout, UI elements, and key visual details.";

    /// <inheritdoc />
    public async Task<string> AnalyzeImagesAsync(
        ChatContext chatContext,
        Assistant visionAssistant,
        IReadOnlyList<ChatImageInput> images,
        string? prompt,
        CancellationToken cancellationToken = default
    )
    {
        ModelSession? session = null;
        Activity? activity = null;
        try
        {
            session = _modelSessionFactory.Create(visionAssistant);
            activity = _activitySource.StartChatActivity("analyze_images", session.Configuration);

            var contents = new List<MEAI.AIContent>(images.Count * 2 + 1);
            for (var index = 0; index < images.Count; index++)
            {
                var (sourcePath, image) = images[index];
                contents.Add(new MEAI.TextContent($"Image {index + 1}: {Path.GetFileName(sourcePath)}"));
                contents.Add(new MEAI.DataContent(image.Bytes, image.MimeType));
            }

            contents.Add(new MEAI.TextContent(string.IsNullOrWhiteSpace(prompt) ? DefaultImageAnalysisPrompt : prompt.Trim()));

            var chatHistory = new List<MEAI.ChatMessage>(2)
            {
                new(MEAI.ChatRole.System, DefaultPrompts.ImageUnderstandingSystemPrompt),
                new(MEAI.ChatRole.User, contents)
            };

            var invocation = FunctionCallContext.Current;
            var ownerNode = invocation?.ChatContext == chatContext
                ? invocation.AssistantNode
                : chatContext.GenerationContext?.CurrentAssistantNode;
            var response = await ReadResponseAsync(
                session,
                chatHistory,
                session.CreateChatOptions(),
                chatContext.Data.Metadata.Id,
                ownerNode?.Id,
                StatisticsModelInvocationPurpose.SubagentResponse,
                chatContext,
                ownerNode?.Message,
                cancellationToken);
            return response.Text.Trim();
        }
        catch (OperationCanceledException ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Operation canceled by caller");
            throw;
        }
        catch (Exception ex)
        {
            var handled = ChatExceptionNormalizer.Handle(ex, session, new ChatRequestFailureContext(cancellationToken));
            activity?.SetStatus(ActivityStatusCode.Error, handled.Message);
            throw handled;
        }
        finally
        {
            activity?.Dispose();
            session?.Dispose();
        }
    }
}
