# Settings is a page; the playback-preserving sheet is retired

## Status

Accepted (2026-11-29). In effect: chat preferences can be changed from the chat pane (#380) and the settings sheet is removed (#382). Supersedes the settings sheet of #183 (contract §8a) and the binding “never interrupting playback” rule in `docs/details-auth-settings-contract.md` §13. Decided in triage of #348.

## Context

Settings has two full surfaces with the same content: the `/settings` page and the settings sheet (#183), an end drawer on desktop and a full-screen dialog on phones, opened by `?settings=open` so a playing recording never stops. The sheet carries its own URL state, link interception, focus and Esc handling, breakpoint swap and now-playing strip. Its one unique value is playback continuity. The only settings a viewer plausibly changes while watching are chat preferences. The rest (admin sign-in, channel management, connection diagnostics) are occasional management tasks, and the current recording's Stop is already in the player's More actions.

## Decision

- `/settings` is the only settings destination. Once the chat pane has its own chat-preferences popover, the settings sheet and its machinery are removed. The Settings links in the app bar, the bottom bar and the account menu become ordinary navigation.
- Opening Settings from a recording leaves the player, so playback stops. The product owner accepted this.
- Channel pause, stop, resume, add and remove live on the Settings page only. No library quick actions are added now.
- A `?settings=open` key in an old link is ignored: the page it is on loads as if the key were absent, with no redirect and no URL rewrite.
- The sheet is not removed before the chat popover exists.

## Considered options

- **Keep both the page and the sheet.** Rejected: two surfaces with one job drift apart, and the sheet's machinery costs more than the in-playback management it enables.
- **Remove the sheet first.** Rejected: viewers would lose in-playback chat adjustments with nothing to replace them.
- **Library quick actions for channels.** Deferred. They can be a separate enhancement if leaving the player to manage a channel proves to be a problem.

## Consequences

- Changing account or channel settings mid-recording means leaving the player and coming back. The resume position covers the return.
- The contract's §8a is deleted and §13 loses “the settings sheet” from its binding list. The player contract's rule that player shortcuts are ignored inside the sheet goes with it.
