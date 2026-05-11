# Defect Write-Up

As required by the challenge, one sentence per defect explaining what it was and why the fix is correct.

---

## Defect 1 — `SimpleObjectCache` used a non-thread-safe `Dictionary`

**File:** `src/dotnet.challenge.data/Cache/SimpleObjectCache.cs`

`Dictionary<TKey, TValue>` is not safe for concurrent reads and writes, under the 50-thread load in `ConcurrencyTests` it corrupts its internal state, causing lost writes and exceptions. Fixed by replacing it with `ConcurrentDictionary<TKey, TValue>`, which provides thread-safe get, add, and remove operations without external locking.

---

## Defect 2 — Race condition error in `TryReserveAsync` caused overselling

**File:** `src/dotnet.challenge.api/Services/InventoryService.cs`

The stock check (`product.Stock < quantity`) and the stock decrement were two separate, unsynchronised operations, so two threads could both read the same stock value, both pass the guard, and both decrement — resulting in negative stock (overselling). Fixed by wrapping the entire check-read-decrement sequence (and all other stock-mutating operations) inside a `SemaphoreSlim(1, 1)`, making the critical section atomic.

---

## Defect 3 — `IsExpired` compared UTC timestamps against local time

**File:** `src/dotnet.challenge.api/Services/InventoryService.cs`

All timestamps (`CreatedAt`, `ExpiresAt`) are stored as `DateTime.UtcNow`, but `IsExpired` compared them against `DateTime.Now` (local time); on any host whose timezone is not UTC this produces incorrect expiry decisions, reservations expire too early or too late. Fixed by changing the comparison to `DateTime.UtcNow`, keeping both sides on the same timezone.

---

## Defect 4 — Insufficient-stock response returned `200 OK` instead of `409 Conflict`

**File:** `src/dotnet.challenge.api/Controllers/ReservationsController.cs`

`ReservationsController.CreateReservation` returned `Ok(...)` for the `InsufficientStock` case, which is semantically wrong and violates the spec's explicit HTTP status-code table. Fixed by returning `Conflict(...)` (409), which correctly signals that the request is well-formed but cannot be fulfilled due to the current resource state.

---

## Defect 5 — `ReservationExpirySweeper` blocked the thread and ignored cancellation

**File:** `src/dotnet.challenge.api/Background/ReservationExpirySweeper.cs`

The sweeper loop used `Thread.Sleep` (which cannot be interrupted) and never checked `CancellationToken`, so the hosted service could not be stopped gracefully on application shutdown and occupied a thread-pool thread indefinitely. Fixed by converting the loop to `async`, using `await Task.Delay(interval, ct)` so the delay is cancellable, and checking `ct.IsCancellationRequested` at the top of each iteration.

---

## Defect 6 — `SimpleObjectCache.UpdateAsync` silently discarded writes for unknown keys

**File:** `src/dotnet.challenge.data/Cache/SimpleObjectCache.cs`

`UpdateAsync` only wrote the value if the key already existed (`ContainsKey` guard), silently doing nothing otherwise; any stock mutation against a key that was somehow missing would be lost with no error, violating the cache contract and making bugs invisible. Fixed by removing the guard and always assigning `_store[key] = value`, which is the correct upsert semantics that every caller expects.
