# Background playback when a mobile device locks

Written against .NET 11 (`net11.0`), hls.js 1.7.4 (vendored at `src/StreamKeepr/wwwroot/lib/hls.js/hls.mjs`), WebKit `main` at commit `ff1886f0550b`, and Chromium `HEAD`, all read on 2026-12-04. Browser engines change policy without notice; re-verify before acting on anything below.

Status: research only (2026-12-04). No issue filed.
Binding: no. Several requirements change the player contract (`docs/player-contract.md`) and the reconnect behaviour, and need owner approval.

**Evidence labels used below.**
- **Source**: read in engine source code (WebKit, Chromium, hls.js) at the revision above. This is what the code does, not a documented promise.
- **Documented**: stated by the owning vendor or a spec (webkit.org, developer.chrome.com, W3C, Microsoft Learn).
- **Observed**: reported in a bug tracker or issue by a user, not confirmed by the vendor.
- **Unverified**: secondary source only, or inferred. Needs an on-device test.

## 1. Summary

### 1.1 Answer

- **iOS / iPadOS (Safari and home-screen web app).** A `<video>` that is playing audible audio *and* has a video track is paused by WebKit when the screen locks or the app goes to the background. That is engine policy and applies to MSE, ManagedMediaSource and native HLS alike. JavaScript cannot opt out. The exceptions are Picture-in-Picture (app backgrounded, not a direct lock), AirPlay/external playback, CarPlay, or media that has no video track. The user can resume from the lock-screen Now Playing controls, and WebKit resumes playback by itself on unlock (§3.1). "Seamless audio on lock" for a video stream on iPhone is not achievable by the web app alone. What the app controls is a clean resume, working lock-screen controls, and not tearing the player down.
- **Android Chrome and installed PWA.** Unmuted audio+video keeps playing when the screen locks, but only if playback was started (or later resumed) by a user gesture or from the system media controls. Muted video, and video started without user activation, is paused when hidden (§3.2). An audible page is exempt from Chrome's timer throttling and freezing (§6).
- **Both platforms.** The Blazor Server SignalR circuit is a separate concern. If the page's process is suspended, the WebSocket drops. On unlock StreamKeepr's `reconnect.js` reconnects, resumes, or reloads the whole page, and a reload or resumed circuit re-creates the player (§6.3).

### 1.2 Requirements checklist for StreamKeepr

| # | Requirement | Platforms | Why | StreamKeepr today |
|---|---|---|---|---|
| R1 | Start playback from a user gesture (or re-arm after a gesture) so the element is "unlocked" for background playback | Android | Chromium pauses hidden video that was not started with transient user activation (§3.2) | Selection/auto-play calls `play()` after metadata loads (`VideoPlayer.razor.js:805-806`, `:1136`), possibly after activation expired. **Gap / test** |
| R2 | Element unmuted with non-zero volume while playing in background | iOS, Android | Muted/silent media is suspended when hidden on both engines (§3.1, §3.2) | Muted state is a user pref (`VideoPlayer.razor.js:446`). Expected: muted pauses in background |
| R3 | Media Session: `metadata`, `play`/`pause` handlers, `playbackState`, `setPositionState` (duration `Infinity` while live) | iOS, Android | Lock-screen and notification controls are the only way to resume after iOS pauses on lock. Controls appear only for registered actions on Chrome (§4) | No `navigator.mediaSession` usage anywhere. **Gap** |
| R4 | Do not tear down or reload the player on `visibilitychange`/`pagehide`/`freeze` | all | Teardown on hide makes resume a reload | Only flushes progress (`VideoPlayer.razor.js:858-861`). OK |
| R5 | Survive a SignalR drop without disposing the player; avoid full-page `location.reload()` on unlock where possible | all | A dropped socket is likely while backgrounded or paused (§6) | `reconnect.js` reloads on `rejected` and on failed `resumeCircuit()` (`wwwroot/js/reconnect.js:60-61`, `:80-81`, `:97-98`). **Gap / risk** |
| R6 | Tolerate hls.js timers stalling while hidden; recover at the live edge on resume | all | Timers are throttled or frozen when not audible (§5.3, §6) | Network/media retry logic exists. Not tested against background stalls. **Test** |
| R7 | Keep Picture-in-Picture available; optionally register the `enterpictureinpicture` Media Session action | iOS (PiP keeps audio when backgrounded); desktop Chrome 134+ (auto-PiP) | Only in-engine exemption for video+audio on iOS (§3.1, §3.4) | Button-only PiP, hidden when unsupported (`VideoPlayer.razor.js:515-535`). Partial |
| R8 | No service worker or manifest change is required for background audio | all | No primary source ties background media to a SW or manifest (§7) | Manifest present, `display: standalone`, no SW. OK |
| R9 | Do not use the Screen Wake Lock API as a background-audio mechanism | all | It prevents the lock instead of surviving it (§8) | Not used. OK |
| R10 | Optional audio-only mode (no video track) for "listen with screen off" on iPhone | iOS | WebKit restricts only media with a video track (§3.1) | Not available. **Option** |

