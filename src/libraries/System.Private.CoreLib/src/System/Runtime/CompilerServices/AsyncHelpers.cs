// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace System.Runtime.CompilerServices
{
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static partial class AsyncHelpers
    {
#if CORECLR || NATIVEAOT
        // "BypassReadyToRun" is until AOT/R2R typesystem has support for MethodImpl.Async
        // Must be NoInlining because we use AsyncSuspend to manufacture an explicit suspension point.
        // It will not capture/restore any local state that is live across it.

        /// <summary>
        /// Awaits the specified awaiter and returns when the awaiter has completed.
        /// </summary>
        /// <typeparam name="TAwaiter">The awaiter type.</typeparam>
        /// <param name="awaiter">The awaiter to await.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        [StackTraceHidden]
        public static unsafe void AwaitAwaiter<TAwaiter>(TAwaiter awaiter) where TAwaiter : INotifyCompletion
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation sentinelContinuation = state.SentinelContinuation ??= new Continuation();
            state.StackState->Notifier = awaiter;
            state.StackState->NotifierKind = NotifierKind.Notifier;
            state.CaptureContexts();
            AsyncSuspend(sentinelContinuation);
        }

        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        [StackTraceHidden]
        private static unsafe void AwaitAwaiterInContinuation<TAwaiter>(int offset)
            where TAwaiter : INotifyCompletion
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation sentinelContinuation = state.SentinelContinuation ??= new Continuation();
            state.StackState->NotifierCallback = (delegate*<Continuation, int, Action, void>)&AwaiterOnCompletedFromContinuation<TAwaiter>;
            state.StackState->NotifierData = offset;
            state.StackState->NotifierKind = NotifierKind.AwaiterContinuation;
            state.CaptureContexts();
            AsyncSuspend(sentinelContinuation);
        }

        private static void AwaiterOnCompletedFromContinuation<TAwaiter>(
            Continuation headContinuation, int offset, Action continuation)
            where TAwaiter : INotifyCompletion
        {
            ref byte data = ref RuntimeHelpers.GetRawData(headContinuation);
            TAwaiter awaiter = Unsafe.As<byte, TAwaiter>(ref Unsafe.Add(ref data, offset));
            awaiter.OnCompleted(continuation);
        }

        // Must be NoInlining because we use AsyncSuspend to manufacture an explicit suspension point.
        // It will not capture/restore any local state that is live across it.

        /// <summary>
        /// Awaits the specified awaiter without capturing the execution context and returns when the awaiter has completed.
        /// </summary>
        /// <typeparam name="TAwaiter">The awaiter type.</typeparam>
        /// <param name="awaiter">The awaiter to await.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        [StackTraceHidden]
        public static unsafe void UnsafeAwaitAwaiter<TAwaiter>(TAwaiter awaiter) where TAwaiter : ICriticalNotifyCompletion
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation sentinelContinuation = state.SentinelContinuation ??= new Continuation();

            // We optimize specially for "await Task.Yield()" -- in the same
            // way that YieldAwaiter implements IStateMachineBoxAwareAwaiter
            // for async1. This avoids allocating internal thread pool objects
            // for this case.
            if (typeof(TAwaiter) == typeof(YieldAwaitable.YieldAwaiter))
            {
                state.StackState->Notifier = RuntimeAsyncYielder.Instance;
            }
            else
            {
                state.StackState->Notifier = awaiter;
            }

            state.StackState->NotifierKind = NotifierKind.CriticalNotifier;
            state.CaptureContexts();
            AsyncSuspend(sentinelContinuation);
        }

        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.Async)]
        [StackTraceHidden]
        private static unsafe void UnsafeAwaitAwaiterInContinuation<TAwaiter>(int offset)
            where TAwaiter : ICriticalNotifyCompletion
        {
            ref RuntimeAsyncAwaitState state = ref t_runtimeAsyncAwaitState;
            Continuation sentinelContinuation = state.SentinelContinuation ??= new Continuation();
            state.StackState->NotifierCallback = (delegate*<Continuation, int, Action, void>)&UnsafeAwaiterOnCompletedFromContinuation<TAwaiter>;
            state.StackState->NotifierData = offset;
            state.StackState->NotifierKind = NotifierKind.AwaiterContinuation;
            state.CaptureContexts();
            AsyncSuspend(sentinelContinuation);
        }

        private static void UnsafeAwaiterOnCompletedFromContinuation<TAwaiter>(
            Continuation headContinuation, int offset, Action continuation)
            where TAwaiter : ICriticalNotifyCompletion
        {
            ref byte data = ref RuntimeHelpers.GetRawData(headContinuation);
            TAwaiter awaiter = Unsafe.As<byte, TAwaiter>(ref Unsafe.Add(ref data, offset));
            awaiter.UnsafeOnCompleted(continuation);
        }

        /// <summary>
        /// Awaits the specified <see cref="Task{T}"/> and returns its result, throwing any exception produced by the task.
        /// </summary>
        /// <typeparam name="T">The result type produced by the task.</typeparam>
        /// <param name="task">The task to await.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        public static T Await<T>(Task<T> task)
        {
            TailAwait();
            return AwaitTask(task, ConfigureAwaitOptions.ContinueOnCapturedContext, transparent: false);
        }

        /// <summary>
        /// Awaits the specified <see cref="Task"/> and throws any exception produced by the operation.
        /// </summary>
        /// <param name="task">The task to await.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        public static void Await(Task task)
        {
            TailAwait();
            AwaitTask(task, ConfigureAwaitOptions.ContinueOnCapturedContext, transparent: false);
        }

        /// <summary>
        /// Awaits the specified <see cref="ValueTask{T}"/> and returns its result, throwing any exception produced by the operation.
        /// </summary>
        /// <typeparam name="T">The result type produced by the value task.</typeparam>
        /// <param name="task">The value task to await.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        public static T Await<T>(ValueTask<T> task)
        {
            TailAwait();
            return AwaitValueTask(task, continueOnCapturedContext: true, transparent: false);
        }

        /// <summary>
        /// Awaits the specified <see cref="ValueTask"/> and throws any exception produced by the operation.
        /// </summary>
        /// <param name="task">The value task to await.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        public static void Await(ValueTask task)
        {
            TailAwait();
            AwaitValueTask(task, continueOnCapturedContext: true, transparent: false);
        }

        /// <summary>
        /// Awaits the specified configured task awaitable without capturing the execution context and throws any exception produced by the operation.
        /// </summary>
        /// <param name="configuredAwaitable">The configured awaitable to await.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        public static void Await(ConfiguredTaskAwaitable configuredAwaitable)
        {
            ConfiguredTaskAwaitable.ConfiguredTaskAwaiter awaiter = configuredAwaitable.GetAwaiter();
            if (HasCallerContinuation())
            {
                if (!awaiter.IsCompleted)
                {
                    NotifierKind kind = (awaiter.m_options & ConfigureAwaitOptions.ContinueOnCapturedContext) != 0
                        ? NotifierKind.AwaitedTaskCaptureContext
                        : NotifierKind.AwaitedTask;
                    SuspendTask(awaiter.m_task, kind);
                }

                awaiter.GetResult();
                return;
            }

            if ((awaiter.m_options & ConfigureAwaitOptions.SuppressThrowing) != 0)
            {
                TailAwait();
                AwaitTaskWithRareOptions(awaiter);
                return;
            }

            if (!awaiter.IsCompleted)
            {
                TailAwait();
                Suspend(awaiter.m_task, awaiter.m_options);
                return;
            }

            awaiter.GetResult();
        }

        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.NoInlining)]
        [StackTraceHidden]
        private static void AwaitTaskWithRareOptions(ConfiguredTaskAwaitable.ConfiguredTaskAwaiter awaiter)
        {
            if (!awaiter.IsCompleted)
            {
                UnsafeAwaitAwaiter(awaiter);
            }

            awaiter.GetResult();
        }

        /// <summary>
        /// Awaits the specified configured value task awaitable without capturing the execution context and throws any exception produced by the operation.
        /// </summary>
        /// <param name="configuredAwaitable">The configured value task awaitable to await.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        public static void Await(ConfiguredValueTaskAwaitable configuredAwaitable)
        {
            ValueTask task = configuredAwaitable._value;
            TailAwait();
            AwaitValueTask(task, task._continueOnCapturedContext, transparent: false);
        }

        /// <summary>
        /// Awaits the specified configured task awaitable and returns its result, throwing any exception produced by the operation.
        /// </summary>
        /// <typeparam name="T">The result type produced by the awaitable.</typeparam>
        /// <param name="configuredAwaitable">The configured awaitable to await.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        public static T Await<T>(ConfiguredTaskAwaitable<T> configuredAwaitable)
        {
            ConfiguredTaskAwaitable<T>.ConfiguredTaskAwaiter awaiter = configuredAwaitable.GetAwaiter();
            TailAwait();
            return AwaitTask(awaiter.m_task, awaiter.m_options, transparent: false);
        }

        /// <summary>
        /// Awaits the specified configured value task awaitable and returns its result, throwing any exception produced by the operation.
        /// </summary>
        /// <typeparam name="T">The result type produced by the awaitable.</typeparam>
        /// <param name="configuredAwaitable">The configured awaitable to await.</param>
        [Intrinsic]
        [BypassReadyToRun]
        [MethodImpl(MethodImplOptions.Async | MethodImplOptions.AggressiveInlining)]
        [StackTraceHidden]
        public static T Await<T>(ConfiguredValueTaskAwaitable<T> configuredAwaitable)
        {
            ValueTask<T> task = configuredAwaitable._value;
            TailAwait();
            return AwaitValueTask(task, task._continueOnCapturedContext, transparent: false);
        }
