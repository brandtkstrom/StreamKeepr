StreamKeepr is a personal DVR for Twitch. It captures streams to disk as HLS playlists and plays them back in the browser. This system is its interface built from **MudBlazor** components, themed as one colourful dark theme built entirely from MudBlazor's own colours: its default dark grounds, and vivid accents from the Material palette in `MudBlazor.Colors`. One idea governs every screen: **the video is the product.** The library, details, stats and chat sit beside or under the player and collapse out of its way.

Read **MudBlazor theme** for the `MudTheme` that carries these tokens into the app, and **Component map** for which MudBlazor component replaces each of StreamKeepr's own primitives.

## Layout

**StreamKeepr is video first.** The player is the largest thing on every watch screen and fills the space it is given. Everything else is beside it, under it, or behind a tap.

### The template

The shell is MudBlazor's **Layout 2 wireframe** (Getting Started › Wireframes: app bar plus a drawer clipped under it), made responsive with `MudBreakpointProvider` and CSS media queries. `MudHidden` is not used: it renders nothing until the circuit knows the breakpoint, so a phone's prerendered page would have no bottom-bar links. See `AppShell`.

| Width (MudBlazor breakpoint) | Top bar | Navigation | Watching a recording |
|---|---|---|---|
| **Md and up** (≥ 960px): laptop, desktop | `MudAppBar`, 64px: labeled library toggle, wordmark, recording tally, search shortcut, settings, account avatar | `MudDrawer Variant="Mini" ClipMode="Always"`: the 72px rail, or the 320px library when opened; the library carries the search, sort and filters | One content column: the player, the title block with its viewer chip and More actions menu at the top right, Chapters (when there are any) and Viewers (when there are samples, closed by default); the live/reconnecting status sits with the channel byline; Statistics is an overlay inside the player. The open chat is a 400px drawer docked to the right edge under the app bar, and the content reserves its width. |
| **Sm** (600–959px): tablet, small window | `MudAppBar Dense`, 48px: wordmark, search shortcut, account | Bottom app bar (`BottomNav`); the library is a temporary drawer | Player edge to edge, then the title block (with the live status beside the channel byline), then `MudTabs`: Chat · Chapters · Stats (Chapters only when there are any); the viewer chip is desktop-only |
| **Xs** (< 600px): phone portrait | Dense, 48px: wordmark, search shortcut, account; a back arrow on the watch page | Bottom app bar; temporary drawer | As Sm, with the player sticky under the top bar while the tabs scroll |
| Phone landscape (height < 500px) | Hidden | Hidden | The player fills the screen, with controls overlaid |

### The player

- On watch pages the player is **as wide as its column** (no max-width, and only the `space-4` gutter on desktop) and keeps 16:9. Its height is capped at the viewport height minus the app bar, the top and bottom gutters and `player-peek` (88px), so the recording's title always shows below it without scrolling. When the cap applies, the video letterboxes inside the black frame.
- Opening a recording on desktop collapses the drawer to the rail. Home opens it fully again. Both choices are remembered per viewer.
- **Theater mode** (desktop only) makes the player span the view to the open chat drawer's divider: no drawer, no gutters, no gap before the drawer. Its height is capped at the viewport minus the app bar. The title block, Chapters and stats below it keep 16px side padding, and the chat drawer keeps its docked geometry. Fullscreen takes over theater mode's job on phones.
- Nothing ever sits above the player, and nothing sits to the right of the open chat: it is a 400px drawer docked to the right edge under the app bar, from its bottom to the viewport's bottom. Closed, it leaves no width, strip or gap.
- The recording's title, meta and actions sit directly under the player on the page, not in a panel; the viewer chip (the estimated count at the playhead) and a More actions menu sit beside the title, with Copy, Export, Stop and Delete in that menu (`RecordingDetails`). The live/reconnecting status sits at the right of the channel byline. The chapters are their own panel, `Chapters`, shown only when the recording has chapters.

