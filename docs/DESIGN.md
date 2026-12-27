# FlakeID design notes

## The problem

Give every record an ID that fits in 64 bits, sorts roughly by time, and is never given out twice, without asking a central service for each one. "Never" has to hold with many threads and many machines, after crashes and restarts, when a process freezes, and when somebody changes the clock.

## The approach

An ID is `time | node | sequence`. Two IDs can only be equal if all three parts are. That splits the problem in two:

1. **Within one node**, the pair (time, sequence) is one 64-bit counter that only goes up. Threads claim values with compare-and-swap. The clock can push the counter forward, never back.
2. **Between nodes**, a lease store hands out the node number together with a range of ID times. Ranges of one number never overlap, so it does not matter whether two holders overlap in real time.

| Layer | Where | Job |
|---|---|---|
| Core | `FlakeId.Core/FlakeGenerator.cs` | The counter, the clock rules, the end of the lease. No I/O, no dependencies. |
| Leases | `FlakeId.Leasing` | Rows in SQLite or PostgreSQL, and the loop that renews. |
| Service | `FlakeId.Service` | HTTP API and demo page. |

## Data model

`flake_nodes`, one row for each possible node number:

| Column | Meaning |
|---|---|
| `node` | 0 to 1023 |
| `fence` | Goes up when the number changes hands |
| `free_at_ms` | Nobody else before this time. All IDs so far are earlier. |
| `from_ms` | Where the current holder started |
| `owner` | For people. Decides nothing. |

`flake_layout`, one row: node bits, sequence bits, epoch. A process with another layout is refused, because IDs of two layouts can collide.

## A process freezes and loses its number

```mermaid
sequenceDiagram
    participant A as Process A
    participant S as Lease store
    participant B as Process B
    A->>S: take a number
    S-->>A: number 7, fence 1, ID times before 12:00:30
    A->>A: IDs from 12:00:00 on
    Note over A: frozen at 12:00:05, in the middle of making an ID
    B->>S: take number 7
    S-->>B: no, not before 12:00:30
    Note over S: 12:00:30
    B->>S: take number 7
    S-->>B: number 7, fence 2, ID times from 12:00:30
    B->>B: IDs from 12:00:30 on
    Note over A: wakes up at 12:01:00
    A->>A: the ID it was making: only possible with a time before 12:00:30
    A->>A: every other call: refused, deadline passed
    A->>S: renew number 7, fence 1
    S-->>A: no, the fence is 2 now
    A->>S: take a number
```

## What happens when

| Event | Behaviour |
|---|---|
| More than 4,096 IDs in a millisecond | Up to 5 ms are borrowed, then calls wait |
| Clock steps back a little | Not noticed (up to 5 ms) or waited out (up to 55 ms) |
| Clock steps back a lot | Refused until it catches up. A restart takes another number and continues. |
| Clock jumps ahead, past the lease | Refused. If the lease store has the same wrong clock (SQLite), the next renewal follows it and IDs get the wrong time. |
| Restart with an earlier clock | Numbers used after that time are not available. Others are. |
| Crash | The number is blocked until its lease ends. The restarted process takes another. |
| Clean shutdown | The number is free as soon as the last ID's millisecond is over |
| Lease store down | IDs continue until the lease ends, then 503 |
| Answer from the store lost | The mark is higher than the node knows. Costs time, never an ID. |
| All numbers taken | The process starts, answers 503 and keeps asking |

## Assumptions

1. **The store does not forget.** A commit it confirmed survives.
2. **Memory is not cloned.** A virtual machine restored from a snapshot, or copied while running, holds a second copy of the same state. No generator that works on its own can notice that.
3. **All writers use the lease store.** A process with a hand-picked number is outside the guarantee.

Clocks are not on this list. If they are wrong, nodes refuse or wait, and numbers may change hands early, but IDs stay unique.

## Trade-offs

- **Uniqueness over availability.** When in doubt, a node refuses.
- **Lease time.** Longer leases survive longer outages of the store. Shorter ones free the numbers of crashed processes sooner.
- **Order is rough.** IDs of one node go up strictly. Between nodes, order is as good as their clocks, plus up to 5 ms.
- **IDs tell something.** Anyone can read from them when a record was made and by which node. Do not use them as secrets.

## At 100 times the scale

1. The limit is 4.1 million IDs per second and node, and 1,024 nodes. Few systems need more, but many short-lived processes would run out of node numbers. Then run FlakeID as a service with few nodes, or move bits from sequence to node.
2. Hand whole ranges to clients, so that one request covers thousands of IDs.
3. Give each data centre its own store and its own range of numbers (`FirstNode`, `LastNode`), so that none depends on another.
4. Add metrics: time since the last renewal, refusals by reason, and how far each clock is from the store's.
