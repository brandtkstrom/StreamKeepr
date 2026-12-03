# Kept channels

## Status

Accepted (2026-12-03). Amends ADR-0017: a session is kept when it is individually kept or its channel is kept.

## Context

ADR-0017 lets an admin keep individual sessions so retention never deletes them. Someone who wants every recording of a channel (past and future) must keep each one by hand, and new sessions arrive unkept. They need a channel-level Keep that covers all of it.

## Decision

- **Kept channel.** A channel has a kept flag, off by default, changed only by a signed-in admin. A session is **effectively kept** when its own flag is set or its channel is kept. The rule lives in one shared place; retention, Expiring soon, the badges, the details page and the channel removal stats all use it.
- **Derived, not copied.** Keeping a channel writes nothing to its sessions, so new and open sessions are covered at once and un-keeping restores each session's own state.
- **Own flag frozen.** While the channel is kept, a session's Keep action is disabled with the reason "Kept by channel" and a link to the channel's settings. Its own flag is left as it was. Manual delete still works.
- **One badge.** An inherited kept looks the same as an individual one in lists. Only the disabled control and the details page name the source.
- **Un-keeping is confirmed.** Un-keeping gives every session its expiry back at once. When retention is on and N complete sessions that are not individually kept would already be expired, Settings says so and asks first, as it does when the retention period is shortened. Keeping never asks.
- **Removing a kept channel stamps its sessions.** Removal first sets the individual kept flag on every session of the channel, so nothing becomes expirable because the flag that protected it went away. Removing an unkept channel is unchanged.
- **Where.** An admin-only "Keep all recordings" toggle in the channel's settings, with the Kept badge on the entry when on. New channels start unkept, with no choice at creation.

## Considered options

- **Stamp sessions when the channel is kept.** Rejected: un-keeping could not tell stamped sessions from individually kept ones, so it would leave all kept or unkeep all.
- **Let a removed kept channel's sessions expire.** Rejected: silent data loss for a deliberate choice. Warning on removal was the minimum alternative.
- **A distinct badge for inherited kept.** Rejected: lists are dense and the reader's question is only whether the recording will be deleted.

## Consequences

- Every "is it kept?" check goes through the shared rule; a check that reads only the session flag is a bug.
- A new column on the channel record, so an EF migration.
- Stamping on removal is the one place the channel flag is copied; after it, those sessions are individually kept.