### The rest

- **Dialogs and menus float over the page.** Settings is the `/settings` page and the only settings destination (ADR-0016): opening it from a recording leaves the player, so playback stops.
- **The default view** at `/`, before a recording is open, is `Home`: every active recording (`Recording` or `Reconnecting`) in one row, and the 20 most recent complete recordings (`Saved` or `Partial`) in a second row below, both newest first by start time. The rows fill the window's width, showing as many cards as fit.
- Watch and Home pages have no width cap. Forms (Settings) cap at `form-max-width` (760px) for readable line lengths.
- **Search lives with its results**, in the library's toolbar, at every width. The app bar's search button (and `/`) opens the library and focuses the field. On phones, settings moves to the bottom bar; GitHub and Twitch links live in Settings › About.
- **The recording tally is the app bar's one loud element.** On Md and up it names the channels being captured and opens the library filtered to Recording. Below Md the bottom bar's Library dot carries the same state.
- The library drawer's footer shows disk usage.
- Maximise viewing area by collapsing things, not by scrolling. Remember each collapse per viewer.
- Touch targets are at least 40px, 48px in the bottom bar and tabs. The player's seek slider is the one continuous-scrub exception: a 28px band above the 48px control bar, spanning the column minus its `space-4` side margins. Nothing scrolls sideways except the Home rows, which scroll inside themselves.
- Empty, no-match and not-found states get an icon, one headline, one sentence and at most one action. See `EmptyStates`.

## Library ordering

- Group recordings **by streamer**, and sort **newest first at every level**. The library lists the streamers; picking one opens its recordings in a column to the right (`LibraryDrawer`). Streamers sort by their latest recording, and a streamer being captured right now is always on top. Inside a streamer, recordings sort by start time, descending, under day headers: `Today`, `Yesterday`, then `Wed, Nov 4`.
- The drawer toolbar states what the library is and what is in it ("4 channels, 8 recordings"), holds the search field, and states the order ("Newest first") as its own menu button.
- Filter chips (All · Recording · Saved) sit under the search field as a single-select `MudChipSet`; selected chips are filled and do not add a checkmark. Search filters the same list and marks matches with `highlight`.

## Color

