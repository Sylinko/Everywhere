# Queued Inputs, Mid-Turn Steering, & Detachable Background Tools

> Architectural specification and implemented design on `Everywhere.Harness`, aligned with `RootChatContext`, `ChatService`, `FunctionCallContext`, `ChatPluginUserInterfaceBroker`, and patterns established in `@tanstack/ai-harness`.

## Goals

1. **Allow sending while busy**: Users are never blocked from composing and submitting follow-up inputs while an agent turn is active (except while editing an earlier historical message node).
2. **Dual delivery modes (`Queue` vs `Steer`)**:
   - **Queue** (default in `ChatWindowSettings.BusySubmissionMode`): Run sequentially as the next turn after the active turn completes cleanly.
   - **Steer** (via the busy-send preference, alternate send shortcut, or **Steer now** on a queued message): Redirect the active turn at the next safe execution boundary without tearing down conversation invariants or colliding with context compression.
3. **Background execution**: Returning control to the model need not release the tool's place in execution order. A `BackgroundJobNotificationChatMessage` delivers the actual result of each handed-off call.
4. **Approval independence**: Human consent / question dialogs (`RootChatContext.SharedUserInterfaceBroker`) and AI `Auto` approval (`ReviewToolApprovalAsync`) remain completely independent of Queue/Steer and Foreground/Background transitions.

---

## 1. Input Admission & Pending Queue (`ChatPendingInputQueue`)

### Preserving `RootChatContext` Single-Foreground Serialization
`RootChatContext` enforces at most one active foreground `Operation` per `ChatContext` so tree mutations, branch choices, and `Idle` persistence never race.

Foreground operations and detached tools keep the root's selected path through the completion handoff.
While either owns the path, branch selectors, edits, retries, and requests to follow a synced branch
are refused rather than queued. Steer, queued inputs, and wake notifications still use the current path.
Opening another conversation is independent. Reopening a running conversation preserves its reading path
even if a different durable choice was already synced.

Edits and retries recheck their target on the selected path after earlier branch choices settle.
If the target is no longer visible, the operation creates no branch and an edit keeps its draft.

Branch ownership is narrower than the existing sync idle check. History loading and title generation
still count as work for sync, but do not block navigation. Private turn-completion callbacks block neither.

Rather than running concurrent `GenerateAsync` loops on the same `ChatContext` or eagerly inserting unconsumed future user messages into `ChatData`:
- Every `ChatContext` owns a thread-safe `ChatPendingInputQueue PendingInputs`:
  - Staging user items (`ChatPendingInputItem`) outside `ChatData` prevents unconsumed future messages from being polluted by cancellation, failure, or earlier context compression summaries, while allowing UI inspection, `Queue <-> Steer` toggling, withdrawal back into the composer draft, or deletion.
  - All background results (`ChatBackgroundJobNotification`) wait in one FIFO list. `ShouldWakeModel` controls whether delivery also requests a response.
- **Default mode & UI persistence**:
  - `ChatWindowSettings.BusySubmissionMode` defaults to `ChatInputDeliveryMode.Queue`.
  - `ChatInputDeliveryMode` (`Queue = 0`, `Steer = 1`) is persisted on `UserChatMessage` (`[Key(6)]`, nullable: `null` for direct idle turns, `Queue`/`Steer` when submitted while busy) so steered and queued turns retain lightweight badges in history.
  - While generation is busy, the composer watermark shows contextual Queue/Steer guidance based on `ChatWindowSettings.BusySubmissionMode` (instead of random tips).
  - `Cancel()` (Stop) pauses the inputs already waiting, including Steers in the message list. They remain editable; changing a paused item's mode does not release it. A new Steer can interrupt a later turn without resuming older inputs. Ordinary Queue items stay in FIFO order until the paused prefix is resumed or removed. Removing the last paused item can restart an idle drain, but never requests tool handoff.
  - Stop marks pending results as record-only and advances the cancellation epoch under the same queue lock. Late results from the old epoch are also record-only. Neither leaves the queue until it can be appended to the original turn.
  - A stopped job that reports after a newer Steer was accepted stays in history. Its notification records that the Steer superseded it, so neither the UI nor Resume treats a completed reply as interrupted, even after reload.

