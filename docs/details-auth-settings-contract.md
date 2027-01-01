# Stream Keepr Details, Export, Delete, Auth, and Settings Contract

Status: accepted (2026-11-10)
Source: Implementation plan Part 2, F5/F6/F10/F11; `docs/backend-ui-contract.md`; `docs/twitch-auth-contract.md`; `docs/hosting-contract.md`; `docs/runtime-contract.md`; `docs/library-contract.md`; `docs/player-contract.md`; `docs/frontend-foundation-contract.md`; `docs/testing-contract.md`; plan review E-22/E-23; #175 (the watch layout split).
Binding: yes. Where this contract differs from the plan, this contract wins.

## 1. Scope

This contract covers the Recording details card, chapter seeking, Copy playlist URL, MP4 export, recording deletion, the Twitch admin sign-in UX, the `/settings` page, and the stop/resume surfaces. It consumes the existing backend services and makes one additive backend-UI change: `IExportService.FindByRecording`.

The backend contract wins over the plan's F10-T3: export is **always one MP4**. The old zip-per-part fallback is gone; incompatible parts are a failed job with no file.

## 2. Recording details card

- `RecordingDetails.razor` is the **title block** under the player (design system: RecordingDetails, Chapters and Buttons cards, #178), a normal Blazor component on `/r/{id}`. It composes `RecordingDetailsSummary` (the title, channel link, fact slate and actions) and `RecordingDetailsBody` (the export row) on the page ground, outside any panel: nothing collapses it, so the title and actions always show under the player. The chapters are their own panel under it, `ChaptersPanel`: an outlined `MudPaper` whose header is a real disclosure `<button>` (`aria-expanded`, `aria-controls`, hook `data-collapsible-toggle`) over a `MudCollapse`; the collapsed body is `inert`. It is not a `MudExpansionPanel`, because MudBlazor 9.12's panel header is a focusable `div` with no button role or `aria-expanded`. `UiPreferences.DetailsOpen` (default open; the slot the old Recording details panel used) drives it; the 48 px header shows a `Toc` icon, “Chapters” (`h6`, an `h2`) and the count (`caption`, “1 chapter”, “4 chapters”, `[data-chapter-count]`). A recording with no showable chapters renders no panel.
- The title block shows, in order:
  - the title (`h5`, an `h2`; `h6` below Md; hook `data-details-title`), wrapping to two lines before it ellipsises; a title that needs more than one line at its base size takes the first type step and one that needs three or more takes the second (`data-title-step="1"`/`"2"`; desktop `1.25rem`/`1.125rem`, compact `1.125rem`/`1rem`; line-height `1.35`/`1.4`). The collocated module measures the natural line count against the title column with a hidden clone and re-runs on column resize, recording change and font load; the two-line clamp and full-title tooltip stay, and without JavaScript the title stays at the base size. A `MudTooltip` on the title carries the full text and opens on hover over the text or on keyboard focus (the title is a tab stop, `tabindex=0`). The title has its row to itself, at the full width of the title block;
  - the byline row and, under it, a labelled fact slate that spans the title block's full width. On desktop the byline row carries the channel link and the live status on the left, and the viewer chip and the More actions button on the right, centred on one line, so the title block reads as one bar under the title; the left group wraps before the actions do. The link is the link to `https://www.twitch.tv/{login}` (hook `data-details-channel`, `target="_blank"`, `rel="noopener noreferrer"`; the visible name includes “on Twitch” and the hidden hint adds “(opens in a new tab)”): a 40px `ChannelAvatar` (the channel's Twitch profile image from `StreamerView`; its initial on its channel colour without one; `[data-details-avatar]`), the streamer's display name (`StreamerView.DisplayName`, passed by `Home` from the library; the login when unknown), the words “on Twitch”, then an `OpenInNew` glyph. The live `StatusChip` (REC while Recording, Reconnecting while Reconnecting; none once finished) follows the link, outside the action group. The fact slate is a `dl` whose facts hug their content in one wrapping row (`space-8` apart, no stretched columns) of label/value pairs with `icon-inline` (16 px) icons in `action-default`: `Event` Recorded (the local date, hook `data-details-start`, and the local start–end range, hook `data-details-time`; the end is “now” while Recording/Reconnecting, carries its date when the range crosses midnight, and falls back to start + duration when `EndedAt` is null), `Timer` Length (or “Elapsed” while live; `Format.Duration`, hook `data-details-duration`), `SportsEsports` Category (or “No category”; hook `data-details-category`), `Toc` Chapters (“No chapters”, “1 chapter”, “N chapters”; hook `data-details-chapters`; counted from `ChapterList.Visible`, the same filtered list as the panel), and `Storage` File (size, hook `data-details-size`; its second line shows the segment and part counts, hooks `data-details-segments` and `data-details-parts`). The File fact is omitted while Recording/Reconnecting. Numbers use tabular figures;
  - the title-row viewer chip (desktop only): a real disclosure `<button>` (hook `data-viewers-toggle`) with `Groups` in `tertiary`, `ViewerCountValue`, and the chevron; `aria-expanded` follows `UiPreferences.ViewersOpen`, `aria-controls="sk-viewers-body"`. It shows the estimated count at the playhead and the playhead timecode, using `viewerCountEstimateAt` (exact on a sample, linear interpolation between samples, clamped at the ends). The count is `subtitle1` at a details column > 820px and `subtitle2` at <= 820px; the time is visually hidden at <= 560px but remains in the accessible name. Values whose surrounding sample counts differ carry `~` plus a visually hidden “estimated”; equal neighbours resolve exactly and carry no marker; no samples gives `—` and a disabled chip. `ViewerCountValue.razor.js` observes the watch-data store passively (player-contract §10) and follows `sk:playhead`; it never fetches or calls .NET per playhead move. It writes `ViewersOpen`; opening scrolls the panel into view and focuses its header. It is outside the `role="group"` named “Recording actions”;
  - the export status row, when applicable (§5);
  - a chapters list when `RecordingView.Chapters` is non-empty: one button per chapter with the timecode, title, and game/category; clicking it seeks through `PlayerBridge` and leaves focus on the button. The player scrolls into view only as an implementation detail; it must not autoplay.
