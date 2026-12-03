using MessagePack;

namespace Everywhere.ProcessIsolation.ModDevHost;

/// <summary>Requests overall readiness and mod state from the isolated dev host.</summary>
[MessagePackObject]
public sealed partial class GetDevHostStatusRequest;

/// <summary>Reports overall readiness and installed mod snapshots from the isolated dev host.</summary>
[MessagePackObject]
public sealed partial class DevHostStatusResponse
{
    [Key(0)]
    public bool IsReady { get; init; }

    [Key(1)]
    public bool IsHeadless { get; init; }

    [Key(2)]
    public bool IsRestartRequired { get; init; }

    [Key(3)]
    public string LaunchMode { get; set; } = string.Empty;

    [Key(4)]
    public List<DevHostModSnapshotWire> Mods { get; set; } = [];

    [Key(5)]
    public List<string> Diagnostics { get; set; } = [];
}

/// <summary>Wire snapshot for a single mod inside the isolated dev host.</summary>
[MessagePackObject]
public sealed partial class DevHostModSnapshotWire
{
    [Key(0)]
    public string Id { get; set; } = string.Empty;

    [Key(1)]
    public string Version { get; set; } = string.Empty;

    [Key(2)]
    public string SourceId { get; set; } = string.Empty;

    [Key(3)]
    public bool IsEnabled { get; init; }

    [Key(4)]
    public string State { get; set; } = string.Empty;

    [Key(5)]
    public string? SkipReason { get; init; }

    [Key(6)]
    public List<string> Diagnostics { get; set; } = [];
}

/// <summary>Requests importing, reloading, enabling, disabling, or uninstalling a mod.</summary>
[MessagePackObject]
public sealed partial class DevHostManageModRequest
{
    /// <summary>Action keyword: <c>import</c>, <c>enable</c>, <c>disable</c>, or <c>uninstall</c>.</summary>
    [Key(0)]
    public string Action { get; set; } = string.Empty;

    [Key(1)]
    public string Target { get; set; } = string.Empty;

    [Key(2)]
    public bool ShouldCascade { get; init; }
}

/// <summary>Returns the outcome of a mod management call.</summary>
[MessagePackObject]
public sealed partial class DevHostModOperationResponse
{
    [Key(0)]
    public bool IsSuccess { get; init; }

    [Key(1)]
    public string Status { get; set; } = string.Empty;

    [Key(2)]
    public string? Message { get; init; }

    [Key(3)]
    public List<string> Diagnostics { get; set; } = [];

    [Key(4)]
    public IDynamicLocaleKey? MessageKey { get; init; }
}

/// <summary>Requests graceful shutdown of the isolated dev host.</summary>
[MessagePackObject]
public sealed partial class DevHostShutdownRequest;
