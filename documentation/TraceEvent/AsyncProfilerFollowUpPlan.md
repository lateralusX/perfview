# Async profiler follow-up work plan (runtime + TraceEvent)

Status: draft for review (2026-12-14). Baseline: microsoft/perfview `main` at 60db56b2 (PR #2517 merged).

This plan splits every open follow-up into work items (WIs) that one standalone session (a person or an agent) can
pick up. Each WI lists the problem, the evidence shape, the proposed fix, the files, the tests and the validation.
The evidence captures mentioned (`aspnet-v{1,2}-r1[-minmask|-minopts|-parentmask]`) are local to the original author.
Sample ordinals are given for reference only. A new session should **reproduce the shape on its own capture**
(see section 0.5) rather than look for the same ordinal.

**Tracking.** The Status column in section 1 is the source of truth: `Open`, `In progress (owner/branch)`,
`In PR: <repo>#<number>`, or `Done: <repo>#<number>`. Update it when you pick up a WI, open its PR, or it merges, and
repeat the status on the first line of the WI section.

---

## 0. Common context (read before any WI)

### 0.1 Repositories
| Repo | Example local path | Purpose |
|---|---|---|
| microsoft/perfview | `C:\git\perfview` | TraceEvent parser, index, stitcher, transforms (`src\TraceEvent\AsyncProfiler\`) |
| dotnet/runtime | `C:\git\runtime` | Async profiler emission (`System.Private.CoreLib\...\CompilerServices\AsyncProfiler*.cs`, `AsyncStateMachineDispatcher.cs`, `Task.cs`) |
| lateralusX/dotnet-tools | `C:\git\dotnet-tools` | `AspNetAsyncScenario` sample, capture/export scripts, `Validation\check_stacks.py`, `AGENT-GUIDE.md`, `KNOWN-ISSUES.md` |

Branches: one branch per WI off perfview `main` (e.g. `async-fold/wi-f1-relays`). Do not change the merged PR branch.
Sessions leave changes uncommitted; the WI owner reviews, commits and opens the PR.

### 0.2 Build and test
- TraceEvent: `dotnet build src\TraceEvent\TraceEvent.csproj -c Debug`
- Tests (always Debug, assertions on): `dotnet test src\TraceEvent\TraceEvent.Tests\TraceEvent.Tests.csproj -c Debug`
  - Focused: `--filter "FullyQualifiedName~AsyncProfiler"` (net10.0 and net462 both must pass).
- Runtime: `build.cmd clr+libs -rc Release` (about 40 min). The test project is
  `src\libraries\System.Runtime\tests\System.Threading.Tasks.Tests` (tests `AsyncProfilerTests`, `AsyncProfilerV1Tests`,
  `AsyncProfilerV2Tests`). Run with `/t:Test /p:XUnitOptions="-class System.Threading.Tasks.Tests.AsyncProfilerV1Tests"`.
  Runtime builds are slow; a session prepares the change and the tests, and the WI owner runs the builds.

### 0.3 Code map (perfview `src\TraceEvent\AsyncProfiler\`)
| Area | File |
|---|---|
| Implementation-specific names (no logic) | `AsyncProfilerRuntimeNames.cs` |
| Name/shape recognition, frame classification | `AsyncProfilerRuntimeSupport.cs`, `AsyncProfilerRuntimeSequenceMatch.cs`, `AsyncProfilerMethodNames.cs` |
| Stitcher (splice logical frames into the physical stack, completed counts) | `AsyncProfilerCallStackStitcher.cs`, `AsyncProfilerCallStackStitchBoundary.cs` |
| Per-sample mutable state shared by passes | `AsyncProfilerCallStackStitchingState.cs` |
| Transform pipeline and passes | `AsyncProfilerCallStackTransformPipeline.cs`, `AsyncProfilerV1PresentationTransformPass.cs`, `AsyncProfilerInfrastructureCleanupTransformPass.cs` (machinery view), `AsyncProfilerSampledV2WrapperTransformPass.cs`, `AsyncProfilerReentrantHandoffTransformPass.cs` |
| Stack source builder (per sample entry, method normalization) | `AsyncProfilerCallStackSourceBuilderCore.cs` |
| Parent contexts | `AsyncProfilerParentContextBuilder.cs` |
| Parser / index | `AsyncProfilerTraceEventParser.cs`, `AsyncProfilerTypes.cs`, `AsyncProfilerIndexBuilder.cs`, `AsyncProfilerCallStacksIndex.cs` |
| Design doc | `documentation\TraceEvent\AsyncProfiler.md` |
| TraceLog integration | `src\TraceEvent\TraceLog.cs` |

### 0.4 Conventions (mandatory)
- Terminology: "call stack" / "call-stack interval", never "activation". Order is "root-to-leaf" / "leaf-to-root".
- Implementation names (CoreLib type/method names) live only in `AsyncProfilerRuntimeNames`; recognition lives in
  `AsyncProfilerRuntimeSupport` / the runtime profile. Transforms consume frame kinds and keep their own ownership,
  identity and layout checks.
- Identity checks use the stitcher's canonical method resolver (tiered JIT gives several MethodIndex values per method).
- Stitching decisions read `StitchingState`, never diagnostic counters (counters are added after transforms run).
- Machinery spans: helpers extend only a contiguous verified dispatcher span; unrelated frames stop it.
- Wakers stay visible (timer `Fire`/`CompleteTimedOut`, socket/IOCP completion, TCS completion, `TrySetResult` of a non-async task).
- No async data for a sample means the sync stack is emitted verbatim (the gap must stay visible).
- Every fold needs positive and negative unit tests (application frame in between, unverified owner, no segment).

### 0.5 Validation workflow (dotnet-tools `AspNetAsyncScenario`)
1. Capture: `Capture.ps1 -Transport EventPipe|Etw -Mode V1|V2 -Tag <tag> [-Mask 0x3FFFF|0xF04C|0xF44D] [-Config default|fullopt|minopts] [-RuntimeHost <testhost>] [-PerfView <exe>]`
   (see README; ETW needs an elevated shell). Masks: `0x3FFFF` full, `0xF04C` minimal (`dotnet-trace --async` default),
   `0xF44D` adds create-context (parent contexts).
2. Export: `Export.ps1` (views: physical, stitch, stitch-normalize, stitch-normalize-cleanup; `--parent-contexts`).
   The export helper builds against `C:\git\perfview` (or `PerfViewRepoRoot`), so point it at the WI branch.
3. Check: `python Validation\check_stacks.py <views dir>` -> must stay `WRONG=0`. Read `Validation\AGENT-GUIDE.md`.
4. Measure the WI-specific metric (each WI names one) before and after; record numbers in the WI's PR description.
5. Minimum capture set per TraceEvent WI: V1 and V2, full mask and minimal mask, EventPipe. Add MinOpts (ETW) for
   relay WIs, and parentmask for parent-context WIs.

### 0.6 Terms used in this plan
- **V1 / V2.** V1 = compiler state-machine async (`AsyncStateMachineBox`, `MoveNextAsDispatcher`). V2 = runtime async
  (`DispatchContinuations` / `InstrumentedDispatchContinuations`, `Continuation_Wrapper_*` frames).
- **Segment / call-stack interval.** A recorded async call stack active on a thread over a QPC range; a sample covered by
  none is emitted verbatim.
- **Views.** physical (raw), stitch (default), stitch-normalize (structural), stitch-normalize-cleanup (machinery: also
  groups runtime plumbing into `[Async infrastructure frames]`).
- **Masks.** Full = `0x3FFFF` (all async keywords, including CompleteMethod/Unwind). Minimal = `0xF04C` (no
  CompleteMethod; completed counts come from fallbacks: the V2 wrapper index, or a V1 inline stack scan). Parent mask = `0xF44D`.
- **Optimized vs MinOpts capture.** Optimized = default tiered JIT. MinOpts = `Capture.ps1 -Config minopts` (`DOTNET_JITMinOpts=1`,
  tiered compilation and ReadyToRun off), where many runtime helpers are not inlined and stay visible.
- **Climb.** A completing child resumes its awaiting parent inline on the same physical stack, so completed child frames
  sit leafward of the parent's resume.
- **Waker.** The non-async frame that completed the awaited work (timer `Fire`, socket completion, `TrySetResult` on a TCS); always kept visible.
- **WRONG.** A `check_stacks.py` finding where logical frame order contradicts the sample's source order; must be 0.
- **between metric.** Samples with a non-marker frame strictly between two logical frames in the machinery view (see section 4).

---

## 1. Track overview and dependencies

| WI | Title | Repo | Size | Depends on | Sign-off needed | Status |
|---|---|---|---|---|---|---|
| R1 | Dispatcher-less V1 box resume race | runtime | S | - | runtime review | Open |
| R2 | Await edge event (id 24) | runtime | L | - | design approved; runtime review | Open |
| R3 | Verify TPL / activity-ID flow for V2 | runtime | M | - | - | Open |
| R4 | One wrapper reset per crossed 32-slot boundary on V2 unwind | runtime (+ perfview test/doc) | S | - | runtime review | Done: dotnet/runtime#139348 merged (perfview test added) |
| R5 | Clarify manifest schema-version comment | runtime | XS | - | - | Done: dotnet/runtime#139348 merged |
| U1 | TraceLog borrowed user stack (U+K+U) | perfview TraceLog | M | - | - | Open |
| U2 | Post-unload placeholder module shadows CoreLib | perfview TraceLog | S | - | - | Done (lateralusX/async-profiler-followup-plan) |
| U3 | V1 frames bound to duplicate post-unload module | perfview AsyncProfiler | S | - | - | Done (lateralusX/async-profiler-followup-plan) |
| D1 | Detect missing session start | perfview | S | - | - | Done (lateralusX/async-profiler-followup-plan) |
| D2 | Diagnostic counter quality | perfview | S | - | - | Done (lateralusX/async-profiler-followup-plan) |
| F1 | Completion-relay classification | perfview | M | - | - | Done (lateralusX/async-profiler-followup-plan) |
| F2 | V1 completion proof without CompleteMethod | perfview | M | - | - | Done (lateralusX/async-profiler-followup-plan) |
| F3 | Root resume hop policy | perfview | M | F1; F2 (minimal-mask part) | policy agreed (see F3) | Open |
| F4 | Pooled ValueTask box + inlined pooled hop | perfview | S | - | - | Done (lateralusX/async-profiler-followup-plan) |
| F5 | AsyncIteratorMethodBuilder.MoveNext as startup | perfview | XS | - | - | Done (lateralusX/async-profiler-followup-plan) |
| F6 | Segment-free V2 cascade fold | perfview | S | - | - | Done (lateralusX/async-profiler-followup-plan) |
| F7 | V1 completion emitter follow-ups (B/D) | perfview | S | F2 (part B) | - | Done (lateralusX/async-profiler-followup-plan) |
| F16 | Segment-free completion emitters (F7 A/A-V2/C) | perfview | S | F7 | - | Open |
| F8 | Completed V2 pair without CompleteMethod | perfview | M | F1 | yes (design) | Open |
| F9 | Zero-IP V2 resume thunk projection | perfview | M | D2 (thunk classification) or does it itself | **yes (changes the initial-dispatch rule)** | Open |
| F10 | Async iterator yield presentation | perfview | M | F1 | **yes (pick option)** | Open |
| F11 | Multi-segment wrapper-free stitching | perfview | L | F2 | **yes (design)** | Open |
| F12 | Parent context placement option | perfview | M | - | design agreed | Open |
| F13 | PR #2517 review regression tests (RV-F11..RV-F14, RV-F24-2) | perfview | S | - | - | Done (lateralusX/async-profiler-followup-plan) |
| F14 | Completed waker call stacks dropped by stitch | perfview | S | - | - | Done (lateralusX/async-profiler-followup-plan) |
| F15 | Parent context frame prefix instead of marker frames | perfview | S | - | agreed | Done (lateralusX/async-profiler-followup-plan) |
| X1 | V1 kickoff signatures via portable PDB | perfview | M | - | API shape | Open |
| X2 | Await edges in TraceEvent (consumer of R2) | perfview | L | R2 | - | Open |
| X3 | TPL integration with logical async stacks | perfview | L | R3 | API shape | Open |
| B* | Backlog (no work now) | - | - | - | - | - |

**File-conflict groups.** These touch the same hot spots. Run them sequentially, or rebase carefully:
- `AsyncProfilerRuntimeNames.cs` / `AsyncProfilerRuntimeSupport.cs`: F1, F4, F5, F9, F10, D2. These are additive constant/classifier
  edits, so conflicts should be small. Land F5 and F4 first because they are the smallest.
- `AsyncProfilerCallStackStitcher.cs` (completed counts): F2, F9, F11. Run them sequentially: F2, then F9, then F11.
- `AsyncProfilerInfrastructureCleanupTransformPass.cs` / pipeline: F1, F3, F6, F7, F8. F1 goes first; F3 and F8 build on it.
- `TraceLog.cs`: U1, U2 (different methods; independent).

**Parallel waves (suggested):**
- Wave 1 (independent): R1, R2, R3, R4, R5, U1, U2, U3, D1, F1, F2, F4, F5, F6, F12, F13, X1.
- Wave 2: F3, F7, F8, D2/F9, F10.
- Wave 3: F11, X2, X3. Then redo the visual review on one thread per scenario.

---

## 2. Runtime work items (dotnet/runtime)

### R1 - Dispatcher-less V1 box resume after the awaited task completes
- **Problem.** Sometimes a V1 parent box resumes without `MoveNextAsDispatcher`. Then there is no Resume event and no
  call-stack interval, so the profiler has no logical data for the sample (the physical stack is still correct).
  Observed rates: ETW V1 1.7/10k samples, EventPipe rarer. Single-frame V1 resume call stacks (parent not attached yet)
  occur at 8/~32K samples.
- **Root cause.** `TaskAwaiter.UnsafeOnCompletedInternal` skips `CreateDispatcher` when the awaited task is an
  `IAsyncStateMachineBox`, because it assumes an inline climb. It then calls `Task.UnsafeSetContinuationForAwait`. If the child completes on
  another thread between the parent's `IsCompleted` check and `AddTaskContinuation`, the box is queued raw through
  `ThreadPool.UnsafeQueueUserWorkItemInternal(box)` (`Task.cs` ~2752). The resulting path is `Dispatch -> ExecuteDirectly -> InstrumentedMoveNext`
  with `_isLeafDispatcher == false` and no open context, so no Resume is emitted.
- **Fix.** At that call site, use `AwaitTaskContinuation.RunOrScheduleAction(box, allowInlining: false)`. It creates the
  dispatcher when the profiler is active, and otherwise queues the same way (`preferLocal: true`). First confirm that
  this is the only raw-queue path (also check the `preferLocal` threadpool queue path) and that the cost is only on
  the race path.
- **Tests.** Add a V1 test in `AsyncProfilerV1Tests` that forces the race (the child completes on another thread between
  `IsCompleted` and registration, for example with a gate plus a spin on a flag) and asserts a Resume call stack for the parent. If it cannot be made
  deterministic, use a stress loop that asserts no parent resume is missing.
- **Validation.** The full V1/V2 async profiler suites pass. Re-capture ETW V1. The count of "dispatcher-less root box resume"
  samples (root `ExecuteDirectly -> InstrumentedMoveNext` with no `MoveNextAsDispatcher`) drops to about 0.

### R2 - Await edge event (awaiter -> awaitee)
- **Problem.** Parent contexts follow only creation edges (`ParentDispatcherId` at create time = the creator). If the creator
  is not the awaiter (stored/shared tasks), or the task is created in a non-async callback (socket, timer, threadpool), the chain
  ends. About 15% of ASP.NET samples do not reach Kestrel even with depth 8.
- **Design (agreed).**
  - New `AsyncEventID` 24 (`AwaitAsyncContext`) under its own keyword bit `0x40000`.
  - Emitted on the V1 and V2 suspend paths, next to suspend-context, AND on the create path, because the first suspension is
    emitted as Create (V2 `AsyncHelpers.CoreCLR.cs` Create ~1269 vs Suspend ~1795/1812; V1 `AsyncStateMachineDispatcher.cs`
    Create ~128/132 vs Suspend ~215).
  - Payload: `cu64 awaiteeDispatcherId`, or 0 when the awaitee is not an instrumented box or `RuntimeAsyncTask` (TCS,
    IValueTaskSource, combinators). Use a 1-byte payload-length prefix in the manifest.
  - Reuse the suspend event's QPC (delta 0). Zero cost when the keyword is off.
  - Awaitee id: V2 from the awaited Task held on the suspend path; V1 from the `ITaskAwaiter` fast path in
    `AwaitUnsafeOnCompleted` (`m_task`). Verify that the dispatcher id is a plain field (not a CWT lookup); otherwise emit 0.
  - Additive only: manifest-driven readers skip unknown ids, and keyword 0 (= all) includes it.
- **Tests.** Runtime parser test (`AsyncProfilerTests.ParseEventBuffer`) decodes id 24. V1 and V2 tests: stored task awaited
  by a non-creator, a task created in a threadpool callback then awaited, and fan-in (two awaiters). Run a stress pass
  (`DOTNET_JitStress`/`GCStress`) because this is the hot suspend path.
- **Follow-on.** X2 (TraceEvent consumer).

### R3 - Verify TPL events and activity-ID flow for V2 runtime-async
- **Goal.** Confirm that `TplEventSource` (TaskScheduled/Started/Completed, TaskWaitBegin/End,
  AwaitTaskContinuationScheduled, and `TasksFlowActivityIds`) works for `RuntimeAsyncTask` continuations. If activity IDs
  do not flow across V2 awaits, ASP.NET request correlation in PerfView (StartStopActivityComputer) regresses as code moves to V2.
- **Work.** Write a test or sample that captures TPL with `TasksFlowActivityIds` for equivalent V1 and V2 chains, and compare
  activity paths in PerfView's StartStop view. If there is a gap, file it or fix it in the runtime.
- **Output.** A short report: which events fire for V2, and whether the activity path matches V1. This is the input for X3.

### R4 - Emit one wrapper reset per crossed 32-slot boundary on a V2 exception unwind
- **Status.** Done. dotnet/runtime#139348 merged 2026-12-18 (runtime fix +
  `RuntimeAsync_WrapperIndexUnwindEmitsResetPerCrossedBoundary`), first in .NET 12. The perfview regression test
  `WrapperResets_AtSameTimestamp_AreEachCounted` is added, and the `AsyncProfiler.md` Limitations bullet names the fix.
- **Background.** V2 continuations run through 32 rotating continuation-wrapper methods (`Continuation_Wrapper_0..31`).
  Each completed frame advances the thread's continuation index by one, and the runtime emits
  `ResetAsyncContinuationWrapperIndex` (event id 21) each time the index crosses a 32-slot boundary. Without
  CompleteMethod events (for example the minimal mask), TraceEvent computes completed frames as
  `resets * 32 + currentWrapperSlot - startSlot` (`AsyncProfilerCallStack.GetCompletedFrameCount(qpc, slot)` and
  `AsyncProfilerCallStackStitcher`, ~1372).
- **Problem.** `ContinuationWrapper.UnwindIndex` (runtime `AsyncProfiler.cs` ~1278) advances the index by the whole unwound
  frame count in one step but calls `ResetIndex` at most **once**, however many boundaries it crosses. Example: from slot
  30, an unwind of 40 frames reaches index 70 (crosses 32 and 64) but records one reset, so TraceEvent computes 38
  instead of 70 and shows frames that were already unwound as live callers. Only V2 is affected, only when CompleteMethod
  events are off, and only for a single unwind of more than 32 frames (unwinds of 32 or fewer cross at most one
  boundary). TraceEvent cannot recover the right count, because the slot before the unwind is not recorded. The limitation
  is documented in `AsyncProfiler.md` (Limitations, "Without method-completion events, V2 progress ...").
- **Fix (runtime).** In `UnwindIndex`, emit one reset per crossed boundary:
  `uint crossed = (newIndex >> 5) - (oldIndex >> 5);` (use the `COUNT`/`COUNT_MASK` constants, and allow for `uint`
  wraparound), then call the reset emission `crossed` times. Prefer acquiring the thread context once and emitting
  `crossed` events, instead of acquire/release per event. Callers are in `AsyncHelpers.CoreCLR.cs` (~1843, ~1864; the reset
  is emitted before the exception-unwind event, ~1860). The wire format does not change: the extra resets are ordinary id
  21 records, so no manifest version bump is needed.
- **TraceEvent side.** No decoder change: the index builder stores every reset QPC (`AsyncProfilerIndexBuilder.cs` ~366), and
  `GetWrapperResetCount` counts all resets at or before the QPC, including several with the same QPC. Add a regression
  test in `AsyncProfilerIndexBuilderTests` (or the stitcher tests): a V2 call stack, two reset records at the same QPC,
  then a sample at a later slot; assert the completed count includes both resets. Once the runtime fix ships, update the
  Limitations bullet in `AsyncProfiler.md` to name the first fixed runtime version.
- **Tests (runtime).** In `AsyncProfilerV2Tests`, with CompleteMethod events off: throw through more than 32 (for example 40)
  and more than 64 V2 frames from different starting slots, and assert the number of reset events equals the boundaries
  crossed. Keep the existing unwind tests green.

### R5 - Clarify the manifest schema-version comment
- **Status.** Done. dotnet/runtime#139348 merged 2026-12-18 (together with R4).
- **Problem.** The comment above `EventManifestEntry` (runtime `AsyncProfiler.cs` ~52-57) says "Bumping an entry's Version
  signals any schema change". TraceEvent implements a narrower contract (see `AsyncProfiler.md`, "Forward compatibility"):
  appending fields at the end of a record keeps its version, a version bump means an incompatible change, and TraceEvent
  skips records whose version is higher than it supports. Incompatible changes to the metadata record or to record framing
  require a new batch-header version instead.
- **Fix.** Reword the comment to state that contract: append-only growth keeps the version and is read by older parsers
  through the payload-length prefix; bump the version only for incompatible layout or meaning changes; change the batch-header
  version for metadata or framing changes. Comment-only change; no tests.

---

## 3. TraceEvent: upstream TraceLog / input-quality items

### U1 - Borrowed user stack plus own user key yields U+K+U stacks
- **Problem.** In ETW MinOpts captures (V2 3.5%, V1 1.9% of raw samples), the physical stack contains two
  `StartCallback..Dispatch` chains joined through kernel (tcpip/afd) frames. A sample's kernel stack first borrows a later
  user stack, then the sample's own user key arrives and is appended as well.
- **Fix.** In TraceLog's kernel/user stack association: when the sample's own user-mode fragment arrives, discard the
  borrowed `UserModeStackIndex` (and its borrowed timestamp provenance) instead of combining both. Related mitigations (optional, separate
  commits): do not borrow across an `ETW_TASK_LOST_EVENT` on the same thread, and treat kernel stacks
  completed after lost events as borrowed).
- **Tests.** Synthetic ETW sequence in the existing stack-association tests: kernel stack, then a borrowed user stack from the next sample,
  then the own user key. Assert a single user chain.
- **Validation.** Raw (physical) view on an ETW MinOpts capture: count samples with two `Thread.StartCallback` frames.
  Expected: about 0.

### U2 - Post-unload placeholder `ManagedModule` shadows CoreLib
- **Problem.** After an in-trace process exit, a placeholder module created by `GetOrCreateManagedModule` shadows CoreLib.
  In about 35% of MinOpts samples, dispatcher frames lose classification and `BoundariesNotFound` spikes (V1 2755 -> 45438).
- **Fix.** In `GetOrCreateManagedModule`, reuse the last module with the same ModuleID, or give the placeholder load time
  `timeQPC` so it does not cover earlier addresses.
- **Tests.** A TraceLog unit test with module load, unload, then a late method event: addresses before the unload still resolve to the original module.
- **Validation.** `BoundariesNotFound` on ETW MinOpts returns to the level seen in an optimized (non-MinOpts) capture (~2-3k).
- **Status.** Fixed: a lookup after unload reuses the most recently unloaded module with the same ModuleID (no placeholder).
  A real ModuleID reuse still gets a new module from its ModuleLoad. Test: `LoadedModuleTests.ManagedModuleLookupAfterUnload_ReusesUnloadedModuleWithoutShadowingEarlierLookups`.
  Done. EventPipe validation (8 captures): `BoundariesNotFound` is 0, except 180 in V1 MinOpts (was a 45k spike). The ETW MinOpts metric was not re-measured.

### U3 - V1 frames from the final async flush bind to a duplicate post-unload module (EventPipe)
- **Problem.** The app module record unloads. The final rundown then creates a second module record for the same DLL path. V1 frames interned
  from the shutdown flush resolve to methods in the second record. `NormalizeMethod`
  (`AsyncProfilerCallStackSourceBuilderCore.cs`) keys identity by `MethodModuleFileIndex`, so the boundary does not match and the
  append-only fallback duplicates the leaf. About 100 WRONG samples in the last ~0.5 s of a run.
- **Fix.** Key `ManagedMethodIdentity` by module file path (canonical), not by module file index. Alternatively, resolve V1 frames against the
  module live at segment time. Prefer the identity fix (smaller).
- **Tests.** Two module records with the same path and the same token: physical and captured frames match.
- **Validation.** `check_stacks.py` on a fresh EventPipe V1 run: no WRONG samples in the final second.
- **Status.** Fixed by U2. The duplicate module file was the U2 placeholder: the method rundown after the unload created a nameless
  module file, and the module rundown then named it. With U2, the rundown reuses the original module, so the module file index matches
  and `NormalizeMethod` is unchanged. No identity change (keying by path would add path comparisons and could merge modules that share a path).
  Test: `LoadedModuleTests.RundownAfterModuleUnload_BindsMethodToOriginalModuleFile` (fails without U2). Done. EventPipe validation: `check_stacks.py` WRONG=0 in every V1 view, including the final second.

### D1 - Detect a missing session start
- **Problem.** If async events arrive without metadata/reset (wrapped ETW circular buffer, attach mid-session), the
  metadata gate silently drops all of them. The user sees "no async data" with no reason.
- **Fix.** In `AsyncProfilerIndexBuilder`, count sub-events dropped because the gate is not armed (per process). Expose the
  count in `AsyncProfilerCallStackDiagnostics`, and emit one warning when async data exists but no metadata/reset was seen.
  Do not change the gating behavior.
- **Tests.** A buffer with no metadata gives a dropped count > 0 and the warning flag. A normal stream gives a count of 0.
- **Status.** `AsyncProfilerIndexBuilder` counts thread-scoped sub-events ignored while the thread is not armed (resets before the first
  metadata, events before a reset, events after a decode error disarmed the thread), per process, and records whether any reset armed a thread.
  `TraceLog` writes one conversion-log warning per process that ignored events but never armed a thread. Deviation: nothing goes into
  `AsyncProfilerCallStackDiagnostics`, because that is created at stitch time and the index is null when no thread was armed. Nothing is persisted.
  Tests: `AsyncProfilerIndexBuilderTests.EventsBeforeReset_AreIgnored`, `EventsBeforeMetadata_AreIgnored`, `ResumeSuspend_ProducesInterval`. Done.

### D2 - Diagnostic counter quality
- **Problem.** `BoundariesNotFound` and `AdjacencyMismatches` mix real misses with expected cases. Expected cases:
  - Broken or single-frame ETW stacks.
  - Call stacks still open at end of trace and rejected by `IsUnverifiedOpenCallStack`.
  - V2 exception resume through `TaskContinuationResume.ResumeTaskContinuation`, sampled before the body is entered.
- **Fix.**
  - Add counters for the broken/truncated physical stack (no root or a single frame) and for open-at-end call stacks that are rejected.
  - Count those cases there, not in `BoundariesNotFound`.
  - Classify `ResumeTaskContinuation`/`ResumeValueTaskSourceContinuation` as V2 resume stubs in RuntimeNames/RuntimeSupport.
  - Count stub-only samples separately from adjacency mismatches.
  - Do not change output stacks.
- **Coordination.** F9 needs the same resume-stub classification. Whichever WI lands first adds it; the other reuses it.
- **Validation.** On an optimized ETW V2 capture, `BoundariesNotFound` drops from ~1753 to near the real-miss count. Output stacks are byte-identical.
- **Status.** New counters `BoundariesNotFoundShortPhysicalStack` (missing boundary with a physical stack of at most one frame) and
  `V2ResumeHelperSampled` (adjacency check where the frame leaf-ward of the V2 wrapper is a CoreLib resume helper). Those cases are no longer
  counted in `BoundariesNotFound` / `AdjacencyMismatches`. Counters are diagnostics only; output stacks are unchanged. Deviations: the resume
  helper is recognized by a name predicate (`AsyncProfilerRuntimeSupport.IsV2ResumeHelper`), not a new frame kind (F9 may add one); open-at-end
  call stacks are already counted by `UnterminatedCallStacksRejected`, so no new counter. Tests:
  `RuntimeAsync_ResumeHelperSampledUnderWrapper_IsNotCountedAsAdjacencyMismatch`, `V1_UnmatchedCurrentWithoutBoundary_DoesNotInventADispatchTarget`. Done. On EventPipe both new counters
  are 0 in all 8 captures (the cases they separate show up in ETW captures).

---

## 4. TraceEvent: folding / presentation items

Shared rules for all F items: names go in RuntimeNames, recognition goes in RuntimeSupport, and passes keep their
ownership/layout guards. Default and structural views change only where stated. The metric `between.py` means
"samples with a non-marker frame strictly between two logical frames" (machinery view). Port it into
`check_stacks.py` (subcommand `between`) as part of F1, so every later WI can use it.

### F1 - Completion-relay classification
- **Problem.** Relay helpers stay visible between two logical frames, or below a dispatcher span. Mostly seen under MinOpts and the minimal mask.
  Logical order is correct; this is a fold gap only. Relays:
  - `Task.FinishContinuations` (between `TrySetResult` and `RunContinuations`).
  - `ValueTask<T>.ValueTaskSourceAsTask.<>c.b__4_0` when it sits between logical frames.
  - `ThreadPool.<>c.<.cctor>b__57_0/_1` (continuation invoker lambdas).
  - V2 `RuntimeAsyncTask<T>.ExecuteDirectly` + `RuntimeAsyncTaskContinuation.Execute` (repeated once per completed V2 task;
    collapse the repeats into one marker).
  - `Task.WhenAllPromise.Invoke` and `ManualResetValueTaskSourceCore<T>.SignalCompletion` (non-pooled caller).
  - `Task.ExecuteWithThreadLocal`, only when its leafward frames are completion relays (`RunContinuations`/`FinishContinuations`).
    It MUST stay when a task body runs above it (leafward `ExecutionContext.RunFromThreadPoolDispatchLoop`).
  - `ExecutionContext.OnValuesChanged` called by a verified V2 dispatcher (dispatcher-owned helper).
  - `AsyncStateMachineDispatcherInfo.ResumeAsyncMethod` under `MoveNextAsDispatcher` (V1 bookkeeping).
  - `RuntimeAsyncTask.QueueContinuationFollowUpActionIfNecessary` and
    `RuntimeAsyncInstrumentationHelpers.UnwindRuntimeAsyncMethodUnhandledException` (same family as `UnwindToPossibleHandler`).
- **Hypothesis to check first.** `RunContinuations`/`RunOrScheduleAction` are absorbed into the climbed-to box span
  before the completion match runs. `MatchTaskCompletion` then starts at `FinishContinuations` and fails. Fix the ownership order
  so the whole `RunContinuations..TrySetResult` run is matched.
- **Fix.** Add a `CompletionRelay` frame kind (or extend the TaskCompletion family). Fold it only when it is contiguous with a verified
  completion/dispatch span between two logical frames (the machinery-spans rule). Keep relays that have a non-verified or user callback
  above them. Machinery view only, unless the default view already hides the same frame on the tier-1 layout.
- **Tests.** One positive layout per relay: tier-1 and MinOpts variants fold to the same output. Negatives: an application frame in between,
  a relay with no verified dispatcher leafward, and an `ExecuteWithThreadLocal` that runs a Task.Run body.
- **Metric.** The `between` count on ETW MinOpts drops from ~100% of climb-gap samples to ≤ ~1/10k (the optimized-capture rate). Minimal-mask
  `WhenAllPromise.Invoke`/`SignalCompletion` between-frames drop to about 0. Full-mask exports are unchanged apart from the intended folds.
- **Progress.**
  - F1b done: the MinOpts `ValueTaskSourceAsTask` relay (`SignalCompletion`/`SetResult` -> `b__4_0` -> `FinishContinuations`/`TrySetResult`)
    folds into one marker, the same as the tier-1 layout. The reentrant handoff pass consumes a whole verified Task completion run, and
    the cleanup pass folds the adapter next to a same-owner marker. EventPipe MinOpts cleanup view: relay between-frames drop from
    10316 to 269 (V1) and 10064 to 236 (V2). Fullopt exports are unchanged; `check_stacks` WRONG stays 0.
  - F1c done:
    - Task completion stages stranded between two same-owner markers fold, and so do faulted steps behind those stages.
    - Completed Task.Run bodies (`ExecuteWithThreadLocal` and its entry frames) fold into the continuation hop. Running Task.Run bodies keep their frames.
    - MinOpts `ThreadPool` `b__57_0/_1` callback relays below verified async work are removed. The scheduler caller stays.
    - When another call stack in the sample has an ambiguous V1 completion, bounded grouping and the reentrant handoff pass are
      disabled for the whole sample. The `b__4_0` adapter and the `SignalCompletion`/`SetResult` relay then stayed raw below a
      same-owner marker. This narrow relay fold was later replaced by the per-call-stack gate (see F1e).
  - F1d done:
    - Completed V2 cascades under a V1 call stack fold. A V2 dispatch pair with no owner, and the completed-task hop leafward of it
      (`ExecuteDirectly`/`RuntimeAsyncTaskContinuation.Execute` or `RunContinuations` and its completer), fold into
      `[Async infrastructure frames]`. Folds never cross a logical frame; `WhenAllPromise.Invoke` and `RunOrScheduleAction` stay visible.
    - A faulted hop (ending in `TrySetException`) before a V1 builder `SetException` is not folded by this pass. It marks the start of
      the fault span, and the fault-span rule folds it later.
    - EventPipe MinOpts cleanup view: `ExecuteDirectly` frames drop from 11329 to 7485 (V1) and 60928 to 57471 (V2). No application
      frames are lost in any capture, and no `TrySetException` frames become visible. `check_stacks` WRONG is 0, except 2 pre-existing
      in v1-parentmask. The pre-existing WRONG in v1-fullopt is gone.
  - F1e done: the unambiguous-stitching gate is per call stack instead of per sample. The stitching state records which call stacks
    have an ambiguous V1 completion, so an ambiguous completion in one call stack no longer disables grouping, the reentrant handoff
    pass, or the V1 presentation checks for the other call stacks. Processed count and physical alignment stay per sample. The narrow
    F1c relay fold is removed; those relays now fold through the general envelope path. All 8 EventPipe captures: 0 stack changes in
    every view; MinOpts envelope collapses rise by 177 (V1) and 174 (V2), which are the relays the narrow fold used to handle.
  - Closed by design: unstitched fullopt relays with no call stack context (60 V1 / 27 V2 cleanup-view samples, e.g. a
    timer resume `RunContinuations -> TrySetResult -> DelayPromise.CompleteTimedOut`). Samples without a segment keep the
    sync stack verbatim, so their relays stay visible.

### F2 - V1 completion proof without CompleteMethod events
- **Problem.** Under the minimal mask (no CompleteMethod), `InferV1CompletedFrameCount` (stitcher, ~1736) counts a completing
  child body as current while its MoveNext is still physically on the stack (inside SetResult). Several things depend on the
  completed count:
  - The completed-tail folds.
  - The `[state -2]` presentation (`CollapseCompletedV1Unwind` re-queries `GetCompletedFrameCount(qpc)`, which is event-only).
  - `HasVerifiedCompletedV1OuterDispatch` (pipeline ~338, needs `MethodCompletionObserved`).
  All of these fail without the events.
- **Evidence on the stack.** Generated code sets state -2 before it calls `builder.SetResult`/`SetException`. So the layout
  `body.MoveNext -> own builder SetResult/SetException (-> TrySetResult/RunContinuations/relay) -> inline-resumed
  logical frame` proves that the body completed.
- **Fix.**
  1. In the no-CompleteMethod V1 branch, when that layout is verified (same-owner builder completion frames leafward of the body,
     and an inline-resumed logical frame further leafward), count the body as completed and set `V1CompletionTailVerified`.
     RV-F15: require a contiguous same-owner chain. A helper that completes a different task must not count. `SetException`
     must not double-count with Unwind (`exceptionCompleted`).
  2. Record the resolved completed count per call stack, with an unambiguous/verified flag, in `StitchingState`.
  3. The V1 presentation pass (`CollapseCompletedV1Unwind`, `TryMatchFullyCompletedV1DispatcherTail`) and
     `HasVerifiedCompletedV1OuterDispatch` use that count only when method completions were not observed. Events stay authoritative.
  All of this is internal; there is no public API change.
- **Tests.**
  - A minimal-mask fully completed V1 climb renders `[state -2]` like the event-driven case.
  - A partial climb keeps its pending frames.
  - An ambiguous match stays physical.
  - An unrelated builder completion (RV-F15) is not counted.
  - Event-driven behavior is unchanged (existing tests).
- **Metric.** Minimal-mask V1 machinery view: `Level1Async ... state -2` count goes from 0 to near the full-mask ratio. `WhenAllPromise.Invoke`
  between-frames should mostly disappear together with F1.
- **Out of scope.** Pooled/IValueTaskSource completions (SetResult inlined, `SignalCompletion` only) belong to F4.
- **Status: Done.** `InferV1CompletedFrameCount` accepts a body's own adjacent builder completion as proof and reports the
  completing sync position. `MatchCurrentFrame` uses that position directly, so repeated method identities (a body completing
  into an awaiter of the same method) match the right physical body. The current-frame search is limited to frames leafward
  of the completing body. When the awaiter has not resumed yet, only the completing body is counted as completed.
  - Tests: `StateMachineAsync_NestedLeafBuilderCompletion_PresentsCompletedBody` (resumed/not resumed, same/different
    method, V1/V2 leaf) and the F2 rows in the CompletionTail theory.
  - EventPipe re-export vs `views-f1e`: only `[state -2]` gains (v1-minmask 601, v2-minmask 275, v1-parentmask 546,
    v2-parentmask 401). No lost logical frames and no added box frames. `check_stacks` WRONG counts are unchanged.

### F3 - Root resume hop policy
- **Problem.** Infrastructure between the scheduler/waker and the first logical frame is handled inconsistently:
  - (a) Timer resume hop: `Task.RunContinuations -> AwaitTaskContinuation.RunOrScheduleAction` stays visible directly rootward of a spliced V1 root
    dispatcher (timer resume). V2 folds the equivalent. About 2.7k V1 minimal-mask samples.
  - (b) Root-resume group (policy agreed): in machinery, drop an `[Async infrastructure frames]` group that (a) is not the leaf, (b) sits directly leafward of a
    non-async scheduler/waker frame or the thread root, and (c) sits directly rootward of the first `[Async V1]`/`[Async V2]` frame.
    Keep leaf groups and groups between async frames.
  - (c) Unstitched root box entry: unstitched samples with a leaf V2 resume (emitted with the sync layout because the wrapper is not above the leaf) leave the root V1 box entry frames
    (`InstrumentedMoveNext`, `MoveNext(Thread)`, `MoveNext()`) ungrouped. Extend the grouping rootward through the same box's
    entry frames and stop at `RunOrScheduleAction`.
  - (d) Completed V1 root hop under V2: a completed V1 root resume hop (`RunOrScheduleAction > RunContinuations > TrySetResult`) stays under a resumed V2
    frame in the default view. In the full-mask machinery view the collapse also removes the waker (`CompleteTimedOut`/`Fire`), which is wrong.
- **Fix.**
  - Machinery: fold the hop when it is adjacent to a verified root dispatcher, and apply the (b) drop.
  - Default view: fold the (d) hop when the V1 root fully completed inline and its completion resumed a nested call stack
    (shared policy with (a)).
  - In all views keep the waker frames, which also fixes the (d) machinery collapse that removes the waker.
  - The minimal-mask variant of (d) needs F2's verified completed count.
- **Tests.**
  - Timer resume of a V1 root, with and without `TrySetResult`.
  - Root-resume group dropped for V1 and V2.
  - Leaf group under the scheduler kept.
  - Between-async hops kept.
  - Completed V1 root resuming V2, with and without CompleteMethod; the waker stays.
  - Negatives: an application frame between the hop and the dispatcher, and a thread-pool resume with no hop.
- **Metric.** `[Async V1] X` directly leafward of `RunOrScheduleAction` (minimal-mask V1 machinery view, ~2766) drops to about 0.
  `[Async V2] ExecuteAwaited` directly over `RunOrScheduleAction` (default) drops to about 0.

### F4 - Pooled ValueTask state-machine box and inlined pooled hop
- **Status.** Done (lateralusX/async-profiler-followup-plan): pooled-box classifier (generic and non-generic builder) and
  `ValueTaskSourceContinuations` fold done, with unit and integration tests (fold, two-frame non-inlined run, and negatives: application
  frame between, no V2 pair, foreign module, lookalike type, unresolved frame). EventPipe cleanup view: pooled-box
  `ExecutionContextCallback` samples drop from 156-554 per capture to 0 (2 left in V2 MinOpts).
- **Problem.**
  - `PoolingAsyncValueTaskMethodBuilder<T>+StateMachineBox<TStateMachine>.{MoveNext,ExecutionContextCallback}` are
    unclassified, because `TryGetBoxStateMachineTypeName` (~332) and `IsV1DispatcherTypeName` (~1346) accept only
    `AsyncStateMachineBox\`1`. This splits one span into 3-4 infrastructure groups.
  - When tier-1 inlines the pooled SetResult chain, the layout becomes `completed V1 body -> ManualResetValueTaskSourceCore.SignalCompletion -> V2 pair`, and the
    bare `SignalCompletion` is not recognized as the pooled completion hop (`MatchOptionalValueTaskSourceCompletion` needs a
    SetResult root).
- **Fix.**
  - Recognize the pooled box via `RuntimeNames.Builders.PooledBoxType` + `StateMachineBox\`1`, and take the last type
    argument as TStateMachine. Keep the identity check, because pooled boxes are reused.
  - Accept a bare `SignalCompletion` (or `ManualResetValueTaskSourceCoreShared.InvokeContinuationWithContext`) as the pooled hop
    only when all three hold: the caller is a verified completed V1 body, the callee is a verified V2 pair, and nothing sits between them.
- **Tests.**
  - Real pooled-box frames fold into one span.
  - The inlined layout folds the same as the non-inlined `pooled-result` layout.
  - Negatives: a non-V1 caller, an application frame in between, and no V2 pair.
- **Metric.** Visible pooled-box `ExecutionContextCallback` in machinery: V2 minimal-mask 19 drops to 0. Bare `SignalCompletion` under `ReadAsyncInternal` drops to 0.
- **Reentrant handoff (follow-up).** `ValueTaskSourceContinuations` frames now fold in the reentrant handoff between a running V1
  call stack and a nested V2 call stack, but only when the whole handoff span is helpers. A partial fold would break the runtime
  sequence that cleanup uses to group them with the remaining completion frames (`SetResult` chain). V2 minimal-mask: 168 samples
  lose only the bare `SignalCompletion`; cleanup `SignalCompletion` drops 189 -> 21. `check_stacks.py` WRONG=0.
- **Remaining 21 (expected sync layout).** These samples are wrapper-free V2 resumes nested under a completing V1 waker
  (`ReadAsyncInternal` -> `SignalCompletion`); the V2 frame 0 is zero-IP (N2). Stitching the enclosing V1 call stack was tried and
  rejected: in climb and completion layouts that call stack is fully or mostly completed, so stitching replaced physical completion
  frames with an empty logical stack (full mask: 350 of 373 changed samples lost named frames; v1 minimal-mask: 915 of 2410). The sync
  layout keeps the completion evidence and is the correct presentation. Related: F11.

### F5 - `AsyncIteratorMethodBuilder.MoveNext` as V1 builder startup
- **Status.** Done (lateralusX/async-profiler-followup-plan): classifier + unit and integration tests. EventPipe cleanup view:
  `AsyncIteratorMethodBuilder.MoveNext` samples drop from 473-2617 per capture to 0 (1 left in V1 MinOpts, 5 in V2 MinOpts).
- **Problem.** On iterator re-entry, `AsyncIteratorMethodBuilder.MoveNext` sits directly under `MoveNextAsync` and is not normalized
  like `Start` (40-64 samples per run).
- **Fix.** In `ClassifyMethodBuilderFrame` (RuntimeSupport ~1168-1205), classify it as `V1Startup`. Match on type and method, not on the method name alone.
  Add the constant to RuntimeNames.
- **Tests.** An iterator re-entry stack normalizes like `Start` in default and machinery. Other `AsyncIteratorMethodBuilder`
  members keep their classification.

### F6 - Segment-free completed V2 cascade fold
- **Problem.** `if (!HasUsableSegments(m_segments)) return false;` (`AsyncProfilerCallStackSourceBuilderCore.cs` ~106)
  skips all transforms when no async call stack covers the sample. Completed V2 dispatch cascades
  (`CompleteAsyncContext.Complete` / `SuspendAsyncContext.Suspend` / `Stopwatch.GetTimestamp` leaves under nested
  `InstrumentedDispatchContinuations` pairs linked by `RunContinuations`) therefore stay raw in machinery.
- **Fix.** When infrastructure cleanup is on and no usable segment exists, run only this cascade fold, with the same guards.
  Raw and default views keep the verbatim rule. First split the ~4971 visible `InstrumentedDispatchContinuations` minimal-mask samples
  into segment-free and with-segment cases, and report both numbers.
- **Tests.** Segment-free normal, faulted, and `Scenarios.Burn`-leaf variants. The Burn leaf must stay unfolded.
- **Status.** `TryGetCallStack` now calls `TryFoldSegmentFreeV2Cascade` when cleanup is on and no usable segment exists. It stitches the
  sync frames verbatim, then `AsyncProfilerInfrastructureCleanupTransformPass.FoldSegmentFreeV2Cascade` folds the first unowned V2 dispatch
  pair, every frame leaf-ward of it, and the completed dispatch handoffs root-ward of it into one `[Async infrastructure frames]` marker.
  No other transform runs. If no pair plus handoff is verified, the physical stack is used unchanged. Deviations: the segment-free vs
  with-segment measurement was skipped (user decision). Every frame leaf-ward of the pair must share the pair's runtime owner, so an
  application leaf (Burn) keeps the sample physical; a native or kernel leaf (for example under `Stopwatch.GetTimestamp`) also stays physical.
  Tests: `RuntimeAsync_SegmentFreeCompletedCascade_IsFoldedIntoDispatchMarker` (normal, faulted; default view verbatim),
  `RuntimeAsync_SegmentFreeCompletedCascadeUnderApplicationLeaf_IsNotFolded`. Done. EventPipe cleanup view:
  1576-6446 segment-free samples per capture are folded (marker present, no logical frames); `check_stacks.py` WRONG=0.

### F7 - V1 completion emitter follow-ups (B/D) - Done
- **D (MinOpts helper layer).** Under MinOpts the emitter sits on a non-inlined helper: V1
  `AsyncStateMachineDispatcherInfo.CompleteAsyncMethod`, V2 `AsyncHelpers.CompleteRuntimeAsyncMethod`. Both are classified as
  `ProfilerHelper` + `ProfilerMethodCompletionHelper`. `FindV1MethodCompletionEmitter` skips one optional helper frame, and V2 groups
  the helper with the profiler machinery. The emitter samples drop from 10793 to 34 (v1-minopts) and from 10838 to 50 (v2-minopts).
- **B (N4 re-entrant/recursive variant).** The emitter sits over a recursive `JsonTypeInfo.SerializeAsync` (for example, v1-fullopt ord
  38579). The capture records CompleteMethod, so the repeated-identity guard kept the physical slice. The stitcher now runs the ordered
  own-completion proof (`InferV1CompletedFrameCount`) on the CompleteMethod path as well. It accepts the proof only when the inferred
  count equals the event count, so `RecursiveV1Completion_AdditionalProgressCannotIdentifyTheSurvivingCopy` stays ambiguous.
  Fully completed recursive cohorts render as one `[state -2]` frame, as designed.
- **Validation.** All 8 EventPipe captures were re-exported. Every non-profiler diff is the D V1 helper fold or a `SerializeAsync`
  recursion merge. `check_stacks.py` WRONG is unchanged or lower; the one pre-existing WRONG in the v1-fullopt cleanup view is now 0.
- **Tests.** `V1CompletionMachinery_FoldsTheProfilerMethodCompletionEmitter` (helper cases),
  `V1CompletionMachinery_KeepsTheCompletionHelperWithoutAnEmitter`, and
  `V1CompletionMachinery_FoldsTheEmitterForACompletedRecursiveLeaf`.
- A, A-V2 and C moved to F16.

### F16 - Segment-free completion emitters
- **A (V1, ~135-890 samples per capture).** Leaf `CompleteAsyncContext.Complete -> AsyncStateMachineDispatcherInfo.SuspendOrCompleteContext
  -> MoveNextAsDispatcher`. The body has already returned, so there is no completion anchor. Add an ownership anchor on the verified
  dispatcher frames and fold the profiler emitter into the dispatcher group.
- **A-V2 (~16-900 samples per capture).** The same emitter sits over `AsyncHelpers.RuntimeAsyncTask` completion.
- **C (~10 samples).** The emitter sits directly on a completed body whose builder is inlined (for example, `<ProduceAsync>d__18.MoveNext`
  or the Kestrel `Http1ContentLengthMessageBody` bodies). Accept the emitter next to a verified completed body with no builder frame.
- **Tests.** One positive and one negative per sub-case.

### F8 - Completed V2 call stack without CompleteMethod keeps the raw dispatch pair - design review required
- **Variant A (29 minimal-mask V1 samples).** Layout: V2 `DispatchContinuations -> InstrumentedDispatchContinuations -> TrySetResult ->
  RunContinuations -> [Async V1] X`.
  - The V2 task result was set, so the V2 call stack provably completed.
  - Proposal: fold the pair plus relays into `[Async infrastructure frames]` (machinery) and keep the waker.
- **Variant B.** No usable segments. Verbatim by design; no change.
- **Variant C.** A just-resumed V2 call stack with no wrapper or events. Measure first; the possible projection uses completed=0.
- **Depends on.** F1 (relay kinds).
- **Tests.** Positive Variant A. Negatives: an application frame between relays, no verified dispatcher leafward, a wrapper present, and no segments.

### F9 - Zero-IP V2 continuation resume thunk projection - SIGN-OFF REQUIRED
- **Problem.** For a V2 call stack whose frame 0 has IP 0, the `InitialV2Dispatch` rule (stitcher ~704-711) projects
  nothing (`RemainingStart = FrameCount`). This is correct for a true first dispatch. However, when a continuation resume thunk
  (`ResumeValueTaskSourceContinuation` / `ResumeTaskContinuation`) sits directly under the matching wrapper, the
  pending awaiter (for example `EchoAsync`) is hidden.
  - ValueTask-source resume (e.g. `EchoAsync` hidden): 17-36 samples per run.
  - Exception resume (`ResumeTaskContinuation`): ~1,464 ETW V2 samples.
- **Proposal.**
  - Keep the rule for a true first dispatch.
  - When the thunk is present, do not set `InitialV2Dispatch`. Instead splice frames 1..N as callers (slot 1 as an unsampled dispatch
    target) and keep the thunk frames as `[Async infrastructure frames]`.
  - Classify the thunks via RuntimeSupport (shared with D2).
- **Tests to update.** `CreateInitialV2DispatchResultScenario` expectations (`RuntimeAsync_InitialDispatch_*`), and possibly
  `V2_ZeroIpInitialEntry_PreservesPhysicalWorkWithoutProjectingPendingFrames`. Add a test with the ETW thunk layout.
- **Metric.** ValueTask-source resume samples show `[Async V2] EchoAsync`. The ~1,464 ETW V2 exception-resume samples are projected.

### F10 - Async iterator yield shown as the caller of its consumer - OPTION DECISION REQUIRED
- **Shape.** `Burn <- [Async V2] ChannelAsync <- [Async V1] ChannelReader.ReadAllAsync [state -1] <-
  AsyncOperation.SetCompletionAndInvokeContinuation <- Dispatch` (leaf-to-root). The iterator's `yield return` completes the
  MoveNextAsync promise, and the consumer resumes inline. The stitching is correct for execution, but inverted compared with the source.
  Seen in 134-183 samples per run. There is also a re-entrant variant (`StreamAsync -> SerializeAsync -> ... -> sync re-entry into StreamAsync`).
- **Options.**
  1. Keep the layout and document it in AsyncProfiler.md.
  2. Label the frame `[Async V1] ReadAllAsync [yield]`.
  3. Fold it into infrastructure when the iterator has no leafward work of its own.
- **Constraints for options 2 and 3.**
  - Only the outer yielding iterator frame may change.
  - The inner re-entered iterator body, its CPU, and both SerializeAsync frames must stay.
  - Detect the yield via RuntimeSupport (iterator body whose builder is `AsyncIteratorMethodBuilder`, with an inline-resumed logical frame leafward through `ManualResetValueTaskSourceCore`).
- **Tests.**
  - Yield resuming a V2 consumer, and yield resuming a V1 consumer.
  - Iterator with its own leafward work.
  - Re-entrant variant.

### F11 - Multi-segment wrapper-free V2 stacks keep an enclosing completed V1 chain physical - DESIGN REVIEW REQUIRED
- **Problem.** `UseV2SyncLayout` makes the whole stack `Origin = Sync` when an unverifiable zero-IP V2 entry is present. A
  verified, completed V1 segment in the same sample then gets no completion-unwind handling, and every post-stitch completion rule
  (`V2CompletionHandoff`, TaskCompletion, `RuntimeResumptionBridge`) is skipped.
- **Fix order (agreed).**
  1. The stitcher handles multi-segment wrapper-free stacks per segment: keep the V2 entry sync while still stitching the verified V1
     segment's completion unwind with physical placement.
  2. Then extend the existing completion bridges (V2-to-V1 completion handoff, and the task-completion hop fold under a verified dispatcher) to dispatch-target and completion-unwind origins.
- **Open design point.** Should the default view keep the completed root (`AsyncCompletionUnwind` provenance)? Decide with the plan owner before implementing.
- **Before coding.** Write a design note (stitcher changes + affected tests) and get sign-off.

### F12 - Parent context placement option - design agreed
- **API.** `public enum AsyncParentContextPlacement { Segment, Root }` and `AsyncCallStackTransforms.ParentContextPlacement`.
  The default is `Segment`, which is today's behavior. Add XML docs.
- **Root mode.**
  - One chain per sample, from the root-most active segment that has one. Fall back to the next root-most segment, because async
    iterators have no create record; without the fallback ~3.9k V1 / ~6.0k V2 samples lose chains.
  - Walk creation parents, skipping (not stopping at) parents that are active in the sample. Keep the cycle guard and the depth limit.
  - Insert root-ward of the root physical dispatcher.
  - Keep separate per-dispatcher parent chains. Do not merge them. Parent frames keep the `[Async V1 parent]` /
    `[Async V2 parent]` prefix (F15).
- **Files.** `AsyncProfilerParentContextBuilder.cs` (chain choice + insertion index) and `AsyncProfilerCallStackTransforms.cs`. In dotnet-tools,
  add the export helper option `--parent-placement root|segment` and an `Export.ps1` parameter.
- **Tests.** Nested active segments with a root segment that has no chain, in both modes. Active parents are skipped.
- **Validation.** Parentmask captures (`0xF44D`) exported in both modes. `check_stacks.py` reports WRONG=0, and the share of samples reaching
  `HttpConnection.ProcessRequestsAsync` is the same in both modes.

### F13 - PR #2517 review regression tests
- **Status.** Done (lateralusX/async-profiler-followup-plan): RV-F14 reproduced and fixed. The V1 current-frame match now
  prefers the dispatcher-nearest copy when the current method has no completed copy, so a synchronous startup of a new invocation
  no longer displaces the resumed body (`StateMachineAsync_RecursiveSynchronousStartup_KeepsTheResumedBodyCurrent`).
  RV-F11 reproduced and fixed. When a V1 dispatcher's owner differs from the replayed call stack's resumed method, it is kept as a
  fallback boundary if its slice holds exactly one physical copy of that method and no owner-matching dispatcher exists root-ward.
  Such a host is not counted as an owner-verified dispatcher
  (`StateMachineAsync_ReplayedStartInsideCompletedDispatcher_StitchesAtTheHostDispatcher`). Call stacks still open at trace end never
  use a replay host: a stale open call stack's single copy can be a new synchronous start of the same method, so it is rejected and the
  physical stack is kept (`StateMachineAsync_OpenCallStackInsideOtherDispatcher_DoesNotUseTheReplayHost`).
  RV-F12 reproduced and fixed. An open V1 call stack with an unnamed dispatcher is accepted when ordered physical bodies and a
  completion marker prove it fully completed; a completion count alone is not accepted
  (`MixedV2InnerAndV1Outer_CompletionMarkerCompletesFinalV1Frame(openOuter: true)`).
  RV-F13 reproduced and fixed. A dispatch pair leaf-ward of the first wrapper no longer forces the wrapper-free path when that
  wrapper's adjacent body matches the inner call stack; normal wrapper matching runs and the completed pair stays physical
  (`V2_CompletedDispatchPairAboveLiveInnerWrapper_StitchesBothCallStacks`).
  RV-F24-2 tested, no code change. Kickoff matching ignores overloads because the state machine does not record its kickoff
  signature. A kickoff inlined into a same-name forwarding overload folds into that forwarder, which runs its code; this is
  accepted as inlining-consistent. Exact overloads need X1 (`StateMachineAsync_StartupUnderForwardingOverload_FoldsIntoThePhysicalKickoff`).
  All F13 review comments are covered.
- IDs prefixed `RV-` are PR #2517 review comments, not work items.
- Write one regression test per deferred review comment. Fix the code only if the test fails:
  - RV-F11: V1 reset replay ownership during a nested stitch.
  - RV-F12: an open interval plus an unnamed completed V1 dispatcher.
  - RV-F13: a completed third V2 dispatch pair above live wrappers.
  - RV-F14: a recursive synchronous startup (a V1 method that starts itself).
  - RV-F24-2: a forwarding overload in the same module during kickoff matching.
- In each test, verified callers are stitched and unrelated physical frames are kept.

### F14 - Completed waker call stacks dropped by stitch
- **Status.** Done (lateralusX/async-profiler-followup-plan).
- **Problem.** Fanout samples (V1 and V2) lost the completed call stacks between the resumed method and the socket completion,
  for example `FetchAsync` and the `HttpClient` handlers under `FanOutAsync`. The parent view also repeated the middleware/Kestrel
  block once per completed call stack.
- **Fix.** Fully completed call stacks are emitted root-ward of the resumed call stack as `AsyncCompleted` frames, shown as
  `[state -2]` (`TraceEventStackFrame.IsCompleted`). Each call stack keeps its logical leaf-to-root order, like the other `[state -2]`
  frames; several call stacks follow the physical completion order. Fully completed placements get no parent chain.
- **Validation.** EventPipe v1-r1/v2-r1 re-exported with and without parent contexts: `check_stacks.py` WRONG=0 in every view (it
  now recognizes completed waker blocks), duplicates unchanged from the baseline.

### F15 - Parent context frame prefix instead of marker frames
- **Status.** Done (lateralusX/async-profiler-followup-plan).
- **Problem.** `[Async resumed parent context]` marker frames were emitted at every context change next to a parent context,
  so the closing marker of a parent chain also appeared above physical or completed (`[state -2]`) frames that do not belong to
  the parent. The markers also added frames to every parent-context sample.
- **Fix.** No marker frames. Parent context frames are named `[Async V1 parent] ` / `[Async V2 parent] ` instead of
  `[Async V1] ` / `[Async V2] `, also when frame annotations are off. Each frame explains itself in caller/callee views and can be
  folded or excluded by pattern. Trade-off: boundaries between consecutive creators in one chain are no longer visible.
- **Validation.** EventPipe v1-r1/v2-r1 re-exported with parent contexts: identical to the previous export after removing the
  markers and the `parent` word; `check_stacks.py` (now detects parent runs by prefix) reports WRONG=0 in every view.

---

## 5. Larger features

### X1 - V1 async method signatures via portable PDB
- **Goal.** Show the kickoff method signature (for example `Scenarios.FetchAsync(string)`) for V1 frames instead of `<FetchAsync>d__5.MoveNext()`.
- **Approach.** Read the portable PDB custom debug info `StateMachineMethod` (and the `AsyncStateMachineAttribute` fallback) to map
  MoveNext to the kickoff method. Integrate this with TraceLog symbol resolution (lazy and cached). Also decide where the display name lives:
  `AsyncProfilerMethodNames` or the frame label.
- **Needs.** An API decision (opt-in vs default). Tests with a small compiled assembly and its PDB.

### X2 - Await edges in TraceEvent (consumer of R2)
- Parser: decode id 24.
- Index: time-bounded await edges [awaiter suspend, awaiter resume), keyed by awaitee dispatcher id, with a reverse lookup for fan-in.
- Parent walk: prefer an active await edge at the sample QPC and fall back to the create edge.
- Decide whether to add the await keyword to the `dotnet-trace --async` mask (today `0xF04C`; with parents `0xF44D`).
- Metric: the share of ASP.NET samples that reach Kestrel (today ~84%).

### X3 - TPL integration
- Depends on R3.
- In `ActivityComputer` and the StartStop views: at each TPL edge event, call `GetAsyncCallStacks(thread, qpc)` and run the
  stitch pipeline to replace the physical MoveNext/dispatch stacks with logical ones.
- Needs an API decision.

---

## 6. Backlog (recorded, no WI now)
- Opt-in physical-stack cleanup API (`opt-in-physical-stack-cleanup`).
- ETW V2 catch funclet shown over the throwing frames: keep as is for now.
- Confirm the stale dynamic-method name on the V2 resume stub.
- Stitcher hardening for lost events: no append root-ward of a complete physical root.
- RV-F5: time-aware method lookup for collectible code / address reuse in TraceLog.
- RV-F19 residue: never-suspended V1 bodies stay raw (correct by design).
- Iterator create record (`CreateDispatcher` returns early for leaf boxes). Observation only.

## 7. Definition of done (every WI)
- Unit tests for the new behavior, positive and negative. The AsyncProfiler test suite passes on net10.0 and net462 (Debug).
- Re-export the capture set from 0.5. `check_stacks.py` reports WRONG=0. Record the WI metric before and after in the PR description.
- Update `documentation\TraceEvent\AsyncProfiler.md` (and `KNOWN-ISSUES.md` in dotnet-tools if a known issue is closed).
- No new names in transforms. Terminology rules are followed.
