using MessagePack;

namespace Everywhere.ProcessIsolation.ModTestHost;

/// <summary>Requests overall readiness and mod state from the isolated test host.</summary>
[MessagePackObject]
public sealed partial class GetTestHostStatusRequest;

/// <summary>Reports overall readiness and installed mod snapshots from the isolated test host.</summary>
[MessagePackObject]
public sealed partial class TestHostStatusResponse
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
    public List<TestHostModSnapshotWire> Mods { get; set; } = [];

    [Key(5)]
    public List<string> Diagnostics { get; set; } = [];
}

/// <summary>Wire snapshot for a single mod inside the isolated test host.</summary>
[MessagePackObject]
public sealed partial class TestHostModSnapshotWire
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
public sealed partial class TestHostManageModRequest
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
public sealed partial class TestHostModOperationResponse
{
    [Key(0)]
    public bool IsSuccess { get; init; }

    [Key(1)]
    public string Status { get; set; } = string.Empty;

    [Key(2)]
    public string? Message { get; init; }

    [Key(3)]
    public List<string> Diagnostics { get; set; } = [];
}

/// <summary>Requests listing top-level windows in the isolated test host.</summary>
[MessagePackObject]
public sealed partial class TestHostListWindowsRequest;

/// <summary>Wire description of a top-level Avalonia window.</summary>
[MessagePackObject]
public sealed partial class TestHostWindowWire
{
    [Key(0)]
    public string WindowId { get; set; } = string.Empty;

    [Key(1)]
    public string Title { get; set; } = string.Empty;

    [Key(2)]
    public string TypeName { get; set; } = string.Empty;

    [Key(3)]
    public bool IsVisible { get; init; }

    [Key(4)]
    public bool IsActive { get; init; }

    [Key(5)]
    public int Width { get; init; }

    [Key(6)]
    public int Height { get; init; }
}

/// <summary>Lists top-level windows open inside the isolated test host.</summary>
[MessagePackObject]
public sealed partial class TestHostWindowsResponse
{
    [Key(0)]
    public List<TestHostWindowWire> Windows { get; set; } = [];
}

/// <summary>Requests opening/navigating to a built-in route or mod-registered page.</summary>
[MessagePackObject]
public sealed partial class TestHostOpenPageRequest
{
    [Key(0)]
    public string RouteOrTitle { get; set; } = string.Empty;
}

/// <summary>Returns the navigation result.</summary>
[MessagePackObject]
public sealed partial class TestHostOpenPageResponse
{
    [Key(0)]
    public bool IsSuccess { get; init; }

    [Key(1)]
    public string? WindowId { get; init; }

    [Key(2)]
    public string? ResolvedRoute { get; init; }

    [Key(3)]
    public string? Message { get; init; }
}

/// <summary>Requests a bounded visual tree snapshot for a window.</summary>
[MessagePackObject]
public sealed partial class TestHostVisualTreeRequest
{
    [Key(0)]
    public string? WindowId { get; init; }

    [Key(1)]
    public int MaxDepth { get; set; } = 10;

    [Key(2)]
    public int MaxNodes { get; set; } = 250;
}

/// <summary>Wire representation of a node in an Avalonia visual tree snapshot.</summary>
[MessagePackObject]
public sealed partial class TestHostVisualNodeWire
{
    [Key(0)]
    public string ControlType { get; set; } = string.Empty;

    [Key(1)]
    public string? Name { get; init; }

    [Key(2)]
    public string? Text { get; init; }

    [Key(3)]
    public bool IsVisible { get; init; }

    [Key(4)]
    public bool IsEnabled { get; init; }

    [Key(5)]
    public double X { get; init; }

    [Key(6)]
    public double Y { get; init; }

    [Key(7)]
    public double Width { get; init; }

    [Key(8)]
    public double Height { get; init; }

    [Key(9)]
    public List<TestHostVisualNodeWire> Children { get; set; } = [];
}

/// <summary>Returns the captured visual tree snapshot.</summary>
[MessagePackObject]
public sealed partial class TestHostVisualTreeResponse
{
    [Key(0)]
    public TestHostVisualNodeWire? Root { get; init; }
}

/// <summary>Requests a PNG screenshot of a window inside the isolated test host.</summary>
[MessagePackObject]
public sealed partial class TestHostScreenshotRequest
{
    [Key(0)]
    public string? WindowId { get; init; }
}

/// <summary>Returns PNG screenshot bytes and pixel dimensions.</summary>
[MessagePackObject]
public sealed partial class TestHostScreenshotResponse
{
    [Key(0)]
    public string WindowId { get; set; } = string.Empty;

    [Key(1)]
    public int Width { get; init; }

    [Key(2)]
    public int Height { get; init; }

    [Key(3)]
    public byte[] PngBytes { get; set; } = [];
}

/// <summary>Requests a UI interaction (click or text input) inside the isolated test host.</summary>
[MessagePackObject]
public sealed partial class TestHostInteractRequest
{
    [Key(0)]
    public string Action { get; set; } = string.Empty;

    [Key(1)]
    public string? WindowId { get; init; }

    [Key(2)]
    public string? TargetName { get; init; }

    [Key(3)]
    public string? TargetText { get; init; }

    [Key(4)]
    public double? X { get; init; }

    [Key(5)]
    public double? Y { get; init; }

    [Key(6)]
    public string? Text { get; init; }
}

/// <summary>Returns the outcome of a UI interaction inside the isolated test host.</summary>
[MessagePackObject]
public sealed partial class TestHostInteractResponse
{
    [Key(0)]
    public bool IsSuccess { get; init; }

    [Key(1)]
    public string? MatchedControl { get; init; }

    [Key(2)]
    public string? Message { get; init; }
}

/// <summary>Requests graceful shutdown of the isolated test host.</summary>
[MessagePackObject]
public sealed partial class TestHostShutdownRequest;
