Settings › Channels (the first tab): a field to add a Twitch channel, then the watched channels with their capture state, realtime or polling coverage, and the actions for each.

## Build it from

- A `SettingsSection` rendered bare inside the Channels tab (no card, no heading: the tab names it). Stacked in the settings sheet it is the outlined `MudPaper`, `sk-panel`, titled "Channels" in `h6` after a `LiveTv` icon.
- First in the panel, before the list: the Add field (below), set off from the list by a `divider` hairline. Adding is the section's main action, so it never moves down as the list grows.
- Then a header row: "N channels" in `subtitle2` and "Sorted by name" in `caption` / `text-secondary`, then a plain `<ul role="list">` of rows divided by `divider`. With no channels there is no header, only "No channels watched. Add a Twitch channel above to start recording it." under the Add field. Not `MudList`: `MudListItem` wraps its content in a `<p>`, which cannot hold the avatar or the buttons.
- Each row has two lines beside a 40px `ChannelAvatar` on the channel's channel colour (`channel-*`, decorative) with the `rec` badge while capturing. First line: the display name in `subtitle1`. Second line: a state `StatusChip` (Rec, Watching, Paused, Reconnecting, Cooling down), the login in `caption` (it ellipsizes first), and a transport chip: **Realtime** as the success `Healthy` chip when push covers the channel, otherwise **Polling** in `warning` with `Schedule`, with the reason as its `title`. The row holds at two lines at the sheet's 440px and on a 375px phone.
- Actions sit at the row's end: a text `MudButton` **Pause** (idle), **Stop** (Recording or Reconnecting) or **Resume** (Paused, `Color.Primary`), then, set apart, a **Remove** trash `MudIconButton` (`DeleteOutline`): `action-default` at rest, `error` only on hover or focus. No overflow menu.
- While a row is busy, swap its buttons for a small spinner and "Removing…" (`role="status"`, hook `data-channel-busy`), and set `aria-busy` on the row. The `rec` badge's `MudBadge` is a `role="status"` region too, so tests find the busy status by its hook.
- Add: `MudTextField Variant.Outlined Margin.Dense` with its own "Add channel" label (placeholder "Add a Twitch channel", no spellcheck, Enter submits), and a filled primary "Add" `MudButton` (`Add` icon; "Adding…" with a spinner while busy). Errors go under the field in `error` (`role="alert"`) and mark the field invalid.

## Rules

- Remove and Stop open a `Dialog`: "Remove Copper Moth?" → "Recordings are kept. An open capture is finalized first."
- Every row action's `aria-label` names the channel ("Remove Copper Moth", "Pause channel for Copper Moth", "Stop recording for …", "Resume recording for …"); each contains the visible label.
- Signed out, show only "Connect Twitch to manage channels" and the Twitch button.
- The component holds Channels only; Account and Chat are its siblings in `SettingsSections`.
