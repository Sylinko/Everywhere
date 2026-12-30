# Visual Context Architecture

## 1. Architectural Axes

The architecture separates four questions:

| Type | Question | Typical lifetime |
|---|---|---|
| `IVisualElementBackend` | Which platform acquires roots and supplies composition-local native facilities? | Automation Host session |
| `VisualContext` | Which identities, ownership batches, and Agent targets belong to this conversation? | Host resource attached to one remote Main state |
| `VisualElementRetention` | Which real owner currently keeps a set of elements alive? | Attachment, Enumerator, Snapshot, or Agent turn |
| `VisualTargetTurn` | Which published and looked-up targets belong to one Agent turn? | Current turn, then historical retention |
| `RemoteVisualContext` | Which Host resource and connection incarnation does Main address? | `ChatVisualState`, shared acquisition flow, or debugger |

Native execution and native-object lifetime are deliberately independent. A timeout answers how long a provider call may block; a retention answers why a canonical element must remain usable after that call returns.

## 2. Object Graph

```text
AutomationHostSession
`- IVisualElementBackend  <---- one per authenticated Main connection
   |- platform client and fixed timeout policy
   |- platform TreeWalker and other shared native services
   |- locator + resolution root query
   `- never retains Contexts, Retentions, or Elements

VisualContext A  <---- Host resource; queued calls are serialized
|- identity maps (canonicalization only, no independent ownership)
|- explicit retention batches
|- one active VisualTargetTurn
`- completed turns ordered oldest -> newest

VisualContext B
|- independent identity and Agent-ID domain
`- contains no platform services

VisualElement A
|- belongs immutably to VisualContext A
`- uses the shared Backend for concrete platform behavior

Main ChatVisualState A
`- RemoteVisualContext A
   `- connection-scoped resource ID; no native element object crosses RPC
