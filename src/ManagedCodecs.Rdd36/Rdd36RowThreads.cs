namespace ManagedCodecs.Rdd36;

/// <summary>
/// The threads that decode a picture's macroblock rows beside the calling one (<see cref="Rdd36Decoder.Threads"/>). They
/// stay for the next picture, asleep in between: the thread pool's took 0.5 to 1 ms to join in, of the 1.5 ms a 1080p
/// frame of the lowest bit rate takes on 4 (docs/decisions/2026-11-15-rdd36-decoder.md, Speed).
/// </summary>
/// <remarks>
/// The decoder has no Dispose: its threads end when it is flushed (<see cref="Stop"/>), so that a program that goes
/// through many files doesn't gather them, or after a while without a picture. The next picture starts new ones.
/// </remarks>
internal sealed class Rdd36RowThreads
{
    private readonly TimeSpan _idleTimeout;

    // Everything below it is read and written under it, and idle threads wait on it.
    private readonly object _lock = new();
    private readonly SemaphoreSlim _allDone = new(0);
    private Action? _work;
    private int _alive;
    private int _toStart;
    private int _working;
    private bool _isAwaited;
    private bool _stop;

    public Rdd36RowThreads()
        : this(TimeSpan.FromSeconds(2))
    {
    }

    internal Rdd36RowThreads(TimeSpan idleTimeout) => _idleTimeout = idleTimeout;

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
            new Thread(Loop) { IsBackground = true, Name = "RDD 36 rows" }.Start();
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
        while (true)
        {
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

            work();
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