## 2. Platform matrix

"Continues" = audio keeps playing through the lock with no user action. Applies to an unmuted `<video>` with both audio and video tracks, started by a tap, inline (`playsinline`), not in PiP, not AirPlaying.

| Platform | On lock | On unlock | Lock-screen controls | Evidence |
|---|---|---|---|---|
| iOS Safari (iPhone) | **Paused** (`SuspendedUnderLock` interruption) | Auto-resume (`MayResumePlaying`) | Now Playing, if the element qualifies | Source §3.1; Observed (Vindral, hls.js #6725) |
| iOS home-screen web app (`display: standalone`) | **Paused**, same policy. Pre-15.4: audio stopped even for `<audio>` | Auto-resume | Now Playing | Source §3.1; Observed (WebKit bug 198277) |
| iPadOS Safari / web app | **Paused**, same `MediaSessionManageriOS` code. iPad has classic MSE, not only MMS | Auto-resume | Now Playing | Source §3.1 (iOS-family code path). Unverified on device |
| iOS, video already in PiP, then lock | Likely **continues**: app already backgrounded, lock does not re-interrupt | — | Now Playing | Source §3.1. Unverified on device |
| iOS, `<audio>` or media with no video track | **Continues** | — | Now Playing | Source §3.1 |
| Android Chrome | **Continues** if started/resumed with user activation and unmuted; otherwise paused | Continues | Media notification + lock screen (media ≥ 5 s) | Source §3.2; Documented §4 |
| Android installed PWA (WebAPK) | Same as Chrome (same renderer) | Same | Same | Unverified (inferred from shared engine) |
| Android tablet / large screen | Background media suspend disabled: muted and non-gesture video also continue | — | — | Source §3.2 |

## 3. Platform policy for `<video>` in the background

### 3.1 WebKit on iOS / iPadOS

**Source.** `MediaSessionManageriOS::resetRestrictions()` puts restrictions on three media types ([MediaSessionManagerIOS.mm](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/platform/audio/ios/MediaSessionManagerIOS.mm), around lines 76-92):

```cpp
addRestriction(MediaType::Video,      BackgroundProcessPlaybackRestricted);
addRestriction(MediaType::WebAudio,   BackgroundProcessPlaybackRestricted);
addRestriction(MediaType::VideoAudio, { ConcurrentPlaybackNotPermitted,
                                        BackgroundProcessPlaybackRestricted,
                                        SuspendedUnderLockPlaybackRestricted });
```

On devices with under 1 GB RAM it also adds `BackgroundTabPlaybackRestricted` for `Video`. `MediaType::Audio` gets no background restriction.

The media type depends on the element and its tracks ([HTMLMediaElement.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/html/HTMLMediaElement.cpp) `mediaType()` / `presentationType()`): after metadata, `hasVideo && canProduceAudio` → `VideoAudio`, video only → `Video`, no video → `Audio`. Before metadata, an unmuted `<video>` is `VideoAudio`, a muted one `Video`, and `<audio>` is `Audio`. So a `<video>` element playing an audio-only stream is classed `Audio` once metadata is loaded.

When the app is backgrounded, `MediaSessionManagerInterface::applicationDidEnterBackground(suspendedUnderLock)` ([MediaSessionManagerInterface.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/platform/audio/MediaSessionManagerInterface.cpp), lines ~332-349) begins an interruption on every session whose type carries the restriction:
- under lock with `SuspendedUnderLockPlaybackRestricted` → `InterruptionType::SuspendedUnderLock`;
- else with `BackgroundProcessPlaybackRestricted` → `InterruptionType::EnteringBackground`.

It returns early if the app is already in the background. `PlatformMediaSession::beginInterruption` ([PlatformMediaSession.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/platform/audio/PlatformMediaSession.cpp) ~204-228) calls `client.suspendPlayback()`, which pauses the element, unless `HTMLMediaElement::shouldOverrideBackgroundPlaybackRestriction(type)` returns true. That function (HTMLMediaElement.cpp ~10047-10105) allows:
- `EnteringBackground`: playing to an external target (AirPlay), CarPlay head unit, **Picture-in-Picture**, certain capture cases, AVExperienceController fullscreen.
- `SuspendedUnderLock`: external target, CarPlay, capture only. **PiP is not an override for a direct lock.**

On return, `applicationWillEnterForeground` ends the matching interruptions with `EndInterruptionFlags::MayResumePlaying` (MediaSessionManagerInterface.cpp ~314-330), so playback that was running resumes by itself on unlock.

The `<video>` policy also has a page-visibility path ([MediaElementSession.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/html/MediaElementSession.cpp) ~318-350). Silent playback (muted, zero volume, or no audio) is suspended whenever the element's page is hidden. Audible playback is suspended only if `RequirePageVisibilityToPlayAudio` is set, and that preference defaults to `false` ([UnifiedWebPreferences.yaml](https://github.com/WebKit/WebKit/blob/main/Source/WTF/Scripts/Preferences/UnifiedWebPreferences.yaml) `RequiresPageVisibilityToPlayAudio`).

**What this means.**
- An unmuted video+audio stream (StreamKeepr's case) is paused on iPhone/iPad lock, whatever the source: hls.js on MSE/ManagedMediaSource or native HLS. The restriction is keyed on media type, not on the source.
- If the user is already in PiP, or has switched apps with the video in PiP, the app is already "in background" and a later lock does not interrupt again. **Unverified on device.**
- The only in-engine way to keep audio going through a *direct* lock from inline playback on iPhone is media with no video track (an audio-only rendition or an `<audio>` element) or AirPlay.

**Device result (#442).** On an iPhone, a direct lock from inline playback paused it, as above, for finished and live recordings. Pressing play on the lock screen resumed it, and after that, unlocking and locking again kept it playing in the background. Locking while in PiP kept it playing (confirming the PiP bullet above). On unlock, a paused live recording resumed from where it paused, behind the live edge, with no stall. Why a lock-screen resume lets later locks through is **unverified**; WebKit may treat the system-resumed session as already authorized for background playback.

**Observed.**
- Vindral's docs (vendor, secondary) report that on iPhone Safari "iOS pauses the video when the viewer leaves Safari or locks the phone, unless it is in PiP; resume from the lock screen" for its MSE path. Their WebCodecs/WASM decoders, which play audio through other paths, continue ([Vindral docs](https://docs.vindral.com/playback/websdk/background-playback/)). This matches the source reading. **Unverified** as vendor documentation.
- [hls.js #6725](https://github.com/video-dev/hls.js/issues/6725) (hls.js 1.5.15, closed): "After some time the screen locks and the video stops playing", reported for an iOS home-screen web app.

**Home-screen web apps (standalone) history.**
- [WebKit bug 198277](https://bugs.webkit.org/show_bug.cgi?id=198277) "Audio stops playing when standalone web app is no longer in foreground" (opened 2019-05-27): even `<audio>` stopped in standalone mode but continued in Safari. Commenters report it fixed in iOS 15.4 beta (simulator and device). The bug was closed 2022-05-13 as a duplicate of [bug 232909](https://bugs.webkit.org/show_bug.cgi?id=232909) "[iOS] Adopt -[AVAudioSession setAuditTokensForProcessAssertion:]" (RESOLVED FIXED). The 15.4 fix version is **Observed** (comments), not stated by Apple. The [Safari 15.4 release notes](https://webkit.org/blog/12445/new-webkit-features-in-safari-15-4/) do not mention it.
- Since then, standalone mode uses the same media-session policy as Safari. Nothing found in WebKit source makes standalone differ for media backgrounding. **Unverified on device.**

**`playsinline`, muted, autoplay.**
- `playsinline` keeps iPhone playback inline instead of native fullscreen. StreamKeepr sets it (`VideoPlayer.razor:22`). Native fullscreen (AVKit) is the case `shouldOverrideBackgroundPlaybackRestriction` treats separately (`AVExperienceController`, `EnteringBackground` only).
- Muted video is suspended when hidden on every WebKit platform (above).
- iOS requires a user gesture for audible playback by default ([UnifiedWebPreferences.yaml](https://github.com/WebKit/WebKit/blob/main/Source/WTF/Scripts/Preferences/UnifiedWebPreferences.yaml) `RequiresUserGestureForAudioPlayback`: `PLATFORM(IOS_FAMILY): true`).

### 3.2 Chromium on Android

**Source.** `WebMediaPlayerImpl::ShouldPausePlaybackWhenHidden()` ([web_media_player_impl.cc](https://chromium.googlesource.com/chromium/src/+/HEAD/third_party/blink/renderer/platform/media/web_media_player_impl.cc), ~3712-3755):
- Audio-only media with unmuted audio is never paused when hidden.
- Video in PiP is never paused.
- If background media suspend is enabled, pause unless audio is preserved, **and** (when `kResumeBackgroundVideo` is on) unless `allow_background_video_playback_` is true.
- `kPauseMutedBackgroundAudio` treats volume 0 as not preserving audio.

`allow_background_video_playback_` becomes true in `Play()` only when `has_transient_user_activation_cb_` returns true ("User initiated play unlocks background video playback"), or in `UnlockBackgroundPlayback()` ("Authorized system resume", e.g. the media notification) (same file, ~1008-1030).

Defaults:
- `kResumeBackgroundVideo` and `kPauseMutedBackgroundAudio` are enabled by default on Android only ([media_switches.cc](https://chromium.googlesource.com/chromium/src/+/HEAD/media/base/media_switches.cc)).
- `IsBackgroundMediaSuspendEnabled()` returns true on Android phones. With `kAndroidEnableBackgroundMediaLargeFormFactors` it returns false on tablets and desktop-class devices ("do not suspend background media for devices with large displays"), and always false off Android ([render_frame_media_playback_options.cc](https://chromium.googlesource.com/chromium/src/+/HEAD/content/public/renderer/render_frame_media_playback_options.cc)).

**Documented.**
- [Chrome 58](https://developer.chrome.com/blog/media-updates-in-chrome-58): Chrome on Android pauses autoplaying muted videos when offscreen.
- [Chrome 61](https://developer.chrome.com/blog/chrome-61-media-updates): Chrome disables the *video track* of MSE video played in the background to save battery. In current source, `ShouldDisableVideoWhenHidden()` keeps audio playing and skips this for streaming resources, PiP, and long-keyframe-interval content.

**What this means for StreamKeepr.** Unmuted playback that started from a tap continues through an Android screen lock. If `play()` runs after the click's transient activation has expired, playback is "locked" and pauses when hidden. StreamKeepr calls `play()` after the playlist and metadata load (`playWhenReady`, `VideoPlayer.razor.js:805-806`, set from `autoplay` at `:1136`). The user can recover by pressing play in the media notification, which counts as an authorized system resume. The HTML spec leaves transient activation duration to the UA. **Test**: route-selection autoplay, then lock.

**Device result (#442).** OnePlus 15, Android 17, Chrome and the installed app, unmuted over Bluetooth headphones. A finished recording that started by itself paused on lock, as expected. A live recording started by a tap on the control bar's play button *also* paused on lock, which the source reading above does not predict: the play button calls `video.play()` synchronously in the click handler (`player-engine.js` `togglePlay`). In both cases playback resumed by itself on unlock, from where it paused (live stayed behind the live edge, no stall), and the media notification's play button resumed it and kept it playing while locked. The automatic resume on unlock points to Chromium's own background pause rather than the app. Whether the tap's unlock is lost inside Chromium (for example reset by a later internal pause or source change) or the OEM's power management pauses it is **unverified**.

**Installed Android PWA.** No Chromium source path distinguishes a WebAPK/standalone display from a tab for media backgrounding in the files above. **Unverified** (inferred).

### 3.3 Video vs audio elements, audio-only route

- WebKit restricts by media type, so an `<audio>` element, or a `<video>` whose loaded media has no video track, keeps playing on iOS lock (§3.1). Chromium likewise never pauses unmuted audio-only media when hidden (§3.2).
- An "audio-only" or "listen" mode would need a separate audio-only rendition: an audio-only HLS variant or `EXT-X-MEDIA` audio group. StreamKeepr records a single muxed stream today. The mode would have to be chosen *before* locking. JS cannot reliably react in time: WebKit interrupts at `applicationDidEnterBackground`, and Apple documents no ordering relative to `visibilitychange`. **Unverified**; needs a recorder or transcode change and owner approval.

### 3.4 Picture-in-Picture as a route

- **iOS.** PiP overrides the `EnteringBackground` interruption but not `SuspendedUnderLock` (§3.1). Flow that should keep audio: tap PiP (or go home from native fullscreen), then lock. Locking directly from inline playback still pauses. **Verified on an iPhone** (#442). `requestPictureInPicture()` needs a user gesture, so it cannot run on `visibilitychange`.
- **Chrome desktop 134+.** [Automatic PiP for media playback](https://developer.chrome.com/blog/automatic-picture-in-picture-media-playback): eligible web apps that register a Media Session `enterpictureinpicture` action handler get the callback when the user switches tabs, and may open PiP without a gesture. Documented for desktop only. Not a phone screen-lock mechanism.
- **Chromium.** PiP video is exempt from background pause (`ShouldPausePlaybackWhenHidden`, §3.2).
- The W3C Media Session spec defines the `enterpictureinpicture` action ([Media Session](https://w3c.github.io/mediasession/)).
- WebKit `main` has no `autopictureinpicture` attribute handling in `HTMLVideoElement.cpp` (grep, 2026-12-04).

## 4. Media Session API

**Spec** ([W3C Media Session](https://w3c.github.io/mediasession/)):
- `navigator.mediaSession` exposes `metadata` (`MediaMetadata`), `playbackState` (`"none"|"paused"|"playing"`), `setActionHandler(action, handler)` and `setPositionState(state)`.
- Actions include `play`, `pause`, `seekbackward`, `seekforward`, `previoustrack`, `nexttrack`, `skipad`, `stop`, `seekto`, `enterpictureinpicture` and others.
- `MediaPositionState.duration` "should always be positive and positive infinity can be used to indicate media without a defined end such as live playback".
- The UA may remove `play` or `pause` from available actions based on the actual playback state, and may drop actions when space is short.

**Chrome** ([Customize media notifications](https://developer.chrome.com/blog/media-session)):
- "Media action controls won't be shown unless you set the proper action handler."
- The media notification also appears on lock screens and paired wearables.
- "Chrome for Android requests 'full' audio focus to show media notifications only when the media file duration is at least 5 seconds."

**Safari.** Media Session API support shipped in Safari 15 ([Safari 15 features](https://webkit.org/blog/11989/new-webkit-features-in-safari-15/)). WebKit separately decides whether an element may become Now Playing (`MediaElementSession::canShowControlsManager`, [MediaElementSession.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/html/MediaElementSession.cpp) ~760-830). Muted elements are excluded. Elements must have (or have had) audio and must be permitted to play, and gesture/playback conditions apply. A video in a hidden page is excluded only on tvOS.

**Required for StreamKeepr:**
- `metadata` (title = recording title, artist = streamer login, artwork = thumbnail).
- `play`/`pause` handlers that call `video.play()`/`video.pause()`. The handler-initiated `play` is how a user recovers from the iOS lock pause.
- Keep `playbackState` in sync from `play`/`pause` events.
- `setPositionState({duration, position, playbackRate})`. For a live recording use `duration: Infinity`, or a DVR-window value. **Test** how each OS renders `Infinity`.
- Optional: `seekto`/`seekbackward`/`seekforward` for VOD; `enterpictureinpicture` for desktop Chrome.
- Clear the handlers and set `metadata = null` on player dispose.

Media Session itself does not grant background playback on either engine. No source path above consults it for the pause decision.

## 5. MSE, ManagedMediaSource and native HLS

### 5.1 Which engine StreamKeepr uses

- `hasMediaSource()` returns true if `MediaSource` *or* `ManagedMediaSource` exists (`VideoPlayer.razor.js:99-101`), and `attach()` then prefers hls.js (`:700-748`). It falls back to native HLS only if hls.js is unsupported (`:750-754`).
- So on iPhone with iOS 17.1+ the player uses **hls.js on ManagedMediaSource**, not native HLS. On iPad and macOS it uses classic MSE.
- `docs/player-contract.md:253` still describes iOS Safari as native HLS. That is stale for iOS 17.1+.

### 5.2 ManagedMediaSource

- **Documented.** MMS shipped for iPad/Mac in Safari 17.0 and for iPhone in Safari 17.1. It is "available when an AirPlay source alternative is present, or remote playback is explicitly disabled" ([Safari 17.0](https://webkit.org/blog/14445/webkit-features-in-safari-17-0/), [Safari 17.1](https://webkit.org/blog/14735/webkit-features-in-safari-17-1/)).
- **Spec** ([MSE 2, W3C WD 2026-11-09](https://www.w3.org/TR/2026/WD-media-source-2-20261109/) §7, §9): the UA may evict MMS buffered data "for any reason" (`bufferedchange`). `streaming` flips from false to true (`startstreaming`) when the buffer cannot support uninterrupted, efficient playback, and from true to false (`endstreaming`) when it can. Detaching ends streaming.
- **Source.** WebKit `ManagedMediaSource::monitorSourceBuffers` ([ManagedMediaSource.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/Modules/mediasource/ManagedMediaSource.cpp)) uses thresholds `ManagedMediaSourceLowThreshold` = 10 s and `ManagedMediaSourceHighThreshold` = 30 s (UnifiedWebPreferences.yaml). Streaming starts below 10 s ahead and ends at 30 s ahead. A 30 s `streamingTimer` then sets `streamingAllowed = false` "due to policy". No visibility or background check exists in this file. Background pausing comes from the generic element policy in §3.1.
- **hls.js 1.7.4.** Default config has `preferManagedMediaSource: false` (`hls.mjs:38352`), so MMS is used only when `MediaSource` is absent, which is the iPhone case. [API.md](https://github.com/video-dev/hls.js/blob/v1.7.4/docs/API.md#prefermanagedmediasource) documents default `false`, but its sample default-config block lists `true`. The code is authoritative. With MMS, hls.js attaches through a `<source>` child and sets `media.disableRemotePlayback = true` (`hls.mjs:7125-7139`, "ManagedMediaSource will not open without disableRemotePlayback set to false or source alternatives"). It also maps `endstreaming` → `hls.pauseBuffering()` and `startstreaming` → `resumeBuffering()` (`hls.mjs:6840-6859`, `:7150-7151`).
- **Consequence.** AirPlay, the one iOS override that keeps video+audio playing under lock, is disabled under MMS unless StreamKeepr appends a native-HLS `<source>` alternative and resets `disableRemotePlayback = false` after attach, as API.md describes.

### 5.3 Native HLS vs MSE in the background

- On iOS the lock pause applies to native HLS and MSE alike (§3.1). Native HLS is no route to background video+audio. It might matter for *buffering* while PiP or AirPlay plays in the background, because AVFoundation fetches segments without page JavaScript. **Unverified.**
- hls.js drives loading from main-thread timers: `self.setInterval` tick in `TaskLoop.setInterval` (`hls.mjs:10258-10261`), the 100 ms abandon-rules check (`:5125`) and append timeouts (`:8591`). Live playlist refresh is timer-driven too. If the page is throttled or frozen, fragment loading and playlist refresh stall. The worker (`enableWorker: true`, `VideoPlayer.razor.js:21`) only offloads transmuxing.
- hls.js 1.7.4 has no `visibilitychange` handling (`rg` over `hls.mjs`, 2026-12-04).
- **Chrome.** An audible page gets only minimal timer throttling. [Chrome 88 timer throttling](https://developer.chrome.com/blog/timer-throttling-in-chrome-88): minimal throttling applies if "the page has made noises in the past 30 seconds … a silent audio track doesn't count". Intensive throttling (once per minute) applies after 5 minutes hidden and silent.
- **iOS.** The UI process holds a foreground process assertion "because we are playing audio" while the page is audible, and drops it 10 s after audio stops (`audibleActivityClearDelay = 10_s`, [WebPageProxy.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebKit/UIProcess/WebPageProxy.cpp) ~599, ~4230-4245; [WebProcessActivityState.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebKit/UIProcess/WebProcessActivityState.cpp) "View is playing audio"). While audio plays in the background (PiP, audio-only, AirPlay), JS and hls.js keep running. After the lock pause, the WebContent process may suspend ~10 s later, which stops JS and closes sockets. **Source**; exact suspension timing **Unverified**.

## 6. Page lifecycle and the Blazor Server circuit

### 6.1 Lifecycle events

- **Documented** ([Page Lifecycle API](https://developer.chrome.com/docs/web-platform/page-lifecycle-api)): states are *hidden* (via `visibilitychange`) → *frozen* (`freeze`; timers and fetch callbacks don't run) → *discarded* (no event; `document.wasDiscarded` after reload). `resume` and `pageshow` fire on unfreeze. The FAQ lists "Playing audio" as a legitimate reason not to freeze a hidden page. On mobile, *hidden* is often the last reliably observable state.
- StreamKeepr flushes progress on `pagehide` and on `visibilitychange` → hidden (`VideoPlayer.razor.js:858-861`), as the contract requires (`docs/player-contract.md:142`). It does nothing on `freeze`/`resume` and does not tear down. That is correct for R4.

### 6.2 Blazor Server circuit behaviour (Microsoft Learn, .NET 10/11)

- Disconnected circuits are retained for `CircuitOptions.DisconnectedCircuitRetentionPeriod`, default **3 minutes** ([API docs](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.components.server.circuitoptions.disconnectedcircuitretentionperiod?view=aspnetcore-10.0)). StreamKeepr does not override it (`Program.cs:393`, no `CircuitOptions` configuration).
- "When the user navigates back to an app with a disconnected circuit, reconnection is attempted immediately" ([SignalR guidance](https://learn.microsoft.com/en-us/aspnet/core/blazor/fundamentals/signalr?view=aspnetcore-10.0)).
- `rejected` means "the server was reached but refused the connection, and the user's state on the server is lost". The doc's sample calls `location.reload()` (same page).
- **Circuit state persistence** is on by default with `AddInteractiveServerComponents`: up to 1,000 circuits in memory for 2 hours (`PersistedCircuitInMemoryRetentionPeriod`). Pausing "evicts the circuit"; resuming "establishes a new circuit and initializes it using the persisted state". Only `[PersistentState]` members are restored ([server state management](https://learn.microsoft.com/en-us/aspnet/core/blazor/state-management/server?view=aspnetcore-11.0)).
- **Auto-pause** is an opt-in package (`Microsoft.AspNetCore.Components.Server.AutoPause`, default `HiddenDelay` 2 min). It vetoes the pause "while … audio/video is playing" and defers it during PiP. Microsoft states that on mobile "the operating system suspends the page's JavaScript shortly after the app is backgrounded (within seconds on Android, up to about 30 seconds on iOS)", so graceful auto-pause "isn't a supported scenario on mobile". This is a general statement. §5.3 shows an audible page is kept running on both engines. StreamKeepr does not use auto-pause.

### 6.3 What happens on lock → unlock in StreamKeepr

- **Audible playback continues (Android; iOS PiP/audio-only).** The page stays running, the WebSocket can stay up, and nothing happens on unlock. Best case.
- **Playback paused (iOS direct lock) or silent.** JS suspends after the platform delay (~10 s on iOS per §5.3). SignalR drops. On unlock:
  - Blazor reconnects immediately. A transient reconnect stays quiet and "playback keeps going" (`wwwroot/js/reconnect.js:47-56`, `Components/Layout/ReconnectModal.razor`).
  - If the server dropped the circuit (> 3 min, or server restart), the state becomes `rejected` and `reconnect.js:60-61` calls `location.reload()`. That reloads the page and the player. A failed `resumeCircuit()` also reloads (`:80-81`, `:97-98`).
  - A `failed` state waits for `visibilitychange` and retries (`:58-59`, `:105-107`).
  - With a resumed (persisted) circuit, the framework creates a new circuit and re-renders. The `VideoPlayer` component instance is new, so `DisposeAsync` → JS `dispose` (`VideoPlayer.razor:385-393`, `VideoPlayer.razor.js:1212-1234`) and a fresh `init` are expected. That is a player restart, not a seamless resume. **Unverified**: needs a test of whether Blazor re-uses the existing DOM node on resume.
- **Implication.** Lock longer than 3 minutes while paused gives a reload or restart on unlock. Options for owner decision (not evaluated here): raise `DisconnectedCircuitRetentionPeriod`; make the player robust to circuit loss (playback already runs in JS; only progress, chat and playhead dispatch need the circuit); or replace `location.reload()` on `rejected` with a circuit resume that preserves the playback position. Progress is already flushed on hide, so a reload resumes near the right position.

## 7. PWA manifest and service worker

- StreamKeepr links `manifest.webmanifest` (`Components/App.razor:12`) with `"display": "standalone"` (`wwwroot/manifest.webmanifest`). That is what makes iOS launch it as a standalone home-screen web app (bug 198277 discussion: `minimal-ui` falls back to a Safari tab on iOS). No service worker is registered (`rg` over `src/StreamKeepr`, 2026-12-04).
- No primary source read here (WebKit media-session code, Chromium `WebMediaPlayerImpl`, W3C Media Session, Chrome Page Lifecycle docs) makes background media depend on a manifest or service worker. A SW cannot keep media playing: playback lives in the document. A SW cannot hold the SignalR connection either. **Finding of absence**, not a vendor statement.
- iOS-specific: since 15.4 the standalone mode reportedly matches Safari for background audio (§3.1, Observed).

## 8. Wake Lock and Audio Session

- **Screen Wake Lock** "provides a mechanism to prevent devices from dimming or locking the screen" (shipped in Safari 16.4, [Safari 16.4 features](https://webkit.org/blog/13966/webkit-features-in-safari-16-4/)). It is the opposite of surviving a lock: it keeps the screen on while the page is visible. It could be offered as "keep screen on while watching", but it does not help background audio.
- **Audio Session API** ([W3C Audio Session draft](https://w3c.github.io/audio-session/)): `navigator.audioSession.type` takes `auto|playback|transient|transient-solo|ambient|play-and-record`. `playback` is for "video or music playback". Safari 16.4 shipped "Support for a subset of the AudioSession Web API" ([Safari 16.4](https://webkit.org/blog/13966/webkit-features-in-safari-16-4/)). The spec defines interruption and mixing, not background permission. [WebKit bug 261554](https://bugs.webkit.org/show_bug.cgi?id=261554) "[iOS] AudioContext is getting suspended when page goes in the background even if navigator.audioSession.type is set to playback" (2023-09-14, RESOLVED FIXED) concerns Web Audio only. In WebKit source, `<video>` background behaviour is decided by the media-type restrictions in §3.1, which do not read the audio session type. Setting `type = "playback"` is harmless, but expect no change for video+audio under lock. **Unverified on device.**

## 9. Gap analysis vs current player

| Area | Current code | Gap / action |
|---|---|---|
| Lock-screen controls | None. No `navigator.mediaSession` in `src/StreamKeepr` | Add metadata, play/pause, playbackState and position state (R3). Required to resume on iOS after the lock pause and to show the Android notification controls |
| Background unlock (Android) | `play()` after metadata via `playWhenReady` (`VideoPlayer.razor.js:805-806`, `:1136`, `:1155`, `:1205`) | Playback may be "locked" if activation expired. Test. If confirmed, consider starting `play()` within the gesture, or accept that the notification's play unlocks it |
| Engine on iPhone | hls.js + MMS whenever `ManagedMediaSource` exists (`:99-101`, `:702-748`); `disableRemotePlayback` forced true by hls.js | AirPlay disabled. To keep the AirPlay route, append a native-HLS `<source>` alternative and reset `disableRemotePlayback` after attach (hls.js API.md). Update the stale `docs/player-contract.md:253` |
| Hide/resume handling | Progress flush only (`:858-861`). No teardown | OK. Consider a resume-side check: on `visibilitychange` → visible (or `resume`), if live and behind the edge, re-sync. hls.js has no hook of its own (R6) |
| PiP | Button-only, hidden when unsupported (`:515-535`) | Keep. Document "PiP then lock" as the iPhone path for background audio with video. Optional `enterpictureinpicture` handler (desktop Chrome) |
| Circuit loss on unlock | `reconnect.js` reloads on `rejected` and failed resume (`wwwroot/js/reconnect.js:60-61`, `:80-81`, `:97-98`); default 3-min retention | Unlock after > 3 min paused → full reload. Owner decision (§6.3) |
| Muted playback | Muted pref restored (`:446`) | Muted video always pauses when hidden on both engines. Expected; document it |
| Audio-only mode | None | Optional R10; needs an audio-only rendition |

## 10. Open questions (need on-device testing)

1. iPhone (iOS 18/26) Safari and home-screen app: confirm inline unmuted hls.js/MMS playback pauses on lock, resumes from lock-screen play, and auto-resumes on unlock. Does lock-screen play keep running under lock, or is it interrupted again?
2. iPhone: does PiP → lock keep audio playing, and does buffering (hls.js timers on MMS) continue long enough for a live stream (more than the 30 s MMS high threshold)?
3. iPad: same tests with classic MSE. Does iPadOS treat a Stage Manager / split-view hidden window as "background"?
4. Does a `<video>` with an audio-only HLS variant keep playing on iOS lock, and how does the element report `hasVideo` mid-stream after a variant switch? **Answered for #435:** on an iPhone, audio-only mode (a separate audio-only source, not a variant switch) keeps playing on lock.
5. Android Chrome and WebAPK: confirm continuation after (a) a tap-initiated play and (b) `playWhenReady` auto-play after route selection. Check the media notification for a live stream (`duration: Infinity`).
6. Blazor: on resume of a persisted circuit, is the `VideoPlayer` disposed and re-initialized (player restart), or is the DOM node kept? Measure how long the WebSocket survives on iOS with (a) audible PiP playback and (b) the lock pause.
7. Does `navigator.audioSession.type = "playback"` change anything for `<video>` on iOS 17+? The source reading says no.
8. How do iOS Now Playing and the Android notification render `setPositionState({ duration: Infinity })`? Does a live DVR window need a finite duration to allow seeking?

## 11. References

- WebKit source (main @ `ff1886f0550b`, 2026-12-04): [MediaSessionManagerIOS.mm](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/platform/audio/ios/MediaSessionManagerIOS.mm), [MediaSessionManagerInterface.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/platform/audio/MediaSessionManagerInterface.cpp), [PlatformMediaSession.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/platform/audio/PlatformMediaSession.cpp), [HTMLMediaElement.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/html/HTMLMediaElement.cpp), [MediaElementSession.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/html/MediaElementSession.cpp), [ManagedMediaSource.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/Modules/mediasource/ManagedMediaSource.cpp), [UnifiedWebPreferences.yaml](https://github.com/WebKit/WebKit/blob/main/Source/WTF/Scripts/Preferences/UnifiedWebPreferences.yaml), [WebPageProxy.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebKit/UIProcess/WebPageProxy.cpp), [WebProcessActivityState.cpp](https://github.com/WebKit/WebKit/blob/main/Source/WebKit/UIProcess/WebProcessActivityState.cpp)
- WebKit bugs: [198277](https://bugs.webkit.org/show_bug.cgi?id=198277), [232909](https://bugs.webkit.org/show_bug.cgi?id=232909), [261554](https://bugs.webkit.org/show_bug.cgi?id=261554)
- WebKit blog: [Safari 15](https://webkit.org/blog/11989/new-webkit-features-in-safari-15/), [Safari 15.4](https://webkit.org/blog/12445/new-webkit-features-in-safari-15-4/), [Safari 16.4](https://webkit.org/blog/13966/webkit-features-in-safari-16-4/), [Safari 17.0](https://webkit.org/blog/14445/webkit-features-in-safari-17-0/), [Safari 17.1](https://webkit.org/blog/14735/webkit-features-in-safari-17-1/)
- Chromium source (HEAD, 2026-12-04): [web_media_player_impl.cc](https://chromium.googlesource.com/chromium/src/+/HEAD/third_party/blink/renderer/platform/media/web_media_player_impl.cc), [media_switches.cc](https://chromium.googlesource.com/chromium/src/+/HEAD/media/base/media_switches.cc), [render_frame_media_playback_options.cc](https://chromium.googlesource.com/chromium/src/+/HEAD/content/public/renderer/render_frame_media_playback_options.cc)
- Chrome for Developers: [Media updates in Chrome 58](https://developer.chrome.com/blog/media-updates-in-chrome-58), [Chrome 61 media updates](https://developer.chrome.com/blog/chrome-61-media-updates), [Media Session notifications](https://developer.chrome.com/blog/media-session), [Automatic PiP for media playback](https://developer.chrome.com/blog/automatic-picture-in-picture-media-playback), [Page Lifecycle API](https://developer.chrome.com/docs/web-platform/page-lifecycle-api), [Timer throttling in Chrome 88](https://developer.chrome.com/blog/timer-throttling-in-chrome-88)
- Specs: [W3C Media Session](https://w3c.github.io/mediasession/), [W3C Media Source Extensions 2 (WD 2026-11-09)](https://www.w3.org/TR/2026/WD-media-source-2-20261109/), [W3C Audio Session](https://w3c.github.io/audio-session/)
- hls.js 1.7.4: [API.md `preferManagedMediaSource`](https://github.com/video-dev/hls.js/blob/v1.7.4/docs/API.md#prefermanagedmediasource), vendored `hls.mjs`; [issue #6725](https://github.com/video-dev/hls.js/issues/6725)
- Microsoft Learn: [Blazor SignalR guidance](https://learn.microsoft.com/en-us/aspnet/core/blazor/fundamentals/signalr?view=aspnetcore-10.0), [server-side state management](https://learn.microsoft.com/en-us/aspnet/core/blazor/state-management/server?view=aspnetcore-11.0), [`DisconnectedCircuitRetentionPeriod`](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.components.server.circuitoptions.disconnectedcircuitretentionperiod?view=aspnetcore-10.0)
- Secondary (unverified): [Vindral background playback docs](https://docs.vindral.com/playback/websdk/background-playback/)