```

A derived Agent owns another `ChatVisualState` and therefore obtains an independent remote Context, identity domain, and target namespace. Reusing a platform identity in another chat creates a distinct high-level element even when both Host-side elements use the same Backend and native RuntimeId.

## 3. VisualElement Backend

`IVisualElementBackend` is the long-lived platform entry point. Its public surface contains one query for acquisitions that have no existing element receiver:

```csharp
public interface IVisualElementBackend
{
    VisualElementQueryResult? Query(
        VisualElementRetention retention,
        VisualElementLocator locator,
        VisualElementResolution resolution = VisualElementResolution.Direct,
        VisualElementQueryRequest? request = null);
}
```

The Locator identifies the source sampled when the call executes, or explicitly supplies no anchor through `Default`. Resolution independently selects the direct element, nearest TopLevel, or containing Screen. With a default locator, the same Resolution selects the platform-default object at that level rather than implicitly sampling focus, pointer, or foreground state. The concrete Backend owns reusable platform resources such as the Windows UI Automation client and TreeWalker and releases those resources when the authenticated Automation Host session drains. It does not create Contexts. The supplied retention is the single destination argument: `retention.Context` selects the identity and ownership domain into which a successful root is canonicalized before exposure.

The Backend does not own conversation identities, Agent IDs, traversal state, output budgets, current-turn lifetime, a worker pool, a custom scheduler, a `SynchronizationContext`, or an execution Scope. It must not store a Context, Retention, or Element in a child collection, identity table, event callback, or another reverse reference. Ordinary element calls remain implemented by the concrete `VisualElement`.

The Agent-facing Backend is created once for the Automation Host session, before the Host begins serving the authenticated Main connection. Host RPC creates `VisualContext` resources lazily for chats, acquisition, and diagnostics; Contexts are not DI services. `ChatVisualState` owns only the corresponding Main-side remote handle and recreates it when the Host connection changes. Multiple Host Contexts share the native client; their complete Context operations are independently serialized. The Windows evidence supports one immutable-policy `CUIAutomation8` client shared across calls; element identity is independent of the client that returned a COM pointer.

Main separately retains platform services for screenshot pixels and free-form selection. Screen/window/element screenshot snapping uses the same Automation Host picker observation contract as element selection, without transferring an anchor or streaming screenshot pixels over RPC.

[Text-selection monitoring](11-TextSelectionMonitoring.md) belongs to the Automation Host, including gesture detection, filtering, accessibility reads, and clipboard fallback. Main owns acknowledged enable/disable, configuration, and result acceptance through the UI dispatch boundary. Accessibility text and source are observed together; clipboard fallback retains a source only when their association remains reliable. Host registers sources in the shared acquisition Context and directly pushes results. That Context serializes all retention operations, including abandoned unsent observations. Enqueued anchors follow remote-resource ownership and survive monitor stop. Main releases rejected results and transfers accepted anchors to attachments; only successful captures replace existing selection attachments. Main accesses the Backend exclusively through Automation RPC.

## 4. VisualContext

`VisualContext` is the platform-neutral aggregate root for one Agent-visible visual domain. It owns or coordinates:

- backend-qualified platform identity maps;
- every active `VisualElementRetention` batch;
- one current Agent turn;
- an ordered history of completed turns;
- monotonically allocated Agent target IDs;
- provisional, atomic publication;
- promotion of a historical lookup into the current turn;
- whole-turn eviction.

`VisualContext` is sealed and has no platform subclass or native-service reference. Root acquisition belongs to `IVisualElementBackend`; provider behavior belongs to concrete `VisualElement` implementations. The Context does not own provider timeout configuration, traversal, PromptNode rendering, screenshot buffers, or input overlays.

The Host resource serializes calls that mutate one Context through its operation queue. Consequently the Context implementation uses ordinary dictionaries and linked lists rather than locks or concurrent collections. No Context lock is ever held across UIA, AX, capture, or input work because no such lock exists.

One Host resource strongly owns its `VisualContext`. Main's `ChatVisualState` is constructed without contacting the Host and lazily obtains a `RemoteVisualContext` on first use. Disposing the remote handle queues release on its originating connection; closing the connection releases the complete Host registry even if Main-side cleanup cannot be delivered. Host Context disposal abandons the active turn, releases all completed turns and other retentions, clears identity maps, and makes every no-longer-owned element unusable. It never disposes the session-owned Backend.

Managed cycles inside one Host Context are harmless after its remote resource is released. The required Host-side directions are session -> Backend, resource registry -> Context resource, and `VisualElement -> VisualContext + Backend`; the shared Backend, native client, static callback, or observer must never point back to a Context or Element. Main's remote wrapper may point only to its RPC client, connection-scoped release queue, and resource identity. Durable native wrappers have finalizers as leak fallbacks, while connection shutdown provides deterministic aggregate cleanup.

## 5. VisualElementRetention

`VisualElementRetention` is an explicit strong-ownership batch. It is intentionally simple:

- one Context creates it;
- it retains each canonical element at most once;
- it is independent of native execution and timeout policy;
- disposing it releases the whole batch;
- an element shared by another batch remains alive through that other owner.

The immutable identity binding carried by each `VisualElement` counts retention batches, not queries, native pointers, property reads, or local variables. This gives the required reference-counting precision without asking every temporary managed reference to participate.

Typical owners are:

| Owner | Why it retains | Release point |
|---|---|---|
| Chat attachment or pointer selection | The user-visible attachment remains addressable | Attachment replacement/removal or Context disposal |
| Relation Enumerator | `Current` and previously yielded canonical results must survive while the Enumerator is used | Enumerator disposal |
| `VisualContextSnapshot` | Prompt projection and publication need action/query handles after traversal | After target publication/handoff |
| `VisualTargetTurn` | The Agent may query or act on published IDs | Whole-turn eviction or Context disposal |

Ownership transfer follows an add-before-release rule: first retain elements in the destination owner, then dispose the source owner. This prevents the identity binding from reaching zero between phases.

Operation-level owners are deterministic even though the enclosing chat aggregate may be collected lazily. In particular, the visual scan-effect queue starts consuming only after successful production completes; an abandoned scope releases its retention synchronously, while a completed scope owns its queued elements until the bounded asynchronous drain finishes. This avoids concurrent retention mutation between Snapshot traversal and its visual observer.

## 6. Active Identity Incarnations

An identity map canonicalizes one backend-qualified platform identity only while at least one retention owns it:

```text
native candidate identity
    -> identity lookup
       |- active element: retain existing VisualElement
       `- miss: create identity binding
                 -> construct VisualElement with binding
                 -> add element to map
                 -> retain and publish canonical element

last retention released
    -> remove exact identity/element pair from map
    -> release concrete native resource once
    -> incarnation ends
```