#else
        public static void UnsafeAwaitAwaiter<TAwaiter>(TAwaiter awaiter) where TAwaiter : ICriticalNotifyCompletion { throw new PlatformNotSupportedException("Runtime Async is not supported on this platform."); }
        public static void AwaitAwaiter<TAwaiter>(TAwaiter awaiter) where TAwaiter : INotifyCompletion { throw new PlatformNotSupportedException("Runtime Async is not supported on this platform."); }
        public static void Await(System.Threading.Tasks.Task task) { throw new PlatformNotSupportedException("Runtime Async is not supported on this platform."); }
        public static T Await<T>(System.Threading.Tasks.Task<T> task) { throw new PlatformNotSupportedException("Runtime Async is not supported on this platform."); }
        public static void Await(System.Threading.Tasks.ValueTask task) { throw new PlatformNotSupportedException("Runtime Async is not supported on this platform."); }
        public static T Await<T>(System.Threading.Tasks.ValueTask<T> task) { throw new PlatformNotSupportedException("Runtime Async is not supported on this platform."); }
        public static void Await(System.Runtime.CompilerServices.ConfiguredTaskAwaitable configuredAwaitable) { throw new PlatformNotSupportedException("Runtime Async is not supported on this platform."); }
        public static void Await(System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable configuredAwaitable) { throw new PlatformNotSupportedException("Runtime Async is not supported on this platform."); }
        public static T Await<T>(System.Runtime.CompilerServices.ConfiguredTaskAwaitable<T> configuredAwaitable) { throw new PlatformNotSupportedException("Runtime Async is not supported on this platform."); }
        public static T Await<T>(System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable<T> configuredAwaitable) { throw new PlatformNotSupportedException("Runtime Async is not supported on this platform."); }
#endif
    }
}
