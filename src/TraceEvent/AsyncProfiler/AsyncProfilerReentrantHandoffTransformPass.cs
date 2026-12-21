// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;

using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.AsyncProfiler;

using static Microsoft.Diagnostics.Tracing.Computers.AsyncProfilerCallStackTransformHelpers;

namespace Microsoft.Diagnostics.Tracing.Computers
{
    /// <summary>
    /// Removes verified runtime helpers between an enclosing async method and its nested call stack.
    /// </summary>
    /// <remarks>
    /// Supports V1 and V2. The enclosing method must be physically running; the nested
    /// call stack must have a verified running method or dispatch target.
    /// Only removes physical frames from the enclosing call stack that resolve to one runtime.
    /// Removal starts next to the nested call stack and stops at the first unclassified frame outside a verified
    /// Task completion run.
    /// Logical frames and captured states remain unchanged.
    /// </remarks>
    internal sealed class AsyncProfilerReentrantHandoffTransformPass
    {
        /// <summary>Removes verified handoff spans while preserving the async frames on both sides.</summary>
        public void Apply(AsyncProfilerCallStackTransformState context)
        {
            bool canVerifyHandoff =
                context.TraceLog != null &&
                context.StitchingState.HasConsistentPhysicalAlignment;
            if (!canVerifyHandoff)
            {
                return;
            }

            List<AsyncProfilerStitchedFrame> frames = context.Frames;
            for (int currentIndex = 0; currentIndex < frames.Count; currentIndex++)
            {
                AsyncProfilerStitchedFrame enclosingCurrent = frames[currentIndex];
                bool hasResolvedEnclosingCurrent =
                    enclosingCurrent.Origin == AsyncProfilerStitchedFrameOrigin.AsyncCurrent &&
                    enclosingCurrent.Context != null &&
                    enclosingCurrent.Method != MethodIndex.Invalid &&
                    enclosingCurrent.CodeAddress != CodeAddressIndex.Invalid;
                if (!hasResolvedEnclosingCurrent)
                {
                    continue;
                }

                // Collect adjacent physical frames from the enclosing call stack.
                int handoffStart = currentIndex;
                while (handoffStart > 0 &&
                       frames[handoffStart - 1].Origin == AsyncProfilerStitchedFrameOrigin.Sync &&
                       ReferenceEquals(frames[handoffStart - 1].Context, enclosingCurrent.Context))
                {
                    handoffStart--;
                }

                int handoffFrameCount = currentIndex - handoffStart;
                bool hasHandoffWithPrecedingFrame = handoffFrameCount != 0 && handoffStart != 0;
                if (!hasHandoffWithPrecedingFrame)
                {
                    continue;
                }

                // Require a directly nested call stack with a verified method or dispatch target.
                AsyncProfilerCallStack nestedCallStack = frames[handoffStart - 1].Context;
                bool hasDirectNestedCallStack = nestedCallStack != null && nestedCallStack.Depth == enclosingCurrent.Context.Depth + 1;
                bool hasUnambiguousCompletions =
                    hasDirectNestedCallStack &&
                    !context.StitchingState.HasUnresolvedV1Completion(enclosingCurrent.Context) &&
                    !context.StitchingState.HasUnresolvedV1Completion(nestedCallStack);
                bool hasVerifiedNestedAnchor = hasUnambiguousCompletions && HasVerifiedAsyncAnchor(context, handoffStart - 1, nestedCallStack);
                bool canVerifySpan = hasVerifiedNestedAnchor && IsResolvedRuntimeSpan(context, frames, handoffStart, handoffFrameCount);
                int helperCount = canVerifySpan ? CountLeafwardHelpers(context, frames, handoffStart, handoffFrameCount) : 0;
                if (helperCount == 0)
                {
                    continue;
                }

                frames.RemoveRange(handoffStart, helperCount);
                context.Diagnostics.AsyncReentrantHandoffFramesCollapsed += helperCount;
                bool isV2ToV2Handoff =
                    nestedCallStack.Frames.Kind == AsyncCallstackKind.RuntimeAsync &&
                    enclosingCurrent.Context.Frames.Kind == AsyncCallstackKind.RuntimeAsync;
                if (isV2ToV2Handoff)
                {
                    context.Diagnostics.V2ReentrantHandoffFramesCollapsed += helperCount;
                }

                // The enclosing method moved leaf-ward by the removed count; resume with the following frame.
                currentIndex -= helperCount;
            }
        }

        // Counts classified helpers starting next to the nested call stack. A whole Task completion run
        // (RunContinuations, Task-internal stages, completion step) counts as helpers. Otherwise counting stops at the first
        // unclassified frame (for example List<T>.ForEach or a timer callback), which is the
        // code that completed the nested work and stays visible together with everything root-ward of it.
        // Value-task-source continuations fold only when the whole span is helpers; a partial removal would break
        // the runtime sequence that cleanup uses to group them with the remaining completion frames.
        private static int CountLeafwardHelpers(AsyncProfilerCallStackTransformState context,
            List<AsyncProfilerStitchedFrame> frames, int start, int count)
        {
            int helperCount = CountLeafwardHelpers(context, frames, start, count, allowValueTaskSourceContinuations: true);
            return helperCount == count
                ? helperCount
                : CountLeafwardHelpers(context, frames, start, count, allowValueTaskSourceContinuations: false);
        }

        private static int CountLeafwardHelpers(AsyncProfilerCallStackTransformState context,
            List<AsyncProfilerStitchedFrame> frames, int start, int count, bool allowValueTaskSourceContinuations)
        {
            int helperCount = 0;
            while (helperCount < count)
            {
                AsyncProfilerStitchedFrame frame = frames[start + helperCount];
                AsyncProfilerRuntimeSupport.RuntimeFrameKind runtimeKind = frame.SyncClassification.RuntimeKind;

                // Unoptimized code leaves Task-internal stages between RunContinuations and its completion step.
                if (runtimeKind == AsyncProfilerRuntimeSupport.RuntimeFrameKind.TaskContinuations)
                {
                    AsyncProfilerRuntimeSequenceMatch completion = context.MatchRuntimeSequence(
                        AsyncProfilerRuntimeSequenceKind.TaskCompletion, start + helperCount, start + count);
                    if (completion.IsMatch)
                    {
                        helperCount += completion.Length;
                        continue;
                    }
                }

                bool isExcludedHelper =
                    IsExcludedHandoffHelper(runtimeKind) ||
                    (!allowValueTaskSourceContinuations &&
                     runtimeKind == AsyncProfilerRuntimeSupport.RuntimeFrameKind.ValueTaskSourceContinuations);
                bool isRecognizedHelper =
                    (frame.SyncClassification.IsRecognized && !isExcludedHelper) ||
                    context.ClassifyBoundary(frame.CodeAddress).Kind != AsyncProfilerCallStackStitchBoundaryKind.None;
                if (!isRecognizedHelper)
                {
                    break;
                }

                helperCount++;
            }

            return helperCount;
        }

        // The adapter is user-visible await plumbing, and a continuation GetResult was never a handoff
        // helper before it was classified, so neither counts as handoff machinery.
        private static bool IsExcludedHandoffHelper(AsyncProfilerRuntimeSupport.RuntimeFrameKind runtimeKind) =>
            runtimeKind == AsyncProfilerRuntimeSupport.RuntimeFrameKind.ValueTaskSourceAsTaskAdapter ||
            runtimeKind == AsyncProfilerRuntimeSupport.RuntimeFrameKind.V2ContinuationGetResult;
    }
}