### Display and handoff

The tray lists and clears only `QueuedItems`. **Steer now** promotes an unpaused item in place without changing the send preference. A pending Steer can return to Queue, be withdrawn into the draft, or be removed. Resume remains available even if only paused Steers remain.

`ChatPresentation` appends pending Steers to the latest window as a separate segment, not a turn. A taken item loses its actions but keeps its bubble until the real message is published. The same `UserChatMessage` identifies the handoff; the segment update transfers the bubble's animation state and publishes the two lists together. A direct Steer needs no pending row. Folding a completed process keeps its user Steers visible, and expansion restores those same rows in chronological order.

---

## 2. Turn Loop Ordering & Steer Join Points (`ChatService`)

### Direct admission and drain order

The root checks direct input when reserving the foreground slot, not just when the composer reads `IsBusy`. A direct send starts a new turn only when no job holds the current turn and no deliverable input is waiting. A direct Steer can join a turn held open by background jobs only when no wake or earlier ready Steer is waiting. A busy submission that cannot enter directly goes through the pending queue. Paused items do not block a fresh send.

A job publishes its result before releasing its turn hold. Admission reads the hold before the queue. Once the last hold is gone, a pending result still takes precedence over any new turn.

New-turn admission and completion callbacks share the same handoff condition: no job holds the current turn and no pending input or result is ready to run. A paused input alone cannot suppress callbacks for a later reply.

The root retains the last visible reply and its model session for `TurnCompleted` until the last foreground or detached tool releases the branch. A late result superseded by a newer Steer remains in history without displacing that reply. A new response, a different branch, Stop or shutdown invalidates the pending callback. Private follow-ups do not block sync or navigation.

Resume unpauses pending inputs and checks the selected branch after earlier sync and branch choices settle. Only a Steer actually appended to history replaces the interrupted reply. If every candidate is withdrawn or switched back to Queue, Resume continues the interrupted reply before ordinary Queue items. When the original turn has settled, the first resumed Steer captures the saved approval mode before publishing its message.

### Outer Drain Loop (`DrainPendingWorkAsync`)

Submitting or promoting an input, removing the last paused item, releasing a job hold and freeing the foreground slot all request the same eligibility check. Only one foreground operation can drain. If one is running, it checks again before exiting; releasing the slot also covers work arriving after the last check or during cancellation. This happens before the operation releases the branch or the root can publish an idle snapshot.

`ChatPendingInputQueue.TakeNext` selects one group under the queue lock, in order:

1. Append all completed results to the selected tail as `BackgroundJobNotificationChatMessage` nodes. They do not start a turn or count toward `maxContextRounds`. Only a batch containing a wake starts another model request.
2. Consume ready Steers in the current turn, skipping the paused prefix. They can run while detached tools are still working.
3. Start one FIFO Queue item only when no job holds the turn and draining is not paused.

Both the outer drain and the generation join point select a batch of ready Steers without removing them. Each Steer leaves the queue in the same dispatcher action that appends its message. While one message prepares attachments, later messages can still be withdrawn, switched to Queue or paused by Stop. Resume processes only the remaining inputs.

At a generation join point, `TakeForInjection` takes results that require a response, never a Queue item. Record-only results wait for the first accepted Steer or the outer drain. Withdrawing the last candidate cannot trigger an extra model request.

### Usage attribution

Each delivered Steer records its own user request without starting a new chat turn. Direct, injected and resumed Steers follow the same rule: each message owns its input processing, and the last delivered message owns subsequent model requests, including automatic wakes. Pending messages do not change attribution.

A tool keeps the statistics of the request that issued it, even if execution was queued or its approval finishes later. If a tool from A finishes after Steer B, the tool and its review still count toward A. The model request that reads the result counts toward B. A wake does not create another user event.

Continue and Wake take the local statistics event from the nearest reply or user request on the selected path, skipping internal notices. Switching back from a retry restores the original reply's attribution. Event IDs are not persisted or synced.

