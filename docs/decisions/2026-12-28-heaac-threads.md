# HE-AAC's threads look out for work before they sleep (2026-12-28)

`AacDecoder.Threads` put an HE-AAC frame's channels through the filterbank and SBR with `Parallel.For`. RDD 36's rows had gained
from threads of the decoder's own ([2026-11-15-rdd36-decoder.md](2026-11-15-rdd36-decoder.md), Speed), so the same was
measured here: a 4-core cloud VM (x64), 4 threads, samples joined to themselves 50 times, medians of 11 or 12 runs in rotating order,
as times one thread's speed (192 µs a frame of 5.1, 75 of stereo).

| | 5.1 | Stereo |
|---|---|---|
| The thread pool | 1.4 to 1.5 | 0.9 to 1.0 |
| Own threads, asleep between frames | 1.35 | 1.1 |
| Own threads that spin 50 µs first | 1.6 | 1.45 |
| Own threads that spin 200 µs first | 1.9 to 2.0 | 1.45 |
| The same, only after a short wait | 2.0 to 2.1 | 1.45 |

On GitHub's runners (`compare.yml`, medians of 7), the new build's time over the old one's, `mcdec`'s last loop:

| | 5.1 | Stereo |
|---|---|---|
| ARM64, 4 threads (3 runs) | 0.71 | 0.85 to 0.86 |
| x64, 4 threads (3 runs, 3 processors) | 0.77 to 0.92 | 0.58 to 0.70 |
| ARM64, 2 threads | 1.03 | 0.89 |
| x64, 2 threads | 0.67 | 0.55 |

5.1 with 2 threads on ARM64 is the one that gained nothing: the pool did well there. The first of these runs timed files of 1000 frames
and showed a gain of only 1 to 14% for 5.1 on ARM64: too few for the new threads to settle, so `tools/bench.py --threads` joins longer ones since.

A channel is some 35 µs of work, and waking a thread takes longer than that. So `WorkerThreads` (Core), which both decoders
use, can look out for work for a while before a thread sleeps.

- **Only while it pays**: a thread spins after a wait of less than twice the 0.2 ms, which frames decoded one after the other give and
  frames played (43 ms apart) don't. With 10 ms between packets, spinning always took 1.5 s of processor time for 1,000 frames of
  5.1, spinning after short waits 1.0, the pool 1.0 and one thread 0.7.
- **Its cost**: decoding 5.1 as fast as it goes takes 4.2 s of processor time where the pool took 3.0 and one thread 2.3. Stereo takes less than
  with the pool (1.8 against 2.9).
- **Not for RDD 36**: its rows are longer work, and its threads sleep.
- **No more threads than processors**, as the pool had it: a thread that spins without a processor of its own holds up the
  one it waits for.
- **They end after 0.2 seconds** without a frame. `IAudioDecoder` has no `Flush` to end them at, and RDD 36's two seconds
  would gather the threads of the decoders a program has done with. A thread started anew costs about what a wake does.
