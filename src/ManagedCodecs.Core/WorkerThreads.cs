using System.Diagnostics;

namespace ManagedCodecs;

/// <summary>
/// Threads that share a decoder's work on a frame with the calling one (<c>Rdd36Decoder.Threads</c>'s,
/// <c>Mpeg2Decoder.Threads</c>'s and <c>AacDecoder.Threads</c>'s). They stay for the next frame, asleep in between: the thread pool's took 0.5 to 1 ms to join in,
/// of the 1.5 ms a 1080p RDD 36 frame of the lowest bit rate takes on 4 (docs/decisions/2026-11-15-rdd36-decoder.md, Speed).
/// </summary>
/// <remarks>
/// <para>
/// The decoders have no Dispose: the threads end when told to (<see cref="Stop"/>), so that a program that goes
/// through many files doesn't gather them, or after a while without work. The next work starts new ones.
/// </para>
/// <para>
/// Waking a thread takes about as long as a channel of sound does. Where the work is that short, a thread can look out for more
/// for a moment before it sleeps, but only while that pays: when its last wait was a short one. Between frames that come at the
/// pace of playback it sleeps at once.
/// </para>
/// </remarks>
internal sealed class WorkerThreads
{
    private readonly string _name;
    private readonly TimeSpan _idleTimeout;

    // How long a thread looks out for work before it sleeps, in Stopwatch ticks.
    private readonly long _spin;

    // Everything below it is read and written under it, and idle threads wait on it.
    private readonly object _lock = new();
    private readonly SemaphoreSlim _allDone = new(0);
    private Action? _work;
    private int _alive;
    private int _toStart;
    private int _working;
    private bool _isAwaited;
    private bool _stop;
    private int _spins;

    /// <param name="name">The threads' name.</param>
    /// <param name="idleTimeout">How long a thread waits for work before it ends.</param>
    /// <param name="spin">How long of that it looks out for work without sleeping, if its last wait was no longer than twice that.</param>
    public WorkerThreads(string name, TimeSpan idleTimeout, TimeSpan spin = default)
    {
        _name = name;
        _idleTimeout = idleTimeout;
        _spin = (long)(spin.TotalSeconds * Stopwatch.Frequency);
    }

    /// <summary>For tests: how many waits have begun by looking out for work.</summary>
    internal int Spins => Volatile.Read(ref _spins);

    /// <summary>The threads there are, at work or waiting for it.</summary>
    internal int Alive
    {
        get
        {
            lock (_lock)
            {
                return _alive;
            }
        }
    }

    /// <summary>
    /// Calls <paramref name="work"/> on this thread and on up to <paramref name="others"/> more, and returns when every
    /// call has. The work is shared out by the calls themselves, so when this thread's returns there is none left to
    /// begin, and a thread that has not begun by then is not waited for. It must not throw. One call at a time.
    /// </summary>
    public void Run(Action work, int others)
    {
        int missing;
        lock (_lock)
        {
            _work = work;
            _toStart = others;
            _stop = false;
            missing = others - _alive;
            _alive = Math.Max(_alive, others);
            Monitor.PulseAll(_lock);
        }

        for (int i = 0; i < missing; i++)
        {
            new Thread(Loop) { IsBackground = true, Name = _name }.Start();
        }

        work();
        lock (_lock)
        {
            _toStart = 0;
            _work = null;
            if (_working == 0)
            {
                return;
            }

            _isAwaited = true;
        }

        _allDone.Wait();
    }

    /// <summary>Ends the threads, none of which has work between two calls of <see cref="Run"/>.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stop = true;
            Monitor.PulseAll(_lock);
        }
    }

    private void Loop()
    {
        // When the last work ended (never, for a new thread), and whether it had come soon after the one before.
        long idleSince = 0;
        bool soon = false;
        while (true)
        {
            if (soon)
            {
                Interlocked.Increment(ref _spins);
                while (Volatile.Read(ref _toStart) == 0 && Stopwatch.GetTimestamp() - idleSince < _spin)
                {
                    Thread.SpinWait(10);
                }
            }

            Action work;
            lock (_lock)
            {
                while (_toStart == 0)
                {
                    if (_stop || (!Monitor.Wait(_lock, _idleTimeout) && _toStart == 0))
                    {
                        _alive--;
                        return;
                    }
                }

                _toStart--;
                _working++;
                work = _work!;
            }

            soon = Stopwatch.GetTimestamp() - idleSince < 2 * _spin;
            work();
            idleSince = Stopwatch.GetTimestamp();
            lock (_lock)
            {
                _working--;
                if (_working == 0 && _isAwaited)
                {
                    _isAwaited = false;
                    _allDone.Release();
                }
            }
        }
    }
}
