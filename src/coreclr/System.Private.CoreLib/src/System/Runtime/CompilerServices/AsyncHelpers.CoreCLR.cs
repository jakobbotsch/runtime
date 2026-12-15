// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

#if NATIVEAOT
using Internal.Runtime;
#endif

namespace System.Runtime.CompilerServices
{
    [Flags]
    // Keep in sync with CORINFO_CONTINUATION_FLAGS
    internal enum ContinuationFlags
    {
        ContinueOnThreadPool = 1 << 0,
        ContinueOnCapturedSynchronizationContext = 1 << 1,
        ContinueOnCapturedTaskScheduler = 1 << 2,
        // This is an await of valueTask.AsTask() (e.g. valueTask.AsTask()
        // returned from an async version). This flag affects how
        // ValueTaskSourceContinuation handling computes the flags to pass to
        // IValueTaskSource.OnCompleted.
        ValueTaskAdaptedToTask = 1 << 3,

        AllContinuationFlags = ContinueOnThreadPool | ContinueOnCapturedSynchronizationContext | ContinueOnCapturedTaskScheduler,

        // The flags encode where in the continuation various members are stored.
        // If the encoded index is 0, it means no such member is present.
        // Otherwise the exact offset of the member is computed as
        //   DataOffset + (index - 1) * PointerSize
        //
        ExecutionContextIndexFirstBit = 4,
        ExecutionContextIndexNumBits = 2,

        ContinuationContextIndexFirstBit = 6,
        ContinuationContextIndexNumBits = 2,

        ExceptionIndexFirstBit = 8,
        ExceptionIndexNumBits = 3,

        // For JIT, the continuation stores space for every possible type of
        // async callee's result. We need to represent the offset to each of
        // these, so we allocate the rest of the bits for this.
        ResultIndexFirstBit = 11,
        ResultIndexNumBits = 21,
    }

    // Keep in sync with CORINFO_AsyncResumeInfo in corinfo.h
    internal unsafe struct ResumeInfo
    {
        public delegate*<Continuation, ref byte, Continuation?> Resume;
        // IP to use for diagnostics. Can be null for hand-rolled continuations
        // like ValueTaskSourceContinuation.
        // For normal JIT-created continuations this points into the jitted
        // suspension code.
        // For debug codegen the IP resolves via an ASYNC native->IL mapping to
        // the IL AsyncHelpers.Await (or other async function) call which
        // caused the suspension.
        // For optimized codegen the mapping into the root method may be more
        // approximate (e.g. because of inlining).
        // For all codegens the offset of DiagnosticsIP matches
        // DiagnosticNativeOffset for the corresponding AsyncSuspensionPoint in
        // the debug info.
        public void* DiagnosticIP;
    }

#pragma warning disable CA1852 // "Type can be sealed" -- no it cannot because the runtime constructs subtypes dynamically
    internal unsafe class Continuation
    {
        public Continuation? Next;
        public ResumeInfo* ResumeInfo;
        public ContinuationFlags Flags;
        public int State;

#if TARGET_64BIT
        private const int PointerSize = 8;
#else
        private const int PointerSize = 4;
#endif

        private const int DataOffset = PointerSize /* Next */ + PointerSize /* Resume */ + 8 /* Flags + State */;

