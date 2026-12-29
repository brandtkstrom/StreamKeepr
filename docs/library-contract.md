# Stream Keepr Library Contract

Status: accepted (2026-11-10)
Source: Implementation plan Part 2, F2/F7/F8; `docs/backend-ui-contract.md`; `docs/frontend-foundation-contract.md`; `design-system/components/LibraryDrawer`, `RecordingRow`, `StatusChip`; plan review E-19; amended for the MudBlazor library drawer (#176, ADR 0012), the Home rows (#182; `design-system/components/Home`, `RecordingCard`), and the one-sheet library (2026-11-27: shared toolbar, 320px channel index plus recordings pane, visible row Delete).
Binding: yes. Where this contract differs from the plan, this contract wins.

## 1. Scope

This contract covers the library drawer, grouping and day headers, search/filter/sort, keyboard navigation, long-list rendering, selection, live updates, and the Home rows at `/` (§10), which are two fixed views of the same library. The player's reaction to live changes belongs to the player ticket; the shared library/status changes are exposed here.

## 2. Data and view models

- `LibraryDrawer` consumes `ILibraryView` (`StreamerView`, `RecordingView`, `StorageView`, `LibraryQuery`). Components never read `RecordingLibrary`, `DvrStatus`, `IViewingStore`, or `StorageMonitor` directly.
- `Streamers` includes channels with at least one recording. A watched channel with zero recordings appears in Settings (`ChannelsView`), not the library. `StreamerView.LastRecordedAt?` and `RecordingCount` remain nullable/zero-safe.
- `RecordingView` state rules:
  - `Recording`: session record `Recording` and `DvrStatus.ActiveJob.SessionId == Id`.
  - `Reconnecting`: session record `Recording`, no active job for the session.
  - `Partial`: Complete with more than one part.
  - `Saved`: Complete with one part.
- Status chips: Recording → `Rec`; Reconnecting → `Reconnecting` warning; Partial → `Partial` warning; Saved → no chip. `Processing` exists in the primitive for finalize/export but is not a library state in v3.
- `StatusChip` is a passive `MudChip` (never a control, never in the Tab order): `overline` type, a `tint-opacity` fill of the kind's colour (the neutral Saved kind: 8% `text-primary`, icon `text-secondary`), the label in `text-primary` and only the icon coloured; REC is the one filled chip (`rec`, label `rec-contrast-text`) and its dot stops under reduced motion. A chip changes kind at once, without MudChip's colour fade, so its label never sits on a half-changed fill. Hooks: `data-status` (the kind), `data-status-icon` (the icon name), `data-status-dot` on REC. Callers name icons as Material Symbols names (`check`, `check_circle`, `hourglass_top`, `pause`, `remove`, `schedule`, `sync`, `visibility`, `warning`); an unknown name fails fast. Settings adds one kind, `Healthy` (`data-status="healthy"`: `success` with `CheckCircle`), for a healthy service, a Connected EventSub session, full coverage and the Push chip; Polling is the amber Partial shape with `Schedule` (#179, details-auth-settings contract §8). The expired account chip is the `Error` kind labelled “Twitch session expired” with `role="status"` (#181).
- `Chapters`, `ResumeSec`, `IsSeen`, `HasChat`, `ThumbnailUrl`, `PlaylistUrl`, `DurationSec`, `SizeBytes`, and counts come from `ILibraryView` as defined.

## 3. Grouping and sort

- Streamer groups: a streamer with any `Recording` item is first. Remaining groups follow the selected sort:
  - `newest`: latest `LastRecordedAt` descending.
  - `oldest`: earliest `LastRecordedAt` ascending.
  - `az`: display name/login ordinal ascending.
- Recordings inside a group:
  - `newest` and `az`: `StartedAt` descending.
  - `oldest`: `StartedAt` ascending.
- Ties break by login (groups) or recording `Id` ordinal (rows). The order is deterministic.
- `newest` is the default. The drawer toolbar shows `↓ Newest first`, `↑ Oldest first`, or `A–Z by channel`.
- Recording streamers remain first in every sort; “A–Z” sorts the remaining groups.

## 4. Query, search, filters, and URL

- URL query keys: `q` (search), `state` (filter), `sort` (sort). Missing/invalid values fall back to no search, no filter, `newest`. A selection link also carries `autoplay=1`, the player's one-shot selection intent: `LibraryUrl.Parse` ignores it, `LibraryUrl.With` drops it, and Home removes it after consuming it (player contract §4).
- `state=recording` matches `Recording` and `Reconnecting`; `state=saved` matches `Saved` and `Partial`; anything else means no filter.
- `q` matches title, category, streamer display name, and login; trimmed, case-insensitive, no regex. Matches in titles and streamer names are highlighted by `MudHighlighter` as `mark.sk-mark`.
- Search is debounced 250 ms in JS before crossing the circuit. The library toolbar holds the only field; the app bar's Search shortcut and `/` open the library and focus it, Esc clears it; ignore the shortcut while typing. While the field is not mounted (the wide rail is closed), `/` clicks `[data-library-search]` and waits for the field. A query-only change keeps the temporary drawer open, so typing on a phone never dismisses the field.
- URL updates use `NavigationManager.NavigateTo(..., replace: true)` so filtering does not fill browser history; a copied URL restores the view.
- Filter chips under the search field: a single-select `MudChipSet` (outlined, `CheckMark="false"`, the selected chip filled with `primary`) of All (`ViewList`), Recording (`FiberManualRecord` in `rec`) and Saved (`Inventory2`); each chip is a `role="button"` with `aria-pressed` and `[data-filter]`. Recording also matches Reconnecting; Saved also matches Partial. Below 360px viewport width the chip icons are hidden so the labels fit.
- Empty groups and day headers hide under a filter/search. An empty result shows the drawer's no-match state (`[data-library-no-match]`, design system: EmptyStates, #185): a `Search` icon (`data-empty-icon="search"`), a `subtitle1` headline (`[data-library-empty]`), one `body2` line and one text button. With a search the headline is “No recordings match “{q}””, the line is “Try another title, channel or category.” and **Clear search** removes only `q`, then focuses the search field, which stays mounted. A query-only change keeps the temporary drawer open on a phone. With a filter alone the headline is “No recordings match”, the line names the filter (“Nothing is recording right now.” or “No saved recordings.”) and **Show all recordings** removes only `state`, then focuses the All chip. Both go through `LibraryUrl` with `replace: true`, like the chips and the search field.
- Day headers: `Today`, `Yesterday`, then `Wed, Nov 4` in the viewer's zone (`ViewerClock`). Day headers are not focusable items.

## 5. Drawer structure

```text
nav.sk-drawer#sk-drawer
  rail only: Home icon button, divider
  .sk-drawer-toolbar (expanded only; spans the whole sheet)
    .sk-drawer-head: h2 "Library", counts, [data-sort] MudMenu trigger ("Newest first"), Close [data-drawer-close]
    .sk-drawer-search: SearchField [data-search-input], "/" keycap
    MudChipSet .sk-filters ([data-filter] chips, no check mark)
  MudAlert Warning Dense [data-updates-paused] (polite status; shown while reconnecting) with a Retry [data-reconnect-retry]
  .sk-library-body [data-library-body] (one sheet: the index and the pane)
    .sk-library-channels [data-library-channels] (the 320px channel index)
      [data-drawer-list] [role=listbox] "Channels" [data-channel-list]
        button.sk-channel [role=option] [data-library-channel] (ChannelAvatar, name, meta, count pill, chevron)
      .sk-drawer-foot: StorageMeter ([data-storage]; rail: [data-storage-rail] icon button plus the 24×3px gauge)
    wide only, nothing picked: div.sk-recordings-prompt [data-recordings-pane]
    wide only, loading: [data-recordings-pane] [data-recordings-skeleton]
    section.sk-rec-col.sk-library-pane [data-recordings-column] [data-recordings-pane] (the selected channel)
      .sk-rec-col-head (ChevronLeft "Close {name}'s recordings" or ArrowBack "All channels" below Md, ChannelAvatar, h3 name, meta)
      [role=list] [data-column-body]
        .sk-day (sticky)
        .sk-row-item [role=listitem]: a.sk-row (recording), button [data-row-delete]
  DeleteRecordingDialog (expanded only)
```

- **One sheet.** Md and up the open library is one floating sheet, not a drawer plus a detached column: the 320px channel index on the left and the selected channel's recordings pane (`rec-col-width`) on the right, under one toolbar and one shadow. The sheet widens from 320px to `320px + rec-col-width` only when a pane actually shows (a channel is picked, or one of the wide prompt/skeleton panes is present); with no channels, or no search match, it stays 320px and shows only the index. The page never reflows; `AppShell` keeps the main column at the rail's 72px.
- **The recordings pane owns the content ground.** The index uses `drawer-background`; the pane uses `surface`, separated by a hairline. The pane header is 56px and puts the back control at the seam (left), then the channel's `ChannelAvatar` (40px) and its name in `h6` with the meta in `caption` ("Recording now · 3 recordings"). The avatar is kept on desktop and compact; it is the pane's channel identity.
- **Channels** (design system: LibraryDrawer): a single-select `listbox` of `option` buttons, replacing the old tree. Each option: a `ChannelAvatar` (`MudAvatar Size.Large`: the channel's image, or its initial in `channel-contrast-text` on its **channel colour**; a `rec` `MudBadge` dot while any item is Recording, with an empty `aria-hidden` `[data-live-ring]` hook beside it); name in `subtitle1`; the meta in `caption` (`[data-channel-meta]`: "Recording now", "Paused", or the day of the latest matching recording); the count of matching recordings (`[data-channel-count]`) as a quiet pill, not a stray number; a `ChevronRight` on hover, focus and selection. Picking one sets `aria-selected` (on `selection` with a 3px `primary` bar) and opens its **recordings pane**. Options do not expand.
- **Recordings pane** (`RecordingsColumn`, `[data-recordings-column]`, `clamp(360px, 28vw, 440px)`): the selected channel's 56px header — a back control at the seam, the channel's 40px `ChannelAvatar`, its name as `h3`, and "Recording now · 3 recordings" — then its rows under sticky day headers in a `list`. Md and up it is the right-hand half of the open sheet; a `ChevronLeft` ("Close {name}'s recordings") clears the pick and focuses the channel, leaving the wide "Choose a channel" prompt. Below Md it drills in over the channel index, with an `ArrowBack` "All channels" button; the toolbar stays above it, so search, filter and sort remain in reach. Picking a recording closes the library, the recording already open included. Every time it opens, it opens on the watched recording's channel on a watch page (a deep link picks it once the library has loaded), and on no channel elsewhere: closing the library forgets the channel picked in it, and while it is closed it follows the page. While it stays open, a query-only change keeps the open channel. A channel the search or filter drops closes its pane. The open channel is state in the drawer (`AppShell` cascades `LibraryOpen`), never `UiPreferences`; the old collapsed-groups preference is gone.
- **Before a pick (wide)**: the pane is a `div.sk-recordings-prompt [data-recordings-pane]` with a 48px `VideoLibrary` icon, "Choose a channel" in `subtitle1` and one `body2` line: "Its recordings open here, ready to watch or delete." It is not focusable and is replaced by the channel's pane on the first pick. It is not rendered below Md (there is no second pane) or in the rail.
- **Deleting from a row** (design system: RecordingRow): every row has a `button[data-row-delete]` beside its link ("Delete recording: {title}", a 32px `Delete` icon at the top right **always visible** in `action-default`, red on hover; it does not wait for a hover to be discovered). It opens the shared `DeleteRecordingDialog` (the title block's dialog); Delete on a focused row does the same. When blocked (signed out, `RequiresTwitch.SignedOutMessage` "Connect Twitch to use this"; then `RecordingDelete.BlockedReason`: live, exporting) it is `aria-disabled` with the reason as its tooltip and `aria-describedby`. It is plain markup with a CSS tooltip, not a `MudIconButton` in a `MudTooltip`, because a channel can hold a thousand rows. After a delete the drawer stays open (Escape in the dialog closes only the dialog), the row collapses out over 150 ms (none under reduced motion; `library-keys.js` watches the row while the dialog is open and puts the removed element back, inert and without its hooks, to animate it), the counts drop, a snackbar says "Recording deleted" (the watch page says it instead when the watched recording goes), and focus moves to the row in its place, the one before, or Close. The column keeps its scroll position: the rows after the deleted one shift up and nothing jumps. The row's place is the one it had when the dialog opened, because the library view rebuilds on its own 500 ms timer and may drop the row before the delete returns; searching the rebuilt list would name its end, and focusing the last row would scroll the column to the bottom.
- `RecordingRow`: thumbnail (16:9, `thumb-width`, `surface-raised` placeholder; the `ThumbnailUrl` image as a decorative `<img alt="" loading="lazy">` with `object-fit: cover`, or the `movie` placeholder icon when it is null; duration badge in timecode on `player-scrim`), resume bar in `player-accent` when `ResumeSec` is above 0, live bar in `rec` while Recording, two-line `subtitle2` title, `caption` meta line (`[data-row-meta]`) that appends the expiry countdown, worded exactly as the Home card's (`ExpiringSoon.Countdown`), while the session is inside the 24-hour window and shows no expiry for a kept, open or out-of-window session, status chip except Saved, and a Seen label (`[data-seen-badge]`) when the page's viewer has seen it, read as part of the row's name; hover lays `text-primary` at `hover-opacity` over the row; selected row `aria-current="true"` on `selection` with every line `text-primary`; the row is `<a href="/r/{id}?autoplay=1">` (with the library query) and works with or without the circuit; selecting a row opens the recording playing once, including the row already marked `aria-current` (player contract §4).
- **Channel colour**: `ChannelColor.For(login)` picks `channel-1` … `channel-8` by 32-bit FNV-1a over the trimmed, lower-cased login's UTF-8 bytes, mod 8. It belongs to the login, so the drawer, the rail and (later) chat agree and a removed channel's recordings keep it; the pinned values in `ChannelColorTests` must never change. The avatar carries `data-channel-color`.
- `DayHeader`: not focusable (`role="presentation"`).
- `LibraryRail`: a Home icon button and a short divider, then the channel options as 32px avatars (`Size.Medium`) named in a tooltip; the watched channel's avatar ringed in `primary`; a capturing channel's badge is a 14px `rec` dot that pulses like the logo's (still under reduced motion). The rail is a shortcut strip with no search or filter of its own: it shows every channel regardless of the library's search and state filter (the chosen sort still orders it), and never renders the empty or no-match state in its 72px width. Clicking an avatar clears any retained search/state, expands the drawer with that channel selected and its pane open, and replaces the URL entry (a rail pick is not a history step). The footer shrinks to a `Storage` icon button (`Warning` in `warning` under 10% free) named by its tooltip text; it expands the drawer. `AppShell` cascades the rail state to the drawer (`LibraryRail`).
- The sort menu is the order control itself: a `MudMenu` with `ActivatorContent` wrapping an inert `span.sk-sort` (`data-sort`, "Newest first" + `KeyboardArrowDown`). The activator content is not a nested button; MudMenu's wrapper is the `role="button"`. Items are Newest first, Oldest first and A–Z by channel, the current one with a check icon and `aria-current="true"`; the menu opens leftward over the channels. There is no sort menu in the rail. Opening it focuses the current choice (`LibraryDrawer.razor.js`), so one Escape closes it and returns focus to the trigger.
- **Disk usage footer** (`StorageMeter`, `[data-storage]` `ok|low`): pinned below the channel index above a `divider` rule; the `Storage` icon, "1.2 TB free" and "of 4 TB", and a `MudProgressLinear` of the space used in `primary`; under 10% free the icon becomes `Warning` and the figure and bar turn `warning`. `title` gives "Recording disk: 1.2 TB free of 4 TB". While the size is unknown the meter renders nothing (the footer keeps only its rule).
- The drawer lives in the layout and survives navigation; selecting a recording preserves drawer scroll. Changing search/filter/sort resets the list to the top; when the library opens (or a deep link's channel is found), the watched recording's row scrolls into view in its pane (`library-keys.js` `scrollCurrentIntoView`).
- Loading: six `MudSkeleton` channel rows (`[data-library-skeleton]`) until `RecordingLibrary.IsLoaded`; wide, the recordings pane mirrors them with a `[data-recordings-pane][data-recordings-skeleton]` header and three rows (`aria-hidden`). The pane skeleton is not rendered below Md. Empty library: the wide sheet stays 320px and the channel index shows the `VideoLibrary` empty state, “No recordings yet”, and a link to Settings › Channels; `/` shows `LibraryEmptyState` in the main column (`[data-library-empty-home]`): a 48px `VideoLibrary` icon in `action-default` (`data-empty-icon="video_library"`), an `h4` “No recordings yet”, one `body1` sentence, and one action. Signed in it is a filled “Add a channel” link to `/settings#channels`; signed out it is the Connect with Twitch link instead (`[data-twitch-connect]`, so it shows the top bar's “Waiting for Twitch…”), because adding a channel needs Twitch. No-results: the no-match state above, also in the 320px index; the sheet loses its pane and returns to 320px. Neither empty state shows while loading, and neither is rendered in the rail. The `AppShell`/`Home` owns the unknown `/r/{id}` message.

## 6. Keyboard

- The channels are one tab stop (roving `tabindex` on the options); ↑/↓ move, Home/End jump to the first and last.
- Enter, Space or → select the channel (the option's own click, the only call to .NET), open its recordings pane and move focus to its first recording once the pane renders (up to 5 s, and only while focus is still in the drawer).
- In the pane ↑/↓ move between recordings and Home/End jump; ← or Escape go back to the selected channel (Escape stops there and does not close a temporary drawer); Enter opens the recording (it is a link); Delete opens its "Delete recording?" unless blocked.
- Escape on the channels is left to the shell, which closes the temporary drawer.
- `library-keys.js` does this on the rendered DOM (replacing `tree-nav.js`). Focus ring is the 2 px `primary`, inset.
- Global `/` opens the library and focuses search (clicking `[data-library-search]` when the field is not mounted); Esc clears search; typing in an input is never intercepted. The player's arrow shortcuts ignore keys inside the drawer.

## 7. Long lists (F2-T7 revision)

The plan's `<Virtualize>` over a flattened list of variable-height group heads, day headers, and rows breaks focus and scroll behavior. Replace it with:

- The open pane renders all of its channel's rows; `.sk-day`/`.sk-row-item` use `content-visibility: auto` and `contain-intrinsic-size` estimates. With the index and one pane, only one channel's rows are in the DOM, so the largest list is a channel's, not the library's.
- Keyboard, focus, `aria-current`, and scroll position work against real DOM.
- Revisit virtualization only if measurements exceed roughly 2,000 flattened items or a real performance issue appears; then use a measured variable-height virtualizer, not a fixed `ItemSize`.

This is recorded as E-19 in the plan-review register.

**Measured 2026-11-11 (#110).** `LibraryScaleJourneyTests` seeds 1,008 recordings (2,019 flattened items: 4 groups, 1,007 day headers, 1,008 rows) and writes `library-scale.txt` on each E2E run. Local Chrome, 1280×820:

| Measure | Result | Budget |
| --- | --- | --- |
| Cold first byte, first page after the app starts (measured 2026-11-12) | 112 ms | 2 s |
| Warm load, all rows and circuit ready (median of 3) | 312 ms (first byte 17 ms, 525 KB HTML) | 2 s |
| Search to one row, including the 250 ms debounce | 281 ms | 2 s |
| Clear search back to all rows (re-renders the whole list) | 115 ms | 3 s |
| State filter to Saved | 71 ms | 3 s |
| Sort to Oldest first, including opening the menu | 159 ms | 3 s |
| Scroll top to bottom in 60 steps, slowest frame | 18.5 ms; no frame over 50 ms | 250 ms |

Timings include Playwright round trips, so they err slow. Budgets are several times the measured values, so they catch a regression without failing on CI jitter. Clearing a search re-renders all 2,019 items, which is also the worst case for a live `Changed` update; the live feed is off during the run so the counts stay fixed. In a one-off run with `content-visibility` removed, the library was ready in 379 ms with the same search and scroll numbers. **E-19 stands:** nothing here calls for virtualization. An earlier run reported about 6 s to the first byte of the first page. That time was spent in Chrome before it connected: it was looking up the Mac's auto-detect proxy (WPAD/PAC). Timed with `curl` right after `/health/ready`, the app answers its first request in about 85 ms in both Debug and Release; the table's 112 ms is the browser's view, which adds Chrome's own request setup. The E2E browser now launches with `--no-proxy-server`.

## 8. Live updates

- `ILibraryView.Changed` coalesces `RecordingLibrary`, `DvrStatus`, `IViewingStore`, and `StorageMonitor` changes and fires at most every 500 ms, only when the visible state differs.
- The drawer (with its disk-usage footer), REC dot, and channel counts re-render through `InvokeAsync`; rows (`RecordingRow`) and channel options (`ChannelOption`) use `@key` and skip rendering when what they show is unchanged. The shell re-renders the drawer on every preference change, so this matters beyond the library: without it, rapid input elsewhere (the chat sync slider) lost key presses.
- `LibraryView` reuses view-model instances when the underlying values are equal.
- The Mock profile produces started/updated/ended/deleted/storage changes on a timer for bUnit/E2E.
- F8-T3 (open capture live→VOD, deleted recording opens next) is owned by the player ticket; the library raises `Changed` and exposes the updated list.
- F8-T4: while the circuit is reconnecting, a quiet “Live updates paused” note appears in the drawer header, with a Retry that `reconnect.js` serves through its `data-reconnect-retry` hook (no Blazor event fires while the circuit is down; #177); playback continues; after reconnect the drawer renders current state, or the page reloads if the server restarted and the circuit is gone. The template reconnect modal and `ReconnectNotice` follow the foundation rule; the note and modal are never both prominent.
- Components subscribe in `OnInitialized`, dispose subscriptions in `Dispose`, and marshals through `InvokeAsync`.

## 9. Search and keyboard JS

- `SearchField.razor.js` debounces input 250 ms and calls .NET with the trimmed query; it does not call the server per keystroke.
- `shortcuts.js` owns `/` (focus search) and Esc (clear/exit); it ignores editable elements and leaves player shortcuts to the player module.
- `library-keys.js` owns the channels' roving focus and the pane's keys (§6), and moves focus after a delete once the row is gone and the dialog has closed.
- `LibraryDrawer.razor.js` (collocated) focuses the sort menu's current choice once the popover renders it.
- All modules are plain ES modules (under `wwwroot/js`, or collocated with their component); no Node at runtime.

## 10. Home rows

`Home` renders `HomeRows` at `/` when no recording is open; a watch address (`/r/{channel}/{streamId}`, or the older `/r/{id}`) has no rows.

- **Recording now** holds every open session (`state=recording`: `Recording` and `Reconnecting`), never truncated. **Recent recordings** holds the 20 newest complete sessions (`state=saved`: `Saved` and `Partial`). Both come from `ILibraryView.AllRecordings`, which merges every streamer's matching recordings in the library's order (§3: `StartedAt` descending, ties by `Id`).
- The rows re-read the library on `ILibraryView.Changed`, so a session moves from the first row to the second when it completes, without a reload.
- Each row is a `section` labelled by its `h2` (`h6` type): `Sensors` in `rec` and "Recording now" with the count, `History` and "Recent recordings" with "Newest first", a "Show all" text button, and two chevrons (`[data-row-scroll]` `-1`/`1`) that page the row by its visible width through `HomeRows.razor.js` (`scrollRow`; a jump instead of a glide under reduced motion). The chevrons are mouse only: `aria-hidden`, `tabindex="-1"`, absent while loading, and hidden below Md. The cards are a `ul` labelled by the same heading, one `li` per card.
- With no open session, the first row keeps its heading (count 0) and shows one dashed note, "Nothing is recording right now. A watched channel starts recording when it goes live." (`[data-nothing-recording]`). With no recordings at all, no rows render; the "No recordings yet" state is #185's (see §12).
- While `IsLoaded` is false, each row shows three `MudSkeleton` cards (`[data-card-skeleton]`, hidden from assistive technology).
- "Show all" calls `AppShell.ShowLibraryAsync("/?state=saved")` (the shell cascades itself to the page): it navigates and then opens the library (over the page Md and up, the temporary drawer below Md). Outside the shell it only navigates.
- Rows scroll sideways and never wrap (`scroll-snap-type: x`, `space-4` gap); the page itself never scrolls sideways, and the main column has no width cap on Home. Cards are 360px in Recording now and 264px in Recent recordings; below Md (960px) they are 85% and 60% of the screen width (`vw`: there is no persistent drawer below Md).
- `RecordingCard` is a real link to the recording's `AddressPath` with `?autoplay=1` — the watch URL `/r/{channel}/{streamId}`, or `/r/{id}` for a recording recorded before stream IDs were stored (`data-recording-id`, `data-state` = the drawer row's `rec`/`reconnecting`/`partial`/`saved`, from `RecordingStates.Hook`, `data-card-size` = `large`/`default`); selecting a card opens the recording playing once (player contract §4). Its name comes from its content: the title, then a visually hidden ", streamer, state" ("Late-night speedrun practice, Nightjar TV, recording"). The thumbnail (latest frame, lazy, or `Movie` on `surface-raised`; REC or Reconnecting chip top left; the timecode duration, elapsed while open; a 3px strip, full `rec` while open or `player-accent` to `ResumeSec` when it is above 0) is `aria-hidden`. The body has the decorative `ChannelAvatar` (32px), the title (`subtitle2`, `subtitle1` at Medium on large cards, two lines) and the meta line, which is the link's `aria-describedby`: "Name · Category · Started 9:04 PM" while open, "Name · Yesterday, 8:30 PM" once complete, in the viewer's time zone and the drawer's 12-hour time. A Partial chip sits under the meta line; Saved has none. A Seen label sits there too when the page's viewer has seen the recording, and the hidden name gains ", seen". There is no filter or sort by seen.

## 11. Test matrix

bUnit:

- Grouping, recording-first, newest/oldest/A-Z, ties, day headers, empty groups.
- Search/filter/state/sort query parsing; invalid values; no-results.
- Row/group markup, status chips, selected `aria-current`, thumbnails/resume/live bars, the row and card selection hrefs carrying the one-shot `autoplay` intent, rail behavior, channel colour per login, disk-usage footer and rail storage button.
- Collapse persistence, skeleton/empty states, `Changed`/targeted re-render, reconnect note, dispose.
- Channels listbox ARIA, the pane, the wide "Choose a channel" prompt, the pane skeleton while loading, row Delete (blocked reasons, confirm, collapse armed and disarmed, focus call), the rail (including that it ignores search/state and renders no empty state, and that a rail pick clears a stale query), the drill-in, the channel it opens on (watch page, elsewhere, after a close, query-only changes), with `library-keys.js` interop mocked.
- Home rows: row sets and order, the 20 cap, the nothing-recording note, skeletons, a session moving rows on `Changed`, Show all, the chevrons; `RecordingCard` name, chips, meta, strip and sizes; `AppShell.ShowLibraryAsync` wide and compact.

Vitest:

- `library-keys.js` channel and row movement, select and focus-in, back, Delete, focus after delete, the deleted row's collapse (and none after Cancel or under reduced motion), the current row scrolled into view; `shortcuts.js` `/`/Esc and editable guards; search debounce; `LibraryDrawer.razor.js` focus once present; `HomeRows.razor.js` `scrollRow` (both directions, reduced motion, a missing row).

Playwright:

- Drawer expand/rail/theater; search debounce/highlight/clear; filters; sort; keyboard channels and pane; the wide prompt; the rail pick clearing a stale search/state; row delete visible without hover; reload restores `sk-ui`/URL; live update/reconnect note; axe clean; keyboard-only.
- Home: an open session stopped from another tab moves from Recording now to Recent recordings without a reload; at 375 a touch swipe scrolls a row with no sideways page or main-column scroll and the cards are 85%/60% of the screen; at 1280 the chevron pages the row; Show all opens the Saved library at 1280 and 375; axe clean.

- No visual regression; it is dropped for now (#106).

No automatic retries; flaky tests are fixed or quarantined per the testing contract.

## 12. Binding versus implementation freedom

Binding: grouping/sort/query/search/filter rules, day-header behavior, state/chip mapping, drawer structure and selected/rail/loading states, keyboard and focus rules, the selection links' one-shot autoplay intent, all-DOM long-list decision, `Changed`/targeted-render contract, F8-T3/F8-T4 boundary, JS module ownership, and the Home rows' sets, order, cap, card link and name, and Show all.

Deviations from the Home and RecordingCard cards (#182), also recorded on the cards themselves:

- **Empty library (handoff).** With no recordings, `/` renders only its hidden `h1`: the "No recordings yet" empty state belongs to #185 (PR #194). Merge #194 with or right after this, so a first run never shows a blank Home.
- Show all opens the library; nothing about the drawer is saved.
- The chevrons never disable at the ends of a row (the preview disables the left one at the start); a click at an end does nothing.
- Times use the drawer's 12-hour format rather than the card's 24-hour examples, and the meta line shows the display name rather than the login.
- Headings are `h2` elements in `h6` type, as in the preview, under the page's hidden `h1`.

Freedom: component internals beyond design-system classes, exact skeleton markup, JS implementation, error wording, and test harness.

## 13. Related

- `docs/backend-ui-contract.md` for view models and services.
- `docs/frontend-foundation-contract.md` for the shell, `LibraryView`, preferences, and reconnect.
- `design-system/components/LibraryDrawer`, `StatusChip`, `Buttons`, `Home`, `RecordingCard`.
- `docs/reviews/implementation-plan-amendments.md` (E-19).
