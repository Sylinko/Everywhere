using System.Reactive.Disposables.Fluent;
using System.Security;
using System.Text;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.AI;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Configuration;
using Microsoft.Extensions.Logging;

namespace Everywhere.Skills;

/// <summary>
/// Discovers and tracks skills from built-in bundled assets and local skill directories.
/// </summary>
public sealed class SkillManager : ObservableObject, ISkillManager, ISkillPromptProvider, IAsyncInitializer
{
    /// <inheritdoc />
    public bool IsRefreshing => Volatile.Read(ref _refreshRequestCount) > 0;

    public IReadOnlyBindableList<SkillSourceGroup> SourceGroups { get; }

    private readonly PersistentState _persistentState;
    private readonly SkillSource _skillSource;
    private readonly ILogger<SkillManager> _logger;
    private readonly SourceList<SkillSourceGroup> _sourceGroupsSource = new();
    private readonly CompositeDisposable _disposables = new(1);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private SkillCatalogState _state = SkillCatalogState.CreateEmpty();
    private int _refreshRequestCount;

    public SkillManager(
        PersistentState persistentState,
        SkillSource skillSource,
        ILogger<SkillManager> logger)
    {
        _persistentState = persistentState;
        _skillSource = skillSource;
        _logger = logger;
        _skillSource.Changed += HandleSkillSourceChanged;

        SourceGroups = _sourceGroupsSource
            .Connect()
            .ObserveOnAvaloniaDispatcher()
            .BindEx(_disposables);
        _disposables.Add(_sourceGroupsSource);
    }

    #region IAsyncInitializer

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Settings + 2;

    /// <inheritdoc />
    Task IAsyncInitializer.InitializeAsync(CancellationToken cancellationToken) => RefreshAsync(cancellationToken);

    #endregion

