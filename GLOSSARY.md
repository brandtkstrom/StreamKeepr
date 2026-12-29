# Stream Keepr

Stream Keepr records Twitch streams to disk as HLS and plays them back in a Blazor web app. This glossary fixes the vocabulary used by the code, issues, and specification.

## Language

**Stream**:
A live Twitch broadcast (`Broadcast type` = `live`), identified by its Twitch stream ID.
_Avoid_: Video, feed, non-live broadcast

**Broadcast type**:
Twitch's classification of an online broadcast: `live`, `playlist`, `watch_party`, `premiere`, or `rerun`.
_Avoid_: Stream type, event type (use “event.type” only for the wire field)

**Non-live broadcast**:
An online broadcast whose broadcast type is not `live`; Stream Keepr observes it as Offline for recording.
_Avoid_: Rerun (unless that specific type is meant), stream

**Channel**:
A watched Twitch login that Stream Keepr records.
_Avoid_: User, account, streamer (use “streamer” only for the person in UI copy)

**Resolved channel**:
A watched channel whose Twitch user ID is known; EventSub can subscribe to it.
_Avoid_: Eligible channel, linked channel

**Unresolved channel**:
A watched channel whose Twitch user ID is not known; it stays on polling until the profile is resolved.
_Avoid_: Unlinked channel, profile-less channel

**Realtime channel**:
A watched channel that EventSub push fully covers, so its going live and offline arrive as they happen.
_Avoid_: Push channel, connected channel (use “Push” only in code)

**Polled channel**:
A watched channel that EventSub push does not fully cover; its state is learned by polling Twitch.
_Avoid_: Offline channel, fallback channel

**Admin sign-in**:
The admin's Twitch account session in Stream Keepr, shown as “Signed in”.
_Avoid_: Connected, Twitch connection (those name the EventSub connection)

**EventSub connection**:
Stream Keepr's link to Twitch EventSub, through which realtime channels are covered; it is Connected, Reconnecting, Waiting for admin sign-in, or Off.
_Avoid_: Sign-in, push status

**Channel colour**:
The colour that identifies a channel's Twitch login wherever it appears, such as its avatar and its name in chat. It belongs to the login, not to the watch, so recordings of a removed channel keep it.
_Avoid_: Streamer colour, user colour

**Record store**:
The app's single durable record of its channels, sessions, chat logs, resume positions, seen recordings, sign-in state and app settings. It is kept apart from the recordings media, which it describes but does not contain.
_Avoid_: Database, data store, app data

