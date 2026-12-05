# Fullscreen includes the chat replay

## Status

Accepted (2026-12-04). Amends the player contract's fullscreen rule ("Fullscreen targets the `.sk-player` container").

## Context

Fullscreen covers only the player, and the chat replay drawer sits outside it, so in fullscreen the Chat button and `C` toggle a pane nobody can see. Fullscreen is used mostly for watching without interacting, often on a TV from a couch, and the viewer wants chat there too.

## Decision

- **Desktop only.** At Md and up, when the recording has chat, fullscreen covers the watch view's player-and-chat row rather than the player alone. Phones, recordings without chat, and the native `video.requestFullscreen()` fallback stay video-only. The Chat button is hidden during the fallback.
- **One open state.** Fullscreen uses the same chat open preference as the drawer. The Chat button and `C` show and hide chat inside fullscreen, and the state they set carries over when the viewer exits, including back into theater mode.
- **Side by side, never over the video.** Chat is a fixed 400px column on the right, and the video letterboxes in the space that is left.
- **Its own look, made for a black screen.** In fullscreen the pane is pure black with no divider, so it reads as part of the letterbox. Text keeps the theme's primary text colour, which is not pure white; name and channel colours are contrast-checked against black, and highlights keep only their accent border and label, with no tinted rows or bright fills, so nothing bright stays static on an OLED display.
- **Header as player chrome.** The pane keeps everything it has on desktop. Its header sits over the top of the log instead of pushing it down, appears and fades with the player's idle chrome, and stays up while the pointer is over the column, while focus is inside it, or while the chat preferences popover is open. The log never fades.
- **Nothing else changes.** Keyboard rules and chat font preferences are the same as outside fullscreen.

## Considered options

- **Overlay chat on the video.** Rejected: it covers the picture, and translucent text over moving video is hard to read from across a room.
- **A separate fullscreen open state that starts closed** (as on Twitch). Rejected: a second state to keep in step, and the Chat button would mean two different things.
- **Move the chat pane into the player while in fullscreen.** Rejected: it moves DOM that Blazor and the pane's own module own. Fullscreening an ancestor both already share avoids this.
- **The same drawer surface in the app theme.** Rejected: a light, bordered column next to black letterbox bars breaks the full-screen picture and is harsh on OLED.

## Consequences

- The fullscreen root is no longer always `.sk-player`. Fullscreen styles, the Statistics overlay's placement, idle chrome and focus on entry and exit must work against either root.
- The chat pane has a second visual variant, which every chat styling change (highlights, badges, links, gaps) has to cover.
- F does not exit fullscreen while focus is in the chat log, because player keys ignore the pane. Esc always exits.