        // See note in ContinuationFlags above for the computation of these offsets.

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe object GetContinuationContext()
        {
            const uint mask = (1u << (int)ContinuationFlags.ContinuationContextIndexNumBits) - 1;
            uint index = ((uint)Flags >> (int)ContinuationFlags.ContinuationContextIndexFirstBit) & mask;
            Debug.Assert(index != 0);
            ref byte data = ref RuntimeHelpers.GetRawData(this);
            return Unsafe.As<byte, object>(ref Unsafe.Add(ref data, (DataOffset - PointerSize) + index * PointerSize));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool HasException()
        {
            const uint mask = (1u << (int)ContinuationFlags.ExceptionIndexNumBits) - 1;
            return ((uint)Flags & (mask << (int)ContinuationFlags.ExceptionIndexFirstBit)) != 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe bool TryGetExecutionContext(out ExecutionContext? execContext)
        {
            const uint mask = (1u << (int)ContinuationFlags.ExecutionContextIndexNumBits) - 1;
            uint index = ((uint)Flags >> (int)ContinuationFlags.ExecutionContextIndexFirstBit) & mask;
            if (index == 0)
            {
                execContext = null;
                return false;
            }

            Debug.Assert(index != 0);
            ref byte data = ref RuntimeHelpers.GetRawData(this);
            execContext = Unsafe.As<byte, ExecutionContext?>(ref Unsafe.Add(ref data, (DataOffset - PointerSize) + index * PointerSize));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetException(Exception ex)
        {
            const uint mask = (1u << (int)ContinuationFlags.ExceptionIndexNumBits) - 1;
            uint index = ((uint)Flags >> (int)ContinuationFlags.ExceptionIndexFirstBit) & mask;
            Debug.Assert(index != 0);
            ref byte data = ref RuntimeHelpers.GetRawData(this);
            Unsafe.As<byte, Exception>(ref Unsafe.Add(ref data, (DataOffset - PointerSize) + index * PointerSize)) = ex;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref byte GetResultStorageOrNull()
        {
            const uint mask = (1u << (int)ContinuationFlags.ResultIndexNumBits) - 1;
            uint index = ((uint)Flags >> (int)ContinuationFlags.ResultIndexFirstBit) & mask;
            if (index == 0)
                return ref Unsafe.NullRef<byte>();
            ref byte data = ref RuntimeHelpers.GetRawData(this);
            return ref Unsafe.Add(ref data, (DataOffset - PointerSize) + index * PointerSize);
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    internal unsafe ref struct AsyncDispatcherInfo
    {
        // Dispatcher info for next dispatcher present on stack, or
        // null if none.
        [FieldOffset(0)]
        public AsyncDispatcherInfo* Next;

        // Next continuation the dispatcher will process.
#if TARGET_64BIT
        [FieldOffset(8)]
#else
        [FieldOffset(4)]
#endif
        public Continuation? NextContinuation;
#if TARGET_64BIT
        [FieldOffset(16)]
#else
        [FieldOffset(8)]
#endif
        // The runtime async Task being dispatched.
        // This is used by debuggers in the case of nested dispatcher info (multiple runtime-async Tasks on the same thread)
        // to match an inflight Task to the corresponding Continuation chain.
        public Task? CurrentTask;

#if TARGET_64BIT
        [FieldOffset(24)]
#else
        [FieldOffset(12)]
#endif
        public AsyncProfiler.Info AsyncProfilerInfo;

        // Information about current task dispatching, to be used for async
        // stackwalking.
        [ThreadStatic]
        internal static unsafe AsyncDispatcherInfo* t_current; // Debugger depends on the exact name of this field.
    }

    public static partial class AsyncHelpers
    {
#if FEATURE_INTERPRETER
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern Continuation? ResumeInterpreterContinuation(Continuation cont, ref byte resultStorage);
#endif

        // This is the "magic" method on which other "Await" methods are built.
        // Calling this from an Async method returns the continuation to the caller thus
        // explicitly initiates suspension.
        [Intrinsic]
        private static void AsyncSuspend(Continuation continuation) => throw new UnreachableException();

        // An intrinsic that provides access to continuations produced by Async calls.
        // Calling this after an Async method call returns:
        //   * `null` if the call has completed synchronously, or
        //   * a continuation object if the call requires suspension.
        //     In this case the formal result of the call is undefined.
        [Intrinsic]
        private static Continuation? AsyncCallContinuation() => throw new UnreachableException();

        // Indicate that an upcoming await should be done as a "tail await" that does not introduce a new suspension point.
        [Intrinsic]
        private static void TailAwait() => throw new UnreachableException();

        // The JIT folds this to true when inlined into an async caller that owns a continuation
        // (not a tail-await callsite), and false otherwise.
        [Intrinsic]
        private static bool HasCallerContinuation() => false;

        private enum NotifierKind : byte
        {
            None = 0,
            ValueTaskSource,
            ValueTaskSourceCaptureContext,
            ValueTaskSourceTransparent,
            AwaitedTask,
            AwaitedTaskCaptureContext,
            AwaitedTaskTransparent,
            AwaiterContinuation,
            CriticalNotifier,
            TaskContinuation,
            Notifier,
        }

        // This is state used by suspension/resumption machinery and stored in
        // the two places that initiate runtime async chains: either a
        // task-returning thunk, or DispatchContinuations. A pointer to this
        // state is kept in the runtime async TLS. This storage method avoids
        // costly write barriers on the hot path of suspension/resumption.
        [NonVersionable]
        private ref struct RuntimeAsyncStackState
        {
            // The introducer of asynchrony into a chain of awaits, discriminated by NotifierKind.
            public object? Notifier;
            public void* NotifierCallback;
            public int NotifierData;
            public NotifierKind NotifierKind;

            // When we suspend in the leaf, the contexts are captured into these fields.
            public ExecutionContext? LeafExecutionContext;
            public SynchronizationContext? LeafSynchronizationContext;

            public unsafe RuntimeAsyncStackState* Next;
        }

        // Used during suspensions to hold the continuation chain and on what we are waiting.
        // Methods like CreateRuntimeAsyncTask will unlink the state and wrap into a Task.
        [NonVersionable]
        private unsafe struct RuntimeAsyncAwaitState
        {
            public Continuation? SentinelContinuation;
            public RuntimeAsyncTaskContinuation? CachedTaskContinuation;
            public ValueTaskSourceContinuation? CachedValueTaskSourceContinuation;

            // We cache the thread here to avoid unnecessary repeated TLS lookups.
            public Thread? CurrentThread;

            public RuntimeAsyncStackState* StackState;

            public void CaptureContexts()
            {
                // CaptureContext is called from leaf await helpers. We either just started a runtime async chain
                // (from a thunk), or we came from DispatchContinuations (on resumption).
                // Both cases have already initialized CurrentThread.
                Thread? curThread = CurrentThread;
                Debug.Assert(curThread != null);
                Debug.Assert(StackState != null);
                // Here we get the execution context for presenting to the notifier,
                // not for flowing across suspension to potentially another thread.
                // Therefore we do not need to worry about IsFlowSuppressed
                StackState->LeafExecutionContext = curThread._executionContext;
                StackState->LeafSynchronizationContext = curThread._synchronizationContext;
            }

            // At the start of an async chain (task-returning thunk or DispatchContinuations) this function
            // is called
            [NonVersionable]
            public void Push(RuntimeAsyncStackState* stackState)
            {
                stackState->NotifierKind = NotifierKind.None;
                stackState->Next = StackState;
                StackState = stackState;
                CurrentThread ??= Thread.CurrentThread;
            }

            // This function is called at the end of an async chain
            [NonVersionable]
            public void Pop()
            {
                Debug.Assert(CurrentThread != null);
                StackState = StackState->Next;
            }
        }

        private struct AsyncContexts
        {
            private SynchronizationContext? _synchronizationContext;
            private ExecutionContext? _executionContext;

            public AsyncContexts(Thread thread)
            {
                _synchronizationContext = thread._synchronizationContext;
                _executionContext = thread._executionContext;
            }

            public void Pop(Thread thread)
            {
                // The common case is that these have not changed, so avoid the cost of a write barrier if not needed.
                if (_synchronizationContext != thread._synchronizationContext)
                {
                    // Restore changed SynchronizationContext back to previous
                    thread._synchronizationContext = _synchronizationContext;
                }

                ExecutionContext? currentExecutionCtx = thread._executionContext;
                if (_executionContext != currentExecutionCtx)
                {
                    ExecutionContext.RestoreChangedContextToThread(thread, _executionContext, currentExecutionCtx);
                }
            }
        }

        [ThreadStatic]
        private static RuntimeAsyncAwaitState t_runtimeAsyncAwaitState;

        internal static void ReturnTaskContinuation(RuntimeAsyncTaskContinuation continuation)
        {
            t_runtimeAsyncAwaitState.CachedTaskContinuation = continuation;
        }

#if !NATIVEAOT
        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AsyncHelpers_AddContinuationToEx")]
        private static unsafe partial void AddContinuationToExInternal(void* diagnosticIP, ObjectHandleOnStack ex);

        internal static unsafe void AddContinuationToExInternal(void* diagnosticIP, Exception e)
            => AddContinuationToExInternal(diagnosticIP, ObjectHandleOnStack.Create(ref e));
#endif

        private static unsafe Continuation AllocContinuation(Continuation prevContinuation, MethodTable* contMT)
        {
#if NATIVEAOT
            Continuation newContinuation = (Continuation)RuntimeImports.RhNewObject(contMT);
#else
            Continuation newContinuation = (Continuation)RuntimeTypeHandle.AllocNoChecks(contMT);
#endif
            prevContinuation.Next = newContinuation;
            return newContinuation;
        }

#if !NATIVEAOT
        private static unsafe Continuation AllocContinuationMethod(Continuation prevContinuation, MethodTable* contMT, int keepAliveOffset, MethodDesc* method)
        {
            LoaderAllocator loaderAllocator = RuntimeMethodHandle.GetLoaderAllocator(new RuntimeMethodHandleInternal((IntPtr)method));
            Continuation newContinuation = (Continuation)RuntimeTypeHandle.AllocNoChecks(contMT);
            Unsafe.As<byte, object?>(ref Unsafe.Add(ref RuntimeHelpers.GetRawData(newContinuation), keepAliveOffset)) = loaderAllocator;
            prevContinuation.Next = newContinuation;
            return newContinuation;
        }

        private static unsafe Continuation AllocContinuationClass(Continuation prevContinuation, MethodTable* contMT, int keepAliveOffset, MethodTable* methodTable)
        {
            IntPtr loaderAllocatorHandle = methodTable->GetLoaderAllocatorHandle();

            Continuation newContinuation = (Continuation)RuntimeTypeHandle.AllocNoChecks(contMT);
            prevContinuation.Next = newContinuation;
            if (loaderAllocatorHandle != IntPtr.Zero)
            {
                Unsafe.As<byte, object?>(ref Unsafe.Add(ref RuntimeHelpers.GetRawData(newContinuation), keepAliveOffset)) = GCHandle.FromIntPtr(loaderAllocatorHandle).Target;
            }
            return newContinuation;
        }
#endif

        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        private static unsafe void Suspend(Task task, ConfigureAwaitOptions options)
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation? sentinelContinuation = state.SentinelContinuation ??= new Continuation();

            RuntimeAsyncTaskContinuation? taskCont = state.CachedTaskContinuation;
            if (taskCont != null)
            {
                state.CachedTaskContinuation = null;
            }
            else
            {
                taskCont = new RuntimeAsyncTaskContinuation();
            }

            taskCont.Initialize(task);

            if ((options & ConfigureAwaitOptions.ContinueOnCapturedContext) != 0)
            {
                CaptureContinuationContext(ref taskCont.ContinuationContext, ref taskCont.Flags);
            }
            else
            {
                taskCont.Flags |= ContinuationFlags.ContinueOnThreadPool;
            }

            sentinelContinuation.Next = taskCont;
            state.StackState->Notifier = taskCont;
            state.StackState->NotifierKind = NotifierKind.TaskContinuation;

            state.CaptureContexts();
            AsyncSuspend(taskCont);
        }

        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        private static unsafe T Suspend<T>(Task<T> task, ConfigureAwaitOptions options)
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation? sentinelContinuation = state.SentinelContinuation ??= new Continuation();

            RuntimeAsyncTaskContinuation? taskCont = state.CachedTaskContinuation;
            if (taskCont != null)
            {
                state.CachedTaskContinuation = null;
            }
            else
            {
                taskCont = new RuntimeAsyncTaskContinuation();
            }

            taskCont.Initialize<T>(task);

            if ((options & ConfigureAwaitOptions.ContinueOnCapturedContext) != 0)
            {
                CaptureContinuationContext(ref taskCont.ContinuationContext, ref taskCont.Flags);
            }
            else
            {
                taskCont.Flags |= ContinuationFlags.ContinueOnThreadPool;
            }

            sentinelContinuation.Next = taskCont;
            state.StackState->Notifier = taskCont;
            state.StackState->NotifierKind = NotifierKind.TaskContinuation;

            state.CaptureContexts();
            AsyncSuspend(taskCont);
            return default!;
        }

        private static ValueTaskSourceContinuation RentValueTaskSourceContinuation(ref RuntimeAsyncAwaitState state)
        {
            ValueTaskSourceContinuation? vtsCont = state.CachedValueTaskSourceContinuation;
            if (vtsCont is not null)
            {
                state.CachedValueTaskSourceContinuation = null;
                return vtsCont;
            }

            return new ValueTaskSourceContinuation();
        }

        private static unsafe void SetValueTaskSourceSuspensionState(
            ref RuntimeAsyncAwaitState state,
            object source,
            short token,
            NotifierKind kind,
            delegate*<object, Action<object?>, object?, short, ValueTaskSourceOnCompletedFlags, void> onCompleted)
        {
            RuntimeAsyncStackState* stackState = state.StackState;
            stackState->Notifier = source;
            stackState->NotifierCallback = onCompleted;
            stackState->NotifierData = token;
            stackState->NotifierKind = kind;
            state.CaptureContexts();
        }

        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        private static unsafe void TransparentSuspend(IValueTaskSource source, short token)
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation sentinelContinuation = state.SentinelContinuation ??= new Continuation();
            ValueTaskSourceContinuation vtsCont = RentValueTaskSourceContinuation(ref state);
            vtsCont.Initialize(source, token);
            sentinelContinuation.Next = vtsCont;
            SetValueTaskSourceSuspensionState(ref state, source, token, NotifierKind.ValueTaskSourceTransparent, &ValueTaskSourceContinuation.OnCompleted);
            AsyncSuspend(vtsCont);
        }

        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        private static unsafe void Suspend(IValueTaskSource source, short token, bool continueOnCapturedContext)
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation sentinelContinuation = state.SentinelContinuation ??= new Continuation();
            ValueTaskSourceContinuation vtsCont = RentValueTaskSourceContinuation(ref state);
            vtsCont.Initialize(source, token);
            sentinelContinuation.Next = vtsCont;
            NotifierKind kind = continueOnCapturedContext ? NotifierKind.ValueTaskSourceCaptureContext : NotifierKind.ValueTaskSource;
            SetValueTaskSourceSuspensionState(ref state, source, token, kind, &ValueTaskSourceContinuation.OnCompleted);
            AsyncSuspend(vtsCont);
        }

        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        private static unsafe T TransparentSuspend<T>(IValueTaskSource<T> source, short token)
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation sentinelContinuation = state.SentinelContinuation ??= new Continuation();
            ValueTaskSourceContinuation vtsCont = RentValueTaskSourceContinuation(ref state);
            vtsCont.Initialize<T>(source, token);
            sentinelContinuation.Next = vtsCont;
            SetValueTaskSourceSuspensionState(ref state, source, token, NotifierKind.ValueTaskSourceTransparent, &ValueTaskSourceContinuation.OnCompleted<T>);
            AsyncSuspend(vtsCont);
            return default!;
        }

        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        private static unsafe T Suspend<T>(IValueTaskSource<T> source, short token, bool continueOnCapturedContext)
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation sentinelContinuation = state.SentinelContinuation ??= new Continuation();
            ValueTaskSourceContinuation vtsCont = RentValueTaskSourceContinuation(ref state);
            vtsCont.Initialize<T>(source, token);
            sentinelContinuation.Next = vtsCont;
            NotifierKind kind = continueOnCapturedContext ? NotifierKind.ValueTaskSourceCaptureContext : NotifierKind.ValueTaskSource;
            SetValueTaskSourceSuspensionState(ref state, source, token, kind, &ValueTaskSourceContinuation.OnCompleted<T>);
            AsyncSuspend(vtsCont);
            return default!;
        }

        /// <summary>
        /// Used by internal thunks that implement awaiting on Task.
        /// </summary>
        /// <param name="task">Task whose completion we are awaiting.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        private static unsafe void TransparentSuspend(Task task)
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation? sentinelContinuation = state.SentinelContinuation ??= new Continuation();

            RuntimeAsyncTaskContinuation? taskCont = state.CachedTaskContinuation;
            if (taskCont != null)
            {
                state.CachedTaskContinuation = null;
            }
            else
            {
                taskCont = new RuntimeAsyncTaskContinuation();
            }

            taskCont.Initialize(task);

            sentinelContinuation.Next = taskCont;
            state.StackState->Notifier = taskCont;
            state.StackState->NotifierKind = NotifierKind.TaskContinuation;

            state.CaptureContexts();
            AsyncSuspend(taskCont);
        }

        /// <summary>
        /// Used by internal thunks that implement awaiting on Task.
        /// </summary>
        /// <param name="task">Task whose completion we are awaiting.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        private static unsafe T TransparentSuspend<T>(Task<T> task)
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation? sentinelContinuation = state.SentinelContinuation ??= new Continuation();

            RuntimeAsyncTaskContinuation? taskCont = state.CachedTaskContinuation;
            if (taskCont != null)
            {
                state.CachedTaskContinuation = null;
            }
            else
            {
                taskCont = new RuntimeAsyncTaskContinuation();
            }

            taskCont.Initialize<T>(task);

