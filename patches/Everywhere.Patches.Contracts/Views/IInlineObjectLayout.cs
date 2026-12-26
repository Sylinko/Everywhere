namespace Everywhere.Patches.Contracts.Views;

/// <summary>
/// Opts an inline run into the host's row-aware layout without changing the style of adjacent text.
/// </summary>
public interface IInlineObjectLayout
{
    /// <summary>
    /// Gets whether to center the control at its desired size in the final formatted row.
    /// </summary>
    bool IsCentered { get; }
}
