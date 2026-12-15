// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Xunit;
public class Async2ValueTask
{
    [Fact]
    public static async Task<int> TestBasic()
    {
        return (int)(await AsyncTestBasicEntryPoint(100));
    }

    private static ValueTask<int> AsyncTestBasicEntryPoint(int arg)
    {
        return M1(arg);
    }

    private static async ValueTask<int> M1(int arg)
    {
        await Task.Yield();
        return arg;
    }

    [Fact]
    public static async ValueTask RuntimeAsyncCallableThunksAsync()
    {
        int result = await Foo();
        Assert.Equal(123, result);
        await Bar();
        result = await Baz();
        Assert.Equal(456, result);
        string strResult = await Beef();
        Assert.Equal("foo", strResult);
    }

    private static ValueTask<int> Foo() => new ValueTask<int>(123);
    private static ValueTask Bar() => ValueTask.CompletedTask;

    [RuntimeAsyncMethodGeneration(false)]
    private static async ValueTask<int> Baz()
    {
        await Task.Yield();
        return 456;
    }

    [RuntimeAsyncMethodGeneration(false)]
    private static async ValueTask<string> Beef()
    {
        await Task.Yield();
        return "foo";
    }

    private sealed class TaskAndValueTaskSource : Task, IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;

        public TaskAndValueTaskSource() : base(() => { }) { }

        public new ValueTask<int> Start()
        {
            _core.Reset();
            return new ValueTask<int>(this, _core.Version);
        }

        public void Complete(int value) => _core.SetResult(value);
        public int GetResult(short token) => _core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask<int> AwaitGenericValueTask(ValueTask<int> vt) => await vt + 1;

    [Fact]
    public static async Task TaskImplementingIValueTaskSourceOfT()
    {
        var source = new TaskAndValueTaskSource();

        ValueTask<int> pending = AwaitGenericValueTask(source.Start());
        source.Complete(123);
        Assert.Equal(124, await pending);

        ValueTask<int> completed = source.Start();
        source.Complete(55);
        Assert.Equal(56, await AwaitGenericValueTask(completed));
    }
}