- There is one theme, **MudBlazor Dark**, and the app is dark only. Every colour comes from MudBlazor 9.12.0: the grounds are `PaletteDark`'s defaults, and the accents and greys are `MudBlazor.Colors` constants. Each constant is a source token named after it (`purple-accent-1` = `Colors.Purple.Accent1`, `gray-darken-4` = `Colors.Gray.Darken4`). Components use the role tokens, never the source tokens or raw hex.
- The role tokens are named after MudBlazor's `Palette` properties (`primary` = `Palette.Primary`, `drawer-background` = `Palette.DrawerBackground`, and so on), so the theme is a straight transcription.
- **The colour is in the accents, on neutral grounds.** The roles are: `primary` = Purple A1 (magenta) · `secondary` = Cyan A3 · `tertiary` = Indigo A1 · `info` = Light Blue A2 · `success` = Green A3 · `warning` = Amber A3 · `error` = Red A1 · `rec` = Red A2 · `highlight` = Yellow A2. Each one has a job, so several can share a screen and still read: playback is magenta, network is cyan, the stream itself (chapters and viewer count) is indigo, and states are green, amber and red.
- **Each channel has a channel colour.** `channel-1` … `channel-8` (Deep Purple, Cyan, Pink, Amber, Light Green, Orange, Indigo, Teal accents) are assigned by a stable hash of the Twitch login. They fill the channel's avatar, with the initial in `channel-contrast-text`, and colour their name in chat, so a channel looks the same everywhere. They never mean a state.
- Grounds are MudBlazor's neutral dark greys: `appbar-background` and `drawer-background` #27272f → `background` #32333d → `surface` #373740 (panels, menus, dialogs) → `surface-raised` Gray Darken 3 (tiles). Theater mode drops to `background-gray`, Gray Darken 4. `selection` is Purple Darken 4, a deep tint of `primary`, for the selected row and the current chapter. Elevate with a higher step, not with a shadow.
- Text is `text-primary` (Gray Lighten 4) and `text-secondary` (Gray Lighten 1). Both reach at least 5.3:1 on every ground, `surface-raised` and `selection` included.
- Every bright fill takes `gray-darken-4` text through its `*-contrast-text` token (at least 5:1). Never put white on a Material accent. `twitch` is the one exception, with a white label.
- `primary` marks the one main action per region, the selected filter chip, active toggles, the focus ring and progress. It is text-safe on every ground except `surface-raised`, where it is icon-only.
- **Reserved colours.** `rec` means "a capture is being written right now": the app bar's tally dot, the REC chip, the live-edge tick and the live ring on an avatar. It is the brighter Red A2 and only ever a fill or a dot. `error` is the lighter Red A1, so error text stays legible, and an error always carries the warning icon or a word. `warning` marks partial captures, reconnecting, low disk and the polling fallback. `success` marks a connected Twitch account and healthy service. `twitch` is Twitch's own purple, kept exact, and appears only on the Connect with Twitch button.
- The player keeps its own fixed colours: `player-background` (black), `player-scrim` behind its strips, `player-text` over them, and `player-accent` (= `primary`) for the played range. No gradients.
- In stats charts, video series are `primary`, network series `secondary`, and the viewer-count chart `tertiary`. Chapter ticks and offsets are `tertiary` too: indigo always means the stream itself. Draw one series per sparkline, and set labels in text tokens, never in the series colour.

## Typography

- Type is **MudBlazor's own typography**: its default `Typography` from 9.12.0, unchanged, in **Roboto** (falling back to Helvetica, then Arial). Sizes, weights, line heights and letter-spacing are MudBlazor's for every slot. The single override is `Button.TextTransform = "none"`, so buttons keep sentence case.
- Roboto is self-hosted as one variable font, subset to Latin (see **MudBlazor theme**). The app makes no font requests to a CDN.
- MudBlazor's H1–H3 are display sizes (96, 60 and 48px), too large for a dense tool, so the app starts at H4. Use the slots this way:
  - `h4` (34px) for empty and not-found headlines;
  - `h5` (24px) for page titles and the recording title under the player;
  - `h6` (20px, Medium) for panel headers and dialog titles;
  - `subtitle1` (16px) for streamer names, display names, the player-strip title and stats section heads;
  - `subtitle2` (14px, Medium) for library row titles (two lines, then ellipsis) and chapter titles;
  - `body2` (14px) as the default UI text, `body1` (16px) for dialog copy, and `caption` (12px) for dates, durations and logins;
  - `overline` (12px, uppercase, wide tracking) for status chips and stat labels only.
- There is no monospace face. Numbers that update or line up (`timecode`, `stat-value`, `stat-hero`, the tally, the library counts and the title-row viewer count/time) are Roboto with `font-variant-numeric: tabular-nums`, so the digits keep a fixed width and never jitter.
- The app bar's recording tally uses `label` (caption size at Medium) and sentence case: "2 channels recording", never "REC 2".
- Two additions sit outside MudBlazor's `Typo` enum, built from its metrics: `label` (caption size at Medium, for day headers and filter chips) and `wordmark` (h6 size at Bold).
- Weight carries hierarchy the MudBlazor way: Light 300 only in the unused display sizes, Regular 400 for text and most headings, Medium 500 for h6, subtitle2, buttons and labels, and Bold 700 only in the wordmark.
- Use **sentence case everywhere** except `overline` (REC, PROCESSING, PARTIAL).
- Mark search matches with `MudHighlighter` (`Class="sk-mark"`), styled `highlight` behind `highlight-contrast-text`.

