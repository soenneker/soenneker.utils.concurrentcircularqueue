using Soenneker.Utils.ConcurrentCircularQueue.Abstract;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Asyncs.Locks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Atomics.ValueInts;

namespace Soenneker.Utils.ConcurrentCircularQueue;

public sealed class ConcurrentCircularQueue<T> : IConcurrentCircularQueue<T>
{
    private readonly ConcurrentQueue<T>? _concurrentQueue;
    private readonly Queue<T>? _lockedQueue;
    private readonly int _maxSize;
    private ValueAtomicInt _count;

    // Only unlocked single-reference queues use the slot. Other unlocked
    // queues use ConcurrentQueue<T>, and locked queues always store an AsyncLock here.
    private object? _slotOrLock;
    private static readonly object _nullItem = new();
    private AsyncLock Gate => (AsyncLock)_slotOrLock!;

    public ConcurrentCircularQueue(int maxSize, bool locking = false)
    {
        if (maxSize <= 0)
            throw new ArgumentException("MaxSize must be greater than zero.", nameof(maxSize));

        _maxSize = maxSize;

        if (locking)
        {
            _slotOrLock = new AsyncLock();
            _lockedQueue = new Queue<T>(maxSize);
        }
        else if (maxSize != 1 || typeof(T).IsValueType)
        {
            _concurrentQueue = new ConcurrentQueue<T>();
        }

        _count = new ValueAtomicInt(0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<bool> Contains(T item)
    {
        if (_lockedQueue is null)
            return new ValueTask<bool>(QueueContains(item));

        // User-defined equality can throw or change the execution context. Keep
        // those comparisons inside the async method, even when the lock is free.
        if ((typeof(T).IsPrimitive || typeof(T).IsEnum || typeof(T) == typeof(string)) && Gate.TryLock(out Releaser lease))
        {
            using (lease)
                return new ValueTask<bool>(_lockedQueue.Contains(item));
        }

        return ContainsLocked(item);
    }

    private async ValueTask<bool> ContainsLocked(T item)
    {
        using (await Gate.Lock().NoSync())
            return _lockedQueue!.Contains(item);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool QueueContains(T item)
    {
        if (_concurrentQueue is null)
        {
            object? slot = Volatile.Read(ref _slotOrLock);
            return slot is not null && EqualityComparer<T>.Default.Equals(Decode(slot), item);
        }

        if (!_concurrentQueue.TryPeek(out T? head))
            return false;

        var comparer = EqualityComparer<T>.Default;
        if (comparer.Equals(head, item))
            return true;

        // At capacity one the observed head is the entire logical queue.
        if (_maxSize == 1)
            return false;

        // The head may change before enumeration. Search the full snapshot.
        foreach (T current in _concurrentQueue)
        {
            if (comparer.Equals(current, item))
                return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask Enqueue(T item)
    {
        if (_lockedQueue is not null)
            return EnqueueWithLock(item);

        if (_concurrentQueue is null)
        {
            Volatile.Write(ref _slotOrLock, (object?)item ?? _nullItem);
            return ValueTask.CompletedTask;
        }

        _concurrentQueue.Enqueue(item);

        int newCount = _count.Increment();

        // Ensure the queue size does not exceed maxSize (handles bursts/contended callers)
        while (newCount > _maxSize && _concurrentQueue.TryDequeue(out _))
        {
            newCount = _count.Decrement();
        }

        return ValueTask.CompletedTask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask EnqueueWithLock(T item)
    {
        if (!Gate.TryLock(out Releaser lease))
            return EnqueueContended(item);

        using (lease)
            EnqueueUnderLock(item);

        return ValueTask.CompletedTask;
    }

    private async ValueTask EnqueueContended(T item)
    {
        using (await Gate.Lock().NoSync())
            EnqueueUnderLock(item);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnqueueUnderLock(T item)
    {
        Queue<T> queue = _lockedQueue!;
        if (queue.Count == _maxSize)
            queue.Dequeue();

        queue.Enqueue(item);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<(bool success, T? result)> TryDequeue()
    {
        if (_lockedQueue is not null)
            return TryDequeueWithLock();

        if (_concurrentQueue is null)
        {
            object? slot = Interlocked.Exchange(ref _slotOrLock, null);
            return new ValueTask<(bool, T?)>((slot is not null, slot is null ? default : Decode(slot)));
        }

        bool success = _concurrentQueue.TryDequeue(out T? result);
        if (success)
            _count.Decrement();

        return new ValueTask<(bool success, T? result)>((success, result));
    }

    private static T? Decode(object slot) => ReferenceEquals(slot, _nullItem) ? default : (T)slot;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<(bool success, T? result)> TryDequeueWithLock()
    {
        if (!Gate.TryLock(out Releaser lease))
            return TryDequeueContended();

        using (lease)
        {
            bool success = _lockedQueue!.TryDequeue(out T? result);
            return new ValueTask<(bool success, T? result)>((success, result));
        }
    }

    private async ValueTask<(bool success, T? result)> TryDequeueContended()
    {
        using (await Gate.Lock().NoSync())
        {
            bool success = _lockedQueue!.TryDequeue(out T? result);
            return (success, result);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<int> Count()
    {
        if (_concurrentQueue is not null)
            return new ValueTask<int>(_count.Read());

        if (_lockedQueue is not null)
            return CountWithLock();

        return new ValueTask<int>(Volatile.Read(ref _slotOrLock) is null ? 0 : 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask<int> CountWithLock()
    {
        if (!Gate.TryLock(out Releaser lease))
            return CountContended();

        using (lease)
            return new ValueTask<int>(_lockedQueue!.Count);
    }

    private async ValueTask<int> CountContended()
    {
        using (await Gate.Lock().NoSync())
            return _lockedQueue!.Count;
    }
}