**App setting**:
A choice that applies to every viewer of this Stream Keepr, kept in the record store and changed only by a signed-in admin. Configuration supplies its first value; after that the record store is authoritative.
_Avoid_: Config, configuration (those name the deployment's files), preference

**Chat preference**:
A viewer's own choice about how chat looks, scrolls, or lines up, kept in their browser and applied to every recording.
_Avoid_: Chat setting, chat config

**Session**:
One continuous recording of a stream, identified by the stream's start time and stream ID. A session owns one or more parts and a session record in the record store.
_Avoid_: Recording (use “recording” for the product concept, not the domain object), capture

**Session scope**:
A session's channel and id together with the folder they resolve to. The folder is derived from the address and never stored, so one session cannot be reached under two spellings.
_Avoid_: Session path (the folder is a derived fact, not the identity), session key

**Open session**:
A session that is still being written: its channel is Recording, or the session is reconnecting after its recorder stopped.
_Avoid_: Active session, live session, in-progress session

**Complete session**:
A session that is no longer being written, whether it was saved in one part or in several.
_Avoid_: Finished session, finalized session, done session

**Retention period**:
How many whole days a complete session stays on disk after it ended before it expires, or Off, in which case no session expires. It is an app setting and starts Off, so retention deletes nothing until an admin turns it on.
_Avoid_: Retention days (for the concept), TTL, lifetime

**Expiry**:
The moment a complete session's retention period runs out, counted from when the session ended. It is worked out from the current retention period whenever it is needed, never stored, so changing the retention period moves every expiry at once.
_Avoid_: Deletion date, marked for deletion (nothing is marked)

**Expired session**:
A complete session whose expiry has passed. Stream Keepr deletes it automatically.
_Avoid_: Marked session, stale recording, old recording

**Kept session**:
A session that retention never deletes; it has no expiry. An open session can be kept, and a kept session stays kept if it is reopened. A session is also kept while its channel is a kept channel. Keeping guards only against expiry: an admin can still delete a kept session by hand. A session that stops being kept gets its expiry back at once, so if that moment has already passed it is an expired session.
_Avoid_: Locked, exempt, pinned, protected

**Kept channel**:
A channel whose sessions are all kept, present and future. Keeping a channel marks nothing on its sessions: a session is kept when its own flag is set or its channel is kept, so un-keeping the channel restores each session's own state. While the channel is kept, a session's own Keep action is disabled. Un-keeping can make sessions expired at once. Removing a kept channel first keeps each of its sessions individually.
_Avoid_: Locked channel, pinned channel, protected channel

**Expiring session**:
A complete session that is not kept and whose expiry falls within the next 24 hours, including one already expired that has not yet been deleted. Home lists them so an admin can keep any worth saving.
_Avoid_: Doomed recording, pending deletion, about-to-expire

**Part**:
One recorder run's media within a session, stored as `pNNN` files.
_Avoid_: Segment, chunk, file

**Part playlist**:
The HLS playlist FFmpeg writes for one part (`pNNN.m3u8`). It counts as having segments only when it holds at least one complete segment line.
_Avoid_: Part index, sub-playlist

**Session index**:
The one playlist for a whole Complete session (`index.m3u8`): every part playlist that has segments, stitched in part order and closed with `#EXT-X-ENDLIST`.
_Avoid_: Final playlist, master playlist

**Live index**:
The stitched playlist served while a session is Recording. It is built by the same rules as the session index but never ends with `#EXT-X-ENDLIST`.
_Avoid_: Live playlist, live stitch

**Media gap**:
A stretch of the broadcast that a session's media does not contain: an *unrecorded* stretch between parts (the next part's content starts more than 1 s after the previous part's ends) or an *ad break*. It has no width on the media timeline and its wall-clock length on the viewer chart.
_Avoid_: Void, hole, missing chunk, gap (unqualified; "gap" alone is the chat log's)

**Ad break**:
A Twitch advertisement break that Streamlink skipped inside a part. It is placed from Streamlink's notice and sized by the announced length.
_Avoid_: Ad, commercial, midroll

**Recording timeline**:
The mapping between wall clock and media time for a session: its recorded pieces and its media gaps.
_Avoid_: Timeline map, clock map

**Job**:
One recorder execution for one part, identified by `JobId` (session + part number).
_Avoid_: Task, process (unless referring to the OS process)

**Resumable**:
A session plus the next part number that can be resumed or reopened.
_Avoid_: Pending session, unfinished

**Healthy part**:
A media-producing part that ran at least `HealthyPartSeconds` and exited on its own.
_Avoid_: Good part, successful part

**Part health**:
The verdict on one part's playlist: Healthy, Empty when it holds no complete segment line yet, Malformed when it is readable but not a whole playlist, or Unreadable when its file cannot be read. Every observed part has one, and each reader of the session reacts to the verdict rather than deciding it again.
_Avoid_: Part status, part state (those are the recorder's Recording, Idle, Paused and CoolingDown)

**Streak**:
The count of consecutive short or failed parts since the last healthy part. It drives cooldown.
_Avoid_: Retry count, failure count

**Recording**:
The state in which a recorder job is running for a channel.
_Avoid_: Capturing, live (live describes the stream, not the recorder)

**Idle**:
The state in which no recorder is running; it may hold a resumable or complete session.
_Avoid_: Stopped, inactive

**Paused**:
The state in which recording is stopped and live observations are ignored until the user resumes.
_Avoid_: Stopped, disabled

**CoolingDown**:
The state in which repeated short or failed parts suppress recording until a time.
_Avoid_: Backoff, cooldown (use “backoff” for the delay between retries)

**Unknown**:
A Twitch observation where the API failed. Unknown is never treated as Offline.
_Avoid_: Error, offline

**Recorder exit kind**:
Why a recorder process ended: `Exited` (on its own), `Stopped` (coordinator requested), or `Killed` (watchdog or force kill).
_Avoid_: Exit code, status

**Part outcome**:
The result of one Job, built on every path: exit kind, the part's size on disk (or unknown), duration, diagnostic detail, and an unverified shutdown if one occurred. The Recorder exit kind and all recorder metrics derive from it.
_Avoid_: Job result, exit status

**Unverified shutdown**:
A Job end where Stream Keepr cannot prove the recorder processes stopped writing. It is fatal: the channel keeps the Job and the host stops, so no second writer starts.
_Avoid_: Hung recorder, zombie, failed stop

**Session recovery**:
The startup reconstruction of the newest session for a channel as resumable or complete.
_Avoid_: Rebuild, restore

**Chat capture**:
The best-effort process of reading Twitch chat for a session and persisting it as the session's chat log. Chat capture is independent of the recording state and never gates recording.
_Avoid_: Chat recording, chat history capture

**Chat log**:
The persisted per-session record of chat messages and chat log events. It is complete only while capture was connected; gaps are explicit.
_Avoid_: Chat history, transcript

**Chat message**:
One user-authored Twitch chat message (`PRIVMSG`) for a channel, identified by its Twitch message ID and timestamped with `tmi-sent-ts` when available.
_Avoid_: Chat line, comment

**Emote**:
A chat token that renders as an inline image, identified by its text code.
_Avoid_: Emoji, reaction, custom emote

**Twitch emote**:
An emote Twitch identifies in a chat message's IRC `emotes` tag.
_Avoid_: Native emote, built-in emote

**Third-party emote**:
An emote resolved by matching a chat message's text against an emote provider's catalog.
_Avoid_: Custom emote, BTTV emote (unless the provider matters)

**Emote provider**:
A service that publishes emote catalogs for Twitch channels, such as BetterTTV, 7TV, or FrankerFaceZ.
_Avoid_: Emote source, emote service

**Enabled provider**:
An emote provider whose catalogs Stream Keepr uses, as chosen by an app setting.
_Avoid_: Active provider, configured provider

**Emote catalog**:
A provider's global and channel-specific set of emote codes and image references. 7TV's API calls it an "emote set": that is the wire name, not the domain term.
_Avoid_: Emote list

**Global catalog**:
The emote catalog a provider publishes for every channel.
_Avoid_: Global emotes (for the catalog)

**Channel catalog**:
The emote catalog a provider publishes for one Twitch channel.
_Avoid_: Channel emotes (for the catalog)

**Provider emote ID**:
The identifier a provider assigns to one emote. Its shape belongs to the provider, not to StreamKeepr: BetterTTV uses 24 hexadecimal characters, 7TV a 26-character ULID, and FrankerFaceZ a positive decimal integer.
_Avoid_: Emote ID (when the provider matters), provider ID

**Static image**:
The still first frame of an emote, as opposed to its animation.
_Avoid_: Thumbnail

**Zero-width emote**:
A provider emote whose image occupies no advance width, so it stacks onto the emote beside it.
_Avoid_: Zero-width modifier (unless modifier semantics are meant), overlay emote

**Chat badge**:
A Twitch role or status marker on a chat message's sender, identified by a badge set and a version within it.
_Avoid_: Badge chip (for the badge itself), role tag

**Badge catalog**:
Twitch's published images and titles for chat badges, in a global scope and a per-channel scope. It is not an emote catalog: the bare terms **Global catalog** and **Channel catalog** mean emote catalogs.
_Avoid_: Badge list, badge set (which names one set of versions)

**Badge image**:
The picture a badge catalog supplies for one badge set and version.
_Avoid_: Badge icon

**Badge text chip**:
The text label standing in for a chat badge when no badge image resolves.
_Avoid_: Badge label, badge pill

**Chat log event**:
A non-message record in the chat log: deletion, clear, room-state change, notice, gap, dropped events, truncation, end, or purge.
_Avoid_: System message, moderation event (when the general record is meant)

**Chat replay**:
The pane that displays the chat log synchronized to recording playback.
_Avoid_: Chat history pane, live chat

**Chat gap**:
An interval in which chat capture was not connected or could not persist events: an IRC outage until rejoin, events dropped by a full capture queue, or a truncated log. Distinct from a **Media gap** (unrecorded stretches and ad breaks), which chat replay displays alongside chat gaps; neither is filled by guessing.
_Avoid_: Missing messages, lost chat

**Chat filter**:
A temporary narrowing of chat replay to one chatter, set by clicking their name and cleared from the banner at the top of the pane or with Escape. It applies to the whole chat log, not only the loaded window, keeps chat gaps visible, and ends when the recording changes. It is not a **Chat preference**.
_Avoid_: Chat search, user mute

**Chat sync offset**:
A per-recording viewing adjustment that shifts chat replay earlier or later relative to the recording.
_Avoid_: Chat delay, latency

**Chat following**:
The chat replay's scroll state in which the log is at its newest row. Scrolling away leaves it; playback that starts or seeks, and reopening the pane, return to it. Distinct from the player's live-edge **Following**.
_Avoid_: Auto-scroll (when the state is meant)

**Live edge**:
The newest playback position the player treats as live: the sync position about one target duration behind the end of a session that is still Recording or Reconnecting.
_Avoid_: Live point, now, end of stream

**Following**:
The player mode in which playback stays at the live edge while the session is still being recorded. A pause or a seek behind the live edge leaves following; returning to the live edge by any means resumes it.
_Avoid_: Live mode, auto-follow, catching up

**Audio-only mode**:
The player mode in which a recording plays its sound with no picture, so playback carries on when an iPhone locks and uses less data. The viewer turns it on for the open recording; it carries over only to a recording that autoplay starts, is otherwise never remembered, and is offered only for sessions that can be played this way. Leaving it returns to video at the same position.
_Avoid_: Listen mode, background mode, audio mode

**Audio-only rendition**:
A session's sound kept on its own, part by part, beside its media; audio-only mode plays from it. It is a copy of the sound already in the media, not a re-encoding. Sessions recorded before it existed have none.
_Avoid_: Audio track, audio variant, audio copy

**Resume position**:
The saved playback position where a recording starts when a viewer opens it. Each signed-in person has their own for a recording; everyone who is signed out shares one. It exists only while the viewer is away from the live edge and short of the end: following, reaching the end, or a capture finishing within 30 s of it discards it.
_Avoid_: Watch progress, bookmark, last position

**Seen**:
Said of a recording that a viewer has played to within 30 s of its end, or has marked as seen by hand; any other recording is **unseen**, including one with a resume position. Each signed-in person has their own seen recordings; everyone who is signed out shares one set. Rewatching keeps a recording seen, but a session that is reopened becomes unseen for everyone, because there is more to watch.
_Avoid_: Watched (a watched channel is one Stream Keepr records), finished, completed, played

**Up next**:
The recording that follows the open one when it ends: the nearest newer unseen recording on the same channel. It is worked out from the library whenever it is needed, never stored, and it may be an open session. A channel with nothing newer and unseen has none.
_Avoid_: Queue, playlist, next recording (that is also where deleting the open recording leads)

**Autoplay**:
A viewer's own choice, kept in their browser, that the recording up next starts by itself when the open one ends. Distinct from a library selection, which always opens its recording playing.
_Avoid_: Auto-advance, continuous play

**End card**:
What the player shows over a recording that has ended: the recording up next, counting down when autoplay will start it, or a few suggestions from any channel when there is none. A suggestion never starts by itself.
_Avoid_: End screen, up next (that is the recording, not the card)

**Chapter**:
A named point on a session's media timeline, shown in the chapter list, on the seek bar, and in the player's title strip. Chapters are either automatic chapters or custom chapters, ordered together by position.
_Avoid_: Marker, bookmark, timestamp, segment

**Automatic chapter**:
A chapter derived from a Twitch title or game change observed during the broadcast. Automatic chapters are read-only and may carry a game name alongside their title.
_Avoid_: Metadata chapter, stream chapter, Twitch chapter

**Custom chapter**:
A chapter created by a signed-in admin at a chosen playback position on an open or complete session. Custom chapters are shared by every viewer, carry a title with no game, and can be renamed or deleted.
_Avoid_: User chapter, manual chapter, bookmark, pin

**Watch URL**:
A recording's address, `/r/{channel}/{streamId}`: the channel it was recorded from, then the broadcast's Twitch stream ID. The stream ID is what the address means, so it survives the session's internal record id and never points at another broadcast. The older `/r/{id}` form stays valid and redirects to it permanently; a recording recorded before stream IDs were stored keeps that older form as its address.
_Avoid_: Deep link, playback page, player URL, watch page (that is the screen; the watch URL is its address)