## Shape, spacing, elevation

- Spacing uses MudBlazor's 4px unit: `space-1` 4 (`pa-1`) · `space-2` 8 · `space-3` 12 · `space-4` 16 · `space-6` 24 · `space-8` 32. Use Mud's spacing classes (`pa-4`, `gap-3`, `mb-3`), not inline pixels.
- Corners: `radius-md` (8px) is `DefaultBorderRadius` and covers buttons, fields, menus, thumbnails and tiles. `radius-lg` (12px) is for the player frame, every panel and dialogs. `radius-full` is for chips, avatars, icon buttons and the seek knob. `radius-sm` (4px) is for duration badges and progress bars.
- Panels are flat: `MudPaper Elevation="0" Outlined="true"` on `surface`, with a `lines-default` hairline. The app bar is `Elevation="0"` with a `divider` rule under it. Shadows appear only where something floats: `elevation-8` on menus, popovers and snackbars, `elevation-24` on dialogs, and `elevation-4` on the temporary drawer. Text drawn over video (the Statistics overlay's values) carries `text-shadow-overlay`.

## States and motion

- State layers: the content colour at `hover-opacity` (8%) on hover and `ripple-opacity` (10%) when pressed. Disabled content is at `disabled-opacity` (38%) through `text-disabled` and `action-disabled`.
- Tinted status chips and alerts fill with the status colour at `tint-opacity` (14%). Their label stays `text-primary`, and only the icon or dot takes the status colour, so every chip reads the same way.
- The focus ring is a solid 2px `primary` outline with a 2px offset on every interactive element (≥ 4:1 on every ground). On the Twitch button it lands on the app bar, not on the purple. Inside the player it is `player-accent`.
- Collapse and expand take 300ms with `cubic-bezier(0.2, 0, 0, 1)`. Player overlays fade in over 200ms and hide after 3s idle while playing. Under `prefers-reduced-motion`, the REC pulse and spinners stop, and ripples turn off (`Ripple="false"`).

## Content and voice

- Keep it short, plain and specific. Say what the machine is doing: "Recording now", "Processing", "Partial: gaps in capture", "1.2 TB free", "Live updates paused".
- Dates are relative for the last two days ("Today", "Yesterday"), then "Wed, Nov 4". Durations are "2h 14m" in meta lines and "2:14:07" in timecodes. The deletion countdown follows the duration format: "Expires in 5h 12m", "Expires in 12m". "Deleting soon" replaces it once the expiry has passed and shows until the hourly sweep deletes the session, so for up to an hour.
- **Keep is a command, not a toggle.** On Details, a library row and an Expiring soon card the control is named for the next action ("Keep", then "Stop keeping"), never carries `aria-pressed`, and its accessible name matches its visible or tooltip label. The Kept chip carries the state. The pin is filled when kept and outlined when not, in `action-default`; `primary` is left to the focus ring and the selected-row tint.
- Buttons are verbs: "Connect with Twitch", "Export MP4", "Copy playlist URL", "Stop recording". No exclamation marks, no emoji.
- Destructive dialogs name the thing and the consequence: "Delete recording?" followed by "The files and watch progress are removed permanently." Their confirm button repeats the verb ("Delete"), not "OK".
- Features that need a Twitch login stay visible but disabled, with a tooltip: "Connect Twitch to use this".
- Name a control's keyboard shortcut in its tooltip: "Theater mode (T)". See `Keyboard`.

## Iconography

- In the app, use MudBlazor's built-in **Material Rounded** SVG set (`Icons.Material.Rounded.*`). It adds no font file and no network request, and the icons inherit `currentColor`. This replaces the Material Symbols webfont.
- Sizes: `Size.Medium` (24px) in the app bar, drawer and player; `Size.Small` (20px) in chips, menus and inside buttons (`StartIcon`). The player's title-strip chapter marker is a 14px inline `Toc` exception because it sits in `caption` metadata, not a control; the viewer chip's `ExpandMore` is a 16px disclosure chevron, not a semantic meta icon. Fill shows an "on" state only (play, REC).
- **Use icons to carry meaning, not decoration.** Every navigation destination, section header, toggle and meta field gets one, always beside its text label or with an `aria-label`. Use the same icon for the same idea everywhere:

| Meaning | Icon (`Icons.Material.Rounded.*`) |
|---|---|
| Home · Library · Settings | `Home` · `VideoLibrary` · `Settings` |
| Recording now (live capture) · recent | `Sensors` · `History` |
| Filter: all · recording · saved | `ViewList` · `FiberManualRecord` (in `rec`) · `Inventory2` |
| Chapters · stats · chat | `Toc` · `QueryStats` · `Chat` |
| Chat badges | `Label` |
| Video · network · viewers (stream) | `Videocam` · `NetworkCheck` · `Groups`, in their series colours |
| Category · started · duration · parts · size | `SportsEsports` · `Event` · `Timer` · `FolderOpen` · `Storage` |
| Twitch account · channels · connection | `ManageAccounts` · `LiveTv` · `Wifi` |
| Player | `PlayArrow` / `Pause`, `Replay10` / `Forward10`, `VolumeUp` / `VolumeOff`, `QueryStats`, `Chat`, `PictureInPictureAlt`, `WidthWide` (theater), `Fullscreen` |
| Actions | `PlaylistPlay` (copy playlist URL) · `Output` (export MP4) · `Download` (download an export) · `ContentCopy` (copy stats) · `Delete` · `Stop` · `Refresh` · `Add` |
| Keep · Kept | `PushPin`: filled when kept, outlined (`Icons.Material.Outlined.PushPin`) when not |
| Expiring soon (a session's deletion countdown) | `HourglassBottom`, distinct from `HourglassTop` (Processing) |
| Recording without a thumbnail | `Movie` |
| Back · library · search · more | `ArrowBack` · `VideoLibrary` · `Search` · `MoreVert` |
| GitHub link · Twitch link | `Icons.Custom.Brands.GitHub` · Twitch's Glitch mark (`wwwroot/img/twitch-glitch.svg`, full-colour image; never redrawn) |
| States | `CheckCircle`, `Warning`, `Error`, `Sync`, `CloudOff`, `WifiOff`, `Schedule` (polling) |

- The previews draw their icons from `components/icons.js`, which holds the exact SVG of the `Icons.Material.Rounded` constants from MudBlazor 9.12.0. In the app, use the constants. Inside JS-owned islands and the reconnect dialog, paste the same SVG.
- Settings › About uses Twitch's Glitch mark from `wwwroot/img/twitch-glitch.svg`, unmodified and in full colour, and MudBlazor's own `Icons.Custom.Brands.GitHub`. The Connect with Twitch button keeps `Link`, and the previews keep `LiveTv` because they cannot load the app's static assets. Never redraw the mark.

## Logo

- **The mark:** three stream segments (cyan, `secondary`) flowing into a rounded keep that holds a play symbol (magenta, `primary`). It means a video stream, saved. Files and rules are in the **Logos** and **Favicon** asset groups.
- **In the app bar**, the mark (28px; 24px in the dense bar) sits before the typed wordmark: "Stream" in `text-primary`, "Keepr" in `primary`, in `wordmark` type. The logo carries no state and no red; the recording tally is a separate control.
- **Elsewhere** (README, social cards, docs), use the outlined lockup `streamkeepr-logo.svg` on dark grounds and `streamkeepr-logo-on-light.svg` on light ones. Keep clear space of at least half the mark's height. The minimum size is 16px for the mark and 96px wide for the lockup.
- **The favicon** is the mark on the dark app tile. Link `favicon.svg`, `favicon.ico`, `apple-touch-icon.png` and the manifest icons as the Favicon group's README shows.
