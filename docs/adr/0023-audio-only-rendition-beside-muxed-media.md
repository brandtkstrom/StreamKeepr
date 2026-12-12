# Audio-only rendition beside the muxed media

## Status

Accepted (2026-12-11).

## Context

On iPhone and iPad, WebKit pauses any unmuted media with a video track when the screen locks, and the page cannot opt out; media with no video track keeps playing (`docs/research/background-playback-on-lock.md` §3.1, §3.3). Audio-only mode (#435) therefore needs a stream of the session's sound with no video track. The recorder writes one muxed fMP4 HLS stream per part (video and audio in the same segments), and a playlist cannot drop a track from a muxed segment, so that sound has to exist somewhere as media of its own.

## Decision

Each part keeps an **audio-only rendition** beside its muxed media: the same FFmpeg run that writes the part also writes an audio-only fMP4 HLS output, a stream copy of the AAC already in the recording, with no re-encoding. The store stitches those part playlists into an audio-only session index and live index by the same rules as the video ones. The muxed media stays exactly as it is and remains what normal playback, export and thumbnails use.

The audio output may never put the recording at risk: if it fails, the part simply has no audio-only rendition, and part health, part outcome and recorder exit kind ignore it.

## Considered options

- **Demuxed storage (one video-only and one audio-only track, combined by the player).** The modern CMAF layout, with no duplicated audio. Rejected for now: it changes how every session is recorded, turns the single media playlist into a multivariant playlist with an audio group for all playback, makes export, stitching, the recording timeline and media gaps handle two tracks, leaves every existing session in the old layout, and moves normal playback onto hls.js's alternate-audio path, which has known stall and drift bugs. Its benefit, storing audio once across several video qualities, does not apply while StreamKeepr records a single quality.
- **Extract the audio on request.** No extra disk and works for old sessions, but needs a new media endpoint, per-segment FFmpeg or MP4 box rewriting, and caching. Too much machinery to save a few percent of disk.
- **Transcode the rendition to Opus.** Measured on an M1 Max: a stream copy takes about 0.13 s of CPU per 10 minutes of audio; Opus 96–128k takes about 5.2 s (roughly 0.9 % of a core while recording live). The cost is acceptable, but Apple does not list Opus as a supported HLS codec and Opus in fMP4 through ManagedMediaSource is unconfirmed, which defeats the iPhone purpose. It would also lose the shared timestamps a copy gets for free.
- **A second Streamlink capture of Twitch's `audio_only` quality.** Twice the network, and timestamps unrelated to the recorded media. Rejected.

## Consequences

- New sessions use roughly 2–3 % more disk (about 160 kbps of AAC against several Mbps of video); `SizeBytes` counts the rendition.
- The rendition shares the muxed media's timestamps and part boundaries, so switching between video and audio-only mode keeps the playhead, chat sync and media gaps aligned.
- Sessions recorded before this decision, and sessions where any part with segments lacks the rendition, do not offer audio-only mode.
- Revisit this decision when quality switching (player contract E-20) is designed: storing several video qualities is when demuxed audio starts to pay for itself.
