# 1. One packed state, changed by compare-and-swap

**Context.** A generator has to remember two things: the last millisecond it used and the last sequence number in it. Many threads change them at once. If the two are separate fields, a thread can see a new time with an old sequence.

**Decision.** Pack both into one 64-bit number, the *position*: milliseconds in the upper bits, sequence in the lower ones. Positions are consecutive integers, so "sequence full, go to the next millisecond" is just "add one". The next position is `max(state, clock)`. A thread claims one or many positions with a single compare-and-swap. The node number is not in the state, because it never changes in the life of a generator. That leaves the top bit free to mean "closed".

**Alternatives.**
- *A lock.* Correct and simple, and as fast with one thread (see the benchmark). But a thread that the scheduler stops while it holds the lock stops all others, and closing needs the same lock.
- *Atomic add on a sequence, with a separate time.* Needs care when the sequence overflows while the time changes. That is where such generators tend to go wrong.
- *One generator per thread.* No contention, but it spends node numbers or sequence bits on threads.

**Consequences.**
- The argument for uniqueness fits in one sentence: the state only goes up, and each step up belongs to one thread.
- A batch costs one swap instead of one per ID.
- Closing is one atomic operation that returns the exact end, so a clean shutdown can give the node number back at once.
- Under contention, swaps fail and are repeated. In the first version each retry also read the clock again. With eight threads that made it half as fast as the lock. Now a retry starts from the value the failed swap returned and keeps the clock reading.
