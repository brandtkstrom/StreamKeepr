The layout below MudBlazor's `Breakpoint.Md` (960px), phones and tablets: a dense top bar, a bottom app bar for navigation, an edge-to-edge player and tabs for everything else.

## Build it from

- **Top bar:** `MudAppBar Dense` (48px). On Home, Library and Settings it holds the wordmark, a search shortcut and the account avatar as a `MudMenu` activator (the name is in its menu). The search shortcut opens the temporary library drawer and focuses its search field; there is no separate search row. Settings moves to the bottom bar, and GitHub/Twitch live in Settings › About. On a watch page it holds an `ArrowBack` button to Home, the recording title (`subtitle1` at Medium, ellipsised), the search shortcut and the account.
- **Bottom bar:** `BottomNav` (`MudAppBar Bottom`), with Home · Library · Settings. It is hidden on watch pages, so the player and tabs get the room. The Library item carries the `rec` dot while anything is recording.
- **Library:** `MudDrawer Variant="Temporary"`, `drawer-width` (320px) but never wider than the screen less 48px, over `overlay-dark` at `elevation-4`, opened by Library in the bottom bar or the search shortcut. The toolbar carries the search field, counts, sort menu, close button and filters. It drills in rather than showing the wide two-pane sheet: the channels index first; tapping a channel slides its recordings over the index, with an `ArrowBack` "All channels" button and the channel's avatar and name in the header (the card shows this state). Each recording row always shows its Delete button, as at every width (see `RecordingRow`). A query-only change (typing, a filter, the sort) keeps the drawer open; picking a recording closes it. Disk usage sits at its foot.
- **Home:** the two rows run edge to edge with `pa-4` gutters, as swipe rows. Large cards are 85% and default cards 60% of the screen width.
- **Watching:**
  1. The player, edge to edge with square corners, at 16:9, directly under the top bar.
  2. `MudTabs` directly under the player (`KeepPanelsAlive`, full width): a quiet bar on the page ground with a 1px divider, text-only sentence-case labels that share the bar, and a `Primary` slider. The tabs are **Chat**, **Info** and **Stats**. Chat comes first and is selected when the recording has chat; otherwise Info is, and there is no Chat tab.
     - **Chat:** the chat log with no header. The chat preferences control sits at the free end of the tab bar and shows only while Chat is selected; its panel drops from under the bar over the older messages, clear of the newest ones.
     - **Info:** the title in `h6`, the channel byline with the live status after it and the public `MoreVert` menu at its right (the viewer chip is desktop-only; the menu holds Copy playlist URL, Export MP4, Stop recording and Delete), the fact slate (Recorded, Length, Category and Chapters; no File), an export's progress row, then a **Chapters** section with the chapter list when the recording has chapters.
     - **Stats:** the viewer tile and chart first, then Video and Network; phones get no overlay and no Viewers panel.
  3. In portrait the watch view fills the screen: the page does not scroll, the tabs take the height left under the player (at least 18rem), and each tab panel scrolls on its own, so the chat log uses all of it.
- **Phone landscape** (height below 500px): the top bar hides and the player fills the screen, with its controls overlaid. Rotating back restores the layout.

## Rules

- Touch targets are 40px or more: 48px in the bottom bar and the tabs.
- Player controls: the existing container queries leave play, back 10 s, timecode and fullscreen below Md; the Chat and Stats player buttons are hidden because the tabs own them, and theater is not available. A `MoreVert` menu holding speed, stats and PiP is deferred because this slice does not change the player island's markup.
- Theater mode doesn't exist here. Fullscreen replaces it.
- Nothing scrolls sideways except the Home rows.