    /// <inheritdoc />
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var notifyRefreshing = Interlocked.Increment(ref _refreshRequestCount) == 1;
        try
        {
            if (notifyRefreshing) OnPropertyChanged(nameof(IsRefreshing));

            await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _refreshGate.Release();
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _refreshRequestCount) == 0)
            {
                OnPropertyChanged(nameof(IsRefreshing));
            }
        }
    }

    /// <inheritdoc />
    public string GetPrompt(ToolCallStatus toolCallStatus)
    {
        var enabledSkills = CurrentState.SkillsById.Values
            .AsValueEnumerable()
            .Where(skill => skill is { IsEnabled: true, IsValid: true })
            .OrderBy(skill => skill.SourceRoot)
            .ThenBy(skill => skill.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (enabledSkills.Length == 0) return string.Empty;

        var builder = new StringBuilder();
        // From vscode copilot prompt template, with modifications to fit our markdown-based skill format and instructions.
        builder.AppendLine("<skills>");
        builder.AppendLine("Here is a list of skills that contain domain specific knowledge on a variety of topics.");
        builder.AppendLine("Each skill comes with a description of the topic and a file path that contains the detailed instructions.");

        switch (toolCallStatus)
        {
            case ToolCallStatus.Enabled:
                builder.AppendLine(
                    "When a user asks you to perform a task that falls within the domain of a skill, " +
                    "read the listed file to acquire the full instructions. " +
                    "Use the 'read_file' tool to read the listed file, or access it through command-line or script tools. " +
                    "Ask the user to enable tool calling if unavailable.");
                break;
            case ToolCallStatus.Disabled:
                builder.AppendLine(
                    "Note that the tool calling is disabled by the user. " +
                    "You should not attempt to read the skill files, but you can still use the descriptions to inform your responses.");
                break;
            case ToolCallStatus.NotSupported:
                builder.AppendLine(
                    "Note that you do not support tool calls; this may also be due to user's configuration error. " +
                    "You should not attempt to read the skill files, but you can still use the descriptions to inform your responses. " +
                    "Ask the user to check configuration if you can call tools.");
                break;
        }

        foreach (var skill in enabledSkills)
        {
            builder.AppendLine("<skill>");
            builder.Append("<name>").Append(SecurityElement.Escape(skill.Name)).AppendLine("</name>");
            builder.Append("<description>").Append(SecurityElement.Escape(skill.Description ?? string.Empty)).AppendLine("</description>");
            builder.Append("<file>").Append(SecurityElement.Escape(skill.FilePath)).AppendLine("</file>");
            builder.AppendLine("</skill>");
        }
        builder.AppendLine("</skills>");

        return builder.TrimEnd().ToString();
    }

    private async Task RefreshCoreAsync(CancellationToken cancellationToken)
    {
        var candidateSubscriptions = new CompositeDisposable();
        var committed = false;
        try
        {
            var overrides = GetSkillEnabledOverrides();
            var (allSkills, groups) = await Task.Run(
                () => DiscoverSkills(overrides, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            foreach (var descriptor in allSkills)
            {
                if (descriptor.SourceRoot == SkillSourceRoot.BuiltIn) continue;

                descriptor.WhenPropertyChanged(x => x.IsEnabled, false).Subscribe(x =>
                {
                    var skill = x.Sender;
                    var currentOverrides = GetSkillEnabledOverrides();
                    if (x.Value == SkillSource.IsDefaultEnabled(skill.SourceRoot)) currentOverrides.Remove(skill.Id);
                    else currentOverrides[skill.Id] = x.Value;
                    _persistentState.SkillEnabledOverrides = ToOrderedStateDictionary(currentOverrides);
                }).DisposeWith(candidateSubscriptions);
            }

            var skillsById = allSkills.ToDictionary(skill => skill.Id, StringComparer.OrdinalIgnoreCase);

            var cleanedOverrides = overrides
                .Where(kvp =>
                    skillsById.TryGetValue(kvp.Key, out var skill) &&
                    skill.SourceRoot != SkillSourceRoot.BuiltIn &&
                    kvp.Value != SkillSource.IsDefaultEnabled(skill.SourceRoot))
                .ToDictionary(StringComparer.OrdinalIgnoreCase);
            cancellationToken.ThrowIfCancellationRequested();

            var candidateState = new SkillCatalogState(skillsById, candidateSubscriptions);
            var previousState = Interlocked.Exchange(ref _state, candidateState);
            committed = true;
            try
            {
                _sourceGroupsSource.Reset(groups);
                if (!DictionaryEquals(overrides, cleanedOverrides))
                {
                    _persistentState.SkillEnabledOverrides = ToOrderedStateDictionary(cleanedOverrides);
                }
            }
            finally
            {
                previousState.Dispose();
            }
        }
        finally
        {
            if (!committed) candidateSubscriptions.Dispose();
        }
    }

    private (List<SkillDescriptor> AllSkills, List<SkillSourceGroup> Groups) DiscoverSkills(
        Dictionary<string, bool> overrides,
        CancellationToken cancellationToken)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allSkills = new List<SkillDescriptor>();
        var groups = new List<SkillSourceGroup>();

        foreach (var root in _skillSource.Roots)
        {
            var skills = new BindableList<SkillDescriptor>();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            foreach (var filePath in EnumerateSkillFiles(root.DirectoryPath, deadline))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = CreatePhysicalEntry(root, filePath, seenIds);
                if (entry is null) continue;

                var descriptor = CreateSkillDescriptor(entry, overrides);
                skills.Add(descriptor);
                allSkills.Add(descriptor);
            }

            if (root.Root != SkillSourceRoot.BuiltIn)
            {
                groups.Add(new SkillSourceGroup(root.Root, root.Name, root.DirectoryPath, skills));
            }
        }

        return (allSkills, groups);
    }

    private SkillEntry? CreatePhysicalEntry(SkillRoot root, string filePath, HashSet<string> seenIds)
    {
        var skillDirectory = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(skillDirectory)) return null;

        var folderName = new DirectoryInfo(skillDirectory).Name;
        var id = SkillId.FromFolder(root.Root, folderName);

        // Case-sensitive file systems may contain folders that differ only by casing.
        // They intentionally collapse to the same id; ignore later duplicates to keep ids stable.
        if (!seenIds.Add(id)) return null;

        var markdownContent = string.Empty;
        Exception? readException = null;
        try
        {
            markdownContent = File.ReadAllText(filePath);
        }
        catch (Exception ex)
        {
            readException = ex;
            _logger.LogWarning(ex, "Failed to read skill file {FilePath}", filePath);
        }

        return new SkillEntry(
            id,
            folderName,
            Path.GetFullPath(filePath),
            root.DirectoryPath,
            root.Name,
            root.Root,
            markdownContent,
            readException);
    }

    private SkillDescriptor CreateSkillDescriptor(
        SkillEntry entry,
        Dictionary<string, bool> skillEnabledOverrides)
    {
        var diagnostics = new BindableList<SkillDiagnostic>();
        SkillParseResult? parseResult = null;
        try
        {
            if (entry.ReadException is not null) throw entry.ReadException;
            parseResult = SkillParser.Parse(entry.FilePath, entry.FolderName, entry.MarkdownContent);
            diagnostics.AddRange(parseResult.Diagnostics);
        }
        catch (Exception ex)
        {
            diagnostics.Add(new SkillDiagnostic("skill.read_failed", ex.GetFriendlyMessage(), NotificationType.Error));
        }

        var isValid = diagnostics.AsValueEnumerable().All(diagnostic => diagnostic.Type != NotificationType.Error);
        var isDefaultEnabled = SkillSource.IsDefaultEnabled(entry.SourceRoot);
        var isEnabled = isValid &&
            (entry.SourceRoot == SkillSourceRoot.BuiltIn || skillEnabledOverrides.GetValueOrDefault(entry.Id, isDefaultEnabled));

        return new SkillDescriptor
        {
            Id = entry.Id,
            Name = parseResult?.FrontmatterName ?? parseResult?.HeadingName ?? entry.FolderName,
            Description = parseResult?.FrontmatterDescription ?? parseResult?.FirstParagraph,
            FilePath = entry.FilePath,
            MarkdownContent = entry.MarkdownContent,
            MarkdownBody = parseResult?.MarkdownBody ?? string.Empty,
            Metadata = parseResult?.Metadata ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            SourceRoot = entry.SourceRoot,
            SourceName = entry.SourceName,
            SourceDirectoryPath = entry.SourceDirectoryPath,
            IsValid = isValid,
            IsEnabled = isEnabled,
            Diagnostics = diagnostics
        };
    }

    private static IEnumerable<string> EnumerateSkillFiles(string root, DateTimeOffset deadline)
    {
        if (!Directory.Exists(root)) yield break;

        IEnumerable<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(
                root,
                "*",
                new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    IgnoreInaccessible = true
                });
        }
        catch
        {
            yield break;
        }

        foreach (var directory in directories.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException($"Skill discovery exceeded its deadline while scanning '{root}'.");
            }

            var file = Path.Combine(directory, "SKILL.md");
            if (File.Exists(file)) yield return file;
        }
    }

    private SkillCatalogState CurrentState => Volatile.Read(ref _state);

    private Dictionary<string, bool> GetSkillEnabledOverrides()
    {
        var overrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (_persistentState.SkillEnabledOverrides is null) return overrides;

        foreach (var (id, isEnabled) in _persistentState.SkillEnabledOverrides)
        {
            overrides[id] = isEnabled;
        }

        return overrides;
    }

    private static Dictionary<string, bool>? ToOrderedStateDictionary(Dictionary<string, bool> overrides) =>
        overrides.Count == 0 ?
            null :
            overrides
                .AsValueEnumerable()
                .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);

    private static bool DictionaryEquals(Dictionary<string, bool> left, Dictionary<string, bool> right)
    {
        if (left.Count != right.Count) return false;
        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var rightValue) || value != rightValue) return false;
        }

        return true;
    }

    private void HandleSkillSourceChanged(object? sender, SkillSourceChangedEventArgs args)
    {
        RefreshAsync().Detach(_logger.ToExceptionHandler());
    }

    /// <summary>
    /// Owns one published catalog and the subscriptions attached to its descriptors.
    /// </summary>
    private sealed class SkillCatalogState(
        IReadOnlyDictionary<string, SkillDescriptor> skillsById,
        CompositeDisposable descriptorSubscriptions
    ) : IDisposable
    {
        public static SkillCatalogState CreateEmpty() => new(
            new Dictionary<string, SkillDescriptor>(StringComparer.OrdinalIgnoreCase),
            []);

        public IReadOnlyDictionary<string, SkillDescriptor> SkillsById { get; } = skillsById;

        public void Dispose() => descriptorSubscriptions.Dispose();
    }

    /// <summary>
    /// Carries the parsed source data needed to build one descriptor.
    /// </summary>
    private sealed record SkillEntry(
        string Id,
        string FolderName,
        string FilePath,
        string SourceDirectoryPath,
        string SourceName,
        SkillSourceRoot SourceRoot,
        string MarkdownContent,
        Exception? ReadException
    );
}