- Actions (design system RecordingDetails), one row at every width: the viewer chip (desktop only; §10), then a `MoreVert` `MudMenu` “More actions” in a `role="group"` named “Recording actions”. The live `StatusChip` is not part of the group: it follows the channel link in the byline row. The menu holds Copy playlist URL (`PlaylistPlay`, public, `[data-copy-playlist]`), Export MP4 (`Output`, `[data-export]`), a divider, Stop recording (`Stop`, `error`; live only; `[data-stop-recording]`), a divider, and Delete recording (`Delete`; `[data-delete]`). Export is disabled with its reason under the label in `caption` while live (“Available when the recording finishes”), incompatible, or running (“Exporting…”), and is disabled without a reason while starting; a blocked Delete shows its reason the same way (`[data-delete-blocked]`). Signed out, the menu stays public: Copy is enabled, while Export, Stop and Delete are disabled with “Connect Twitch to use this” on hover and in their accessible description. When a Stop or Delete dialog closes on the same recording, focus returns to the More actions button, because the item that opened it is gone.
- Below `Breakpoint.Md` (960 px), the title, channel byline, fact slate and actions are rendered by `RecordingDetailsSummary` (`Compact`) at the top of the **Info** watch tab, so nothing sits between the player and the tabs; the export row follows it, then the chapters as a **Chapters** section (an `h3` heading over `ChapterList`; hook `data-chapters-tab`), only when the recording has chapters. The title is `h6`; the fact slate keeps Recorded, Length, Category and Chapters (a two-column grid on a phone, one row when the compact width allows), while the File fact stays desktop-only. The viewer chip is desktop-only; the public `MoreVert` menu (`aria-label="More actions"`) sits at the right end of the byline row, as on desktop. The live chip follows the channel link at both widths. The menu has the same rules: Copy is public, Stop opens the stop confirmation, Delete opens the delete dialog, and signed-out admin items are disabled with “Connect Twitch to use this” on hover. CSS shows one form or the other, so both render and the row's `data-copy-playlist`/`data-export`/`data-stop-recording`/`data-delete` hooks stay unique.
- The recorded date and time range use `ViewerClock.ToLocal` (`ddd, MMM d, yyyy` and `h:mm tt – h:mm tt`); the summary re-renders when the clock service changes and disposes its subscription.
- `RecordingDetails` re-renders on `UiPreferences.Changed`; `RecordingDetailsSummary` on the clock, `UiPreferences.Changed` (the viewer chip's expanded state and action hint), `ViewerPanelState.Changed` (the chip's enablement), and `IExportService.Changed`, and the summary's actions read the export service's current job; `RecordingDetailsBody` subscribes to `IExportService.Changed` for the export row and its completion snackbars. None reads files or calls the supervisor.
- A recording deleted while the card is open closes the dialog/row through the normal `Home` navigation; no stale title is left behind.

## 3. Chapters

- Chapters come only from `RecordingView.Chapters` (`StartSeconds`, `Title`, `Game`). Empty or invalid data produces no list and no player ticks.
- Each entry is a `<button>` with an accessible name such as “Seek to 1:02:13 — Celeste (game)”. The timecode uses `Format.Timecode` in `timecode` type and `tertiary`, turning `text-primary` on the hovered row (`surface-raised`), where `tertiary` text is under 4.5:1; the chapter title is the stream title in `subtitle2`; the game is shown, in `caption`, when present.
- The list updates with the `RecordingView` instance; `@key` by `StartSeconds`.
- No chapter is marked current yet (the card's `selection` highlight needs the player's position in the card).
- Seeking while playing continues playback; seeking while paused stays paused. No progress is written just because a chapter was clicked.

## 4. Copy playlist URL and Mark as seen

- “Mark as seen” / “Mark as unseen” (`data-mark-seen`) follows Copy playlist URL in More actions, for every viewer, signed in or not, and for open sessions too. It writes the page's viewer's mark through `IViewingStore.SetSeenAsync` (ADR-0025) and is never wrapped in `RequiresTwitch`.
- The “Copy playlist URL” item is in the public More actions menu, with the `PlaylistPlay` icon. It copies the HLS playlist's address and is never wrapped in `RequiresTwitch`.
- The absolute URL is built from `NavigationManager.BaseUri` and the relative `RecordingView.PlaylistUrl` (`/media/{channel}/{id}/index.m3u8`). Use `new Uri(new Uri(NavigationManager.BaseUri), playlistUrl).AbsoluteUri`; never construct the media path by hand. Forwarded-header configuration makes this the public origin.
- Copy through the clipboard API; confirm “Playlist URL copied” through a snackbar (`ISnackbar.Show`). A missing/rejected clipboard shows “Could not copy playlist URL”. No legacy fallback.
- Copy failure is not an auth error and never opens a dialog.

## 5. Export MP4

### Backend addition

`IExportService` gains:

```csharp
ExportJob? FindByRecording(string recordingId);
```

- Returns the most recent job for that recording: the active job while Queued/Running, otherwise the latest result.
- Returns `null` when there is no job, or when a Succeeded job's file has been cleaned up (the 24 h sweep). `Find(exportId)` and the download endpoint keep their 404 semantics.
- Lets the details card rehydrate after navigation, reload, or another tab. The service remains singleton, one export at a time, FIFO; `Changed` still fires at most every 500 ms.
- `ExportJob.Error` uses the stable code `ExportIncompatibleParts` for incompatible parts; other values are user-safe messages.

