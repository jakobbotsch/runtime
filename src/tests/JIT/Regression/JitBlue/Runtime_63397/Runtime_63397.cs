// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using Xunit;

public static unsafe class Runtime_63397
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void B(void* pointer)
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        *(byte*)pointer = 73;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void A(ref byte value)
    {
        fixed (void* pointer = &value)
        {
            B(pointer);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BOffset(void* before, nint offset)
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        ((byte*)before)[offset] = 73;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InvariantOffset(ref byte value, nint offset)
    {
        fixed (byte* pointer = &value)
        {
            byte* before = pointer + offset;
            BOffset(before, -offset);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte OffsetAndReturn(ref byte value, bool earlyReturn)
    {
        fixed (byte* pointer = &value)
        {
            byte* before = pointer - 64;
            BOffset(before, 64);
            if (earlyReturn)
            {
                BOffset(before, 64);
                return before[64];
            }

            BOffset(before, 64);
            return before[64];
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Nested(ref byte first, ref byte second)
    {
        fixed (byte* p = &first)
        {
            fixed (byte* q = &second)
            {
                B(p);
                B(q);
            }

            B(p);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BChecked(void* pointer, ref byte value)
    {
        B(pointer);
        Assert.Equal(73, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BranchJoin(ref byte value, bool branch)
    {
        fixed (byte* pointer = &value)
        {
            if (branch)
            {
                object keepAlive = new object();
                BChecked(pointer, ref value);
                GC.KeepAlive(keepAlive);
            }

            B(pointer);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ArrayFallback(byte[] array)
    {
        fixed (byte* pointer = array)
        {
            B(pointer);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public static void PinnedPointersSurviveManagedCalls(bool earlyReturn)
    {
        byte[] first = new byte[64];
        byte[] second = new byte[64];
        A(ref first[16]);
        Assert.Equal(73, first[16]);
        first[16] = 0;
        Assert.Equal(73, OffsetAndReturn(ref first[0], earlyReturn));
        Assert.Equal(73, first[0]);
        first[0] = 0;
        InvariantOffset(ref first[0], 64);
        Assert.Equal(73, first[0]);
        first[0] = 0;
        InvariantOffset(ref first[0], -64);
        Assert.Equal(73, first[0]);
        first[16] = 0;
        Nested(ref first[16], ref second[16]);
        Assert.Equal(73, first[16]);
        Assert.Equal(73, second[16]);
        first[16] = 0;
        BranchJoin(ref first[16], earlyReturn);
        Assert.Equal(73, first[16]);
        ArrayFallback(second);
        Assert.Equal(73, second[0]);
    }
}
