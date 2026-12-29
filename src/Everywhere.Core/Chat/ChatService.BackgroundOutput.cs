using System.Text;
using Everywhere.Harness;
using Microsoft.Extensions.Logging;

namespace Everywhere.Chat;

partial class ChatService
{
    /// <summary>
    /// Owns the two model-facing messages for one detached invocation. Neither snapshot
    /// replaces the normal tool result used by manage_background_jobs.
    /// </summary>
    private sealed class BackgroundToolDelivery(
        ChatService service,
        FunctionCallContext context,
        long hardCancelEpoch
    ) : IChatBackgroundJobCompletionHandler
    {
        private Func<string?>? _captureCompletion;
        private ToolContentResult? _completion;
        private string? _fullOutputPath;

        public async ValueTask<ToolContentResult?> CaptureHandoffAsync()
        {
            // Steer, explicit detach and the timer all meet here. Freeze the boundary before
            // observing completion, even if the last worker finishes during a spill.
            var output = context.BackgroundOutput;
            if (output is null) return null;

            var handoff = await CaptureTextAsync(output.CaptureHandoff, "handoff", context.ExecutionCancellationToken).ConfigureAwait(false);
            if (handoff is not null)
            {
                _captureCompletion = output.CaptureCompletion;
            }

            return handoff;
        }

        public string FormatHandoffHeader(ChatBackgroundJob job)
        {
            var builder = new StringBuilder();
            builder.Append($"The tool call '{job.ToolName}' moved to background execution (job_id: {job.JobId}). ");
            builder.Append("You will be notified automatically with a <background-job> message when it completes. ");
            builder.Append("Do not repeat the operation or poll for completion. ");
            if (context.IsWaitingForUserInput)
            {
                builder.Append("Still awaiting user input. This handoff does not grant approval. ");
            }

            if (!context.HasReleasedOrder)
            {
                builder.Append("Subsequent ordinary tool calls will queue until this call releases its execution position. ");
            }

            builder.Append("Continue with other independent work if any; otherwise, keep your reply brief and wait for completion.");

            var streams = context.GetSpilledOutputs();
            if (streams.Count > 0)
            {
                builder.AppendLine().Append(ToolOutputWriter.FormatLiveSpillSummaries(streams, context.ChatContext.WorkingDirectory));
            }

            return builder.ToString();
        }

        public async ValueTask CaptureCompletionAsync(ToolResultRecord record)
        {
            if (_captureCompletion is null) return;

            if (record.Result is ToolContentResult { Blocks: [ToolContentBlock.SpillOutput spill] })
            {
                _fullOutputPath = ToolOutputWriter.GetSpillDisplayPath(spill.RelativePath, context.ChatContext.WorkingDirectory);
            }
            else if (record.Result is not (string or ToolContentResult { Blocks: [ToolContentBlock.Text] }))
            {
                return;
            }

            _completion = await CaptureTextAsync(_captureCompletion, "completion", CancellationToken.None).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public Task OnBackgroundJobCompletedAsync(ChatBackgroundJob job)
        {
            job.RenderPage = context.RenderPage;
            // The receiving generation may use a different assistant or tool scope. Keep the
            // complete notification durable and choose the delta only at model projection.
            if (_completion is { } completion)
            {
                job.IncrementalOutput = _fullOutputPath is null
                    ? ("manage_background_jobs", completion, $"Full output while this chat is loaded: {job.OutputLookup}")
                    : ("read_file", completion, $"Full output (including earlier results): {_fullOutputPath}");
            }

            return service.HandleBackgroundJobCompletedAsync(job, hardCancelEpoch);
        }

        private async ValueTask<ToolContentResult?> CaptureTextAsync(Func<string?> capture, string phase, CancellationToken cancellationToken)
        {
            try
            {
                var text = capture();
                if (string.IsNullOrWhiteSpace(text)) return null;

                // A snapshot must not register an explicit writer on this invocation: that
                // would disable automatic spilling of the complete result.
                var directory = context.ChatContext.WorkingDirectory;
                var options = context.GetSpillOptions(context.ChatFunction.OutputSpillOptions);
                if (context.BackgroundOutput?.CaptureCompletion is not null)
                {
                    // The handoff and the delta can both be present in the very next request.
                    var half = Math.Max(1, options.MaxInlineTokens / 2);
                    options = options with { MaxInlineTokens = half, SpillThresholdTokens = half };
                }

                var block = await ToolResultCapture.TrySpillTextAsync(
                        text,
                        directory,
                        $"{context.ChatFunction.Name}-{phase}",
                        options,
                        cancellationToken)
                    .ConfigureAwait(false);
                // A failed file write returns a truncated text block. Use normal delivery instead.
                if (block is ToolContentBlock.Text) return null;
                return new ToolContentResult { Blocks = [block ?? new ToolContentBlock.Text(text)] };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                service._logger.LogWarning(ex, "Failed to capture background {Phase} for {Tool}.", phase, context.ChatFunction.Name);
                return null;
            }
        }
    }
}
