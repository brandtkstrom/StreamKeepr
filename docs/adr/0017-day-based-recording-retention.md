# Day-based recording retention with kept sessions

## Status

Accepted (2026-11-30). Supersedes ADR-0004. Amends ADR-0009: a chat log still lives exactly as long as its session, but a session can now be deleted by retention as well as by hand.

## Context

ADR-0004 made retention automation a non-goal: recordings stayed until the admin deleted them, and `DiskGuard.MinFreeGb` only stopped recording when the disk filled. There is now demand for automatic deletion, both to control disk pressure and to spare users from deleting old recordings by hand. Automatic deletion destroys media irreversibly, so the policy has to be predictable, visible before it acts, and impossible to trigger by upgrading.

## Decision

- **Retention period** is an app setting: Off, or a whole number of days from 1 to 365. It starts Off; configuration may supply a first value, after which the record store is authoritative. Settings suggests 5 days when an admin turns it on.
- **Expiry** is the session's end time plus the retention period. It is computed whenever needed and never stored, so changing the period, or un-keeping a session, takes effect at once. Open sessions have no expiry; a reopened session gets a new one when it completes again.
- **Kept sessions** never expire. Only a signed-in admin can keep or un-keep, from the same places as Delete and from Home. Any session, open or complete, can be kept, and the mark survives a reopen. Keeping does not block a manual delete. Everyone sees that a session is kept.
- A **cleanup sweep** runs hourly, and once after startup recovery has rebuilt the library. It deletes expired sessions through the same delete path as the manual Delete (export lease, session lock, record before folder, resume position cleared, exports kept). It skips a session whose export lease is held and one whose delete fails, logs it, and retries on the next sweep. It deletes a session even if someone is watching it.
- When an admin turns retention on or shortens it, Settings shows how many sessions would be deleted by the next sweep before the change is saved.
- Home gets an **Expiring soon** row below Recent recordings: non-kept complete sessions whose expiry is within 24 hours (including expired ones not yet swept), soonest first, uncapped, shown only when retention is on and the row is not empty. Admins can Keep from it.
- Library rows show the same countdown in their meta line while their session is inside the window, so a backlog can be managed from the drawer. A kept or open session shows none, because it has no expiry.
- The period that applies to a session is looked up in one place. It is always the app-wide value today, including for sessions of removed channels.

## Considered options

- **Store a "marked for deletion" flag.** Rejected: a stored mark goes stale when the period changes or a session is un-kept, and Home and the sweep would need two rules instead of one.
- **Default to 5 days on.** Rejected: the first sweep after an upgrade would delete every session older than five days without the admin having chosen anything.
- **Size cap (`MaxTotalGb`).** Still out of scope. It makes a session's expiry depend on other recordings, so Home could not say reliably what goes next, and it needs its own rules for kept sessions. A shorter period and `DiskGuard` cover disk pressure for now.
- **Per-channel periods.** Deferred. The single period lookup is the seam; a removed channel's sessions would fall back to the app-wide period.
- **"Locked" for kept sessions.** Rejected: it implies a manual delete is blocked too.

## Consequences

- Recordings, their chat logs and their resume positions can now disappear without an admin acting at that moment. The Expiring soon row is the warning; there is no undo.
- A session can outlive its expiry by up to about an hour, until the next sweep.
- The delete logic is shared by the admin action and the sweep, so its authorization check moves out of the shared core to the admin edge.
- Un-keeping a session whose expiry has passed deletes it at the next sweep.
