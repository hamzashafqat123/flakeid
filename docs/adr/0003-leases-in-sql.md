# 3. Leases live in SQL: SQLite on one machine, PostgreSQL across machines

**Context.** The lease store is asked once per node every ten seconds. Speed hardly matters. What matters is that a confirmed answer is never forgotten, because a forgotten mark can lead to a repeated ID.

**Decision.** One small class with SQL that both databases understand. Taking, renewing and releasing a number are one `UPDATE` each. PostgreSQL is for several machines, SQLite for several processes on one. The same tests run against both, and against a real PostgreSQL server in CI.

Expiry is judged by one clock: that of the PostgreSQL server, or that of the one machine with the SQLite file. `synchronous_commit` is switched on by the store itself, and SQLite keeps its default of flushing every commit.

**Alternatives.**
- *Redis.* Popular for leases. With its usual settings it can lose the last second of writes in a crash, and a replica can take over without the latest marks.
- *ZooKeeper or etcd.* Made for this, and a good choice where one is already running. A lot to operate for one row every ten seconds.
- *A file per node on its own disk.* Protects one node against its own clock, but cannot stop two nodes from picking the same number.

**Consequences.**
- When the store is down, IDs keep coming until the lease runs out (27 of 30 seconds by default, counted from the last renewal). After that the node refuses.
- Restoring an old backup, or failing over to a PostgreSQL replica that was behind, can bring back old marks. After either, wait out one full lease with all nodes stopped, or raise `free_at_ms` by hand. Use synchronous replication to avoid the question.
- A SQLite file on a network share is not supported, because file locks are not reliable there.
