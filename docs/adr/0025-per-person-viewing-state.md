# Seen recordings and resume positions belong to a person

## Status

Accepted (2026-12-25). Extends ADR-0003 and ADR-0013: a Twitch sign-in now also says whose viewing state is read and written, not only who may administer the app.

## Context

Autoplay moves a viewer from a finished recording to the nearest newer unseen one on the same channel, so the app has to know what has been seen. It does not today: reaching the end of a recording deletes its resume position, which leaves it looking the same as one nobody has opened.

The only viewing state the app keeps is one resume position per recording, shared by every viewer. That was acceptable while a wrong position cost a seek. With autoplay, someone else's viewing would decide what is skipped, and a recording wrongly taken as seen is skipped without the viewer noticing.

## Decision

Seen recordings and resume positions are kept **per signed-in person**, keyed by Twitch user ID, with **one shared set for everyone who is signed out**.

- **Both move together.** A half-watched recording is unseen and continues from its resume position, so the two have to describe the same viewer.
- **The key is the Twitch user ID, not the login,** so a renamed account keeps its state.
- **Signing in starts empty.** The shared set is never merged into a person's own: it could be anyone's.
- **One exception, once.** The existing shared resume positions are copied to the first person who uses the app signed in after the upgrade. The signed-out set keeps its own copy.
- **A lapsed sign-in keeps its owner.** If the session ends while a page is open, that page goes on saving to the person who opened it until they leave or reload. It never falls back to the shared set. This grants no admin rights.
- **A reopened session becomes unseen for everyone,** because there is more to watch.
- Deleting a recording deletes everyone's state for it.

## Considered options

- **One shared seen mark for all viewers,** as resume positions work now. Simplest, and enough for one viewer. Rejected: in a household, one person's viewing would make autoplay skip recordings for the others.
- **State kept in each browser.** Needs no identity and no schema change. Rejected: a phone and a laptop would disagree about what the same person has seen, and moving between devices is a normal way to use the app.
- **Per-person seen marks with resume positions left shared.** A smaller change. Rejected: another viewer could move or clear the position that "continue where you left off" depends on.
- **Merging the shared set at sign-in.** Rejected: it brings in other people's viewing, and the result is silently skipped recordings.
- **A viewer account that is not an admin.** Deferred. Every signed-in person is an admin today (ADR-0003), so in open mode, having your own state means having admin rights. The product owner accepted that for now.

## Consequences

- The app stores personal viewing history for the first time. The UI never shows one person's state to another, but an operator with access to the record store can read it.
- In private mode (ADR-0013) everyone is signed in, so the shared set is never used.
- The library projection now depends on who is looking, so resume bars and Seen labels differ between people viewing the same page.
- The keepalive progress endpoint has to work out the person from the request, and stays open to signed-out viewers in open mode.
- Every existing recording starts unseen, because the app cannot tell what was watched before. Marking by hand is the correction.
- Going back to one shared set would mean discarding or merging people's histories.