The map itself is not a cache and does not independently prolong lifetime. It stores the canonical `VisualElement` directly; the element receives its immutable identity binding during construction and therefore has no attachable or partially initialized identity state. While an element is active, equal identities resolve to that same managed object even when UI Automation returns different COM pointers. After the final owner releases it, a later equal RuntimeId is a new incarnation. It may receive a new Agent target ID; old Agent IDs are never silently rebound.

This boundary matches what the system can honestly guarantee. It does not depend on COM pointer equality, RCW reuse, process-wide permanence of RuntimeId, property fingerprints, or heuristic resurrection.

## 7. VisualElement

`VisualElement` is a canonical object-oriented platform element. Its public behavior is receiver-centered:

```csharp
public abstract class VisualElement
{
    public string Id { get; }
    public VisualElementQueryResult Query(VisualElementQueryRequest request);
    public VisualElementTextReadResult ReadText(int offset = 0, int maxCharacters = 4096);
    public IVisualElementEnumerator CreateEnumerator(VisualElementRelation relation, VisualElementQueryRequest request);
    public void Invoke();
    public void SetText(string text);
    public void Focus();
    public void SendKeyGesture(KeyGesture keyGesture);
    public Task<IVisualElementCapture> CaptureAsync(CancellationToken cancellationToken = default);
}
```

Each method validates that the canonical incarnation is still retained, calls a concrete Core method directly, and converts known platform exceptions. Shared action template code stays in the base type; platform behavior stays in the concrete element. A Screen element may directly reject unsupported actions.

`VisualElement` deliberately does not implement `IDisposable`. A shared canonical object cannot interpret one caller's `Dispose` as permission to invalidate every other owner. Deterministic release still exists: disposing the final retention invokes the element's internal `ReleaseCore` exactly once. Native operation-local values continue to use ordinary `using`, and durable interop references retain finalizers only as leak fallbacks where appropriate.

Relations form a logical platform graph rather than one provider tree. A UIA top-level window may return a Win32 Screen parent; a Screen may return UIA windows as children. The origin element defines the edge and propagates its immutable Context and Backend; the Context identity maps canonicalize the returned concrete element.

## 8. Agent Turns and Historical Retention

The Host-side `VisualContext` owns the only active `VisualTargetTurn`. Main's `ChatVisualState` selects the remote Context for one chat. A text-only chat does not create a Context just to advance a turn. On first use or reconnection, `ChatVisualService` ensures the new Context has an active turn before publishing targets.

For a live Context, Send, a dequeued message, Edit, Retry, and a standalone wake requesting a model response advance the visual turn before attachment processing or generation. Continue, Steer, and background results injected into an ongoing response reuse the current turn. Each subagent has its own Context and advances it once per new delegated turn, independently of its parent.

Completion is deliberately delayed until the next conversation turn begins. The latest completed response therefore keeps its targets current throughout follow-up tool calls and Continue without reopening a historical generation. Publication and successful historical lookup add targets to the active turn and retain any underlying element once.

`Complete` transfers the turn into ordered history. Disposing an incomplete turn abandons it. Completed turns are evicted oldest-first as indivisible units:

