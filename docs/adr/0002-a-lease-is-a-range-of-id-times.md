# 2. A lease covers a range of ID times

**Context.** Two live nodes must never use the same number. The usual lease says "yours until 12:00:30", and the holder checks its clock before it acts. That has a well-known hole: the process can be paused between the check and the act. It then acts after somebody else got the lease. A fencing token closes the hole when a storage server can check the token on every write. IDs have no such server. Nobody sees them before they are used.

**Decision.** The lease store keeps one time per number, `free_at_ms`, with two meanings:
1. Nobody else may take the number before this time.
2. Every ID made with this number so far has an earlier time inside it.

The next holder may only make IDs from that time on, and the current holder only IDs before it. The ranges of two holders cannot overlap, so the fence is part of the ID. A thread that wakes up late can only finish an ID from its own range.

This gives two layers:

| Layer | Stops | Depends on |
|---|---|---|
| Range of ID times | A repeated ID | The store remembering what it confirmed |
| Deadline on the monotonic clock, 10% before the lease ends, counted from before the request was sent | Two nodes issuing with one number at the same time | Clocks ticking within 10% of each other, and the store's clock not being set forward |

The fence number is still there. Renewing and releasing need the current one, so an old holder cannot disturb a new one.

**Alternatives.**
- *Only a deadline.* Leaves the hole described above.
- *Ask the store for every ID.* No clocks needed, but it is the coordination this design exists to avoid.
- *Node numbers from the IP address or host name.* No store at all. Addresses get reused and hashes collide, and nothing notices.

**Consequences.**
- Clocks decide how soon a number can be reused and whether a node may issue. They do not decide whether IDs are unique. A test runs with clocks that are wrong by a factor of up to 25 to each other.
- One stored number does the job of both a lease expiry and a high-water mark, so a restart with an earlier clock is covered by the same rule.
- The store has to be durable. See record 3.