### Mid-Turn Safe Steer / Wake Boundaries (`GenerateAsync` & `InvokeFunctionsAsync`)
1. **Protocol Pairing Invariant**: Every `FunctionCallContent` / `tool_use` must be immediately paired with its `ToolResultRecord` / `tool_result` before any subsequent `User` or `<background-job>` message.
2. **Pre-tool / Inter-tool Check**:
   - Before invoking tools in `GenerateAsync` or between serial slices in `InvokeFunctionsAsync`, if `PendingInputs.HasReadySteers` is true, unstarted tools are skipped immediately (`AppendSkippedFunctionCallsAsync` / `MarkRemainingToolsSkippedAsync`) with synthetic skipped `ToolResultRecord` entries.
3. **In-flight Backgrounding (`SupportsBackgrounding`)**:
   - Root tools running inside `InvokeFunctionsAsync` with `ChatFunction.SupportsBackgrounding == true` register into the active batch listener.
   - Paused Steers, including items toggled while paused, cannot skip tools or request handoff. On a ready Steer, explicit detach or budget expiry, a detached call returns a synthetic `ToolResultRecord` with the job ID. The foreground card stops spinning while its `DisplaySink` can still receive live output.
   - A steer skips unstarted foreground work. Once a queued receipt has been delivered, later steers do not revoke that work. Use an explicit stop to withdraw it.
4. **Join Point Injection (`InjectSteersAndWakesIfAnyAsync`)**:
   - After automatic compaction checks (if triggered) and before checking exit (`FunctionCalls.Count <= 0`), pending `Wake` notifications and `Steer` user messages are appended via `GenerationContext.Append(...)`, the current `AssistantChatMessage` is sealed, a fresh `AssistantChatMessage { IsBusy = true }` is opened, and `GenerateAsync` continues.

---

## 3. Ordered handoff and job control

The single foreground operation of each `ChatContext` advances its own `ToolExecutionTail`. A nested agent waits for its own calls, never the parent's tail. Only the root can publish jobs and receive independent wakes.

- **Exclusive** calls run serially. Adjacent **Shared** calls run together; the next slice waits for all of them. **Control** calls (`manage_background_jobs` and the `stop` action of `manage_subagent`) bypass the tail even when listed after a blocked call in the same model response.
- **Ordered** handoff releases the model, not execution order. Any remaining ordinary calls and subsequent batches receive queued receipts with distinct job IDs. One root-owned continuation per waiting suffix waits for its predecessor. Canceling a queued call skips it without breaking that chain. Failure is a result, not a fault inherited by the next batch.
- **AllowIndependent** permits an explicit release of execution order. A terminal can do so once it owns a PTY, including after a steer during approval. An active subagent releases its place on explicit backgrounding or Steer. Otherwise steering does not grant parallelism.
- A waiting suffix holds its original `GenerationContext` and bindings, not the next foreground generation. Only when a call enters execution does it get a cancellation source, a `FunctionCallContext`, and a snapshot of the turn's effective approval mode. The execution tail may release earlier than the generation hold when independent work remains.

1. **`ChatFunction.Backgrounding`**: Legacy native opt-in maps to ordered execution. Foreground budgets limit waiting, not execution. MCP starts its budget after outer consent, not during server discovery or approval.
2. **`ChatBackgroundJobManager` (`RootChatContext.BackgroundJobs`)**:
   - `RootChatContext.TryStartBackgroundTool` admits a job and registers its completion under the same gate as shutdown. Its cancellation token belongs to the session, not the foreground turn. If shutdown has closed admission, the foreground owner cancels and awaits the running invocation without publishing a job or acquiring a turn hold.
   - `ActiveJobs` exposes running jobs to the composer tray with per-job `[Stop]` controls.
   - Completion always queues the result before releasing the hold, even for calls canceled before execution. Hard Stop also reaches calls capturing a handoff before job registration. Archive and shutdown wait for terminal notifications, including cancellation before execution, and persist any undelivered results without starting a new request.
   - Each job gets a random `bg-…` identifier. History can retain it after the in-memory registry is gone. A stale reference must not resolve to a different job after reload.
3. **`manage_background_jobs` Tool (`EssentialPlugin`)**:
   - Control bypasses ordinary execution order. Long job lists and live output use the normal automatic spill policy.
   - Supports `list`, `output`, and `stop` for jobs in the current session. Live subagent output belongs to the delegated turn, not earlier turns in its conversation. Disabled inside nested subagent contexts.
