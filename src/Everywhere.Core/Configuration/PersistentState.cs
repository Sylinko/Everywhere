using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Cloud;

namespace Everywhere.Configuration;

/// <summary>
/// Represents the persistent state of the application.
/// </summary>
public class PersistentState(IKeyValueStorage storage) : ObservableObject
{
    /// <summary>
    /// Gets the underlying `IKeyValueStorage` for advanced usage.
    /// </summary>
    public IKeyValueStorage Storage => storage;

    /// <summary>Gets or sets whether the first-use automatic approval notice was accepted locally.</summary>
    public bool HasAcknowledgedAutoApproval
    {
        get => Get<bool>();
        set => Set(value);
    }

    /// <summary>Gets or sets whether the first-use full-access notice was accepted locally.</summary>
    public bool HasAcknowledgedFullAccess
    {
        get => Get<bool>();
        set => Set(value);
    }

    /// <summary>
    /// Gets or sets whether the first-visit modding introduction dialog has been shown locally.
    /// </summary>
    public bool HasShownModdingIntroduction
    {
        get => Get<bool>();
        set => Set(value);
    }

    /// <summary>
    /// Used to popup welcome dialog on first launch and update.
    /// </summary>
    public string? PreviousLaunchVersion
    {
        get => Get<string?>();
        set => Set(value);
    }

    /// <summary>
    /// Pop a tray notification when the application is launched for the first time.
    /// </summary>
    public bool IsHideToTrayIconNotificationShown
    {
        get => Get(true);
        set => Set(value);
    }

    public int MaxChatAttachmentCount
    {
        get => Get(50);
        set => Set(value);
    }

    public bool IsMainViewSidebarExpanded
    {
        get => Get(true);
        set => Set(value);
    }

    public bool IsChatWindowTopmost
    {
        get => Get(false);
        set => Set(value);
    }

    public bool IsChatWindowHistoryOpened
    {
        get => Get<bool>();
        set => Set(value);
    }

    /// <summary>
    /// Gets the default width of the left-hand history drawer in <see cref="Views.ChatWindow"/>.
    /// </summary>
    public const double DefaultChatWindowHistoryDrawerWidth = 260d;

    /// <summary>
    /// Gets the default width of the right-hand sidebar drawer in <see cref="Views.ChatWindow"/>.
    /// </summary>
    public const double DefaultChatWindowRightSidebarDrawerWidth = 340d;

    public double ChatWindowHistoryDrawerWidth
    {
        get => Get(DefaultChatWindowHistoryDrawerWidth).FiniteOrDefault(DefaultChatWindowHistoryDrawerWidth);
        set => Set(value.FiniteOrDefault(DefaultChatWindowHistoryDrawerWidth));
    }

    /// <summary>
    /// Gets or sets the persisted width of the right-hand sidebar drawer in <see cref="Views.ChatWindow"/>.
    /// </summary>
    public double ChatWindowRightSidebarDrawerWidth
    {
        get => Get(DefaultChatWindowRightSidebarDrawerWidth).FiniteOrDefault(DefaultChatWindowRightSidebarDrawerWidth);
        set => Set(value.FiniteOrDefault(DefaultChatWindowRightSidebarDrawerWidth));
    }

    /// <summary>
    /// Gets or sets the user-selected minimum height of the chat input text editor in <see cref="Views.ChatWindow"/>.
    /// When below the automatic growth limit, the editor still grows with content up to <see cref="Views.ChatTextEditor.DefaultMaxAutoGrowLines"/>.
    /// A <see langword="null"/> value keeps the editor in default automatic height mode.
    /// </summary>
    public double? ChatWindowInputEditorHeight
    {
        get
        {
            var value = Get<double?>();
            return value is > 0d && double.IsFinite(value.Value) ? value : null;
        }
        set => Set(value is > 0d && double.IsFinite(value.Value) ? value : null);
    }

    /// <summary>
    /// Accounts authorized to sync on this device. Null means the legacy switch has not been attributed yet.
    /// </summary>
    public string[]? EnabledChatSyncAccounts
    {
        get => Get<string[]?>();
        set => Set(value);
    }

    /// <summary>
    /// Complete official catalog cache revision, including its HTTP validator.
    /// </summary>
    public OfficialModelCatalogCache? OfficialModelCatalog
    {
        get => Get<OfficialModelCatalogCache>();
        set => Set(value);
    }

    public Dictionary<string, bool>? SkillEnabledOverrides
    {
        get => Get<Dictionary<string, bool>>();
        set => Set(value);
    }

    /// <summary>
    /// Gets or sets the last successful update discovery time on this device.
    /// </summary>
    public DateTimeOffset? LastUpdateCheckTime
    {
        get => Get<DateTimeOffset?>();
        set => Set(value);
    }

    /// <summary>
    /// Gets or sets the last UTC date bucket (inclusive, midnight UTC) whose historical chat
    /// workspace cleanup scan has completed.
    /// </summary>
    public DateTime? LastWorkspaceCleanupDateUtc
    {
        get => Get<DateTime?>();
        set => Set(value);
    }

    /// <summary>
    /// Gets or sets whether the user dismissed the support (Star / Sponsor) card on the home page.
    /// </summary>
    public bool IsHomeSupportCardDismissed
    {
        get => Get<bool>();
        set => Set(value);
    }

    /// <summary>
    /// Gets or sets the UTC date (<c>yyyy-MM-dd</c>) when anonymous activity telemetry first observed this installation.
    /// </summary>
    public string? TelemetryFirstSeenDate
    {
        get => Get<string?>();
        set => Set(value);
    }

    /// <summary>
    /// Gets or sets the UTC date and version stamp (<c>yyyy-MM-dd|version</c>) of the last successful <c>alive</c> telemetry ping.
    /// </summary>
    public string? TelemetryLastAliveDate
    {
        get => Get<string?>();
        set => Set(value);
    }

    /// <summary>
    /// Gets or sets the UTC date and version stamp (<c>yyyy-MM-dd|version</c>) of the last successful <c>active</c> telemetry ping.
    /// </summary>
    public string? TelemetryLastActiveDate
    {
        get => Get<string?>();
        set => Set(value);
    }

    /// <summary>
    /// Gets or sets the UTC date and version stamp (<c>yyyy-MM-dd|version</c>) of the last successful <c>engaged</c> telemetry ping.
    /// </summary>
    public string? TelemetryLastEngagedDate
    {
        get => Get<string?>();
        set => Set(value);
    }

    private T? Get<T>(T? defaultValue = default, [CallerMemberName] string key = "")
    {
        return storage.Get(key, defaultValue);
    }

    private void Set<T>(T? value, [CallerMemberName] string key = "")
    {
        if (storage.Contains(key) &&
            EqualityComparer<T>.Default.Equals(storage.Get<T>(key), value)) return;

        storage.Set(key, value);
        OnPropertyChanged(key);
    }
}