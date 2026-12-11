# Sessions have one identity, parts have one classification

## Status

Accepted (2026-12-09).

## Context

Session storage grew three answering points. A session is addressed by a folder-path string in some methods and by a `SessionRecord` in others, so nine call sites resolve, then lock, then load in their own order. Four modules each decide whether a part's playlist is usable, and one of them carries a comment asking the next reader to keep two files in step. The timeline cache opens the record store itself to read a session's chat lead-in and ad breaks, so testing timeline assembly needs real SQLite as well as real media. Each choice was reasonable when it was made; together they make "what a session is" and "what a usable part is" four-place edits.

## Decision

- **A session has one identity.** `SessionScope(channel, id, folder)` is the sole argument the session store's path-addressed half takes, and the record-addressed half takes it too. `SessionStore.ScopeOf(record)` builds it from the recordings root the store already holds, rejecting an unsafe id once, where the scope is built.
- **Parts are classified once.** `SessionParts` observes a session folder's part playlists, reads and parses them, and gives each one a Part health — `Healthy`, `Empty`, `Malformed` or `Unreadable` — and never logs one: the verdict is the signal, and each caller decides whether a failure is a warning, a retry or an exception. Callers keep their own reaction — skip, retry, fail the build, re-scan — and never re-derive the verdict. The verdict is also the only thing a caller branches on: `Text`, `Parsed` and `Failure` throw when the verdict says they are absent, so no caller re-checks a null. No caller publishes a part that is not whole: finalize refuses one, and recovery skips the session, because an index built over a partial part, or a cleanup run against it, drops media that still exists on disk.
- **Session timing sits behind a reader.** The timeline cache reads chat lead-in and ad breaks through one reader interface, with a SQLite adapter in the app and an in-memory adapter in tests, instead of holding a record-store context factory.

## Considered options

- **Keep the path strings and add a scope alongside.** Rejected: two identities in one store is the exact condition this change exists to end.
- **Let `SessionParts` own each caller's reaction.** Rejected: the reactions differ for good reasons (a live-index build may fail, a finalize may skip, recovery re-scans), and centralising them would push policy into a module whose interface is a classification.
- **Widen the reader seam to every record-store read.** Rejected: eighteen types inject the context factory; narrowing them is its own decision, and widening now would turn one seam into a migration.
- **Teach `RecordingAdmin` the retention rule instead of passing a precondition.** Rejected: the rule reads `IRetention`, which the sweep owns, and the store must not depend on retention policy. The predicate stays a parameter because it is the seam that keeps policy in `Retention` and mechanism in `SessionStore`; #467's premise that it could disappear was wrong about who owns the rule, not about where it should live.

## Consequences

- Locking is consolidated. `RecordingAdmin` no longer takes the store's lock or re-loads the record: `SessionStore.DeleteAsync` acquires the lock, loads the record, checks that it names the scope's channel and is `Complete` (`StillRecording` names today's only cause for a non-complete record), and asks the caller's precondition with the stored record before deleting. The folder, the library projection and the resume position stay the caller's business, so the admin still decides whether an export lease or a stale library entry blocks the delete.
- The channel check is new behaviour, not consolidation: the old envelope never compared the record's channel with the folder's, so a request naming a session under one channel could delete a record recorded under another. It surfaces as `InvalidOperationException("That recording cannot be deleted.")` rather than as a refusal a user can retry.
- The expiry rule reports on both the library entry and the stored record, so a delete decided under the lock reaches its verdict from the same rule the sweep used to pick the session.
- `SessionParts` classifies and never caches. A caller that already has a read reuses it without calling the module, and compares files through `PartFileObservation.Matches`, the one rule for whether a read is still current. `Empty` and `Malformed` are separate states because a whole playlist with no segment line yet must render in the live index while a partial write must fail it.
- The three modules own identity, classification and timing, so a change to any of those rules has one place to land.
