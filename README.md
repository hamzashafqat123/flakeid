# FlakeID

64-bit, time-ordered unique IDs for .NET 8, made by many servers without asking a central service for each one, and without ever repeating one.

[![CI](https://github.com/hamzashafqat123/flakeid/actions/workflows/ci.yml/badge.svg)](https://github.com/hamzashafqat123/flakeid/actions/workflows/ci.yml) [![License: MIT](https://img.shields.io/badge/License-MIT-0e4f4a.svg)](LICENSE)

![Demo page: one ID taken apart, and four processes competing for three node numbers](docs/screenshot.png)

This is a reference implementation, built to study one problem properly. It has not run in production.

Author: Hamza Shafqat · https://hamza-shafqat.pages.dev

## What it does

- Makes IDs like `263034742432076775`: 41 bits of time, 10 bits of node number, 12 bits of sequence. They fit in a database `bigint` and sort by time.
- Makes up to 4,096 IDs per millisecond on each node, from any number of threads, without a lock.
- Leases node numbers from SQLite (one machine) or PostgreSQL (many machines), so nobody has to hand them out.
- Refuses with a clear reason when the clock is wrong or the lease is lost.
- Comes as a library, an HTTP service with a batch endpoint, and a demo page.

**The guarantee:** no ID is given out twice, across threads, nodes, restarts and clock changes. It holds as long as the lease store does not forget what it confirmed. [Limits](#limits) says what else is outside it.

## Why it's interesting

- **All state is one 64-bit number that only goes up.** Time and sequence are packed so that "sequence full, next millisecond" is just "plus one". Threads claim values with compare-and-swap. The [generator](src/FlakeId.Core/FlakeGenerator.cs) explains why that is enough.
- **A lease is a range of ID times, not only a time limit.** A process can freeze after it checked its lease and before it uses it. No clock check closes that gap. Here the next holder of a node number starts where the previous range ended, so even an ID finished an hour late cannot collide.
- **Uniqueness does not depend on clocks.** Clocks only decide whether a node may issue and when a number is reused. One test runs with every clock broken.
- **Bursts and clock steps are one case.** In both, the last ID is ahead of the clock. The generator borrows up to 5 ms, waits up to 50 ms more, and refuses beyond that.
- **The first lock-free version lost to a lock.** With eight threads it ran at half the speed of the lock, because every failed swap read the clock again. The [benchmark](#benchmark) has the numbers before and after.

## Architecture

```mermaid
flowchart LR
    C[Clients] -->|"POST /ids/batch"| N1 & N2
    subgraph N1[Server 1]
        G1["Generator, node 0<br/>one 64-bit state"]
        K1[Lease keeper] -.->|end of range| G1
    end
    subgraph N2[Server 2]
        G2["Generator, node 1<br/>one 64-bit state"]
        K2[Lease keeper] -.->|end of range| G2
    end
    K1 & K2 -->|"every 10 s"| S[("Lease store<br/>one row per node number")]
```

Making an ID never touches the store. A background loop renews the lease every ten seconds. If the store is down, IDs continue until the lease of 30 seconds is nearly over.

| Project | Role |
|---|---|
| `FlakeId.Core` | Layout, generator, base 62, JSON converter. No I/O, no dependencies. Start with [`FlakeGenerator.cs`](src/FlakeId.Core/FlakeGenerator.cs). |
| `FlakeId.Leasing` | Node numbers: the [store](src/FlakeId.Leasing/SqlLeaseStore.cs) and the [loop that renews](src/FlakeId.Leasing/FlakeNode.cs). |
| `FlakeId.Service` | HTTP API and demo page. |

More detail: [design notes](docs/DESIGN.md) and the decision records on [the packed state](docs/adr/0001-one-packed-state-and-compare-and-swap.md), [leases](docs/adr/0002-a-lease-is-a-range-of-id-times.md), [the store](docs/adr/0003-leases-in-sql.md) and [bursts and clock steps](docs/adr/0004-bursts-and-clock-steps.md).

## Using it

```csharp
await using var store = SqlLeaseStore.Postgres("Host=db;Username=app;Password=...;Database=ids");
await using var node = new FlakeNode(store);
await node.StartAsync();

long id = node.Next();               // 263034742432076775
var batch = new long[500];
node.Fill(batch);                    // ascending
node.Layout.Decode(id);              // time 2026-12-27 20:06:09.545, node 1, sequence 999
Base62.Encode(id);                   // "0JQhW91pXlf", always 11 characters
```

`FlakeGenerator` also works alone if you assign node numbers yourself. You then have to make sure that they are unique and that a restart does not begin before the last ID.

**Return IDs as strings.** JavaScript numbers are exact only up to 2^53. The page above shows it live, and Node.js agrees:

```js
JSON.parse('{"id": 263034742432076775}').id    // 263034742432076770
263034742432076775 === 263034742432076776      // true
BigInt("263034742432076775")                   // 263034742432076775n
```

The API sends strings. `FlakeJsonConverter` does the same for your own types, and refuses to read an ID from a JSON number, because it may already be rounded.

**Base 62** uses the digits in ASCII order and a fixed length, so the texts sort like the numbers. Compare them byte by byte: use a binary or `C` collation in the database, not a language-aware one.

### Choosing a layout

The bits have to add up to 63. The top bit stays 0, so IDs are never negative.

| Time, node, sequence | Lasts | Nodes | IDs per ms and node | Good for |
|---|---|---|---|---|
| 41, 10, 12 (default) | 69 years | 1,024 | 4,096 | Most systems |
| 41, 14, 8 | 69 years | 16,384 | 256 | Many small processes |
| 43, 10, 10 | 278 years | 1,024 | 1,024 | Records kept for generations |
| 39, 10, 14 | 17 years | 1,024 | 16,384 | Very high rates. Plan the replacement now. |

Layouts with less than 39 bits for time are rejected. So is a process whose layout differs from the one the lease store was made for, because IDs of two layouts can collide. The epoch is 1 January 2025 and can be set.

## How I know it works

97 tests. They run on Windows and Linux, against a real SQLite file and a real PostgreSQL 16.

| Situation | Test |
|---|---|
| Threads | 8 threads take 24 million IDs from one generator while the clock is pushed back and forth under them. Every ID sets a bit in a 32 MB bitmap, and no bit is set twice. |
| Processes | 4 processes with 4 threads each write 20 million IDs to disk. Merging the 16 sorted files finds no repeat. Another 6 million go through PostgreSQL. |
| Freeze | A process is stopped by the operating system, another takes over its number, and the first is woken up. Its IDs lie before and after those of the other, never among them. |
| Crash | Processes are killed and restarted while they share two node numbers. |
| Clock set back | A process is killed and restarted with a clock one hour behind. It is refused, and continues when the clock is right. |
| Anything, in any order | 1,000 random schedules on virtual time: crashes, freezes, clock steps, lost answers, pauses in the middle of making an ID. Half of them with clocks that run at a fifth to five times real speed. CI runs 10,000. |
| Same rules, written simply | A plain sequential version must give exactly the same IDs and refusals on random clocks. |

**Breaking it on purpose.** `scripts/mutation-check.ps1` copies the source, breaks one rule at a time and runs the tests. All 14 changes were caught:

| Change | Failed tests | What went wrong |
|---|---|---|
| Plain write instead of compare-and-swap | 2 | 6,181,463 of 24 million IDs repeated |
| Follow the clock when it goes back | 15 | Repeated IDs |
| IDs may pass the end of the lease | 5 | A paused thread used the next holder's range |
| The new holder is not told where the old one ended | 6 | Repeated IDs |
| Release reports the clock, not the last ID | 3 | Repeated IDs after a burst |
| Close without blocking swaps in progress | 1 | An ID after the reported end |
| The deadline is not checked | 4 | Two nodes active on one number |
| No safety margin on the lease | 3 | Two nodes active on one number |
| A live number can be taken | 8 | Two nodes active on one number |
| Anybody can renew | 5 | The old holder came back |
| A release leaves the fence as it is | 1 | A late renewal brought the lease back |
| A renewal with an earlier clock lowers the mark | 1 | The mark went back |
| No limit on running ahead of the clock | 8 | IDs from the future |
| Refuse because of an old clock reading | 1 | Refusals without a reason |

The tests also found two real mistakes of mine. A second call to `DisposeAsync` returned before the first had released the node number, so the service could exit too early. And the first lock-free version was slower than a lock.

**Repeated runs.** The suite passed ten times in a row on Windows. On Linux it also passed once with every CPU thread kept busy, while a script stopped random test processes 129 times for up to three seconds.

## Benchmark

`dotnet run -c Release --project bench/FlakeId.Bench` on a laptop (Intel i5-8250U, 4 cores / 8 threads, 8 GB RAM, Windows 11) that was also doing other work. Each value is the median of 7 rounds of 2 million IDs.

The layout allows 4.1 million IDs per second and node. To see beyond that limit, the first part uses a clock that runs 1,000 times too fast.

| Threads | Lock-free | With a lock |
|---|---|---|
| 1 | 4.5 million/s | 4.4 million/s |
| 2 | 5.3 million/s | 3.2 million/s |
| 4 | 3.9 million/s | 1.8 million/s |
| 8 | 3.6 million/s | 2.5 million/s |
| 8, batches of 100 | 219.3 million/s | not measured |

On the real clock, one thread reaches the limit of the layout with 4.1 million per second, and eight threads made 3.5 million in this run and 4.1 million in an earlier, quieter one.

What this shows: reading two clocks costs far more than the swap or the lock, so a single thread gains nothing. More threads do not add speed either, because all of them change the same 8 bytes. Without a lock less is lost. If you need many IDs, ask for a batch.

The first version read the clock again after every failed swap. In that run, with eight threads, it made 2.5 million per second against 5.0 for the lock, and 2.3 million on the real clock, below what the layout allows. A retry now starts from the value that the failed swap returned.

Results differ by up to a factor of two between runs on this laptop. The order with four and eight threads was the same in both runs of the current version.

**Over HTTP**, with 16 clients on the same machine (`dotnet run -c Release --project bench/FlakeId.Bench -- http://localhost:8207`):

| Request | Requests per second | IDs per second | p50 | p99 |
|---|---|---|---|---|
| `POST /ids` | 13,776 | 13,776 | 0.91 ms | 3.66 ms |
| `POST /ids/batch?count=1000` | 4,086 | 4,086,453 | 3.31 ms | 12.36 ms |

With batches, the limit is the layout and not HTTP.

## Tech stack

C# 12, .NET 8, ASP.NET Core minimal APIs, SQLite, PostgreSQL 16, Npgsql, Swagger, xUnit, Docker, GitHub Actions. `FlakeId.Core` has no dependencies.

## API overview

Swagger UI is at `/swagger`.

| Method | Path | Purpose |
|---|---|---|
| POST | `/ids` | Make one ID, returned with its parts |
| POST | `/ids/batch?count=100` | Make 1 to 1,000 IDs in ascending order |
| GET | `/ids/{id}` | Take an ID apart |
| GET | `/ids/text/{text}` | The same for the base 62 form |
| GET | `/status` | Node number, lease and layout |
| GET | `/health` | 200 if this server can issue IDs, 503 if not |
| GET, POST | `/lab`, `/lab/{process}/...` | Demo page only. Switch off with `Flake__Lab=false`. |

Errors are `application/problem+json`. A refusal is a 503 with a `reason` such as `ClockMovedBack` or `LeaseExpired`, and a `Retry-After` header. If an answer gets lost, just ask again: unused IDs leave a gap and nothing else.

## Run locally

Needs only the .NET 8 SDK. From this folder in PowerShell:

```powershell
dotnet run -c Release --project src/FlakeId.Service
```

Open http://localhost:8207. The page makes its own traffic. Freeze a process, wait six seconds and wake it, or move its clock. Leases are kept in `data` in the build output folder.

With the service running, in a second window:

```powershell
Invoke-RestMethod -Method Post http://localhost:8207/ids
Invoke-RestMethod -Method Post "http://localhost:8207/ids/batch?count=5"
```

## Run tests

```powershell
dotnet test -c Release
```

The first run downloads PostgreSQL into `.postgres` in this folder (about 150 MB). Nothing is installed. To use a server you already have, set `FLAKEID_TEST_POSTGRES` to a connection string whose user may create databases. `FLAKEID_SIMULATIONS` sets the number of random schedules per test (500 by default).

The mutation check takes about seven minutes:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\mutation-check.ps1
```

## Run with Docker

```powershell
docker compose up --build
```

This starts PostgreSQL 16 and three nodes on ports 8207, 8217 and 8227. CI starts the same stack, asks all three for batches at the same time, kills one, starts it again, and compares all 600,000 IDs. The script for that is `scripts/check-unique.sh`.

## Project structure

```
src/      Core, Leasing, Service
tests/    FlakeId.Tests, and FlakeId.Worker, the process that the tests freeze and kill
bench/    FlakeId.Bench
scripts/  mutation check, uniqueness check across running servers
docs/     DESIGN.md, adr/
```

## Limits

- **A store that forgets can cause repeats.** That includes deleting the SQLite file, restoring an old backup, and failing over to a PostgreSQL replica that was behind. After any of these, stop all nodes for the length of one lease, or raise `free_at_ms`.
- **A copy of a running virtual machine repeats IDs**, and so does one restored from a snapshot with its memory. Restart the process after a restore.
- **Two live nodes on one number** are ruled out only while clocks tick at nearly the same speed and nobody sets the store's clock forward. If that fails, their IDs still differ, because their time ranges do.
- **A clock that is a few seconds ahead goes unnoticed.** Only a jump past the lease is refused. With SQLite the store has the same wrong clock, so a larger jump is followed at the next renewal.
- **A clock set back a lot stops a running node** until time catches up. A restart helps at once, unless all node numbers were used in the hour that repeats.
- **Few node numbers and many crashes** can leave a new process waiting for up to one lease.
- **Do not shard on the last bits.** At low rates the sequence is nearly always 0. Hash the ID first.
- **IDs are not secrets.** They show when and on which node a record was made.
- **No authentication.** Keep the service on a private network, and switch the lab off.

## Prior art

- [bwmarrin/snowflake](https://github.com/bwmarrin/snowflake), a popular Go package. I read its README, code and issues as a checklist. People there ask about repeated IDs from two machines with the same number or from making a new generator for each call ([#17](https://github.com/bwmarrin/snowflake/issues/17), [#39](https://github.com/bwmarrin/snowflake/issues/39)), clocks that go back ([#20](https://github.com/bwmarrin/snowflake/issues/20)), two layouts in one system ([#26](https://github.com/bwmarrin/snowflake/issues/26)), text that overflows when parsed ([#42](https://github.com/bwmarrin/snowflake/issues/42)) and text that does not sort like the number ([#59](https://github.com/bwmarrin/snowflake/pull/59)). It uses a mutex and the monotonic clock and leaves the node number to the caller. FlakeID leases the number, keeps a mark across restarts, and has a test for each of these cases.
- [Twitter's Snowflake](https://github.com/twitter-archive/snowflake/tree/b3f6a3c6ca8e1b6847baa6ff42bf72201e2c2231), the original. It promises only rough order between machines, and refuses while the clock is behind the last ID. I took over the layout. It tolerates no backward step at all; FlakeID hides small ones.
- [Sonyflake](https://github.com/sony/sonyflake) trades speed for lifetime and machines: 39 bits of 10 ms units, 16 bits of machine and 8 of sequence. That is 174 years and 65,536 machines, but 25,600 IDs per second each. By default the machine number comes from the private IP address. An [issue](https://github.com/sony/sonyflake/issues/39) about a call that blocks for hours after a clock step is why every wait here has a limit.
- Martin Kleppmann, [How to do distributed locking](https://martin.kleppmann.com/2016/02/08/how-to-do-distributed-locking.html), on why a lease alone cannot stop a paused process, and fencing tokens. Here the token is, in effect, the time inside the ID.

No code was copied from any of these.

## What I'd add next

- Metrics: time since the last renewal, refusals by reason, distance between the node's clock and the store's.
- Handing whole ranges to clients, so that one request covers thousands of IDs.
- A warning when the time bits have less than a few years left.

Hamza Shafqat · https://hamza-shafqat.pages.dev