```text
turn 1: A B C -----------+
turn 2:   B   D ---------+--> B stays alive until both owning turns leave
turn 3:       D E -------+

TrimRetainedTurns(2)
    -> release all of turn 1
    -> A and C may die
    -> B survives through turn 2
```

This implements conversational recency rather than a flat per-element LRU. Completion automatically trims the oldest whole turns against two policy limits: by default at most eight completed turns and a soft maximum of 2048 distinct retained targets. The newest completed turn is preserved even when it alone exceeds the target limit, because immediately invalidating the result just returned to the Agent would violate the lookup contract.

These are logical-count bounds, not an exact managed/native byte limit. One target may own a native proxy or variable-size Composite metadata; one newest turn may exceed the soft target limit; active attachments, the current incomplete turn, Snapshot traversal, Enumerators, and visual-effect queues have independent retentions. Those operation-level owners must therefore still be disposed promptly. The policy bounds accumulated historical lookup state in a long-lived chat without pretending to calculate tokenizer- or provider-specific memory precisely.

When `TryGetTarget` finds a target in history during an active turn, it promotes that target into the active turn before returning it. Thus an Agent's successful reuse extends the target's lifetime into the current turn.

## 9. Publication

`VisualTargetPublicationBatch` assigns provisional IDs against the active turn. Abandoning a batch consumes no ID. Commit verifies that publication state has not changed, then installs all targets atomically and advances the monotonic counter.

Existing retained targets reuse their Agent ID. New IDs are never reused within a Context, including after turn eviction. Element targets are matched by their active canonical identity; Composite targets are logical objects with their own publication identity.

## 10. Snapshot Ownership

`VisualContextSnapshot` owns the retention produced by graph traversal. Its nodes contain bounded facts plus canonical element handles for later publication. Merged PromptNode projection performs no further platform reads.

Before disposing a Snapshot, every Agent-visible element that must survive is added to the current turn or another destination retention. Snapshot disposal then releases elements that were observed but not published. This keeps large transient traversals out of long-term history.

## 11. Safety Boundaries

The safety layers are intentionally coarse and honest:

1. the platform's native per-call timeout bounds a UIA/AX RPC where supported;
2. Traverser bounds aggregate operation count, elapsed duration, child expansion, provider failures, and result size;
3. status records partial failure for the Agent;
4. the Automation Host process is the reclaimable boundary when a native provider crashes or ignores its timeout;
5. Main invalidates the old remote Context and requires re-observation after connection replacement.

An in-process worker still cannot terminate a synchronous native RPC that never returns. The Host-side Channel serializes whole Context operations; it is not presented as native-call cancellation. Worker pools, dispatchers, custom schedulers, SynchronizationContext, operation pins, and Scope machinery are not part of the design.

An optional UI overlay and input guard may still surround a user-visible read or action, but it is orchestration/UI policy. It does not own native clients or elements and must not be confused with a transaction or immutable platform snapshot.

## 12. Process Isolation

The element object model remains process-local inside the Automation Host. Main uses coarse-grained RPC operations and connection-scoped handles for Contexts, anchors, and pickers; it never receives a native `VisualElement`. Each connection endpoint allocates nonzero resource IDs: client IDs are positive and server IDs are negative. Sign identifies the allocator; resource ownership and release routing follow the original connection. Main-requested and Host-pushed anchors share `RpcSafeHandle` leases and the same release queue. Connection teardown releases the complete registry. The full allocation and delivery rules are defined in [RPC and Automation Host](../ProcessIsolation/RpcAndAutomation.md#remote-resources).

Transport contracts contain copied observations, captures, status, and neutral failures. They do not become native identity or leak platform exceptions. Automation Host replacement invalidates all old handles and target IDs, so Main creates a new remote Context and callers re-observe. See [Process Isolation](../ProcessIsolation/README.md) for startup, authentication, RPC, and recovery details.