### UI states

`RecordingDetailsBody` subscribes to `IExportService.Changed`, calls `FindByRecording` on init/parameter changes/events, and renders one row:

| Job state | Row | Actions |
|---|---|---|
| none | No row; the Export MP4 menu item is enabled when Complete and signed in | Export MP4 |
| Queued | “Queued — waiting for another export” | Cancel |
| Running | “Exporting… 42%” with a progressbar | Cancel |
| Succeeded | “MP4 ready” and the file name/size when available | Download |
| Failed (`ExportIncompatibleParts`) | “This recording's parts cannot be joined into one MP4.” | none; Export stays disabled |
| Failed (other) | User-safe error message | Retry |
| Cancelled | “Export cancelled” | Retry |

- `Export MP4` is the `Output` item in More actions. It is disabled:
  - signed out → “Connect Twitch to use this” on hover and in the accessible description;
  - Recording/Reconnecting → reason under the label, “Available when the recording finishes”;
  - an active job for this recording → “Exporting…”; the row is the action surface;
  - starting → disabled without a reason while the start call is in flight;
  - an incompatible failure for this recording → reason under the label explaining that one MP4 is impossible.
- `Start` requires the authenticated `ClaimsPrincipal` and a Complete recording. Expected exceptions are caught: `InvalidOperationException` (live), `KeyNotFoundException` (unknown), `UnauthorizedAccessException` (session), otherwise a generic message. The UI never relies on the disabled menu item alone.
- `Cancel` calls `IExportService.Cancel(job.Id, user)`; no confirmation because Retry is available. Cancelling a Queued job removes it. A failed cancel re-reads the job and ignores an already-finished state.
- `Retry` calls `Start` again for the same recording. It is hidden for `ExportIncompatibleParts`; the server would produce the same failure.
- The row sits on `surface-raised`: an `Output` icon in `secondary`, the state text, and while Running the percent in `timecode` and a `MudProgressLinear` in `secondary`, then the text Cancel/Retry buttons or a tonal Download link (`Download` icon).
- Progress is `job.Progress` clamped to `[0,1]`. The row is a `role="status"` for state changes; the progressbar is `aria-valuemin=0`, `aria-valuemax=100`, `aria-valuenow`, and `aria-valuetext="42%"`. Per-percent changes are not announced as live text: the progressbar sets `aria-live="off"` over MudBlazor's default polite region.
- Completion or failure raises one snackbar (“Export ready”, “Export failed”); cancellation does not. The row remains visible under the title block and is rehydrated after navigation.
- The Download action is a normal anchor to `/api/exports/{job.Id}/download` with `data-enhance-nav="false"`; the endpoint sets `Content-Disposition`. It requires sign-in and is wrapped in `RequiresTwitch`; the anchor is disabled while signed out/expired. If the session expires between click and response, the browser shows the endpoint's 401/403 and the user can return and reconnect. Range requests are handled by the server.
- While an export for this recording is Queued/Running, Delete is disabled with the reason “Cancel the export first”; the server's lease is the final guard.
- The export row sits under the title block at every width (below Md, under the phone summary in the Info tab); the completion snackbar fires either way. The job is independent of the circuit and continues if the user navigates away.
- A new export replaces the row only after `Start` returns; a stale job is never shown as current for a different recording.

## 6. Delete recording

