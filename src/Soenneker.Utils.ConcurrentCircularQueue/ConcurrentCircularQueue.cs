using Soenneker.Utils.ConcurrentCircularQueue.Abstract;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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

    private readonly AsyncLock? _asyncLock;

    public ConcurrentCircularQueue(int maxSize, bool locking = false)
    {
        if (maxSize <= 0)
            throw new ArgumentException("MaxSize must be greater than zero.", nameof(maxSize));

        _maxSize = maxSize;

        if (locking)
        {
            _asyncLock = new AsyncLock();
            _lockedQueue = new Queue<T>(maxSize);
        }
        else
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
        if ((typeof(T).IsPrimitive || typeof(T).IsEnum || typeof(T) == typeof(string)) && _asyncLock!.TryLock(out Releaser lease))
        {
            using (lease)
                return new ValueTask<bool>(_lockedQueue.Contains(item));
        }

        return ContainsLocked(item);
    }

    private async ValueTask<bool> ContainsLocked(T item)
    {
        using (await _asyncLock!.Lock().NoSync())
            return _lockedQueue!.Contains(item);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool QueueContains(T item)
    {
        if (!_concurrentQueue!.TryPeek(out T? head))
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

        _concurrentQueue!.Enqueue(item);

        int newCount = _count.Increment();

        // Ensure the queue size does not exceed maxSize (handles bursts/contended callers)
        while (newCount > _maxSize && _concurrentQueue.TryDequeue(out _))
        {
            newCount = _count.Decrement();
        }

        return ValueTask.CompletedTask;
    }

    private ValueTask EnqueueWithLock(T item)
    {
        if (!_asyncLock!.TryLock(out Releaser lease))
            return EnqueueContended(item);

        using (lease)
            EnqueueUnderLock(item);

        return ValueTask.CompletedTask;
    }

    private async ValueTask EnqueueContended(T item)
    {
        using (await _asyncLock!.Lock()
                                .NoSync())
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

        bool success = _concurrentQueue!.TryDequeue(out T? result);
        if (success)
            _count.Decrement();

        return new ValueTask<(bool success, T? result)>((success, result));
    }

    private ValueTask<(bool success, T? result)> TryDequeueWithLock()
    {
        if (!_asyncLock!.TryLock(out Releaser lease))
            return TryDequeueContended();

        using (lease)
        {
            bool success = _lockedQueue!.TryDequeue(out T? result);
            return new ValueTask<(bool success, T? result)>((success, result));
        }
    }

    private async ValueTask<(bool success, T? result)> TryDequeueContended()
    {
        using (await _asyncLock!.Lock()
                                .NoSync())
        {
            bool success = _lockedQueue!.TryDequeue(out T? result);
            return (success, result);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<int> Count()
    {
        if (_lockedQueue is null)
            return new ValueTask<int>(_count.Read());

        return CountWithLock();
    }

    private ValueTask<int> CountWithLock()
    {
        if (!_asyncLock!.TryLock(out Releaser lease))
            return CountContended();

        using (lease)
            return new ValueTask<int>(_lockedQueue!.Count);
    }

    private async ValueTask<int> CountContended()
    {
        using (await _asyncLock!.Lock()
                                .NoSync())
            return _lockedQueue!.Count;
    }
}
