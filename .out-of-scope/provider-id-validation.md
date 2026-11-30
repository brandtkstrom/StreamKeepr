# Provider-owned emote ID validation

StreamKeepr keeps one shared usability check (`EmoteCatalogRules.IsUsable`) that accepts every emote provider's ID shape, instead of moving ID-shape validation behind the `IEmoteProvider` seam. This is a deliberate decision, not an oversight.

## Decision

Keep the shared union. Do not implement provider-owned ID validation for now.

## Why this is out of scope

- ADR-0011's 7TV and FFZ addenda explicitly chose the shared usability check. The 7TV addendum records that a single shape would have silently dropped every emote from the other provider; the FFZ addendum records the third shape. Two accepted ADR addenda would need to be revisited to change this.
- Each provider already validates its own ID shape during normalization. The aggregation module re-validates with the union as a defensive check: it catches a provider regression before an invalid ID reaches the catalog response.
- The practical cost of the current design is one union arm plus provider tests when a provider is added. FFZ's landing is the concrete example; it was a small, local change.
- No fourth emote provider is planned. Removing the central check would exchange a small, explicit duplication for a larger ADR change and less defense in depth, without a current caller need.
- The provider seam's normalized output is trusted by design, but the shared usability check is the one place that enforces the identifier contract across all providers. That is a reasonable place for the defensive rule.

## Reopen condition

Reopen this decision if a fourth emote provider is actually planned. At that point, revisit ADR-0011, add an addendum that names the provider-owned validity rule, and implement it with the same endpoint behavior and tests. Until then, adding a provider extends the union.

## Prior requests

- #403: "Architecture: let each emote provider own its ID shape" (closed as `wontfix`).
- The 2026-11-30 architecture review candidate 04 raised the same idea; #403 is the tracked request.