- The Delete action is the “Delete recording” item in the public More actions menu (§2). Signed out, it is disabled with “Connect Twitch to use this” on hover; signed in, it is disabled for Recording/Reconnecting (“Available when the recording finishes”) and while this recording has a Queued/Running export (“Cancel the export before deleting”), with the reason under its label.
- On click, open a `ConfirmDialog` (an inline `MudDialog`, design system Dialog card; #177; see the foundation contract §8): extra small, full width, no close button:
  - title “Delete recording?” (`h6`), which names the `dialog`;
  - the recording (`[data-delete-recording]`): its thumbnail with its length, title, channel and viewer-local date;
  - what deleting does (`[data-delete-effects]`), one line each: the video, chat (only when it has chat) and watch progress are removed permanently; “Frees {size} of disk space.” (`[data-delete-size]`, the stored media size; omitted while unknown or zero); and, for a kept recording, the kept note (`[data-delete-kept]`);
  - only after a failure, a dense `MudAlert` Error (`Variant.Text`, `role="alert"`, `[data-delete-error]`) with the reason;
  - Text “Cancel” first, then filled Error “Delete”; focus lands on Cancel; Esc and the backdrop close it; focus returns to the trigger.
  - MudDialog applies its own attributes only when it opens, so `data-delete-dialog` and `aria-busy` sit on the wrapper inside the content (which also holds the buttons), not on the `dialog` element.
- On confirm, set the dialog busy (both buttons disabled, a spinner and “Deleting…” in the confirm, announced as a status, `aria-busy`, Esc and the backdrop ignored) and call `IRecordingAdmin.DeleteAsync(id, user, ct)`, which runs off the circuit's thread so the busy state can render; the server checks Complete-only, the session lock, and the export lease.
- Success: close the dialog, raise “Recording deleted”, let `ILibraryView.Changed` update the library, and navigate to the next newest recording in the current query (or `/`), per `docs/player-contract.md`. The dialog never remains over the next recording. The library drops the recording before its folder is gone, so the page can move on while the delete is still running; its late completion leaves the next recording's dialog alone.
- Refusal/race: an `InvalidOperationException` (live or leased) keeps the dialog open and shows its user-safe message in the error alert; refresh the details state. `KeyNotFoundException` closes and shows “Recording was already deleted”. `UnauthorizedAccessException` closes and shows the reconnect message. Other failures stay in the dialog with a generic message.
- Deleting a recording does not delete an already-produced export file; that file expires with the 24 h export sweep. The dialog copy does not promise otherwise (known limitation).

## 7. Twitch admin auth UX

### Top bar states

- **Disconnected:** a real `<a class="sk-twitch">` labelled “Connect with Twitch” to `/api/auth/twitch/login?returnUrl=<current path+query>`; `data-enhance-nav="false"` so the OAuth redirect is a full-page navigation. A tiny collocated JS handler may set `aria-busy`, the spinner, and “Waiting for Twitch…” on click; the link works without JS.
- **Connecting:** `aria-busy="true"`, spinner, “Waiting for Twitch…”, Twitch hover fill. No circuit call is required.
- **Connected** (amended for the MudBlazor shell, #174): the avatar only, at every width. A `MudMenu` (`[data-auth-state=connected]`, anchored bottom-right) whose activator is a 32px `ChannelAvatar` (the account's Twitch profile image from the sign-in claim when it is an https URL, otherwise its initial on its login's channel colour, #176) and a `success` `MudBadge` dot; its accessible name is “Twitch account: {display name}”, from visually hidden text. The menu opens with a header that is not a menu item (avatar, display name, the login when it differs, and “Connected to Twitch” beside a success dot), a divider, then:
  - “Manage Twitch connection” → link to `/settings#twitch`;
  - “Settings” → link to `/settings`, an ordinary navigation (ADR-0016);
  - “Disconnect” → submits a real `POST /api/auth/logout` form containing `<AntiforgeryToken />` and a hidden local `returnUrl` (`TwitchAccount.razor.js` `submitForm`, because a `MudMenuItem` cannot be a submit button); the form post signs out, clears the admin token, and redirects to the current local path (or `/`).
- **Expired:** the account avatar is replaced by an `error-container` chip “Twitch session expired” and a text Reconnect link to the login endpoint with the current return URL. The current page and playback continue; admin actions are inert because the revalidating provider signs the circuit out. No dismiss action.

### Expiry

- `RevalidatingServerAuthenticationStateProvider` re-checks the stored token against `id.twitch.tv/oauth2/validate` every 30 minutes. On failure it signs out, raises `AuthenticationStateChanged`, and sets a scoped `AdminSessionState` (`Expired = true`, last login) that the top bar and Settings read. Login/logout clears it.
- The 30-minute interval uses `TimeProvider`; tests use a fake validator and `FakeTimeProvider`, not a real wait.

### Sign-in failures

- Known failures redirect back to the local return URL with one `authError` query key:
  - `notAllowed` — the login is not in `Auth:AllowedTwitchLogins`;
  - `httpsRequired` — the request is not HTTPS and not localhost;
  - `failed` — remote/OAuth failure.
- A shell-level notifier shows one snackbar, then removes only `authError` with `replace: true`, preserving `q`/`state`/`sort` and the current path. Messages: “This Twitch account is not allowed to manage Stream Keepr.”, “Twitch sign-in requires HTTPS except on localhost.”, “Twitch sign-in failed. Try again.”
- Empty `AllowedTwitchLogins` keeps the accepted open-admin behavior (E-13); no UI gate beyond successful authentication.
- Non-empty `AllowedTwitchLogins` makes the app private (ADR-0013): the failures above show on the `/signin` page (design system `SignIn`) rather than as a snackbar, and the signed-out states in this contract (`RequiresTwitch` tooltips, the Settings connect prompt, the expired chip) cannot occur, because no signed-out visitor reaches the app.
- Return URLs are local paths only (`/...`); external URLs fall back to `/`. The login link builds the current path and query, excluding fragments and an existing `authError`.
- Settings shows a short note when the page is HTTP and the host is not localhost/loopback: Twitch sign-in needs HTTPS through the reverse proxy. It is a dense info `MudAlert` with `role="note"` (`[data-https-note]`, #179, the `HttpsNote` component). Signed out it sits above the connect prompt; signed in it is at the top of the Account tab. The Connect button remains visible.

### Antiforgery and cookies

- Logout is the only HTML form post; it includes an antiforgery token and is rejected without one. Login is a GET; the OAuth handler owns its state parameter. Export/delete/channel mutations are authenticated circuit calls, not form posts.
- The `sk-auth` cookie remains HttpOnly, SameSite=Lax, 7-day sliding, secure under HTTPS; tokens never reach the browser. The UI displays only login/display name/avatar. The cookie is persistent (`IsPersistent`, `expires`/`max-age` set and re-emitted on renewal), so a new browser or app session is not re-authenticated while the cookie or token remains valid (`docs/twitch-auth-contract.md` §6).

## 8. Settings page

Amended for the MudBlazor settings page (#179; design-system cards SettingsPage, ChannelSettings, ConnectionStatus, StatusChip).

- `/settings` is a public route rendered in the app shell, for bookmarks and direct visits. The top bar's, the bottom bar's and the account menu's Settings links are ordinary links to it (ADR-0016): opening Settings from a recording leaves the player, so playback stops. A `?settings=open` key in an old link is ignored.
- **Layout:** a column capped at `form-max-width` (760px), `gap-4`. A header row holds `SettingsExit`, an “Exit settings” `MudIconButton` (`ArrowBack`, `aria-keyshortcuts="Escape"`, `[data-settings-exit]`, tooltip “Exit settings (Esc)”), and then the `h1` “Settings” (`MudText` `h5`). Under it, one line, “Changes save automatically.” (`[data-settings-autosave]`, `body2`, `text-secondary`). Below that the page renders `SettingsSections`, the shared component that holds the page's tabs and sections. About (`#about`) follows the tabs, signed in or out.
- **Tabs (signed in):** a native tablist (`[data-settings-tabs]`, `role="tablist"`) of **Channels** (with the channel count, `[data-settings-tab-count]`), **Chat** and **Account**: `button role="tab"` with `data-settings-tab="channels|chat|account"`, `aria-selected`, roving `tabindex` and `aria-controls` naming its `role="tabpanel"` (`[data-settings-panel]`, `aria-labelledby` back). ←/→ move to and select the neighbouring tab, wrapping, and focus follows. All three panels stay mounted (state survives a switch); only the selected one is visible, the others `hidden`. The URL fragment selects the tab: `#channels` (also the default with no fragment, or an unknown one), `#chat`, `#account`, and `#twitch` as an alias for Account, so the empty library's “Add a channel” and “Manage Twitch connection” keep working. Selecting a tab *replaces* the fragment (`NavigateTo(..., replace: true)`), so it adds no history entry and Back and `SettingsExit` behave as before; a location change to another fragment selects that tab. The server cannot see a fragment while prerendering, so a deep link paints Channels until the circuit connects.
- **Exit:** the button and Esc both go back through browser history (`history.back()`) when this circuit has shown an earlier StreamKeepr page, and otherwise navigate to Home (`/`), as after a direct visit, a bookmark or a full-page load (sign-in, Disconnect). The shell's `NavigationHistory` decides: only a change of path counts as a page, so a replaced query (`authError`) or an in-page anchor does not. One exit at a time: a second call while one is under way (a double click, Esc with the button) is ignored until the location changes. Esc comes from `SettingsExit.razor.js`, which also owns the `back()` call; it never fires while typing in a field, with a modifier held, on a key repeat, or while a dialog, menu, overlay or other popover is open (an open tooltip does not block it). The exit button carries `data-sk-ready` once Esc is wired, and leaving the page removes the listener.
- Signed out: a centered panel “Connect Twitch to manage channels” (`[data-settings-signed-out]`) with the sign-in link (return URL `/settings`) and the expired chip when the session lapsed, under the HTTPS note when it applies; no tabs, no channel data, no `ChannelsView` calls, no redirect. **Chat** (below) follows the panel: it is the viewer's own preference and needs no sign-in.
- Signed in, the tabs (in order Channels, Chat, Account) hold the following (Channels and Chat render bare, since the tab names them):
  1. **Account tab, Twitch account** (`[data-settings-account]`; the HTTPS note above it): the account's `ChannelAvatar` (its profile image or its login's channel colour, as in the top bar), the display name (`subtitle1`) and login (`caption`), a success dot with “Signed in” (`[data-account-connected]`; the admin sign-in, GLOSSARY “Admin sign-in”, not the EventSub connection), and an outlined Disconnect `MudButton` that submits the form post, returning to `/settings`. In private mode (ADR-0013) it is labelled “Sign out” and returns to `/signin?returnUrl=%2Fsettings&signedOut=true`; the label and return URL come from `AuthLinks.SignOutLabel`/`SignOutReturnUrl`, which the account menu uses too.
  2. **Channels tab** (`ChannelSettings`, `#channels` is the empty library's “Add a channel” target): the Add field, then a header (“N channels”, “Sorted by name”) and watched channels sorted by display name then login, as a list (`ul role="list"`, `[data-channel-list]`) of rows divided by `divider`. Each row has a 40px `ChannelAvatar` (decorative, with the `rec` badge while Recording or Reconnecting) and two lines: the display name, then a state chip, the login and the transport chip; the actions sit at the row's end, and the row stays two lines at 440px and 375px. The transport chip is per channel: **Realtime** (the success chip, `CheckCircle`; code name `PushConnected`, `data-push="connected"`) when push covers that channel, otherwise **Polling** (amber, `Schedule`), with `title=PushReason`.
     - State labels: Recording (“Rec”), Reconnecting (“Reconnecting”), Watching (“Watching”), Paused (“Paused”), CoolingDown (“Cooling down”). Paused channels show no live ring in the library; the group meta says “Paused”.
     - Actions: the direct action is **Pause** for an idle channel or **Stop** while Recording or Reconnecting (both confirm; Stop finalizes an open capture and both park the channel in Paused), or **Resume** when Paused (immediate, `Color.Primary`; next observation decides). Remove is a trash icon button (`DeleteOutline`, `[data-channel-remove]`) set apart from it: neutral at rest, `error` only on hover or focus, with its confirm. No overflow menu. Every action's `aria-label` names the channel (“Stop recording for {name}”, “Pause channel for {name}”, “Resume recording for {name}”, “Remove {name}”).
     - Remove dialog: “Remove {name}? Recordings are kept. An open capture is finalized first.” When `IChannelsView.GetRecordingStats(login)` reports at least one recording, the dialog also shows an **unchecked** checkbox (`input[data-channel-remove-delete]`): “Also permanently delete {N} recording(s) ({size}), including {M} kept” (the “including” clause only when M > 0). The size sums the known recording sizes and reads “about {size}” when a size is unknown, or “about {size}, plus the live capture” while a capture is open (no disk walk). Checked, the body becomes “Every recording of this channel is permanently deleted, including kept ones. This cannot be undone. An open capture is finalized first.” and the confirm reads “Remove and delete”. With zero recordings the checkbox is absent and the body drops “Recordings are kept.”; when the stats are unavailable (library not loaded, or the read failed) the checkbox is absent and the dialog is exactly the one above. On confirm, close the dialog, show a small spinner and “Removing…” (`role="status"`, `[data-channel-busy]`, since the rec badge's `MudBadge` is also a `role="status"` region) on the row with `aria-busy`, hide its actions, and await `RemoveAsync` (up to ~35 s; a delete adds time, and the row stays busy until it ends). Success removes the row and raises “Channel removed” (or, when recordings were deleted, “Channel removed. {N} recording(s) deleted.”; on partial failure “Channel removed. {D} of {T} recordings deleted; {F} couldn't be deleted.”, and the failed recordings stay in the library); failure of the removal itself restores the row, deletes nothing and shows the user-safe error. The row's `@key` is the login.
     - `RemoveAsync(login, deleteRecordings: true, ct)` removes the channel first (`IChannelControl.RemoveChannelAsync`, which finalizes an open capture), then deletes every recording the channel owns at that moment: kept ones included, any active export cancelled first, a delete held by a cancelling export retried briefly (10 × 200 ms), and each failure counted in the returned `ChannelRemovalResult` rather than thrown. It logs one `Information` line (`Action` `DeleteRecordings`, `Channel`, `Deleted`, `Failed`) after the delete step. The runtime contract is unchanged: `IChannelControl` never deletes recordings.
     - Stop confirmation: “Stop recording for {name}? The current capture is finalized, and the channel stays paused until you resume.” For an idle channel the dialog reads “Pause {name}?” with equivalent copy. Resume has no confirmation.
     - **Add channel** comes first in the panel, above the header and list (or the empty “No channels watched. Add a Twitch channel above to start recording it.” line, shown with no header), set off from it by a `divider` hairline: an outlined dense `MudTextField` labelled “Add channel” (placeholder “Add a Twitch channel”, no spellcheck, Enter submits, `[data-channel-login]`) and a filled primary “Add” `MudButton` (`Add` icon). Trim and lowercase; disable while empty/busy; show a spinner, “Adding…” and `aria-busy`; on success clear the input, keep focus in it, and raise “Channel added”. Inline error under the field (`role="alert"`, `[data-channel-add-error]`, the field marked invalid) for unknown login, already watched, invalid login, Helix/network failure, or unauthorized/expired session. `ChannelsView.AddAsync` validates through Helix.
  3. **Chat tab** (`ChatSettings`, `[data-chat-settings]`, design system ChatSettings): the viewer's chat preferences. A **live preview** comes first (`[data-chat-preview]`, `role="group"` “Chat preview”): two fixed sample messages rendered by Blazor, not the chat pane's module, one with a “Mod” badge chip and one with a Twitch emote (`[data-chat-preview-emote]`); it carries `--sk-chat-font-scale`, `--sk-chat-font-weight` and `data-badges`, so it reflects font size (including mid-drag), weight and Show badges as they change. Then, in order, **Chat sync**, **Chat font size**, **Chat font weight**, **Show badges** and **Smooth scrolling** (the paragraphs below describe each; the ranges are 40px tall for touch). Chat sync: one offset for every recording kept in `UiPreferences.ChatSyncOffset` (cookie `chatSync`). A native `<input type="range">` (`[data-chat-sync-range]`, label "Chat sync") from −30 s to +30 s (`ChatReader.MaxSyncOffsetSeconds`) in 0.5 s steps, drawn like `MudSlider Color.Primary` with a fill from the centre to the thumb, "Earlier" and "Later" at its ends; a `Tune` icon, the readout in `timecode` (`[data-chat-sync-value]`: "+1.5 s", "−3.0 s", "0.0 s" in `text-secondary`, `aria-hidden`), a `RestartAlt` icon button "Reset chat sync to 0" (`[data-chat-sync-reset]`), and one line of help. `aria-valuetext` reads "1.5 seconds later", "3 seconds earlier" or "0 seconds". `input` repaints the readout, fill and `aria-valuetext` in the browser (`ChatSettings.razor.js`, one delegated listener shared with Chat font size, so a drag step never crosses the circuit; it only paints and never stores or clamps the value); `change` (a drag's end, each key press) and Reset save and persist the offset, and an open chat pane applies it at once (player contract §10a). The browser owns the thumb once the slider is shown: the server renders its `value` only when it creates it, because a value echoed back on a slow round trip lands after the next press and undoes it. Reset is the one move the server makes, by rendering a new slider at 0. Keys are the browser's: ←/→ 0.5 s, Home/End ±30 s. Below it, **Show badges**: a native checkbox (`[data-chat-badges]`, label "Show badges") reading `UiPreferences.ChatShowBadges` (cookie key `chatShowBadgeText`, on by default), with one line of help naming the badges it hides. A change saves and persists at once, and an open chat pane applies it without a refetch (player contract §10a). It hides both catalog badge images and their text-chip fallback. Below it, **Chat font size** (`[data-chat-font-scale]`, label "Chat font size"): a native range from 85% to 145% of `body2` in 5% steps (`UiPreferences.ChatFontScale`, cookie `chatFontScale`, default 100), with a `FormatSize` icon, a `[data-chat-font-value]` readout ("100%") and "Smaller"/"Larger" at its ends; `aria-valuetext` reads "100 percent". `input` is repainted in the browser by the same module, which also sets the live preview's size variable mid-drag; `change` saves and persists, and an open chat pane applies it at once without a refetch (player contract §10a); the server renders the range's `value` only when it creates it, for the same slow-round-trip reason as Chat sync. It scales messages, names, emotes and badges; badge images and chips grow above 100% (10px floor), replies and gaps keep `caption`. **Chat font weight** (`[data-chat-font-weight]`, label "Chat font weight"): a native select with Normal, Medium and Bold (400, 500 and 700; `UiPreferences.ChatFontWeight`, cookie `chatFontWeight`, default 400); a change saves, persists and applies to the open pane at once. It sets message text weight only; usernames stay 700. **Smooth scrolling** (`[data-chat-smooth-scroll]`, label "Smooth scrolling"): a native checkbox (`SwapVert` icon) kept in `UiPreferences.ChatSmoothScroll` (cookie `chatSmoothScroll`, on by default), with one line of help explaining that it glides to new messages while following chat and stays off when the device asks for reduced motion. The checkbox remains enabled under OS reduced motion so the viewer's saved preference stays independent. A change saves, persists and applies to an open chat pane at once without a refetch or rebuild; turning it off mid-glide cancels the glide and snaps straight to the newest row while in chat following.
  4. **Connection status** (`ConnectionStatusPanel`, issue #148; below the account on the Account tab): reads `IConnectionStatusView` (backend-ui contract §3a). A dense `MudSimpleTable` **summary** (`[data-connection-summary]`, 40px rows; keys are row headers in `caption`/`text-secondary`) of:
     - **Service health**: the DVR health check's status chip (Healthy = the success chip with `CheckCircle`, Degraded = amber, Unhealthy = red) and its description (`[data-health-description]`), so a degraded or unhealthy summary explains itself without opening Details. It is the same verdict as `/health`. The chat pane's preferences popover (#380, player contract §10a) renders this same component with `Compact` (no section card or heading, help lines hidden) beside the live chat; its controls, persistence and apply-at-once behaviour are identical. After **Smooth scrolling**, an **Emotes** group (`[data-chat-emotes]`, `EmoteSettings`) lists three native checkboxes, **BetterTTV**, **7TV** and **FrankerFaceZ** (`[data-emote-provider="bttv|7tv|ffz"]`), with one line of help. They are an app-wide setting stored in the record store (backend-for-UI contract §3c), not a viewer preference: a signed-in admin can change them and a change saves at once; for anyone else the checkboxes are disabled and the help adds "Sign in to change." The write is authorized server-side (`IEmoteSettingsView.SetEnabledAsync`), and a rejected or failed write shows a `role="alert"` message. An open chat pane fetches its emotes again at once, and the same group appears in the chat popover through the shared `ChatSettings`. Animated emotes always play; there is no switch.
     - **Connection** chip: Connected (success; session up, full or partial coverage), Reconnecting (amber), Waiting for admin sign-in (amber; WebSocket mode only), Off (neutral; no channels).
     - **Coverage** chip, only while Connected: “N of M channels”, success when all are covered, amber otherwise. When partial, a dense info `MudAlert` (`Schedule` icon, `role="note"`, `[data-coverage-note]`) says “All channels are polled every {PollIntervalSeconds} until every channel is covered.”
     - A **Details** disclosure (`<details>`, `[data-connection-details]`, collapsed by default) holds the rest: **Transport** (`WebSocket`, `Conduit` or `Mock`), **Last message** (any EventSub message, keepalives included), **Last poll** (plus “last successful …” when the last attempt failed), **Twitch API** round trip of the last successful poll, and the current **Poll interval**. These are relative times re-read every 5 s; they never raise `Changed`.
     - Red is reserved for service health; amber means reduced capacity, not an outage; success (`success`, `CheckCircle`) is the Settings-only `Healthy` chip kind.
- No schedule section, and no schedule control in the top bar (removed with the MudBlazor shell, #174).
- The page subscribes to `ChannelsView.Changed` (500 ms throttle) and re-renders rows with `@key`; it disposes the subscription. `ChannelsView.All` and every mutation throw when signed out; the signed-out branch never instantiates the channel component.
- Authorization is enforced by `ChannelsView` and the services as well as `RequiresTwitch`; a disabled control is never the only guard.
- Not in this page yet (card items outside #179): pressing the app bar's Settings button again does not exit, the app bar's Settings button is not marked current, and below `Breakpoint.Md` the page has no dense top bar back arrow; the bottom bar marks Settings current as before.

## 9. Stop and resume surfaces

This contract supersedes the plan's F11-T2 surfaces (E-23):

- Stop/Resume live in the **Settings channel rows**.
- The **details card** offers “Stop recording” in the public More actions menu only while the selected recording is Recording/Reconnecting, disabled with “Connect Twitch to use this” while signed out, with the same confirmation. It calls `IChannelsView.StopAsync(RecordingView.StreamerLogin, ct)`; an unauthorized/expired session shows the reconnect message.
- The **library group meta** shows “Paused” and no live ring when `StreamerView.IsPaused`; it otherwise keeps “Recording now”, “Reconnecting”, or the last-capture line. There is no streamer group action menu and no player title-strip Stop control in v3; the player title strip stays JS-owned and unchanged.
- Resume is available from Settings. A paused channel is not in the shell's REC dot or live rings.
- All surfaces update through `ILibraryView.Changed` / `ChannelsView.Changed`; no local optimistic state survives a refresh.

## 10. Library and player reactions

- `RecordingView.State` drives Export/Delete enablement and the details Stop visibility: Recording/Reconnecting disables Export and Delete; Partial/Saved enables them (subject to auth and export state).
- Stopping from the details card finalizes the capture; the player follows the recorder contract (live → VOD when ENDLIST arrives) and continues to play; the library shows Paused and no live ring.
- Deleting navigates per the player contract; the details card never blocks the next recording with a stale dialog.
- An expired session disables admin actions but does not pause playback or hide public content. Reconnecting restores the actions.
- Logout while an export runs does not cancel the export; the row remains, and Download/Retry require sign-in again. Disconnecting clears the admin token, stops EventSub, and drops to polling.

## 11. Edge cases

- **Export started in another tab:** `FindByRecording` shows the active job; this tab's Export is disabled.
- **Export queued behind another recording:** row says Queued; Cancel removes it.
- **Export file cleaned up:** `FindByRecording` returns null; the row disappears and Export is enabled.
- **Incompatible parts:** failed job, no Retry, Export disabled; the message explains that one MP4 is impossible.
- **Delete/lease race:** the dialog stays open with the server's message; Delete becomes disabled after the state refresh.
- **Delete/already gone:** dialog closes; snackbar; Home navigates or shows the unknown-id message.
- **Auth expires mid-action:** the service throws Unauthorized; the UI shows the reconnect snackbar and the top bar expired chip; the operation is not retried automatically.
- **Auth error query with other params:** only `authError` is removed; `q`/`state`/`sort` survive.
- **Logout/antiforgery expiry:** the post is rejected; the user can reload and sign out again; no stale cookie action.
- **Clipboard denied:** snackbar error; the URL is not displayed as a fallback.
- **Download 401/403/404/409:** the anchor is a full-page navigation, so the browser shows the endpoint response; the UI disables it while signed out/expired, leaving only a session expiring between click and response or a cleaned/absent file. The back button returns; reconnect or a fresh export recovers.
- **Remove while recording:** row shows Removing… until finalize; recordings remain.
- **Add duplicate/unknown:** inline error; the input keeps the value for correction.
- **Push partial coverage:** all rows show Polling; the summary explains the first reason.
- **No channels:** settings shows the empty state and “No channels watched.”
- **Non-HTTPS LAN:** settings shows the caveat; the Connect link yields the `httpsRequired` snackbar.
- **Empty library/channel list:** no crashes; the shell still renders.

## 12. Mock profile and tests

- The Mock profile provides fake auth: signed in as a fixed mock admin by default; the visible Connect/Disconnect flow changes the fake session, and a documented signed-out toggle exists for E2E. No Twitch credentials are required.
- The fake `ChannelsView`/Helix accepts known mock logins and rejects unknown ones; the fake event/push state drives the settings summary. The real export path can run against a tiny generated fixture; the details/export row works end to end.
- Expired and non-allowed states use fake providers/validators and `FakeTimeProvider`; E2E covers the visible sign-in/out journey, not a 30-minute wait.

bUnit:

- Details fields, date, counts, chapters, collapse persistence, empty chapters, live/disabling rules.
- Export row for every state, progressbar ARIA, Cancel/Retry/Download, incompatible message, snackbars, rehydration, subscription disposal.
- Delete dialog, banner, busy, success/snackbar/navigation, lease/live/unknown/unauthorized refusals, focus return.
- `TwitchAuthButton` disconnected/connecting/connected/expired, menu focus, logout form/token, return URL.
- Settings signed-out prompt; account; push summary/reasons; channel rows/state labels; add success/errors; remove busy/kept-recordings; stop/resume confirms; empty state; `ChannelsView.Changed`.
- Copy playlist absolute URL/clipboard failure.

Integration:

- `FindByRecording` latest/rehydration/cleanup; `ExportService.Start` auth/live/unknown/incompatible; progress event; cancel; download auth/range/404/409.
- `RecordingAdmin.DeleteAsync` auth/Complete/lock/lease; progress cleanup; library event.
- Login local-only return URL; allowlist accept/reject; empty allowlist; HTTPS rejection; callback path; cookie flags; logout antiforgery; non-HTTPS message; forwarded headers.
- `ChannelsView` unauthorized throws; add Helix unknown/known; remove/stop/resume; push reason variants.

Playwright (Chrome channel, Mock profile):

- Sign in and out with the fake admin; expired/not-allowed are fake-state tests.
- Details: chapters seek, copy playlist, export start/progress/download, incompatible failure (fixture), cancel/retry, delete and next-item navigation, lease refusal.
- Settings: add known/unknown, remove with finalize, stop/resume, push summary, empty state, signed-out prompt.
- Auth error snackbar/query removal; HTTPS caveat where testable; axe and keyboard-only.
- No automatic retries; flaky tests are fixed or quarantined per the testing contract.

## 13. Binding versus implementation freedom

Binding: details fields/chapters/collapse, absolute copy, `FindByRecording` and the export row states/rules, always-one-MP4/incompatible handling, delete dialog and failure paths, auth states/redirects/return URLs/antiforgery/expiry, settings structure/auth gating/push summary/channel actions, stop/resume surfaces (E-23), library Paused meta, Mock auth behavior, and the test matrix.

Freedom: exact panel markup beyond the `sk-` classes, wording of non-binding messages, dialog animation, channel row layout, push reason copy, add-form validation wording, and test implementation.

## 14. Known limitations

- Stop/resume surfaces are Settings plus the details card; the plan's streamer group menu and player title-strip control are absent (E-23).
- An already-produced export file survives recording deletion until the 24 h sweep; deleting the recording does not revoke a downloaded copy.
- Export jobs are in-memory: a host restart loses queued/running jobs (a completed file may remain until cleanup). One process-wide export runs at a time.
- Admin sign-in requires HTTPS except on localhost; with an empty allowlist plain LAN HTTP can view and record but cannot administer, and with a non-empty one it cannot view either (ADR-0013).
- Empty `AllowedTwitchLogins` means open administration (E-13); set the allowlist on shared networks.
- No per-user progress or preferences.

## 15. Related

- `docs/backend-ui-contract.md` for `RecordingView`, `ILibraryView`, `IExportService`, `IRecordingAdmin`, `IChannelsView`, and the new `FindByRecording`.
- `docs/twitch-auth-contract.md` for OAuth, allowlist, cookie, token store, and EventSub.
- `docs/hosting-contract.md` for `/media`, endpoints, antiforgery, and forwarded headers.
- `docs/runtime-contract.md` for channel control, stop/resume, and remove.
- `docs/library-contract.md` for the drawer, pause meta, and live updates.
- `docs/player-contract.md` for delete navigation and playback continuity.
- `docs/reviews/implementation-plan-amendments.md` (E-22, E-23).