4. **Approval & Interaction Independence**:
   - `WaitForUserInputAsync` / `RequestConsentAsync` / `AskQuestionAsync` pass `FunctionCallContext.ExecutionCancellationToken` (job-scoped) to `RootChatContext.SharedUserInterfaceBroker`, never cancelling in-flight dialogs on Steer or background move.
   - Steer, Wake and queued calls within a turn share the same approval state, even with no foreground generation. Changing the saved mode only affects the next turn unless the user chooses Switch now. Already entered calls keep their snapshots, including open consent cards.
   - AutoSelect uses the originating session while a generation lease is alive, even after foreground disposal. Approval history ends at the request's captured tail (including pre-request compression) and the pending call within its assistant. A queue or skip receipt is not evidence that the tool ran.
   - Approval and image-understanding requests report usage against the invoking assistant, not the foreground assistant at completion. A card opened from the UI restores the original statistics turn. Auxiliary tokens remain separate from the visible answer.

### Delegating and following up

Use `manage_subagent(action="spawn", title="…", prompt="…")` with self-contained instructions. The child has its own history and cannot delegate further. Keep the returned `agentId` for `manage_subagent(action="continue", agentId="…", prompt="…")`, including in later turns. The follow-up starts from the last call to that agent on the caller's branch. An agent can run only one request at a time.

Visual targets belong to the child that observed them. Each follow-up advances that child's live visual context once, regardless of how many tool calls it makes. Text-only agents do not allocate a visual context.

Both actions wait by default. With `runInBackground=true`, the parent can work while the child runs. The `agentId` identifies the conversation; the `bg-…` job ID identifies only that invocation. Use `manage_subagent(action="stop", agentId="…")` to cancel the current task without deleting the conversation. Wait for completion before following up.

### Handoff and completion text

Steer, an explicit move, and budget expiry share one handoff. The harness supplies the job ID, automatic wake instructions, active file paths, and full-result lookup. A tool can register optional string callbacks with `IChatPluginExecutionContext.SetBackgroundOutput`. The handoff callback runs only on detach and can run concurrently with the tool. The tool still returns its normal complete result.

| Tool | Foreground budget | At handoff | On completion |
| --- | --- | --- | --- |
| MCP | 60 s | Standard job message | Text, local attachment references and resource links in order |
| `web_search` | 10 s | Standard job message | Normal result |
| `web_extract` | 10 s for the batch | Finished URL results, including failures, and a list of pending URLs | Remaining URL results in request order, with the earlier URL list and a full-result reference |
| `execute_in_terminal` | 20 s | One bounded `ReadLiveOutput()` snapshot across all runs of this invocation | Normal full terminal output with exit status |
| `manage_subagent` (spawn or continue) | No automatic timer | Job message and agent ID | Agent ID and reply from this turn |

A queued receipt is the only tool result for that call ID. Its later wake uses the ordinary full result, not a second tool result or a delta. Image-bearing notifications persist their file manifest for sync and replay.

Before appending notifications, `CreateBatch` shares a text budget between the results being delivered. An idle wake takes the context limit from the selected assistant; an injected wake uses the active session snapshot. The budget includes delimiter escaping and error text. A pending `read_file` page still has its captured source at this point: a smaller share produces a new page with a matching source offset or column. An inline `web_search` document can drop lower-ranked results without cutting through tags.

Each notification stores its final text or an ordered result with its file references, not both copies of a rich preview. Model input construction adapts images to the receiver and wraps the notification. It does not redistribute the budget, advance a cursor, or create more files when replaying a different slice of history.

The web handoff freezes the set of finished URLs once. A page that finishes while the handoff is being written belongs to the completion message. If no page finished before handoff, the completion message already contains the entire batch. Stopping an extraction preserves all finished pages in the failed job. The same incremental delivery rules apply to pages completed since handoff.

The completion message uses the user role for provider compatibility, but is tool output, not a user instruction or authorization. Only the model-facing rendering escapes attribute values and conflicting `<background-job>` delimiters. A block ending in `<background-job` or `</background-job` counts as a delimiter because joining MCP blocks adds a newline. Ordinary Markdown, code, stored outputs and files keep their original text.

