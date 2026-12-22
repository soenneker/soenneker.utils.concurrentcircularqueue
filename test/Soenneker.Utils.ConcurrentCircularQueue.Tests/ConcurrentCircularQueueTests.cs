using AwesomeAssertions;
using System;
using System.Threading.Tasks;
using System.Threading;

namespace Soenneker.Utils.ConcurrentCircularQueue.Tests;

public class ConcurrentCircularQueueTests
{
    [Test]
    public async Task Single_slot_distinguishes_empty_null_and_the_queue_itself()
    {
        var queue = new ConcurrentCircularQueue<object?>(1);
        (await queue.Contains(null)).Should().BeFalse();
        await queue.Enqueue(null);
        (await queue.TryDequeue()).Should().Be((true, (object?)null));
        await queue.Enqueue(queue);
        (await queue.Contains(queue)).Should().BeTrue();
        (await queue.TryDequeue()).result.Should().BeSameAs(queue);
        (await queue.Count()).Should().Be(0);
    }

    [Test]
    public async Task Single_slot_allows_only_one_consumer_to_claim_an_item()
    {
        var queue = new ConcurrentCircularQueue<string>(1);
        await queue.Enqueue("only");
        int claimed = 0;
        Parallel.For(0, 64, _ =>
        {
            if (queue.TryDequeue().Result.success)
                Interlocked.Increment(ref claimed);
        });
        claimed.Should().Be(1);
        (await queue.Count()).Should().Be(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Single_slot_overwrites_previous_value(bool locking)
    {
        var queue = new ConcurrentCircularQueue<string?>(1, locking);
        await queue.Enqueue("first");
        await queue.Enqueue(null);

        (await queue.Contains("first")).Should().BeFalse();
        (await queue.Contains(null)).Should().BeTrue();
        (await queue.Count()).Should().Be(1);
        (await queue.TryDequeue()).Should().Be((true, (string?)null));
        (await queue.Count()).Should().Be(0);
    }

    [Test]
    public async Task Locked_queue_keeps_every_item_under_contention()
    {
        const int workers = 8;
        const int batchSize = 256;
        var queue = new ConcurrentCircularQueue<int>(workers * batchSize, locking: true);
        var tasks = new Task[workers];
        for (int i = 0; i < workers; i++)
        {
            int start = i * batchSize;
            tasks[i] = Task.Run(async () =>
            {
                for (int j = 0; j < batchSize; j++)
                    await queue.Enqueue(start + j);
            });
        }

        await Task.WhenAll(tasks);
        (await queue.Count()).Should().Be(workers * batchSize);
        var seen = new bool[workers * batchSize];
        for (int i = 0; i < seen.Length; i++)
        {
            var (success, value) = await queue.TryDequeue();
            success.Should().BeTrue();
            seen[value].Should().BeFalse();
            seen[value] = true;
        }

        (await queue.Count()).Should().Be(0);
    }

    [Test]
    public async ValueTask Enqueue_AddsItemToQueue(CancellationToken cancellationToken)
    {
        // Arrange
        var queue = new ConcurrentCircularQueue<int>(3);

        // Act
        await queue.Enqueue(1);

        // Assert
        (await queue.Count()).Should().Be(1);
    }

    [Test]
    public async ValueTask Enqueue_WithMaxSize_RemovesOldestItem(CancellationToken cancellationToken)
    {
        // Arrange
        var queue = new ConcurrentCircularQueue<int>(2);
        await queue.Enqueue(1);
        await queue.Enqueue(2);

        // Act
        await queue.Enqueue(3);

        // Assert
        (await queue.Count()).Should().Be(2);
        (await queue.Contains(1)).Should().BeFalse(); // Oldest item should be removed
    }

    [Test]
    public async ValueTask TryDequeue_RemovesItemFromQueue(CancellationToken cancellationToken)
    {
        // Arrange
        var queue = new ConcurrentCircularQueue<int>(3);
        await queue.Enqueue(1);

        // Act
        (bool success, int result) = await queue.TryDequeue();

        // Assert
        success.Should().BeTrue();
        result.Should().Be(1);
        (await queue.Count()).Should().Be(0);
    }

    [Test]
    public async ValueTask TryDequeue_ReturnsFalse_WhenQueueIsEmpty(CancellationToken cancellationToken)
    {
        // Arrange
        var queue = new ConcurrentCircularQueue<int>(3);

        // Act
        (bool success, int result) = await queue.TryDequeue();

        // Assert
        success.Should().BeFalse();
        result.Should().Be(default(int)); // Default value when dequeue fails
        (await queue.Count()).Should().Be(0);
    }

    [Test]
    public void Enqueue_WithZeroMaxSize_ThrowsArgumentException()
    {
        // Act & Assert
        Assert.Throws<ArgumentException>(() => new ConcurrentCircularQueue<int>(0));
    }

    [Test]
    public async ValueTask Contains_ReturnsTrue_WhenItemExists(CancellationToken cancellationToken)
    {
        // Arrange
        var queue = new ConcurrentCircularQueue<int>(3);
        await queue.Enqueue(1);

        // Act & Assert
        (await queue.Contains(1)).Should().BeTrue();
    }

    [Test]
    public async ValueTask Contains_ReturnsFalse_WhenItemDoesNotExist(CancellationToken cancellationToken)
    {
        // Arrange
        var queue = new ConcurrentCircularQueue<int>(3);
        await queue.Enqueue(1);

        // Act & Assert
        (await queue.Contains(2)).Should().BeFalse();
    }

    [Test]
    public async Task Empty_queue_can_be_reused_after_contains()
    {
        var queue = new ConcurrentCircularQueue<int>(2);
        (await queue.Contains(1)).Should().BeFalse();
        await queue.Enqueue(1);
        (await queue.Contains(1)).Should().BeTrue();
        await queue.TryDequeue();
        (await queue.Contains(1)).Should().BeFalse();
    }
}
