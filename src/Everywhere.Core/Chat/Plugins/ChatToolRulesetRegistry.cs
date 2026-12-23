using Everywhere.Modding.Abstractions;
using Serilog;

namespace Everywhere.Chat.Plugins;

/// <summary>
/// Composes built-in and mod-contributed <see cref="IChatToolRulesetContributor"/> sources into a single
/// <see cref="ToolRulesetsPipeline"/> while isolating mod failures and supporting clean hot unload.
/// </summary>
public sealed class ChatToolRulesetRegistry : IChatToolRulesetRegistry
{
    private static readonly (IChatToolRulesetContributor Contributor, long Sequence)[] BuiltInContributors =
    [
        (new AssistantToolRulesetContributor(), -3),
        (new StrategyToolRulesetContributor(), -2),
        (new ContextRestrictionToolRulesetContributor(), -1)
    ];

    private readonly Lock _gate = new();
    private readonly List<Registration> _registrations = [];
    private long _nextSequence;

    /// <inheritdoc />
    public IAsyncDisposable Register(IModContext context, IChatToolRulesetContributor contributor)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(contributor);

        lock (_gate)
        {
            context.Stopping.ThrowIfCancellationRequested();
            var registration = new Registration(this, context, contributor, contributor.Order, ++_nextSequence);
            _registrations.Add(registration);
            return registration;
        }
    }

    /// <inheritdoc />
    public IAsyncDisposable Register(
        IModContext context,
        Func<ChatToolRulesetContext, IToolRulesets?> provider,
        int order = ChatToolRulesetOrder.Default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return Register(context, new DelegateContributor(provider, order));
    }

    /// <inheritdoc />
    public IToolRulesets BuildRulesets(ChatToolRulesetContext context)
    {
        List<ActiveEntry> entries;
        lock (_gate)
        {
            entries = new List<ActiveEntry>(BuiltInContributors.Length + _registrations.Count);
            foreach (var (contributor, sequence) in BuiltInContributors)
            {
                entries.Add(new ActiveEntry(contributor, contributor.Order, sequence, IsBuiltIn: true));
            }

            foreach (var registration in _registrations)
            {
                if (registration.TryGetActive() is { } active)
                {
                    entries.Add(new ActiveEntry(active, registration.Order, registration.Sequence, IsBuiltIn: false));
                }
            }
        }

        entries.Sort(static (left, right) =>
        {
            var orderComparison = left.Order.CompareTo(right.Order);
            return orderComparison != 0 ? orderComparison : left.Sequence.CompareTo(right.Sequence);
        });

        var sources = new List<IToolRulesets>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.IsBuiltIn)
            {
                if (entry.Contributor.GetRulesets(context) is { } builtInRuleset)
                {
                    sources.Add(builtInRuleset);
                }

                continue;
            }

            try
            {
                if (entry.Contributor.GetRulesets(context) is { } modRuleset)
                {
                    sources.Add(modRuleset);
                }
            }
            catch (Exception ex)
            {
                Log.ForContext<ChatToolRulesetRegistry>()
                    .Warning(ex, "Failed to evaluate mod tool ruleset contributor {ContributorType}", entry.Contributor.GetType().FullName);
            }
        }

        return new ToolRulesetsPipeline(sources);
    }

    private readonly record struct ActiveEntry(
        IChatToolRulesetContributor Contributor,
        int Order,
        long Sequence,
        bool IsBuiltIn
    );

    private sealed class Registration(
        ChatToolRulesetRegistry owner,
        IModContext context,
        IChatToolRulesetContributor contributor,
        int order,
        long sequence
    ) : IAsyncDisposable
    {
        public int Order { get; } = order;

        public long Sequence { get; } = sequence;

        private IModContext? _context = context;
        private IChatToolRulesetContributor? _contributor = contributor;

        public IChatToolRulesetContributor? TryGetActive() =>
            _context?.Stopping.IsCancellationRequested is false ? _contributor : null;

        public ValueTask DisposeAsync()
        {
            lock (owner._gate)
            {
                if (_context is null && _contributor is null)
                {
                    return ValueTask.CompletedTask;
                }

                _context = null;
                _contributor = null;
                owner._registrations.Remove(this);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class DelegateContributor(Func<ChatToolRulesetContext, IToolRulesets?> provider, int order) : IChatToolRulesetContributor
    {
        public int Order { get; } = order;

        public IToolRulesets? GetRulesets(ChatToolRulesetContext context) => provider(context);
    }

    private sealed class AssistantToolRulesetContributor : IChatToolRulesetContributor
    {
        public int Order => ChatToolRulesetOrder.Assistant;

        public IToolRulesets? GetRulesets(ChatToolRulesetContext context) => context.CustomAssistant?.ToolEnablementRulesets;
    }

    private sealed class StrategyToolRulesetContributor : IChatToolRulesetContributor
    {
        public int Order => ChatToolRulesetOrder.Strategy;

        public IToolRulesets? GetRulesets(ChatToolRulesetContext context) =>
            context.UserMessage?.As<UserStrategyChatMessage>()?.Strategy.ToolPatternRulesets;
    }

    private sealed class ContextRestrictionToolRulesetContributor : IChatToolRulesetContributor
    {
        public int Order => ChatToolRulesetOrder.ContextRestriction;

        public IToolRulesets? GetRulesets(ChatToolRulesetContext context) => context.ChatContext.ToolPatternRulesets;
    }
}
