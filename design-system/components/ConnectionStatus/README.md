Settings › Connection status: the health of the Twitch EventSub connection and the polling fallback, as a short summary with the details one disclosure away.

## Build it from

Part of the Account tab. A `SettingsSection` (outlined `MudPaper`, `sk-panel`, `pa-4`) titled "Connection status" in `h6` after a `Wifi` icon, holding two parts. Keys are row headers (`th scope="row"`) in `caption` / `text-secondary`, and values in `body2`, in 40px rows divided by `divider`.

**Summary** (a `MudSimpleTable Dense`): Service health (`StatusChip` Healthy / Degraded / Unhealthy plus its reason in `caption`, so a degraded or unhealthy service explains itself without opening Details), Connection (Connected / Reconnecting / Waiting for admin sign-in / Off), and Coverage ("3 of 4 channels", Partial when short; only while Connected). When coverage is partial, a `MudAlert Severity.Info Dense` follows (with the `Schedule` icon, `role="note"` so it is not announced as an alert): "All channels are polled every 15 s until every channel is covered."

**Details**: a native `<details>`, collapsed by default, summary "Details" in `subtitle2`. It holds a second table: Transport, Last message, Last poll (with "last successful 2 min ago" when the last poll failed), Twitch API (the round trip), and Poll interval.

## Rules

- Times are relative ("12 s ago"). Intervals are "Every 60 s".
- Healthy, Connected and full coverage use the success `Healthy` chip; red is reserved for an unhealthy service; amber means reduced capacity.
- The panel renders nothing when signed out.
