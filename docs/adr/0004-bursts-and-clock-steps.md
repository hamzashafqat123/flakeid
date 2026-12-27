# 4. Bursts and backward clock steps follow the same rule

**Context.** Two things make a generator run ahead of the clock: more than 4,096 IDs in a millisecond, and a clock that is set back. In both cases the last ID is later than "now". Using "now" again would repeat IDs.

**Decision.** One rule with two limits, measured by how far the next ID would be ahead of the clock:

| Ahead by | What happens |
|---|---|
| 0 to 5 ms | IDs continue, borrowed from the coming milliseconds |
| Up to 50 ms more | The call waits for the clock |
| Beyond that | Refused at once, with the reason |

A call waits for one second at most, whatever the clock does.

**Alternatives.**
- *Only wait, never borrow.* The strictest time order, and available as `MaxLeadMs = 0`. A burst of 5,000 then has to wait in the middle.
- *Borrow without limit.* Never waits, but under steady overload the times in the IDs drift away from real time.
- *Wait, however long it takes.* If the clock is an hour back, the service hangs for an hour without a word. Sonyflake had this reported as an issue.
- *Read only the monotonic clock after start.* Hides steps while the process runs, but not across a restart, and the IDs keep any error the clock had at start.

**Consequences.**
- The time in an ID can be up to 5 ms ahead of the clock.
- The default of 50 ms suits time services that adjust gradually. A leap second or a manual change is refused for as long as it lasts. A restarted process does not have to wait: it takes a number that has not been used in the hour that repeats.