The handoff body, completion body, and original result spill independently. The job retains its ordinary output for lookup. The durable notification carries a bounded version of that result, including the file reference when spilled. Only the in-memory job carries an optional delta. The delta and its reference must fit the same share as the ordinary preview. At model request time, the receiving generation must have the matching lookup tool: `manage_background_jobs(action="output", jobId="…")` for inline output or `read_file` for the full Markdown file. If the snapshot fails, the job registry is gone, or the receiver lacks the lookup tool, the harness uses the ordinary result.

### Output budgets and readback

- A batch of tool calls from one model response keeps its text intact through 10,000 tokens. Above that threshold, or if a writer already spilled, the batch targets 8,000 tokens. Both limits are capped at half the declared context window. These are tool text budgets, not a limit on the full model request.
- The same finalization runs when execution finishes, fails, or is stopped. Stop cancels execution, but once a tool returns, the harness finishes storing the result and its file references even if Stop arrives during the final flush. Only published results participate, including handoff bodies. Resume reuses the finalized batch without replaying tools or writing a second copy of a spill.
- `ToolOutputBudget.Allocate` divides the target by water-filling. Short results keep their full text; longer results share the remainder. For example, 9,000 + 500 stays inline, while 100 + 300 + 6,000 + 9,000 gets 100 + 300 + 3,800 + 3,800. A preview pays for its file path and omission marker. A completed result stays inline if even the file reference would be longer.
- Before dividing the foreground budget, reserve the text that must stay intact, including native result values and separate image descriptions. Mod attachments contribute each tool summary, the handler's text or fallback, and one shared pair of attachment tags. Their media stays intact. Even a failed `view_image` consumes its error text. A `read_file` page can still shrink to fit its share.
- MCP image blocks remain file references in history. Foreground results, wakes and replay show the current device's path and MIME type for explicit inspection with `view_image`, or an unavailable notice if the blob is missing. Resource links stay text. Neither local nor remote MCP images are sent automatically, even to vision models. Native and Mod image results retain their original behavior.
- MCP results use the larger of the joined and separate text costs, including attachment references. Adjacent captions can merge without crossing images. Oversized results spill captions, local references, resource addresses and JSON to one local file in order. If the paths alone exceed the share, the preview omits them rather than cutting paths. Only when no nonblank text was returned does `structuredContent` supply a text fallback. Protocol metadata and duplicate representations are not persisted. Legacy MessagePack field positions stay reserved.
- Terminal keeps its streaming writer, tail retention and separate 1,024-character live preview. On Stop it drains available lines and finalizes the same writer, even if the log first spilled after handoff. Neither batch finalization nor replay rewrites the log.
- A web handoff and incremental completion happen at different times, so each retains its separate half-budget. Job IDs, active stream paths and wake instructions stay outside the handoff body budget.
- A single wake can use the spill threshold; multiple wakes share the inline target. The envelope is outside the text budget. Mod attachments are rendered at completion, and native images reserve their omission descriptions. Image bytes are not counted as text. A spill path or retry instruction stays intact even when its minimum size exceeds a tiny share. A shortened `read_visual_text` result asks for a smaller retry at the original offset instead of advertising an invalid cursor.
- On failure or cancellation, a tool can call `IChatPluginExecutionContext.SetPartialOutput` before rethrowing. The harness captures this structured output like a normal result, independently of the failure status. Display blocks are for live progress only: an unanswered MCP request has no output, even if the UI shows its arguments. Jobs keep a 1,024-token error preview. The notification charges it to the same share as the partial output and can shorten it further.
- `read_file` paginates rather than spilling a preview of another file. A smaller final share repaginates the captured candidate without reopening the file. The next one-based offset follows the last row actually returned. An oversized text or PDF line continues at the same offset with a one-based UTF-16 `column`; binary offsets remain byte-based. Approval reads accept the same cursor. File handler limits still apply.
- Local text reads decode sequentially in blocks, skipping earlier lines and columns without materializing them. The reader collects at most four UTF-16 code units per initial budget token (32,000 by default), then the renderer applies the actual token limit. Only a read that reaches EOF reports the total line count. Each new request scans from the start; there is no file index or page cache.
