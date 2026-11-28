using System.Text.RegularExpressions;

namespace Everywhere.Skills;

/// <summary>
/// Creates stable skill identifiers from source namespaces and directory names.
/// </summary>
internal static partial class SkillId
{
    /// <summary>
    /// Builds the canonical identifier used by persisted settings and catalog lookups.
    /// </summary>
    public static string FromFolder(SkillSourceRoot sourceRoot, string folderName) =>
        $"{SkillSource.GetSourceId(sourceRoot)}.{Normalize(folderName)}";

    /// <summary>
    /// Normalizes a skill folder name without using display metadata.
    /// </summary>
    public static string Normalize(string value)
    {
        var normalized = IdInvalidCharacterRegex()
            .Replace(value.Trim().ToLowerInvariant(), "-")
            .Trim('-', '.', '_');
        return normalized.Length == 0 ? "skill" : normalized;
    }

    [GeneratedRegex(@"[^a-z0-9._-]+")]
    private static partial Regex IdInvalidCharacterRegex();
}