            sentinelContinuation.Next = taskCont;
            state.StackState->Notifier = taskCont;
            state.StackState->NotifierKind = NotifierKind.TaskContinuation;

            state.CaptureContexts();
            AsyncSuspend(taskCont);
            return default!;
        }

        private static unsafe Continuation SetValueTaskSuspensionState(
            ref RuntimeAsyncAwaitState state,
            object obj,
            short token,
            NotifierKind kind,
            delegate*<object, Action<object?>, object?, short, ValueTaskSourceOnCompletedFlags, void> onCompleted)
        {
            Continuation sentinelContinuation = state.SentinelContinuation ??= new Continuation();
            if (kind >= NotifierKind.AwaitedTask)
            {
                Debug.Assert(obj is Task);
                Debug.Assert(kind <= NotifierKind.AwaitedTaskTransparent);
                RuntimeAsyncStackState* stackState = state.StackState;
                stackState->Notifier = obj;
                stackState->NotifierKind = kind;
                state.CaptureContexts();
            }
            else
            {
                Debug.Assert(kind is >= NotifierKind.ValueTaskSource and <= NotifierKind.ValueTaskSourceTransparent);
                SetValueTaskSourceSuspensionState(ref state, obj, token, kind, onCompleted);
            }

            return sentinelContinuation;
        }

        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        [StackTraceHidden]
        private static unsafe void SuspendTask(Task task, NotifierKind kind)
        {
            Debug.Assert(kind is >= NotifierKind.AwaitedTask and <= NotifierKind.AwaitedTaskTransparent);
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation sentinelContinuation = state.SentinelContinuation ??= new Continuation();
            RuntimeAsyncStackState* stackState = state.StackState;
            stackState->Notifier = task;
            stackState->NotifierKind = kind;
            state.CaptureContexts();
            AsyncSuspend(sentinelContinuation);
        }

        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        [StackTraceHidden]
        private static unsafe void SuspendValueTask(object obj, short token, NotifierKind kind)
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            AsyncSuspend(SetValueTaskSuspensionState(ref state, obj, token, kind, &ValueTaskSourceContinuation.OnCompleted));
        }

        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        [StackTraceHidden]
        private static unsafe void SuspendValueTask<T>(object obj, short token, NotifierKind kind)
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            AsyncSuspend(SetValueTaskSuspensionState(ref state, obj, token, kind, &ValueTaskSourceContinuation.OnCompleted<T>));
        }

        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        private static void AwaitTask(Task task, ConfigureAwaitOptions options, bool transparent)
        {
            if (!task.IsCompleted)
            {
                if (HasCallerContinuation())
                {
                    NotifierKind kind = transparent
                        ? NotifierKind.AwaitedTaskTransparent
                        : ((options & ConfigureAwaitOptions.ContinueOnCapturedContext) != 0 ? NotifierKind.AwaitedTaskCaptureContext : NotifierKind.AwaitedTask);
                    SuspendTask(task, kind);
                }
                else if (transparent)
                {
                    TailAwait();
                    TransparentSuspend(task);
                    return;
                }
                else
                {
                    TailAwait();
                    Suspend(task, options);
                    return;
                }
            }

            TaskAwaiter.ValidateEnd(task);
        }

        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        private static T AwaitTask<T>(Task<T> task, ConfigureAwaitOptions options, bool transparent)
        {
            if (((options & ConfigureAwaitOptions.ForceYielding) != 0) || !task.IsCompleted)
            {
                if (HasCallerContinuation())
                {
                    NotifierKind kind = transparent
                        ? NotifierKind.AwaitedTaskTransparent
                        : ((options & ConfigureAwaitOptions.ContinueOnCapturedContext) != 0 ? NotifierKind.AwaitedTaskCaptureContext : NotifierKind.AwaitedTask);
                    SuspendTask(task, kind);
                }
                else if (transparent)
                {
                    TailAwait();
                    return TransparentSuspend(task);
                }
                else
                {
                    TailAwait();
                    return Suspend(task, options);
                }
            }

            TaskAwaiter.ValidateEnd(task);
            return task.ResultOnSuccess;
        }

        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        private static void AwaitValueTask(ValueTask task, bool continueOnCapturedContext, bool transparent)
        {
            object? obj = task._obj;
            if (obj is null)
            {
                return;
            }

            short token = task._token;
            bool isTask;
            bool isPending;
            if (obj is Task t)
            {
                isTask = true;
                isPending = !t.IsCompleted;
            }
            else
            {
                Debug.Assert(obj is IValueTaskSource);
                isTask = false;
                isPending = Unsafe.As<object, IValueTaskSource>(ref obj).GetStatus(token) == ValueTaskSourceStatus.Pending;
            }

            if (isPending)
            {
                if (HasCallerContinuation())
                {
                    NotifierKind kind = isTask
                        ? (transparent ? NotifierKind.AwaitedTaskTransparent : (continueOnCapturedContext ? NotifierKind.AwaitedTaskCaptureContext : NotifierKind.AwaitedTask))
                        : (transparent ? NotifierKind.ValueTaskSourceTransparent : (continueOnCapturedContext ? NotifierKind.ValueTaskSourceCaptureContext : NotifierKind.ValueTaskSource));
                    SuspendValueTask(obj, token, kind);
                }
                else if (isTask)
                {
                    if (transparent)
                    {
                        TailAwait();
                        TransparentSuspend(Unsafe.As<Task>(obj));
                        return;
                    }

                    TailAwait();
                    Suspend(Unsafe.As<Task>(obj), continueOnCapturedContext ? ConfigureAwaitOptions.ContinueOnCapturedContext : ConfigureAwaitOptions.None);
                    return;
                }
                else
                {
                    if (transparent)
                    {
                        TailAwait();
                        TransparentSuspend(Unsafe.As<object, IValueTaskSource>(ref obj), token);
                        return;
                    }

                    TailAwait();
                    Suspend(Unsafe.As<object, IValueTaskSource>(ref obj), token, continueOnCapturedContext);
                    return;
                }
            }

            if (isTask)
            {
                TaskAwaiter.ValidateEnd(Unsafe.As<Task>(obj));
                return;
            }

            Unsafe.As<object, IValueTaskSource>(ref obj).GetResult(token);
        }

        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        private static T AwaitValueTask<T>(ValueTask<T> task, bool continueOnCapturedContext, bool transparent)
        {
            object? obj = task._obj;
            if (obj is null)
            {
                return task._result!;
            }

            short token = task._token;
            bool isTask;
            bool isPending;
            if (obj is Task<T> t)
            {
                isTask = true;
                isPending = !t.IsCompleted;
            }
            else
            {
                Debug.Assert(obj is IValueTaskSource<T>);
                isTask = false;
                isPending = Unsafe.As<object, IValueTaskSource<T>>(ref obj).GetStatus(token) == ValueTaskSourceStatus.Pending;
            }

            if (isPending)
            {
                if (HasCallerContinuation())
                {
                    NotifierKind kind = isTask
                        ? (transparent ? NotifierKind.AwaitedTaskTransparent : (continueOnCapturedContext ? NotifierKind.AwaitedTaskCaptureContext : NotifierKind.AwaitedTask))
                        : (transparent ? NotifierKind.ValueTaskSourceTransparent : (continueOnCapturedContext ? NotifierKind.ValueTaskSourceCaptureContext : NotifierKind.ValueTaskSource));
                    SuspendValueTask<T>(obj, token, kind);
                }
                else if (isTask)
                {
                    if (transparent)
                    {
                        TailAwait();
                        return TransparentSuspend(Unsafe.As<Task<T>>(obj));
                    }

                    TailAwait();
                    return Suspend(Unsafe.As<Task<T>>(obj), continueOnCapturedContext ? ConfigureAwaitOptions.ContinueOnCapturedContext : ConfigureAwaitOptions.None);
                }
                else
                {
                    if (transparent)
                    {
                        TailAwait();
                        return TransparentSuspend(Unsafe.As<object, IValueTaskSource<T>>(ref obj), token);
                    }

                    TailAwait();
                    return Suspend(Unsafe.As<object, IValueTaskSource<T>>(ref obj), token, continueOnCapturedContext);
                }
            }

            if (isTask)
            {
                Task<T> completedTask = Unsafe.As<Task<T>>(obj);
                TaskAwaiter.ValidateEnd(completedTask);
                return completedTask.ResultOnSuccess;
            }

            return Unsafe.As<object, IValueTaskSource<T>>(ref obj).GetResult(token);
        }

        // The next four overloads 'TransparentAwait' are called by the JIT in
        // async versions of task-returning methods to await the task that
        // would normally be returned.
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        private static void TransparentAwait(Task task)
        {
            TailAwait();
            AwaitTask(task, ConfigureAwaitOptions.None, transparent: true);
        }

        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        private static void TransparentAwait(ValueTask task)
        {
            TailAwait();
            AwaitValueTask(task, continueOnCapturedContext: false, transparent: true);
        }

        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        private static T TransparentAwait<T>(Task<T> task)
        {
            TailAwait();
            return AwaitTask(task, ConfigureAwaitOptions.None, transparent: true);
        }

        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        private static T TransparentAwait<T>(ValueTask<T> task)
        {
            TailAwait();
            return AwaitValueTask(task, continueOnCapturedContext: false, transparent: true);
        }

        // Represents execution of a chain of suspended and resuming runtime
        // async functions.
        private sealed class RuntimeAsyncTask<T> : Task<T>
        {
            public RuntimeAsyncTask()
            {
                // We use the base Task's state object field to store the Continuation while posting the task around.
                // Ensure that state object isn't published out for others to see.
                Debug.Assert((m_stateFlags & (int)InternalTaskOptions.PromiseTask) != 0, "Expected state flags to already be configured.");
                Debug.Assert(m_stateObject is null, "Expected to be able to use the state object field for Continuation.");
                m_action = DispatchContinuations;
                m_stateFlags |= (int)InternalTaskOptions.HiddenState;
            }

            internal override void ExecuteDirectly(Thread? threadPoolThread)
            {
                DispatchContinuations();
            }

            private Action GetContinuationAction()
            {
                object? action = m_action;
                Debug.Assert(action is Action);
                return Unsafe.As<Action>(action);
            }

            private Continuation MoveContinuationState()
            {
                object? stateObject = m_stateObject;
                Debug.Assert(stateObject is Continuation);
                m_stateObject = null;
                return Unsafe.As<Continuation>(stateObject);
            }

            private void SetContinuationState(Continuation value)
            {
                Debug.Assert(m_stateObject == null);
                m_stateObject = value;
            }

            internal unsafe bool HandleSuspended(ref RuntimeAsyncAwaitState state)
            {
                Continuation sentinelContinuation = state.SentinelContinuation!;
                Continuation headContinuation = sentinelContinuation.Next!;
                sentinelContinuation.Next = null;

                return HandleSuspended(ref state, headContinuation);
            }

            private unsafe bool HandleSuspended(ref RuntimeAsyncAwaitState state, Continuation headContinuation)
            {
                Thread? currentThread = state.CurrentThread;
                Debug.Assert(currentThread != null);

                RuntimeAsyncStackState* stackState = state.StackState;
                ExecutionContext? suspendingExecutionContext = stackState->LeafExecutionContext;
                SynchronizationContext? suspendingSyncContext = stackState->LeafSynchronizationContext;
                if (suspendingExecutionContext != currentThread._executionContext)
                {
                    currentThread._executionContext = suspendingExecutionContext;
                }

                if (suspendingSyncContext != currentThread._synchronizationContext)
                {
                    currentThread._synchronizationContext = suspendingSyncContext;
                }

                SetContinuationState(headContinuation);

                try
                {
                    switch (stackState->NotifierKind)
                    {
                        case NotifierKind.ValueTaskSource:
                            InvokeValueTaskSourceOnCompleted(stackState, ValueTaskSourceOnCompletedFlags.None);
                            break;

                        case NotifierKind.ValueTaskSourceCaptureContext:
                            InvokeValueTaskSourceOnCompleted(
                                stackState,
                                HasNonDefaultSchedulingContext(suspendingSyncContext)
                                    ? ValueTaskSourceOnCompletedFlags.UseSchedulingContext
                                    : ValueTaskSourceOnCompletedFlags.None);
                            break;

                        case NotifierKind.ValueTaskSourceTransparent:
                            InvokeValueTaskSourceOnCompleted(stackState, GetTransparentValueTaskSourceFlags(headContinuation));
                            break;

                        case NotifierKind.AwaitedTask:
                            RegisterAwaitedTask(ref state, Unsafe.As<Task>(stackState->Notifier!), continuationContext: null, ContinuationFlags.ContinueOnThreadPool);
                            break;

                        case NotifierKind.AwaitedTaskCaptureContext:
                        {
                            Task awaitedTask = Unsafe.As<Task>(stackState->Notifier!);
                            if (suspendingSyncContext is not null && suspendingSyncContext.GetType() != typeof(SynchronizationContext))
                            {
                                RegisterAwaitedTask(ref state, awaitedTask, suspendingSyncContext, ContinuationFlags.ContinueOnCapturedSynchronizationContext);
                            }
                            else if (TaskScheduler.InternalCurrent is { } scheduler && scheduler != TaskScheduler.Default)
                            {
                                RegisterAwaitedTask(ref state, awaitedTask, scheduler, ContinuationFlags.ContinueOnCapturedTaskScheduler);
                            }
                            else
                            {
                                RegisterAwaitedTask(ref state, awaitedTask, continuationContext: null, ContinuationFlags.ContinueOnThreadPool);
                            }
                            break;
                        }

                        case NotifierKind.AwaitedTaskTransparent:
                        {
                            Task awaitedTask = Unsafe.As<Task>(stackState->Notifier!);
                            TryTakeTransparentTaskContext(headContinuation, transferContinueOnThreadPool: true, out object? continuationContext, out ContinuationFlags contextFlags);
                            RegisterAwaitedTask(ref state, awaitedTask, continuationContext, contextFlags);
                            break;
                        }

                        case NotifierKind.AwaiterContinuation:
                            // The awaiter is stored in the continuation for the caller of
                            // AwaitAwaiterInContinuation or UnsafeAwaitAwaiterInContinuation.
                            Debug.Assert((headContinuation.Flags & ContinuationFlags.AllContinuationFlags) == 0);
                            ((delegate*<Continuation, int, Action, void>)stackState->NotifierCallback)(
                                headContinuation, stackState->NotifierData, GetContinuationAction());
                            break;

                        case NotifierKind.CriticalNotifier:
                            // Result of async call to AwaitAwaiter or UnsafeAwaitAwaiter.
                            // These never have special continuation context handling.
                            Debug.Assert((headContinuation.Flags & ContinuationFlags.AllContinuationFlags) == 0);
                            Unsafe.As<ICriticalNotifyCompletion>(stackState->Notifier!).UnsafeOnCompleted(GetContinuationAction());
                            break;

                        case NotifierKind.TaskContinuation:
                        {
                            RuntimeAsyncTaskContinuation taskCont = Unsafe.As<RuntimeAsyncTaskContinuation>(stackState->Notifier!);
                            Debug.Assert(headContinuation == taskCont);
                            Debug.Assert(taskCont.Task is not null);

                            // If the head continuation is transparent then proactively move to the continuation context of the upcoming user context.
                            // This is an optimization to avoid unnecessary thread hopping and also maintains behavior parity with async1.
                            if ((taskCont.Flags & ContinuationFlags.AllContinuationFlags) == 0 &&
                                TryTakeTransparentTaskContext(taskCont.Next, transferContinueOnThreadPool: false, out object? continuationContext, out ContinuationFlags contextFlags))
                            {
                                taskCont.ContinuationContext = continuationContext;
                                taskCont.Flags |= contextFlags;
                            }

                            taskCont.RuntimeAsyncTask = this;
                            if (!taskCont.Task.AddTaskContinuation(taskCont, addBeforeOthers: false))
                            {
                                taskCont.Execute(canInline: false);
                            }
                            break;
                        }

                        default:
                            Debug.Assert(stackState->NotifierKind == NotifierKind.Notifier);
                            Debug.Assert((headContinuation.Flags & ContinuationFlags.AllContinuationFlags) == 0);
                            Unsafe.As<INotifyCompletion>(stackState->Notifier!).OnCompleted(GetContinuationAction());
                            break;
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    Task.ThrowAsync(ex, targetContext: null);
                }

                return false;
            }

            private static ValueTaskSourceOnCompletedFlags GetTransparentValueTaskSourceFlags(Continuation start)
            {
                // The awaiter must inform the ValueTaskSource on whether the continuation
                // wants to run on a context, although the source may decide to ignore the suggestion.
                // Since the behavior of the source takes precedence, we clear the context flags of
                // the awaiting continuation (so it will run transparently on what the source decides)
                // and then tell the source if the awaiting frame prefers to continue on a context.
                Continuation contWithContinueFlags = start;
                while ((contWithContinueFlags.Flags & (ContinuationFlags.AllContinuationFlags | ContinuationFlags.ValueTaskAdaptedToTask)) == 0 &&
                       contWithContinueFlags.Next is not null)
                {
                    contWithContinueFlags = contWithContinueFlags.Next;
                }

                const ContinuationFlags ContinueOnContextFlags =
                    ContinuationFlags.ContinueOnCapturedSynchronizationContext |
                    ContinuationFlags.ContinueOnCapturedTaskScheduler;

                ValueTaskSourceOnCompletedFlags configFlags = (contWithContinueFlags.Flags & ContinueOnContextFlags) != 0
                    ? ValueTaskSourceOnCompletedFlags.UseSchedulingContext
                    : ValueTaskSourceOnCompletedFlags.None;

                contWithContinueFlags.Flags &= ~ContinuationFlags.AllContinuationFlags;
                return configFlags;
            }

            private static bool TryTakeTransparentTaskContext(
                Continuation? start,
                bool transferContinueOnThreadPool,
                out object? continuationContext,
                out ContinuationFlags contextFlags)
            {
                const ContinuationFlags CapturedContextFlags =
                    ContinuationFlags.ContinueOnCapturedSynchronizationContext |
                    ContinuationFlags.ContinueOnCapturedTaskScheduler;

                Continuation? awaiter = start;
                while (awaiter is not null && (awaiter.Flags & ContinuationFlags.AllContinuationFlags) == 0)
                {
                    awaiter = awaiter.Next;
                }

                if (awaiter is not null && (awaiter.Flags & CapturedContextFlags) != 0)
                {
                    continuationContext = awaiter.GetContinuationContext();
                    contextFlags = awaiter.Flags & CapturedContextFlags;
                    awaiter.Flags &= ~CapturedContextFlags;
                    return true;
                }

                continuationContext = null;
                if (transferContinueOnThreadPool && awaiter is not null && (awaiter.Flags & ContinuationFlags.ContinueOnThreadPool) != 0)
                {
                    awaiter.Flags &= ~ContinuationFlags.ContinueOnThreadPool;
                    contextFlags = ContinuationFlags.ContinueOnThreadPool;
                    return true;
                }

                contextFlags = 0;
                return false;
            }

            private unsafe void InvokeValueTaskSourceOnCompleted(RuntimeAsyncStackState* stackState, ValueTaskSourceOnCompletedFlags configFlags)
            {
                ((delegate*<object, Action<object?>, object?, short, ValueTaskSourceOnCompletedFlags, void>)stackState->NotifierCallback)(
                    stackState->Notifier!,
                    ThreadPool.s_dispatchRuntimeAsyncContinuationsCallback,
                    this,
                    (short)stackState->NotifierData,
                    configFlags);
            }

            private void RegisterAwaitedTask(
                ref RuntimeAsyncAwaitState state,
                Task awaitedTask,
                object? continuationContext,
                ContinuationFlags contextFlags)
            {
                RuntimeAsyncTaskContinuation? taskCont = state.CachedTaskContinuation;
                if (taskCont is not null)
                {
                    state.CachedTaskContinuation = null;
                }
                else
                {
                    taskCont = new RuntimeAsyncTaskContinuation();
                }

                Debug.Assert(taskCont.Task is null);
                Debug.Assert((taskCont.Flags & ContinuationFlags.AllContinuationFlags) == 0);
                taskCont.RuntimeAsyncTask = this;
                taskCont.ContinuationContext = continuationContext;
                taskCont.Flags |= contextFlags;

                if (!awaitedTask.AddTaskContinuation(taskCont, addBeforeOthers: false))
                {
                    taskCont.Execute(canInline: false);
                }
            }

            internal unsafe void InstrumentedHandleSuspended(AsyncInstrumentation.Flags flags, ref RuntimeAsyncAwaitState state)
            {
                if (AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                {
                    Continuation sentinelContinuation = state.SentinelContinuation!;
                    Continuation headContinuation = sentinelContinuation.Next!;
                    sentinelContinuation.Next = null;

                    Task? awaitedTask = state.StackState->NotifierKind is >= NotifierKind.AwaitedTask and <= NotifierKind.AwaitedTaskTransparent
                        ? Unsafe.As<Task>(state.StackState->Notifier)
                        : null;
                    AsyncDebugger.HandleSuspended(this, headContinuation, awaitedTask);

                    if (!HandleSuspended(ref state, headContinuation))
                    {
                        AsyncDebugger.HandleSuspendedFailed(this, headContinuation);
                    }

                    return;
                }

                HandleSuspended(ref state);
            }

#pragma warning disable CA1822 // Mark members as static
            [MethodImpl(MethodImplOptions.NoOptimization)]
            public void NotifyDebuggerOfRuntimeAsyncState()
            {
            }
#pragma warning restore CA1822

            [StackTraceHidden]
            // Diagnostic tooling depends on this name when classifying async callstack frames.
            // NOTE, any changes done to this method need to be replicated in InstrumentedDispatchContinuations as well.
            private unsafe void DispatchContinuations()
            {
                if (AsyncInstrumentation.IsActive && AsyncInstrumentation.LoadFlags(out AsyncInstrumentation.Flags flags))
                {
                    if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags) || AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                    {
                        InstrumentedDispatchContinuations(flags);
                        return;
                    }
                }

                // Intentionally skip initialization for this state; the Push
                // call below will initialize non-GC refs, and GC refs will be
                // zeroed by prolog.
                RuntimeAsyncStackState stackState;

                ref RuntimeAsyncAwaitState awaitState = ref t_runtimeAsyncAwaitState;
                awaitState.Push(&stackState);

                AsyncContexts contexts = new AsyncContexts(awaitState.CurrentThread!);

                ref AsyncDispatcherInfo* refDispatcherInfo = ref AsyncDispatcherInfo.t_current;

                AsyncDispatcherInfo asyncDispatcherInfo;
                asyncDispatcherInfo.Next = refDispatcherInfo;
                asyncDispatcherInfo.NextContinuation = MoveContinuationState();
                asyncDispatcherInfo.CurrentTask = this;
                refDispatcherInfo = &asyncDispatcherInfo;

                while (true)
                {
                    Debug.Assert(asyncDispatcherInfo.NextContinuation != null);
                    try
                    {
                        Continuation curContinuation = asyncDispatcherInfo.NextContinuation;
                        Continuation? nextContinuation = curContinuation.Next;
                        asyncDispatcherInfo.NextContinuation = nextContinuation;

                        Debug.Assert(awaitState.CurrentThread != null);
                        if (curContinuation.TryGetExecutionContext(out ExecutionContext? execContext))
                        {
                            RestoreExecutionContext(awaitState.CurrentThread, execContext);
                        }

                        ref byte resultLoc = ref nextContinuation != null ? ref nextContinuation.GetResultStorageOrNull() : ref GetResultStorage();

                        Continuation? newContinuation = curContinuation.ResumeInfo->Resume(curContinuation, ref resultLoc);

                        if (newContinuation != null)
                        {
                            newContinuation.Next = nextContinuation;
                            HandleSuspended(ref awaitState);

                            contexts.Pop(awaitState.CurrentThread!);
                            awaitState.Pop();
                            refDispatcherInfo = asyncDispatcherInfo.Next;
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        uint unwindedFrames = 1; // Count current frame.
                        Continuation? handlerContinuation = UnwindToPossibleHandler(asyncDispatcherInfo.NextContinuation, ex, ref unwindedFrames);
                        if (handlerContinuation == null)
                        {
                            // Tail of AsyncTaskMethodBuilderT.SetException
                            bool successfullySet = ex is OperationCanceledException oce ?
                                TrySetCanceled(oce.CancellationToken, oce) :
                                TrySetException(ex);

                            contexts.Pop(awaitState.CurrentThread!);
                            awaitState.Pop();
                            refDispatcherInfo = asyncDispatcherInfo.Next;

                            if (!successfullySet)
                            {
                                ThrowHelper.ThrowInvalidOperationException(ExceptionResource.TaskT_TransitionToFinal_AlreadyCompleted);
                            }

                            return;
                        }

                        handlerContinuation.SetException(ex);
                        asyncDispatcherInfo.NextContinuation = handlerContinuation;
                    }

                    if (asyncDispatcherInfo.NextContinuation == null)
                    {
                        bool successfullySet = TrySetResult(m_result);

                        contexts.Pop(awaitState.CurrentThread!);
                        awaitState.Pop();
                        refDispatcherInfo = asyncDispatcherInfo.Next;

                        if (!successfullySet)
                        {
                            ThrowHelper.ThrowInvalidOperationException(ExceptionResource.TaskT_TransitionToFinal_AlreadyCompleted);
                        }

                        return;
                    }

                    if (QueueContinuationFollowUpActionIfNecessary(asyncDispatcherInfo.NextContinuation))
                    {
                        contexts.Pop(awaitState.CurrentThread!);
                        awaitState.Pop();
                        refDispatcherInfo = asyncDispatcherInfo.Next;
                        return;
                    }

                    if (AsyncInstrumentation.IsActive && AsyncInstrumentation.LoadFlags(out flags))
                    {
                        if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags) || AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                        {
                            SetContinuationState(asyncDispatcherInfo.NextContinuation);

                            contexts.Pop(awaitState.CurrentThread!);
                            awaitState.Pop();
                            refDispatcherInfo = asyncDispatcherInfo.Next;

                            InstrumentedDispatchContinuations(flags);
                            return;
                        }
                    }
                }
            }

            [StackTraceHidden]
            // Diagnostic tooling depends on this name when classifying async callstack frames.
            private unsafe void InstrumentedDispatchContinuations(AsyncInstrumentation.Flags flags)
            {
                // Intentionally skip initialization for this state; the Push
                // call below will initialize non-GC refs, and GC refs will be
                // zeroed by prolog.
                RuntimeAsyncStackState stackState;

                ref RuntimeAsyncAwaitState awaitState = ref t_runtimeAsyncAwaitState;
                awaitState.Push(&stackState);

                AsyncContexts contexts = new AsyncContexts(awaitState.CurrentThread!);

                ref AsyncDispatcherInfo* refDispatcherInfo = ref AsyncDispatcherInfo.t_current;

                AsyncDispatcherInfo asyncDispatcherInfo;
                asyncDispatcherInfo.Next = refDispatcherInfo;
                asyncDispatcherInfo.NextContinuation = MoveContinuationState();
                refDispatcherInfo = &asyncDispatcherInfo;

                RuntimeAsyncInstrumentationHelpers.ResumeRuntimeAsyncContext(this, ref asyncDispatcherInfo, flags, asyncDispatcherInfo.NextContinuation);

                while (true)
                {
                    Debug.Assert(asyncDispatcherInfo.NextContinuation != null);
                    Continuation curContinuation = asyncDispatcherInfo.NextContinuation;
                    try
                    {
                        Continuation? nextContinuation = curContinuation.Next;
                        asyncDispatcherInfo.NextContinuation = nextContinuation;

                        RuntimeAsyncInstrumentationHelpers.SyncPointCheck(ref asyncDispatcherInfo, flags, curContinuation);

                        Debug.Assert(awaitState.CurrentThread != null);
                        if (curContinuation.TryGetExecutionContext(out ExecutionContext? execContext))
                        {
                            RestoreExecutionContext(awaitState.CurrentThread, execContext);
                        }

                        ref byte resultLoc = ref nextContinuation != null ? ref nextContinuation.GetResultStorageOrNull() : ref GetResultStorage();

                        RuntimeAsyncInstrumentationHelpers.ResumeRuntimeAsyncMethod(ref asyncDispatcherInfo, flags, curContinuation);
                        Continuation? newContinuation = RuntimeAsyncInstrumentationHelpers.ResumeContinuation(ref asyncDispatcherInfo, flags, curContinuation, ref resultLoc);

                        if (newContinuation != null)
                        {
                            newContinuation.Next = nextContinuation;

                            RuntimeAsyncInstrumentationHelpers.AwaitSuspendedRuntimeAsyncContext(ref asyncDispatcherInfo, flags, curContinuation, newContinuation, awaitState.SentinelContinuation!.Next);
                            InstrumentedHandleSuspended(flags, ref awaitState);

                            contexts.Pop(awaitState.CurrentThread!);
                            awaitState.Pop();
                            refDispatcherInfo = asyncDispatcherInfo.Next;
                            return;
                        }

                        RuntimeAsyncInstrumentationHelpers.CompleteRuntimeAsyncMethod(ref asyncDispatcherInfo, flags, curContinuation);
                    }
                    catch (Exception ex)
                    {
                        uint unwindedFrames = 1; // Count current frame.
                        Continuation? handlerContinuation = UnwindToPossibleHandler(asyncDispatcherInfo.NextContinuation, ex, ref unwindedFrames);
                        if (handlerContinuation == null)
                        {
                            RuntimeAsyncInstrumentationHelpers.UnwindRuntimeAsyncMethodUnhandledException(ref asyncDispatcherInfo, flags, ex, curContinuation, unwindedFrames);

                            // Tail of AsyncTaskMethodBuilderT.SetException
                            bool successfullySet = ex is OperationCanceledException oce ?
                                TrySetCanceled(oce.CancellationToken, oce) :
                                TrySetException(ex);

                            contexts.Pop(awaitState.CurrentThread!);
                            awaitState.Pop();
                            refDispatcherInfo = asyncDispatcherInfo.Next;

                            if (!successfullySet)
                            {
                                ThrowHelper.ThrowInvalidOperationException(ExceptionResource.TaskT_TransitionToFinal_AlreadyCompleted);
                            }

                            return;
                        }

                        RuntimeAsyncInstrumentationHelpers.UnwindRuntimeAsyncMethodHandledException(ref asyncDispatcherInfo, flags, curContinuation, unwindedFrames);

                        handlerContinuation.SetException(ex);
                        asyncDispatcherInfo.NextContinuation = handlerContinuation;
                    }

                    if (asyncDispatcherInfo.NextContinuation == null)
                    {
                        RuntimeAsyncInstrumentationHelpers.CompleteRuntimeAsyncContext(ref asyncDispatcherInfo, flags);

                        bool successfullySet = TrySetResult(m_result);

                        contexts.Pop(awaitState.CurrentThread!);
                        awaitState.Pop();
                        refDispatcherInfo = asyncDispatcherInfo.Next;

                        if (!successfullySet)
                        {
                            ThrowHelper.ThrowInvalidOperationException(ExceptionResource.TaskT_TransitionToFinal_AlreadyCompleted);
                        }

                        return;
                    }

                    if (QueueContinuationFollowUpActionIfNecessary(asyncDispatcherInfo.NextContinuation))
                    {
                        RuntimeAsyncInstrumentationHelpers.QueueSuspendedRuntimeAsyncContext(ref asyncDispatcherInfo, flags, asyncDispatcherInfo.NextContinuation);

                        contexts.Pop(awaitState.CurrentThread!);
                        awaitState.Pop();
                        refDispatcherInfo = asyncDispatcherInfo.Next;
                        return;
                    }

                    flags = AsyncInstrumentation.LoadFlags();
                }
            }

            private ref byte GetResultStorage() => ref Unsafe.As<T?, byte>(ref m_result);

            private static unsafe Continuation? UnwindToPossibleHandler(Continuation? continuation, Exception ex, ref uint unwindedFrames)
            {
                while (true)
                {
                    if (continuation != null && continuation.ResumeInfo != null && continuation.ResumeInfo->DiagnosticIP != null)
                    {
#if !NATIVEAOT
                        AddContinuationToExInternal(continuation.ResumeInfo->DiagnosticIP, ex);
#else
                        IntPtr ip = (IntPtr)continuation.ResumeInfo->DiagnosticIP;
                        System.Exception.AppendExceptionStackFrame(ex, ip, 0);
#endif
                    }
                    if (continuation == null || continuation.HasException())
                        return continuation;

                    continuation = continuation.Next;
                    unwindedFrames++;
                }
            }

            private bool QueueContinuationFollowUpActionIfNecessary(Continuation continuation)
            {
                if ((continuation.Flags & ContinuationFlags.ContinueOnThreadPool) != 0)
                {
                    SynchronizationContext? ctx = Thread.CurrentThreadAssumedInitialized._synchronizationContext;
                    if (ctx == null || ctx.GetType() == typeof(SynchronizationContext))
                    {
                        TaskScheduler? sched = TaskScheduler.InternalCurrent;
                        if (sched == null || sched == TaskScheduler.Default)
                        {
                            // Can inline
                            return false;
                        }
                    }

                    SetContinuationState(continuation);
                    ThreadPool.UnsafeQueueUserWorkItemInternal(this, preferLocal: true);
                    return true;
                }

                if ((continuation.Flags & ContinuationFlags.ContinueOnCapturedSynchronizationContext) != 0)
                {
                    object continuationContext = continuation.GetContinuationContext();
                    Debug.Assert(continuationContext is SynchronizationContext { });
                    SynchronizationContext continuationSyncCtx = (SynchronizationContext)continuationContext;

                    if (continuationSyncCtx == Thread.CurrentThreadAssumedInitialized._synchronizationContext)
                    {
                        // Inline
                        return false;
                    }

                    SetContinuationState(continuation);

                    try
                    {
                        continuationSyncCtx.Post(s_postCallback, this);
                    }
                    catch (Exception ex)
                    {
                        Task.ThrowAsync(ex, targetContext: null);
                    }

                    return true;
                }

                if ((continuation.Flags & ContinuationFlags.ContinueOnCapturedTaskScheduler) != 0)
                {
                    object continuationContext = continuation.GetContinuationContext();
                    Debug.Assert(continuationContext is TaskScheduler { });
                    TaskScheduler sched = (TaskScheduler)continuationContext;

                    SetContinuationState(continuation);
                    TaskSchedulerAwaitTaskContinuation.RunOrScheduleAction(GetContinuationAction(), sched, capturedContext: null, allowInlining: true);

                    return true;
                }

                return false;
            }

            private static readonly SendOrPostCallback s_postCallback = static state =>
            {
                Debug.Assert(state is RuntimeAsyncTask<T>);
                ((RuntimeAsyncTask<T>)state).DispatchContinuations();
            };
        }

        private static void InstrumentedFinalizeRuntimeAsyncTask<T>(RuntimeAsyncTask<T> task, ref RuntimeAsyncAwaitState state, AsyncInstrumentation.Flags flags)
        {
            if (AsyncInstrumentation.IsEnabled.CreateAsyncContext(flags))
            {
                if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                {
                    Continuation? nextContinuation = state.SentinelContinuation!.Next;
                    if (nextContinuation != null)
                    {
                        AsyncProfiler.CreateAsyncContext.Create(task, nextContinuation);
                    }
                }

                if (AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                {
                    task.NotifyDebuggerOfRuntimeAsyncState();
                    AsyncDebugger.CreateAsyncContext(task);
                }
            }

            task.InstrumentedHandleSuspended(flags, ref state);
            return;
        }

        private static void FinalizeRuntimeAsyncTask<T>(ref RuntimeAsyncAwaitState state, RuntimeAsyncTask<T> task)
        {
            // We restore back to the leaf context to call OnCompleted, so we
            // need to push/pop contexts around that as well.
            AsyncContexts contexts = new AsyncContexts(state.CurrentThread!);

            if (AsyncInstrumentation.IsActive && AsyncInstrumentation.LoadFlags(out AsyncInstrumentation.Flags flags))
            {
                if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags) || AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                {
                    InstrumentedFinalizeRuntimeAsyncTask(task, ref state, flags);
                    contexts.Pop(state.CurrentThread!);
                    return;
                }
            }

            task.HandleSuspended(ref state);
            contexts.Pop(state.CurrentThread!);
        }

        // Change return type to RuntimeAsyncTask<T?> -- no benefit since this is used for Task returning thunks only
#pragma warning disable CA1859
        // When a Task-returning thunk gets a continuation result
        // it calls here to make a Task that awaits on the current async state.
        private static Task<T?> CreateRuntimeAsyncTask<T>(ref RuntimeAsyncAwaitState state)
        {
            RuntimeAsyncTask<T?> result = new();
            FinalizeRuntimeAsyncTask(ref state, result);
            return result;
        }

        private static Task CreateRuntimeAsyncTask(ref RuntimeAsyncAwaitState state)
        {
            RuntimeAsyncTask<VoidTaskResult> result = new();
            FinalizeRuntimeAsyncTask(ref state, result);
            return result;
        }

        private static ValueTask<T?> CreateRuntimeAsyncValueTask<T>(ref RuntimeAsyncAwaitState state)
        {
            // We only come to these methods in the expensive case (already
            // suspended), so ValueTask optimization here is not relevant.
            return new ValueTask<T?>(CreateRuntimeAsyncTask<T>(ref state));
        }

        private static ValueTask CreateRuntimeAsyncValueTask(ref RuntimeAsyncAwaitState state)
        {
            return new ValueTask(CreateRuntimeAsyncTask(ref state));
        }

        private static Task<T?> TaskFromException<T>(Exception ex)
        {
            Task<T?> task = new();
            bool successfullySet = ex is OperationCanceledException oce ?
                task.TrySetCanceled(oce.CancellationToken, oce) :
                task.TrySetException(ex);

            Debug.Assert(successfullySet);
            return task;
        }

        private static Task TaskFromException(Exception ex)
        {
            Task task = new();
            // Tail of AsyncTaskMethodBuilderT.SetException
            bool successfullySet = ex is OperationCanceledException oce ?
                task.TrySetCanceled(oce.CancellationToken, oce) :
                task.TrySetException(ex);

            Debug.Assert(successfullySet);
            return task;
        }

        private static ValueTask ValueTaskFromException(Exception ex)
        {
            // We only come to these methods in the expensive case (exception),
            // so ValueTask optimization here is not relevant.
            return new ValueTask(TaskFromException(ex));
        }

        private static ValueTask<T?> ValueTaskFromException<T>(Exception ex)
        {
            return new ValueTask<T?>(TaskFromException<T>(ex));
        }

        // Called when capturing execution context for suspension.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ExecutionContext? CaptureExecutionContext()
        {
            return ExecutionContext.CaptureForSuspension(Thread.CurrentThreadAssumedInitialized);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void RestoreExecutionContext(Thread thread, ExecutionContext? previousExecCtx)
        {
            ExecutionContext? currentExecCtx = thread._executionContext;
            if (previousExecCtx != currentExecCtx && previousExecCtx != ExecutionContext.DefaultFlowSuppressed)
            {
                ExecutionContext.RestoreChangedContextToThread(thread, previousExecCtx, currentExecCtx);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CaptureContexts(out Thread thread, out ExecutionContext? execCtx, out SynchronizationContext? syncCtx)
        {
            Thread curThread = Thread.CurrentThreadAssumedInitialized;
            thread = curThread;
            // Here we get the execution context for synchronous restoring,
            // not for flowing across suspension to potentially another thread.
            // Therefore we do not need to worry about IsFlowSuppressed
            execCtx = curThread._executionContext;
            syncCtx = curThread._synchronizationContext;
        }

        // Restore contexts onto thread. If "resumed" then this is not the first starting call for the async method.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void RestoreContexts(bool resumed, Thread thread, ExecutionContext? previousExecCtx, SynchronizationContext? previousSyncCtx)
        {
            if (!resumed)
            {
                if (previousSyncCtx != thread._synchronizationContext)
                {
                    thread._synchronizationContext = previousSyncCtx;
                }

                ExecutionContext? currentExecCtx = thread._executionContext;
                if (previousExecCtx != currentExecCtx)
                {
                    ExecutionContext.RestoreChangedContextToThread(thread, previousExecCtx, currentExecCtx);
                }
            }
        }

        // Restore contexts onto current Thread as we unwind during suspension. We control the code that runs
        // during suspension and we do not need to raise ExecutionContext notifications -- we know that it is
        // not going to be accessed and that DispatchContinuations will return it back to the leaf's context
        // before calling user code, and restore the original contexts with appropriate notifications before
        // returning.
        private static void RestoreContextsOnSuspension(bool resumed, ExecutionContext? previousExecCtx, SynchronizationContext? previousSyncCtx)
        {
            if (!resumed)
            {
                Thread thread = Thread.CurrentThreadAssumedInitialized;
                if (previousSyncCtx != thread._synchronizationContext)
                {
                    thread._synchronizationContext = previousSyncCtx;
                }

                if (previousExecCtx != thread._executionContext)
                {
                    thread._executionContext = previousExecCtx;
                }
            }
        }

        private static void CaptureContinuationContext(ref object? continuationContext, ref ContinuationFlags flags)
        {
            SynchronizationContext? syncCtx = Thread.CurrentThreadAssumedInitialized._synchronizationContext;
            if (syncCtx != null && syncCtx.GetType() != typeof(SynchronizationContext))
            {
                flags |= ContinuationFlags.ContinueOnCapturedSynchronizationContext;
                continuationContext = syncCtx;
                return;
            }

            TaskScheduler? sched = TaskScheduler.InternalCurrent;
            if (sched != null && sched != TaskScheduler.Default)
            {
                flags |= ContinuationFlags.ContinueOnCapturedTaskScheduler;
                continuationContext = sched;
                return;
            }

            flags |= ContinuationFlags.ContinueOnThreadPool;
        }

        private static bool HasNonDefaultSchedulingContext(SynchronizationContext? syncCtx)
        {
            if (syncCtx is not null && syncCtx.GetType() != typeof(SynchronizationContext))
            {
                return true;
            }

            TaskScheduler? sched = TaskScheduler.InternalCurrent;
            return sched is not null && sched != TaskScheduler.Default;
        }

        // Restore the contexts that an inlined async frame captured when it logically returned to
        // its caller, after that frame was resumed inside its own body.
        //
        // Used by the JIT when inlining runtime async calls. The JIT emits the check of whether
        // the frame was resumed at all and calls this when it was; everything the async
        // infrastructure would otherwise have done at that frame boundary happens here.
        //
        // Unlike the synchronous restore at the end of a method, the ExecutionContext restore runs
        // only after a resumption, so it must target the thread we were resumed on rather than the
        // one whose contexts were captured on entry.
        //
        // The continuation context check determines whether resuming the caller's continuation here
        // would be dispatched inline. It mirrors the "can inline" conditions in
        // RuntimeAsyncTaskContinuation.QueueIfNecessary; the two must be kept in sync.
        //
        // 'flags' must contain only ContinuationFlags.AllContinuationFlags bits.
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async)]
        private static void RestoreInlinedFrameContexts(ExecutionContext? previousExecCtx, object? continuationContext, ContinuationFlags flags)
        {
            Debug.Assert((flags & ~ContinuationFlags.AllContinuationFlags) == 0);

            // We are inside a runtime async chain, so the thread has already been cached. Use it
            // instead of Thread.CurrentThreadAssumedInitialized to keep this to one TLS lookup.
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Thread? currentThread = state.CurrentThread;
            Debug.Assert(currentThread != null);

            RestoreExecutionContext(currentThread, previousExecCtx);

            if ((flags & ContinuationFlags.ContinueOnThreadPool) != 0)
            {
                SynchronizationContext? syncCtx = currentThread._synchronizationContext;
                if (syncCtx is null || syncCtx.GetType() == typeof(SynchronizationContext))
                {
                    TaskScheduler? sched = TaskScheduler.InternalCurrent;
                    if (sched is null || sched == TaskScheduler.Default)
                    {
                        return;
                    }
                }
            }
            else if ((flags & ContinuationFlags.ContinueOnCapturedSynchronizationContext) != 0)
            {
                Debug.Assert(continuationContext is SynchronizationContext);
                if (continuationContext == currentThread._synchronizationContext)
                {
                    return;
                }
            }
            else if ((flags & ContinuationFlags.ContinueOnCapturedTaskScheduler) != 0)
            {
                Debug.Assert(continuationContext is TaskScheduler);
                if (continuationContext == TaskScheduler.InternalCurrent)
                {
                    return;
                }
            }
            else
            {
                // No continuation context was captured, so there is nothing to switch to.
                return;
            }

            TailAwait();
            SwitchToContinuationContext(ref state, continuationContext, flags);
        }

        // Suspend and resume in the specified continuation context.
        //
        // Suspending on an already completed task makes the dispatcher re-dispatch the continuation
        // immediately. Because that dispatch happens with canInline: false, it always posts or
        // schedules onto the requested context rather than running inline here, which is what we
        // want -- we only get here when we are known to be on the wrong context.
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async)]
        private static unsafe void SwitchToContinuationContext(ref RuntimeAsyncAwaitState state, object? continuationContext, ContinuationFlags flags)
        {
            Continuation? sentinelContinuation = state.SentinelContinuation ??= new Continuation();

            RuntimeAsyncTaskContinuation? taskCont = state.CachedTaskContinuation;
            if (taskCont != null)
            {
                state.CachedTaskContinuation = null;
            }
            else
            {
                taskCont = new RuntimeAsyncTaskContinuation();
            }

            taskCont.Initialize(Task.CompletedTask);
            taskCont.ContinuationContext = continuationContext;
            taskCont.Flags |= flags;

            sentinelContinuation.Next = taskCont;
            state.StackState->Notifier = taskCont;
            state.StackState->NotifierKind = NotifierKind.TaskContinuation;

            state.CaptureContexts();
            AsyncSuspend(taskCont);
        }

        // Capture the contexts an inlined async frame hands to its caller when it logically
        // returns during a suspension, i.e. what the caller's continuation would have captured
        // had the callee's frame been physically present.
        //
        // No-ops when the frame has already resumed: in that case the caller's continuation
        // already exists and keeps the values it captured when the frame first suspended.
        //
        // The suspension walks the inlined frames outward, and a frame having resumed implies
        // its caller has too, so these can be emitted as a straight line: once one frame has
        // resumed, this and every subsequent capture for the frames outside it no-op.
        //
        // Which of the three variants the JIT emits follows how the caller awaited the frame.
        // Each assigns the whole flags value rather than adding to it, since the per-depth
        // storage is shared and may hold what an unrelated suspension point left there.
        //
        // Capture with the caller's continuation context, for a frame whose caller awaited it in
        // a way that has to come back to the context it was on.
        private static void CaptureInlinedFrameTransitionWithContinuationContext(bool resumed,
                                                          ref object? continuationContext,
                                                          ref ContinuationFlags flags,
                                                          ref ExecutionContext? execContext)
        {
            if (resumed)
            {
                return;
            }

            flags = default;
            CaptureContinuationContext(ref continuationContext, ref flags);
            execContext = CaptureExecutionContext();
        }

        // Capture for a frame whose caller awaited it in a way that captures no continuation
        // context at all, as a custom awaiter does, so only the ExecutionContext has to be
        // restored when the frame logically returns.
        private static void CaptureInlinedFrameTransitionNoContinuationContext(bool resumed,
                                                          ref ContinuationFlags flags,
                                                          ref ExecutionContext? execContext)
        {
            if (resumed)
            {
                return;
            }

            flags = default;
            execContext = CaptureExecutionContext();
        }

        // Capture for a frame whose caller awaited it with ConfigureAwait(false), which asks to
        // continue off any captured context, so the frame gets back to the thread pool rather
        // than to a context it recorded.
        private static void CaptureInlinedFrameTransitionContinueOnThreadPool(bool resumed,
                                                          ref ContinuationFlags flags,
                                                          ref ExecutionContext? execContext)
        {
            if (resumed)
            {
                return;
            }

            flags = ContinuationFlags.ContinueOnThreadPool;
            execContext = CaptureExecutionContext();
        }

        // Finish suspension in the common case of a custom await or for a ConfigureAwait(false) task await:
        // - Capture current ExecutionContext into the continuation
        // - Restore ExecutionContext and SynchronizationContext to the current Thread object
        private static void FinishSuspensionNoContinuationContext(ref ExecutionContext? execCtx, bool resumed, ExecutionContext? previousExecCtx, SynchronizationContext? previousSyncCtx)
        {
            Thread thread = Thread.CurrentThreadAssumedInitialized;

            ExecutionContext? threadExecCtx = thread._executionContext;

            // Commonly when we reuse a continuation we have already the right
            // context saved, or we are saving null and it is already null.
            if (threadExecCtx != execCtx)
            {
                if (threadExecCtx != null && threadExecCtx.InstanceIsFlowSuppressed)
                {
                    execCtx = ExecutionContext.DefaultFlowSuppressed;
                }
                else
                {
                    execCtx = threadExecCtx;
                }
            }
            else
            {
                Debug.Assert(threadExecCtx == null || !threadExecCtx.InstanceIsFlowSuppressed || execCtx == ExecutionContext.DefaultFlowSuppressed);
            }

            if (!resumed)
            {
                if (previousSyncCtx != thread._synchronizationContext)
                {
                    thread._synchronizationContext = previousSyncCtx;
                }

                if (previousExecCtx != threadExecCtx)
                {
                    thread._executionContext = previousExecCtx;
                }
            }
        }

        // Finish suspension in the common case of a standard task await:
        // - Record continuation context to determine where to continue on resumption
        // - Capture current ExecutionContext into the continuation
        // - Restore ExecutionContext and SynchronizationContext to the current Thread object
        private static void FinishSuspensionWithContinuationContext(ref object continuationContext, ref ContinuationFlags flags, ref ExecutionContext? execCtx, bool resumed, ExecutionContext? previousExecCtx, SynchronizationContext? previousSyncCtx)
        {
            Thread thread = Thread.CurrentThreadAssumedInitialized;
            SynchronizationContext? threadSyncCtx = thread._synchronizationContext;
            if (threadSyncCtx != null && threadSyncCtx.GetType() != typeof(SynchronizationContext))
            {
                flags |= ContinuationFlags.ContinueOnCapturedSynchronizationContext;
                if (continuationContext != threadSyncCtx)
                {
                    continuationContext = threadSyncCtx;
                }
            }
            else
            {
                TaskScheduler? sched = TaskScheduler.InternalCurrent;
                if (sched != null && sched != TaskScheduler.Default)
                {
                    flags |= ContinuationFlags.ContinueOnCapturedTaskScheduler;
                    if (continuationContext != sched)
                    {
                        continuationContext = sched;
                    }
                }
                else
                {
                    flags |= ContinuationFlags.ContinueOnThreadPool;
                }
            }

            ExecutionContext? threadExecCtx = thread._executionContext;
            // Commonly when we reuse a continuation we have already the right
            // context saved, or we are saving null and it is already null.
            if (threadExecCtx != execCtx)
            {
                if (threadExecCtx != null && threadExecCtx.InstanceIsFlowSuppressed)
                {
                    execCtx = ExecutionContext.DefaultFlowSuppressed;
                }
                else
                {
                    execCtx = threadExecCtx;
                }
            }
            else
            {
                Debug.Assert(threadExecCtx == null || !threadExecCtx.InstanceIsFlowSuppressed || execCtx == ExecutionContext.DefaultFlowSuppressed);
            }

            if (!resumed)
            {
                if (previousSyncCtx != threadSyncCtx)
                {
                    thread._synchronizationContext = previousSyncCtx;
                }

                if (previousExecCtx != threadExecCtx)
                {
                    thread._executionContext = previousExecCtx;
                }
            }
        }

        // Instrumentation helpers called from InstrumentedDispatchContinuations.
        // These methods should not throw - exceptions would break the dispatch loop.
        internal static class RuntimeAsyncInstrumentationHelpers
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void SyncPointCheck(ref AsyncDispatcherInfo info, AsyncInstrumentation.Flags flags, Continuation curContinuation)
            {
                if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                {
                    info.AsyncProfilerInfo.CurrentContinuation = curContinuation;
                    AsyncProfiler.SyncPoint.Check(ref info.AsyncProfilerInfo);
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void ResumeRuntimeAsyncContext(Task task, ref AsyncDispatcherInfo info, AsyncInstrumentation.Flags flags, Continuation? continuation)
            {
                info.CurrentTask = task;
                AsyncProfiler.InitInfo(ref info.AsyncProfilerInfo);

                info.AsyncProfilerInfo.DispatcherId = (ulong)task.Id;

                if (AsyncInstrumentation.IsEnabled.ResumeAsyncContext(flags))
                {
                    if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                    {
                        AsyncProfiler.ResumeAsyncContext.Resume(ref info);
                    }

                    if (AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                    {
                        AsyncDebugger.ResumeAsyncContext(task, continuation);
                    }
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void QueueSuspendedRuntimeAsyncContext(ref AsyncDispatcherInfo info, AsyncInstrumentation.Flags flags, Continuation nextContinuation)
            {
                if (AsyncInstrumentation.IsEnabled.SuspendAsyncContext(flags))
                {
                    if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                    {
                        AsyncProfiler.SuspendAsyncContext.Suspend(ref info, nextContinuation);
                    }

                    if (AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                    {
                        AsyncDebugger.SuspendAsyncContext();
                    }
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void AwaitSuspendedRuntimeAsyncContext(ref AsyncDispatcherInfo info, AsyncInstrumentation.Flags flags, Continuation curContinuation, Continuation newContinuation, Continuation? nextContinuation)
            {
                if (AsyncInstrumentation.IsEnabled.SuspendAsyncContext(flags))
                {
                    if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                    {
                        AsyncProfiler.SuspendAsyncContext.Suspend(ref info, nextContinuation ?? newContinuation);
                    }

                    if (AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                    {
                        AsyncDebugger.SuspendAsyncContext(curContinuation, newContinuation);
                    }
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void CompleteRuntimeAsyncContext(ref AsyncDispatcherInfo info, AsyncInstrumentation.Flags flags)
            {
                if (AsyncInstrumentation.IsEnabled.CompleteAsyncContext(flags))
                {
                    if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                    {
                        AsyncProfiler.CompleteAsyncContext.Complete(ref info);
                    }

                    if (AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                    {
                        AsyncDebugger.CompleteAsyncContext(info.CurrentTask);
                    }
                }
            }

            public static void UnwindRuntimeAsyncMethodUnhandledException(ref AsyncDispatcherInfo info, AsyncInstrumentation.Flags flags, Exception ex, Continuation curContinuation, uint unwindedFrames)
            {
                if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                {
                    AsyncProfiler.ContinuationWrapper.UnwindIndex(ref info.AsyncProfilerInfo, unwindedFrames);
                }

                if (AsyncInstrumentation.IsEnabled.UnwindAsyncException(flags))
                {
                    if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                    {
                        AsyncProfiler.AsyncMethodException.Unhandled(ref info, unwindedFrames);
                    }

                    if (AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                    {
                        AsyncDebugger.AsyncMethodUnhandledException(info.CurrentTask, ex, curContinuation);
                    }
                }
            }

            public static void UnwindRuntimeAsyncMethodHandledException(ref AsyncDispatcherInfo info, AsyncInstrumentation.Flags flags, Continuation curContinuation, uint unwindedFrames)
            {
                if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                {
                    AsyncProfiler.ContinuationWrapper.UnwindIndex(ref info.AsyncProfilerInfo, unwindedFrames);
                }

                if (AsyncInstrumentation.IsEnabled.UnwindAsyncException(flags))
                {
                    if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                    {
                        AsyncProfiler.AsyncMethodException.Handled(ref info, unwindedFrames);
                    }

                    if (AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                    {
                        AsyncDebugger.AsyncMethodHandledException(curContinuation, unwindedFrames);
                    }
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void ResumeRuntimeAsyncMethod(ref AsyncDispatcherInfo info, AsyncInstrumentation.Flags flags, Continuation curContinuation)
            {
                if (AsyncInstrumentation.IsEnabled.ResumeAsyncMethod(flags))
                {
                    if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                    {
                        AsyncProfiler.ResumeAsyncMethod.Resume(ref info);
                    }

                    if (AsyncInstrumentation.IsEnabled.AsyncDebugger(flags))
                    {
                        AsyncDebugger.ResumeAsyncMethod(ref info, curContinuation);
                    }
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void CompleteRuntimeAsyncMethod(ref AsyncDispatcherInfo info, AsyncInstrumentation.Flags flags, Continuation curContinuation)
            {
                if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                {
                    if (AsyncInstrumentation.IsEnabled.CompleteAsyncMethod(flags))
                    {
                        AsyncProfiler.CompleteAsyncMethod.Complete(ref info);
                    }

                    AsyncProfiler.ContinuationWrapper.IncrementIndex(ref info.AsyncProfilerInfo);
                }

                if (AsyncInstrumentation.IsEnabled.AsyncDebugger(flags) && AsyncInstrumentation.IsEnabled.CompleteAsyncMethod(flags))
                {
                    AsyncDebugger.CompleteAsyncMethod(curContinuation);
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Continuation? ResumeContinuation(ref AsyncDispatcherInfo info, AsyncInstrumentation.Flags flags, Continuation curContinuation, ref byte resultLoc)
            {
                if (AsyncInstrumentation.IsEnabled.AsyncProfiler(flags))
                {
                    return AsyncProfiler.ContinuationWrapper.Dispatch(ref info, curContinuation, ref resultLoc);
                }

                unsafe
                {
                    return curContinuation.ResumeInfo->Resume(curContinuation, ref resultLoc);
                }
            }
        }

        internal static class AsyncDebugger
        {
            private static ConditionalWeakTable<Task, object>? s_awaitedTaskIds;

            public static void CreateAsyncContext(Task task)
            {
                Task.AddToActiveTasks(task);
                TplEventSource.Log.TraceOperationBegin(task.Id, "System.Runtime.CompilerServices.AsyncHelpers+RuntimeAsyncTask", 0);
            }

            public static void ResumeAsyncContext(Task task, Continuation? continuation)
            {
                OutputTaskWaitEnd(task, continuation);
                TplEventSource.Log.TraceSynchronousWorkBegin(task.Id, CausalitySynchronousWork.Execution);
            }

            public static void SuspendAsyncContext(Continuation curContinuation, Continuation newContinuation)
            {
                Task.ReplaceOrAddRuntimeAsyncContinuationTimestamp(curContinuation, newContinuation);
                TplEventSource.Log.TraceSynchronousWorkEnd(CausalitySynchronousWork.Execution);
            }

            public static void SuspendAsyncContext()
            {
                TplEventSource.Log.TraceSynchronousWorkEnd(CausalitySynchronousWork.Execution);
            }

            public static void CompleteAsyncContext(Task? task)
            {
                if (task != null)
                {
                    Task.RemoveRuntimeAsyncTask(task);
                    TplEventSource.Log.TraceOperationEnd(task.Id, AsyncCausalityStatus.Completed);
                    TplEventSource.Log.TraceSynchronousWorkEnd(CausalitySynchronousWork.Execution);
                }
            }

            public static void AsyncMethodUnhandledException(Task? task, Exception ex, Continuation curContinuation)
            {
                if (task != null)
                {
                    Task.RemoveRuntimeAsyncTask(task, curContinuation);
                    TplEventSource.Log.TraceOperationEnd(task.Id, ex is OperationCanceledException ? AsyncCausalityStatus.Canceled : AsyncCausalityStatus.Error);
                    TplEventSource.Log.TraceSynchronousWorkEnd(CausalitySynchronousWork.Execution);
                }
            }

            public static void AsyncMethodHandledException(Continuation curContinuation, uint unwindedFrames)
            {
                Task.RemoveRuntimeAsyncContinuationChainTimestamps(curContinuation, unwindedFrames);
            }

            public static void ResumeAsyncMethod(ref AsyncDispatcherInfo info, Continuation curContinuation)
            {
                if (info.CurrentTask != null)
                {
                    Task.UpdateRuntimeAsyncTaskTimestamp(info.CurrentTask, curContinuation);
                }
            }

            public static void CompleteAsyncMethod(Continuation curContinuation)
            {
                Task.RemoveRuntimeAsyncContinuationTimestamp(curContinuation);
            }

            public static void HandleSuspended(Task task, Continuation? nextContinuation, Task? awaitedTask)
            {
                if (nextContinuation != null)
                {
                    Task.TryAddRuntimeAsyncContinuationChainTimestamps(nextContinuation);
                }

                OutputTaskWaitBegin(task, nextContinuation, awaitedTask);
            }

            private static void OutputTaskWaitBegin(Task task, Continuation? continuation, Task? awaitedTask)
            {
                Task? targetTask = awaitedTask ?? (continuation as RuntimeAsyncTaskContinuation)?.Task;
                if (targetTask is not null)
                {
                    TplEventSource log = TplEventSource.Log;
                    if (log.IsEnabled(EventLevel.Informational, TplEventSource.Keywords.TaskTransfer | TplEventSource.Keywords.Tasks))
                    {
                        int targetTaskId = targetTask.Id;
                        if (awaitedTask is not null)
                        {
                            ConditionalWeakTable<Task, object> table =
                                Volatile.Read(ref s_awaitedTaskIds) ??
                                Interlocked.CompareExchange(ref s_awaitedTaskIds, new ConditionalWeakTable<Task, object>(), null) ??
                                s_awaitedTaskIds!;
                            table.AddOrUpdate(task, targetTaskId);
                        }
                        else if (Volatile.Read(ref s_awaitedTaskIds) is { } existingTable)
                        {
                            existingTable.Remove(task);
                        }

                        log.TaskWaitBegin(
                            task.m_taskScheduler?.Id ?? TaskScheduler.Default.Id,
                            task.Id,
                            targetTaskId,
                            TplEventSource.TaskWaitBehavior.Asynchronous,
                            task.Id);
                        return;
                    }
                }

                if (Volatile.Read(ref s_awaitedTaskIds) is { } staleTable)
                {
                    staleTable.Remove(task);
                }
            }

            public static void HandleSuspendedFailed(Task task, Continuation? nextContinuation)
            {
                OutputTaskWaitEnd(task, nextContinuation);

                if (nextContinuation != null)
                {
                    Task.RemoveRuntimeAsyncTask(task, nextContinuation);
                }
                else
                {
                    Task.RemoveRuntimeAsyncTask(task);
                }
            }

            private static void OutputTaskWaitEnd(Task task, Continuation? continuation)
            {
                int targetTaskId = 0;
                if (Volatile.Read(ref s_awaitedTaskIds) is { } table && table.Remove(task, out object? boxedId))
                {
                    targetTaskId = (int)boxedId;
                }

                TplEventSource log = TplEventSource.Log;
                if (log.IsEnabled(EventLevel.Verbose, TplEventSource.Keywords.Tasks))
                {
                    if (targetTaskId == 0 && continuation is RuntimeAsyncTaskContinuation { Task: Task awaitedTask })
                    {
                        targetTaskId = awaitedTask.Id;
                    }

                    if (targetTaskId != 0)
                    {
                        log.TaskWaitEnd(
                            task.m_taskScheduler?.Id ?? TaskScheduler.Default.Id,
                            task.Id,
                            targetTaskId);
                    }
                }
            }
        }
    }
}
