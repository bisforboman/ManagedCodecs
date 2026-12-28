using System.Diagnostics;
using ManagedCodecs.Rdd36;

namespace ManagedCodecs.Tests.Rdd36;

/// <summary>The threads beside the calling one that decode an RDD 36 picture's rows (<see cref="Rdd36RowThreads"/>).</summary>
public class Rdd36RowThreadsTests
{
    [Fact]
    public void ReturnsWhenNoCallIsLeft()
    {
        // Work of a few microseconds, so that threads are often late: one that begins after Run has returned, or is
        // still at work then, shows in the counts.
        var threads = new Rdd36RowThreads();
        var random = new Random(1);
        for (int round = 0; round < 3000; round++)
        {
            int items = random.Next(1, 40);
            int others = random.Next(1, 5);
            int next = -1;
            int done = 0;
            int calls = 0;
            int inside = 0;
            bool returned = false;
            bool late = false;
            threads.Run(
                () =>
                {
                    Interlocked.Increment(ref inside);
                    Interlocked.Increment(ref calls);
                    late |= Volatile.Read(ref returned);
                    while (Interlocked.Increment(ref next) < items)
                    {
                        Thread.SpinWait(20);
                        Interlocked.Increment(ref done);
                    }

                    Interlocked.Decrement(ref inside);
                },
                others);
            Volatile.Write(ref returned, true);
            Assert.Equal((items, 0, false), (done, Volatile.Read(ref inside), late));
            Assert.InRange(calls, 1, others + 1);
        }

        Assert.InRange(threads.Alive, 1, 4);
    }

    [Fact]
    public void WorksOnAsManyThreadsAsAsked()
    {
        // Each call waits for the others, which only comes to an end with all four at once.
        var threads = new Rdd36RowThreads();
        for (int round = 0; round < 20; round++)
        {
            using var together = new Barrier(4);
            int met = 0;
            threads.Run(
                () =>
                {
                    if (together.SignalAndWait(TimeSpan.FromSeconds(30)))
                    {
                        Interlocked.Increment(ref met);
                    }
                },
                3);
            Assert.Equal(4, met);
            Assert.Equal(3, threads.Alive);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ItsThreadsEndWithoutWorkOrWhenStoppedAndStartAgain(bool stopped)
    {
        var threads = new Rdd36RowThreads(stopped ? TimeSpan.FromHours(1) : TimeSpan.FromMilliseconds(20));
        for (int round = 0; round < 3; round++)
        {
            using var together = new Barrier(3);
            threads.Run(() => Assert.True(together.SignalAndWait(TimeSpan.FromSeconds(30))), 2);
            if (stopped)
            {
                threads.Stop();
            }

            var watch = Stopwatch.StartNew();
            while (threads.Alive > 0)
            {
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "The threads did not end.");
                Thread.Sleep(5);
            }
        }
    }

    [Fact]
    public void WorksRightAfterItIsStopped()
    {
        // The threads told to end may not have by then: they are at hand, or new ones take their place.
        var threads = new Rdd36RowThreads();
        for (int round = 0; round < 500; round++)
        {
            using var together = new Barrier(3);
            int met = 0;
            threads.Run(
                () =>
                {
                    if (together.SignalAndWait(TimeSpan.FromSeconds(30)))
                    {
                        Interlocked.Increment(ref met);
                    }
                },
                2);
            Assert.Equal(3, met);
            threads.Stop();
        }

        // Once there is work again, they stay for the next.
        using var both = new Barrier(3);
        threads.Run(() => both.SignalAndWait(TimeSpan.FromSeconds(30)), 2);
        Thread.Sleep(100);
        Assert.Equal(2, threads.Alive);
    }
}
