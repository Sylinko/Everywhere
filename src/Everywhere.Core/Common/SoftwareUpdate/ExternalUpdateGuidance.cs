namespace Everywhere.Common;

/// <summary>
/// Describes an external terminal update command used when in-app installation is disabled.
/// </summary>
/// <param name="Command">The exact terminal command presented and copied by the guidance dialog.</param>
/// <param name="CodeFenceLanguage">The Markdown code fence language used to render <paramref name="Command"/>.</param>
public sealed record ExternalUpdateGuidance(string Command, string CodeFenceLanguage);
