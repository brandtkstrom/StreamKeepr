# A recording is addressed by its broadcast, not by its record id

## Status

Accepted (2026-12-12).

## Context

A recording's playback page was `/r/{id}`, where `id` is the session record's own identifier: the UTC start time with a suffix (`20261115T090000Z_1`). That identifier is an internal storage detail. It names one row in the record store, so the address was true of a folder on disk and told a viewer nothing about what they were about to watch; a link pasted into a chat carried a timestamp naming neither the streamer nor the broadcast.

It is also the wrong key for the recording's public identity. The thing a recording *is* of is a Twitch broadcast, and Twitch already names that broadcast: the channel it was observed on, and the broadcast's stream ID. The session record carries both. The record id carries neither, and it changes whenever a broadcast is recorded into a new session, so the address of "the recording of that broadcast" was not stable in the one way a link needs to be.

Two behaviours fell out of the old shape. The player page had no channel in its address, so nothing on the page could be addressed or linked by streamer. And the page was reached by record id alone, so any link to a recording had to carry an opaque string that only the app could produce.

## Decision

A recording's **watch URL** is `/r/{channel}/{streamId}`. The channel is the streamer's login, and the stream ID is Twitch's identifier for the broadcast; together they name the recording the way the library already names it, by the broadcast.

- **The stream ID is what the address means.** The handler resolves a recording by `(channel, streamId)` — actually by stream ID alone, since a stream ID identifies one broadcast — so the channel segment is corroboration, not a lookup key. A two-segment link whose channel segment is wrong still plays the right recording.
- **One address per recording.** The app builds watch URLs in one place (`WatchUrl`), so no component invents its own shape, and the redirector compares finished addresses rather than their parts.
- **The old address keeps working, permanently.** `/r/{id}` is still routed. A request for it is answered with a `301 Moved Permanently` to the canonical address. A two-segment request that is not canonical is redirected the same way, so a link with a stale channel segment converges on one address.
- **A recording with no stream ID keeps the old address.** Sessions recorded before the stream ID was stored have none, and the app cannot invent one. `RecordingView.AddressPath` gives every listed recording an address: the watch URL where a stream ID exists, the record-id address where it does not. Those links still resolve, through the redirect path, to a page that can play them.
- **A duplicate cannot be created.** Two sessions for one `(channel, streamId)` would give one address two recordings. The session store refuses the second, before it creates any folder, and the reducer treats the refused observation as already covered.

## Considered options

- **`/r/{id}` as it was.** No migration and no redirect, but the address stays opaque and unstable, and a link cannot say whose recording it is. Rejected: the address is a user-facing artefact, and the record id is not a user-facing fact.
- **`/r/{channel}/{id}`.** Keeps the record id authoritative and adds the channel for reading. Rejected: it makes the address stable only while the record id is, and it privileges an internal key in a URL whose job is to outlive internals.
- **A title slug, `/r/{channel}/{slug}`.** Pleasant to read, but a title is mutable, not unique, and empty for untitled broadcasts; it would need a uniqueness scheme and a redirect for every rename.
- **Keep both addresses live with no redirect.** Two addresses per recording split link equity, caches, and every future feature that needs "the" address. Rejected in favour of one canonical form plus one permanent redirect.
- **Canonicalise at the router rather than in middleware.** Routing cannot answer with a redirect before the page renders, so a page would have to render and then redirect, which costs a circuit and shows a wrong URL briefly. Middleware runs first and answers with a plain 301.

## Consequences

- **301s are cached aggressively.** Canonicalization is permanent, so a browser that has seen `/r/{id}` redirect will not ask again for the life of that cache entry. If a login ever changed upstream, a stale cached redirect would point at the old login. There is no rename path in the app — `ChannelStore` keys on `Login` permanently — so this is theoretical today; it is the price of choosing 301 over 302, and it is chosen because the mapping genuinely is permanent for every login the app can hold.
- **A duplicate is refused, not merged.** A second observation of an already-recorded broadcast opens the existing session; if the store cannot tell them apart cheaply, it refuses and the observation is treated as covered. The refusal is check-then-insert, so a race can still land two rows; the URL rule then answers deterministically by earliest start time rather than by insertion order.
- **One not-found state.** An unknown channel and an unknown stream both render the same "nothing is recorded under this address" state. Distinguishing them would disclose whether a channel was ever recorded, and the app is private by default (ADR 0013).
- **Recordings without a stream ID remain addressable.** The library links them by record id, which redirects or renders as before; they are not a special case in the UI, only in the address builder.
- No provider concept is introduced. The app is Twitch-only, so the address has no host or provider segment to hang one on.
