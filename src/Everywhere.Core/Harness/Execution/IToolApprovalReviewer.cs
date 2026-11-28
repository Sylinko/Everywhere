using Everywhere.Chat.Permissions;

namespace Everywhere.Harness;

/// <summary>
/// Evaluates automatic tool-approval policy and consent reviews for an active invocation.
/// </summary>
public interface IToolApprovalReviewer
{
    /// <summary>
    /// Reviews a tool invocation against automatic approval rules and model-assisted review if configured.
    /// </summary>
    Task<ToolApprovalResult> ReviewApprovalAsync(
        FunctionCallContext context,
        ToolApprovalScope? scope,
        CancellationToken cancellationToken
    );
}
